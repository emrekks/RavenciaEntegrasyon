using System.Text.Json;
using System.Text.Json.Serialization;
using MarketplaceHub.Api.Catalog;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The products list writes with one shared JsonSerializerOptions. Results.Json gives options without a resolver its own while
// another request may already have locked them: the first lists after a restart could then answer 500 (live, 28 Dec 2026).
public sealed class ProductListJsonOptionsTests
{
    [Fact]
    public void TheSharedOptions_AreLockedWithTheirResolver_BeforeTheFirstRequest()
    {
        Assert.NotNull(CatalogEndpoints.ProductListJson.TypeInfoResolver);
        Assert.True(CatalogEndpoints.ProductListJson.IsReadOnly);
        Assert.NotNull(Results.Json(new { a = 1 }, CatalogEndpoints.ProductListJson));
    }

    [Fact]
    public void TheSharedOptions_StillLeaveNullMembersOut()
    {
        Assert.Equal(JsonIgnoreCondition.WhenWritingNull, CatalogEndpoints.ProductListJson.DefaultIgnoreCondition);
        Assert.Equal("{\"firstName\":\"a\"}", JsonSerializer.Serialize(new { FirstName = "a", LastName = (string?)null }, CatalogEndpoints.ProductListJson));
    }
}
