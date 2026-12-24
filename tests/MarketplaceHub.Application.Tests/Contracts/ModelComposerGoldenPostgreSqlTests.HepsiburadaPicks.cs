using System.Text.Json;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// The Hepsiburada product update by the fields "Platformlarda Güncelle" picks (owner, 12 Dec 2026: a narrow request for
// pictures alone; 23 Dec 2026: for the name and description too, from the product's editor). Every other pick, and from the
// Ürünler list (bulk) every pick but Görseller alone, builds the whole ticket-api package; this golden pins it per pick so the
// narrow request can never change it.
public sealed partial class ModelComposerGoldenPostgreSqlTests
{
    internal static readonly string[][] HepsiburadaFullPackagePicks =
    [
        ["IMAGES", "DESCRIPTION"],
        ["IMAGES", "TITLE"],
        ["IMAGES", "DELIVERY"],
        ["TITLE"],
        ["DESCRIPTION", "ATTRIBUTES", "WARRANTY", "DESI", "VAT_RATE"]
    ];

    [PostgreSqlFact]
    public async Task HepsiburadaUpdateBuildsTheWholePackageForEveryPickButPicturesAlone()
    {
        var seeded = await SeedAsync(fixture, "same");
        var payloads = await HepsiburadaUpdatePayloadsAsync(fixture, seeded, [null, .. HepsiburadaFullPackagePicks], bulk: true);
        Assert.All(payloads, payload => Assert.Contains("\"Succeeded\":true", payload, StringComparison.Ordinal));
        ContractFixture.MatchesGolden("Catalog/hepsiburada-update-full-package.golden.json", Normalize(payloads, seeded));
    }

    // Görseller alone: the narrow request (identity and pictures, nothing else), pinned.
    [PostgreSqlFact]
    public async Task HepsiburadaUpdateOfPicturesAloneSendsTheIdentityAndThePicturesOnly()
    {
        var seeded = await SeedAsync(fixture, "same");
        var payloads = await HepsiburadaUpdatePayloadsAsync(fixture, seeded, [["IMAGES"]]);
        Assert.All(payloads, payload => Assert.Contains("\"Succeeded\":true", payload, StringComparison.Ordinal));
        Assert.All(payloads, payload => Assert.DoesNotContain("productName", payload, StringComparison.Ordinal));
        ContractFixture.MatchesGolden("Catalog/hepsiburada-update-pictures-only.golden.json", Normalize(payloads, seeded));
    }

    // Ürün Adı and Açıklama from the editor: the name (the brand in front) and description the whole package would carry, alone.
    [PostgreSqlFact]
    public async Task HepsiburadaUpdateOfTheNameAndDescriptionSendsTheSameTextsAsThePackage_AndNothingElse()
    {
        var seeded = await SeedAsync(fixture, "same");
        var connection = seeded.Connections.Single(x => x.PlatformCode == "HEPSIBURADA");
        await using var db = fixture.CreateContext();
        var composer = new HepsiburadaProductUpdateComposer(db, new ConfigurationBuilder().Build());
        async Task<List<JsonElement>> ItemsAsync(string[] pick, bool bulk)
        {
            var draft = await composer.BuildAsync(seeded.Tenant.Id, seeded.Cards[0].Id, connection.Id, CancellationToken.None, MarketplaceHub.Application.ProductUpdateFields.Sections(pick, bulk).Value);
            Assert.True(draft.Succeeded, draft.Error?.Message);
            var publication = draft.Value!.Publication;
            using var payload = JsonDocument.Parse(publication.Mode == "APPROVED" ? publication.ApprovedContentPayloadJson : publication.UnapprovedPayloadJson);
            return [.. payload.RootElement.GetProperty("items").EnumerateArray().Select(item => item.Clone())];
        }
        var whole = await ItemsAsync(["TITLE", "DESCRIPTION"], bulk: true);
        Assert.NotEmpty(whole);
        foreach (var (pick, names) in new (string[], string[])[]
        {
            (["TITLE"], ["hbSku", "merchantSku", "productName"]),
            (["DESCRIPTION"], ["hbSku", "merchantSku", "productDescription"]),
            (["TITLE", "DESCRIPTION"], ["hbSku", "merchantSku", "productName", "productDescription"])
        })
        {
            var narrow = await ItemsAsync(pick, bulk: false);
            Assert.Equal(whole.Count, narrow.Count);
            foreach (var (item, full) in narrow.Zip(whole))
            {
                Assert.Equal(names, item.EnumerateObject().Select(property => property.Name));
                Assert.All(item.EnumerateObject(), property => Assert.Equal(full.GetProperty(property.Name).GetString(), property.Value.GetString()));
            }
        }
    }

    // The narrow request needs no category mapping; any other pick still does, as before.
    [PostgreSqlFact]
    public async Task WithoutACategoryMappingANarrowPickStillGoesAndAnyOtherPickStops()
    {
        var seeded = await SeedAsync(fixture, "same");
        var connection = seeded.Connections.Single(x => x.PlatformCode == "HEPSIBURADA");
        await using (var db = fixture.CreateContext())
            await db.CategoryMappings.Where(x => x.TenantId == seeded.Tenant.Id && x.ConnectionId == connection.Id).ExecuteDeleteAsync();

        await using var check = fixture.CreateContext();
        var configuration = new ConfigurationBuilder().Build();
        var card = seeded.Cards[0];
        string[][] narrowPicks = [["IMAGES"], ["IMAGES", "DESCRIPTION"], ["TITLE"]];
        foreach (var pick in narrowPicks)
        {
            var narrow = await new HepsiburadaProductUpdateComposer(check, configuration).BuildAsync(seeded.Tenant.Id, card.Id, connection.Id, CancellationToken.None, MarketplaceHub.Application.ProductUpdateFields.Sections(pick).Value);
            Assert.True(narrow.Succeeded, narrow.Error?.Message);
        }
        string[][] picks = [["DESCRIPTION", "VAT_RATE"], ["IMAGES", "WARRANTY"]];
        foreach (var pick in picks)
        {
            var whole = await new HepsiburadaProductUpdateComposer(check, configuration).BuildAsync(seeded.Tenant.Id, card.Id, connection.Id, CancellationToken.None, MarketplaceHub.Application.ProductUpdateFields.Sections(pick).Value);
            Assert.Equal("CATEGORY_MAPPING_REQUIRED", whole.Error?.Code);
        }
    }

    internal static async Task<List<string>> HepsiburadaUpdatePayloadsAsync(PostgreSqlTenantIsolationFixture fixture, Seeded seeded, IReadOnlyList<string[]?> picks, IConfiguration? settings = null,
        bool bulk = false)
    {
        await using var db = fixture.CreateContext();
        var configuration = settings ?? new ConfigurationBuilder().Build();
        var connection = seeded.Connections.Single(x => x.PlatformCode == "HEPSIBURADA");
        var payloads = new List<string>();
        foreach (var pick in picks)
            foreach (var (card, index) in seeded.Cards.Select((card, index) => (card, index)))
            {
                var sections = MarketplaceHub.Application.ProductUpdateFields.Sections(pick, bulk);
                Assert.True(sections.Succeeded);
                var result = await new HepsiburadaProductUpdateComposer(db, configuration).BuildAsync(seeded.Tenant.Id, card.Id, connection.Id, CancellationToken.None, sections.Value);
                payloads.Add($"HEPSIBURADA card{index} update [{(pick is null ? "all" : string.Join(",", pick))}]: {JsonSerializer.Serialize(result)}");
            }
        return payloads;
    }
}
