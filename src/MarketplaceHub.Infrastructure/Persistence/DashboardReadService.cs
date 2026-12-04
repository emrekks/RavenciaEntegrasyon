using System.Globalization;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed class DashboardReadService(AppDbContext db, TimeProvider timeProvider) : IDashboardReadService
{
    private static readonly JsonSerializerOptions BreakdownJson = new() { PropertyNameCaseInsensitive = true };

    public async Task<DashboardBootstrapView> BootstrapAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var snapshot = await db.DashboardSnapshots.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId, cancellationToken);
        if (snapshot is null)
        {
            // The worker keeps the snapshot fresh; only a tenant that never had one is built here, once.
            try { await RebuildTenantAsync(tenantId, cancellationToken); }
            catch (DbUpdateException) { db.ChangeTracker.Clear(); }
            snapshot = await db.DashboardSnapshots.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId, cancellationToken);
        }

        var channels = await ChannelsAsync(tenantId, cancellationToken);
        if (snapshot is null) return new(EmptyMetrics(), channels, timeProvider.GetUtcNow(), 0);
        var breakdown = ReadBreakdown(snapshot.PendingByPlatformJson);
        // A snapshot written before it held the pending products is read live until the next rebuild.
        var pendingUnits = breakdown.PendingUnits ?? await PendingUnitsAsync(tenantId, timeProvider.GetUtcNow(), cancellationToken);
        // Read live, not from the snapshot: a mark in İşlem Takibi or a later send changes them without a dashboard data event.
        var (dead, review) = await OpenFailureCountsAsync(tenantId, cancellationToken);
        // The returns waiting for a decision are read live too (a count per store over the claims): the snapshot is rebuilt
        // up to 30 s after a change (a debounce), so the İadeler badge kept the old number meanwhile while the page read live.
        var returns = await PendingReturnMetricsQuery(db, tenantId, timeProvider.GetUtcNow()).GroupBy(x => x.ConnectionId).Select(x => new { x.Key, Count = x.Count() }).ToListAsync(cancellationToken);
        return new(
            new DashboardMetricsView(snapshot.PendingOrders, snapshot.LateOrders, returns.Sum(x => x.Count), breakdown.Pending, breakdown.Late, returns.ToDictionary(x => x.Key.ToString("D"), x => x.Count),
                dead, review, snapshot.RecentJobCount, pendingUnits),
            channels,
            snapshot.UpdatedAt,
            snapshot.Version);
    }

    // Tamamlanamayan / Karar Bekleyen İş: the dead and review jobs still open by the shared rule (OpenJobFailures), the
    // same one the Sorun column and its window read. One grouped count over the failed jobs only.
    private async Task<(int Dead, int ManualReview)> OpenFailureCountsAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var counts = await OpenJobFailures.Query(db, tenantId, [JobStatus.Dead, JobStatus.ManualReview])
            .GroupBy(x => x.Status)
            .Select(group => new { Status = group.Key, Count = group.Count() })
            .ToListAsync(cancellationToken);
        return (counts.Where(x => x.Status == JobStatus.Dead).Sum(x => x.Count), counts.Where(x => x.Status == JobStatus.ManualReview).Sum(x => x.Count));
    }

    private Task<List<DashboardChannelView>> ChannelsAsync(Guid tenantId, CancellationToken cancellationToken) =>
        db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && DashboardMetricPolicy.OperationalConnectionStatuses.Contains(x.Status))
            .OrderBy(x => x.DisplayName)
            .Select(x => new DashboardChannelView(x.Id, x.PlatformCode, x.DisplayName, x.Status))
            .ToListAsync(cancellationToken);

    // The warehouse queue: orders waiting to be packed or shipped. The same query gives the card total and its
    // per-store breakdown, and the order list's "pending" count (OrderSummaryView.Pending) uses the same rule.
    internal static IQueryable<Order> PendingOrderMetricsQuery(AppDbContext db, Guid tenantId, DateTimeOffset now)
    {
        var query = db.Orders.AsNoTracking().Where(x => x.TenantId == tenantId
            && db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == x.ConnectionId && DashboardMetricPolicy.OperationalConnectionStatuses.Contains(connection.Status))
            && DashboardMetricPolicy.PendingOrderStatuses.Contains(x.DerivedStatus));
        return query.ExcludeStaleUnpackaged(db, tenantId, now);
    }

    // The products of the pending orders per store: each line's ordered quantity less what was cancelled of it.
    internal static IQueryable<PendingUnitGroup> PendingUnitsQuery(AppDbContext db, Guid tenantId, DateTimeOffset now) =>
        from order in PendingOrderMetricsQuery(db, tenantId, now)
        join line in db.OrderLines.AsNoTracking() on new { order.TenantId, OrderId = order.Id } equals new { line.TenantId, line.OrderId }
        group line by order.ConnectionId into grouped
        select new PendingUnitGroup(grouped.Key, grouped.Sum(line => line.OrderedQuantity > line.CancelledQuantity ? line.OrderedQuantity - line.CancelledQuantity : 0m));

    internal sealed record PendingUnitGroup(Guid ConnectionId, decimal Units);

    private async Task<IReadOnlyDictionary<string, decimal>> PendingUnitsAsync(Guid tenantId, DateTimeOffset now, CancellationToken cancellationToken) =>
        (await PendingUnitsQuery(db, tenantId, now).ToListAsync(cancellationToken)).ToDictionary(x => x.ConnectionId.ToString("D"), x => x.Units);

    // Pending orders whose ship-by time has passed. Every platform's ship-by time is a real instant (Trendyol's
    // agreedDeliveryDate is a plain UTC epoch: 23:59 Istanbul is stored as 20:59Z).
    internal static IQueryable<Order> LateOrderMetricsQuery(AppDbContext db, Guid tenantId, DateTimeOffset now) =>
        PendingOrderMetricsQuery(db, tenantId, now).Where(x => DashboardMetricPolicy.LateOrderStatuses.Contains(x.DerivedStatus)
            && x.ShipmentDueAt != null
            && x.ShipmentDueAt < now);

    // Returns waiting for the seller's decision, with the same Hepsiburada history rule as the return list: a
    // Hepsiburada claim whose order is older than the return history the marketplace still serves is not listed.
    internal static IQueryable<ReturnClaim> PendingReturnMetricsQuery(AppDbContext db, Guid tenantId, DateTimeOffset now)
    {
        var lookbackStart = HepsiburadaReturnHistoryPolicy.InitialStatusChangeStart(now);
        return db.ReturnClaims.AsNoTracking().Where(claim => claim.TenantId == tenantId
            && DashboardMetricPolicy.PendingReturnStatuses.Contains(claim.Status)
            && db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == claim.ConnectionId && DashboardMetricPolicy.OperationalConnectionStatuses.Contains(connection.Status))
            && (!db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == claim.ConnectionId && connection.PlatformCode == "HEPSIBURADA")
                || db.Orders.Any(order => order.TenantId == tenantId && order.Id == claim.OrderId && order.OrderedAt >= lookbackStart && order.OrderedAt <= now)));
    }

    public async Task<ServiceResult<DashboardPerformanceView>> PerformanceAsync(Guid tenantId, DateOnly? from, DateOnly? to, CancellationToken cancellationToken)
    {
        var timezoneId = await db.Tenants.AsNoTracking().Where(x => x.Id == tenantId).Select(x => x.Timezone).SingleOrDefaultAsync(cancellationToken);
        var timezone = ResolveTimezone(timezoneId);
        var resolved = DashboardPerformancePeriod.Resolve(from, to, timeProvider.GetUtcNow(), timezone);
        if (!resolved.Succeeded) return ServiceResult<DashboardPerformanceView>.Fail(resolved.Error!.Code, resolved.Error.Message, resolved.Error.Status);
        var period = resolved.Value!;
        // A one-day period is read by the hour only; its day rows are the sums of its hours.
        var oneDay = period.From == period.To;
        var (revenue, units, packages) = await PerformanceGroupsAsync(tenantId, period, IanaId(timezone), oneDay, cancellationToken);
        var rows = MergePerformanceRows(revenue, units, packages);
        // Every store the report can hold a row for, so a store waiting for credentials or switched off keeps its name.
        var excluded = DashboardRevenuePolicy.ExcludedConnectionStatuses;
        var channels = await db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && !excluded.Contains(x.Status) && x.Environment.ToUpper() == "PRODUCTION")
            .OrderBy(x => x.DisplayName)
            .Select(x => new DashboardChannelView(x.Id, x.PlatformCode, x.DisplayName, x.Status))
            .ToListAsync(cancellationToken);
        var current = rows.Where(x => x.Day >= period.From && x.Day <= period.To).ToList();
        var previous = rows.Where(x => x.Day >= period.PreviousFrom && x.Day <= period.PreviousTo).ToList();
        List<DashboardPerformanceHourView>? currentHours = null, previousHours = null;
        if (oneDay)
        {
            var hours = MergePerformanceHours(revenue, units, packages);
            var currentDay = period.From.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            currentHours = hours.Where(x => x.Hour.StartsWith(currentDay, StringComparison.Ordinal)).ToList();
            previousHours = hours.Where(x => !x.Hour.StartsWith(currentDay, StringComparison.Ordinal)).ToList();
        }
        // Orders of the period with a product line the panel could not read (UnreadableOrderLines), counted apart.
        // Same orders as the revenue (PerformanceOrders): production stores, not cancelled, by their order time.
        var currentStart = period.CurrentStart;
        var currentEnd = period.CurrentEnd;
        var cancelledStatuses = DashboardRevenuePolicy.CancelledStatuses;
        var currentPackages = MarketplaceSalesService.CurrentShipmentPackages(db).Where(package => package.TenantId == tenantId);
        var unreadableLineOrders = await db.Orders.AsNoTracking()
            .Where(order => order.TenantId == tenantId && order.OrderedAt >= currentStart && order.OrderedAt < currentEnd
                && !cancelledStatuses.Contains(order.DerivedStatus)
                && db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == order.ConnectionId
                    && !excluded.Contains(connection.Status) && connection.Environment.ToUpper() == "PRODUCTION")
                && currentPackages.Any(package => package.OrderId == order.Id
                    && package.Status != ShipmentPackageStatus.Cancelled && package.UnreadableLineCount > 0))
            .CountAsync(cancellationToken);
        var firstOrderDays = await FirstOrderDaysAsync(db, tenantId, channels.Select(x => x.ConnectionId).ToArray(), timezone, cancellationToken);
        return ServiceResult<DashboardPerformanceView>.Ok(new(period.From, period.To, period.PreviousFrom, period.PreviousTo,
            period.CurrentStart, period.CurrentEnd, period.PreviousStart, period.PreviousEnd, period.PartialDay, channels, current, previous, currentHours, previousHours,
            unreadableLineOrders, firstOrderDays));
    }

    // Each store's first imported order, as a day of the tenant's calendar: where the panel's data for that store begins.
    internal static async Task<Dictionary<Guid, DateOnly>> FirstOrderDaysAsync(AppDbContext db, Guid tenantId, Guid[] connectionIds, TimeZoneInfo timezone, CancellationToken cancellationToken)
    {
        if (connectionIds.Length == 0) return [];
        var firsts = await db.Orders.AsNoTracking()
            .Where(order => order.TenantId == tenantId && connectionIds.Contains(order.ConnectionId))
            .GroupBy(order => order.ConnectionId)
            .Select(group => new { group.Key, First = group.Min(order => order.OrderedAt) })
            .ToListAsync(cancellationToken);
        return firsts.ToDictionary(x => x.Key, x => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(x.First, timezone).DateTime));
    }

    // The day's cancellations (DashboardCancellationRowView) over the stores the revenue report counts.
    public async Task<ServiceResult<DashboardCancellationsView>> CancellationsAsync(Guid tenantId, DateOnly? day, CancellationToken cancellationToken)
    {
        var timezoneId = await db.Tenants.AsNoTracking().Where(x => x.Id == tenantId).Select(x => x.Timezone).SingleOrDefaultAsync(cancellationToken);
        var resolved = DashboardPerformancePeriod.Resolve(day, day, timeProvider.GetUtcNow(), ResolveTimezone(timezoneId));
        if (!resolved.Succeeded) return ServiceResult<DashboardCancellationsView>.Fail(resolved.Error!.Code, resolved.Error.Message, resolved.Error.Status);
        var period = resolved.Value!;
        var start = period.CurrentStart;
        // Today runs to now, a past day to its end.
        var end = period.CurrentEnd;
        var excluded = DashboardRevenuePolicy.ExcludedConnectionStatuses;
        var lines = await (
            from line in db.OrderLines.AsNoTracking()
            join order in db.Orders.AsNoTracking() on new { line.TenantId, Id = line.OrderId } equals new { order.TenantId, order.Id }
            join connection in db.PlatformConnections.AsNoTracking() on new { order.TenantId, Id = order.ConnectionId } equals new { connection.TenantId, connection.Id }
            where line.TenantId == tenantId && line.CancelledQuantity > 0
                && !excluded.Contains(connection.Status) && connection.Environment.ToUpper() == "PRODUCTION"
                && ((line.CancelledAt >= start && line.CancelledAt < end)
                    || (line.CancelledAt == null && line.CancelSeenAt >= start && line.CancelSeenAt < end))
            select new CancelledLine(order.Id, order.ConnectionId, order.DerivedStatus, line.CancelledQuantity, line.CancelledAt != null))
            .ToListAsync(cancellationToken);
        return ServiceResult<DashboardCancellationsView>.Ok(new(period.From, start, end, CancellationRows(lines)));
    }

    internal sealed record CancelledLine(Guid OrderId, Guid ConnectionId, string DerivedStatus, decimal Quantity, bool TimeKnown);

    // An order counts once: with a known time when any of its lines has one, whole when nothing of it is left open.
    internal static List<DashboardCancellationRowView> CancellationRows(IReadOnlyList<CancelledLine> lines) => lines
        .GroupBy(line => line.ConnectionId)
        .Select(store =>
        {
            var orders = store.GroupBy(line => line.OrderId).ToList();
            var known = orders.Where(order => order.Any(line => line.TimeKnown)).ToList();
            var wholeOrders = known.Where(order => DashboardRevenuePolicy.CancelledStatuses.Contains(order.First().DerivedStatus.ToUpperInvariant())).ToList();
            var knownUnits = store.Where(line => line.TimeKnown).Sum(line => line.Quantity);
            // The units of the orders cancelled whole, and the rest of the known ones: the units cancelled of the orders
            // that stay open (the İptal card's "M Adet Ürün" and its Kısmi İptal chip).
            var wholeUnits = wholeOrders.SelectMany(order => order).Where(line => line.TimeKnown).Sum(line => line.Quantity);
            return new DashboardCancellationRowView(store.Key, wholeOrders.Count, known.Count - wholeOrders.Count, knownUnits,
                orders.Count - known.Count, store.Where(line => !line.TimeKnown).Sum(line => line.Quantity),
                wholeUnits, knownUnits - wholeUnits);
        })
        .OrderBy(row => row.ConnectionId)
        .ToList();

    // Both periods in three grouped queries (revenue, product units, packages), one row per day × store × currency, or
    // per hour × store × currency when hourly. A day is the tenant's calendar day of the real order time (Trendyol's
    // stored time minus its offset).
    internal async Task<(List<RevenueGroup> Revenue, List<UnitGroup> Units, List<PackageGroup> Packages)> PerformanceGroupsAsync(Guid tenantId, DashboardPerformancePeriod period, string timezone, bool hourly, CancellationToken cancellationToken)
    {
        var orders = PerformanceOrders(db, tenantId, period, timezone, hourly);
        var revenue = await RevenueQuery(orders).ToListAsync(cancellationToken);
        var units = await UnitQuery(db, tenantId, orders).ToListAsync(cancellationToken);
        var packages = await PackageQuery(db, orders).ToListAsync(cancellationToken);
        return (revenue, units, packages);
    }

    internal static List<DashboardPerformanceHourView> MergePerformanceHours(IReadOnlyList<RevenueGroup> revenue, IReadOnlyList<UnitGroup> units, IReadOnlyList<PackageGroup> packages) => revenue
        .GroupBy(x => (x.Day, x.ConnectionId, x.Currency))
        .Select(group => new DashboardPerformanceHourView(
            group.Key.Day.ToString("yyyy-MM-dd'T'HH':00'", CultureInfo.InvariantCulture), group.Key.ConnectionId, group.Key.Currency,
            group.Sum(x => x.Amount), group.Sum(x => x.Orders),
            units.Where(x => x.Day == group.Key.Day && x.ConnectionId == group.Key.ConnectionId && x.Currency == group.Key.Currency).Sum(x => x.Quantity),
            packages.Where(x => x.Day == group.Key.Day && x.ConnectionId == group.Key.ConnectionId && x.Currency == group.Key.Currency).Sum(x => x.Count),
            group.Sum(x => x.ReturnedAmount), group.Sum(x => x.ReturnedOrders)))
        .OrderBy(x => x.Hour, StringComparer.Ordinal).ThenBy(x => x.ConnectionId).ThenBy(x => x.Currency)
        .ToList();

    // Amount is what was sold and kept; ReturnedAmount what went back (a whole returned order, or the returned part of one).
    // Orders counts every order with an amount, returned ones too: the panel's Ciro is Amount + ReturnedAmount, so its
    // Ortalama Sepet (Ciro ÷ Orders) divides the same orders' money by the same orders, as the report's Satış Tutarı does.
    internal sealed record RevenueGroup(DateTime Day, Guid ConnectionId, string Currency, decimal Amount, int Orders, decimal ReturnedAmount, int ReturnedOrders);
    internal sealed record UnitGroup(DateTime Day, Guid ConnectionId, string Currency, decimal Quantity);
    internal sealed record PackageGroup(DateTime Day, Guid ConnectionId, string Currency, int Count);

    internal static IQueryable<RevenueGroup> RevenueQuery(IQueryable<PerformanceOrderRow> orders) => orders
        .Select(x => new
        {
            x.Day,
            x.ConnectionId,
            x.Currency,
            Kept = x.Returned ? 0m : (x.Amount > x.ReturnedAmount ? x.Amount - x.ReturnedAmount : 0m),
            Counted = x.Amount > 0 ? 1 : 0,
            Back = x.Returned ? x.Amount : (x.ReturnedAmount < x.Amount ? x.ReturnedAmount : x.Amount),
            BackCounted = x.Returned || x.ReturnedAmount > 0 ? 1 : 0
        })
        .GroupBy(x => new { x.Day, x.ConnectionId, x.Currency })
        .Select(group => new RevenueGroup(group.Key.Day, group.Key.ConnectionId, group.Key.Currency,
            group.Sum(x => x.Kept), group.Sum(x => x.Counted), group.Sum(x => x.Back), group.Sum(x => x.BackCounted)));

    // Units still ordered and kept: a line's cancelled and returned quantities are not sold products, unless the return
    // does not count (DashboardRevenuePolicy.OrdersWithUnbookedReturn).
    internal static IQueryable<UnitGroup> UnitQuery(AppDbContext db, Guid tenantId, IQueryable<PerformanceOrderRow> orders) =>
        from row in orders
        join line in db.OrderLines.AsNoTracking() on new { row.TenantId, OrderId = row.Id } equals new { line.TenantId, line.OrderId }
        join acceptedLine in AcceptedReturnQuantities(db, tenantId) on line.Id equals acceptedLine.OrderLineId into acceptedLines
        from acceptedLine in acceptedLines.DefaultIfEmpty()
        where !row.Returned
        let active = line.OrderedQuantity - line.CancelledQuantity
        let accepted = !row.ReturnBooked ? 0m : (decimal?)acceptedLine.Quantity ?? 0m
        let returned = row.ReturnBooked ? line.ReturnedQuantity : 0m
        let back = returned > accepted ? returned : accepted
        group new { active, back } by new { row.Day, row.ConnectionId, row.Currency } into grouped
        select new UnitGroup(grouped.Key.Day, grouped.Key.ConnectionId, grouped.Key.Currency,
            grouped.Sum(x => x.active > x.back ? x.active - x.back : 0m));

    // Packages as the order screens count them: current packages only (no split parents or placeholders), not cancelled
    // and not sent back (a package sent back whose return does not count keeps its sale, and counts).
    internal static IQueryable<PackageGroup> PackageQuery(AppDbContext db, IQueryable<PerformanceOrderRow> orders) =>
        from row in orders
        join package in MarketplaceSalesService.CurrentShipmentPackages(db) on new { row.TenantId, OrderId = row.Id } equals new { package.TenantId, package.OrderId }
        where !row.Returned && package.Status != ShipmentPackageStatus.Cancelled && (package.Status != ShipmentPackageStatus.Returned || !row.ReturnBooked)
        group package by new { row.Day, row.ConnectionId, row.Currency } into grouped
        select new PackageGroup(grouped.Key.Day, grouped.Key.ConnectionId, grouped.Key.Currency, grouped.Count());

    internal static List<DashboardPerformanceRowView> MergePerformanceRows(IReadOnlyList<RevenueGroup> revenue, IReadOnlyList<UnitGroup> units, IReadOnlyList<PackageGroup> packages)
    {
        return revenue
            .GroupBy(x => (Day: DateOnly.FromDateTime(x.Day), x.ConnectionId, x.Currency))
            .Select(group =>
            {
                var key = group.Key;
                return new DashboardPerformanceRowView(
                    key.Day, key.ConnectionId, key.Currency,
                    group.Sum(x => x.Amount), group.Sum(x => x.Orders),
                    units.Where(x => DateOnly.FromDateTime(x.Day) == key.Day && x.ConnectionId == key.ConnectionId && x.Currency == key.Currency).Sum(x => x.Quantity),
                    packages.Where(x => DateOnly.FromDateTime(x.Day) == key.Day && x.ConnectionId == key.ConnectionId && x.Currency == key.Currency).Sum(x => x.Count),
                    group.Sum(x => x.ReturnedAmount), group.Sum(x => x.ReturnedOrders));
            })
            .OrderBy(x => x.Day).ThenBy(x => x.ConnectionId).ThenBy(x => x.Currency)
            .ToList();
    }

    // Set through an object initializer, not a constructor, so the queries composed on it can still be translated.
    internal sealed class PerformanceOrderRow
    {
        public Guid Id { get; init; }
        public Guid TenantId { get; init; }
        public Guid ConnectionId { get; init; }
        public string Currency { get; init; } = "TRY";
        public decimal Amount { get; init; }
        public decimal ReturnedAmount { get; init; }
        public bool Returned { get; init; }
        // False while the order's return does not count (DashboardRevenuePolicy.OrdersWithUnbookedReturn).
        public bool ReturnBooked { get; init; } = true;
        public DateTime Day { get; init; }
    }

    // One row per order of both periods. The amount is the order's current packages that are not cancelled (a
    // Trendyol order total also holds its cancelled packages); an order whose packages carry no amount keeps the
    // order total. The returned amount is the larger of the packages sent back and the returned share of the lines
    // (returned quantities and accepted return claims), so a partial return is taken off too. A Trendyol micro-export
    // return its statement has not refunded takes nothing off, as in the reports (DashboardRevenuePolicy.OrdersWithUnbookedReturn).
    internal static IQueryable<PerformanceOrderRow> PerformanceOrders(AppDbContext db, Guid tenantId, DashboardPerformancePeriod period, string timezone, bool hourly = false)
    {
        var cancelled = DashboardRevenuePolicy.CancelledStatuses;
        var returnedStatuses = DashboardRevenuePolicy.ReturnedStatuses;
        var excludedConnections = DashboardRevenuePolicy.ExcludedConnectionStatuses;
        var previousStart = period.PreviousStart;
        var previousEnd = period.PreviousEnd;
        var currentStart = period.CurrentStart;
        var currentEnd = period.CurrentEnd;
        var orders = from order in db.Orders.AsNoTracking()
                     join connection in db.PlatformConnections.AsNoTracking() on new { order.TenantId, Id = order.ConnectionId } equals new { connection.TenantId, connection.Id }
                     // Every store the tenant had counts, also one waiting for new credentials or switched off; only stores
                     // whose data was hidden or deleted are left out.
                     where order.TenantId == tenantId
                         && !excludedConnections.Contains(connection.Status)
                         // Test-environment stores (Hepsiburada SIT and the like) are not sales: the reports leave them out too.
                         && connection.Environment.ToUpper() == "PRODUCTION"
                         && !cancelled.Contains(order.DerivedStatus)
                         && (order.NetAmount > 0 || order.GrossAmount > 0)
                     let realAt = order.OrderedAt
                     where (realAt >= previousStart && realAt < previousEnd) || (realAt >= currentStart && realAt < currentEnd)
                     select order;
        return from revenue in OrderRevenueQuery.Figures(db, tenantId, orders)
               let order = revenue.Order
               let realAt = order.OrderedAt
               let linesBack = revenue.LineValue > 0 ? revenue.Amount * revenue.LineBack / revenue.LineValue : 0m
               select new PerformanceOrderRow
               {
                   Id = order.Id,
                   TenantId = order.TenantId,
                   ConnectionId = order.ConnectionId,
                   Currency = order.Currency,
                   Amount = revenue.Amount,
                   ReturnedAmount = revenue.PackagesBack > linesBack ? revenue.PackagesBack : linesBack,
                   Returned = revenue.ReturnBooked && returnedStatuses.Contains(order.DerivedStatus),
                   ReturnBooked = revenue.ReturnBooked,
                   // Day is the local calendar day, or the local hour for an hourly report.
                   Day = hourly
                       ? TimeZoneInfo.ConvertTimeBySystemTimeZoneId(realAt.UtcDateTime, timezone).Date.AddHours(TimeZoneInfo.ConvertTimeBySystemTimeZoneId(realAt.UtcDateTime, timezone).Hour)
                       : TimeZoneInfo.ConvertTimeBySystemTimeZoneId(realAt.UtcDateTime, timezone).Date
               };
    }

    // Each order line's quantity taken back by an accepted return claim, by the invoice's rule (AcceptedReturnPolicy):
    // the overview and the reports count a unit as returned exactly when the sale invoice leaves it out.
    internal static IQueryable<AcceptedReturnQuantity> AcceptedReturnQuantities(AppDbContext db, Guid tenantId) =>
        AcceptedReturnPolicy.ClaimLines(db, tenantId)
            .Where(AcceptedReturnPolicy.LineCountsInDatabase)
            .GroupBy(returned => returned.OrderLineId)
            .Select(group => new AcceptedReturnQuantity { OrderLineId = group.Key, Quantity = group.Sum(returned => returned.Quantity) });

    internal sealed class AcceptedReturnQuantity
    {
        public Guid OrderLineId { get; init; }
        public decimal Quantity { get; init; }
    }

    public async Task RebuildTenantAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        if (!await db.Tenants.AsNoTracking().AnyAsync(x => x.Id == tenantId, cancellationToken)) return;
        var now = timeProvider.GetUtcNow();
        var rateLimitWindowStart = now.AddHours(-DashboardMetricPolicy.OperationalRateLimitWindowHours);

        // Counts only: every number is a GROUP BY or COUNT in the database, nothing is loaded row by row.
        var pending = await PendingOrderMetricsQuery(db, tenantId, now).GroupBy(x => x.ConnectionId).Select(x => new { x.Key, Count = x.Count() }).ToListAsync(cancellationToken);
        var late = await LateOrderMetricsQuery(db, tenantId, now).GroupBy(x => x.ConnectionId).Select(x => new { x.Key, Count = x.Count() }).ToListAsync(cancellationToken);
        var returns = await PendingReturnMetricsQuery(db, tenantId, now).GroupBy(x => x.ConnectionId).Select(x => new { x.Key, Count = x.Count() }).ToListAsync(cancellationToken);
        var pendingUnits = await PendingUnitsAsync(tenantId, now, cancellationToken);
        var (deadJobCount, manualReviewJobCount) = await OpenFailureCountsAsync(tenantId, cancellationToken);
        var recentJobCount = await db.IntegrationJobs.AsNoTracking().CountAsync(x => x.TenantId == tenantId && x.CreatedAt >= rateLimitWindowStart, cancellationToken);

        var breakdown = new DashboardBreakdown(
            pending.ToDictionary(x => x.Key.ToString("D"), x => x.Count),
            late.ToDictionary(x => x.Key.ToString("D"), x => x.Count),
            returns.ToDictionary(x => x.Key.ToString("D"), x => x.Count),
            pendingUnits);
        var snapshot = await db.DashboardSnapshots.SingleOrDefaultAsync(x => x.TenantId == tenantId, cancellationToken);
        var existed = snapshot is not null;
        if (snapshot is null)
        {
            snapshot = new DashboardSnapshot { TenantId = tenantId, Version = 1 };
            db.DashboardSnapshots.Add(snapshot);
        }
        else snapshot.Version++;
        var breakdownJson = WriteBreakdown(breakdown);
        var badgesChanged = snapshot.PendingOrders != pending.Sum(x => x.Count) || snapshot.LateOrders != late.Sum(x => x.Count)
            || snapshot.PendingReturns != returns.Sum(x => x.Count) || !SameBreakdown(ReadBreakdown(snapshot.PendingByPlatformJson), breakdown)
            || snapshot.DeadJobCount != deadJobCount || snapshot.ManualReviewJobCount != manualReviewJobCount;
        snapshot.PendingOrders = pending.Sum(x => x.Count);
        snapshot.LateOrders = late.Sum(x => x.Count);
        snapshot.PendingReturns = returns.Sum(x => x.Count);
        snapshot.PendingByPlatformJson = breakdownJson;
        snapshot.DeadJobCount = deadJobCount;
        snapshot.ManualReviewJobCount = manualReviewJobCount;
        snapshot.RecentJobCount = recentJobCount;
        snapshot.UpdatedAt = now;
        // The data change that made this rebuild was announced before it ran, so open panels read the old counts.
        // When the counts the menu badges and cards show moved, the rebuilt snapshot is announced too (O19). The
        // refresher does not take this event for a data change, so it cannot start another rebuild.
        if (existed && badgesChanged)
            db.IntegrationOutboxEvents.Add(new IntegrationOutboxEvent
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ResourceType = DashboardSnapshotRefreshPolicy.ResourceType,
                OperationType = "updated",
                AggregateType = DashboardSnapshotRefreshPolicy.SnapshotAggregateType,
                AggregateId = tenantId,
                AggregateVersion = snapshot.Version,
                PayloadJson = JsonSerializer.Serialize(new { aggregateType = DashboardSnapshotRefreshPolicy.SnapshotAggregateType, aggregateId = tenantId, version = snapshot.Version }),
                CreatedAt = now,
                NextAttemptAt = now
            });
        await db.SaveChangesAsync(cancellationToken);
    }

    // The three per-store breakdowns live in the snapshot's one JSON column. A snapshot written before they were
    // grouped by store holds a flat name → count map; it is ignored until the next rebuild.
    // PendingUnits: the pending orders' products per store; null in a snapshot written before it was kept.
    internal sealed record DashboardBreakdown(IReadOnlyDictionary<string, int> Pending, IReadOnlyDictionary<string, int> Late, IReadOnlyDictionary<string, int> Returns, IReadOnlyDictionary<string, decimal>? PendingUnits = null);

    internal static string WriteBreakdown(DashboardBreakdown breakdown) => JsonSerializer.Serialize(breakdown, BreakdownJson);

    // The column is jsonb, so PostgreSQL hands it back in its own key order and spacing: compared as counts, not text.
    internal static bool SameBreakdown(DashboardBreakdown left, DashboardBreakdown right)
    {
        static bool Same(IReadOnlyDictionary<string, int> a, IReadOnlyDictionary<string, int> b) =>
            a.Count == b.Count && a.All(item => b.TryGetValue(item.Key, out var value) && value == item.Value);
        static bool SameUnits(IReadOnlyDictionary<string, decimal>? a, IReadOnlyDictionary<string, decimal>? b) =>
            a is null || b is null ? a is null && b is null : a.Count == b.Count && a.All(item => b.TryGetValue(item.Key, out var value) && value == item.Value);
        return Same(left.Pending, right.Pending) && Same(left.Late, right.Late) && Same(left.Returns, right.Returns) && SameUnits(left.PendingUnits, right.PendingUnits);
    }

    internal static DashboardBreakdown ReadBreakdown(string? json)
    {
        var empty = new Dictionary<string, int>();
        if (string.IsNullOrWhiteSpace(json)) return new(empty, empty, empty);
        try
        {
            using var document = JsonDocument.Parse(json);
            // The snapshot is written with the record's own names ("Pending"); the name is matched without case.
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || document.RootElement.EnumerateObject().FirstOrDefault(property => string.Equals(property.Name, "pending", StringComparison.OrdinalIgnoreCase)).Value.ValueKind != JsonValueKind.Object)
                return new(empty, empty, empty);
            var parsed = JsonSerializer.Deserialize<DashboardBreakdown>(json, BreakdownJson);
            return new(parsed?.Pending ?? empty, parsed?.Late ?? empty, parsed?.Returns ?? empty, parsed?.PendingUnits);
        }
        catch (JsonException) { return new(empty, empty, empty); }
    }

    private static DashboardMetricsView EmptyMetrics() => new(0, 0, 0, new Dictionary<string, int>(), new Dictionary<string, int>(), new Dictionary<string, int>());

    // PostgreSQL wants the IANA name; a Windows id from an old setting is converted.
    internal static string IanaId(TimeZoneInfo timezone)
    {
        if (timezone.HasIanaId) return timezone.Id;
        return TimeZoneInfo.TryConvertWindowsIdToIanaId(timezone.Id, out var iana) ? iana : "UTC";
    }

    internal static TimeZoneInfo ResolveTimezone(string? timezone)
    {
        if (string.IsNullOrWhiteSpace(timezone)) return TimeZoneInfo.Utc;
        try { return TimeZoneInfo.FindSystemTimeZoneById(timezone); }
        catch (TimeZoneNotFoundException)
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(timezone == "Europe/Istanbul" ? "Turkey Standard Time" : "Europe/Istanbul"); }
            catch (TimeZoneNotFoundException) { return TimeZoneInfo.Utc; }
        }
        catch (InvalidTimeZoneException) { return TimeZoneInfo.Utc; }
    }
}

// What the performance panel counts as revenue. Owner decision (20 Oct 2026): revenue is the net sale; cancelled orders
// and packages are left out; what was returned is left out of revenue and shown on its own line. The net sale is what the
// customer paid plus the marketplace's own discount (OrderLine.PlatformDiscount), which the marketplace pays the seller:
// Trendyol's Net Satış is the list price less the seller's discount only (1-2 Nov 2026: 18,655.38, the panel 18,505.38
// before, the 150.00 being one order's Trendyol discount).
public static class DashboardRevenuePolicy
{
    public static readonly string[] CancelledStatuses = ["CANCELLED", "CANCELED"];
    public static readonly string[] ReturnedStatuses = ["RETURNED"];
    // A store's past sales stay in the report while it waits for new credentials or is switched off; only a
    // store whose data the owner hid, or deleted, leaves it.
    public static readonly string[] ExcludedConnectionStatuses = ["DELETED", "HIDDEN"];
    // A return claim takes its units off the sale by the invoice's rule: AcceptedReturnPolicy.

    public static decimal Amount(decimal netAmount, decimal grossAmount) => netAmount > 0 ? netAmount : grossAmount;
    // Trendyol micro-export orders (a storefront other than Turkey's) whose statement records no refund. Their return (claim,
    // returned line or package, returned status) takes nothing off: Trendyol keeps the sale and takes a weekly overseas
    // return fee off the payout instead (owner, 29 Oct 2026; 7-13 Sep 2026, a Romanian order of 584.75 TL). The overview
    // and the reports both read this, so the two pages count such a return alike.
    internal static IQueryable<Guid> OrdersWithUnbookedReturn(AppDbContext db, Guid tenantId) =>
        db.Orders.AsNoTracking()
            .Where(order => order.TenantId == tenantId && order.StoreFrontCode != null && order.StoreFrontCode != "" && order.StoreFrontCode != "TR"
                && !db.MarketplaceFinanceTransactions.Any(entry => entry.TenantId == tenantId && entry.ConnectionId == order.ConnectionId
                    && entry.OrderNumber == order.OrderNumber && entry.Category == MarketplaceFinanceCategories.Return))
            .Select(order => order.Id);
}

// One order's revenue figures, as the overview (DashboardReadService.PerformanceOrders) and the reports
// (ReportsService.OrderRows) both read them: one formula for both pages. Every per-order figure is read once, in one
// grouped subquery per source joined to the order: EF repeats a `let` that reads a subquery wherever it is used, which
// made the overview's revenue statement 815 KB with 1,434 package subqueries (180-270 ms of planning alone).
internal static class OrderRevenueQuery
{
    // Set through object initializers, not constructors, so the queries composed on them can still be translated.
    internal sealed class OrderFigures
    {
        public Order Order { get; init; } = null!;
        // DashboardRevenuePolicy.Amount: what the customer paid plus the marketplace's own discount on the lines that are
        // not cancelled; the price before discounts only when no net is known. Never above the list price.
        public decimal Amount { get; init; }
        // The current packages not cancelled at their list price (the order's own when none carries an amount).
        public decimal ListAmount { get; init; }
        // The lines at the same base as the amount: the price paid plus the marketplace's own discount.
        public decimal LineValue { get; init; }
        // What the packages sent back were paid, with the marketplace's own discount on their lines (0 while the order's
        // return does not count or its packages carry no amount).
        public decimal PackagesBack { get; init; }
        // The value of the lines that went back (returned quantities and accepted return claims), at the base of LineValue.
        public decimal LineBack { get; init; }
        // False while the order's return does not count (DashboardRevenuePolicy.OrdersWithUnbookedReturn).
        public bool ReturnBooked { get; init; }
        // ShipmentPackage.UnreadableLineCount of the current packages not cancelled.
        public int UnreadableLines { get; init; }
    }

    internal sealed class PackageTotals
    {
        public Guid OrderId { get; init; }
        public int Priced { get; init; }
        public decimal Paid { get; init; }
        public decimal Listed { get; init; }
        public decimal Back { get; init; }
        public int Unreadable { get; init; }
    }

    internal sealed class ReturnedDiscount
    {
        public Guid OrderId { get; init; }
        public decimal Discount { get; init; }
    }

    internal sealed class LineTotals
    {
        public Guid OrderId { get; init; }
        public decimal PlatformDiscount { get; init; }
        public decimal Value { get; init; }
        public decimal Back { get; init; }
        public decimal BackUnbooked { get; init; }
    }

    internal sealed class UnbookedOrder
    {
        public Guid? Id { get; init; }
    }

    // The given orders with their revenue figures.
    internal static IQueryable<OrderFigures> Figures(AppDbContext db, Guid tenantId, IQueryable<Order> orders) =>
        from order in orders
        join unbooked in UnbookedReturns(db, tenantId) on (Guid?)order.Id equals unbooked.Id into unbookedOrders
        from unbooked in unbookedOrders.DefaultIfEmpty()
        join packageTotal in Packages(db, tenantId) on order.Id equals packageTotal.OrderId into packageGroups
        from packageTotal in packageGroups.DefaultIfEmpty()
        join returnedDiscount in ReturnedDiscounts(db, tenantId) on order.Id equals returnedDiscount.OrderId into discountGroups
        from returnedDiscount in discountGroups.DefaultIfEmpty()
        join lineTotal in Lines(db, tenantId) on order.Id equals lineTotal.OrderId into lineGroups
        from lineTotal in lineGroups.DefaultIfEmpty()
        let priced = ((int?)packageTotal.Priced ?? 0) > 0
        let paid = priced ? (decimal?)packageTotal.Paid ?? 0m : (order.NetAmount > 0 ? order.NetAmount : order.GrossAmount)
        let listAmount = priced ? (decimal?)packageTotal.Listed ?? 0m : (order.GrossAmount > 0 ? order.GrossAmount : order.NetAmount)
        let platformDiscount = (decimal?)lineTotal.PlatformDiscount ?? 0m
        let lineValue = (decimal?)lineTotal.Value ?? 0m
        // Hepsiburada's list is the price paid (HepsiburadaJsonMapper.PlatformDiscount), so its own discount is bounded by
        // the lines' value at that base. An amount that already is the list price (no net known) takes nothing more.
        let ceiling = listAmount > paid ? (listAmount > lineValue ? listAmount : lineValue) : (paid > lineValue ? paid : lineValue)
        // A Trendyol micro-export order's return (claim, returned line or package, returned status) counts once Trendyol's
        // statement records the refund (DashboardRevenuePolicy.OrdersWithUnbookedReturn).
        let returnBooked = unbooked.Id == null
        select new OrderFigures
        {
            Order = order,
            Amount = paid + platformDiscount > ceiling ? ceiling : paid + platformDiscount,
            ListAmount = listAmount,
            LineValue = lineValue,
            PackagesBack = priced && returnBooked
                ? ((decimal?)packageTotal.Back ?? 0m) + ((decimal?)returnedDiscount.Discount ?? 0m)
                : 0m,
            LineBack = returnBooked ? (decimal?)lineTotal.Back ?? 0m : (decimal?)lineTotal.BackUnbooked ?? 0m,
            ReturnBooked = returnBooked,
            UnreadableLines = (int?)packageTotal.Unreadable ?? 0
        };

    internal static IQueryable<UnbookedOrder> UnbookedReturns(AppDbContext db, Guid tenantId) =>
        DashboardRevenuePolicy.OrdersWithUnbookedReturn(db, tenantId).Select(id => new UnbookedOrder { Id = id });

    // The current packages: whether any carries an amount; what the ones not cancelled were paid and listed at, and the
    // product lines they hold that could not be read; what the ones sent back were paid.
    internal static IQueryable<PackageTotals> Packages(AppDbContext db, Guid tenantId) =>
        MarketplaceSalesService.CurrentShipmentPackages(db).Where(package => package.TenantId == tenantId)
            .GroupBy(package => package.OrderId)
            .Select(group => new PackageTotals
            {
                OrderId = group.Key,
                Priced = group.Count(package => package.NetAmount > 0 || package.GrossAmount > 0),
                Paid = group.Where(package => package.Status != ShipmentPackageStatus.Cancelled).Sum(package => package.NetAmount > 0 ? package.NetAmount : package.GrossAmount),
                Listed = group.Where(package => package.Status != ShipmentPackageStatus.Cancelled).Sum(package => package.GrossAmount > 0 ? package.GrossAmount : package.NetAmount),
                Back = group.Where(package => package.Status == ShipmentPackageStatus.Returned).Sum(package => package.NetAmount > 0 ? package.NetAmount : package.GrossAmount),
                Unreadable = group.Where(package => package.Status != ShipmentPackageStatus.Cancelled).Sum(package => package.UnreadableLineCount)
            });

    // The marketplace's own discount on the lines of the packages sent back.
    internal static IQueryable<ReturnedDiscount> ReturnedDiscounts(AppDbContext db, Guid tenantId) =>
        from package in MarketplaceSalesService.CurrentShipmentPackages(db).Where(package => package.TenantId == tenantId)
        where package.Status == ShipmentPackageStatus.Returned
        join allocation in db.PackageLineAllocations.AsNoTracking().Where(allocation => allocation.TenantId == tenantId) on package.Id equals allocation.PackageId
        join line in db.OrderLines.AsNoTracking().Where(line => line.TenantId == tenantId) on allocation.OrderLineId equals line.Id
        where line.PlatformDiscount != null
        group line.PlatformDiscount!.Value * allocation.AllocatedQuantity by package.OrderId into grouped
        select new ReturnedDiscount { OrderId = grouped.Key, Discount = grouped.Sum() };

    // The lines: the marketplace's own discount on what is not cancelled, their value at the same base as the amount
    // (the price paid plus that discount), and the value of what went back (returned quantities and accepted return
    // claims), also as it stands while the order's return does not count (nothing returned or accepted).
    internal static IQueryable<LineTotals> Lines(AppDbContext db, Guid tenantId) =>
        from line in db.OrderLines.AsNoTracking().Where(line => line.TenantId == tenantId)
        join acceptedLine in DashboardReadService.AcceptedReturnQuantities(db, tenantId) on line.Id equals acceptedLine.OrderLineId into acceptedLines
        from acceptedLine in acceptedLines.DefaultIfEmpty()
        group new
        {
            line.PlatformDiscount,
            UnitPrice = line.UnitPrice + (line.PlatformDiscount ?? 0m),
            Active = line.OrderedQuantity - line.CancelledQuantity,
            line.ReturnedQuantity,
            Accepted = (decimal?)acceptedLine.Quantity ?? 0m
        } by line.OrderId into grouped
        select new LineTotals
        {
            OrderId = grouped.Key,
            PlatformDiscount = grouped.Where(line => line.PlatformDiscount != null).Sum(line => line.PlatformDiscount!.Value * line.Active),
            Value = grouped.Sum(line => line.UnitPrice * line.Active),
            Back = grouped.Sum(line => line.UnitPrice * Math.Min(line.Active, Math.Max(line.ReturnedQuantity, line.Accepted))),
            BackUnbooked = grouped.Sum(line => line.UnitPrice * Math.Min(line.Active, 0m))
        };
}

// The chosen calendar days and the previous period of equal length. "Today" alone runs until now and is compared with
// yesterday until the same time of day; a period of several days counts today as a day and is compared with whole
// days (owner's call, 21 Oct 2026: the 30 days end on the 21st, not at the current hour).
public sealed record DashboardPerformancePeriod(
    DateOnly From,
    DateOnly To,
    DateOnly PreviousFrom,
    DateOnly PreviousTo,
    DateTimeOffset CurrentStart,
    DateTimeOffset CurrentEnd,
    DateTimeOffset PreviousStart,
    DateTimeOffset PreviousEnd,
    bool PartialDay)
{
    public const int MaximumDays = 366;

    public static ServiceResult<DashboardPerformancePeriod> Resolve(DateOnly? from, DateOnly? to, DateTimeOffset now, TimeZoneInfo timezone)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, timezone).Date);
        var end = to ?? today;
        var start = from ?? end;
        if (start > end) return ServiceResult<DashboardPerformancePeriod>.Fail("REVENUE_RANGE_INVALID", "Başlangıç tarihi bitiş tarihinden sonra olamaz.", 400);
        if (start > today) return ServiceResult<DashboardPerformancePeriod>.Fail("REVENUE_RANGE_INVALID", "Rapor dönemi gelecekte başlayamaz.", 400);
        if (end > today) end = today;
        var days = end.DayNumber - start.DayNumber + 1;
        if (days > MaximumDays) return ServiceResult<DashboardPerformancePeriod>.Fail("REVENUE_RANGE_TOO_LARGE", $"Ciro aralığı en fazla {MaximumDays} gün olabilir.", 400);

        var currentStart = LocalMidnight(start, timezone);
        var dayAfter = LocalMidnight(end.AddDays(1), timezone);
        var partial = dayAfter > now;
        var currentEnd = partial ? now : dayAfter;
        var previousFrom = start.AddDays(-days);
        var previousStart = LocalMidnight(previousFrom, timezone);
        return ServiceResult<DashboardPerformancePeriod>.Ok(new(start, end, previousFrom, end.AddDays(-days),
            currentStart, currentEnd, previousStart, days > 1 ? LocalMidnight(end.AddDays(1 - days), timezone) : previousStart + (currentEnd - currentStart), partial));
    }

    private static DateTimeOffset LocalMidnight(DateOnly day, TimeZoneInfo timezone) =>
        new(TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified), timezone), TimeSpan.Zero);
}
