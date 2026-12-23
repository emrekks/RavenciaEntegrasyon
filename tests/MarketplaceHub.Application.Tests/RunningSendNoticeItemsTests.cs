using System.Text.Json;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The bell's Ayrıntı rows of a send (RunningSendNotices.Notice): a card whose result nobody learnt is neither "Hata" nor
// "Başarılı", and it is the worse of a model's two cards when the other is done.
public sealed class RunningSendNoticeItemsTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid Family = Guid.NewGuid();

    [Fact]
    public void A_card_with_an_unknown_result_carries_no_result_word()
    {
        var items = Items(Job("SUCCEEDED", ProductBatchResultPolicy.IncompleteResultCode, Family));
        var item = Assert.Single(items);
        Assert.Null(Result(item));
    }

    [Fact]
    public void A_model_with_a_done_and_an_unknown_card_is_not_shown_as_done()
    {
        var items = Items(Job("SUCCEEDED", null, Family), Job("SUCCEEDED", ProductBatchResultPolicy.IncompleteResultCode, Family));
        var item = Assert.Single(items);
        Assert.Null(Result(item));
    }

    [Fact]
    public void Done_and_failed_cards_keep_their_words()
    {
        Assert.Equal("success", Result(Assert.Single(Items(Job("SUCCEEDED", null, Family)))));
        Assert.Equal("error", Result(Assert.Single(Items(Job("DEAD", "X", Family), Job("SUCCEEDED", ProductBatchResultPolicy.IncompleteResultCode, Family)))));
    }

    private static string? Result(JsonElement item) =>
        item.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.String ? result.GetString() : null;

    private static RunningSendRows.SendJob Job(string status, string? code, Guid family)
    {
        var card = new RunningSendRows.Card(Guid.NewGuid(), "Ürün", family, "MZ300");
        var row = new RunningSendRows.Row(Guid.NewGuid(), Tenant, Guid.NewGuid(), MarketplaceJobTypes.ProductCreate, status, code, null, DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch, "c-1", null, null, null, null, null, false, false, false, false);
        return new(row, [card]);
    }

    private static List<JsonElement> Items(params RunningSendRows.SendJob[] jobs)
    {
        var send = new RunningSendRows.Send(Guid.NewGuid(), "TRENDYOL", "Mağaza", RunningSendPolicy.Publish, "c-1", jobs, "MZ300", 1, jobs[0].Cards[0].Id);
        var notice = RunningSendNotices.Notice(Tenant, send, new Dictionary<Guid, (int Refused, int Sent, string? Reason)>())!;
        using var payload = JsonDocument.Parse(notice.Payload!);
        return [.. payload.RootElement.GetProperty("items").EnumerateArray().Select(item => item.Clone())];
    }
}
