using System.Text;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MarketplaceHub.Api.Catalog;

public sealed class IdempotencyMiddleware(RequestDelegate next)
{
    private const int MaximumRequestBytes = 10 * 1024 * 1024;

    /// <summary>
    /// How long a running request holds its key as IN_PROGRESS. A request the process lost (a deploy kills
    /// the API, the container dies) never finishes its record; once this lease runs out the record is
    /// settled as UNKNOWN (never retried blindly) instead of answering "still running" for a whole day. It
    /// is longer than the slowest synchronous endpoint (the size chart's 4-minute Claude call).
    /// </summary>
    public static readonly TimeSpan InProgressLease = TimeSpan.FromMinutes(10);

    /// <summary>How long a finished request's answer is replayed for the same key.</summary>
    public static readonly TimeSpan ReplayWindow = TimeSpan.FromHours(24);

    // A stage that answered the request itself stops the run (StageOutcome.Stop(Answered)); otherwise the next stage runs.
    private const bool Answered = true;

    // What the request is held under: its route in its stored form (and the forms older records hold), its digest and
    // the user-scoped key.
    private sealed record IdempotentRequest(string Route, string[] Routes, string Hash, string StoredKey, bool SecretResponse);

    // The request a stage works on: its HTTP context, the request's database context and its tenant.
    private sealed record HeldRequest(HttpContext Context, AppDbContext Db, TenantContext Tenant);

    public async Task InvokeAsync(HttpContext context, AppDbContext db, ITenantContextAccessor tenants, TimeProvider timeProvider, TokenHasher hasher, JobErrorMask errorMask)
    {
        var isMutation = HttpMethods.IsPost(context.Request.Method) || HttpMethods.IsPut(context.Request.Method) || HttpMethods.IsPatch(context.Request.Method) || HttpMethods.IsDelete(context.Request.Method);
        var isApiMutation = isMutation && context.Request.Path.StartsWithSegments("/api/v1") && !context.Request.Path.StartsWithSegments("/api/v1/auth");
        if (!isApiMutation || tenants.Current is not { } tenant)
        {
            await next(context); return;
        }

        var hasIdempotencyKey = ApiIdempotencyHeaderPolicy.TryGetKey(context.Request.Headers, out var key, out var conflictingKeys);
        if (conflictingKeys)
        {
            await ApiProblems.WriteAsync(context, "IDEMPOTENCY_KEY_CONFLICT", "İstekte birbirinden farklı iki işlem anahtarı var; sayfayı yenileyip yeniden deneyin.", StatusCodes.Status400BadRequest);
            return;
        }
        if (!hasIdempotencyKey)
        {
            await next(context); return;
        }

        // A key too long to store was let through unprotected; it is refused instead.
        if (key.Length > 256)
        {
            await ApiProblems.WriteAsync(context, "IDEMPOTENCY_KEY_INVALID", "İstekteki işlem anahtarı çok uzun (en fazla 256 karakter); sayfayı yenileyip yeniden deneyin.", StatusCodes.Status400BadRequest);
            return;
        }
        context.Request.EnableBuffering(bufferThreshold: 64 * 1024, bufferLimit: MaximumRequestBytes);
        await using var requestBytes = new MemoryStream();
        var read = await ReadRequestAsync(context, tenant, key, hasher, requestBytes);
        if (read.Stops) return;
        var request = read.Value;

        var now = timeProvider.GetUtcNow();
        var held = new HeldRequest(context, db, tenant);
        var existing = await SettleExpiredRecordAsync(held, request, now);
        if (existing is null)
        {
            if (await AnswerLegacyRecordAsync(held, request, key, now) is { Stops: true }) return;
        }
        if (existing is not null)
        {
            await AnswerExistingRecordAsync(context, request, existing);
            return;
        }

        var reserved = await ReserveAsync(held, request, now);
        if (reserved.Stops) return;
        await RunAndCaptureAsync(held, timeProvider, reserved.Value, request.SecretResponse, errorMask, requestBytes);
    }

    // Reads the body once (a body over the limit is refused) and works out the route, digest and key the request is held under.
    private static async Task<StageOutcome<bool, IdempotentRequest>> ReadRequestAsync(HttpContext context, TenantContext tenant, string key, TokenHasher hasher, MemoryStream requestBytes)
    {
        try { await context.Request.Body.CopyToAsync(requestBytes, context.RequestAborted); }
        catch (IOException exception)
        {
            if (IsOverSizeLimit(exception))
                await ApiProblems.WriteAsync(context, "UPLOAD_TOO_LARGE", "İstek gövdesi 10 MiB üst sınırını aşıyor.", StatusCodes.Status413PayloadTooLarge);
            else
                await ApiProblems.WriteAsync(context, "INVALID_REQUEST_BODY", "İstek gövdesi okunamadı; yeniden deneyin.", StatusCodes.Status400BadRequest);
            return StageOutcome.Stop(Answered);
        }
        context.Request.Body.Position = 0;
        var rawRoute = context.Request.Path.Value ?? string.Empty;
        var secretResponse = SecretResponseRoutes.Matches(context.Request.Method, rawRoute);
        // Routing matches a path whatever its case and with empty segments or a trailing slash, so the key is held for
        // the path in one form (YENİ-06): "/Settings/Shipping-Label/" and "/settings/shipping-label" share one record and
        // the action runs once. The request digest keeps the path's case (a path value may be a case-sensitive code),
        // so the same key on a path that differs only in case is refused as reused, never replayed nor run again.
        var segments = rawRoute.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var requestPath = "/" + string.Join('/', segments);
        var route = requestPath.ToLowerInvariant();
        // Records written before the path was normalised hold the path as it was sent.
        string[] routes = route == rawRoute ? [route] : [route, rawRoute];
        // The version the request was made against is part of it: the same key with another If-Match is a
        // different request, not a replay.
        var ifMatch = context.Request.Headers.IfMatch.ToString();
        // Bodies can carry credentials (connection keys, webhook passwords). A plain SHA-256 of them, kept
        // for a day, would let anyone who reads the table test guesses offline; the digest is keyed with the
        // server's key instead. A multipart upload is digested without its random boundary (CanonicalBodyAsync).
        var hash = await IdempotencyRequestDigest.RequestHashAsync(hasher, context.Request.Method, requestPath, context.Request.QueryString.ToString(),
            ifMatch, context.Request.ContentType, requestBytes.ToArray(), context.RequestAborted);
        // Records belong to the user who made the request: another user of the tenant who happens to send
        // the same key neither replays nor blocks it.
        var storedKey = IdempotencyRequestDigest.StoredKey(tenant.UserId, key);
        return StageOutcome.Continue(new IdempotentRequest(route, routes, hash, storedKey, secretResponse));
    }

    // Reading a body fails with an IOException for more than one reason: the buffer's own limit (a plain IOException with
    // this message, FileBufferingReadStream) and the server's size limit (413) are too large; a body that came too slowly or
    // was cut short is not.
    private static bool IsOverSizeLimit(IOException exception) => exception is BadHttpRequestException refused
        ? refused.StatusCode == StatusCodes.Status413PayloadTooLarge
        : exception.Message == "Buffer limit exceeded.";

    // The record this request read, named by the request's tenant as well as its id (ARC-011): the record was read with that tenant,
    // so the same row is settled.
    internal static IQueryable<ApiIdempotencyRecord> RecordOf(IQueryable<ApiIdempotencyRecord> records, Guid tenantId, Guid id) => records.Where(x => x.TenantId == tenantId && x.Id == id);

    // The record held for this key, if any; a record past its expiry is settled first (see below).
    private static async Task<ApiIdempotencyRecord?> SettleExpiredRecordAsync(HeldRequest held, IdempotentRequest request, DateTimeOffset now)
    {
        var (context, db, tenant) = held;
        var routes = request.Routes;
        var storedKey = request.StoredKey;
        var existing = await db.ApiIdempotencyRecords
            .Where(x => x.TenantId == tenant.TenantId && routes.Contains(x.RouteTemplate) && x.IdempotencyKey == storedKey)
            .OrderBy(x => x.CreatedAt).FirstOrDefaultAsync(context.RequestAborted);
        // Expired rows are swept hourly (ApiIdempotencyRetentionService), not on every request; a row
        // the sweep has not reached yet is settled here, for this key only. A completed record is
        // disposable after its replay window. An unfinished one is evidence that the endpoint may
        // have committed before the process or client failed, so it becomes an explicit recovery
        // state instead of being deleted and retried blindly.
        if (existing is not null && existing.ExpiresAt <= now)
        {
            if (existing.State == "COMPLETED")
            {
                await RecordOf(db.ApiIdempotencyRecords, tenant.TenantId, existing.Id).Where(x => x.State == "COMPLETED").ExecuteDeleteAsync(context.RequestAborted);
                db.Entry(existing).State = EntityState.Detached;
                existing = null;
            }
            else
            {
                await RecordOf(db.ApiIdempotencyRecords, tenant.TenantId, existing.Id).Where(x => x.State != "COMPLETED")
                    .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.State, "UNKNOWN").SetProperty(x => x.ExpiresAt, now.AddDays(7)), context.RequestAborted);
                existing.State = "UNKNOWN";
                existing.ExpiresAt = now.AddDays(7);
            }
        }
        return existing;
    }

    private static async Task<StageOutcome<bool>> AnswerLegacyRecordAsync(HeldRequest held, IdempotentRequest request, string key, DateTimeOffset now)
    {
        var (context, db, tenant) = held;
        var routes = request.Routes;
        // Records written before keys were scoped to the user hold the raw key. An unfinished one of those
        // (the request was running, or failed, across the deploy) must still stop a blind replay; its
        // request digest may be of an older form, so its state alone decides.
        var legacy = await db.ApiIdempotencyRecords.AsNoTracking()
            .Where(x => x.TenantId == tenant.TenantId && routes.Contains(x.RouteTemplate) && x.IdempotencyKey == key && (x.State == "IN_PROGRESS" || x.State == "UNKNOWN"))
            .Select(x => new { x.State, x.ResponseStatus, x.ResourceId, x.JobId, x.ExpiresAt })
            .FirstOrDefaultAsync(context.RequestAborted);
        if (legacy is not null)
        {
            var running = legacy.State == "IN_PROGRESS" && legacy.ExpiresAt > now;
            var earlierLegacy = new Dictionary<string, object?> { ["responseStatus"] = legacy.ResponseStatus, ["resourceId"] = legacy.ResourceId, ["jobId"] = legacy.JobId };
            await ApiProblems.WriteAsync(context, running
                ? new ServiceError("IDEMPOTENCY_IN_PROGRESS", "Aynı idempotent istek eşzamanlı olarak işleniyor.", StatusCodes.Status409Conflict)
                : new ServiceError("IDEMPOTENCY_RESULT_UNKNOWN", "İşlemin sonucu kesinleşmedi; aynı anahtarla körlemesine tekrar çalıştırılamaz.", StatusCodes.Status409Conflict), earlierLegacy);
            return StageOutcome.Stop(Answered);
        }
        return StageOutcome.Continue();
    }

    // A record held for this key always answers the request: still running, unknown, a replay or a reused key.
    private static async Task AnswerExistingRecordAsync(HttpContext context, IdempotentRequest request, ApiIdempotencyRecord existing)
    {
        var hash = request.Hash;
        var secretResponse = request.SecretResponse;
        var decision = ApiIdempotencyPolicy.Resolve(existing.State, existing.RequestHash, hash);
        var earlier = new Dictionary<string, object?> { ["responseStatus"] = existing.ResponseStatus, ["resourceId"] = existing.ResourceId, ["jobId"] = existing.JobId };
        if (decision is ApiIdempotencyDecisionKind.InProgress or ApiIdempotencyDecisionKind.Unknown)
        {
            var inProgress = decision == ApiIdempotencyDecisionKind.InProgress;
            await ApiProblems.WriteAsync(context, inProgress
                ? new ServiceError("IDEMPOTENCY_IN_PROGRESS", "Aynı idempotent istek eşzamanlı olarak işleniyor.", StatusCodes.Status409Conflict)
                : new ServiceError("IDEMPOTENCY_RESULT_UNKNOWN", "İşlemin sonucu kesinleşmedi; aynı anahtarla körlemesine tekrar çalıştırılamaz.", StatusCodes.Status409Conflict), earlier);
            return;
        }
        if (decision == ApiIdempotencyDecisionKind.Replay)
        {
            // The first answer held a secret that is shown once and was not kept (SecretResponseRoutes).
            if (secretResponse && existing.ResponseStatus is >= 200 and < 300)
            {
                await ApiProblems.WriteAsync(context,
                    new ServiceError("IDEMPOTENCY_RESPONSE_WITHHELD",
                        "İşlem daha önce tamamlandı; içerdiği gizli bilgi yalnız ilk yanıtta gösterilir ve yeniden gönderilmez.",
                        StatusCodes.Status409Conflict),
                    earlier);
                return;
            }
            await IdempotentResponse.ReplayAsync(existing, context.Response, context.RequestAborted);
            return;
        }
        await ApiProblems.WriteAsync(context, new ServiceError("IDEMPOTENCY_KEY_REUSED",
            "Bu işlem daha önce farklı bilgilerle gönderilmiş ve tamamlanmış olabilir; sayfayı yenileyip sonucu kontrol edin, gerekirse yeniden deneyin.",
            StatusCodes.Status409Conflict), earlier);
    }

    // Holds the key as IN_PROGRESS; a request that inserted the same key first wins and this one is answered as running.
    private static async Task<StageOutcome<bool, ApiIdempotencyRecord>> ReserveAsync(HeldRequest held, IdempotentRequest request, DateTimeOffset now)
    {
        var (context, db, tenant) = held;
        var record = new ApiIdempotencyRecord
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.TenantId,
            RouteTemplate = request.Route,
            IdempotencyKey = request.StoredKey,
            RequestHash = request.Hash,
            State = "IN_PROGRESS",
            CreatedAt = now,
            ExpiresAt = now.Add(InProgressLease)
        };
        db.ApiIdempotencyRecords.Add(record);
        try { await db.SaveChangesAsync(context.RequestAborted); }
        catch (DbUpdateException exception) when (IsExpectedIdempotencyRace(exception))
        {
            db.Entry(record).State = EntityState.Detached;
            await ApiProblems.WriteAsync(context, "IDEMPOTENCY_IN_PROGRESS", "Aynı idempotent istek eşzamanlı olarak işleniyor.", StatusCodes.Status409Conflict);
            return StageOutcome.Stop(Answered);
        }
        return StageOutcome.Continue(record);
    }

    private static bool IsExpectedIdempotencyRace(DbUpdateException exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException
                {
                    SqlState: PostgresErrorCodes.UniqueViolation,
                    ConstraintName: var constraintName
                }
                && constraintName?.StartsWith("IX_api_idempotency_records_TenantId_RouteTemplate_IdempotencyK", StringComparison.Ordinal) == true)
                return true;
        }

        return false;
    }

    // Runs the endpoint into a buffer, settles the record from its answer and hands the answer on.
    private async Task RunAndCaptureAsync(HeldRequest held, TimeProvider timeProvider, ApiIdempotencyRecord record, bool secretResponse,
        JobErrorMask errorMask, MemoryStream requestBytes)
    {
        var (context, db, tenant) = held;
        var originalResponseBody = context.Response.Body;
        await using var responseBuffer = new MemoryStream();
        context.Response.Body = responseBuffer;
        try
        {
            await next(context);
            responseBuffer.Position = 0;
            if (context.Response.StatusCode < 500)
            {
                record.State = "COMPLETED";
                // The IN_PROGRESS lease ends here; the answer is replayed for the full window from now on.
                record.ExpiresAt = timeProvider.GetUtcNow().Add(ReplayWindow);
                string? body = null;
                var withhold = secretResponse && context.Response.StatusCode is >= 200 and < 300;
                if (!withhold && IdempotentResponse.IsStorableBody(context.Response.ContentType, responseBuffer.Length))
                {
                    responseBuffer.Position = 0;
                    using var reader = new StreamReader(responseBuffer, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
                    body = await reader.ReadToEndAsync(context.RequestAborted);
                    // A marketplace's refusal can quote the keys it was sent; the kept copy never holds one (72-2).
                    if (IdempotentAnswerSecrets.MayQuote(context.Response.StatusCode, body))
                    {
                        var (connectionId, typed) = IdempotentAnswerSecrets.Of(record.RouteTemplate, requestBytes.ToArray());
                        body = await errorMask.MaskedAnswerAsync(db, tenant.TenantId, connectionId, typed, body, CancellationToken.None);
                    }
                }
                IdempotentResponse.Capture(record, context.Response, body);
                // A refused request (4xx) may have changed tracked entities before it refused; only the idempotency
                // record is saved, so a "nothing was saved" answer stays true.
                if (context.Response.StatusCode >= 400) DetachAllBut(db, record);
                await ApiIdempotencyRecordSave.SaveAsync(db, record);
            }
            else
            {
                await MarkUnknownAsync(db, record, timeProvider.GetUtcNow());
            }
            context.Response.Body = originalResponseBody;
            responseBuffer.Position = 0;
            await responseBuffer.CopyToAsync(originalResponseBody, context.RequestAborted);
        }
        catch (BadHttpRequestException)
        {
            // The body or parameters could not be read, so the endpoint never ran: the key is released
            // for the corrected request instead of being held as an unknown outcome.
            context.Response.Body = originalResponseBody;
            await ForgetAsync(db, record);
            throw;
        }
        catch
        {
            context.Response.Body = originalResponseBody;
            await MarkUnknownAsync(db, record, timeProvider.GetUtcNow());
            throw;
        }
    }

    private static void DetachAllBut(DbContext db, ApiIdempotencyRecord record)
    {
        foreach (var entry in db.ChangeTracker.Entries().Where(entry => !ReferenceEquals(entry.Entity, record)).ToList())
            entry.State = EntityState.Detached;
    }

    private static async Task ForgetAsync(DbContext db, ApiIdempotencyRecord record)
    {
        DetachAllBut(db, record);
        db.Entry(record).State = EntityState.Deleted;
        try
        {
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException)
        {
            // The expiry sweep turns a row that could not be removed into an unknown outcome later.
        }
    }

    private static async Task MarkUnknownAsync(DbContext db, ApiIdempotencyRecord record, DateTimeOffset now)
    {
        // The endpoint may have left unsaved tracked changes behind while
        // throwing. Persist only the idempotency state so this recovery marker
        // cannot accidentally commit unrelated work from the failed request.
        DetachAllBut(db, record);

        record.State = "UNKNOWN";
        record.ResponseStatus = null;
        record.ResponseBody = null;
        record.ResponseContentType = null;
        record.ResponseETag = null;
        record.ResponseLocation = null;
        record.ExpiresAt = now.AddDays(7);
        try
        {
            await ApiIdempotencyRecordSave.SaveAsync(db, record);
        }
        catch (DbUpdateException)
        {
            // Preserve the endpoint's original response/exception. The row
            // remains IN_PROGRESS when this durable recovery marker itself
            // cannot be written and will be retried by the expiry sweep.
        }
        catch (System.Data.Common.DbException)
        {
            // As above: the row written by its id (ApiIdempotencyRecordSave) fails with the database's own exception.
        }
    }
}
