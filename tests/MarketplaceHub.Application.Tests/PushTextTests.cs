using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Push;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The line a locked phone shows: kind, platform, store and number, never an order number or a notice's own text.
public sealed class PushTextTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 22, 9, 0, 0, TimeSpan.Zero);
    private const string Workspace = "Örnek Butik";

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
    [InlineData("INVOICE_ERRORS", 3, false, "3 Fatura Hatası")]
    [InlineData("INVOICE_ERRORS", 50, true, "50+ Fatura Hatası")]
    [InlineData("INVOICE_ERRORS", null, false, "Fatura Hatası")]
    [InlineData("ORDER_QUARANTINE", 1, false, "Okunamayan Sipariş")]
    [InlineData("ORDER_QUARANTINE", 3, false, "Okunamayan Sipariş")]
    [InlineData("ORDER_QUARANTINE", 50, true, "Okunamayan Sipariş")]
    [InlineData("ORDER_QUARANTINE", null, false, "Okunamayan Sipariş")]
    public void EachKindHasItsWords(string kind, int? number, bool atLeast, string words) =>
        Assert.Equal($"Trendyol Ravencia: {words}", PushText.Body(kind, "TRENDYOL", "Ravencia", Workspace, new(number, atLeast)));

    [Theory]
    [InlineData("TRENDYOL", "Trendyol Ravencia", "Trendyol Ravencia: 3 Yeni Sipariş")]
    [InlineData("TRENDYOL", "TRENDYOL Ravencia", "TRENDYOL Ravencia: 3 Yeni Sipariş")]
    [InlineData("TRENDYOL", null, "Trendyol: 3 Yeni Sipariş")]
    [InlineData(null, "Mağaza", "Mağaza: 3 Yeni Sipariş")]
    [InlineData(null, null, "Örnek Butik: 3 Yeni Sipariş")]
    [InlineData(" ", " ", "Örnek Butik: 3 Yeni Sipariş")]
    public void TheSourceNamesThePlatformOnce(string? platform, string? store, string expected) =>
        Assert.Equal(expected, PushText.Body("NEW_ORDERS", platform, store, Workspace, new(3)));

    // An order with only some of its products cancelled is not told as a cancelled order.
    [Theory]
    [InlineData(1, false, 1, "1 Kısmi İptal")]
    [InlineData(3, false, 1, "2 Sipariş İptal Edildi, 1 Kısmi İptal")]
    [InlineData(50, true, 50, "50+ Kısmi İptal")]
    [InlineData(50, true, 10, "40+ Sipariş İptal Edildi, 10+ Kısmi İptal")]
    public void PartialCancellationsAreNamedApart(int number, bool atLeast, int partial, string words) =>
        Assert.Equal($"Trendyol Ravencia: {words}", PushText.Body("CANCELLED_ORDERS", "TRENDYOL", "Ravencia", Workspace, new(number, atLeast, partial)));

    // The card as CancelledOrderNotice writes it: a partial cancellation is marked in its record's label.
    [Fact]
    public void ThePartialCancellationsComeFromTheCard()
    {
        var whole = new NewOrderNotice.NoticeSubject("order", "1", "998870001", "/orders");
        var part = new NewOrderNotice.NoticeSubject("order", "2", "998870002" + CancelledOrderNoticePolicy.PartialLabelSuffix, "/orders");
        Assert.Equal(new PushCount(1, Partial: 1), PushText.CountOf(JsonSerializer.Serialize(new { subject = part }, NewOrderNotice.PayloadJson)));
        var both = PushText.CountOf(JsonSerializer.Serialize(new { items = new[] { whole, part } }, NewOrderNotice.PayloadJson));
        Assert.Equal(new PushCount(2, Partial: 1), both);
        Assert.Equal(new PushCount(3, Partial: 1), PushCount.Sum([both, new(1)]));
    }

    // F4-2: a burst of one store's invoice errors says how many notices it stands for; an unknown result among them is not counted.
    [Theory]
    [InlineData(5, 0, "5 Fatura Hatası")]
    [InlineData(5, 2, "3 Fatura Hatası")]
    [InlineData(5, 4, "Fatura Hatası")]
    [InlineData(5, 5, "Fatura Sonucu Belirsiz")]
    public void ABurstOfInvoiceErrorsIsCounted(int notices, int unknown, string words)
    {
        var phone = new PushRecipient(Guid.NewGuid(), Guid.NewGuid(), "token", "production", At, At, MembershipRole.Owner, Workspace, new Dictionary<string, bool>());
        var burst = Enumerable.Range(0, notices).Select(index => new PushNotice(Guid.NewGuid(), PushKinds.InvoiceErrors, null, "TRENDYOL", "Ravencia", null,
            PushCount.Unknown, At.AddMinutes(index + 1), index < unknown));
        Assert.Equal($"Trendyol Ravencia: {words}", Assert.Single(PushPlan.For(phone, burst)).Body);
    }

    // One notice keeps the fixed words, whatever its card lists.
    [Fact]
    public void ASingleInvoiceErrorCarriesNoNumber()
    {
        var phone = new PushRecipient(Guid.NewGuid(), Guid.NewGuid(), "token", "production", At, At, MembershipRole.Owner, Workspace, new Dictionary<string, bool>());
        var one = new PushNotice(Guid.NewGuid(), PushKinds.InvoiceErrors, null, "TRENDYOL", "Ravencia", null, new(4), At.AddMinutes(1));
        Assert.Equal("Trendyol Ravencia: Fatura Hatası", Assert.Single(PushPlan.For(phone, [one])).Body);
    }

    // One outage stops the orders of many firms: one push that leads to the Admin Paneli, before the shops' own.
    [Fact]
    public void AnOutageOfManyFirmsRingsOnce()
    {
        var phone = new PushRecipient(Guid.NewGuid(), Guid.NewGuid(), "token", "production", At, At, MembershipRole.Owner, Workspace, new Dictionary<string, bool>(), PlatformAdministrator: true);
        PushNotice Alert(int index, string words) => new(Guid.NewGuid(), PushKinds.PlatformAlerts, null, null, $"Firma {index}", InstallationRoomPolicy.FirmHref(Guid.NewGuid()), PushCount.Unknown, At.AddMinutes(1), Words: words);
        var stalled = AdminNoticePolicy.PhoneWords(InstallationRoomPolicy.StalledClientKey(Guid.NewGuid(), At));
        var backup = AdminNoticePolicy.PhoneWords(AttentionNoticePolicy.OffsiteBackupClientKey(At));
        var orders = Enumerable.Range(0, 12).Select(index => new PushNotice(Guid.NewGuid(), PushKinds.NewOrders, null, "N11", $"Mağaza {index}", null, new(1), At.AddMinutes(5)));
        var told = PushPlan.For(phone, [.. Enumerable.Range(0, 12).Select(index => Alert(index, stalled)), Alert(12, backup), .. orders]);
        Assert.Equal([("Admin Paneli: 12 Firmanın Siparişleri Okunmuyor", AdminNoticePolicy.Href)], told.Where(push => push.Body.Contains("Firma", StringComparison.Ordinal)).Select(push => (push.Body, push.Href)));
        Assert.Contains(told, push => push.Body == "Admin Paneli: Google Drive Yedeğinde Sorun Var");
        Assert.Equal(PushPlan.DeviceLimit + 1, told.Count);
    }

    [Fact]
    public void ManyNoticesAreOneLine() => Assert.Equal("Örnek Butik: 12 Yeni Bildirim", PushText.ManyBody(Workspace, 12));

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
        var added = PushText.Body("NEW_ORDERS", "TRENDYOL", "Ravencia", Workspace, PushText.CountOf(OrderCard(orders, NewOrderNoticePolicy.Href)));
        var cancelled = PushText.Body("CANCELLED_ORDERS", "TRENDYOL", "Ravencia", Workspace, PushText.CountOf(OrderCard(orders, number => CancelledOrderNoticePolicy.Href(orders, number))));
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
