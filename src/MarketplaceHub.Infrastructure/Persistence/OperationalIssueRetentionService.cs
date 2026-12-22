using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// An operational issue about a past event that has not been seen for a month is resolved: nothing will ever say more about
// it, and it buried the live ones. The next occurrence reopens the same record. One whose cause can still be read is
// judged by that cause, never by its age (ReviewCausesAsync).
// A resolved issue is deleted once it was resolved, and last seen, longer ago than the retention: many
// issue keys carry an event id or a timestamp, so they would otherwise pile up forever. An issue the stale
// pass resolves today is therefore kept for the retention period instead of being deleted in the same pass.
public sealed class OperationalIssueRetentionService(AppDbContext db, TimeProvider timeProvider)
{
    // An order the import refused stays on screen until it is imported (owner, 14 Nov 2026): its notice is not stale
    // however long it waits; the import resolves it.
    public const string OrderNotImportedCode = "ORDER_NOT_IMPORTED";

    // The records whose cause the panel can read (ReadableIssueCauses), not seen for staleAfter: closed when the cause is over,
    // dated today when it is still there. Closed counts the first, Kept the second.
    public async Task<(int Closed, int Kept)> ReviewCausesAsync(TimeSpan staleAfter, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var cutoff = now - staleAfter;
        var (closed, kept) = (0, 0);
        foreach (var cause in ReadableIssueCauses.All)
        {
            if (cause.Gone is not null) closed += await db.Database.ExecuteSqlRawAsync(ReadableIssueCauses.CloseSql(cause), ReadableIssueCauses.Times(now, cutoff), cancellationToken);
            if (cause.Present is not null) kept += await db.Database.ExecuteSqlRawAsync(ReadableIssueCauses.KeepSql(cause), ReadableIssueCauses.Times(now, cutoff), cancellationToken);
        }
        return (closed, kept);
    }

    // Closes by age only what no row can tell more about: never a record of ReadableIssueCauses, nor one whose state the issue
    // sync derives (OperationalIssueKinds.StateDerived: a failed job still open, a missing listing, a failing sync), which
    // closes when its condition clears, however long that takes. Only resolved issues are ever deleted (DeleteResolvedAsync).
    public Task<int> ResolveStaleAsync(TimeSpan staleAfter, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var derived = string.Join(", ", OperationalIssueKinds.StateDerived.Select(kind => $"'{kind}'"));
        return db.Database.ExecuteSqlRawAsync(ReadableIssueCauses.Raw($"""
            UPDATE ops.operational_issues i SET "Status" = 'Resolved', "ResolutionKind" = '{OperationalIssueKinds.ResolvedStale}', "ResolvedAt" = @now
            WHERE i."Status" = 'Open' AND i."LastSeenAt" < @cutoff AND (i."Kind" IS NULL OR i."Kind" NOT IN ({derived}))
              AND NOT ({ReadableIssueCauses.Covered})
            """), ReadableIssueCauses.Times(now, now - staleAfter), cancellationToken);
    }

    public const string PackageQuantityRejectedCode = "PACKAGE_QUANTITY_INVARIANT_REJECTED";

    // The key MarketplaceJobProcessor gives a package's quantity refusal: package-quantity:{connection}:{package}:{event ms}.
    public static string PackageQuantityIssuePrefix(Guid connectionId, string externalPackageId) => $"package-quantity:{connectionId}:{externalPackageId}:";

    // The connection and package a quantity refusal names; null for another key shape (an order-level key).
    public static (Guid ConnectionId, string ExternalPackageId)? ParsePackageQuantityIssueKey(string dedupeKey)
    {
        var parts = dedupeKey.Split(':');
        return parts.Length == 4 && parts[0] == "package-quantity" && Guid.TryParse(parts[1], out var connectionId)
            && parts[2].Length > 0 && long.TryParse(parts[3], out _)
            ? (connectionId, parts[2])
            : null;
    }

    // A Trendyol quantity refusal of a package that no longer needs one: the package is superseded (a stored package
    // names it as its origin: a split parent whose children were read), or Trendyol no longer lists it (it was not
    // reported again for absentAfter and the panel never stored it; live 2 Nov 2026: 4040543346, a removed split
    // parent, is not in the Trendyol panel).
    public async Task<int> ResolveSupersededPackageQuantityIssuesAsync(TimeSpan absentAfter, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var open = await db.OperationalIssues
            .Where(issue => issue.Status != IssueStatus.Resolved && issue.Code == PackageQuantityRejectedCode && issue.TenantId != null)
            .ToListAsync(cancellationToken);
        var resolved = 0;
        foreach (var issue in open)
        {
            if (ParsePackageQuantityIssueKey(issue.DedupeKey) is not { } key) continue;
            var tenantId = issue.TenantId!.Value;
            var isTrendyol = await db.PlatformConnections.AnyAsync(connection => connection.TenantId == tenantId && connection.Id == key.ConnectionId && connection.PlatformCode == PlatformCodes.Trendyol, cancellationToken);
            if (!isTrendyol) continue;
            var superseded = await db.ShipmentPackages.AnyAsync(package => package.TenantId == tenantId && package.ConnectionId == key.ConnectionId
                && package.OriginExternalPackageId == key.ExternalPackageId && package.ExternalPackageId != key.ExternalPackageId, cancellationToken);
            var absent = !superseded && issue.LastSeenAt < now - absentAfter
                && !await db.ShipmentPackages.AnyAsync(package => package.TenantId == tenantId && package.ConnectionId == key.ConnectionId && package.ExternalPackageId == key.ExternalPackageId, cancellationToken);
            if (!superseded && !absent) continue;
            issue.Status = IssueStatus.Resolved;
            issue.ResolvedAt = now;
            resolved++;
        }
        if (resolved > 0) await db.SaveChangesAsync(cancellationToken);
        return resolved;
    }

    // A return line reported as not matching any order line (return-line-unlinked:{connection}:{claim}:{line}) whose
    // line the importer has linked since (the order was read after the claim). A claim that is not read again would keep
    // the notice open for ever (audit 14 Nov 2026: five such notices, every line linked).
    public async Task<int> ResolveLinkedReturnLineIssuesAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        return await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE ops.operational_issues issue SET "Status" = {IssueStatus.Resolved.ToString()}, "ResolvedAt" = {now}
            WHERE issue."Code" = 'RETURN_LINE_ORDER_LINE_NOT_FOUND' AND issue."Status" <> {IssueStatus.Resolved.ToString()} AND issue."TenantId" IS NOT NULL
              AND EXISTS (
                SELECT 1 FROM sales.return_claims claim
                JOIN sales.return_lines line ON line."TenantId" = claim."TenantId" AND line."ClaimId" = claim."Id"
                WHERE claim."TenantId" = issue."TenantId"
                  AND issue."DedupeKey" = 'return-line-unlinked:' || claim."ConnectionId"::text || ':' || claim."ExternalClaimId" || ':' || line."ExternalLineId")
            """, cancellationToken);
    }

    // Y5 (scan 23 Nov 2026): the open issues whose subject is gone or whose writer's own guard no longer holds
    // (OrphanedOperationalIssues), every tenant, in bounded batches; how many per issue code and reason.
    public Task<IReadOnlyDictionary<(string Code, string Reason), int>> ResolveOrphanedAsync(int batchSize, int maxBatches, CancellationToken cancellationToken) =>
        OrphanedOperationalIssues.ResolveAsync(db, null, timeProvider.GetUtcNow(), batchSize, maxBatches, OrphanedOperationalIssues.MaintenanceActor, cancellationToken);

    public async Task<int> DeleteResolvedAsync(TimeSpan retention, CancellationToken cancellationToken)
    {
        var cutoff = timeProvider.GetUtcNow() - retention;
        // Issues resolved before ResolvedAt existed (or by a path that does not set it) fall back to LastSeenAt.
        // An offer issue the owner marked "Sorun Yok" is kept while its offer exists: the mark is what keeps the automatic
        // send from opening it again on the same values (OfferIssueNoProblem), also after a month with the writes off.
        // The key is parsed here into its connection and variant, and the offers are looked up by those columns (their unique
        // index); a key that does not parse keeps nothing, as before.
        var expired = db.OperationalIssues.AcrossTenants("OperationalIssue@OperationalIssueRetentionService.DeleteResolvedAsync")
            .Where(issue => issue.Status == IssueStatus.Resolved && issue.LastSeenAt < cutoff
                && (issue.ResolvedAt ?? issue.LastSeenAt) < cutoff);
        var marked = (await expired
                .Where(issue => issue.TenantId != null && issue.DedupeKey.StartsWith(PriceInventoryOfferIssues.KeyPrefix) && issue.Summary.Contains(OfferIssueNoProblem.MarkStart))
                .Select(issue => new { issue.Id, TenantId = issue.TenantId!.Value, issue.DedupeKey })
                .ToListAsync(cancellationToken))
            .Select(issue => (issue.Id, issue.TenantId, Key: PriceInventoryOfferIssues.Parse(issue.DedupeKey)))
            .Where(issue => issue.Key is not null)
            .ToList();
        var keep = new List<Guid>();
        foreach (var tenant in marked.GroupBy(issue => issue.TenantId))
        {
            var connectionIds = tenant.Select(issue => issue.Key!.Value.ConnectionId).Distinct().ToArray();
            var variantIds = tenant.Select(issue => issue.Key!.Value.VariantId).Distinct().ToArray();
            var held = (await db.ChannelOffers.AsNoTracking()
                    .Where(offer => offer.TenantId == tenant.Key && connectionIds.Contains(offer.ConnectionId) && variantIds.Contains(offer.VariantId))
                    .Select(offer => new { offer.ConnectionId, offer.VariantId })
                    .ToListAsync(cancellationToken))
                .Select(offer => (offer.ConnectionId, offer.VariantId))
                .ToHashSet();
            keep.AddRange(tenant.Where(issue => held.Contains(issue.Key!.Value)).Select(issue => issue.Id));
        }
        return await expired.Where(issue => !keep.Contains(issue.Id)).ExecuteDeleteAsync(cancellationToken);
    }
}
