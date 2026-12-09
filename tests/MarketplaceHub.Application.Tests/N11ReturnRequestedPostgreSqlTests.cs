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
// to "Aksiyon Bekleyen" with its line.
[Collection("postgres-integration")]
public sealed class N11ReturnRequestedPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task An_old_n11_claim_still_requested_moves_to_the_action_required_tab()
    {
        var now = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);
        var requestedAt = TurkeyTime.FromLocal(new DateTime(2026, 11, 30));
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"n11-req-{Guid.NewGuid():N}"[..30], DisplayName = "n11 requested", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "N11", Environment = "PRODUCTION", DisplayName = "n11", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1" };
        var order = new Order { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalOrderId = "291800000001", OrderNumber = "291800000001", Currency = "TRY", GrossAmount = 100m, NetAmount = 100m, OrderedAt = requestedAt.AddDays(-5), LastRemoteModifiedAt = requestedAt, CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "DELIVERED", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var orderLine = new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = order.Id, ExternalLineId = "line-1", Sku = "SKU-1", TitleSnapshot = "Ürün", OrderedQuantity = 1, DeliveredQuantity = 1, ShippedQuantity = 1, UnitPrice = 100m, VatRate = 20m, RawStatus = "Delivered", SourceSnapshotJson = """{"productId":"4455667788"}""" };
        // As the old mapping stored it: Talep Oluşturuldu.
        var claim = new ReturnClaim { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, OrderId = order.Id, ExternalClaimId = "28560332", Status = ReturnClaimStatus.Requested, RawStatus = "Created", RequestedAt = requestedAt, LastRemoteModifiedAt = requestedAt, CargoTrackingNumber = "TRK1", CreatedAt = now.AddDays(-6), UpdatedAt = now.AddDays(-6), Version = 1 };
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(connection);
            seed.Orders.Add(order);
            seed.OrderLines.Add(orderLine);
            seed.ReturnClaims.Add(claim);
            seed.ReturnLines.Add(new ReturnLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ClaimId = claim.Id, OrderLineId = orderLine.Id, ExternalLineId = "28560332", Quantity = 1m, RawStatus = "Created" });
            // A regular reader: the last run ten minutes ago, the last wide read forty minutes ago, so this run reads wide.
            seed.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = "RETURNS", LastSuccessAt = now.AddMinutes(-10), LastModifiedWatermark = now.AddMinutes(-10), Version = 1 });
            seed.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = ReturnRereadPolicy.WideCursorResource, LastSuccessAt = now.AddMinutes(-40), Version = 1 });
            await seed.SaveChangesAsync();
        }
        Assert.Equal("REQUESTED", await TabGroupAsync(claim.Id));

        var port = new SoapReturns(requestedAt);
        await using (var db = fixture.CreateContext())
        {
            var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, null!, null!, null!, port, null!, null!, new ConfigurationBuilder().Build(), new FixedClock(now));
            var result = await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ReturnSync, "{}", "n11-requested", CancellationToken.None);
            Assert.Equal(JobCompletionKind.Succeeded, result.Kind);
        }

        // The wide read's window reaches back past the claim's request date.
        Assert.All(port.Windows, window => Assert.True(window.Start <= requestedAt));
        await using var check = fixture.CreateContext();
        var stored = await check.ReturnClaims.AsNoTracking().SingleAsync(x => x.Id == claim.Id);
        Assert.Equal(ReturnClaimStatus.ActionRequired, stored.Status);
        Assert.Equal("WaitingInAction", stored.RawStatus);
        Assert.Equal("ACTION_REQUIRED", stored.TabGroup);
        // n11 sends no answer deadline (iade-talepleri-servisi): none is made up.
        Assert.Null(stored.ActionDueAt);
        Assert.Equal("WaitingInAction", (await check.ReturnLines.AsNoTracking().SingleAsync(x => x.ClaimId == claim.Id)).RawStatus);
        var service = new MarketplaceSalesService(check, new CursorCodec(new EphemeralDataProtectionProvider(), TimeProvider.System), new ConfigurationBuilder().Build(), null!, null!, null!, null!, TimeProvider.System);
        var summary = await service.ReturnSummaryAsync(tenant.Id, new ReturnListQuery(), CancellationToken.None);
        Assert.Equal(1, summary.TabCounts["ACTION_REQUIRED"]);
        Assert.Equal(0, summary.TabCounts.GetValueOrDefault("REQUESTED"));
        Assert.False(await check.OperationalIssues.AsNoTracking().AnyAsync(x => x.TenantId == tenant.Id && x.Code == "RETURN_STATUS_UNKNOWN"));
    }

    private async Task<string?> TabGroupAsync(Guid claimId)
    {
        await using var db = fixture.CreateContext();
        return await db.ReturnClaims.AsNoTracking().Where(x => x.Id == claimId).Select(x => x.TabGroup).SingleAsync();
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    // ClaimReturnList as n11 answers it, through the adapter's own mapper: the claim is still REQUESTED.
    private sealed class SoapReturns(DateTimeOffset requestedAt) : IReturnPort
    {
        public List<(DateTimeOffset Start, DateTimeOffset End)> Windows { get; } = [];

        public Task<AdapterResult<AdapterPageResult<RemoteReturnClaim>>> PollAsync(AdapterContext context, ReturnPollWindow window, AdapterPageRequest page, CancellationToken cancellationToken)
        {
            Windows.Add((window.ModifiedAfter!.Value, window.ModifiedBefore!.Value));
            var requestDate = TurkeyTime.FormatWithZoneRules(requestedAt, "dd/MM/yyyy");
            var response = XElement.Parse($$"""
                <ns3:ClaimReturnListResponse xmlns:ns3="http://www.n11.com/ws/schemas">
                  <result><status>success</status></result>
                  <claimReturnList>
                    <claimReturn><claimReturnId>28560332</claimReturnId><status>REQUESTED</status><executer>BUYER</executer>
                      <returnReasonType>OTHER</returnReasonType><orderNumber>291800000001</orderNumber><requestDate>{{requestDate}}</requestDate>
                      <productId>4455667788</productId><quantity>1</quantity><shipmentCompany>Kargo</shipmentCompany><trackingNumber>TRK1</trackingNumber></claimReturn>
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
