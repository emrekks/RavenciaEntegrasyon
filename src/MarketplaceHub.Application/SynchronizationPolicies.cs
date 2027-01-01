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

    // Nothing is left for the store to do on the claim. Every other status (also one not known here) may wait for its answer, and a claim
    // closed as an exchange still waits for the new product to be sent.
    public static bool IsSettled(string claimStatus, string? resolvedWith) =>
        claimStatus is "Rejected" or "Refunded" or "Cancelled" || claimStatus is "Accepted" && resolvedWith != ReturnCustomerRequestPolicy.Change;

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
