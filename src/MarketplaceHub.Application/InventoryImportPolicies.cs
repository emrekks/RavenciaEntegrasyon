using System.Globalization;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Application;

public static class OrderInventoryReservationPolicy
{
    public static decimal DesiredQuantity(decimal orderedQuantity, decimal cancelledQuantity)
        => DesiredQuantity(orderedQuantity, cancelledQuantity, 0m, true);

    public static decimal DesiredQuantity(
        decimal orderedQuantity,
        decimal cancelledQuantity,
        decimal shippedQuantity,
        bool reservationEnabled)
    {
        if (orderedQuantity < 0 || cancelledQuantity < 0 || shippedQuantity < 0)
            throw new ArgumentOutOfRangeException(nameof(orderedQuantity));
        if (!reservationEnabled) return 0m;

        var afterCancellation = Math.Max(0m, orderedQuantity - Math.Min(orderedQuantity, cancelledQuantity));
        var consumed = Math.Min(afterCancellation, shippedQuantity);
        return Math.Max(0m, afterCancellation - consumed);
    }

    // NOT APPLIED, intentionally: order projection does not call this. ReservationMode,
    // ReserveOnStatuses and ReleaseOnStatuses are stored but have no effect; order-line reservations
    // are unconditional (ReservedQuantity). Live connections hold reservations under a DISABLED or
    // missing policy that was never applied, and wiring this in would release them and oversell.
    public static bool IsReservationEnabled(ConnectionInventoryPolicy? policy, string? rawStatus)
    {
        if (policy is null) return false;
        if (string.Equals(policy.ReservationMode?.Trim(), "NONE", StringComparison.OrdinalIgnoreCase)
            || string.Equals(policy.ReservationMode?.Trim(), "DISABLED", StringComparison.OrdinalIgnoreCase))
            return false;

        var status = rawStatus?.Trim() ?? string.Empty;
        if (ContainsStatus(policy.ReleaseOnStatuses, status)) return false;
        return string.IsNullOrWhiteSpace(policy.ReserveOnStatuses)
            || ContainsStatus(policy.ReserveOnStatuses, status);
    }

    // An order-line reservation holds the units an order could not take from physical stock.
    // ExpiresAt is set when the reservation is created or its quantity changes, and cleared on release.
    // It is informational: nothing expires a reservation on its own.
    public static readonly TimeSpan ReservationLifetime = TimeSpan.FromDays(14);

    public static DateTimeOffset ExpiresAt(DateTimeOffset refreshedAt) => refreshedAt.Add(ReservationLifetime);

    // The whole shortfall stays reserved, independent of the connection's inventory policy.
    public static decimal ReservedQuantity(decimal shortfall) => Math.Max(0m, shortfall);

    private static bool ContainsStatus(string? configuredStatuses, string rawStatus)
    {
        if (string.IsNullOrWhiteSpace(configuredStatuses) || string.IsNullOrWhiteSpace(rawStatus)) return false;
        return configuredStatuses
            .Split([',', ';', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(status => string.Equals(status, rawStatus, StringComparison.OrdinalIgnoreCase));
    }
}

public static class OrderInventoryStockPolicy
{
    public static decimal TargetCommittedQuantity(decimal orderedQuantity, decimal cancelledQuantity, decimal shippedQuantity)
    {
        if (orderedQuantity < 0 || cancelledQuantity < 0 || shippedQuantity < 0)
            throw new ArgumentOutOfRangeException(nameof(orderedQuantity));

        var ordered = orderedQuantity;
        var active = Math.Max(0m, ordered - Math.Min(ordered, cancelledQuantity));
        var shipped = Math.Min(ordered, shippedQuantity);
        return Math.Max(active, shipped);
    }

    // Shipments recorded before order-time stock deduction (ORDER_SHIPPED rows) already reduced physical stock: they are
    // the opening baseline, not a new debit. Nothing else is: a line read for the first time takes its units from stock
    // whatever its status, an order first read as shipped or delivered included (owner decision, 30 Oct 2026; before, a
    // line first read shipped took its shipped units as baseline and never left stock).
    public static decimal InitialBaselineQuantity(decimal legacyShippedQuantity)
    {
        if (legacyShippedQuantity < 0) throw new ArgumentOutOfRangeException(nameof(legacyShippedQuantity));
        return legacyShippedQuantity;
    }

    // An order line's shortfall: the units it should have taken from stock when stock had none to give. A marker row of
    // this type (no on-hand change) keeps them, so they are neither taken later nor given back by a cancellation.
    public const string ShortfallMovementType = "ORDER_STOCK_SHORTFALL";

    // The source type of an order line's stock ledger rows and reservations (OrderIngestionService.OrderLineSource).
    public const string OrderLineSourceType = "ORDER_LINE";

    // The units a line counts as taken: its baseline, its shortfall and what its ORDER_RECEIVED rows took (negative deltas).
    public static decimal Committed(decimal baselineQuantity, decimal shortfallQuantity, decimal receivedLedgerDelta) =>
        Math.Max(0m, baselineQuantity + Math.Max(0m, shortfallQuantity) - receivedLedgerDelta);

    public sealed record StockMovement(decimal OnHandDelta, decimal ShortfallDelta);

    // Owner decision (30 Oct 2026), no reservations: an order takes its units from on-hand when read, never below zero
    // unless the connection allows negative stock; what stock cannot give is the shortfall (reported only). When fewer
    // units are owed (a cancellation) the shortfall goes first (it took nothing), then the taken units come back.
    public static StockMovement Plan(decimal baselineQuantity, decimal shortfallQuantity, decimal receivedLedgerDelta, decimal targetCommittedQuantity, decimal onHand, bool negativeStockAllowed)
    {
        if (baselineQuantity < 0 || targetCommittedQuantity < 0) throw new ArgumentOutOfRangeException(nameof(baselineQuantity));
        var shortfall = Math.Max(0m, shortfallQuantity);
        var committed = Committed(baselineQuantity, shortfall, receivedLedgerDelta);
        if (targetCommittedQuantity > committed)
        {
            var needed = targetCommittedQuantity - committed;
            var taken = negativeStockAllowed ? needed : Math.Min(needed, Math.Max(0m, onHand));
            return new(-taken, needed - taken);
        }
        if (targetCommittedQuantity < committed)
        {
            var released = committed - targetCommittedQuantity;
            var fromShortfall = Math.Min(released, shortfall);
            return new(released - fromShortfall, -fromShortfall);
        }
        return new(0m, 0m);
    }

    // Ledger deltas use the stock direction: negative means stock was consumed,
    // positive means it was restored. The baseline is not a new stock movement.
    public static decimal OnHandDelta(decimal baselineQuantity, decimal receivedLedgerDelta, decimal targetCommittedQuantity)
    {
        if (baselineQuantity < 0 || targetCommittedQuantity < 0)
            throw new ArgumentOutOfRangeException(nameof(baselineQuantity));
        var currentlyCommitted = Math.Max(0m, baselineQuantity - receivedLedgerDelta);
        return currentlyCommitted - targetCommittedQuantity;
    }

    // A connection's order reset deletes the order lines but not their stock: the physical units already left
    // OnHand. Their ORDER_LINE ledger rows and reservations are re-keyed from the deleted line's id to this key,
    // and the line the next sync imports under the same marketplace ids takes them over, so it does not take the
    // same units from stock a second time. OperationalDataMaintenanceService builds the same key in SQL.
    // Open question (scan 13 Nov 2026, not verified): Hepsiburada can rewrite a line's id between reads. A line that comes
    // back after a reset under another id would not find its carried rows and would take its units again. If that is ever
    // seen on live (an ORDER_LINE ledger row keyed "order-line-reset:" that stays unclaimed next to a new line of the same
    // order), carry by order and SKU for Hepsiburada as well; a test reproducing it should come first.
    public const string ResetCarryPrefix = "order-line-reset:";

    public static string ResetCarryKey(Guid connectionId, string externalOrderId, string externalLineId) =>
        $"{ResetCarryPrefix}{connectionId:D}:{externalOrderId}:{externalLineId}";
}

public static class InventoryAuthorityPolicy
{
    public const string Central = "CENTRAL";
    public const string RemoteObservation = "REMOTE_OBSERVATION";
    public const string RemoteAuthoritative = "REMOTE_AUTHORITATIVE";

    public static string Normalize(string? value) => value?.Trim().ToUpperInvariant() switch
    {
        RemoteObservation => RemoteObservation,
        RemoteAuthoritative => RemoteAuthoritative,
        _ => Central
    };

    // Remote-authoritative mode is an explicit compatibility escape hatch. It
    // is never inferred from a missing/unknown policy, so catalog imports cannot
    // silently replace local physical stock.
    public static bool ShouldApplyRemoteQuantityToOnHand(string? authorityMode) =>
        Normalize(authorityMode) == RemoteAuthoritative;

    // An untouched inventory row created by the catalog importer has no local
    // physical-stock decision behind it yet. Seed that first projection from
    // the catalog snapshot; later imports still follow the configured
    // authority mode and cannot silently overwrite local stock.
    public static bool ShouldSeedInitialOnHand(InventoryItem inventory) =>
        inventory.OnHand == 0m
        && inventory.Reserved == 0m
        && inventory.Version == 1
        && inventory.ProjectionVersion == 1;
}

// K-2: the panel's on-hand stock taken from a marketplace stock number. The number was read at one moment (the page
// read of the import) and is written later. The marketplace number already lacks the units of every order that was
// in the panel at the read, while the panel takes them from on-hand at once (ORDER_RECEIVED) or, when stock fell
// short, holds them as a reservation it takes from on-hand later. So:
//   on-hand = remote + order units reserved at the read (taken again later; adding them keeps them from counting twice)
//           + on-hand movements recorded after the read (orders, cancellations, manual changes, return restock),
// which the remote number cannot contain yet. Reservations are rebuilt to the read by their own ledger rows
// (ORDER_RESERVED / ORDER_RESERVATION_RELEASED carry minus the reserved change).
public static class MarketplaceStockImportPolicy
{
    public const string MovementType = "MARKETPLACE_STOCK_IMPORT";
    public const string SourceType = "MARKETPLACE_CATALOG";

    public static readonly string[] OnHandMovementTypes = ["ORDER_RECEIVED", "MANUAL_ADJUSTMENT", "RETURN_PASS"];
    public static readonly string[] ReservationMovementTypes = ["ORDER_RESERVED", "ORDER_RESERVATION_RELEASED"];

    public static decimal TargetOnHand(decimal remoteQuantity, decimal orderReservedNow, decimal reservationLedgerAfterRead, decimal onHandLedgerAfterRead)
    {
        var reservedAtRead = Math.Max(0m, orderReservedNow + reservationLedgerAfterRead);
        return decimal.Round(Math.Max(0m, Math.Max(0m, remoteQuantity) + reservedAtRead + onHandLedgerAfterRead), 4, MidpointRounding.ToEven);
    }
}

public static class ProductImportMergePolicy
{
    public static bool PreserveLocalChanges(long productVersion, long lastImportedProductVersion) =>
        lastImportedProductVersion > 0 && productVersion > lastImportedProductVersion;

    public static bool PreserveLocalChanges(long productVersion, long lastImportedProductVersion, string? dirtyFieldsJson) =>
        PreserveLocalChanges(productVersion, lastImportedProductVersion)
        || !string.IsNullOrWhiteSpace(dirtyFieldsJson) && !string.Equals(dirtyFieldsJson.Trim(), "[]", StringComparison.Ordinal);

    // An import the user ran for products already in the panel with "Mevcut Ürün Bilgilerini Güncelle" on (one product
    // by its code, or the existing-products update) takes the marketplace content even over panel edits not sent yet: the
    // owner asked for it (7 Nov 2026, RYP003T: 7 read, 7 skipped). Other imports keep the panel edits.
    public static bool OverwriteLocalChanges(bool updateExistingProducts, bool singleLookup, bool existingOnly, bool observeOnly) =>
        OverwriteLocalChanges(updateExistingProducts, singleLookup, existingOnly, observeOnly, fullScanRequested: false);

    // The owner's definition (12 Nov 2026): "Mevcut Ürün Bilgilerini Güncelle: Bu mevcut ürünü Trendyol'dan günceller ve
    // yeni eklenen bedenlerini ekler." A full catalog scan the user started with that option ticked (fullScanRequested:
    // the job says "full" and names updateExistingProducts true itself) takes the marketplace content the same way, new
    // sizes included. A run that does not name the option (the incremental scan, an old queued job) keeps the panel edits.
    // Picture assignments made in the panel are never this option's to replace (MarketplaceJobProcessor media rules).
    public static bool OverwriteLocalChanges(bool updateExistingProducts, bool singleLookup, bool existingOnly, bool observeOnly, bool fullScanRequested) =>
        updateExistingProducts && (singleLookup || existingOnly || fullScanRequested) && !observeOnly;

    // A model code typed in lower case finds nothing on Trendyol (live 7 Nov 2026: "Ryp003t" read 0, "RYP003T" read 7).
    // An empty lookup by a typed code is asked once more in upper case; a link or an upper-case code is not.
    public static ProductReadFilter? UpperCaseLookupRetry(ProductReadFilter filter) =>
        filter is { ProductMainId: { } code, ContentId: null, ProductUrl: null } && code != code.ToUpperInvariant()
            ? filter with { ProductMainId = code.ToUpperInvariant() }
            : null;
}

public static class ProductImportScanPolicy
{
    // Mapping is a repair pass over the whole remote catalog: it never inherits the incremental cursor, with or without
    // the archived (and draft) products, since a product unchanged since the last read never appears in a
    // modified-since page again. Until 12 Nov 2026 the API forced the archive choice on for mapping, which made every
    // mapping full; the choice is the owner's now ("Arşiv Ürünlerini Dahil Et" shows in Ürün Eşleme too).
    public static bool RequiresFullCatalogForMapping(bool mappingOnly, bool includeArchived, bool includeDrafts) =>
        mappingOnly;

    // Where a catalog read starts: the "changed since" moment (the PRODUCTS watermark less two minutes), or null for the
    // whole catalog. Only the plain incremental read ("Yeni ve değişen ürünler") takes the window. A full scan, a mapping,
    // a single lookup and "Mevcut Ürünleri Güncelle" (Fiyat ve Stokları Güncelle) read every listing: a scoped run never
    // moves the watermark (CompletedWatermark), and the marketplace's change date does not follow every stock or price
    // change (Trendyol's VARIANT_MODIFIED_DATE is the date "the seller" last updated the barcode). Until 19 Nov 2026 the
    // existing-only run took the window and read 13 of Trendyol's 1,013 contents (job 01a1f0bc, 18 Nov 22:17Z), so MZ040RCY
    // kept panel stock 44 while Trendyol had 50.
    public static DateTimeOffset? IncrementalReadStart(bool fullScan, bool existingOnly, bool singleLookup, bool hasSnapshots, DateTimeOffset? watermark) =>
        !fullScan && !existingOnly && !singleLookup && hasSnapshots && watermark is { } value ? value.AddMinutes(-2) : null;

    // A Trendyol "Mevcut Ürünleri Güncelle" run with none of its choices ticked: refused (owner, 12 Nov 2026).
    public static bool ExistingUpdateSelectsNothing(string? platformCode, bool existingUpdate, bool updateExistingProducts, bool updatePrices, bool updateStock) =>
        existingUpdate && string.Equals(platformCode, PlatformCodes.Trendyol, StringComparison.OrdinalIgnoreCase)
            && !updateExistingProducts && !updatePrices && !updateStock;

    // "Mevcut Ürünleri Güncelle" (or a single lookup) with "Mevcut Ürün Bilgilerini Güncelle" off and prices and/or stock
    // ticked writes only those (owner, 12 Nov 2026: "fiyatsa sadece fiyat, stoksa stok, ikisi ise ikisi"): the focused
    // path matches every Trendyol variant to the panel the way the full path does and touches nothing else, so it builds
    // no category context and reads no Trendyol reference. Trendyol only; the other modes are unchanged.
    public static bool FocusedPriceStock(string? platformCode, bool existingOnly, bool singleLookup, bool newOnly, bool mappingOnly, bool optionsOnly, bool updateExistingProducts, bool updatePrices, bool updateStock) =>
        string.Equals(platformCode, PlatformCodes.Trendyol, StringComparison.OrdinalIgnoreCase)
            && (existingOnly || singleLookup) && !newOnly && !mappingOnly && !optionsOnly
            && !updateExistingProducts && (updatePrices || updateStock);

    // The PRODUCTS watermark a finished catalog read leaves behind, which the next incremental read starts from (less
    // two minutes). It is the moment the scan began, less a minute: a product changed while its page was already behind
    // the scan is read again next time. Before 6 Nov 2026 it was the moment the job ended, so changes made during a long
    // scan (11 minutes live, 31 Oct) were never read. A scoped read (new only, existing only, mapping, options) skips
    // part of the catalog and leaves the watermark where it was; before, it moved it, and the next incremental read
    // missed the products it had skipped.
    // A run with a failed model (a FAILED staging row) also leaves it where it was (ISLEYICI-1, 15 Nov 2026): before, the
    // watermark moved past the failed products and the next incremental read never asked for them again unless they
    // changed at the marketplace once more. The import is idempotent, so the next run reads the same window again.
    public static DateTimeOffset? CompletedWatermark(DateTimeOffset scanStartedAt, DateTimeOffset? current, bool scoped, int failedModels = 0) =>
        scoped || failedModels > 0 ? current : scanStartedAt.ToUniversalTime().AddSeconds(-60);

    // The resource of the count of runs in a row that held the watermark for a failed model. Kept in OpaqueCursor
    // ("held:n"), not in ConsecutiveFailureCount: the runs succeeded, and that column raises the failing-read notice.
    public const string WatermarkHoldResource = "PRODUCTS_WATERMARK_HOLD";
    // ISLEYICI-1 follow-up (16 Nov 2026): a model that fails on every run held the watermark for good, so every
    // incremental read re-read a growing range. The watermark is held for at most this many runs in a row; then it moves
    // on, and the failed model stays in its open PRODUCT_IMPORT_FAILED issue (a full scan or a single lookup reads it again).
    public const int MaxHeldRuns = 3;

    public static int HeldRuns(string? opaqueCursor) =>
        opaqueCursor is { Length: > 5 } value && value.StartsWith("held:", StringComparison.Ordinal)
            && int.TryParse(value.AsSpan(5), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var held)
            ? held : 0;

    public static string? HeldRunsCursor(int heldRuns) =>
        heldRuns > 0 ? "held:" + heldRuns.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;

    // The watermark a completed unscoped run leaves, the runs in a row it has now held the watermark for a failed model
    // (0 when it moved), and whether it moved only because the hold ran out. A scoped run neither moves nor counts.
    public static (DateTimeOffset? Watermark, int HeldRuns, bool Released) CompletedWatermark(DateTimeOffset scanStartedAt, DateTimeOffset? current, bool scoped, int failedModels, int heldRunsBefore)
    {
        if (scoped) return (current, heldRunsBefore, false);
        var moved = scanStartedAt.ToUniversalTime().AddSeconds(-60);
        if (failedModels == 0) return (moved, 0, false);
        var held = heldRunsBefore + 1;
        return held >= MaxHeldRuns ? (moved, 0, true) : (current, held, false);
    }

    // A catalog run failed as a whole when products failed and no model reached the end of its processing (no COMPLETED
    // staging row). Before, it compared the failed count with every product received, drafts and archived ones the run
    // filters out included, so a run whose every processed product failed could still count as a success.
    public static bool AllFailed(int failedProducts, int completedModels) => failedProducts > 0 && completedModels == 0;
}

public static class ProductImportConcurrencyPolicy
{
    public static bool IsProductImportJob(string jobType) =>
        string.Equals(jobType, "PRODUCT_SYNC", StringComparison.OrdinalIgnoreCase)
        || string.Equals(jobType, "SHOPIFY_PRODUCT_SYNC", StringComparison.OrdinalIgnoreCase)
        || string.Equals(jobType, "HEPSIBURADA_PRODUCT_SYNC", StringComparison.OrdinalIgnoreCase)
        || string.Equals(jobType, "CATALOG_STRUCTURE_IMPORT", StringComparison.OrdinalIgnoreCase);

    public static bool RejectsModeCollision(string requestedJobType, string activeJobType) =>
        IsProductImportJob(requestedJobType) && IsProductImportJob(activeJobType);
}

public static class ProductUpdatePollingPolicy
{
    public static TimeSpan Delay(DateTimeOffset submittedAt, DateTimeOffset now) =>
        Delay(submittedAt, now, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(60), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30));

    public static TimeSpan Delay(
        DateTimeOffset submittedAt,
        DateTimeOffset now,
        TimeSpan firstWindow,
        TimeSpan secondWindow,
        TimeSpan thirdWindow,
        TimeSpan firstDelay,
        TimeSpan secondDelay,
        TimeSpan thirdDelay,
        TimeSpan finalDelay)
    {
        if (firstWindow <= TimeSpan.Zero || secondWindow <= firstWindow || thirdWindow <= secondWindow || firstDelay <= TimeSpan.Zero || secondDelay <= TimeSpan.Zero || thirdDelay <= TimeSpan.Zero || finalDelay <= TimeSpan.Zero)
            throw new ArgumentException("Product update polling windows and delays must be positive and ordered.");
        var age = now - submittedAt;
        if (age < firstWindow) return firstDelay;
        if (age < secondWindow) return secondDelay;
        if (age < thirdWindow) return thirdDelay;
        return finalDelay;
    }
}
