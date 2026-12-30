using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace MarketplaceHub.Infrastructure.Adapters;

// A token bucket shared by every process through PostgreSQL (integration.take_rate_token).
public interface ISharedRateLimiter
{
    // Takes one token. Returns TimeSpan.Zero when it was taken, otherwise how long to wait.
    ValueTask<TimeSpan> TryTakeAsync(string key, double capacity, double tokensPerSecond, CancellationToken cancellationToken);
}

public sealed class PostgresSharedRateLimiter(NpgsqlDataSource dataSource) : ISharedRateLimiter
{
    public async ValueTask<TimeSpan> TryTakeAsync(string key, double capacity, double tokensPerSecond, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("SELECT integration.take_rate_token($1, $2, $3)");
        command.Parameters.Add(new NpgsqlParameter { Value = StorageKey(key) });
        command.Parameters.Add(new NpgsqlParameter { Value = capacity });
        command.Parameters.Add(new NpgsqlParameter { Value = tokensPerSecond });
        var seconds = Convert.ToDouble(await command.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture);
        return WaitOf(seconds);
    }

    // Zero means "taken" to the callers, so a refusal shorter than a tick (rounding left the bucket a hair under one token)
    // stays a wait: rounded down to zero it would send a request that no bucket counted.
    internal static TimeSpan WaitOf(double seconds) =>
        seconds <= 0 ? TimeSpan.Zero : TimeSpan.FromTicks(Math.Max(1, TimeSpan.FromSeconds(seconds).Ticks));

    internal static string StorageKey(string key) => key.Length <= 200
        ? key
        : $"{key[..120]}#{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32]}";
}

public static class SharedRateLimits
{
    // A sliding-window limit of `limit` requests per `window` expressed as a token bucket that can
    // never exceed it in any window: burst + rate * window <= limit.
    public static (double Capacity, double TokensPerSecond) ForWindow(int limit, TimeSpan window)
    {
        var safeLimit = Math.Max(1, limit);
        var seconds = Math.Max(0.001, window.TotalSeconds);
        var capacity = Math.Max(1, Math.Floor(safeLimit * 0.2));
        return (capacity, Math.Max(0.001, (safeLimit - capacity) / seconds));
    }

    // When the shared limiter cannot be reached a request does not go out unthrottled: this process spaces the requests of the bucket to a
    // third of its rate, so the API and the workers together stay under it (Hepsiburada's catalog did so since D17).
    public static async Task WaitLocallyAsync(string key, (double Capacity, double TokensPerSecond) bucket, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        var spacing = TimeSpan.FromSeconds(3 / Math.Max(0.001, bucket.TokensPerSecond));
        var wait = TakeLocalSlot(key, spacing, timeProvider.GetUtcNow());
        if (wait <= TimeSpan.Zero) return;
        var started = timeProvider.GetTimestamp();
        try
        {
            // Asked again after each wait, so a request that gave up leaves no gap behind.
            for (; wait > TimeSpan.Zero; wait = TakeLocalSlot(key, spacing, timeProvider.GetUtcNow())) await Task.Delay(wait, timeProvider, cancellationToken);
        }
        finally { Jobs.JobQuotaScope.RecordTokenWait(timeProvider.GetElapsedTime(started)); }
    }

    internal const int MaximumLocalBuckets = 4096;
    private static readonly Dictionary<string, DateTimeOffset> LocalSlots = new(StringComparer.Ordinal);

    // Zero: this request goes now. Else how long until the next one may, and nothing is taken.
    internal static TimeSpan TakeLocalSlot(string key, TimeSpan spacing, DateTimeOffset now)
    {
        lock (LocalSlots)
        {
            if (LocalSlots.Count >= MaximumLocalBuckets)
                foreach (var past in LocalSlots.Where(slot => slot.Value <= now).Select(slot => slot.Key).ToList()) LocalSlots.Remove(past);
            if (LocalSlots.TryGetValue(key, out var next) && next > now) return next - now;
            LocalSlots[key] = now + spacing;
            return TimeSpan.Zero;
        }
    }

    // For a test whose clock stands elsewhere than the last one's.
    internal static void ForgetLocalSlots()
    {
        lock (LocalSlots) LocalSlots.Clear();
    }

    // How long until the key's next place is free; nothing is taken.
    internal static TimeSpan LocalSlotIn(string key, DateTimeOffset now)
    {
        lock (LocalSlots) return LocalSlots.TryGetValue(key, out var next) && next > now ? next - now : TimeSpan.Zero;
    }

    // At most one request per `spacing`.
    public static (double Capacity, double TokensPerSecond) ForSpacing(TimeSpan spacing) =>
        (1, 1 / Math.Max(0.001, spacing.TotalSeconds));

    // A true sliding window of `limit` requests per `window` for a small limit, kept as `limit` slots that each allow one
    // request per window (+1 s margin): a request takes any free slot, so up to `limit` go at once and never more than
    // `limit` in any window. ForWindow's bucket allows only a fifth of the limit at once: Trendyol's claim approve/reject
    // (5 a minute) let one approval through and then one every 15 s, so a bulk approval of 5 returns took a minute
    // (live 30 Nov 2026: 14.3-14.8 s of quota wait before each approval after the first). Slot keys are "{key}#{n}".
    public static async Task WaitAnySlotAsync(ISharedRateLimiter limiter, string key, int limit, TimeSpan window, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        var slots = Math.Max(1, limit);
        var perSecond = 1 / Math.Max(0.001, (window + TimeSpan.FromSeconds(1)).TotalSeconds);
        Jobs.JobQuotaScope.Current?.Record(key);
        long? waitStarted = null;
        try
        {
            while (true)
            {
                var shortest = await TryTakeAnySlotAsync(limiter, key, slots, perSecond, cancellationToken);
                if (shortest <= TimeSpan.Zero) return;
                waitStarted ??= timeProvider.GetTimestamp();
                var bounded = shortest < TimeSpan.FromMilliseconds(10) ? TimeSpan.FromMilliseconds(10) : shortest > TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : shortest;
                await Task.Delay(bounded, timeProvider, cancellationToken);
            }
        }
        finally
        {
            if (waitStarted is { } started) Jobs.JobQuotaScope.RecordTokenWait(timeProvider.GetElapsedTime(started));
        }
    }

    // One pass over the slots: zero when a free one was taken, else how long until the first frees.
    private static async ValueTask<TimeSpan> TryTakeAnySlotAsync(ISharedRateLimiter limiter, string key, int slots, double perSecond, CancellationToken cancellationToken)
    {
        var shortest = TimeSpan.MaxValue;
        for (var slot = 0; slot < slots; slot++)
        {
            var wait = await limiter.TryTakeAsync($"{key}#{slot}", 1, perSecond, cancellationToken);
            if (wait <= TimeSpan.Zero) return TimeSpan.Zero;
            if (wait < shortest) shortest = wait;
        }
        return shortest;
    }

    // The same sliding window (slots, a slot back after the window + 10 %) for a quota the jobs share: it waits through WaitAsync, so the
    // bucket's line, its pressure and the job's quota record work on the bucket's own key as with ForWindow. The 10 % is for a
    // request that is sent some seconds after it took its slot (a spacing it still waits for).
    public static Task WaitSlidingAsync(ISharedRateLimiter limiter, string key, int limit, TimeSpan window, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        var slots = Math.Max(1, limit);
        return WaitAsync(new SlotLimiter(limiter), key, (slots, slots / (Math.Max(0.001, window.TotalSeconds) * 1.1)), timeProvider, cancellationToken);
    }

    // A bucket of `capacity` slots under one key; each slot comes back at the bucket's rate / capacity.
    private sealed class SlotLimiter(ISharedRateLimiter limiter) : ISharedRateLimiter
    {
        public ValueTask<TimeSpan> TryTakeAsync(string key, double capacity, double tokensPerSecond, CancellationToken cancellationToken) =>
            TryTakeAnySlotAsync(limiter, key, (int)capacity, tokensPerSecond / capacity, cancellationToken);
    }

    // Worker lanes step 1: the bucket is recorded for the running job (JobQuotaScope), and a wait is registered with the
    // worker's QuotaPressure while it lasts, so jobs of a full bucket are not leased meanwhile. The wait itself is unchanged.
    // Queue phase 3: with quota-aware work on (the worker's QuotaLines.Shared), the wait goes through the bucket's line instead
    // (first come first served, foreground first, background headroom); off, it is the loop below, unchanged.
    public static Task WaitAsync(ISharedRateLimiter limiter, string key, (double Capacity, double TokensPerSecond) bucket, TimeProvider timeProvider, CancellationToken cancellationToken) =>
        WaitAsync(limiter, key, bucket, timeProvider, Jobs.QuotaPressure.Shared, cancellationToken, Jobs.QuotaLines.Shared);

    internal static async Task WaitAsync(ISharedRateLimiter limiter, string key, (double Capacity, double TokensPerSecond) bucket,
        TimeProvider timeProvider, Jobs.QuotaPressure pressure, CancellationToken cancellationToken, Jobs.QuotaLines? lines = null)
    {
        if (lines is { Enabled: true })
        {
            await lines.WaitAsync(limiter, key, bucket, timeProvider, pressure, cancellationToken);
            return;
        }
        Jobs.JobQuotaScope.Current?.Record(key);
        Jobs.QuotaPressure.Waiter? waiter = null;
        // Queue phase 0: a request that had to wait adds its wait (until the token, or until it gave up) to the running job.
        long? waitStarted = null;
        try
        {
            while (true)
            {
                var wait = await limiter.TryTakeAsync(key, bucket.Capacity, bucket.TokensPerSecond, cancellationToken);
                if (wait <= TimeSpan.Zero) return;
                waitStarted ??= timeProvider.GetTimestamp();
                waiter ??= pressure.BeginWait(key, timeProvider.GetUtcNow());
                var bounded = wait < TimeSpan.FromMilliseconds(10) ? TimeSpan.FromMilliseconds(10) : wait > TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : wait;
                await Task.Delay(bounded, timeProvider, cancellationToken);
            }
        }
        finally
        {
            waiter?.End(timeProvider.GetUtcNow());
            if (waitStarted is { } started) Jobs.JobQuotaScope.RecordTokenWait(timeProvider.GetElapsedTime(started));
        }
    }
}
