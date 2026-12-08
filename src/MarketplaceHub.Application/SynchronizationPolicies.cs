using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Application;

public static class TrendyolOrderHistoryPolicy
{
    public const int StreamInitialLookbackMonths = 3;

    public static DateTimeOffset StreamInitialStart(DateTimeOffset anchor) =>
        anchor.AddMonths(-StreamInitialLookbackMonths);
}

// n11 lists shipment packages by last modification in windows of at most 15
// days and has no data before November 2024. A full scan reads the last three
// months like Trendyol; incremental reads start at the watermark minus overlap.
public static class N11OrderHistoryPolicy
{
    public const int InitialLookbackMonths = 3;
    // n11 allows 15 days per query and silently trims a longer one; windows stay a day short of that.
    public static readonly TimeSpan MaxWindow = TimeSpan.FromDays(14);
    public const int MinimumOverlapSeconds = 600;
    public static readonly DateTimeOffset EarliestAvailable = new(2024, 11, 1, 0, 0, 0, TurkeyClock.Offset);

    public static DateTimeOffset Start(bool full, DateTimeOffset? watermark, TimeSpan overlap, DateTimeOffset now)
    {
        var start = full || watermark is null ? now.AddMonths(-InitialLookbackMonths) : watermark.Value - overlap;
        // In UTC: the window ends become the stored watermark, and timestamptz takes offset 0 only.
        return (start < EarliestAvailable ? EarliestAvailable : start).ToUniversalTime();
    }

    public static IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> Windows(DateTimeOffset start, DateTimeOffset end)
    {
        var windows = new List<(DateTimeOffset, DateTimeOffset)>();
        for (var cursor = start; cursor < end; cursor += MaxWindow)
            windows.Add((cursor, cursor + MaxWindow < end ? cursor + MaxWindow : end));
        return windows;
    }
}

// Pazarama lists orders by order date only (no modification filter) in windows of at most one
// month; the end date is exclusive. A full scan reads the last three months; incremental runs
// re-read a short fixed lookback because the day filter cannot name only the new orders.
// Status changes of older orders come from the open-order lifecycle scan.
public static class PazaramaOrderHistoryPolicy
{
    public const int InitialLookbackMonths = 3;
    public const int IncrementalLookbackDays = 2;
    // The recovery read (every 15 minutes) looks a week back. Pazarama lists an order only once it is created on its
    // side, which can be a day after its orderDate: live 500000001, orderDate 29 Oct 17:48, created (status 3) 30 Oct
    // 17:48:55 Istanbul time, read three minutes later. A two-day re-read keeps one day of margin; the week keeps more.
    public const int RecoveryLookbackDays = 7;
    public const int PageSize = 100;
    // Pazarama refuses ranges above one month; 28 days keeps a safe margin.
    public static readonly TimeSpan MaxWindow = TimeSpan.FromDays(28);
    public static readonly TimeSpan TurkeyOffset = TurkeyClock.Offset;

    // First day (Turkey time) the run reads.
    public static DateTime StartDay(bool full, DateTimeOffset? watermark, DateTimeOffset now, int lookbackDays = IncrementalLookbackDays)
    {
        var today = now.ToOffset(TurkeyOffset).Date;
        if (full || watermark is null) return today.AddMonths(-InitialLookbackMonths);
        var fromWatermark = watermark.Value.ToOffset(TurkeyOffset).Date.AddDays(-lookbackDays);
        var floor = today.AddDays(-lookbackDays);
        return fromWatermark < floor ? fromWatermark : floor;
    }

    public static int LookbackDays(string cursorResourceType) =>
        cursorResourceType == "ORDERS_RECOVERY" ? RecoveryLookbackDays : IncrementalLookbackDays;

    // Consecutive [start, end) day windows up to tomorrow (the end day is excluded by Pazarama).
    public static IReadOnlyList<(DateTime Start, DateTime End)> Windows(DateTime startDay, DateTimeOffset now)
    {
        var end = now.ToOffset(TurkeyOffset).Date.AddDays(1);
        var windows = new List<(DateTime, DateTime)>();
        for (var cursor = startDay; cursor < end; cursor = cursor.Add(MaxWindow))
            windows.Add((cursor, cursor.Add(MaxWindow) < end ? cursor.Add(MaxWindow) : end));
        return windows;
    }
}

// PTT AVM lists orders by date (SiparisKontrolListesiV2) in ranges of at most 40 days, with no paging:
// one request answers a whole window. Windows are [start, end) days; the adapter sends the end day
// itself as BitisTarihi, so a window spans at most 35 + 1 days either way the end date is read.
// A full scan reads the last three months, an incremental run re-reads the last days, and status
// changes of older orders come from the open-order scan over the windows that hold them.
public static class PttAvmOrderHistoryPolicy
{
    public const int InitialLookbackMonths = 3;
    public const int IncrementalLookbackDays = 2;
    public static readonly TimeSpan MaxWindow = TimeSpan.FromDays(35);
    public static readonly TimeSpan TurkeyOffset = TurkeyClock.Offset;

    // First day (Turkey time) the run reads.
    public static DateTime StartDay(bool full, DateTimeOffset? watermark, DateTimeOffset now)
    {
        var today = now.ToOffset(TurkeyOffset).Date;
        if (full || watermark is null) return today.AddMonths(-InitialLookbackMonths);
        var fromWatermark = watermark.Value.ToOffset(TurkeyOffset).Date.AddDays(-IncrementalLookbackDays);
        var floor = today.AddDays(-IncrementalLookbackDays);
        return fromWatermark < floor ? fromWatermark : floor;
    }

    // Consecutive [start, end) day windows up to tomorrow.
    public static IReadOnlyList<(DateTime Start, DateTime End)> Windows(DateTime startDay, DateTimeOffset now)
    {
        var end = now.ToOffset(TurkeyOffset).Date.AddDays(1);
        var windows = new List<(DateTime, DateTime)>();
        for (var cursor = startDay; cursor < end; cursor = cursor.Add(MaxWindow))
            windows.Add((cursor, cursor.Add(MaxWindow) < end ? cursor.Add(MaxWindow) : end));
        return windows;
    }

    // The open-order scan starts at the oldest open order of the last three months (null: none open).
    public static DateTime? OpenOrderStartDay(IReadOnlyCollection<DateTimeOffset> openOrderedAt, DateTimeOffset now)
    {
        var floor = now.AddMonths(-InitialLookbackMonths);
        var recent = openOrderedAt.Where(orderedAt => orderedAt >= floor).ToArray();
        return recent.Length == 0 ? null : recent.Min().ToOffset(TurkeyOffset).Date;
    }
}

public static class HepsiburadaOrderHistoryPolicy
{
    public const int DefaultInitialLookbackMonths = 1;

    public static DateTimeOffset InitialWindowStart(DateTimeOffset anchor) =>
        anchor.AddMonths(-DefaultInitialLookbackMonths);

    public static bool ShouldImportPaidOrder(string? lifecycleStatus, DateTimeOffset orderedAt, DateTimeOffset anchor)
    {
        // The paid-order feed returns Open/Unpacked rows. The package status
        // feeds cover only the last month, so an older package-less order
        // cannot be verified even when its line has just become Unpacked.
        var status = lifecycleStatus?.Trim();
        return orderedAt >= InitialWindowStart(anchor)
            && (string.Equals(status, "OPEN", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "UNPACKED", StringComparison.OrdinalIgnoreCase));
    }

    public static bool ShouldImportPaidOrder(RemoteOrder order, DateTimeOffset anchor) =>
        ShouldImportPaidOrder(order.LifecycleStatus, order.OrderedAt, anchor)
        && (order.Packages.Count > 0 || order.Lines.Count > 0 &&
            !order.Lines.All(line => string.Equals(line.RawStatus?.Trim(), "ClaimCreated", StringComparison.OrdinalIgnoreCase)));

    public static DateTimeOffset ClampWindowStart(DateTimeOffset anchor, DateTimeOffset candidate)
    {
        var oldest = InitialWindowStart(anchor);
        if (candidate > anchor) return anchor;
        return candidate < oldest ? oldest : candidate;
    }
}

public enum MarketplaceSyncHealth { Healthy, Delayed, Degraded, Offline }

// The answer deadline of a return. A marketplace's own deadline is taken as sent. An estimated one (Trendyol sends
// none: its claims are accepted automatically 48 hours after they start waiting for the seller, counted here from the
// claim's last change) is not moved later while the claim keeps its status: Trendyol's last-change time also moves
// for a note or a cargo update, which does not restart the 48 hours, so a later estimate would show more time than
// is left. A new status takes the new estimate.
public static class ReturnActionDuePolicy
{
    public static (DateTimeOffset? DueAt, bool Estimated) Next(
        DateTimeOffset? currentDueAt, bool currentEstimated, string currentRawStatus,
        DateTimeOffset? remoteDueAt, bool remoteEstimated, string remoteRawStatus)
    {
        if (remoteEstimated && currentEstimated && currentDueAt is { } kept && remoteDueAt is { } estimate && estimate > kept
            && string.Equals(currentRawStatus, remoteRawStatus, StringComparison.Ordinal))
            return (kept, true);
        return (remoteDueAt, remoteEstimated);
    }
}

public static class HepsiburadaReturnHistoryPolicy
{
    public static readonly TimeSpan InitialLookback = TimeSpan.FromDays(30);

    public static DateTimeOffset InitialStatusChangeStart(DateTimeOffset anchor) => anchor - InitialLookback;

    public static bool IsOrderWithinReturnHistory(DateTimeOffset? orderCreatedAt, DateTimeOffset anchor) =>
        orderCreatedAt is { } orderedAt && orderedAt >= InitialStatusChangeStart(anchor) && orderedAt <= anchor;

    // A claim is taken when its order is within the history, or whatever its age when the panel holds the order (a late
    // return of an order read earlier). The others are named in an issue by the caller, never dropped silently.
    public static bool ImportsClaim(DateTimeOffset? orderCreatedAt, DateTimeOffset anchor, bool orderStored) =>
        orderStored || IsOrderWithinReturnHistory(orderCreatedAt, anchor);

    // Hepsiburada's status-change filter misses claims in a pass of minutes (23 Oct 2026: claim 318000001, opened on
    // 19 Oct and waiting for an answer, was never listed by an incremental pass while full passes find claims), so an
    // incremental pass looks back at least two days; a claim listed again is only updated.
    public static readonly TimeSpan IncrementalLookback = TimeSpan.FromDays(2);

    public static DateTimeOffset IncrementalStatusChangeStart(DateTimeOffset lastChange, TimeSpan overlap, DateTimeOffset now)
    {
        var sinceLast = lastChange - overlap;
        var floor = now - IncrementalLookback;
        return sinceLast < floor ? sinceLast : floor;
    }

    // The first pass that starts in each clock hour is a full one (every status over the whole history), so a claim the
    // incremental passes miss reaches the panel within the hour. It is decided by when the last complete pass started
    // (its anchor, kept as the RETURNS watermark), not when its job ended (B14B-A02, 7 Dec 2026): a pass from 10:59:50 to
    // 11:00:04 made every pass of 11:xx incremental, so a claim the status filter missed waited until 12:0x.
    public static bool FullPassDue(DateTimeOffset? lastPassStartedAt, DateTimeOffset now) =>
        lastPassStartedAt is not { } last || Hour(last) != Hour(now);

    private static DateTimeOffset Hour(DateTimeOffset value)
    {
        var utc = value.ToUniversalTime();
        return new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, TimeSpan.Zero);
    }
}

// The proof a flow covered what it reads, beside its last successful job (scan 4 Dec 2026, B2): when its last COMPLETE
// pass finished (CompletedAt: a reconciliation tier's CoveredThrough, Trendyol finance's coverage, the end of the invoice
// sweep, the last full listing scan, the oldest of the reference lists), how often one is expected, and whether the last
// pass ended partial (a short listing scan, finance types the marketplace refused). CompletedAt null: not known, and an
// unknown completion changes nothing.
public sealed record MarketplaceSyncCoverage(DateTimeOffset? CompletedAt, TimeSpan ExpectedEvery, bool Partial = false);

public static class MarketplaceSyncHealthPolicy
{
    // A complete pass older than twice its expected interval (plus the degraded allowance) is clearly late.
    public static TimeSpan CoverageStaleAfter(TimeSpan expectedEvery, TimeSpan degradedAfter) =>
        expectedEvery + expectedEvery + degradedAfter;

    public static MarketplaceSyncHealth Classify(
        DateTimeOffset? lastSuccessAt,
        DateTimeOffset now,
        TimeSpan delayedAfter,
        TimeSpan degradedAfter,
        TimeSpan offlineAfter,
        int consecutiveFailureCount = 0,
        int lastFailedCount = 0,
        TimeSpan? expectedCadence = null,
        MarketplaceSyncCoverage? coverage = null)
    {
        var health = ClassifyRuns(lastSuccessAt, now, delayedAfter, degradedAfter, offlineAfter, consecutiveFailureCount, lastFailedCount, expectedCadence);
        // Coverage only makes a current flow look worse, never a failing one better: a pass that ended partial is a
        // partial failure, a complete pass clearly older than its interval is late although the jobs keep succeeding.
        if (coverage is null || health is MarketplaceSyncHealth.Offline || health is MarketplaceSyncHealth.Degraded) return health;
        if (coverage.ExpectedEvery < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(coverage), "Expected coverage interval cannot be negative.");
        if (coverage.Partial) return MarketplaceSyncHealth.Degraded;
        if (coverage.CompletedAt is { } completed && now - completed >= CoverageStaleAfter(coverage.ExpectedEvery, degradedAfter))
            return MarketplaceSyncHealth.Delayed;
        return health;
    }

    private static MarketplaceSyncHealth ClassifyRuns(
        DateTimeOffset? lastSuccessAt,
        DateTimeOffset now,
        TimeSpan delayedAfter,
        TimeSpan degradedAfter,
        TimeSpan offlineAfter,
        int consecutiveFailureCount,
        int lastFailedCount,
        TimeSpan? expectedCadence)
    {
        if (delayedAfter <= TimeSpan.Zero || degradedAfter <= delayedAfter || offlineAfter <= degradedAfter)
            throw new ArgumentException("Sync health thresholds must be strictly increasing.");
        if (consecutiveFailureCount < 0 || lastFailedCount < 0)
            throw new ArgumentOutOfRangeException(nameof(consecutiveFailureCount), "Sync failure counts cannot be negative.");
        if (expectedCadence < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(expectedCadence), "Expected sync cadence cannot be negative.");
        if (lastSuccessAt is null) return MarketplaceSyncHealth.Offline;
        var age = now - lastSuccessAt.Value;
        var cadence = expectedCadence ?? TimeSpan.Zero;
        if (age >= cadence + offlineAfter) return MarketplaceSyncHealth.Offline;
        if (consecutiveFailureCount > 0 || lastFailedCount > 0) return MarketplaceSyncHealth.Degraded;
        if (age < cadence + delayedAfter) return MarketplaceSyncHealth.Healthy;
        if (age < cadence + degradedAfter) return MarketplaceSyncHealth.Delayed;
        return MarketplaceSyncHealth.Degraded;
    }

    public static (string Status, double? Days) RecoveryGap(
        DateTimeOffset? lastModifiedWatermark,
        DateTimeOffset now,
        TimeSpan warningAfter,
        TimeSpan criticalAfter)
    {
        if (warningAfter <= TimeSpan.Zero || criticalAfter <= warningAfter)
            throw new ArgumentException("Recovery gap thresholds must be strictly increasing.");
        if (lastModifiedWatermark is null) return ("UNKNOWN", null);
        var age = now - lastModifiedWatermark.Value;
        var days = Math.Max(0, age.TotalDays);
        if (age > criticalAfter) return ("CRITICAL", days);
        if (age > warningAfter) return ("WARNING", days);
        return ("OK", days);
    }
}

public enum MarketplaceCursorProgressStatus { Unknown, NoData, Current, Stalled }

public static class MarketplaceCursorProgressPolicy
{
    public static MarketplaceCursorProgressStatus Classify(
        DateTimeOffset? lastSuccessAt,
        DateTimeOffset? lastCursorAdvancedAt,
        DateTimeOffset? cursorStagnantSince,
        int lastReceivedCount,
        DateTimeOffset now,
        TimeSpan expectedCadence,
        TimeSpan minimumStallAfter)
    {
        if (lastReceivedCount < 0) throw new ArgumentOutOfRangeException(nameof(lastReceivedCount));
        if (expectedCadence < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(expectedCadence));
        if (minimumStallAfter <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(minimumStallAfter));
        if (lastSuccessAt is null) return MarketplaceCursorProgressStatus.Unknown;
        if (lastReceivedCount == 0) return MarketplaceCursorProgressStatus.NoData;
        if (cursorStagnantSince is null)
            return lastCursorAdvancedAt is null ? MarketplaceCursorProgressStatus.Unknown : MarketplaceCursorProgressStatus.Current;

        var threeCyclesTicks = expectedCadence.Ticks > TimeSpan.MaxValue.Ticks / 3
            ? TimeSpan.MaxValue.Ticks
            : expectedCadence.Ticks * 3;
        var threeCycles = TimeSpan.FromTicks(threeCyclesTicks);
        var staleAfter = threeCycles > minimumStallAfter ? threeCycles : minimumStallAfter;
        return now - cursorStagnantSince.Value > staleAfter
            ? MarketplaceCursorProgressStatus.Stalled
            : MarketplaceCursorProgressStatus.Current;
    }
}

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
        existingUpdate && string.Equals(platformCode, "TRENDYOL", StringComparison.OrdinalIgnoreCase)
            && !updateExistingProducts && !updatePrices && !updateStock;

    // "Mevcut Ürünleri Güncelle" (or a single lookup) with "Mevcut Ürün Bilgilerini Güncelle" off and prices and/or stock
    // ticked writes only those (owner, 12 Nov 2026: "fiyatsa sadece fiyat, stoksa stok, ikisi ise ikisi"): the focused
    // path matches every Trendyol variant to the panel the way the full path does and touches nothing else, so it builds
    // no category context and reads no Trendyol reference. Trendyol only; the other modes are unchanged.
    public static bool FocusedPriceStock(string? platformCode, bool existingOnly, bool singleLookup, bool newOnly, bool mappingOnly, bool optionsOnly, bool updateExistingProducts, bool updatePrices, bool updateStock) =>
        string.Equals(platformCode, "TRENDYOL", StringComparison.OrdinalIgnoreCase)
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

public sealed record StockProjectionChange(Guid VariantId, long ProjectionVersion, string SourceEventId);
public sealed record StockProjectionTarget(Guid ConnectionId, Guid VariantId, string SourceEventId, string DedupKey);

public enum StockProjectionDispatchDecision { Skip, HoldForPricePolicy, Dispatch }

public static class StockProjectionOutboxPolicy
{
    public static string DedupKey(Guid connectionId, Guid variantId, long projectionVersion) =>
        $"stock-projection:{connectionId:N}:{variantId:N}:v{projectionVersion}";

    // A stock change reaches every connection that sells the variant (an ACTIVE offer), not only the
    // connection whose order caused it; a manual adjustment or a return restock has no connection of
    // its own. The dispatch sends the current projection, so the latest version per variant is enough.
    public static IReadOnlyList<StockProjectionTarget> FanOut(IEnumerable<StockProjectionChange> changes, IEnumerable<(Guid ConnectionId, Guid VariantId)> activeOffers)
    {
        ArgumentNullException.ThrowIfNull(changes);
        ArgumentNullException.ThrowIfNull(activeOffers);
        var latest = changes
            .GroupBy(change => change.VariantId)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(change => change.ProjectionVersion).First());
        return activeOffers
            .Distinct()
            .Where(offer => latest.ContainsKey(offer.VariantId))
            .OrderBy(offer => offer.ConnectionId)
            .ThenBy(offer => offer.VariantId)
            .Select(offer =>
            {
                var change = latest[offer.VariantId];
                return new StockProjectionTarget(offer.ConnectionId, offer.VariantId, change.SourceEventId, DedupKey(offer.ConnectionId, offer.VariantId, change.ProjectionVersion));
            })
            .ToList();
    }

    // Build outcomes meaning there is nothing to send for this variant on this connection (already
    // sent, not live there, or an offer the user must fix): the dispatch is finished, and a reconcile
    // scan moves on to the next candidate instead of stopping.
    public static bool IsSettledBuildFailure(string? code) =>
        code is "NO_EXTERNAL_CHANGES" or "LIVE_OFFER_REQUIRED" or "CHANNEL_OFFER_INVALID";

    // Every automatic price-and-stock request carries the price as well, so a stock dispatch needs
    // both write policies. With the price policy off the stock is held (and reported) instead of
    // being sent with a price the seller may be managing on the marketplace.
    public static StockProjectionDispatchDecision Decide(bool stockWriteEnabled, bool priceWriteEnabled) =>
        !stockWriteEnabled ? StockProjectionDispatchDecision.Skip
        : !priceWriteEnabled ? StockProjectionDispatchDecision.HoldForPricePolicy
        : StockProjectionDispatchDecision.Dispatch;

    // A price edit of an offer queues the same dispatch as a stock change; its key is the offer's price version, so a
    // later stock change of the variant (its own projection version) never takes the place of the price edit.
    // offerVersion: a save of the offer that changed no price (its safety stock, its status) is a change of its own, so
    // the key names the offer's version too and a new save is never taken for an earlier dispatch of the same price.
    public static string PriceChangeDedupKey(Guid connectionId, Guid variantId, long priceVersion, long? offerVersion = null) =>
        offerVersion is { } version ? $"price-change:{connectionId:N}:{variantId:N}:p{priceVersion}:v{version}" : $"price-change:{connectionId:N}:{variantId:N}:p{priceVersion}";

    // IND-001: the dispatch a poll queues when its superseded answer moved a mark back (PriceInventorySendPolicy.
    // NeedsCompensation). One per polled job and variant: a poll run again (a retry after its save) finds the key taken.
    public const string SupersededSourcePrefix = "superseded:";

    public static string SupersededDedupKey(Guid connectionId, Guid variantId, Guid polledJobId) =>
        $"stock-superseded:{connectionId:N}:{variantId:N}:j{polledJobId:N}";

    public static string SupersededSourceEvent(Guid polledJobId) => $"{SupersededSourcePrefix}{polledJobId:N}";
}

// Owner decision A (30 Oct 2026): an automatic price/stock send needs the connection's master switch and both
// automatic write policies (PRICE_WRITE and STOCK_WRITE). While any of them is off no dispatch, reconcile or push job
// is created at all. A policy row that does not exist counts as off: a gate is opened only by a switch someone set.
public static class AutomaticPriceStockWriteGate
{
    public static bool IsOpen(bool masterSwitchOn, bool? priceWriteEnabled, bool? stockWriteEnabled) =>
        masterSwitchOn && priceWriteEnabled == true && stockWriteEnabled == true;

    // Owner decision B: whatever changed while the gate was closed is never sent. When it opens, every offer of the
    // connection is marked as sent at its current values, so only the changes made after enabling go out.
    public static bool Opens(bool wasOpen, bool isOpen) => !wasOpen && isOpen;

    public const string BaselineWarning = "Kapalıyken yapılan değişiklikler pazaryerine gönderilmedi. Açmadan önce pazaryerlerindeki stok ve fiyatları güncellemenizi öneririz.";
}

public enum PanelPriceStockSendDecision { Allowed, GlobalWritesOff, ConnectionWritesOff }

// Owner, 9 Nov 2026: a price/stock send the owner starts on a product (Platformlarda Güncelle, Hızlı Güncelle) is a
// manual write, not an automatic one. It needs only the general external-write gate (the server's switch and the
// connection's "Dış Yazma Ana Anahtarı"); the automatic price/stock policies (PRICE_WRITE, STOCK_WRITE, "Otomatik Dış
// Yazmalar") govern only what the system sends on its own and stay closed by the owner's choice. The job carries
// Manual, so the worker asks no automatic policy either (PriceInventoryOutboxPolicy.RequiredWritePolicies).
public static class PanelPriceStockSendPolicy
{
    public const string BlockedCode = "EXTERNAL_WRITES_DISABLED";

    public static PanelPriceStockSendDecision Decide(bool globalWritesEnabled, bool connectionWritesEnabled) =>
        !globalWritesEnabled ? PanelPriceStockSendDecision.GlobalWritesOff
        : !connectionWritesEnabled ? PanelPriceStockSendDecision.ConnectionWritesOff
        : PanelPriceStockSendDecision.Allowed;

    // Names the switch that blocks and where it is turned on; never the automatic switch, which a manual send ignores.
    public static string Message(PanelPriceStockSendDecision decision, string? connectionName) => decision switch
    {
        PanelPriceStockSendDecision.GlobalWritesOff => "Sunucudaki genel dış yazma anahtarı (FeatureFlags:ExternalWrites) kapalı; elle başlatılan fiyat-stok gönderimi de yapılamaz. Bu anahtar sunucu ayarlarından açılır.",
        PanelPriceStockSendDecision.ConnectionWritesOff => $"{(string.IsNullOrWhiteSpace(connectionName) ? "Bu" : connectionName.Trim())} bağlantısında Dış Yazma Ana Anahtarı kapalı. Entegrasyonlar sayfasında bağlantının Yönet penceresindeki Pazaryerine Yazma sekmesinden açılır; otomatik fiyat-stok yazması kapalı kalabilir.",
        _ => string.Empty
    };
}

public enum OrderFreshnessDecision { Send, SendAfterTimeout, Wait }

// Owner decision C: the panel is the absolute stock master and every marketplace takes absolute numbers. A stock change
// made in the panel while an order of the connection is not read yet would overwrite the marketplace (which already
// took the order off) with a number that still counts the ordered unit. So an automatic send to a connection waits until
// an order read of that connection started after the change has finished: the order is taken off the panel first and
// the number sent already lacks it (panel 10, order on the marketplace, user sets 15, the read takes 1 off: 14 is sent).
// The wait is bounded; a connection whose order read is late or failing is sent to after the bound.
// Webhook first: a connection whose order notifications are healthy brings an order into the panel through its
// notification within seconds, while its scheduled read is only an eight-minute safety net. For it the change is
// covered once the notifications have had time to arrive (WebhookDeliveryGrace) and every notification received so far
// has been ingested; the scheduled read still covers it too, whichever comes first.
// Residual window: an order placed on the marketplace after that read started and before the send arrives is not in the
// sent number. The marketplace already took it off its own stock, so it shows one unit too many until the next read
// (or its notification) takes it off the panel and the following send corrects it (one order-read interval, 2-3
// minutes; seconds with webhooks).
public static class OrderFreshnessGatePolicy
{
    public const string OrderReadCursor = "ORDERS_HOT";
    public static readonly TimeSpan DefaultMaxWait = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan RecheckDelay = TimeSpan.FromSeconds(30);
    // How long a marketplace takes to notify an order: measured on 30 Oct 2026 over the week's 32 Trendyol orders that
    // came by notification, order placed to order in the panel was 33 s at the median, 84 s at p90 and 97 s at most
    // (Hepsiburada: 2 s). Ingesting a received notification took 0.4 s at the median and 8 s at p95.
    public static readonly TimeSpan WebhookDeliveryGrace = TimeSpan.FromMinutes(2);
    public const string WaitCode = "ORDER_READ_PENDING";
    public const string WaitMessage = "Değişiklikten sonra başlayan sipariş okuması bekleniyor; araya düşen sipariş önce stoktan düşülecek, sonra gönderilecek.";

    // An order read that started at or after the change and has finished successfully.
    public static bool OrdersReadAfter(DateTimeOffset changedAt, DateTimeOffset? lastAttemptAt, DateTimeOffset? lastSuccessAt) =>
        lastAttemptAt is { } attempt && attempt >= changedAt && lastSuccessAt is { } success && success >= attempt;

    // With healthy notifications, an order placed before the change has been notified once the grace has passed, and
    // it is in the panel once no received notification still waits to be ingested.
    public static bool NotificationsCover(DateTimeOffset changedAt, DateTimeOffset now, bool webhookHealthy, bool notificationsPending) =>
        webhookHealthy && !notificationsPending && now - changedAt >= WebhookDeliveryGrace;

    // Whether the notification rule can apply yet: before the grace has passed only the order read can satisfy the gate,
    // so the webhook state need not be looked up.
    public static bool NotificationGraceElapsed(DateTimeOffset? changedAt, DateTimeOffset now) =>
        changedAt is { } changed && now - changed >= WebhookDeliveryGrace;

    public static OrderFreshnessDecision Decide(bool readsOrders, DateTimeOffset? changedAt, DateTimeOffset? lastAttemptAt, DateTimeOffset? lastSuccessAt, DateTimeOffset now, TimeSpan maxWait,
        bool webhookHealthy = false, bool notificationsPending = false)
    {
        if (!readsOrders || changedAt is not { } changed) return OrderFreshnessDecision.Send;
        if (OrdersReadAfter(changed, lastAttemptAt, lastSuccessAt)) return OrderFreshnessDecision.Send;
        if (NotificationsCover(changed, now, webhookHealthy, notificationsPending)) return OrderFreshnessDecision.Send;
        return now - changed >= maxWait ? OrderFreshnessDecision.SendAfterTimeout : OrderFreshnessDecision.Wait;
    }
}

public static class PriceInventoryOutboxPolicy
{
    // A price-and-stock request writes both values on every marketplace (Trendyol's included), so an
    // automatic send needs both write policies; a send started from the panel is guarded by the
    // connection switch alone, except on PTT AVM, whose manual sends have their own MANUAL_WRITE switch.
    public static IReadOnlyList<string> RequiredWritePolicies(bool manual, string? platformCode = null) =>
        !manual ? [MarketplaceExternalWritePolicies.Price, MarketplaceExternalWritePolicies.Stock]
        : PttAvmManualWritePolicy.Applies(platformCode) ? [MarketplaceExternalWritePolicies.Manual]
        : [];

    public static bool IsCurrent(PriceInventoryPushLine line, long projectionVersion, long priceVersion) =>
        line.ProjectionVersion == projectionVersion && line.PriceVersion == priceVersion;

    public static string DedupKey(Guid connectionId, IEnumerable<PriceInventoryPushLine> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);

        var revision = string.Join("\n", lines
            .OrderBy(line => line.OfferId)
            .ThenBy(line => line.VariantId)
            .Select(line => string.Join('|',
                line.VariantId.ToString("N"),
                line.OfferId.ToString("N"),
                line.Barcode,
                line.Quantity.ToString("0.####", CultureInfo.InvariantCulture),
                line.ListPrice.ToString("0.####", CultureInfo.InvariantCulture),
                line.SalePrice.ToString("0.####", CultureInfo.InvariantCulture),
                line.Currency,
                line.ProjectionVersion.ToString(CultureInfo.InvariantCulture),
                line.PriceVersion.ToString(CultureInfo.InvariantCulture),
                line.PriceHash)));
        var revisionHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(revision)));
        return $"price-inventory:{connectionId:N}:revision:{revisionHash}";
    }

    // Q-1/K-1: a job queued, running or succeeded still stands for its values, so the same values are not
    // queued again. A job that ended without getting them through (blocked, dead, cancelled, manual review)
    // gives up its dedup key ("...:retired:{id}") so they can be sent again; before, it kept the key until
    // retention removed it, and the reconcile scan and the panel's send took it as already sent.
    public static bool HoldsDedupKey(JobStatus status) =>
        status is JobStatus.Pending or JobStatus.Leased or JobStatus.RetryScheduled or JobStatus.Succeeded;

    // A send-log row of another job for an offer a new send carries: the code it went to, when it went, which fields it carried
    // and what came of it.
    public sealed record OtherSendRow(Guid OfferId, string Barcode, DateTimeOffset At, bool CarriedQuantity, bool CarriedPrice, string Result);

    // Second review of 7 Dec 2026: a job that succeeded under the values' key stands for them only while the marketplace may
    // still hold them. The key names the values, not what the marketplace was told in between: a safety stock edit and back
    // (3, 4, 3 at one stock version) or any other round trip builds the first key again, and its old success kept it, so the
    // marketplace kept the middle value (4 while the panel said 3: overselling). A line is built again only when its mark
    // says its values are not on the marketplace, so the success no longer stands once another job sent the same offer and
    // code a field the line carries after it went (any result but a refusal: the marketplace may hold that value). A send
    // to another code (a barcode changed and back) leaves this code's listing as the success left it: it still stands.
    // No loop: the new send succeeds under the key, and stands until yet another job sends the offer after it.
    // ownUnsent (8 Dec 2026): the job's own rows for a part it never got through although it succeeded, a send cut off
    // part-way (PRICE_INVENTORY_LINES_NOT_SENT: a line not sent at all, or its stock not sent after its price was written).
    // The success says nothing of that part, so it does not stand for a new line carrying it: the same values go again, as
    // the job's note promises, instead of waiting for a new value or the hourly or nightly read.
    // Review of 8 Dec 2026: an automatic send (automaticNow set) gives that key up only once the job ended an hour ago
    // (AutomaticResendAfter, the rule of every failure that does not pass): a lasting failure (Shopify writing the price and
    // never the stock) costs one job an hour, not one every 15-minute scan; a rate-limit cut goes again an hour later. The
    // owner's own send (automaticNow null) goes at once: pressing the button is his decision.
    public static bool SucceededSendStillStands(DateTimeOffset wentAt, IEnumerable<OtherSendRow> otherRows, IReadOnlyList<PriceInventoryPushLine> lines, IEnumerable<OwnUnsentRow>? ownUnsent = null,
        DateTimeOffset? completedAt = null, DateTimeOffset? automaticNow = null)
    {
        ArgumentNullException.ThrowIfNull(otherRows);
        ArgumentNullException.ThrowIfNull(lines);
        var rows = otherRows.ToList();
        var unsentWaits = automaticNow is { } now && completedAt is { } ended && now - ended < AutomaticResendAfter;
        var unsent = unsentWaits ? [] : ownUnsent?.ToList() ?? [];
        if (lines.Any(line => unsent.Any(row => row.OfferId == line.OfferId && string.Equals(row.Barcode, line.Barcode, StringComparison.Ordinal)
                && (row.QuantityUnsent && !line.QuantityOmitted || row.PriceUnsent && !line.PriceOmitted))))
            return false;
        return !lines.Any(line => rows.Any(row => row.OfferId == line.OfferId && string.Equals(row.Barcode, line.Barcode, StringComparison.Ordinal) && row.At > wentAt
            && (row.CarriedQuantity && !line.QuantityOmitted || row.CarriedPrice && !line.PriceOmitted)
            && !string.Equals(row.Result, PriceStockSendResults.Rejected, StringComparison.Ordinal)));
    }

    // A row of the succeeded job itself for a line part it never sent: the stock, the price or both.
    public sealed record OwnUnsentRow(Guid OfferId, string Barcode, bool QuantityUnsent, bool PriceUnsent);

    public const string RetiredMarker = ":retired:";

    public static string RetiredDedupKey(string dedup, Guid jobId) => $"{dedup}{RetiredMarker}{jobId:N}";

    // IND-001 (reviews of 7 Dec 2026): the send a poll's follow-up dispatch queues carries values a job may already have sent and
    // succeeded with BEFORE the stale answer came (the newer send confirmed first); that job's key would swallow the follow-up
    // and nothing would go. So the follow-up gets a key of its own, named after the polled job ({values}:superseded:{job}),
    // and DecideFollowUp looks at every job of the same values (the values' own key and the other follow-ups of them).
    public const string SupersededMarker = ":superseded:";

    public static string SupersededSendDedupKey(string dedup, Guid polledJobId) => $"{dedup}{SupersededMarker}{polledJobId:N}";

    // A job of the follow-up's values. SubmittedAt: when its request went (its first send-log row), null while it has not gone.
    // CarriesEveryField: its lines carry every field the follow-up's lines carry (a price-only job of the same values does not
    // carry the stock, and its rebuild at SUBMIT would end superseded; nor does a line whose price Trendyol refused carry the
    // stock of a stock-only follow-up: CarriesEveryField).
    // IsFollowUp: the job is another follow-up of the same values (its key carries SupersededMarker).
    public sealed record FollowUpHolder(JobStatus Status, string? LastErrorCode, DateTimeOffset? CompletedAt, DateTimeOffset? SubmittedAt, bool CarriesEveryField, bool IsFollowUp = false);

    public enum FollowUpSendDecision { Send, Absorbed, Withheld }

    // Whether a job's lines (held) carry every field the given lines carry, for the same offer and barcode (a price-only job of
    // the same values does not carry the stock). priceRefusedOffers: the offers of the job's lines Trendyol refused for their
    // price alone (TrendyolPriceRefusal; it wrote that line's stock neither). Such a line carried no stock the marketplace
    // judged, so it does not carry the stock of a line that now goes without the price (owner decision of 27 Nov 2026: the
    // stock still goes; review of 7 Dec 2026, YAZMA-B: the same values' key held the stock-only send back for good). A line
    // that carries the price again is carried as before: the refused price is not sent again by the automatic send.
    // Bound (deterministic refusals): such a job gives its key up once, for one request of the same values without the
    // refused prices. In a batch whose other lines were refused for other reasons those lines go again in that request; if
    // it is only partly taken, the still-refused lines go once more under a new key of the smaller batch (the batch-key rule
    // every partly refused batch has), so at most two extra requests carry a refused line, then its own refusal holds it.
    public static bool CarriesEveryField(IReadOnlyList<PriceInventoryPushLine> held, IReadOnlyCollection<Guid> priceRefusedOffers, IReadOnlyList<PriceInventoryPushLine> lines)
    {
        ArgumentNullException.ThrowIfNull(held);
        ArgumentNullException.ThrowIfNull(priceRefusedOffers);
        ArgumentNullException.ThrowIfNull(lines);
        return lines.All(line => held.Any(other => other.OfferId == line.OfferId && string.Equals(other.Barcode, line.Barcode, StringComparison.Ordinal)
            && (line.QuantityOmitted || !other.QuantityOmitted && !(line.PriceOmitted && !other.PriceOmitted && priceRefusedOffers.Contains(other.OfferId)))
            && (line.PriceOmitted || !other.PriceOmitted)));
    }

    // Review of YAZMA-B (7 Dec 2026): a failed job whose key the automatic send would take over because it carried no field of
    // the new send (a price-refused line beside a stock-only send) does not give it up while a follow-up of the same values
    // ({values}:superseded:{job}) carrying every field stands for them: queued or running (the same request would go twice), or
    // refused by the marketplace (those very values would go once more). A follow-up that succeeded does not stand: the line is
    // built again only when its mark says the values are not on the marketplace (a safety stock edit and back, second review
    // of 7 Dec 2026), and then they must go.
    public static bool FollowUpStandsForTheValues(IEnumerable<FollowUpHolder> followUps)
    {
        ArgumentNullException.ThrowIfNull(followUps);
        return followUps.Any(followUp => followUp.CarriesEveryField
            && (followUp.Status is JobStatus.Pending or JobStatus.Leased or JobStatus.RetryScheduled || !HoldsDedupKey(followUp.Status) && RefusedValues(followUp.LastErrorCode)));
    }

    // Absorbed: a job of the same values carrying every field went after the stale answer (its request was submitted at or
    // after it; the completion time is written later and says nothing of when it went), or is queued and has not gone yet.
    // Withheld: a job of the same values carrying every field the follow-up carries ended without getting them through and
    // the automatic send's own rule does not send them again yet (the marketplace refused these very values; any other
    // failure for an hour: AutomaticSendMayRetire). A job that left a field out says nothing of that field (a refused
    // price-only job does not hold back the stock; review of 7 Dec 2026). Another follow-up withholds only when the marketplace
    // refused the values: its other failures are seen by nobody once the hour passes (the catch-up scan looks at the values'
    // own key), so they do not hold a new stale answer's follow-up back. Send otherwise.
    public static FollowUpSendDecision DecideFollowUp(IEnumerable<FollowUpHolder> holders, DateTimeOffset staleAnswerAt, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(holders);
        var withheld = false;
        foreach (var holder in holders)
        {
            if (!HoldsDedupKey(holder.Status))
            {
                if (holder.CarriesEveryField)
                    withheld |= holder.IsFollowUp ? RefusedValues(holder.LastErrorCode) : !AutomaticSendMayRetire(holder.Status, holder.LastErrorCode, holder.CompletedAt, now);
                continue;
            }
            if (!holder.CarriesEveryField) continue;
            if (holder.SubmittedAt is { } submitted ? submitted >= staleAnswerAt : holder.Status != JobStatus.Succeeded) return FollowUpSendDecision.Absorbed;
        }
        return withheld ? FollowUpSendDecision.Withheld : FollowUpSendDecision.Send;
    }

    // Codes of a job that stopped before its request: the automatic send checks the same switches first.
    private static readonly string[] PreSendStopCodes = ["EXTERNAL_WRITES_DISABLED", "EXTERNAL_WRITE_POLICY_DISABLED", "CONNECTION_NOT_FOUND"];

    // The marketplace answered and refused these very values; sent again they would be refused again.
    private static readonly string[] RefusedValueCodes = ["PRICE_INVENTORY_REJECTED", "PRICE_INVENTORY_PARTIAL_FAILURE"];

    public static bool RefusedValues(string? lastErrorCode) => RefusedValueCodes.Contains(lastErrorCode, StringComparer.Ordinal);

    public static readonly TimeSpan AutomaticResendAfter = TimeSpan.FromHours(1);

    // The automatic send (a stock dispatch, the reconcile scan every 15 minutes) retires a failed job of the
    // same values on its own terms: at once when the job stopped before its request (a cancelled job, a
    // switch or policy that was off), an hour after it ended otherwise, so a failure that has not cleared
    // (an expired key, an outage) costs one job an hour instead of one every scan; never when the
    // marketplace refused the values, which wait for a new value or the panel's send.
    public static bool AutomaticSendMayRetire(JobStatus status, string? lastErrorCode, DateTimeOffset? completedAt, DateTimeOffset now)
    {
        if (HoldsDedupKey(status)) return false;
        if (status == JobStatus.Cancelled || status == JobStatus.Blocked && PreSendStopCodes.Contains(lastErrorCode, StringComparer.Ordinal)) return true;
        if (RefusedValueCodes.Contains(lastErrorCode, StringComparer.Ordinal)) return false;
        return completedAt is null || now - completedAt.Value >= AutomaticResendAfter;
    }
}

// LastProbedAt is the last read that succeeded (the next read starts there); LastRejectedAt the last 400/404, which only
// spaces the next try. ConsecutiveRejections counts the 400/404 answers since the last successful read (IND-005). Stored only when not 0, so a storefront with no refusal keeps the JSON it had.
public sealed record TrendyolStorefrontActivity(DateTimeOffset? LastOrderAt, DateTimeOffset? LastProbedAt, DateTimeOffset? PausedUntil = null, DateTimeOffset? LastRejectedAt = null, [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] int ConsecutiveRejections = 0)
{
    public DateTimeOffset? LastTriedAt => LastRejectedAt is { } rejected && (LastProbedAt is not { } probed || rejected > probed) ? rejected : LastProbedAt;
}

// Trendyol serves international orders under separate storefront headers, and every stream
// request is spaced five seconds apart. Order reads therefore visit Türkiye and the storefronts
// that had an order in the last 90 days; each other storefront is probed now and then (one per
// run) over the time since its last probe, so a storefront that starts selling becomes active.
public static class TrendyolStorefrontPolicy
{
    public const string CursorResource = "TRENDYOL_STOREFRONTS";
    public const string Home = "TR";
    // Storefronts in Trendyol's published list, plus AZ: Trendyol lists it among the micro-export country codes (offline
    // docs, "Mikro ihracat siparişleri için ülke kodu bilgileri") and the owner counts it as a cross-border storefront
    // (SA, AZ, BG, RO, GR, AE), so it is probed like the others. QA, OM and BH are read only once they have orders.
    public static readonly string[] Listed = ["TR", "DE", "SA", "AE", "GR", "SK", "RO", "CZ", "BG", "KW", "AZ"];
    public static readonly TimeSpan ActiveFor = TimeSpan.FromDays(90);
    public static readonly TimeSpan ListedProbeInterval = TimeSpan.FromHours(6);
    public static readonly TimeSpan UnlistedProbeInterval = TimeSpan.FromHours(24);
    public static readonly TimeSpan UnlistedRejectionPause = TimeSpan.FromDays(30);
    public static readonly TimeSpan MaximumProbeWindow = TimeSpan.FromDays(14);

    public static bool IsListed(string code) => Listed.Contains(code, StringComparer.OrdinalIgnoreCase);

    // Storefronts read regularly (new-order runs: Hot every run, the rest by DueQuiet): Türkiye and those with an
    // order in the last 90 days.
    public static IReadOnlyList<string> Active(IReadOnlyList<string> codes, IReadOnlyDictionary<string, TrendyolStorefrontActivity> activity, DateTimeOffset now) =>
        codes.Where(code => string.Equals(code, Home, StringComparison.OrdinalIgnoreCase)
            || activity.TryGetValue(code, out var seen)
                && seen.LastOrderAt is { } lastOrder && now - lastOrder <= ActiveFor
                && !(seen.PausedUntil > now))
            .ToArray();

    // Every stream request waits for a token of the foreground order quota (one per 6 s after the first two), and
    // a new-order read holds the connection's orders lock throughout: reading all seven live storefronts on every
    // run kept the lock ~30 s for nothing but token waits, and the webhooks waited behind it (audit 2026-10-24 Q2).
    // A run therefore reads Türkiye and the storefronts that sold in the last day; an active storefront quiet for a
    // day is read on its own, over the time since its last read, at most QuietReadsPerRun per run and each at most
    // every QuietReadInterval. With six quiet storefronts and a run every few minutes that is about hourly; webhooks
    // still deliver their orders at once and the 1-day reconciliation reads every active storefront.
    public static readonly TimeSpan HotFor = TimeSpan.FromDays(1);
    public static readonly TimeSpan QuietReadInterval = TimeSpan.FromMinutes(30);
    public const int QuietReadsPerRun = 1;

    // Storefronts read on every new-order run: Türkiye and the active ones with an order in the last day.
    public static IReadOnlyList<string> Hot(IReadOnlyList<string> codes, IReadOnlyDictionary<string, TrendyolStorefrontActivity> activity, DateTimeOffset now) =>
        Active(codes, activity, now)
            .Where(code => string.Equals(code, Home, StringComparison.OrdinalIgnoreCase)
                || activity.TryGetValue(code, out var seen) && seen.LastOrderAt is { } lastOrder && now - lastOrder <= HotFor)
            .ToArray();

    // The active storefronts outside Hot whose last read is due, longest overdue first, at most QuietReadsPerRun.
    public static IReadOnlyList<string> DueQuiet(IReadOnlyList<string> codes, IReadOnlyDictionary<string, TrendyolStorefrontActivity> activity, DateTimeOffset now)
    {
        var hot = Hot(codes, activity, now);
        return Active(codes, activity, now)
            .Where(code => !hot.Contains(code, StringComparer.OrdinalIgnoreCase))
            .Select(code => (Code: code, Seen: activity.GetValueOrDefault(code)))
            .Where(item => item.Seen?.LastTriedAt is not { } read || now - read >= QuietReadInterval)
            .OrderBy(item => item.Seen?.LastTriedAt ?? DateTimeOffset.MinValue)
            .Select(item => item.Code)
            .Take(QuietReadsPerRun)
            .ToArray();
    }

    // Storefronts read by a full scan: every storefront except those paused after a rejection.
    public static IReadOnlyList<string> Readable(IReadOnlyList<string> codes, IReadOnlyDictionary<string, TrendyolStorefrontActivity> activity, DateTimeOffset now) =>
        codes.Where(code => string.Equals(code, Home, StringComparison.OrdinalIgnoreCase)
            || !(activity.TryGetValue(code, out var seen) && seen.PausedUntil > now))
            .ToArray();

    // The inactive storefront whose probe is longest overdue, or none.
    public static string? NextProbe(IReadOnlyList<string> codes, IReadOnlyDictionary<string, TrendyolStorefrontActivity> activity, DateTimeOffset now)
    {
        var active = Active(codes, activity, now);
        return codes
            .Where(code => !active.Contains(code, StringComparer.OrdinalIgnoreCase))
            .Select(code => (Code: code, Seen: activity.GetValueOrDefault(code)))
            .Where(item => !(item.Seen?.PausedUntil > now)
                && (item.Seen?.LastTriedAt is not { } probed
                    || now - probed >= (IsListed(item.Code) ? ListedProbeInterval : UnlistedProbeInterval)))
            .OrderBy(item => item.Seen?.LastTriedAt ?? DateTimeOffset.MinValue)
            .Select(item => item.Code)
            .FirstOrDefault();
    }

    // A probe reads the time since the storefront's last probe, at most one stream window.
    public static DateTimeOffset ProbeStart(TrendyolStorefrontActivity? seen, DateTimeOffset now, TimeSpan overlap)
    {
        var oldest = now - MaximumProbeWindow;
        var start = (seen?.LastProbedAt ?? oldest) - overlap;
        return start < oldest ? oldest : start;
    }

    public static TrendyolStorefrontActivity Read(TrendyolStorefrontActivity? seen, DateTimeOffset now, bool receivedOrders) =>
        new(receivedOrders ? now : seen?.LastOrderAt, now, null);

    // A storefront the seller does not have answers 400/404. Listed ones are simply tried again later; unlisted ones are
    // left alone for 30 days. The last successful read stays: a 400/404 that passes is
    // followed by a read from that read on, so the time between is not skipped. Before 6 Nov 2026 the rejection moved
    // LastProbedAt to now and the next read of a quiet storefront started there.
    public static TrendyolStorefrontActivity Rejected(string code, TrendyolStorefrontActivity? seen, DateTimeOffset now) =>
        new(seen?.LastOrderAt, seen?.LastProbedAt, IsListed(code) ? null : now + UnlistedRejectionPause, now, (seen?.ConsecutiveRejections ?? 0) + 1);

    // IND-005 (audit 6 Dec 2026): in a new-order run a 400/404 of a storefront that never sold (or not in the last 90 days)
    // is the storefront the seller does not have, and the run goes on without it as before. A storefront that sold in the
    // last 90 days refusing once is taken as passing: the run is retried and its window is not counted as read; only
    // after RejectionsBeforeSkip refusals in a row is it skipped like an absent one. `rejected` is the activity after
    // Rejected (its count already includes this refusal).
    public const int RejectionsBeforeSkip = 3;

    public static bool SkipsRejectedStorefront(TrendyolStorefrontActivity rejected, DateTimeOffset now) =>
        rejected.LastOrderAt is not { } lastOrder || now - lastOrder > ActiveFor || rejected.ConsecutiveRejections >= RejectionsBeforeSkip;
}

// Where a targeted Trendyol read looks. Order V2 keeps one month of packages and takes at most
// two weeks per request; the order stream keeps three months and filters by last change.
public sealed record TrendyolPackageRef(string ExternalPackageId, DateTimeOffset OrderedAt, string? StoreFrontCode);

public static class TrendyolLookupPolicy
{
    public const string HomeStoreFront = "TR";
    public const int PackageBatchSize = 50;
    public static readonly TimeSpan V2History = TimeSpan.FromDays(30);
    public static readonly TimeSpan V2MaximumSpan = TimeSpan.FromDays(14);
    public static readonly TimeSpan StreamMargin = TimeSpan.FromDays(6);

    // A known order is read from its own storefront; an unknown one from every storefront, Türkiye first.
    public static IReadOnlyList<string> Storefronts(OrderLookupHint? hint, IReadOnlyList<string> codes) =>
        hint?.StoreFrontCode is { Length: > 0 } code ? [code.Trim().ToUpperInvariant()] : codes;

    // The last two weeks for an unknown or recent order, the two weeks from its order date for a
    // two-to-four-week-old order, and no V2 read at all for an order older than a month.
    public static (DateTimeOffset Start, DateTimeOffset End)? V2Window(OrderLookupHint? hint, DateTimeOffset now)
    {
        if (hint?.OrderedAt is not { } orderedAt || orderedAt >= now - V2MaximumSpan) return (now - V2MaximumSpan, now);
        var oldest = now - V2History;
        if (orderedAt < oldest) return null;
        var start = orderedAt.AddDays(-1);
        if (start < oldest) start = oldest;
        var end = start + V2MaximumSpan;
        return (start, end > now ? now : end);
    }

    // Packages read together by Order V2: one storefront, at most 50 IDs, and order dates one
    // request window covers (any dates within the last two weeks, otherwise a 13-day span).
    public static IReadOnlyList<(IReadOnlyList<string> PackageIds, OrderLookupHint Hint)> PackageBatches(IEnumerable<TrendyolPackageRef> packages, DateTimeOffset now)
    {
        var batches = new List<(IReadOnlyList<string>, OrderLookupHint)>();
        foreach (var storefront in packages.GroupBy(package => package.StoreFrontCode?.Trim().ToUpperInvariant()))
        {
            var batch = new List<TrendyolPackageRef>();
            void Flush()
            {
                if (batch.Count == 0) return;
                batches.Add((batch.Select(package => package.ExternalPackageId).ToArray(), new OrderLookupHint(batch[0].OrderedAt, null, storefront.Key)));
                batch = [];
            }
            foreach (var package in storefront.OrderBy(package => package.OrderedAt))
            {
                var fits = batch.Count == 0
                    || batch.Count < PackageBatchSize
                        && (batch[0].OrderedAt >= now - V2MaximumSpan || package.OrderedAt - batch[0].OrderedAt <= V2MaximumSpan - TimeSpan.FromDays(1));
                if (!fits) Flush();
                batch.Add(package);
            }
            Flush();
        }
        return batches;
    }

    // A known order V2 cannot serve is read from the stream six days either side of its last
    // recorded change; an order whose last change is older than the stream keeps is not read.
    public static (DateTimeOffset Start, DateTimeOffset End)? StreamWindow(OrderLookupHint? hint, DateTimeOffset now)
    {
        if ((hint?.LastModifiedAt ?? hint?.OrderedAt) is not { } anchor) return null;
        var oldest = now.AddMonths(-TrendyolOrderHistoryPolicy.StreamInitialLookbackMonths);
        if (anchor < oldest || anchor > now) return anchor > now ? (now - StreamMargin, now) : null;
        var start = anchor - StreamMargin;
        var end = anchor + StreamMargin;
        return (start < oldest ? oldest : start, end > now ? now : end);
    }
}

// While a marketplace's order notifications arrive, polling is only the safety net and runs every
// eight minutes instead of three. A notification path is unhealthy once an order polling brought has
// waited two minutes without any notification since (so a missed order is noticed within ten
// minutes), or when polling found two orders the notifications had missed within a day; polling then
// returns to its own cadence.
public static class WebhookPollingPolicy
{
    public const string HealthCursorResource = "WEBHOOK_HEALTH";
    public static readonly TimeSpan SilenceLimit = TimeSpan.FromHours(6);
    public static readonly TimeSpan GapWindow = TimeSpan.FromHours(24);
    public static readonly TimeSpan RegistrationGrace = TimeSpan.FromMinutes(10);
    public const int GapLimit = 2;
    // A change whose notification never came is still read within eight minutes.
    public const int SafetyNetSeconds = 480;

    // Trendyol and Shopify order reads return every change by its last-modified time, cancellations
    // included, so with notifications their open-order scan only has to run hourly. Hepsiburada's
    // cancellations and package changes are read by its open-order scan alone, which keeps its cadence.
    public static int? StretchedIntervalSeconds(string? platformCode, string resourceType) => resourceType switch
    {
        "ORDERS" => SafetyNetSeconds,
        "ORDER_RECOVERY" => 3600,
        "ORDER_LIFECYCLE" when !string.Equals(platformCode, "HEPSIBURADA", StringComparison.OrdinalIgnoreCase) => 3600,
        _ => null
    };

    // Where a connection's new orders come from, as the price/stock monitor shows it: notifications (the scheduled read
    // is a safety net), the scheduled read because the notifications are not healthy (it runs at its own short
    // cadence again), or the scheduled read alone (no notifications set up).
    public const string OrderSourceWebhook = "WEBHOOK";
    public const string OrderSourceWebhookFallback = "WEBHOOK_FALLBACK";
    public const string OrderSourcePolling = "POLLING";

    public static string OrderSource(bool hasSubscription, bool healthy) =>
        !hasSubscription ? OrderSourcePolling : healthy ? OrderSourceWebhook : OrderSourceWebhookFallback;

    // The cadence the scheduler actually reads new orders at: the policy's, stretched to the safety net while the
    // notifications are healthy.
    public static int EffectiveOrderIntervalSeconds(string? platformCode, int policyIntervalSeconds, bool healthy) =>
        healthy && StretchedIntervalSeconds(platformCode, "ORDERS") is { } stretched ? Math.Max(policyIntervalSeconds, stretched) : policyIntervalSeconds;

    // Silence alone says nothing: a store without orders has a quiet webhook, not a broken one. An order the
    // panel has held for a while with no notification since shows that orders come and notifications do not;
    // the next notification makes the webhook healthy again at once.
    public static bool IsHealthy(DateTimeOffset? lastReceivedAt, DateTimeOffset? registeredAt, IEnumerable<DateTimeOffset> gaps, DateTimeOffset now, bool unnotifiedOrder = false)
    {
        var lastSign = lastReceivedAt ?? registeredAt;
        if (lastSign is null || unnotifiedOrder) return false;
        return gaps.Count(gap => now - gap <= GapWindow) < GapLimit;
    }

    // A poll usually writes an order seconds before its notification arrives; one still without a notification
    // after this long was not notified.
    public static readonly TimeSpan NotificationWait = TimeSpan.FromMinutes(2);
    // The ingest job of a notification writes its order within about a minute of receiving it.
    public static readonly TimeSpan IngestGrace = TimeSpan.FromMinutes(2);

    // The orders that show notifications are not coming: written after the last notification, but not by it
    // (its ingest job writes its order moments after it was received), and held long enough for their own
    // notification to have come.
    public static (DateTimeOffset After, DateTimeOffset Before) UnnotifiedOrderWindow(DateTimeOffset lastSign, DateTimeOffset now) =>
        (lastSign + IngestGrace, now - NotificationWait);

    // An order polling inserted counts as missed only once the notifications had time to start.
    public static bool CountsAsGap(DateTimeOffset? registeredAt, DateTimeOffset now) =>
        registeredAt is { } registered && now - registered >= RegistrationGrace;

    // The one-minute poll usually reads a new order seconds before its notification arrives (measured: an order
    // inserted 20 s after it was placed, its notification 2 s later). Such an order is a race, not a miss; only an
    // order older than this when polling inserted it shows that the notifications did not bring it.
    public static readonly TimeSpan DeliveryGrace = TimeSpan.FromMinutes(10);

    public static DateTimeOffset MissedOrderCutoff(DateTimeOffset now) => now - DeliveryGrace;

    // Only an order placed before the notifications' last delivery is a miss: notifications arrived after it,
    // yet not its own. Orders placed while nothing was delivered (the server was shut for the night, the
    // webhook passive) are an outage, which the silence rule judges; counting them would spend one of the
    // day's two allowed misses every morning. Without any delivery yet nothing counts as missed.
    public static DateTimeOffset? MissedOrderCutoff(DateTimeOffset now, DateTimeOffset? lastReceivedAt)
    {
        if (lastReceivedAt is not { } lastDelivery) return null;
        var cutoff = now - DeliveryGrace;
        return lastDelivery < cutoff ? lastDelivery : cutoff;
    }
}

// A connection whose credentials were just entered or renewed is a draft until a test passes. When that test fails
// for a reason that comes and goes (a gateway block, a quota refusal, a marketplace fault, a timeout) it is run again
// every quarter hour on its own, so the connection does not stay a draft, its reads stopped, after the marketplace
// recovers. A refusal of the credentials themselves is not retried; the seller has to change them.
public static class ConnectionRetestPolicy
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    public static bool IsTransient(string? errorCode) =>
        errorCode is not null && (errorCode.EndsWith("_GATEWAY_BLOCKED", StringComparison.Ordinal)
            || errorCode.EndsWith("_RATE_LIMITED", StringComparison.Ordinal)
            || errorCode.EndsWith("_REMOTE_ERROR", StringComparison.Ordinal)
            || errorCode.EndsWith("_TIMEOUT", StringComparison.Ordinal)
            || errorCode.EndsWith("_NETWORK_ERROR", StringComparison.Ordinal)
            || errorCode is "REMOTE_TIMEOUT" or "REMOTE_UNAVAILABLE" or "REMOTE_RATE_LIMITED");

    // A marketplace's identity service can refuse good credentials while it is itself failing (Pazarama answered
    // "Oturum bilgileriniz alınamadı" with HTTP 400 during a Cloudflare outage). Such a refusal is retried only while
    // the credential the test used is still the active one, for at most a day after it was saved (the first refusal
    // follows its save), and with a doubling pause: the next retest waits as long as the credential had already
    // been refused (at least an hour), i.e. about 1, 2, 4, 8 and 16 hours after the save, five retests in all instead
    // of one every hour. After that, or once the seller saves new credentials, the seller's own test decides.
    public static readonly TimeSpan AuthRefusalInterval = TimeSpan.FromHours(1);
    public static readonly TimeSpan AuthRefusalWindow = TimeSpan.FromHours(24);

    public static bool IsAuthRefusal(string? errorCode) =>
        errorCode is not null && (errorCode.EndsWith("_CREDENTIALS_REJECTED", StringComparison.Ordinal)
            || errorCode.EndsWith("_ACCESS_DENIED", StringComparison.Ordinal)
            || errorCode is "CREDENTIALS_REJECTED" or "ACCESS_DENIED");

    // The stored error class (AdapterErrorClass name, PlatformConnection.LastErrorClass) decides, the same measure on
    // every marketplace: a quota or gateway refusal, a network fault or a server fault comes and goes; a refusal of the
    // credentials or access is an auth refusal. A row without a class (written before the class was kept, or a code the
    // panel set itself) falls back to the code's spelling.
    public static bool IsTransientClass(string? errorClass) =>
        errorClass is nameof(AdapterErrorClass.RateLimit) or nameof(AdapterErrorClass.TransientNetwork) or nameof(AdapterErrorClass.Remote5xx);

    public static bool IsAuthRefusalClass(string? errorClass) => errorClass is nameof(AdapterErrorClass.Authentication);

    public static bool ShouldRetest(string status, DateTimeOffset? lastTestedAt, string? lastErrorCode, DateTimeOffset now, DateTimeOffset? credentialSavedAt = null) =>
        ShouldRetest(status, lastTestedAt, lastErrorCode, null, now, credentialSavedAt);

    public static bool ShouldRetest(string status, DateTimeOffset? lastTestedAt, string? lastErrorCode, string? lastErrorClass, DateTimeOffset now, DateTimeOffset? credentialSavedAt = null)
    {
        if (status != "DRAFT" || lastTestedAt is not { } tested) return false;
        var classKnown = !string.IsNullOrWhiteSpace(lastErrorClass);
        if (classKnown ? IsTransientClass(lastErrorClass) : IsTransient(lastErrorCode)) return now - tested >= Interval;
        return (classKnown ? IsAuthRefusalClass(lastErrorClass) : IsAuthRefusal(lastErrorCode))
            && credentialSavedAt is { } saved && saved <= tested
            && now - saved < AuthRefusalWindow
            && now - tested >= AuthRefusalPause(saved, tested);
    }

    // The pause before the next retest of a refused credential: as long as it had been refused when last tested
    // (tested - saved), never less than AuthRefusalInterval.
    public static TimeSpan AuthRefusalPause(DateTimeOffset credentialSavedAt, DateTimeOffset lastTestedAt) =>
        lastTestedAt - credentialSavedAt > AuthRefusalInterval ? lastTestedAt - credentialSavedAt : AuthRefusalInterval;
}

// A connection in use (ACTIVE, or VERIFIED and waiting for the seller to activate it) keeps its status when a sync read
// is refused (credentials, access, a gateway block) or a test fails: it only carries the error code, and the panel
// shows it as an error until a connection test passes. Such a connection is tested again on its own with the same
// test the panel's Test Et button queues: a quarter hour after the error was first seen (or after the last failed
// test), an hour after that retest, then every six hours while it keeps failing. A passing test clears the code and
// leaves the status as it was; a failing one records its own code, as a manual test does. A connection the seller
// disabled, hid or deleted, or one waiting for its first test (DRAFT, see ConnectionRetestPolicy), is never tested
// here, and a connection without an error code is never touched.
public static class ConnectionAutoRecoveryPolicy
{
    public const string DedupPrefix = "scheduled:connection-recover:";
    // The recovery test's payload names its trigger, so the worker can skip it when the connection no longer qualifies.
    public const string PayloadTrigger = "auto-recovery";
    public static readonly TimeSpan FirstPause = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan SecondPause = TimeSpan.FromHours(1);
    public static readonly TimeSpan SteadyPause = TimeSpan.FromHours(6);

    public static bool IsEligible(string? status, string? lastErrorCode) =>
        status is "ACTIVE" or "VERIFIED" && !string.IsNullOrWhiteSpace(lastErrorCode);

    // The pause before the next retest, by the number of recovery retests already queued since the last passing test.
    public static TimeSpan PauseAfter(int retestsSinceSuccess) => retestsSinceSuccess switch
    {
        <= 0 => FirstPause,
        1 => SecondPause,
        _ => SteadyPause
    };

    // The last probe is the newer of the last failed test (manual or automatic) and the last recovery retest queued;
    // without one, the first time the error was seen. Without either (its traces are gone) the error is old: due now.
    public static bool ShouldRetest(string? status, string? lastErrorCode, int retestsSinceSuccess, DateTimeOffset? lastProbeAt, DateTimeOffset? errorSeenAt, DateTimeOffset now)
    {
        if (!IsEligible(status, lastErrorCode)) return false;
        return (lastProbeAt ?? errorSeenAt) is not { } anchor || now - anchor >= PauseAfter(retestsSinceSuccess);
    }

    // A failed test is one newer than the last passing test.
    public static DateTimeOffset? FailedTestAt(DateTimeOffset? lastTestedAt, DateTimeOffset? lastSuccessAt) =>
        lastTestedAt is { } tested && (lastSuccessAt is not { } success || tested > success) ? tested : null;

    public static DateTimeOffset? Latest(DateTimeOffset? first, DateTimeOffset? second) =>
        first is null ? second : second is null ? first : first > second ? first : second;

    public static bool IsRecoveryPayload(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson)) return false;
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("trigger", out var trigger)
                && trigger.ValueKind == JsonValueKind.String
                && string.Equals(trigger.GetString(), PayloadTrigger, StringComparison.Ordinal);
        }
        catch (JsonException) { return false; }
    }
}

public enum EffectVerdict { Applied, NotApplied, Unknown }
public enum ExternalEffectOutcome { Applied, NotApplied, Unresolved, Wait }

// How an unclear marketplace action is settled by reading the marketplace. "Not applied" is
// trusted only two minutes after the request (marketplaces apply some actions asynchronously);
// an action the marketplace cannot confirm within 30 minutes is closed as unresolved.
public static class ExternalEffectReconcilePolicy
{
    // A closed record's outcome: APPLIED when a read confirmed it, UNRESOLVED when it was closed without any
    // read telling (Q-2: that is not "applied"). A record closed by a successful send carries none.
    public const string AppliedOutcome = "APPLIED";
    public const string UnresolvedOutcome = "UNRESOLVED";
    // A product publish whose own answer was unclear, closed because a later publish of the same product on the same
    // connection succeeded (PublicationJobSupersession): not a read of this request's effect, but nothing is left to check.
    public const string SupersededOutcome = "SUPERSEDED";

    public static readonly TimeSpan MinimumAgeForNotApplied = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan UnresolvedAfter = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan FirstCheckDelay = TimeSpan.FromSeconds(15);
    // Records written before effects carried their context cannot be checked; they are closed after a week.
    public static readonly TimeSpan LegacyCloseAfter = TimeSpan.FromDays(7);

    // An unclear outcome is closed as unresolved only after several unclear reads spread over at least
    // UnresolvedAfter of verification actually done: the hours the worker was stopped (00:30-09:00) between
    // two reads do not count, so the first unclear read after a restart no longer closes an older action.
    public const int MinimumUnclearChecks = 5;
    // A longer pause between two reads means the worker (or the job) was not running; it is not counted.
    public static readonly TimeSpan MaximumCountedCheckGap = TimeSpan.FromMinutes(5);
    // A wall-clock cap: when the reads keep arriving more than MaximumCountedCheckGap apart (a congested queue),
    // the counted time never grows; a day after the action, the unclear reads alone close it as unresolved.
    public static readonly TimeSpan UnresolvedAfterAge = TimeSpan.FromHours(24);

    public static ExternalEffectOutcome Decide(EffectVerdict verdict, TimeSpan age, int unclearChecks, TimeSpan verificationTime) => verdict switch
    {
        EffectVerdict.Applied => ExternalEffectOutcome.Applied,
        EffectVerdict.NotApplied when age >= MinimumAgeForNotApplied => ExternalEffectOutcome.NotApplied,
        EffectVerdict.Unknown when unclearChecks >= MinimumUnclearChecks && (verificationTime >= UnresolvedAfter || age >= UnresolvedAfterAge) => ExternalEffectOutcome.Unresolved,
        _ => ExternalEffectOutcome.Wait
    };

    // Counts one more unclear read and adds the time since the previous read, unless that gap was too long.
    public static (int UnclearChecks, int VerificationSeconds) RecordUnclearCheck(int unclearChecks, int verificationSeconds, DateTimeOffset? lastCheckedAt, DateTimeOffset now)
    {
        var gap = lastCheckedAt is { } last && now > last ? now - last : TimeSpan.Zero;
        var counted = gap <= MaximumCountedCheckGap ? (int)gap.TotalSeconds : 0;
        return (Math.Max(0, unclearChecks) + 1, Math.Max(0, verificationSeconds) + counted);
    }

    public static string JobDedupKey(Guid effectId) => $"effect-reconcile:{effectId:N}";

    // The read-back of an unclear return decision writes the return claim, which the return reads write too,
    // so it runs under their lock group; package and order checks run with the order reads. The group is
    // stored on the job, so the lease query and the quota backoff check the same group the lock takes.
    public static string LockGroup(string? action) => action is "RETURN_APPROVE" or "RETURN_REJECT" ? "returns" : "orders";

    public static IntegrationJob NewJob(ExternalEffectRecord effect, DateTimeOffset now, DateTimeOffset availableAt)
    {
        var payload = System.Text.Json.JsonSerializer.Serialize(new { effectId = effect.Id });
        return IntegrationJobFactory.New(new IntegrationJobRequest(effect.TenantId, effect.ConnectionId, MarketplaceJobTypes.ExternalEffectReconcile, payload, JobDedupKey(effect.Id), $"effect-reconcile:{effect.Id:N}", availableAt)
        {
            Priority = JobPriorityPolicy.UserAction,
            TriggerType = "user",
            LockGroup = LockGroup(effect.Action),
            CreatedAt = now
        });
    }
}

// Daily (and longer) scheduled jobs run in the Istanbul afternoon, 14:00-17:00, instead of drifting to the
// start-up catch-up after the night's stop (00:30-09:00). The policy's jitter shifts the start inside the
// window. A policy that missed a whole window (the worker was down all afternoon) runs at once.
public static class DailyScheduleWindowPolicy
{
    public const int DailyIntervalSeconds = 86_400;
    public static readonly TimeSpan IstanbulOffset = TurkeyClock.Offset;
    public static readonly TimeSpan WindowStart = TimeSpan.FromHours(14);
    public static readonly TimeSpan WindowEnd = TimeSpan.FromHours(17);

    public static bool Applies(int intervalSeconds) => intervalSeconds >= DailyIntervalSeconds;

    public static bool IsDue(DateTimeOffset now, DateTimeOffset? lastScheduledAt, int intervalSeconds, int jitterSeconds)
    {
        var local = now.ToOffset(IstanbulOffset);
        var day = new DateTimeOffset(local.Year, local.Month, local.Day, 0, 0, 0, IstanbulOffset);
        var windowLength = WindowEnd - WindowStart;
        var start = day + WindowStart + TimeSpan.FromSeconds(Math.Clamp(jitterSeconds, 0, (int)windowLength.TotalSeconds / 2));
        var inWindow = now >= start && now < day + WindowEnd;
        if (lastScheduledAt is not { } last) return inWindow;
        var interval = TimeSpan.FromSeconds(intervalSeconds);
        if (now - last >= interval + TimeSpan.FromDays(1)) return true;
        return inWindow && last < start && now - last >= interval - windowLength;
    }
}

// An e-invoice is usually accepted by the provider within seconds to a minute of submission.
public static class InvoicePendingPolicy
{
    public static TimeSpan? QuickRecheck(TimeSpan pendingFor) =>
        pendingFor < TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(10)
        : pendingFor < TimeSpan.FromMinutes(2) ? TimeSpan.FromSeconds(30)
        : pendingFor < TimeSpan.FromMinutes(5) ? TimeSpan.FromSeconds(60)
        : null;
}

// Questions arrive a few times a month. The question check doubles its interval for every half
// hour without a new question, up to ten minutes, and returns to its base when one arrives.
public static class QuestionCadencePolicy
{
    public const int MaximumSeconds = 600;
    public static readonly TimeSpan QuietStep = TimeSpan.FromMinutes(30);

    // The ceiling is the policy's own idle interval when the user set one (SyncCadencePolicy).
    public static int IntervalSeconds(int baseSeconds, DateTimeOffset? lastQuestionAt, DateTimeOffset now, int maximumSeconds = MaximumSeconds)
    {
        if (baseSeconds >= maximumSeconds) return baseSeconds;
        var quietSteps = lastQuestionAt is { } last ? (int)Math.Clamp((now - last) / QuietStep, 0, 8) : 8;
        var stretched = baseSeconds * (1L << quietSteps);
        return (int)Math.Min(stretched, maximumSeconds);
    }
}

// How often a connection's returns are read (review of 1 Nov 2026: returns were read every three minutes on five
// connections, about 2,400 jobs a day for two real changes). Ten minutes is the base. Hepsiburada's notifications carry
// claim events (PUT /claims/..., POST /claims/packages), so while they are healthy the read is a safety net of half an
// hour with an open claim and an hour without. Trendyol's notifications carry order packages only (subscribedStatuses
// lists package statuses; no claim event was ever received), so Trendyol, like n11, Pazarama and PTT AVM, reads on its
// own cadence: ten minutes while a claim is open, stretching to twenty after a day and thirty after a week without a
// new claim. A longer configured cadence stays.
public static class ReturnCadencePolicy
{
    public const int BaseSeconds = 600;
    public const int QuietSeconds = 1200;
    public const int LongQuietSeconds = 1800;
    public const int NotifiedOpenSeconds = 1800;
    public const int NotifiedQuietSeconds = 3600;
    public static readonly TimeSpan QuietAfter = TimeSpan.FromDays(1);
    public static readonly TimeSpan LongQuietAfter = TimeSpan.FromDays(7);

    // The claim states that still move on the marketplace; Approved, Rejected, Completed and Cancelled are settled.
    public static bool IsOpen(ReturnClaimStatus status) => status is ReturnClaimStatus.Requested or ReturnClaimStatus.AwaitingShipment
        or ReturnClaimStatus.InTransit or ReturnClaimStatus.ActionRequired or ReturnClaimStatus.Disputed;

    public static bool NotificationsCarryClaims(string? platformCode) =>
        string.Equals(platformCode?.Trim(), "HEPSIBURADA", StringComparison.OrdinalIgnoreCase);

    // The longest step of the platform: Hepsiburada's notified quiet hour, else the week-quiet half hour.
    public static int DefaultCeilingSeconds(string? platformCode) =>
        NotificationsCarryClaims(platformCode) ? NotifiedQuietSeconds : LongQuietSeconds;

    // The ceiling is the policy's idle interval when the user set one (SyncCadencePolicy): the longest step becomes
    // it and no step goes past it; without one the steps above apply as they are.
    public static int IntervalSeconds(int policySeconds, string? platformCode, bool notificationsHealthy, bool hasOpenReturns, DateTimeOffset? lastNewReturnAt, DateTimeOffset now, int? ceilingSeconds = null)
    {
        var floor = Math.Max(policySeconds, BaseSeconds);
        var ceiling = ceilingSeconds ?? DefaultCeilingSeconds(platformCode);
        int Step(int seconds) => Math.Max(floor, Math.Min(seconds, ceiling));
        var notified = NotificationsCarryClaims(platformCode);
        if (notificationsHealthy && notified)
            return hasOpenReturns ? Step(NotifiedOpenSeconds) : Math.Max(floor, ceiling);
        if (hasOpenReturns) return floor;
        var quiet = lastNewReturnAt is { } last ? now - last : TimeSpan.MaxValue;
        if (quiet >= LongQuietAfter) return notified ? Step(LongQuietSeconds) : Math.Max(floor, ceiling);
        if (quiet >= QuietAfter) return Step(QuietSeconds);
        return floor;
    }

    // The longest cadence the read can have, by which the panel judges whether it is late.
    public static int MaximumSeconds(string? platformCode, int policySeconds, int? ceilingSeconds = null) =>
        Math.Max(Math.Max(policySeconds, BaseSeconds), ceilingSeconds ?? DefaultCeilingSeconds(platformCode));
}

// PTT AVM has no return service: a return is an order line in "iade" status, read through the order date windows. A
// run reads the last two days (PttAvmOrderHistoryPolicy.StartDay); the whole three months are read again every six
// hours (four times a day), so a return on an older order is still seen the same day.
public static class PttAvmReturnReadPolicy
{
    public static readonly TimeSpan WideInterval = TimeSpan.FromHours(6);

    public static bool WideReadDue(bool full, DateTimeOffset? lastWideReadAt, DateTimeOffset now) =>
        full || lastWideReadAt is not { } last || now - last >= WideInterval;
}

// n11 and Pazarama list claims by request date only, so a claim's later status changes are seen
// only by re-reading older requests. Every run reads the last two days (new claims); the 45-day
// re-read for status changes runs every 30 minutes instead of every three.
public static class ReturnRereadPolicy
{
    public const string WideCursorResource = "RETURNS_WIDE";
    public const int NarrowDays = 2;
    public static readonly TimeSpan WideInterval = TimeSpan.FromMinutes(30);

    public static int LookbackDays(bool full, int initialDays, int wideDays, DateTimeOffset? lastWideReadAt, DateTimeOffset now) =>
        full ? initialDays
        : lastWideReadAt is not { } last || now - last >= WideInterval ? wideDays
        : NarrowDays;
}

public enum PlatformHistoryKind { Orders, Returns, Questions }

// How far back a new connection's first import reads: as far as the marketplace keeps each kind of
// data, but never more than three months (the Trendyol order stream's limit). Hepsiburada keeps
// orders for one month, and its returns and questions are read for the same month.
public static class PlatformHistoryLimits
{
    public const int MaxInitialMonths = 3;

    public static int InitialMonths(string? platformCode, PlatformHistoryKind kind) =>
        platformCode?.Trim().ToUpperInvariant() == "HEPSIBURADA" ? 1 : MaxInitialMonths;

    public static DateTimeOffset InitialStart(string? platformCode, PlatformHistoryKind kind, DateTimeOffset now) =>
        now.AddMonths(-InitialMonths(platformCode, kind));
}

// The path below a webhook's base address names the event kind for Hepsiburada. Orders:
// POST /orders, POST /packages, PUT /lineitems/{id}/cancel, PUT /packages/{number}/unpack,
// /intransit, /deliver, /undeliver, PUT /orders/{number}/shippingaddress. Claims:
// PUT /claims/awaitingaction, /claims/awaitingpreapproval, /claims/accept, /claims/reject,
// POST /claims/packages.
public static class WebhookEventPath
{
    public const string Header = "X-Ravencia-Event-Path";
    private static readonly string[] HepsiburadaOrderEvents =
        ["orders", "packages", "cancel", "unpack", "intransit", "deliver", "undeliver", "shippingaddress"];

    public static string? Normalize(string? path)
    {
        var value = path?.Trim().Trim('/').ToLowerInvariant();
        return string.IsNullOrWhiteSpace(value) || value.Length > 120 ? null : value;
    }

    public static bool IsHepsiburadaClaimEvent(string? path) =>
        Normalize(path) is { } value && (value == "claims" || value.StartsWith("claims/", StringComparison.Ordinal));

    // The last segment names an order event; anything under claims/ is a claim event.
    public static bool IsHepsiburadaOrderEvent(string? path) =>
        Normalize(path) is { } value && !IsHepsiburadaClaimEvent(value)
        && HepsiburadaOrderEvents.Contains(value[(value.LastIndexOf('/') + 1)..], StringComparer.Ordinal);
}

public sealed record CancellationReadWindow(DateTimeOffset Since, bool Wide);

// Hepsiburada keeps its cancelled-order list for a month. The open-order scan already re-reads open
// orders, so the list is a cross-check: the last day every 15 minutes, the month once a day.
public static class HepsiburadaCancellationPolicy
{
    public const string CursorResource = "ORDER_CANCELLATIONS";
    public const string WideCursorResource = "ORDER_CANCELLATIONS_WIDE";
    public const int MaxPages = 20;
    public const int MaxReadsPerRun = 25;
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan WideInterval = TimeSpan.FromDays(1);

    // The mark the wide cursor carries after a wide read stopped at its page cap (B-10, 25 Nov 2026): the next run reads
    // the last day instead, so a month too long for one read never keeps the new cancellations unread; the run after
    // that tries the month again.
    public const string WideStoppedMark = "WIDE_STOPPED";

    public static CancellationReadWindow? Window(DateTimeOffset? lastReadAt, DateTimeOffset? lastWideReadAt, DateTimeOffset now, bool wideStopped = false)
    {
        if (!wideStopped && (lastWideReadAt is not { } wide || now - wide >= WideInterval)) return new(now.AddDays(-30), true);
        if (lastReadAt is { } last && now - last < Interval) return null;
        return new(now.AddDays(-1), false);
    }
}

// Pazarama lists orders by order date with their current item statuses. Open orders beyond one
// run's per-order batch are read through the order-date windows of the last three months that
// hold them (older open orders keep the per-order read).
public static class PazaramaOpenOrderPolicy
{
    public const int MaxPagesPerWindow = 50;

    public static DateTime? StartDay(IReadOnlyCollection<DateTimeOffset> openOrderedAt, int batchSize, DateTimeOffset now)
    {
        var floor = now.AddMonths(-PazaramaOrderHistoryPolicy.InitialLookbackMonths);
        var recent = openOrderedAt.Where(orderedAt => orderedAt >= floor).ToArray();
        if (recent.Length <= batchSize) return null;
        return recent.Min().ToOffset(PazaramaOrderHistoryPolicy.TurkeyOffset).Date;
    }
}

// Hepsiburada can package an order within a minute of payment, before the paid-order feed is read.
// Package rows and the missing-invoice list then name orders the panel lacks; those are read by
// order number, a few per run.
public static class HepsiburadaPackagePolicy
{
    public const string OrderToReadCode = "HEPSIBURADA_PACKAGE_ORDER_TO_READ";
    public const int MaxOrderReadsPerRun = 10;
    // New orders and open packages are read every run; the shipped, delivered and undelivered lists (three
    // more requests a run) change rarely and are read every five minutes at most, or on a full read.
    public const string StatusListsCursorResource = "HEPSIBURADA_PACKAGE_STATUS_LISTS";
    public static readonly TimeSpan StatusListInterval = TimeSpan.FromMinutes(5);

    public static bool ShouldReadStatusLists(DateTimeOffset? lastReadAt, DateTimeOffset now, bool fullRead) =>
        fullRead || lastReadAt is null || now - lastReadAt.Value >= StatusListInterval;
}

// The cadence the panel lets a user choose for a scheduled read, bounded by the marketplace's quotas and query windows
// (docs/PAZARYERI-VERI-CEKIMI-PLANI.md §2), and how the read thins out while nothing happens. The scheduler and the
// panel both read the cadence from here, so the panel shows the interval the worker actually keeps.
public static class SyncCadencePolicy
{
    public sealed record Bounds(int MinimumSeconds, int MaximumSeconds, string Basis);

    // Thins out while the marketplace's order notifications are healthy (polling is then only the safety net).
    public const string IdleWebhook = "WEBHOOK";
    // Thins out for every half hour without a new question (QuestionCadencePolicy).
    public const string IdleQuiet = "QUIET";
    // Thins out while no return is open, no new return came for a day or a week, or Hepsiburada's notifications bring
    // the claims (ReturnCadencePolicy).
    public const string IdleReturns = "RETURNS";
    // A test (stage) connection is read every ten minutes at most (ScheduledOrderPollingCadencePolicy).
    public const int StageMinimumIntervalSeconds = 600;

    // Null: the policy has no user-chosen cadence (write permissions, the nightly link verification, product import).
    // Upper bounds: a hot read (new orders, returns, questions) never waits more than an hour, so stock and answers stay
    // current; a scan of open records at most six hours; a reconciliation re-reads a window and may wait up to that window.
    public static Bounds? For(string? platformCode, string resourceType)
    {
        var platform = platformCode?.Trim().ToUpperInvariant() ?? "";
        if (MarketplaceExternalWritePolicies.IsPermissionPolicy(resourceType) || resourceType is "LISTING_VERIFY" or "PRODUCTS") return null;
        return (platform, resourceType) switch
        {
            ("TRENDYOL", "ORDERS") => new(60, 3600, "Trendyol sipariş servisleri dakikada 30 isteği paylaşır; yeni sipariş turu yaklaşık 4 istek, ön plan payı dakikada 12."),
            ("TRENDYOL", "ORDER_LIFECYCLE" or "ORDER_CARGO_INFO") => new(900, 21_600, "Açık paketler 50'lik gruplarla okunur; dakikada 30 isteklik sipariş kotasının arka plan payını (18/dk) kullanır."),
            ("TRENDYOL", "ORDER_RECOVERY") => new(900, 21_600, "Sipariş kotasının arka plan payını (18/dk) kullanır."),
            ("TRENDYOL", "ORDER_INVOICE_RECONCILIATION") => new(900, 21_600, "Bir tur sipariş kotasını dakikalarca kullanır; daha sık çalışırsa yeni sipariş okumalarını geciktirir."),
            ("TRENDYOL", "ORDER_RECONCILE_SHORT" or "RETURN_RECONCILE_SHORT") => new(1800, 21_600, "Son günü baştan okur; sipariş kotasının arka plan payını kullanır."),
            ("TRENDYOL", "QUESTIONS") => new(60, 3600, "Trendyol soru servisi dakikada 1.000 okuma kabul eder."),
            ("HEPSIBURADA", "ORDERS") => new(60, 3600, "Hepsiburada sipariş servisleri saniyede 1.000 istek kabul eder; yeni sipariş turu yaklaşık 2 istek."),
            ("HEPSIBURADA", "ORDER_LIFECYCLE") => new(60, 21_600, "Hepsiburada sipariş servisleri saniyede 1.000 istek kabul eder; açık sipariş turu yaklaşık 22 istek."),
            ("HEPSIBURADA", "ORDER_INVOICE_RECONCILIATION") => new(300, 21_600, "Eksik fatura listesi ve teslim edilen siparişler 1-2 istekle okunur."),
            ("N11", "ORDERS") => new(60, 3600, "N11 sipariş servisi dakikada 1.000 istek kabul eder."),
            ("N11", "QUESTIONS") => new(120, 3600, "N11 soru listesi dakikada yalnız 1 kez okunabilir."),
            ("PAZARAMA", "ORDERS") => new(60, 3600, "Pazarama sipariş okuması dakikada 60 istekle sınırlı tutulur."),
            ("PAZARAMA", "ORDER_LIFECYCLE") => new(120, 21_600, "Pazarama açık siparişleri tek tek okunur; sipariş dışı okumalar dakikada 30 istekle sınırlı tutulur."),
            ("PAZARAMA", "QUESTIONS") => new(120, 3600, "Pazarama sipariş dışı okumaları dakikada 30 istekle sınırlı tutulur."),
            ("PTTAVM", "ORDERS") => new(60, 3600, "PttAVM okuma kotası belgelemiyor; bir istek tüm sipariş tarihi penceresini döndürür."),
            ("PTTAVM", "ORDER_LIFECYCLE") => new(300, 21_600, "PttAVM açık siparişleri 40 günlük pencerelerle tümden okunur."),
            ("SHOPIFY", "ORDERS") => new(60, 3600, "Shopify saniyede 2 istek kabul eder; yeni sipariş turu 1 istek."),
            // The worker reads returns every ten minutes at most (ReturnCadencePolicy.BaseSeconds) on every marketplace.
            (_, "RETURNS") => new(ReturnCadencePolicy.BaseSeconds, 3600, "İade talepleri en sık 10 dakikada bir okunur; seyrek gelirler ve açık iade yokken okuma ayrıca seyrekleşir."),
            (_, "ORDERS" or "QUESTIONS") => new(60, 3600, "Yeni kayıtlar en geç bir saatte okunur."),
            (_, "ORDER_LIFECYCLE" or "RETURN_LIFECYCLE" or "ORDER_CARGO_INFO" or "ORDER_INVOICE_RECONCILIATION") => new(300, 21_600, "Açık kayıtlar en geç altı saatte bir taranır."),
            (_, "ORDER_RECOVERY") => new(900, 21_600, "Kaçan siparişler en geç altı saatte bir aranır."),
            (_, "ORDER_RECONCILE_SHORT" or "RETURN_RECONCILE_SHORT" or "STOCK_RECONCILE_SHORT") => new(900, 21_600, "Sipariş ve iadelerde son 24 saati baştan okur; bekleyen stok ve fiyat gönderiminde gönderilemeyenleri yeniden gönderir."),
            (_, "ORDER_RECONCILE_MEDIUM" or "RETURN_RECONCILE_MEDIUM" or "STOCK_RECONCILE_MEDIUM") => new(3600, 86_400, "Orta kontrol son günleri baştan okur."),
            (_, "ORDER_RECONCILE_DAILY" or "RETURN_RECONCILE_DAILY" or "STOCK_RECONCILE_DAILY") => new(21_600, 259_200, "Geniş kontrol son 90 günü baştan okur."),
            (_, "REFERENCE_DATA") => new(21_600, 259_200, "Kategori ağacı ve marka listesi büyüktür; varsayılan günde bir okumadır, 6 saat ile 3 gün arasında seçilebilir."),
            (_, "FINANCE") => new(3600, 259_200, "Cari hesap hareketleri gün içinde birkaç kez değişir."),
            _ => new(60, 259_200, "Uygulama sınırı.")
        };
    }

    public static string? IdleKind(string? platformCode, string resourceType) =>
        resourceType == "QUESTIONS" ? IdleQuiet
        : resourceType == "RETURNS" ? IdleReturns
        : platformCode?.Trim().ToUpperInvariant() is "TRENDYOL" or "HEPSIBURADA" or "SHOPIFY" && WebhookPollingPolicy.StretchedIntervalSeconds(platformCode, resourceType) is not null ? IdleWebhook
        : null;

    public static int? DefaultIdleSeconds(string? platformCode, string resourceType) => IdleKind(platformCode, resourceType) switch
    {
        IdleQuiet => QuestionCadencePolicy.MaximumSeconds,
        IdleReturns => ReturnCadencePolicy.DefaultCeilingSeconds(platformCode),
        IdleWebhook => WebhookPollingPolicy.StretchedIntervalSeconds(platformCode, resourceType),
        _ => null
    };

    // The interval a thinned-out read reaches: the user's when set, else the application's; never below the base.
    public static int IdleSeconds(string? platformCode, string resourceType, int baseSeconds, int? configuredSeconds) =>
        Math.Max(baseSeconds, configuredSeconds ?? DefaultIdleSeconds(platformCode, resourceType) ?? baseSeconds);

    // The interval the scheduler keeps this pass: the base (a return read never below its ten-minute floor), thinned
    // out while the idle rule applies, and never below the test-environment floor. The return inputs only matter to
    // RETURNS; webhookHealthy there means Hepsiburada's notifications carry the claims and are healthy.
    public static int EffectiveSeconds(string? platformCode, string resourceType, string? environment, int baseSeconds, bool idleEnabled, int? idleSeconds, bool webhookHealthy, DateTimeOffset? lastQuestionAt, DateTimeOffset now, bool hasOpenReturns = true, DateTimeOffset? lastNewReturnAt = null)
    {
        var interval = resourceType == "RETURNS" ? Math.Max(baseSeconds, ReturnCadencePolicy.BaseSeconds) : baseSeconds;
        if (idleEnabled)
        {
            var kind = IdleKind(platformCode, resourceType);
            var ceiling = IdleSeconds(platformCode, resourceType, interval, idleSeconds);
            if (kind == IdleQuiet) interval = QuestionCadencePolicy.IntervalSeconds(interval, lastQuestionAt, now, ceiling);
            else if (kind == IdleReturns) interval = ReturnCadencePolicy.IntervalSeconds(interval, platformCode, webhookHealthy, hasOpenReturns, lastNewReturnAt, now, ceiling);
            else if (kind == IdleWebhook && webhookHealthy) interval = ceiling;
        }
        return string.Equals(environment, "STAGE", StringComparison.OrdinalIgnoreCase) ? Math.Max(interval, StageMinimumIntervalSeconds) : interval;
    }
}
