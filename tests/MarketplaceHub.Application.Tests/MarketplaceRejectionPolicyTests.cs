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
    [InlineData("HEPSIBURADA_CREDENTIALS_REJECTED", false)]
    [InlineData("PAZARAMA_REQUEST_REJECTED", false)]
    [InlineData("HEPSIBURADA_RATE_LIMITED", false)]
    [InlineData("REMOTE_TIMEOUT", false)]
    [InlineData(null, false)]
    public void Only_a_refusal_of_specific_items_is_a_business_answer(string? code, bool rejection) =>
        Assert.Equal(rejection, MarketplaceRejectionPolicy.IsItemRejection(code));
}
