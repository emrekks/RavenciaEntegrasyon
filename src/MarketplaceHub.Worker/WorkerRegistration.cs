namespace MarketplaceHub.Worker;

// The Worker hosted service and the three classes it holds, all singletons: the Worker is built once by the host, and its
// heartbeat, upkeep loops and scheduler leader loops are built once with it over the root services (configuration, the
// Worker's logger, the application lifetime, the root scope factory) as the Worker built them before. The leader loops take the
// container's one heartbeat, the same one the Worker holds. The loops still make their own scopes through the scope factory;
// nothing here is scoped.
internal static class WorkerRegistration
{
    public static IServiceCollection AddWorkerService(this IServiceCollection services)
    {
        services.AddSingleton<WorkerHeartbeat>();
        services.AddSingleton<WorkerUpkeepLoops>();
        services.AddSingleton<SchedulerLeaderLoops>();
        services.AddHostedService<Worker>();
        return services;
    }
}
