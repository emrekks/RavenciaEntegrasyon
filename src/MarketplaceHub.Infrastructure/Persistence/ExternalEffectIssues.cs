using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The problem records an unclear or unread marketplace action leaves in Sorunlar, and how they close by themselves. A record
// names what the action was about (Subject "{action}:{target id}:{expected value}"; the read-back records carry it in their
// key), and the effect sweep closes it once the panel's own data shows its reason gone: the package was picked or shipped,
// the carrier or the new package is there, the return is decided, or the orders were read again. A record that names nothing
// (a split, records of before) is left to the owner and the 30-day rule.
internal static class ExternalEffectIssues
{
    public const string ShipmentReadbackCode = "SHIPMENT_ACTION_READBACK_PENDING";
    public const string ReturnReadbackCode = "RETURN_ACTION_READBACK_PENDING";
    private const string ShipmentReadbackPrefix = "shipment-readback:";
    private const string ReturnReadbackPrefix = "return-readback:";
    private const int SubjectLimit = 256;
    private const int MaximumPerPass = 500;
    private static readonly string[] Codes = [ReturnPendingStockPolicy.NotAppliedCode, ReturnPendingStockPolicy.UnresolvedCode, ShipmentReadbackCode, ReturnReadbackCode];

    // The carrier can no longer be changed: whether the change went through asks nothing any more.
    private static readonly ShipmentPackageStatus[] PastCarrierChange = [ShipmentPackageStatus.Shipped, ShipmentPackageStatus.Delivered, ShipmentPackageStatus.Undelivered,
        ShipmentPackageStatus.Cancelled, ShipmentPackageStatus.ReturnInTransit, ShipmentPackageStatus.Returned];

    private static readonly ReturnClaimStatus[] Decided = [ReturnClaimStatus.Approved, ReturnClaimStatus.Completed, ReturnClaimStatus.Rejected,
        ReturnClaimStatus.Disputed, ReturnClaimStatus.Cancelled];

    public static string Key(ExternalEffectRecord effect) => Key(effect.Id);

    public static string Key(Guid effectId) => $"external-effect:{effectId}";

    // Null for a record without its context, or when the expected value does not fit.
    public static string? Subject(ExternalEffectRecord effect)
    {
        if (effect.Action is not { Length: > 0 } action || effect.TargetId is not { } target) return null;
        var subject = $"{action}:{target:N}:{effect.ExpectedValue}";
        return subject.Length > SubjectLimit ? null : subject;
    }

    // Opens the record of an effect the check closed (IssueRecorder), naming what it was about.
    public static async Task RecordAsync(AppDbContext db, IssueRecorder issues, ExternalEffectRecord effect, string code, string summary, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var key = Key(effect);
        await issues.RecordAsync(effect.TenantId, key, code, summary, now, cancellationToken);
        db.OperationalIssues.Local.First(x => x.TenantId == effect.TenantId && x.DedupeKey == key).Subject ??= Subject(effect);
    }

    // Closes the open records whose reason is gone, in a save of their own; returns how many.
    public static async Task<int> CloseSettledAsync(AppDbContext db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var open = await db.OperationalIssues.AcrossTenants("OperationalIssue@ExternalEffectIssues.CloseSettledAsync").AsNoTracking()
            .Where(x => x.TenantId != null && x.Status != IssueStatus.Resolved && Codes.Contains(x.Code))
            .OrderBy(x => x.LastSeenAt)
            .Take(MaximumPerPass)
            .Select(x => new OpenIssue(x.Id, x.TenantId!.Value, x.Code, x.DedupeKey, x.Subject, x.LastSeenAt))
            .ToListAsync(cancellationToken);
        var closed = 0;
        foreach (var issue in open)
        {
            using var part = db.ServeTenant(issue.TenantId);
            if (!await SettledAsync(db, issue, cancellationToken)) continue;
            // Only while it is still the record judged: one seen again meanwhile stays open.
            closed += await db.OperationalIssues
                .Where(x => x.TenantId == issue.TenantId && x.Id == issue.Id && x.Status != IssueStatus.Resolved && x.LastSeenAt == issue.LastSeenAt)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, IssueStatus.Resolved).SetProperty(x => x.ResolvedAt, now.ToUniversalTime())
                    .SetProperty(x => x.ResolutionKind, OperationalIssueKinds.ResolvedAuto), cancellationToken);
        }
        return closed;
    }

    private sealed record OpenIssue(Guid Id, Guid TenantId, string Code, string Key, string? Subject, DateTimeOffset LastSeenAt);

    private static Task<bool> SettledAsync(AppDbContext db, OpenIssue issue, CancellationToken cancellationToken) => issue.Code switch
    {
        ShipmentReadbackCode => ShipmentReadAsync(db, issue, cancellationToken),
        ReturnReadbackCode => ReturnReadAsync(db, issue, cancellationToken),
        _ => EffectSettledAsync(db, issue, cancellationToken)
    };

    private static async Task<bool> EffectSettledAsync(AppDbContext db, OpenIssue issue, CancellationToken cancellationToken)
    {
        if (issue.Subject?.Split(':', 3) is not [var action, var targetText, var expected] || !Guid.TryParseExact(targetText, "N", out var target)) return false;
        if (action.StartsWith("RETURN_", StringComparison.Ordinal))
            return await db.ReturnClaims.AsNoTracking().AnyAsync(x => x.TenantId == issue.TenantId && x.Id == target && Decided.Contains(x.Status), cancellationToken);
        if (action == "CREATE_PACKAGE")
            return int.TryParse(expected, out var before)
                && await db.ShipmentPackages.AsNoTracking().CountAsync(x => x.TenantId == issue.TenantId && x.OrderId == target && x.Status != ShipmentPackageStatus.Cancelled, cancellationToken) > before;
        var package = await db.ShipmentPackages.AsNoTracking().Where(x => x.TenantId == issue.TenantId && x.Id == target)
            .Select(x => new { x.Status, x.CargoProviderExternalId }).SingleOrDefaultAsync(cancellationToken);
        if (package is null) return false;
        return action switch
        {
            "PICKING" => ExternalEffectJudgement.LeftNew(package.Status),
            "CHANGE_CARGO_PROVIDER" => PastCarrierChange.Contains(package.Status) || string.Equals(package.CargoProviderExternalId, expected, StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    // An accepted package action whose read-back failed: a picking closes once the package shows it; any other action once an
    // order read of the connection that started after it has finished.
    private static async Task<bool> ShipmentReadAsync(AppDbContext db, OpenIssue issue, CancellationToken cancellationToken)
    {
        if (ReadbackParts(issue.Key, ShipmentReadbackPrefix) is not var (connectionId, packageNumber, action)) return false;
        if (string.Equals(action, "PICKING", StringComparison.OrdinalIgnoreCase))
        {
            var statuses = await db.ShipmentPackages.AsNoTracking()
                .Where(x => x.TenantId == issue.TenantId && x.ConnectionId == connectionId && x.ExternalPackageId == packageNumber)
                .Select(x => x.Status).ToListAsync(cancellationToken);
            return statuses.Count > 0 && statuses.All(ExternalEffectJudgement.LeftNew);
        }
        var cursor = await db.SyncCursors.AsNoTracking()
            .Where(x => x.TenantId == issue.TenantId && x.ConnectionId == connectionId && x.ResourceType == OrderFreshnessGatePolicy.OrderReadCursor)
            .Select(x => new { x.LastAttemptAt, x.LastSuccessAt }).SingleOrDefaultAsync(cancellationToken);
        return cursor is not null && OrderFreshnessGatePolicy.OrdersReadAfter(issue.LastSeenAt, cursor.LastAttemptAt, cursor.LastSuccessAt);
    }

    private static async Task<bool> ReturnReadAsync(AppDbContext db, OpenIssue issue, CancellationToken cancellationToken) =>
        ReadbackParts(issue.Key, ReturnReadbackPrefix) is var (connectionId, claimNumber, _)
        && await db.ReturnClaims.AsNoTracking().AnyAsync(x => x.TenantId == issue.TenantId && x.ConnectionId == connectionId && x.ExternalClaimId == claimNumber && Decided.Contains(x.Status), cancellationToken);

    // "{prefix}{connection}:{number}:{action}"; the number may hold a colon itself (Shopify).
    internal static (Guid ConnectionId, string Number, string Action)? ReadbackParts(string key, string prefix)
    {
        if (!key.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var rest = key[prefix.Length..];
        var (first, last) = (rest.IndexOf(':'), rest.LastIndexOf(':'));
        return last > first && first > 0 && Guid.TryParse(rest[..first], out var connectionId) ? (connectionId, rest[(first + 1)..last], rest[(last + 1)..]) : null;
    }
}
