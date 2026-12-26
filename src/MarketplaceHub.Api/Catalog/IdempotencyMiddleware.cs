using System.Data.Common;
using System.Text;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MarketplaceHub.Api.Catalog;

public sealed class IdempotencyMiddleware(RequestDelegate next, ILogger<IdempotencyMiddleware>? logger = null, IHostApplicationLifetime? lifetime = null)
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

    /// <summary>
    /// How long keyed work may go on once the API is stopping: shorter than HostOptions.ShutdownTimeout (Program.cs, 40 s), so work cut
    /// off here still leaves its record as unknown before the process ends.
    /// </summary>
    public static readonly TimeSpan ShutdownGrace = TimeSpan.FromSeconds(35);

    // Where the client's own token waits while a keyed endpoint runs (RunAndCaptureAsync).
    private const string ClientAbortedItem = "MarketplaceHub.IdempotencyClientAborted";

    /// <summary>
    /// Cancelled once the client left. While a keyed endpoint runs, http.RequestAborted no longer says so; an endpoint
    /// whose user may call the work off (the size chart's Vazgeç) reads this instead.
    /// </summary>
    public static CancellationToken ClientAborted(HttpContext http) => http.Items[ClientAbortedItem] is CancellationToken token ? token : http.RequestAborted;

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
            if (await AnswerKeyOfAnotherPathAsync(held, request, now) is { Stops: true }) return;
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

    // The user's key already belongs to a request on another path: it was issued for that one, so this request is refused and never
    // run. The services that keep a key of their own compare its target too: their rows outlive this record, and two such
    // requests at the same moment both pass here.
    private static async Task<StageOutcome<bool>> AnswerKeyOfAnotherPathAsync(HeldRequest held, IdempotentRequest request, DateTimeOffset now)
    {
        var (context, db, tenant) = held;
        var routes = request.Routes;
        var storedKey = request.StoredKey;
        var taken = await db.ApiIdempotencyRecords.AsNoTracking()
            .AnyAsync(x => x.TenantId == tenant.TenantId && x.IdempotencyKey == storedKey && !routes.Contains(x.RouteTemplate) && (x.State != "COMPLETED" || x.ExpiresAt > now), context.RequestAborted);
        if (!taken) return StageOutcome.Continue();
        await ApiProblems.WriteAsync(context, KeyReused);
        return StageOutcome.Stop(Answered);
    }

    private static readonly ServiceError KeyReused = new("IDEMPOTENCY_KEY_REUSED",
        "Bu işlem daha önce farklı bilgilerle gönderilmiş ve tamamlanmış olabilir; sayfayı yenileyip sonucu kontrol edin, gerekirse yeniden deneyin.",
        StatusCodes.Status409Conflict);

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
            // A refusal whose body was not kept did not finish anything: it is told as the refusal it was.
            if (IdempotentResponse.RefusalNotKept(existing))
            {
                await ApiProblems.WriteAsync(context,
                    new ServiceError("IDEMPOTENCY_REFUSAL_NOT_KEPT", "Bu istek daha önce reddedildi ama nedeni saklanmadı. Sayfayı yenileyip yeniden deneyin.", StatusCodes.Status409Conflict),
                    earlier);
                return;
            }
            // An empty 200 instead of the file it stood for would read as a result (an empty Excel): the work is done, its answer is gone.
            if (IdempotentResponse.BodyNotKept(existing))
            {
                await ApiProblems.WriteAsync(context,
                    new ServiceError("IDEMPOTENCY_RESPONSE_NOT_KEPT", "İşlem daha önce tamamlandı ama yanıtı saklanmadı. Sonucu görmek için sayfayı yenileyin.", StatusCodes.Status409Conflict),
                    earlier);
                return;
            }
            await IdempotentResponse.ReplayAsync(existing, context.Response, context.RequestAborted);
            return;
        }
        await ApiProblems.WriteAsync(context, KeyReused, earlier);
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
        try { await db.SaveChangesAsync(CancellationToken.None); }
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

    // Runs the endpoint into a buffer, settles the record from its answer and hands the answer on. While it runs, http.RequestAborted
    // is not the client's token (InlineExecutionBudget does the same for the budgeted endpoints): a browser that leaves neither cuts
    // a keyed write short nor empties its answer (the results write with that token), it asks for the answer again with the same key.
    // The server still bounds the work.
    private async Task RunAndCaptureAsync(HeldRequest held, TimeProvider timeProvider, ApiIdempotencyRecord record, bool secretResponse,
        JobErrorMask errorMask, MemoryStream requestBytes)
    {
        var context = held.Context;
        var clientBody = context.Response.Body;
        var clientAborted = context.RequestAborted;
        using var serverStop = new CancellationTokenSource(Timeout.InfiniteTimeSpan, timeProvider);
        // What ends keyed work besides itself: the API stopping (a deploy waits for it ShutdownGrace long), and, once nobody waits for
        // the answer, the end of the key's own lease (what is left of it), after which its record is settled as unknown anyway.
        var leaseEnds = record.ExpiresAt;
        var stopping = lifetime?.ApplicationStopping ?? CancellationToken.None;
        await using var onStopping = stopping.Register(() => serverStop.CancelAfter(ShutdownGrace));
        await using var onClientLeft = clientAborted.Register(() => { if (!stopping.IsCancellationRequested) serverStop.CancelAfter(LeftUntil(leaseEnds, timeProvider)); });
        await using var answer = new MemoryStream();
        context.Response.Body = answer;
        context.RequestAborted = serverStop.Token;
        context.Items[ClientAbortedItem] = clientAborted;
        var cutOff = false;
        try
        {
            await next(context);
            if (context.Response.StatusCode < 500) await CompleteAsync(held, record, answer, timeProvider.GetUtcNow(), secretResponse, errorMask, requestBytes);
            else await MarkUnknownAsync(held, record, timeProvider.GetUtcNow());
        }
        catch (BadHttpRequestException)
        {
            // The body or parameters could not be read, so the endpoint never ran: the key is released
            // for the corrected request instead of being held as an unknown outcome.
            await ForgetAsync(held, record);
            throw;
        }
        catch (OperationCanceledException) when (serverStop.IsCancellationRequested && !clientAborted.IsCancellationRequested)
        {
            await MarkUnknownAsync(held, record, timeProvider.GetUtcNow());
            cutOff = true;
        }
        catch
        {
            await MarkUnknownAsync(held, record, timeProvider.GetUtcNow());
            throw;
        }
        finally
        {
            context.Items.Remove(ClientAbortedItem);
            context.RequestAborted = clientAborted;
            context.Response.Body = clientBody;
        }
        if (cutOff)
        {
            context.Response.ContentLength = null;
            await ApiProblems.WriteAsync(context, "INLINE_BUDGET_EXHAUSTED", "Sunucu yeniden başlatılırken işlem yarıda kaldı; sonucu iş listesinden kontrol edin.", StatusCodes.Status503ServiceUnavailable);
            return;
        }
        // The record is settled by now: an answer that cannot be delivered is replayed to the next request with the key.
        answer.Position = 0;
        await answer.CopyToAsync(clientBody, clientAborted);
    }

    private static TimeSpan LeftUntil(DateTimeOffset end, TimeProvider timeProvider) => end - timeProvider.GetUtcNow() is var left && left > TimeSpan.Zero ? left : TimeSpan.Zero;

    // The IN_PROGRESS lease ends here; the answer is replayed for the full window from now on.
    private static async Task CompleteAsync(HeldRequest held, ApiIdempotencyRecord record, MemoryStream answer, DateTimeOffset now, bool secretResponse,
        JobErrorMask errorMask, MemoryStream requestBytes)
    {
        var (context, db, tenant) = held;
        string? body = null;
        var withhold = secretResponse && context.Response.StatusCode is >= 200 and < 300;
        if (!withhold && IdempotentResponse.IsStorableBody(context.Response.ContentType, answer.Length))
        {
            answer.Position = 0;
            using var reader = new StreamReader(answer, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
            body = await reader.ReadToEndAsync(CancellationToken.None);
            // A marketplace's refusal can quote the keys it was sent; the kept copy never holds one (72-2).
            if (IdempotentAnswerSecrets.MayQuote(context.Response.StatusCode, body))
            {
                var (connectionId, typed) = IdempotentAnswerSecrets.Of(record.RouteTemplate, requestBytes.ToArray());
                body = await errorMask.MaskedAnswerAsync(db, tenant.TenantId, connectionId, typed, body, CancellationToken.None);
            }
        }
        record.State = "COMPLETED";
        record.ExpiresAt = now.Add(ReplayWindow);
        IdempotentResponse.Capture(record, context.Response, body, bodyLeftOut: body is null && answer.Length > 0);
        // A refused request (4xx) may have changed tracked entities before it refused; only the idempotency
        // record is saved, so a "nothing was saved" answer stays true.
        if (context.Response.StatusCode >= 400)
            foreach (var entry in db.ChangeTracker.Entries().Where(entry => !ReferenceEquals(entry.Entity, record)).ToList())
                entry.State = EntityState.Detached;
        await ApiIdempotencyRecordSave.SaveAsync(db, record);
    }

    private async Task ForgetAsync(HeldRequest held, ApiIdempotencyRecord record)
    {
        held.Db.ChangeTracker.Clear();
        try
        {
            await RecordOf(held.Db.ApiIdempotencyRecords, held.Tenant.TenantId, record.Id).Where(x => x.State == "IN_PROGRESS").ExecuteDeleteAsync(CancellationToken.None);
        }
        // The expiry sweep turns a row that could not be removed into an unknown outcome later.
        catch (DbException exception) { LogUnsettled(exception, record); }
        catch (InvalidOperationException exception) { LogUnsettled(exception, record); }
    }

    // The endpoint may have left unsaved tracked changes behind while throwing: they are forgotten, so nothing later in the request
    // can commit the failed request's work. Only a record still running becomes unknown; a stored answer is never taken back.
    private async Task MarkUnknownAsync(HeldRequest held, ApiIdempotencyRecord record, DateTimeOffset now)
    {
        held.Db.ChangeTracker.Clear();
        var expiresAt = now.AddDays(7);
        try
        {
            await RecordOf(held.Db.ApiIdempotencyRecords, held.Tenant.TenantId, record.Id).Where(x => x.State == "IN_PROGRESS")
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.State, "UNKNOWN").SetProperty(x => x.ExpiresAt, expiresAt), CancellationToken.None);
        }
        // Preserve the endpoint's original response/exception. The row
        // remains IN_PROGRESS when this durable recovery marker itself
        // cannot be written and will be retried by the expiry sweep.
        catch (DbException exception) { LogUnsettled(exception, record); }
        catch (InvalidOperationException exception) { LogUnsettled(exception, record); }
    }

    // InvalidOperationException is EF's form of a dropped connection or a timeout, but also of a misused context: neither may take the
    // place of the endpoint's own error, and both leave a trace here.
    private void LogUnsettled(Exception exception, ApiIdempotencyRecord record) =>
        logger?.LogWarning(exception, "Idempotency record {RecordId} of {Route} could not be settled; it stays IN_PROGRESS until its lease ends.", record.Id, record.RouteTemplate);
}
