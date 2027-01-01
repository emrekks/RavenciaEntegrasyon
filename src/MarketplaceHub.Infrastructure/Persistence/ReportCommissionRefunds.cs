using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using MarketplaceHub.Infrastructure.Jobs.Handlers;

namespace MarketplaceHub.Infrastructure.Persistence;

// The commission a marketplace gives back for a return, before its own record of it is read. The sale leaves the revenue the moment the
// return is accepted, the commission only when the refund record arrives; in between the whole commission stood against a sale that is
// gone. Owner, 1 Jan 2027: for 30 days after the acceptance the recorded commission counts only for the part still sold, shown as an
// estimate; once the refund record is there, or the 30 days are over without one, the records count as they are.
internal static class ReportCommissionRefunds
{
    internal static readonly TimeSpan Window = TimeSpan.FromDays(30);

    internal const string Detail = "İade edilen ürünün komisyonu geri verilecek sayılarak hesaplandı; pazaryerinin iade kaydı gelince, en geç 30 gün sonra gerçek kayıt kullanılır";

    // The orders whose last accepted return is at most the window old. Empty without a clock: a caller that reads no costs gives none.
    internal static HashSet<Guid> Awaiting(ReportInput input)
    {
        if (input.Now is not { } now) return [];
        return input.Claims.Where(claim => !claim.Exchange && claim.AcceptedAt is not null && claim.Status is not (ReturnClaimStatus.Rejected or ReturnClaimStatus.Cancelled))
            .GroupBy(claim => claim.OrderId)
            .Where(claims => claims.Max(claim => claim.AcceptedAt!.Value) + Window > now)
            .Select(claims => claims.Key).ToHashSet();
    }

    // The part of the order's money still sold: the commission is taken on the same amounts.
    internal static decimal KeptShare(IReadOnlyList<ReportBuilder.LineFact> lines)
    {
        var whole = lines.Sum(line => line.PaidUnitPrice * line.Active);
        return whole > 0m ? lines.Sum(line => line.KeptAmount) / whole : 1m;
    }

    // Trendyol's statement recorded the return itself.
    internal static bool IsReturn(ReportFinanceRow row) =>
        row.Source == TrendyolFinanceRequestContract.Settlements && row.Category == MarketplaceFinanceCategories.Return;

    // The Hepsiburada, n11 and Pazarama orders whose finance records already give a commission back: Hepsiburada's refund types (a
    // CommissionCorrection corrects VAT and proves no return), n11's and Pazarama's return records.
    internal static HashSet<Guid> Refunded(IReadOnlyList<ReportMarketplaceCommissions.Order> orders, IReadOnlyList<ReportMarketplaceCommissions.Record> records) =>
        ReportMarketplaceCommissions.OwnRecords(orders, records)
            .Where(item => item.Own.Any(record => record.Source == HepsiburadaFinanceSyncJobHandler.Source
                ? record.TransactionType is { } type && HepsiburadaRefunds.Contains(type)
                : record.Category == MarketplaceFinanceCategories.Return))
            .Select(item => item.Order.Id).ToHashSet();

    private static readonly IReadOnlySet<string> HepsiburadaRefunds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "CommissionRefund", "CommissionInvoiceRefund", "OverseasCommissionRefund" };
}
