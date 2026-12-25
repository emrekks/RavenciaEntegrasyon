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
