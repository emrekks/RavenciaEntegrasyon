using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using MarketplaceHub.Infrastructure.Jobs.Handlers;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Hakediş (PayoutContracts.cs): Trendyol's statement records and payouts and Pazarama's payment agreements, read as
// stored. The rules that turn a record into money and a status are in PayoutBuilder.
public sealed class PayoutsService(AppDbContext db, TimeProvider timeProvider) : IPayoutsService
{
    internal const int DaysBack = 90;
    private const int LinesPageSize = 100;
    private static readonly string[] Platforms = [PlatformCodes.Trendyol, PlatformCodes.Pazarama, PlatformCodes.N11, PlatformCodes.Hepsiburada];

    public async Task<ServiceResult<PayoutView>> SummaryAsync(Guid tenantId, PayoutQuery query, CancellationToken cancellationToken)
    {
        var (stores, today) = await ScopeAsync(tenantId, query, cancellationToken);
        var ids = stores.Keys.Where(id => Platforms.Contains(stores[id].PlatformCode)).ToArray();
        var since = PayoutBuilder.DayStart(today.AddDays(-DaysBack));
        var rows = await Rows(tenantId, ids)
            // Every record not paid yet (the balance), and the last days' payouts with what they paid.
            .Where(x => x.PaymentOrderId == null || x.PaymentDate >= since || x.Source == MarketplaceFinanceSources.MoneyMovements && x.TransactionDate >= since
                || x.PaymentOrderId != null && db.MarketplacePayoutOrders.Any(payout => payout.TenantId == tenantId && payout.ConnectionId == x.ConnectionId
                    && payout.ExternalId == x.PaymentOrderId && payout.PayoutDate >= since))
            .ToListAsync(cancellationToken);
        rows = PayoutBuilder.WithPazaramaCargoDebts(await WithCargoRegionsAsync(tenantId, rows, cancellationToken), today);
        var payouts = await db.MarketplacePayoutOrders.AsNoTracking()
            .Where(x => x.TenantId == tenantId && ids.Contains(x.ConnectionId) && x.PayoutDate >= since)
            .Select(x => new PayoutOrderRow(x.ConnectionId, x.ExternalId, x.Amount, x.PayoutDate, x.RegionCode, x.RegionName, x.LinesReadAt != null))
            .ToListAsync(cancellationToken);
        var synced = await db.MarketplaceFinanceSyncStates.AsNoTracking()
            .Where(x => x.TenantId == tenantId && ids.Contains(x.ConnectionId))
            .ToDictionaryAsync(x => x.ConnectionId, x => x.LastSyncedAt, cancellationToken);
        // Pazarama, n11 and Hepsiburada keep no sync state: a store with records read is read, its last read the newest record's.
        var pazaramaRead = await db.MarketplaceFinanceTransactions.AsNoTracking()
            .Where(x => x.TenantId == tenantId && ids.Contains(x.ConnectionId) && (x.Source == PazaramaFinanceSyncJobHandler.Source || x.Source == N11SettlementSyncJobHandler.Source || x.Source == HepsiburadaFinanceSyncJobHandler.Source))
            .GroupBy(x => x.ConnectionId).Select(group => new { group.Key, Last = group.Max(x => x.UpdatedAt) })
            .ToDictionaryAsync(x => x.Key, x => (DateTimeOffset?)x.Last, cancellationToken);
        var coverage = stores.Values.OrderBy(x => x.PlatformCode).ThenBy(x => x.StoreName).Select(store =>
        {
            if (!Platforms.Contains(store.PlatformCode)) return new PayoutCoverageView(store.Id, store.PlatformCode, store.StoreName, "NOT_SUPPORTED", null);
            var last = synced.GetValueOrDefault(store.Id) ?? pazaramaRead.GetValueOrDefault(store.Id);
            return new PayoutCoverageView(store.Id, store.PlatformCode, store.StoreName, last is null ? "NOT_READ" : "READ", last);
        }).ToList();
        // The orders on their way to the customer (not in the balance yet). Only lira orders: another currency would need a rate.
        var pendingStatuses = PayoutBuilder.PendingDeliveryStatuses;
        var pending = await db.Orders.AsNoTracking()
            .Where(x => x.TenantId == tenantId && ids.Contains(x.ConnectionId) && pendingStatuses.Contains(x.DerivedStatus) && x.Currency == "TRY")
            // A month-old Hepsiburada order with no package that still reads open is left out, as Genel Bakış's Bekleyen
            // Siparişler does (DashboardReadService.PendingOrderMetricsQuery).
            .ExcludeStaleUnpackaged(db, tenantId, timeProvider.GetUtcNow())
            .Select(x => new PendingOrderRow(x.ConnectionId, x.StoreFrontCode, x.NetAmount))
            .ToListAsync(cancellationToken);
        var listed = await ListedAsync(tenantId, rows, cancellationToken);
        var forecast = await ForecastAsync(tenantId, stores, PayoutBuilder.Stage(rows, listed, today), cancellationToken);
        return ServiceResult<PayoutView>.Ok(PayoutBuilder.Build(rows, payouts, stores, today, DaysBack, coverage, pending, forecast, listed));
    }

    // Which of the payout ids on the records are stored payouts (any day): the others are payouts to come (PayoutBuilder.Stage).
    private async Task<HashSet<(Guid ConnectionId, string PayoutId)>> ListedAsync(Guid tenantId, IReadOnlyList<PayoutRow> rows, CancellationToken cancellationToken)
    {
        var ids = rows.Where(x => !string.IsNullOrEmpty(x.PaymentOrderId)).Select(x => x.PaymentOrderId!).Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0) return [];
        var connections = rows.Select(x => x.ConnectionId).Distinct().ToArray();
        return (await db.MarketplacePayoutOrders.AsNoTracking()
                .Where(x => x.TenantId == tenantId && connections.Contains(x.ConnectionId) && ids.Contains(x.ExternalId))
                .Select(x => new { x.ConnectionId, x.ExternalId })
                .ToListAsync(cancellationToken))
            .Select(x => (x.ConnectionId, x.ExternalId)).ToHashSet();
    }

    // Trendyol writes "Türkiye" on the cargo invoices of Avrupa and Azerbaycan orders too (live, Oct-Nov 2026: the Greek,
    // Bulgarian and Romanian parcels' invoices, paid with the Avrupa payout; an Azerbaycan parcel's, taken off the
    // Azerbaycan payout): an open cargo invoice whose parcels' orders all lie in one region stands in that region, and so
    // does the platform service fee invoice billed with it for the same parcels (PayoutBuilder.WithServiceFeeRegions).
    private async Task<List<PayoutRow>> WithCargoRegionsAsync(Guid tenantId, List<PayoutRow> rows, CancellationToken cancellationToken)
    {
        // A fee invoice is placed by the cargo invoices of its evening; a search's lines may hold the fee alone, so those
        // are read too (to place it only, never returned).
        var fees = rows.Where(PayoutBuilder.IsOpenServiceFee).ToList();
        var extra = new List<PayoutRow>();
        if (fees.Count > 0)
        {
            var known = rows.Select(x => x.Id).ToHashSet();
            var from = fees.Min(x => x.TransactionDate).AddDays(-1).ToUniversalTime();
            var to = fees.Max(x => x.TransactionDate).AddDays(1).ToUniversalTime();
            extra = (await Rows(tenantId, fees.Select(x => x.ConnectionId).Distinct().ToArray())
                    .Where(x => x.PlatformCode == PlatformCodes.Trendyol && x.PaymentOrderId == null && x.Source == TrendyolFinanceRequestContract.OtherFinancials
                        && x.Category == MarketplaceFinanceCategories.Cargo && x.TransactionDate >= from && x.TransactionDate <= to)
                    .ToListAsync(cancellationToken))
                .Where(x => !known.Contains(x.Id)).ToList();
        }
        List<PayoutRow> all = extra.Count == 0 ? rows : [.. rows, .. extra];
        var invoices = all.Where(x => x.PlatformCode == PlatformCodes.Trendyol && x.PaymentOrderId == null && x.Source == TrendyolFinanceRequestContract.OtherFinancials
            && x.Category == MarketplaceFinanceCategories.Cargo).ToList();
        if (invoices.Count == 0) return rows;
        var serials = invoices.Select(x => x.InvoiceNumber ?? x.ExternalId).Distinct().ToArray();
        var connections = invoices.Select(x => x.ConnectionId).Distinct().ToArray();
        var lines = await db.MarketplaceCargoInvoiceItems.AsNoTracking()
            .Where(x => x.TenantId == tenantId && connections.Contains(x.ConnectionId) && serials.Contains(x.InvoiceSerialNumber))
            .Select(x => new { x.ConnectionId, x.InvoiceSerialNumber, x.OrderNumber })
            .ToListAsync(cancellationToken);
        // Each line of a cargo invoice is one parcel.
        var parcels = lines.GroupBy(x => (x.ConnectionId, x.InvoiceSerialNumber)).ToDictionary(group => group.Key, group => group.Count());
        var items = lines.Where(x => x.OrderNumber != null).Select(x => new { x.ConnectionId, x.InvoiceSerialNumber, OrderNumber = x.OrderNumber! }).ToList();
        if (items.Count == 0) return rows;
        var orderNumbers = items.Select(x => x.OrderNumber).Distinct().ToArray();
        var orders = (await db.MarketplaceFinanceTransactions.AsNoTracking()
                .Where(x => x.TenantId == tenantId && connections.Contains(x.ConnectionId) && x.Source == TrendyolFinanceRequestContract.Settlements && x.OrderNumber != null && orderNumbers.Contains(x.OrderNumber))
                .Select(x => new { x.ConnectionId, OrderNumber = x.OrderNumber!, x.Country, x.Affiliate })
                .Distinct()
                .ToListAsync(cancellationToken))
            .GroupBy(x => (x.ConnectionId, x.OrderNumber))
            .ToDictionary(group => group.Key, group => group.Select(x => PayoutBuilder.Region(PlatformCodes.Trendyol, x.Country, x.Affiliate)).Distinct().ToList());
        var regions = items.GroupBy(x => (x.ConnectionId, x.InvoiceSerialNumber))
            .Select(group => (group.Key, Regions: group.SelectMany(x => orders.GetValueOrDefault((x.ConnectionId, x.OrderNumber)) ?? [PayoutBuilder.UnknownRegion]).Distinct().ToList()))
            .Where(x => x.Regions.Count == 1 && x.Regions[0] != PayoutBuilder.UnknownRegion)
            .ToDictionary(x => x.Key, x => x.Regions[0]);
        var placed = PayoutBuilder.WithServiceFeeRegions(all.Select(row => row.PlatformCode == PlatformCodes.Trendyol && row.PaymentOrderId == null && row.Category == MarketplaceFinanceCategories.Cargo
            && regions.TryGetValue((row.ConnectionId, row.InvoiceNumber ?? row.ExternalId), out var region) ? row with { RegionOverride = region } : row).ToList(), parcels);
        // The cargo invoices read only to place a fee stay out: the rows come back as they were asked, in their order.
        return extra.Count == 0 ? placed : [.. placed.Take(rows.Count)];
    }

    // The Istanbul nights since `since` on which a store's open platform fee invoices stand beside Avrupa cargo invoices yet
    // none of them was placed by its cargo (PayoutBuilder.UnmatchedFeeNights): the Trendyol finance read names them, as a
    // changed fee per parcel would stop the match without a word.
    internal async Task<List<DateOnly>> UnmatchedFeeNightsAsync(Guid tenantId, Guid connectionId, DateTimeOffset since, CancellationToken cancellationToken)
    {
        var from = since.ToUniversalTime();
        var rows = await Rows(tenantId, [connectionId])
            .Where(x => x.PlatformCode == PlatformCodes.Trendyol && x.PaymentOrderId == null && x.Source == TrendyolFinanceRequestContract.OtherFinancials
                && (x.Category == MarketplaceFinanceCategories.Cargo || x.Category == MarketplaceFinanceCategories.ServiceFee) && x.TransactionDate >= from)
            .ToListAsync(cancellationToken);
        var placed = await WithCargoRegionsAsync(tenantId, rows, cancellationToken);
        var serials = placed.Where(x => x.Category == MarketplaceFinanceCategories.Cargo).Select(x => x.InvoiceNumber ?? x.ExternalId).Distinct().ToArray();
        var parcels = (await db.MarketplaceCargoInvoiceItems.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && serials.Contains(x.InvoiceSerialNumber))
                .GroupBy(x => x.InvoiceSerialNumber).Select(group => new { Serial = group.Key, Count = group.Count() })
                .ToListAsync(cancellationToken))
            .ToDictionary(x => (connectionId, x.Serial), x => x.Count);
        return PayoutBuilder.UnmatchedFeeNights(placed, parcels);
    }

    // What the Trendyol payout days to come need for their estimated deductions (PayoutBuilder.Estimate): each store's cargo
    // amount (OwnStoreCosts.TrendyolCargo), the orders whose cargo is billed already and the VAT rate of the products their open records sold.
    private async Task<PayoutForecast> ForecastAsync(Guid tenantId, IReadOnlyDictionary<Guid, PayoutStore> stores, IReadOnlyList<PayoutRow> rows, CancellationToken cancellationToken)
    {
        var open = rows.Where(x => x.PlatformCode == PlatformCodes.Trendyol && x.PaymentOrderId == null && x.Source == TrendyolFinanceRequestContract.Settlements && x.OrderNumber != null).ToList();
        var connections = open.Select(x => x.ConnectionId).Distinct().Where(stores.ContainsKey).ToArray();
        var now = timeProvider.GetUtcNow();
        var own = await OwnStoreCosts.ForAsync(db, tenantId, connections, cancellationToken);
        var tariffs = new Dictionary<Guid, decimal>();
        foreach (var connection in connections)
            if (await (own.GetValueOrDefault(connection) ?? OwnStoreCosts.None).TrendyolCargoAsync(db, tenantId, connection, now, cancellationToken) is { } perOrder) tariffs[connection] = perOrder;
        var orderNumbers = open.Select(x => x.OrderNumber!).Distinct().ToArray();
        var billed = (await db.MarketplaceCargoInvoiceItems.AsNoTracking()
                .Where(x => x.TenantId == tenantId && connections.Contains(x.ConnectionId) && x.OrderNumber != null && orderNumbers.Contains(x.OrderNumber))
                .Select(x => new ReportCargoItemRow { ConnectionId = x.ConnectionId, InvoiceSerialNumber = x.InvoiceSerialNumber, OrderNumber = x.OrderNumber, ShipmentPackageType = x.ShipmentPackageType, Amount = x.Amount })
                .ToListAsync(cancellationToken));
        var soldLines = await db.OrderLines.AsNoTracking()
            .Where(line => line.TenantId == tenantId)
            .Join(db.Orders.AsNoTracking().Where(order => order.TenantId == tenantId && connections.Contains(order.ConnectionId) && orderNumbers.Contains(order.OrderNumber)),
                line => line.OrderId, order => order.Id, (line, order) => new { order.ConnectionId, order.OrderNumber, line.Barcode, line.VatRate, order.DerivedStatus, line.RawStatus, Kept = line.OrderedQuantity > line.CancelledQuantity })
            .ToListAsync(cancellationToken);
        var sold = open.Where(x => x.Category == MarketplaceFinanceCategories.Sale).Select(x => x.OrderNumber!).Distinct().ToArray();
        var feeMarks = await TrendyolPlatformFee.MarksAsync(db, tenantId, connections, sold, cancellationToken);
        return new(tariffs,
            billed.Where(x => !x.IsReturn).Select(x => (x.ConnectionId, x.OrderNumber!)).ToHashSet(),
            billed.Where(x => x.IsReturn).Select(x => (x.ConnectionId, x.OrderNumber!)).ToHashSet(),
            soldLines.Where(x => x.Barcode != null).GroupBy(x => (x.ConnectionId, x.OrderNumber, x.Barcode!)).ToDictionary(group => group.Key, group => group.Max(x => x.VatRate)),
            feeMarks, own,
            soldLines.GroupBy(x => (x.ConnectionId, x.OrderNumber)).Where(order => ReportCosts.NeverDelivered(order.First().DerivedStatus, order.Where(x => x.Kept).Select(x => x.RawStatus)))
                .Select(order => order.Key).ToHashSet());
    }

    public async Task<ServiceResult<PayoutLinesPage>> LinesAsync(Guid tenantId, PayoutQuery scope, PayoutLinesQuery query, CancellationToken cancellationToken)
    {
        var (stores, today) = await ScopeAsync(tenantId, scope, cancellationToken);
        var ids = stores.Keys.Where(id => Platforms.Contains(stores[id].PlatformCode) && (query.ConnectionId is null || id == query.ConnectionId)).ToArray();
        var rows = Rows(tenantId, ids);
        var search = query.Search?.Trim();
        if (!string.IsNullOrEmpty(search))
            rows = rows.Where(x => x.OrderNumber == search || x.InvoiceNumber == search || x.ExternalId == search || x.ShipmentPackageId == search);
        else if (!string.IsNullOrEmpty(query.PayoutId))
            rows = rows.Where(x => x.PaymentOrderId == query.PayoutId);
        // The open records expected on the day (PayoutBuilder.Expect decides the day, so it is applied after reading).
        else if (query.Day is not null)
            rows = PayoutBuilder.OpenOnADay(rows, db.MarketplacePayoutOrders.Where(x => x.TenantId == tenantId));
        else return ServiceResult<PayoutLinesPage>.Fail("PAYOUT_LINES_QUERY_INVALID", "Bir ödeme, bir gün ya da arama gerekir.", 400);
        // API-GUVENLIK-8: a total order (the date, then the record id), so a page and its cursor always name the same rows.
        var read = await WithCargoRegionsAsync(tenantId, await rows.OrderBy(x => x.TransactionDate).ThenBy(x => x.Id).ToListAsync(cancellationToken), cancellationToken);
        read = PayoutBuilder.Stage(read, await ListedAsync(tenantId, read, cancellationToken), today);
        // A Pazarama return's cargo debt stands on the payout day that takes it (WithPazaramaCargoDebts), worked out from
        // every agreement of the store, so a search or a day finds it as the summary counts it.
        if (string.IsNullOrEmpty(query.PayoutId) && ids.Any(id => stores[id].PlatformCode == PlatformCodes.Pazarama))
        {
            var agreements = await Rows(tenantId, ids).Where(x => x.Source == PazaramaFinanceSyncJobHandler.Source).ToListAsync(cancellationToken);
            read.AddRange(PayoutBuilder.WithPazaramaCargoDebts(agreements, today).Where(x => x.PazaramaCargoDebt
                && (string.IsNullOrEmpty(search) || x.OrderNumber == search || x.ExternalId == search)));
        }
        var payoutOrders = await db.MarketplacePayoutOrders.AsNoTracking()
            .Where(x => x.TenantId == tenantId && ids.Contains(x.ConnectionId))
            .Select(x => new PayoutOrderRow(x.ConnectionId, x.ExternalId, x.Amount, x.PayoutDate, x.RegionCode, x.RegionName, x.LinesReadAt != null))
            .ToListAsync(cancellationToken);
        var lastPaid = PayoutBuilder.LastPaid(payoutOrders);
        // A day's open records leave out those a payout not read yet has paid, as the summary does (PayoutBuilder.AwaitsRead).
        var unread = PayoutBuilder.PaidUnread(payoutOrders);
        var all = read
            .Where(PayoutBuilder.Counts)
            .Select(row => (Row: row, Line: PayoutBuilder.Line(row, today, lastPaid)))
            .Where(x => !string.IsNullOrEmpty(search) || !string.IsNullOrEmpty(query.PayoutId)
                || PayoutBuilder.IsLira(x.Row) && query.Kind == "PAID_DAY" && x.Line.Status == PayoutBuilder.Paid && x.Line.DueDay == query.Day
                || PayoutBuilder.IsLira(x.Row) && query.Kind != "PAID_DAY" && PayoutBuilder.Open(x.Line)
                    && !PayoutBuilder.AwaitsRead(x.Row, x.Line, unread) && PayoutBuilder.Expect(x.Row, x.Line, today, lastPaid) is var expect
                    && expect.Day == query.Day && (query.Kind is null || expect.Kind == query.Kind)
                    && (query.Region is null || expect.Region == query.Region))
            // A day's open records stand in the region whose payout takes them (Expect above); a paid day's in their own.
            .Where(x => query.Region is null || !string.IsNullOrEmpty(search) || !string.IsNullOrEmpty(query.PayoutId) || query.Kind != "PAID_DAY" || x.Line.Region == query.Region)
            .ToList();
        // A paid day's records add up to the day's amount, so a refund Pazarama collected is listed last, outside their sum.
        var paidDay = query.Kind == "PAID_DAY" && string.IsNullOrEmpty(search) && string.IsNullOrEmpty(query.PayoutId);
        bool Apart(PayoutRow row) => paidDay && PayoutBuilder.IsPazaramaCollected(row);
        decimal? collected = all.Any(x => Apart(x.Row)) ? all.Where(x => Apart(x.Row)).Sum(x => x.Line.Net) : null;
        var net = all.Where(x => !Apart(x.Row) && x.Line.Currency == PayoutBuilder.Lira).Sum(x => x.Line.Net);
        var page = Math.Max(0, query.Page);
        // The cursor form may ask for a smaller page; the numbered form keeps its hundred.
        var size = Math.Clamp(query.PageSize, 1, LinesPageSize);
        return ServiceResult<PayoutLinesPage>.Ok(new(all.OrderBy(x => Apart(x.Row)).Skip(page * size).Take(size).Select(x => x.Line).ToList(), all.Count, page, size, net, collected));
    }

    private IQueryable<PayoutRow> Rows(Guid tenantId, Guid[] ids) =>
        db.MarketplaceFinanceTransactions.AsNoTracking()
            .Where(x => x.TenantId == tenantId && ids.Contains(x.ConnectionId))
            .Select(x => new PayoutRow
            {
                Id = x.Id,
                ConnectionId = x.ConnectionId,
                PlatformCode = x.PlatformCode,
                Source = x.Source,
                ExternalId = x.ExternalId,
                RequestedType = x.RequestedType,
                TransactionSubType = x.TransactionSubType,
                TransactionType = x.TransactionType,
                Category = x.Category,
                TransactionDate = x.TransactionDate,
                OrderNumber = x.OrderNumber,
                Barcode = x.Barcode,
                ShipmentPackageId = x.ShipmentPackageId,
                InvoiceNumber = x.InvoiceNumber,
                Debt = x.Debt,
                Credit = x.Credit,
                CommissionAmount = x.CommissionAmount,
                CommissionRate = x.CommissionRate,
                SellerRevenue = x.SellerRevenue,
                PaymentOrderId = x.PaymentOrderId,
                PaymentDate = x.PaymentDate,
                Country = x.Country,
                Affiliate = x.Affiliate,
                Currency = x.Currency,
                PazaramaRawJson = x.Source == PazaramaFinanceSyncJobHandler.Source ? x.RawJson : null,
                N11RawJson = x.Source == N11SettlementSyncJobHandler.Source ? x.RawJson : null
            });

    private async Task<(Dictionary<Guid, PayoutStore> Stores, DateOnly Today)> ScopeAsync(Guid tenantId, PayoutQuery query, CancellationToken cancellationToken)
    {
        var timezone = DashboardReadService.ResolveTimezone(await db.Tenants.AsNoTracking().Where(x => x.Id == tenantId).Select(x => x.Timezone).SingleOrDefaultAsync(cancellationToken));
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(timeProvider.GetUtcNow(), timezone).DateTime);
        var excluded = DashboardRevenuePolicy.ExcludedConnectionStatuses;
        var platforms = query.PlatformCodes?.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim().ToUpperInvariant()).ToHashSet(StringComparer.Ordinal);
        var connections = query.ConnectionIds?.ToHashSet();
        var stores = (await db.PlatformConnections.AsNoTracking()
                .Where(x => x.TenantId == tenantId && !excluded.Contains(x.Status))
                .Select(x => new { x.Id, x.PlatformCode, x.DisplayName, x.Environment })
                .ToListAsync(cancellationToken))
            .Select(x => new PayoutStore(x.Id, x.PlatformCode.Trim().ToUpperInvariant(), x.DisplayName, ReportBuckets.IsTestEnvironment(x.Environment)))
            .Where(x => query.IncludeTest || !x.IsTest)
            .Where(x => platforms is not { Count: > 0 } || platforms.Contains(x.PlatformCode))
            .Where(x => connections is not { Count: > 0 } || connections.Contains(x.Id))
            .Where(x => x.PlatformCode != "TRENDYOL_EFATURAM")
            .ToDictionary(x => x.Id);
        return (stores, today);
    }
}

internal sealed record PayoutStore(Guid Id, string PlatformCode, string StoreName, bool IsTest);

// An order accepted or shipped but not delivered yet: its store, storefront (Trendyol: TR, SA, RO…) and net amount.
internal sealed record PendingOrderRow(Guid ConnectionId, string? StoreFrontCode, decimal Amount);

// LinesRead: Trendyol lists a payout when it pays it and its records a day later (LinesReadAt); until then the records
// that already carry its id (a deduction or two) are not its total.
internal sealed record PayoutOrderRow(Guid ConnectionId, string ExternalId, decimal Amount, DateTimeOffset? PayoutDate, string? RegionCode, string? RegionName, bool LinesRead = true);

internal sealed record PayoutRow
{
    // The record's own id: the lines' order breaks equal transaction dates by it (API-GUVENLIK-8).
    public Guid Id { get; init; }
    public Guid ConnectionId { get; init; }
    public string PlatformCode { get; init; } = "";
    public string Source { get; init; } = "";
    public string ExternalId { get; init; } = "";
    public string RequestedType { get; init; } = "";
    public string? TransactionSubType { get; init; }
    public string? TransactionType { get; init; }
    public string Category { get; init; } = MarketplaceFinanceCategories.Other;
    public DateTimeOffset TransactionDate { get; init; }
    public string? OrderNumber { get; init; }
    public string? Barcode { get; init; }
    public string? ShipmentPackageId { get; init; }
    public string? InvoiceNumber { get; init; }
    public decimal Debt { get; init; }
    public decimal Credit { get; init; }
    public decimal? CommissionAmount { get; init; }
    public decimal? CommissionRate { get; init; }
    public decimal? SellerRevenue { get; init; }
    public string? PaymentOrderId { get; init; }
    public DateTimeOffset? PaymentDate { get; init; }
    public string? Country { get; init; }
    public string? Affiliate { get; init; }
    // The record's currency as the marketplace wrote it; null or empty is the lira.
    public string? Currency { get; init; }
    // A Trendyol cargo invoice's region as its parcels' orders tell (PayoutsService.CargoInvoiceRegionsAsync): Trendyol
    // writes "Türkiye" on the cargo invoices of Avrupa and Azerbaycan orders too.
    public string? RegionOverride { get; init; }
    // The payout to come that Trendyol has already put the record in (PayoutBuilder.Stage): its id, written on the record
    // before the payout itself is listed, and the day that payout is expected on.
    public string? PendingPayoutId { get; init; }
    public DateOnly? PendingPayoutDay { get; init; }
    // A Pazarama agreement's movement as read (its cargo debt is only there), and the cargo debt record made from a return's
    // (PayoutBuilder.WithPazaramaCargoDebts) with the state of the payout day it stands on.
    public string? PazaramaRawJson { get; init; }
    public bool PazaramaCargoDebt { get; init; }
    // An n11 settlement line as read: its seller discount is only there (N11SettlementSyncJobHandler.SellerDiscount).
    public string? N11RawJson { get; init; }
    public string? StatusOverride { get; init; }
}

// What a Trendyol payout day's estimate needs beyond its records: the store's cargo tariff per parcel, the orders whose
// shipment and return cargo is billed already, the VAT rate of each sold product (order, barcode) and the orders marked
// "Bugün Kargoda", which decide the platform service fee (TrendyolPlatformFee). OwnCosts: what the shop typed for its stores.
// NeverDelivered: the orders brought back undelivered, whose way back Trendyol bills nothing for (ReportCosts.NeverDelivered).
internal sealed record PayoutForecast(
    IReadOnlyDictionary<Guid, decimal> CargoTariff,
    IReadOnlySet<(Guid ConnectionId, string OrderNumber)> ShippingBilled,
    IReadOnlySet<(Guid ConnectionId, string OrderNumber)> ReturnBilled,
    IReadOnlyDictionary<(Guid ConnectionId, string OrderNumber, string Barcode), decimal> VatRates,
    IReadOnlyDictionary<(Guid ConnectionId, string OrderNumber), TrendyolFeeMark>? FeeMarks = null,
    IReadOnlyDictionary<Guid, OwnStoreCosts>? OwnCosts = null,
    IReadOnlySet<(Guid ConnectionId, string OrderNumber)>? NeverDelivered = null);
