using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The additive columns and table of the nightly "read, compare, send the differences" plan (2 Dec 2026, §5), through EF's
// own migrator (previous migration, Up, Down, Up again): rows that existed before read Mode FULL (runs and schedules), no
// phase, VerifyAttempts 0 and no purpose; the schedule's mode check refuses an unknown mode; the lines table comes and goes
// with the migration. Nothing else changes: the retention groups the owner's runs exactly as before.
[Collection("postgres-integration")]
public sealed class NightlyReconcileColumnsPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Previous = "20261202080746_FullStockReconcileDailyDefault";

    private async Task MigrateAsync(string? target)
    {
        if (target is not null) await MigrationWayBack.FillUnknownOfferVatAsync(fixture);
        await using var db = fixture.CreateContext();
        await db.GetService<IMigrator>().MigrateAsync(target);
    }

    private async Task<int> CountAsync(FormattableString sql)
    {
        await using var db = fixture.CreateContext();
        return await db.Database.SqlQuery<int>(sql).SingleAsync();
    }

    private Task<int> ColumnCountAsync(string schema, string table, string column) =>
        CountAsync($"SELECT count(*)::int AS \"Value\" FROM information_schema.columns WHERE table_schema = {schema} AND table_name = {table} AND column_name = {column}");

    private Task<int> TableCountAsync(string schema, string table) =>
        CountAsync($"SELECT count(*)::int AS \"Value\" FROM information_schema.tables WHERE table_schema = {schema} AND table_name = {table}");

    [PostgreSqlFact]
    public async Task UpAndDown_ThroughTheMigrator_OldRowsReadFull_AndTheLinesTableComesAndGoes()
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"nightly-{Guid.NewGuid():N}"[..30], DisplayName = "nightly", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = "t", ExternalStoreId = $"s-{Guid.NewGuid():N}"[..20], Status = "ACTIVE", ApiVersion = "V1" };
        var runId = Guid.CreateVersion7();
        var comparisonId = Guid.CreateVersion7();
        await using (var db = fixture.CreateContext())
        {
            db.Tenants.Add(tenant);
            db.PlatformConnections.Add(connection);
            await db.SaveChangesAsync();
        }
        try
        {
            await MigrateAsync(Previous);
            Assert.Equal(0, await ColumnCountAsync("integration", "full_stock_reconcile_runs", "Mode"));
            Assert.Equal(0, await ColumnCountAsync("integration", "full_stock_reconcile_schedules", "Mode"));
            Assert.Equal(0, await ColumnCountAsync("catalog", "marketplace_comparison_runs", "Purpose"));
            Assert.Equal(0, await TableCountAsync("integration", "full_stock_reconcile_lines"));
            // Rows written before the migration, as live holds them.
            await using (var db = fixture.CreateContext())
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO integration.full_stock_reconcile_schedules ("Id", "TenantId", "ConnectionId", "Frequency", "Hour", "Minute", "DayOfWeek", "UpdatedAt", "Version")
                    VALUES ({Guid.CreateVersion7()}, {tenant.Id}, {connection.Id}, 'DAILY', 1, 10, 1, {fixture.Now}, 1);
                    INSERT INTO integration.full_stock_reconcile_runs ("Id", "TenantId", "ConnectionId", "Status", "Trigger", "RequestKey", "PlannedJson", "PlannedCount", "UnitCount", "ZeroCount", "NeverSentCount", "Cursor", "ProcessedCount", "SentCount", "AppliedCount", "RejectedCount", "UnknownCount", "SkippedCount", "BatchSize", "CurrentJobLines", "PriceMode", "PriceHeldCount", "PausedSeconds", "PaceHalved", "MissingCount", "CreatedAt", "UpdatedAt", "Version")
                    VALUES ({runId}, {tenant.Id}, {connection.Id}, 'COMPLETED', 'SCHEDULED', 'k', '[]', 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 500, 0, 'STOCK_PRICE', 0, 0, false, 0, {fixture.Now}, {fixture.Now}, 1);
                    INSERT INTO catalog.marketplace_comparison_runs ("Id", "TenantId", "ConnectionId", "BatchId", "Scope", "Fields", "Status", "PagesRead", "ListingsRead", "Same", "Different", "Unmatched", "Skipped", "PassiveOffer", "SecondListing", "NotApproved", "Unreadable", "CancelRequested", "CreatedAt", "Version")
                    VALUES ({comparisonId}, {tenant.Id}, {connection.Id}, {Guid.CreateVersion7()}, 'ALL', 'STOCK', 'COMPLETED', 1, 1, 1, 0, 0, 0, 0, 0, 0, 0, false, {fixture.Now}, 1);
                    """);
            }

            await MigrateAsync(null);
            await using (var check = fixture.CreateContext())
            {
                var run = await check.FullStockReconcileRuns.AsNoTracking().SingleAsync(x => x.Id == runId);
                Assert.Equal((FullStockReconcileModes.Full, (string?)null, 0, (int?)null, (string?)null), (run.Mode, run.Phase, run.VerifyAttempts, run.DiffCount, run.OutcomeJson));
                Assert.Equal(FullStockReconcileModes.Full, (await check.FullStockReconcileSchedules.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id)).Mode);
                var comparison = await check.MarketplaceComparisonRuns.AsNoTracking().SingleAsync(x => x.Id == comparisonId);
                Assert.Null(comparison.Purpose);
                Assert.Null(comparison.ReconcileRunId);
                // The lines table takes a line.
                check.FullStockReconcileLines.Add(new FullStockReconcileLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, RunId = runId, ConnectionId = connection.Id, VariantId = Guid.CreateVersion7(), DiffFields = ",STOCK,", MarketStockAtRead = 3m, PanelStockAtRead = 5m, CreatedAt = fixture.Now, UpdatedAt = fixture.Now });
                await check.SaveChangesAsync();
            }
            // The schedule's mode check refuses an unknown mode.
            await using (var db = fixture.CreateContext())
                await Assert.ThrowsAsync<Npgsql.PostgresException>(() => db.FullStockReconcileSchedules.Where(x => x.TenantId == tenant.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Mode, "SOMETIMES")));

            await MigrateAsync(Previous);
            Assert.Equal(0, await ColumnCountAsync("integration", "full_stock_reconcile_runs", "Phase"));
            Assert.Equal(0, await TableCountAsync("integration", "full_stock_reconcile_lines"));
            Assert.Equal(1, await CountAsync($"SELECT count(*)::int AS \"Value\" FROM integration.full_stock_reconcile_runs WHERE \"Id\" = {runId}"));
        }
        finally
        {
            await MigrateAsync(null);
            await using var db = fixture.CreateContext();
            await db.FullStockReconcileLines.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await db.MarketplaceComparisonRuns.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await db.FullStockReconcileRuns.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await db.FullStockReconcileSchedules.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await db.IntegrationOutboxEvents.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await db.PlatformConnections.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await db.Tenants.Where(x => x.Id == tenant.Id).ExecuteDeleteAsync();
        }
    }

    // The retention groups a connection's runs by purpose: the owner's runs keep exactly today's rule (newest five, rows of
    // the newest two) whatever the nightly reads add; the nightly reads keep 30 days of summaries and the rows of the last 3.
    [Fact]
    public void Retention_KeepsTheOwnersHistory_ApartFromTheNightlyReads()
    {
        var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        var tenant = Guid.CreateVersion7();
        var connection = Guid.CreateVersion7();
        var manual = Enumerable.Range(0, 7).Select(day => (Id: Guid.CreateVersion7(), TenantId: tenant, ConnectionId: connection, Purpose: (string?)null, CreatedAt: now.AddDays(-day), RowsPurged: false)).ToList();
        var nightly = Enumerable.Range(0, 35).Select(day => (Id: Guid.CreateVersion7(), TenantId: tenant, ConnectionId: connection, Purpose: (string?)MarketplaceComparisonPurposes.NightlyRead, CreatedAt: now.AddDays(-day).AddHours(-10), RowsPurged: false)).ToList();
        var verify = Enumerable.Range(0, 2).Select(day => (Id: Guid.CreateVersion7(), TenantId: tenant, ConnectionId: connection, Purpose: (string?)MarketplaceComparisonPurposes.NightlyVerify, CreatedAt: now.AddDays(-day).AddHours(-9), RowsPurged: false)).ToList();
        var settings = MarketplaceComparisonRetention.Settings.Default;

        var (remove, purge) = MarketplaceComparisonRetention.PlanAll(manual.Concat(nightly).Concat(verify), settings, MarketplaceComparisonRetention.Settings.NightlyDefault, now);

        // The owner's own runs: as MarketplaceComparisonRetention.Plan says for them alone (today's rule).
        var alone = MarketplaceComparisonRetention.Plan(manual.Select(x => (x.Id, x.CreatedAt, x.RowsPurged)).ToList(), settings, now);
        Assert.Equal(alone.Remove.Order(), remove.Where(manual.Select(x => x.Id).Contains).Order());
        Assert.Equal(alone.PurgeRows.Order(), purge.Where(manual.Select(x => x.Id).Contains).Order());
        Assert.Equal(2, manual.Count(x => remove.Contains(x.Id)));
        // Nightly reads: older than 30 days go; of those kept, all but the newest three lose their rows.
        Assert.Equal(nightly.Where(x => x.CreatedAt < now.AddDays(-30)).Select(x => x.Id).Order(), remove.Where(nightly.Select(x => x.Id).Contains).Order());
        Assert.Equal(nightly.Count(x => x.CreatedAt >= now.AddDays(-30)) - 3, purge.Count(nightly.Select(x => x.Id).Contains));
        // The proofs keep their own group: two of them, both whole.
        Assert.DoesNotContain(remove.Concat(purge), verify.Select(x => x.Id).Contains);
        // L17-4: a check every hour keeps its 30 days too: the days decide, not the number of runs.
        var hourly = Enumerable.Range(0, 24 * 35).Select(hour => (Id: Guid.CreateVersion7(), TenantId: tenant, ConnectionId: connection, Purpose: (string?)MarketplaceComparisonPurposes.NightlyRead, CreatedAt: now.AddHours(-hour), RowsPurged: false)).ToList();
        var (hourlyRemove, _) = MarketplaceComparisonRetention.PlanAll(hourly, settings, MarketplaceComparisonRetention.Settings.NightlyDefault, now);
        Assert.Equal(hourly.Where(x => x.CreatedAt < now.AddDays(-30)).Select(x => x.Id).Order(), hourlyRemove.Order());
        Assert.Equal(MarketplaceComparisonPurposes.Manual, MarketplaceComparisonPurposes.Group(null));
        Assert.Equal(MarketplaceComparisonPurposes.Manual, MarketplaceComparisonPurposes.Group("SOMETHING"));
    }
}
