using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MarketplaceHub.Infrastructure.Persistence;

// One store's counts of today (Istanbul's day), read when its row of the window is opened. Numbers alone, in the workspace's own scope.
public sealed class PlatformTenantStoreDay(IServiceScopeFactory scopes, TimeProvider timeProvider)
{
    private static readonly string[] ProductSends = [MarketplaceJobTypes.ProductCreate, MarketplaceJobTypes.ProductUpdate, MarketplaceJobTypes.ProductArchive];
    // A line that never reached the marketplace, or that a newer one replaced, sent nothing.
    private static readonly string[] NotSent = [PriceStockSendResults.Failed, PriceStockSendResults.Superseded];

    // Null: the workspace has no such store.
    public async Task<PlatformStoreDayView?> ReadAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateTenantScope(tenantId);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var platform = await PlatformTenantService.Stores(db, tenantId).Where(store => store.Id == connectionId).Select(store => store.PlatformCode).SingleOrDefaultAsync(cancellationToken);
        if (platform is null) return null;
        var start = ReturnQueryService.IstanbulDayStart(timeProvider.GetUtcNow());
        var lines = db.PriceStockSendLogs.AsNoTracking().Where(line => line.TenantId == tenantId && line.ConnectionId == connectionId && line.CreatedAt >= start && !NotSent.Contains(line.Result));
        var stock = lines.Where(line => line.NewQuantity != null && line.NewQuantity != line.PreviousQuantity);
        var price = lines.Where(line => line.NewSalePrice != null && line.NewSalePrice != line.PreviousSalePrice || line.NewListPrice != null && line.NewListPrice != line.PreviousListPrice);
        return new(
            await db.Orders.AsNoTracking().CountAsync(order => order.TenantId == tenantId && order.ConnectionId == connectionId && order.OrderedAt >= start, cancellationToken),
            await db.ReturnClaims.AsNoTracking().CountAsync(claim => claim.TenantId == tenantId && claim.ConnectionId == connectionId && claim.RequestedAt >= start, cancellationToken),
            !PlatformProfile.QuestionPlatformCodes.Contains(platform) ? null
                : await db.MarketplaceQuestions.AsNoTracking().CountAsync(question => question.TenantId == tenantId && question.ConnectionId == connectionId && question.CreatedAt >= start, cancellationToken),
            await db.IntegrationJobs.AsNoTracking().CountAsync(job => job.TenantId == tenantId && job.ConnectionId == connectionId && ProductSends.Contains(job.JobType)
                && job.Status == JobStatus.Succeeded && job.CompletedAt >= start, cancellationToken),
            await CountAsync(stock, cancellationToken), await RefusedAsync(db, stock, cancellationToken),
            await CountAsync(price, cancellationToken), await RefusedAsync(db, price, cancellationToken),
            await db.MarketplaceDeliveryStates.AsNoTracking().CountAsync(state => state.TenantId == tenantId && state.ConnectionId == connectionId && state.Status == PlatformTenantFacts.DeliveredState && state.CompletedAt >= start, cancellationToken)
                + await db.ManualOrderInvoiceDeliveryStates.AsNoTracking()
                    .CountAsync(state => state.TenantId == tenantId && state.ConnectionId == connectionId && state.Status == PlatformTenantFacts.DeliveredState && state.CompletedAt >= start, cancellationToken));
    }

    private static Task<int> CountAsync(IQueryable<PriceStockSendLog> lines, CancellationToken cancellationToken) => lines.Select(line => line.VariantId).Distinct().CountAsync(cancellationToken);

    // Refused today and not taken since.
    private static Task<int> RefusedAsync(AppDbContext db, IQueryable<PriceStockSendLog> lines, CancellationToken cancellationToken)
    {
        var taken = OpenJobFailures.TakenResults;
        return CountAsync(lines.Where(line => line.Result == PriceStockSendResults.Rejected
            && !db.PriceStockSendLogs.Any(later => later.TenantId == line.TenantId && later.ConnectionId == line.ConnectionId && later.VariantId == line.VariantId
                    && later.CreatedAt > line.CreatedAt && taken.Contains(later.Result))), cancellationToken);
    }
}

// New orders, returns and questions of the day; product sends completed; the sizes whose stock or price was sent, and those refused of them; invoices the
// marketplace has. Questions: null on a marketplace whose questions the panel does not read.
public sealed record PlatformStoreDayView(int Orders, int Returns, int? Questions, int Products, int StockSent, int StockRejected, int PriceSent, int PriceRejected, int Invoices);
