using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters;
using MarketplaceHub.Infrastructure.Adapters.Trendyol.Mapping;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The notes that say a marketplace order was refused, closed by the read that takes it. One place for every marketplace:
// every order read ends in OrderIngestionService.UpsertOrderCore, which calls it once the read has passed its own checks.
internal sealed class OrderRefusalNotes(AppDbContext db, TimeProvider timeProvider)
{
    // The order-level refusal keys UpsertOrderCore records (each ends with the event's time in ms).
    internal static readonly string[] OrderKinds = ["order-contract", "order-lines", "order-coverage"];

    // What a mapper refuses a whole order or package with (RefusedOrders); an unreadable line has its own code and its own
    // closing (UnreadableOrderLines).
    private static readonly string[] PageCodes =
        [RefusedOrders.IssueCode, OrderQuarantinePolicy.TotalUnreadable, OrderQuarantinePolicy.DiscountUnreadable, OrderQuarantinePolicy.RefundUnreadable];

    // The keys a page's refusal of this order may stand under: the read's prefix (the window reads' own, the reconcile's and
    // the webhook's), the connection, the order's or the package's number, the code.
    private static IEnumerable<string> PageKeys(Guid connectionId, string? platformCode, RemoteOrder remote) =>
        from prefix in new[] { $"{platformCode?.ToLowerInvariant()}-order-contract", "order-contract", "order-webhook-contract" }
        from identity in remote.Packages.Select(package => package.ExternalPackageId).Append(remote.ExternalOrderId)
        where !string.IsNullOrWhiteSpace(identity)
        from code in PageCodes
        select $"{prefix}:{connectionId}:{identity}:{code}";

    // The open page refusals of these orders by key, in one query. A refusal this unit of work has just recorded (the same
    // page took one package of the order and refused another) is left out: the read did not take what it names.
    public async Task<IReadOnlyDictionary<string, OperationalIssue>> OpenPageRefusalsAsync(Guid tenantId, Guid connectionId, string? platformCode, IEnumerable<RemoteOrder> remotes, CancellationToken cancellationToken)
    {
        var keys = remotes.SelectMany(remote => PageKeys(connectionId, platformCode, remote)).Distinct(StringComparer.Ordinal).ToArray();
        var open = await db.OperationalIssues.Where(x => x.TenantId == tenantId && keys.Contains(x.DedupeKey) && x.Status != IssueStatus.Resolved).ToListAsync(cancellationToken);
        return open.Where(issue => db.Entry(issue).State == EntityState.Unchanged).ToDictionary(issue => issue.DedupeKey, StringComparer.Ordinal);
    }

    // open: the page's refusals read ahead; null reads this order's own. An order rebuilt from a return claim, and a
    // read without any line (Hepsiburada's package status), are not reads of the order: they prove nothing about what was refused.
    public async Task ClosePageRefusalsAsync(Guid tenantId, Guid connectionId, string? platformCode, RemoteOrder remote, IReadOnlyDictionary<string, OperationalIssue>? open, CancellationToken cancellationToken)
    {
        if (remote.Lines.Count == 0 && !remote.Packages.Any(package => package.UnreadableLineCount > 0)) return;
        if (TrendyolJsonMapper.IsReturnClaimReadModelSnapshot(remote.CustomerSnapshotJson)) return;
        open ??= await OpenPageRefusalsAsync(tenantId, connectionId, platformCode, [remote], cancellationToken);
        if (open.Count == 0) return;
        foreach (var key in PageKeys(connectionId, platformCode, remote))
            if (open.TryGetValue(key, out var issue) && issue.Status != IssueStatus.Resolved) IssueRecorder.Close(issue, timeProvider.GetUtcNow());
    }

    // A new order that lands closes what kept it out before: its not-imported notice and its refusals.
    public async Task ResolveForNewOrderAsync(Guid tenantId, Guid connectionId, RemoteOrder remote, CancellationToken cancellationToken)
    {
        var marker = OrderIngestionService.OrderNotImportedKey(connectionId, remote.ExternalOrderId);
        var prefixes = OrderKinds.Select(kind => $"{kind}:{connectionId}:{remote.ExternalOrderId}:")
            .Concat(remote.Packages.Where(package => !string.IsNullOrWhiteSpace(package.ExternalPackageId))
                .Select(package => OperationalIssueRetentionService.PackageQuantityIssuePrefix(connectionId, package.ExternalPackageId)))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var open = await db.OperationalIssues
            .Where(x => x.TenantId == tenantId && x.Status != IssueStatus.Resolved && (x.DedupeKey == marker || prefixes.Any(prefix => x.DedupeKey.StartsWith(prefix))))
            .ToListAsync(cancellationToken);
        // Notices this run recorded and has not saved yet (the re-read's own not-imported notice) close too.
        open.AddRange(db.OperationalIssues.Local.Where(x => x.TenantId == tenantId && x.Status != IssueStatus.Resolved
            && (x.DedupeKey == marker || prefixes.Any(prefix => x.DedupeKey.StartsWith(prefix, StringComparison.Ordinal)))));
        var now = timeProvider.GetUtcNow();
        foreach (var issue in open)
        {
            issue.Status = IssueStatus.Resolved;
            issue.ResolvedAt = now;
        }
        // Its quarantine row closes with the same save that stores the order (OrderQuarantinePolicy: resolved by the data).
        foreach (var entry in await db.OrderQuarantine.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ExternalOrderId == remote.ExternalOrderId && x.Status != OrderQuarantinePolicy.Resolved).ToListAsync(cancellationToken))
        {
            entry.Status = OrderQuarantinePolicy.Resolved;
            entry.ResolvedAt = now;
        }
    }
}
