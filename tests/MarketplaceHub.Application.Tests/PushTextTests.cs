using System.Text.Json;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The line a locked phone shows: kind, platform, store and number, never an order number or a notice's own text.
public sealed class PushTextTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 22, 9, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("NEW_ORDERS", 1, false, "1 Yeni Sipariş")]
    [InlineData("NEW_ORDERS", 3, false, "3 Yeni Sipariş")]
    [InlineData("NEW_ORDERS", 50, true, "50+ Yeni Sipariş")]
    [InlineData("NEW_ORDERS", null, false, "Yeni Sipariş")]
    [InlineData("CANCELLED_ORDERS", 1, false, "1 Sipariş İptal Edildi")]
    [InlineData("CANCELLED_ORDERS", 3, false, "3 Sipariş İptal Edildi")]
    [InlineData("CANCELLED_ORDERS", 50, true, "50+ Sipariş İptal Edildi")]
    [InlineData("CANCELLED_ORDERS", null, false, "Sipariş İptal Edildi")]
    [InlineData("JOB_ERRORS", 1, false, "İşlem Hatası")]
    [InlineData("JOB_ERRORS", 3, false, "İşlem Hatası")]
    [InlineData("JOB_ERRORS", 50, true, "İşlem Hatası")]
    [InlineData("JOB_ERRORS", null, false, "İşlem Hatası")]
    [InlineData("INVOICE_ERRORS", 1, false, "Fatura Hatası")]
    [InlineData("INVOICE_ERRORS", 3, false, "Fatura Hatası")]
    [InlineData("INVOICE_ERRORS", 50, true, "Fatura Hatası")]
    [InlineData("INVOICE_ERRORS", null, false, "Fatura Hatası")]
    [InlineData("ORDER_QUARANTINE", 1, false, "Okunamayan Sipariş")]
    [InlineData("ORDER_QUARANTINE", 3, false, "Okunamayan Sipariş")]
    [InlineData("ORDER_QUARANTINE", 50, true, "Okunamayan Sipariş")]
    [InlineData("ORDER_QUARANTINE", null, false, "Okunamayan Sipariş")]
    public void EachKindHasItsWords(string kind, int? number, bool atLeast, string words) =>
        Assert.Equal($"Trendyol Ravencia: {words}", PushText.Body(kind, "TRENDYOL", "Ravencia", new(number, atLeast)));

    [Theory]
    [InlineData("TRENDYOL", "Trendyol Ravencia", "Trendyol Ravencia: 3 Yeni Sipariş")]
    [InlineData("TRENDYOL", "TRENDYOL Ravencia", "TRENDYOL Ravencia: 3 Yeni Sipariş")]
    [InlineData("TRENDYOL", null, "Trendyol: 3 Yeni Sipariş")]
    [InlineData(null, "Mağaza", "Mağaza: 3 Yeni Sipariş")]
    [InlineData(null, null, "Ravencia: 3 Yeni Sipariş")]
    [InlineData(" ", " ", "Ravencia: 3 Yeni Sipariş")]
    public void TheSourceNamesThePlatformOnce(string? platform, string? store, string expected) =>
        Assert.Equal(expected, PushText.Body("NEW_ORDERS", platform, store, new(3)));

    [Fact]
    public void ManyNoticesAreOneLine() => Assert.Equal("Ravencia: 12 Yeni Bildirim", PushText.ManyBody(12));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"id":"x"}""")]
    [InlineData("""{"items":[]}""")]
    [InlineData("""{"items":7}""")]
    public void ACardWithoutRecordsHasNoNumber(string? payload) => Assert.Equal(PushCount.Unknown, PushText.CountOf(payload));

    [Theory]
    [InlineData(1, 1, false)]
    [InlineData(3, 3, false)]
    [InlineData(49, 49, false)]
    [InlineData(50, 50, true)]
    [InlineData(80, 50, true)]
    public void TheNumberComesFromTheCard(int orders, int number, bool atLeast) =>
        Assert.Equal(new PushCount(number, atLeast), PushText.CountOf(OrderCard(orders, NewOrderNoticePolicy.Href)));

    [Fact]
    public void ASumKeepsWhatIsNotKnown()
    {
        Assert.Equal(new PushCount(4), PushCount.Sum([new(1), new(3)]));
        Assert.Equal(new PushCount(53, true), PushCount.Sum([new(50, true), new(3)]));
        Assert.Equal(new PushCount(4, true), PushCount.Sum([PushCount.Unknown, new(3)]));
        Assert.Equal(PushCount.Unknown, PushCount.Sum([PushCount.Unknown]));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void NoOrderNumberReachesTheText(int orders)
    {
        var added = PushText.Body("NEW_ORDERS", "TRENDYOL", "Ravencia", PushText.CountOf(OrderCard(orders, NewOrderNoticePolicy.Href)));
        var cancelled = PushText.Body("CANCELLED_ORDERS", "TRENDYOL", "Ravencia", PushText.CountOf(OrderCard(orders, number => CancelledOrderNoticePolicy.Href(orders, number))));
        Assert.Equal($"Trendyol Ravencia: {orders} Yeni Sipariş", added);
        Assert.Equal($"Trendyol Ravencia: {orders} Sipariş İptal Edildi", cancelled);
        Assert.DoesNotContain("99887", added + cancelled, StringComparison.Ordinal);
    }

    // The bell's card as the order notices store it (NewOrderNotice.NoticeCard).
    private static string OrderCard(int orders, Func<string?, string> href)
    {
        var items = Enumerable.Range(1, orders).Take(NewOrderNotice.MaximumItems)
            .Select(index => new NewOrderNotice.NoticeSubject("order", Guid.NewGuid().ToString("D"), $"99887{index:D4}", href($"99887{index:D4}"))).ToList();
        var key = NewOrderNoticePolicy.ClientKey(Guid.NewGuid(), Guid.NewGuid());
        return JsonSerializer.Serialize(new NewOrderNotice.NoticeCard(key, NewOrderNoticePolicy.Message("Trendyol", orders), "info", At, false, NewOrderNoticePolicy.Title, "Sipariş okuma",
            href(orders == 1 ? "998870001" : null), NewOrderNoticePolicy.ActionLabel, "TRENDYOL", Guid.NewGuid().ToString("D"), "Ravencia", orders == 1 ? items[0] : null, orders == 1 ? null : items, key, true,
            "Otomatik"), NewOrderNotice.PayloadJson);
    }
}
