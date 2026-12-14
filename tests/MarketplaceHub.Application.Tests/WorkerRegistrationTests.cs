using MarketplaceHub.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;
using static MarketplaceHub.Application.Tests.RegistrationTestHosts;
using WorkerService = MarketplaceHub.Worker.Worker;

namespace MarketplaceHub.Application.Tests;

// Faz B, fourth step: the Worker's heartbeat and upkeep loops come from DI instead of the Worker's own `new`. In the worker's
// composition (WorkerRegistration.AddWorkerService, as Program.cs calls it), built with ValidateOnBuild and ValidateScopes, the
// Worker and its classes are singletons, so they live exactly as long as before (the Worker is the host's one hosted
// instance and built them once); they take the root configuration, the Worker's logger category, the application lifetime
// and the root scope factory, and the Worker holds the container's one heartbeat, one upkeep loops and (class split W4) one
// scheduler leader loops object, and (class split W6) one lane runtime, one lane wakes and (W5) one leased-job runner object.
public sealed class WorkerRegistrationTests
{
    [Fact]
    public void WorkerCompositionBuildsTheWorkerAndItsClassesOnce()
    {
        using var host = BuildWorkerHost(AssertRegistered, services => services.AddWorkerService());
        var root = host.Services;
        var worker = Assert.Single(root.GetServices<IHostedService>().OfType<WorkerService>());
        Assert.Same(worker, Assert.Single(root.GetServices<IHostedService>().OfType<WorkerService>()));
        var heartbeat = root.GetRequiredService<WorkerHeartbeat>();
        var upkeep = root.GetRequiredService<WorkerUpkeepLoops>();
        var leaderLoops = root.GetRequiredService<SchedulerLeaderLoops>();
        using (var scope = root.CreateScope())
        {
            // Singletons: the same object from the root and from any scope.
            Assert.Same(heartbeat, scope.ServiceProvider.GetRequiredService<WorkerHeartbeat>());
            Assert.Same(upkeep, scope.ServiceProvider.GetRequiredService<WorkerUpkeepLoops>());
            Assert.Same(leaderLoops, scope.ServiceProvider.GetRequiredService<SchedulerLeaderLoops>());
        }

        var configuration = root.GetRequiredService<IConfiguration>();
        var logger = root.GetRequiredService<ILogger<WorkerService>>();
        var scopeFactory = root.GetRequiredService<IServiceScopeFactory>();
        var lifetime = root.GetRequiredService<IHostApplicationLifetime>();

        // The Worker holds the container's heartbeat and upkeep loops and its own root services as before.
        Assert.Same(heartbeat, Field(worker, "heartbeat"));
        Assert.Same(upkeep, Field(worker, "upkeep"));
        Assert.Same(leaderLoops, Field(worker, "leaderLoops"));
        Assert.Same(scopeFactory, Captured(worker, "scopeFactory"));
        Assert.Same(logger, Captured(worker, "logger"));
        Assert.Same(configuration, Captured(worker, "configuration"));
        Assert.Same(lifetime, Captured(worker, "applicationLifetime"));

        // The two classes over the same root services and the Worker's logger category.
        Assert.Same(logger, Captured(heartbeat, "logger"));
        Assert.Same(lifetime, Captured(heartbeat, "applicationLifetime"));
        Assert.Same(scopeFactory, Captured(upkeep, "scopeFactory"));
        Assert.Same(logger, Captured(upkeep, "logger"));
        Assert.Same(configuration, Captured(upkeep, "configuration"));

        // The scheduler leader loops (class split W4) over the same root services, the Worker's logger category and the
        // container's one heartbeat, the one the Worker touches and its watchdog reads. The configuration is read only when it is
        // built (scan interval, leadership settings), so it is not kept.
        Assert.Same(scopeFactory, Captured(leaderLoops, "scopeFactory"));
        Assert.Same(logger, Captured(leaderLoops, "logger"));
        Assert.Same(lifetime, Captured(leaderLoops, "applicationLifetime"));
        Assert.Same(heartbeat, Captured(leaderLoops, "heartbeat"));

        // The lane runtime and the lane wakes (class split W6): one each per container, the ones the Worker holds, over the same root
        // services, the container's one heartbeat and, for the wakes, the one lane runtime the Worker starts its lanes on (the wake
        // router, the pool and the dispatcher they wake are that object's) and the one due recheck signal the leader loops pulse.
        var lanes = root.GetRequiredService<LaneRuntime>();
        var wakes = root.GetRequiredService<LaneWakeLoops>();
        using (var scope = root.CreateScope())
        {
            Assert.Same(lanes, scope.ServiceProvider.GetRequiredService<LaneRuntime>());
            Assert.Same(wakes, scope.ServiceProvider.GetRequiredService<LaneWakeLoops>());
        }
        Assert.Same(lanes, Field(worker, "lanes"));
        Assert.Same(wakes, Field(worker, "wakes"));
        Assert.Same(scopeFactory, Captured(lanes, "scopeFactory"));
        Assert.Same(logger, Captured(lanes, "logger"));
        Assert.Same(configuration, Captured(lanes, "configuration"));
        Assert.Same(heartbeat, Captured(lanes, "heartbeat"));
        Assert.Same(scopeFactory, Captured(wakes, "scopeFactory"));
        Assert.Same(logger, Captured(wakes, "logger"));
        Assert.Same(lanes, Captured(wakes, "lanes"));
        Assert.Same(leaderLoops.DueRecheck, Field(wakes, "dueRecheck"));

        // The leased-job runner (class split W5): one per container, the one the Worker hands the lanes and runs the single job on,
        // over the same root services, the container's one heartbeat (its lease renewals touch the health the watchdog reads) and
        // the one lane runtime: the parks, the wait ledger and the lease writes it reads are the ones the lanes lease with.
        var runner = root.GetRequiredService<LeasedJobRunner>();
        using (var scope = root.CreateScope())
            Assert.Same(runner, scope.ServiceProvider.GetRequiredService<LeasedJobRunner>());
        Assert.Same(runner, Field(worker, "runner"));
        Assert.Same(scopeFactory, Captured(runner, "scopeFactory"));
        Assert.Same(logger, Captured(runner, "logger"));
        Assert.Same(configuration, Captured(runner, "configuration"));
        Assert.Same(heartbeat, Field(runner, "heartbeat"));
        Assert.Same(lanes, Captured(runner, "lanes"));
        Assert.Same(lanes.WaitLedger, Field(lanes, "waitLedger"));
        Assert.Same(lanes.QuotaParkingForTests, Field(lanes, "quotaParking"));
    }

    private static void AssertRegistered(IServiceCollection services)
    {
        Assert.Equal(ServiceLifetime.Singleton, Assert.Single(services, d => d.ServiceType == typeof(WorkerHeartbeat)).Lifetime);
        Assert.Equal(ServiceLifetime.Singleton, Assert.Single(services, d => d.ServiceType == typeof(WorkerUpkeepLoops)).Lifetime);
        Assert.Equal(ServiceLifetime.Singleton, Assert.Single(services, d => d.ServiceType == typeof(SchedulerLeaderLoops)).Lifetime);
        Assert.Equal(ServiceLifetime.Singleton, Assert.Single(services, d => d.ServiceType == typeof(LaneRuntime)).Lifetime);
        Assert.Equal(ServiceLifetime.Singleton, Assert.Single(services, d => d.ServiceType == typeof(LaneWakeLoops)).Lifetime);
        Assert.Equal(ServiceLifetime.Singleton, Assert.Single(services, d => d.ServiceType == typeof(LeasedJobRunner)).Lifetime);
        var hosted = Assert.Single(services, d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(WorkerService));
        Assert.Equal(ServiceLifetime.Singleton, hosted.Lifetime);
    }
}
