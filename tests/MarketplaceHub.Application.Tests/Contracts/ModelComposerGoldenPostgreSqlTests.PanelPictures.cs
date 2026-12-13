using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// Pictures stored in the panel (PRODUCT_MEDIA) go to the marketplaces as the panel's public address. Live 13 Dec 2026
// (SLR007VCD): Hepsiburada refused the extensionless .../content address of an uploaded size chart on every variant
// ("MEDIA: 3. görsel için verilen linkte geçerli bir görsel yer almalıdır.") while Trendyol had taken the same address
// 19 times; then (same day) a 2400x3600 ICC JPEG under .../content.jpg. Hepsiburada now gets the plain JPEG copy
// (.../content-1800.jpg, ProductMediaRenditions.RenderMarketplaceJpeg) of a stored JPEG or PNG;
// every other marketplace keeps today's address (a changed address would read as a new picture there), pinned here.
public sealed partial class ModelComposerGoldenPostgreSqlTests
{
    private const string PanelBaseUrl = "https://panel.example.test";

    [PostgreSqlFact]
    public async Task PanelStoredPicturesKeepTheirAddressEverywhereButHepsiburadaWhichGetsThePlainJpegCopy()
    {
        var seeded = await SeedAsync(fixture, "same");
        await AddStoredPicturesAsync(fixture, seeded);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Marketplace:PublicBaseUrl"] = PanelBaseUrl }).Build();
        var payloads = await PayloadsAsync(fixture, seeded, configuration);
        payloads.AddRange(await HepsiburadaUpdatePayloadsAsync(fixture, seeded, [["IMAGES"]], configuration));

        var jpeg = await StoredAssetIdAsync(seeded.Cards[0]);
        var png = await StoredAssetIdAsync(seeded.Cards[1]);
        string Address(Guid assetId, string suffix) => $"{PanelBaseUrl}/api/v1/public/product-media/{assetId:D}/content{suffix}";
        var hepsiburada = payloads.Where(payload => payload.StartsWith("HEPSIBURADA ", StringComparison.Ordinal)).ToList();
        var others = payloads.Except(hepsiburada).ToList();
        // Hepsiburada: publication, whole update and pictures-alone update all carry the plain JPEG copy, never the bare
        // or the typed address.
        foreach (var kind in new[] { " publication: ", " update: ", " update [IMAGES]: " })
        {
            Assert.Contains(hepsiburada, payload => payload.StartsWith("HEPSIBURADA card0", StringComparison.Ordinal) && payload.Contains(kind, StringComparison.Ordinal) && payload.Contains(Address(jpeg, "-1800.jpg"), StringComparison.Ordinal));
            Assert.Contains(hepsiburada, payload => payload.StartsWith("HEPSIBURADA card1", StringComparison.Ordinal) && payload.Contains(kind, StringComparison.Ordinal) && payload.Contains(Address(png, "-1800.jpg"), StringComparison.Ordinal));
        }
        Assert.All(hepsiburada, payload => Assert.DoesNotContain("/content.", payload, StringComparison.Ordinal));
        Assert.All(hepsiburada, payload => Assert.DoesNotContain("/content\\", payload, StringComparison.Ordinal));
        Assert.All(hepsiburada, payload => Assert.DoesNotContain("/content\"", payload, StringComparison.Ordinal));
        // Every other marketplace: today's bare address, never a typed one nor the JPEG copy.
        foreach (var platform in new[] { "TRENDYOL", "N11", "PAZARAMA", "PTTAVM", "SHOPIFY" })
            Assert.Contains(others, payload => payload.StartsWith(platform + " ", StringComparison.Ordinal) && payload.Contains(Address(jpeg, ""), StringComparison.Ordinal));
        Assert.All(others, payload => Assert.DoesNotContain("/content.", payload, StringComparison.Ordinal));
        Assert.All(others, payload => Assert.DoesNotContain("/content-", payload, StringComparison.Ordinal));

        ContractFixture.MatchesGolden("Catalog/model-composers-panel-pictures.golden.json", Normalize(payloads, seeded));
    }

    private async Task<Guid> StoredAssetIdAsync(Product card)
    {
        await using var db = fixture.CreateContext();
        return await (from media in db.ProductMedia
                      join asset in db.FileAssets on media.FileAssetId equals asset.Id
                      where media.ProductId == card.Id && asset.Classification == "PRODUCT_MEDIA"
                      select asset.Id).SingleAsync();
    }

    // Card 0 gets a stored JPEG and card 1 a stored PNG after its linked picture; card 2 keeps its linked picture only.
    private static async Task AddStoredPicturesAsync(PostgreSqlTenantIsolationFixture fixture, Seeded seeded)
    {
        await using var db = fixture.CreateContext();
        foreach (var (card, mime, extension) in new[] { (seeded.Cards[0], "image/jpeg", "jpg"), (seeded.Cards[1], "image/png", "png") })
        {
            var asset = new FileAsset { Id = Guid.CreateVersion7(), TenantId = seeded.Tenant.Id, Classification = "PRODUCT_MEDIA", RelativePath = $"product-media/{Guid.NewGuid():N}.{extension}", OriginalNameSafe = $"beden.{extension}", MimeType = mime, SizeBytes = 1024, Sha256 = new string(extension == "jpg" ? 'b' : 'c', 64), Status = "ACTIVE", CreatedAt = seeded.Now };
            db.FileAssets.Add(asset);
            db.ProductMedia.Add(new ProductMedia { Id = Guid.CreateVersion7(), TenantId = seeded.Tenant.Id, ProductId = card.Id, FileAssetId = asset.Id, MediaRole = "GALLERY", SortOrder = 1, Status = "ACTIVE" });
        }
        await db.SaveChangesAsync();
    }
}
