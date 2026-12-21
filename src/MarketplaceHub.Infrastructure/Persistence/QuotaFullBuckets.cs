using MarketplaceHub.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Second worker G3 (21 Dec 2026): the quota buckets a worker copy found full, shared with the other copies
// (integration.quota_full_buckets, migration AddQuotaFullBuckets; not in the EF model). Quota-aware leasing holds the background
// jobs of a full bucket in the queue (QuotaPressure, JobQuotaHold), but a bucket is found full by a request of this process that
// waits for its token, so a second copy knew nothing of it and leased those jobs into its slots, where they waited. With more
// than one copy (Worker:Replicas) each copy runs SyncAsync every Interval: it records the buckets it finds full now, each with the
// connection + job type pairs it learned to use it, renews them while they stay full and deletes them once they are not; then it
// reads the other copies' records into its QuotaPressure (ShareFrom). Held and IsFull then count them as this process's own, with
// the same rule: the hold lasts while the finding copy has a request waiting past the saturation time (its record is deleted at
// its next pass once the last one ends) and never past the record's end (Lifetime: a copy that died or lost the database holds
// nothing for longer), and a job is still held at most the maximum hold after it became runnable (the lease query's rule). Only
// background work is held, as before: nothing is sent twice and no quota is passed, the record only keeps jobs out of a slot.
// One copy never runs this: nothing is written or read and the hold is this process's alone.
public sealed class QuotaFullBuckets(QuotaPressure pressure, string copy)
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);
    // A record runs this long after its last renewal; a pass renews it once less than RenewWithin is left.
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan RenewWithin = TimeSpan.FromSeconds(20);
    public const int MaximumPairsPerBucket = 200;

    // Whether this copy may have records: true at start, so the first pass deletes what an earlier run under the same name left.
    private bool recorded = true;
    private HashSet<string> sharedKeys = new(StringComparer.Ordinal);

    // One pass. True when a bucket another copy had found full is no longer recorded (the jobs held for it may be leased now).
    public async Task<bool> SyncAsync(AppDbContext db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        now = now.ToUniversalTime();
        var full = pressure.FullBuckets(now, MaximumPairsPerBucket);
        if (full.Count > 0 || recorded)
        {
            string[] keys = [.. full.Select(bucket => bucket.Key)];
            string[] pairKeys = [.. full.SelectMany(bucket => bucket.Pairs.Select(_ => bucket.Key))];
            Guid[] connections = [.. full.SelectMany(bucket => bucket.Pairs.Select(pair => pair.ConnectionId))];
            string[] jobTypes = [.. full.SelectMany(bucket => bucket.Pairs.Select(pair => pair.JobType))];
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                WITH ended AS (
                    DELETE FROM integration.quota_full_buckets
                    WHERE "Copy" = {copy} AND NOT ("Key" = ANY({keys}::text[])))
                INSERT INTO integration.quota_full_buckets AS recorded ("Key", "Copy", "ExpiresAt", "ConnectionIds", "JobTypes")
                SELECT full_key.key, {copy}, {now + Lifetime},
                       coalesce((SELECT array_agg(pair.connection_id ORDER BY pair.ordinal) FROM unnest({pairKeys}::text[], {connections}::uuid[], {jobTypes}::text[])
                           WITH ORDINALITY AS pair(key, connection_id, job_type, ordinal) WHERE pair.key = full_key.key), ARRAY[]::uuid[]),
                       coalesce((SELECT array_agg(pair.job_type ORDER BY pair.ordinal) FROM unnest({pairKeys}::text[], {connections}::uuid[], {jobTypes}::text[])
                           WITH ORDINALITY AS pair(key, connection_id, job_type, ordinal) WHERE pair.key = full_key.key), ARRAY[]::text[])
                FROM unnest({keys}::text[]) AS full_key(key)
                ON CONFLICT ("Key", "Copy") DO UPDATE
                SET "ExpiresAt" = EXCLUDED."ExpiresAt", "ConnectionIds" = EXCLUDED."ConnectionIds", "JobTypes" = EXCLUDED."JobTypes"
                WHERE recorded."ExpiresAt" < {now + RenewWithin}
                   OR recorded."ConnectionIds" <> EXCLUDED."ConnectionIds"
                   OR recorded."JobTypes" <> EXCLUDED."JobTypes"
                """, cancellationToken);
            recorded = full.Count > 0;
        }
        var rows = await db.Database.SqlQuery<Row>($"""
            SELECT bucket."Key" AS "Key", bucket."ExpiresAt" AS "ExpiresAt", pair.connection_id AS "ConnectionId", pair.job_type AS "JobType"
            FROM integration.quota_full_buckets bucket
            LEFT JOIN LATERAL unnest(bucket."ConnectionIds", bucket."JobTypes") AS pair(connection_id, job_type) ON true
            WHERE bucket."Copy" <> {copy} AND bucket."ExpiresAt" > {now}
            """).ToListAsync(cancellationToken);
        var others = rows.GroupBy(row => (row.Key, row.ExpiresAt))
            .Select(group => new QuotaPressure.SharedBucket(group.Key.Key, group.Key.ExpiresAt,
                [.. group.Where(row => row.ConnectionId is not null && row.JobType is not null).Select(row => (row.ConnectionId!.Value, row.JobType!))]))
            .ToList();
        pressure.ShareFrom(others);
        var keysNow = others.Select(other => other.Key).ToHashSet(StringComparer.Ordinal);
        var opened = sharedKeys.Any(key => !keysNow.Contains(key));
        sharedKeys = keysNow;
        return opened;
    }

    private sealed record Row(string Key, DateTimeOffset ExpiresAt, Guid? ConnectionId, string? JobType);
}
