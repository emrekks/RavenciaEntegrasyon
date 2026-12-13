using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Scan and reviews of 1 Dec 2026, Hepsiburada. Synthetic codes only.
public sealed class HepsiburadaListingPendingTests
{
    // Live finding 2: a link waiting for its Hepsiburada listing gets no price or stock, in a bulk send or one for the
    // variant alone, and is never shown broken.
    [Fact]
    public void A_link_waiting_for_its_listing_is_left_out_of_every_send()
    {
        Assert.True(MarketplaceVariantLinkHealth.SkipsPush(MarketplaceVariantLinkHealth.ListingPending, variantScoped: false));
        Assert.True(MarketplaceVariantLinkHealth.SkipsPush(MarketplaceVariantLinkHealth.ListingPending, variantScoped: true));
        Assert.False(MarketplaceVariantLinkHealth.IsBroken(MarketplaceVariantLinkHealth.ListingPending));

        var link = new MarketplaceVariantLink { ExternalId = "HBCV-1", HealthStatus = MarketplaceVariantLinkHealth.Suspect, HealthReason = "ListingNotFound", Version = 1 };
        Assert.True(HepsiburadaListingPendingPolicy.MarkPending(link, DateTimeOffset.UnixEpoch));
        Assert.Equal((MarketplaceVariantLinkHealth.ListingPending, 2L), (link.HealthStatus, link.Version));
        // A listing read heals it.
        MarketplaceVariantLinkHealth.MarkSeen(link, DateTimeOffset.UnixEpoch.AddHours(1));
        Assert.Null(link.HealthStatus);
        // A code no longer known stays to the scans.
        var gone = new MarketplaceVariantLink { ExternalId = "HBCV-2", HealthStatus = MarketplaceVariantLinkHealth.NotFound, Version = 1 };
        Assert.False(HepsiburadaListingPendingPolicy.MarkPending(gone, DateTimeOffset.UnixEpoch));

        const string message = "Can not update product in matched or in catalog progress status";
        Assert.True(HepsiburadaListingPendingPolicy.SaysInCatalogProcess(new RemoteOperationLine("SKU", false, null, message, false, "IMPORT_FAILED", [message])));
        Assert.False(HepsiburadaListingPendingPolicy.SaysInCatalogProcess(new RemoteOperationLine("SKU", false, null, "Barkod geçersiz", false, "IMPORT_FAILED")));
        // Review 4: the text found only among the line's reasons (another first error code) counts too, in any case.
        Assert.True(HepsiburadaListingPendingPolicy.SaysInCatalogProcess(new RemoteOperationLine("SKU", false, null, "Barkod geçersiz", false, "IMPORT_FAILED", ["Barkod geçersiz", "can not update product in MATCHED or in catalog progress status."])));
        Assert.False(HepsiburadaListingPendingPolicy.SaysInCatalogProcess(new RemoteOperationLine("SKU", false, null, null, false, "IMPORT_FAILED", ["Görsel eksik"])));

        // Review 2: a waiting link Hepsiburada refuses ends as a refused code with the reason; a link not waiting is untouched.
        var waiting = new MarketplaceVariantLink { ExternalId = "HBCV-3", HealthStatus = MarketplaceVariantLinkHealth.ListingPending, Version = 1 };
        Assert.True(HepsiburadaListingPendingPolicy.EndPending(waiting, "Ürün reddedildi", DateTimeOffset.UnixEpoch));
        Assert.Equal(MarketplaceVariantLinkHealth.Rejected, waiting.HealthStatus);
        Assert.False(HepsiburadaListingPendingPolicy.EndPending(new MarketplaceVariantLink { ExternalId = "HBCV-4", Version = 1 }, "x", DateTimeOffset.UnixEpoch));
    }

    // Review 4c: an update line names an hbSku; one that reads like another variant's stock code goes by the HB link only.
    [Fact]
    public void An_update_line_goes_to_its_variant_by_the_hb_link_only()
    {
        var a = new ChannelListingVariant { VariantId = Guid.NewGuid(), ExternalSku = "SKU-A", DesiredStatus = "LIVE", ActualStatus = "LIVE" };
        var b = new ChannelListingVariant { VariantId = Guid.NewGuid(), ExternalSku = "SKU-B", DesiredStatus = "LIVE", ActualStatus = "LIVE" };
        // Variant A's HB code happens to read "SKU-B", variant B's stock code.
        var links = new Dictionary<Guid, string> { [a.VariantId] = "SKU-B", [b.VariantId] = "HBV-B" };
        var lines = ProductJobService.HepsiburadaLinesByStockCode(
            [new("SKU-B", true, "SKU-B", null, false, "UPDATE_APPROVED"), new("HBV-B", true, "HBV-B", null, false, "UPDATE_APPROVED"), new("HBV-NONE", true, "HBV-NONE", null, false, "UPDATE_APPROVED")],
            [a, b], links);
        Assert.Equal(["SKU-A", "SKU-B", "hbSku:HBV-NONE"], lines.Select(line => line.ExternalKey));
        // A product import line keyed by merchantSku stays as it came.
        Assert.Equal("SKU-B", Assert.Single(ProductJobService.HepsiburadaLinesByStockCode([new("SKU-B", true, "HBCV-9", null, false, "WAITING")], [a, b], links)).ExternalKey);
    }

    // Review 4a: an update that left variants out says how many on its row.
    [Fact]
    public void A_refused_update_names_each_size_with_its_reason()
    {
        var refused = new ChannelListingVariant { ExternalSku = "SKU-A", ActualStatus = "UPDATE_REJECTED", RejectionCode = "DESCRIPTION: Açıklamada iletişim bilgisi var", DesiredStatus = "LIVE" };
        var accepted = new ChannelListingVariant { ExternalSku = "SKU-B", ActualStatus = "IMPORT_ACCEPTED", DesiredStatus = "LIVE" };
        Assert.Equal(" Reddedilen: SKU-A (DESCRIPTION: Açıklamada iletişim bilgisi var)", ProductJobService.UpdateRejectionReasons([refused, accepted]));
        Assert.Equal(string.Empty, ProductJobService.UpdateRejectionReasons([accepted]));
    }

    [Fact]
    public void A_long_refusal_list_is_cut_between_variants_and_counts_the_rest()
    {
        var reason = "MEDIA: 3. görsel için verilen linkte geçerli bir görsel yer almalıdır.";
        var refused = Enumerable.Range(1, 42).Select(i => new ChannelListingVariant { ExternalSku = $"SLR007VCD{i:00}", ActualStatus = "UPDATE_REJECTED", RejectionCode = reason, DesiredStatus = "LIVE" }).ToList();
        var text = ProductJobService.UpdateRejectionReasons(refused);
        Assert.True(text.Length <= 900);
        Assert.Matches(@" … \+\d+$", text);
        // Every kept part is whole ("CODE (reason)"), and kept + counted = all 42.
        var kept = text[" Reddedilen: ".Length..text.LastIndexOf(" … +", StringComparison.Ordinal)].Split("; ");
        Assert.All(kept, part => Assert.EndsWith($"({reason})", part, StringComparison.Ordinal));
        Assert.Equal(42, kept.Length + int.Parse(text[(text.LastIndexOf('+') + 1)..], System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void An_update_that_left_variants_out_says_so()
    {
        var payload = new ProductUpdateJobPayload(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "POLL_UNAPPROVED", "UNAPPROVED", "H", "{}", "{}", "{}", "{}", null, null, NotSentVariantIds: [Guid.NewGuid(), Guid.NewGuid()]);
        var result = ProductJobService.SucceededWithSkipped(payload);
        Assert.Equal(("PRODUCT_UPDATE_VARIANTS_SKIPPED", JobCompletionKind.Succeeded), (result.ErrorCode, result.Kind));
        Assert.Contains("2 varyant atlandı", result.ErrorSummary, StringComparison.Ordinal);
        Assert.Null(ProductJobService.SucceededWithSkipped(payload with { NotSentVariantIds = null }).ErrorCode);
    }
}
