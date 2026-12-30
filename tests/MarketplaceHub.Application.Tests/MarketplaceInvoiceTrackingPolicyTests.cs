using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// "Fatura Takibi": on unless the seller switched it off, and always on while the panel creates the store's invoices.
public sealed class MarketplaceInvoiceTrackingPolicyTests
{
    [Theory]
    // A connection saved before the switch existed, or unreadable settings: as before it.
    [InlineData("TRENDYOL", """{"ExternalWritesEnabled":true,"InvoiceCreationEnabled":false}""", true)]
    [InlineData("SHOPIFY", "{}", true)]
    [InlineData("N11", "", true)]
    [InlineData("N11", null, true)]
    [InlineData("N11", "[]", true)]
    [InlineData("N11", "not json", true)]
    [InlineData("PAZARAMA", """{"InvoiceCreationEnabled":false,"InvoiceTrackingEnabled":true}""", true)]
    [InlineData("PAZARAMA", """{"InvoiceCreationEnabled":false,"InvoiceTrackingEnabled":null}""", true)]
    [InlineData("PAZARAMA", """{"InvoiceCreationEnabled":false,"InvoiceTrackingEnabled":false}""", false)]
    [InlineData("SHOPIFY", """{"InvoiceTrackingEnabled":false}""", false)]
    // Faturalama on (a missing value reads as on outside Shopify): the stored choice does not count.
    [InlineData("PAZARAMA", """{"InvoiceCreationEnabled":true,"InvoiceTrackingEnabled":false}""", true)]
    [InlineData("TRENDYOL", """{"InvoiceTrackingEnabled":false}""", true)]
    // E-Faturam is no store.
    [InlineData("TRENDYOL_EFATURAM", """{"InvoiceTrackingEnabled":false}""", true)]
    public void A_store_is_tracked_unless_switched_off_with_invoice_creation_off(string platform, string? settings, bool tracked) =>
        Assert.Equal(tracked, MarketplaceInvoiceTrackingPolicy.IsTracked(platform, settings));

    [Fact]
    public void It_is_switched_off_only_on_a_store_that_creates_no_invoices()
    {
        Assert.Null(MarketplaceInvoiceTrackingPolicy.UpdateRefusal("N11", null, true));
        Assert.Null(MarketplaceInvoiceTrackingPolicy.UpdateRefusal("N11", true, true));
        Assert.Null(MarketplaceInvoiceTrackingPolicy.UpdateRefusal("N11", false, false));
        Assert.Equal(MarketplaceInvoiceTrackingPolicy.CreationOnMessage, MarketplaceInvoiceTrackingPolicy.UpdateRefusal("N11", false, true));
        Assert.NotNull(MarketplaceInvoiceTrackingPolicy.UpdateRefusal("TRENDYOL_EFATURAM", false, false));
    }

    // Only a label that waits changes, and only without an invoice.
    [Theory]
    [InlineData("FATURA_BEKLIYOR", false, false, "FATURA_PANEL_DISINDA")]
    [InlineData("FATURA_INCELENECEK", false, false, "FATURA_PANEL_DISINDA")]
    [InlineData("FATURA_BEKLIYOR", true, false, "FATURA_BEKLIYOR")]
    [InlineData("FATURA_BEKLIYOR", false, true, "FATURA_BEKLIYOR")]
    [InlineData("FATURA_REDDEDILDI", false, false, "FATURA_REDDEDILDI")]
    [InlineData("FATURA_KONTROLDE", false, false, "FATURA_KONTROLDE")]
    [InlineData("FATURA_BILINMIYOR", false, false, "FATURA_BILINMIYOR")]
    public void Only_a_waiting_label_without_an_invoice_changes(string label, bool hasInvoice, bool tracked, string expected) =>
        Assert.Equal(expected, InvoiceLabelPolicy.ForTracking(label, hasInvoice, tracked));

    [Fact]
    public void The_new_label_waits_for_nothing() => Assert.False(InvoiceLabelPolicy.IsAwaitingInvoiceLabel(InvoiceLabelPolicy.OutsidePanelLabel));
}
