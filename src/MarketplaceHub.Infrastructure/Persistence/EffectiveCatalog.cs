using System.Linq.Expressions;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// KATALOG-14 phase D: the one reader of a colour card's shared values (name, description, brand, category, VAT, warranty,
// delivery days). Every screen, export, report, readiness check and marketplace composer reads a card through it, so the
// place the values come from changes here and nowhere else.
// Rule (phase D5b, owner 17 Nov 2026): the name, description, VAT, delivery days, warranty, brand, category and desi are
// the model's; no colour or variant holds its own. KATALOG-14 D5 step C (owner, 29 Nov 2026): the description, category,
// VAT (rate and inclusion), warranty and delivery days exist on catalog.product_models only (the cards' old columns are
// not mapped), so a reader gets a CatalogCard: the card's own columns and its model's values. The name stays the colour
// card's own (each colour keeps its name, as the marketplaces carry it); the brand is read from the model (part of its key).
// The desi is the model's alone; a model that holds none reads it as unknown (null, never 0).
// Usable in SQL (Products: an IQueryable that EF translates, composable with Where/Join/OrderBy) and in memory (Of).
public static class EffectiveCatalog
{
    private sealed class CardWithModel
    {
        public required Product Card { get; init; }
        public ProductModel? Model { get; init; }
    }

    // The card as every reader should see it: the shared values resolved, every other column as stored. A card linked to
    // no model (none exists: FamilyId is NOT NULL and the key RESTRICT) reads the model values as unknown.
    private static readonly Expression<Func<CardWithModel, CatalogCard>> Resolve = x => new CatalogCard
    {
        Id = x.Card.Id,
        TenantId = x.Card.TenantId,
        Title = x.Card.Title,
        Description = x.Model == null ? "" : x.Model.Description,
        BrandId = x.Model == null ? x.Card.BrandId : x.Model.BrandId,
        CategoryId = x.Model == null ? null : x.Model.CategoryId,
        DefaultListPrice = x.Card.DefaultListPrice,
        DefaultSalePrice = x.Card.DefaultSalePrice,
        WarrantyMonths = x.Model == null ? null : x.Model.WarrantyMonths,
        DeliveryDays = x.Model == null ? null : x.Model.DeliveryDays,
        TrendyolWebColorValueId = x.Card.TrendyolWebColorValueId,
        VatRate = x.Model == null ? null : x.Model.VatRate,
        VatInclusion = x.Model == null ? null : x.Model.VatInclusion,
        Status = x.Card.Status,
        SourcePolicyVersion = x.Card.SourcePolicyVersion,
        ArchivedAt = x.Card.ArchivedAt,
        FamilyId = x.Card.FamilyId,
        TitleOverride = x.Card.TitleOverride,
        DescriptionOverride = x.Card.DescriptionOverride,
        CreatedAt = x.Card.CreatedAt,
        UpdatedAt = x.Card.UpdatedAt,
        Version = x.Card.Version,
    };

    private static readonly Func<CardWithModel, CatalogCard> ResolveCompiled = Resolve.Compile();

    // The cards with their effective values, for queries (never tracked: a writer loads db.Products itself).
    public static IQueryable<CatalogCard> Products(AppDbContext db) =>
        (from card in db.Products
         join model in db.ProductModels on new { card.TenantId, Id = card.FamilyId } equals new { model.TenantId, Id = (Guid?)model.Id } into models
         from model in models.DefaultIfEmpty()
         select new CardWithModel { Card = card, Model = model }).Select(Resolve);

    // The same for a card already loaded with its model (null: a card linked to no model). A detached copy.
    public static CatalogCard Of(Product card, ProductModel? model) => ResolveCompiled(new CardWithModel { Card = card, Model = model?.Id == card.FamilyId ? model : null });

    private sealed class VariantWithModel
    {
        public required ProductVariant Variant { get; init; }
        public ProductModel? Model { get; init; }
    }

    // A variant as every reader should see it: the desi is its model's (owner, 17 Nov 2026: one desi per model, no
    // per-size value); a model that holds none, or a variant of a card linked to no model, reads it as unknown (null).
    // Every other column as stored. Untracked.
    private static readonly Expression<Func<VariantWithModel, CatalogVariant>> ResolveVariant = x => new CatalogVariant
    {
        Id = x.Variant.Id,
        TenantId = x.Variant.TenantId,
        ProductId = x.Variant.ProductId,
        SortOrder = x.Variant.SortOrder,
        Sku = x.Variant.Sku,
        SkuNormalized = x.Variant.SkuNormalized,
        Barcode = x.Variant.Barcode,
        BarcodeNormalized = x.Variant.BarcodeNormalized,
        ModelCode = x.Variant.ModelCode,
        OptionSignature = x.Variant.OptionSignature,
        Status = x.Variant.Status,
        Weight = x.Variant.Weight,
        Width = x.Variant.Width,
        Height = x.Variant.Height,
        Length = x.Variant.Length,
        Desi = x.Model == null ? null : x.Model.Desi,
        CostPrice = x.Variant.CostPrice,
        DefaultListPrice = x.Variant.DefaultListPrice,
        DefaultSalePrice = x.Variant.DefaultSalePrice,
        CreatedAt = x.Variant.CreatedAt,
        UpdatedAt = x.Variant.UpdatedAt,
        Version = x.Variant.Version,
    };

    // The same rule in memory; a new variant not saved yet shows the desi it is created with (what it brings its model).
    private static CatalogVariant ResolveVariantInMemory(ProductVariant variant, decimal? modelDesi) => new()
    {
        Id = variant.Id,
        TenantId = variant.TenantId,
        ProductId = variant.ProductId,
        SortOrder = variant.SortOrder,
        Sku = variant.Sku,
        SkuNormalized = variant.SkuNormalized,
        Barcode = variant.Barcode,
        BarcodeNormalized = variant.BarcodeNormalized,
        ModelCode = variant.ModelCode,
        OptionSignature = variant.OptionSignature,
        Status = variant.Status,
        Weight = variant.Weight,
        Width = variant.Width,
        Height = variant.Height,
        Length = variant.Length,
        Desi = modelDesi ?? ProductVariant.DesiOf(variant),
        CostPrice = variant.CostPrice,
        DefaultListPrice = variant.DefaultListPrice,
        DefaultSalePrice = variant.DefaultSalePrice,
        CreatedAt = variant.CreatedAt,
        UpdatedAt = variant.UpdatedAt,
        Version = variant.Version,
    };

    // The variants with their effective values, for queries (never tracked: a writer loads db.ProductVariants itself).
    public static IQueryable<CatalogVariant> Variants(AppDbContext db) =>
        (from variant in db.ProductVariants
         join card in db.Products on new { variant.TenantId, Id = variant.ProductId } equals new { card.TenantId, card.Id }
         join model in db.ProductModels on new { card.TenantId, Id = card.FamilyId } equals new { model.TenantId, Id = (Guid?)model.Id } into models
         from model in models.DefaultIfEmpty()
         select new VariantWithModel { Variant = variant, Model = model }).Select(ResolveVariant);

    // The same for a variant already loaded with its card's model (null: a card linked to no model). A detached copy.
    public static CatalogVariant Of(ProductVariant variant, ProductModel? model) => ResolveVariantInMemory(variant, model?.Desi);

    // Variants a reader already loaded, as every reader should see them: detached copies with their model's desi (Variants'
    // rule), in the given order. The given rows are never changed (they may be tracked).
    public static async Task<List<CatalogVariant>> WithModelDesiAsync(AppDbContext db, Guid tenantId, IEnumerable<ProductVariant> variants, CancellationToken cancellationToken)
    {
        var rows = variants.ToList();
        var desiOfCard = await ModelDesiOfCardsAsync(db, tenantId, rows.Select(x => x.ProductId), cancellationToken);
        return [.. rows.Select(variant => ResolveVariantInMemory(variant, desiOfCard.GetValueOrDefault(variant.ProductId)))];
    }

    // The model desi of the given cards (null: the model holds none).
    public static async Task<Dictionary<Guid, decimal?>> ModelDesiOfCardsAsync(AppDbContext db, Guid tenantId, IEnumerable<Guid> productIds, CancellationToken cancellationToken)
    {
        var desiOfCard = new Dictionary<Guid, decimal?>();
        foreach (var chunk in productIds.Distinct().Chunk(1000))
            foreach (var row in await (from card in db.Products.AsNoTracking()
                                       join model in db.ProductModels.AsNoTracking() on new { card.TenantId, Id = card.FamilyId } equals new { model.TenantId, Id = (Guid?)model.Id }
                                       where card.TenantId == tenantId && chunk.Contains(card.Id)
                                       select new { card.Id, model.Desi }).ToListAsync(cancellationToken))
                desiOfCard[row.Id] = row.Desi;
        return desiOfCard;
    }

    // The effective cards of the given ids, for a writer that holds tracked rows (keyed by card id).
    public static async Task<Dictionary<Guid, CatalogCard>> CardsAsync(AppDbContext db, Guid tenantId, IEnumerable<Guid> productIds, CancellationToken cancellationToken)
    {
        var result = new Dictionary<Guid, CatalogCard>();
        foreach (var chunk in productIds.Distinct().Chunk(1000))
            foreach (var card in await Products(db).Where(x => x.TenantId == tenantId && chunk.Contains(x.Id)).ToListAsync(cancellationToken))
                result[card.Id] = card;
        return result;
    }

    // The model VAT rate of the given variants (null: the model holds none), for the profit estimates.
    public static async Task<Dictionary<Guid, decimal?>> VatRatesOfVariantsAsync(AppDbContext db, Guid tenantId, IReadOnlyCollection<Guid> variantIds, CancellationToken cancellationToken) =>
        await (from variant in db.ProductVariants.AsNoTracking()
               join card in Products(db) on new { variant.TenantId, Id = variant.ProductId } equals new { card.TenantId, card.Id }
               where variant.TenantId == tenantId && variantIds.Contains(variant.Id)
               select new { variant.Id, card.VatRate }).ToDictionaryAsync(x => x.Id, x => x.VatRate, cancellationToken);

    // The effective desi of the given variants (their model's, else their own), for a writer that holds tracked rows.
    public static async Task<Dictionary<Guid, decimal?>> DesiOfAsync(AppDbContext db, Guid tenantId, IEnumerable<Guid> variantIds, CancellationToken cancellationToken)
    {
        var result = new Dictionary<Guid, decimal?>();
        foreach (var chunk in variantIds.Distinct().Chunk(1000))
            foreach (var row in await Variants(db).Where(x => x.TenantId == tenantId && chunk.Contains(x.Id)).Select(x => new { x.Id, x.Desi }).ToListAsync(cancellationToken))
                result[row.Id] = row.Desi;
        return result;
    }

    // KATALOG-14 phase D5b: the model code a card's marketplace payloads carry (Trendyol productMainId, Hepsiburada
    // VaryantGroupID, n11 productMainId, Pazarama groupCode, PTT AVM's parent barcode, Shopify's family): its model's, the
    // one place the code lives. The variants' codes (the copies every writer keeps equal to it) are the answer when the
    // card has no coded model, or when a copy holds another key (a mix the composers refuse as before).
    public static async Task<List<string?>> CardModelCodesAsync(AppDbContext db, Guid tenantId, Guid productId, IEnumerable<string?> variantCodes, CancellationToken cancellationToken, PublicationSharedReads? shared = null)
    {
        var copies = variantCodes.Select(code => code?.Trim()).Distinct(StringComparer.Ordinal).ToList();
        var model = await (from product in db.Products.AsNoTracking()
                           join record in db.ProductModels.AsNoTracking() on product.FamilyId equals record.Id
                           where product.TenantId == tenantId && product.Id == productId
                           select new { record.ModelCode, record.ModelCodeKey }).FirstOrDefaultAsync(shared, cancellationToken);
        if (model is null || string.IsNullOrWhiteSpace(model.ModelCode) || copies.Count == 0
            || copies.Any(code => Application.ProductFamilyKeyPolicy.ModelCodeKey(code) != model.ModelCodeKey))
            return copies;
        return [model.ModelCode.Trim()];
    }
}
