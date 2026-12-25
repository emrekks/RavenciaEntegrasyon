using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// L96-1: a return Trendyol takes into its own check (WaitingFraudCheck, InAnalysis) is listed under "Askıda İadeler" with no
// decision offered, is not counted as waiting for the seller, is still followed, and moves on once Trendyol decides.
[Collection("postgres-integration")]
public sealed class ReturnUnderMarketplaceReviewPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);

    [PostgreSqlTheory]
    [InlineData(ReturnClaimStatus.ActionRequired, "WaitingInAction", "WaitingFraudCheck", "Accepted", "APPROVED")]
    [InlineData(ReturnClaimStatus.Approved, "Accepted", "WaitingFraudCheck", "Rejected", "REJECTED")]
    [InlineData(ReturnClaimStatus.Rejected, "Rejected", "InAnalysis", "Accepted", "APPROVED")]
    [InlineData(ReturnClaimStatus.ActionRequired, "WaitingFraudCheck", "WaitingFraudCheck", "WaitingInAction", "ACTION_REQUIRED")]
    public async Task It_waits_under_suspended_without_buttons_until_trendyol_decides(ReturnClaimStatus stored, string storedWord, string reviewWord, string decidedWord, string decidedTab)
    {
        var seed = await SeedAsync(stored, storedWord);
        try
        {
            await ReadAsync(seed, reviewWord, Now);
            await using (var db = fixture.CreateContext())
            {
                var sales = Sales(db);
                Assert.Equal(seed.ClaimId, Assert.Single((await sales.ReturnsAsync(seed.TenantId, 50, null, new ReturnListQuery(Status: "SUSPENDED"), false, CancellationToken.None)).Items).Id);
                Assert.Empty((await sales.ReturnsAsync(seed.TenantId, 50, null, new ReturnListQuery(Status: "ACTION_REQUIRED"), false, CancellationToken.None)).Items);
                var counts = (await sales.ReturnSummaryAsync(seed.TenantId, new ReturnListQuery(), CancellationToken.None)).TabCounts;
                Assert.Equal((1, 0), (counts["SUSPENDED"], counts["ACTION_REQUIRED"]));
                var claim = await db.ReturnClaims.AsNoTracking().SingleAsync(x => x.Id == seed.ClaimId);
                Assert.Equal(("SUSPENDED", false), (claim.TabGroup, claim.CardSplit));
                Assert.DoesNotContain(claim.Status, DashboardMetricPolicy.PendingReturnStatuses);
                Assert.Empty((await sales.ReturnAsync(seed.TenantId, seed.ClaimId, CancellationToken.None)).Value!.AllowedActions);
                var refused = await sales.ProcessReturnActionInstantAsync(seed.TenantId, Guid.NewGuid(), seed.ClaimId, claim.Version, new("APPROVE", null, null, []), "review:approve", "review", CancellationToken.None);
                Assert.Equal("RETURN_ACTION_NOT_ALLOWED", refused.Error?.Code);
                // The open-return follow-up keeps reading it, so Trendyol's decision reaches the panel by itself.
                Assert.True(ReturnCadencePolicy.IsOpen(claim.Status));
                Assert.True(await ReturnReadService.ReturnLifecycleCandidates(db.ReturnClaims, seed.TenantId, seed.ConnectionId, "TRENDYOL").AnyAsync(x => x.Id == seed.ClaimId));
            }
            await ReadAsync(seed, decidedWord, Now.AddHours(1));
            await using var after = fixture.CreateContext();
            Assert.Equal(decidedTab, (await after.ReturnClaims.AsNoTracking().SingleAsync(x => x.Id == seed.ClaimId)).TabGroup);
            Assert.Empty(await after.OperationalIssues.AsNoTracking().Where(x => x.TenantId == seed.TenantId).Select(x => x.Code).ToListAsync());
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // The owner's "Değişim Onaylandı" and "Kargoya Verildi" marks wait for Trendyol's outcome: its check alone takes neither away.
    // Meanwhile the return reads as under check, not as an exchange made; accepted after all, the marks lapse and the owner is told.
    [PostgreSqlTheory]
    [InlineData("InAnalysis", "Rejected", true)]
    [InlineData("WaitingFraudCheck", "Rejected", true)]
    [InlineData("InAnalysis", "Accepted", false)]
    public async Task The_owners_exchange_marks_stand_through_the_check(string reviewWord, string decidedWord, bool kept)
    {
        var seed = await SeedAsync(ReturnClaimStatus.Rejected, "Rejected");
        try
        {
            var shippedAt = Now.AddHours(-3);
            await using (var db = fixture.CreateContext())
            {
                var claim = await db.ReturnClaims.SingleAsync(x => x.Id == seed.ClaimId);
                (claim.CustomerRequest, claim.ResolvedWith, claim.ResolvedWithSource) = (ReturnCustomerRequestPolicy.Change, ReturnCustomerRequestPolicy.Change, ReturnCustomerRequestPolicy.ManualSource);
                (claim.ReplacementShippedAt, claim.ReplacementShippedSource) = (shippedAt, ReturnCustomerRequestPolicy.ManualSource);
                await db.SaveChangesAsync();
            }

            await ReadAsync(seed, reviewWord, Now);
            Assert.Equal(("SUSPENDED", "MANUAL", (DateTimeOffset?)shippedAt, 0), await MarksAsync(seed));
            await using (var db = fixture.CreateContext())
            {
                Assert.False(Assert.Single((await Sales(db).ReturnsAsync(seed.TenantId, 50, null, new ReturnListQuery(Status: "SUSPENDED"), false, CancellationToken.None)).Items).ExchangeApproved);
                Assert.False((await Sales(db).ReturnAsync(seed.TenantId, seed.ClaimId, CancellationToken.None)).Value!.ExchangeApproved);
            }

            await ReadAsync(seed, decidedWord, Now.AddHours(1));
            Assert.Equal(kept ? ("APPROVED", "MANUAL", (DateTimeOffset?)shippedAt, 0) : ("APPROVED", null, null, 1), await MarksAsync(seed));
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    private async Task<(string? Tab, string? MarkSource, DateTimeOffset? ShippedAt, int Issues)> MarksAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        var claim = await db.ReturnClaims.AsNoTracking().SingleAsync(x => x.Id == seed.ClaimId);
        return (claim.TabGroup, claim.ResolvedWithSource, claim.ReplacementShippedAt, await db.OperationalIssues.CountAsync(x => x.TenantId == seed.TenantId));
    }

    private sealed record Seed(Guid TenantId, Guid ConnectionId, Guid ClaimId, string OrderNumber);

    private static MarketplaceSalesService Sales(AppDbContext db) =>
        new(db, new CursorCodec(new EphemeralDataProtectionProvider(), TimeProvider.System), new ConfigurationBuilder().Build(), null!, null!, null!, null!, TimeProvider.System);

    private async Task ReadAsync(Seed seed, string word, DateTimeOffset modifiedAt)
    {
        await using var db = fixture.CreateContext();
        var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), TimeProvider.System);
        await processor.UpsertReturn(seed.TenantId, seed.ConnectionId, new RemoteReturnClaim("RV-CLAIM", seed.OrderNumber, word, null, null, null, modifiedAt,
            [new RemoteReturnLine("RV-1", "line-1", 1m, RawStatus: word)], "{}", null, null, null), CancellationToken.None);
        await db.SaveChangesAsync();
    }

    private async Task<Seed> SeedAsync(ReturnClaimStatus status, string rawStatus)
    {
        var at = Now.AddDays(-1);
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"review-{Guid.NewGuid():N}", DisplayName = "review", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = at, UpdatedAt = at, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = "Trendyol", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1" };
        var order = new Order { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalOrderId = "RV-ORDER", OrderNumber = "RV-ORDER", Currency = "TRY", GrossAmount = 100m, NetAmount = 100m, OrderedAt = at, LastRemoteModifiedAt = at, CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "DELIVERED", CreatedAt = at, UpdatedAt = at, Version = 1 }.Derived();
        var line = new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = order.Id, ExternalLineId = "line-1", Sku = "SKU-1", TitleSnapshot = "Ürün", OrderedQuantity = 1, DeliveredQuantity = 1, ShippedQuantity = 1, UnitPrice = 100m, VatRate = 20m, RawStatus = "Delivered" };
        var claim = new ReturnClaim { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, OrderId = order.Id, ExternalClaimId = "RV-CLAIM", Status = status, RawStatus = rawStatus, LastRemoteModifiedAt = at, CreatedAt = at, UpdatedAt = at, Version = 1 };
        await using var db = fixture.CreateContext();
        db.AddRange(tenant, connection, order, line, claim);
        db.ReturnLines.Add(new ReturnLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ClaimId = claim.Id, OrderLineId = line.Id, ExternalLineId = "RV-1", Quantity = 1m, RawStatus = rawStatus });
        await db.SaveChangesAsync();
        return new(tenant.Id, connection.Id, claim.Id, order.OrderNumber);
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
        await db.PlatformConnections.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(row => row.Id == tenantId).ExecuteDeleteAsync();
    }
}
