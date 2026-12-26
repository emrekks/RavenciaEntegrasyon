using System.Reflection;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using MarketplaceHub.Infrastructure.Adapters.N11;
using MarketplaceHub.Infrastructure.Adapters.Pazarama;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The panel reads a return stored as Suspended (written by a release that stores it, then rolled back to this one) on every
// screen and in the return read, but stores none itself.
public sealed class ReturnSuspendedNeverWrittenTests
{
    [Fact]
    public void No_status_word_of_any_marketplace_is_read_as_suspended()
    {
        var words = TrendyolHttpClient.ClaimStatuses
            .Concat(PrivateWords(typeof(HepsiburadaHttpClient), "ClaimStatuses"))
            .Concat(new[] { "REQUESTED", "APPROVAL_WAITING", "PENDING", "PENDED", "APPROVED", "DENIED", "CANCELLED", "MANUAL_REFUND", "SUSPENDED" }
                .SelectMany(word => new[] { N11ReturnMapper.ClaimStatus(word, null), N11ReturnMapper.ClaimStatus(word, "TRACK-1") }))
            .Concat(Enumerable.Range(0, 20).Select(code => PazaramaReturnMapper.CanonicalStatus(code)))
            .Append(PazaramaReturnMapper.CanonicalStatus(null))
            // PTT AVM's returned lines, Shopify's return words, and the word itself.
            .Concat(["Completed", "REQUESTED", "OPEN", "CLOSED", "DECLINED", "CANCELED", "Suspended", "ON_HOLD", ""])
            .ToList();
        Assert.Contains("InAnalysis", words);
        Assert.Contains("AwaitingPreApproval", words);
        Assert.All(words, word =>
        {
            Assert.NotEqual(ReturnClaimStatus.Suspended, MarketplaceReturnStatus.Canonicalize(word));
            Assert.NotEqual(ReturnClaimStatus.Suspended, MarketplaceReturnStatus.Canonicalize(word, "https://kargo.example/1"));
        });
        // The whole table, a word added to it later included.
        Assert.Empty(MarketplaceReturnStatus.WordsOf(ReturnClaimStatus.Suspended));
    }

    [Fact]
    public void A_suspended_claim_moves_on_with_the_next_read_and_no_claim_moves_to_it()
    {
        foreach (var status in Enum.GetValues<ReturnClaimStatus>())
        {
            Assert.True(ReturnClaimStateMachine.CanTransition(ReturnClaimStatus.Suspended, status));
            Assert.Equal(status == ReturnClaimStatus.Suspended, ReturnClaimStateMachine.CanTransition(status, ReturnClaimStatus.Suspended));
        }
    }

    [Theory]
    [InlineData("InAnalysis")]
    [InlineData("WaitingInAction")]
    [InlineData(null)]
    public void A_suspended_claim_says_nothing_of_a_decision_sent(string? rawStatus) =>
        Assert.Equal(EffectVerdict.Unknown, ExternalEffectJudgement.ReturnClaim(ReturnClaimStatus.Suspended, rawStatus));

    private static string[] PrivateWords(Type type, string field) =>
        (string[])type.GetField(field, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
}

[Collection("postgres-integration")]
public sealed class ReturnSuspendedReadPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Day = new(2026, 12, 19);

    // staleColumns: the status was changed past the save hook, so the list columns still say the old tab and the page computes.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Every_return_screen_and_the_report_read_a_stored_suspended_claim(bool staleColumns)
    {
        var seed = await SeedAsync("TRENDYOL", staleColumns ? ReturnClaimStatus.ActionRequired : ReturnClaimStatus.Suspended);
        try
        {
            string? waitingReport = null;
            if (staleColumns)
            {
                waitingReport = await ReportAsync(seed.TenantId);
                await using var write = fixture.CreateContext();
                await write.Database.ExecuteSqlAsync($"""UPDATE sales.return_claims SET "Status" = 'Suspended' WHERE "Id" = {seed.ClaimId}""");
            }

            await using var db = fixture.CreateContext();
            var claim = await db.ReturnClaims.AsNoTracking().SingleAsync(x => x.Id == seed.ClaimId);
            Assert.Equal((ReturnClaimStatus.Suspended, staleColumns ? "ACTION_REQUIRED" : "SUSPENDED"), (claim.Status, claim.TabGroup));
            Assert.Equal(staleColumns ? [seed.TenantId] : [], (await ReturnCardColumns.StaleTenantsAsync(db, CancellationToken.None)).Where(id => id == seed.TenantId));

            var sales = Sales(db);
            var counts = (await sales.ReturnSummaryAsync(seed.TenantId, new ReturnListQuery(), CancellationToken.None)).TabCounts;
            Assert.Equal(["ALL", "SUSPENDED"], counts.Where(tab => tab.Value == 1).Select(tab => tab.Key).Order());
            Assert.All(counts.Where(tab => tab.Key is not ("ALL" or "SUSPENDED")), tab => Assert.Equal(0, tab.Value));
            foreach (var tab in ReturnQueryService.ReturnTabs)
                foreach (var latest in new[] { false, true })
                {
                    var page = await sales.ReturnsAsync(seed.TenantId, 50, null, new ReturnListQuery(Status: tab), latest, CancellationToken.None);
                    Assert.Equal(counts[tab], page.Items.Count);
                    Assert.All(page.Items, item => Assert.Equal((seed.ClaimId, "SUSPENDED"), (item.Id, item.Status)));
                }

            // No decision is offered, although the store's capability lists some, and one sent anyway is refused.
            var detail = (await sales.ReturnAsync(seed.TenantId, seed.ClaimId, CancellationToken.None)).Value!;
            Assert.Equal("SUSPENDED", detail.Status);
            Assert.Empty(detail.AllowedActions);
            var refused = await sales.ProcessReturnActionInstantAsync(seed.TenantId, Guid.NewGuid(), seed.ClaimId, claim.Version, new("APPROVE", null, null, []), "suspended:approve", "suspended", CancellationToken.None);
            Assert.Equal("RETURN_ACTION_NOT_ALLOWED", refused.Error?.Code);

            // The report counts it as it counts a claim still waiting for a decision.
            var report = await ReportAsync(seed.TenantId);
            if (waitingReport is not null) Assert.Equal(waitingReport, report);
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // The open-return read follows the stored claim and settles it by the marketplace's word; the check's own words are read as
    // waiting for the seller, never stored as Suspended again.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL", "InAnalysis", ReturnClaimStatus.ActionRequired)]
    [InlineData("TRENDYOL", "WaitingFraudCheck", ReturnClaimStatus.ActionRequired)]
    [InlineData("TRENDYOL", "Accepted", ReturnClaimStatus.Approved)]
    [InlineData("TRENDYOL", "Rejected", ReturnClaimStatus.Rejected)]
    [InlineData("TRENDYOL", "BrandNewWord", ReturnClaimStatus.Unknown)]
    [InlineData("N11", "WaitingInAction", ReturnClaimStatus.ActionRequired)]
    public async Task The_open_return_read_settles_a_stored_suspended_claim(string platformCode, string word, ReturnClaimStatus expected)
    {
        var seed = await SeedAsync(platformCode, ReturnClaimStatus.Suspended);
        try
        {
            var port = new OneClaimPort(word);
            await using (var db = fixture.CreateContext())
            {
                var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, null!, null!, null!, port, null!, null!, new ConfigurationBuilder().Build(), new FixedClock(Now));
                var result = await processor.ProcessAsync(seed.TenantId, seed.ConnectionId, MarketplaceJobTypes.ReturnStatusSync, "{}", "suspended-read", CancellationToken.None);
                Assert.True(result.Succeeded, result.ToString());
            }
            Assert.Equal(["SR-CLAIM"], port.Reads);
            await using var after = fixture.CreateContext();
            Assert.Equal(expected, (await after.ReturnClaims.AsNoTracking().SingleAsync(x => x.Id == seed.ClaimId)).Status);
            Assert.DoesNotContain("RETURN_STATUS_TRANSITION_REFUSED", await after.OperationalIssues.AsNoTracking().Where(x => x.TenantId == seed.TenantId).Select(x => x.Code).ToListAsync());
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    private sealed record Seed(Guid TenantId, Guid ConnectionId, Guid ClaimId);

    private static MarketplaceSalesService Sales(AppDbContext db) =>
        new(db, new CursorCodec(new EphemeralDataProtectionProvider(), TimeProvider.System), new ConfigurationBuilder().Build(), null!, null!, null!, null!, new FixedClock(Now));

    private async Task<string> ReportAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        var result = await new ReportsService(db, new FixedClock(Now)).SalesAsync(tenantId, new ReportSalesQuery(Day, Day, null, null, null, false), CancellationToken.None);
        Assert.True(result.Succeeded, result.Error?.Message);
        return JsonSerializer.Serialize(result.Value);
    }

    private async Task<Seed> SeedAsync(string platformCode, ReturnClaimStatus status)
    {
        var at = Now.AddDays(-1);
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"suspended-{Guid.NewGuid():N}", DisplayName = "suspended", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = at, UpdatedAt = at, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platformCode, Environment = "PRODUCTION", DisplayName = platformCode, ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1" };
        var capability = new PlatformCapability { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, Code = MarketplaceCapabilities.ReturnWrite, SupportLevel = CapabilitySupportLevel.Supported, ApiVersion = "V1", Environment = "PRODUCTION", StoreScope = connection.ExternalStoreId, ConstraintsJson = """{"allowedActions":["APPROVE","REJECT"]}""" };
        var order = new Order { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalOrderId = "SR-ORDER", OrderNumber = "SR-ORDER", Currency = "TRY", GrossAmount = 100m, NetAmount = 100m, OrderedAt = at, LastRemoteModifiedAt = at, CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "DELIVERED", CreatedAt = at, UpdatedAt = at, Version = 1 }.Derived();
        var line = new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = order.Id, ExternalLineId = "line-1", Sku = "SKU-1", TitleSnapshot = "Ürün", OrderedQuantity = 1, DeliveredQuantity = 1, ShippedQuantity = 1, UnitPrice = 100m, VatRate = 20m, RawStatus = "Delivered" };
        var claim = new ReturnClaim { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, OrderId = order.Id, ExternalClaimId = "SR-CLAIM", Status = status, RawStatus = "InAnalysis", RequestedAt = at, LastRemoteModifiedAt = at, CreatedAt = at, UpdatedAt = at, Version = 1 };
        await using var db = fixture.CreateContext();
        db.AddRange(tenant, connection, capability, order, line, claim);
        db.ReturnLines.Add(new ReturnLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ClaimId = claim.Id, OrderLineId = line.Id, ExternalLineId = "SR-1", Quantity = 1m, RawStatus = "InAnalysis" });
        await db.SaveChangesAsync();
        return new(tenant.Id, connection.Id, claim.Id);
    }

    private async Task CleanupAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.OperationalIssues.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnDecisions.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnClaims.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OrderLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Orders.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.SyncCursors.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformCapabilities.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(row => row.Id == tenantId).ExecuteDeleteAsync();
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class OneClaimPort(string word) : IReturnPort
    {
        public List<string> Reads { get; } = [];

        public Task<AdapterResult<AdapterPageResult<RemoteReturnClaim>>> PollAsync(AdapterContext context, ReturnPollWindow window, AdapterPageRequest page, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<AdapterResult<RemoteReturnClaim>> GetAsync(AdapterContext context, string externalReturnId, CancellationToken cancellationToken)
        {
            Reads.Add(externalReturnId);
            return Task.FromResult(AdapterResult<RemoteReturnClaim>.Success(new(externalReturnId, "SR-ORDER", word, null, null, null, Now,
                [new RemoteReturnLine("SR-1", "line-1", 1m, RawStatus: word)], "{}")));
        }

        public Task<AdapterResult<IReadOnlyList<ReturnIssueReason>>> IssueReasonsAsync(AdapterContext context, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<AdapterResult<ReturnActionResult>> ExecuteAsync(AdapterContext context, ReturnActionCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
