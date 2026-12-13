using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Persistence;

// Which class runs each job type of the processor (KUYRUK-9 step 1, ARC-006): one table, JobRoutes, with one row per type.
public sealed partial class MarketplaceJobProcessor
{
    private sealed record JobDispatchArgs(Guid TenantId, Guid ConnectionId, string JobType, string PayloadJson, string CorrelationId, Guid? JobId, string? Platform);

    // ISLEYICI-9 stage 4: the job families that run in a run job handler (IRunJobHandler), made from this processor's ports
    // and AppDbContext and given its run; the tables below map their types to them.
    private ProductSyncRunHandler? productSyncHandler;
    private CatalogStructureImportRunHandler? catalogStructureImportHandler;
    private ReferenceSyncRunHandler? referenceSyncHandler;

    private ProductSyncRunHandler ProductSyncHandler => productSyncHandler ??= new(ServicesFor);

    private CatalogStructureImportRunHandler CatalogStructureImportHandler => catalogStructureImportHandler ??= new(ServicesFor);

    private ReferenceSyncRunHandler ReferenceSyncHandler => referenceSyncHandler ??= new(ServicesFor);

    private OrderReadRunHandler? orderReadHandler;

    private OrderReadRunHandler OrderReadHandler => orderReadHandler ??= new(ServicesFor);

    private ReturnReadRunHandler? returnReadHandler;

    private ReturnReadRunHandler ReturnReadHandler => returnReadHandler ??= new(ServicesFor);

    // ISLEYICI-9 stage 5 step 1: the invoice checks, the cargo-info check, the listing verification and the connection tests.
    private OrderInvoiceReconciliationRunHandler? orderInvoiceReconciliationHandler;
    private TrendyolCargoInfoRunHandler? trendyolCargoInfoHandler;
    private ListingVerificationRunHandler? listingVerificationHandler;
    private ConnectionTestRunHandler? connectionTestHandler;

    private OrderInvoiceReconciliationRunHandler OrderInvoiceReconciliationHandler => orderInvoiceReconciliationHandler ??= new(ServicesFor);

    private TrendyolCargoInfoRunHandler TrendyolCargoInfoHandler => trendyolCargoInfoHandler ??= new(ServicesFor);

    private ListingVerificationRunHandler ListingVerificationHandler => listingVerificationHandler ??= new(ServicesFor);

    private ConnectionTestRunHandler ConnectionTestHandler => connectionTestHandler ??= new(ServicesFor);

    // The marketplace comparison the owner starts (Pazaryeri Karşılaştırması).
    private MarketplaceComparisonRunHandler? marketplaceComparisonHandler;

    private MarketplaceComparisonRunHandler MarketplaceComparisonHandler => marketplaceComparisonHandler ??= new(ServicesFor);

    // ISLEYICI-9 stage 5 step 2: the effect check.
    private ExternalEffectReconcileRunHandler? externalEffectReconcileHandler;

    private ExternalEffectReconcileRunHandler ExternalEffectReconcileHandler => externalEffectReconcileHandler ??= new(ServicesFor);

    // ISLEYICI-9 stage 5 step 3a: the package actions and the return decisions.
    private ActionJobRunHandler? actionJobHandler;

    private ActionJobRunHandler ActionJobHandler => actionJobHandler ??= new(ServicesFor);

    // ISLEYICI-9 stage 5 step 3b: the common label, the stage capability probe and the stage test order.
    private LabelJobRunHandler? labelJobHandler;

    private LabelJobRunHandler LabelJobHandler => labelJobHandler ??= new(ServicesFor);

    // ISLEYICI-9 stage 5 step 3c: the price and stock writes and the automatic stock paths.
    private PriceStockRunHandler? priceStockHandler;

    private PriceStockRunHandler PriceStockHandler => priceStockHandler ??= new(ServicesFor);

    // ISLEYICI-9 stage 5 step 3d: the product writes and the approval check.
    private ProductJobRunHandler? productJobHandler;

    private ProductJobRunHandler ProductJobHandler => productJobHandler ??= new(ServicesFor);

    // ISLEYICI-9 stage 5 step 3e: the webhook ingests.
    private WebhookIngestRunHandler? webhookIngestHandler;

    private WebhookIngestRunHandler WebhookIngestHandler => webhookIngestHandler ??= new(ServicesFor);

    // The run handlers the dispatch tables use, for the dispatch tests.
    internal IReadOnlyList<IRunJobHandler> RunJobHandlers => [ProductSyncHandler, CatalogStructureImportHandler, ReferenceSyncHandler, OrderReadHandler, ReturnReadHandler,
        OrderInvoiceReconciliationHandler, TrendyolCargoInfoHandler, ListingVerificationHandler, ConnectionTestHandler, ExternalEffectReconcileHandler,
        ActionJobHandler, LabelJobHandler, PriceStockHandler, ProductJobHandler, WebhookIngestHandler, MarketplaceComparisonHandler];

    // The request a run handler gets: the job as the processor got it, with the run's read recorder when it keeps records.
    private JobRequest RunRequest(JobDispatchArgs a) =>
        new(a.TenantId, a.ConnectionId, a.JobType, a.PayloadJson, a.CorrelationId, a.JobId, run.ReadRecordingEnabled ? run.ReadRecorder : null);

    private static BoolJob RunBool(Func<MarketplaceJobProcessor, IRunBoolJobHandler> handler) =>
        (p, a, cancellationToken) => handler(p).HandleAsync(p.RunRequest(a), p.run, cancellationToken);

    private static DirectJob RunDirect(Func<MarketplaceJobProcessor, IRunDirectJobHandler> handler) =>
        async (p, a, cancellationToken) => await handler(p).HandleDirectAsync(p.RunRequest(a), p.run, cancellationToken);

    // A handler's direct path for Trendyol connections only; another platform's job goes on to the row's bool step.
    private static DirectJob RunDirectOnTrendyol(Func<MarketplaceJobProcessor, IRunDirectJobHandler> handler) =>
        async (p, a, cancellationToken) => a.Platform == PlatformCodes.Trendyol ? await handler(p).HandleDirectAsync(p.RunRequest(a), p.run, cancellationToken) : null;

    private delegate Task<JobExecutionResult?> DirectJob(MarketplaceJobProcessor processor, JobDispatchArgs a, CancellationToken cancellationToken);

    private delegate Task<bool> BoolJob(MarketplaceJobProcessor processor, JobDispatchArgs a, CancellationToken cancellationToken);

    // One row of the dispatch table: the class that runs the type and how its answer is read.
    //   neither step: the type's own IJobHandler class (Runner, from DI) runs it and its result is the job's result;
    //   Direct only: the run handler's JobExecutionResult is the job's result;
    //   Bool only: the run handler's true/false, false ending Blocked F3_JOB_REJECTED (BoolPathRejected);
    //   both: the direct step first; when it answers null (not for this platform) the bool step runs.
    private sealed record DispatchRoute(Type Runner, DirectJob? Direct = null, BoolJob? Bool = null);

    private static DispatchRoute Class<THandler>() where THandler : IJobHandler => new(typeof(THandler));

    private static DispatchRoute Direct<THandler>(Func<MarketplaceJobProcessor, THandler> handler) where THandler : IRunDirectJobHandler =>
        new(typeof(THandler), Direct: RunDirect(p => handler(p)));

    private static DispatchRoute Bool<THandler>(Func<MarketplaceJobProcessor, THandler> handler) where THandler : IRunBoolJobHandler =>
        new(typeof(THandler), Bool: RunBool(p => handler(p)));

    // The handler's direct path for Trendyol connections; another platform's job runs its bool path.
    private static DispatchRoute DirectOnTrendyolElseBool<THandler>(Func<MarketplaceJobProcessor, THandler> handler)
        where THandler : IRunDirectJobHandler, IRunBoolJobHandler =>
        new(typeof(THandler), RunDirectOnTrendyol(p => handler(p)), RunBool(p => handler(p)));

    // The handler's own path for a Trendyol connection's job; another store's job runs its direct path.
    private static DispatchRoute TrendyolElseDirect<THandler>(Func<MarketplaceJobProcessor, THandler> handler) where THandler : IRunTrendyolJobHandler =>
        new(typeof(THandler), Direct: async (p, a, cancellationToken) => a.Platform == PlatformCodes.Trendyol
            ? await handler(p).HandleTrendyolAsync(p.RunRequest(a), p.run, cancellationToken)
            : await handler(p).HandleDirectAsync(p.RunRequest(a), p.run, cancellationToken));

    // J1 (15 Nov 2026): the cargo-info check reads Trendyol packages only. On another store it has nothing to do and
    // succeeds with a note, instead of ending Blocked F3_JOB_REJECTED as if something had been refused.
    private static readonly DispatchRoute CargoInfoRoute = new(typeof(TrendyolCargoInfoRunHandler),
        async (p, a, cancellationToken) => a.Platform == PlatformCodes.Trendyol
            ? await p.TrendyolCargoInfoHandler.HandleDirectAsync(p.RunRequest(a), p.run, cancellationToken)
            : JobExecutionResult.SuccessWithNote("CARGO_INFO_NOT_APPLICABLE", "Kargo bilgisi kontrolü yalnız Trendyol mağazalarında yapılır; bu mağazada yapılacak bir şey yok."));

    // ARC-006: the one dispatch table. Every processor job type has exactly one row (a second row for a type throws when the
    // table is built); ProcessAsync decides from this row alone, and a type without a row ends Blocked F3_JOB_REJECTED, as
    // the switch's `_ => false` did.
    private static readonly IReadOnlyDictionary<string, DispatchRoute> JobRoutes = Table(
        ([MarketplaceJobTypes.QuestionSync], Class<Jobs.Handlers.QuestionSyncJobHandler>()),
        ([MarketplaceJobTypes.TrendyolFinanceSync], Class<Jobs.Handlers.TrendyolFinanceSyncJobHandler>()),
        ([MarketplaceJobTypes.PazaramaFinanceSync], Class<Jobs.Handlers.PazaramaFinanceSyncJobHandler>()),
        ([MarketplaceJobTypes.N11SettlementSync], Class<Jobs.Handlers.N11SettlementSyncJobHandler>()),
        ([MarketplaceJobTypes.HepsiburadaFinanceSync], Class<Jobs.Handlers.HepsiburadaFinanceSyncJobHandler>()),
        ([MarketplaceJobTypes.ConnectionFullReset], Class<Jobs.Handlers.ConnectionFullResetJobHandler>()),
        ([.. ProductJobRunHandler.Types], Direct(p => p.ProductJobHandler)),
        ([.. PriceStockRunHandler.Types], Direct(p => p.PriceStockHandler)),
        ([.. LabelJobRunHandler.Types], Direct(p => p.LabelJobHandler)),
        ([.. ExternalEffectReconcileRunHandler.Types], Direct(p => p.ExternalEffectReconcileHandler)),
        ([.. ListingVerificationRunHandler.Types], Direct(p => p.ListingVerificationHandler)),
        ([.. MarketplaceComparisonRunHandler.Types], Direct(p => p.MarketplaceComparisonHandler)),
        ([.. ConnectionTestRunHandler.Types], Direct(p => p.ConnectionTestHandler)),
        ([.. ReferenceSyncRunHandler.Types], Direct(p => p.ReferenceSyncHandler)),
        ([.. OrderReadRunHandler.SyncTypes, .. OrderReadRunHandler.RecoveryTypes, .. OrderReadRunHandler.StatusTypes], Bool(p => p.OrderReadHandler)),
        ([MarketplaceJobTypes.OrderReconciliation], DirectOnTrendyolElseBool(p => p.OrderReadHandler)),
        ([MarketplaceJobTypes.ShopifyOrderReconciliation], Bool(p => p.OrderReadHandler)),
        ([MarketplaceJobTypes.OrderInvoiceReconciliation], TrendyolElseDirect(p => p.OrderInvoiceReconciliationHandler)),
        ([MarketplaceJobTypes.ShopifyOrderInvoiceReconciliation, MarketplaceJobTypes.HepsiburadaOrderInvoiceReconciliation],
            Direct(p => p.OrderInvoiceReconciliationHandler)),
        ([.. TrendyolCargoInfoRunHandler.Types], CargoInfoRoute),
        ([.. ProductSyncRunHandler.Types], Direct(p => p.ProductSyncHandler)),
        ([.. ReturnReadRunHandler.Types], Direct(p => p.ReturnReadHandler)),
        ([.. CatalogStructureImportRunHandler.Types], Direct(p => p.CatalogStructureImportHandler)),
        ([.. WebhookIngestRunHandler.Types], Direct(p => p.WebhookIngestHandler)),
        ([.. ActionJobRunHandler.Types], Direct(p => p.ActionJobHandler)));

    // The generic refusal of the bool path when the method named none: the job type is named, so the error screen tells
    // which job refused (before 6 Dec 2026 the summary was the same English line for every type).
    internal static JobExecutionResult BoolPathRejected(string jobType) =>
        JobExecutionResult.Blocked("F3_JOB_REJECTED", $"{jobType}: iş, verisi ya da kaydın şu anki durumu nedeniyle çalıştırılmadı.");

    // Views of the table for the dispatch tests: the types with a direct step, the types with a bool step, every routed
    // type, and the class that runs a type (null: no row).
    internal static IReadOnlyCollection<string> DirectDispatchJobTypes => [.. JobRoutes.Where(row => row.Value.Direct is not null).Select(row => row.Key)];

    internal static IReadOnlyCollection<string> BoolDispatchJobTypes => [.. JobRoutes.Where(row => row.Value.Bool is not null).Select(row => row.Key)];

    internal static IReadOnlyCollection<string> RoutedJobTypes => [.. JobRoutes.Keys];

    internal static Type? RunnerOf(string jobType) => JobRoutes.GetValueOrDefault(jobType)?.Runner;

    private static Dictionary<string, DispatchRoute> Table(params (string[] JobTypes, DispatchRoute Route)[] entries)
    {
        var table = new Dictionary<string, DispatchRoute>(StringComparer.Ordinal);
        foreach (var (jobTypes, route) in entries)
            foreach (var jobType in jobTypes) table.Add(jobType, route);
        return table;
    }
}
