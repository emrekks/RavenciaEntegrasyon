namespace MarketplaceHub.Infrastructure.Adapters.Hepsiburada;

// How many catalog requests of this process are on their way to Hepsiburada at once. The quota counts what arrives, the tokens count what leaves:
// were the way to Hepsiburada blocked for half a minute, everything that got a token meanwhile would arrive together with the next half minute's.
// With this many on their way in each of six processes (four workers, and two API copies while a deploy hands over) what arrives in any minute
// stays under the quota whatever the network does (HepsiburadaCatalogShareTests adds it up).
public sealed class HepsiburadaCatalogPlaces
{
    internal const int AtOnce = 3;
    private readonly SemaphoreSlim free = new(AtOnce, AtOnce);

    // One request's place, from right before its token until its answer began. Only the first in the token's line waits for one (Asking), so the
    // line keeps its order and no token is taken that has to wait.
    internal sealed class Place(HepsiburadaCatalogPlaces? places) : IDisposable
    {
        private bool held;

        public async ValueTask HoldAsync(CancellationToken cancellationToken)
        {
            if (held || places is null) return;
            await places.free.WaitAsync(cancellationToken);
            held = true;
        }

        public void Dispose()
        {
            if (!held) return;
            held = false;
            places!.free.Release();
        }
    }

    // The limiter that asks for a token of the key only with a place in hand. One that fails leaves no place taken: the request may wait long now.
    internal sealed class Asking(ISharedRateLimiter limiter, string placeKey, Place place) : ISharedRateLimiter
    {
        public async ValueTask<TimeSpan> TryTakeAsync(string key, double capacity, double tokensPerSecond, CancellationToken cancellationToken)
        {
            if (key != placeKey) return await limiter.TryTakeAsync(key, capacity, tokensPerSecond, cancellationToken);
            await place.HoldAsync(cancellationToken);
            var answered = false;
            try
            {
                var wait = await limiter.TryTakeAsync(key, capacity, tokensPerSecond, cancellationToken);
                answered = true;
                return wait;
            }
            finally { if (!answered) place.Dispose(); }
        }
    }
}
