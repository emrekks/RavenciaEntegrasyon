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
// scheduler leader loops object.
public sealed class WorkerRegistrationTests
{
    [Fact]
    public void WorkerCompositionBuildsTheWorkerAndItsThreeClassesOnce()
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
        // The due-time wake of the Worker waits on the one signal the leader loops pulse.
        Assert.Same(leaderLoops.DueRecheck, Field(worker, "dueRecheck"));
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
    }

    private static void AssertRegistered(IServiceCollection services)
    {
        Assert.Equal(ServiceLifetime.Singleton, Assert.Single(services, d => d.ServiceType == typeof(WorkerHeartbeat)).Lifetime);
        Assert.Equal(ServiceLifetime.Singleton, Assert.Single(services, d => d.ServiceType == typeof(WorkerUpkeepLoops)).Lifetime);
        Assert.Equal(ServiceLifetime.Singleton, Assert.Single(services, d => d.ServiceType == typeof(SchedulerLeaderLoops)).Lifetime);
        var hosted = Assert.Single(services, d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(WorkerService));
        Assert.Equal(ServiceLifetime.Singleton, hosted.Lifetime);
    }
}
