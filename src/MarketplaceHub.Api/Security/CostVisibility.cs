using MarketplaceHub.Application;

namespace MarketplaceHub.Api.Security;

// B14B-I03 (review 7 Dec 2026): a product's cost price is for the roles that work in the panel, the rule the catalogue
// workbook already follows (GET products/transfer/export.xlsx is Working, SEC-009). OWNER, ADMINISTRATOR, OPERATIONS and
// ACCOUNTING get every answer unchanged; READONLY gets the same answer with the unit cost left out (null): the variant's
// cost price, a tariff row's or a promotion offer's cost, the cost part of a price's profit breakdown (UnitProfitCostsView,
// which names the cost beside the cargo, fee, withholding and VAT it is counted with), an order's product cost and its
// return on cost, a line's cost price, and the before/after text of a cost change in Ürün Hareketleri. Only the answer
// changes; nothing is stored differently. Profit figures stay (an owner decision: they are the reports' point).
public static class CostVisibility
{
    public const string Masked = "***";

    public static bool CanSee(string? role) => RoleAuthorizationMiddleware.CanSeeCostPrices(role);

    public static ProductView ForRole(ProductView product, string? role) =>
        CanSee(role) ? product : product with { Variants = [.. product.Variants.Select(variant => variant with { CostPrice = null })] };

    public static PageResult<ProductView> ForRole(PageResult<ProductView> page, string? role) =>
        CanSee(role) ? page : page with { Items = [.. page.Items.Select(product => ForRole(product, role))] };

    public static ServiceResult<ProductView> ForRole(ServiceResult<ProductView> result, string? role) =>
        CanSee(role) || result.Value is null ? result : ServiceResult<ProductView>.Ok(ForRole(result.Value, role));

    public static ServiceResult<CommissionTariffRowPage> ForRole(ServiceResult<CommissionTariffRowPage> result, string? role) =>
        CanSee(role) || result.Value is not { } page ? result : ServiceResult<CommissionTariffRowPage>.Ok(page with
        {
            Items = [.. page.Items.Select(row => row with { CostPrice = null, Choices = row.Choices?.Select(choice => choice with { Costs = null }).ToList() })]
        });

    public static ServiceResult<PromotionOfferDetail> ForRole(ServiceResult<PromotionOfferDetail> result, string? role)
    {
        if (CanSee(role) || result.Value is not { } detail) return result;
        return ServiceResult<PromotionOfferDetail>.Ok(detail with
        {
            Plus = detail.Plus?.Select(offer => offer with { CostPrice = null, Now = Price(offer.Now), Plus = Price(offer.Plus) }).ToList(),
            Advantage = detail.Advantage?.Select(offer => offer with { CostPrice = null, Now = Price(offer.Now), Stars = [.. offer.Stars.Select(star => star with { Price = Price(star.Price)! })] }).ToList(),
            Flash = detail.Flash?.Select(offer => offer with { CostLow = null, CostHigh = null, Now = Price(offer.Now), Slots = [.. offer.Slots.Select(slot => slot with { Price = Price(slot.Price)! })] }).ToList()
        });

        static PromotionPriceView? Price(PromotionPriceView? price) => price is null ? null : price with { Costs = null };
    }

    public static ReportOrderProfitPage ForRole(ReportOrderProfitPage page, string? role) =>
        CanSee(role) ? page : page with
        {
            Items = [.. page.Items.Select(order => order with { Cost = null, ProfitOnCost = null, Lines = [.. order.Lines.Select(line => line with { CostPrice = null })] })]
        };

    // Stok raporu: an item's capital is its units times its cost, so the items (En Çok Sermaye, Ölü Stok) leave it out;
    // the totals and the groups (category, colour, size, price band) keep theirs.
    public static ReportInventoryView ForRole(ReportInventoryView view, string? role) =>
        CanSee(role) ? view : view with { TopCapital = WithoutCapital(view.TopCapital), Dead = WithoutCapital(view.Dead) };

    private static IReadOnlyList<ReportStockItemView> WithoutCapital(IReadOnlyList<ReportStockItemView> items) => [.. items.Select(item => item with { Capital = null })];

    public static PageResult<ProductActivityView> ForRole(PageResult<ProductActivityView> page, string? role) =>
        CanSee(role) ? page : page with
        {
            Items = [.. page.Items.Select(row => row.Field == ProductChangeFields.Cost
                ? row with { PreviousValue = row.PreviousValue is null ? null : Masked, NewValue = row.NewValue is null ? null : Masked }
                : row)]
        };
}
