namespace MarketplaceHub.Domain;

public enum ShipmentPackageStatus
{
    New,
    Processing,
    OnHold,
    ReadyToShip,
    Shipped,
    Delivered,
    PartiallyCancelled,
    Cancelled,
    Undelivered,
    ReturnInTransit,
    Returned,
    ManualReview,
    PaymentPending
}

public enum MarketplaceInvoiceStatus
{
    Unknown,
    NotInvoiced,
    Received,
    Invoiced,
    Rejected
}

public static class MarketplaceInvoiceStatePolicy
{
    // n11 and PTT AVM cannot show an invoice uploaded in their seller panel: their read answers only for invoices sent
    // through the API. "No API invoice" is reported as UNVERIFIED, which maps to Unknown and so never lands as NotInvoiced.
    public const string Unverified = "UNVERIFIED";

    public static bool IsUnverified(string? rawStatus) =>
        string.Equals(rawStatus?.Trim(), Unverified, StringComparison.OrdinalIgnoreCase);

    // Clears an unverified read for a write only while nothing local says the order already holds an invoice.
    public static bool UnverifiedReadShowsInvoice(MarketplaceInvoiceStatus current, string? manualInvoiceStatus) =>
        current is MarketplaceInvoiceStatus.Invoiced or MarketplaceInvoiceStatus.Received
        || IsManuallyUploaded(manualInvoiceStatus);

    // The seller marked the package "Faturası yüklendi" (an invoice uploaded in the marketplace's own panel): no fiscal
    // invoice is issued and no link is sent for it, whatever the marketplace read says.
    public static bool IsManuallyUploaded(string? manualInvoiceStatus) =>
        string.Equals(manualInvoiceStatus?.Trim(), "UPLOADED", StringComparison.OrdinalIgnoreCase);

    public static MarketplaceInvoiceStatus FromRemote(string? rawStatus, string? packageRawStatus = null, string? invoiceNumber = null, string? invoiceUrl = null)
    {
        var normalized = rawStatus?.Trim().ToUpperInvariant().Replace('-', '_').Replace(' ', '_');
        if (normalized is "INVOICED" or "INVOICE" or "COMPLETED") return MarketplaceInvoiceStatus.Invoiced;
        if (normalized is "RECEIVED" or "PROCESSING" or "PENDING") return MarketplaceInvoiceStatus.Received;
        if (normalized is "REJECTED" or "FAILED") return MarketplaceInvoiceStatus.Rejected;
        if (normalized is "NOTINVOICED" or "NOT_INVOICED" or "UNINVOICED" or "WAITING" or "WAITING_FOR_INVOICE"
            or "DELETED" or "REMOVED" or "INVOICE_DELETED" or "INVOICE_REMOVED" or "NO_INVOICE" or "NO_INVOICE_UPLOADED"
            or "NOT_UPLOADED" or "INVOICE_NOT_UPLOADED")
            return MarketplaceInvoiceStatus.NotInvoiced;
        // Older Trendyol payloads sometimes exposed only the package status.
        // Preserve this as positive evidence, while never treating a generic
        // delivered/shipped status, an invoice number, or a URL as proof that
        // an invoice exists. Trendyol's invoiceStatus is the only authoritative
        // positive signal; links and numbers can be present in partial payloads.
        return packageRawStatus?.Trim().ToUpperInvariant() == "INVOICED"
            ? MarketplaceInvoiceStatus.Invoiced
            : MarketplaceInvoiceStatus.Unknown;
    }

    public static bool ShouldApply(
        MarketplaceInvoiceStatus current,
        DateTimeOffset? currentSourceUpdatedAt,
        DateTimeOffset? currentObservedAt,
        MarketplaceInvoiceStatus incoming,
        DateTimeOffset? incomingSourceUpdatedAt,
        DateTimeOffset incomingObservedAt)
    {
        if (incoming == MarketplaceInvoiceStatus.Unknown) return false;
        if (currentSourceUpdatedAt is { } currentSource && incomingSourceUpdatedAt is { } incomingSource && incomingSource < currentSource)
            return false;
        if (current == incoming)
            return incomingSourceUpdatedAt > currentSourceUpdatedAt || incomingObservedAt > currentObservedAt;
        if (incomingSourceUpdatedAt is not null && currentSourceUpdatedAt is null) return true;
        return currentObservedAt is null || incomingObservedAt >= currentObservedAt;
    }

    public static bool ShouldApplyReferenceUpdate(
        DateTimeOffset? currentSourceUpdatedAt,
        DateTimeOffset? currentObservedAt,
        DateTimeOffset? incomingSourceUpdatedAt,
        DateTimeOffset incomingObservedAt)
    {
        if (currentSourceUpdatedAt is { } currentSource
            && incomingSourceUpdatedAt is { } incomingSource)
        {
            if (incomingSource < currentSource) return false;
            if (incomingSource > currentSource) return true;
        }
        if (incomingSourceUpdatedAt is not null && currentSourceUpdatedAt is null) return true;
        return currentObservedAt is null || incomingObservedAt >= currentObservedAt;
    }

    public static string? PreferNonEmptyReference(string? current, string? incoming) =>
        string.IsNullOrWhiteSpace(incoming) ? current : incoming.Trim();

    public static (string? InvoiceNumber, string? InvoiceUrl) MergeReferences(
        string? currentInvoiceNumber,
        string? currentInvoiceUrl,
        string? incomingInvoiceNumber,
        string? incomingInvoiceUrl,
        bool referencesAreAuthoritative)
    {
        // Some marketplace reads only report a status and omit reference
        // fields. Keep known values in that case; when both reference fields
        // are present in the provider snapshot, null means the reference was
        // removed and the persisted history keeps the previous value.
        if (!referencesAreAuthoritative)
            return (PreferNonEmptyReference(currentInvoiceNumber, incomingInvoiceNumber),
                PreferNonEmptyReference(currentInvoiceUrl, incomingInvoiceUrl));

        return (NormalizeReference(incomingInvoiceNumber), NormalizeReference(incomingInvoiceUrl));
    }

    private static string? NormalizeReference(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public static class ShipmentPackageStateMachine
{
    private static readonly IReadOnlyDictionary<ShipmentPackageStatus, ShipmentPackageStatus[]> Allowed =
        new Dictionary<ShipmentPackageStatus, ShipmentPackageStatus[]>
        {
            [ShipmentPackageStatus.New] = [ShipmentPackageStatus.Processing, ShipmentPackageStatus.OnHold, ShipmentPackageStatus.PartiallyCancelled, ShipmentPackageStatus.Cancelled],
            [ShipmentPackageStatus.Processing] = [ShipmentPackageStatus.ReadyToShip, ShipmentPackageStatus.OnHold, ShipmentPackageStatus.PartiallyCancelled, ShipmentPackageStatus.Cancelled],
            [ShipmentPackageStatus.OnHold] = [ShipmentPackageStatus.New, ShipmentPackageStatus.Processing, ShipmentPackageStatus.ReadyToShip, ShipmentPackageStatus.PaymentPending, ShipmentPackageStatus.Cancelled],
            [ShipmentPackageStatus.PaymentPending] = [ShipmentPackageStatus.New, ShipmentPackageStatus.Processing, ShipmentPackageStatus.ReadyToShip, ShipmentPackageStatus.Shipped, ShipmentPackageStatus.Cancelled, ShipmentPackageStatus.ManualReview],
            [ShipmentPackageStatus.ReadyToShip] = [ShipmentPackageStatus.Shipped, ShipmentPackageStatus.OnHold, ShipmentPackageStatus.PartiallyCancelled, ShipmentPackageStatus.Cancelled],
            [ShipmentPackageStatus.Shipped] = [ShipmentPackageStatus.Delivered, ShipmentPackageStatus.Undelivered, ShipmentPackageStatus.ReturnInTransit],
            [ShipmentPackageStatus.Undelivered] = [ShipmentPackageStatus.Delivered, ShipmentPackageStatus.ReturnInTransit, ShipmentPackageStatus.ManualReview],
            [ShipmentPackageStatus.Delivered] = [ShipmentPackageStatus.ReturnInTransit],
            [ShipmentPackageStatus.ReturnInTransit] = [ShipmentPackageStatus.Returned, ShipmentPackageStatus.ManualReview],
            [ShipmentPackageStatus.PartiallyCancelled] = [ShipmentPackageStatus.Processing, ShipmentPackageStatus.ReadyToShip, ShipmentPackageStatus.Shipped, ShipmentPackageStatus.Cancelled]
        };

    public static bool CanTransition(ShipmentPackageStatus current, ShipmentPackageStatus next)
    {
        if (current == next) return true;
        if (Allowed.TryGetValue(current, out var allowed) && allowed.Contains(next)) return true;

        // Marketplace snapshots are authoritative and can skip intermediate
        // workflow states (for example NEW -> SHIPPED). Accept a monotonic
        // forward projection while keeping local terminal states immutable.
        if (current is ShipmentPackageStatus.Cancelled or ShipmentPackageStatus.Returned) return false;
        if (current == ShipmentPackageStatus.ManualReview) return next != ShipmentPackageStatus.ManualReview;
        if (next is ShipmentPackageStatus.New or ShipmentPackageStatus.ManualReview or ShipmentPackageStatus.Cancelled) return false;

        return ProgressRank(next) > ProgressRank(current);
    }

    private static int ProgressRank(ShipmentPackageStatus status) => status switch
    {
        ShipmentPackageStatus.New => 10,
        ShipmentPackageStatus.PartiallyCancelled => 20,
        ShipmentPackageStatus.Processing => 30,
        ShipmentPackageStatus.OnHold => 40,
        ShipmentPackageStatus.ReadyToShip => 50,
        ShipmentPackageStatus.Shipped => 60,
        ShipmentPackageStatus.Undelivered => 70,
        ShipmentPackageStatus.Delivered => 80,
        ShipmentPackageStatus.ReturnInTransit => 90,
        ShipmentPackageStatus.Returned => 100,
        ShipmentPackageStatus.PaymentPending => 5,
        ShipmentPackageStatus.Cancelled => 0,
        _ => 110
    };
}

public static class OpenOrderLifecyclePolicy
{
    public const int TrendyolCargoInfoLookbackDays = 90;

    public static int LifecycleBatchSize(string? platformCode, int defaultBatchSize, int trendyolBatchSize) =>
        Math.Clamp(string.Equals(platformCode?.Trim(), "TRENDYOL", StringComparison.OrdinalIgnoreCase)
            ? trendyolBatchSize
            : defaultBatchSize, 1, 100);

    public static DateTimeOffset HepsiburadaPackageStatusHistoryCutoff(DateTimeOffset now) => now.AddMonths(-1);

    public static DateTimeOffset HepsiburadaUnpackagedOrderVerificationCutoff(DateTimeOffset now) => HepsiburadaPackageStatusHistoryCutoff(now);

    public static DateTimeOffset TrendyolCargoInfoLookbackCutoff(DateTimeOffset now) => now.AddDays(-TrendyolCargoInfoLookbackDays);

    public static bool ShouldRunTrendyolCargoInfoReconciliation(DateTimeOffset? lastAttemptAt, DateTimeOffset now, TimeSpan interval) =>
        lastAttemptAt is null || lastAttemptAt.Value <= now - interval;

    public static bool IsHepsiburadaOrderUnverifiedWithoutPackage(
        string? platformCode,
        string? derivedStatus,
        int packageCount,
        DateTimeOffset orderedAt,
        DateTimeOffset now)
    {
        if (!string.Equals(platformCode?.Trim(), "HEPSIBURADA", StringComparison.OrdinalIgnoreCase) || packageCount != 0)
            return false;

        var status = derivedStatus?.Trim().ToUpperInvariant();
        return status == "UNVERIFIED"
            || status == "NEW" && orderedAt < HepsiburadaUnpackagedOrderVerificationCutoff(now);
    }

    public static bool ShouldShowShipmentDeadlineWarning(
        string? platformCode,
        string? derivedStatus,
        DateTimeOffset? dueAt,
        DateTimeOffset now,
        bool claimOnlyWithoutPackage = false)
    {
        // The "Süre Doluyor" mark (less than 24 hours to the ship-by time, or past it); not "Geciken", which is only an
        // order past that time. Only an order the seller still has to ship gets it: returned,
        // in-review, held or shipped orders never show a shipping deadline.
        return IsShipmentDeadlineStatus(derivedStatus)
            && !claimOnlyWithoutPackage
            && dueAt is { } deadline
            && deadline <= now.AddHours(24);
    }

    public static bool IsShipmentDeadlineStatus(string? derivedStatus) =>
        derivedStatus?.Trim().ToUpperInvariant() is "NEW" or "PROCESSING" or "READY_TO_SHIP" or "PARTIALLY_CANCELLED";

    public static bool IsHepsiburadaClaimOnlyWithoutPackage(
        string? platformCode,
        int packageCount,
        IEnumerable<string?> lineStatuses,
        string? lifecycleStatus = null)
    {
        if (!string.Equals(platformCode?.Trim(), "HEPSIBURADA", StringComparison.OrdinalIgnoreCase)
            || packageCount != 0
            || !string.IsNullOrWhiteSpace(lifecycleStatus))
            return false;

        var statuses = lineStatuses.ToArray();
        return statuses.Length > 0 && statuses.All(status =>
            string.Equals(status?.Trim(), "ClaimCreated", StringComparison.OrdinalIgnoreCase));
    }

    public static bool ShouldPollWithoutPackage(string? platformCode, string? derivedStatus) =>
        string.Equals(platformCode?.Trim(), "HEPSIBURADA", StringComparison.OrdinalIgnoreCase)
        && derivedStatus?.Trim().ToUpperInvariant() is "NEW" or "ON_HOLD" or "MANUAL_REVIEW";
}

public static class HepsiburadaOrderLifecycleStatusPolicy
{
    public static ShipmentPackageStatus? FromRemote(string? rawStatus) => (rawStatus ?? string.Empty).Trim().ToUpperInvariant() switch
    {
        "OPEN" or "UNPACKED" => ShipmentPackageStatus.New,
        "PROCESSING" => ShipmentPackageStatus.Processing,
        "PACKAGED" or "INVOICED" or "READY_TO_SHIP" or "READYTOSHIP" => ShipmentPackageStatus.ReadyToShip,
        "SHIPPED" or "IN_TRANSIT" or "INTRANSIT" => ShipmentPackageStatus.Shipped,
        "DELIVERED" => ShipmentPackageStatus.Delivered,
        // The carrier could not deliver: Teslim Edilemedi as on every other marketplace, so no sale invoice is issued
        // for it (DashboardMetricPolicy.IsSaleInvoiceBlockedOrder). It was a hold (Askıda) before 5 Nov 2026.
        "UNDELIVERED" => ShipmentPackageStatus.Undelivered,
        "CANCELLED" or "CANCELED" or "CANCELLEDBYMERCHANT" or "CANCELLEDBYCUSTOMER" or "CANCELLEDBYSAP" => ShipmentPackageStatus.Cancelled,
        "RETURNED" => ShipmentPackageStatus.Returned,
        _ => null
    };

    // Hepsiburada's packages make the order status as on every other marketplace: an undelivered package is
    // Undelivered, not a hold.
    public static ShipmentPackageStatus AggregatePackages(IEnumerable<ShipmentPackageStatus> statuses) =>
        ShipmentPackageStatusPolicy.Aggregate(statuses);

    // The order status when no package decides it and the read's lifecycle status is not one this panel knows. A
    // status Hepsiburada gave but this panel cannot read, or a new order read without any status, is reviewed
    // (MANUAL_REVIEW, İnceleme Gerekli): it is never shown as a new order to ship. A read of a known order that carries
    // no status at all says nothing new, so the order keeps the status it has. Null when the lifecycle status is known.
    public static string? UnknownUnpackagedStatus(string? currentDerivedStatus, bool isNewOrder, bool isFresh, string? remoteStatus)
    {
        if (FromRemote(remoteStatus) is not null) return null;
        if (isNewOrder || string.IsNullOrWhiteSpace(currentDerivedStatus)) return "MANUAL_REVIEW";
        return isFresh && !string.IsNullOrWhiteSpace(remoteStatus) ? "MANUAL_REVIEW" : currentDerivedStatus.Trim();
    }

    // The status a lifecycle read of an order without packages may not move back from. A review set because the
    // lifecycle status was unknown is no such status: the next known lifecycle status replaces it.
    public static string? UnpackagedBaseline(string? currentDerivedStatus) =>
        string.Equals(currentDerivedStatus?.Trim(), "MANUAL_REVIEW", StringComparison.OrdinalIgnoreCase) ? null : currentDerivedStatus;

    public static ShipmentPackageStatus? Reconcile(
        string? currentCanonicalStatus,
        string? remoteStatus,
        IEnumerable<string?>? knownLineStatuses = null)
    {
        var incoming = FromRemote(remoteStatus);
        var hasClaimCreatedLine = knownLineStatuses?.Any(status =>
            string.Equals(status?.Trim(), "ClaimCreated", StringComparison.OrdinalIgnoreCase)) == true;
        if (incoming is null) return null;
        if (!Enum.TryParse<ShipmentPackageStatus>((currentCanonicalStatus ?? string.Empty).Replace("_", string.Empty, StringComparison.Ordinal), true, out var current))
            return incoming;
        // Previous versions incorrectly projected a ClaimCreated line (a
        // return/claim state) as an order hold. When the order itself is still
        // Open, repair that stale projection; package status remains the source
        // of truth for delivery and undelivered lifecycle states.
        if (current == ShipmentPackageStatus.OnHold && incoming == ShipmentPackageStatus.New && hasClaimCreatedLine)
            return ShipmentPackageStatus.New;
        if (incoming == ShipmentPackageStatus.Cancelled)
            return current is ShipmentPackageStatus.New or ShipmentPackageStatus.Processing or ShipmentPackageStatus.OnHold or ShipmentPackageStatus.ReadyToShip or ShipmentPackageStatus.PartiallyCancelled
                ? incoming
                : null;
        return ShipmentPackageStatusPolicy.Rank(incoming.Value) >= ShipmentPackageStatusPolicy.Rank(current) ? incoming : null;
    }
}

public static class ShipmentPackageStatusPolicy
{
    public static ShipmentPackageStatus FromRemote(string? rawStatus) => (rawStatus ?? string.Empty).Trim().ToUpperInvariant() switch
    {
        "CREATED" => ShipmentPackageStatus.New,
        "OPEN" => ShipmentPackageStatus.ReadyToShip,
        "PICKING" => ShipmentPackageStatus.Processing,
        "INVOICED" or "PACKAGED" or "READY_TO_SHIP" or "READYTOSHIP" => ShipmentPackageStatus.ReadyToShip,
        "SHIPPED" or "IN_TRANSIT" or "INTRANSIT" => ShipmentPackageStatus.Shipped,
        "DELIVERED" => ShipmentPackageStatus.Delivered,
        "PARTIALLY_CANCELLED" or "PARTIALLYCANCELLED" => ShipmentPackageStatus.PartiallyCancelled,
        "CANCELLED" or "CANCELED" or "UNSUPPLIED" => ShipmentPackageStatus.Cancelled,
        "UNDELIVERED" => ShipmentPackageStatus.Undelivered,
        "RETURN_IN_TRANSIT" or "RETURNINTRANSIT" => ShipmentPackageStatus.ReturnInTransit,
        "RETURNED" => ShipmentPackageStatus.Returned,
        "AWAITING" or "UNPACKED" or "AT_COLLECTION_POINT" => ShipmentPackageStatus.OnHold,
        // The marketplace has started cancelling the package (Pazarama item status 18): it must not ship.
        "CANCELREQUESTED" or "CANCEL_REQUESTED" => ShipmentPackageStatus.OnHold,
        _ => ShipmentPackageStatus.ManualReview
    };

    // Packages the seller still has to work on, in the order they are worked.
    // Waiting for payment comes last: nothing can be done on it yet.
    public static bool NeedsWork(ShipmentPackageStatus status) =>
        status is ShipmentPackageStatus.New or ShipmentPackageStatus.PartiallyCancelled or ShipmentPackageStatus.Processing
            or ShipmentPackageStatus.OnHold or ShipmentPackageStatus.ReadyToShip or ShipmentPackageStatus.PaymentPending;

    public static ShipmentPackageStatus Aggregate(IEnumerable<ShipmentPackageStatus> statuses)
    {
        var values = statuses.ToArray();
        if (values.Length == 0) return ShipmentPackageStatus.New;
        if (values.Contains(ShipmentPackageStatus.ManualReview)) return ShipmentPackageStatus.ManualReview;

        // A split order with one package delivered and another still new is a
        // new order: the package that needs work decides, the earliest step
        // first, so it stays in its tab and keeps its deadline warning.
        var open = values.Where(status => NeedsWork(status) && status != ShipmentPackageStatus.PaymentPending).ToList();
        if (open.Count > 0) return open.OrderBy(Rank).First();
        if (values.Contains(ShipmentPackageStatus.PaymentPending)) return ShipmentPackageStatus.PaymentPending;

        // An order remains operational while any package still moves. A
        // cancelled split package must not hide another package that is being
        // shipped or delivered.
        var operational = values.Where(status => status is not ShipmentPackageStatus.Cancelled and not ShipmentPackageStatus.Returned);
        if (operational.Any()) return operational.OrderByDescending(Rank).First();
        if (values.Contains(ShipmentPackageStatus.Returned)) return ShipmentPackageStatus.Returned;
        return ShipmentPackageStatus.Cancelled;
    }

    public static int Rank(ShipmentPackageStatus status) => status switch
    {
        ShipmentPackageStatus.New => 10,
        ShipmentPackageStatus.PartiallyCancelled => 20,
        ShipmentPackageStatus.Processing => 30,
        ShipmentPackageStatus.OnHold => 40,
        ShipmentPackageStatus.ReadyToShip => 50,
        ShipmentPackageStatus.Shipped => 60,
        ShipmentPackageStatus.Undelivered => 70,
        ShipmentPackageStatus.Delivered => 80,
        ShipmentPackageStatus.ReturnInTransit => 90,
        ShipmentPackageStatus.Returned => 100,
        ShipmentPackageStatus.PaymentPending => 5,
        ShipmentPackageStatus.Cancelled => 0,
        _ => 110
    };
}

// Shopify's fulfillment statuses as the adapter names them: the synthetic
// remainder package is UNFULFILLED, an open fulfillment PROCESSING, and a
// failed or unreadable one FULFILLMENT_FAILED / UNKNOWN.
public static class ShopifyShipmentPackageStatusPolicy
{
    public static ShipmentPackageStatus FromRemote(string? rawStatus) => (rawStatus ?? string.Empty).Trim().ToUpperInvariant() switch
    {
        "UNFULFILLED" => ShipmentPackageStatus.New,
        "PROCESSING" => ShipmentPackageStatus.Processing,
        "FULFILLMENT_FAILED" or "UNKNOWN" => ShipmentPackageStatus.ManualReview,
        _ => ShipmentPackageStatusPolicy.FromRemote(rawStatus)
    };
}

// Hepsiburada package statuses. An Unpacked package was broken up ("Paketi bozulan", hepsiburada-api-son.md:8618): its
// lines went back to the order or were cancelled, and it never ships. It is a superseded split parent as on Trendyol
// (Cancelled with its Unpacked raw status, so its lines are not cancelled and the order keeps its status), never a
// hold: live 4780000001 (9 Nov 2026), cancelled by the customer after packing, sat in Askıda with an OnHold package.
public static class HepsiburadaShipmentPackageStatusPolicy
{
    public static ShipmentPackageStatus FromRemote(string? rawStatus) =>
        ShipmentPackageSupersession.IsSplitParentRawStatus(rawStatus)
            ? ShipmentPackageStatus.Cancelled
            : ShipmentPackageStatusPolicy.FromRemote(rawStatus);
}

public static class TrendyolShipmentPackageStatusPolicy
{
    public static ShipmentPackageStatus FromRemote(string? rawStatus) => Normalize(rawStatus) switch
    {
        // Trendyol documents AWAITING/VERIFIED as payment states. They are
        // not shipment holds, and must stay out of order processing until the
        // platform advances the package to Created.
        "AWAITING" or "VERIFIED" => ShipmentPackageStatus.PaymentPending,
        // UNPACKED denotes a package that was split into new packages: it is
        // superseded and never ships, so it is non-operational (Cancelled; a
        // separate enum member would ripple through every status consumer).
        // AT_COLLECTION_POINT means the parcel has reached a pickup point and
        // is already in transit.
        "UNPACKED" => ShipmentPackageStatus.Cancelled,
        "ATCOLLECTIONPOINT" => ShipmentPackageStatus.Shipped,
        // shipmentPackageStatus of a parcel the carrier could not deliver and brought back to the seller (its top-level
        // status reads Returned): returned, never delivered.
        "UNDELIVEREDANDRETURNED" => ShipmentPackageStatus.Returned,
        _ => ShipmentPackageStatusPolicy.FromRemote(rawStatus)
    };

    public static bool IsLegacyOnHoldProjection(string? rawStatus) => Normalize(rawStatus) is
        "AWAITING" or "VERIFIED" or "UNPACKED" or "ATCOLLECTIONPOINT";

    // Once the order has a real package, the "0" placeholder is closed whatever its status (Awaiting, an old OnHold
    // projection); one already closed is left as it is.
    public static bool ShouldClosePlaceholder(
        string? externalPackageId,
        ShipmentPackageStatus currentStatus,
        bool hasAuthoritativePackage) =>
        hasAuthoritativePackage
        && ShipmentPackageSupersession.IsPlaceholder(externalPackageId)
        && currentStatus != ShipmentPackageStatus.Cancelled;

    public static bool HasSameNormalizedStatus(string? left, string? right) =>
        string.Equals(Normalize(left), Normalize(right), StringComparison.Ordinal);

    private static string Normalize(string? rawStatus) =>
        (rawStatus ?? string.Empty).Trim().ToUpperInvariant().Replace("_", string.Empty, StringComparison.Ordinal).Replace("-", string.Empty, StringComparison.Ordinal).Replace(" ", string.Empty, StringComparison.Ordinal);
}

// A package is superseded once another package of the same order names it as
// its origin (a split UnPacked parent, or the original of a resend). It keeps
// its history but no longer counts for status, counters, amounts or invoices.
public static class ShipmentPackageSupersession
{
    // A Hepsiburada package the panel unpacked: its lines went back to the order and the
    // marketplace no longer lists it. It is history only, superseded without a successor.
    public const string LocallyUnpackedRawStatus = "UNPACKED_BY_PANEL";

    // Shopify's remainder package once the order holds nothing unfulfilled any more (every item went out in fulfillments):
    // Shopify stops listing it, so it is history only. Its status stays New and not Cancelled, which could not be left
    // again: a fulfillment cancelled at Shopify brings the remainder back.
    public const string FulfilledRemainderRawStatus = "REMAINDER_FULFILLED";

    public static bool IsFulfilledRemainder(string? rawStatus) =>
        string.Equals(rawStatus, FulfilledRemainderRawStatus, StringComparison.Ordinal);

    // "order:{id}:remainder": the package the panel builds for a Shopify order's items no fulfillment holds.
    public static bool IsShopifyRemainder(string? externalPackageId) =>
        externalPackageId is not null && externalPackageId.StartsWith("order:", StringComparison.Ordinal) && externalPackageId.EndsWith(":remainder", StringComparison.Ordinal);

    public static bool IsSplitParentRawStatus(string? rawStatus) =>
        string.Equals((rawStatus ?? string.Empty).Trim().Replace("_", string.Empty, StringComparison.Ordinal), "UNPACKED", StringComparison.OrdinalIgnoreCase);

    public static bool IsLocallyUnpacked(string? rawStatus) =>
        string.Equals(rawStatus, LocallyUnpackedRawStatus, StringComparison.Ordinal);

    // The package number Trendyol reports before it has created the package (an order awaiting payment): "0".
    public const string PlaceholderExternalId = "0";

    public static bool IsPlaceholder(string? externalPackageId) =>
        string.Equals(externalPackageId?.Trim(), PlaceholderExternalId, StringComparison.Ordinal);

    // Superseded: a package another one names as its origin, one the panel unpacked, a fulfilled Shopify remainder, and the "0" placeholder once the
    // order has a real package, whatever the placeholder's last status (it is never updated again: live 11700000007
    // kept Awaiting next to its delivered package), as MarketplaceSalesService.CurrentShipmentPackages leaves it out.
    public static IReadOnlySet<string> SupersededExternalIds(IEnumerable<ShipmentPackage> packages)
    {
        var rows = packages.ToList();
        var ids = rows.Select(package => package.ExternalPackageId).ToHashSet(StringComparer.Ordinal);
        var hasRealPackage = rows.Any(package => !string.IsNullOrWhiteSpace(package.ExternalPackageId) && !IsPlaceholder(package.ExternalPackageId));
        return rows
            .Where(package => !string.IsNullOrWhiteSpace(package.OriginExternalPackageId)
                && !string.Equals(package.OriginExternalPackageId, package.ExternalPackageId, StringComparison.Ordinal)
                && ids.Contains(package.OriginExternalPackageId!))
            .Select(package => package.OriginExternalPackageId!)
            .Concat(rows.Where(package => IsLocallyUnpacked(package.RawStatus) || IsFulfilledRemainder(package.RawStatus)).Select(package => package.ExternalPackageId))
            .Concat(hasRealPackage ? rows.Where(package => IsPlaceholder(package.ExternalPackageId)).Select(package => package.ExternalPackageId) : [])
            .ToHashSet(StringComparer.Ordinal);
    }

    public static IReadOnlyList<ShipmentPackage> Current(IEnumerable<ShipmentPackage> packages)
    {
        var rows = packages.ToList();
        var superseded = SupersededExternalIds(rows);
        return rows.Where(package => !superseded.Contains(package.ExternalPackageId)).ToList();
    }

    // The package statuses that decide the order. Null while the only live
    // packages are split parents whose children have not been read yet: the
    // order then keeps its last derived status instead of turning cancelled.
    public static IReadOnlyList<ShipmentPackageStatus>? StatusSources(IEnumerable<ShipmentPackage> packages)
    {
        var current = Current(packages);
        if (current.Count > 0 && current.All(package => IsSplitParentRawStatus(package.RawStatus))) return null;
        return current.Select(package => package.Status).ToList();
    }

    // A split parent leaves every open state: it is replaced by its children
    // and must never stay in an operational tab.
    public static bool CanSupersede(ShipmentPackageStatus current) =>
        current is not (ShipmentPackageStatus.Delivered or ShipmentPackageStatus.Returned or ShipmentPackageStatus.Cancelled);
}

public sealed class Order : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public required string ExternalOrderId { get; set; }
    public required string OrderNumber { get; set; }
    public required string Currency { get; set; }
    public decimal GrossAmount { get; set; }
    public decimal DiscountAmount { get; set; }
    public decimal NetAmount { get; set; }
    public DateTimeOffset OrderedAt { get; set; }
    public DateTimeOffset? ShipmentDueAt { get; set; }
    public DateTimeOffset LastRemoteModifiedAt { get; set; }
    // The marketplace storefront the order was read under (Trendyol: TR, DE, SA…); null until first seen.
    public string? StoreFrontCode { get; set; }
    // When a shipping label of the order was first printed from the panel; null until then.
    public DateTimeOffset? LabelPrintedAt { get; set; }
    public required string CustomerSnapshotJson { get; set; }
    public required string ShipmentAddressSnapshotJson { get; set; }
    public required string InvoiceAddressSnapshotJson { get; set; }
    // The buyer kind of the order by the invoice's own rule (OrderBuyerTypeView: Individual, Corporate, CorporateTaxIdMissing,
    // CorporateTaxIdUnclear), kept from the customer and invoice address snapshots on every save (OrderBuyerTypes) so the
    // order list's "Fatura Türü" filter and the row label read one value; null only until the maintenance backfill
    // reaches an older order.
    public string? BuyerType { get; set; }
    // The customer name the order screens and the Returns search show (ResolveCustomerName over the three snapshots), kept
    // so the search is decided by the database (SIPARIS-STOK-9). Set with a new stamp on every tracked save that changes a
    // snapshot (OrderCustomerSearchNames); a snapshot write that does not bring a new stamp empties it (database trigger),
    // and the maintenance backfill fills it again. Null means "not known": the search reads the order's view instead.
    public string? CustomerSearchName { get; set; }
    public Guid? CustomerSearchStamp { get; set; }
    public required string DerivedStatus { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long Version { get; set; } = 1;
    // Queue phase 0 (27 Nov 2026), measurement only: the worker job whose run first stored the order (a webhook ingest or a
    // read), so the time from order to panel can be split by how the order came. Null for orders stored outside a worker
    // job (an import, the API) and for orders of earlier releases. No foreign key: jobs are purged after their retention.
    public Guid? CreatedByJobId { get; set; }
}

public sealed class OrderLine : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid OrderId { get; set; }
    public Guid? VariantId { get; set; }
    public required string ExternalLineId { get; set; }
    public required string Sku { get; set; }
    public string? Barcode { get; set; }
    public required string TitleSnapshot { get; set; }
    public string? SourceSnapshotJson { get; set; }
    public decimal OrderedQuantity { get; set; }
    public decimal CancelledQuantity { get; set; }
    public decimal ShippedQuantity { get; set; }
    public decimal DeliveredQuantity { get; set; }
    public decimal ReturnedQuantity { get; set; }
    // When the line's last cancellation happened, as the marketplace reports it; null when it does not say (the time
    // stays unknown, it is never taken from a nearby date).
    public DateTimeOffset? CancelledAt { get; set; }
    // When the panel first saw the cancelled quantity grow on a line it already held; null for a line that came in
    // already cancelled. Not a cancellation time: it only places cancellations whose time is unknown (PTT AVM).
    public DateTimeOffset? CancelSeenAt { get; set; }
    public decimal UnitPrice { get; set; }
    // The marketplace's own discount per unit that UnitPrice and the package net leave out (Trendyol lineTyDiscount): the
    // customer did not pay it, but the marketplace pays it to the seller, so it belongs to the seller's revenue. Null when
    // the marketplace does not say (unknown, never taken as 0 from a missing field). Only Trendyol fills it so far.
    public decimal? PlatformDiscount { get; set; }
    public decimal VatRate { get; set; }
    // The variant's cost price and desi when the line was first tied to it (the sale, or a late match), so a later
    // edit of the variant does not move a past period's report (OrderLineCostSnapshot). Null: the variant had none
    // then; the reports then take the variant's current value.
    public decimal? UnitCostSnapshot { get; set; }
    public decimal? DesiSnapshot { get; set; }
    public required string RawStatus { get; set; }
    public long Version { get; set; } = 1;
}

public sealed class OrderFinancialAllocation
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid OrderId { get; set; }
    public Guid? OrderLineId { get; set; }
    public required string AllocationType { get; set; }
    public decimal Amount { get; set; }
    public required string Currency { get; set; }
    public required string SourceKey { get; set; }
}

public sealed class ShipmentPackage : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public Guid OrderId { get; set; }
    public required string ExternalPackageId { get; set; }
    public string? OriginExternalPackageId { get; set; }
    public string? CreatedBy { get; set; }
    public string? CargoProviderExternalId { get; set; }
    public string? CargoTrackingNumber { get; set; }
    // The cargo barcode the marketplace gave the package (Hepsiburada "barcode": "Oluşturulan paketin kargo barkodudur"),
    // known while the package is still Open, before any tracking number. Not a tracking number: for hepsiJET it is the
    // same value, for Aras Kargo it is not (live 5530000001), so CargoTrackingNumber is never filled from it.
    public string? CargoBarcode { get; set; }
    public decimal GrossAmount { get; set; }
    public decimal DiscountAmount { get; set; }
    public decimal NetAmount { get; set; }
    public ShipmentPackageStatus Status { get; set; }
    public required string RawStatus { get; set; }
    public DateTimeOffset StatusOccurredAt { get; set; }
    public MarketplaceInvoiceStatus MarketplaceInvoiceStatus { get; set; }
    public string? ManualInvoiceStatus { get; set; }
    public string? MarketplaceInvoiceRawStatus { get; set; }
    public string? MarketplaceInvoiceNumber { get; set; }
    public string? MarketplaceInvoiceUrl { get; set; }
    public DateTimeOffset? MarketplaceInvoiceSourceUpdatedAt { get; set; }
    public DateTimeOffset? MarketplaceInvoiceObservedAt { get; set; }
    public string? RemoteVersion { get; set; }
    // Product lines the marketplace listed in the package that the last detailed read could not read (Trendyol keeps
    // such a package for shipping without them). While above 0 the package is incomplete: the order shows it and no
    // sale invoice is drafted or issued for it (InvoiceIssuePolicy.OrderLineUnreadable); a read with every line clears it.
    public int UnreadableLineCount { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long Version { get; set; } = 1;
}

/// <summary>Append-only history of replaced or removed marketplace invoice references.</summary>
public sealed class MarketplaceInvoiceReferenceHistory
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid OrderId { get; set; }
    public Guid PackageId { get; set; }
    public Guid ConnectionId { get; set; }
    public string? InvoiceNumber { get; set; }
    public string? InvoiceUrl { get; set; }
    public required string ChangeReason { get; set; }
    public DateTimeOffset ChangedAt { get; set; }
}

public static class ShipmentPackageClassification
{
    // Trendyol's originPackageIds is also populated for split/cancel package
    // flows. Only an explicit creator marker can classify a package as a
    // resend/replacement; originPackageIds alone is not sufficient.
    public static bool IsResend(string? createdBy, string? originExternalPackageId) =>
        !string.IsNullOrWhiteSpace(originExternalPackageId)
        && createdBy?.Trim().ToUpperInvariant() is "TRANSFER" or "RESEND" or "REPLACEMENT";
}

public sealed class PackageLineAllocation
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid PackageId { get; set; }
    public Guid OrderLineId { get; set; }
    public decimal AllocatedQuantity { get; set; }
    public decimal CancelledQuantity { get; set; }
    public decimal ShippedQuantity { get; set; }
    public decimal DeliveredQuantity { get; set; }
    public decimal ReturnedQuantity { get; set; }
    public required string SourceEventId { get; set; }
}

public sealed class OrderStatusHistory
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid OrderId { get; set; }
    public Guid? PackageId { get; set; }
    public required string CanonicalStatus { get; set; }
    public required string RawStatus { get; set; }
    public required string SourceEventId { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
    public DateTimeOffset RecordedAt { get; set; }
}

public static class OrderQuantityInvariant
{
    public static bool IsValid(decimal ordered, decimal activeAllocated, decimal cancelled, decimal shipped, decimal delivered, decimal returned) =>
        ordered >= 0 && activeAllocated >= 0 && cancelled >= 0 && shipped >= 0 && delivered >= 0 && returned >= 0 &&
        ordered == activeAllocated + cancelled && shipped <= activeAllocated && delivered <= shipped && returned <= delivered;
}

public static class OrderLinePresentationPolicy
{
    public static decimal ActiveQuantity(decimal ordered, decimal cancelled) =>
        Math.Max(0m, ordered - Math.Max(0m, cancelled));

    public static bool HasActiveQuantity(decimal ordered, decimal cancelled) =>
        ActiveQuantity(ordered, cancelled) > 0m;

    public static bool ShouldShowInOrderList(string orderStatus, decimal ordered, decimal cancelled) =>
        string.Equals(orderStatus, "CANCELLED", StringComparison.OrdinalIgnoreCase)
        || HasActiveQuantity(ordered, cancelled);
}
