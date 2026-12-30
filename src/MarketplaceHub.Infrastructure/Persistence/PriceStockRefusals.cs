using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The one rule for a size whose changed stock or price the marketplace refused and has not taken since, by the send log: the lines and cells of the Admin
// Paneli's window and a store's counts of today. A refusal does not say which of the two it was for, so it counts for each that changed; two codes do say it.
// Stock taken later makes no refused price good, nor a price a refused stock.
internal static class PriceStockRefusals
{
    // The marketplace took or refused the line. One whose answer is awaited or never came, that failed on the way, or that a newer one replaced is neither.
    internal static readonly string[] Answered = [.. OpenJobFailures.TakenResults, PriceStockSendResults.Rejected];

    internal static IQueryable<PriceStockSendLog> OfStock(AppDbContext db, IQueryable<PriceStockSendLog> lines)
    {
        var taken = OpenJobFailures.TakenResults;
        // Refused for its price alone: the line's stock was not written, and goes with the next send.
        const string forPrice = TrendyolPriceRefusal.Code;
        return StockChanged(lines).Where(line => line.Result == PriceStockSendResults.Rejected && line.ErrorCode != forPrice
            && !db.PriceStockSendLogs.Any(later => later.TenantId == line.TenantId && later.ConnectionId == line.ConnectionId && later.VariantId == line.VariantId && later.CreatedAt > line.CreatedAt
                && taken.Contains(later.Result) && later.NewQuantity != null));
    }

    internal static IQueryable<PriceStockSendLog> OfPrice(AppDbContext db, IQueryable<PriceStockSendLog> lines)
    {
        var taken = OpenJobFailures.TakenResults;
        // Its price was written, then its stock refused.
        const string forStock = PriceStockService.StockRefusedPriceWrittenCode;
        return PriceChanged(lines).Where(line => line.Result == PriceStockSendResults.Rejected && line.ErrorCode != forStock
            && !db.PriceStockSendLogs.Any(later => later.TenantId == line.TenantId && later.ConnectionId == line.ConnectionId && later.VariantId == line.VariantId && later.CreatedAt > line.CreatedAt
                && taken.Contains(later.Result) && later.NewSalePrice != null));
    }

    // Stock and price go in one send; a line counts for the value it changed.
    internal static IQueryable<PriceStockSendLog> StockChanged(IQueryable<PriceStockSendLog> lines) => lines.Where(line => line.NewQuantity != null && line.NewQuantity != line.PreviousQuantity);
    internal static IQueryable<PriceStockSendLog> PriceChanged(IQueryable<PriceStockSendLog> lines) =>
        lines.Where(line => line.NewSalePrice != null && line.NewSalePrice != line.PreviousSalePrice || line.NewListPrice != null && line.NewListPrice != line.PreviousListPrice);
}
