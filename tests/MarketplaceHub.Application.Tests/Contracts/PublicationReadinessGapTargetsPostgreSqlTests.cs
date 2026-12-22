using System.Data.Common;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// What a gap on a category field says besides its sentence (live 22 Dec 2026, 0074EGM on Pazarama: "Kol Tipi: Standart Kol" without a
// mapping was counted twice, the second time as a required field "Değer Eşlemesi" that opened on Cinsiyet): the field's id and name and
// the panel value, on every marketplace whose composer maps fields. And what the read costs: its statements for 1, 25 and 100 cards.
[Collection("postgres-integration")]
public sealed class PublicationReadinessGapTargetsPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture, Xunit.Abstractions.ITestOutputHelper output) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Start = JobGolden.Start;

    private Task<PublicationReadinessPostgreSqlTests.Store> ReadyStoreAsync(string platform) => new PublicationReadinessPostgreSqlTests(fixture).ReadyStoreAsync(platform);

    internal static string FieldId(string platform) => platform switch { "PAZARAMA" => "9b0d6f5e-2f0a-4b3e-8f55-0c1d2e3f4a5b", "HEPSIBURADA" => "00005OH6", _ => "2001" };
    private static string ValueId(string platform) => platform == "PAZARAMA" ? "7c0d6f5e-2f0a-4b3e-8f55-0c1d2e3f4a5c" : "98001";

    public static TheoryData<string> FieldPlatforms => new() { "TRENDYOL", "HEPSIBURADA", "N11", "PAZARAMA" };

    // The store's category gets the required field "Kumaş Tipi"; `mapped`: the panel's Kumaş is mapped to it, `valued`: Pamuk has a value of it.
    private async Task<(Guid CottonId, string CategoryRef)> AddFieldAsync(PublicationReadinessPostgreSqlTests.Store store, bool mapped, bool valued)
    {
        await using var db = fixture.CreateContext();
        var (platform, connectionId) = (store.Connection.PlatformCode, store.Connection.Id);
        var fields = await db.ReferenceSnapshots.SingleAsync(x => x.ConnectionId == connectionId && x.ResourceType == "CATEGORY_ATTRIBUTES");
        var fabric = await db.AttributeDefinitions.SingleAsync(x => x.TenantId == store.TenantId && x.Code == "KUMAS");
        var cotton = await db.AttributeValues.SingleAsync(x => x.TenantId == store.TenantId && x.AttributeId == fabric.Id);
        ReferenceItem Item(Guid snapshotId, string type, string externalId, string name) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = store.TenantId,
            ConnectionId = connectionId,
            SnapshotId = snapshotId,
            ResourceType = type,
            ExternalId = externalId,
            Name = name,
            NormalizedName = name.ToUpperInvariant(),
            Path = name,
            Depth = 0,
            IsLeaf = true,
            IsActive = true,
            IsRequired = true,
            AllowsCustomValue = false,
            PayloadHash = "h"
        };
        db.ReferenceItems.Add(Item(fields.Id, "CATEGORY_ATTRIBUTES", FieldId(platform), "Kumaş Tipi"));
        if (mapped)
        {
            var values = new ReferenceSnapshot
            {
                Id = Guid.CreateVersion7(),
                TenantId = store.TenantId,
                ConnectionId = connectionId,
                ResourceType = "ATTRIBUTE_VALUES",
                ScopeExternalId = $"{fields.ScopeExternalId}/{FieldId(platform)}",
                SourceVersion = "v",
                ContentHash = $"hash-{Guid.NewGuid():N}",
                FetchedAt = Start,
                IsCurrent = true,
                ItemCount = 1
            };
            db.ReferenceSnapshots.Add(values);
            db.ReferenceItems.Add(Item(values.Id, "ATTRIBUTE_VALUES", ValueId(platform), "Pamuklu"));
            db.AttributeMappings.Add(new AttributeMapping { Id = Guid.CreateVersion7(), TenantId = store.TenantId, ConnectionId = connectionId, SnapshotId = fields.Id, LocalId = fabric.Id, ScopeExternalId = fields.ScopeExternalId, ExternalId = FieldId(platform), Status = "VERIFIED", VerifiedAt = Start, Version = 1 });
            if (valued)
                db.AttributeValueMappings.Add(new AttributeValueMapping { Id = Guid.CreateVersion7(), TenantId = store.TenantId, ConnectionId = connectionId, SnapshotId = values.Id, LocalId = cotton.Id, ScopeExternalId = values.ScopeExternalId, ExternalId = ValueId(platform), Status = "VERIFIED", VerifiedAt = Start, Version = 1 });
        }
        await db.SaveChangesAsync();
        return (cotton.Id, fields.ScopeExternalId);
    }

    private async Task<IReadOnlyList<PublicationReadinessItem>> ReadAsync(PublicationReadinessPostgreSqlTests.Store store, IReadOnlyList<Guid> productIds, IInterceptor? watch = null)
    {
        await using var db = watch is null ? fixture.CreateContext() : fixture.CreateContextWith(watch);
        var service = new PublicationReadinessService(db, new CatalogPublicationService(db, PublicationReadinessPostgreSqlTests.Configuration(), new FrozenClock(Start)));
        var read = await service.ReadAsync(store.TenantId, new(productIds, [store.Connection.Id]), CancellationToken.None);
        Assert.True(read.Succeeded, read.Error?.Message);
        return read.Value!.Items;
    }

    [PostgreSqlTheory]
    [MemberData(nameof(FieldPlatforms))]
    public async Task AnUnmappedValueNamesItsFieldAndItself(string platform)
    {
        var store = await ReadyStoreAsync(platform);
        var (cottonId, _) = await AddFieldAsync(store, mapped: true, valued: false);
        var gap = Assert.Single(Assert.Single(await ReadAsync(store, [store.CardIds[0]])).Gaps);
        Assert.Equal(("ATTRIBUTE_VALUE_MAPPING_REQUIRED", PublicationGapFixes.ValueMapping), (gap.Code, gap.Fix));
        Assert.Equal((FieldId(platform), "Kumaş Tipi", cottonId, "Pamuk"), (gap.ExternalAttributeId, gap.AttributeName, gap.LocalValueId, gap.ValueName));
        Assert.Contains("'Kumaş Tipi: Pamuk'", gap.Message, StringComparison.Ordinal);
    }

    [PostgreSqlTheory]
    [MemberData(nameof(FieldPlatforms))]
    public async Task AnUnmappedRequiredFieldNamesItself(string platform)
    {
        var store = await ReadyStoreAsync(platform);
        await AddFieldAsync(store, mapped: false, valued: false);
        var gaps = Assert.Single(await ReadAsync(store, [store.CardIds[0]])).Gaps;
        var gap = gaps.First(x => x.Code == "REQUIRED_ATTRIBUTE_MAPPING_REQUIRED");
        Assert.Equal((FieldId(platform), "Kumaş Tipi", null, PublicationGapFixes.AttributeMapping), (gap.ExternalAttributeId, gap.AttributeName, gap.LocalValueId, gap.Fix));
    }

    [PostgreSqlTheory]
    [MemberData(nameof(FieldPlatforms))]
    public async Task ARequiredFieldTheCardLeavesEmptyNamesItself(string platform)
    {
        var store = await ReadyStoreAsync(platform);
        await AddFieldAsync(store, mapped: true, valued: true);
        await using (var db = fixture.CreateContext()) await db.ProductAttributeAssignments.Where(x => x.TenantId == store.TenantId).ExecuteDeleteAsync();
        var gap = Assert.Single(Assert.Single(await ReadAsync(store, [store.CardIds[0]])).Gaps);
        Assert.Equal(("REQUIRED_ATTRIBUTE_MISSING", FieldId(platform), "Kumaş Tipi"), (gap.Code, gap.ExternalAttributeId, gap.AttributeName));
    }

    // ------------------------------------------------------------------------------------------------------------- cost

    private sealed class Statements : DbCommandInterceptor
    {
        private readonly List<string> texts = [];
        public IReadOnlyList<string> Texts => texts;
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            lock (texts) texts.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    // Cards of models of their own, as a bulk selection holds them: a card with two sizes, a picture, stock and its Kumaş.
    private async Task<List<Guid>> AddModelsAsync(PublicationReadinessPostgreSqlTests.Store store, int count)
    {
        await using var db = fixture.CreateContext();
        var categoryId = await db.Categories.Where(x => x.TenantId == store.TenantId).Select(x => x.Id).SingleAsync();
        var assignment = await db.ProductAttributeAssignments.AsNoTracking().FirstAsync(x => x.ProductId == store.CardIds[0]);
        var ids = new List<Guid>();
        for (var index = 0; index < count; index++)
        {
            var card = new Product
            {
                Id = Guid.CreateVersion7(),
                TenantId = store.TenantId,
                Title = $"Kadın Triko Bluz {index}",
                Description = "Yumuşak triko bluz, uzun kollu.",
                CategoryId = categoryId,
                BrandId = store.BrandId,
                VatRate = 10m,
                VatInclusion = "INCLUDED",
                WarrantyMonths = 24,
                DeliveryDays = 2,
                DefaultListPrice = 900m,
                DefaultSalePrice = 630m,
                Status = ProductStatus.Active,
                CreatedAt = Start,
                UpdatedAt = Start,
                Version = 1
            };
            ids.Add(card.Id);
            db.Products.Add(card);
            var asset = new FileAsset { Id = Guid.CreateVersion7(), TenantId = store.TenantId, Classification = "PRODUCT_MEDIA_URL", RelativePath = $"https://cdn.example.com/scale/{card.Id:N}.jpg", MimeType = "image/jpeg", Sha256 = $"{card.Id:N}{card.Id:N}", Status = "ACTIVE", CreatedAt = Start };
            db.FileAssets.Add(asset);
            db.ProductMedia.Add(new ProductMedia { Id = Guid.CreateVersion7(), TenantId = store.TenantId, ProductId = card.Id, FileAssetId = asset.Id, MediaRole = "ORDERED_PRIMARY", SortOrder = 0, Status = "ACTIVE" });
            db.ProductAttributeAssignments.Add(new ProductAttributeAssignment { Id = Guid.CreateVersion7(), TenantId = store.TenantId, ProductId = card.Id, AttributeId = assignment.AttributeId, ValueId = assignment.ValueId, Version = 1 });
            foreach (var (size, order) in new[] { ("M", 0), ("L", 1) })
            {
                var variant = new ProductVariant
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = store.TenantId,
                    ProductId = card.Id,
                    SortOrder = order,
                    Sku = $"SC{index:D3}-{size}",
                    SkuNormalized = $"SC{index:D3}-{size}",
                    Barcode = $"8691{index:D5}{order}",
                    BarcodeNormalized = $"8691{index:D5}{order}",
                    ModelCode = $"SC{index:D3}",
                    OptionSignature = $"Renk: Siyah | Beden: {size}",
                    Desi = 1m,
                    DefaultListPrice = 900m,
                    DefaultSalePrice = 630m,
                    Status = ProductStatus.Active,
                    CreatedAt = Start,
                    UpdatedAt = Start,
                    Version = 1
                };
                db.ProductVariants.Add(variant);
                db.InventoryItems.Add(new InventoryItem { Id = Guid.CreateVersion7(), TenantId = store.TenantId, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 5m, Available = 5m, ProjectionVersion = 1, Version = 1 });
            }
        }
        await db.SaveChangesAsync();
        return ids;
    }

    // perCard: what a card adds, and nothing it shares with the others: the card, its listing record, variants, model code, options,
    // attributes, price rows, stock, pictures and size chart, its model's cards, and the duplicate checks of its own codes. PTT AVM
    // and Shopify build the whole family (these cards are a model each, so nothing is shared). It was 47, 47, 47, 49, 42 and 29.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL", 23)]
    [InlineData("HEPSIBURADA", 20)]
    [InlineData("N11", 20)]
    [InlineData("PAZARAMA", 23)]
    [InlineData("PTTAVM", 27)]
    [InlineData("SHOPIFY", 20)]
    public async Task ACardAddsOnlyItsOwnReads(string platform, int perCard)
    {
        var store = await ReadyStoreAsync(platform);
        if (platform is not ("PTTAVM" or "SHOPIFY")) await AddFieldAsync(store, mapped: true, valued: true);
        var cards = await AddModelsAsync(store, 100);
        async Task<(int Total, Dictionary<string, int> ByText)> CountAsync(int records)
        {
            var watch = new Statements();
            foreach (var part in cards.Take(records).Chunk(PublicationReadinessPolicy.MaxProducts))
                Assert.All(await ReadAsync(store, part, watch), item => Assert.True(item.State == PublicationReadinessStates.Ready, $"{platform}: {string.Join(" | ", item.Gaps.Select(gap => gap.Message))}"));
            return (watch.Texts.Count, watch.Texts.GroupBy(text => text).ToDictionary(group => group.Key, group => group.Count()));
        }
        var (one, twentyFive, hundred) = (await CountAsync(1), await CountAsync(25), await CountAsync(100));
        output.WriteLine($"{platform}: 1 → {one.Total}, 25 → {twentyFive.Total}, 100 → {hundred.Total}");
        Assert.InRange(one.Total, 1, 45);
        Assert.InRange((twentyFive.Total - one.Total) / 24d, 1, perCard);
        Assert.InRange((hundred.Total - twentyFive.Total) / 75d, 1, perCard + 1); // the second request of fifty reads the shared rows once more
        // The category, its field list, the mappings and the defaults are the store's: read once, however many cards.
        string[] shared = ["reference_snapshots", "category_mappings", "brand_mappings", "attribute_mappings", "attribute_value_mappings", "attribute_definitions", "attribute_values", "connection_attribute_defaults", "platform_connections", "platform_capabilities"];
        foreach (var (text, count) in twentyFive.ByText.Where(entry => !entry.Key.Contains("catalog.products ", StringComparison.Ordinal) && shared.Any(table => entry.Key.Contains($".{table} ", StringComparison.Ordinal))))
            Assert.True(count == 1, $"{platform}: {count} × {text}");
    }

    // Two reads share an answer only when the database would be asked the same: the key carries every parameter value, a long id
    // list's last one included, and the way the rows are taken.
    [PostgreSqlFact]
    public async Task ASharedAnswerIsForTheSameQuestionOnly()
    {
        var store = await ReadyStoreAsync("N11");
        await using var db = fixture.CreateContext();
        var shared = new PublicationSharedReads();
        List<Guid> filler = [.. Enumerable.Range(0, 200).Select(_ => Guid.CreateVersion7())];
        Task<List<Guid>> CardsAsync(Guid last)
        {
            List<Guid> ids = [.. filler, last];
            return db.Products.AsNoTracking().Where(x => x.TenantId == store.TenantId && ids.Contains(x.Id)).Select(x => x.Id).ToListAsync(shared, CancellationToken.None);
        }
        Assert.Equal([store.CardIds[0]], await CardsAsync(store.CardIds[0]));
        Assert.Equal([store.CardIds[1]], await CardsAsync(store.CardIds[1]));
        Assert.True(await db.Products.AsNoTracking().AnyAsync(x => x.Id == store.CardIds[0], shared, CancellationToken.None));
        Assert.Equal(store.CardIds[0], (await db.Products.AsNoTracking().SingleOrDefaultAsync(x => x.Id == store.CardIds[0], shared, CancellationToken.None))?.Id);
        // The list handed out is the caller's own: changing it changes no later answer.
        (await CardsAsync(store.CardIds[0])).Clear();
        Assert.Equal([store.CardIds[0]], await CardsAsync(store.CardIds[0]));
    }
}
