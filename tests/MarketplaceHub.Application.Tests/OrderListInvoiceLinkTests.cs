using System.Text.Json;
using MarketplaceHub.Api.Security;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// PRF-006: the order list carries no invoice link (a bearer secret that opens the invoice without a session), only
// whether one exists; the link itself comes from GET /orders/{id}, behind the same role rule as before.
public sealed class OrderListInvoiceLinkTests
{
    private static OrderListView Row(bool hasLink) => new(Guid.NewGuid(), "TY-1", "NEW", "TRY", 100m, DateTimeOffset.UtcNow, 1, 1, 1, HasInvoiceDocumentLink: hasLink);

    [Fact]
    public void TheListRowHoldsNoLinkField()
    {
        Assert.Null(typeof(OrderListView).GetProperty("InvoiceDocumentUrl"));
        var json = JsonSerializer.Serialize(Row(true), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain("invoiceDocumentUrl", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("http", json, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"hasInvoiceDocumentLink\":true", json);
    }

    [Theory]
    [InlineData("OWNER", true)]
    [InlineData("ADMINISTRATOR", true)]
    [InlineData("READONLY", false)]
    [InlineData(null, false)]
    public void ARoleThatMayNotOpenInvoicesIsNotOfferedTheMarketplaceLink(string? role, bool offered)
    {
        var page = new PageResult<OrderListView>([Row(true)], null, false);
        Assert.Equal(offered, InvoiceLinkVisibility.ForRole(page, role).Items[0].HasInvoiceDocumentLink);
    }
}
