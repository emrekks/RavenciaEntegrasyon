using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// L18-2, C-02 (owner, 25 Dec 2026): an unmatched marketplace product and an empty Web Color stay open until they are put right,
// so what puts them right has to close them: a link, the listing gone from a whole catalog read, the colour's match or the card's own choice.
[Collection("postgres-integration")]
public sealed class OwnerWorkIssueClosurePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Unmatched = "PRODUCT_MAPPING_UNMATCHED";
    private const string VariantText = "Pazar yeri varyantı eşleşmedi: stok kodu A-1.";

    private sealed class World(AppDbContext db)
    {
        public Tenant Tenant { get; } = new() { Id = Guid.CreateVersion7(), Code = $"owner-work-{Guid.NewGuid():N}", DisplayName = "owner-work", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow, Version = 1 };

        public PlatformConnection Connection(string platform)
        {
            var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = Tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platform, Environment = "PRODUCTION", DisplayName = platform, ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}" };
            db.PlatformConnections.Add(connection);
            return connection;
        }

        public string Issue(string key, string code, string text = "test")
        {
            var at = DateTimeOffset.UtcNow.AddDays(-40);
            db.OperationalIssues.Add(new OperationalIssue { Id = Guid.CreateVersion7(), TenantId = Tenant.Id, DedupeKey = key, Code = code, Summary = text, Status = IssueStatus.Open, FirstSeenAt = at, LastSeenAt = at, OccurrenceCount = 1 });
            return key;
        }

        public (Product Card, ProductVariant Variant) Card(Category category, Guid? webColor = null)
        {
            var now = DateTimeOffset.UtcNow;
            var card = new Product { Id = Guid.CreateVersion7(), TenantId = Tenant.Id, Title = "Kart", Description = "x", CategoryId = category.Id, VatRate = 10m, VatInclusion = "INCLUDED", DeliveryDays = 1, TrendyolWebColorValueId = webColor, Status = ProductStatus.Draft, CreatedAt = now, UpdatedAt = now, Version = 1 };
            var code = $"V{Guid.NewGuid():N}"[..12].ToUpperInvariant();
            var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = Tenant.Id, ProductId = card.Id, Sku = code, SkuNormalized = code, OptionSignature = "Beden: M", Status = ProductStatus.Draft, CreatedAt = now, UpdatedAt = now, Version = 1 };
            db.Products.Add(card);
            db.ProductVariants.Add(variant);
            return (card, variant);
        }
    }

    private static async Task<Dictionary<string, IssueStatus>> StatusesAsync(AppDbContext db, Guid tenantId) =>
        await db.OperationalIssues.AsNoTracking().Where(x => x.TenantId == tenantId).ToDictionaryAsync(x => x.DedupeKey, x => x.Status);

    private static Category Category(Guid tenantId, string code) => new() { Id = Guid.CreateVersion7(), TenantId = tenantId, Name = code, NormalizedName = code, Path = code, IsLeaf = true, IsActive = true, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow, Version = 1 };

    [PostgreSqlFact]
    public async Task AnUnmatchedListingsWarningClosesOnceItsLinkExists()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var world = new World(db);
        db.Tenants.Add(world.Tenant);
        var category = Category(world.Tenant.Id, "KAT");
        db.Categories.Add(category);
        var n11 = world.Connection(PlatformCodes.N11);
        var hepsiburada = world.Connection(PlatformCodes.Hepsiburada);
        var ptt = world.Connection(PlatformCodes.PttAvm);
        var (card, variant) = world.Card(category);
        var (_, cut) = world.Card(category);
        MarketplaceVariantLink Link(ProductVariant of, string externalId, string? health = null) => new() { Id = Guid.CreateVersion7(), TenantId = world.Tenant.Id, ConnectionId = n11.Id, VariantId = of.Id, ExternalId = externalId, HealthStatus = health, Version = 1 };
        db.MarketplaceVariantLinks.AddRange(Link(variant, "A-1"), Link(cut, "A-2", MarketplaceVariantLinkHealth.Unlinked));
        foreach (var (connection, externalId) in new[] { (hepsiburada, "HBV1"), (ptt, "PTT-1") })
            db.MarketplaceProductLinks.Add(new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = world.Tenant.Id, ConnectionId = connection.Id, ProductId = card.Id, ExternalId = externalId, Version = 1 });
        string[] closes =
        [
            world.Issue($"product-mapping-unmatched:{n11.Id}:A-1", Unmatched, VariantText),
            world.Issue($"product-mapping-unmatched:{hepsiburada.Id}:HBV1", Unmatched, "Hepsiburada ürünü panelde eşleşmedi: barkod yok."),
            world.Issue($"product-mapping-unmatched:{ptt.Id}:ptt:PTT-1", Unmatched, "PttAVM ürün kodu X panelde yok."),
            world.Issue($"pttavm-product-link:{ptt.Id}:PTT-1", Unmatched, "Panel ürünü başka bir PttAVM ürününe bağlı.")
        ];
        string[] stays =
        [
            // Cut by the owner, on another store, never linked; and a link to the wrong variant is itself what the text warns of.
            world.Issue($"product-mapping-unmatched:{n11.Id}:A-2", Unmatched, VariantText),
            world.Issue($"product-mapping-unmatched:{hepsiburada.Id}:A-1", Unmatched, VariantText),
            world.Issue($"product-mapping-unmatched:{n11.Id}:A-3", Unmatched, VariantText),
            world.Issue($"product-mapping-unmatched:{n11.Id}:a-1", Unmatched, "Pazar yeri varyantı A-1 daha önce başka bir panel varyantına bağlanmış; şimdiki eşleşme B.")
        ];
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await new OperationalIssueRetentionService(db, fixture.TimeProvider).ResolveStaleAsync(TimeSpan.FromDays(30), CancellationToken.None);
        Assert.All((await StatusesAsync(db, world.Tenant.Id)).Values, status => Assert.Equal(IssueStatus.Open, status));
        await OrphanedOperationalIssues.ResolveAsync(db, world.Tenant.Id, DateTimeOffset.UtcNow, 500, 5, OrphanedOperationalIssues.MaintenanceActor, CancellationToken.None);

        var statuses = await StatusesAsync(db, world.Tenant.Id);
        Assert.All(closes, key => Assert.True(statuses[key] == IssueStatus.Resolved, key));
        Assert.All(stays, key => Assert.True(statuses[key] == IssueStatus.Open, key));
        await transaction.RollbackAsync();
    }

    private static RemoteCatalogProduct Listing(string id, params string[] variants) => new(id, id, "Ürün", "", null, null, null, null, [],
        [.. variants.Select(code => new RemoteCatalogVariant(code, code, null, null, new Dictionary<string, string>(), false, 1m, null, 10m, 1m, "TRY", "{}"))], "{}");

    // A listing with the colours of one panel model (its model link says so) is the normal shape; one of several models, and another store's, stay.
    [PostgreSqlFact]
    public async Task TheSeveralCardsWarningOfOneModelsListingCloses()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var world = new World(db);
        db.Tenants.Add(world.Tenant);
        var category = Category(world.Tenant.Id, "KAT");
        db.Categories.Add(category);
        var (n11, pazarama) = (world.Connection(PlatformCodes.N11), world.Connection(PlatformCodes.Pazarama));
        var (card, _) = world.Card(category);
        await db.SaveChangesAsync();
        var model = new ProductModel { Id = Guid.CreateVersion7(), TenantId = world.Tenant.Id, ModelCode = "M-1", ModelCodeKey = "M-1", Title = "Model", Description = "x", Version = 1 };
        db.Add(model);
        foreach (var (connection, listing) in new[] { (n11, "main:M-1"), (pazarama, "group:42") })
            db.MarketplaceModelLinks.Add(new MarketplaceModelLink { Id = Guid.CreateVersion7(), TenantId = world.Tenant.Id, ConnectionId = connection.Id, ModelId = model.Id, ExternalId = listing, CreatedAt = DateTimeOffset.UtcNow });
        const string cards = "Pazar yeri ürününün varyantları panelde 8 ayrı ürüne (renk kartlarına) düştü; ürün bağlantısı seçilmedi.";
        string[] closes = [world.Issue($"product-mapping-unmatched:{n11.Id}:main:M-1", Unmatched, cards), world.Issue($"product-mapping-unmatched:{pazarama.Id}:group:42", Unmatched, cards)];
        string[] stays = [world.Issue($"product-mapping-unmatched:{n11.Id}:main:M-2", Unmatched, cards), world.Issue($"product-mapping-unmatched:{pazarama.Id}:main:M-1", Unmatched, cards),
            world.Issue($"product-mapping-unmatched:{pazarama.Id}:V-1", Unmatched, VariantText)];
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await OrphanedOperationalIssues.ResolveAsync(db, world.Tenant.Id, DateTimeOffset.UtcNow, 100, 10, OrphanedOperationalIssues.ImportActor, CancellationToken.None, onlyCode: Unmatched);

        var statuses = await StatusesAsync(db, world.Tenant.Id);
        Assert.All(closes, key => Assert.True(statuses[key] == IssueStatus.Resolved, key));
        Assert.All(stays, key => Assert.True(statuses[key] == IssueStatus.Open, key));
        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task AListingAWholeCatalogReadNoLongerGivesClosesItsWarning()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var world = new World(db);
        db.Tenants.Add(world.Tenant);
        var n11 = world.Connection(PlatformCodes.N11);
        var other = world.Connection(PlatformCodes.Pazarama);
        string Key(PlatformConnection connection, string listing) => world.Issue($"product-mapping-unmatched:{connection.Id}:{listing}", Unmatched, VariantText);
        string[] gone = [Key(n11, "GONE"), Key(n11, "ptt:GONE")];
        string[] stays = [Key(n11, "V-1"), Key(n11, "main:P"), Key(n11, "ptt:P-2"), Key(n11, $"{Guid.CreateVersion7():N}"), Key(other, "GONE")];
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        // A scan another attempt began, and an empty read, prove nothing.
        var resumed = new UnmatchedListingIssues.Seen();
        resumed.AddPage(2, [Listing("main:P", "V-1")]);
        Assert.Equal(0, await UnmatchedListingIssues.ResolveGoneAsync(db, world.Tenant.Id, n11.Id, resumed, DateTimeOffset.UtcNow, CancellationToken.None));
        var empty = new UnmatchedListingIssues.Seen();
        empty.AddPage(1, []);
        Assert.Equal(0, await UnmatchedListingIssues.ResolveGoneAsync(db, world.Tenant.Id, n11.Id, empty, DateTimeOffset.UtcNow, CancellationToken.None));

        var whole = new UnmatchedListingIssues.Seen();
        whole.AddPage(1, [Listing("main:P", "V-1")]);
        whole.AddPage(2, [Listing("P-2", "V-2")]);
        Assert.Equal(2, await UnmatchedListingIssues.ResolveGoneAsync(db, world.Tenant.Id, n11.Id, whole, DateTimeOffset.UtcNow, CancellationToken.None));
        var statuses = await StatusesAsync(db, world.Tenant.Id);
        Assert.All(gone, key => Assert.True(statuses[key] == IssueStatus.Resolved, key));
        Assert.All(stays, key => Assert.True(statuses[key] == IssueStatus.Open, key));
        await transaction.RollbackAsync();
    }

    // L18-2 (26 Dec 2026): a product the import could not store and a listing whose codes clash wait for what puts them right, not
    // for their age; a whole read without the listing closes them too. One that names no listing keeps the age rule.
    [PostgreSqlFact]
    public async Task AFailedImportAndACodeClashWaitForTheirListingNotForTheirAge()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var world = new World(db);
        db.Tenants.Add(world.Tenant);
        var n11 = world.Connection(PlatformCodes.N11);
        string Failed(string subject) => world.Issue($"product-sync-import:{n11.Id}:{subject}", OrphanedOperationalIssues.ImportFailedCode);
        string Clash(string code, string text) => world.Issue($"product-sync-barcode-conflict:{n11.Id}:{code}", OrphanedOperationalIssues.BarcodeConflictCode, text);
        const string Sentence = "N11 ürününün stok kodu veya barkodu birden fazla yerel üründe bulundu; otomatik eşleştirme yapılmadı";
        var (failedHere, failedGone, failedNameless) = (Failed("main:P"), Failed("main:GONE"), Failed("missing:0123456789ABCDEF"));
        var (clashHere, clashGone, clashOld) = (Clash("A-1", $"{Sentence} (ilan main:P)."), Clash("A-2", $"{Sentence} (ilan main:GONE)."), Clash("A-3", $"{Sentence}."));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await new OperationalIssueRetentionService(db, TimeProvider.System).ResolveStaleAsync(TimeSpan.FromDays(30), CancellationToken.None);
        var statuses = await StatusesAsync(db, world.Tenant.Id);
        Assert.Equal([failedNameless, clashOld], statuses.Where(x => x.Value == IssueStatus.Resolved).Select(x => x.Key).Order(StringComparer.Ordinal).Reverse());

        var whole = new UnmatchedListingIssues.Seen();
        whole.AddPage(1, [Listing("main:P", "V-1")]);
        Assert.Equal(2, await UnmatchedListingIssues.ResolveGoneAsync(db, world.Tenant.Id, n11.Id, whole, DateTimeOffset.UtcNow, CancellationToken.None));
        statuses = await StatusesAsync(db, world.Tenant.Id);
        Assert.Equal((IssueStatus.Resolved, IssueStatus.Resolved), (statuses[failedGone], statuses[clashGone]));
        Assert.Equal((IssueStatus.Open, IssueStatus.Open), (statuses[failedHere], statuses[clashHere]));
        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task AnEmptyWebColorsWarningClosesOnceTheColourIsMatchedOnEveryStoreOrChosenOnTheCard()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var world = new World(db);
        var now = DateTimeOffset.UtcNow;
        var tenantId = world.Tenant.Id;
        db.Tenants.Add(world.Tenant);
        var category = Category(tenantId, "KAT");
        var second = Category(tenantId, "KAT2");
        db.Categories.AddRange(category, second);
        var renk = new AttributeDefinition { Id = Guid.CreateVersion7(), TenantId = tenantId, Code = "RENK", Name = "Renk", DataType = AttributeDataType.SingleSelect, CreatedAt = now, UpdatedAt = now };
        AttributeValue Value(string name) => new() { Id = Guid.CreateVersion7(), TenantId = tenantId, AttributeId = renk.Id, Value = name, NormalizedValue = name.ToUpperInvariant() };
        var (murdum, bordo) = (Value("MURDUM"), Value("BORDO"));
        db.AttributeDefinitions.Add(renk);
        db.AttributeValues.AddRange(murdum, bordo);
        await db.SaveChangesAsync();
        // Both stores list a Web Color for KAT; only the first one's MURDUM is matched. KAT2 is matched on the first store alone.
        void Store(PlatformConnection connection, params Category[] categories)
        {
            foreach (var local in categories)
            {
                var snapshot = new ReferenceSnapshot { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connection.Id, ResourceType = "CATEGORY_ATTRIBUTES", ScopeExternalId = $"R{local.Name}", SourceVersion = "1", ContentHash = Guid.NewGuid().ToString("N"), FetchedAt = now, IsCurrent = true, ItemCount = 1 };
                db.ReferenceSnapshots.Add(snapshot);
                db.ReferenceItems.Add(new ReferenceItem { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connection.Id, SnapshotId = snapshot.Id, ResourceType = "CATEGORY_ATTRIBUTES", ExternalId = "348", Name = "Web Color", NormalizedName = "WEB-COLOR", Path = "Web Color", IsActive = true, PayloadHash = "x" });
                db.CategoryMappings.Add(new CategoryMapping { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connection.Id, SnapshotId = snapshot.Id, LocalId = local.Id, ExternalId = $"R{local.Name}", Status = "VERIFIED", Version = 1 });
                snapshots[(connection.Id, local.Name)] = snapshot.Id;
            }
        }
        var (first, other) = (world.Connection(PlatformCodes.Trendyol), world.Connection(PlatformCodes.Trendyol));
        Store(first, category, second);
        Store(other, category);
        foreach (var code in new[] { "KAT", "KAT2" })
            db.AttributeValueMappings.Add(new AttributeValueMapping { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = first.Id, SnapshotId = snapshots[(first.Id, code)], LocalId = murdum.Id, ExternalId = "9", ScopeExternalId = $"R{code}/348", Status = "VERIFIED", Version = 1 });
        var (halfCard, half) = world.Card(category);
        var (matchedCard, matched) = world.Card(second);
        var (chosenCard, chosen) = world.Card(category, bordo.Id);
        string Mapping(Product card, ProductVariant variant, AttributeValue value) => world.Issue($"product-web-color-mapping:{card.Id}:{variant.Id}:{value.Id}", "PRODUCT_WEBCOLOR_MAPPING_REQUIRED");
        string Colour(Product card, ProductVariant variant, string name) => world.Issue($"product-web-color-value:{card.Id}:{variant.Id}:{name}", "PRODUCT_WEBCOLOR_VALUE_UNMAPPED");
        string[] closes = [Mapping(matchedCard, matched, murdum), Mapping(chosenCard, chosen, murdum), Colour(halfCard, half, "BORDO"), Colour(chosenCard, chosen, "YOK")];
        string[] stays = [Mapping(halfCard, half, murdum), Mapping(matchedCard, matched, bordo), Colour(matchedCard, matched, "YOK")];
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await OrphanedOperationalIssues.ResolveAsync(db, tenantId, now, 500, 5, OrphanedOperationalIssues.MaintenanceActor, CancellationToken.None);
        var statuses = await StatusesAsync(db, tenantId);
        Assert.All(closes, key => Assert.True(statuses[key] == IssueStatus.Resolved, key));
        Assert.All(stays, key => Assert.True(statuses[key] == IssueStatus.Open, key));

        // The import wrote one variant's Web Color: its warnings close whatever colour they named, no other variant's does.
        await new WebColorIssues().ResolveOfVariantAsync(db, tenantId, matchedCard.Id, matched.Id, now, CancellationToken.None);
        await db.SaveChangesAsync();
        statuses = await StatusesAsync(db, tenantId);
        Assert.Equal((IssueStatus.Open, IssueStatus.Resolved, IssueStatus.Resolved), (statuses[stays[0]], statuses[stays[1]], statuses[stays[2]]));
        await transaction.RollbackAsync();
    }

    private readonly Dictionary<(Guid ConnectionId, string Category), Guid> snapshots = [];

    // L26-3: a warning only its age closed until now closes once the stored rows show its cause is gone, and not before.
    [PostgreSqlFact]
    public async Task AWarningWhoseCauseIsGoneInTheStoredRowsCloses()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var world = new World(db);
        var now = DateTimeOffset.UtcNow;
        var tenantId = world.Tenant.Id;
        db.Tenants.Add(world.Tenant);
        var leaf = Category(tenantId, "YAPRAK");
        var split = Category(tenantId, "BOLUNMUS");
        split.IsLeaf = false;
        db.Categories.AddRange(leaf, split);
        var trendyol = world.Connection(PlatformCodes.Trendyol);
        var n11 = world.Connection(PlatformCodes.N11);
        var fabric = new AttributeDefinition { Id = Guid.CreateVersion7(), TenantId = tenantId, Code = "KUMAS", Name = "Kumaş", DataType = AttributeDataType.SingleSelect, CreatedAt = now, UpdatedAt = now };
        db.AttributeDefinitions.Add(fabric);
        var values = new[] { "PAMUK", "SATEN", "90" }.ToDictionary(name => name, name => new AttributeValue { Id = Guid.CreateVersion7(), TenantId = tenantId, AttributeId = fabric.Id, Value = name, NormalizedValue = name });
        db.AttributeValues.AddRange(values.Values);
        var (card, variant) = world.Card(leaf);
        var (shared, sharedVariant) = world.Card(leaf);
        var (own, ownVariant) = world.Card(leaf);
        void Assign(Product product, ProductVariant? of, string value) => db.ProductAttributeAssignments.Add(new ProductAttributeAssignment { Id = Guid.CreateVersion7(), TenantId = tenantId, ProductId = product.Id, VariantId = of?.Id, AttributeId = fabric.Id, ValueId = values[value].Id, Version = 1 });
        // The variant's own value; a value the whole card shares; a card value the variant replaces with another one of its own.
        Assign(card, variant, "PAMUK");
        Assign(shared, null, "PAMUK");
        Assign(own, null, "PAMUK");
        Assign(own, ownVariant, "SATEN");
        db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = n11.Id, VariantId = variant.Id, ExternalId = "R-1", HealthStatus = MarketplaceVariantLinkHealth.Rejected, Version = 1 });
        var snapshot = new ReferenceSnapshot { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = trendyol.Id, ResourceType = "CATEGORIES", ScopeExternalId = "", SourceVersion = "1", ContentHash = Guid.NewGuid().ToString("N"), FetchedAt = now, IsCurrent = true };
        db.ReferenceSnapshots.Add(snapshot);
        foreach (var category in new[] { leaf, split }) db.CategoryMappings.Add(new CategoryMapping { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = trendyol.Id, SnapshotId = snapshot.Id, LocalId = category.Id, ExternalId = $"R{category.Name}", Status = "VERIFIED", Version = 1 });
        var readAt = DateTimeOffset.FromUnixTimeMilliseconds(1_797_000_000_000);
        // Both orders were read again after the refused read: a Trendyol page with the sibling package alone, a Hepsiburada status
        // read without a line. The later date is all the order row keeps of either.
        var hepsiburada = world.Connection(PlatformCodes.Hepsiburada);
        Order Stored(PlatformConnection store, string number) => new() { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = store.Id, ExternalOrderId = number, OrderNumber = number, Currency = "TRY", OrderedAt = readAt, LastRemoteModifiedAt = readAt, CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "NEW", CreatedAt = now, UpdatedAt = now, Version = 1 };
        Order[] orders = [Stored(trendyol, "S-1"), Stored(hepsiburada, "S-2")];
        foreach (var order in orders) OrderSnapshots.Derive(order);
        db.Orders.AddRange(orders);
        string AttributeOf(Product product, ProductVariant of, string value) => world.Issue($"product-attribute-value:{product.Id}:{of.Id}:{fabric.Id}:{value}", "PRODUCT_ATTRIBUTE_VALUE_UNMAPPED");
        string Attribute(string value) => AttributeOf(card, variant, value);
        string Unusable(Category category) => world.Issue($"category-mapping-unusable:{trendyol.Id:D}:{category.Id:D}", "CATEGORY_MAPPING_UNUSABLE");
        string Refused(PlatformConnection store, string kind, string code, string number) => world.Issue($"{kind}:{store.Id}:{number}:1796000000000", code);
        string[] closes =
        [
            Attribute("PAMUK"), AttributeOf(shared, sharedVariant, "PAMUK"), Unusable(leaf), world.Issue($"variant-link-rejected:{trendyol.Id}", "VARIANT_LINK_REJECTED")
        ];
        string[] stays =
        [
            // No such panel value; the panel has it but the variant does not (nothing assigned, or another value of its own).
            Attribute("KETEN"), Attribute("90"), Attribute("SATEN"), AttributeOf(own, ownVariant, "PAMUK"),
            Unusable(split), world.Issue($"variant-link-rejected:{n11.Id}", "VARIANT_LINK_REJECTED"),
            // A later read of the order says nothing of the package that was refused.
            Refused(trendyol, "order-lines", "ORDER_LINE_QUANTITY_INVARIANT_REJECTED", "S-1"), Refused(trendyol, "order-coverage", "ORDER_LINE_COVERAGE_INVALID", "S-1"), Refused(hepsiburada, "order-contract", "ORDER_CONTRACT_INVALID", "S-2")
        ];
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await OrphanedOperationalIssues.ResolveAsync(db, tenantId, now, 500, 5, OrphanedOperationalIssues.MaintenanceActor, CancellationToken.None);
        var statuses = await StatusesAsync(db, tenantId);
        Assert.All(closes, key => Assert.True(statuses[key] == IssueStatus.Resolved, key));
        Assert.All(stays, key => Assert.True(statuses[key] == IssueStatus.Open, key));
        await transaction.RollbackAsync();
    }
}
