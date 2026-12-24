using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A marketplace's refusal of specific products or variants is the job's answer, never a failing sync (2 Dec 2026); refused
// credentials, quota and server errors still are.
public sealed class MarketplaceRejectionPolicyTests
{
    [Theory]
    [InlineData("HEPSIBURADA_PRODUCT_PARTIAL_REJECTION", true)]
    [InlineData("PRODUCT_BATCH_REJECTED", true)]
    [InlineData("HEPSIBURADA_PRODUCT_REJECTED", true)]
    [InlineData("PRODUCT_UPDATE_REJECTED: varyant reddedildi", true)]
    // L32-2: some of a product's sizes refused is the same business answer as all of them.
    [InlineData("PRODUCT_APPROVAL_PARTIAL_REJECTION", true)]
    [InlineData("PRODUCT_BATCH_PARTIAL_FAILURE", true)]
    [InlineData("PRODUCT_UPDATE_PARTIAL_FAILURE", true)]
    [InlineData("PRODUCT_ARCHIVE_PARTIAL_FAILURE", true)]
    [InlineData("HEPSIBURADA_CREDENTIALS_REJECTED", false)]
    [InlineData("PAZARAMA_REQUEST_REJECTED", false)]
    [InlineData("HEPSIBURADA_RATE_LIMITED", false)]
    [InlineData("REMOTE_TIMEOUT", false)]
    [InlineData(null, false)]
    public void Only_a_refusal_of_specific_items_is_a_business_answer(string? code, bool rejection) =>
        Assert.Equal(rejection, MarketplaceRejectionPolicy.IsItemRejection(code));

    // Live 9 Dec 2026: Hepsiburada's PRODUCT_APPROVAL cursor holds 14 failures from 1 Dec, counted under the rules of that
    // day (5 superseded checks, 3 partial rejections, 1 contract break, 5 barcode checks). Approval checks run only after a
    // product send, so the streak stands until the next check; that check's refusal or wait ends a streak whose last
    // error is a refusal, while a streak ending in a real fault keeps its count and alarm.
    [Theory]
    [InlineData("HEPSIBURADA_PRODUCT_PARTIAL_REJECTION", 0)]
    [InlineData("PRODUCT_APPROVAL_SUPERSEDED", 0)]
    [InlineData("HEPSIBURADA_PRODUCT_STATUS_CONTRACT_INVALID", 14)]
    [InlineData("PRODUCT_APPROVAL_BARCODES_INVALID", 14)]
    public void The_next_approval_answer_ends_only_a_streak_of_refusals(string lastError, int expected)
    {
        var at = new DateTimeOffset(2026, 12, 1, 20, 13, 14, TimeSpan.Zero);
        var cursor = new SyncCursor { ResourceType = "PRODUCT_APPROVAL", ConsecutiveFailureCount = 14, LastError = lastError, LastErrorAt = at };

        MarketplaceJobProcessor.EndFailureStreak(cursor);

        Assert.Equal(expected, cursor.ConsecutiveFailureCount);
        Assert.Equal(expected == 0 ? null : lastError, cursor.LastError);
        Assert.Equal(expected == 0 ? null : at, cursor.LastErrorAt);
    }
}
