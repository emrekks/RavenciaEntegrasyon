using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner, 20 Dec 2026 (HourlyReconcilePolicy.ClearsOpenDiff): an hourly read clears the nightly open-differences record only when it
// read every candidate and left nothing open or unknown that a send could change. Made-up ids.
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

    [Theory]
    [InlineData(NightlyReadKinds.Different)]
    [InlineData(NightlyReadKinds.UnreadableSent)]
    [InlineData(NightlyReadKinds.NoRow)]
    [InlineData(NightlyReadKinds.Missing)]
    public void A_difference_or_a_candidate_not_read_keeps_it(string kind) =>
        Assert.False(HourlyReconcilePolicy.ClearsOpenDiff(Selection(NightlyReadKinds.Same, kind)));

    [Fact]
    public void The_closing_text_names_the_hourly_check()
    {
        var text = NightlySummaryText.ClosedByHourly(9, new DateTimeOffset(2026, 12, 20, 5, 15, 0, TimeSpan.FromHours(3)));
        Assert.Equal("Son gece kontrolünde 9 teklifin farkı kapanmamıştı. Saatlik kontrolde (20 Aralık 2026 05:15) tüm teklifler okundu, kapanmamış fark kalmadı; kayıt kapatıldı.", text);
        Assert.DoesNotContain(" · ", text);
    }
}
