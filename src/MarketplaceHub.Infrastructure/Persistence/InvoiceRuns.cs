using System.Runtime.CompilerServices;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The invoice runs (InvoiceRunPolicy): noting the invoices of one press of the owner, reading where each stands and ending the run
// with its one notice. Everything is read from the stored invoice; nothing here writes an invoice, a job or a delivery. A run ends
// exactly once: its row is locked while it is settled, and the notice key is unique.
internal static class InvoiceRuns
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] ChainJobTypes =
        [InvoicingJobTypes.InvoiceSubmit, InvoicingJobTypes.InvoiceReconcile, InvoicingJobTypes.InvoiceDocumentFetch, InvoicingJobTypes.MarketplaceDelivery];

    private sealed record ItemCommand(bool DeliveryOnly);
    // The invoice's problem notices as the run began: a later difference means the bell told its end already (InvoiceProblemNotices).
    private sealed record ItemSnapshot(IReadOnlyList<string> ProblemNotices);

    public static async Task<Guid?> StartAsync(AppDbContext db, Guid tenantId, Guid userId, IReadOnlyList<InvoiceRunStart> invoices, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var starts = invoices.DistinctBy(start => start.InvoiceId).ToDictionary(start => start.InvoiceId);
        var ids = starts.Keys.ToArray();
        var jobIds = starts.Values.Select(start => (Guid?)start.JobId).ToArray();
        // A press answered twice (the same key, the same job) is one run.
        var noted = await db.Set<BackgroundRunItem>().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.SubjectType == InvoiceRunPolicy.SubjectType && ids.Contains(x.SubjectId) && jobIds.Contains(x.JobId))
            .Select(x => x.SubjectId).ToListAsync(cancellationToken);
        var subjects = (await (from invoice in db.Invoices.AsNoTracking()
                               join order in db.Orders.AsNoTracking() on new { invoice.TenantId, Id = invoice.OrderId } equals new { order.TenantId, order.Id }
                               join connection in db.PlatformConnections.AsNoTracking() on new { order.TenantId, Id = order.ConnectionId } equals new { connection.TenantId, connection.Id }
                               where invoice.TenantId == tenantId && ids.Contains(invoice.Id)
                               select new { invoice.Id, order.OrderNumber, connection.PlatformCode }).ToListAsync(cancellationToken))
            .Where(x => !noted.Contains(x.Id)).OrderBy(x => x.Id).ToList();
        if (subjects.Count == 0) return null;
        var deliveryOnly = subjects.All(x => starts[x.Id].DeliveryOnly);
        var run = new BackgroundRun
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ActorUserId = userId,
            Kind = deliveryOnly ? InvoiceRunPolicy.Delivery : InvoiceRunPolicy.Issue,
            Title = InvoiceRunPolicy.Title(deliveryOnly, subjects.Count),
            Status = BackgroundRunStatuses.Running,
            Total = subjects.Count,
            CreatedAt = now
        };
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        db.Set<BackgroundRun>().Add(run);
        await db.SaveChangesAsync(cancellationToken);
        var written = 0;
        foreach (var subject in subjects)
        {
            var command = JsonSerializer.Serialize(new ItemCommand(starts[subject.Id].DeliveryOnly), Json);
            var snapshot = JsonSerializer.Serialize(new ItemSnapshot(await ProblemNoticesAsync(db, tenantId, subject.Id, cancellationToken)), Json);
            // An invoice that is still followed by an earlier press stays with that run (the open-subject index).
            var insert = FormattableStringFactory.Create(
                """
                INSERT INTO ops.background_run_items ("Id", "TenantId", "RunId", "SubjectType", "SubjectId", "Label", "PlatformCode", "CommandJson", "SnapshotJson", "Attempt", "JobId", "Status", "CreatedAt", "Version")
                VALUES ({0}, {1}, {2}, {3}, {4}, {5}, {6}, {7}, {8}, 0, {9}, {10}, {11}, 1)
                ON CONFLICT ("TenantId", "SubjectType", "SubjectId") WHERE
                """ + " " + BackgroundRunItemStatuses.OpenSqlFilter + " DO NOTHING",
                Guid.CreateVersion7(), tenantId, run.Id, InvoiceRunPolicy.SubjectType, subject.Id, Clip(subject.OrderNumber.Trim(), 120), subject.PlatformCode,
                command, snapshot, starts[subject.Id].JobId, BackgroundRunItemStatuses.Running, now);
            written += await db.Database.ExecuteSqlInterpolatedAsync(insert, cancellationToken);
        }
        if (written == 0) return null;
        if (written != run.Total)
        {
            run.Total = written;
            run.Title = InvoiceRunPolicy.Title(deliveryOnly, written);
            run.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return run.Id;
    }

    /// <summary>Where the invoices of the items stand now (InvoiceRunPolicy.Read), by item.</summary>
    public static async Task<IReadOnlyDictionary<Guid, InvoiceRunState>> StatesAsync(AppDbContext db, Guid tenantId, IReadOnlyList<BackgroundRunItem> items, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (items.Count == 0) return new Dictionary<Guid, InvoiceRunState>();
        var ids = items.Select(item => item.SubjectId).ToArray();
        // The jobs first: a job that ends between the two reads leaves an invoice already moved on, never a stop that is none.
        var payloads = await db.IntegrationJobs.AsNoTracking()
            .Where(job => job.TenantId == tenantId && ChainJobTypes.Contains(job.JobType)
                && (job.Status == JobStatus.Pending || job.Status == JobStatus.Leased || job.Status == JobStatus.RetryScheduled))
            .Select(job => job.PayloadJson).ToListAsync(cancellationToken);
        var waiting = payloads.Select(InvoiceOf).OfType<Guid>().ToHashSet();
        var invoices = await db.Invoices.AsNoTracking().Where(invoice => invoice.TenantId == tenantId && ids.Contains(invoice.Id))
            .Select(invoice => new
            {
                invoice.Id,
                invoice.Status,
                invoice.LastErrorCode,
                invoice.ExternalReference,
                invoice.DeliveryRetryAttempts,
                invoice.DeliveryRetryNextAt,
                invoice.UpdatedAt,
                MayHaveIssued = db.InvoiceSubmissionAttempts.Where(InvoiceBillingRules.MayHaveIssued).Any(attempt => attempt.TenantId == tenantId && attempt.InvoiceId == invoice.Id)
            }).ToDictionaryAsync(invoice => invoice.Id, cancellationToken);
        return items.ToDictionary(item => item.Id, item =>
        {
            if (!invoices.TryGetValue(item.SubjectId, out var invoice)) return InvoiceRunState.ResultUnknown;
            var problem = InvoiceProblemNotices.StateOf(invoice.Status, invoice.LastErrorCode, invoice.ExternalReference, invoice.DeliveryRetryAttempts, invoice.DeliveryRetryNextAt, invoice.MayHaveIssued);
            return InvoiceRunPolicy.Read(invoice.Status, invoice.LastErrorCode, problem, waiting.Contains(invoice.Id), item.CreatedAt, invoice.UpdatedAt, now);
        });
    }

    /// <summary>Closes the items whose invoice ended; with the last one the run ends and its notice is written, in one transaction. True when something changed.</summary>
    public static async Task<bool> SettleAsync(AppDbContext db, Guid tenantId, Guid runId, DateTimeOffset now, CancellationToken cancellationToken, bool answered = false)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var run = (await db.Set<BackgroundRun>().FromSqlInterpolated($"""SELECT * FROM ops.background_runs WHERE "TenantId" = {tenantId} AND "Id" = {runId} FOR UPDATE""")
            .ToListAsync(cancellationToken)).SingleOrDefault();
        if (run is null || run.Status != BackgroundRunStatuses.Running || !InvoiceRunPolicy.IsKind(run.Kind)) return false;
        var items = await db.Set<BackgroundRunItem>().Where(x => x.TenantId == tenantId && x.RunId == runId).OrderBy(x => x.Id).ToListAsync(cancellationToken);
        var open = items.Where(item => BackgroundRunItemStatuses.IsOpen(item.Status)).ToList();
        var states = await StatesAsync(db, tenantId, open, now, cancellationToken);
        var changed = false;
        foreach (var item in open)
        {
            var state = states[item.Id];
            if (!InvoiceRunPolicy.HasEnded(state)) continue;
            item.Status = InvoiceRunPolicy.ItemStatus(state);
            item.ErrorCode = state == InvoiceRunState.Delivered ? null : state.ToString();
            item.Message = InvoiceRunPolicy.ItemMessage(state);
            item.CompletedAt = now;
            item.BumpVersion();
            changed = true;
        }
        var ended = items.All(item => !BackgroundRunItemStatuses.IsOpen(item.Status));
        if (!changed && !ended) return false;
        if (ended)
        {
            run.Status = BackgroundRunStatuses.Completed;
            run.CompletedAt = now;
            run.BumpVersion();
        }
        await db.SaveChangesAsync(cancellationToken);
        if (ended && await EndNoticeAsync(db, run, items, answered, now, cancellationToken) is { } notice)
            await ServerNotices.WriteAsync(db, notice, ServerNotices.Repeat.Keep, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private static async Task<ServerNotices.Notice?> EndNoticeAsync(AppDbContext db, BackgroundRun run, IReadOnlyList<BackgroundRunItem> items, bool answered, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var deliveryOnly = run.Kind == InvoiceRunPolicy.Delivery;
        var told = items.Select(item => new InvoiceRunNoticeText.Item(item.Label, MarketplaceDisplayNames.Of(item.PlatformCode, "Pazaryeri"), StateOf(item))).ToList();
        var single = items.Count == 1 ? items[0] : null;
        var notice = single is null ? InvoiceRunNoticeText.ForMany(told, deliveryOnly)
            : InvoiceRunNoticeText.ForOne(told[0], deliveryOnly, await ProblemToldSinceAsync(db, single, cancellationToken), answered);
        if (notice is null) return null;
        var subjects = items.OrderBy(item => item.Status == BackgroundRunItemStatuses.Succeeded ? 1 : 0).Take(BackgroundRunPolicy.NoticeNamedItems).Select(item => new
        {
            kind = "invoice",
            id = item.SubjectId,
            label = $"#{item.Label}",
            href = InvoiceProblemNoticePolicy.Href(item.Label),
            result = item.Status == BackgroundRunItemStatuses.Succeeded ? "success" : item.Status == BackgroundRunItemStatuses.Failed ? "error" : "skipped",
            reason = item.Message
        }).ToList();
        const string operation = "Fatura kesme";
        var payload = single is null ? JsonSerializer.Serialize(new { operation, runId = run.Id, items = subjects }, Json)
            : JsonSerializer.Serialize(new { operation, runId = run.Id, subject = new { subjects[0].kind, subjects[0].id, subjects[0].label, subjects[0].href } }, Json);
        var platforms = items.Select(item => item.PlatformCode).Distinct(StringComparer.Ordinal).ToList();
        return new ServerNotices.Notice(run.TenantId, BackgroundRunPolicy.NoticeKey(run.Id), notice.Severity, "INVOICE", notice.Title, notice.Message,
            single is null ? "/invoices?tab=ALL" : subjects[0].href, single is null ? "Faturalara Git" : InvoiceProblemNoticePolicy.ActionLabel,
            platforms.Count == 1 ? platforms[0] : null, Count: items.Count, Payload: payload, At: now);
    }

    private static InvoiceRunState StateOf(BackgroundRunItem item) =>
        item.Status == BackgroundRunItemStatuses.Succeeded ? InvoiceRunState.Delivered
        : Enum.TryParse<InvoiceRunState>(item.ErrorCode, out var state) ? state : InvoiceRunState.ResultUnknown;

    private static async Task<bool> ProblemToldSinceAsync(AppDbContext db, BackgroundRunItem item, CancellationToken cancellationToken)
    {
        var before = JsonSerializer.Deserialize<ItemSnapshot>(item.SnapshotJson, Json)?.ProblemNotices ?? [];
        return !before.SequenceEqual(await ProblemNoticesAsync(db, item.TenantId, item.SubjectId, cancellationToken), StringComparer.Ordinal);
    }

    private static async Task<List<string>> ProblemNoticesAsync(AppDbContext db, Guid tenantId, Guid invoiceId, CancellationToken cancellationToken)
    {
        var prefix = $"{InvoiceProblemNoticePolicy.KeyPrefix}{invoiceId:N}:";
        return [.. (await db.PanelNotifications.AsNoTracking().Where(x => x.TenantId == tenantId && x.UserId == null && x.ClientKey.StartsWith(prefix))
            .Select(x => new { x.ClientKey, x.Severity }).ToListAsync(cancellationToken)).Select(x => $"{x.ClientKey} {x.Severity}").Order(StringComparer.Ordinal)];
    }

    /// <summary>The invoice a chain job's payload names.</summary>
    public static Guid? InvoiceOf(string payloadJson)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("invoiceId", out var id)
                && id.ValueKind == JsonValueKind.String && id.TryGetGuid(out var invoiceId) ? invoiceId : null;
        }
        catch (JsonException) { return null; }
    }

    private static string Clip(string text, int length) => text.Length <= length ? text : text[..length];
}
