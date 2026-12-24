using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The Pazaryeri Karşılaştırması list holds, of each marketplace connection, the owner's 60 newest runs and the 10 newest reads of
// the stock and price check, newest first; an older one still opens by its id.
[Collection("postgres-integration")]
public sealed class MarketplaceComparisonRunListPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task MoreThanSixtyRuns_TheNewestSixtyAreListed_AnOlderOneStillOpens()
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
            Assert.Equal(runs.Take(60).Select(run => run.Id), (await service.RunsAsync(tenant.Id, CancellationToken.None)).Select(view => view.Id));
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
    public async Task HourlyChecks_DoNotPushTheOwnersRunsOrAnotherMarketplaceOffTheList()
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
        var checks = Enumerable.Range(0, 70).Select(index => Run(trendyol, MarketplaceComparisonPurposes.NightlyRead, index)).ToList();
        var own = new[] { Run(trendyol, null, 100.5), Run(trendyol, MarketplaceComparisonPurposes.Manual, 200.5) };
        var daily = Run(pttAvm, MarketplaceComparisonPurposes.NightlyRead, 90.5);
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
            var listed = await new MarketplaceComparisonService(db, fixture.TimeProvider).RunsAsync(tenant.Id, CancellationToken.None);
            Assert.Equal([.. checks.Take(10).Select(run => run.Id), daily.Id, own[0].Id, own[1].Id], listed.Select(view => view.Id));
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.MarketplaceComparisonRuns.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
        }
    }
}
