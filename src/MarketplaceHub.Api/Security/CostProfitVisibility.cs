using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;

namespace MarketplaceHub.Api.Security;

// B14B-I03 and its review (coordinator's decision, 8 Dec 2026, listed for the owner): READONLY sees sales, quantities, the
// fees the marketplaces charge and stock quantities, but no product cost, profit, capital or profit rate anywhere, nor
// any figure one of them can be worked back from exactly (a line's cost VAT, a price's cost breakdown, a recommendation
// made by profit). OWNER, ADMINISTRATOR, OPERATIONS and ACCOUNTING (the roles that may download the catalogue workbook with
// every cost, SEC-009) get every answer as it was, the very same object. For READONLY a nullable figure is left out (null),
// a figure the contract cannot leave out is 0; filters and sorts on those figures are not applied for it (the endpoints
// fall back to their default, never an error). Only the answer changes; nothing is stored differently.
public static class CostProfitVisibility
{
    public const string Masked = "***";

    public static bool CanSee(string? role) => RoleAuthorizationMiddleware.CanSeeCostAndProfit(role);

    // --- Catalogue -----------------------------------------------------------------------------------------------------

    public static ProductView ForRole(ProductView product, string? role) =>
        CanSee(role) ? product : product with { Variants = [.. product.Variants.Select(variant => variant with { CostPrice = null })] };

    public static PageResult<ProductView> ForRole(PageResult<ProductView> page, string? role) =>
        CanSee(role) ? page : page with { Items = [.. page.Items.Select(product => ForRole(product, role))] };

    public static ServiceResult<ProductView> ForRole(ServiceResult<ProductView> result, string? role) =>
        CanSee(role) || result.Value is null ? result : ServiceResult<ProductView>.Ok(ForRole(result.Value, role));

    public static ServiceResult<ProductViewsAnswer> ForRole(ServiceResult<ProductViewsAnswer> result, string? role) =>
        CanSee(role) || result.Value is not { } answer ? result : ServiceResult<ProductViewsAnswer>.Ok(new([.. answer.Items.Select(product => ForRole(product, role))],
            [.. answer.Siblings.Select(card => card with { Variants = [.. card.Variants.Select(variant => variant with { CostPrice = null })] })]));

    public static PageResult<ProductActivityView> ForRole(PageResult<ProductActivityView> page, string? role) =>
        CanSee(role) ? page : page with
        {
            Items = [.. page.Items.Select(row => row.Field == ProductChangeFields.Cost
                ? row with { PreviousValue = row.PreviousValue is null ? null : Masked, NewValue = row.NewValue is null ? null : Masked }
                : row)]
        };

    // --- Commission tariffs and promotion offers ------------------------------------------------------------------------

    // A band's price and commission stay; what it leaves (Remaining), its cost breakdown and the band picked for the most
    // profit go.
    public static ServiceResult<CommissionTariffRowPage> ForRole(ServiceResult<CommissionTariffRowPage> result, string? role) =>
        CanSee(role) || result.Value is not { } page ? result : ServiceResult<CommissionTariffRowPage>.Ok(page with
        {
            Items = [.. page.Items.Select(row => row with
            {
                CostPrice = null,
                RecommendedTier = null,
                Choices = row.Choices?.Select(choice => choice with { Remaining = null, Costs = null }).ToList()
            })]
        });

    // The row filter without what reads cost or profit (has a cost, a profit range, a sort by what a band leaves).
    public static CommissionTariffRowFilter ForRole(CommissionTariffRowFilter filter, string? role) =>
        CanSee(role) ? filter : filter with
        {
            HasCost = null,
            ProfitTier = null,
            MinProfit = null,
            MaxProfit = null,
            MinShare = null,
            MaxShare = null,
            Sort = filter.Sort is "tier1" or "tier2" or "tier3" or "tier4" ? null : filter.Sort,
            Descending = filter.Sort is "tier1" or "tier2" or "tier3" or "tier4" ? false : filter.Descending
        };

    public static ServiceResult<PromotionOfferDetail> ForRole(ServiceResult<PromotionOfferDetail> result, string? role)
    {
        if (CanSee(role) || result.Value is not { } detail) return result;
        return ServiceResult<PromotionOfferDetail>.Ok(detail with
        {
            Plus = detail.Plus?.Select(offer => offer with { CostPrice = null, Gain = null, Now = Price(offer.Now), Plus = Price(offer.Plus) }).ToList(),
            Advantage = detail.Advantage?.Select(offer => offer with { CostPrice = null, Now = Price(offer.Now), Stars = [.. offer.Stars.Select(star => star with { Price = Price(star.Price)! })] }).ToList(),
            Flash = detail.Flash?.Select(offer => offer with { CostLow = null, CostHigh = null, Now = Price(offer.Now), Slots = [.. offer.Slots.Select(slot => slot with { Price = Price(slot.Price)! })] }).ToList()
        });

        static PromotionPriceView? Price(PromotionPriceView? price) => price is null ? null : price with { Remaining = null, RemainingHigh = null, Costs = null };
    }

    // --- Reports -------------------------------------------------------------------------------------------------------

    // Sipariş Kârlılık Analizi: the amount and the marketplace's charges stay; the product cost, the profit, its rates and
    // the net VAT (which carries the cost's VAT) go, with the page's profit totals.
    public static ReportOrderProfitPage ForRole(ReportOrderProfitPage page, string? role) =>
        CanSee(role) ? page : page with
        {
            Items = [.. page.Items.Select(order => order with
            {
                Cost = null, Profit = null, ProfitOnCost = null, Margin = null,
                Costs = [.. order.Costs.Select(cost => cost.Key == "netVat" ? cost with { Amount = null } : cost)],
                Lines = [.. order.Lines.Select(line => line with { CostPrice = null })]
            })],
            Profit = null,
            Margin = null,
            ProfitAmount = 0m,
            ProfitOrders = 0,
            // How many orders lack a product cost says where the costs are entered: not READONLY's either.
            MissingCost = 0
        };

    // Orders sorted by what reads cost or profit are sorted by date instead.
    public static string? OrderProfitSort(string? sort, string? role) => CanSee(role) || sort is not ("profit" or "profitOnCost" or "margin") ? sort : null;

    // Genel Bakış and Raporlar: sales, quantities and the marketplaces' charges stay; the product cost, the profits and
    // margins built on it and the net VAT (sales VAT less the cost's VAT) go, with the notes that tell how much of the cost is entered.
    public static ReportSalesView ForRole(ReportSalesView view, string? role) =>
        CanSee(role) ? view : view with
        {
            Cost = WithoutCost(view.Cost),
            Costs = WithoutCostVat(view.Costs),
            DataNotes = [.. view.DataNotes.Except(ReportCostNotes.Of(view.Cost), StringComparer.Ordinal)],
            PreviousAccount = view.PreviousAccount is null ? null : view.PreviousAccount with { Cost = WithoutCost(view.PreviousAccount.Cost), Costs = WithoutCostVat(view.PreviousAccount.Costs) }
        };

    private static ReportCostView WithoutCost(ReportCostView cost) =>
        new(cost.KeptQuantity, 0m, null, 0m, 0m, 0m, null, 0m, null, 0m, 0m, 0m, 0m, null, 0, 0m, cost.KeptRevenue);

    private static ReportCostsView WithoutCostVat(ReportCostsView costs) => costs with { NetVat = null };

    // Stok raporu: units, values at the panel price and cover days stay; the capital (units × cost), its profit, margins,
    // the dead stock's capital and what lacks a cost go, in the totals, the groups and the items.
    public static ReportInventoryView ForRole(ReportInventoryView view, string? role) =>
        CanSee(role) ? view : view with
        {
            Summary = view.Summary with { Capital = 0m, CapitalExVat = null, MissingCostVariants = 0, MissingCostUnits = 0m, Profit = null, Margin = null, ProfitOnCost = null, DeadCapital = 0m },
            Categories = WithoutCapital(view.Categories),
            Colors = WithoutCapital(view.Colors),
            Sizes = WithoutCapital(view.Sizes),
            PriceBands = WithoutCapital(view.PriceBands),
            Cover = WithoutCapital(view.Cover),
            // En Çok Sermaye is chosen and ordered by capital: none. Ölü Stok's items are chosen by units for READONLY
            // (ReportStockQuery.DeadByUnits, set by the endpoint) and listed by units.
            TopCapital = [],
            Dead = [.. WithoutCapital(view.Dead).OrderByDescending(item => item.Units).ThenBy(item => item.Title, StringComparer.Ordinal).ThenBy(item => item.Key, StringComparer.Ordinal)]
        };

    private static IReadOnlyList<ReportStockGroupView> WithoutCapital(IReadOnlyList<ReportStockGroupView> groups) => [.. groups.Select(group => group with { Capital = 0m, CostedUnits = 0m })];

    private static IReadOnlyList<ReportStockItemView> WithoutCapital(IReadOnlyList<ReportStockItemView> items) => [.. items.Select(item => item with { Capital = null })];

    // Stok's Tahmini Kâr: each month's real profit on cost, none for READONLY.
    public static ReportProfitRateView ForRole(ReportProfitRateView view, string? role) =>
        CanSee(role) ? view : view with { Months = [.. view.Months.Select(month => month with { Rate = null })] };
}
