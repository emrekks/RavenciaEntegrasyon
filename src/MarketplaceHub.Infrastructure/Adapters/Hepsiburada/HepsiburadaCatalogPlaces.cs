namespace MarketplaceHub.Infrastructure.Adapters.Hepsiburada;

// How many catalog requests of this process are on their way to Hepsiburada at once. The quota counts what arrives, the tokens count what leaves:
// were the way to Hepsiburada blocked for half a minute, everything that got a token meanwhile would arrive together with the next half minute's.
// With this many on their way in each of six processes (four workers, and two API copies while a deploy hands over) what arrives in any minute
// stays under the quota (HepsiburadaCatalogShareTests adds it up).
public sealed class HepsiburadaCatalogPlaces(TimeProvider timeProvider)
{
    internal const int AtOnce = 3;
    // Of the workspaces beside the installation's own: slow answers to them leave the installation's requests a way.
    internal const int OfOthers = 2;
    // A request that was given up may still arrive for a while, out of what the connection had taken already.
    internal static readonly TimeSpan KeptUnanswered = TimeSpan.FromMinutes(1);
    private readonly TimeProvider clock = timeProvider;
    private readonly Slots free = new(AtOnce);
    private readonly Slots others = new(OfOthers);

    // One request's place: held from right before its token until its answer began (Asking). A request that waits for its token holds none.
    internal sealed class Place(HepsiburadaCatalogPlaces? places) : IDisposable
    {
        private bool held, amongOthers;

        // Another workspace's request, before it stands in the common line: there it would keep the installation's waiting behind it.
        public async Task EnterAsOtherAsync(CancellationToken cancellationToken)
        {
            if (places is null) return;
            await places.others.WaitAsync(cancellationToken);
            amongOthers = true;
        }

        public async ValueTask HoldAsync(CancellationToken cancellationToken)
        {
            if (held || places is null) return;
            await places.free.WaitAsync(cancellationToken);
            held = true;
        }

        public void GiveBack()
        {
            if (held) places!.free.Release();
            held = false;
        }

        // Sent, and given up before an answer came: the place is given back only once nothing of it can be on its way.
        public void GiveBackLater()
        {
            if (!held) return;
            _ = LaterAsync(places!, amongOthers);
            held = amongOthers = false;
        }

        private static async Task LaterAsync(HepsiburadaCatalogPlaces places, bool amongOthers)
        {
            await Task.Delay(KeptUnanswered, places.clock);
            places.free.Release();
            if (amongOthers) places.others.Release();
        }

        public void Dispose()
        {
            GiveBack();
            if (amongOthers) places!.others.Release();
            amongOthers = false;
        }
    }

    // The limiter that asks for a token of the key only with a place in hand, so that no token waits for one. Without a token the place is given back.
    internal sealed class Asking(ISharedRateLimiter limiter, string placeKey, Place place) : ISharedRateLimiter
    {
        public async ValueTask<TimeSpan> TryTakeAsync(string key, double capacity, double tokensPerSecond, CancellationToken cancellationToken)
        {
            if (key != placeKey) return await limiter.TryTakeAsync(key, capacity, tokensPerSecond, cancellationToken);
            await place.HoldAsync(cancellationToken);
            var taken = false;
            try
            {
                var wait = await limiter.TryTakeAsync(key, capacity, tokensPerSecond, cancellationToken);
                taken = wait <= TimeSpan.Zero;
                return wait;
            }
            finally { if (!taken) place.GiveBack(); }
        }
    }

    // First come, first served. A request is given a slot or gives up, never both. Not a SemaphoreSlim: that one goes on with a waiting request from
    // another thread, so on the simulated clock of the tests what a request waited would depend on the machine.
    private sealed class Slots(int count)
    {
        private readonly Lock gate = new();
        private readonly Queue<TaskCompletionSource> waiting = new();
        private int left = count;

        public async Task WaitAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TaskCompletionSource turn;
            lock (gate)
            {
                if (left > 0) { left--; return; }
                turn = new(TaskCreationOptions.RunContinuationsAsynchronously);
                waiting.Enqueue(turn);
            }
            await using var givesUp = cancellationToken.Register(() => turn.TrySetCanceled(cancellationToken));
            await turn.Task;
        }

        public void Release()
        {
            lock (gate)
            {
                while (waiting.TryDequeue(out var turn))
                    if (turn.TrySetResult()) return;
                left++;
            }
        }
    }
}
