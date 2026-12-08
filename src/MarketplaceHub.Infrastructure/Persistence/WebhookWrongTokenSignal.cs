using System.Collections.Concurrent;

namespace MarketplaceHub.Infrastructure.Persistence;

// B14B-W01 review: calls with a wrong route token to a KNOWN connection's address (the public id is no secret, so one call
// proves nothing; many calls are a marketplace or a hand-typed address still using an old or mistyped token). Counted here,
// in memory, per connection (only connections that exist reach it, so it stays as small as their number): nothing is
// written per call and no token is kept. A record is due once Threshold calls came within Window, and again at most once
// per RecordEvery while they go on; MarketplaceWebhookService writes it then. One API instance counts its own calls:
// a restart starts every count over (the next Threshold calls in a Window make the record due again), and N instances
// may each refresh the one record per connection, at most N times an hour. Neither can keep a record open: it closes
// from what is stored (the next delivery that gets through, or InstantNotificationService's hourly upkeep a quiet day
// after the record's stored LastSeenAt), never from this memory.
public sealed class WebhookWrongTokenSignal(TimeProvider timeProvider)
{
    public const int Threshold = 5;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan RecordEvery = TimeSpan.FromHours(1);

    private sealed class Calls
    {
        public readonly Queue<DateTimeOffset> Recent = new();
        public DateTimeOffset? RecordedAt;
    }

    private readonly ConcurrentDictionary<Guid, Calls> connections = new();

    // Counts one refused call; true when the record is due now (Threshold calls in the Window, none written in RecordEvery).
    public bool CountAndDue(Guid connectionId)
    {
        var now = timeProvider.GetUtcNow();
        var calls = connections.GetOrAdd(connectionId, _ => new Calls());
        lock (calls)
        {
            calls.Recent.Enqueue(now);
            while (calls.Recent.Count > 0 && now - calls.Recent.Peek() > Window) calls.Recent.Dequeue();
            while (calls.Recent.Count > Threshold) calls.Recent.Dequeue();
            if (calls.Recent.Count < Threshold) return false;
            if (calls.RecordedAt is { } recorded && now - recorded < RecordEvery) return false;
            calls.RecordedAt = now;
            return true;
        }
    }

    // A delivery that got through: the count starts over (the record itself is closed with the other refusals).
    public void Reset(Guid connectionId) => connections.TryRemove(connectionId, out _);
}
