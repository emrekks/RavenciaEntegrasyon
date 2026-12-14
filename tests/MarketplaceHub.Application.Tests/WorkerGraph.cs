using MarketplaceHub.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using WorkerService = MarketplaceHub.Worker.Worker;

namespace MarketplaceHub.Application.Tests;

// The Worker graph for tests that build the worker by hand: the same wiring the singleton registrations make
// (WorkerRegistration.AddWorkerService, checked by WorkerRegistrationTests) over the given scope factory, logger,
// configuration and lifetime: one heartbeat, one upkeep loops, one scheduler leader loops, one lane runtime, one lane wakes and one leased-job runner
// object of the worker's own, the leader loops, the lane runtime and the runner over the worker's heartbeat, the wakes and the runner over the lane runtime
// and the leader loops. The parameters are those of the Worker's constructor before its classes came from DI.
internal static class WorkerGraph
{
    // The worker and the classes of it a test reaches directly.
    internal sealed record Parts(WorkerService Worker, LaneRuntime Lanes, LaneWakeLoops Wakes, LeasedJobRunner Runner);

    public static WorkerService Create(IServiceScopeFactory scopeFactory, ILogger<WorkerService> logger, IConfiguration configuration, IHostApplicationLifetime applicationLifetime) =>
        CreateParts(scopeFactory, logger, configuration, applicationLifetime).Worker;

    public static Parts CreateParts(IServiceScopeFactory scopeFactory, ILogger<WorkerService> logger, IConfiguration configuration, IHostApplicationLifetime applicationLifetime)
    {
        var heartbeat = new WorkerHeartbeat(configuration, logger, applicationLifetime);
        var leaderLoops = new SchedulerLeaderLoops(scopeFactory, logger, configuration, applicationLifetime, heartbeat);
        var lanes = new LaneRuntime(scopeFactory, logger, configuration, heartbeat);
        var wakes = new LaneWakeLoops(scopeFactory, logger, lanes, leaderLoops);
        var runner = new LeasedJobRunner(scopeFactory, logger, configuration, heartbeat, lanes);
        var worker = new WorkerService(scopeFactory, logger, configuration, applicationLifetime, heartbeat, new WorkerUpkeepLoops(scopeFactory, logger, configuration), leaderLoops,
            lanes, wakes, runner);
        return new(worker, lanes, wakes, runner);
    }
}
