using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using WorkerService = MarketplaceHub.Worker.Worker;

namespace MarketplaceHub.Application.Tests;

// Worker:Resilience:LeaseControlPool off, a job's end is written over the main pool: in a scope that serves the job's workspace, or the scope
// requirement (Database:TenantScopeRequired) would refuse it and no job would end.
[Collection("postgres-integration")]
public sealed class LeaseWriteScopePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlTheory]
    [InlineData("shadow", "false")]
    [InlineData("enforce", "true")]
    [InlineData("enforce", "false")]
    public async Task AJobEnds_WhicheverPoolItsEndIsWrittenOver(string mode, string pool)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:AppDb"] = Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION"),
            ["Security:CredentialKey"] = Convert.ToBase64String(new byte[32]),
            ["MARKETPLACEHUB_ENVIRONMENT"] = "PILOT_LOCAL",
            ["DataProtection:KeysRoot"] = Path.Combine(Path.GetTempPath(), $"lease-keys-{Guid.NewGuid():N}"),
            [TenantIsolationChecks.WriteGuardKey] = mode,
            [TenantIsolationChecks.ScopeRequiredKey] = mode,
            [QueueResilienceSettings.LeaseControlPoolKey] = pool
        }).Build();
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IConfiguration>(configuration)
            .AddMarketplaceInfrastructure(configuration).AddLeaseControlDatabase(configuration).BuildServiceProvider();
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"kira-{Guid.NewGuid():N}"[..20], DisplayName = "Kira", CreatedAt = now, UpdatedAt = now };
        var job = IntegrationJobFactory.New(new(tenant.Id, null, MarketplaceJobTypes.ProductCreate, "{}", $"kira:{tenant.Id:N}", "test", now.AddMinutes(-1)));
        await using (var db = fixture.CreateContext())
        {
            db.Tenants.Add(tenant);
            db.IntegrationJobs.Add(job);
            await db.SaveChangesAsync();
        }
        LeasedJob leased;
        await using (var scope = services.CreateAsyncScope())
            leased = Assert.IsType<LeasedJob>(await scope.ServiceProvider.GetRequiredService<IJobLeaseService>().TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None, onlyJobId: job.Id));

        var lanes = WorkerGraph.CreateParts(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<WorkerService>.Instance, configuration, new NoLifetime()).Lanes;
        Assert.True(await lanes.LeaseWriteAsync(leased.TenantId, jobs => jobs.CompleteAsync(leased.Id, leased.LeaseToken, JobExecutionResult.Success(), CancellationToken.None)));
        await using var after = fixture.CreateContext();
        Assert.Equal(JobStatus.Succeeded, await after.IntegrationJobs.Where(row => row.Id == job.Id).Select(row => row.Status).SingleAsync());
    }

    private sealed class NoLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }
}
