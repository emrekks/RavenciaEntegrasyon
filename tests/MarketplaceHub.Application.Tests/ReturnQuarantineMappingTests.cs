using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Adapters.Trendyol.Mapping;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// İade karantinası (scan 4 Dec 2026, B8): one Trendyol claim the mapper cannot read no longer fails the whole claim page.
public sealed class ReturnQuarantineMappingTests
{
    private const string Good = """{"claimId":"GOOD-1","orderNumber":"O-1","lastModifiedDate":1764000000000,"items":[{"orderLine":{"id":"L-1"},"claimItems":[{"id":"CI-1","claimItemStatus":{"name":"Created"}}]}]}""";

    [Fact]
    public void AnUnreadableClaimIsAnIssueNamingIt_AndThePageKeepsItsOtherClaims()
    {
        // BAD-1 carries an item of the wrong shape (a number where an object belongs); NOORDER-1 names no order.
        var json = $$"""{"page":0,"totalPages":2,"content":[{{Good}},{"claimId":"BAD-1","orderNumber":"O-2","items":[1]},{"claimId":"NOORDER-1"}]}""";

        var page = TrendyolJsonMapper.Returns(json, 3, 0);

        Assert.Equal(["GOOD-1"], page.Items.Select(claim => claim.ExternalClaimId));
        Assert.True(page.HasMore);
        Assert.Equal("1", page.NextCursor);
        Assert.Equal([("BAD-1", ReturnQuarantinePolicy.ClaimContractInvalid), ("NOORDER-1", ReturnQuarantinePolicy.ClaimWithoutOrder)], page.Issues!.Select(issue => (issue.Identity, issue.Code)));
    }

    [Fact]
    public void AClaimWithoutAReadableNumberIsNamedByItsPlace_AndAPageWithoutItsListStillFails()
    {
        var page = TrendyolJsonMapper.Returns("""{"page":4,"content":[7]}""", 50, 4);
        Assert.Empty(page.Items);
        Assert.Equal("page:4:0", Assert.Single(page.Issues!).Identity);
        Assert.False(ReturnQuarantine.NamesClaim(page.Issues![0].Identity));

        Assert.Throws<JsonException>(() => TrendyolJsonMapper.Returns("""{"page":0,"totalElements":3}"""));
    }

    [Fact]
    public void AClaimWithoutAnOrderNumberIsASkipNotAQuarantine()
    {
        Assert.False(ReturnQuarantinePolicy.Quarantines(ReturnQuarantinePolicy.ClaimWithoutOrder));
        Assert.True(ReturnQuarantinePolicy.Quarantines(ReturnQuarantinePolicy.ClaimContractInvalid));
        Assert.True(ReturnQuarantinePolicy.Quarantines("HEPSIBURADA_CLAIM_CONTRACT_INVALID"));
    }

    [Theory]
    [InlineData("C-9", true)]
    [InlineData("offset:12", false)]
    [InlineData("page:0:3", false)]
    [InlineData("unknown", false)]
    [InlineData(" ", false)]
    public void OnlyAnIssueNamingAClaimIsQuarantined(string identity, bool quarantined) =>
        Assert.Equal(quarantined, ReturnQuarantine.NamesClaim(identity));

    [Fact]
    public void OnlyAFaultOfTheClaimsOwnRecordIsKeptFromStoppingTheRead()
    {
        Assert.True(ReturnReadService.IsClaimRecordFault(new JsonException()));
        Assert.True(ReturnReadService.IsClaimRecordFault(new InvalidOperationException()));
        Assert.True(ReturnReadService.IsClaimRecordFault(new FormatException()));
        Assert.False(ReturnReadService.IsClaimRecordFault(new ObjectDisposedException("db")));
        Assert.False(ReturnReadService.IsClaimRecordFault(new OperationCanceledException()));
        Assert.False(ReturnReadService.IsClaimRecordFault(new Microsoft.EntityFrameworkCore.DbUpdateException()));
    }
}
