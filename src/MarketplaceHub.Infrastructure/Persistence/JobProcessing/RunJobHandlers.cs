using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Persistence;

// ISLEYICI-9 stage 4 (16 Nov 2026): a job family that runs inside the processor's run. Unlike a public IJobHandler (the
// question and finance handlers, which keep their own JobOutcome telemetry), a run handler works on the processor's
// JobRunContext and its run services (JobRunServices): the execution lock, the read recorder and every counter stay
// the processor's, its exceptions reach the processor's own catch blocks, and the processor still records the
// telemetry, the read progress and the read records exactly where it did when the processor ran the method itself.
// The processor makes each handler from its own ports and AppDbContext and looks it up in its one dispatch table
// (JobRoutes). Every handler answers with a JobExecutionResult that carries its code and summary (ARC-006).
internal interface IRunJobHandler
{
    // The job types this handler runs.
    IReadOnlyCollection<string> JobTypes { get; }
}

// A run handler: answers with a result the processor records as it records any direct result.
internal interface IRunDirectJobHandler : IRunJobHandler
{
    Task<JobExecutionResult> HandleDirectAsync(JobRequest request, JobRunContext run, CancellationToken cancellationToken);
}

// A handler whose types run another way on a Trendyol store (a windowed or sliced path): the dispatch table sends a Trendyol
// connection's job to HandleTrendyolAsync and every other store's to HandleDirectAsync.
internal interface IRunTrendyolJobHandler : IRunDirectJobHandler
{
    Task<JobExecutionResult> HandleTrendyolAsync(JobRequest request, JobRunContext run, CancellationToken cancellationToken);
}

// ARC-006: the result of a service method that still answers done / not done. Every refusal such a method can name throws
// its own result (KUYRUK-9, J1); a "not done" without one ends as it did on the bool path: Blocked F3_JOB_REJECTED, the job
// type named (MarketplaceJobProcessor.GenericRefusal).
internal static class RunOutcome
{
    public static async Task<JobExecutionResult> Of(Task<bool> done, string jobType) =>
        await done ? JobExecutionResult.Success() : MarketplaceJobProcessor.GenericRefusal(jobType);
}

// The order reads (OrderReadService): new orders (ORDERS_HOT, no baseline), the order history (ORDERS_RECOVERY, baseline
// allowed), the open-order scans and the order reconciliation; Trendyol's windowed reconciliation is its own path.
internal sealed class OrderReadRunHandler(Func<JobRunContext, JobRunServices> services) : IRunTrendyolJobHandler
{
    public static readonly IReadOnlyCollection<string> SyncTypes = [MarketplaceJobTypes.OrderSync, MarketplaceJobTypes.ShopifyOrderSync,
        MarketplaceJobTypes.HepsiburadaOrderSync, MarketplaceJobTypes.N11OrderSync, MarketplaceJobTypes.PazaramaOrderSync,
        MarketplaceJobTypes.PttAvmOrderSync];
    public static readonly IReadOnlyCollection<string> RecoveryTypes = [MarketplaceJobTypes.OrderRecoverySync,
        MarketplaceJobTypes.ShopifyOrderRecoverySync, MarketplaceJobTypes.HepsiburadaOrderRecoverySync, MarketplaceJobTypes.N11OrderRecoverySync,
        MarketplaceJobTypes.PazaramaOrderRecoverySync, MarketplaceJobTypes.PttAvmOrderRecoverySync];
    public static readonly IReadOnlyCollection<string> StatusTypes = [MarketplaceJobTypes.OrderStatusSync,
        MarketplaceJobTypes.ShopifyOrderStatusSync, MarketplaceJobTypes.HepsiburadaOrderStatusSync, MarketplaceJobTypes.PazaramaOrderStatusSync,
        MarketplaceJobTypes.PttAvmOrderStatusSync];
    public static readonly IReadOnlyCollection<string> ReconciliationTypes = [MarketplaceJobTypes.OrderReconciliation, MarketplaceJobTypes.ShopifyOrderReconciliation];
    public static readonly IReadOnlyCollection<string> Types = [.. SyncTypes, .. RecoveryTypes, .. StatusTypes, .. ReconciliationTypes];

    public IReadOnlyCollection<string> JobTypes => Types;

    public Task<JobExecutionResult> HandleDirectAsync(JobRequest request, JobRunContext run, CancellationToken cancellationToken) =>
        RunOutcome.Of(Read(request, run, cancellationToken), request.JobType);

    private Task<bool> Read(JobRequest request, JobRunContext run, CancellationToken cancellationToken)
    {
        var reads = services(run).OrderRead;
        if (SyncTypes.Contains(request.JobType))
            return reads.SyncOrdersAndMatchLines(request.TenantId, request.ConnectionId, request.PayloadJson, request.CorrelationId, "ORDERS_HOT", allowBaseline: false, cancellationToken);
        if (RecoveryTypes.Contains(request.JobType))
            return reads.SyncOrdersAndMatchLines(request.TenantId, request.ConnectionId, request.PayloadJson, request.CorrelationId, "ORDERS_RECOVERY", allowBaseline: true, cancellationToken);
        if (StatusTypes.Contains(request.JobType))
            return reads.SyncOpenOrders(request.TenantId, request.ConnectionId, request.CorrelationId, cancellationToken);
        if (ReconciliationTypes.Contains(request.JobType))
            return reads.ReconcileOrders(request.TenantId, request.ConnectionId, request.PayloadJson, request.CorrelationId, cancellationToken);
        throw new InvalidOperationException($"{request.JobType} is not an order read.");
    }

    // Trendyol's order reconciliation by windows (the table sends only Trendyol connections here).
    public Task<JobExecutionResult> HandleTrendyolAsync(JobRequest request, JobRunContext run, CancellationToken cancellationToken) =>
        services(run).OrderRead.ReconcileTrendyolOrderWindows(request.TenantId, request.ConnectionId, request.PayloadJson, request.CorrelationId, cancellationToken);
}

// The order invoice checks (InvoiceReconciliationService). Trendyol's is its own path: a run stopped at its slice budget
// with orders left continues shortly; the others succeed or end with their total failure.
internal sealed class OrderInvoiceReconciliationRunHandler(Func<JobRunContext, JobRunServices> services) : IRunTrendyolJobHandler
{
    public static readonly IReadOnlyCollection<string> Types = [MarketplaceJobTypes.OrderInvoiceReconciliation, MarketplaceJobTypes.ShopifyOrderInvoiceReconciliation, MarketplaceJobTypes.HepsiburadaOrderInvoiceReconciliation];

    public IReadOnlyCollection<string> JobTypes => Types;

    public Task<JobExecutionResult> HandleDirectAsync(JobRequest request, JobRunContext run, CancellationToken cancellationToken) =>
        RunOutcome.Of(Reconcile(request, run, cancellationToken), request.JobType);

    // A run with orders whose read failed is recorded on the order issues and the connection's summary issue (InvoiceCheckRun).
    private async Task<bool> Reconcile(JobRequest request, JobRunContext run, CancellationToken cancellationToken)
    {
        var outcome = await services(run).InvoiceReconciliation.ReconcileOrderInvoices(request.TenantId, request.ConnectionId, request.PayloadJson, request.CorrelationId, request.JobId, cancellationToken);
        if (outcome.TotalFailure) throw new JobProcessingException(outcome.TotalFailureResult());
        return true;
    }

    // Trendyol's invoice check (the table sends only Trendyol connections here). A partial run succeeds with its note; a slice
    // stopped at its budget continues as before.
    public async Task<JobExecutionResult> HandleTrendyolAsync(JobRequest request, JobRunContext run, CancellationToken cancellationToken)
    {
        var outcome = await services(run).InvoiceReconciliation.ReconcileOrderInvoices(request.TenantId, request.ConnectionId, request.PayloadJson, request.CorrelationId, request.JobId, cancellationToken);
        if (outcome.TotalFailure) return outcome.TotalFailureResult();
        if (outcome.Unfinished) return JobExecutionResult.Continue("Fatura kontrolü kaldığı siparişten birkaç saniye içinde devam edecek.");
        return outcome.Partial ? outcome.PartialResult() : JobExecutionResult.Success();
    }
}

// Trendyol's cargo-info check (OrderReadService.ReconcileTrendyolCargoInfo); another store's job ends in the dispatch
// table with its "not applicable" note before it gets here.
internal sealed class TrendyolCargoInfoRunHandler(Func<JobRunContext, JobRunServices> services) : IRunDirectJobHandler
{
    public static readonly IReadOnlyCollection<string> Types = [MarketplaceJobTypes.TrendyolOrderCargoInfoReconciliation];

    public IReadOnlyCollection<string> JobTypes => Types;

    public Task<JobExecutionResult> HandleDirectAsync(JobRequest request, JobRunContext run, CancellationToken cancellationToken) =>
        RunOutcome.Of(services(run).OrderRead.ReconcileTrendyolCargoInfo(request.TenantId, request.ConnectionId, request.CorrelationId, cancellationToken), request.JobType);
}

// The listing verification scan and the single-code lookups it queues (ListingVerificationService); both answer with a
// result of their own (a slice that continues, a note), so they run on the direct path only.
internal sealed class ListingVerificationRunHandler(Func<JobRunContext, JobRunServices> services) : IRunDirectJobHandler
{
    public static readonly IReadOnlyCollection<string> Types = [MarketplaceJobTypes.ListingVerify, MarketplaceJobTypes.ListingLookup];

    public IReadOnlyCollection<string> JobTypes => Types;

    public Task<JobExecutionResult> HandleDirectAsync(JobRequest request, JobRunContext run, CancellationToken cancellationToken) => request.JobType switch
    {
        MarketplaceJobTypes.ListingVerify => services(run).ListingVerification.VerifyListings(request.TenantId, request.ConnectionId, request.CorrelationId, request.JobId, cancellationToken),
        MarketplaceJobTypes.ListingLookup => services(run).ListingVerification.RunListingLookups(request.TenantId, request.ConnectionId, request.CorrelationId, request.JobId, cancellationToken),
        _ => throw new InvalidOperationException($"{request.JobType} is not a listing verification.")
    };
}

// The marketplace comparison the owner starts (MarketplaceComparisonJob): a slice that continues or the run's summary.
internal sealed class MarketplaceComparisonRunHandler(Func<JobRunContext, JobRunServices> services) : IRunDirectJobHandler
{
    public static readonly IReadOnlyCollection<string> Types = [MarketplaceJobTypes.MarketplaceComparison];

    public IReadOnlyCollection<string> JobTypes => Types;

    public Task<JobExecutionResult> HandleDirectAsync(JobRequest request, JobRunContext run, CancellationToken cancellationToken) =>
        services(run).MarketplaceComparison.RunAsync(request.TenantId, request.ConnectionId, request.PayloadJson, request.JobId, request.CorrelationId, cancellationToken);
}

// The check of an unclear marketplace answer (ExternalEffectReconcileService); its result names a wait or a slice of its own.
internal sealed class ExternalEffectReconcileRunHandler(Func<JobRunContext, JobRunServices> services) : IRunDirectJobHandler
{
    public static readonly IReadOnlyCollection<string> Types = [MarketplaceJobTypes.ExternalEffectReconcile];

    public IReadOnlyCollection<string> JobTypes => Types;

    public Task<JobExecutionResult> HandleDirectAsync(JobRequest request, JobRunContext run, CancellationToken cancellationToken) =>
        services(run).ExternalEffectReconcile.ReconcileExternalEffect(request.TenantId, request.ConnectionId, request.PayloadJson, request.CorrelationId, cancellationToken);
}

// The package actions and the return decisions (ActionJobService): marketplace writes the user started.
internal sealed class ActionJobRunHandler(Func<JobRunContext, JobRunServices> services) : IRunDirectJobHandler
{
    public static readonly IReadOnlyCollection<string> Types = [MarketplaceJobTypes.ShipmentAction, MarketplaceJobTypes.ReturnAction];

    public IReadOnlyCollection<string> JobTypes => Types;

    public Task<JobExecutionResult> HandleDirectAsync(JobRequest request, JobRunContext run, CancellationToken cancellationToken) => RunOutcome.Of(request.JobType switch
    {
        MarketplaceJobTypes.ShipmentAction => services(run).ActionJobs.ShipmentAction(request.TenantId, request.ConnectionId, request.PayloadJson, request.CorrelationId, cancellationToken),
        MarketplaceJobTypes.ReturnAction => services(run).ActionJobs.ReturnAction(request.TenantId, request.ConnectionId, request.PayloadJson, request.CorrelationId, cancellationToken),
        _ => throw new InvalidOperationException($"{request.JobType} is not a package or return action.")
    }, request.JobType);
}

// The common label, the stage capability probe and the stage test order (LabelJobService); each answers with a result of its own.
internal sealed class LabelJobRunHandler(Func<JobRunContext, JobRunServices> services) : IRunDirectJobHandler
{
    public static readonly IReadOnlyCollection<string> Types = [MarketplaceJobTypes.CommonLabel, MarketplaceJobTypes.CapabilityProbe, MarketplaceJobTypes.StageTestOrder];

    public IReadOnlyCollection<string> JobTypes => Types;

    public Task<JobExecutionResult> HandleDirectAsync(JobRequest request, JobRunContext run, CancellationToken cancellationToken) => request.JobType switch
    {
        MarketplaceJobTypes.CommonLabel => services(run).LabelJobs.CommonLabel(request.TenantId, request.ConnectionId, request.PayloadJson, request.CorrelationId, cancellationToken),
        MarketplaceJobTypes.CapabilityProbe => services(run).LabelJobs.LabelCapabilityProbe(request.TenantId, request.ConnectionId, request.PayloadJson, request.CorrelationId, cancellationToken),
        MarketplaceJobTypes.StageTestOrder => services(run).LabelJobs.CreateStageTestOrder(request.TenantId, request.ConnectionId, request.PayloadJson, request.CorrelationId, cancellationToken),
        _ => throw new InvalidOperationException($"{request.JobType} is not a label job.")
    };
}

// The price and stock writes and the automatic stock paths (PriceStockService); automatic writes stay off while their
// switches are off, which they are on every live connection.
internal sealed class PriceStockRunHandler(Func<JobRunContext, JobRunServices> services) : IRunDirectJobHandler
{
    public static readonly IReadOnlyCollection<string> Types = [MarketplaceJobTypes.PriceInventorySync, MarketplaceJobTypes.StockProjectionDispatch, MarketplaceJobTypes.StockReconciliation];

    public IReadOnlyCollection<string> JobTypes => Types;

    public Task<JobExecutionResult> HandleDirectAsync(JobRequest request, JobRunContext run, CancellationToken cancellationToken) => request.JobType switch
    {
        MarketplaceJobTypes.PriceInventorySync => services(run).PriceStock.SyncPriceInventory(request.TenantId, request.ConnectionId, request.PayloadJson, request.CorrelationId, cancellationToken),
        MarketplaceJobTypes.StockProjectionDispatch => services(run).PriceStock.DispatchStockProjection(request.TenantId, request.ConnectionId, request.PayloadJson, request.CorrelationId, request.JobId, cancellationToken),
        MarketplaceJobTypes.StockReconciliation => services(run).PriceStock.ReconcileStock(request.TenantId, request.ConnectionId, request.CorrelationId, request.JobId, cancellationToken),
        _ => throw new InvalidOperationException($"{request.JobType} is not a price or stock job.")
    };
}

// The product writes and the approval check (ProductJobService); each answers with a result of its own.
internal sealed class ProductJobRunHandler(Func<JobRunContext, JobRunServices> services) : IRunDirectJobHandler
{
    public static readonly IReadOnlyCollection<string> Types = [MarketplaceJobTypes.ProductCreate, MarketplaceJobTypes.ProductApprovalReconcile, MarketplaceJobTypes.ProductUpdate, MarketplaceJobTypes.ProductArchive];

    public IReadOnlyCollection<string> JobTypes => Types;

    public Task<JobExecutionResult> HandleDirectAsync(JobRequest request, JobRunContext run, CancellationToken cancellationToken) => request.JobType switch
    {
        MarketplaceJobTypes.ProductCreate => services(run).ProductJobs.CreateProduct(request.TenantId, request.ConnectionId, request.PayloadJson, request.CorrelationId, cancellationToken),
        MarketplaceJobTypes.ProductApprovalReconcile => services(run).ProductJobs.ReconcileProductApproval(request.TenantId, request.ConnectionId, request.PayloadJson, request.CorrelationId, cancellationToken),
        MarketplaceJobTypes.ProductUpdate => services(run).ProductJobs.UpdateProduct(request.TenantId, request.ConnectionId, request.PayloadJson, request.CorrelationId, cancellationToken),
        MarketplaceJobTypes.ProductArchive when SaleStatusJobService.Applies(request.PayloadJson) =>
            services(run).SaleStatus.RunAsync(request.TenantId, request.ConnectionId, request.PayloadJson, request.CorrelationId, cancellationToken),
        MarketplaceJobTypes.ProductArchive => services(run).ProductJobs.ArchiveProduct(request.TenantId, request.ConnectionId, request.PayloadJson, request.CorrelationId, cancellationToken),
        _ => throw new InvalidOperationException($"{request.JobType} is not a product job.")
    };
}

// The webhook ingests of every marketplace that sends notices (WebhookIngestService).
internal sealed class WebhookIngestRunHandler(Func<JobRunContext, JobRunServices> services) : IRunDirectJobHandler
{
    public static readonly IReadOnlyCollection<string> Types = [MarketplaceJobTypes.WebhookIngest, MarketplaceJobTypes.ShopifyWebhookIngest, MarketplaceJobTypes.HepsiburadaWebhookIngest];

    public IReadOnlyCollection<string> JobTypes => Types;

    public Task<JobExecutionResult> HandleDirectAsync(JobRequest request, JobRunContext run, CancellationToken cancellationToken) =>
        RunOutcome.Of(services(run).WebhookIngest.IngestWebhook(request.TenantId, request.ConnectionId, request.PayloadJson, request.CorrelationId, cancellationToken), request.JobType);
}

// The connection test of every marketplace (ConnectionTestService).
internal sealed class ConnectionTestRunHandler(Func<JobRunContext, JobRunServices> services) : IRunDirectJobHandler
{
    public static readonly IReadOnlyCollection<string> Types = [MarketplaceJobTypes.ConnectionTest, MarketplaceJobTypes.ShopifyConnectionTest,
        MarketplaceJobTypes.HepsiburadaConnectionTest, MarketplaceJobTypes.N11ConnectionTest, MarketplaceJobTypes.PazaramaConnectionTest,
        MarketplaceJobTypes.PttAvmConnectionTest];

    public IReadOnlyCollection<string> JobTypes => Types;

    public Task<JobExecutionResult> HandleDirectAsync(JobRequest request, JobRunContext run, CancellationToken cancellationToken) =>
        RunOutcome.Of(services(run).ConnectionTest.TestConnection(request.TenantId, request.ConnectionId, request.CorrelationId, cancellationToken), request.JobType);
}

// The return reads (ReturnReadService): new claims, the open-claim scans and Trendyol's return reconciliation.
internal sealed class ReturnReadRunHandler(Func<JobRunContext, JobRunServices> services) : IRunDirectJobHandler
{
    public static readonly IReadOnlyCollection<string> SyncTypes = [MarketplaceJobTypes.ReturnSync, MarketplaceJobTypes.HepsiburadaReturnSync];
    public static readonly IReadOnlyCollection<string> StatusTypes = [MarketplaceJobTypes.ReturnStatusSync];
    public static readonly IReadOnlyCollection<string> ReconciliationTypes = [MarketplaceJobTypes.ReturnReconciliation];
    public static readonly IReadOnlyCollection<string> Types = [.. SyncTypes, .. StatusTypes, .. ReconciliationTypes];

    public IReadOnlyCollection<string> JobTypes => Types;

    public Task<JobExecutionResult> HandleDirectAsync(JobRequest request, JobRunContext run, CancellationToken cancellationToken) =>
        RunOutcome.Of(Read(request, run, cancellationToken), request.JobType);

    private Task<bool> Read(JobRequest request, JobRunContext run, CancellationToken cancellationToken)
    {
        var reads = services(run).ReturnRead;
        if (SyncTypes.Contains(request.JobType))
            return reads.SyncReturns(request.TenantId, request.ConnectionId, request.PayloadJson, request.CorrelationId, cancellationToken);
        if (StatusTypes.Contains(request.JobType))
            return reads.SyncOpenReturns(request.TenantId, request.ConnectionId, request.CorrelationId, cancellationToken);
        if (ReconciliationTypes.Contains(request.JobType))
            return reads.ReconcileReturns(request.TenantId, request.ConnectionId, request.PayloadJson, request.CorrelationId, cancellationToken);
        throw new InvalidOperationException($"{request.JobType} is not a return read.");
    }
}

// ProductSync, ShopifyProductSync and HepsiburadaProductSync: the product read (CatalogImportService.SyncProducts).
internal sealed class ProductSyncRunHandler(Func<JobRunContext, JobRunServices> services) : IRunDirectJobHandler
{
    public static readonly IReadOnlyCollection<string> Types = [MarketplaceJobTypes.ProductSync, MarketplaceJobTypes.ShopifyProductSync, MarketplaceJobTypes.HepsiburadaProductSync];

    public IReadOnlyCollection<string> JobTypes => Types;

    public Task<JobExecutionResult> HandleDirectAsync(JobRequest request, JobRunContext run, CancellationToken cancellationToken) =>
        RunOutcome.Of(services(run).CatalogImport.SyncProducts(request.TenantId, request.ConnectionId, request.PayloadJson, request.CorrelationId, request.JobId, cancellationToken), request.JobType);
}

// The reference list reads of every marketplace with their follow-ups (ReferenceSyncService.SyncReferenceJob). The brand
// list is read whole and the user maps it.
internal sealed class ReferenceSyncRunHandler(Func<JobRunContext, JobRunServices> services) : IRunDirectJobHandler
{
    public static readonly IReadOnlyCollection<string> Types = [MarketplaceJobTypes.ReferenceSync, MarketplaceJobTypes.HepsiburadaReferenceSync,
        MarketplaceJobTypes.N11ReferenceSync, MarketplaceJobTypes.PazaramaReferenceSync, MarketplaceJobTypes.PttAvmReferenceSync];

    public IReadOnlyCollection<string> JobTypes => Types;

    public Task<JobExecutionResult> HandleDirectAsync(JobRequest request, JobRunContext run, CancellationToken cancellationToken) =>
        RunOutcome.Of(services(run).ReferenceSync.SyncReferenceJob(request.TenantId, request.ConnectionId, request.PayloadJson, request.CorrelationId, request.JobId, cancellationToken), request.JobType);
}

// CatalogStructureImport: the category and attribute structure read (CatalogImportService.ImportCatalogStructure).
internal sealed class CatalogStructureImportRunHandler(Func<JobRunContext, JobRunServices> services) : IRunDirectJobHandler
{
    public static readonly IReadOnlyCollection<string> Types = [MarketplaceJobTypes.CatalogStructureImport];

    public IReadOnlyCollection<string> JobTypes => Types;

    public Task<JobExecutionResult> HandleDirectAsync(JobRequest request, JobRunContext run, CancellationToken cancellationToken) =>
        RunOutcome.Of(services(run).CatalogImport.ImportCatalogStructure(request.TenantId, request.ConnectionId, request.PayloadJson, request.CorrelationId, request.JobId, cancellationToken), request.JobType);
}
