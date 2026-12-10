using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-002 (big job 7, F5): the Returns page's card columns (ReturnClaim.TabGroup, CardSplit, ApprovedAt) as the claim ingestion
// (ReturnIngestionService.UpsertReturn, the one writer of claims and their lines) leaves them in the database, step by step, and what
// an equal re-read leaves alone. Written against the code that fills the columns in a SaveChanges hook (ReturnCardColumns.BeforeSaveAsync /
// AfterSaveAsync); whatever later fills them where the claims are written must leave these rows as they are.
[Collection("postgres-integration")]
public sealed class ReturnCardColumnsIngestionCharacterizationPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    private sealed record Seeded(Guid TenantId, Guid ConnectionId, Guid OrderId);

    private async Task<Seeded> SeedAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"retcols-{Guid.NewGuid():N}", DisplayName = "retcols", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = "TRENDYOL",
            Environment = "PRODUCTION",
            DisplayName = "Trendyol",
            ExternalStoreId = $"s-{Guid.NewGuid():N}",
            Status = "ACTIVE",
            ApiVersion = "V1",
            Version = 1
        };
        var order = new Order
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            ExternalOrderId = "RC-ORDER",
            OrderNumber = "RC-ORDER",
            Currency = "TRY",
            OrderedAt = T0.AddDays(-5),
            LastRemoteModifiedAt = T0.AddDays(-5),
            CustomerSnapshotJson = "{}",
            ShipmentAddressSnapshotJson = "{}",
            InvoiceAddressSnapshotJson = "{}",
            DerivedStatus = "DELIVERED",
            CreatedAt = T0.AddDays(-5),
            UpdatedAt = T0.AddDays(-5),
            Version = 1
        }.Derived();
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.Orders.Add(order);
        foreach (var id in new[] { "ol-1", "ol-2" })
            db.OrderLines.Add(new OrderLine
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                OrderId = order.Id,
                ExternalLineId = id,
                Sku = id,
                TitleSnapshot = id,
                OrderedQuantity = 1,
                ShippedQuantity = 1,
                DeliveredQuantity = 1,
                UnitPrice = 10m,
                RawStatus = "Delivered",
                Version = 1
            });
        await db.SaveChangesAsync();
        return new Seeded(tenant.Id, connection.Id, order.Id);
    }

    private static RemoteReturnClaim Claim(string rawStatus, DateTimeOffset modifiedAt, params (string Line, string Status)[] lines) => new(
        "RC-CLAIM", "RC-ORDER", rawStatus, "reason", "reason text", null, modifiedAt,
        [.. lines.Select(x => new RemoteReturnLine($"rl-{x.Line}", x.Line, 1m, null, x.Status))], "{}");

    private async Task UpsertAsync(Seeded seeded, RemoteReturnClaim remote)
    {
        await using var db = fixture.CreateContext();
        var run = new JobRunContext();
        var orders = new OrderIngestionService(db, new IssueRecorder(db), new SyncCursorStore(db), fixture.TimeProvider, null, run);
        var returns = new ReturnIngestionService(db, new IssueRecorder(db), fixture.TimeProvider, new ConfigurationBuilder().Build(), orders, run);
        await returns.UpsertReturn(seeded.TenantId, seeded.ConnectionId, remote, CancellationToken.None);
    }

    private sealed record Stored(string Status, string? TabGroup, bool? CardSplit, DateTimeOffset? ApprovedAt, long Version, DateTimeOffset UpdatedAt, string Lines, int Events);

    private async Task<Stored> StoredAsync(Seeded seeded)
    {
        await using var db = fixture.CreateContext();
        var claim = await db.ReturnClaims.AsNoTracking().SingleAsync(x => x.TenantId == seeded.TenantId);
        var lines = await db.ReturnLines.AsNoTracking().Where(x => x.ClaimId == claim.Id).OrderBy(x => x.ExternalLineId).Select(x => $"{x.ExternalLineId}:{x.RawStatus}").ToListAsync();
        var events = await db.IntegrationOutboxEvents.AsNoTracking().CountAsync(x => x.TenantId == seeded.TenantId && x.AggregateId == claim.Id);
        return new Stored(claim.Status.ToString(), claim.TabGroup, claim.CardSplit, claim.ApprovedAt, claim.Version, claim.UpdatedAt, string.Join(",", lines), events);
    }

    [PostgreSqlFact]
    public async Task EachReadOfTheClaim_LeavesTheCardColumnsTheRuleGives()
    {
        var seeded = await SeedAsync();

        await UpsertAsync(seeded, Claim("WaitingInAction", T0, ("ol-1", "WaitingInAction"), ("ol-2", "WaitingInAction")));
        var created = await StoredAsync(seeded);
        Assert.Equal(("ActionRequired", "ACTION_REQUIRED", false, (DateTimeOffset?)null), (created.Status, created.TabGroup, created.CardSplit, created.ApprovedAt));

        // One line accepted beside one still waiting: the claim may split.
        await UpsertAsync(seeded, Claim("WaitingInAction", T0.AddMinutes(5), ("ol-1", "Accepted"), ("ol-2", "WaitingInAction")));
        var split = await StoredAsync(seeded);
        Assert.Equal(("ActionRequired", "ACTION_REQUIRED", true, (DateTimeOffset?)null), (split.Status, split.TabGroup, split.CardSplit, split.ApprovedAt));
        Assert.True(split.Version > created.Version);

        // Both lines accepted and the claim approved: the approved tab, the approval date is the claim's last change.
        await UpsertAsync(seeded, Claim("Accepted", T0.AddMinutes(10), ("ol-1", "Accepted"), ("ol-2", "Accepted")));
        var approved = await StoredAsync(seeded);
        Assert.Equal(("Approved", "APPROVED", false, (DateTimeOffset?)T0.AddMinutes(10)), (approved.Status, approved.TabGroup, approved.CardSplit, approved.ApprovedAt));
    }

    [PostgreSqlFact]
    public async Task AnEqualReReadOfTheClaim_ChangesNoRowAndSendsNoEvent()
    {
        var seeded = await SeedAsync();
        var remote = Claim("Accepted", T0.AddMinutes(10), ("ol-1", "Accepted"), ("ol-2", "Accepted"));
        await UpsertAsync(seeded, remote);
        var before = await StoredAsync(seeded);

        await UpsertAsync(seeded, remote);
        await UpsertAsync(seeded, remote);

        Assert.Equal(before, await StoredAsync(seeded));
    }
}
