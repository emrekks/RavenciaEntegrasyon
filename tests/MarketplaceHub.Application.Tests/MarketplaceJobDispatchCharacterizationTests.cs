using System.Reflection;
using System.Runtime.CompilerServices;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-006 (P10, 9 Dec 2026): pins, for every job type constant of MarketplaceJobTypes, where the worker sends it, which runner
// the marketplace processor gives it and how that runner's answer is read. Written against the dispatch before it became one
// table, and kept unchanged after: a new constant that is not listed here, or a type whose runner or path moves, turns it red.
//   Class          its own IJobHandler class; the class's result is the job's result.
//   Direct         a run handler's JobExecutionResult is the job's result. Until 13 Dec 2026 (ARC-006) many types ran on a
//                  "Bool" path (the handler's true/false, false ending Blocked F3_JOB_REJECTED) or "DirectThenBool" (a
//                  Trendyol-only direct step first); they moved to Direct with their outcomes unchanged
//                  (RunHandlerOutcomeGoldenPostgreSqlTests).
//   None           not a job type: the worker has no route for it (Dead UNSUPPORTED_JOB_TYPE).
public sealed class MarketplaceJobDispatchCharacterizationTests
{
    private static readonly IReadOnlyDictionary<string, string> Expected = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [MarketplaceJobTypes.ActivationBootstrapPrefix] = "None",

        [MarketplaceJobTypes.QuestionSync] = "Class:QuestionSyncJobHandler",
        [MarketplaceJobTypes.TrendyolFinanceSync] = "Class:TrendyolFinanceSyncJobHandler",
        [MarketplaceJobTypes.PazaramaFinanceSync] = "Class:PazaramaFinanceSyncJobHandler",
        [MarketplaceJobTypes.N11SettlementSync] = "Class:N11SettlementSyncJobHandler",
        [MarketplaceJobTypes.HepsiburadaFinanceSync] = "Class:HepsiburadaFinanceSyncJobHandler",
        [MarketplaceJobTypes.ConnectionFullReset] = "Class:ConnectionFullResetJobHandler",
        [MarketplaceJobTypes.ReturnBulkAction] = "Class:ReturnBulkActionJobHandler",

        [MarketplaceJobTypes.ProductCreate] = "Direct:ProductJobRunHandler",
        [MarketplaceJobTypes.ProductApprovalReconcile] = "Direct:ProductJobRunHandler",
        [MarketplaceJobTypes.ProductUpdate] = "Direct:ProductJobRunHandler",
        [MarketplaceJobTypes.ProductArchive] = "Direct:ProductJobRunHandler",
        [MarketplaceJobTypes.PriceInventorySync] = "Direct:PriceStockRunHandler",
        [MarketplaceJobTypes.StockProjectionDispatch] = "Direct:PriceStockRunHandler",
        [MarketplaceJobTypes.StockReconciliation] = "Direct:PriceStockRunHandler",
        [MarketplaceJobTypes.CommonLabel] = "Direct:LabelJobRunHandler",
        [MarketplaceJobTypes.CapabilityProbe] = "Direct:LabelJobRunHandler",
        [MarketplaceJobTypes.StageTestOrder] = "Direct:LabelJobRunHandler",
        [MarketplaceJobTypes.ExternalEffectReconcile] = "Direct:ExternalEffectReconcileRunHandler",
        [MarketplaceJobTypes.ListingVerify] = "Direct:ListingVerificationRunHandler",
        [MarketplaceJobTypes.ListingLookup] = "Direct:ListingVerificationRunHandler",
        [MarketplaceJobTypes.MarketplaceComparison] = "Direct:MarketplaceComparisonRunHandler",

        [MarketplaceJobTypes.OrderReconciliation] = "Direct:OrderReadRunHandler",
        [MarketplaceJobTypes.OrderInvoiceReconciliation] = "Direct:OrderInvoiceReconciliationRunHandler",
        [MarketplaceJobTypes.TrendyolOrderCargoInfoReconciliation] = "Direct:TrendyolCargoInfoRunHandler",

        [MarketplaceJobTypes.ConnectionTest] = "Direct:ConnectionTestRunHandler",
        [MarketplaceJobTypes.ShopifyConnectionTest] = "Direct:ConnectionTestRunHandler",
        [MarketplaceJobTypes.HepsiburadaConnectionTest] = "Direct:ConnectionTestRunHandler",
        [MarketplaceJobTypes.N11ConnectionTest] = "Direct:ConnectionTestRunHandler",
        [MarketplaceJobTypes.PazaramaConnectionTest] = "Direct:ConnectionTestRunHandler",
        [MarketplaceJobTypes.PttAvmConnectionTest] = "Direct:ConnectionTestRunHandler",
        [MarketplaceJobTypes.ReferenceSync] = "Direct:ReferenceSyncRunHandler",
        [MarketplaceJobTypes.HepsiburadaReferenceSync] = "Direct:ReferenceSyncRunHandler",
        [MarketplaceJobTypes.N11ReferenceSync] = "Direct:ReferenceSyncRunHandler",
        [MarketplaceJobTypes.PazaramaReferenceSync] = "Direct:ReferenceSyncRunHandler",
        [MarketplaceJobTypes.PttAvmReferenceSync] = "Direct:ReferenceSyncRunHandler",
        [MarketplaceJobTypes.OrderSync] = "Direct:OrderReadRunHandler",
        [MarketplaceJobTypes.ShopifyOrderSync] = "Direct:OrderReadRunHandler",
        [MarketplaceJobTypes.HepsiburadaOrderSync] = "Direct:OrderReadRunHandler",
        [MarketplaceJobTypes.N11OrderSync] = "Direct:OrderReadRunHandler",
        [MarketplaceJobTypes.PazaramaOrderSync] = "Direct:OrderReadRunHandler",
        [MarketplaceJobTypes.PttAvmOrderSync] = "Direct:OrderReadRunHandler",
        [MarketplaceJobTypes.OrderRecoverySync] = "Direct:OrderReadRunHandler",
        [MarketplaceJobTypes.ShopifyOrderRecoverySync] = "Direct:OrderReadRunHandler",
        [MarketplaceJobTypes.HepsiburadaOrderRecoverySync] = "Direct:OrderReadRunHandler",
        [MarketplaceJobTypes.N11OrderRecoverySync] = "Direct:OrderReadRunHandler",
        [MarketplaceJobTypes.PazaramaOrderRecoverySync] = "Direct:OrderReadRunHandler",
        [MarketplaceJobTypes.PttAvmOrderRecoverySync] = "Direct:OrderReadRunHandler",
        [MarketplaceJobTypes.OrderStatusSync] = "Direct:OrderReadRunHandler",
        [MarketplaceJobTypes.ShopifyOrderStatusSync] = "Direct:OrderReadRunHandler",
        [MarketplaceJobTypes.HepsiburadaOrderStatusSync] = "Direct:OrderReadRunHandler",
        [MarketplaceJobTypes.PazaramaOrderStatusSync] = "Direct:OrderReadRunHandler",
        [MarketplaceJobTypes.PttAvmOrderStatusSync] = "Direct:OrderReadRunHandler",
        [MarketplaceJobTypes.ShopifyOrderReconciliation] = "Direct:OrderReadRunHandler",
        [MarketplaceJobTypes.ShopifyOrderInvoiceReconciliation] = "Direct:OrderInvoiceReconciliationRunHandler",
        [MarketplaceJobTypes.HepsiburadaOrderInvoiceReconciliation] = "Direct:OrderInvoiceReconciliationRunHandler",
        [MarketplaceJobTypes.ProductSync] = "Direct:ProductSyncRunHandler",
        [MarketplaceJobTypes.ShopifyProductSync] = "Direct:ProductSyncRunHandler",
        [MarketplaceJobTypes.HepsiburadaProductSync] = "Direct:ProductSyncRunHandler",
        [MarketplaceJobTypes.ReturnSync] = "Direct:ReturnReadRunHandler",
        [MarketplaceJobTypes.HepsiburadaReturnSync] = "Direct:ReturnReadRunHandler",
        [MarketplaceJobTypes.ReturnStatusSync] = "Direct:ReturnReadRunHandler",
        [MarketplaceJobTypes.ReturnReconciliation] = "Direct:ReturnReadRunHandler",
        [MarketplaceJobTypes.CatalogStructureImport] = "Direct:CatalogStructureImportRunHandler",
        [MarketplaceJobTypes.WebhookIngest] = "Direct:WebhookIngestRunHandler",
        [MarketplaceJobTypes.ShopifyWebhookIngest] = "Direct:WebhookIngestRunHandler",
        [MarketplaceJobTypes.HepsiburadaWebhookIngest] = "Direct:WebhookIngestRunHandler",
        [MarketplaceJobTypes.ShipmentAction] = "Direct:ActionJobRunHandler",
        [MarketplaceJobTypes.ReturnAction] = "Direct:ActionJobRunHandler",
    };

    private static readonly IJobHandler[] Classes = [.. typeof(MarketplaceJobProcessor).Assembly.GetTypes()
        .Where(type => typeof(IJobHandler).IsAssignableFrom(type) && type is { IsAbstract: false, IsInterface: false })
        .Select(type => (IJobHandler)RuntimeHelpers.GetUninitializedObject(type))];

    private static readonly MarketplaceJobProcessor Processor = new(null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!,
        new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), TimeProvider.System);

    private static IEnumerable<string> Constants() => typeof(MarketplaceJobTypes).GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(field => field is { IsLiteral: true } && field.FieldType == typeof(string))
        .Select(field => (string)field.GetRawConstantValue()!);

    public static TheoryData<string> JobTypeConstants() => [.. Constants()];

    // How the processor runs a type today, read from its tables, its run handlers and the IJobHandler classes.
    private static string Actual(string jobType)
    {
        var classes = Classes.Where(handler => handler.Handles(jobType)).Select(handler => handler.GetType().Name).ToList();
        if (classes.Count > 0) return "Class:" + string.Join("+", classes);
        var kind = MarketplaceJobProcessor.DirectDispatchJobTypes.Contains(jobType) ? "Direct" : "None";
        var runners = Processor.RunJobHandlers.Where(handler => handler.JobTypes.Contains(jobType)).Select(handler => handler.GetType().Name).ToList();
        return runners.Count == 0 ? kind : kind + ":" + string.Join("+", runners);
    }

    [Theory]
    [MemberData(nameof(JobTypeConstants))]
    public void EveryJobTypeConstantKeepsItsRunnerAndPath(string jobType)
    {
        Assert.True(Expected.TryGetValue(jobType, out var expected), $"{jobType} is a new job type: give it a dispatch row and list it here.");
        Assert.Equal(expected, Actual(jobType));
        var workerRoute = MarketplaceHub.Worker.WorkerJobDispatch.RouteOf(jobType);
        Assert.Equal(expected == "None" ? null : MarketplaceHub.Worker.WorkerJobDispatch.JobRoute.Marketplace, workerRoute);
        Assert.Equal(expected != "None", MarketplaceJobTypes.IsMarketplaceProcessorJob(jobType));
    }

    [Fact]
    public void TheListNamesOnlyJobTypeConstants() =>
        Assert.Equal(Constants().Order(StringComparer.Ordinal), Expected.Keys.Order(StringComparer.Ordinal));

    // A type the processor has no runner for, and a service method's "not done" without a named reason, end the same way:
    // Blocked F3_JOB_REJECTED, the job type named; Blocked is final (no retry).
    [Theory]
    [InlineData("NOT_A_JOB_TYPE")]
    [InlineData(MarketplaceJobTypes.OrderSync)]
    public void TheRefusalIsBlockedF3NamingTheType(string jobType)
    {
        var refusal = MarketplaceJobProcessor.GenericRefusal(jobType);
        Assert.Equal(JobCompletionKind.Blocked, refusal.Kind);
        Assert.False(refusal.Succeeded);
        Assert.Equal("F3_JOB_REJECTED", refusal.ErrorCode);
        Assert.Contains(jobType, refusal.ErrorSummary);
        Assert.Equal("None", Actual("NOT_A_JOB_TYPE"));
        Assert.Null(MarketplaceHub.Worker.WorkerJobDispatch.RouteOf("NOT_A_JOB_TYPE"));
    }

    // ARC-006 leftover (14 Dec 2026): the run counts no failure for the generic refusal, recognised by its mark, not by value.
    // A result equal in every written field is not marked, the mark survives a copy, and it is never written to JSON.
    [Fact]
    public void TheGenericRefusalIsMarkedAndNothingElseIs()
    {
        var refusal = MarketplaceJobProcessor.GenericRefusal(MarketplaceJobTypes.OrderSync);
        Assert.True(refusal.IsGenericRefusal);
        var lookalike = JobExecutionResult.Blocked(refusal.ErrorCode!, refusal.ErrorSummary);
        Assert.False(lookalike.IsGenericRefusal);
        Assert.NotEqual(refusal, lookalike);
        Assert.True((refusal with { RemoteRequestId = "r" }).IsGenericRefusal);
        Assert.False(JobExecutionResult.Blocked("F3_JOB_REJECTED", "x").IsGenericRefusal);
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(lookalike), System.Text.Json.JsonSerializer.Serialize(refusal));
        Assert.DoesNotContain(nameof(JobExecutionResult.IsGenericRefusal), System.Text.Json.JsonSerializer.Serialize(refusal));
    }
}
