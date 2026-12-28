using System.Text.Json;
using System.Text.Json.Nodes;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// PlatformConnection.ReopenState. A connection that carries one and is still passive runs its connection test and nothing else.
public static class ReopenStates
{
    // Its connection test runs.
    public const string Testing = "TESTING";
    // The test did not pass: the connection stays passive until the owner makes it active himself.
    public const string Failed = "FAILED";
    // Active again; the send hold of the tenant waits for its first order read.
    public const string Reading = "READING";
}

// What the reopening of a tenant (TenantLifecycleService.ReopenAsync, TenantReopeningService) does with its jobs. Two rules:
//   - nothing that was waiting to be sent when the tenant was closed goes out by itself: the owner sends it again if he still wants it;
//   - as long as Tenant.SendHeldSince is set, no stock, price or product goes to any store of the tenant. The stock is shared, so what a
//     store not read yet has sold meanwhile must not be put on sale in another one.
internal static class TenantReopening
{
    internal const string InactiveSummary = "Bağlantı pasif olduğu için işlem çalıştırılmadı.";
    internal const string ResetSummary = "Çalışma alanı kapalıyken bekleyen sıfırlama iptal edildi; gerekiyorsa yeniden başlatın.";
    internal const string ReconcileSummary = "Çalışma alanı kapalıyken bekleyen kontrol iptal edildi; siparişler okununca yenisi başlar.";

    // On the payload of a delivery job whose link the reopening left unsent: until the owner sends that link himself, no automatic recovery does
    // (InvoiceDeliveryJobHygiene.StoppedByClosing).
    internal const string StoppedDeliveryMark = "stoppedByClosing";

    internal const string StaleCardCode = "PRODUCT_CREATE_BEFORE_CLOSING";
    internal const string StaleCardSummary = "Bu kart çalışma alanı kapatılmadan önce gönderilecekti; fiyatı ve stoğu eskimiş olabilir. Ürünler ekranından yeniden Yayınla ile gönderin.";

    // Held in the lease (JobLeaseService.TryLeaseAsync) and left out where waiting jobs are counted (QueueHealthService, LaneWaitMonitor).
    internal static readonly string[] HeldJobTypes =
    [
        MarketplaceJobTypes.PriceInventorySync, MarketplaceJobTypes.StockProjectionDispatch, MarketplaceJobTypes.StockReconciliation,
        MarketplaceJobTypes.ProductCreate, MarketplaceJobTypes.ProductUpdate, MarketplaceJobTypes.ProductArchive
    ];

    // The jobs a connection under reopening may run.
    internal static readonly string[] TestJobTypes = [.. PlatformProfile.ConnectionCodes.Select(ActiveIntegrationScope.ConnectionTestJob).Distinct(StringComparer.Ordinal)];

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    internal static IQueryable<Tenant> Locked(AppDbContext db, Guid tenantId) => db.Tenants.FromSql($"SELECT * FROM iam.tenants WHERE \"Id\" = {tenantId} FOR NO KEY UPDATE");

    // Locked, so a test or a passivation of the same store that runs now waits instead of failing the caller; changed through the tracker,
    // whose hooks tell the screens.
    internal static Task<List<PlatformConnection>> LockedConnectionsAsync(AppDbContext db, Guid tenantId, CancellationToken cancellationToken) =>
        db.PlatformConnections.FromSql($"SELECT * FROM integration.platform_connections WHERE \"TenantId\" = {tenantId} ORDER BY \"Id\" FOR NO KEY UPDATE").ToListAsync(cancellationToken);

    // The jobs that waited while the tenant was closed. A write that was not sent is stopped the way its run on a passive store stops it, so
    // the catch-up note counts it and Tekrar Gönder runs it. One that was sent and waits for its answer goes on: asking sends nothing.
    // A reset must not delete what it was not confirmed for, and a half-done stock check is replaced by the one that ends the hold.
    internal static async Task StopQueuedAsync(AppDbContext db, Guid tenantId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        string[] types = [.. JobTypeRegistry.WritingJobTypes, .. JobTypeRegistry.DestructiveJobTypes, MarketplaceJobTypes.StockReconciliation];
        var jobs = await db.IntegrationJobs.Where(job => job.TenantId == tenantId && types.Contains(job.JobType)
            && (job.Status == JobStatus.Pending || job.Status == JobStatus.RetryScheduled)).ToListAsync(cancellationToken);
        var unsent = await UnsentLinks.ReadAsync(db, tenantId, cancellationToken);
        var (stopped, cancelled) = (0, 0);
        foreach (var job in jobs)
        {
            if (JobTypeRegistry.IsDestructive(job.JobType) || job.JobType == MarketplaceJobTypes.StockReconciliation)
            {
                JobStateMachine.Cancel(db, job, now, TenantGate.ClosedCode, JobTypeRegistry.IsDestructive(job.JobType) ? ResetSummary : ReconcileSummary, JobEvent.None);
                cancelled++;
            }
            // Not a delivery that waits for one package's confirmation and would then send another's link: stopped, the recovery still reads that
            // confirmation (InvoiceDueScan.QueuePendingMarketplaceDeliveryRecovery).
            else if (AwaitsAnswer(job) && !await unsent.WouldSendAsync(job, cancellationToken)) StopAfterAnswer(job);
            else
            {
                JobStateMachine.Stop(job, now, ReactivationCatchUpPolicy.InactiveCode, InactiveSummary);
                stopped++;
            }
        }
        await HoldTriedLinksAsync(db, tenantId, jobs, unsent, now, cancellationToken);
        JobStateMachine.PublishBulk(db, tenantId, now, JobStatus.Blocked, stopped);
        JobStateMachine.PublishBulk(db, tenantId, now, JobStatus.Cancelled, cancelled);
        var runs = await db.FullStockReconcileRuns.Where(run => run.TenantId == tenantId && (run.Status == FullStockReconcilePolicy.Running || run.Status == FullStockReconcilePolicy.Paused))
            .ToListAsync(cancellationToken);
        foreach (var run in runs)
        {
            run.Status = FullStockReconcilePolicy.Cancelled;
            run.CompletedAt = run.UpdatedAt = now;
            run.BumpVersion();
        }
    }

    // Only what its own stored state says was sent, and has nothing left to send but a product update's next part (StopAfterAnswer). A payload
    // that cannot be read names no request. A delivery with an unclear outcome (DELIVERY_RESULT_UNKNOWN) and a cancellation the provider has
    // not confirmed are not among them: their next run may send again.
    internal static bool AwaitsAnswer(IntegrationJob job)
    {
        try
        {
            return job.JobType switch
            {
                MarketplaceJobTypes.PriceInventorySync => SentPriceStockJobs.AwaitsAnswer(job),
                MarketplaceJobTypes.ProductCreate => Read<ProductPublicationJobPayload>(job) is { ExternalOperationId.Length: > 0, SubmittedAt: not null } create && Polls(create.Phase),
                MarketplaceJobTypes.ProductUpdate => Read<ProductUpdateJobPayload>(job) is { } update
                    && (update.Phase is TrendyolUpdateGroups.DonePhase or TrendyolUpdateGroups.StoppedPhase || update is { ExternalOperationId.Length: > 0, SubmittedAt: not null } && Polls(update.Phase)),
                MarketplaceJobTypes.ProductArchive when SaleStatusJobService.Applies(job.PayloadJson) => Read<SaleStatusJobPayload>(job) is { } sale
                    && (sale.WrittenAt is not null ? (sale.Units ?? []).Any(unit => SaleStatusJobService.ToRead(sale, unit))
                        : sale.Units is { Count: > 0 } units && units.All(unit => unit.Result is not null && unit.Unsent is null)),
                MarketplaceJobTypes.ProductArchive => Read<ProductArchiveJobPayload>(job) is { ExternalOperationId.Length: > 0 },
                MarketplaceJobTypes.CommonLabel => Polls(Read<CommonLabelJobPayload>(job)?.Phase),
                InvoicingJobTypes.MarketplaceDelivery => job.LastErrorCode == "DELIVERY_REMOTE_PENDING",
                _ => false
            };
        }
        catch (JsonException) { return false; }
    }

    // The links that were tried before the closing and wait for an automatic try with no job of their own in the queue. A delivery the recovery
    // would send again (InvoiceDueScan.QueuePendingMarketplaceDeliveryRecovery) goes to the owner's review, as one whose tries are used up;
    // the job just stopped and the ended job a retry follows (InvoiceDeliveryAutoRetryPolicy.Need: any end while nothing was sent) get the
    // mark. One whose link was sent and only waits for its confirmation, or has it, goes on: reading it back sends nothing.
    private static async Task HoldTriedLinksAsync(AppDbContext db, Guid tenantId, List<IntegrationJob> waiting, UnsentLinks unsent, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await MarkUnsentDeliveriesAsync(db, tenantId, waiting, unsent, cancellationToken);
        var tried = await db.MarketplaceDeliveryStates.Where(state => state.TenantId == tenantId && TriedStates.Contains(state.Status))
            .Join(db.Invoices.Where(invoice => invoice.TenantId == tenantId && invoice.SequencePurpose == "SALE"
                && (invoice.Status == InvoiceStatus.MarketplacePending || invoice.Status == InvoiceStatus.MarketplaceFailed)), state => state.InvoiceId, invoice => invoice.Id, (state, invoice) => new { Invoice = invoice, state.PackageId })
            .ToListAsync(cancellationToken);
        foreach (var links in tried.GroupBy(link => link.Invoice))
        {
            var invoice = links.Key;
            // A job of this package that waited is stopped with its mark, or reads its answer first.
            var jobs = waiting.Where(job => job.JobDedupKey.StartsWith(InvoiceDeliveryJobHygiene.KeyPrefix(invoice.Id), StringComparison.Ordinal)).ToList();
            if (links.All(link => jobs.Any(job => link.PackageId is not { } package || InvoiceDeliveryRecoveryRules.DeliveryJobCoversPackage(job.PayloadJson, package)))) continue;
            ToReview(invoice, now);
        }
    }

    // The delivery states the automatic recovery sends again.
    private static readonly string[] ResentStates = ["REVOKED", "UNKNOWN", "RETRYABLE_FAILURE"];

    // Tried and not on the marketplace as far as the panel knows: those, and a send that broke off before its answer, which nothing takes up by itself.
    internal static readonly string[] TriedStates = [.. ResentStates, "STARTED"];

    internal static void ToReview(Invoice invoice, DateTimeOffset now)
    {
        InvoiceStatusTransition.Move(invoice, InvoiceStatus.ManualReview, InvoiceMarketplaceRetryPolicy.AutomaticRecoveryExhausted);
        InvoiceStatusTransition.SetDeliveryRetryNextAt(invoice, null);
        invoice.UpdatedAt = now;
        invoice.BumpVersion();
    }

    // The mark on every delivery job whose link has not reached the marketplace: the ones just stopped, and the last ended one of each link,
    // whatever its end. An invoice that waits for its adjustment or its cancellation is among them: a withdrawn return or a refused
    // cancellation makes its link due again (InvoiceAdjustmentTracking.LiftAdjustmentsAsync).
    private static async Task MarkUnsentDeliveriesAsync(AppDbContext db, Guid tenantId, List<IntegrationJob> waiting, UnsentLinks unsent, CancellationToken cancellationToken)
    {
        var ended = (await db.IntegrationJobs.AsNoTracking().Where(job => job.TenantId == tenantId && job.JobType == InvoicingJobTypes.MarketplaceDelivery
                && job.Status != JobStatus.Pending && job.Status != JobStatus.RetryScheduled && job.Status != JobStatus.Leased)
            .Select(job => new { job.Id, job.PayloadJson, job.CreatedAt }).ToListAsync(cancellationToken))
            .Select(job => (job.Id, job.CreatedAt, Target: InvoiceDeliveryRecoveryRules.DeliveryJobTarget(job.PayloadJson)))
            .Where(job => job.Target is { } target && unsent.IsUndelivered(target.InvoiceId));
        var last = new List<Guid>();
        foreach (var link in ended.GroupBy(job => job.Target))
            if (await unsent.ContainsAsync(link.Key!.Value, cancellationToken)) last.Add(link.MaxBy(job => job.CreatedAt).Id);
        foreach (var job in await db.IntegrationJobs.Where(job => job.TenantId == tenantId && last.Contains(job.Id)).ToListAsync(cancellationToken)) MarkStoppedDelivery(job);
        foreach (var job in waiting.Where(job => job.JobType == InvoicingJobTypes.MarketplaceDelivery && job.Status == JobStatus.Blocked))
            if (InvoiceDeliveryRecoveryRules.DeliveryJobTarget(job.PayloadJson) is null || await unsent.WouldSendAsync(job, cancellationToken)) MarkStoppedDelivery(job);
    }

    // Which links of the tenant's undelivered invoices have not reached the marketplace, by their delivery rows. A link: an invoice, of one
    // package or of all its packages (null).
    private sealed class UnsentLinks(AppDbContext db, Guid tenantId, HashSet<Guid> invoices, ILookup<Guid, (Guid? PackageId, string Status)> states)
    {
        private static readonly InvoiceStatus[] Undelivered = [InvoiceStatus.Accepted, InvoiceStatus.MarketplacePending, InvoiceStatus.MarketplaceFailed,
            InvoiceStatus.AdjustmentRequired, InvoiceStatus.CancellationPending, InvoiceStatus.CancellationRejected];

        public static async Task<UnsentLinks> ReadAsync(AppDbContext db, Guid tenantId, CancellationToken cancellationToken)
        {
            var invoices = (await db.Invoices.Where(invoice => invoice.TenantId == tenantId && Undelivered.Contains(invoice.Status)).Select(invoice => invoice.Id).ToListAsync(cancellationToken)).ToHashSet();
            var states = await db.MarketplaceDeliveryStates.Where(state => state.TenantId == tenantId).Join(db.Invoices.Where(invoice => invoice.TenantId == tenantId && Undelivered.Contains(invoice.Status)),
                state => state.InvoiceId, invoice => invoice.Id, (state, invoice) => new { state.InvoiceId, state.PackageId, state.Status }).ToListAsync(cancellationToken);
            return new(db, tenantId, invoices, states.ToLookup(state => state.InvoiceId, state => (state.PackageId, state.Status)));
        }

        public bool IsUndelivered(Guid invoiceId) => invoices.Contains(invoiceId);

        // Whether this is a delivery job with a link still to send; one whose payload names no invoice sends nothing.
        public async Task<bool> WouldSendAsync(IntegrationJob job, CancellationToken cancellationToken) => job.JobType == InvoicingJobTypes.MarketplaceDelivery
            && InvoiceDeliveryRecoveryRules.DeliveryJobTarget(job.PayloadJson) is { } link && await ContainsAsync(link, cancellationToken);

        public async Task<bool> ContainsAsync((Guid InvoiceId, Guid? PackageId) link, CancellationToken cancellationToken)
        {
            var own = states[link.InvoiceId].Where(state => link.PackageId is not { } package || state.PackageId is null || state.PackageId == package).ToList();
            return own.Count == 0 || own.Any(state => state.Status is not ("CONFIRMED" or "CONFIRMATION_RETRYABLE"))
                || link.PackageId is null && await InvoiceDeliveryRecoveryRules.MissesTargetAsync(db, tenantId, link.InvoiceId, [.. own.Select(state => state.PackageId)], cancellationToken);
        }
    }

    // The owner cancels a delivery job the reopening stopped: it stays unsent (the mark), and a link that was tried before, or broken off in
    // its send, goes to his review, from where he can still send it; as MarketplacePending no button would take it
    // (InvoiceDeliveryAutoRetryPolicy.Need). So does an invoice whose other packages were tried and this one never was. Not while a later
    // delivery job of the same link runs or has taken it over: that one settles it.
    internal static async Task ReviewCancelledDeliveryAsync(AppDbContext db, IntegrationJob job, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (job.JobType != InvoicingJobTypes.MarketplaceDelivery || !job.PayloadJson.Contains(StoppedDeliveryMark, StringComparison.Ordinal)
            || InvoiceDeliveryRecoveryRules.DeliveryJobTarget(job.PayloadJson) is not { } target) return;
        var invoice = await db.Invoices.SingleOrDefaultAsync(x => x.TenantId == job.TenantId && x.Id == target.InvoiceId && x.Status == InvoiceStatus.MarketplacePending, cancellationToken);
        if (invoice is null || await InvoiceDeliveryJobHygiene.OpenJobCoversAsync(db, job.TenantId, invoice.Id, target.PackageId, cancellationToken)
            || !(await InvoiceDeliveryJobHygiene.StoppedByClosingAsync(db, job.TenantId, invoice.Id, cancellationToken))[invoice.Id].Any(stopped => stopped is null || stopped == target.PackageId)) return;
        var states = await db.MarketplaceDeliveryStates.AsNoTracking().Where(state => state.TenantId == job.TenantId && state.InvoiceId == invoice.Id)
            .Select(state => new { state.PackageId, state.Status }).ToListAsync(cancellationToken);
        if (states.Any(state => TriedStates.Contains(state.Status))
            || states.Count > 0 && await InvoiceDeliveryRecoveryRules.MissesTargetAsync(db, job.TenantId, invoice.Id, [.. states.Select(state => state.PackageId)], cancellationToken))
            ToReview(invoice, now);
    }

    // Whether a tried link of this invoice was unsent when its tenant was closed and nobody has sent it since: when the invoice becomes
    // deliverable again, the owner decides. By the states themselves, which outlive the marked jobs (JobRetentionService).
    internal static async Task<bool> LeftUnsentAsync(AppDbContext db, Invoice invoice, DateTimeOffset firstStateChange, CancellationToken cancellationToken)
    {
        if (await db.Tenants.AsNoTracking().Where(tenant => tenant.Id == invoice.TenantId).Select(tenant => tenant.ClosedAt).SingleOrDefaultAsync(cancellationToken) is not { } closedAt) return false;
        if ((await InvoiceDeliveryJobHygiene.StoppedByClosingAsync(db, invoice.TenantId, invoice.Id, cancellationToken))[invoice.Id].Any()) return true;
        var prefix = InvoiceDeliveryJobHygiene.KeyPrefix(invoice.Id);
        return firstStateChange <= closedAt && !await db.IntegrationJobs.AnyAsync(job => job.TenantId == invoice.TenantId && job.JobType == InvoicingJobTypes.MarketplaceDelivery
            && job.JobDedupKey.StartsWith(prefix)
            // Queued since, or an older job he sent again (Tekrar Gönder keeps its row).
            && (job.CreatedAt > closedAt || db.JobAttempts.Any(attempt => attempt.TenantId == job.TenantId && attempt.JobId == job.Id && attempt.StartedAt > closedAt)), cancellationToken);
    }

    private static void MarkStoppedDelivery(IntegrationJob job) => Mark(job, payload => payload[StoppedDeliveryMark] = true);

    internal static void ClearStoppedDelivery(IntegrationJob job)
    {
        if (job.JobType == InvoicingJobTypes.MarketplaceDelivery && job.PayloadJson.Contains(StoppedDeliveryMark, StringComparison.Ordinal)) Mark(job, payload => payload.Remove(StoppedDeliveryMark));
    }

    // A payload that cannot be read names no invoice; its job is left as it is.
    private static void Mark(IntegrationJob job, Action<JsonObject> change)
    {
        JsonObject? payload;
        try { payload = JsonNode.Parse(job.PayloadJson) as JsonObject; }
        catch (JsonException) { return; }
        if (payload is null) return;
        change(payload);
        job.PayloadJson = payload.ToJsonString();
        job.PayloadHash = IntegrationJobFactory.PayloadHash(job.PayloadJson);
        job.BumpVersion();
    }

    // A product update goes in parts, each sent after the answer to the one before: the parts still to come were written before the closing.
    private static void StopAfterAnswer(IntegrationJob job)
    {
        if (job.JobType != MarketplaceJobTypes.ProductUpdate || Read<ProductUpdateJobPayload>(job) is not { } payload) return;
        job.PayloadJson = JsonSerializer.Serialize(payload with { StopAfterAnswer = true });
        job.PayloadHash = IntegrationJobFactory.PayloadHash(job.PayloadJson);
        job.BumpVersion();
    }

    // Such an update at its next part: the result that stops it, null for every other one. Once: Tekrar Gönder sends this part and the rest.
    internal static JobExecutionResult? StopBeforeNextPart(IntegrationJob job, ProductUpdateJobPayload payload)
    {
        if (!payload.StopAfterAnswer) return null;
        job.PayloadJson = JsonSerializer.Serialize(payload with { StopAfterAnswer = false });
        job.PayloadHash = IntegrationJobFactory.PayloadHash(job.PayloadJson);
        return JobExecutionResult.Blocked(ReactivationCatchUpPolicy.InactiveCode, "Çalışma alanı kapatıldığında güncellemenin kalan bölümü gönderilmemişti; kendiliğinden gönderilmedi.");
    }

    private static T? Read<T>(IntegrationJob job) where T : class => JsonSerializer.Deserialize<T>(job.PayloadJson, JsonOptions);

    private static bool Polls(string? phase) => phase?.Trim().StartsWith("POLL", StringComparison.OrdinalIgnoreCase) == true;

    // A store the owner activates himself joins the hold that runs, or starts one again. The tenant's row stays locked until its transaction
    // ends, so a release that runs now either sees the store or is over before the new hold begins.
    internal static Task HoldAsync(AppDbContext db, Guid tenantId, DateTimeOffset now, CancellationToken cancellationToken) =>
        db.Tenants.Where(tenant => tenant.Id == tenantId).ExecuteUpdateAsync(set => set
            .SetProperty(tenant => tenant.SendHeldSince, tenant => tenant.SendHeldSince ?? now).SetProperty(tenant => tenant.UpdatedAt, now).SetProperty(tenant => tenant.Version, tenant => tenant.Version + 1), cancellationToken);

    // Whether a store that is activated or changed now is one the reopening of its tenant deals with: under it, left passive by it, or passive
    // since before the closing while the sends are held.
    internal static async Task<bool> ConcernsAsync(AppDbContext db, PlatformConnection connection, CancellationToken cancellationToken) =>
        connection.ReopenState is not null || await db.Tenants.AnyAsync(tenant => tenant.Id == connection.TenantId && tenant.SendHeldSince != null, cancellationToken);

    // Whether the answer to a request has been waited for longer than it may take. The time nobody could ask for it, from the closing of the
    // tenant to the end of the hold after the reopening, does not count; read only once the window looks passed.
    internal static async Task<bool> WaitIsOverAsync(AppDbContext db, Guid tenantId, DateTimeOffset startedAt, TimeSpan window, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (now - startedAt <= window) return false;
        var tenant = await db.Tenants.AsNoTracking().Where(x => x.Id == tenantId).Select(x => new { x.ClosedAt, x.SendHeldSince, x.SendReleasedAt }).SingleOrDefaultAsync(cancellationToken);
        if (tenant?.ClosedAt is not { } closedAt) return true;
        var askedAgainAt = tenant.SendHeldSince is null ? tenant.SendReleasedAt ?? closedAt : now;
        var from = startedAt > closedAt ? startedAt : closedAt;
        return now - startedAt - (askedAgainAt > from ? askedAgainAt - from : TimeSpan.Zero) > window;
    }

    // A passive store that only its tenant's closing made passive, and that is on its way back: what is queued for it waits for it.
    internal static string? StatusToComeBackTo(PlatformConnection connection) =>
        connection.Status == ConnectionStatus.Disabled && connection.ReopenState != ReopenStates.Failed && connection.StatusBeforeTenantClose is { } before ? before : connection.Status;
}
