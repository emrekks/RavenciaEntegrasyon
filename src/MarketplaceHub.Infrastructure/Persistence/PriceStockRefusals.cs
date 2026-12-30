using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Pazarama;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The one rule for a size whose changed stock or price the marketplace refused and has not taken since, by the send log: the lines and cells of the Admin
// Paneli's window and a store's counts of today. Most refusals do not say which of the two they were for, so they count for each that changed; the codes that
// do say it (Trendyol's price refusal, Pazarama's of one request, Shopify's stock after a written price) count for that one alone.
// Stock taken later makes no refused price good, nor a price a refused stock.
internal static class PriceStockRefusals
{
    // The marketplace took or refused the line. One whose answer is awaited or never came, that failed on the way, or that a newer one replaced is neither.
    private static readonly string[] Answered = [.. OpenJobFailures.TakenResults, PriceStockSendResults.Rejected];

    internal static IQueryable<PriceStockSendLog> OfStock(AppDbContext db, IQueryable<PriceStockSendLog> lines)
    {
        var taken = OpenJobFailures.TakenResults;
        // Refused for its price alone. Trendyol's line did not write the stock either, which goes with the next send; Pazarama took it.
        const string forPrice = TrendyolPriceRefusal.Code, pazaramaPrice = PazaramaBatchMapper.PriceRejected;
        return StockChanged(lines).Where(line => line.Result == PriceStockSendResults.Rejected && line.ErrorCode != forPrice && line.ErrorCode != pazaramaPrice
            && !db.PriceStockSendLogs.Any(later => later.TenantId == line.TenantId && later.ConnectionId == line.ConnectionId && later.VariantId == line.VariantId && later.CreatedAt > line.CreatedAt
                && taken.Contains(later.Result) && later.NewQuantity != null));
    }

    internal static IQueryable<PriceStockSendLog> OfPrice(AppDbContext db, IQueryable<PriceStockSendLog> lines)
    {
        var taken = OpenJobFailures.TakenResults;
        // Its price was written, its stock refused.
        const string forStock = PriceStockService.StockRefusedPriceWrittenCode, pazaramaStock = PazaramaBatchMapper.StockRejected;
        return PriceChanged(lines).Where(line => line.Result == PriceStockSendResults.Rejected && line.ErrorCode != forStock && line.ErrorCode != pazaramaStock
            && !db.PriceStockSendLogs.Any(later => later.TenantId == line.TenantId && later.ConnectionId == line.ConnectionId && later.VariantId == line.VariantId && later.CreatedAt > line.CreatedAt
                && taken.Contains(later.Result) && later.NewSalePrice != null));
    }

    // The answered lines whose stock was really judged: Trendyol neither wrote nor refused the stock of a line it refused for its price.
    internal static IQueryable<PriceStockSendLog> StockAnswered(IQueryable<PriceStockSendLog> lines)
    {
        var answered = Answered;
        const string forPrice = TrendyolPriceRefusal.Code;
        return StockChanged(lines).Where(line => answered.Contains(line.Result) && line.ErrorCode != forPrice);
    }

    internal static IQueryable<PriceStockSendLog> PriceAnswered(IQueryable<PriceStockSendLog> lines)
    {
        var answered = Answered;
        return PriceChanged(lines).Where(line => answered.Contains(line.Result));
    }

    // Stock and price go in one send; a line counts for the value it changed.
    internal static IQueryable<PriceStockSendLog> StockChanged(IQueryable<PriceStockSendLog> lines) => lines.Where(line => line.NewQuantity != null && line.NewQuantity != line.PreviousQuantity);
    internal static IQueryable<PriceStockSendLog> PriceChanged(IQueryable<PriceStockSendLog> lines) =>
        lines.Where(line => line.NewSalePrice != null && line.NewSalePrice != line.PreviousSalePrice || line.NewListPrice != null && line.NewListPrice != line.PreviousListPrice);
}
