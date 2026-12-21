using MarketplaceHub.Domain;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner, 21 Dec 2026 (ListingSendHold): on Trendyol a variant whose link is archived, blacklisted, removed, not found or not
// confirmed gets no send; it goes again once a read sees it on sale. The pure rule and its words.
public sealed class ListingSendHoldTests
{
    private static readonly DateTimeOffset Seen = new(2026, 12, 20, 0, 44, 36, TimeSpan.Zero);

    private static MarketplaceVariantLink Link(string? health = null, string? state = ListingSaleState.OnSale, string? reason = null,
        DateTimeOffset? lastSeen = null, string? lookup = null, DateTimeOffset? lookupAt = null, string? barcode = "869") => new()
        {
            ExternalId = "x",
            ExternalBarcode = barcode,
            HealthStatus = health,
            SaleState = state,
            SaleStateReason = reason,
            LastSeenAt = lastSeen ?? Seen,
            LastLookupOutcome = lookup,
            LastLookupAt = lookupAt
        };

    public static TheoryData<string, MarketplaceVariantLink?, string?> TrendyolCases() => new()
    {
        // Sent: on sale, closed for a stock of 0, unknown sale state, one signal only (SUSPECT), twice refused (bulk sends leave it to SkipsPush).
        { "on sale", Link(), null },
        { "on sale without a barcode of its own", Link(barcode: null), null },
        { "stock zero", Link(state: ListingSaleState.OffSale, reason: ListingSaleState.StockZero), null },
        { "never read", Link(state: null), null },
        { "closed without a reason", Link(state: ListingSaleState.OffSale), null },
        { "suspect on sale", Link(health: MarketplaceVariantLinkHealth.Suspect), null },
        { "found by a lookup", Link(lookup: MarketplaceListingLookupOutcome.Found, lookupAt: Seen.AddHours(1)), null },
        { "not found before it was seen again", Link(lookup: MarketplaceListingLookupOutcome.NotFound, lookupAt: Seen.AddHours(-1)), null },
        // Held.
        { "archived", Link(state: ListingSaleState.OffSale, reason: ListingSaleState.Archived), ListingSaleState.Archived },
        { "archived and suspect (MZ048, 21 Dec)", Link(health: MarketplaceVariantLinkHealth.Suspect, state: ListingSaleState.OffSale, reason: ListingSaleState.Archived, barcode: null), ListingSaleState.Archived },
        { "blacklisted", Link(state: ListingSaleState.OffSale, reason: ListingSaleState.Blacklisted), ListingSaleState.Blacklisted },
        { "no link", null, ListingSendHold.NotLinked },
        { "removed by the owner", Link(health: MarketplaceVariantLinkHealth.Unlinked), ListingSendHold.NotLinked },
        { "typed by hand, not confirmed", Link(health: MarketplaceVariantLinkHealth.Unverified), ListingSendHold.NotLinked },
        { "broken by the scans", Link(health: MarketplaceVariantLinkHealth.NotFound), ListingSendHold.NotFound },
        { "a lookup said not found after it was last seen", Link(lookup: MarketplaceListingLookupOutcome.NotFound, lookupAt: Seen.AddHours(20)), ListingSendHold.NotFound },
        { "the lookup outranks an on-sale state read earlier", Link(lookup: MarketplaceListingLookupOutcome.NotFound, lookupAt: Seen.AddHours(20), state: ListingSaleState.OnSale), ListingSendHold.NotFound }
    };

    [Theory]
    [MemberData(nameof(TrendyolCases))]
    public void Trendyol_holds_only_what_its_link_says(string because, MarketplaceVariantLink? link, string? held)
    {
        Assert.True(held == ListingSendHold.Reason("TRENDYOL", link), because);
        Assert.Equal(held, ListingSendHold.Reason("trendyol", link));
    }

    // The other marketplaces keep the blacklist rule only (none names one): their links, states and lookups decide as before.
    [Theory]
    [InlineData("HEPSIBURADA")]
    [InlineData("N11")]
    [InlineData("PAZARAMA")]
    [InlineData(PlatformCodes.PttAvm)]
    [InlineData("SHOPIFY")]
    [InlineData(null)]
    public void Other_marketplaces_are_not_held_by_the_trendyol_rule(string? platform)
    {
        Assert.Null(ListingSendHold.Reason(platform, null));
        Assert.Null(ListingSendHold.Reason(platform, Link(state: ListingSaleState.OffSale, reason: ListingSaleState.Archived)));
        Assert.Null(ListingSendHold.Reason(platform, Link(lookup: MarketplaceListingLookupOutcome.NotFound, lookupAt: Seen.AddHours(20))));
        Assert.Null(ListingSendHold.Reason(platform, Link(health: MarketplaceVariantLinkHealth.Unverified)));
    }

    // A later read that sees the listing (MarkSeen) on sale lets it go again; an owner's removal stays until he undoes it.
    [Fact]
    public void A_read_that_sees_the_listing_on_sale_again_lets_it_go_but_not_one_the_owner_removed()
    {
        var notFound = Link(health: MarketplaceVariantLinkHealth.NotFound, state: ListingSaleState.OffSale, reason: ListingSaleState.Archived,
            lookup: MarketplaceListingLookupOutcome.NotFound, lookupAt: Seen.AddHours(20));
        Assert.Equal(ListingSendHold.NotFound, ListingSendHold.Reason("TRENDYOL", notFound));
        MarketplaceVariantLinkHealth.MarkSeen(notFound, Seen.AddDays(1));
        Assert.Equal(ListingSaleState.Archived, ListingSendHold.Reason("TRENDYOL", notFound));
        (notFound.SaleState, notFound.SaleStateReason) = (ListingSaleState.OnSale, null);
        Assert.Null(ListingSendHold.Reason("TRENDYOL", notFound));

        var removed = Link(health: MarketplaceVariantLinkHealth.Unlinked);
        MarketplaceVariantLinkHealth.MarkSeen(removed, Seen.AddDays(1));
        Assert.Equal(ListingSendHold.NotLinked, ListingSendHold.Reason("TRENDYOL", removed));
    }

    // "Satışa Aç" sends what an archived listing owes before it unarchives it: the archive does not hold that send, the rest still do.
    [Fact]
    public void A_sale_opening_is_not_held_by_the_archive_it_opens()
    {
        Assert.Null(ListingSendHold.Reason("TRENDYOL", Link(state: ListingSaleState.OffSale, reason: ListingSaleState.Archived), saleOpening: true));
        Assert.Equal(ListingSaleState.Blacklisted, ListingSendHold.Reason("TRENDYOL", Link(state: ListingSaleState.OffSale, reason: ListingSaleState.Blacklisted), saleOpening: true));
        Assert.Equal(ListingSendHold.NotFound, ListingSendHold.Reason("TRENDYOL", Link(health: MarketplaceVariantLinkHealth.NotFound), saleOpening: true));
        Assert.Equal(ListingSendHold.NotLinked, ListingSendHold.Reason("TRENDYOL", null, saleOpening: true));
    }

    [Fact]
    public void The_states_read_in_the_owners_words()
    {
        Assert.Equal("Trendyol'da Eşleşmedi", ListingSendHold.Label("TRENDYOL", ListingSendHold.NotLinked, null));
        Assert.Equal("Trendyol'da Bulunamadı (son görülme 20.12.2026)", ListingSendHold.Label("TRENDYOL", ListingSendHold.NotFound, Seen));
        Assert.Equal("Trendyol'da Bulunamadı (son görülme bilinmiyor)", ListingSendHold.Label("TRENDYOL", ListingSendHold.NotFound, null));
        Assert.Equal("Trendyol'da Satışa Kapalı (arşivde)", ListingSendHold.Label("TRENDYOL", ListingSaleState.Archived, Seen));
        Assert.Equal("Trendyol'da Satışa Kapalı (arşivde); fiyat ve stok gönderilmez.", ListingSendHold.Note("TRENDYOL", ListingSaleState.Archived, Seen));
        // The blacklist keeps its own words and code.
        Assert.Equal(SaleClosedPriceStock.Note("TRENDYOL", ListingSaleState.Blacklisted), ListingSendHold.Note("TRENDYOL", ListingSaleState.Blacklisted, Seen));
        Assert.Equal(SaleClosedPriceStock.Code, ListingSendHold.RowCode("TRENDYOL", ListingSaleState.Blacklisted));
        Assert.Equal(ListingSendHold.Code, ListingSendHold.RowCode("TRENDYOL", ListingSaleState.Archived));

        var note = ListingSendHold.SkippedNote("TRENDYOL", [("MZ048-02", ListingSaleState.Archived, Seen), ("MZ048-01", ListingSaleState.Archived, Seen),
            ("REY280101010", ListingSendHold.NotFound, Seen), ("SC-1", ListingSendHold.NotLinked, null)]);
        Assert.Equal("Fiyat ve stok gönderilmedi. Trendyol'da Bulunamadı: REY280101010. Trendyol'da Eşleşmedi: SC-1. Trendyol'da Satışa Kapalı (arşivde): MZ048-01, MZ048-02.", note);
        Assert.Equal(SaleClosedPriceStock.SkippedNote("TRENDYOL", ["SC-2"]), ListingSendHold.SkippedNote("TRENDYOL", [("SC-2", ListingSaleState.Blacklisted, null)]));
        foreach (var text in new[] { note, ListingSendHold.Label("TRENDYOL", ListingSendHold.NotFound, Seen) })
        {
            Assert.DoesNotContain(" · ", text);
            Assert.DoesNotContain("silin", text, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Equal("N11'de Eşleşmedi", ListingSendHold.Label(PlatformCodes.N11, ListingSendHold.NotLinked, null));
        Assert.Equal("PttAVM'de Eşleşmedi", ListingSendHold.Label(PlatformCodes.PttAvm, ListingSendHold.NotLinked, null));
    }
}
