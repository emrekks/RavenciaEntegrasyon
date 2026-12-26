using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

public sealed partial class ProductEditorCharacterizationPostgreSqlTests
{
    // An invented tenant: a model of three colour cards (A made by the editor, B and C as an import leaves them, with their
    // own descriptions, warranties and fabric), pictures on every card (B with a variant picture, C in a custom order, A with
    // a size chart), a single card S, a marketplace connection and another tenant's card.
    private sealed class EditorWorld
    {
        private readonly FrozenClock clock = new(Now);
        private readonly Dictionary<string, Guid> aliases = new(StringComparer.Ordinal);
        private int stepNo;
        public Guid TenantId, Brand, Category, GroupCategory, StrictCategory, Fabric, Cotton, Linen, ColourAttribute, WebColorValue, Connection, OtherTenantCard;
        private readonly Dictionary<string, Guid> colourValues = new(StringComparer.Ordinal);
        public Dictionary<Guid, string> Known { get; } = [];
        public List<object> Runs { get; } = [];

        public AppDbContext Context() =>
            TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")).Options, clock);

        public CatalogService Service(AppDbContext db) => CatalogServiceGraph.Create(db, null!, new ConfigurationBuilder().Build(), clock, new MemoryCache(new MemoryCacheOptions()));

        public Guid IdOf(string alias) => aliases[alias];

        public static async Task<EditorWorld> CreateAsync()
        {
            var w = new EditorWorld();
            Tenant tenant(string code) => new() { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}"[..30], DisplayName = "product-editor", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = Now, UpdatedAt = Now, Version = 1 };
            var (mine, other) = (tenant("editor"), tenant("editor-other"));
            w.TenantId = mine.Id;
            Brand brand(string name) => new() { Id = Guid.CreateVersion7(), TenantId = mine.Id, Name = name, NormalizedName = name.ToUpperInvariant(), IsActive = true, CreatedAt = Now, UpdatedAt = Now };
            Category category(string name, bool leaf = true) => new() { Id = Guid.CreateVersion7(), TenantId = mine.Id, Name = name, NormalizedName = name.ToUpperInvariant(), Path = name, IsLeaf = leaf, CreatedAt = Now, UpdatedAt = Now };
            AttributeDefinition attribute(string code, string name) => new() { Id = Guid.CreateVersion7(), TenantId = mine.Id, Code = code, Name = name, DataType = AttributeDataType.SingleSelect, CreatedAt = Now, UpdatedAt = Now };
            AttributeValue value(AttributeDefinition owner, string name, int order) => new() { Id = Guid.CreateVersion7(), TenantId = mine.Id, AttributeId = owner.Id, Value = name, NormalizedValue = name.ToUpperInvariant(), SortOrder = order };
            var b1 = brand("Ravencia");
            var (c1, c2, c3) = (category("Bluz"), category("Giyim", false), category("Elbise"));
            var (fabric, colour, webColor) = (attribute("kumas", "Kumaş"), attribute("renk", "Renk"), attribute("webcolor", "Web Color"));
            var (cotton, linen, black) = (value(fabric, "Pamuk", 0), value(fabric, "Keten", 1), value(webColor, "Siyah", 0));
            var colours = new[] { "Siyah", "Beyaz", "Kırmızı" }.Select((name, index) => value(colour, name, index)).ToList();
            var requirement = new CategoryAttributeRequirement { Id = Guid.CreateVersion7(), TenantId = mine.Id, CategoryId = c3.Id, AttributeId = fabric.Id, IsRequired = true, IsPanelScoped = true, Role = "ATTRIBUTE" };
            var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = mine.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = "TRENDYOL", ExternalStoreId = "store-editor", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}" };
            var foreign = new Product { Id = Guid.CreateVersion7(), TenantId = other.Id, Title = "Başka Hesap", Description = "", Status = ProductStatus.Active, CreatedAt = Now, UpdatedAt = Now, Version = 1 };
            await using var db = w.Context();
            db.Tenants.AddRange(mine, other);
            db.Brands.Add(b1);
            db.Categories.AddRange(c1, c2, c3);
            db.AttributeDefinitions.AddRange(fabric, colour, webColor);
            db.AttributeValues.AddRange([cotton, linen, black, .. colours]);
            db.CategoryAttributeRequirements.Add(requirement);
            db.PlatformConnections.Add(connection);
            db.Products.Add(foreign);
            await db.SaveChangesAsync();
            (w.Brand, w.Category, w.GroupCategory, w.StrictCategory, w.Fabric, w.Cotton, w.Linen, w.ColourAttribute, w.WebColorValue, w.Connection, w.OtherTenantCard) =
                (b1.Id, c1.Id, c2.Id, c3.Id, fabric.Id, cotton.Id, linen.Id, colour.Id, black.Id, connection.Id, foreign.Id);
            foreach (var item in colours) w.colourValues[item.Value] = item.Id;
            w.Known[mine.Id] = "tenant"; w.Known[other.Id] = "other-tenant"; w.Known[foreign.Id] = "card:other-tenant";
            foreach (var (id, name) in new[] { (b1.Id, "brand:Ravencia"), (c1.Id, "category:Bluz"), (c2.Id, "category:Giyim"), (c3.Id, "category:Elbise"), (fabric.Id, "attribute:Kumas"), (colour.Id, "attribute:Renk"),
                (webColor.Id, "attribute:WebColor"), (cotton.Id, "value:Pamuk"), (linen.Id, "value:Keten"), (black.Id, "value:WebSiyah"), (requirement.Id, "requirement:Kumas"), (connection.Id, "connection") })
                w.Known[id] = name;
            foreach (var item in colours) w.Known[item.Id] = $"value:Renk-{item.Value}";
            return w;
        }

        public async Task Seed()
        {
            // A: made by the editor, with its fabric and colour attributes.
            await using (var db = Context())
            {
                var rows = new[] { "M", "L" }.Select((size, index) => new CreateVariantCommand($"BLZ-SY-{size}", $"BC-BLZ-SY-{size}", "BLZ", new Dictionary<string, string> { ["Renk"] = "Siyah", ["Beden"] = size },
                    Desi: 1m, SortOrder: index, CostPrice: 50m, DefaultListPrice: 120m, DefaultSalePrice: 100m, OnHand: 5m)).ToList();
                var created = await Service(db).CreateProductAsync(TenantId, new("Bluz Siyah", "Açıklama", Brand, Category, rows, [new(Fabric, Cotton, null, null, null, 0), new(ColourAttribute, colourValues["Siyah"], null, null, null, 1)],
                    Status: "ACTIVE", DefaultListPrice: 120m, DefaultSalePrice: 100m, WarrantyMonths: 12, VatRate: 10m, VatInclusion: "INCLUDED", DeliveryDays: 2), CancellationToken.None, null, "seed-A");
                Assert.True(created.Succeeded, created.Error?.Message);
                aliases["A"] = created.Value!.Id;
            }
            // B and C: colour cards as an import leaves them, the majority's description and fabric on B and C.
            await AddColour("B", "Bluz Beyaz", "Beyaz", "BLZ-BY", "Uzun açıklama", 24, Linen, 1);
            await AddColour("C", "Bluz Kırmızı", "Kırmızı", "BLZ-KR", "Uzun açıklama", 24, Linen, 2);
            await using (var db = Context())
            {
                var single = new[] { new CreateVariantCommand("SNG-1", "BC-SNG-1", "SNG", null, Desi: 2m, CostPrice: 20m, DefaultListPrice: 120m, DefaultSalePrice: 100m, OnHand: 1m) };
                var created = await Service(db).CreateProductAsync(TenantId, new("Tek Ürün", "Tek", Brand, Category, single, Status: "ACTIVE", DefaultListPrice: 120m, DefaultSalePrice: 100m,
                    WarrantyMonths: 0, VatRate: 20m, VatInclusion: "EXCLUDED", DeliveryDays: 1), CancellationToken.None, null, "seed-S");
                Assert.True(created.Succeeded, created.Error?.Message);
                aliases["S"] = created.Value!.Id;
            }
            await using (var db = Context())
            {
                var variants = await db.ProductVariants.Where(x => x.TenantId == TenantId).ToListAsync();
                Guid Variant(string sku) => variants.Single(x => x.Sku == sku).Id;
                var order = 0;
                ProductMedia Media(string alias, string file, Guid? variant = null, string role = "GALLERY", int? sort = null)
                {
                    var asset = new FileAsset { Id = Guid.CreateVersion7(), TenantId = TenantId, Classification = "PRODUCT_MEDIA_URL", RelativePath = Cdn + file, MimeType = "image/remote", Sha256 = $"sha-{file}", Status = "ACTIVE", CreatedAt = Now };
                    var media = new ProductMedia { Id = Guid.CreateVersion7(), TenantId = TenantId, ProductId = IdOf(alias), VariantId = variant, FileAssetId = asset.Id, MediaRole = role, SortOrder = sort ?? order++, Status = "ACTIVE" };
                    db.FileAssets.Add(asset);
                    db.ProductMedia.Add(media);
                    Known[asset.Id] = $"asset:{file}"; Known[media.Id] = $"media:{file}";
                    return media;
                }
                Media("A", "siyah-1.jpg", role: "PRIMARY");
                Media("A", "siyah-2.jpg");
                var chart = Media("A", "siyah-beden-tablosu.jpg");
                db.ProductSizeCharts.Add(new ProductSizeChart { Id = Guid.CreateVersion7(), TenantId = TenantId, ProductId = IdOf("A"), FileAssetId = chart.FileAssetId, UpdatedAt = Now });
                Media("B", "beyaz-1.jpg", role: "PRIMARY");
                Media("B", "beyaz-m.jpg", Variant("BLZ-BY-M"), sort: 0);
                Media("C", "kirmizi-2.jpg", role: "ORDERED_PRIMARY", sort: 0);
                Media("C", "kirmizi-1.jpg", role: "ORDERED_GALLERY", sort: 92);
                Media("S", "tek-1.jpg", role: "PRIMARY");
                await db.SaveChangesAsync();
            }
            await NameAllAsync();
        }

        private async Task AddColour(string alias, string title, string colour, string skuPrefix, string description, int warranty, Guid fabricValue, int minutes)
        {
            await using var db = Context();
            var card = new Product
            {
                Id = Guid.CreateVersion7(),
                TenantId = TenantId,
                Title = title,
                Description = description,
                BrandId = Brand,
                CategoryId = Category,
                Status = ProductStatus.Active,
                DefaultListPrice = 130m,
                DefaultSalePrice = 110m,
                WarrantyMonths = warranty,
                DeliveryDays = 2,
                VatRate = 10m,
                VatInclusion = "INCLUDED",
                CreatedAt = Now.AddMinutes(minutes),
                UpdatedAt = Now,
                Version = 1
            };
            var rows = new[] { "M", "L" }.Select((size, index) => new ProductVariant
            {
                Id = Guid.CreateVersion7(),
                TenantId = TenantId,
                ProductId = card.Id,
                SortOrder = index,
                Sku = $"{skuPrefix}-{size}",
                SkuNormalized = CatalogKeyNormalizer.Key($"{skuPrefix}-{size}"),
                Barcode = $"BC-{skuPrefix}-{size}",
                BarcodeNormalized = CatalogKeyNormalizer.Key($"BC-{skuPrefix}-{size}"),
                ModelCode = "BLZ",
                OptionSignature = $"Renk: {colour} | Beden: {size}",
                Desi = 1m,
                CostPrice = 50m,
                DefaultListPrice = 130m,
                DefaultSalePrice = 110m + index,
                Status = ProductStatus.Active,
                CreatedAt = Now,
                UpdatedAt = Now,
                Version = 1
            }).ToList();
            db.Products.Add(card);
            db.ProductVariants.AddRange(rows);
            db.InventoryItems.AddRange(rows.Select(row => new InventoryItem { Id = Guid.CreateVersion7(), TenantId = TenantId, VariantId = row.Id, LocationCode = "MAIN", OnHand = 4m, Available = 4m }));
            db.ProductAttributeAssignments.Add(new ProductAttributeAssignment { Id = Guid.CreateVersion7(), TenantId = TenantId, ProductId = card.Id, AttributeId = Fabric, ValueId = fabricValue, SortOrder = 0 });
            db.ProductAttributeAssignments.Add(new ProductAttributeAssignment { Id = Guid.CreateVersion7(), TenantId = TenantId, ProductId = card.Id, AttributeId = ColourAttribute, ValueId = colourValues[colour], SortOrder = 1 });
            await db.SaveChangesAsync();
            aliases[alias] = card.Id;
        }

        private int Next() => ++stepNo;

        public async Task<ServiceResult<ProductView>> Open(string step, string alias, Guid? idOverride = null)
        {
            await NameAllAsync();
            await using var db = Context();
            var read = await Service(db).GetProductAsync(TenantId, idOverride ?? IdOf(alias), CancellationToken.None);
            Runs.Add(new { Step = $"{Next()}. open {step}", read.Succeeded, read.Error, View = read.Value });
            return read;
        }

        public async Task Save(string step, string alias, Func<ProductView, UpdateProductCommand> build)
        {
            ProductView view;
            await using (var read = Context()) view = (await Service(read).GetProductAsync(TenantId, IdOf(alias), CancellationToken.None)).Value!;
            await using var db = Context();
            var saved = await Service(db).UpdateProductAsync(TenantId, IdOf(alias), view.Version, build(view), CancellationToken.None, null, $"corr-{stepNo + 1}");
            await NameAllAsync();
            Runs.Add(new { Step = $"{Next()}. save {step}", saved.Succeeded, saved.Error, saved.Value?.Version });
        }

        public async Task CreateStep(string step, CreateProductCommand command)
        {
            await using var db = Context();
            var created = await Service(db).CreateProductAsync(TenantId, command, CancellationToken.None, null, $"corr-{stepNo + 1}");
            await NameAllAsync();
            Runs.Add(new { Step = $"{Next()}. create {step}", created.Succeeded, created.Error, View = created.Value });
        }

        public async Task PriceStep(string step, string alias, int row, UpdateVariantDefaultPricesCommand command, Guid? variantOverride = null, bool staleVersion = false)
        {
            ProductVariant variant;
            await using (var read = Context())
                variant = await read.ProductVariants.AsNoTracking().Where(x => x.TenantId == TenantId && x.ProductId == IdOf(alias)).OrderBy(x => x.SortOrder).ThenBy(x => x.Sku).Skip(row).FirstAsync();
            await using var db = Context();
            var result = await Service(db).UpdateVariantDefaultPricesAsync(TenantId, Guid.Empty, variantOverride ?? variant.Id, staleVersion ? variant.Version - 1 : variant.Version, command, $"corr-{stepNo + 1}", CancellationToken.None);
            Runs.Add(new { Step = $"{Next()}. price {step}", result.Succeeded, result.Error, result.Value });
        }

        // expectedVersion -1: the profile's version as stored now.
        public async Task ProfileStep(string step, string alias, long? expectedVersion, UpsertListingProfileCommand? command, Guid? productOverride = null)
        {
            await using var db = Context();
            var service = Service(db);
            var productId = productOverride ?? IdOf(alias);
            if (expectedVersion == -1) expectedVersion = (await service.GetListingProfileAsync(TenantId, productId, Connection, CancellationToken.None)).Value!.Version;
            var result = command is null
                ? await service.GetListingProfileAsync(TenantId, productId, Connection, CancellationToken.None)
                : await service.UpsertListingProfileAsync(TenantId, productId, Connection, expectedVersion, command, CancellationToken.None);
            await NameAllAsync();
            Runs.Add(new { Step = $"{Next()}. profile {step}", result.Succeeded, result.Error, result.Value });
        }

        public async Task Raw(FormattableString sql)
        {
            await using var db = Context();
            await db.Database.ExecuteSqlAsync(sql);
        }

        // Names every id a later read finds: cards by title, variants by stock code, the rest by what they belong to.
        public async Task NameAllAsync()
        {
            await using var db = Context();
            string NameOf(Guid id) => Known.GetValueOrDefault(id, "?");
            foreach (var card in await EffectiveCatalog.Products(db).AsNoTracking().Where(x => x.TenantId == TenantId).ToListAsync())
                Known.TryAdd(card.Id, $"card:{card.Title}");
            foreach (var variant in await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == TenantId).ToListAsync())
                Known.TryAdd(variant.Id, $"variant:{variant.Sku}");
            foreach (var item in await db.InventoryItems.AsNoTracking().Where(x => x.TenantId == TenantId).ToListAsync())
                Known.TryAdd(item.Id, $"inventory:{NameOf(item.VariantId)}");
            foreach (var model in await db.ProductModels.AsNoTracking().Where(x => x.TenantId == TenantId).ToListAsync())
                if (!model.ModelCodeKey.StartsWith('#')) Known.TryAdd(model.Id, $"model:{model.ModelCodeKey}");
            foreach (var card in await db.Products.AsNoTracking().Where(x => x.TenantId == TenantId).OrderBy(x => x.Title).ToListAsync())
                if (card.FamilyId is { } familyId) Known.TryAdd(familyId, $"model-of:{NameOf(card.Id)}");
            foreach (var option in await db.ProductOptions.AsNoTracking().Where(x => x.TenantId == TenantId).ToListAsync())
                Known.TryAdd(option.Id, $"option:{NameOf(option.ProductId)}/{option.NormalizedKey}");
            foreach (var value in await db.ProductOptionValues.AsNoTracking().Where(x => x.TenantId == TenantId).ToListAsync())
                Known.TryAdd(value.Id, $"option-value:{NameOf(value.OptionId)}/{value.NormalizedKey}");
            foreach (var link in await db.VariantOptionValues.AsNoTracking().Where(x => x.TenantId == TenantId).ToListAsync())
                Known.TryAdd(link.Id, $"variant-option:{NameOf(link.VariantId)}/{NameOf(link.OptionId)}");
            foreach (var assignment in await db.ProductAttributeAssignments.AsNoTracking().Where(x => x.TenantId == TenantId).ToListAsync())
                Known.TryAdd(assignment.Id, $"assignment:{NameOf(assignment.ProductId)}/{(assignment.VariantId is { } variantId ? NameOf(variantId) : "card")}/{NameOf(assignment.AttributeId)}/{(assignment.ValueId is { } valueId ? NameOf(valueId) : assignment.TextValue)}");
            foreach (var profile in await db.ChannelListingProfiles.AsNoTracking().Where(x => x.TenantId == TenantId).ToListAsync())
                Known.TryAdd(profile.Id, $"profile:{NameOf(profile.ProductId)}");
            foreach (var size in await db.ProductSizeCharts.AsNoTracking().Where(x => x.TenantId == TenantId).ToListAsync())
                Known.TryAdd(size.Id, $"size-chart:{NameOf(size.ProductId)}");
        }
    }
}
