using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The return read's side of the quarantine (ReturnQuarantinePolicy). Its writes are single statements on the quarantine
// row, timed by the database (now()): they read no job clock (the job goldens replay every read of theirs) and an upsert
// never fails a page on a race between two reads of the same claim. They touch no tracked entity, so a run's own changes
// are neither saved nor dropped by them.
internal static class ReturnQuarantine
{
    // A claim the read could not take in: its row is opened (or opened again, when it was resolved) and counts the read.
    // An open row keeps its "Görüldü"; only its last sighting, its count and its reason move.
    public static async Task NoteAsync(AppDbContext db, Guid tenantId, Guid connectionId, string? platformCode, string externalClaimId, string reasonCode, CancellationToken cancellationToken)
    {
        var claimId = (externalClaimId ?? "").Trim();
        if (claimId.Length is 0 or > 256) return;
        var code = string.IsNullOrWhiteSpace(reasonCode) ? ReturnQuarantinePolicy.ClaimContractInvalid : reasonCode.Trim()[..Math.Min(96, reasonCode.Trim().Length)];
        var platform = (platformCode ?? "").Trim().ToUpperInvariant();
        platform = platform[..Math.Min(32, platform.Length)];
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO sales.return_quarantine AS q ("Id", "TenantId", "ConnectionId", "PlatformCode", "ExternalClaimId", "ReasonCode", "Status", "AttemptCount", "FirstSeenAt", "LastSeenAt")
            VALUES ({Guid.CreateVersion7()}, {tenantId}, {connectionId}, {platform}, {claimId}, {code}, {ReturnQuarantinePolicy.Waiting}, 1, now(), now())
            ON CONFLICT ("TenantId", "ConnectionId", "ExternalClaimId") DO UPDATE SET
                "LastSeenAt" = now(),
                "ReasonCode" = EXCLUDED."ReasonCode",
                "Status" = {ReturnQuarantinePolicy.Waiting},
                "AttemptCount" = CASE WHEN q."Status" = {ReturnQuarantinePolicy.Resolved} THEN 1 ELSE q."AttemptCount" + 1 END,
                "FirstSeenAt" = CASE WHEN q."Status" = {ReturnQuarantinePolicy.Resolved} THEN now() ELSE q."FirstSeenAt" END,
                "SeenAt" = CASE WHEN q."Status" = {ReturnQuarantinePolicy.Resolved} THEN NULL ELSE q."SeenAt" END,
                "SeenByUserId" = CASE WHEN q."Status" = {ReturnQuarantinePolicy.Resolved} THEN NULL ELSE q."SeenByUserId" END,
                "ResolvedAt" = NULL
            """, cancellationToken);
    }

    // The issues of a page that name a claim (not a row position the adapter made up: "offset:", "page:", "unknown").
    public static async Task NotePageIssuesAsync(AppDbContext db, Guid tenantId, Guid connectionId, string? platformCode, IReadOnlyList<AdapterPageIssue>? issues, CancellationToken cancellationToken)
    {
        foreach (var issue in issues ?? [])
            if (NamesClaim(issue.Identity) && ReturnQuarantinePolicy.Quarantines(issue.Code)) await NoteAsync(db, tenantId, connectionId, platformCode, issue.Identity, issue.Code, cancellationToken);
    }

    internal static bool NamesClaim(string? identity) =>
        !string.IsNullOrWhiteSpace(identity)
        && !identity.StartsWith("offset:", StringComparison.Ordinal)
        && !identity.StartsWith("page:", StringComparison.Ordinal)
        && !string.Equals(identity, "unknown", StringComparison.Ordinal);

    // The connection's open rows, read once per run: a read resolves only claims that are on it.
    public static async Task<HashSet<string>> OpenClaimIdsAsync(AppDbContext db, Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        (await db.ReturnQuarantine.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Status != ReturnQuarantinePolicy.Resolved)
            .Select(x => x.ExternalClaimId)
            .ToListAsync(cancellationToken))
        .ToHashSet(StringComparer.Ordinal);

    // A claim a later read took: its open row is resolved.
    public static Task<int> ResolveAsync(AppDbContext db, Guid tenantId, Guid connectionId, string externalClaimId, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE sales.return_quarantine SET "Status" = {ReturnQuarantinePolicy.Resolved}, "ResolvedAt" = now()
            WHERE "TenantId" = {tenantId} AND "ConnectionId" = {connectionId} AND "ExternalClaimId" = {externalClaimId.Trim()} AND "Status" <> {ReturnQuarantinePolicy.Resolved}
            """, cancellationToken);

    // The open rows a list or a count shows: the connection still exists.
    public static IQueryable<ReturnQuarantineEntry> Open(AppDbContext db, Guid tenantId) =>
        db.ReturnQuarantine.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Status != ReturnQuarantinePolicy.Resolved)
            .Where(x => db.PlatformConnections.Any(c => c.TenantId == x.TenantId && c.Id == x.ConnectionId && c.Status != ConnectionLeftovers.DeletedStatus));

    // The problem count: open rows nobody marked "Görüldü".
    public static IQueryable<ReturnQuarantineEntry> Unseen(AppDbContext db, Guid tenantId) => Open(db, tenantId).Where(x => x.SeenAt == null);
}
