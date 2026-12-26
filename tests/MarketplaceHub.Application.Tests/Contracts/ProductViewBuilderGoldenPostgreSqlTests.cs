using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// The product views (ProductView) BuildProductViewsAsync answers for a seeded page, in the editor's shape (with one card's
// variant attributes) and in the list's slim shape, pinned as a golden before the method is split into its stages (method
// split plan, 13 Dec 2026): a split that changes a query, an order, a count or a picture changes this file. The seed
// reaches every branch: an archived card and variant, an inactive connection, profiles live, updating and refused, held,
// refused, waiting, reviewed and queued listings, links healthy, gone (known and never known) and on/off sale, offers
// per connection, options, card and variant attributes, card, variant, stored and size chart pictures, a custom picture
// order. Ids and the seeding time become tokens; rewrite only on purpose (MARKETPLACEHUB_UPDATE_GOLDENS, GoldenUpdatePolicy).
[Collection("postgres-integration")]
public sealed partial class ProductViewBuilderGoldenPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly string[] ListingStates = ["LIVE", "REJECTED", "APPROVAL_PENDING", "MANUAL_REVIEW", "LIVE", "QUEUED"];
    private static readonly string[] ProfileStates = ["REJECTED", "UPDATE_SUBMITTED", "LIVE", "LIVE", "PARTIAL_LIVE", "UPDATE_SUBMITTED"];

    [PostgreSqlFact]
    public async Task ProductViews_OfAFixedPage_MatchTheirGolden()
    {
        var (tenantId, now, editorCardId) = await SeedAsync();
        await using var db = fixture.CreateContext();
        var builder = new ProductViewBuilder(db);
        var cards = await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId).OrderBy(x => x.Id).ToListAsync();
        var variants = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId).OrderBy(x => x.Id).ToListAsync();

        var editor = await builder.BuildProductViewsAsync(tenantId, cards, variants, CancellationToken.None, variantAttributeProductIds: [editorCardId]);
        var list = await builder.BuildProductViewsAsync(tenantId, cards, variants, CancellationToken.None, listShape: true);
        var single = await builder.BuildProductViewsAsync(tenantId, [cards[1]], [.. variants.Where(x => x.ProductId == cards[1].Id)], CancellationToken.None);
        Assert.Equal(cards.Count, editor.Count);
        Assert.Contains(editor.SelectMany(view => view.PlatformStatuses ?? []), status => status.MissingVariantCount > 0);
        Assert.Contains(editor.SelectMany(view => view.PlatformStatuses ?? []), status => status.ReviewVariantCount > 0);

        var normalized = Normalize([JsonSerializer.Serialize(editor), JsonSerializer.Serialize(list), JsonSerializer.Serialize(single)], now);
        ContractFixture.MatchesGolden("Catalog/product-views.golden.json", new { Editor = JsonNode.Parse(normalized[0]), List = JsonNode.Parse(normalized[1]), Single = JsonNode.Parse(normalized[2]) });
    }

    private async Task<(Guid TenantId, DateTimeOffset Now, Guid EditorCardId)> SeedAsync()
    {
        // A fixed time: PostgreSQL keeps microseconds, so a real clock reading would come back other than it went in.
        var now = JobGolden.Start;
        // Ids that sort alike in .NET and PostgreSQL in the order they are made (a run-unique prefix, then a counter).
        var prefix = Guid.NewGuid().ToString("N")[..8];
        var counter = 0;
        Guid NextId() => Guid.Parse($"{prefix}-0000-7000-8000-{++counter:D12}");
        var tenant = new Tenant { Id = NextId(), Code = $"pvgold-{Guid.NewGuid():N}"[..30], DisplayName = "product-views-golden", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var categoryId = NextId();
        var brandId = NextId();
        var fabricId = NextId();
        var cottonId = NextId();
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.Categories.Add(new Category { Id = categoryId, TenantId = tenant.Id, Name = "Bluz", NormalizedName = "BLUZ", Path = "Kadın > Bluz", IsLeaf = true, IsActive = true, CreatedAt = now, UpdatedAt = now, Version = 1 });
        db.Brands.Add(new Brand { Id = brandId, TenantId = tenant.Id, Name = "Ravencia", NormalizedName = "RAVENCIA", IsActive = true, CreatedAt = now, UpdatedAt = now, Version = 1 });
        db.AttributeDefinitions.Add(new AttributeDefinition { Id = fabricId, TenantId = tenant.Id, Code = "KUMAS", Name = "Kumaş", DataType = AttributeDataType.SingleSelect, CreatedAt = now, UpdatedAt = now, Version = 1 });
        db.AttributeValues.Add(new AttributeValue { Id = cottonId, TenantId = tenant.Id, AttributeId = fabricId, Value = "Pamuk", NormalizedValue = "PAMUK", Version = 1 });
        var connections = new[] { ("TRENDYOL", "ACTIVE"), ("HEPSIBURADA", "VERIFIED"), ("N11", "DISABLED") }
            .Select(x => new PlatformConnection { Id = NextId(), TenantId = tenant.Id, PublicId = NextId(), PlatformCode = x.Item1, Environment = "PRODUCTION", DisplayName = x.Item1, ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = x.Item2, ApiVersion = "V2", SettingsJson = "{}", Version = 1 })
            .ToArray();
        db.PlatformConnections.AddRange(connections);

        FileAsset Asset(string url, string classification = "PRODUCT_MEDIA_URL", string status = "ACTIVE")
        {
            var asset = new FileAsset { Id = NextId(), TenantId = tenant.Id, Classification = classification, RelativePath = url, MimeType = "image/jpeg", Sha256 = $"{Guid.NewGuid():N}{Guid.NewGuid():N}", Status = status, CreatedAt = now };
            db.FileAssets.Add(asset);
            return asset;
        }
        void Media(Product card, ProductVariant? variant, FileAsset asset, string role, int sortOrder, string status = "ACTIVE") =>
            db.ProductMedia.Add(new ProductMedia { Id = NextId(), TenantId = tenant.Id, ProductId = card.Id, VariantId = variant?.Id, FileAssetId = asset.Id, MediaRole = role, SortOrder = sortOrder, Status = status });

        // Three cards of one model: two colours on sale, the third archived.
        var specs = new (string Colour, ProductStatus Status, bool CustomOrder)[] { ("Siyah", ProductStatus.Active, false), ("Bordo", ProductStatus.Active, true), ("Gri", ProductStatus.Archived, false) };
        Guid editorCardId = default;
        var step = 0;
        for (var cardIndex = 0; cardIndex < specs.Length; cardIndex++)
        {
            var spec = specs[cardIndex];
            var card = new Product { Id = NextId(), TenantId = tenant.Id, Title = $"Kadın {spec.Colour} Bluz", Description = $"{spec.Colour} açıklama", CategoryId = cardIndex == 2 ? null : categoryId, BrandId = brandId, VatRate = 10m, VatInclusion = "INCLUDED", WarrantyMonths = 24, DeliveryDays = 2, DefaultListPrice = 900m, DefaultSalePrice = cardIndex == 1 ? 0m : 630m, Status = spec.Status, CreatedAt = now.AddMinutes(cardIndex), UpdatedAt = now, Version = 3 };
            if (cardIndex == 0) editorCardId = card.Id;
            db.Products.Add(card);
            db.ProductAttributeAssignments.Add(new ProductAttributeAssignment { Id = NextId(), TenantId = tenant.Id, ProductId = card.Id, AttributeId = fabricId, ValueId = cottonId, SortOrder = 1, Version = 1 });
            db.ProductAttributeAssignments.Add(new ProductAttributeAssignment { Id = NextId(), TenantId = tenant.Id, ProductId = card.Id, AttributeId = fabricId, TextValue = "Not", SortOrder = 0, Version = 1 });
            var colourOption = new ProductOption { Id = NextId(), TenantId = tenant.Id, ProductId = card.Id, Label = "Renk", NormalizedKey = "RENK", SortOrder = 0 };
            var sizeOption = new ProductOption { Id = NextId(), TenantId = tenant.Id, ProductId = card.Id, Label = "Beden", NormalizedKey = "BEDEN", SortOrder = 1 };
            db.ProductOptions.AddRange(colourOption, sizeOption);
            var colourValue = new ProductOptionValue { Id = NextId(), TenantId = tenant.Id, OptionId = colourOption.Id, Label = spec.Colour, NormalizedKey = spec.Colour.ToUpperInvariant(), SortOrder = 0 };
            db.ProductOptionValues.Add(colourValue);
            var profiles = connections.Select((connection, c) => new ChannelListingProfile { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, ProductId = card.Id, Enabled = !(cardIndex == 2 && c == 1), DesiredStatus = "LIVE", ActualStatus = ProfileStates[(cardIndex * 2 + c) % ProfileStates.Length], LastRejectionCode = c == 0 && cardIndex == 0 ? "CATEGORY_MISMATCH" : null, Version = 1 }).ToArray();
            db.ChannelListingProfiles.AddRange(profiles);
            if (spec.CustomOrder) Media(card, null, Asset($"https://cdn.example.test/{cardIndex}/ordered-0.jpg"), "ORDERED_PRIMARY", 0);
            else Media(card, null, Asset($"https://cdn.example.test/{cardIndex}/front.jpg"), "PRIMARY", 0);
            Media(card, null, Asset($"stored/{cardIndex}/gallery.jpg", "PRODUCT_MEDIA"), spec.CustomOrder ? "ORDERED_GALLERY" : "GALLERY", 2);
            Media(card, null, Asset($"https://cdn.example.test/{cardIndex}/inactive.jpg"), "GALLERY", 1, "DELETED");
            Media(card, null, Asset($"https://cdn.example.test/{cardIndex}/dead-asset.jpg", status: "DELETED"), "GALLERY", 4);
            var chart = cardIndex < 2 ? Asset($"https://cdn.example.test/{cardIndex}/beden-tablosu.jpg") : null;
            if (chart is not null)
            {
                Media(card, null, chart, "GALLERY", 3);
                db.ProductSizeCharts.Add(new ProductSizeChart { Id = NextId(), TenantId = tenant.Id, ProductId = card.Id, FileAssetId = chart.Id, MeasurementsJson = """{"columns":["Boy"],"rows":[{"size":"M","values":["70"]}]}""", UpdatedAt = now });
            }
            string[] sizes = cardIndex == 2 ? ["M"] : ["S", "M", "L"];
            for (var index = 0; index < sizes.Length; index++)
            {
                step++;
                var sku = $"PV100-{cardIndex}{sizes[index]}";
                var archived = cardIndex == 0 && index == 2;
                var variant = new ProductVariant { Id = NextId(), TenantId = tenant.Id, ProductId = card.Id, Sku = sku, SkuNormalized = sku, Barcode = $"8690000{cardIndex}{index}99", BarcodeNormalized = $"8690000{cardIndex}{index}99", ModelCode = "PV100", OptionSignature = $"Renk: {spec.Colour} | Beden: {sizes[index]}", Desi = 1.5m, Weight = 0.4m, Width = 20m, Height = 3m, Length = 30m, CostPrice = 100m, DefaultListPrice = index == 1 ? 950m : null, DefaultSalePrice = index == 1 ? 640m : null, Status = archived ? ProductStatus.Archived : ProductStatus.Active, SortOrder = sizes.Length - index, CreatedAt = now, UpdatedAt = now, Version = 2 };
                db.ProductVariants.Add(variant);
                var sizeValue = new ProductOptionValue { Id = NextId(), TenantId = tenant.Id, OptionId = sizeOption.Id, Label = sizes[index], NormalizedKey = sizes[index], SortOrder = index };
                db.ProductOptionValues.Add(sizeValue);
                db.VariantOptionValues.Add(new VariantOptionValue { Id = NextId(), TenantId = tenant.Id, VariantId = variant.Id, OptionId = colourOption.Id, OptionValueId = colourValue.Id });
                db.VariantOptionValues.Add(new VariantOptionValue { Id = NextId(), TenantId = tenant.Id, VariantId = variant.Id, OptionId = sizeOption.Id, OptionValueId = sizeValue.Id });
                if (cardIndex == 0)
                    db.ProductAttributeAssignments.Add(new ProductAttributeAssignment { Id = NextId(), TenantId = tenant.Id, ProductId = card.Id, VariantId = variant.Id, AttributeId = fabricId, TextValue = $"Varyant {index}", SortOrder = index, Version = 1 });
                if (index != 1)
                    db.InventoryItems.Add(new InventoryItem { Id = NextId(), TenantId = tenant.Id, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 3m + index, Reserved = 1m, Available = 2m + index, ProjectionVersion = 1, Version = 4 });
                for (var c = 0; c < connections.Length; c++)
                {
                    if ((step + c) % 4 != 3)
                        db.ChannelOffers.Add(new ChannelOffer { Id = NextId(), TenantId = tenant.Id, ConnectionId = connections[c].Id, VariantId = variant.Id, ListPrice = 900m + c, SalePrice = (step + c) % 5 == 0 ? 0m : 600m + step, Currency = c == 1 ? "TRY" : "USD", VatRate = 10m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", SafetyStock = c, Status = (step + c) % 3 == 0 ? "PASSIVE" : "ACTIVE", PriceVersion = 2, FollowsPanelPrice = c == 0 ? true : null, Version = 5 });
                    var health = (step + c) % 5 == 0 ? MarketplaceVariantLinkHealth.NotFound : (step + c) % 7 == 0 ? MarketplaceVariantLinkHealth.Rejected : null;
                    if ((step + c) % 6 != 5)
                        db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = NextId(), TenantId = tenant.Id, ConnectionId = connections[c].Id, VariantId = variant.Id, ExternalId = $"x-{cardIndex}-{index}-{c}", ExternalBarcode = sku, ExternalSku = sku, HealthStatus = health, LastSeenAt = health is not null && step % 2 == 0 ? now : null, SaleState = (step + c) % 2 == 0 ? ListingSaleState.OnSale : ListingSaleState.OffSale, SaleStateReason = (step + c) % 2 == 0 ? null : (step + c) % 3 == 0 ? ListingSaleState.StockZero : ListingSaleState.BySeller });
                    db.ChannelListingVariants.Add(new ChannelListingVariant { Id = NextId(), TenantId = tenant.Id, ProfileId = profiles[c].Id, VariantId = variant.Id, ExternalSku = sku, ExternalBarcode = sku, DesiredStatus = "LIVE", ActualStatus = ListingStates[(step + index + c) % ListingStates.Length], RejectionCode = (step + c) % 2 == 0 ? "IMAGE_QUALITY" : null });
                }
                Media(card, variant, Asset($"https://cdn.example.test/{cardIndex}/{index}/a.jpg"), "GALLERY", 0);
                Media(card, variant, Asset($"https://cdn.example.test/{cardIndex}/{index}/b.jpg"), "GALLERY", 1);
                if (chart is not null) Media(card, variant, chart, "GALLERY", 2);
            }
        }
        await db.SaveChangesAsync();
        return (tenant.Id, now, editorCardId);
    }

    // Ids become tokens in order of first appearance; the seeding time becomes a fixed word.
    private static List<string> Normalize(IReadOnlyList<string> payloads, DateTimeOffset now)
    {
        var tokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string Token(string id)
        {
            var key = id.Replace("-", "", StringComparison.Ordinal);
            if (!tokens.TryGetValue(key, out var token)) tokens[key] = token = $"<id{tokens.Count}>";
            return token;
        }
        var stamps = new[] { now, now.ToUniversalTime() }.Select(at => JsonSerializer.Serialize(at).Trim('"')).Distinct().ToList();
        return [.. payloads.Select(payload =>
        {
            foreach (var stamp in stamps) payload = payload.Replace(stamp, "<now>", StringComparison.Ordinal);
            return GuidPattern().Replace(payload, match => Token(match.Value));
        })];
    }

    [GeneratedRegex("[0-9a-fA-F]{8}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{12}")]
    private static partial Regex GuidPattern();
}
