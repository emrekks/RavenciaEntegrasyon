using MarketplaceHub.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using WorkerService = MarketplaceHub.Worker.Worker;

namespace MarketplaceHub.Application.Tests;

// The Worker graph for tests that build the worker by hand: the same wiring the singleton registrations make
// (WorkerRegistration.AddWorkerService, checked by WorkerRegistrationTests) over the given scope factory, logger,
// configuration and lifetime: one heartbeat and one upkeep loops object of the worker's own. The parameters are those of the
// Worker's constructor before its two classes came from DI.
internal static class WorkerGraph
{
    public static WorkerService Create(IServiceScopeFactory scopeFactory, ILogger<WorkerService> logger, IConfiguration configuration, IHostApplicationLifetime applicationLifetime) =>
        new(scopeFactory, logger, configuration, applicationLifetime, new WorkerHeartbeat(configuration, logger, applicationLifetime),
            new WorkerUpkeepLoops(scopeFactory, logger, configuration));
}
