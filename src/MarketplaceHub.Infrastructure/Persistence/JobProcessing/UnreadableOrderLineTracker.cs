using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The product lines of an order the panel could not read (UnreadableOrderLines): counted on their package, said in an issue
// and closed once a read brings them. Moved from OrderIngestionService (23 Dec 2026), for one run of one job as there.
internal sealed class UnreadableOrderLineTracker(AppDbContext db, IssueRecorder issues, TimeProvider timeProvider, JobRunContext run)
{
    private Task RecordIssue(Guid tenantId, string key, string code, string summary, CancellationToken cancellationToken) =>
        issues.RecordAsync(tenantId, key, code, summary, timeProvider.GetUtcNow(), cancellationToken);

    private Task ResolveIssue(Guid tenantId, string key, CancellationToken cancellationToken) =>
        issues.ResolveAsync(tenantId, key, timeProvider.GetUtcNow(), cancellationToken);

    // The package's unreadable product lines as a detailed read found them (RemotePackage.UnreadableLineCount; null: the
    // read does not judge them), the same for every marketplace (UnreadableOrderLines). While lines are unreadable the
    // order carries an open issue that says so; a read that finds every line again clears the count and resolves it, and
    // the line issues the adapters raised for the package (whatever the read: order poll, notification, package list).
    // True when the count changed.
    public async Task<bool> ApplyUnreadableLines(Guid tenantId, Guid connectionId, string? platformCode, string orderNumber, ShipmentPackage package, int? readCount, CancellationToken cancellationToken)
    {
        if (readCount is not { } count) return false;
        var issueKey = UnreadableOrderLines.PackageIssueKey(connectionId, package.ExternalPackageId);
        if (count > 0)
            await RecordIssue(tenantId, issueKey, UnreadableOrderLines.IssueCode, UnreadableOrderLines.PackageIssueSummary(platformCode, orderNumber, package.ExternalPackageId, count), cancellationToken);
        if (package.UnreadableLineCount == count) return false;
        var cleared = package.UnreadableLineCount > 0 && count == 0;
        package.UnreadableLineCount = count;
        if (!cleared) return true;
        // The adapters' line issues are keyed {source}:{connection}:{package}[:{line}]:{code}.
        var packageKey = $":{connectionId}:{package.ExternalPackageId}:";
        var now = timeProvider.GetUtcNow();
        foreach (var issue in await db.OperationalIssues.Where(x => x.TenantId == tenantId && x.Status != IssueStatus.Resolved
                && (x.DedupeKey == issueKey || (x.Code == UnreadableOrderLines.IssueCode || x.Code == UnreadableOrderLines.AmountIssueCode || x.Code == MissingLinesIssueCode) && x.DedupeKey.Contains(packageKey))).ToListAsync(cancellationToken))
        {
            issue.Status = IssueStatus.Resolved;
            issue.ResolvedAt = now;
        }
        return true;
    }

    // The product lines a Hepsiburada order detail left out as unreadable (RemoteOrder.UnreadableLines). The detail lists no
    // packages, and a package met in a status list judges no lines, so nothing else would say the order is short of a line:
    // each one is counted on the live package it names (or on the order's first), which stops the invoice; an order without a
    // package carries the issue itself. The order is read again until every line is there; a line the panel already holds is
    // not missing. A read older than the order (orderIsFresh false) lowers the count by at most the lines it settles itself: those
    // it brought that the order did not have, and those it left out as cancelled, each cancelled line once however often it is read
    // (SettledUnreadableLines). Whether the detail carries its own change time
    // is not known, so the read that settles a line is often the older one, and both facts hold however old the read is (a line
    // is never taken off an order, a cancellation is final). A line it does not name proves nothing and stays counted.
    public async Task TrackUnreadableOrderLines(Guid tenantId, Guid connectionId, string? platformCode, RemoteOrder remote, Order order, IReadOnlyDictionary<string, OrderLine> lines,
        IReadOnlyDictionary<string, ShipmentPackage> packagesByExternalId, bool orderIsFresh, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (remote.UnreadableLines is null) return;
        var unread = Missing(remote, lines);
        var cancelled = remote.UnreadableLines.Where(line => line.Cancelled && (line.ExternalLineId is null || !lines.ContainsKey(line.ExternalLineId))).ToList();
        var brought = lines.Values.Where(line => db.Entry(line).State == EntityState.Added).ToList();
        string[] issueKeys = [UnreadableOrderLines.OrderIssueKey(connectionId, remote.ExternalOrderId),
            .. packagesByExternalId.Keys.Select(number => UnreadableOrderLines.PackageIssueKey(connectionId, number))];
        // Read only when the count can depend on it: the read names unreadable lines, or an older one brings lines.
        var known = remote.UnreadableLines.Count > 0 || !orderIsFresh && brought.Count > 0
            ? await SettledUnreadableLines.LoadAsync(db, tenantId, issueKeys, cancellationToken)
            : SettledUnreadableLines.Of([]);
        // A line already settled as cancelled is not missing in an older read, nor among the missing ones when it is read at last.
        var missing = orderIsFresh ? unread : unread.Where(line => !known.Holds(line.ExternalLineId)).ToList();
        var settled = known.NewlySettled(cancelled) + brought.Count(line => !known.Holds(line.ExternalLineId));
        var settledLeft = settled;
        var judgedHere = remote.Packages.Where(package => package.UnreadableLineCount is not null).Select(package => package.ExternalPackageId).ToHashSet(StringComparer.Ordinal);
        var packages = packagesByExternalId.Values
            .Where(package => package.Status != ShipmentPackageStatus.Cancelled && !judgedHere.Contains(package.ExternalPackageId))
            .OrderBy(package => package.ExternalPackageId, StringComparer.Ordinal)
            .ToList();
        var withoutPackage = missing.Count(line => line.PackageNumber is null || !packagesByExternalId.ContainsKey(line.PackageNumber));
        for (var index = 0; index < packages.Count; index++)
        {
            var package = packages[index];
            var count = missing.Count(line => line.PackageNumber == package.ExternalPackageId) + (index == 0 ? withoutPackage : 0);
            if (!orderIsFresh && count < package.UnreadableLineCount)
            {
                var lowered = Math.Min(package.UnreadableLineCount - count, settledLeft);
                if (lowered == 0) continue;
                settledLeft -= lowered;
                count = package.UnreadableLineCount - lowered;
            }
            if (!await ApplyUnreadableLines(tenantId, connectionId, platformCode, order.OrderNumber, package, count, cancellationToken)) continue;
            package.UpdatedAt = now;
            if (db.Entry(package).State != EntityState.Added) package.BumpVersion();
            run.UpdatedCount++;
        }
        var orderIssueKey = UnreadableOrderLines.OrderIssueKey(connectionId, remote.ExternalOrderId);
        // The issue is the only place that holds the count of an order without a package: an older read lowers it the same way.
        var kept = orderIsFresh ? 0 : await OpenOrderIssueCount(tenantId, orderIssueKey, cancellationToken) - settled;
        var onOrder = Math.Max(kept, packages.Count == 0 ? withoutPackage : 0);
        if (onOrder > 0 && (settled > 0 || packages.Count == 0 && withoutPackage > 0))
            await RecordIssue(tenantId, orderIssueKey, UnreadableOrderLines.IssueCode, UnreadableOrderLines.OrderIssueSummary(platformCode, order.OrderNumber, onOrder), cancellationToken);
        else if (onOrder <= 0)
            await ResolveIssue(tenantId, orderIssueKey, cancellationToken);
        await known.RememberAsync(db, tenantId, issueKeys, cancelled, orderIsFresh ? unread : [], cancellationToken);
        if (unread.Count > 0) run.RereadOrderIds.Add(remote.ExternalOrderId);
    }

    // The lines the order's open issue says are missing; 0 when it has none.
    private async Task<int> OpenOrderIssueCount(Guid tenantId, string key, CancellationToken cancellationToken)
    {
        var issue = db.OperationalIssues.Local.FirstOrDefault(x => x.TenantId == tenantId && x.DedupeKey == key)
            ?? await db.OperationalIssues.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.DedupeKey == key, cancellationToken);
        return issue is null || issue.Status == IssueStatus.Resolved ? 0 : UnreadableOrderLines.OrderIssueCount(issue.Summary);
    }

    // The lines the read left out as unreadable that the order does not hold, the cancelled ones aside.
    public static List<RemoteUnreadableLine> Missing(RemoteOrder remote, IReadOnlyDictionary<string, OrderLine> lines) =>
        [.. (remote.UnreadableLines ?? []).Where(line => !line.Cancelled && (line.ExternalLineId is null || !lines.ContainsKey(line.ExternalLineId)))];

    private const string MissingLinesIssueCode = "ORDER_PACKAGE_LINES_MISSING";
}
