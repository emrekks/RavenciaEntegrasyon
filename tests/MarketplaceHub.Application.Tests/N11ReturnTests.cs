using System.Xml.Linq;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.N11;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class N11ReturnTests
{
    private static XElement ListResponse(string claims, int pageCount = 1) => XElement.Parse($$"""
        <ns3:ClaimReturnListResponse xmlns:ns3="http://www.n11.com/ws/schemas">
          <result><status>success</status></result>
          <pagingData><currentPage>0</currentPage><pageSize>20</pageSize><totalCount>2</totalCount><pageCount>{{pageCount}}</pageCount></pagingData>
          <claimReturnList>{{claims}}</claimReturnList>
        </ns3:ClaimReturnListResponse>
        """);

    private const string WaitingClaim = """
        <claimReturn><claimReturnId>98765</claimReturnId><status>APPROVAL_WAITING</status><returnReasonType>DEFECTIVE</returnReasonType>
          <returnReasonDescription>Ürün kusurlu</returnReasonDescription><orderNumber>205412345678</orderNumber><requestDate>2026-10-10</requestDate>
          <productId>4455667788</productId><quantity>2</quantity><shipmentCompany>Yurtiçi Kargo</shipmentCompany><trackingNumber>YK123</trackingNumber></claimReturn>
        """;

    [Fact]
    public void ClaimsMapToTheSharedReturnModel()
    {
        var page = N11ReturnMapper.Page(ListResponse(WaitingClaim), 0);

        var claim = Assert.Single(page.Items);
        Assert.Equal("98765", claim.ExternalClaimId);
        Assert.Equal("205412345678", claim.ExternalOrderId);
        Assert.Equal(ReturnClaimStatus.ActionRequired, MarketplaceReturnStatus.Canonicalize(claim.RawStatus));
        Assert.Equal("Ürün kusurlu", claim.ReasonText);
        Assert.Equal("YK123", claim.CargoTrackingNumber);
        Assert.Equal(2m, Assert.Single(claim.Lines).Quantity);
        Assert.Contains("4455667788", claim.RawJson);
        Assert.False(page.HasMore);
    }

    [Theory]
    [InlineData("REQUESTED", ReturnClaimStatus.ActionRequired)]
    [InlineData("PENDING", ReturnClaimStatus.ActionRequired)]
    [InlineData("APPROVED", ReturnClaimStatus.Approved)]
    [InlineData("DENIED", ReturnClaimStatus.Rejected)]
    [InlineData("CANCELLED", ReturnClaimStatus.Cancelled)]
    [InlineData("MANUAL_REFUND", ReturnClaimStatus.Completed)]
    public void N11StatesReachTheSharedReturnStates(string n11Status, ReturnClaimStatus expected)
    {
        Assert.Equal(expected, MarketplaceReturnStatus.Canonicalize(N11ReturnMapper.CanonicalStatus(n11Status)));
    }

    // Owner, 18 Dec 2026 (claim 28671165): a REQUESTED claim the buyer has not shipped back is "Talep Oluşturuldu" on n11,
    // not waiting for the seller; with the buyer's return tracking number it waits (owner, 9 Dec 2026). The other states
    // do not depend on the shipment.
    [Theory]
    [InlineData("REQUESTED", null, ReturnClaimStatus.Requested)]
    [InlineData("REQUESTED", "  ", ReturnClaimStatus.Requested)]
    [InlineData("requested", null, ReturnClaimStatus.Requested)]
    [InlineData("REQUESTED", "TRK1", ReturnClaimStatus.ActionRequired)]
    [InlineData("PENDING", null, ReturnClaimStatus.ActionRequired)]
    [InlineData("PENDED", null, ReturnClaimStatus.ActionRequired)]
    [InlineData("APPROVED", null, ReturnClaimStatus.Approved)]
    [InlineData("SOMETHING_NEW", null, ReturnClaimStatus.Unknown)]
    public void A_requested_claim_waits_for_the_seller_only_once_the_buyer_ships_it(string n11Status, string? trackingNumber, ReturnClaimStatus expected) =>
        Assert.Equal(expected, MarketplaceReturnStatus.Canonicalize(N11ReturnMapper.ClaimStatus(n11Status, trackingNumber)));

    [Fact]
    public void A_requested_claim_without_shipment_reads_as_created_on_the_claim_and_its_line()
    {
        var claim = N11ReturnMapper.Claim(XElement.Parse("""
            <claimReturn><claimReturnId>28671165</claimReturnId><status>REQUESTED</status><orderNumber>225433966425</orderNumber>
              <requestDate>18/12/2026</requestDate><productId>1</productId><quantity>1</quantity></claimReturn>
            """))!;

        Assert.Equal("Created", claim.RawStatus);
        Assert.Equal("Created", Assert.Single(claim.Lines).RawStatus);
        Assert.Equal(ReturnClaimStatus.Requested, MarketplaceReturnStatus.Canonicalize(claim.RawStatus, claim.CargoTrackingLink));
    }

    [Theory]
    [InlineData(ReturnClaimStatus.ActionRequired, "WaitingInAction", null, ReturnClaimStatus.Requested, "Created", true)]
    [InlineData(ReturnClaimStatus.ActionRequired, "WaitingInAction", "", ReturnClaimStatus.Requested, "Created", true)]
    // A claim the buyer had shipped, a seller's receipt, or a word other than the plain request is left to the usual rules.
    [InlineData(ReturnClaimStatus.ActionRequired, "WaitingInAction", "TRK1", ReturnClaimStatus.Requested, "Created", false)]
    [InlineData(ReturnClaimStatus.ActionRequired, "RECEIVED_BY_SELLER", null, ReturnClaimStatus.Requested, "Created", false)]
    [InlineData(ReturnClaimStatus.ActionRequired, "WaitingInAction", null, ReturnClaimStatus.ActionRequired, "WaitingInAction", false)]
    [InlineData(ReturnClaimStatus.Approved, "Accepted", null, ReturnClaimStatus.Requested, "Created", false)]
    public void Only_a_never_shipped_waiting_claim_goes_back_to_requested(ReturnClaimStatus stored, string storedRaw, string? storedTracking, ReturnClaimStatus target, string remoteRaw, bool expected) =>
        Assert.Equal(expected, ReturnIngestionService.IsN11RequestBeforeShipment(stored, storedRaw, storedTracking, target, remoteRaw));

    [Fact]
    public void FurtherPagesAreFollowedUntilThePageCount()
    {
        var page = N11ReturnMapper.Page(ListResponse(WaitingClaim, pageCount: 3), 1);

        Assert.True(page.HasMore);
        Assert.Equal("2", page.NextCursor);
    }

    // The docs' second sample nests pagingData inside claimReturnList: its page count is read there too (before 6 Dec 2026
    // the walk stopped after the first 20 claims).
    [Fact]
    public void APageCountInsideTheClaimListIsFollowed()
    {
        var nested = XElement.Parse($$"""
            <ns3:ClaimReturnListResponse xmlns:ns3="http://www.n11.com/ws/schemas">
              <result><status>success</status></result>
              <claimReturnList>{{WaitingClaim}}<pagingData><currentPage>0</currentPage><pageSize>20</pageSize><totalCount>41</totalCount><pageCount>3</pageCount></pagingData></claimReturnList>
            </ns3:ClaimReturnListResponse>
            """);

        var first = N11ReturnMapper.Page(nested, 0);
        Assert.True(first.HasMore);
        Assert.Equal("1", first.NextCursor);
        Assert.False(N11ReturnMapper.Page(nested, 2).HasMore);
    }

    // No page count at all: a full page of 20 is followed by the next, a shorter one ends the walk.
    [Fact]
    public void WithoutAPageCountAFullPageIsFollowed()
    {
        static XElement Unpaged(int claims) => XElement.Parse($$"""
            <ns3:ClaimReturnListResponse xmlns:ns3="http://www.n11.com/ws/schemas">
              <result><status>success</status></result>
              <claimReturnList>{{string.Concat(Enumerable.Range(1, claims).Select(i => WaitingClaim.Replace("98765", $"9{i:000}")))}}</claimReturnList>
            </ns3:ClaimReturnListResponse>
            """);

        Assert.True(N11ReturnMapper.Page(Unpaged(20), 0).HasMore);
        Assert.Null(N11ReturnMapper.Page(Unpaged(20), 0).TotalCount);
        Assert.False(N11ReturnMapper.Page(Unpaged(19), 0).HasMore);
        Assert.False(N11ReturnMapper.Page(Unpaged(0), 0).HasMore);
        // With n11's page count the walk knows its length.
        Assert.Equal(2, N11ReturnMapper.Page(ListResponse(WaitingClaim), 0).TotalCount);
    }

    // B14B-A01: a full page whose 20 rows all lack a claim or order number is still a full page: the rows go to the issue
    // list and the walk goes on (it used to count only readable claims, so such a page ended the read).
    [Fact]
    public void AFullPageOfUnreadableRowsIsStillFollowed()
    {
        var unreadable = string.Concat(Enumerable.Range(1, 20).Select(i => $"<claimReturn><claimReturnId>8{i:000}</claimReturnId><status>REQUESTED</status></claimReturn>"));
        var page = N11ReturnMapper.Page(XElement.Parse($$"""
            <ns3:ClaimReturnListResponse xmlns:ns3="http://www.n11.com/ws/schemas">
              <result><status>success</status></result>
              <claimReturnList>{{unreadable}}</claimReturnList>
            </ns3:ClaimReturnListResponse>
            """), 0);

        Assert.Empty(page.Items);
        Assert.Equal(20, page.Issues!.Count);
        Assert.True(page.HasMore);
        Assert.Equal("1", page.NextCursor);
    }

    // Review B4 (7 Dec 2026): without a page count, a page past the end that answers the previous page's claims again ends
    // the walk normally; inside a known count, or on the first page, it does not (the repeated-page guard still applies).
    [Theory]
    [InlineData(1, null, "a,b", "a,b", true)]
    [InlineData(3, null, "a,b", "a,b", true)]
    [InlineData(1, null, "a,b", "c,d", false)]
    [InlineData(1, 41, "a,b", "a,b", false)]
    [InlineData(0, null, null, "a,b", false)]
    [InlineData(1, null, null, null, false)]
    public void AnN11PageRepeatingThePreviousOneEndsTheWalkOnlyWhenTheCountIsUnknown(int page, int? total, string? previous, string? key, bool ends) =>
        Assert.Equal(ends, ReturnReadService.N11UnknownCountEnds(page, total, previous, key));

    [Fact]
    public void ListRequestUsesTurkeyDatesAndAllStates()
    {
        var body = N11HttpClient.ClaimReturnListBody(new DateTimeOffset(2026, 9, 1, 22, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 10, 15, 9, 0, 0, TimeSpan.Zero), 0);

        Assert.Contains("<status>ALL</status>", body);
        Assert.Contains("<startDate>02/09/2026</startDate>", body);
        Assert.Contains("<endDate>15/10/2026</endDate>", body);
        Assert.Contains("<currentPage>0</currentPage>", body);
    }

    [Theory]
    [InlineData("""{"orderLineId":1,"productId":"4455667788"}""", "4455667788")]
    [InlineData("""{"orderLineId":1,"productId":4455667788}""", "4455667788")]
    [InlineData("""{"orderLineId":1}""", null)]
    public void OrderLineSnapshotsExposeTheN11Product(string snapshot, string? productId)
    {
        Assert.Equal(productId, ReturnReadService.N11LineProductId(snapshot));
    }
}
