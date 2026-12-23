using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The invoice page's label of an issued invoice follows the delivery's evidence: confirmed on the marketplace it reads "Faturası
// Mevcut" (FATURA_KONTROLDE) whatever the invoice's own state still says; without it the invoice is on its way or not on the
// platform. The current delivery state decides over an older confirmed attempt. This is the label the row's actions read; the page
// shows an invoice in review as "İnceleme Gerekli" (WorkspaceInvoiceDisplayStatus, MarketplaceSalesInvoiceLabelTests).
public sealed class InvoiceConfirmedDeliveryLabelTests
{
    [Theory]
    [InlineData(InvoiceStatus.MarketplacePending, "CONFIRMED", false, "FATURA_KONTROLDE")]
    [InlineData(InvoiceStatus.MarketplaceFailed, "CONFIRMED", false, "FATURA_KONTROLDE")]
    [InlineData(InvoiceStatus.ManualReview, "CONFIRMED", false, "FATURA_KONTROLDE")]
    [InlineData(InvoiceStatus.MarketplacePending, null, true, "FATURA_KONTROLDE")]
    [InlineData(InvoiceStatus.MarketplacePending, null, false, "FATURA_ISLENIYOR")]
    [InlineData(InvoiceStatus.MarketplacePending, "SUBMITTED", true, "FATURA_ISLENIYOR")]
    [InlineData(InvoiceStatus.MarketplaceFailed, "FAILED", true, "FATURA_PLATFORMA_AKTARILMADI")]
    [InlineData(InvoiceStatus.ManualReview, null, false, "FATURA_PLATFORMA_AKTARILMADI")]
    public void TheLabelFollowsTheConfirmedDelivery(InvoiceStatus status, string? deliveryState, bool confirmedBefore, string expected)
    {
        var at = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
        var package = new WorkspacePackageProjection(Guid.NewGuid(), "PKG-1", Guid.NewGuid(), Guid.NewGuid(), null, null, ShipmentPackageStatus.Delivered, "Delivered", at,
            MarketplaceInvoiceStatus.Unknown, null, null, null, null);
        var order = new WorkspaceOrderProjection(package.OrderId, "2000000001", "DELIVERED", at, "{}", "{}", "{}");
        var connection = new WorkspaceConnectionProjection(package.ConnectionId, "TRENDYOL", "Trendyol", true, "PRODUCTION");
        var invoice = new WorkspaceInvoiceProjection(Guid.NewGuid(), order.Id, package.Id, status, "GIB2026000000001", null, "remote-1", at, deliveryState, confirmedBefore);

        Assert.Equal(expected, InvoiceWorkspaceLabels.WorkspaceInvoiceStatus(package, order, invoice, connection));
    }
}
