using System.Text.Json;
using MarketplaceHub.Infrastructure.Adapters.Pazarama;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A second decision after one whose answer was lost finds no waiting request; the order's list still shows the decided
// one, and only that tells it apart from an order without any cancel request.
public sealed class PazaramaDecidedCancelRequestTests
{
    [Theory]
    [InlineData("""{"refundId":"r1","orderNumber":696730236,"refundStatus":2}""", true)]
    [InlineData("""{"refundId":"r1","orderNumber":696730236,"refundStatus":3}""", true)]
    [InlineData("""{"refundId":"r1","orderNumber":696730236,"refundStatus":1}""", false)]
    [InlineData("""{"refundId":"r1","orderNumber":111,"refundStatus":2}""", false)]
    [InlineData("""{"refundId":"r1","orderNumber":696730236}""", false)]
    [InlineData("", false)]
    public void A_decided_request_of_this_order_is_told_apart(string row, bool decided)
    {
        using var document = JsonDocument.Parse($$"""{"data":{"refundList":[{{row}}]},"success":true}""");

        Assert.Equal(decided, PazaramaPackageActionMapper.HasDecidedCancelRequest(document.RootElement, 696730236));
        Assert.Equal(!decided, PazaramaPackageActionMapper.CancelRequests(document.RootElement, 696730236).NoneWaitingText.EndsWith("bulunamadı.", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{"data":{}}""")]
    [InlineData("""{"data":null}""")]
    public void An_answer_without_a_list_tells_nothing(string json)
    {
        using var document = JsonDocument.Parse(json);

        Assert.False(PazaramaPackageActionMapper.HasDecidedCancelRequest(document.RootElement, 1));
    }
}
