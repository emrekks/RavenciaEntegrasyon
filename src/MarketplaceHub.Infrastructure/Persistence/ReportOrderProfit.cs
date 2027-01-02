using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;

namespace MarketplaceHub.Infrastructure.Persistence;

// Each order's profit, as the report costs the whole period (ReportCosts) but order by order: what the customer kept
// paying, less the product cost, the commission, the cargo (shipping and return), the platform's fees, the withholding
// tax and the net VAT. Trendyol's statement gives the real amounts of a settled order and its billed cargo; the rest is
// estimated the way the report estimates it (the line's commission rate, the store's current cargo tariff, 13.19 TL
// service fee, or what the shop typed for them (OwnStoreCosts), 1 % withholding tax) and the other platforms are costed from their tariffs until their finance records charge them (ReportPlatformOrderCost).
internal static class ReportOrderProfit
{
    public static List<ReportOrderProfitView> Build(ReportInput input, IReadOnlyList<ReportBuilder.OrderFact> orders)
    {
        var finance = input.Finance;
        var byNumber = orders.GroupBy(order => (order.Order.ConnectionId, order.Order.OrderNumber)).ToDictionary(group => group.Key, group => group.First().Order.Id);
        Guid? OrderOf(Guid connectionId, string? orderNumber) =>
            orderNumber is not null && byNumber.TryGetValue((connectionId, orderNumber), out var id) ? id : null;

        var commission = new Dictionary<Guid, decimal>();
        var settled = new HashSet<Guid>();
        var returnRecorded = new HashSet<Guid>();
        var fees = new Dictionary<(Guid Order, string Category), decimal>();
        var domesticFee = new Dictionary<Guid, decimal>();
        // The fees that are the order's share of a payout's invoice: the total is Trendyol's, the share is worked out here.
        var shared = new HashSet<(Guid Order, string Category)>();
        var cargo = new Dictionary<Guid, decimal>();
        var shipped = new HashSet<Guid>();
        var returnBilled = new HashSet<Guid>();
        if (finance is not null)
        {
            foreach (var row in finance.Rows)
            {
                if (TrendyolFinanceCategorizer.IsCargoInvoice(row.Source, row.RequestedType, row.Category) && finance.ItemizedInvoices.Contains((row.ConnectionId, row.ExternalId))) continue;
                if (ReportCosts.IsCommissionInvoice(row)) continue;
                if (OrderOf(row.ConnectionId, row.OrderNumber) is not { } orderId) continue;
                if (row.Source == TrendyolFinanceRequestContract.Settlements) settled.Add(orderId);
                if (ReportCommissionRefunds.IsReturn(row)) returnRecorded.Add(orderId);
                var category = TrendyolFinanceCategorizer.Charged(row.Source, row.RequestedType, row.Category, row.Debt, row.Credit);
                var charged = row.Source == TrendyolFinanceRequestContract.Settlements
                    ? TrendyolFinanceCategorizer.CommissionCost(row.RequestedType, row.CommissionAmount, row.Debt, row.Credit)
                    : category == MarketplaceFinanceCategories.Commission ? TrendyolFinanceCategorizer.NetCost(row.Debt, row.Credit) : 0m;
                if (charged != 0m || category == MarketplaceFinanceCategories.Commission)
                {
                    commission[orderId] = commission.GetValueOrDefault(orderId) + charged;
                    continue;
                }
                if (!TrendyolFinanceCategorizer.IsCost(category)) continue;
                var amount = TrendyolFinanceCategorizer.NetCost(row.Debt, row.Credit);
                if (category == MarketplaceFinanceCategories.Cargo) { cargo[orderId] = cargo.GetValueOrDefault(orderId) + amount; shipped.Add(orderId); continue; }
                fees[(orderId, category)] = fees.GetValueOrDefault((orderId, category)) + amount;
                if (row.AllocatedFrom is not null) shared.Add((orderId, category));
                if (category == MarketplaceFinanceCategories.ServiceFee && ReportCosts.CarriesVat(row)) domesticFee[orderId] = domesticFee.GetValueOrDefault(orderId) + amount;
            }
            foreach (var item in finance.CargoItems)
            {
                if (OrderOf(item.ConnectionId, item.OrderNumber) is not { } orderId) continue;
                cargo[orderId] = cargo.GetValueOrDefault(orderId) + item.Amount;
                if (item.IsReturn) returnBilled.Add(orderId); else shipped.Add(orderId);
            }
        }

        // A line without a commission is estimated at its store's rate over the period's lines that have one; with no
        // rate its commission is unknown, and so the order's profit (ReportCosts.LineCommission).
        var storeRates = ReportCosts.StoreCommissionRates(orders);
        var carriers = input.Packages.Where(package => !string.IsNullOrWhiteSpace(package.CargoProvider))
            .GroupBy(package => package.OrderId).ToDictionary(group => group.Key, group => group.First().CargoProvider);

        var views = new List<ReportOrderProfitView>(orders.Count);
        foreach (var order in orders.Where(order => order.Currency == "TRY" && (order.Amount > 0 || order.Back > 0)))
        {
            var id = order.Order.Id;
            var store = order.Order.ConnectionId;
            // An order whose country is unknown (ReportBuckets.UnknownCountry) carries VAT and withholding as one in Turkey,
            // as an estimate: an unknown VAT is never 0 (owner, 23 Dec 2026). It pays no international fee.
            var own = input.Own(store);
            var abroad = ReportBuckets.Abroad(order.Country);
            var unknownCountry = order.Country == ReportBuckets.UnknownCountry;
            var trendyol = order.PlatformCode == PlatformCodes.Trendyol;
            var costs = new List<ReportOrderProfitCostView>();

            // The product cost of the kept units; unknown when a kept line has none, or when the order holds a line the
            // panel could not read (UnreadableOrderLines): that line's cost is unknown, so the order's profit is too.
            var keptLines = order.Lines.Where(line => line.KeptUnits > 0).ToList();
            var unreadableLines = order.Order.UnreadableLines;
            decimal? productCost = unreadableLines == 0 && keptLines.All(line => line.Row.CostPrice is > 0) ? MoneyRounding.Round(keptLines.Sum(line => line.Row.CostPrice!.Value * line.KeptUnits)) : null;

            var lineCommissions = order.Lines.Select(line => ReportCosts.LineCommission(line, order.PlatformCode, storeRates.GetValueOrDefault(store))).ToList();
            decimal? lineCommission = lineCommissions.Any(value => value is null) ? null : lineCommissions.Sum(value => value!.Value);
            // The marketplace's own record of the commission wins on every marketplace: Trendyol's statement once it settles
            // the order, Hepsiburada's, n11's and Pazarama's finance records once they charge it (their lines then carry it,
            // ReportBuilder.Facts); until then the estimate from the rate on the order. Without either it is unknown
            // (Komisyon Eksik), never 0.
            var settledCommission = settled.Contains(id) && commission.ContainsKey(id);
            // An accepted return not on the statement yet: the commission of the part still sold, as an estimate (ReportCommissionRefunds).
            var refundAwaited = settledCommission && order.RefundAwaited && !returnRecorded.Contains(id);
            var realCommission = settledCommission && !refundAwaited || order.RealCommission;
            decimal? orderCommission = settledCommission ? MoneyRounding.Round(commission[id] * (refundAwaited ? ReportCommissionRefunds.KeptShare(order.Lines) : 1m))
                : lineCommission is { } estimatedCommission ? MoneyRounding.Round(estimatedCommission) : null;
            costs.Add(new("commission", orderCommission is null ? "Komisyon Eksik" : realCommission ? "Gerçek Komisyon" : "Tahmini Komisyon", orderCommission, !realCommission,
                orderCommission is null ? "Siparişte komisyon oranı yok ve mağazanın bu dönemde oranı bilinen satışı yok; komisyon ve kâr hesaplanamadı"
                : refundAwaited || order.RecordedRefundAwaited ? ReportCommissionRefunds.Detail
                : settledCommission ? "Trendyol cari hesabından"
                : realCommission ? ReportMarketplaceCommissions.SourceLabel(order.PlatformCode)
                : OwnStoreCostTexts.Commission(order.Lines, own) is { } typedCommission ? typedCommission
                // The line's rate is read again on every order sync, so Trendyol's discounted rate, sent once the order is
                // being processed, replaces the first one.
                : trendyol ? "Siparişten gelen oran; Trendyol indirimli komisyonu sipariş işleme alınınca bildirir, oran o zaman güncellenir"
                : "Siparişteki komisyon oranından"));

            decimal? orderCargo, paymentFee = 0m;
            decimal serviceFee, stoppage, vatFees;
            if (trendyol)
            {
                var learned = finance?.CargoSamples.GetValueOrDefault(store)?.PerOrder;
                var perOrder = own.TrendyolCargo(learned, finance?.StartsCargo(store) == true);
                var billed = cargo.GetValueOrDefault(id);
                var unbilled = (!shipped.Contains(id) ? 1 : 0) + (!returnBilled.Contains(id) && ReportCosts.OwesReturnCargo(order, own) ? 1 : 0);
                var estimated = unbilled * (perOrder ?? 0m);
                // A cargo neither billed nor estimable (nothing typed, no cargo billed in the 60 days before the period's end, and not a
                // store that never had an invoice) is unknown, and so the profit, as the report's cargo is (ReportCosts); never 0 "from
                // the invoice".
                var isEstimate = unbilled > 0 && perOrder is not null;
                orderCargo = unbilled > 0 && perOrder is null ? null : MoneyRounding.Round(billed + estimated);
                costs.Add(new("cargo", returnBilled.Contains(id) || ReportCosts.OwesReturnCargo(order, own) ? "Kargo (Gönderi ve İade)" : "Kargo", orderCargo, isEstimate,
                    orderCargo is null ? "Kargo faturası henüz yok ve son 60 günde faturalanmış kargo olmadığı için tahmin edilemedi"
                    : isEstimate ? OwnStoreCostTexts.TrendyolCargo(own, learned) : "Kargo faturasından"));
                // Trendyol bills the service fee and the withholding tax by payment day on invoices tied to no order, so an
                // order (settled or not) without a record of its own is estimated, as the report's costs are (ReportCosts).
                var realFee = fees.ContainsKey((id, MarketplaceFinanceCategories.ServiceFee));
                var realTax = fees.ContainsKey((id, MarketplaceFinanceCategories.Stoppage));
                // The withholding tax on every storefront but Azerbaijan's, micro-export ones included (ReportCosts).
                var azerbaijan = order.Country == ReportCosts.Azerbaijan;
                serviceFee = MoneyRounding.Round(realFee ? fees[(id, MarketplaceFinanceCategories.ServiceFee)] : ReportCosts.TrendyolServiceFee(order, own));
                stoppage = MoneyRounding.Round(realTax ? fees[(id, MarketplaceFinanceCategories.Stoppage)] : ReportCosts.TrendyolStoppageBase(order) * ReportCosts.StoppageRate);
                vatFees = realFee ? domesticFee.GetValueOrDefault(id) : ReportCosts.TrendyolVatFee(order, own);
                costs.Add(new("serviceFee", abroad ? "Hizmet Bedeli (Uluslararası Dahil)" : "Hizmet Bedeli", serviceFee, !realFee,
                    !realFee && own.ServiceFee is { } typedFee ? OwnStoreCostTexts.TrendyolFee(typedFee, order.PackageFees.Count, abroad)
                    : !realFee ? EstimatedFeeSource(order.PackageFees, azerbaijan, abroad)
                    : shared.Contains((id, MarketplaceFinanceCategories.ServiceFee)) && order.PackageFees.Contains(TrendyolSameDay.ShippingUnknown) ? UnknownDayShare
                    : RecordSource(shared.Contains((id, MarketplaceFinanceCategories.ServiceFee)))));
                costs.Add(new("stoppage", "Stopaj", stoppage, !realTax, realTax ? RecordSource(shared.Contains((id, MarketplaceFinanceCategories.Stoppage)))
                    : azerbaijan ? "Azerbaycan vitrininde stopaj kesilmez" : abroad ? "Satışın %1'i" : "KDV hariç satışın %1'i"));
            }
            else
            {
                var costed = ReportPlatformOrderCost.Of(input, order, carriers);
                var estimate = costed.Cost;
                var record = ReportMarketplaceCharges.SourceLabel(order.PlatformCode);
                // An own store that entered no costs: its cargo and payment fee are unknown, and so the profit.
                orderCargo = costed.StoreCostsMissing ? null : MoneyRounding.Round(estimate.Cargo);
                serviceFee = MoneyRounding.Round(estimate.ServiceFee);
                stoppage = MoneyRounding.Round(estimate.Stoppage);
                paymentFee = costed.StoreCostsMissing ? null : MoneyRounding.Round(estimate.PaymentFee);
                vatFees = order.PlatformCode == PlatformCodes.Shopify ? 0m : estimate.ServiceFee;
                costs.Add(new("cargo", "Kargo", orderCargo, costed.Real.Cargo is null, costed.Real.Cargo is not null ? record
                    : costed.StoreCostsMissing ? "Mağazanın sipariş masrafları girilmemiş"
                    : PlatformProfile.TryOf(order.PlatformCode)?.ShopEntersOrderCosts == true ? "Mağazanın sipariş başına kargo ücretinden"
                    : costed.TypedCargo ? OwnStoreCostTexts.TypedCargo
                    : costed.UnknownCarrier ? "Kargo firması bilinmiyor; hepsiJET desi tablosundan (barem uygulanmadan) varsayıldı"
                    : costed.UnstatedDesi ? "Bu desi için tarifede kesin fiyat yok; en yakın fiyattan varsayıldı, gerçek tutar daha yüksek olabilir"
                    : "Platformun 2026 kargo tarifesinden"));
                costs.Add(new("serviceFee", "Hizmet Bedeli", serviceFee, costed.Real.ServiceFee is null, costed.Real.ServiceFee is not null ? record : own.TypedFee ? OwnStoreCostTexts.TypedFee
                    : input.LearnedFees?.ContainsKey(store) == true ? "Mağazanın son 60 gündeki Hepsiburada kayıtlarının ortalama oranından" : "Platformun 2026 tarifesinden"));
                costs.Add(new("stoppage", "Stopaj", stoppage, costed.Real.Stoppage is null, costed.Real.Stoppage is not null ? record
                    : order.Lines.Any(line => line.Row.PlatformDiscount > 0m) ? "Müşterinin ödediği tutarın KDV hariç %1'i" : "KDV hariç satışın %1'i"));
                if (paymentFee != 0m) costs.Add(new("paymentFee", "Ödeme Komisyonu", paymentFee, true, paymentFee is null ? "Mağazanın sipariş masrafları girilmemiş" : "Ödeme kuruluşunun oranından"));
            }
            // Other charges Trendyol tied to the order (a penalty, an early payment fee…).
            var other = MoneyRounding.Round(fees.Where(fee => fee.Key.Order == id && fee.Key.Category is not (MarketplaceFinanceCategories.ServiceFee or MarketplaceFinanceCategories.Stoppage)).Sum(fee => fee.Value));
            if (other != 0m) costs.Add(new("other", "Diğer Kesinti", other, false, "Trendyol cari hesabından"));

            // Net VAT: the VAT in the kept domestic sale, less the VAT in the product cost and in the platform's charges.
            var salesVat = abroad ? 0m : order.Lines.Sum(line => ReportCosts.Vat(line.KeptAmount, line.Row.VatRate));
            var costVat = keptLines.Where(line => line.Row.CostPrice is > 0).Sum(line => ReportCosts.Vat(line.Row.CostPrice!.Value * line.KeptUnits, line.Row.VatRate));
            // Each VAT rounded to kuruş on its own, as the invoices carry it (25 Oct 2026: 42.36 − 14.55 − 16.00 − 16.39 − 2.20).
            // An unknown cargo or commission leaves its VAT, and so the net VAT, unknown.
            decimal? netVat = orderCargo is { } knownCargo && orderCommission is { } knownCommission
                ? MoneyRounding.Round(salesVat) - MoneyRounding.Round(costVat) - MoneyRounding.Round(ReportCosts.Vat(knownCommission, ReportCosts.ExpenseVatRate))
                    - MoneyRounding.Round(ReportCosts.Vat(knownCargo, ReportCosts.ExpenseVatRate)) - MoneyRounding.Round(ReportCosts.Vat(vatFees, ReportCosts.ExpenseVatRate))
                : null;
            costs.Add(new("netVat", "Net KDV", netVat, unknownCountry, netVat is not null && unknownCountry ? "Siparişin ülkesi okunamadı; satış KDV'si Türkiye'deki gibi sayıldı"
                : netVat is not null ? "Satış KDV'si − maliyet, komisyon, kargo ve hizmet bedeli KDV'si"
                : orderCargo is null ? "Kargo bilinmediği için hesaplanamadı" : "Komisyon bilinmediği için hesaplanamadı"));

            var amount = MoneyRounding.Round(order.Kept);
            decimal? profit = productCost is { } knownCost && orderCargo is { } cargoCost && orderCommission is { } commissionCost && netVat is { } vat && paymentFee is { } paymentCost
                ? MoneyRounding.Round(amount - knownCost - commissionCost - cargoCost - serviceFee - stoppage - paymentCost - other - vat) : null;
            var state = order.Back > 0 && order.Kept == 0m ? "RETURNED" : order.Back > 0 ? "PARTLY_RETURNED" : "SOLD";
            views.Add(new ReportOrderProfitView(id, order.Order.OrderNumber, order.PlatformCode, input.Channels.TryGetValue(store, out var channel) ? channel.DisplayName : "",
                order.Order.StoreFrontCode, abroad, order.Order.RealAt, state, amount, productCost, profit,
                profit is { } p && productCost is > 0 ? PercentRounding.Percent(p / productCost.Value * 100m) : null,
                profit is { } q && amount > 0 ? PercentRounding.Percent(q / amount * 100m) : null,
                costs,
                order.Lines.Select(line => new ReportOrderProfitLineView(line.Row.VariantId, line.Row.ProductId, line.Row.Title, line.Row.Barcode, line.Row.Sku, line.KeptUnits, line.Back,
                    MoneyRounding.Round(line.KeptAmount), line.Commission is { } lc && line.KeptAmount > 0 ? PercentRounding.Percent(lc / line.KeptAmount * 100m) : null, line.Commission is { } c ? MoneyRounding.Round(c) : null,
                    line.Row.CostPrice, line.Row.VatRate)).ToList(), unreadableLines));
        }
        return views;
    }

    // Trendyol's service fee and withholding tax invoices name no order: only their total is Trendyol's own figure.
    private static string RecordSource(bool share) => share ? "Trendyol faturasının bu siparişe hesaplanan payı" : "Trendyol cari hesabından";

    // A share weighed at the regular fee because the package's hand-over was not known.
    private const string UnknownDayShare = "Trendyol faturasının bu siparişe hesaplanan payı; kargo günü bilinmediği için 10,99 ₺ + KDV üzerinden paylaştırıldı";

    // What the estimate counted (ReportCosts.TrendyolServiceFee), package by package as TrendyolPlatformFee priced it.
    private static string EstimatedFeeSource(IReadOnlyList<TrendyolSameDay> packages, bool azerbaijan, bool abroad)
    {
        if (!abroad && packages.Count == 1)
            return packages[0] switch
            {
                TrendyolSameDay.SameDay => "Bugün Kargoda, aynı gün kargolandı: 4,99 ₺ + KDV",
                TrendyolSameDay.Late => "Bugün Kargoda ama aynı gün kargolanmadı: 10,99 ₺ + KDV",
                TrendyolSameDay.ShippingUnknown => "Kargo günü belli değil, 10,99 ₺ + KDV sayıldı; yalnız sipariş günü kargolanan paket 4,99 ₺ + KDV öder",
                _ => "Sipariş başına 10,99 ₺ + KDV"
            };
        var lower = azerbaijan ? 0 : packages.Count(package => package == TrendyolSameDay.SameDay);
        var regular = azerbaijan ? "10,99 ₺ (KDV'siz)" : "10,99 ₺ + KDV";
        var fee = packages.Count == 1 ? lower == 1 ? "4,99 ₺ + KDV" : regular
            : lower == 0 ? $"{packages.Count} paket, paket başına {regular}"
            : lower == packages.Count ? $"{packages.Count} paket, paket başına 4,99 ₺ + KDV"
            : $"{lower} paket 4,99 ₺ + KDV, {packages.Count - lower} paket {regular}";
        return fee + (packages.Contains(TrendyolSameDay.ShippingUnknown) ? "; kargo günü belli olmayan paket 10,99 ₺ + KDV sayıldı" : "") + (abroad ? " ve satışın %6'sı" : "");
    }

    // The page's totals: the amount of every order, but the profit and the margin only of the orders whose profit is
    // known, so an order without a cost (or with an unknown cargo) neither counts as 0 profit nor pulls the margin down.
    public static OrderTotals Totals(IReadOnlyCollection<ReportOrderProfitView> orders)
    {
        var known = orders.Where(order => order.Profit is not null).ToList();
        var profit = known.Count == 0 ? (decimal?)null : known.Sum(order => order.Profit!.Value);
        var profitAmount = known.Sum(order => order.Amount);
        return new(orders.Sum(order => order.Amount), profit, profitAmount, known.Count,
            profit is { } p && profitAmount > 0 ? PercentRounding.Percent(p / profitAmount * 100m) : null,
            orders.Count(order => order.Cost is null),
            orders.Count(order => order.Costs.Any(cost => cost.Key == "cargo" && cost.Amount is null)),
            orders.Count(order => order.Costs.Any(cost => cost.Key == "commission" && cost.Amount is null)));
    }

    internal sealed record OrderTotals(decimal Amount, decimal? Profit, decimal ProfitAmount, int ProfitOrders, decimal? Margin, int MissingCost, int MissingCargo, int MissingCommission);

}
