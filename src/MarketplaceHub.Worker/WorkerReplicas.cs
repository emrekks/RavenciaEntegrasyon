using System.Globalization;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Jobs;
using Npgsql;

namespace MarketplaceHub.Worker;

// Second worker, slice A7: how many worker copies run on the database (Worker:Replicas, compose MARKETPLACEHUB_WORKER_REPLICAS,
// default 1, 1..4) and this copy's share of what one worker used to hold alone. With one copy nothing changes. With N copies
// each copy takes its share of
//   - the main database pool (Database:MaxPoolSize, 55 on live): two copies of 55 next to the API's pools would pass
//     max_connections 150 (about 159), two copies of 28 stay where one copy of 55 was;
//   - the dispatcher's slots, lane by lane (Worker:Dispatcher:Reserved:<lane>, Share:<lane>), so the work in flight across
//     the copies stays near what one worker ran.
// A share is the total divided by N rounded up, never below 1 where the total is above 0 (a lane that has a slot keeps one on
// every copy): two copies hold 24 slots in all where one held 20, each pool still big enough for its slots (WorkerLanes.RequiredPoolSize).
// G1: the whole fleet's slots (the settings before the division) go in too (Worker:Dispatcher:Fleet:Reserved/Share:<lane>, FleetSlots),
// and every dispatcher lease counts them over every copy from the leased rows (JobLaneSlots): the copies together run at most the
// 20 one worker ran, lane by lane; a copy's own share only keeps its pool from running out.
// The overrides go in as the last configuration source (Program.cs), so the rest of the worker reads its share as the setting.
// Only the dispatcher lane model (the default, Worker:LaneModel=dispatcher) is divided; the legacy and flexible lane slots are not.
internal static class WorkerReplicas
{
    public const string Key = "Worker:Replicas";
    public const int Maximum = 4;

    // A8: the log property that names the copy on every worker line, and its value: the container's host name, which Docker sets
    // to the container's short id (`docker ps --format '{{.ID}} {{.Names}}'` maps it to marketplacehub-worker-<n>).
    public const string LogProperty = "Replica";
    public static string Name => Environment.MachineName;

    public static int Count(IConfiguration configuration) => Math.Clamp(configuration.GetValue(Key, 1), 1, Maximum);

    // A copy's share of a total held by one worker before.
    public static int Share(int total, int replicas) => total <= 0 ? 0 : Math.Max(1, (total + replicas - 1) / replicas);

    // This copy's settings (empty with one copy).
    public static IReadOnlyDictionary<string, string?> Overrides(IConfiguration configuration)
    {
        var replicas = Count(configuration);
        var overrides = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (replicas == 1) return overrides;
        if (PoolTotal(configuration) is { } pool)
            overrides["Database:MaxPoolSize"] = Share(pool, replicas).ToString(CultureInfo.InvariantCulture);
        var dispatcher = DispatcherSettings.From(configuration);
        foreach (var lane in DispatcherLanes.Names)
        {
            overrides[$"Worker:Dispatcher:Reserved:{lane}"] = Share(dispatcher.ReservedOf(lane), replicas).ToString(CultureInfo.InvariantCulture);
            overrides[$"Worker:Dispatcher:Share:{lane}"] = Share(dispatcher.ShareOf(lane), replicas).ToString(CultureInfo.InvariantCulture);
            overrides[$"{FleetPrefix}Reserved:{lane}"] = dispatcher.ReservedOf(lane).ToString(CultureInfo.InvariantCulture);
            overrides[$"{FleetPrefix}Share:{lane}"] = dispatcher.ShareOf(lane).ToString(CultureInfo.InvariantCulture);
        }
        return overrides;
    }

    private const string FleetPrefix = "Worker:Dispatcher:Fleet:";

    // G1: each dispatcher lane's slots of the whole fleet (the settings one worker held; JobLaneSlots names the leasing lane), or
    // null with one copy (no fleet count, the lease as before). A fleet value the overrides did not write is the setting itself.
    public static IReadOnlyDictionary<string, JobLaneSlots>? FleetSlots(IConfiguration configuration)
    {
        if (Count(configuration) == 1) return null;
        var own = DispatcherSettings.From(configuration);
        string[] lanes = [.. DispatcherLanes.Names];
        int[] reserved = [.. lanes.Select(lane => configuration.GetValue($"{FleetPrefix}Reserved:{lane}", own.ReservedOf(lane)))];
        int[] share = [.. lanes.Select(lane => configuration.GetValue($"{FleetPrefix}Share:{lane}", own.ShareOf(lane)))];
        return lanes.ToDictionary(lane => lane, lane => new JobLaneSlots(lane, lanes, reserved, share), StringComparer.Ordinal);
    }

    // The pool one worker had: Database:MaxPoolSize, else the connection string's own Maximum Pool Size; null when neither is
    // readable (the pool is then left as it is).
    internal static int? PoolTotal(IConfiguration configuration)
    {
        if (int.TryParse(configuration["Database:MaxPoolSize"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var configured) && configured > 0) return configured;
        var connection = configuration.GetConnectionString("AppDb");
        if (string.IsNullOrWhiteSpace(connection)) return null;
        try { return new NpgsqlConnectionStringBuilder(connection).MaxPoolSize; }
        catch (ArgumentException) { return null; }
    }
}
