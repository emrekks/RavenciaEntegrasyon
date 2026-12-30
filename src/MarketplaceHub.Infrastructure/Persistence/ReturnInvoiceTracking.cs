using System.Linq.Expressions;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;

namespace MarketplaceHub.Infrastructure.Persistence;

// InvoiceLabelPolicy.ForTracking over the Returns page's label expression (ReturnQueryService.ReturnInvoiceLabelAsync): a claim of a
// store whose "Fatura Takibi" is off, on an order without a panel or uploaded invoice, waits for nothing. Where every store is tracked the label
// stays the very expression it was, after one small read of the connections.
internal static class ReturnInvoiceTracking
{
    private static readonly string[] Awaiting = ["FATURA_BEKLIYOR", InvoiceLabelPolicy.ShopifyUnconfirmedInvoiceLabel];

    internal static async Task<Expression<Func<ReturnClaim, string>>> ApplyAsync(AppDbContext db, Expression<Func<ReturnClaim, string>> label, Guid tenantId, CancellationToken cancellationToken)
    {
        var untracked = await db.PlatformConnections.AsNoTracking().Where(connection => connection.TenantId == tenantId).Where(InvoiceLabelPolicy.Untracked)
            .Select(connection => connection.Id).ToArrayAsync(cancellationToken);
        if (untracked.Length == 0) return label;
        var uploadedOrderIds = PanelUploadedInvoices.OrderIds(db, tenantId);
        Expression<Func<ReturnClaim, bool>> withoutInvoice = claim => untracked.Contains(claim.ConnectionId) && !uploadedOrderIds.Contains(claim.OrderId)
            && !db.Invoices.Any(invoice => invoice.TenantId == tenantId && invoice.OrderId == claim.OrderId && invoice.OriginalInvoiceId == null
                && db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == invoice.ProviderConnectionId
                    && (connection.Status == ConnectionStatus.Active || connection.Status == ConnectionStatus.Verified)));
        var claim = label.Parameters[0];
        var condition = ReplacingExpressionVisitor.Replace(withoutInvoice.Parameters[0], claim, withoutInvoice.Body);
        var waits = Expression.Call(typeof(Enumerable), nameof(Enumerable.Contains), [typeof(string)], Expression.Constant(Awaiting), label.Body);
        return Expression.Lambda<Func<ReturnClaim, string>>(
            Expression.Condition(Expression.AndAlso(condition, waits), Expression.Constant(InvoiceLabelPolicy.OutsidePanelLabel), label.Body), claim);
    }
}
