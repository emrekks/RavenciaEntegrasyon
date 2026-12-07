namespace MarketplaceHub.Infrastructure.Persistence;

// One warning per interval for a failure that repeats (InvoiceProblemNotices.LogFailure): the first failure is logged, the
// ones within the interval after it are only counted, and the next one logged reports that count. Thread-safe.
internal sealed class RateLimitedLog(TimeSpan interval)
{
    private readonly long intervalMs = (long)interval.TotalMilliseconds;
    private long last = long.MinValue / 2;
    private long unlogged;

    // nowMs: a monotonic clock in milliseconds (Environment.TickCount64). True when this failure is to be logged; unlogged
    // is then the number of failures counted since the last one logged.
    public bool TryEnter(long nowMs, out long unlogged)
    {
        var previous = Interlocked.Read(ref last);
        if (nowMs - previous < intervalMs || Interlocked.CompareExchange(ref last, nowMs, previous) != previous)
        {
            Interlocked.Increment(ref this.unlogged);
            unlogged = 0;
            return false;
        }
        unlogged = Interlocked.Exchange(ref this.unlogged, 0);
        return true;
    }
}
