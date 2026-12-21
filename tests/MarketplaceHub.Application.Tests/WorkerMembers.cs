using System.Collections.Concurrent;
using System.Reflection;
using MarketplaceHub.Application;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using WorkerService = MarketplaceHub.Worker.Worker;

namespace MarketplaceHub.Application.Tests;

// Reaches a member of the worker by name wherever it lives: on the Worker itself or on one of the objects of the worker's own
// assembly that the Worker holds (its heartbeat, upkeep loops, leader loops, and whatever later class splits give it). A
// characterisation test written over these reads the same before and after a member moves out of the Worker.
internal static class WorkerMembers
{
    private const BindingFlags All = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    public static (object Owner, MemberInfo Member) Locate(object worker, string name)
    {
        var owners = new[] { worker }.Concat(worker.GetType().GetFields(All).Select(field => field.GetValue(worker))
            .Where(value => value is not null && value.GetType().Assembly == typeof(WorkerService).Assembly).Cast<object>());
        foreach (var owner in owners)
        {
            if (owner.GetType().GetField(name, All) is { } field) return (owner, field);
            if (owner.GetType().GetProperty(name, All) is { } property) return (owner, property);
            if (owner.GetType().GetMethod(name, All) is { } method) return (owner, method);
        }
        throw new InvalidOperationException($"Neither the worker nor an object it holds has {name}.");
    }

    public static T Get<T>(object worker, string name)
    {
        var (owner, member) = Locate(worker, name);
        return (T)(member switch
        {
            FieldInfo field => field.GetValue(owner),
            PropertyInfo property => property.GetValue(owner),
            _ => throw new InvalidOperationException($"{name} is not a field or a property.")
        })!;
    }

    public static void Set(object worker, string name, object? value)
    {
        var (owner, member) = Locate(worker, name);
        if (member is PropertyInfo property) property.SetValue(owner, value);
        else ((FieldInfo)member).SetValue(owner, value);
    }

    public static object? Call(object worker, string name, params object?[] arguments)
    {
        var (owner, member) = Locate(worker, name);
        try { return ((MethodInfo)member).Invoke(owner, arguments); }
        catch (TargetInvocationException exception) { throw exception.InnerException!; }
    }

    public static Task CallAsync(object worker, string name, params object?[] arguments)
    {
        try { return (Task)Call(worker, name, arguments)!; }
        catch (Exception exception) { return Task.FromException(exception); }
    }

    public static async Task<T> CallAsync<T>(object worker, string name, params object?[] arguments) => await (Task<T>)Call(worker, name, arguments)!;
}

// The worker's log lines (the Worker's category is what the live greps read), with a wait for a line that is yet to come.
internal sealed class WorkerLogLines : ILogger<WorkerService>
{
    private readonly ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> lines = new();
    private readonly List<(Func<string, bool> Match, TaskCompletionSource Logged)> waits = [];
    private readonly Lock gate = new();

    public IReadOnlyList<(LogLevel Level, string Message, Exception? Exception)> Lines => [.. lines];

    public IReadOnlyList<string> Messages => [.. lines.Select(line => line.Message)];

    // Completes once a line that matches has been logged (also when it already was).
    public Task WhenLogged(Func<string, bool> match)
    {
        lock (gate)
        {
            if (lines.Any(line => match(line.Message))) return Task.CompletedTask;
            var logged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waits.Add((match, logged));
            return logged.Task;
        }
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        var message = formatter(state, exception);
        lock (gate)
        {
            lines.Enqueue((logLevel, message, exception));
            foreach (var wait in waits.Where(wait => wait.Match(message)).ToList())
            {
                waits.Remove(wait);
                wait.Logged.TrySetResult();
            }
        }
    }
}

// A lease service that records what the worker asked of it, in order, and answers as the test scripts it. The heartbeat is
// recorded apart (its timer ticks every 30 s; a test that runs longer on a slow machine sees one more call there, nothing else).
internal sealed class ScriptedLeases : IJobLeaseService
{
    public sealed record LeaseCall(TimeSpan LeaseDuration, int? MaximumPriority, int? MinimumPriority, string? OnlyJobType, Guid? OnlyJobId, string[]? IncludedJobTypes,
        string[]? ExcludedJobTypes, JobQuotaHold? QuotaHold, JobFairness? Fairness, JobBulkhead? Bulkhead, JobAttemptStart? AttemptStart, JobConnectionCap? ConnectionCap,
        JobDeferral? Deferral, JobQuotaPark? QuotaPark, JobLaneSlots? LaneSlots = null);

    public ConcurrentQueue<string> Calls { get; } = new();
    public ConcurrentQueue<LeaseCall> Leases { get; } = new();
    public ConcurrentQueue<(Guid JobId, string LeaseToken, JobExecutionResult Result, JobAttemptRun? Run)> Completed { get; } = new();
    public ConcurrentQueue<(Guid JobId, string LeaseToken)> Released { get; } = new();
    public int Heartbeats => Volatile.Read(ref heartbeats);
    private int heartbeats;

    // What a lease answers (null: nothing to lease).
    public Func<LeaseCall, LeasedJob?> Lease { get; init; } = _ => null;
    public Func<bool> Complete { get; init; } = () => true;
    public Func<bool> Release { get; init; } = () => true;
    public Func<bool> Park { get; init; } = () => true;
    public int Reaped { get; init; }

    // Completes when the first completion or release was written.
    public Task Ended => ended.Task;
    private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<LeasedJob?> TryLeaseAsync(TimeSpan leaseDuration, int? maximumPriority, int? minimumPriority, CancellationToken cancellationToken,
        string? onlyJobType = null, Guid? onlyJobId = null, string[]? includedJobTypes = null, string[]? excludedJobTypes = null,
        JobQuotaHold? quotaHold = null, JobFairness? fairness = null, JobBulkhead? bulkhead = null, JobAttemptStart? attemptStart = null,
        JobConnectionCap? connectionCap = null, JobDeferral? deferral = null, JobQuotaPark? quotaPark = null, JobLaneSlots? laneSlots = null)
    {
        var call = new LeaseCall(leaseDuration, maximumPriority, minimumPriority, onlyJobType, onlyJobId, includedJobTypes, excludedJobTypes, quotaHold, fairness, bulkhead,
            attemptStart, connectionCap, deferral, quotaPark, laneSlots);
        Leases.Enqueue(call);
        Calls.Enqueue("lease");
        return Task.FromResult(Lease(call));
    }

    public Task<bool> HeartbeatAsync(Guid tenantId, Guid jobId, string leaseToken, TimeSpan extension, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref heartbeats);
        return Task.FromResult(true);
    }

    public Task<bool> CompleteAsync(Guid jobId, string leaseToken, JobExecutionResult result, CancellationToken cancellationToken, JobAttemptRun? run = null)
    {
        Calls.Enqueue("complete");
        Completed.Enqueue((jobId, leaseToken, result, run));
        ended.TrySetResult();
        return Task.FromResult(Complete());
    }

    public Task<bool> ReleaseAsync(Guid tenantId, Guid jobId, string leaseToken, CancellationToken cancellationToken)
    {
        Calls.Enqueue("release");
        Released.Enqueue((jobId, leaseToken));
        ended.TrySetResult();
        return Task.FromResult(Release());
    }

    public Task<bool> ParkForQuotaAsync(Guid tenantId, Guid jobId, string leaseToken, CancellationToken cancellationToken)
    {
        Calls.Enqueue("park");
        return Task.FromResult(Park());
    }

    public Task<int> ReapExpiredAsync(CancellationToken cancellationToken)
    {
        Calls.Enqueue("reap");
        return Task.FromResult(Reaped);
    }
}

// A marketplace processor whose run the test scripts; it counts its runs and says when one began.
internal sealed class ScriptedProcessor(Func<CancellationToken, Task<JobExecutionResult>> run) : IMarketplaceJobProcessor
{
    private int runs;
    private readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int Runs => Volatile.Read(ref runs);

    public Task Started => started.Task;

    public Task<JobExecutionResult> ProcessAsync(Guid tenantId, Guid? connectionId, string jobType, string payloadJson, string correlationId, CancellationToken cancellationToken, Guid? jobId = null)
    {
        Interlocked.Increment(ref runs);
        started.TrySetResult();
        return run(cancellationToken);
    }
}

internal sealed class CountingWorkerLifetime : IHostApplicationLifetime
{
    private int stops;
    public int Stops => Volatile.Read(ref stops);
    public CancellationToken ApplicationStarted => CancellationToken.None;
    public CancellationToken ApplicationStopping => CancellationToken.None;
    public CancellationToken ApplicationStopped => CancellationToken.None;
    public void StopApplication() => Interlocked.Increment(ref stops);
}
