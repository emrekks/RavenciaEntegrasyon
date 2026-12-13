using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Files;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// Pictures stored in the panel (PRODUCT_MEDIA) go to the marketplaces as the panel's public address. Live 13 Dec 2026
// (SLR007VCD): Hepsiburada refused the extensionless .../content address of an uploaded size chart on every variant
// ("MEDIA: 3. görsel için verilen linkte geçerli bir görsel yer almalıdır.") while Trendyol had taken the same address
// 19 times; then (same day) a 2400x3600 ICC JPEG under .../content.jpg. Hepsiburada now gets the plain JPEG copy
// (.../content-1800.jpg, ProductMediaRenditions.RenderMarketplaceJpeg) of a stored JPEG or PNG, which its composers make
// when missing and stop on when it cannot be made; every other marketplace keeps today's address (a changed address would
// read as a new picture there), pinned here.
public sealed partial class ModelComposerGoldenPostgreSqlTests
{
    private const string PanelBaseUrl = "https://panel.example.test";

    private static IConfiguration PanelPictureSettings(string storageRoot) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Marketplace:PublicBaseUrl"] = PanelBaseUrl,
        ["Storage:Root"] = storageRoot
    }).Build();

    private static string NewStorageRoot() => Path.Combine(Path.GetTempPath(), "marketplacehub-panel-pictures", Guid.NewGuid().ToString("N"));

    [PostgreSqlFact]
    public async Task PanelStoredPicturesKeepTheirAddressEverywhereButHepsiburadaWhichGetsThePlainJpegCopy()
    {
        var root = NewStorageRoot();
        try
        {
            var seeded = await SeedAsync(fixture, "same");
            await AddStoredPicturesAsync(fixture, seeded, root);
            var configuration = PanelPictureSettings(root);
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
            // The composer made the copies the payloads name (the seeded pictures had none), where the public address serves them.
            var renditions = new ProductMediaRenditions(root);
            Assert.True(renditions.HasMarketplace(seeded.Tenant.Id, jpeg));
            Assert.True(renditions.HasMarketplace(seeded.Tenant.Id, png));

            ContractFixture.MatchesGolden("Catalog/model-composers-panel-pictures.golden.json", Normalize(payloads, seeded));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    // A stored picture whose copy cannot be made (its file is not a picture, or is gone) stops every Hepsiburada build with a
    // message naming the variant and the picture's place, instead of sending an address that answers 404. Other marketplaces
    // still get the original's address.
    [PostgreSqlFact]
    public async Task HepsiburadaStopsOnAStoredPictureWhoseJpegCopyCannotBeMade()
    {
        var root = NewStorageRoot();
        try
        {
            var seeded = await SeedAsync(fixture, "same");
            await AddStoredPicturesAsync(fixture, seeded, root, brokenJpeg: true);
            var configuration = PanelPictureSettings(root);
            var connection = seeded.Connections.Single(x => x.PlatformCode == "HEPSIBURADA");
            var card = seeded.Cards[0];
            await using var db = fixture.CreateContext();
            var skus = await db.ProductVariants.Where(x => x.ProductId == card.Id).Select(x => x.Sku).ToListAsync();

            var publication = await new HepsiburadaProductPublicationComposer(db, configuration).BuildAsync(seeded.Tenant.Id, card.Id, connection.Id, CancellationToken.None);
            var update = await new HepsiburadaProductUpdateComposer(db, configuration).BuildAsync(seeded.Tenant.Id, card.Id, connection.Id, CancellationToken.None);
            var pictures = await new HepsiburadaProductUpdateComposer(db, configuration).BuildAsync(seeded.Tenant.Id, card.Id, connection.Id, CancellationToken.None,
                MarketplaceHub.Application.ProductUpdateFields.Sections(["IMAGES"]).Value);
            foreach (var error in new[] { publication.Error, update.Error, pictures.Error })
            {
                Assert.Equal("PRODUCT_MEDIA_COPY_FAILED", error?.Code);
                // The linked picture is the first, the stored one the second.
                Assert.Contains(error!.Message, skus.Select(sku => HepsiburadaProductPublicationComposer.CopyFailedMessage(sku, 2)));
                Assert.Contains(" için 2. görselin Hepsiburada kopyası", error.Message, StringComparison.Ordinal);
            }
            var assetId = await StoredAssetIdAsync(card);
            Assert.False(new ProductMediaRenditions(root).HasMarketplace(seeded.Tenant.Id, assetId));

            // The PNG card, whose picture renders, still goes; Trendyol takes the broken card's original address as before.
            var png = await new HepsiburadaProductPublicationComposer(db, configuration).BuildAsync(seeded.Tenant.Id, seeded.Cards[1].Id, connection.Id, CancellationToken.None);
            Assert.True(png.Succeeded, png.Error?.Message);
            var trendyol = seeded.Connections.Single(x => x.PlatformCode == "TRENDYOL");
            var other = await new ProductPublicationComposer(db, configuration).BuildAsync(seeded.Tenant.Id, card.Id, trendyol.Id, CancellationToken.None);
            Assert.True(other.Succeeded, other.Error?.Message);

            // A stored picture whose file is gone stops it the same way.
            await db.FileAssets.Where(x => x.Id == assetId).ExecuteUpdateAsync(x => x.SetProperty(asset => asset.RelativePath, $"{seeded.Tenant.Id:N}/product-media/gone.jpg"));
            var gone = await new HepsiburadaProductPublicationComposer(db, configuration).BuildAsync(seeded.Tenant.Id, card.Id, connection.Id, CancellationToken.None);
            Assert.Equal("PRODUCT_MEDIA_COPY_FAILED", gone.Error?.Code);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    private async Task<Guid> StoredAssetIdAsync(Product card)
    {
        await using var db = fixture.CreateContext();
        return await (from media in db.ProductMedia
                      join asset in db.FileAssets on media.FileAssetId equals asset.Id
                      where media.ProductId == card.Id && asset.Classification == "PRODUCT_MEDIA"
                      select asset.Id).SingleAsync();
    }

    // Card 0 gets a stored JPEG and card 1 a stored PNG after its linked picture; card 2 keeps its linked picture only. The
    // files are written under root (brokenJpeg: card 0's file is not a picture).
    private static async Task AddStoredPicturesAsync(PostgreSqlTenantIsolationFixture fixture, Seeded seeded, string root, bool brokenJpeg = false)
    {
        var storage = new PrivateFileStorage(root);
        await using var db = fixture.CreateContext();
        foreach (var (card, mime, extension) in new[] { (seeded.Cards[0], "image/jpeg", "jpg"), (seeded.Cards[1], "image/png", "png") })
        {
            var bytes = extension == "png" ? ProductMediaRenditionTests.Png(300, 450) : brokenJpeg ? [0xFF, 0xD8, 0xFF, 1, 2, 3] : ProductMediaRenditionTests.IccJpeg(300, 450);
            using var content = new MemoryStream(bytes);
            var id = Guid.CreateVersion7();
            var stored = await storage.SaveAsync(seeded.Tenant.Id, $"{id:N}.{extension}", mime, content, bytes.Length, CancellationToken.None);
            var asset = new FileAsset { Id = id, TenantId = seeded.Tenant.Id, Classification = "PRODUCT_MEDIA", RelativePath = stored, OriginalNameSafe = $"beden.{extension}", MimeType = mime, SizeBytes = bytes.Length, Sha256 = new string(extension == "jpg" ? 'b' : 'c', 64), Status = "ACTIVE", CreatedAt = seeded.Now };
            db.FileAssets.Add(asset);
            db.ProductMedia.Add(new ProductMedia { Id = Guid.CreateVersion7(), TenantId = seeded.Tenant.Id, ProductId = card.Id, FileAssetId = asset.Id, MediaRole = "GALLERY", SortOrder = 1, Status = "ACTIVE" });
        }
        await db.SaveChangesAsync();
    }
}
