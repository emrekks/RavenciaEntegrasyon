using MarketplaceHub.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using WorkerService = MarketplaceHub.Worker.Worker;

namespace MarketplaceHub.Application.Tests;

// The Worker graph for tests that build the worker by hand: the same wiring the singleton registrations make
// (WorkerRegistration.AddWorkerService, checked by WorkerRegistrationTests) over the given scope factory, logger,
// configuration and lifetime: one heartbeat, one upkeep loops and one scheduler leader loops object of the worker's own, the
// leader loops over the worker's heartbeat. The parameters are those of the Worker's constructor before its classes came from DI.
internal static class WorkerGraph
{
    public static WorkerService Create(IServiceScopeFactory scopeFactory, ILogger<WorkerService> logger, IConfiguration configuration, IHostApplicationLifetime applicationLifetime)
    {
        var heartbeat = new WorkerHeartbeat(configuration, logger, applicationLifetime);
        return new(scopeFactory, logger, configuration, applicationLifetime, heartbeat, new WorkerUpkeepLoops(scopeFactory, logger, configuration),
            new SchedulerLeaderLoops(scopeFactory, logger, configuration, applicationLifetime, heartbeat));
    }
}
