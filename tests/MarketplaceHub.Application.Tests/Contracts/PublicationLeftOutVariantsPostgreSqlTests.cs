using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// Yayınla adding to a card already on Trendyol leaves out the variant that cannot go and sends the others (owner, 11 Nov 2026). The
// publish window says so before the send (22 Dec 2026): for every reason the check's list is the send's own, the bulk result's too.
[Collection("postgres-integration")]
public sealed class PublicationLeftOutVariantsPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Start = JobGolden.Start;
    private const string LongSku = "MZ300-3XL-";

    // What keeps MZ300-3XL back → the code the send answers with, and where the window puts it right.
    public static TheoryData<string, string, string> Reasons => new()
    {
        { "barcode", "BARCODE_INVALID", PublicationGapFixes.ProductField },
        { "stock code", "SKU_INVALID", PublicationGapFixes.ProductField },
        { "barcode elsewhere", "BARCODE_DUPLICATE", PublicationGapFixes.ProductField },
        { "price row off", "CHANNEL_OFFER_REQUIRED", PublicationGapFixes.ProductField },
        { "price", "CHANNEL_OFFER_INVALID", PublicationGapFixes.ProductField },
        { "stock row", "INVENTORY_REQUIRED", PublicationGapFixes.ProductField },
        { "new colour", "NEW_COLOUR_PICTURES_REQUIRED", PublicationGapFixes.VariantImage },
        { "picture address", "PRODUCT_MEDIA_PUBLIC_URL_INVALID", PublicationGapFixes.ProductField },
        { "local picture", "PRODUCT_MEDIA_PUBLIC_URL_REQUIRED", PublicationGapFixes.ProductField },
        { "option without a field", "OPTION_MAPPING_REQUIRED", PublicationGapFixes.AttributeMapping },
        { "size outside the list", "OPTION_VALUE_MAPPING_REQUIRED", PublicationGapFixes.ProductField },
        { "size without a value", "ATTRIBUTE_VALUE_MAPPING_REQUIRED", PublicationGapFixes.ValueMapping },
        { "no size", "REQUIRED_ATTRIBUTE_MISSING", PublicationGapFixes.ProductField }
    };

    [PostgreSqlTheory]
    [MemberData(nameof(Reasons))]
    public async Task TheCheckNamesTheVariantsTheSendLeavesOut(string reason, string code, string fix)
    {
        var (store, first, second) = await new PublicationReadinessPostgreSqlTests(fixture).AddingStoreAsync();
        await KeepBackAsync(store, first, second, reason);
        var read = await ReadAsync(store);
        Assert.Equal(PublicationReadinessStates.Ready, read.State);
        var gap = Assert.Single(read.Gaps);
        Assert.Equal((PublicationGapSeverities.Warn, code, fix), (gap.Severity, gap.Code, gap.Fix));
        Assert.StartsWith("MZ300-3XL", gap.VariantSku, StringComparison.Ordinal);
        Assert.Equal(first, gap.VariantId);
        Assert.True(gap.Title.Length > 0);
        await SendLeavesOutAsReadAsync(store, read);
    }

    // Several findings on one variant and one on another: the check lists them all, and each variant's first is the one the send names.
    [PostgreSqlFact]
    public async Task EveryReasonOfEveryVariantIsListed()
    {
        var (store, first, second) = await new PublicationReadinessPostgreSqlTests(fixture).AddingStoreAsync();
        await using (var db = fixture.CreateContext())
        {
            var third = await db.ProductVariants.AsNoTracking().SingleAsync(x => x.Id == second);
            (third.Id, third.Sku, third.SkuNormalized, third.Barcode, third.BarcodeNormalized, third.OptionSignature) = (Guid.CreateVersion7(), "MZ300-5XL", "MZ300-5XL", "86995XL", "86995XL", "Renk: Bordo | Beden: 5XL");
            var price = await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.VariantId == second && x.ConnectionId == store.Connection.Id);
            (price.Id, price.VariantId) = (Guid.CreateVersion7(), third.Id);
            db.ProductVariants.Add(third);
            db.ChannelOffers.Add(price);
            await db.SaveChangesAsync();
        }
        await KeepBackAsync(store, first, second, "price");
        await KeepBackAsync(store, first, second, "picture address");
        var read = await ReadAsync(store);
        Assert.Equal(PublicationReadinessStates.Ready, read.State);
        // MZ300-5XL has no stock row.
        Assert.Equal([("MZ300-5XL", "INVENTORY_REQUIRED"), ("MZ300-3XL", "CHANNEL_OFFER_INVALID"), ("MZ300-3XL", "PRODUCT_MEDIA_PUBLIC_URL_INVALID")], read.Gaps.Select(x => (x.VariantSku, x.Code)));
        await SendLeavesOutAsReadAsync(store, read);
    }

    private async Task<PublicationReadinessItem> ReadAsync(PublicationReadinessPostgreSqlTests.Store store)
    {
        await using var db = fixture.CreateContext();
        var service = new PublicationReadinessService(db, new CatalogPublicationService(db, PublicationReadinessPostgreSqlTests.Configuration(), new FrozenClock(Start)));
        var read = await service.ReadAsync(store.TenantId, new([store.CardIds[0]], [store.Connection.Id]), CancellationToken.None);
        Assert.True(read.Succeeded, read.Error?.Message);
        return Assert.Single(read.Value!.Items);
    }

    // The same variants for the same reasons in the same words, from the single send and from the bulk one.
    private async Task SendLeavesOutAsReadAsync(PublicationReadinessPostgreSqlTests.Store store, PublicationReadinessItem read)
    {
        var warned = read.Gaps.GroupBy(x => x.VariantSku!).Select(variant => new PublicationSkippedVariant(variant.Key, variant.First().Code, variant.First().Message)).ToList();
        await using (var db = fixture.CreateContext())
        {
            await using var undone = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
            var draft = await new ProductPublicationComposer(db, PublicationReadinessPostgreSqlTests.Configuration()).BuildAsync(store.TenantId, store.CardIds[0], store.Connection.Id, CancellationToken.None, onlyUnsentVariants: true);
            Assert.True(draft.Succeeded, draft.Error?.Message);
            Assert.Equal(draft.Value!.SkippedVariants, warned);
        }
        await using (var db = fixture.CreateContext())
        {
            // Toplu Yayınla sends a card that is there again only when Trendyol no longer knows a variant of it.
            await db.MarketplaceVariantLinks.Where(x => x.ConnectionId == store.Connection.Id && db.ProductVariants.Any(v => v.Id == x.VariantId && v.ProductId == store.CardIds[0] && v.OptionSignature.Contains("XL")))
                .ExecuteDeleteAsync();
            foreach (var id in await db.ProductVariants.Where(x => x.ProductId == store.CardIds[0] && x.OptionSignature.Contains("XL")).Select(x => x.Id).ToListAsync())
                db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = store.TenantId, ConnectionId = store.Connection.Id, VariantId = id, ExternalId = id.ToString("N"), HealthStatus = MarketplaceVariantLinkHealth.NotFound, HealthChangedAt = Start, LastSeenAt = Start, Version = 1 });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var catalog = CatalogServiceGraph.Create(db, null!, PublicationReadinessPostgreSqlTests.Configuration(), new FrozenClock(Start), new MemoryCache(new MemoryCacheOptions()));
            var bulk = (await catalog.EnqueueBulkPublicationAsync(store.TenantId, Guid.CreateVersion7(), new([store.CardIds[0]], [store.Connection.Id]), $"bulk-{Guid.NewGuid():N}", "corr", CancellationToken.None)).Value!;
            Assert.True(bulk.Queued == 1, System.Text.Json.JsonSerializer.Serialize(bulk));
            var leftOut = Assert.Single(bulk.LeftOut!);
            Assert.Equal((store.CardIds[0], store.Connection.Id), (leftOut.ProductId, leftOut.ConnectionId));
            Assert.Equal(warned, leftOut.Variants);
        }
    }

    private async Task KeepBackAsync(PublicationReadinessPostgreSqlTests.Store store, Guid first, Guid second, string reason)
    {
        await using var db = fixture.CreateContext();
        var offer = db.ChannelOffers.Where(x => x.VariantId == first && x.ConnectionId == store.Connection.Id);
        var variant = db.ProductVariants.Where(x => x.Id == first);
        switch (reason)
        {
            case "barcode": await variant.ExecuteUpdateAsync(s => s.SetProperty(x => x.Barcode, "çığ 1")); break;
            case "stock code": var sku = LongSku.PadRight(110, 'A'); await variant.ExecuteUpdateAsync(s => s.SetProperty(x => x.Sku, sku).SetProperty(x => x.SkuNormalized, sku)); break;
            case "barcode elsewhere":
                var other = await db.ProductVariants.Where(x => x.ProductId == store.CardIds[1]).OrderBy(x => x.Id).Select(x => x.Id).FirstAsync();
                db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = store.TenantId, ConnectionId = store.Connection.Id, VariantId = other, ExternalId = "other", ExternalBarcode = "86993XL", Version = 1 });
                break;
            case "price row off": await offer.ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "PAUSED")); break;
            case "price": await offer.ExecuteUpdateAsync(s => s.SetProperty(x => x.SalePrice, 0m)); break;
            case "stock row": await db.InventoryItems.Where(x => x.VariantId == first).ExecuteUpdateAsync(s => s.SetProperty(x => x.LocationCode, "OTHER")); break;
            case "new colour": Option(db, store, "Renk", ("Kırmızı", first)); break;
            case "picture address": Picture(db, store, first, "PRODUCT_MEDIA_URL", "http://cdn.example.com/3xl.jpg"); break;
            case "local picture": Picture(db, store, first, "PRODUCT_MEDIA", "media/3xl.jpg"); break;
            case "option without a field": Option(db, store, "Kalıp", ("Dar", first)); break;
            case "size outside the list": await SizeFieldAsync(db, store, "4XL"); Option(db, store, "Beden", ("3XL", first), ("4XL", second)); break;
            case "size without a value": await SizeFieldAsync(db, store, "4XL", "3XL"); Option(db, store, "Beden", ("3XL", first), ("4XL", second)); break;
            case "no size": await SizeFieldAsync(db, store, "4XL"); Option(db, store, "Beden", ("4XL", second)); break;
            default: throw new ArgumentOutOfRangeException(nameof(reason), reason, null);
        }
        await db.SaveChangesAsync();
    }

    private static void Option(AppDbContext db, PublicationReadinessPostgreSqlTests.Store store, string label, params (string Value, Guid VariantId)[] rows)
    {
        var option = new ProductOption { Id = Guid.CreateVersion7(), TenantId = store.TenantId, ProductId = store.CardIds[0], Label = label, NormalizedKey = label.ToUpperInvariant() };
        db.ProductOptions.Add(option);
        foreach (var (value, variantId) in rows)
        {
            var label2 = new ProductOptionValue { Id = Guid.CreateVersion7(), TenantId = store.TenantId, OptionId = option.Id, Label = value, NormalizedKey = value.ToUpperInvariant() };
            db.ProductOptionValues.Add(label2);
            db.VariantOptionValues.Add(new VariantOptionValue { Id = Guid.CreateVersion7(), TenantId = store.TenantId, VariantId = variantId, OptionId = option.Id, OptionValueId = label2.Id });
        }
    }

    private static void Picture(AppDbContext db, PublicationReadinessPostgreSqlTests.Store store, Guid variantId, string classification, string path)
    {
        var asset = new FileAsset { Id = Guid.CreateVersion7(), TenantId = store.TenantId, Classification = classification, RelativePath = path, MimeType = "image/jpeg", Sha256 = new string('b', 64), Status = "ACTIVE", CreatedAt = Start };
        db.FileAssets.Add(asset);
        db.ProductMedia.Add(new ProductMedia { Id = Guid.CreateVersion7(), TenantId = store.TenantId, ProductId = store.CardIds[0], VariantId = variantId, FileAssetId = asset.Id, MediaRole = "ORDERED_GALLERY", SortOrder = 5, Status = "ACTIVE" });
    }

    // Trendyol's required field Beden (no free text), the panel's sizes under it, and a store value for the first of them.
    private static async Task SizeFieldAsync(AppDbContext db, PublicationReadinessPostgreSqlTests.Store store, params string[] sizes)
    {
        var fields = await db.ReferenceSnapshots.SingleAsync(x => x.ConnectionId == store.Connection.Id && x.ResourceType == "CATEGORY_ATTRIBUTES");
        ReferenceSnapshot values = new() { Id = Guid.CreateVersion7(), TenantId = store.TenantId, ConnectionId = store.Connection.Id, ResourceType = "ATTRIBUTE_VALUES", ScopeExternalId = $"{fields.ScopeExternalId}/338", SourceVersion = "v", ContentHash = "hash-338", FetchedAt = Start, IsCurrent = true, ItemCount = 1 };
        ReferenceItem Item(ReferenceSnapshot list, string externalId, string name) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = store.TenantId,
            ConnectionId = store.Connection.Id,
            SnapshotId = list.Id,
            ResourceType = list.ResourceType,
            ExternalId = externalId,
            Name = name,
            NormalizedName = name.ToUpperInvariant(),
            Path = name,
            IsLeaf = true,
            IsActive = true,
            IsRequired = true,
            AllowsCustomValue = false,
            PayloadHash = "h"
        };
        var size = new AttributeDefinition { Id = Guid.CreateVersion7(), TenantId = store.TenantId, Code = "BEDEN", Name = "Beden", DataType = AttributeDataType.SingleSelect, CreatedAt = Start, UpdatedAt = Start };
        var panel = sizes.Select(value => new AttributeValue { Id = Guid.CreateVersion7(), TenantId = store.TenantId, AttributeId = size.Id, Value = value, NormalizedValue = value }).ToList();
        db.ReferenceSnapshots.Add(values);
        db.ReferenceItems.AddRange(Item(fields, "338", "Beden"), Item(values, "1", sizes[0]));
        db.AttributeDefinitions.Add(size);
        db.AttributeValues.AddRange(panel);
        db.AttributeMappings.Add(new AttributeMapping { Id = Guid.CreateVersion7(), TenantId = store.TenantId, ConnectionId = store.Connection.Id, SnapshotId = fields.Id, LocalId = size.Id, ScopeExternalId = fields.ScopeExternalId, ExternalId = "338", Status = "VERIFIED", VerifiedAt = Start, Version = 1 });
        db.AttributeValueMappings.Add(new AttributeValueMapping { Id = Guid.CreateVersion7(), TenantId = store.TenantId, ConnectionId = store.Connection.Id, SnapshotId = values.Id, LocalId = panel[0].Id, ScopeExternalId = values.ScopeExternalId, ExternalId = "1", Status = "VERIFIED", VerifiedAt = Start, Version = 1 });
    }
}
