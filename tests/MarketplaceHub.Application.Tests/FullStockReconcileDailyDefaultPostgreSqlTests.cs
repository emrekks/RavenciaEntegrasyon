using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence.Migrations;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// FullStockReconcileDailyDefault on PostgreSQL (owner decision of 2 Dec 2026): every marketplace connection without a stored
// schedule gets the daily default at its marketplace's time, a passive one and one with writes off included (they stay
// ineligible at run time); a saved schedule, a deleted connection and a non-marketplace connection are left alone; each
// tenant's count per marketplace is audited once; a second run inserts nothing; Down removes only the untouched defaults.
[Collection("postgres-integration")]
public sealed class FullStockReconcileDailyDefaultPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private Tenant NewTenant() => new() { Id = Guid.CreateVersion7(), Code = $"fsr-def-{Guid.NewGuid():N}"[..30], DisplayName = "fsr default", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };

    private static PlatformConnection Connection(Tenant tenant, string platform, string status = "ACTIVE", bool writes = true) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant.Id,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = platform,
        Environment = "PRODUCTION",
        DisplayName = platform,
        ExternalStoreId = $"store-{Guid.NewGuid():N}"[..20],
        Status = status,
        ApiVersion = "V1",
        SettingsJson = writes ? "{\"ExternalWritesEnabled\":true}" : "{\"ExternalWritesEnabled\":false}"
    };

    private static async Task RunAsync(AppDbContextFactory factory, string sql)
    {
        await using var db = factory();
        await db.Database.ExecuteSqlRawAsync(sql);
    }

    private delegate Infrastructure.Persistence.AppDbContext AppDbContextFactory();

    [PostgreSqlFact]
    public async Task Defaults_EveryMarketplaceConnectionWithoutASchedule_Once_AndDownKeepsSavedOnes()
    {
        var first = NewTenant();
        var second = NewTenant();
        var trendyol = Connection(first, "TRENDYOL");
        var passive = Connection(first, "PAZARAMA", status: "DISABLED");
        var writesOff = Connection(first, "SHOPIFY", writes: false);
        var saved = Connection(first, "N11");
        var deleted = Connection(first, "TRENDYOL", status: "DELETED");
        var invoices = Connection(first, "TRENDYOL_EFATURAM");
        var hepsiburada = Connection(second, "HEPSIBURADA");
        var ptt = Connection(second, "PTTAVM");
        var all = new[] { trendyol, passive, writesOff, saved, deleted, invoices, hepsiburada, ptt };
        await using (var db = fixture.CreateContext())
        {
            db.Tenants.AddRange(first, second);
            db.PlatformConnections.AddRange(all);
            db.FullStockReconcileSchedules.Add(new FullStockReconcileSchedule { Id = Guid.CreateVersion7(), TenantId = first.Id, ConnectionId = saved.Id, Frequency = FullStockReconcilePolicy.Off, Hour = 5, DayOfWeek = 3, UpdatedAt = fixture.Now });
            await db.SaveChangesAsync();
        }
        var tenants = new[] { first.Id, second.Id };
        try
        {
            for (var run = 0; run < 2; run++)
                await RunAsync(() => fixture.CreateContext(), FullStockReconcileDailyDefault.InsertDefaults);

            await using (var check = fixture.CreateContext())
            {
                var rows = await check.FullStockReconcileSchedules.AsNoTracking().Where(x => tenants.Contains(x.TenantId)).ToDictionaryAsync(x => x.ConnectionId);
                Assert.Equal(6, rows.Count);
                foreach (var connection in new[] { trendyol, passive, writesOff, hepsiburada, ptt })
                {
                    var (hour, minute) = FullStockReconcilePolicy.DefaultTime(connection.PlatformCode);
                    Assert.Equal((FullStockReconcilePolicy.Daily, hour, minute, (DateTimeOffset?)null), (rows[connection.Id].Frequency, rows[connection.Id].Hour, rows[connection.Id].Minute, rows[connection.Id].LastStartedAt));
                }
                Assert.Equal((FullStockReconcilePolicy.Off, 5, 0), (rows[saved.Id].Frequency, rows[saved.Id].Hour, rows[saved.Id].Minute));
                Assert.False(rows.ContainsKey(deleted.Id));
                Assert.False(rows.ContainsKey(invoices.Id));

                var audits = await check.AuditLogs.AsNoTracking().Where(x => tenants.Contains(x.TenantId!.Value) && x.Action == FullStockReconcilePolicy.DefaultedAuditAction)
                    .Select(x => new { x.TenantId, x.TargetId, x.Reason }).ToListAsync();
                Assert.Equal(5, audits.Count);
                Assert.Equal(["PAZARAMA", "SHOPIFY", "TRENDYOL"], audits.Where(x => x.TenantId == first.Id).Select(x => x.TargetId).Order());
                Assert.Equal(["HEPSIBURADA", "PTTAVM"], audits.Where(x => x.TenantId == second.Id).Select(x => x.TargetId).Order());
                Assert.All(audits, audit => Assert.EndsWith("; 1 bağlantı.", audit.Reason, StringComparison.Ordinal));
            }

            // A default the owner saved meanwhile stays on Down; the untouched ones go.
            await using (var db = fixture.CreateContext())
                await db.FullStockReconcileSchedules.Where(x => x.ConnectionId == hepsiburada.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.UpdatedAt, fixture.Now).SetProperty(x => x.Hour, 4));
            await RunAsync(() => fixture.CreateContext(), FullStockReconcileDailyDefault.RemoveDefaults);
            await using (var check = fixture.CreateContext())
            {
                var left = await check.FullStockReconcileSchedules.AsNoTracking().Where(x => tenants.Contains(x.TenantId)).Select(x => x.ConnectionId).ToListAsync();
                Assert.Equal(new[] { saved.Id, hepsiburada.Id }.Order(), left.Order());
            }
        }
        finally
        {
            await using var db = fixture.CreateContext();
            await db.AuditLogs.Where(x => x.TenantId != null && tenants.Contains(x.TenantId.Value)).ExecuteDeleteAsync();
            await db.FullStockReconcileSchedules.Where(x => tenants.Contains(x.TenantId)).ExecuteDeleteAsync();
            // Defaults the migration gave other tests' connections in the shared database go too.
            await db.Database.ExecuteSqlRawAsync(FullStockReconcileDailyDefault.RemoveDefaults);
            await db.IntegrationOutboxEvents.Where(x => tenants.Contains(x.TenantId)).ExecuteDeleteAsync();
            await db.PlatformConnections.Where(x => tenants.Contains(x.TenantId)).ExecuteDeleteAsync();
            await db.Tenants.Where(x => tenants.Contains(x.Id)).ExecuteDeleteAsync();
        }
    }
}
