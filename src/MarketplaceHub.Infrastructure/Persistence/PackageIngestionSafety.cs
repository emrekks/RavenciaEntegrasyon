using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed record NormalizedPackageAllocation(
    decimal ActiveAllocatedQuantity,
    decimal CancelledQuantity,
    decimal ShippedQuantity,
    decimal DeliveredQuantity,
    decimal ReturnedQuantity);

public static class PackageLineProjectionPolicy
{
    // The lines follow the allocations of the event each current package's status came from, named by the
    // package's status time. A package without a status time from the marketplace (PTT AVM) stores the time its
    // status was first seen instead (audit S4), which names no event: while the read in hand still reports the
    // status the package holds, the read's event is the one that status came from (audit 29 Oct S-1: no PTT AVM
    // line was projected, so a cancelled line kept its stock and a delivered one read as not shipped).
    public static IReadOnlyDictionary<Guid, NormalizedPackageAllocation> Recalculate(
        IReadOnlyCollection<ShipmentPackage> packages,
        IReadOnlyCollection<PackageLineAllocation> allocations,
        IReadOnlyCollection<RemotePackage>? read = null)
    {
        var readWithoutStatusTime = (read ?? [])
            .Where(remote => remote.StatusTimeUnknown && !string.IsNullOrWhiteSpace(remote.ExternalPackageId))
            .GroupBy(remote => remote.ExternalPackageId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(remote => remote.OccurredAt).First(), StringComparer.Ordinal);

        var packageByExternalId = packages
            .Where(package => !string.IsNullOrWhiteSpace(package.ExternalPackageId))
            .GroupBy(package => package.ExternalPackageId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(package => package.StatusOccurredAt).ThenByDescending(package => package.Version).First(), StringComparer.Ordinal);

        // A replacement/split response points back to the package it replaces.
        // When that parent is present locally, its last allocation must not be
        // added to the new child allocations. Distinct children remain separate
        // and are summed, which preserves split-package quantities.
        var replacedExternalIds = packageByExternalId.Values
            .Where(package => !string.IsNullOrWhiteSpace(package.OriginExternalPackageId)
                && packageByExternalId.ContainsKey(package.OriginExternalPackageId!))
            .Select(package => package.OriginExternalPackageId!)
            .ToHashSet(StringComparer.Ordinal);

        // A split (UnPacked) parent never carries quantities of its own: its
        // lines live on in the child packages. Until the children are read the
        // line projection keeps its previous values instead of counting the
        // parent's allocation as cancelled.
        // Trendyol's "0" placeholder is the order before its real package existed: once that package is stored its
        // lines are the real package's, not both.
        var hasRealPackage = packageByExternalId.Keys.Any(id => !ShipmentPackageSupersession.IsPlaceholder(id));
        var currentPackages = packageByExternalId.Values
            .Where(package => !replacedExternalIds.Contains(package.ExternalPackageId)
                && !ShipmentPackageSupersession.IsSplitParentRawStatus(package.RawStatus)
                && !ShipmentPackageSupersession.IsLocallyUnpacked(package.RawStatus)
                && !ShipmentPackageSupersession.IsFulfilledRemainder(package.RawStatus)
                && !(hasRealPackage && ShipmentPackageSupersession.IsPlaceholder(package.ExternalPackageId)));
        var result = new Dictionary<Guid, NormalizedPackageAllocation>();

        foreach (var package in currentPackages)
        {
            var currentEventId = readWithoutStatusTime.TryGetValue(package.ExternalPackageId, out var remote)
                && string.Equals(remote.RawStatus, package.RawStatus, StringComparison.Ordinal)
                    ? EventId(remote.ExternalPackageId, remote.OccurredAt)
                    : EventId(package.ExternalPackageId, package.StatusOccurredAt);
            foreach (var allocation in allocations.Where(allocation =>
                         allocation.PackageId == package.Id
                         && allocation.SourceEventId == currentEventId))
            {
                var current = result.GetValueOrDefault(allocation.OrderLineId) ?? new NormalizedPackageAllocation(0, 0, 0, 0, 0);
                result[allocation.OrderLineId] = new(
                    current.ActiveAllocatedQuantity + allocation.AllocatedQuantity,
                    current.CancelledQuantity + allocation.CancelledQuantity,
                    current.ShippedQuantity + allocation.ShippedQuantity,
                    current.DeliveredQuantity + allocation.DeliveredQuantity,
                    current.ReturnedQuantity + allocation.ReturnedQuantity);
            }
        }

        return result;
    }

    private static string EventId(string externalPackageId, DateTimeOffset occurredAt) =>
        $"{externalPackageId}:{occurredAt.ToUnixTimeMilliseconds()}";
}

public static class OrderAmountProjectionPolicy
{
    // Package-shaped platforms (Trendyol, n11, Pazarama) read one sibling
    // package per stream page, so the page sum is not the order total. The
    // total is the sum of the order's stored live packages; cancelled packages
    // do not count while any package is still live, and a fully cancelled
    // order keeps the value it was placed with. Null when a stored package
    // predates package amounts and was not in this read: the sum would then
    // undercount and the caller keeps the previous totals.
    public static (decimal Gross, decimal Discount, decimal Net)? FromPackages(
        IReadOnlyCollection<ShipmentPackage> packages,
        IReadOnlySet<string> packagesInRead)
    {
        var current = ShipmentPackageSupersession.Current(packages)
            .Where(package => !ShipmentPackageSupersession.IsSplitParentRawStatus(package.RawStatus))
            .ToList();
        if (current.Count == 0) return null;
        // Trendyol's payment-pending package "0" is the same order before its real package exists; once the real
        // package is stored it would count the order twice (live 29 Oct 2026: 11700000007 showed 1.798 for 899).
        if (current.Any(package => !IsPaymentPlaceholder(package.ExternalPackageId)))
            current = current.Where(package => !IsPaymentPlaceholder(package.ExternalPackageId)).ToList();
        if (current.Any(package => package.GrossAmount == 0 && package.NetAmount == 0 && !packagesInRead.Contains(package.ExternalPackageId)))
            return null;
        var billable = current.Where(package => package.Status != ShipmentPackageStatus.Cancelled).ToList();
        if (billable.Count == 0) billable = current;
        return (billable.Sum(package => package.GrossAmount), billable.Sum(package => package.DiscountAmount), billable.Sum(package => package.NetAmount));
    }

    private static bool IsPaymentPlaceholder(string? externalPackageId) =>
        string.Equals(externalPackageId?.Trim(), "0", StringComparison.Ordinal);
}

// The amounts a stored package keeps. Only a detailed package read that named amounts says what they are; a status
// observation (webhook, status list) or a read without amounts says nothing about them, so the stored ones stay.
// The amounts are not a status: a fresh detailed read refreshes them even when its status event was already
// recorded, so a package first built from a return claim (gross only, discount unknown) takes the order read's
// discount and net when the order is hydrated (live 30 Oct 2026: 141 Trendyol orders kept "İndirim 0").
public static class PackageAmountPolicy
{
    public static bool Carries(RemotePackage remote) =>
        !remote.IsStatusObservation && (remote.GrossAmount != 0 || remote.NetAmount != 0);

    public static bool Apply(ShipmentPackage package, RemotePackage remote)
    {
        if (!Carries(remote)) return false;
        if (package.GrossAmount == remote.GrossAmount && package.DiscountAmount == remote.DiscountAmount && package.NetAmount == remote.NetAmount)
            return false;
        package.GrossAmount = remote.GrossAmount;
        package.DiscountAmount = remote.DiscountAmount;
        package.NetAmount = remote.NetAmount;
        return true;
    }
}

public static class PackageIngestionSafety
{
    public static bool TryGetOrderedQuantities(
        IReadOnlyList<RemoteOrderLine> remoteLines,
        out IReadOnlyDictionary<string, decimal> orderedQuantities)
    {
        var values = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var line in remoteLines)
        {
            if (string.IsNullOrWhiteSpace(line.ExternalLineId) || line.Quantity < 0 || !values.TryAdd(line.ExternalLineId, line.Quantity))
            {
                orderedQuantities = values;
                return false;
            }
        }
        orderedQuantities = values;
        return true;
    }

    public static bool ShouldAccept(
        ShipmentPackageStatus current,
        DateTimeOffset currentOccurredAt,
        ShipmentPackageStatus incoming,
        DateTimeOffset incomingOccurredAt,
        string? incomingRawStatus = null) =>
        incomingOccurredAt >= currentOccurredAt
        && (ShipmentPackageStateMachine.CanTransition(current, incoming)
            // A split parent is superseded from any open state (Processing,
            // ReadyToShip, Shipped...), not only from those that may cancel.
            || incoming == ShipmentPackageStatus.Cancelled
                && ShipmentPackageSupersession.IsSplitParentRawStatus(incomingRawStatus)
                && ShipmentPackageSupersession.CanSupersede(current));

    // An undelivered or returning parcel ends returned. The marketplace's own package read reporting Returned closes it
    // even when the read's modification time is older than the stored status time: a Trendyol package first built from
    // an undelivered-shipment return claim holds the claim's modification time, which is not the package's clock (live
    // 1 Nov 2026: seven packages stayed "Teslim Edilemedi" because their package read was 4-7 seconds older than the
    // claim). Nothing follows Returned, so the older read cannot undo a later state.
    public static bool ClosesReturnRegardlessOfTime(ShipmentPackageStatus current, ShipmentPackageStatus incoming, bool isStatusObservation) =>
        !isStatusObservation
        && incoming == ShipmentPackageStatus.Returned
        && current is ShipmentPackageStatus.Undelivered or ShipmentPackageStatus.ReturnInTransit;

    // An older read of the package is not applied, but the cargo details it carries fill those the package does not
    // have yet: they are facts about the parcel, not a status. A value already held (it may come from a newer read) is
    // never replaced, and nothing is blanked.
    public static bool FillMissingCargoMetadata(ShipmentPackage package, RemotePackage remote)
    {
        var changed = false;
        if (string.IsNullOrWhiteSpace(package.CargoProviderExternalId) && !string.IsNullOrWhiteSpace(remote.CargoProviderExternalId))
        {
            package.CargoProviderExternalId = remote.CargoProviderExternalId.Trim();
            changed = true;
        }
        if (string.IsNullOrWhiteSpace(package.CargoTrackingNumber) && !string.IsNullOrWhiteSpace(remote.CargoTrackingNumber))
        {
            package.CargoTrackingNumber = remote.CargoTrackingNumber.Trim();
            changed = true;
        }
        if (string.IsNullOrWhiteSpace(package.CargoBarcode) && !string.IsNullOrWhiteSpace(remote.CargoBarcode))
        {
            package.CargoBarcode = remote.CargoBarcode.Trim();
            changed = true;
        }
        if (string.IsNullOrWhiteSpace(package.OriginExternalPackageId) && !string.IsNullOrWhiteSpace(remote.OriginExternalPackageId))
        {
            package.OriginExternalPackageId = remote.OriginExternalPackageId.Trim();
            changed = true;
        }
        return changed;
    }

    // A refused transition to an end state means the panel and the
    // marketplace disagree about the outcome; an operator has to look.
    public static bool IsTerminalConflict(ShipmentPackageStatus incoming, string? incomingRawStatus) =>
        incoming is ShipmentPackageStatus.Delivered or ShipmentPackageStatus.Cancelled or ShipmentPackageStatus.Returned
        && !ShipmentPackageSupersession.IsSplitParentRawStatus(incomingRawStatus);

    // A package already at its own end (cancelled or returned) keeps it: an
    // older or contradicting end state from the marketplace is recorded as a
    // refused event, never turned into a manual review of a closed package.
    public static bool IsTerminalConflict(ShipmentPackageStatus current, ShipmentPackageStatus incoming, string? incomingRawStatus) =>
        current is not (ShipmentPackageStatus.Cancelled or ShipmentPackageStatus.Returned)
        && IsTerminalConflict(incoming, incomingRawStatus);

    public static string RejectedEventId(string eventId) => $"REJECTED:{eventId}";

    // The history row a refused event leaves (CanonicalStatus) and the issue it raises: package-transition:{package}:{raw}.
    // A later marketplace status the panel accepted, at least as new as the refused one, proves the warning is no longer
    // true; the daily pass resolves it then (OrphanedOperationalIssues, rule "later-status-accepted"). Until that happens the
    // panel may disagree with the marketplace, so the text says what the owner should check.
    public const string TransitionRejectedCanonicalStatus = "TRANSITION_REJECTED";
    public const string TransitionRejectedCode = "PACKAGE_TRANSITION_REJECTED";
    public const string TerminalConflictCode = "PACKAGE_TERMINAL_STATUS_CONFLICT";
    public const string TransitionIssueKeyPrefix = "package-transition:";

    public static string TransitionIssueKey(Guid packageId, string rawStatus) => $"{TransitionIssueKeyPrefix}{packageId}:{rawStatus}";

    public static string TransitionRejectedSummary(string externalPackageId, string currentRawStatus, string refusedRawStatus) =>
        $"Pazaryeri {externalPackageId} numaralı paket için \"{refusedRawStatus}\" durumunu bildirdi; paneldeki \"{currentRawStatus}\" durumundan bu geçişe izin verilmediği için paket durumu değiştirilmedi. "
        + "Pazaryeri panelinde paketin güncel durumunu kontrol edin; pazaryerinden daha yeni ve geçerli bir durum gelirse bu uyarı kendiliğinden kapanır.";

    // The history marker the panel's instant picking writes (MarketplaceSalesService).
    public const string InstantPickingRawStatus = "PICKING_REQUESTED";

    // How long after an instant picking a remote "Created" is taken as a read made before
    // the marketplace applied it.
    public static readonly TimeSpan InstantPickingGrace = TimeSpan.FromMinutes(30);

    public static bool IsCreatedEchoAfterInstantPicking(ShipmentPackageStatus current, ShipmentPackageStatus incoming, DateTimeOffset? instantPickingAt, DateTimeOffset now) =>
        current == ShipmentPackageStatus.Processing
        && incoming == ShipmentPackageStatus.New
        && instantPickingAt is { } pickedAt
        && now - pickedAt <= InstantPickingGrace;

    // Kept as raw status while a terminal conflict waits for review. It maps to
    // ManualReview, so the ManualReview repair does not flip it back on the
    // next read; a newer marketplace event still settles it.
    public static string ConflictRawStatus(string remoteRawStatus) => $"CONFLICT:{remoteRawStatus}";

    public static string EventId(string externalPackageId, DateTimeOffset occurredAt) =>
        $"{externalPackageId}:{occurredAt.ToUnixTimeMilliseconds()}";

    // The time a package status is ordered by and stored with (StatusOccurredAt, which the invoice page and e-Arşiv read
    // as the delivery time). A marketplace without a status time (PTT AVM) sends a made-up OccurredAt that only names
    // the event (EventId) so a replay is known; its status gets the time it was seen, never earlier than the one held.
    public static DateTimeOffset StatusTime(RemotePackage remote, DateTimeOffset? currentStatusAt, DateTimeOffset now) =>
        !remote.StatusTimeUnknown ? remote.OccurredAt
        : currentStatusAt is { } held && held > now ? held
        : now;

    public static bool TryNormalize(
        decimal orderedQuantity,
        RemotePackageAllocation remote,
        ShipmentPackageStatus packageStatus,
        out NormalizedPackageAllocation normalized)
    {
        var active = packageStatus == ShipmentPackageStatus.Cancelled ? 0 : remote.AllocatedQuantity;
        // A cancelled split package contributes only its own allocation. Using
        // the order-line total here would mark sibling packages cancelled too.
        var cancelled = packageStatus == ShipmentPackageStatus.Cancelled
            ? Math.Max(remote.AllocatedQuantity, remote.CancelledQuantity)
            : remote.CancelledQuantity;
        // An undelivered parcel was still handed to the carrier.
        var shipped = packageStatus is ShipmentPackageStatus.Shipped or ShipmentPackageStatus.Delivered or ShipmentPackageStatus.Undelivered or ShipmentPackageStatus.ReturnInTransit or ShipmentPackageStatus.Returned
            ? active
            : remote.ShippedQuantity;
        // An undelivered parcel delivered nothing, except a line the read says came back: it was delivered first. A Pazarama
        // order with one item undelivered (14) and another returned (8/10) reads as an undelivered package (the least
        // advanced item); its returned item kept at 0 delivered broke the check below and the whole event was refused.
        var delivered = packageStatus is ShipmentPackageStatus.Delivered or ShipmentPackageStatus.ReturnInTransit or ShipmentPackageStatus.Returned
            ? active
            : packageStatus == ShipmentPackageStatus.Undelivered ? Math.Min(active, Math.Max(0, remote.ReturnedQuantity)) : remote.DeliveredQuantity;
        var returned = packageStatus == ShipmentPackageStatus.Returned ? active : remote.ReturnedQuantity;

        normalized = new(active, cancelled, shipped, delivered, returned);
        return orderedQuantity >= 0
            && active >= 0
            && cancelled >= 0
            && shipped >= 0
            && delivered >= 0
            && returned >= 0
            && active + cancelled <= orderedQuantity
            && shipped <= active
            && delivered <= shipped
            && returned <= delivered;
    }

    public static bool TryNormalizeAll(
        IReadOnlyDictionary<string, decimal> orderedQuantities,
        IReadOnlyList<RemotePackageAllocation> remoteAllocations,
        ShipmentPackageStatus packageStatus,
        out IReadOnlyDictionary<string, NormalizedPackageAllocation> normalized)
    {
        var values = new Dictionary<string, NormalizedPackageAllocation>(StringComparer.Ordinal);
        if (orderedQuantities.Count > 0 && remoteAllocations.Count == 0)
        {
            normalized = values;
            return false;
        }
        foreach (var remote in remoteAllocations)
        {
            if (!orderedQuantities.TryGetValue(remote.ExternalLineId, out var ordered) ||
                values.ContainsKey(remote.ExternalLineId) ||
                !TryNormalize(ordered, remote, packageStatus, out var safe))
            {
                normalized = values;
                return false;
            }
            values.Add(remote.ExternalLineId, safe);
        }
        normalized = values;
        return true;
    }

    public static bool TryNormalizeOrder(
        IReadOnlyDictionary<string, decimal> orderedQuantities,
        IReadOnlyList<RemotePackage> remotePackages,
        out IReadOnlyDictionary<string, NormalizedPackageAllocation> normalized)
    {
        var latestPackages = remotePackages
            .Where(package => !string.IsNullOrWhiteSpace(package.ExternalPackageId))
            .GroupBy(package => package.ExternalPackageId, StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(package => package.OccurredAt).First())
            .ToList();
        var replacedExternalIds = latestPackages
            .Where(package => !string.IsNullOrWhiteSpace(package.OriginExternalPackageId)
                && latestPackages.Any(candidate => string.Equals(candidate.ExternalPackageId, package.OriginExternalPackageId, StringComparison.Ordinal)))
            .Select(package => package.OriginExternalPackageId!)
            .ToHashSet(StringComparer.Ordinal);

        var totals = new Dictionary<string, NormalizedPackageAllocation>(StringComparer.Ordinal);
        if (orderedQuantities.Count > 0 && latestPackages.Count == 0)
        {
            normalized = totals;
            return false;
        }

        foreach (var package in latestPackages.Where(package => !replacedExternalIds.Contains(package.ExternalPackageId)))
        {
            if (!TryNormalizeAll(
                    orderedQuantities,
                    package.Allocations,
                    ShipmentPackageStatusPolicy.FromRemote(package.RawStatus),
                    out var packageAllocations))
            {
                normalized = totals;
                return false;
            }

            foreach (var (lineId, allocation) in packageAllocations)
            {
                var current = totals.GetValueOrDefault(lineId) ?? new NormalizedPackageAllocation(0, 0, 0, 0, 0);
                totals[lineId] = new(
                    current.ActiveAllocatedQuantity + allocation.ActiveAllocatedQuantity,
                    current.CancelledQuantity + allocation.CancelledQuantity,
                    current.ShippedQuantity + allocation.ShippedQuantity,
                    current.DeliveredQuantity + allocation.DeliveredQuantity,
                    current.ReturnedQuantity + allocation.ReturnedQuantity);
            }
        }

        foreach (var (lineId, orderedQuantity) in orderedQuantities)
        {
            if (!totals.TryGetValue(lineId, out var total)
                || !OrderQuantityInvariant.IsValid(
                    orderedQuantity,
                    total.ActiveAllocatedQuantity,
                    total.CancelledQuantity,
                    total.ShippedQuantity,
                    total.DeliveredQuantity,
                    total.ReturnedQuantity))
            {
                normalized = totals;
                return false;
            }
        }

        normalized = totals;
        return true;
    }
}
