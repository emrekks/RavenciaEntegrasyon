namespace MarketplaceHub.Worker;

// The Worker hosted service and the two classes it holds, all singletons: the Worker is built once by the host, and its
// heartbeat and upkeep loops are built once with it over the root services (configuration, the Worker's logger, the
// application lifetime, the root scope factory) as the Worker built them before. The upkeep loops still make their own
// scopes through the scope factory; nothing here is scoped.
internal static class WorkerRegistration
{
    public static IServiceCollection AddWorkerService(this IServiceCollection services)
    {
        services.AddSingleton<WorkerHeartbeat>();
        services.AddSingleton<WorkerUpkeepLoops>();
        services.AddHostedService<Worker>();
        return services;
    }
}
