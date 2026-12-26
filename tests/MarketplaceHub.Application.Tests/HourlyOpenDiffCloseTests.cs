using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner, 20 Dec 2026 (HourlyReconcilePolicy.ClearsOpenDiff): an hourly read clears the nightly open-differences record only when it
// found no difference; what it could not read is named and compared with what the nights left open. Made-up ids.
public sealed class HourlyOpenDiffCloseTests
{
    private static NightlyDiffSelection Selection(params string[] kinds) => new([.. kinds.Select(kind => new NightlyDiffChoice(Guid.NewGuid(), kind, null, null))]);

    [Fact]
    public void Same_skipped_passive_and_unknowns_the_send_cannot_change_clear_it()
    {
        Assert.True(HourlyReconcilePolicy.ClearsOpenDiff(Selection(NightlyReadKinds.Same, NightlyReadKinds.UnreadableNotSendable, NightlyReadKinds.Skipped,
            MarketplaceComparisonOutcomes.PassiveOffer, MarketplaceComparisonOutcomes.NotApproved)));
        Assert.True(HourlyReconcilePolicy.ClearsOpenDiff(Selection()));
    }

    [Fact]
    public void A_difference_keeps_it() => Assert.False(HourlyReconcilePolicy.ClearsOpenDiff(Selection(NightlyReadKinds.Same, NightlyReadKinds.Different)));

    // B13-3: what the read could not judge no longer keeps it by itself; the variants are named, and the nights' lines decide
    // (FullStockReconcileIssues.UnansweredAsync).
    [Theory]
    [InlineData(NightlyReadKinds.UnreadableSent, true)]
    [InlineData(NightlyReadKinds.NoRow, true)]
    [InlineData(NightlyReadKinds.Missing, true)]
    [InlineData(NightlyReadKinds.UnreadableNotSendable, false)]
    [InlineData(NightlyReadKinds.Skipped, false)]
    public void A_candidate_not_read_is_named(string kind, bool unread)
    {
        var selection = Selection(NightlyReadKinds.Same, kind);
        Assert.True(HourlyReconcilePolicy.ClearsOpenDiff(selection));
        Assert.Equal(unread ? [selection.Choices[1].VariantId] : [], HourlyReconcilePolicy.Unread(selection));
    }

    [Fact]
    public void The_note_of_an_unread_record_goes_on_and_off_and_names_the_ways_the_connection_has()
    {
        var at = new DateTimeOffset(2026, 12, 20, 2, 14, 0, TimeSpan.FromHours(3));
        var open = NightlySummaryText.IssueSummary(2);
        var text = NightlySummaryText.NotChecked(open, at, true);
        Assert.Equal("Son gece kontrolünde 2 teklifin farkı kapanmadı. Bu fark artık kontrol edilmiyor: pazaryerini okuyan bir kontrol zamanlanmamış, en son 20 Aralık 2026 02:14 tarihinde bakıldı."
            + " Kapanıp kapanmadığını görmek için Stok ve Fiyat Kontrolü'nü Gölge ya da Yalnız Farkı Gönder yöntemiyle elle başlatın ya da zamanlamada bu yöntemlerden birini seçin.", text);
        Assert.Equal(text, NightlySummaryText.NotChecked(text, at, true));
        Assert.Equal((open, open), (NightlySummaryText.Checked(text), NightlySummaryText.Checked(open)));
        Assert.EndsWith("zamanlanmamış. Kapanıp kapanmadığını görmek için Stok ve Fiyat Kontrolü'nü Gölge yöntemiyle elle başlatın ya da zamanlamada bu yöntemi seçin.",
            NightlySummaryText.NotChecked(open, null, false), StringComparison.Ordinal);
        var blocked = NightlySummaryText.CannotCheck(text, at, "Otomatik fiyat-stok yazması kapalı.");
        Assert.Equal("Son gece kontrolünde 2 teklifin farkı kapanmadı. Bu fark artık kontrol edilmiyor: otomatik fiyat-stok yazması kapalı olduğu için Stok ve Fiyat Kontrolü çalışamıyor, en son 20 Aralık 2026 02:14 tarihinde bakıldı.", blocked);
        Assert.Equal((open, text), (NightlySummaryText.Checked(blocked), NightlySummaryText.NotChecked(blocked, at, true)));
        Assert.Equal("Son gece kontrolünde 2 teklifin farkı kapanmamıştı. Elle başlatılan kontrolde (20 Aralık 2026 02:14) kapanmamış fark kalmadı; kayıt kapatıldı.",
            NightlySummaryText.ClosedByManual(2, at));
    }

    [Fact]
    public void The_closing_text_names_the_hourly_check()
    {
        var text = NightlySummaryText.ClosedByHourly(9, new DateTimeOffset(2026, 12, 20, 5, 15, 0, TimeSpan.FromHours(3)));
        Assert.Equal("Son gece kontrolünde 9 teklifin farkı kapanmamıştı. Saatlik kontrolde (20 Aralık 2026 05:15) tüm teklifler okundu, kapanmamış fark kalmadı; kayıt kapatıldı.", text);
        Assert.DoesNotContain(" · ", text);
        Assert.EndsWith("kapanmamış fark kalmadı; okunamayan 2 teklif gecenin saydığı farklardan değil. Kayıt kapatıldı.", NightlySummaryText.ClosedByHourly(9, DateTimeOffset.UnixEpoch, 2), StringComparison.Ordinal);
        Assert.EndsWith("kalmadı; ilanı olmayan 3 teklif gecenin saydığı farklardan değil. Kayıt kapatıldı.", NightlySummaryText.ClosedByHourly(9, DateTimeOffset.UnixEpoch, 0, 3), StringComparison.Ordinal);
        Assert.EndsWith("kalmadı; okunamayan 2 teklif ve ilanı olmayan 3 teklif gecenin saydığı farklardan değil. Kayıt kapatıldı.", NightlySummaryText.ClosedByHourly(9, DateTimeOffset.UnixEpoch, 2, 3), StringComparison.Ordinal);
    }
}
