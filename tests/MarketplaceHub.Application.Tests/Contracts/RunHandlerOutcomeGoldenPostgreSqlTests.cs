using MarketplaceHub.Domain;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// ARC-006 (13 Dec 2026): pins, for every job type whose run handler answered true/false (the bool path) and for the
// platform-split rows, what one job run ends with, written before those handlers move to the direct contract: the job's
// result, its progress fields and every row the run leaves (the sync cursor's success, error, failure and retry counts
// among them). Each case runs the job twice on one store: once against a quiet marketplace (empty pages, a verified
// connection) and once against a marketplace that answers every call with an error (GOLDEN_UNSCRIPTED). A row type
// without its runner (a finance read on a processor made without its IJobHandler) pins the generic refusal, F3.
[Collection("postgres-integration")]
public sealed class RunHandlerOutcomeGoldenPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Start = JobGolden.Start;

    // The bool-path types of 13 Dec 2026, by store; the types a Trendyol store runs on another path also run on other stores.
    private static readonly (string Platform, string JobType)[] Cases =
    [
        ("TRENDYOL", MarketplaceJobTypes.ConnectionTest),
        ("SHOPIFY", MarketplaceJobTypes.ShopifyConnectionTest),
        ("HEPSIBURADA", MarketplaceJobTypes.HepsiburadaConnectionTest),
        ("N11", MarketplaceJobTypes.N11ConnectionTest),
        ("PAZARAMA", MarketplaceJobTypes.PazaramaConnectionTest),
        ("PTTAVM", MarketplaceJobTypes.PttAvmConnectionTest),
        ("TRENDYOL", MarketplaceJobTypes.ReferenceSync),
        ("HEPSIBURADA", MarketplaceJobTypes.HepsiburadaReferenceSync),
        ("N11", MarketplaceJobTypes.N11ReferenceSync),
        ("PAZARAMA", MarketplaceJobTypes.PazaramaReferenceSync),
        ("PTTAVM", MarketplaceJobTypes.PttAvmReferenceSync),
        ("TRENDYOL", MarketplaceJobTypes.OrderSync),
        ("SHOPIFY", MarketplaceJobTypes.ShopifyOrderSync),
        ("HEPSIBURADA", MarketplaceJobTypes.HepsiburadaOrderSync),
        ("N11", MarketplaceJobTypes.N11OrderSync),
        ("PAZARAMA", MarketplaceJobTypes.PazaramaOrderSync),
        ("PTTAVM", MarketplaceJobTypes.PttAvmOrderSync),
        ("TRENDYOL", MarketplaceJobTypes.OrderRecoverySync),
        ("SHOPIFY", MarketplaceJobTypes.ShopifyOrderRecoverySync),
        ("HEPSIBURADA", MarketplaceJobTypes.HepsiburadaOrderRecoverySync),
        ("N11", MarketplaceJobTypes.N11OrderRecoverySync),
        ("PAZARAMA", MarketplaceJobTypes.PazaramaOrderRecoverySync),
        ("PTTAVM", MarketplaceJobTypes.PttAvmOrderRecoverySync),
        ("TRENDYOL", MarketplaceJobTypes.OrderStatusSync),
        ("SHOPIFY", MarketplaceJobTypes.ShopifyOrderStatusSync),
        ("HEPSIBURADA", MarketplaceJobTypes.HepsiburadaOrderStatusSync),
        ("PAZARAMA", MarketplaceJobTypes.PazaramaOrderStatusSync),
        ("PTTAVM", MarketplaceJobTypes.PttAvmOrderStatusSync),
        ("TRENDYOL", MarketplaceJobTypes.OrderReconciliation),
        ("HEPSIBURADA", MarketplaceJobTypes.OrderReconciliation),
        ("N11", MarketplaceJobTypes.OrderReconciliation),
        ("SHOPIFY", MarketplaceJobTypes.ShopifyOrderReconciliation),
        ("TRENDYOL", MarketplaceJobTypes.OrderInvoiceReconciliation),
        ("N11", MarketplaceJobTypes.OrderInvoiceReconciliation),
        ("SHOPIFY", MarketplaceJobTypes.ShopifyOrderInvoiceReconciliation),
        ("HEPSIBURADA", MarketplaceJobTypes.HepsiburadaOrderInvoiceReconciliation),
        ("TRENDYOL", MarketplaceJobTypes.TrendyolOrderCargoInfoReconciliation),
        ("HEPSIBURADA", MarketplaceJobTypes.TrendyolOrderCargoInfoReconciliation),
        ("TRENDYOL", MarketplaceJobTypes.ProductSync),
        ("SHOPIFY", MarketplaceJobTypes.ShopifyProductSync),
        ("HEPSIBURADA", MarketplaceJobTypes.HepsiburadaProductSync),
        ("TRENDYOL", MarketplaceJobTypes.ReturnSync),
        ("HEPSIBURADA", MarketplaceJobTypes.HepsiburadaReturnSync),
        ("TRENDYOL", MarketplaceJobTypes.ReturnStatusSync),
        ("TRENDYOL", MarketplaceJobTypes.ReturnReconciliation),
        ("TRENDYOL", MarketplaceJobTypes.CatalogStructureImport),
        ("TRENDYOL", MarketplaceJobTypes.WebhookIngest),
        ("SHOPIFY", MarketplaceJobTypes.ShopifyWebhookIngest),
        ("HEPSIBURADA", MarketplaceJobTypes.HepsiburadaWebhookIngest),
        ("TRENDYOL", MarketplaceJobTypes.ShipmentAction),
        ("TRENDYOL", MarketplaceJobTypes.ReturnAction),
        ("TRENDYOL", MarketplaceJobTypes.TrendyolFinanceSync)
    ];

    public static TheoryData<string, string> Outcomes()
    {
        var data = new TheoryData<string, string>();
        foreach (var (platform, jobType) in Cases) data.Add(platform, jobType);
        return data;
    }

    [PostgreSqlTheory]
    [MemberData(nameof(Outcomes))]
    public async Task AJobRunEndsAsItDid(string platform, string jobType)
    {
        using var culture = JobGolden.InvariantCulture();
        var run = new GoldenRun(fixture, platform);
        await run.SeedAsync();
        await run.RunAsync("quiet", jobType, Quiet(platform), "{}", await SeedJobAsync(run, jobType, "quiet"));
        run.Clock.Advance(TimeSpan.FromMinutes(5));
        await run.RunAsync("failing", jobType, new GoldenMarketplace(), "{}", await SeedJobAsync(run, jobType, "failing"));
        await run.MatchesAsync($"RunHandlerOutcomes/{platform.ToLowerInvariant()}-{jobType.ToLowerInvariant()}.golden.json");
    }

    // A leased job row, so the run's progress fields are written where a worker run writes them.
    private async Task<Guid> SeedJobAsync(GoldenRun run, string jobType, string label)
    {
        var id = run.NewId();
        run.Known[id] = $"job-{label}";
        await using var db = fixture.CreateContext(new FrozenClock(Start));
        db.IntegrationJobs.Add(new IntegrationJob
        {
            Id = id,
            TenantId = run.Tenant.Id,
            ConnectionId = run.Connection.Id,
            JobType = jobType,
            PayloadJson = "{}",
            PayloadVersion = 1,
            PayloadHash = "h",
            JobDedupKey = $"outcome-pin:{label}:{id:N}",
            EffectIdempotencyKey = $"outcome-pin:{label}",
            Status = JobStatus.Leased,
            AvailableAt = Start,
            CorrelationId = $"rjg-{label}",
            CreatedAt = Start,
            Version = 1
        }.Stamped());
        await db.SaveChangesAsync();
        return id;
    }

    // A marketplace with nothing new: every list is empty and the connection test passes.
    private static GoldenMarketplace Quiet(string platform)
    {
        var port = new GoldenMarketplace();
        port.Answers["orders.Poll"] = _ => AdapterResult<AdapterPageResult<RemoteOrder>>.Success(new([], null, false, 0));
        port.Answers["orders.GetPackages"] = _ => AdapterResult<IReadOnlyList<RemoteOrder>>.Success([]);
        port.Answers["packages.Poll"] = _ => AdapterResult<AdapterPageResult<RemoteOrderPackage>>.Success(new([], null, false, 0));
        port.Answers["returns.Poll"] = _ => AdapterResult<AdapterPageResult<RemoteReturnClaim>>.Success(new([], null, false, 0));
        port.Answers["products.List"] = _ => AdapterResult<AdapterPageResult<RemoteProduct>>.Success(new([], null, false, 0));
        port.Answers["products.ListCatalog"] = _ => AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Success(new([], null, false, 0));
        port.Answers["references.Read"] = _ => AdapterResult<AdapterPageResult<RemoteReferenceItem>>.Success(new([], null, false, 0));
        port.Answers["missingInvoices.List"] = _ => AdapterResult<AdapterPageResult<RemoteMissingInvoicePackage>>.Success(new([], null, false, 0));
        port.Answers["connection.Test"] = _ => AdapterResult<ConnectionIdentity>.Success(new(platform, "PRODUCTION", "store-golden", "2026-01", "scope-golden"));
        port.Answers["connection.Discover"] = _ => AdapterResult<IReadOnlyList<CapabilityEvidence>>.Success(
        [
            new(MarketplaceCapabilities.ProductRead, "SUPPORTED", "2026-01", "PRODUCTION", "store-golden", "https://docs.example.test", "1", null, null, "golden", null, Start.AddMinutes(-1)),
            new(MarketplaceCapabilities.OrderRead, "SUPPORTED", "2026-01", "PRODUCTION", "store-golden", "https://docs.example.test", "1", null, null, "golden", null, Start.AddMinutes(-1))
        ]);
        return port;
    }
}
