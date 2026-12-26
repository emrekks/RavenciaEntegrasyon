using System.Globalization;
using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Persistence;

// What the report says of the product costs: how many sold units have one and how it is read. A role that may not see costs gets the
// report without these (CostProfitVisibility), so they are made from the cost figures alone.
public static class ReportCostNotes
{
    public static IEnumerable<string> Of(ReportCostView cost)
    {
        var tr = CultureInfo.GetCultureInfo("tr-TR");
        string Percent(decimal? value) => ReportPercent.Of(value ?? 0m);
        if (cost.KeptQuantity > 0)
            yield return cost.CostedQuantity <= 0
                ? "Satılan ürünlerin hiçbirinde maliyet girilmemiş; kâr hesaplanamaz."
                : cost.CostedQuantity >= cost.KeptQuantity ? $"Müşteride kalan {cost.KeptQuantity.ToString("N0", tr)} adedin hepsinin maliyeti girili."
                : ReportProfitCost.Of(cost).Usable
                    ? $"Maliyet {cost.CostedQuantity.ToString("N0", tr)} / {cost.KeptQuantity.ToString("N0", tr)} adetlik satışta girilmiş ({Percent(cost.Coverage)}); "
                        + "Net Kâr tahminidir: eksik adetlerin maliyeti, maliyeti girili satışların maliyet / satış oranıyla satış paylarına göre tahmin edilir."
                    : $"Maliyet yalnız {cost.CostedQuantity.ToString("N0", tr)} / {cost.KeptQuantity.ToString("N0", tr)} adetlik satışta girilmiş ({Percent(cost.Coverage)}); "
                        + "kesintiler bütün satışlardan düşüldüğü için Net Kâr, müşteride kalan adetlerin en az %95'inin maliyeti girilince hesaplanır.";
        // The cost a line kept at the sale (OrderLineCostSnapshot); a line that kept none follows the variant's cost now.
        yield return "Maliyet, satış anında ürün kartında girili olan maliyettir (o an girili değilse kartın güncel maliyeti) ve KDV dahil kabul edilir; Net KDV içindeki KDV'yi düşer.";
    }
}
