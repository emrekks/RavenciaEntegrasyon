using System.Globalization;
using System.Xml.Linq;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters;
using MarketplaceHub.Infrastructure.Adapters.N11;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner, 9 Dec 2026 (order 291859426420): n11 lists REQUESTED claims as "Talep Geldi" under "Onay Bekleyenler" with the
// seller's Onayla / Ret buttons, while the panel kept them under "Talep Oluşturuldu" (REQUESTED read as Created). A claim
// stored that way and read again by the 30-minute wide read (its request date long outside the 2-day narrow window) moves
// to "Aksiyon Bekleyen" with its line. A claim the buyer then withdraws (n11 CANCELLED) leaves that tab as a cancelled
// claim always did: the read never asks the state machine about a cancellation (ReturnClaimStoragePolicy), so a waiting
// claim is removed, or kept as cancelled when a decision or stock history is attached.
[Collection("postgres-integration")]
public sealed class N11ReturnRequestedPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset RequestedAt = TurkeyTime.FromLocal(new DateTime(2026, 11, 30));

    [PostgreSqlFact]
    public async Task An_old_n11_claim_still_requested_moves_to_the_action_required_tab()
    {
        var seed = await SeedAsync("N11", ReturnClaimStatus.Requested, "Created");
        Assert.Equal("REQUESTED", await TabGroupAsync(seed.ClaimId));

        var port = new SoapReturns("REQUESTED");
        await SyncAsync(seed, port, Now);

        // The wide read's window reaches back past the claim's request date.
        Assert.All(port.Windows, window => Assert.True(window.Start <= RequestedAt));
        await using var check = fixture.CreateContext();
        var stored = await check.ReturnClaims.AsNoTracking().SingleAsync(x => x.Id == seed.ClaimId);
        Assert.Equal(ReturnClaimStatus.ActionRequired, stored.Status);
        Assert.Equal("WaitingInAction", stored.RawStatus);
        Assert.Equal("ACTION_REQUIRED", stored.TabGroup);
        // n11 sends no answer deadline (iade-talepleri-servisi): none is made up.
        Assert.Null(stored.ActionDueAt);
        Assert.Equal("WaitingInAction", (await check.ReturnLines.AsNoTracking().SingleAsync(x => x.ClaimId == seed.ClaimId)).RawStatus);
        var summary = await SummaryAsync(check, seed.TenantId);
        Assert.Equal(1, summary.TabCounts["ACTION_REQUIRED"]);
        Assert.Equal(0, summary.TabCounts.GetValueOrDefault("REQUESTED"));
        Assert.Empty(await IssueCodesAsync(check, seed.TenantId));
    }

    // Owner, 18 Dec 2026 (claim 28671165): a REQUESTED claim the buyer has not shipped back is "Talep Oluşturuldu" on n11.
    // One stored as waiting before 19 Dec goes back there on its next read (no refused-transition issue), and moves to
    // "Aksiyon Bekleyen" once n11 reports the buyer's return shipment.
    [PostgreSqlFact]
    public async Task A_waiting_n11_request_never_shipped_goes_back_to_requested_until_the_buyer_ships_it()
    {
        var seed = await SeedAsync("N11", ReturnClaimStatus.ActionRequired, "WaitingInAction", trackingNumber: null);
        Assert.Equal("ACTION_REQUIRED", await TabGroupAsync(seed.ClaimId));

        var port = new SoapReturns("REQUESTED") { TrackingNumber = null };
        await SyncAsync(seed, port, Now);

        await using (var check = fixture.CreateContext())
        {
            var stored = await check.ReturnClaims.AsNoTracking().SingleAsync(x => x.Id == seed.ClaimId);
            Assert.Equal(ReturnClaimStatus.Requested, stored.Status);
            Assert.Equal("Created", stored.RawStatus);
            Assert.Equal("REQUESTED", stored.TabGroup);
            Assert.Equal("Created", (await check.ReturnLines.AsNoTracking().SingleAsync(x => x.ClaimId == seed.ClaimId)).RawStatus);
            var summary = await SummaryAsync(check, seed.TenantId);
            Assert.Equal(1, summary.TabCounts["REQUESTED"]);
            Assert.Equal(0, summary.TabCounts.GetValueOrDefault("ACTION_REQUIRED"));
            Assert.Empty(await IssueCodesAsync(check, seed.TenantId));
        }

        port.TrackingNumber = "TRK9";
        await SyncAsync(seed, port, Now.AddMinutes(31));

        await using var after = fixture.CreateContext();
        var shipped = await after.ReturnClaims.AsNoTracking().SingleAsync(x => x.Id == seed.ClaimId);
        Assert.Equal(ReturnClaimStatus.ActionRequired, shipped.Status);
        Assert.Equal("ACTION_REQUIRED", shipped.TabGroup);
        Assert.Equal(1, (await SummaryAsync(after, seed.TenantId)).TabCounts["ACTION_REQUIRED"]);
        Assert.Empty(await IssueCodesAsync(after, seed.TenantId));
    }

    // A claim the buyer had already shipped stays waiting even when a later read lacks the tracking number: only a claim
    // never shipped goes back.
    [PostgreSqlFact]
    public async Task A_waiting_n11_claim_that_was_shipped_does_not_go_back_to_requested()
    {
        var seed = await SeedAsync("N11", ReturnClaimStatus.ActionRequired, "WaitingInAction");
        await SyncAsync(seed, new SoapReturns("REQUESTED") { TrackingNumber = null }, Now);

        await using var check = fixture.CreateContext();
        var stored = await check.ReturnClaims.AsNoTracking().SingleAsync(x => x.Id == seed.ClaimId);
        Assert.Equal(ReturnClaimStatus.ActionRequired, stored.Status);
        Assert.Equal("ACTION_REQUIRED", stored.TabGroup);
    }

    // Review, 9 Dec 2026: REQUESTED now waits for the seller, and the state machine has no ActionRequired → Cancelled step.
    // A withdrawn claim never meets it: the read removes it (nothing done with it), no refused-transition issue.
    [PostgreSqlFact]
    public async Task A_waiting_n11_claim_the_buyer_withdraws_leaves_the_action_required_tab()
    {
        var seed = await SeedAsync("N11", ReturnClaimStatus.Requested, "Created");
        var port = new SoapReturns("REQUESTED");
        await SyncAsync(seed, port, Now);
        port.Status = "CANCELLED";
        await SyncAsync(seed, port, Now.AddMinutes(31));

        await using var check = fixture.CreateContext();
        Assert.False(await check.ReturnClaims.AsNoTracking().AnyAsync(x => x.Id == seed.ClaimId));
        Assert.Equal(0, (await SummaryAsync(check, seed.TenantId)).TabCounts.GetValueOrDefault("ACTION_REQUIRED"));
        Assert.Empty(await IssueCodesAsync(check, seed.TenantId));
    }

    // The same read on every marketplace: a claim waiting for the seller that the marketplace reports cancelled is removed
    // when nothing was done with it, and kept as cancelled (with the RETURN_CLAIM_CANCELLED_WITH_HISTORY issue) when the
    // owner's decision is attached (CancelledReturnClaimCleanup); never a refused transition left under Aksiyon Bekleyen.
    [PostgreSqlTheory]
    [InlineData("N11", "Cancelled", false)]
    [InlineData("N11", "Cancelled", true)]
    [InlineData("TRENDYOL", "Cancelled", false)]
    [InlineData("TRENDYOL", "Cancelled", true)]
    [InlineData("HEPSIBURADA", "Cancelled", false)]
    [InlineData("HEPSIBURADA", "Cancelled", true)]
    [InlineData("PAZARAMA", "Cancelled", false)]
    [InlineData("PAZARAMA", "Cancelled", true)]
    public async Task A_waiting_claim_reported_cancelled_is_removed_or_kept_cancelled_on_every_marketplace(string platform, string rawStatus, bool decided)
    {
        var seed = await SeedAsync(platform, ReturnClaimStatus.ActionRequired, "WaitingInAction", decided);
        var remote = new RemoteReturnClaim("28560332", seed.OrderNumber, rawStatus, null, null, null, RequestedAt.AddDays(2),
            [new RemoteReturnLine("28560332", "line-1", 1m, RawStatus: rawStatus)], "{}", null, null, null);

        await using (var db = fixture.CreateContext())
            await Processor(db, null!, Now).UpsertReturn(seed.TenantId, seed.ConnectionId, remote, CancellationToken.None);

        await using var check = fixture.CreateContext();
        var stored = await check.ReturnClaims.AsNoTracking().SingleOrDefaultAsync(x => x.Id == seed.ClaimId);
        var issues = await IssueCodesAsync(check, seed.TenantId);
        Assert.DoesNotContain("RETURN_STATUS_TRANSITION_REFUSED", issues);
        Assert.Equal(0, (await SummaryAsync(check, seed.TenantId)).TabCounts.GetValueOrDefault("ACTION_REQUIRED"));
        if (decided)
        {
            Assert.Equal(ReturnClaimStatus.Cancelled, stored!.Status);
            Assert.Contains(CancelledReturnClaimCleanup.RetainedIssueCode, issues);
        }
        else
        {
            Assert.Null(stored);
            Assert.Empty(issues);
        }
    }

    private sealed record Seeded(Guid TenantId, Guid ConnectionId, Guid ClaimId, string OrderNumber);

    private async Task<Seeded> SeedAsync(string platform, ReturnClaimStatus status, string rawStatus, bool decided = false, string? trackingNumber = "TRK1")
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"n11-req-{Guid.NewGuid():N}"[..30], DisplayName = "n11 requested", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = Now, UpdatedAt = Now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platform, Environment = "PRODUCTION", DisplayName = platform, ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1" };
        var order = new Order { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalOrderId = "291800000001", OrderNumber = "291800000001", Currency = "TRY", GrossAmount = 100m, NetAmount = 100m, OrderedAt = RequestedAt.AddDays(-5), LastRemoteModifiedAt = RequestedAt, CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "DELIVERED", CreatedAt = Now, UpdatedAt = Now, Version = 1 }.Derived();
        var orderLine = new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = order.Id, ExternalLineId = "line-1", Sku = "SKU-1", TitleSnapshot = "Ürün", OrderedQuantity = 1, DeliveredQuantity = 1, ShippedQuantity = 1, UnitPrice = 100m, VatRate = 20m, RawStatus = "Delivered", SourceSnapshotJson = """{"productId":"4455667788"}""" };
        var claim = new ReturnClaim { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, OrderId = order.Id, ExternalClaimId = "28560332", Status = status, RawStatus = rawStatus, RequestedAt = RequestedAt, LastRemoteModifiedAt = RequestedAt, CargoTrackingNumber = trackingNumber, CreatedAt = Now.AddDays(-6), UpdatedAt = Now.AddDays(-6), Version = 1 };
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.Orders.Add(order);
        db.OrderLines.Add(orderLine);
        db.ReturnClaims.Add(claim);
        db.ReturnLines.Add(new ReturnLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ClaimId = claim.Id, OrderLineId = orderLine.Id, ExternalLineId = "28560332", Quantity = 1m, RawStatus = rawStatus });
        if (decided)
            db.ReturnDecisions.Add(new ReturnDecision { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ClaimId = claim.Id, Action = "APPROVE", IdempotencyKey = $"n11-req-{Guid.NewGuid():N}", Status = "SUBMITTED", ActorUserId = Guid.CreateVersion7(), CreatedAt = Now.AddHours(-1) });
        // A regular reader: the last run ten minutes ago, the last wide read forty minutes ago, so the next run reads wide.
        db.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = "RETURNS", LastSuccessAt = Now.AddMinutes(-10), LastModifiedWatermark = Now.AddMinutes(-10), Version = 1 });
        db.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = ReturnRereadPolicy.WideCursorResource, LastSuccessAt = Now.AddMinutes(-40), Version = 1 });
        await db.SaveChangesAsync();
        return new(tenant.Id, connection.Id, claim.Id, order.OrderNumber);
    }

    private static MarketplaceJobProcessor Processor(AppDbContext db, IReturnPort returns, DateTimeOffset now) =>
        new(db, null!, null!, null!, null!, null!, null!, null!, returns, null!, null!, new ConfigurationBuilder().Build(), new FixedClock(now));

    private async Task SyncAsync(Seeded seed, SoapReturns port, DateTimeOffset now)
    {
        await using var db = fixture.CreateContext();
        var result = await Processor(db, port, now).ProcessAsync(seed.TenantId, seed.ConnectionId, MarketplaceJobTypes.ReturnSync, "{}", "n11-requested", CancellationToken.None);
        Assert.Equal(JobCompletionKind.Succeeded, result.Kind);
    }

    private static Task<ReturnSummaryView> SummaryAsync(AppDbContext db, Guid tenantId) =>
        new MarketplaceSalesService(db, new CursorCodec(new EphemeralDataProtectionProvider(), TimeProvider.System), new ConfigurationBuilder().Build(), null!, null!, null!, null!, TimeProvider.System)
            .ReturnSummaryAsync(tenantId, new ReturnListQuery(), CancellationToken.None);

    private static Task<List<string>> IssueCodesAsync(AppDbContext db, Guid tenantId) =>
        db.OperationalIssues.AsNoTracking().Where(x => x.TenantId == tenantId).Select(x => x.Code).ToListAsync();

    private async Task<string?> TabGroupAsync(Guid claimId)
    {
        await using var db = fixture.CreateContext();
        return await db.ReturnClaims.AsNoTracking().Where(x => x.Id == claimId).Select(x => x.TabGroup).SingleAsync();
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    // ClaimReturnList as n11 answers it, through the adapter's own mapper.
    private sealed class SoapReturns(string status) : IReturnPort
    {
        public string Status { get; set; } = status;
        public string? TrackingNumber { get; set; } = "TRK1";
        public List<(DateTimeOffset Start, DateTimeOffset End)> Windows { get; } = [];

        public Task<AdapterResult<AdapterPageResult<RemoteReturnClaim>>> PollAsync(AdapterContext context, ReturnPollWindow window, AdapterPageRequest page, CancellationToken cancellationToken)
        {
            Windows.Add((window.ModifiedAfter!.Value, window.ModifiedBefore!.Value));
            var requestDate = TurkeyTime.FormatWithZoneRules(RequestedAt, "dd/MM/yyyy");
            var cancelled = Status == "CANCELLED" ? "<cancelledDate>02/12/2026</cancelledDate>" : "";
            var shipment = TrackingNumber is null ? "" : $"<shipmentCompany>Kargo</shipmentCompany><trackingNumber>{TrackingNumber}</trackingNumber>";
            var response = XElement.Parse($$"""
                <ns3:ClaimReturnListResponse xmlns:ns3="http://www.n11.com/ws/schemas">
                  <result><status>success</status></result>
                  <claimReturnList>
                    <claimReturn><claimReturnId>28560332</claimReturnId><status>{{Status}}</status><executer>BUYER</executer>
                      <returnReasonType>OTHER</returnReasonType><orderNumber>291800000001</orderNumber><requestDate>{{requestDate}}</requestDate>{{cancelled}}
                      <productId>4455667788</productId><quantity>1</quantity>{{shipment}}</claimReturn>
                  </claimReturnList>
                  <pagingData><currentPage>0</currentPage><pageSize>20</pageSize><totalCount>1</totalCount><pageCount>1</pageCount></pagingData>
                </ns3:ClaimReturnListResponse>
                """);
            var number = int.Parse(page.Cursor ?? "0", NumberStyles.None, CultureInfo.InvariantCulture);
            return Task.FromResult(AdapterResult<AdapterPageResult<RemoteReturnClaim>>.Success(N11ReturnMapper.Page(response, number)));
        }

        public Task<AdapterResult<RemoteReturnClaim>> GetAsync(AdapterContext context, string externalReturnId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<IReadOnlyList<ReturnIssueReason>>> IssueReasonsAsync(AdapterContext context, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<ReturnActionResult>> ExecuteAsync(AdapterContext context, ReturnActionCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
