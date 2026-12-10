using System.Collections.Concurrent;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// The measurement rows (integration.offer_write_shadow_diffs) one process has already seen committed. The shadow compares
// the pipeline's decision with the model's on every build, and a lasting condition (a lane quiet only because its LEGACY
// value equals the desired one, IDLE_ON_LEGACY) gives the same row (TenantId, OfferId, Kind, Fingerprint) every time: the
// unique index drops all but the first, one INSERT … ON CONFLICT DO NOTHING round trip each (10 Dec 2026 measurement: 124,707
// of them for 191 new rows in 4.7 hours). A row is remembered only after the transaction that carried it committed, so a
// rolled back or failed fold is tried again; a new fingerprint (another desired version, another reason or state) is a
// different row and is always written. Memory is per process and bounded: a row is remembered for `Lifetime` (far less than
// the 14 days the table keeps, so a row the retention removed while its condition lasts is written again within hours) and at
// most `Capacity` rows are held (full: expired ones go first, then all of them go and are tried once more). A restart
// forgets everything: the worst case is one more attempt per row, which the unique index still answers. It decides nothing
// but whether to ask the database again; the shadow's states and its marketplace-facing effects never read it.
internal sealed class OfferWriteDiffMemory(TimeSpan? lifetime = null, int capacity = OfferWriteDiffMemory.DefaultCapacity, Func<long>? clock = null)
{
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromHours(12);
    public const int DefaultCapacity = 100_000;

    private readonly record struct Key(Guid TenantId, Guid OfferId, string Kind, string Fingerprint);

    private readonly ConcurrentDictionary<Key, long> expiresAt = new();
    private readonly long lifetimeMs = (long)(lifetime ?? DefaultLifetime).TotalMilliseconds;
    private readonly Func<long> now = clock ?? (() => Environment.TickCount64);
    private long skipped;

    public int Count => expiresAt.Count;

    // How many rows were left out because they were already remembered.
    public long Skipped => Interlocked.Read(ref skipped);

    // The diffs the database has not been asked about (or not within the lifetime).
    public List<OfferWriteShadowDiff> Unwritten(IEnumerable<OfferWriteShadowDiff> diffs)
    {
        var at = now();
        var unwritten = new List<OfferWriteShadowDiff>();
        foreach (var diff in diffs)
        {
            if (expiresAt.TryGetValue(KeyOf(diff), out var until) && until > at) Interlocked.Increment(ref skipped);
            else unwritten.Add(diff);
        }
        return unwritten;
    }

    // Called after the transaction that wrote (or found already there) these rows committed.
    public void Remember(IReadOnlyCollection<OfferWriteShadowDiff> diffs)
    {
        if (diffs.Count == 0) return;
        var at = now();
        if (expiresAt.Count + diffs.Count > capacity)
        {
            foreach (var pair in expiresAt)
                if (pair.Value <= at) expiresAt.TryRemove(pair.Key, out _);
            if (expiresAt.Count + diffs.Count > capacity) expiresAt.Clear();
        }
        foreach (var diff in diffs) expiresAt[KeyOf(diff)] = at + lifetimeMs;
    }

    private static Key KeyOf(OfferWriteShadowDiff diff) => new(diff.TenantId, diff.OfferId, diff.Kind, diff.Fingerprint);
}
