using System.Net;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The end of a Hepsiburada listing walk is what the answer's own total says, at any page size; a page that cannot say it is an
// error the job retries, never the end of the list. Made-up listings, no marketplace is called.
public sealed class HepsiburadaListingWalkTests
{
    private static readonly PlatformConnection Connection = new() { Id = Guid.NewGuid(), TenantId = Guid.NewGuid(), PlatformCode = "HEPSIBURADA", Environment = "PRODUCTION", Status = "ACTIVE", DisplayName = "HB", ExternalStoreId = "m-1", ApiVersion = "V1.0", SettingsJson = "{}" };
    private static readonly HepsiburadaRequestContext Account = new(Connection, new Uri("https://oms.example/"), new Uri("https://listing.example/"), "made-up", "made-up");

    private static Task<AdapterResult<AdapterPageResult<RemoteCatalogProduct>>> Read(HepsiburadaListingServer server, string? cursor, int limit = 250) =>
        HepsiburadaListingWalk.ReadAsync(server.ClientAtTen(null!), null, 100, NullLogger.Instance, Account, new(cursor, limit), CancellationToken.None);

    private static async Task<(List<string> Codes, string? Error)> Walk(HepsiburadaListingServer server, string? start)
    {
        var codes = new List<string>();
        var cursor = start;
        for (var page = 0; page < 200; page++)
        {
            var result = await Read(server, cursor);
            if (!result.IsSuccess) return (codes, result.Error!.Code);
            codes.AddRange(result.Value!.Items.Select(x => x.Variants[0].ExternalVariantId));
            Assert.Equal(cursor?.Contains(':') == true, result.Value.TotalMustMatch);
            if (!result.Value.HasMore) return (codes, null);
            cursor = result.Value.NextCursor;
        }
        throw new InvalidOperationException("The walk never ended.");
    }

    [Theory]
    [InlineData(null, 24, null)]
    [InlineData("0:100", 3, null)]
    [InlineData("0:100", 24, 10)]
    [InlineData("0:100", 5, 50)]
    public async Task Every_listing_is_read_once_whatever_the_page(string? start, int requests, int? cap)
    {
        var listings = HepsiburadaListingServer.Listings(237);
        var server = new HepsiburadaListingServer(listings) { Cap = cap };
        var (codes, error) = await Walk(server, start);
        Assert.Null(error);
        Assert.Equal(listings.Select(x => x.HbSku), codes);
        Assert.Equal(requests, server.Requests.Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0:100")]
    public async Task A_missing_total_or_an_empty_page_before_it_is_an_error_not_the_end(string? start)
    {
        var listings = HepsiburadaListingServer.Listings(237);
        var noTotal = new HepsiburadaListingServer(listings);
        noTotal.Answer = (offset, limit) => offset >= 100 ? HepsiburadaListingServer.Json(noTotal.Page(offset, limit, withTotal: false)) : null;
        Assert.Equal((100, "HEPSIBURADA_LISTING_TOTAL_MISSING"), ((await Walk(noTotal, start)) is var (read, code) ? (read.Count, code) : default));

        var empty = new HepsiburadaListingServer(listings);
        empty.Answer = (offset, limit) => offset >= 100 ? HepsiburadaListingServer.Json(empty.Page(offset, limit, empty: true)) : null;
        var (codes, error) = await Walk(empty, start);
        Assert.Equal((100, "HEPSIBURADA_LISTING_PAGE_EMPTY"), (codes.Count, error));
        // The job retries the page.
        Assert.Equal(AdapterErrorClass.TransientNetwork, (await Read(empty, start is null ? "100" : "100:100")).Error!.Class);
    }

    [Fact]
    public async Task An_empty_shop_and_a_list_that_shrank_to_the_offset_end_the_walk()
    {
        var empty = await Read(new HepsiburadaListingServer([]), null);
        Assert.Equal((true, false, 0, 0), (empty.IsSuccess, empty.Value!.HasMore, empty.Value.Items.Count, empty.Value.TotalCount!.Value));
        var shrunk = await Read(new HepsiburadaListingServer(HepsiburadaListingServer.Listings(100)), "100:100");
        Assert.Equal((true, false, 0), (shrunk.IsSuccess, shrunk.Value!.HasMore, shrunk.Value.Items.Count));
    }

    [Fact]
    public async Task An_answer_from_another_offset_is_an_error_above_ten()
    {
        var server = new HepsiburadaListingServer(HepsiburadaListingServer.Listings(237));
        server.Answer = (_, limit) => HepsiburadaListingServer.Json(server.Page(0, limit));
        Assert.Equal("HEPSIBURADA_LISTING_OFFSET_IGNORED", (await Read(server, "100:100")).Error!.Code);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, true)]
    [InlineData(HttpStatusCode.UnprocessableEntity, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    [InlineData(HttpStatusCode.TooManyRequests, false)]
    public async Task Only_a_refused_size_is_asked_again_at_ten_from_the_same_offset(HttpStatusCode status, bool again)
    {
        var server = new HepsiburadaListingServer(HepsiburadaListingServer.Listings(237)) { RefuseAbove = 10, Refusal = status };
        var result = await Read(server, "100:100");
        Assert.Equal(again, result.IsSuccess);
        Assert.Equal(again ? 2 : 1, server.Requests.Count);
        if (again) Assert.Equal(("110:10", 10, true), (result.Value!.NextCursor, result.Value.Items.Count, result.Value.TotalMustMatch));
    }

    [Fact]
    public void Only_the_read_of_every_listing_takes_the_walks_page_size()
    {
        Assert.True(HepsiburadaListingWalk.Covers(new(null)));
        Assert.True(HepsiburadaListingWalk.Covers(new(null, IncludePendingApproval: true)));
        Assert.False(HepsiburadaListingWalk.Covers(new(DateTimeOffset.UnixEpoch)));
        Assert.False(HepsiburadaListingWalk.Covers(new(null, Barcode: "B")));
        Assert.False(HepsiburadaListingWalk.Covers(new(null, ProductMainId: "M")));
        Assert.False(HepsiburadaListingWalk.Covers(new(null, CatalogStructure: true)));
    }
}
