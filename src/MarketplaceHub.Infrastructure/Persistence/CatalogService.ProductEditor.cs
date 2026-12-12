using System.Data;
using System.Data.Common;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed partial class CatalogService
{
    internal const string WarrantyClearConflictMessage = "Garanti süresi aynı kayıtta hem girilip hem boşaltılamaz.";

    // Garanti Süresi after an editor save (owner, 15 Nov 2026: 0 and empty differ): the value sent, 0 included; empty on
    // an explicit ClearWarrantyMonths (a draft saved with the field emptied); else the card's own.
    private static int? WarrantyAfterSave(UpdateProductCommand command, int? current) =>
        command.WarrantyMonths ?? (command.ClearWarrantyMonths ? null : current);

    public async Task<ServiceResult<ProductView>> CreateProductAsync(Guid tenantId, CreateProductCommand command, CancellationToken cancellationToken, Guid? actorUserId = null, string? correlationId = null)
    {
        if (command.DefaultListPrice is < 0 || command.DefaultSalePrice is < 0) return CatalogResults.Invalid<ProductView>("prices", "Fiyat negatif olamaz.");
        if (command.WarrantyMonths is < 0 or > 240) return CatalogResults.Invalid<ProductView>("warrantyMonths", "Garanti süresi 0-240 ay arasında olmalıdır.");
        if (command.DeliveryDays is { } deliveryDays && !ProductDeliveryDays.IsValid(deliveryDays)) return CatalogResults.Invalid<ProductView>("deliveryDays", ProductDeliveryDays.InvalidMessage);
        // Taslak Olarak Kaydet: the card is kept before it is complete, so what a marketplace needs (KDV, the category's
        // required attributes) may still be missing. Malformed values, the stock codes and their uniqueness are checked as always.
        if (!CatalogText.TryParseEditorStatus(command.Status, out var requestedStatus)) return CatalogResults.Invalid<ProductView>("status", CatalogText.StatusInvalidMessage);
        var draft = requestedStatus == ProductStatus.Draft;
        // KDV Oranı and KDV Dahil mi are required on a new card: a marketplace offer starts from them, never from a guess.
        if (command.VatRate is null && !draft) return CatalogResults.Invalid<ProductView>("vatRate", VatRateRequired);
        if (command.VatRate is not null && string.IsNullOrWhiteSpace(command.VatInclusion)) return CatalogResults.Invalid<ProductView>("vatInclusion", VatInclusionRequired);
        if (ValidateProductVat(command.VatRate, command.VatInclusion) is { } vatError) return CatalogResults.Invalid<ProductView>(vatError.Field, vatError.Message);
        if (command.TrendyolWebColorValueId is Guid webColorValueId && webColorValueId != Guid.Empty && !await db.AttributeValues.AnyAsync(x => x.TenantId == tenantId && x.Id == webColorValueId && x.IsActive, cancellationToken)) return CatalogResults.Invalid<ProductView>("trendyolWebColorValueId", "Trendyol Web Color değeri bulunamadı.");
        if (command.DefaultListPrice is decimal listPrice && command.DefaultSalePrice is decimal salePrice && listPrice < salePrice) return CatalogResults.Invalid<ProductView>("prices", "Liste fiyatı satış fiyatından küçük olamaz.");
        if (command.Variants.Any(variant => variant.DefaultListPrice is < 0 || variant.DefaultSalePrice is < 0)) return CatalogResults.Invalid<ProductView>("variants", "Varyant fiyatı negatif olamaz.");
        if (command.Variants.Any(variant => variant.DefaultListPrice is decimal variantList && variant.DefaultSalePrice is decimal variantSale && variantList < variantSale)) return CatalogResults.Invalid<ProductView>("variants", "Varyant liste fiyatı satış fiyatından küçük olamaz.");
        var validation = await ValidateProductReferencesAsync(tenantId, command.Title, command.CategoryId, command.BrandId, cancellationToken);
        if (validation is not null) return ServiceResult<ProductView>.Fail(validation.Code, validation.Message, validation.Status, validation.FieldErrors);
        if (command.Variants.Count == 0) return CatalogResults.Invalid<ProductView>("variants", "Ürün en az bir satış varyantı ister.");
        if (command.Variants.Count > 1000) return CatalogResults.Invalid<ProductView>("variants", "Tek ürün kaydında en fazla 1000 varyant oluşturulabilir.");
        if (command.Variants.Any(variant => !OpeningStockValid(variant.OnHand))) return CatalogResults.Invalid<ProductView>("stock", OpeningStockInvalid);
        if (command.Variants.Any(variant => variant.Desi is > ProductDesi.Maximum)) return CatalogResults.Invalid<ProductView>(ProductRequiredFields.Desi, ProductDesi.TooLargeMessage);
        // A card created on sale or closed carries every required field (ProductRequiredFields); an incomplete one is kept
        // only as a draft (Taslak Olarak Kaydet, or the editor's Ürünü Oluştur turning it into one).
        if (requestedStatus is ProductStatus.Active or ProductStatus.Archived
            && ProductRequiredFields.Missing(new ProductRequiredFields.Card(command.Title, command.BrandId, command.CategoryId, command.WarrantyMonths is not null, command.DeliveryDays is not null,
                command.DefaultListPrice, command.DefaultSalePrice, [.. command.Variants.Select(variant => new ProductRequiredFields.Row(variant.Sku, variant.Barcode, variant.ModelCode, variant.Desi, variant.DefaultListPrice, variant.DefaultSalePrice))])) is { Count: > 0 } createGaps)
            return ProductRequiredFields.Refusal<ProductView>(createGaps);

        var globalAssignments = command.Attributes ?? [];
        var createAttributes = await AttributeLookupAsync(tenantId, globalAssignments.Concat(command.Variants.SelectMany(variant => variant.Attributes ?? [])), cancellationToken);
        var globalAttributeValidation = await ValidateAttributeValuesAsync(tenantId, globalAssignments, cancellationToken, createAttributes);
        if (globalAttributeValidation is not null) return ServiceResult<ProductView>.Fail(globalAttributeValidation.Code, globalAttributeValidation.Message, globalAttributeValidation.Status, globalAttributeValidation.FieldErrors);
        foreach (var variant in command.Variants)
        {
            var variantAttributeValidation = await ValidateAttributeValuesAsync(tenantId, variant.Attributes ?? [], cancellationToken, createAttributes);
            if (variantAttributeValidation is not null) return ServiceResult<ProductView>.Fail(variantAttributeValidation.Code, variantAttributeValidation.Message, variantAttributeValidation.Status, variantAttributeValidation.FieldErrors);
        }
        var optionValidation = await ValidateVariantOptionsAsync(tenantId, command.CategoryId, command.Variants, cancellationToken);
        if (optionValidation is not null) return ServiceResult<ProductView>.Fail(optionValidation.Code, optionValidation.Message, optionValidation.Status, optionValidation.FieldErrors);
        if (command.CategoryId is Guid categoryId && !draft)
        {
            var requiredAttributeIds = await db.CategoryAttributeRequirements.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.CategoryId == categoryId && (x.IsPanelScoped || x.Role == "OPTION") && x.IsRequired)
                .Select(x => x.AttributeId)
                .ToListAsync(cancellationToken);
            var globalIds = globalAssignments.Select(x => x.AttributeId).ToHashSet();
            for (var index = 0; index < command.Variants.Count; index++)
            {
                var supplied = globalIds.Concat((command.Variants[index].Attributes ?? []).Select(x => x.AttributeId)).ToHashSet();
                if (requiredAttributeIds.Any(id => !supplied.Contains(id)))
                    return ServiceResult<ProductView>.Fail("REQUIRED_ATTRIBUTE_MISSING", $"{index + 1}. varyant için kategori zorunlu özellikleri eksik.", 422, new Dictionary<string, string[]> { ["variants"] = [$"{index + 1}. varyant için tüm zorunlu özellikleri seçin."] });
            }
        }

        // KATALOG-1: the model code is the model's, one value on every row of the card.
        if (MixedModelCodes<ProductView>(command.Variants.Select(x => x.ModelCode)) is { } createMixed) return createMixed;
        // A model code belongs to one product: a new card (a draft too) may not take one the catalog already holds. Checked
        // before the stock codes, which the editor generates from the model code and would clash first.
        if (await ModelCodeOwnership.FindAsync(db, tenantId, command.BrandId, command.Variants.Select(x => x.ModelCode), cancellationToken) is { } modelCodeHolder)
        {
            var modelCodeMessage = ModelCodeUniquenessPolicy.Message(modelCodeHolder.Title);
            return ServiceResult<ProductView>.Fail(ModelCodeUniquenessPolicy.ConflictCode, modelCodeMessage, 409, new Dictionary<string, string[]> { [ModelCodeUniquenessPolicy.Field] = [modelCodeMessage] });
        }
        var normalizedSkus = command.Variants.Select(x => CatalogText.Normalize(x.Sku)).ToArray();
        if (normalizedSkus.Any(string.IsNullOrWhiteSpace) || normalizedSkus.Distinct().Count() != normalizedSkus.Length) return CatalogResults.Invalid<ProductView>("variants", "SKU boş veya tekrarlı olamaz.");
        var createSkuClashes = await VariantCodeAvailability.FindAsync(db, db.ProductVariants.Where(x => x.TenantId == tenantId), [.. command.Variants.Select(x => x.Sku)], [], cancellationToken);
        if (createSkuClashes.Count > 0) return CatalogResults.CodeConflict<ProductView>("SKU_CONFLICT_REVIEW_REQUIRED", "Stok kodu başka bir üründe kullanılıyor", createSkuClashes);
        var normalizedBarcodes = command.Variants.Select(x => CatalogText.NormalizeBarcode(x.Barcode)).OfType<string>().ToArray();
        if (normalizedBarcodes.Distinct().Count() != normalizedBarcodes.Length) return CatalogResults.Conflict<ProductView>("BARCODE_CONFLICT_REVIEW_REQUIRED", "Barkodlar ürün içinde benzersiz olmalıdır.");
        var createBarcodeClashes = await VariantCodeAvailability.FindAsync(db, db.ProductVariants.Where(x => x.TenantId == tenantId), [], [.. command.Variants.Select(x => x.Barcode).OfType<string>().Where(x => !string.IsNullOrWhiteSpace(x))], cancellationToken);
        if (createBarcodeClashes.Count > 0) return CatalogResults.CodeConflict<ProductView>("BARCODE_CONFLICT_REVIEW_REQUIRED", "Barkod başka bir üründe kullanılıyor", createBarcodeClashes);

        var now = timeProvider.GetUtcNow();
        var productStatus = requestedStatus ?? ProductStatus.Draft; var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenantId, Title = command.Title.Trim(), Description = command.Description.Trim(), BrandId = command.BrandId, CategoryId = command.CategoryId, DefaultListPrice = command.DefaultListPrice, DefaultSalePrice = command.DefaultSalePrice, WarrantyMonths = command.WarrantyMonths, DeliveryDays = command.DeliveryDays ?? ProductDeliveryDays.Default, TrendyolWebColorValueId = command.TrendyolWebColorValueId is Guid createWebColor && createWebColor != Guid.Empty ? createWebColor : null, VatRate = command.VatRate, VatInclusion = command.VatRate is null ? null : NormalizeVatInclusion(command.VatInclusion), Status = productStatus, CreatedAt = now, UpdatedAt = now };
        if (command.Variants.Any(variant => variant.CostPrice is < 0)) return CatalogResults.Invalid<ProductView>("variants", "Maliyet negatif olamaz.");
        var variants = command.Variants.Select((variant, index) => new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenantId, ProductId = product.Id, SortOrder = index, Sku = variant.Sku.Trim(), SkuNormalized = CatalogText.Normalize(variant.Sku), Barcode = CatalogText.NullTrim(variant.Barcode), BarcodeNormalized = CatalogText.NormalizeBarcode(variant.Barcode), ModelCode = CatalogText.NullTrim(variant.ModelCode), OptionSignature = CatalogText.Signature(variant.Options), Status = productStatus, Weight = PositiveOrNull(variant.Weight), Width = PositiveOrNull(variant.Width), Height = PositiveOrNull(variant.Height), Length = PositiveOrNull(variant.Length), Desi = PositiveOrNull(variant.Desi), CostPrice = PositiveOrNull(variant.CostPrice), DefaultListPrice = variant.DefaultListPrice, DefaultSalePrice = variant.DefaultSalePrice, CreatedAt = now, UpdatedAt = now }).ToList();
        db.Products.Add(product);
        db.ProductVariants.AddRange(variants);
        db.ProductAttributeAssignments.AddRange(globalAssignments.Select(x => Assignment(tenantId, product.Id, null, x)));
        for (var index = 0; index < variants.Count; index++) db.ProductAttributeAssignments.AddRange((command.Variants[index].Attributes ?? []).Select(x => Assignment(tenantId, product.Id, variants[index].Id, x)));
        await PersistVariantOptionsAsync(tenantId, product.Id, variants, command.Variants, cancellationToken);
        await EnsureMainInventoryAsync(tenantId, variants, command.Variants.Select(x => x.OnHand).ToList(), actorUserId,
            string.IsNullOrWhiteSpace(correlationId) ? Guid.NewGuid().ToString("N") : correlationId, now, cancellationToken);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception) when (SaveConflict<ProductView>(exception) is { } createConflict)
        {
            // KATALOG-5: a stock code or barcode another save took between the checks above and this one.
            db.ChangeTracker.Clear(); db.ForgetGivenModelFields();
            return createConflict;
        }
        return await GetProductAsync(tenantId, product.Id, cancellationToken);
    }

    public async Task<ServiceResult<ProductView>> GetProductAsync(Guid tenantId, Guid id, CancellationToken cancellationToken)
    {
        var product = await CatalogQueries.VisibleProducts(db, tenantId).SingleOrDefaultAsync(x => x.Id == id, cancellationToken); if (product is null) return CatalogResults.NotFound<ProductView>();
        var ownVariants = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && x.ProductId == id)
            .OrderBy(x => x.SortOrder).ThenBy(x => x.Id).ToListAsync(cancellationToken);
        var modelCode = ownVariants.Select(x => x.ModelCode).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x))?.Trim();
        var familyProductIds = await CatalogQueries.VisibleFamilyProductIdsAsync(db, tenantId, product.BrandId, modelCode, cancellationToken, product.FamilyId);
        if (!familyProductIds.Contains(id)) familyProductIds.Add(id);
        var familyProducts = await CatalogQueries.VisibleProducts(db, tenantId)
            .Where(x => familyProductIds.Contains(x.Id))
            .OrderBy(x => x.Id == id ? 0 : 1)
            .ThenBy(x => x.CreatedAt)
            .ToListAsync(cancellationToken);
        var familyVariants = await db.ProductVariants.AsNoTracking()
            .Where(x => x.TenantId == tenantId && familyProductIds.Contains(x.ProductId))
            .ToListAsync(cancellationToken);
        var familyViews = await _viewBuilder.BuildProductViewsAsync(tenantId, familyProducts, familyVariants, cancellationToken, id);
        var primaryView = familyViews.First(x => x.Id == id);
        var allVariants = familyViews.SelectMany(x => x.Variants).ToList();
        var allOptions = familyViews.SelectMany(x => x.Options ?? [])
            .GroupBy(x => x.Label, StringComparer.OrdinalIgnoreCase)
            .Select(group => new ProductOptionView(
                group.First().Id,
                group.First().Label,
                group.SelectMany(x => x.Values)
                    .GroupBy(value => value.Label, StringComparer.OrdinalIgnoreCase)
                    .Select(value => value.First())
                    .ToList()))
            .ToList();
        var familyMediaRows = await (from item in db.ProductMedia.AsNoTracking()
                                     join asset in db.FileAssets.AsNoTracking() on new { item.TenantId, item.FileAssetId } equals new { asset.TenantId, FileAssetId = asset.Id }
                                     where item.TenantId == tenantId && familyProductIds.Contains(item.ProductId) && item.Status == "ACTIVE" && asset.Status == "ACTIVE" && (asset.Classification == "PRODUCT_MEDIA_URL" || asset.Classification == "PRODUCT_MEDIA")
                                     orderby item.SortOrder, item.ProductId, item.Id
                                     select new { MediaId = item.Id, item.ProductId, item.VariantId, item.SortOrder, AssetId = asset.Id, asset.Classification, Url = asset.RelativePath }).ToListAsync(cancellationToken);
        var familyProductTitles = familyProducts.ToDictionary(item => item.Id, item => item.Title);
        var familyRows = familyMediaRows.Select(item => new CatalogFamilyMedia.Row(item.MediaId, item.ProductId, item.VariantId, item.SortOrder, CatalogMediaDisplay.Url(item.AssetId, item.Classification, item.Url))).ToList();
        // The family's cards oldest first, whichever colour row was opened: the strip and each card's pictures read the
        // same from every row of the model (owner, 11.11.2026).
        var familyCardOrder = familyProducts.OrderBy(item => item.CreatedAt).ThenBy(item => item.Id).Select(item => item.Id).ToList();
        var (familyMediaUrls, familyMediaItems) = CatalogFamilyMedia.Build(familyRows, familyProductTitles, familyCardOrder);
        var familyOrderedMediaUrls = CatalogFamilyMedia.OrderedUrls(familyRows);
        var familyChartUrls = familyViews.Select(view => view.SizeChartUrl).ToList();
        List<ProductView> familyCardViews = [.. familyCardOrder.Select(cardId => familyViews.First(view => view.Id == cardId))];
        List<ProductFamilySharedFields.CardFields> familyCardFields = [.. familyCardViews.Select(SharedFieldsOf)];
        // Temel Ürün Bilgileri are the model's, one value whichever colour row was opened (ProductFamilySharedFields).
        var openedColor = familyCardFields.First(card => card.ProductId == id).Color;
        // Model Kaydı Faz 2: the model record's values when the editor saved them after every card's last change (they are
        // then the cards' own values); the cards' majority otherwise.
        var today = await ProductModelLinks.SavedFieldsAsync(db, tenantId, product.FamilyId, familyProducts, openedColor, cancellationToken)
            ?? ProductFamilySharedFields.ModelValues(familyCardFields, openedColor);
        // KATALOG-14 phase C: from the model record where it holds the cards' one value; today's value otherwise.
        var model = await ProductModelValues.RecordFieldsAsync(db, tenantId, product.FamilyId, familyProducts, familyCardFields, openedColor, today, cancellationToken) ?? today;
        var modelAttributes = await SavedModelAttributesAsync(tenantId, product.FamilyId, familyProducts, primaryView, cancellationToken)
            ?? await ModelAttributesAsync(tenantId, familyCardViews, primaryView, cancellationToken);
        // Every card's size chart closes the strip, in the strip's own order: no chart stands among the colours' pictures,
        // and the opened card's is not singled out.
        IReadOnlyList<string> FamilyStripWithChartsLast(IReadOnlyList<string> urls) => SizeCharts.SizeChartPlacement.LastAll(urls, familyChartUrls);
        return ServiceResult<ProductView>.Ok(primaryView with
        {
            Title = model.Title,
            Description = model.Description,
            BrandId = model.BrandId,
            CategoryId = model.CategoryId,
            CategoryPath = familyCardViews.First(view => view.CategoryId == model.CategoryId).CategoryPath,
            VatRate = model.VatRate,
            VatInclusion = model.VatInclusion,
            WarrantyMonths = model.WarrantyMonths,
            DeliveryDays = model.DeliveryDays,
            Attributes = modelAttributes,
            Variants = allVariants,
            TotalStock = allVariants.Sum(x => x.OnHand),
            StartingPrice = CatalogPricePolicy.MinimumPositivePrice(familyViews.SelectMany(view => view.Variants.Select(variant => CatalogPricePolicy.EffectiveSalePrice(variant.SalePrice, variant.DefaultSalePrice, view.DefaultSalePrice)))),
            Options = allOptions,
            FamilyMediaUrls = FamilyStripWithChartsLast(familyMediaUrls),
            FamilyMediaItems = familyMediaItems,
            FamilyOrderedMediaUrls = familyViews.Any(view => view.HasCustomMediaOrder) ? FamilyStripWithChartsLast(familyOrderedMediaUrls) : null,
            FamilyProductIds = familyViews.Select(view => view.Id).ToList(),
            FamilyVersions = familyViews.ToDictionary(view => view.Id, view => view.Version),
            FamilyGalleries = CatalogFamilyMedia.Galleries(familyRows, familyCardOrder, familyViews.ToDictionary(view => view.Id, view => view.SizeChartUrl))
        });
    }

    // The model-row fields the editor names (command.FamilySharedFields: every one on each save, owner 14.11.2026) go to
    // every other colour card of the model (ProductFamilySharedFields), in the same transaction as the opened card; a card
    // already holding the value is not touched. A colour card's name keeps its own colour word; its colour attributes,
    // variants, prices and marketplace data stay its own.
    public const string FamilyChangedCode = "FAMILY_CHANGED";

    public const string FamilyChangedMessage = "Modelin başka bir rengi siz düzenlerken değişti; sayfayı yenileyip tekrar deneyin.";

    // KATALOG-14 D5 step C: the model fields an editor save gives a card (the card stores none of them).
    private sealed record EditorModelValues(string Description, Guid? CategoryId, decimal? VatRate, string? VatInclusion, int? WarrantyMonths, int? DeliveryDays);

    // Gives the card's model each of the given fields whose value differs from what the card shows today (its model's), as
    // a written card column did (ProductModelLinks.Capture, ModelMirror). True when one was given.
    private static bool EditorModelValuesDiffer(EditorModelValues current, EditorModelValues values, IReadOnlyCollection<string> fields, bool warranty) =>
        fields.Contains(ProductFamilySharedFields.Description) && current.Description != values.Description
        || fields.Contains(ProductFamilySharedFields.Category) && current.CategoryId != values.CategoryId
        || fields.Contains(ProductFamilySharedFields.Vat) && (current.VatRate, current.VatInclusion) != (values.VatRate, values.VatInclusion)
        || warranty && fields.Contains(ProductFamilySharedFields.Warranty) && current.WarrantyMonths != values.WarrantyMonths
        || fields.Contains(ProductFamilySharedFields.DeliveryDays) && current.DeliveryDays != values.DeliveryDays;

    private bool GiveEditorModelValues(Product card, EditorModelValues current, EditorModelValues values, IReadOnlyCollection<string> fields, bool warranty = true)
    {
        var given = false;
        if (fields.Contains(ProductFamilySharedFields.Description) && current.Description != values.Description) { db.GiveModelDescription(card, values.Description); given = true; }
        if (fields.Contains(ProductFamilySharedFields.Category) && current.CategoryId != values.CategoryId) { db.GiveModelCategory(card, values.CategoryId); given = true; }
        if (fields.Contains(ProductFamilySharedFields.Vat) && (current.VatRate, current.VatInclusion) != (values.VatRate, values.VatInclusion)) { db.GiveModelVat(card, values.VatRate, values.VatInclusion); given = true; }
        if (warranty && fields.Contains(ProductFamilySharedFields.Warranty) && current.WarrantyMonths != values.WarrantyMonths) { db.GiveModelWarranty(card, values.WarrantyMonths); given = true; }
        if (fields.Contains(ProductFamilySharedFields.DeliveryDays) && current.DeliveryDays != values.DeliveryDays) { db.GiveModelDeliveryDays(card, values.DeliveryDays); given = true; }
        return given;
    }

    private static EditorModelValues EditorValuesOf(CatalogCard card) => new(card.Description, card.CategoryId, card.VatRate, card.VatInclusion, card.WarrantyMonths, card.DeliveryDays);

    // False: a colour card changed since the editor read it (FAMILY_CHANGED); nothing of the family was written.
    private async Task<bool> ApplyFamilySharedFieldsAsync(Guid tenantId, Product opened, EditorModelValues openedValues, UpdateProductCommand command, IReadOnlyCollection<Guid> familyProductIds, CancellationToken cancellationToken)
    {
        var fields = (command.FamilySharedFields ?? []).Where(ProductFamilySharedFields.IsKnown).ToHashSet(StringComparer.Ordinal);
        if (fields.Count == 0) return true;
        var siblingIds = familyProductIds.Where(productId => productId != opened.Id).ToArray();
        var siblings = await db.Products.Where(x => x.TenantId == tenantId && siblingIds.Contains(x.Id)).ToListAsync(cancellationToken);
        // What each sibling shows today (its model's values, EffectiveCatalog): a field is given only where it differs.
        var siblingValues = (await EffectiveCatalog.CardsAsync(db, tenantId, siblingIds, cancellationToken)).ToDictionary(x => x.Key, x => EditorValuesOf(x.Value));
        var signatures = await db.ProductVariants.AsNoTracking()
            .Where(x => x.TenantId == tenantId && (siblingIds.Contains(x.ProductId) || x.ProductId == opened.Id))
            .OrderBy(x => x.SortOrder).ThenBy(x => x.Id)
            .Select(x => new { x.ProductId, x.OptionSignature }).ToListAsync(cancellationToken);
        string? ColorOf(Guid productId) => signatures.Where(x => x.ProductId == productId).Select(x => ProductFamilyColorOrder.ColorOf(x.OptionSignature)).FirstOrDefault(color => !string.IsNullOrWhiteSpace(color));
        var openedColor = ColorOf(opened.Id);

        var sharedAttributes = fields.Contains(ProductFamilySharedFields.Attributes) && command.Attributes is not null;
        var siblingAssignments = sharedAttributes
            ? await db.ProductAttributeAssignments.Where(x => x.TenantId == tenantId && siblingIds.Contains(x.ProductId) && x.VariantId == null).ToListAsync(cancellationToken)
            : [];
        var attributeIds = sharedAttributes ? command.Attributes!.Select(x => x.AttributeId).Concat(siblingAssignments.Select(x => x.AttributeId)).Distinct().ToArray() : [];
        var colorAttributeIds = attributeIds.Length == 0
            ? []
            : (await db.AttributeDefinitions.AsNoTracking().Where(x => x.TenantId == tenantId && attributeIds.Contains(x.Id)).Select(x => new { x.Id, x.Name }).ToListAsync(cancellationToken))
                .Where(x => VariantOptionSignature.IsColorName(x.Name) || VariantOptionSignature.IsWebColorName(x.Name)).Select(x => x.Id).ToHashSet();
        var sharedValues = sharedAttributes ? command.Attributes!.Where(x => !colorAttributeIds.Contains(x.AttributeId)).ToList() : [];
        // The number as ModelAttributesAsync writes it: the database gives numeric(19,4) (5.0000), the editor 5.
        static string AttributeKey(Guid attributeId, Guid? valueId, string? text, decimal? number, bool? flag) => $"{attributeId:N}|{valueId:N}|{text?.Trim()}|{number?.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)}|{flag}";

        // Whether the save changes a shared field of this sibling; with write, it also writes it.
        bool Apply(Product sibling, bool write)
        {
            var changed = false;
            void Set<T>(string field, T current, T value, Action<T> writer)
            {
                if (!fields.Contains(field) || EqualityComparer<T>.Default.Equals(current, value)) return;
                if (write) writer(value);
                changed = true;
            }
            Set(ProductFamilySharedFields.Title, sibling.Title, ProductFamilySharedFields.TitleFor(command.Title, openedColor, ColorOf(sibling.Id)), value => sibling.Title = value);
            Set(ProductFamilySharedFields.Brand, sibling.BrandId, opened.BrandId, value => sibling.BrandId = value);
            // KATALOG-14 D5 step C: the model fields are given to the sibling's model (the sibling brings them, as its written
            // column did). An empty warranty (a draft saved with it emptied) reaches only a draft sibling: a colour on sale
            // or closed keeps its own, as it may never be left without one (review, 16 Nov 2026).
            var current = siblingValues.GetValueOrDefault(sibling.Id) ?? new EditorModelValues("", null, null, null, null, null);
            var warranty = openedValues.WarrantyMonths is not null || ProductDraftPolicy.IsDraft(sibling.Status);
            if (write ? GiveEditorModelValues(sibling, current, openedValues, fields, warranty) : EditorModelValuesDiffer(current, openedValues, fields, warranty))
                changed = true;
            if (sharedAttributes)
            {
                var currentAssignments = siblingAssignments.Where(x => x.ProductId == sibling.Id && !colorAttributeIds.Contains(x.AttributeId)).ToList();
                var currentKeys = currentAssignments.Select(x => AttributeKey(x.AttributeId, x.ValueId, x.TextValue, x.NumberValue, x.BooleanValue)).Order(StringComparer.Ordinal);
                var sharedKeys = sharedValues.Select(x => AttributeKey(x.AttributeId, x.ValueId, x.TextValue, x.NumberValue, x.BooleanValue)).Order(StringComparer.Ordinal);
                if (!currentKeys.SequenceEqual(sharedKeys, StringComparer.Ordinal))
                {
                    if (write)
                    {
                        db.ProductAttributeAssignments.RemoveRange(currentAssignments);
                        db.ProductAttributeAssignments.AddRange(sharedValues.Select(x => Assignment(tenantId, sibling.Id, null, x)));
                    }
                    changed = true;
                }
            }
            return changed;
        }

        // WEB-SAYFALAR-2: the editor sends the Version of every colour card as it read them. A card whose shared field
        // this save would change and that changed since (another save, an import) is not overwritten with values the
        // editor never saw: the whole save is refused (FAMILY_CHANGED) and nothing is written. A card the save leaves as
        // it is (only its stock or offers changed meanwhile, or it already holds the values) does not stop it. A card that
        // joined the model after the editor read it (absent from the versions) was never seen either: refused alike.
        if (command.LoadedFamilyVersions is { } loaded
            && siblings.Any(sibling => (!loaded.TryGetValue(sibling.Id, out var version) || version != sibling.Version) && Apply(sibling, write: false)))
            return false;

        var changedIds = new List<Guid>();
        foreach (var sibling in siblings)
        {
            if (!Apply(sibling, write: true)) continue;
            sibling.UpdatedAt = opened.UpdatedAt;
            sibling.BumpVersion();
            changedIds.Add(sibling.Id);
        }
        // A card of the same model code under another brand (KENE01) is not of this model: the save never re-brands it or
        // writes to it, even though every editor save names the brand (owner, 14 Nov 2026: such a code is only warned
        // about, PRODUCT_MODEL_AMBIGUOUS; he fixes it himself).
        if (changedIds.Count > 0) await CatalogLocalEdits.MarkLinksDirtyAsync(db, tenantId, changedIds, CatalogLocalEdits.ProductField, cancellationToken);
        return true;
    }

    // A colour card's model-row fields with its colour (its variants' Renk), for the model's shared fields.
    private static ProductFamilySharedFields.CardFields SharedFieldsOf(ProductView view) => new(
        view.Id,
        view.Variants.Select(variant => ProductFamilyColorOrder.ColorOf(variant.OptionSignature)).FirstOrDefault(color => !string.IsNullOrWhiteSpace(color)),
        view.Title, view.Description, view.BrandId, view.CategoryId, view.VatRate, view.VatInclusion, view.WarrantyMonths, view.DeliveryDays);

    // Faz 2: the model record's attributes (ProductModelLinks.SavedAttributesAsync) with the opened card's own colour
    // attributes, in the opened card's order; null when the record is not the cards' current set.
    private async Task<IReadOnlyList<ProductAttributeAssignmentView>?> SavedModelAttributesAsync(Guid tenantId, Guid? familyId, IReadOnlyCollection<CatalogCard> cards, ProductView opened, CancellationToken cancellationToken)
    {
        var own = opened.Attributes ?? [];
        var rows = await ProductModelLinks.SavedAttributesAsync(db, tenantId, familyId, cards, [.. own.Select(x => (x.AttributeId, x.ValueId, x.TextValue, x.NumberValue, x.BooleanValue))], cancellationToken);
        if (rows is null) return null;
        // The opened card holds the model's set (checked): its own rows are the model's plus its colour attributes.
        return own;
    }

    // The model's category attributes: the set most colour cards hold (on a tie the oldest card's), with the opened card's
    // own colour attributes (Renk, Web Color), which stay each card's.
    private async Task<IReadOnlyList<ProductAttributeAssignmentView>?> ModelAttributesAsync(Guid tenantId, IReadOnlyList<ProductView> cardsInOrder, ProductView opened, CancellationToken cancellationToken)
    {
        if (cardsInOrder.Count < 2) return opened.Attributes;
        var attributeIds = cardsInOrder.SelectMany(view => view.Attributes ?? []).Select(item => item.AttributeId).Distinct().ToArray();
        if (attributeIds.Length == 0) return opened.Attributes;
        var colorAttributeIds = (await db.AttributeDefinitions.AsNoTracking().Where(x => x.TenantId == tenantId && attributeIds.Contains(x.Id)).Select(x => new { x.Id, x.Name }).ToListAsync(cancellationToken))
            .Where(x => VariantOptionSignature.IsColorName(x.Name) || VariantOptionSignature.IsWebColorName(x.Name)).Select(x => x.Id).ToHashSet();
        static string Key(ProductAttributeAssignmentView item) => $"{item.AttributeId:N}|{item.ValueId:N}|{item.TextValue?.Trim()}|{item.NumberValue?.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)}|{item.BooleanValue}";
        var keys = cardsInOrder.Select(view => string.Join(";", (view.Attributes ?? []).Where(item => !colorAttributeIds.Contains(item.AttributeId)).Select(Key).Order(StringComparer.Ordinal))).ToList();
        var modelCard = cardsInOrder[ProductFamilySharedFields.ModelAttributeCard(keys)];
        if (modelCard.Id == opened.Id) return opened.Attributes;
        return [.. (modelCard.Attributes ?? []).Where(item => !colorAttributeIds.Contains(item.AttributeId))
            .Concat((opened.Attributes ?? []).Where(item => colorAttributeIds.Contains(item.AttributeId)))
            .OrderBy(item => item.SortOrder)];
    }

    public async Task<ServiceResult<ProductView>> UpdateProductAsync(Guid tenantId, Guid id, long expectedVersion, UpdateProductCommand command, CancellationToken cancellationToken, Guid? actorUserId = null, string? correlationId = null, bool mayDeleteLive = true)
    {
        var correlation = string.IsNullOrWhiteSpace(correlationId) ? Guid.NewGuid().ToString("N") : correlationId;
        var save = new ProductSave { TenantId = tenantId, Id = id, ExpectedVersion = expectedVersion, Command = command, ActorUserId = actorUserId, MayDeleteLive = mayDeleteLive, Correlation = correlation };
        if (await LoadProductToUpdate(save, cancellationToken) is { } notLoaded) return notLoaded;
        var product = save.Product;
        if (CheckCardFields(save) is { } cardRefused) return cardRefused;
        if (await CheckModelFieldsAndReferences(save, cancellationToken) is { } fieldsRefused) return fieldsRefused;
        if (CheckVariantFields(save) is { } rowsRefused) return rowsRefused;
        await LoadFamilyVariants(save, cancellationToken);
        var familyVariantProductIds = save.FamilyVariantProductIds;
        if (await CheckVariantDeletes(save, cancellationToken) is { } deleteRefused) return deleteRefused;
        await RemovePlaceholderRows(save, cancellationToken);
        if (await CheckRequiredFields(save, cancellationToken) is { } requiredRefused) return requiredRefused;
        if (CheckModelCodes(save) is { } codeRefused) return codeRefused;
        if (CheckCodesInSave(save) is { } duplicateRefused) return duplicateRefused;
        if (CheckVariantRows(save) is { } rowRefused) return rowRefused;
        if (save.VariantUpdates.Count > 0 && await ApplyVariantUpdates(save, cancellationToken) is { } updateRefused) return updateRefused;
        if (save.VariantsToCreate.Count > 0 && await CreateVariants(save, cancellationToken) is { } createRefused) return createRefused;
        await PlanFamilyStatus(save, cancellationToken);
        await using var variantPurgeTransaction = await BeginVariantPurgeTransaction(save, cancellationToken);
        if (await PurgeDeletedVariants(save, cancellationToken) is { } purgeRefused) return purgeRefused;
        WriteCard(save);
        var openedValues = save.OpenedValues;
        await ReplaceCardAttributes(save, cancellationToken);
        if (!await ApplyFamilySharedFieldsAsync(tenantId, product, openedValues, command, familyVariantProductIds, cancellationToken))
        {
            // Nothing is saved: the tracked changes and the given model fields are dropped and a started variant purge rolls
            // back on dispose.
            db.ChangeTracker.Clear(); db.ForgetGivenModelFields();
            return CatalogResults.Conflict<ProductView>(FamilyChangedCode, FamilyChangedMessage);
        }
        await MarkMarketplaceLinksDirtyAsync(tenantId, id, cancellationToken);
        await ProtectFamilyProducts(save, cancellationToken);
        var changedAt = save.ChangedAt;
        // Ürün Hareketleri: the information fields this save changed on the card, its model family and their variants.
        await ProductFieldChangeRecorder.RecordAsync(db, tenantId, ProductChangeSources.Editor, actorUserId, correlation, changedAt, cancellationToken);
        // KATALOG-5: a row another save changed meanwhile (the version check), a code another save took, or a serializable
        // conflict of the variant purge is the user's "changed meanwhile, try again", not a 500. Nothing is saved.
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            if (variantPurgeTransaction is not null) await variantPurgeTransaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear(); db.ForgetGivenModelFields();
            return CatalogResults.Precondition<ProductView>(product.Version);
        }
        catch (Exception exception) when (SaveConflict<ProductView>(exception) is { } updateConflict)
        {
            db.ChangeTracker.Clear(); db.ForgetGivenModelFields();
            return updateConflict;
        }
        await LinkSavedModelAsync(tenantId, id, familyVariantProductIds, command, cancellationToken);
        return await GetProductAsync(tenantId, id, cancellationToken);
    }

    // KATALOG-5: a save that lost a race the checks could not see: a unique code taken meanwhile (409, nothing saved) or a
    // serializable / deadlock conflict (409, try again). Anything else stays an error.
    internal static ServiceResult<T>? SaveConflict<T>(Exception exception)
    {
        // KATALOG-14 phase D5b: the save broke the model-code rule (another brand, a code another model holds); nothing of it stands.
        if (exception is ModelRuleException rule)
            return ServiceResult<T>.Fail(rule.Code, rule.Message, 409, new Dictionary<string, string[]> { [ModelCodeUniquenessPolicy.Field] = [rule.Message] });
        var postgres = exception as Npgsql.PostgresException ?? exception.InnerException as Npgsql.PostgresException;
        var sqlState = postgres?.SqlState;
        return sqlState switch
        {
            // VERITABANI-DAGITIM-10: the NULLS NOT DISTINCT uniques of attribute rows and picture places are hit only by a
            // second save of the same card at the same moment, not by a code another product holds.
            Npgsql.PostgresErrorCodes.UniqueViolation when exception is DbUpdateException && postgres?.TableName is "product_attribute_assignments" or "product_model_attributes" or "product_media" =>
                CatalogResults.Conflict<T>("SAVE_CONFLICT_RETRY", "Bu ürün aynı anda başka bir kayıtla değişti (öznitelik ya da görsel sırası); hiçbir değişiklik kaydedilmedi. Sayfayı yenileyip tekrar deneyin."),
            Npgsql.PostgresErrorCodes.UniqueViolation when exception is DbUpdateException =>
                CatalogResults.Conflict<T>("VARIANT_CODE_CONFLICT_REVIEW_REQUIRED", "Stok kodu veya barkod kayıt sırasında başka bir ürüne verildi; hiçbir değişiklik kaydedilmedi. Sayfayı yenileyip tekrar deneyin."),
            // Review (18 Nov 2026): a lock wait that ran out (55P03, ProductModelLinks.ModelLockTimeout: another save holds the
            // model's row) is the same race; the save's transaction is rolled back, nothing of it stands.
            _ when SerializableWriteRetry.IsLockConflict(exception) =>
                CatalogResults.Conflict<T>("SAVE_CONFLICT_RETRY", "Kayıt aynı anda başka bir işlemle çakıştı; hiçbir değişiklik kaydedilmedi. Tekrar deneyin."),
            _ => null
        };
    }

    public const string ModelCodeMixedCode = "MODEL_CODE_MIXED";

    public const string ModelCodeMixedMessage = "Bir modelin tüm satırları aynı model kodunu taşımalıdır.";

    // KATALOG-1: more than one model-code key among the given rows (blank codes left out) is refused.
    private static ServiceResult<T>? MixedModelCodes<T>(IEnumerable<string?> codes) =>
        codes.Select(ProductFamilyKeyPolicy.ModelCodeKey).OfType<string>().Distinct(StringComparer.Ordinal).Count() > 1
            ? ServiceResult<T>.Fail(ModelCodeMixedCode, ModelCodeMixedMessage, 422, new Dictionary<string, string[]> { [ModelCodeUniquenessPolicy.Field] = [ModelCodeMixedMessage] })
            : null;

    // Model Kaydı Faz 1: after an editor save the family's model link is checked again (a variant the save deleted by SQL
    // is not seen by AppDbContext), and the model takes the shared fields the save wrote to every card (write-through).
    // The save itself already stands: a failure here only leaves the link or the model's fields for the next save.
    private async Task LinkSavedModelAsync(Guid tenantId, Guid productId, IReadOnlyCollection<Guid> familyProductIds, UpdateProductCommand command, CancellationToken cancellationToken)
    {
        try
        {
            var now = timeProvider.GetUtcNow();
            var keys = await ProductModelLinks.KeysOfProductsAsync(db, tenantId, [.. familyProductIds.Append(productId).Distinct()], cancellationToken);
            await ProductModelLinks.ReconcileAsync(db, tenantId, keys, now, cancellationToken);
            if (!(command.FamilySharedFields ?? []).Any(ProductFamilySharedFields.IsKnown)) return;
            try { await ProductModelLinks.WriteFieldsAsync(db, tenantId, productId, command.ClearWarrantyMonths && command.WarrantyMonths is null, now, cancellationToken); }
            catch (Exception exception) when (exception is DbException or InvalidOperationException) { await ProductModelLinks.RecordLinkFailureAsync(db, tenantId, exception, timeProvider.GetUtcNow()); }
            if ((command.FamilySharedFields ?? []).Contains(ProductFamilySharedFields.Attributes, StringComparer.Ordinal) && command.Attributes is not null)
                await ProductModelLinks.WriteAttributesAsync(db, tenantId, productId, now, cancellationToken);
        }
        // KATALOG-6: the failure is recorded as a PRODUCT_MODEL_LINK_FAILED issue instead of vanishing.
        catch (Exception exception) when (exception is DbException or InvalidOperationException) { await ProductModelLinks.RecordLinkFailureAsync(db, tenantId, exception, timeProvider.GetUtcNow()); }
    }

    // The panel's own price of one variant (the editor's Liste/Satış Fiyatı). It is what a new marketplace offer starts
    // from (bulk publish) and what the list shows where no marketplace price exists; no channel offer changes and nothing
    // is queued for a marketplace. A card with a single variant keeps its card price equal, as the editor shows that one.
    // The product version moves too, so an editor opened before this change cannot save the old price over it.
    public async Task<ServiceResult<VariantDefaultPricesView>> UpdateVariantDefaultPricesAsync(Guid tenantId, Guid userId, Guid variantId, long expectedVersion, UpdateVariantDefaultPricesCommand command, string correlationId, CancellationToken cancellationToken)
    {
        if (command.SalePrice <= 0) return CatalogResults.Invalid<VariantDefaultPricesView>("salePrice", "Satış fiyatı sıfırdan büyük olmalıdır.");
        if (command.ListPrice < command.SalePrice) return CatalogResults.Invalid<VariantDefaultPricesView>("listPrice", "Liste fiyatı satış fiyatından küçük olamaz.");
        if (command.ListPrice > MaxDefaultPrice) return CatalogResults.Invalid<VariantDefaultPricesView>("listPrice", "Fiyat çok büyük.");
        if (decimal.Round(command.ListPrice, 2) != command.ListPrice || decimal.Round(command.SalePrice, 2) != command.SalePrice) return CatalogResults.Invalid<VariantDefaultPricesView>("prices", "Fiyat en fazla iki ondalık basamak içerebilir.");
        var variant = await db.ProductVariants.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == variantId, cancellationToken);
        if (variant is null) return CatalogResults.NotFound<VariantDefaultPricesView>();
        if (variant.Version != expectedVersion) return CatalogResults.Precondition<VariantDefaultPricesView>(variant.Version);
        var product = await db.Products.SingleAsync(x => x.TenantId == tenantId && x.Id == variant.ProductId, cancellationToken);
        var previous = (variant.DefaultListPrice, variant.DefaultSalePrice);
        if (previous == (command.ListPrice, command.SalePrice)) return ServiceResult<VariantDefaultPricesView>.Ok(new(variant.Id, variant.ProductId, variant.DefaultListPrice, variant.DefaultSalePrice, variant.Version, product.Version));
        var now = timeProvider.GetUtcNow();
        variant.DefaultListPrice = command.ListPrice; variant.DefaultSalePrice = command.SalePrice; variant.UpdatedAt = now; variant.BumpVersion();
        var singleVariant = !await db.ProductVariants.AnyAsync(x => x.TenantId == tenantId && x.ProductId == product.Id && x.Id != variant.Id, cancellationToken);
        if (singleVariant) { product.DefaultListPrice = command.ListPrice; product.DefaultSalePrice = command.SalePrice; }
        product.UpdatedAt = now; product.BumpVersion();
        static string Money(decimal? value) => value is decimal amount ? amount.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) : "-";
        var reason = string.IsNullOrWhiteSpace(command.Reason) ? "Panel ana fiyatı" : command.Reason.Trim();
        if (reason.Length > 160) reason = reason[..160];
        var source = reason == ProductActivityPolicy.BulkPriceReason ? ProductChangeSources.BulkEdit : ProductChangeSources.PriceEdit;
        if (ProductChangeLog.DefaultPrice(tenantId, variant.ProductId, variant.Id, previous, (command.ListPrice, command.SalePrice), source, userId, correlationId, now, reason) is { } priceChange)
            db.ProductChangeEntries.Add(priceChange);
        db.AuditLogs.Add(new AuditLog { TenantId = tenantId, ActorUserId = userId, Action = "VARIANT_DEFAULT_PRICE_CHANGED", TargetType = "ProductVariant", TargetId = variant.Id.ToString("D"), Reason = CatalogText.Truncate($"{reason}: {variant.Sku} liste {Money(previous.DefaultListPrice)} → {Money(command.ListPrice)}, satış {Money(previous.DefaultSalePrice)} → {Money(command.SalePrice)}", 512), CorrelationId = correlationId, CreatedAt = now });
        try { await db.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear(); db.ForgetGivenModelFields();
            var current = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == variantId).Select(x => x.Version).SingleOrDefaultAsync(cancellationToken);
            return CatalogResults.Precondition<VariantDefaultPricesView>(current);
        }
        return ServiceResult<VariantDefaultPricesView>.Ok(new(variant.Id, variant.ProductId, variant.DefaultListPrice, variant.DefaultSalePrice, variant.Version, product.Version));
    }

    private const decimal MaxDefaultPrice = 100_000_000m;

    private Task MarkMarketplaceLinksDirtyAsync(Guid tenantId, Guid productId, CancellationToken cancellationToken) =>
        CatalogLocalEdits.MarkLinksDirtyAsync(db, tenantId, [productId], CatalogLocalEdits.ProductField, cancellationToken);

    public async Task<ServiceResult<ListingProfileView>> GetListingProfileAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken)
    {
        var profile = await db.ChannelListingProfiles.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ProductId == productId && x.ConnectionId == connectionId, cancellationToken); return profile is null ? CatalogResults.NotFound<ListingProfileView>() : ServiceResult<ListingProfileView>.Ok(MapProfile(profile));
    }

    public async Task<ServiceResult<ListingProfileView>> UpsertListingProfileAsync(Guid tenantId, Guid productId, Guid connectionId, long? expectedVersion, UpsertListingProfileCommand command, CancellationToken cancellationToken)
    {
        if (!await db.Products.AnyAsync(x => x.TenantId == tenantId && x.Id == productId, cancellationToken) || !await db.PlatformConnections.AnyAsync(x => x.TenantId == tenantId && x.Id == connectionId, cancellationToken)) return CatalogResults.NotFound<ListingProfileView>();
        var profile = await db.ChannelListingProfiles.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ProductId == productId && x.ConnectionId == connectionId, cancellationToken);
        if (profile is null)
        {
            if (expectedVersion is not null) return CatalogResults.NotFound<ListingProfileView>(); profile = new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = tenantId, ProductId = productId, ConnectionId = connectionId, DesiredStatus = "DRAFT", ActualStatus = "UNKNOWN" }; db.ChannelListingProfiles.Add(profile);
        }
        else if (expectedVersion is null || profile.Version != expectedVersion) return expectedVersion is null ? ServiceResult<ListingProfileView>.Fail("PRECONDITION_REQUIRED", "Kaydın sürümü gönderilmedi; sayfayı yenileyip yeniden deneyin.", 428) : CatalogResults.Precondition<ListingProfileView>(profile.Version);
        profile.TitleOverride = CatalogText.NullTrim(command.TitleOverride); profile.DescriptionOverride = CatalogText.NullTrim(command.DescriptionOverride); profile.ExternalCategoryId = CatalogText.NullTrim(command.ExternalCategoryId); profile.ExternalBrandId = CatalogText.NullTrim(command.ExternalBrandId); profile.DeliveryTimeDays = command.DeliveryTimeDays; profile.Enabled = command.Enabled; if (expectedVersion is not null) profile.BumpVersion(); await db.SaveChangesAsync(cancellationToken); return ServiceResult<ListingProfileView>.Ok(MapProfile(profile));
    }
}
