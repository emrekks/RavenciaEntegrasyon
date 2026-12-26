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

    // A Hepsiburada package page whose packages named no order lines (OrderReadService.HepsiburadaOrders).
    internal const string SnapshotKind = "package-order-snapshot";

    // L26-3: what a whole refused read carried, inside its key, so the later read that takes it can be told from one of another
    // package of the order. A key without it (written before 26 Dec 2026, or more packages than fit) is never closed by a read of
    // a stored order.
    private const string PackagesPart = ":packages=";
    private const int MaxNamedPackages = 20;

    // {kind}:{connection}:{order}:packages={package,package}:{event ms}. The list is empty when the refused read had no package.
    internal static string OrderKey(string kind, Guid connectionId, string externalOrderId, IEnumerable<RemotePackage> packages, DateTimeOffset at)
    {
        var ids = packages.Select(package => package.ExternalPackageId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var named = ids.Length <= MaxNamedPackages && ids.All(id => !string.IsNullOrWhiteSpace(id) && !id.Contains(','));
        return $"{kind}:{connectionId}:{externalOrderId}{(named ? PackagesPart + string.Join(',', ids) : "")}:{at.ToUnixTimeMilliseconds()}";
    }

    // The order an order-level refusal names: its key between the connection and the event time, without the packages.
    internal static string OrderIdOf(string subject) => subject.IndexOf(PackagesPart, StringComparison.Ordinal) is > 0 and var at ? subject[..at] : subject;

    internal static string StatusOrderKey(Guid connectionId, string externalOrderId) => $"package-status-order:{connectionId}:{externalOrderId}";

    private static string[] ReadRefusalPrefixes(Guid connectionId) => [.. OrderKinds.Append(SnapshotKind).Select(kind => $"{kind}:{connectionId}:")];

    // Whether this accepted read takes what the refused read of the key carried: the same order, an event not older, and every
    // refused package among its detailed ones (a split package by the children that name it).
    internal static bool Takes(string key, Guid connectionId, RemoteOrder remote)
    {
        if (ReadRefusalPrefixes(connectionId).FirstOrDefault(prefix => key.StartsWith($"{prefix}{remote.ExternalOrderId}{PackagesPart}", StringComparison.Ordinal)) is not { } start) return false;
        var rest = key[(start.Length + remote.ExternalOrderId.Length + PackagesPart.Length)..];
        var lastColon = rest.LastIndexOf(':');
        if (lastColon < 0 || !long.TryParse(rest[(lastColon + 1)..], out var refusedAt) || remote.LastModifiedAt.ToUnixTimeMilliseconds() < refusedAt) return false;
        var taken = remote.Packages.Where(package => !package.IsStatusObservation)
            .SelectMany(package => new[] { package.ExternalPackageId, package.OriginExternalPackageId }).ToHashSet(StringComparer.Ordinal);
        return taken.Count > 0 && rest[..lastColon].Split(',', StringSplitOptions.RemoveEmptyEntries).All(taken.Contains);
    }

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

    // Hepsiburada's own two (only its reads write them): an order its status list named but the order service did not find, and a
    // package row that could not be tied to an order.
    private static IEnumerable<string> HepsiburadaKeys(Guid connectionId, RemoteOrder remote) =>
        remote.Packages.Where(package => !package.IsStatusObservation)
            .Select(package => $"package-contract:{connectionId}:{package.ExternalPackageId}:{HepsiburadaPackagePolicy.OrderLinkMissingCode}")
            .Prepend(StatusOrderKey(connectionId, remote.ExternalOrderId));

    // The open page refusals of these orders by key, in one query. A refusal this unit of work has just recorded (the same
    // page took one package of the order and refused another) is left out: the read did not take what it names.
    public async Task<IReadOnlyDictionary<string, OperationalIssue>> OpenPageRefusalsAsync(Guid tenantId, Guid connectionId, string? platformCode, IEnumerable<RemoteOrder> remotes, CancellationToken cancellationToken)
    {
        var keys = remotes.SelectMany(remote => PageKeys(connectionId, platformCode, remote).Concat(HepsiburadaKeys(connectionId, remote))).Distinct(StringComparer.Ordinal).ToArray();
        var whole = ReadRefusalPrefixes(connectionId);
        var open = await db.OperationalIssues.Where(x => x.TenantId == tenantId && x.Status != IssueStatus.Resolved
                && (keys.Contains(x.DedupeKey) || x.DedupeKey.Contains(PackagesPart) && whole.Any(prefix => x.DedupeKey.StartsWith(prefix)))).ToListAsync(cancellationToken);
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
        var closed = PageKeys(connectionId, platformCode, remote).Concat(HepsiburadaKeys(connectionId, remote))
            .Concat(open.Keys.Where(key => Takes(key, connectionId, remote)));
        foreach (var key in closed.Distinct(StringComparer.Ordinal))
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
