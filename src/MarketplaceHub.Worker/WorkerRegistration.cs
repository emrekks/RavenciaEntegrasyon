namespace MarketplaceHub.Worker;

// The Worker hosted service and the classes it holds, all singletons: the Worker is built once by the host, and its heartbeat,
// upkeep loops, scheduler leader loops, lane runtime, lane wakes and leased-job runner are built once with it over the root services
// (configuration, the Worker's logger, the application lifetime, the root scope factory) as the Worker built them before. The leader
// loops, the lane runtime and the runner take the container's one heartbeat, the same one the Worker holds; the lane wakes and the
// runner take the one lane runtime (its parks, wait ledger and lease writes), the wakes also the leader loops' due recheck signal. The loops still make their own scopes through the scope factory; nothing here is scoped.
internal static class WorkerRegistration
{
    public static IServiceCollection AddWorkerService(this IServiceCollection services)
    {
        services.AddSingleton<WorkerHeartbeat>();
        services.AddSingleton<WorkerUpkeepLoops>();
        services.AddSingleton<SchedulerLeaderLoops>();
        services.AddSingleton<LaneRuntime>();
        services.AddSingleton<LaneWakeLoops>();
        services.AddSingleton<LeasedJobRunner>();
        services.AddHostedService<Worker>();
        return services;
    }
}
