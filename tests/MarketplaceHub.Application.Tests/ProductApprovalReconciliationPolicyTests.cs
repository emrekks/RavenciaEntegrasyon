using MarketplaceHub.Application;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class ProductApprovalReconciliationPolicyTests
{
    [Fact]
    public void ResetsOnlyWhenEveryVariantIsConfirmedMissing()
    {
        var allMissing = new[]
        {
            new RemotePublicationStatus("100", "NOT_FOUND", null, null, null, "{}"),
            new RemotePublicationStatus("200", "not_found", null, null, null, "{}")
        };
        var partiallyFound = new[]
        {
            new RemotePublicationStatus("100", "NOT_FOUND", null, null, null, "{}"),
            new RemotePublicationStatus("200", "APPROVED", "content-1", "variant-1", null, "{}")
        };

        Assert.True(ProductApprovalReconciliationPolicy.ShouldResetMissingPublication(2, allMissing));
        Assert.False(ProductApprovalReconciliationPolicy.ShouldResetMissingPublication(2, partiallyFound));
        Assert.False(ProductApprovalReconciliationPolicy.ShouldResetMissingPublication(3, allMissing));
        Assert.False(ProductApprovalReconciliationPolicy.ShouldResetMissingPublication(0, Array.Empty<RemotePublicationStatus>()));
    }

    [Fact]
    public void ACardTheMarketplaceConfirmedCreatedIsNeverResetForNotBeingListed()
    {
        var allMissing = new[]
        {
            new RemotePublicationStatus("100", "NOT_FOUND", null, null, null, "{}"),
            new RemotePublicationStatus("200", "NOT_FOUND", null, null, null, "{}")
        };

        Assert.False(ProductApprovalReconciliationPolicy.ShouldResetMissingPublication(2, allMissing, createConfirmed: true));
        Assert.True(ProductApprovalReconciliationPolicy.ShouldResetMissingPublication(2, allMissing, createConfirmed: false));
    }

    // 27-1: the send's result never came; "not found" of the first day may be a product still being opened.
    [Fact]
    public void ACardWhoseSendResultIsUnknown_IsNotResetInItsFirstDay()
    {
        var missing = new[] { new RemotePublicationStatus("100", "NOT_FOUND", null, null, null, "{}") };
        var started = new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.Zero);
        bool Resets(bool unknown, double hours, bool confirmed = false) => ProductApprovalReconciliationPolicy.ShouldResetMissingPublication(1, missing, confirmed, unknown, started, started.AddHours(hours));

        Assert.False(Resets(unknown: true, 0));
        Assert.False(Resets(unknown: true, 23.9));
        Assert.True(Resets(unknown: true, 24));
        Assert.False(Resets(unknown: true, 24, confirmed: true));
        Assert.True(Resets(unknown: false, 0));
    }

    // Scan C-15: Shopify's search lags behind a product just created; "not found" resets a Shopify card only after the
    // search's grace and only when no SKU of it was confirmed created.
    [Fact]
    public void AShopifyCardIsResetOnlyAfterTheSearchGraceAndWhenNothingWasConfirmedCreated()
    {
        var allMissing = new[]
        {
            new RemotePublicationStatus("SKU-1", "NOT_FOUND", null, null, null, "{}"),
            new RemotePublicationStatus("SKU-2", "NOT_FOUND", null, null, null, "{}")
        };
        var started = new DateTimeOffset(2026, 11, 13, 10, 0, 0, TimeSpan.Zero);

        Assert.False(ProductApprovalReconciliationPolicy.ShouldResetMissingShopifyPublication(2, allMissing, createConfirmed: false, started, started.AddMinutes(5)));
        Assert.True(ProductApprovalReconciliationPolicy.ShouldResetMissingShopifyPublication(2, allMissing, createConfirmed: false, started, started.AddMinutes(15)));
        Assert.False(ProductApprovalReconciliationPolicy.ShouldResetMissingShopifyPublication(2, allMissing, createConfirmed: true, started, started.AddHours(5)));
        Assert.True(ProductApprovalReconciliationPolicy.ShopifyFirstCheckDelay > TimeSpan.Zero);
    }

    [Fact]
    public void TrendyolsDuplicateBarcodeRefusalSaysTheProductIsThere()
    {
        // Live 5.11.2026, MZ021Y-CD-34 sent again after its first create had gone through.
        Assert.True(ProductBatchResultPolicy.SaysBarcodeExists("Aynı barkodlu bir ürününüz bulunduğundan yeni ürün oluşturulamaz. Barkod: MZ021Y-CD-34"));
        Assert.False(ProductBatchResultPolicy.SaysBarcodeExists("Web Color alanı zorunludur."));
        Assert.False(ProductBatchResultPolicy.SaysBarcodeExists(null));

        // The job summary names barcodes Trendyol found in the store as found, not as unlisted.
        Assert.Equal("Trendyol 3 varyantın 3 tanesinin barkodunu mağazada zaten buldu; bu varyantların durumu onay kontrolünde barkodla sorgulanıp eşleştiriliyor.",
            ProductBatchResultPolicy.IncompleteSummary("Trendyol", 0, 3, 3));
        Assert.Equal("Trendyol gönderim sonucunda 4 varyantın 1 tanesini bildirmedi; Trendyol 4 varyantın 2 tanesinin barkodunu mağazada zaten buldu; bu varyantların durumu onay kontrolünde barkodla sorgulanıp eşleştiriliyor.",
            ProductBatchResultPolicy.IncompleteSummary("Trendyol", 1, 2, 4));
    }

    [Fact]
    public void DetectsMultipleApprovedContentIdsAndOnlyBlocksWritesForThatCondition()
    {
        var split = new[]
        {
            new RemotePublicationStatus("100", "APPROVED", "content-1", "variant-1", null, "{}"),
            new RemotePublicationStatus("200", "approved", "content-2", "variant-2", null, "{}"),
            new RemotePublicationStatus("300", "PENDING_APPROVAL", "content-3", "variant-3", null, "{}")
        };
        var oneContent = new[]
        {
            new RemotePublicationStatus("100", "APPROVED", "content-1", "variant-1", null, "{}"),
            new RemotePublicationStatus("200", "APPROVED", "content-1", "variant-2", null, "{}")
        };

        Assert.True(ProductApprovalReconciliationPolicy.HasSplitApprovedContents(split));
        Assert.False(ProductApprovalReconciliationPolicy.HasSplitApprovedContents(oneContent));
        Assert.True(ProductApprovalReconciliationPolicy.RequiresContentSplitReview(" product_approval_content_split "));
        Assert.False(ProductApprovalReconciliationPolicy.RequiresContentSplitReview("PRODUCT_APPROVAL_PENDING"));
    }

    [Theory]
    [InlineData(0, 15)]
    [InlineData(14, 15)]
    [InlineData(15, 15)]
    [InlineData(59, 15)]
    [InlineData(60, 30)]
    [InlineData(5 * 60 + 59, 30)]
    [InlineData(6 * 60, 120)]
    [InlineData(23 * 60 + 59, 120)]
    [InlineData(24 * 60, 120)]
    [InlineData(48 * 60 - 1, 120)]
    [InlineData(48 * 60, 6 * 60)]
    [InlineData(5 * 24 * 60, 6 * 60)]
    public void APendingApprovalIsCheckedLessOftenTheLongerItWaits(int pendingMinutes, int expectedMinutes)
    {
        var started = new DateTimeOffset(2026, 10, 21, 9, 0, 0, TimeSpan.Zero);

        var delay = ProductApprovalReconciliationPolicy.PendingRecheckDelay(started, started.AddDays(7), started.AddMinutes(pendingMinutes));

        Assert.Equal(TimeSpan.FromMinutes(expectedMinutes), delay);
    }

    [Fact]
    public void TheLastCheckIsNotPlannedPastTheDeadline()
    {
        var started = new DateTimeOffset(2026, 10, 21, 9, 0, 0, TimeSpan.Zero);
        var deadline = started.AddDays(7);

        Assert.Equal(TimeSpan.FromMinutes(61), ProductApprovalReconciliationPolicy.PendingRecheckDelay(started, deadline, deadline.AddHours(-1)));
        Assert.Equal(TimeSpan.FromMinutes(1), ProductApprovalReconciliationPolicy.PendingRecheckDelay(started, deadline, deadline.AddMinutes(5)));
    }

    [Fact]
    public void OnlyAnApprovedVariantWithItsLinksIsLeftOutOfTheNextRead()
    {
        Assert.True(ProductApprovalReconciliationPolicy.IsSettledLive("LIVE", hasProductLink: true, hasVariantLink: true));
        Assert.False(ProductApprovalReconciliationPolicy.IsSettledLive("APPROVAL_PENDING", hasProductLink: true, hasVariantLink: true));
        Assert.False(ProductApprovalReconciliationPolicy.IsSettledLive("CREATE_ACCEPTED", hasProductLink: true, hasVariantLink: true));
        Assert.False(ProductApprovalReconciliationPolicy.IsSettledLive("LIVE", hasProductLink: false, hasVariantLink: true));
        Assert.False(ProductApprovalReconciliationPolicy.IsSettledLive("LIVE", hasProductLink: true, hasVariantLink: false));
    }

    [Theory]
    [InlineData("CREATE_ACCEPTED", 30, "APPROVAL_PENDING")]
    [InlineData("APPROVAL_PENDING", 30, "APPROVAL_PENDING")]
    [InlineData(ProductBatchResultPolicy.ResultUnknownStatus, 0, ProductBatchResultPolicy.ResultUnknownStatus)]
    [InlineData(ProductBatchResultPolicy.ResultUnknownStatus, 23, ProductBatchResultPolicy.ResultUnknownStatus)]
    [InlineData(ProductBatchResultPolicy.ResultUnknownStatus, 24, "MANUAL_REVIEW")]
    public void ANotFoundBarcodeWhoseCreateWasNeverConfirmedStaysUnknownThenGoesToReview(string listingStatus, int hoursSinceCheckBegan, string expected)
    {
        var started = new DateTimeOffset(2026, 11, 13, 9, 0, 0, TimeSpan.Zero);

        Assert.Equal(expected, ProductApprovalReconciliationPolicy.NotFoundStatus(listingStatus, started, started.AddHours(hoursSinceCheckBegan)));
    }

    // 79-1: the panel's own sentence says "toplu gönderim", not "batch".
    [Fact]
    public void A_line_left_out_of_a_result_is_told_in_Turkish() =>
        Assert.Equal("Trendyol toplu gönderim sonucunda bu barkod yer almadı; durumu barkodla sorgulanıyor.", ProductBatchResultPolicy.MissingReason("Trendyol"));

    // A row written before the wording changed still reads as "not listed" (CreatedOfferPrices compares the stored reason).
    [Fact]
    public void A_line_stored_with_the_earlier_sentence_is_still_recognised()
    {
        Assert.True(ProductBatchResultPolicy.IsMissingReason("Pazarama", "Pazarama batch sonucunda bu barkod yer almadı; durumu barkodla sorgulanıyor."));
        Assert.True(ProductBatchResultPolicy.IsMissingReason("Pazarama", ProductBatchResultPolicy.MissingReason("Pazarama")));
        Assert.False(ProductBatchResultPolicy.IsMissingReason("Pazarama", "Trendyol batch sonucunda bu barkod yer almadı; durumu barkodla sorgulanıyor."));
    }

    // Hepsiburada counts the status requests of every account against the one address: the first half hour as closely as ever, then seldom.
    [Theory]
    [InlineData(0, true, 1)]
    [InlineData(9, true, 1)]
    [InlineData(10, true, 5)]
    [InlineData(0, false, 5)]
    [InlineData(29, false, 5)]
    [InlineData(30, false, 15)]
    [InlineData(30, true, 15)]
    [InlineData(120, false, 30)]
    [InlineData(600, false, 120)]
    [InlineData(4000, false, 360)]
    public void HepsiburadaIsAskedOftenAtFirstAndSeldomLater(int pendingMinutes, bool fileInProgress, int expectedMinutes)
    {
        var started = new DateTimeOffset(2026, 12, 30, 8, 0, 0, TimeSpan.Zero);
        Assert.Equal(TimeSpan.FromMinutes(expectedMinutes),
            ProductApprovalReconciliationPolicy.HepsiburadaRecheckDelay(started, started.AddDays(7), started.AddMinutes(pendingMinutes), fileInProgress));
    }

    // What the processor asks for is what the queue waits: the generic hour's cap does not come between.
    [Theory]
    [InlineData("HEPSIBURADA_PRODUCT_APPROVAL_PENDING", 360, 360)]
    [InlineData("HEPSIBURADA_PRODUCT_IMPORT_PENDING", 120, 120)]
    [InlineData("HEPSIBURADA_PRODUCT_CATALOG_PROCESS", 360, 360)]
    [InlineData("HEPSIBURADA_PRODUCT_APPROVAL_PENDING", 30, 30)]
    [InlineData("HEPSIBURADA_UNAVAILABLE", 360, 60)]
    public void AWaitAtHepsiburadaIsNotCutToAnHour(string code, int requested, int expected)
    {
        var job = new MarketplaceHub.Domain.IntegrationJob { Id = Guid.NewGuid(), JobType = MarketplaceJobTypes.ProductApprovalReconcile, AttemptCount = 40, CorrelationId = "c", EffectIdempotencyKey = "e", JobDedupKey = "d", PayloadHash = "h", PayloadJson = "{}" };
        Assert.Equal(TimeSpan.FromMinutes(expected), MarketplaceHub.Infrastructure.Persistence.JobLeaseService.EffectiveRetryDelay(job, JobExecutionResult.Retry(code, "bekliyor", TimeSpan.FromMinutes(requested))));
    }

    // A product that waits a whole day costs some thirty requests instead of 288.
    [Fact]
    public void AProductThatWaitsADayAtHepsiburadaCostsFewRequests()
    {
        var (started, asked) = (new DateTimeOffset(2026, 12, 30, 8, 0, 0, TimeSpan.Zero), 0);
        for (var now = started; now < started.AddDays(1); now += ProductApprovalReconciliationPolicy.HepsiburadaRecheckDelay(started, started.AddDays(7), now)) asked++;
        Assert.InRange(asked, 20, 30);
    }
}
