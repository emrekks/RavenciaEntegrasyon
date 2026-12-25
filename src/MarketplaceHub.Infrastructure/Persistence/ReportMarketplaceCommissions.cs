using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs.Handlers;

namespace MarketplaceHub.Infrastructure.Persistence;

// The real commission of the Hepsiburada, n11 and Pazarama orders, from each marketplace's own finance records (Trendyol's
// statement has its own path in ReportCosts): what the marketplace charged the order, net of what it gave back (a
// refund, a correction), as a cost to the seller. An order whose records are missing, incomplete or say nothing of the
// commission is not here, and the report keeps its estimate, labelled as one (unknown stays unknown). Nothing here is
// written back or added as a record: the payouts (PayoutsService) read the same rows unchanged.
internal static class ReportMarketplaceCommissions
{
    // Hepsiburada's commission record types (Kayıt Bazlı Muhasebe Servisi, "Kayıt Tipi Bilgileri"): the commission
    // invoice, the commission given back on a return (two kinds) and on an order abroad, and the VAT-difference
    // correction of a commission invoice. Read by the type itself, so a row stored before OverseasCommissionRefund had a
    // category of its own counts too.
    internal static readonly IReadOnlySet<string> HepsiburadaTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Commission", "CommissionRefund", "CommissionInvoiceRefund", "CommissionCorrection", "OverseasCommissionRefund"
    };

    internal const string HepsiburadaCharge = "Commission";

    // Where the real commission of an order comes from, as the order's profit names it.
    public static string SourceLabel(string platformCode) => PlatformProfile.TryOf(platformCode)?.OrderCommissionSource ?? "Pazaryerinin finans kayıtlarından";

    // The marketplaces whose own finance records give an order's real commission (PlatformProfile.OrderCommissionSource).
    public static bool ReadsOrderCommission(string? platformCode) => PlatformProfile.TryOf(platformCode)?.OrderCommissionSource is not null;

    // ActiveLines: the order's lines with units not cancelled; Packages: the Hepsiburada package numbers of its current
    // packages that are not cancelled (empty for the other marketplaces).
    internal sealed record Order(Guid Id, Guid ConnectionId, string PlatformCode, string OrderNumber, int ActiveLines, IReadOnlyCollection<string> Packages);

    // A finance record as the reports read it. PackageNumber: Hepsiburada's packageNumber (ShipmentPackageId).
    // CommissionRate: n11's settlement rate (N11SettlementSyncJobHandler.Commission); RawJson: an n11 settlement line
    // (which alone carries its seller discount, N11SettlementSyncJobHandler.SellerDiscount) or a Pazarama movement as read.
    internal sealed record Record(Guid ConnectionId, string Source, string ExternalId, string? TransactionType, string Category, string? OrderNumber, string? PackageNumber,
        decimal Debt, decimal Credit, decimal? CommissionAmount, decimal? CommissionRate = null, string? RawJson = null, string? Currency = null);

    public static Dictionary<Guid, decimal> ByOrder(IReadOnlyList<Order> orders, IReadOnlyList<Record> records)
    {
        var result = new Dictionary<Guid, decimal>();
        foreach (var (order, own) in OwnRecords(orders, records))
        {
            decimal? commission = order.PlatformCode switch
            {
                PlatformCodes.Pazarama => Pazarama(own),
                PlatformCodes.N11 => N11(own, order.ActiveLines),
                PlatformCodes.Hepsiburada => Hepsiburada(own, order.Packages),
                _ => null
            };
            if (commission is { } value) result[order.Id] = MoneyRounding.Round(value);
        }
        return result;
    }

    // Each order with the finance records that are its own.
    internal static IEnumerable<(Order Order, List<Record> Own)> OwnRecords(IReadOnlyList<Order> orders, IReadOnlyList<Record> records)
    {
        var byNumber = records.Where(record => record.OrderNumber is not null)
            .GroupBy(record => (record.ConnectionId, record.OrderNumber!))
            .ToDictionary(group => group.Key, group => group.ToList());
        // A Hepsiburada record that names only its package belongs to the order holding that package.
        var byPackage = records.Where(record => record.Source == HepsiburadaFinanceSyncJobHandler.Source && record.OrderNumber is null && record.PackageNumber is not null)
            .GroupBy(record => (record.ConnectionId, record.PackageNumber!))
            .ToDictionary(group => group.Key, group => group.ToList());
        foreach (var order in orders)
        {
            var own = byNumber.GetValueOrDefault((order.ConnectionId, order.OrderNumber)) ?? [];
            yield return (order, [.. own, .. order.Packages.SelectMany(package => byPackage.GetValueOrDefault((order.ConnectionId, package)) ?? [])]);
        }
    }

    // Pazarama: the commission of the order's money movements, stored as the cost to the seller (negative on a sale,
    // given back on a refund; PazaramaFinanceSyncJobHandler.Fill). A movement without its commission leaves the order's
    // commission unknown.
    private static decimal? Pazarama(IReadOnlyList<Record> own)
    {
        var movements = own.Where(record => record.Source == PazaramaFinanceSyncJobHandler.Source).ToList();
        if (movements.Count == 0 || movements.Any(record => record.CommissionAmount is null)) return null;
        return movements.Sum(record => record.CommissionAmount!.Value);
    }

    // n11: each order item's settlement line carries its commission rate (n11's "commission" is a per-cent rate; a fee
    // it leaves out is read as 0, N11SettlementMapper); the commission is the line's paid amount at that rate, charged
    // on a sale line and given back on a return line (N11SettlementSyncJobHandler.Commission), on the paid amount less
    // the seller's discount read from the stored line, so rows stored before 9 Dec 2026 count right too. Real only when
    // n11 settled at least as many items as the order has lines (an order whose items settle on different days is not
    // cut short), when some line names a rate (all 0 is n11 leaving it out) and when no line naming a rate has an
    // unknown commission (its seller discount unreadable).
    private static decimal? N11(IReadOnlyList<Record> own, int activeLines)
    {
        var lines = own.Where(record => record.Source == N11SettlementSyncJobHandler.Source).ToList();
        decimal? Rate(Record record) => record.CommissionRate ?? record.CommissionAmount;
        if (lines.Count == 0 || lines.All(record => (Rate(record) ?? 0m) == 0m)) return null;
        if (!N11Settled(lines, activeLines)) return null;
        var commissions = lines.Where(record => (Rate(record) ?? 0m) != 0m)
            .Select(record => N11Commission(record, N11SettlementSyncJobHandler.SellerDiscount(record.RawJson)))
            .ToList();
        return commissions.Any(commission => commission is null) ? null : commissions.Sum(commission => commission!.Value);
    }

    internal static decimal? N11Commission(Record record, decimal? sellerDiscount) =>
        N11SettlementSyncJobHandler.Commission(record.CommissionRate, record.CommissionRate is null ? record.CommissionAmount : null, record.Credit, record.Category, sellerDiscount);

    // Whether n11 settled at least as many items as the order has lines.
    internal static bool N11Settled(IReadOnlyList<Record> lines, int activeLines) =>
        lines.Where(record => record.Category != Domain.MarketplaceFinanceCategories.Return).Select(record => ItemId(record.ExternalId)).Distinct(StringComparer.Ordinal).Count() >= activeLines;

    // Hepsiburada: the commission records of the order, net (an expense is debt, an income credit). Real only with a
    // commission invoice of its own, and, when the records name their packages, one for every current package of the
    // order: a package billed later would leave the sum short.
    private static decimal? Hepsiburada(IReadOnlyList<Record> own, IReadOnlyCollection<string> packages)
    {
        var commission = own.Where(record => record.Source == HepsiburadaFinanceSyncJobHandler.Source && record.TransactionType is { } type && HepsiburadaTypes.Contains(type))
            .DistinctBy(record => record.ExternalId).ToList();
        var charges = commission.Where(record => string.Equals(record.TransactionType, HepsiburadaCharge, StringComparison.OrdinalIgnoreCase)).ToList();
        if (charges.Count == 0) return null;
        var billed = charges.Where(record => record.PackageNumber is not null).Select(record => record.PackageNumber!).ToHashSet(StringComparer.Ordinal);
        if (billed.Count > 0 && packages.Any(package => !billed.Contains(package))) return null;
        return commission.Sum(record => record.Debt - record.Credit);
    }

    // The order item of an n11 settlement line, stored as "{orderItemId}:{yyyyMMdd}" (N11SettlementSyncJobHandler.ExternalId).
    private static string ItemId(string externalId)
    {
        var at = externalId.LastIndexOf(':');
        return at > 0 ? externalId[..at] : externalId;
    }
}
