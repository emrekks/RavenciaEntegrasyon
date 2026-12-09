using System.Collections.Concurrent;

namespace MarketplaceHub.Worker;

// When each named maintenance loop last ran a pass, kept in memory for the life of the process, so that a loop the scheduler
// leadership stops and starts again (a short loss of the lock) goes on from where its timing was: a loop that runs every thirty
// minutes does not begin its first-pass delay anew each time, and a daily job is not run again at once. The leadership host sets
// Current before it starts the loops, so the loops (and nothing else, e.g. the lease reaper) see it; without it RunPeriodicAsync
// behaves as it always did.
internal sealed class PeriodicMemory
{
    private static readonly AsyncLocal<PeriodicMemory?> Scope = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> lastPass = new(StringComparer.Ordinal);

    // Makes this memory the one the loops started from the current execution context use.
    public void Use() => Scope.Value = this;

    public static void Passed(string loop, DateTimeOffset at) => Scope.Value?.Record(loop, at);

    // The delay before a loop's first pass: what the loop asked for when this memory has not seen it run, else the time left of
    // its period since its last pass (none left: now).
    public static TimeSpan? FirstDelay(string loop, TimeSpan? firstPassAfter, TimeSpan period, DateTimeOffset now) =>
        Scope.Value?.Remaining(loop, firstPassAfter, period, now) ?? firstPassAfter;

    internal void Record(string loop, DateTimeOffset at)
    {
        if (loop != "unnamed") lastPass[loop] = at;
    }

    internal TimeSpan? Remaining(string loop, TimeSpan? firstPassAfter, TimeSpan period, DateTimeOffset now)
    {
        if (!lastPass.TryGetValue(loop, out var last)) return firstPassAfter;
        var left = last + period - now;
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }
}
