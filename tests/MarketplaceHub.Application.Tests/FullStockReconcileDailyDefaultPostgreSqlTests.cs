using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// FullStockReconcileDailyDefault on PostgreSQL, through EF's own migrator (previous migration, Up, Down, Up again). Up: every
// production marketplace connection without a stored schedule gets the daily default at its marketplace's time, a passive
// one and one with writes off included (they stay ineligible at run time), and it first fires at the NEXT day's slot (the
// slot that has passed counts as used); a saved schedule, a deleted, a STAGE and a non-marketplace connection are left
// alone; each tenant's count per marketplace is audited once; a run that existed before reads STOCK (stock only); the check
// takes the minute. A second run of its SQL inserts nothing. Down removes the untouched defaults and the new columns.
[Collection("postgres-integration")]
public sealed class FullStockReconcileDailyDefaultPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Previous = "20261201233252_MarketplaceComparisonRowsPurged";

    private Tenant NewTenant() => new() { Id = Guid.CreateVersion7(), Code = $"fsr-def-{Guid.NewGuid():N}"[..30], DisplayName = "fsr default", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };

    private static PlatformConnection Connection(Tenant tenant, string platform, string status = "ACTIVE", bool writes = true, string environment = "PRODUCTION") => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant.Id,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = platform,
        Environment = environment,
        DisplayName = platform,
        ExternalStoreId = $"store-{Guid.NewGuid():N}"[..20],
        Status = status,
        ApiVersion = "V1",
        SettingsJson = writes ? "{\"ExternalWritesEnabled\":true}" : "{\"ExternalWritesEnabled\":false}"
    };

    private async Task MigrateAsync(string? target)
    {
        if (target is not null) await MigrationWayBack.FillUnknownOfferVatAsync(fixture);
        await using var db = fixture.CreateContext();
        await db.GetService<IMigrator>().MigrateAsync(target);
    }

    private async Task<bool> ColumnExistsAsync(string table, string column)
    {
        await using var db = fixture.CreateContext();
        return await db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM information_schema.columns WHERE table_schema = 'integration' AND table_name = {table} AND column_name = {column}").SingleAsync() == 1;
    }

    [PostgreSqlFact]
    public async Task UpAndDown_ThroughTheMigrator_DefaultEveryProductionMarketplaceConnection_NextSlotFirst_AndKeepSavedOnes()
    {
        var first = NewTenant();
        var second = NewTenant();
        var trendyol = Connection(first, "TRENDYOL");
        var passive = Connection(first, "PAZARAMA", status: "DISABLED");
        var writesOff = Connection(first, "SHOPIFY", writes: false);
        var saved = Connection(first, "N11");
        var deleted = Connection(first, "TRENDYOL", status: "DELETED");
        var invoices = Connection(first, "TRENDYOL_EFATURAM");
        var stage = Connection(first, "HEPSIBURADA", environment: "STAGE");
        var hepsiburada = Connection(second, "HEPSIBURADA");
        var ptt = Connection(second, "PTTAVM");
        var all = new[] { trendyol, passive, writesOff, saved, deleted, invoices, stage, hepsiburada, ptt };
        var runId = Guid.CreateVersion7();
        var tenants = new[] { first.Id, second.Id };
        await using (var db = fixture.CreateContext())
        {
            db.Tenants.AddRange(first, second);
            db.PlatformConnections.AddRange(all);
            db.FullStockReconcileSchedules.Add(new FullStockReconcileSchedule { Id = Guid.CreateVersion7(), TenantId = first.Id, ConnectionId = saved.Id, Frequency = FullStockReconcilePolicy.Off, Hour = 5, DayOfWeek = 3, UpdatedAt = fixture.Now });
            // A run open before the migration, as the live runs of 2 Dec 2026.
            db.FullStockReconcileRuns.Add(new FullStockReconcileRun { Id = runId, TenantId = first.Id, ConnectionId = trendyol.Id, Status = FullStockReconcilePolicy.Running, Trigger = FullStockReconcilePolicy.ManualTrigger, RequestKey = "k", PlannedJson = "[]", BatchSize = 500, PriceMode = FullStockReconcilePolicy.StockPriceMode, CreatedAt = fixture.Now, UpdatedAt = fixture.Now });
            await db.SaveChangesAsync();
        }
        try
        {
            // The state before: the run without a price mode, the schedules without a minute.
            await MigrateAsync(Previous);
            Assert.False(await ColumnExistsAsync("full_stock_reconcile_runs", "PriceMode"));
            Assert.False(await ColumnExistsAsync("full_stock_reconcile_schedules", "Minute"));

            // Up to the newest migration: the entity reads below map the columns later migrations added.
            await MigrateAsync(null);
            var appliedAt = DateTimeOffset.UtcNow;
            await using (var db = fixture.CreateContext())
                await db.Database.ExecuteSqlRawAsync(FullStockReconcileDailyDefault.InsertDefaults);

            await using (var check = fixture.CreateContext())
            {
                Assert.Equal(FullStockReconcilePolicy.StockOnlyMode, (await check.FullStockReconcileRuns.AsNoTracking().SingleAsync(x => x.Id == runId)).PriceMode);
                var rows = await check.FullStockReconcileSchedules.AsNoTracking().Where(x => tenants.Contains(x.TenantId)).ToDictionaryAsync(x => x.ConnectionId);
                Assert.Equal(6, rows.Count);
                foreach (var connection in new[] { trendyol, passive, writesOff, hepsiburada, ptt })
                {
                    var row = rows[connection.Id];
                    var (hour, minute) = FullStockReconcilePolicy.DefaultTime(connection.PlatformCode);
                    Assert.Equal((FullStockReconcilePolicy.Daily, hour, minute), (row.Frequency, row.Hour, row.Minute));
                    // No surprise first run: nothing is due now, the next day's slot is.
                    Assert.NotNull(row.LastStartedAt);
                    Assert.True(row.LastStartedAt <= appliedAt && appliedAt - row.LastStartedAt < TimeSpan.FromDays(1));
                    Assert.Null(FullStockReconcilePolicy.DueSlot(row.Frequency, row.Hour, row.DayOfWeek, row.LastStartedAt, appliedAt, row.Minute));
                    Assert.NotNull(FullStockReconcilePolicy.DueSlot(row.Frequency, row.Hour, row.DayOfWeek, row.LastStartedAt, row.LastStartedAt!.Value.AddDays(1).AddMinutes(1), row.Minute));
                }
                Assert.Equal((FullStockReconcilePolicy.Off, 5, 0), (rows[saved.Id].Frequency, rows[saved.Id].Hour, rows[saved.Id].Minute));
                Assert.False(rows.ContainsKey(deleted.Id));
                Assert.False(rows.ContainsKey(invoices.Id));
                Assert.False(rows.ContainsKey(stage.Id));

                var audits = await check.AuditLogs.AsNoTracking().Where(x => tenants.Contains(x.TenantId!.Value) && x.Action == FullStockReconcilePolicy.DefaultedAuditAction)
                    .Select(x => new { x.TenantId, x.TargetId, x.Reason }).ToListAsync();
                Assert.Equal(5, audits.Count);
                Assert.Equal(["PAZARAMA", "SHOPIFY", "TRENDYOL"], audits.Where(x => x.TenantId == first.Id).Select(x => x.TargetId).Order());
                Assert.Equal(["HEPSIBURADA", "PTTAVM"], audits.Where(x => x.TenantId == second.Id).Select(x => x.TargetId).Order());
                Assert.All(audits, audit => Assert.EndsWith("; 1 bağlantı.", audit.Reason, StringComparison.Ordinal));
            }
            // The check takes the minute.
            await using (var db = fixture.CreateContext())
                await Assert.ThrowsAsync<Npgsql.PostgresException>(() => db.FullStockReconcileSchedules.Where(x => x.ConnectionId == trendyol.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Minute, 60)));

            // A default the owner saved meanwhile stays on Down; the untouched ones and the new columns go.
            await using (var db = fixture.CreateContext())
                await db.FullStockReconcileSchedules.Where(x => x.ConnectionId == hepsiburada.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.UpdatedAt, fixture.Now).SetProperty(x => x.Hour, 4));
            await MigrateAsync(Previous);
            Assert.False(await ColumnExistsAsync("full_stock_reconcile_runs", "PriceMode"));
            Assert.False(await ColumnExistsAsync("full_stock_reconcile_schedules", "Minute"));
            await using (var check = fixture.CreateContext())
            {
                var left = await check.Database.SqlQuery<Guid>($"SELECT \"ConnectionId\" AS \"Value\" FROM integration.full_stock_reconcile_schedules WHERE \"TenantId\" = {first.Id} OR \"TenantId\" = {second.Id}").ToListAsync();
                Assert.Equal(new[] { saved.Id, hepsiburada.Id }.Order(), left.Order());
            }
        }
        finally
        {
            // Up to the newest migration: the entity reads below map the columns later migrations added.
            await MigrateAsync(null);
            await using var db = fixture.CreateContext();
            await db.AuditLogs.Where(x => x.TenantId != null && tenants.Contains(x.TenantId.Value)).ExecuteDeleteAsync();
            await db.FullStockReconcileSchedules.Where(x => tenants.Contains(x.TenantId)).ExecuteDeleteAsync();
            await db.FullStockReconcileRuns.Where(x => tenants.Contains(x.TenantId)).ExecuteDeleteAsync();
            // Defaults the migration gave other tests' connections in the shared database go too.
            await db.Database.ExecuteSqlRawAsync(FullStockReconcileDailyDefault.RemoveDefaults);
            await db.IntegrationOutboxEvents.Where(x => tenants.Contains(x.TenantId)).ExecuteDeleteAsync();
            await db.PlatformConnections.Where(x => tenants.Contains(x.TenantId)).ExecuteDeleteAsync();
            await db.Tenants.Where(x => tenants.Contains(x.Id)).ExecuteDeleteAsync();
        }
    }
}
