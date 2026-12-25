using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;

namespace MarketplaceHub.Infrastructure.Persistence;

// A settlement line of a payout (ReportsService.FinanceAsync): the order it paid, its package, its country and amounts.
internal sealed record ReportPayoutLine(Guid ConnectionId, string PaymentOrderId, string OrderNumber, string? ShipmentPackageId, string RequestedType, string? Country, decimal Debt, decimal Credit);

// Trendyol bills the platform service fee, the international service fee and the e-commerce withholding tax per sale,
// but on invoices of a payment day: the record carries no order number and no package, only the payout it was taken
// from (paymentOrderId), and Trendyol stamps the same payout id on the settlement lines of the orders that payout paid.
// So each such invoice is split over the orders of its payout (owner, 5 Nov 2026: these belong to their orders, unlike
// advertising). Live, payouts of Aug-Dec 2026: the platform fee is the sum of the payout's sale packages at their tariff
// (TrendyolPlatformFee: 13.19 TL, 5.99 TL a same-day "Bugün Kargoda" one, 10.99 TL on the AZ payouts). An equal share per
// package held while every Turkish package paid 13.19; measured 22 Dec 2026, the 9 payouts of 5 Nov - 21 Dec with marked
// packages (58 of 669) come out to the kuruş only by the tariff. The international
// fee 5.1-5.9 % of its micro-export sales and the withholding tax 0.7-0.9 % of its sales less returns (1 % of the VAT-free
// amount). The shares follow those bases:
//   platform service fee   each sale package by its tariff, over all the payout's platform fee invoices together, so
//                          an invoice total the tariff explains gives every package exactly its tariff;
//   international fee      by the sale amount of the payout's packages abroad (all its sales if none is abroad);
//   withholding tax        by the sale amount less the returns of each order (sales alone if that is not positive),
//                          so a return taken back in a payout gives its order its tax back.
// A platform fee total the tariff does not explain is spread over the packages in the same proportion, never left out or
// guessed onto one order. Live, 4 of the 28 Türkiye-Körfez payouts of 17 Sep - 21 Dec 2026 were billed one package (13.19 TL)
// more than they paid sales of: 78000005 and 79000001 for the first or second parcel of an order sent twice whose sale a
// later payout paid (its cargo was billed twice too), 77000002 and 78000002 for a package no record names. It adds 0.22 to
// 0.37 TL to each of their packages. Two Azerbaijan payouts of one package each were billed 21.98 TL, one fee of 10.99 TL
// more: 77000001 on one invoice (cause unknown) and 79000007 on two, of 29 Nov and 2 Dec 2026 (perhaps the late bill of
// 79000004, 26 Nov, whose one package has no fee invoice; no record says so). Their one order carries the whole 21.98 TL.
// An invoice whose payout lines are not read yet (Trendyol lists a payout after paying it and its lines a day later),
// or that names no payout, is not split: it stays a record of no order.
internal static class ReportFeeAllocation
{
    // A service fee or withholding tax invoice that names no order, with or without a payout.
    public static bool IsFeeInvoice(ReportFinanceRow row) =>
        row.Source == TrendyolFinanceRequestContract.OtherFinancials && row.OrderNumber is null
        && row.Category is MarketplaceFinanceCategories.ServiceFee or MarketplaceFinanceCategories.Stoppage;

    public static bool IsPerSaleInvoice(ReportFinanceRow row) => IsFeeInvoice(row) && !string.IsNullOrEmpty(row.PaymentOrderId);

    // Trendyol's platform service fee (its own or its Azerbaijan company's), not the international one.
    private static bool IsPlatformFee(ReportFinanceRow invoice) => invoice.Category == MarketplaceFinanceCategories.ServiceFee && !ReportCosts.IsInternationalFee(invoice);

    // The orders whose "Bugün Kargoda" mark the split needs: those sold on a payout with a Turkish platform fee invoice.
    public static string[] TariffOrders(IReadOnlyList<ReportFinanceRow> invoices, IReadOnlyList<ReportPayoutLine> payoutLines)
    {
        var payouts = invoices.Where(invoice => IsPlatformFee(invoice) && ReportCosts.CarriesVat(invoice)).Select(invoice => invoice.PaymentOrderId).ToHashSet(StringComparer.Ordinal);
        return [.. payoutLines.Where(line => IsSale(line.RequestedType) && payouts.Contains(line.PaymentOrderId)).Select(line => line.OrderNumber).Distinct(StringComparer.Ordinal)];
    }

    // Every invoice with its shares (Split). The platform fee invoices of one payout are taken in a fixed order, each
    // after what the ones before it gave each order: one by one, a 13.19 TL invoice over 60 packages would round 60 times.
    public static List<(ReportFinanceRow Invoice, IReadOnlyList<ReportFinanceRow>? Shares)> SplitAll(IReadOnlyList<ReportFinanceRow> invoices, IReadOnlyList<ReportPayoutLine> payoutLines,
        IReadOnlyDictionary<(Guid ConnectionId, string OrderNumber), TrendyolFeeMark> marks)
    {
        var given = new Dictionary<(Guid, string), Dictionary<string, decimal>>();
        var result = new List<(ReportFinanceRow, IReadOnlyList<ReportFinanceRow>?)>(invoices.Count);
        foreach (var invoice in invoices.OrderBy(invoice => invoice.TransactionDate).ThenBy(invoice => invoice.ExternalId, StringComparer.Ordinal))
        {
            var payout = (invoice.ConnectionId, invoice.PaymentOrderId ?? "");
            if (!given.TryGetValue(payout, out var before)) given[payout] = before = new(StringComparer.Ordinal);
            var shares = Split(invoice, payoutLines, marks, before);
            result.Add((invoice, shares));
            if (shares is null || !IsPlatformFee(invoice)) continue;
            foreach (var share in shares) before[share.OrderNumber!] = before.GetValueOrDefault(share.OrderNumber!) + share.Debt - share.Credit;
        }
        return result;
    }

    // The invoice's shares, one per order of its payout (OrderNumber set, the amounts of each share adding up to the
    // invoice's to the kuruş), or null when its payout has no line to split by. marks: the orders marked "Bugün Kargoda";
    // given: what the payout's earlier platform fee invoices gave each order (SplitAll).
    public static IReadOnlyList<ReportFinanceRow>? Split(ReportFinanceRow invoice, IReadOnlyList<ReportPayoutLine> payoutLines,
        IReadOnlyDictionary<(Guid ConnectionId, string OrderNumber), TrendyolFeeMark>? marks = null, IReadOnlyDictionary<string, decimal>? given = null)
    {
        if (!IsPerSaleInvoice(invoice)) return null;
        var lines = payoutLines.Where(line => line.ConnectionId == invoice.ConnectionId && line.PaymentOrderId == invoice.PaymentOrderId).ToList();
        var sales = lines.Where(line => IsSale(line.RequestedType)).ToList();
        var weights = invoice.Category == MarketplaceFinanceCategories.Stoppage ? StoppageWeights(lines, sales)
            : ReportCosts.IsInternationalFee(invoice) ? InternationalWeights(sales)
            : PackageWeights(sales, azerbaijan: !ReportCosts.CarriesVat(invoice), marks);
        if (weights.Count == 0) return null;

        var total = TrendyolFinanceCategorizer.NetCost(invoice.Debt, invoice.Credit);
        var sum = weights.Values.Sum();
        var ordered = weights.OrderByDescending(weight => weight.Value).ThenBy(weight => weight.Key, StringComparer.Ordinal).ToList();
        Dictionary<string, decimal> shares;
        if (IsPlatformFee(invoice))
        {
            shares = PlatformShares(total, ordered, sum, given ?? new Dictionary<string, decimal>());
        }
        else
        {
            shares = ordered.ToDictionary(weight => weight.Key, weight => MoneyRounding.Round(total * weight.Value / sum), StringComparer.Ordinal);
            // The rounding left over goes to the largest share, so the shares add up to the invoice.
            shares[ordered[0].Key] += total - shares.Values.Sum();
        }
        return ordered.Select(weight => new ReportFinanceRow
        {
            ConnectionId = invoice.ConnectionId,
            Source = invoice.Source,
            ExternalId = invoice.ExternalId,
            RequestedType = invoice.RequestedType,
            TransactionType = invoice.TransactionType,
            Category = invoice.Category,
            TransactionDate = invoice.TransactionDate,
            OrderNumber = weight.Key,
            PaymentOrderId = invoice.PaymentOrderId,
            Debt = shares[weight.Key] >= 0m ? shares[weight.Key] : 0m,
            Credit = shares[weight.Key] < 0m ? -shares[weight.Key] : 0m,
            AllocatedFrom = invoice.ExternalId
        }).ToList();
    }

    // What this invoice adds to each order to bring it to its tariff's part of all the payout's invoices so far. The kuruş
    // left over can go to another order than it did before, so a small invoice could give an order a kuruş against its own
    // sign: that share is 0 instead and the kuruş comes off the largest ones, so the shares still add up to the invoice.
    private static Dictionary<string, decimal> PlatformShares(decimal total, List<KeyValuePair<string, decimal>> weights, decimal sum, IReadOnlyDictionary<string, decimal> given)
    {
        var target = ByTariff(total + weights.Sum(weight => given.GetValueOrDefault(weight.Key)), weights, sum);
        var shares = weights.ToDictionary(weight => weight.Key, weight => target[weight.Key] - given.GetValueOrDefault(weight.Key), StringComparer.Ordinal);
        var sign = Math.Sign(total);
        var against = 0m;
        foreach (var (order, _) in weights)
            if (shares[order] * sign <= 0m)
            {
                against += Math.Abs(shares[order]);
                shares[order] = 0m;
            }
        if (sign == 0) return shares;
        foreach (var (order, _) in weights.OrderByDescending(weight => shares[weight.Key] * sign).ThenBy(weight => weight.Key, StringComparer.Ordinal))
        {
            var step = Math.Min(against, shares[order] * sign);
            shares[order] -= step * sign;
            against -= step;
        }
        return shares;
    }

    internal static bool IsSale(string type) => string.Equals(type, "Sale", StringComparison.OrdinalIgnoreCase);
    private static bool IsReturn(string type) => string.Equals(type, "Return", StringComparison.OrdinalIgnoreCase);

    // The amount over the orders by their tariff, each to within a kuruş: rounded down, then the kuruş left over go one by
    // one to the orders rounded down the most.
    private static Dictionary<string, decimal> ByTariff(decimal amount, List<KeyValuePair<string, decimal>> weights, decimal sum)
    {
        var exact = weights.ToDictionary(weight => weight.Key, weight => amount * weight.Value / sum, StringComparer.Ordinal);
        var shares = exact.ToDictionary(share => share.Key, share => Math.Floor(share.Value * 100m) / 100m, StringComparer.Ordinal);
        var left = amount - shares.Values.Sum();
        foreach (var (order, _) in weights.OrderByDescending(weight => exact[weight.Key] - shares[weight.Key]).ThenBy(weight => weight.Key, StringComparer.Ordinal))
        {
            if (left <= 0m) break;
            var step = Math.Min(left, 0.01m);
            shares[order] += step;
            left -= step;
        }
        return shares;
    }

    private static Dictionary<string, decimal> PackageWeights(IReadOnlyList<ReportPayoutLine> sales, bool azerbaijan, IReadOnlyDictionary<(Guid ConnectionId, string OrderNumber), TrendyolFeeMark>? marks) =>
        sales.GroupBy(line => line.OrderNumber, StringComparer.Ordinal).ToDictionary(order => order.Key, order =>
        {
            var mark = marks?.GetValueOrDefault((order.First().ConnectionId, order.Key)) ?? TrendyolFeeMark.None;
            return TrendyolPlatformFee.PerOrder([.. order.Select(line => line.ShipmentPackageId).Distinct(StringComparer.Ordinal).Select(mark.Of)], azerbaijan);
        }, StringComparer.Ordinal);

    private static Dictionary<string, decimal> InternationalWeights(IReadOnlyList<ReportPayoutLine> sales)
    {
        var abroad = sales.Where(line => Abroad(line.Country)).ToList();
        return Positive(abroad.Count > 0 ? abroad : sales, line => line.Credit - line.Debt);
    }

    private static Dictionary<string, decimal> StoppageWeights(IReadOnlyList<ReportPayoutLine> lines, IReadOnlyList<ReportPayoutLine> sales)
    {
        var net = lines.Where(line => IsSale(line.RequestedType) || IsReturn(line.RequestedType))
            .GroupBy(line => line.OrderNumber, StringComparer.Ordinal)
            .ToDictionary(order => order.Key, order => order.Sum(line => line.Credit - line.Debt), StringComparer.Ordinal);
        var weights = net.Where(order => order.Value != 0m).ToDictionary(order => order.Key, order => order.Value, StringComparer.Ordinal);
        return weights.Values.Sum() > 0m ? weights : Positive(sales, line => line.Credit - line.Debt);
    }

    // The orders with a positive amount; none when nothing is positive.
    private static Dictionary<string, decimal> Positive(IEnumerable<ReportPayoutLine> lines, Func<ReportPayoutLine, decimal> amount) =>
        lines.GroupBy(line => line.OrderNumber, StringComparer.Ordinal)
            .Select(order => (order.Key, Amount: order.Sum(amount)))
            .Where(order => order.Amount > 0m)
            .ToDictionary(order => order.Key, order => order.Amount, StringComparer.Ordinal);

    // Trendyol names the country in Turkish ("Türkiye", "Suudi Arabistan"); an unnamed one is taken as domestic.
    private static bool Abroad(string? country)
    {
        var folded = TrendyolFinanceCategorizer.Fold(country);
        return folded.Length > 0 && folded != "turkiye" && folded != "turkey";
    }
}
