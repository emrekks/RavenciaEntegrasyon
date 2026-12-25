using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The Pazaryeri Karşılaştırması list holds each marketplace connection's newest run; its history, a page at a time, the owner's
// own runs and the last seven days' reads of the stock and price check (owner, 25 Dec 2026), newest first.
[Collection("postgres-integration")]
public sealed class MarketplaceComparisonRunListPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task OwnRuns_TheNewestIsListed_TheRestArePagedInTheHistory()
    {
        var now = fixture.Now.ToUniversalTime();
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"cmp-{Guid.NewGuid():N}"[..30], DisplayName = "cmp", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = "Trendyol", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}" };
        // Index 0 is the newest; stored oldest last and not in order, so the answer's order comes from the read.
        var runs = Enumerable.Range(0, 62).Select(index => new MarketplaceComparisonRun
        {
            Id = Guid.NewGuid(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            BatchId = Guid.NewGuid(),
            Scope = MarketplaceComparisonPolicy.ScopeAll,
            Fields = MarketplaceComparisonFields.Stock,
            Status = MarketplaceComparisonStatuses.Completed,
            CreatedAt = now.AddHours(-index),
            CompletedAt = now.AddHours(-index).AddMinutes(2),
            Version = 1
        }).ToList();
        try
        {
            await using (var seed = fixture.CreateContext())
            {
                seed.Tenants.Add(tenant);
                seed.PlatformConnections.Add(connection);
                seed.MarketplaceComparisonRuns.AddRange(runs.OrderBy(run => run.Id));
                await seed.SaveChangesAsync();
            }

            await using var db = fixture.CreateContext();
            var service = new MarketplaceComparisonService(db, fixture.TimeProvider);
            var card = Assert.Single(await service.RunsAsync(tenant.Id, CancellationToken.None));
            Assert.Equal((runs[0].Id, 61), (card.Id, card.HistoryCount));
            var second = await service.HistoryAsync(tenant.Id, connection.Id, 2, 25, CancellationToken.None);
            Assert.Equal((2, 25, 61), (second.Page, second.PageSize, second.TotalCount));
            Assert.Equal(runs.Skip(26).Take(25).Select(run => run.Id), second.Items.Select(view => view.Id));
            // Another tenant sees nothing of it.
            Assert.Empty((await service.HistoryAsync(Guid.CreateVersion7(), connection.Id, 1, 25, CancellationToken.None)).Items);
            Assert.Equal(runs[^1].Id, (await service.RunAsync(tenant.Id, runs[^1].Id, CancellationToken.None)).Value!.Id);
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.MarketplaceComparisonRuns.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
        }
    }

    // L17-1: the hourly checks of one marketplace pushed the owner's own runs and a marketplace read once a day (PTT AVM) off a
    // list of the tenant's sixty newest.
    [PostgreSqlFact]
    public async Task HourlyChecks_TheHistoryHoldsSevenDaysOfThem_BesideTheOwnersRuns()
    {
        var now = fixture.Now.ToUniversalTime();
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"cmp-{Guid.NewGuid():N}"[..30], DisplayName = "cmp", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        PlatformConnection Connection(string platform) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platform, Environment = "PRODUCTION", DisplayName = platform, ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}" };
        var (trendyol, pttAvm) = (Connection("TRENDYOL"), Connection("PTTAVM"));
        MarketplaceComparisonRun Run(PlatformConnection connection, string? purpose, double hoursAgo) => new()
        {
            Id = Guid.NewGuid(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            BatchId = Guid.NewGuid(),
            Scope = MarketplaceComparisonPolicy.ScopeAll,
            Fields = MarketplaceComparisonFields.Stock,
            Status = MarketplaceComparisonStatuses.Completed,
            Purpose = purpose,
            CreatedAt = now.AddHours(-hoursAgo),
            CompletedAt = now.AddHours(-hoursAgo).AddMinutes(2),
            Version = 1
        };
        var checks = Enumerable.Range(0, 200).Select(index => Run(trendyol, index % 24 == 5 ? MarketplaceComparisonPurposes.NightlyVerify : MarketplaceComparisonPurposes.NightlyRead, index + 0.5)).ToList();
        var own = new[] { Run(trendyol, null, 100.25), Run(trendyol, MarketplaceComparisonPurposes.Manual, 200.5) };
        // The only read of a marketplace, older than the seven days: its card stays.
        var daily = Run(pttAvm, MarketplaceComparisonPurposes.NightlyRead, 240.5);
        try
        {
            await using (var seed = fixture.CreateContext())
            {
                seed.Tenants.Add(tenant);
                seed.PlatformConnections.AddRange(trendyol, pttAvm);
                seed.MarketplaceComparisonRuns.AddRange([.. checks, .. own, daily]);
                await seed.SaveChangesAsync();
            }

            await using var db = fixture.CreateContext();
            var service = new MarketplaceComparisonService(db, fixture.TimeProvider);
            var listed = await service.RunsAsync(tenant.Id, CancellationToken.None);
            // The first 168 checks (half an hour to 167.5 hours ago) are within seven days; the newest is the card itself.
            Assert.Equal([(checks[0].Id, (int?)169), (daily.Id, 0)], listed.Select(view => (view.Id, view.HistoryCount)));
            var expected = checks.Skip(1).Take(167).Concat(own).OrderByDescending(run => run.CreatedAt).Select(run => run.Id).ToList();
            var history = new List<Guid>();
            for (var page = 1; page <= 2; page++) history.AddRange((await service.HistoryAsync(tenant.Id, trendyol.Id, page, 100, CancellationToken.None)).Items.Select(view => view.Id));
            Assert.Equal(expected, history);
            Assert.Empty((await service.HistoryAsync(tenant.Id, pttAvm.Id, 1, 25, CancellationToken.None)).Items);

            // The page, the count and the newest run are read through the connection's index, never by a scan of the table.
            await db.Database.ExecuteSqlRawAsync("ANALYZE catalog.marketplace_comparison_runs");
            var plans = new List<string>();
            foreach (var order in new[] { "count(*)", "*" })
            {
                await using var command = db.Database.GetDbConnection().CreateCommand();
                await db.Database.OpenConnectionAsync();
                command.CommandText = $"""
                    EXPLAIN SELECT {order} FROM catalog.marketplace_comparison_runs WHERE "TenantId" = '{tenant.Id}' AND "ConnectionId" = '{pttAvm.Id}' AND "Id" <> '{daily.Id}'
                    AND ("CreatedAt" >= '{now.AddDays(-7):O}' OR "Purpose" IS NULL OR "Purpose" <> 'NIGHTLY_READ' AND "Purpose" <> 'NIGHTLY_VERIFY')
                    {(order == "*" ? "ORDER BY \"CreatedAt\" DESC, \"Id\" DESC LIMIT 25" : "")}
                    """;
                await using var reader = await command.ExecuteReaderAsync();
                var plan = new List<string>();
                while (await reader.ReadAsync()) plan.Add(reader.GetString(0));
                plans.Add(string.Join('\n', plan));
            }
            Assert.All(plans, plan => { Assert.Contains("marketplace_comparison_runs_TenantId_ConnectionId", plan, StringComparison.Ordinal); Assert.DoesNotContain("Seq Scan", plan, StringComparison.Ordinal); });
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.MarketplaceComparisonRuns.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
        }
    }
}
