using System.Data;
using System.Data.Common;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using static MarketplaceHub.Infrastructure.Persistence.ProductEditorRules;

namespace MarketplaceHub.Infrastructure.Persistence;

// The product editor's save side (K8, 13 Dec 2026): a new card (CreateProductAsync), the editor's save (UpdateProductAsync)
// with its checks and the model fields it gives every colour card, the quick price edit and the listing profile.
// The product editor's save (UpdateProductAsync), split on 9 Dec 2026 into named steps over a ProductSave state. Statements, their order,
// saves, version bumps, locks, transactions, messages and codes are those of the one method it was; only the place of each changed.
// DI builds one a scope (AddCatalogClasses) over the scope's DbContext, clock and product delete service; a save answers with the card's
// editor view read by ProductEditorReadService.
internal sealed class ProductEditorSaveService(AppDbContext db, TimeProvider timeProvider, ProductDeleteService deletes, ProductEditorReadService reads)
{
    private readonly ProductDeleteService _deletes = deletes;
    private readonly ProductEditorReadService _reads = reads;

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
        if (command.TrendyolWebColorValueId is Guid webColorValueId && webColorValueId != Guid.Empty
            && !await db.AttributeValues.AnyAsync(x => x.TenantId == tenantId && x.Id == webColorValueId && x.IsActive, cancellationToken))
            return CatalogResults.Invalid<ProductView>("trendyolWebColorValueId", "Trendyol Web Color değeri bulunamadı.");
        if (command.DefaultListPrice is decimal listPrice && command.DefaultSalePrice is decimal salePrice && listPrice < salePrice) return CatalogResults.Invalid<ProductView>("prices", "Liste fiyatı satış fiyatından küçük olamaz.");
        if (command.Variants.Any(variant => variant.DefaultListPrice is < 0 || variant.DefaultSalePrice is < 0)) return CatalogResults.Invalid<ProductView>("variants", "Varyant fiyatı negatif olamaz.");
        if (command.Variants.Any(variant => variant.DefaultListPrice is decimal variantList && variant.DefaultSalePrice is decimal variantSale && variantList < variantSale))
            return CatalogResults.Invalid<ProductView>("variants", "Varyant liste fiyatı satış fiyatından küçük olamaz.");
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
                command.DefaultListPrice, command.DefaultSalePrice, [.. command.Variants.Select(variant => new ProductRequiredFields.Row(variant.Sku, variant.Barcode, variant.ModelCode,
                    variant.Desi, variant.DefaultListPrice, variant.DefaultSalePrice))])) is { Count: > 0 } createGaps)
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
                    return ServiceResult<ProductView>.Fail("REQUIRED_ATTRIBUTE_MISSING", $"{index + 1}. varyant için kategori zorunlu özellikleri eksik.", 422,
                        new Dictionary<string, string[]> { ["variants"] = [$"{index + 1}. varyant için tüm zorunlu özellikleri seçin."] });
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
        var createBarcodeClashes = await VariantCodeAvailability.FindAsync(db, db.ProductVariants.Where(x => x.TenantId == tenantId), [],
            [.. command.Variants.Select(x => x.Barcode).OfType<string>().Where(x => !string.IsNullOrWhiteSpace(x))], cancellationToken);
        if (createBarcodeClashes.Count > 0) return CatalogResults.CodeConflict<ProductView>("BARCODE_CONFLICT_REVIEW_REQUIRED", "Barkod başka bir üründe kullanılıyor", createBarcodeClashes);

        var now = timeProvider.GetUtcNow();
        var productStatus = requestedStatus ?? ProductStatus.Draft;
        var product = new Product
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            Title = command.Title.Trim(),
            Description = command.Description.Trim(),
            BrandId = command.BrandId,
            CategoryId = command.CategoryId,
            DefaultListPrice = command.DefaultListPrice,
            DefaultSalePrice = command.DefaultSalePrice,
            WarrantyMonths = command.WarrantyMonths,
            DeliveryDays = command.DeliveryDays ?? ProductDeliveryDays.Default,
            TrendyolWebColorValueId = command.TrendyolWebColorValueId is Guid createWebColor && createWebColor != Guid.Empty ? createWebColor : null,
            VatRate = command.VatRate,
            VatInclusion = command.VatRate is null ? null : NormalizeVatInclusion(command.VatInclusion),
            Status = productStatus,
            CreatedAt = now,
            UpdatedAt = now
        };
        if (command.Variants.Any(variant => variant.CostPrice is < 0)) return CatalogResults.Invalid<ProductView>("variants", "Maliyet negatif olamaz.");
        var variants = command.Variants.Select((variant, index) => new ProductVariant
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ProductId = product.Id,
            SortOrder = index,
            Sku = variant.Sku.Trim(),
            SkuNormalized = CatalogText.Normalize(variant.Sku),
            Barcode = CatalogText.NullTrim(variant.Barcode),
            BarcodeNormalized = CatalogText.NormalizeBarcode(variant.Barcode),
            ModelCode = CatalogText.NullTrim(variant.ModelCode),
            OptionSignature = CatalogText.Signature(variant.Options),
            Status = productStatus,
            Weight = PositiveOrNull(variant.Weight),
            Width = PositiveOrNull(variant.Width),
            Height = PositiveOrNull(variant.Height),
            Length = PositiveOrNull(variant.Length),
            Desi = PositiveOrNull(variant.Desi),
            CostPrice = PositiveOrNull(variant.CostPrice),
            DefaultListPrice = variant.DefaultListPrice,
            DefaultSalePrice = variant.DefaultSalePrice,
            CreatedAt = now,
            UpdatedAt = now
        }).ToList();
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
        return await _reads.GetProductAsync(tenantId, product.Id, cancellationToken);
    }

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

    public async Task<ServiceResult<ProductView>> UpdateProductAsync(Guid tenantId, Guid id, long expectedVersion, UpdateProductCommand command, CancellationToken cancellationToken,
        Guid? actorUserId = null, string? correlationId = null, bool mayDeleteLive = true)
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
            if (variantPurgeTransaction is not null) { await variantPurgeTransaction.CommitAsync(cancellationToken); CatalogListGenerations.Bump(tenantId); }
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
        return await _reads.GetProductAsync(tenantId, id, cancellationToken);
    }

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
            try { await ProductModelSavedValues.WriteFieldsAsync(db, tenantId, productId, command.ClearWarrantyMonths && command.WarrantyMonths is null, now, cancellationToken); }
            catch (Exception exception) when (exception is DbException or InvalidOperationException) { await ProductModelLinks.RecordLinkFailureAsync(db, tenantId, exception, timeProvider.GetUtcNow()); }
            if ((command.FamilySharedFields ?? []).Contains(ProductFamilySharedFields.Attributes, StringComparer.Ordinal) && command.Attributes is not null)
                await ProductModelSavedValues.WriteAttributesAsync(db, tenantId, productId, now, cancellationToken);
        }
        // KATALOG-6: the failure is recorded as a PRODUCT_MODEL_LINK_FAILED issue instead of vanishing.
        catch (Exception exception) when (exception is DbException or InvalidOperationException) { await ProductModelLinks.RecordLinkFailureAsync(db, tenantId, exception, timeProvider.GetUtcNow()); }
    }

    // The panel's own price of one variant (the editor's Liste/Satış Fiyatı). It is what a new marketplace offer starts
    // from (bulk publish) and what the list shows where no marketplace price exists; no channel offer changes and nothing
    // is queued for a marketplace. A card with a single variant keeps its card price equal, as the editor shows that one.
    // The product version moves too, so an editor opened before this change cannot save the old price over it.
    public async Task<ServiceResult<VariantDefaultPricesView>> UpdateVariantDefaultPricesAsync(Guid tenantId, Guid userId, Guid variantId, long expectedVersion,
        UpdateVariantDefaultPricesCommand command, string correlationId, CancellationToken cancellationToken)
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
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = tenantId,
            ActorUserId = userId,
            Action = "VARIANT_DEFAULT_PRICE_CHANGED",
            TargetType = "ProductVariant",
            TargetId = variant.Id.ToString("D"),
            Reason = CatalogText.Truncate($"{reason}: {variant.Sku} liste {Money(previous.DefaultListPrice)} → {Money(command.ListPrice)}, satış {Money(previous.DefaultSalePrice)} → {Money(command.SalePrice)}", 512),
            CorrelationId = correlationId,
            CreatedAt = now
        });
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

    public async Task<ServiceResult<ListingProfileView>> UpsertListingProfileAsync(Guid tenantId, Guid productId, Guid connectionId, long? expectedVersion, UpsertListingProfileCommand command, CancellationToken cancellationToken)
    {
        if (!await db.Products.AnyAsync(x => x.TenantId == tenantId && x.Id == productId, cancellationToken)
            || !await db.PlatformConnections.AnyAsync(x => x.TenantId == tenantId && x.Id == connectionId, cancellationToken))
            return CatalogResults.NotFound<ListingProfileView>();
        var profile = await db.ChannelListingProfiles.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ProductId == productId && x.ConnectionId == connectionId, cancellationToken);
        if (profile is null)
        {
            if (expectedVersion is not null) return CatalogResults.NotFound<ListingProfileView>();
            profile = new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = tenantId, ProductId = productId, ConnectionId = connectionId, DesiredStatus = "DRAFT", ActualStatus = "UNKNOWN" };
            db.ChannelListingProfiles.Add(profile);
        }
        else if (expectedVersion is null || profile.Version != expectedVersion)
            return expectedVersion is null ? ServiceResult<ListingProfileView>.Fail("PRECONDITION_REQUIRED", "Kaydın sürümü gönderilmedi; sayfayı yenileyip yeniden deneyin.", 428)
                : CatalogResults.Precondition<ListingProfileView>(profile.Version);
        profile.TitleOverride = CatalogText.NullTrim(command.TitleOverride); profile.DescriptionOverride = CatalogText.NullTrim(command.DescriptionOverride);
        profile.ExternalCategoryId = CatalogText.NullTrim(command.ExternalCategoryId); profile.ExternalBrandId = CatalogText.NullTrim(command.ExternalBrandId);
        profile.DeliveryTimeDays = command.DeliveryTimeDays; profile.Enabled = command.Enabled;
        if (expectedVersion is not null) profile.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<ListingProfileView>.Ok(ProductEditorReadService.MapProfile(profile));
    }

    // The stored card the save applies to; a card that is gone is not found, one changed since the editor read it is a precondition failure (412).
    private async Task<ServiceResult<ProductView>?> LoadProductToUpdate(ProductSave save, CancellationToken cancellationToken)
    {
        var (tenantId, id, expectedVersion) = (save.TenantId, save.Id, save.ExpectedVersion);
        var product = await db.Products.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken);
        if (product is null) return CatalogResults.NotFound<ProductView>();
        if (product.Version != expectedVersion) return CatalogResults.Precondition<ProductView>(product.Version);
        save.Product = product;
        return null;
    }

    // The card's own fields: prices, warranty, delivery days and the status the save asks for (an unknown one is refused, a draft only for a draft).
    private ServiceResult<ProductView>? CheckCardFields(ProductSave save)
    {
        var (command, product) = (save.Command, save.Product);
        var effectiveListPrice = command.DefaultListPrice ?? product.DefaultListPrice;
        var effectiveSalePrice = command.DefaultSalePrice ?? product.DefaultSalePrice;
        if (command.DefaultListPrice is < 0 || command.DefaultSalePrice is < 0) return CatalogResults.Invalid<ProductView>("prices", "Fiyat negatif olamaz.");
        if (command.WarrantyMonths is < 0 or > 240) return CatalogResults.Invalid<ProductView>("warrantyMonths", "Garanti süresi 0-240 ay arasında olmalıdır.");
        if (command.ClearWarrantyMonths && command.WarrantyMonths is not null) return CatalogResults.Invalid<ProductView>("warrantyMonths", WarrantyClearConflictMessage);
        if (command.DeliveryDays is { } deliveryDays && !ProductDeliveryDays.IsValid(deliveryDays)) return CatalogResults.Invalid<ProductView>("deliveryDays", ProductDeliveryDays.InvalidMessage);
        // A card stays a draft only while it is one (ProductDraftPolicy); a draft may still lack its KDV and the category's
        // required attributes. Only an explicit "DRAFT" (Taslak Olarak Kaydet) relaxes the checks; a save that leaves out
        // the status is checked in full.
        // KATALOG-4: an unknown status ("PASSIVE") is refused, never read as a draft; "active" is ACTIVE.
        if (!CatalogText.TryParseEditorStatus(command.Status, out var requestedStatus)) return CatalogResults.Invalid<ProductView>("status", CatalogText.StatusInvalidMessage);
        var keepsDraft = requestedStatus == ProductStatus.Draft;
        if (keepsDraft && !ProductDraftPolicy.MayBecomeDraft(product.Status)) return CatalogResults.Conflict<ProductView>(ProductDraftPolicy.DraftNotAllowedCode, ProductDraftPolicy.DraftNotAllowedMessage);
        (save.EffectiveListPrice, save.EffectiveSalePrice) = (effectiveListPrice, effectiveSalePrice);
        save.RequestedStatus = requestedStatus;
        save.KeepsDraft = keepsDraft;
        return null;
    }

    // What the card holds today of its model's fields, the VAT and Web Color the save names, the prices together, and the references and attributes it names.
    private async Task<ServiceResult<ProductView>?> CheckModelFieldsAndReferences(ProductSave save, CancellationToken cancellationToken)
    {
        var (tenantId, id, command) = (save.TenantId, save.Id, save.Command);
        var (keepsDraft, effectiveListPrice, effectiveSalePrice) = (save.KeepsDraft, save.EffectiveListPrice, save.EffectiveSalePrice);
        // KATALOG-14 phase D5 B2: what the card holds today (VAT, warranty, delivery days) is its model's, read through
        // EffectiveCatalog as every reader; the tracked card's copy columns are not read for a check or a kept value.
        var modelShared = await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && x.Id == id)
            .Select(x => new EditorModelValues(x.Description, x.CategoryId, x.VatRate, x.VatInclusion, x.WarrantyMonths, x.DeliveryDays)).SingleAsync(cancellationToken);
        // A card with no VAT yet must get one on this save; a card that has one keeps it when the rate is left out.
        if (command.VatRate is null && modelShared.VatRate is null && !keepsDraft) return CatalogResults.Invalid<ProductView>("vatRate", VatRateRequired);
        if (command.VatRate is not null && string.IsNullOrWhiteSpace(command.VatInclusion) && string.IsNullOrWhiteSpace(modelShared.VatInclusion)) return CatalogResults.Invalid<ProductView>("vatInclusion", VatInclusionRequired);
        if (ValidateProductVat(command.VatRate, command.VatInclusion) is { } vatError) return CatalogResults.Invalid<ProductView>(vatError.Field, vatError.Message);
        if (command.TrendyolWebColorValueId is Guid webColorValueId && webColorValueId != Guid.Empty
            && !await db.AttributeValues.AnyAsync(x => x.TenantId == tenantId && x.Id == webColorValueId && x.IsActive, cancellationToken))
            return CatalogResults.Invalid<ProductView>("trendyolWebColorValueId", "Trendyol Web Color değeri bulunamadı.");
        if (effectiveListPrice is decimal listPrice && effectiveSalePrice is decimal salePrice && listPrice < salePrice) return CatalogResults.Invalid<ProductView>("prices", "Liste fiyatı satış fiyatından küçük olamaz.");
        var validation = await ValidateProductReferencesAsync(tenantId, command.Title, command.CategoryId, command.BrandId, cancellationToken);
        if (validation is not null) return ServiceResult<ProductView>.Fail(validation.Code, validation.Message, validation.Status, validation.FieldErrors);
        if (command.Attributes is not null)
        {
            var attributeValidation = await ValidateAttributesAsync(tenantId, command.CategoryId, command.Attributes, cancellationToken, requireAll: !keepsDraft);
            if (attributeValidation is not null) return ServiceResult<ProductView>.Fail(attributeValidation.Code, attributeValidation.Message, attributeValidation.Status, attributeValidation.FieldErrors);
        }
        save.ModelShared = modelShared;
        return null;
    }

    // The new and updated rows alone: costs, opening stock, desi and row prices.
    private ServiceResult<ProductView>? CheckVariantFields(ProductSave save)
    {
        var command = save.Command;
        var variantsToCreate = command.VariantsToCreate ?? [];
        var variantUpdates = command.VariantUpdates ?? [];
        if (variantUpdates.Any(variant => variant.CostPrice is < 0) || variantsToCreate.Any(variant => variant.CostPrice is < 0)) return CatalogResults.Invalid<ProductView>("variants", "Maliyet negatif olamaz.");
        if (variantsToCreate.Any(variant => !OpeningStockValid(variant.OnHand))) return CatalogResults.Invalid<ProductView>("stock", OpeningStockInvalid);
        if (variantUpdates.Any(variant => variant.Desi is <= 0)) return CatalogResults.Invalid<ProductView>("variants", "Desi sıfırdan büyük olmalıdır.");
        if (variantUpdates.Any(variant => variant.Desi is > ProductDesi.Maximum) || variantsToCreate.Any(variant => variant.Desi is > ProductDesi.Maximum))
            return CatalogResults.Invalid<ProductView>(ProductRequiredFields.Desi, ProductDesi.TooLargeMessage);
        if (variantUpdates.Any(variant => variant.DefaultListPrice is < 0 || variant.DefaultSalePrice is < 0)
            || variantsToCreate.Any(variant => variant.DefaultListPrice is < 0 || variant.DefaultSalePrice is < 0)) return CatalogResults.Invalid<ProductView>("variants", "Varyant fiyatı negatif olamaz.");
        if (variantsToCreate.Any(variant => variant.DefaultListPrice is decimal variantList && variant.DefaultSalePrice is decimal variantSale && variantList < variantSale))
            return CatalogResults.Invalid<ProductView>("variantsToCreate", "Varyant liste fiyatı satış fiyatından küçük olamaz.");
        (save.VariantsToCreate, save.VariantUpdates) = (variantsToCreate, variantUpdates);
        return null;
    }

    // The family's rows (the save's own and every colour card's), the rows named for deletion and the stored desi a check reads.
    private async Task LoadFamilyVariants(ProductSave save, CancellationToken cancellationToken)
    {
        var (tenantId, product, command) = (save.TenantId, save.Product, save.Command);
        var (variantsToCreate, variantUpdates) = (save.VariantsToCreate, save.VariantUpdates);
        // Status updates apply to every existing sale row as well. Load the rows
        // whenever status is present; otherwise a save that only changes the
        // product status leaves its variants on their previous status.
        var familyVariantProductIds = await CatalogQueries.ProductFamilyProductIdsAsync(db, tenantId, product, cancellationToken);
        var variantIdsToDelete = (command.VariantIdsToDelete ?? []).Distinct().ToList();
        // The variants the save names for deletion and their cards (the editor's empty placeholder rows are added below).
        var explicitDeletes = variantIdsToDelete.ToArray();
        Guid[] explicitDeleteCards = [];
        var placeholderIdsToDelete = (command.PlaceholderVariantIdsToDelete ?? []).Distinct().Where(placeholderId => !variantIdsToDelete.Contains(placeholderId)).ToList();
        var existingVariants = variantsToCreate.Count > 0 || variantUpdates.Count > 0 || variantIdsToDelete.Count > 0 || placeholderIdsToDelete.Count > 0 || command.Status is not null
            ? await db.ProductVariants.Where(x => x.TenantId == tenantId && familyVariantProductIds.Contains(x.ProductId)).ToListAsync(cancellationToken)
            : [];
        // KATALOG-14 D5 step B2a: the stored desi a check reads is the model's (EffectiveCatalog), never the variant's copy.
        var storedDesi = existingVariants.Count == 0 ? [] : await EffectiveCatalog.DesiOfAsync(db, tenantId, existingVariants.Select(x => x.Id), cancellationToken);
        (save.FamilyVariantProductIds, save.VariantIdsToDelete, save.ExplicitDeletes, save.ExplicitDeleteCards) = (familyVariantProductIds, variantIdsToDelete, explicitDeletes, explicitDeleteCards);
        (save.PlaceholderIdsToDelete, save.ExistingVariants, save.StoredDesi) = (placeholderIdsToDelete, existingVariants, storedDesi);
    }

    // The rows the save names for deletion must be the family's, not also updated, not the last one, and free of return and stock history.
    private async Task<ServiceResult<ProductView>?> CheckVariantDeletes(ProductSave save, CancellationToken cancellationToken)
    {
        var (tenantId, mayDeleteLive) = (save.TenantId, save.MayDeleteLive);
        var (variantsToCreate, variantUpdates) = (save.VariantsToCreate, save.VariantUpdates);
        var (variantIdsToDelete, existingVariants, explicitDeleteCards) = (save.VariantIdsToDelete, save.ExistingVariants, save.ExplicitDeleteCards);
        if (variantIdsToDelete.Count > 0)
        {
            if (variantIdsToDelete.Any(deleteId => existingVariants.All(existing => existing.Id != deleteId))) return CatalogResults.Invalid<ProductView>("variantIdsToDelete", "Silinecek varyant bu ürün ailesinde bulunamadı.");
            if (variantUpdates.Any(update => variantIdsToDelete.Contains(update.Id))) return CatalogResults.Invalid<ProductView>("variantIdsToDelete", "Aynı varyant hem güncellenip hem silinemez.");
            if (existingVariants.Count(existing => !variantIdsToDelete.Contains(existing.Id)) + variantsToCreate.Count < 1)
                return CatalogResults.Invalid<ProductView>("variantIdsToDelete", "Ürünün en az bir varyantı kalmalıdır; silmeden önce yeni varyant oluşturun.");
            // B14B review: a variant deleted for good (its offers, links and stock history go with it) is the owner's and
            // administrators' to delete, except one of a draft card.
            explicitDeleteCards = [.. existingVariants.Where(existing => variantIdsToDelete.Contains(existing.Id)).Select(existing => existing.ProductId).Distinct()];
            if (!mayDeleteLive && await _deletes.PlainDraftRefusalAsync<ProductView>(tenantId, explicitDeleteCards, [.. variantIdsToDelete], cancellationToken) is { } variantRefusal)
                return variantRefusal;
            var deletingInventoryIds = await db.InventoryItems.AsNoTracking().Where(x => x.TenantId == tenantId && variantIdsToDelete.Contains(x.VariantId)).Select(x => x.Id).ToArrayAsync(cancellationToken);
            if (deletingInventoryIds.Length > 0 && await db.ReturnStockDispositions.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && deletingInventoryIds.Contains(x.InventoryItemId), cancellationToken))
                return CatalogResults.Conflict<ProductView>("VARIANT_DELETE_BLOCKED", "Varyant iade stok hareketine bağlı olduğu için silinemiyor.");
            var deletingProductIds = existingVariants.Where(existing => variantIdsToDelete.Contains(existing.Id)).Select(existing => existing.ProductId).Distinct().ToArray();
            var variantDeleteBlock = await _deletes.StockHistoryDeleteBlockAsync(tenantId, deletingProductIds, [.. variantIdsToDelete], deletingInventoryIds, cancellationToken);
            if (variantDeleteBlock is not null)
                return CatalogResults.Conflict<ProductView>("VARIANT_DELETE_BLOCKED", $"Varyant {variantDeleteBlock} bağlı olduğu için silinemiyor. Stok geçmişini korumak için ürünü arşivleyin.");
        }
        save.ExplicitDeleteCards = explicitDeleteCards;
        return null;
    }

    // The editor's empty placeholder rows that nothing is tied to go with the save.
    private async Task RemovePlaceholderRows(ProductSave save, CancellationToken cancellationToken)
    {
        var tenantId = save.TenantId;
        var (variantsToCreate, variantUpdates) = (save.VariantsToCreate, save.VariantUpdates);
        var (variantIdsToDelete, existingVariants, placeholderIdsToDelete) = (save.VariantIdsToDelete, save.ExistingVariants, save.PlaceholderIdsToDelete);
        if (placeholderIdsToDelete.Count > 0)
            variantIdsToDelete.AddRange(await _deletes.RemovablePlaceholderVariantIdsAsync(tenantId, existingVariants, placeholderIdsToDelete, variantIdsToDelete, variantsToCreate.Count,
                variantUpdates.Select(update => update.Id).ToHashSet(), cancellationToken));
    }

    // The required fields of a card that stays on sale or closed (see the comment on the rows below).
    private async Task<ServiceResult<ProductView>?> CheckRequiredFields(ProductSave save, CancellationToken cancellationToken)
    {
        var (tenantId, id, command, product) = (save.TenantId, save.Id, save.Command, save.Product);
        var (requestedStatus, modelShared) = (save.RequestedStatus, save.ModelShared);
        var (variantsToCreate, variantUpdates) = (save.VariantsToCreate, save.VariantUpdates);
        var (variantIdsToDelete, existingVariants, storedDesi) = (save.VariantIdsToDelete, save.ExistingVariants, save.StoredDesi);
        // A card that stays (or goes) on sale or closed keeps every required field (ProductRequiredFields): a save that
        // would leave one empty is refused, never turned into a draft. Checked on the rows the save sends (the editor sends
        // every row of the model), else on the card's stored rows. A left-out price, desi, delivery days or warranty keeps
        // the stored one; the warranty is missing when it is empty after the save (0 is "no warranty", a value).
        var savedStatus = requestedStatus ?? product.Status;
        if (!ProductDraftPolicy.IsDraft(savedStatus))
        {
            var cardListPrice = command.DefaultListPrice ?? product.DefaultListPrice;
            var cardSalePrice = command.DefaultSalePrice ?? product.DefaultSalePrice;
            List<ProductRequiredFields.Row> requiredRows = [
                .. variantUpdates.Select(update =>
                {
                    var stored = existingVariants.FirstOrDefault(variant => variant.Id == update.Id);
                    return new ProductRequiredFields.Row(update.Sku, update.Barcode, update.ModelCode, update.Desi ?? (stored is null ? null : storedDesi.GetValueOrDefault(stored.Id)),
                        update.DefaultListPrice ?? stored?.DefaultListPrice, update.DefaultSalePrice ?? stored?.DefaultSalePrice);
                }),
                .. variantsToCreate.Select(variant => new ProductRequiredFields.Row(variant.Sku, variant.Barcode, variant.ModelCode, variant.Desi, variant.DefaultListPrice, variant.DefaultSalePrice))];
            if (requiredRows.Count == 0)
                requiredRows = await EffectiveCatalog.Variants(db).Where(x => x.TenantId == tenantId && x.ProductId == id && !variantIdsToDelete.Contains(x.Id))
                    .Select(x => new ProductRequiredFields.Row(x.Sku, x.Barcode, x.ModelCode, x.Desi, x.DefaultListPrice, x.DefaultSalePrice)).ToListAsync(cancellationToken);
            var updateGaps = ProductRequiredFields.Missing(new ProductRequiredFields.Card(command.Title, command.BrandId, command.CategoryId, WarrantyGiven: WarrantyAfterSave(command, modelShared.WarrantyMonths) is not null,
                DeliveryDaysGiven: (command.DeliveryDays ?? modelShared.DeliveryDays) is not null, cardListPrice, cardSalePrice, requiredRows));
            if (updateGaps.Count > 0) return ProductRequiredFields.Refusal<ProductView>(updateGaps);
        }
        return null;
    }

    // KATALOG-1: the model code of the family's rows as the save leaves them.
    private ServiceResult<ProductView>? CheckModelCodes(ProductSave save)
    {
        var (variantsToCreate, variantUpdates) = (save.VariantsToCreate, save.VariantUpdates);
        var (variantIdsToDelete, existingVariants) = (save.VariantIdsToDelete, save.ExistingVariants);
        // KATALOG-1: the model code is the model's, not a row's. A save that writes a row's code (or adds rows) leaves every
        // kept and new row of the family on one code; a save naming another code on some rows only would split the card
        // (and the model) and is refused whole. A save that changes no code is not checked, so a legacy mix never blocks it.
        var finalCodeUpdates = variantUpdates.GroupBy(update => update.Id).ToDictionary(group => group.Key, group => group.First());
        if (variantsToCreate.Count > 0 || variantUpdates.Any(update => existingVariants.FirstOrDefault(variant => variant.Id == update.Id) is { } stored
                && ProductFamilyKeyPolicy.ModelCodeKey(stored.ModelCode) != ProductFamilyKeyPolicy.ModelCodeKey(update.ModelCode)))
        {
            var finalCodes = existingVariants.Where(variant => !variantIdsToDelete.Contains(variant.Id))
                .Select(variant => finalCodeUpdates.TryGetValue(variant.Id, out var update) ? update.ModelCode : variant.ModelCode)
                .Concat(variantsToCreate.Select(variant => variant.ModelCode));
            if (MixedModelCodes<ProductView>(finalCodes) is { } updateMixed) return updateMixed;
        }
        return null;
    }

    // O7/D6: no stock code or barcode twice in the family as the save leaves it.
    private ServiceResult<ProductView>? CheckCodesInSave(ProductSave save)
    {
        var (variantsToCreate, variantUpdates) = (save.VariantsToCreate, save.VariantUpdates);
        var (variantIdsToDelete, existingVariants) = (save.VariantIdsToDelete, save.ExistingVariants);
        // O7/D6: the family as this save leaves it (kept rows with their updated codes, then the new rows) may not hold
        // one stock code or barcode twice; the unique index would refuse it as a 500 after half the checks. A deleted
        // variant's code may go to another row (D6). Nothing is saved; the editor marks every row holding the code.
        if (variantsToCreate.Count > 0 || variantUpdates.Count > 0)
        {
            var finalUpdates = variantUpdates.GroupBy(update => update.Id).ToDictionary(group => group.Key, group => group.First());
            var finalRows = existingVariants.Where(variant => !variantIdsToDelete.Contains(variant.Id))
                .Select(variant => finalUpdates.TryGetValue(variant.Id, out var update)
                    ? new VariantCodeAvailability.SaveRow($"variant:{variant.Id:D}", update.Sku, update.Barcode)
                    : new VariantCodeAvailability.SaveRow($"variant:{variant.Id:D}", variant.Sku, variant.Barcode))
                .Concat(variantsToCreate.Select((variant, index) => new VariantCodeAvailability.SaveRow($"new:{index}", variant.Sku, variant.Barcode)))
                .ToList();
            var duplicatesInSave = VariantCodeAvailability.DuplicatesInSave(finalRows);
            if (duplicatesInSave.Count > 0)
            {
                var (duplicateMessage, duplicateFields) = VariantCodeAvailability.DescribeDuplicates(duplicatesInSave);
                return ServiceResult<ProductView>.Fail("VARIANT_CODE_CONFLICT_REVIEW_REQUIRED", duplicateMessage, 409, duplicateFields);
            }
        }
        return null;
    }

    // The rows the save updates: a cost or desi set meanwhile (K2) and a row price that would leave the list under the sale price.
    private ServiceResult<ProductView>? CheckVariantRows(ProductSave save)
    {
        var product = save.Product;
        var variantUpdates = save.VariantUpdates;
        var (existingVariants, storedDesi) = (save.ExistingVariants, save.StoredDesi);
        var changedVariantIds = new HashSet<Guid>();
        foreach (var update in variantUpdates)
        {
            var existing = existingVariants.SingleOrDefault(variant => variant.Id == update.Id);
            if (existing is null) continue;
            // K2: the products import bumps only the variant's version, so the product version above does not see
            // it. A sent cost or desi is written only over the value the editor was loaded with; one set meanwhile
            // is refused instead of silently overwritten. A value already equal to the sent one is no conflict.
            if (update.CostPrice is decimal sentCost && existing.CostPrice != PositiveOrNull(sentCost) && existing.CostPrice != update.LoadedCostPrice)
                return CatalogResults.Conflict<ProductView>("VARIANT_COST_CHANGED", $"{existing.Sku} varyantının maliyeti bu form açıkken başka bir işlemle (ör. ürün içe aktarma) değişti; güncel maliyet {(existing.CostPrice is decimal storedCost
                    ? storedCost.ToString("0.##", System.Globalization.CultureInfo.GetCultureInfo("tr-TR")) + " TL"
                    : "boş")}. Sayfayı yenileyip maliyeti tekrar girin.");
            var existingDesi = storedDesi.GetValueOrDefault(existing.Id);
            if (update.Desi is decimal sentDesi && existingDesi != sentDesi && existingDesi != update.LoadedDesi)
                return CatalogResults.Conflict<ProductView>("VARIANT_DESI_CHANGED", $"{existing.Sku} varyantının desisi bu form açıkken başka bir işlemle (ör. ürün içe aktarma) değişti; güncel desi {(existingDesi is decimal storedDesiValue
                    ? storedDesiValue.ToString("0.##", System.Globalization.CultureInfo.GetCultureInfo("tr-TR"))
                    : "boş")}. Sayfayı yenileyip desiyi tekrar girin.");
            var effectiveVariantListPrice = update.DefaultListPrice ?? existing.DefaultListPrice ?? product.DefaultListPrice;
            var effectiveVariantSalePrice = update.DefaultSalePrice ?? existing.DefaultSalePrice ?? product.DefaultSalePrice;
            if (effectiveVariantListPrice is decimal variantList && effectiveVariantSalePrice is decimal variantSale && variantList < variantSale)
                return CatalogResults.Invalid<ProductView>("variantUpdates", "Varyant liste fiyatı satış fiyatından küçük olamaz.");
        }
        save.ChangedVariantIds = changedVariantIds;
        return null;
    }

    // The rows the save updates, in the order the save checks and writes them.
    private async Task<ServiceResult<ProductView>?> ApplyVariantUpdates(ProductSave save, CancellationToken cancellationToken)
    {
        if (await CheckVariantUpdates(save, cancellationToken) is { } refused) return refused;
        if (await CheckVariantsNotMovedOn(save, cancellationToken) is { } moved) return moved;
        WriteVariantRows(save);
        await WriteVariantOptionRows(save, cancellationToken);
        await WriteVariantAttributes(save, cancellationToken);
        return null;
    }

    // The updated rows belong to the card, their options and attributes are valid and their codes are free (C-9: also their model codes).
    private async Task<ServiceResult<ProductView>?> CheckVariantUpdates(ProductSave save, CancellationToken cancellationToken)
    {
        var (tenantId, command) = (save.TenantId, save.Command);
        var variantUpdates = save.VariantUpdates;
        var (variantIdsToDelete, existingVariants, familyVariantProductIds) = (save.VariantIdsToDelete, save.ExistingVariants, save.FamilyVariantProductIds);
        if (variantUpdates.Select(x => x.Id).Distinct().Count() != variantUpdates.Count || variantUpdates.Any(x => !existingVariants.Any(existing => existing.Id == x.Id)))
            return CatalogResults.Invalid<ProductView>("variantUpdates", "Güncellenecek varyant ürün kaydına ait değil.");
        var optionUpdates = variantUpdates.Where(x => x.Options is not null).ToList();
        var updateAttributes = await AttributeLookupAsync(tenantId, optionUpdates.SelectMany(update => update.Attributes ?? []), cancellationToken);
        foreach (var update in optionUpdates)
        {
            var attributeValidation = await ValidateAttributeValuesAsync(tenantId, update.Attributes ?? [], cancellationToken, updateAttributes);
            if (attributeValidation is not null) return ServiceResult<ProductView>.Fail(attributeValidation.Code, attributeValidation.Message, attributeValidation.Status, attributeValidation.FieldErrors);
        }
        if (optionUpdates.Count > 0)
        {
            var optionValidation = await ValidateVariantOptionsAsync(tenantId, command.CategoryId,
                optionUpdates.Select(update => new CreateVariantCommand(update.Sku, update.Barcode, update.ModelCode, update.Options, Attributes: update.Attributes)).ToList(), cancellationToken);
            if (optionValidation is not null) return ServiceResult<ProductView>.Fail(optionValidation.Code, optionValidation.Message, optionValidation.Status, optionValidation.FieldErrors);
        }
        var updatesById = variantUpdates.ToDictionary(x => x.Id);
        var proposedSkus = existingVariants.Where(variant => !variantIdsToDelete.Contains(variant.Id)).Select(variant => CatalogText.Normalize(updatesById.TryGetValue(variant.Id, out var update) ? update.Sku : variant.Sku)).ToArray();
        if (proposedSkus.Any(string.IsNullOrWhiteSpace) || proposedSkus.Distinct().Count() != proposedSkus.Length) return CatalogResults.Invalid<ProductView>("variantUpdates", "Stok kodları boş veya tekrarlı olamaz.");
        var proposedBarcodes = existingVariants.Where(variant => !variantIdsToDelete.Contains(variant.Id))
            .Select(variant => updatesById.TryGetValue(variant.Id, out var update) ? CatalogText.NormalizeBarcode(update.Barcode) : CatalogText.NormalizeBarcode(variant.Barcode)).OfType<string>().ToArray();
        if (proposedBarcodes.Distinct().Count() != proposedBarcodes.Length) return CatalogResults.Conflict<ProductView>("BARCODE_CONFLICT_REVIEW_REQUIRED", "Barkodlar ürün içinde benzersiz olmalıdır.");
        var proposedSkuValues = existingVariants.Where(variant => !variantIdsToDelete.Contains(variant.Id)).Select(variant => updatesById.TryGetValue(variant.Id, out var update) ? update.Sku : variant.Sku).ToArray();
        var proposedBarcodeValues = existingVariants.Where(variant => !variantIdsToDelete.Contains(variant.Id))
            .Select(variant => updatesById.TryGetValue(variant.Id, out var update) ? update.Barcode : variant.Barcode).OfType<string>().Where(value => !string.IsNullOrWhiteSpace(value)).ToArray();
        var updateClashes = await VariantCodeAvailability.FindAsync(db, db.ProductVariants.Where(x => x.TenantId == tenantId && !familyVariantProductIds.Contains(x.ProductId)), proposedSkuValues, proposedBarcodeValues, cancellationToken);
        if (updateClashes.Count > 0) return CatalogResults.CodeConflict<ProductView>("VARIANT_CODE_CONFLICT_REVIEW_REQUIRED", "Stok kodu veya barkod başka bir üründe kullanılıyor", updateClashes);
        // C-9: a row whose model code changes to one another product (outside this family save) holds is refused.
        var changedModelCodes = ModelCodeUniquenessPolicy.ChangedCodes(variantUpdates.Select(update => (existingVariants.Single(x => x.Id == update.Id).ModelCode, update.ModelCode)));
        if (changedModelCodes.Count > 0 && await ModelCodeOwnership.FindOtherAsync(db, tenantId, command.BrandId, changedModelCodes, familyVariantProductIds, cancellationToken) is { } changedHolder)
        {
            var changeMessage = ModelCodeUniquenessPolicy.ChangeMessage(changedHolder.Title);
            return ServiceResult<ProductView>.Fail(ModelCodeUniquenessPolicy.ChangeConflictCode, changeMessage, 409, new Dictionary<string, string[]> { [ModelCodeUniquenessPolicy.Field] = [changeMessage] });
        }
        return null;
    }

    // CAT-03: a row the save would change, whose variant moved on since the editor loaded it, is refused instead of written back over the newer values.
    private async Task<ServiceResult<ProductView>?> CheckVariantsNotMovedOn(ProductSave save, CancellationToken cancellationToken)
    {
        var tenantId = save.TenantId;
        var variantUpdates = save.VariantUpdates;
        var (existingVariants, storedDesi) = (save.ExistingVariants, save.StoredDesi);
        var updatedAt = timeProvider.GetUtcNow();
        // O15: the editor sends every row of the model-code family on each save. Only a row whose
        // data really changes gets a new version, and only such a row makes its product a local edit.
        var attributeUpdateIds = variantUpdates.Where(update => update.Attributes is not null).Select(update => update.Id).ToArray();
        var storedVariantAttributes = attributeUpdateIds.Length == 0
            ? []
            : await db.ProductAttributeAssignments.AsNoTracking().Where(x => x.TenantId == tenantId && x.VariantId != null && attributeUpdateIds.Contains(x.VariantId.Value)).ToListAsync(cancellationToken);
        // CAT-03: a family save carries every colour card's rows, but only the opened card's version is checked above.
        // A row the save would change, whose variant moved on since the editor loaded it (another colour card saved,
        // a quick price edit, an import), is refused instead of written back over the newer values.
        foreach (var update in variantUpdates)
        {
            if (update.LoadedVersion is not long loadedVersion) continue;
            var variant = existingVariants.Single(x => x.Id == update.Id);
            if (variant.Version != loadedVersion && VariantDataChanged(variant, storedDesi.GetValueOrDefault(variant.Id), update, storedVariantAttributes.Where(x => x.VariantId == variant.Id)))
                return CatalogResults.Conflict<ProductView>("VARIANT_CHANGED",
                    $"{variant.Sku} varyantı siz düzenlerken panelde başka bir işlemle güncellendi, örneğin aynı modelin başka bir rengi kaydedildi ya da hızlı fiyat değişti. Değişiklikleriniz kaydedilmedi; sayfayı yenileyip tekrar deneyin.");
        }
        (save.UpdatedAt, save.StoredVariantAttributes) = (updatedAt, storedVariantAttributes);
        return null;
    }

    // The rows' data, keys, sort order and price changes (O15: only a row whose data really changes gets a new version).
    private void WriteVariantRows(ProductSave save)
    {
        var (tenantId, actorUserId, correlation) = (save.TenantId, save.ActorUserId, save.Correlation);
        var variantUpdates = save.VariantUpdates;
        var (existingVariants, storedDesi, changedVariantIds) = (save.ExistingVariants, save.StoredDesi, save.ChangedVariantIds);
        var (updatedAt, storedVariantAttributes, priceChangedProductIds) = (save.UpdatedAt, save.StoredVariantAttributes, save.PriceChangedProductIds);
        foreach (var update in variantUpdates)
        {
            var variant = existingVariants.Single(x => x.Id == update.Id);
            var dataChanged = VariantDataChanged(variant, storedDesi.GetValueOrDefault(variant.Id), update, storedVariantAttributes.Where(x => x.VariantId == variant.Id));
            if (dataChanged) changedVariantIds.Add(variant.Id);
            // D2: a stored key in a legacy form ("ABC_01", "KıRMıZı") that still names the same code is
            // rewritten to the shared key on every save, so exact-key lookups (order lines, imports) find
            // it. This is safe under the unique (tenant, key) indexes: the shared keys of every family row
            // were checked above to be distinct inside the family and absent outside it. Assigning an
            // unchanged value does not mark the row modified, and a key rewrite is not a data change.
            if (CatalogKeyNormalizer.SameKey(variant.SkuNormalized, update.Sku)) variant.SkuNormalized = CatalogText.Normalize(update.Sku);
            if (variant.BarcodeNormalized is not null && CatalogKeyNormalizer.SameKey(variant.BarcodeNormalized, update.Barcode)) variant.BarcodeNormalized = CatalogText.NormalizeBarcode(update.Barcode);
            if (!dataChanged && variant.SortOrder == Math.Max(0, update.SortOrder)) continue;
            var pricesBefore = (variant.DefaultListPrice, variant.DefaultSalePrice);
            variant.Sku = update.Sku.Trim();
            variant.SkuNormalized = CatalogText.Normalize(update.Sku);
            variant.Barcode = CatalogText.NullTrim(update.Barcode);
            variant.BarcodeNormalized = CatalogText.NormalizeBarcode(update.Barcode);
            variant.ModelCode = CatalogText.NullTrim(update.ModelCode);
            if (update.CostPrice is decimal variantCost) variant.CostPrice = PositiveOrNull(variantCost);
            if (update.Desi is decimal variantDesi && storedDesi.GetValueOrDefault(variant.Id) != variantDesi) db.GiveModelDesi(variant, variantDesi);
            if (update.DefaultListPrice is decimal variantDefaultListPrice) variant.DefaultListPrice = variantDefaultListPrice;
            if (update.DefaultSalePrice is decimal variantDefaultSalePrice) variant.DefaultSalePrice = variantDefaultSalePrice;
            variant.SortOrder = Math.Max(0, update.SortOrder);
            if (update.Options is not null) variant.OptionSignature = CatalogText.Signature(update.Options);
            if (ProductChangeLog.DefaultPrice(tenantId, variant.ProductId, variant.Id, pricesBefore, (variant.DefaultListPrice, variant.DefaultSalePrice), ProductChangeSources.Editor, actorUserId, correlation, updatedAt) is { } priceChange)
            {
                db.ProductChangeEntries.Add(priceChange);
                priceChangedProductIds.Add(variant.ProductId);
            }
            variant.UpdatedAt = updatedAt; variant.BumpVersion();
        }
    }

    // A row's colour and size are its option value rows; a row saved without them takes them on the next save even when nothing else changed.
    private async Task WriteVariantOptionRows(ProductSave save, CancellationToken cancellationToken)
    {
        var tenantId = save.TenantId;
        var variantUpdates = save.VariantUpdates;
        var (existingVariants, changedVariantIds) = (save.ExistingVariants, save.ChangedVariantIds);
        // A row's colour and size are its option value rows; a row saved without them (its signature alone naming them)
        // takes them on the next save even when nothing else changed, so the publication reads the Renk the editor shows.
        var optionUpdateIds = variantUpdates.Where(update => update.Options is not null).Select(update => update.Id).ToArray();
        var idsWithOptionRows = optionUpdateIds.Length == 0
            ? []
            : (await db.VariantOptionValues.AsNoTracking().Where(x => x.TenantId == tenantId && optionUpdateIds.Contains(x.VariantId)).Select(x => x.VariantId).Distinct().ToListAsync(cancellationToken)).ToHashSet();
        var optionUpdatesByProduct = variantUpdates.Where(update => update.Options is not null && (changedVariantIds.Contains(update.Id) || (update.Options.Count > 0 && !idsWithOptionRows.Contains(update.Id))))
            .GroupBy(update => existingVariants.Single(variant => variant.Id == update.Id).ProductId);
        foreach (var productOptionUpdates in optionUpdatesByProduct)
        {
            var updatedRows = productOptionUpdates.Select(update => existingVariants.Single(variant => variant.Id == update.Id)).ToList();
            var updatedIds = updatedRows.Select(variant => variant.Id).ToArray();
            var currentOptions = await db.VariantOptionValues.Where(x => x.TenantId == tenantId && updatedIds.Contains(x.VariantId)).ToListAsync(cancellationToken);
            db.VariantOptionValues.RemoveRange(currentOptions);
            var optionCommands = productOptionUpdates.Select(update => new CreateVariantCommand(update.Sku, update.Barcode, update.ModelCode, update.Options, Attributes: update.Attributes)).ToList();
            await PersistVariantOptionsAsync(tenantId, productOptionUpdates.Key, updatedRows, optionCommands, cancellationToken);
        }
    }

    // The attributes of the rows whose data changed.
    private async Task WriteVariantAttributes(ProductSave save, CancellationToken cancellationToken)
    {
        var tenantId = save.TenantId;
        var variantUpdates = save.VariantUpdates;
        var (existingVariants, changedVariantIds) = (save.ExistingVariants, save.ChangedVariantIds);
        var attributeUpdates = variantUpdates.Where(update => update.Attributes is not null && changedVariantIds.Contains(update.Id)).ToList();
        if (attributeUpdates.Count > 0)
        {
            var updatedIds = attributeUpdates.Select(update => update.Id).ToArray();
            var currentAssignments = await db.ProductAttributeAssignments.Where(x => x.TenantId == tenantId && updatedIds.Contains(x.VariantId ?? Guid.Empty)).ToListAsync(cancellationToken);
            db.ProductAttributeAssignments.RemoveRange(currentAssignments);
            foreach (var update in attributeUpdates)
                db.ProductAttributeAssignments.AddRange((update.Attributes ?? []).Select(attribute => Assignment(tenantId, existingVariants.Single(variant => variant.Id == update.Id).ProductId, update.Id, attribute)));
        }
    }

    // A new row goes to the family card of its own colour, not to the opened card (ProductFamilyVariantPlacement); a
    // colour no card of the family holds yet gets its own new card in this save (ProductFamilyNewColorCard).
    private async Task<ServiceResult<ProductView>?> CreateVariants(ProductSave save, CancellationToken cancellationToken)
    {
        if (PlaceNewVariants(save) is { } unplaced) return unplaced;
        if (await CheckNewVariants(save, cancellationToken) is { } refused) return refused;
        if (await CheckRequiredAttributesOfNewVariants(save, cancellationToken) is { } incomplete) return incomplete;
        await AddNewVariants(save, cancellationToken);
        return null;
    }

    // A new row goes to the family card of its own colour; a colour no card holds yet gets its own new card in this save.
    private ServiceResult<ProductView>? PlaceNewVariants(ProductSave save)
    {
        var id = save.Id;
        var variantsToCreate = save.VariantsToCreate;
        var (variantIdsToDelete, existingVariants, familyVariantProductIds) = (save.VariantIdsToDelete, save.ExistingVariants, save.FamilyVariantProductIds);
        var (newVariantProductIds, newColorCards) = (save.NewVariantProductIds, save.NewColorCards);
        if (existingVariants.Count + variantsToCreate.Count > 1000) return CatalogResults.Invalid<ProductView>("variantsToCreate", "Tek ürün kaydında en fazla 1000 varyant oluşturulabilir.");
        // A new row repeating the options of a row the family keeps (or of another new row) would be a second
        // variant of the same colour and size; the editor adds only the combinations that are missing.
        var keptOptionKeys = existingVariants.Where(variant => !variantIdsToDelete.Contains(variant.Id)).Select(variant => ProductFamilyVariantPlacement.OptionKey(variant.OptionSignature)).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var duplicateRows = new List<string>();
        foreach (var variant in variantsToCreate)
        {
            if (ProductFamilyVariantPlacement.OptionKey(variant.Options) is not string optionKey) continue;
            if (!keptOptionKeys.Add(optionKey)) duplicateRows.Add(CatalogText.Signature(variant.Options));
        }
        if (duplicateRows.Count > 0)
        {
            var duplicateMessage = ProductFamilyVariantPlacement.DuplicateRowMessage([.. duplicateRows.Distinct().Take(5)]);
            return ServiceResult<ProductView>.Fail("VARIANT_OPTIONS_DUPLICATE", duplicateMessage, 422, new Dictionary<string, string[]> { ["variantsToCreate"] = [duplicateMessage] });
        }
        var placement = ProductFamilyVariantPlacement.Place(id, familyVariantProductIds,
            existingVariants.Select(variant => new ProductFamilyVariantPlacement.ExistingRow(variant.ProductId, variant.OptionSignature, variantIdsToDelete.Contains(variant.Id))),
            [.. variantsToCreate.Select(variant => variant.Options)]);
        if (placement.ColorsWithoutCard.Count > 0)
        {
            // The new card joins the family by its model code (the family is the brand's cards sharing it), so its
            // rows must carry the code the opened card's family is read by.
            var familyModelCode = existingVariants.Where(variant => variant.ProductId == id && !string.IsNullOrWhiteSpace(variant.ModelCode))
                .OrderBy(variant => variant.SortOrder).ThenBy(variant => variant.Id).Select(variant => variant.ModelCode).FirstOrDefault()
                ?? existingVariants.Select(variant => variant.ModelCode).FirstOrDefault(code => !string.IsNullOrWhiteSpace(code));
            if (string.IsNullOrWhiteSpace(familyModelCode) || variantsToCreate.Where((_, index) => placement.RowColorsWithoutCard[index] is not null).Any(variant => !CatalogKeyNormalizer.SameKey(variant.ModelCode, familyModelCode)))
                return CatalogResults.Invalid<ProductView>("variantsToCreate", ProductFamilyVariantPlacement.NewCardModelCodeMessage(familyModelCode));
            newColorCards = [.. placement.ColorsWithoutCard.Select(color => (Guid.CreateVersion7(), color))];
        }
        newVariantProductIds = [.. placement.ProductIds.Select((productId, index) => placement.RowColorsWithoutCard[index] is string color ? newColorCards.First(card => card.Color == color).Id : productId)];
        (save.NewVariantProductIds, save.NewColorCards) = (newVariantProductIds, newColorCards);
        return null;
    }

    // The new rows' attributes, options, stock codes and barcodes.
    private async Task<ServiceResult<ProductView>?> CheckNewVariants(ProductSave save, CancellationToken cancellationToken)
    {
        var (tenantId, command) = (save.TenantId, save.Command);
        var variantsToCreate = save.VariantsToCreate;
        var familyVariantProductIds = save.FamilyVariantProductIds;
        var newRowAttributes = await AttributeLookupAsync(tenantId, variantsToCreate.SelectMany(variant => variant.Attributes ?? []), cancellationToken);
        foreach (var variant in variantsToCreate)
        {
            var variantAttributeValidation = await ValidateAttributeValuesAsync(tenantId, variant.Attributes ?? [], cancellationToken, newRowAttributes);
            if (variantAttributeValidation is not null) return ServiceResult<ProductView>.Fail(variantAttributeValidation.Code, variantAttributeValidation.Message, variantAttributeValidation.Status, variantAttributeValidation.FieldErrors);
        }
        var optionValidation = await ValidateVariantOptionsAsync(tenantId, command.CategoryId, variantsToCreate, cancellationToken);
        if (optionValidation is not null) return ServiceResult<ProductView>.Fail(optionValidation.Code, optionValidation.Message, optionValidation.Status, optionValidation.FieldErrors);
        var normalizedSkus = variantsToCreate.Select(x => CatalogText.Normalize(x.Sku)).ToArray();
        if (normalizedSkus.Any(string.IsNullOrWhiteSpace) || normalizedSkus.Distinct().Count() != normalizedSkus.Length) return CatalogResults.Invalid<ProductView>("variantsToCreate", "SKU boş veya tekrarlı olamaz.");
        var newSkuClashes = await VariantCodeAvailability.FindAsync(db, db.ProductVariants.Where(x => x.TenantId == tenantId && !familyVariantProductIds.Contains(x.ProductId)), [.. variantsToCreate.Select(x => x.Sku)], [], cancellationToken);
        if (newSkuClashes.Count > 0) return CatalogResults.CodeConflict<ProductView>("SKU_CONFLICT_REVIEW_REQUIRED", "Stok kodu başka bir varyantta kullanılıyor", newSkuClashes);
        var normalizedBarcodes = variantsToCreate.Select(x => CatalogText.NormalizeBarcode(x.Barcode)).OfType<string>().ToArray();
        if (normalizedBarcodes.Distinct().Count() != normalizedBarcodes.Length) return CatalogResults.Conflict<ProductView>("BARCODE_CONFLICT_REVIEW_REQUIRED", "Barkodlar ürün içinde benzersiz olmalıdır.");
        var newBarcodeClashes = await VariantCodeAvailability.FindAsync(db, db.ProductVariants.Where(x => x.TenantId == tenantId && !familyVariantProductIds.Contains(x.ProductId)), [],
            [.. variantsToCreate.Select(x => x.Barcode).OfType<string>().Where(x => !string.IsNullOrWhiteSpace(x))], cancellationToken);
        if (newBarcodeClashes.Count > 0) return CatalogResults.CodeConflict<ProductView>("BARCODE_CONFLICT_REVIEW_REQUIRED", "Barkod başka bir varyantta kullanılıyor", newBarcodeClashes);
        return null;
    }

    // The category's required attributes each new row has (its own or the card's).
    private async Task<ServiceResult<ProductView>?> CheckRequiredAttributesOfNewVariants(ProductSave save, CancellationToken cancellationToken)
    {
        var (tenantId, id, command) = (save.TenantId, save.Id, save.Command);
        var variantsToCreate = save.VariantsToCreate;
        var globalAssignments = command.Attributes ?? await db.ProductAttributeAssignments.AsNoTracking().Where(x => x.TenantId == tenantId && x.ProductId == id && x.VariantId == null)
            .Select(x => new ProductAttributeCommand(x.AttributeId, x.ValueId, x.TextValue, x.NumberValue, x.BooleanValue, x.SortOrder)).ToListAsync(cancellationToken);
        if (command.CategoryId is Guid categoryId)
        {
            var requiredAttributeIds = await db.CategoryAttributeRequirements.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.CategoryId == categoryId && (x.IsPanelScoped || x.Role == "OPTION") && x.IsRequired).Select(x => x.AttributeId).ToListAsync(cancellationToken);
            var globalIds = globalAssignments.Select(x => x.AttributeId).ToHashSet();
            for (var index = 0; index < variantsToCreate.Count; index++)
            {
                var supplied = globalIds.Concat((variantsToCreate[index].Attributes ?? []).Select(x => x.AttributeId)).ToHashSet();
                if (requiredAttributeIds.Any(requiredId => !supplied.Contains(requiredId)))
                    return ServiceResult<ProductView>.Fail("REQUIRED_ATTRIBUTE_MISSING", $"{index + 1}. varyant için kategori zorunlu özellikleri eksik.", 422,
                        new Dictionary<string, string[]> { ["variantsToCreate"] = [$"{index + 1}. varyant için tüm zorunlu özellikleri seçin."] });
            }
        }
        save.GlobalAssignments = globalAssignments;
        return null;
    }

    // The new rows with their attributes, options and opening stock, and the new colour cards.
    private async Task AddNewVariants(ProductSave save, CancellationToken cancellationToken)
    {
        var (tenantId, id, command, product, actorUserId, correlation) = (save.TenantId, save.Id, save.Command, save.Product, save.ActorUserId, save.Correlation);
        var (requestedStatus, variantsToCreate) = (save.RequestedStatus, save.VariantsToCreate);
        var existingVariants = save.ExistingVariants;
        var (globalAssignments, newVariantProductIds, newColorCards) = (save.GlobalAssignments, save.NewVariantProductIds, save.NewColorCards);
        var now = timeProvider.GetUtcNow();
        var newVariantStatus = requestedStatus ?? product.Status;
        // A row placed on another colour card takes that card's status, or the opened card's new status when the card
        // moves with it (it was on the same status; see the family status change below).
        var siblingTargetIds = newVariantProductIds.Where(productId => productId != id).Distinct().ToArray();
        var siblingStatuses = siblingTargetIds.Length == 0
            ? []
            : await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && siblingTargetIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.Status, cancellationToken);
        ProductStatus StatusOnCard(Guid productId) => productId == id || !siblingStatuses.TryGetValue(productId, out var siblingStatus) || siblingStatus == product.Status ? newVariantStatus : siblingStatus;
        if (newColorCards.Count > 0) await AddNewColorCardsAsync(tenantId, product, command, existingVariants.Where(variant => variant.ProductId == id).ToList(), globalAssignments, newColorCards, newVariantStatus, now, cancellationToken);
        var newVariants = variantsToCreate.Select((variant, index) => new ProductVariant
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ProductId = newVariantProductIds[index],
            SortOrder = Math.Max(0, variant.SortOrder),
            Sku = variant.Sku.Trim(),
            SkuNormalized = CatalogText.Normalize(variant.Sku),
            Barcode = CatalogText.NullTrim(variant.Barcode),
            BarcodeNormalized = CatalogText.NormalizeBarcode(variant.Barcode),
            ModelCode = CatalogText.NullTrim(variant.ModelCode),
            OptionSignature = CatalogText.Signature(variant.Options),
            Status = StatusOnCard(newVariantProductIds[index]),
            Weight = PositiveOrNull(variant.Weight),
            Width = PositiveOrNull(variant.Width),
            Height = PositiveOrNull(variant.Height),
            Length = PositiveOrNull(variant.Length),
            Desi = PositiveOrNull(variant.Desi),
            CostPrice = PositiveOrNull(variant.CostPrice),
            DefaultListPrice = variant.DefaultListPrice,
            DefaultSalePrice = variant.DefaultSalePrice,
            CreatedAt = now,
            UpdatedAt = now
        }).ToList();
        db.ProductVariants.AddRange(newVariants);
        for (var index = 0; index < newVariants.Count; index++) db.ProductAttributeAssignments.AddRange((variantsToCreate[index].Attributes ?? []).Select(x => Assignment(tenantId, newVariants[index].ProductId, newVariants[index].Id, x)));
        // Options are kept per card: each card's new rows go into that card's option values.
        foreach (var card in newVariants.Select((variant, index) => (variant, command: variantsToCreate[index])).GroupBy(row => row.variant.ProductId))
            await PersistVariantOptionsAsync(tenantId, card.Key, [.. card.Select(row => row.variant)], [.. card.Select(row => row.command)], cancellationToken);
        await EnsureMainInventoryAsync(tenantId, newVariants, variantsToCreate.Select(x => x.OnHand).ToList(), actorUserId, correlation, now, cancellationToken);
    }

    // O15: a status the user did not change touches nothing; a changed one moves the edited product, its rows and the family products that were on the same status.
    private async Task PlanFamilyStatus(ProductSave save, CancellationToken cancellationToken)
    {
        var (tenantId, id, product, requestedStatus) = (save.TenantId, save.Id, save.Product, save.RequestedStatus);
        var (variantsToCreate, variantUpdates) = (save.VariantsToCreate, save.VariantUpdates);
        var (variantIdsToDelete, existingVariants, familyVariantProductIds) = (save.VariantIdsToDelete, save.ExistingVariants, save.FamilyVariantProductIds);
        var (changedVariantIds, newVariantProductIds, newColorCards) = (save.ChangedVariantIds, save.NewVariantProductIds, save.NewColorCards);
        // O15: the editor always sends the status it shows, which is the edited product's. A status the
        // user did not change touches nothing; a changed one moves the edited product, its rows and the
        // family products that were on the same status, never a sibling that differs (an archived colour
        // stays archived when the family is activated).
        var previousStatus = product.Status;
        var productStatus = requestedStatus ?? previousStatus;
        var statusChanged = requestedStatus is not null && productStatus != previousStatus;
        var familyStatusProductIds = statusChanged
            ? (await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && familyVariantProductIds.Contains(x.Id) && x.Id != id && x.Status == previousStatus).Select(x => x.Id).ToListAsync(cancellationToken)).ToHashSet()
            : [];
        // KATALOG-11: a save that sends no rows checked only the opened card's stored rows above. A colour card that would
        // go on sale with it but misses a required field keeps its status (as Toplu Satışa Aç skips it); the editor sends
        // every row of the model, which the check above covers.
        if (statusChanged && productStatus == ProductStatus.Active && variantUpdates.Count == 0 && variantsToCreate.Count == 0 && familyStatusProductIds.Count > 0)
        {
            var movingSiblings = await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && familyStatusProductIds.Contains(x.Id)).ToListAsync(cancellationToken);
            foreach (var incomplete in await CatalogQueries.IncompleteCardsAsync(db, tenantId, [.. movingSiblings.Select(x => x.Id)], cancellationToken)) familyStatusProductIds.Remove(incomplete.Product.Id);
        }
        // K5: other products of the model-code family whose rows this save changes are local edits too.
        var familyProductIdsToProtect = existingVariants
            .Where(variant => variant.ProductId != id && (familyStatusProductIds.Contains(variant.ProductId) || variantIdsToDelete.Contains(variant.Id) || changedVariantIds.Contains(variant.Id)))
            .Select(variant => variant.ProductId)
            .ToHashSet();
        // A colour card that gets new rows from this save is a local edit too.
        familyProductIdsToProtect.UnionWith(newVariantProductIds.Where(productId => productId != id && newColorCards.All(card => card.Id != productId)));
        // A sibling whose every row is deleted keeps no empty ACTIVE product card behind: it is archived (unless this
        // save gave it new rows of its colour).
        var emptiedFamilyProductIds = existingVariants
            .GroupBy(variant => variant.ProductId)
            .Where(group => group.Key != id && !newVariantProductIds.Contains(group.Key) && group.All(variant => variantIdsToDelete.Contains(variant.Id)))
            .Select(group => group.Key)
            .ToHashSet();
        (save.PreviousStatus, save.ProductStatus, save.StatusChanged) = (previousStatus, productStatus, statusChanged);
        (save.FamilyStatusProductIds, save.FamilyProductIdsToProtect, save.EmptiedFamilyProductIds) = (familyStatusProductIds, familyProductIdsToProtect, emptiedFamilyProductIds);
    }

    // The transaction of a variant purge: none when no row is deleted or the save already runs in one.
    private async Task<IDbContextTransaction?> BeginVariantPurgeTransaction(ProductSave save, CancellationToken cancellationToken)
    {
        var variantIdsToDelete = save.VariantIdsToDelete;
        return variantIdsToDelete.Count > 0 && db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken) : null;
    }

    // The rows named for deletion go with everything tied to them; who deleted which row is saved with the save.
    private async Task<ServiceResult<ProductView>?> PurgeDeletedVariants(ProductSave save, CancellationToken cancellationToken)
    {
        var variantIdsToDelete = save.VariantIdsToDelete;
        if (variantIdsToDelete.Count > 0)
        {
            if (await RefuseDeleteUnderLock(save, cancellationToken) is { } refused) return refused;
            await DeleteVariantRows(save, cancellationToken);
            RecordVariantDeletes(save);
        }
        return null;
    }

    // The decision on the named rows again, under the lock of their cards (B14B review): a card put on sale or linked since the check above is not deleted from.
    private async Task<ServiceResult<ProductView>?> RefuseDeleteUnderLock(ProductSave save, CancellationToken cancellationToken)
    {
        var (tenantId, mayDeleteLive) = (save.TenantId, save.MayDeleteLive);
        var (explicitDeletes, explicitDeleteCards) = (save.ExplicitDeletes, save.ExplicitDeleteCards);
        // The decision on the named variants again, under the lock of their cards (B14B review): a card put on sale or
        // linked since the check above is not deleted from.
        if (!mayDeleteLive && explicitDeletes.Length > 0)
        {
            await _deletes.LockCardsAsync(tenantId, explicitDeleteCards, cancellationToken);
            if (await _deletes.PlainDraftRefusalAsync<ProductView>(tenantId, explicitDeleteCards, explicitDeletes, cancellationToken) is { } lockedRefusal)
            {
                db.ChangeTracker.Clear(); db.ForgetGivenModelFields();
                return lockedRefusal;
            }
        }
        return null;
    }

    // The rows and everything tied to them, in one statement.
    private async Task DeleteVariantRows(ProductSave save, CancellationToken cancellationToken)
    {
        var (tenantId, variantIdsToDelete) = (save.TenantId, save.VariantIdsToDelete);
        await db.Database.ExecuteSqlInterpolatedAsync($$"""
            CREATE TEMP TABLE IF NOT EXISTS purge_variant_ids ("Id" uuid PRIMARY KEY) ON COMMIT DROP;
            TRUNCATE purge_variant_ids;
            INSERT INTO purge_variant_ids ("Id") SELECT unnest({{variantIdsToDelete.ToArray()}});

            -- Sipariş geçmişi korunur; yalnızca silinen varyantla canlı bağlantı kaldırılır.
            UPDATE sales.order_lines SET "VariantId"=NULL
            WHERE "TenantId"={{tenantId}} AND "VariantId" IN (SELECT "Id" FROM purge_variant_ids);

            DELETE FROM catalog.import_decisions
            WHERE "TenantId"={{tenantId}}
              AND "CandidateId" IN (SELECT c."Id" FROM catalog.import_match_candidates c WHERE c."TenantId"={{tenantId}} AND c."VariantId" IN (SELECT "Id" FROM purge_variant_ids));
            DELETE FROM catalog.import_match_candidates c
            WHERE c."TenantId"={{tenantId}} AND c."VariantId" IN (SELECT "Id" FROM purge_variant_ids);
            DELETE FROM catalog.field_provenance f
            WHERE f."TenantId"={{tenantId}} AND f."VariantId" IN (SELECT "Id" FROM purge_variant_ids);
            DELETE FROM catalog.external_identifier_aliases a
            WHERE a."TenantId"={{tenantId}} AND a."EntityType"='VARIANT' AND a."LocalId" IN (SELECT "Id" FROM purge_variant_ids);

            DELETE FROM inventory.channel_price_history h
            USING inventory.channel_offers o, purge_variant_ids v
            WHERE h."TenantId"={{tenantId}} AND h."OfferId"=o."Id" AND o."VariantId"=v."Id";
            DELETE FROM inventory.channel_offers o
            USING purge_variant_ids v
            WHERE o."TenantId"={{tenantId}} AND o."VariantId"=v."Id";
            DELETE FROM inventory.channel_inventory_observations o
            USING purge_variant_ids v
            WHERE o."TenantId"={{tenantId}} AND o."VariantId"=v."Id";
            DELETE FROM inventory.stock_reservations r
            USING inventory.inventory_items i, purge_variant_ids v
            WHERE r."TenantId"={{tenantId}} AND r."InventoryItemId"=i."Id" AND i."VariantId"=v."Id";
            DELETE FROM inventory.stock_ledger_entries l
            USING inventory.inventory_items i, purge_variant_ids v
            WHERE l."TenantId"={{tenantId}} AND l."InventoryItemId"=i."Id" AND i."VariantId"=v."Id";
            DELETE FROM catalog.product_change_entries c
            USING purge_variant_ids v
            WHERE c."TenantId"={{tenantId}} AND c."VariantId"=v."Id";
            DELETE FROM inventory.inventory_items i
            USING purge_variant_ids v
            WHERE i."TenantId"={{tenantId}} AND i."VariantId"=v."Id";

            DELETE FROM catalog.marketplace_listing_states s
            USING purge_variant_ids v
            WHERE s."TenantId"={{tenantId}} AND s."VariantId"=v."Id";
            DELETE FROM catalog.marketplace_variant_links l
            USING purge_variant_ids v
            WHERE l."TenantId"={{tenantId}} AND l."VariantId"=v."Id";
            DELETE FROM catalog.channel_media_order o
            USING catalog.product_media m, purge_variant_ids v
            WHERE o."TenantId"={{tenantId}} AND o."MediaId"=m."Id" AND m."VariantId"=v."Id";
            DELETE FROM catalog.product_media m
            USING purge_variant_ids v
            WHERE m."TenantId"={{tenantId}} AND m."VariantId"=v."Id";
            DELETE FROM catalog.product_attribute_assignments a
            USING purge_variant_ids v
            WHERE a."TenantId"={{tenantId}} AND a."VariantId"=v."Id";
            DELETE FROM catalog.variant_option_values x
            USING purge_variant_ids v
            WHERE x."TenantId"={{tenantId}} AND x."VariantId"=v."Id";
            DELETE FROM catalog.product_variants pv
            USING purge_variant_ids v
            WHERE pv."TenantId"={{tenantId}} AND pv."Id"=v."Id";
            """, cancellationToken);
        CatalogListGenerations.Bump(tenantId);
    }

    // Who deleted which row and when, saved with the save that deleted it (B14B review).
    private void RecordVariantDeletes(ProductSave save)
    {
        var (tenantId, actorUserId, correlation) = (save.TenantId, save.ActorUserId, save.Correlation);
        var (variantIdsToDelete, existingVariants) = (save.VariantIdsToDelete, save.ExistingVariants);
        var removedAt = timeProvider.GetUtcNow();
        foreach (var removed in existingVariants.Where(variant => variantIdsToDelete.Contains(variant.Id)).ToList())
        {
            db.Entry(removed).State = EntityState.Detached;
            existingVariants.Remove(removed);
            // Who deleted which variant and when, saved with the save that deleted it (B14B review).
            db.AuditLogs.Add(new AuditLog
            {
                TenantId = tenantId,
                ActorUserId = actorUserId,
                Action = ProductDeleteService.VariantDeletedAuditAction,
                TargetType = "ProductVariant",
                TargetId = removed.Id.ToString("D"),
                Reason = CatalogText.Truncate($"Kalıcı silindi: {removed.Sku} ({removed.OptionSignature}); ürün {removed.ProductId:D}", 512),
                CorrelationId = correlation,
                CreatedAt = removedAt
            });
        }
    }

    // The card's own fields as the save leaves them: title, brand, the model fields it gives, prices, status and the version.
    private void WriteCard(ProductSave save)
    {
        var (tenantId, id, command, product, actorUserId, correlation) = (save.TenantId, save.Id, save.Command, save.Product, save.ActorUserId, save.Correlation);
        var (modelShared, priceChangedProductIds) = (save.ModelShared, save.PriceChangedProductIds);
        var existingVariants = save.ExistingVariants;
        var (previousStatus, productStatus, statusChanged, familyStatusProductIds) = (save.PreviousStatus, save.ProductStatus, save.StatusChanged, save.FamilyStatusProductIds);
        product.Title = command.Title.Trim(); product.BrandId = command.BrandId;
        // KATALOG-14 D5 step C: the model fields the save gives (the card stores none): the editor's values, a left-out
        // warranty, delivery days or VAT keeping the model's. Given to the model only where they differ from it.
        var openedValues = new EditorModelValues(command.Description.Trim(), command.CategoryId,
            command.VatRate is decimal givenVat ? givenVat : modelShared.VatRate,
            command.VatRate is decimal ? NormalizeVatInclusion(command.VatInclusion ?? modelShared.VatInclusion) : modelShared.VatInclusion,
            command.WarrantyMonths is not null || command.ClearWarrantyMonths ? WarrantyAfterSave(command, null) : modelShared.WarrantyMonths,
            command.DeliveryDays ?? modelShared.DeliveryDays);
        var openedCurrent = new EditorModelValues(modelShared.Description, modelShared.CategoryId, modelShared.VatRate, modelShared.VatInclusion, modelShared.WarrantyMonths, modelShared.DeliveryDays);
        GiveEditorModelValues(product, openedCurrent, openedValues, ProductFamilySharedFields.All);
        var cardPricesBefore = (product.DefaultListPrice, product.DefaultSalePrice);
        if (command.DefaultListPrice is decimal defaultListPrice) product.DefaultListPrice = defaultListPrice;
        if (command.DefaultSalePrice is decimal defaultSalePrice) product.DefaultSalePrice = defaultSalePrice;
        var changedAt = timeProvider.GetUtcNow();
        // The card's own price is recorded only when no variant row of the card recorded the change already (a single
        // variant card carries the same price on both).
        if (!priceChangedProductIds.Contains(id)
            && ProductChangeLog.DefaultPrice(tenantId, id, null, cardPricesBefore, (product.DefaultListPrice, product.DefaultSalePrice), ProductChangeSources.Editor, actorUserId, correlation, changedAt) is { } cardPriceChange)
            db.ProductChangeEntries.Add(cardPriceChange);
        if (statusChanged && ProductChangeLog.Status(tenantId, id, null, previousStatus, productStatus, ProductChangeSources.Editor, actorUserId, null, correlation, changedAt) is { } statusChange)
            db.ProductChangeEntries.Add(statusChange);
        // Sent only by the editor: Guid.Empty = automatic (each variant's own Renk), a value = that colour on Trendyol.
        if (command.TrendyolWebColorValueId is Guid trendyolWebColor) product.TrendyolWebColorValueId = trendyolWebColor == Guid.Empty ? null : trendyolWebColor;
        product.BumpVersion(); product.UpdatedAt = timeProvider.GetUtcNow();
        if (command.Status != null)
        {
            product.Status = productStatus;
            foreach (var variant in existingVariants.Where(variant => statusChanged && variant.Status != productStatus && (variant.ProductId == id || familyStatusProductIds.Contains(variant.ProductId))))
            { variant.Status = productStatus; variant.UpdatedAt = product.UpdatedAt; variant.BumpVersion(); }
        }
        (save.OpenedValues, save.ChangedAt) = (openedValues, changedAt);
    }

    // The card's attributes are the ones the save sends.
    private async Task ReplaceCardAttributes(ProductSave save, CancellationToken cancellationToken)
    {
        var (tenantId, id, command) = (save.TenantId, save.Id, save.Command);
        if (command.Attributes is not null)
        {
            var currentAssignments = await db.ProductAttributeAssignments.Where(x => x.TenantId == tenantId && x.ProductId == id && x.VariantId == null).ToListAsync(cancellationToken);
            db.ProductAttributeAssignments.RemoveRange(currentAssignments);
            db.ProductAttributeAssignments.AddRange(command.Attributes.Select(x => Assignment(tenantId, id, null, x)));
        }
    }

    // K5: the other products of the family whose rows this save changes are local edits too; a sibling left without rows is archived.
    private async Task ProtectFamilyProducts(ProductSave save, CancellationToken cancellationToken)
    {
        var (tenantId, product, actorUserId, correlation) = (save.TenantId, save.Product, save.ActorUserId, save.Correlation);
        var (productStatus, changedAt) = (save.ProductStatus, save.ChangedAt);
        var (familyProductIdsToProtect, emptiedFamilyProductIds, familyStatusProductIds) = (save.FamilyProductIdsToProtect, save.EmptiedFamilyProductIds, save.FamilyStatusProductIds);
        if (familyProductIdsToProtect.Count > 0)
        {
            var siblings = await db.Products.Where(x => x.TenantId == tenantId && familyProductIdsToProtect.Contains(x.Id)).ToListAsync(cancellationToken);
            foreach (var sibling in siblings)
            {
                var siblingStatusBefore = sibling.Status;
                if (emptiedFamilyProductIds.Contains(sibling.Id)) { sibling.Status = ProductStatus.Archived; sibling.ArchivedAt ??= product.UpdatedAt; }
                else if (familyStatusProductIds.Contains(sibling.Id)) sibling.Status = productStatus;
                if (ProductChangeLog.Status(tenantId, sibling.Id, null, siblingStatusBefore, sibling.Status, ProductChangeSources.Editor, actorUserId, null, correlation, changedAt,
                        emptiedFamilyProductIds.Contains(sibling.Id) ? "Tüm varyantları silindi" : "Aynı model kodlu ürünle birlikte") is { } siblingChange)
                    db.ProductChangeEntries.Add(siblingChange);
                sibling.UpdatedAt = product.UpdatedAt;
                sibling.BumpVersion();
            }
            await CatalogLocalEdits.MarkLinksDirtyAsync(db, tenantId, familyProductIdsToProtect, CatalogLocalEdits.ProductField, cancellationToken);
        }
    }

    private async Task<ServiceError?> ValidateProductReferencesAsync(Guid tenantId, string title, Guid? categoryId, Guid? brandId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(title) || title.Trim().Length > 320) return new("PRODUCT_VALIDATION_FAILED", "Ürün başlığı geçersizdir.", 422, new Dictionary<string, string[]> { ["title"] = ["Başlık zorunludur ve en fazla 320 karakterdir."] });
        if (categoryId is Guid category && !await db.Categories.AnyAsync(x => x.TenantId == tenantId && x.Id == category && x.IsActive && x.IsLeaf, cancellationToken))
            return new("CATEGORY_LEAF_REQUIRED", "Yalnız etkin yaprak kategori seçilebilir.", 422,
            new Dictionary<string, string[]> { ["categoryId"] = ["Kategori etkin bir yaprak olmalıdır."] });
        if (brandId is Guid brand && !await db.Brands.AnyAsync(x => x.TenantId == tenantId && x.Id == brand && x.IsActive, cancellationToken))
            return new("BRAND_ACTIVE_REQUIRED", "Seçilen marka etkin değildir.", 422, new Dictionary<string, string[]> { ["brandId"] = ["Etkin marka seçin."] });
        return null;
    }

    // requireAll: false for a draft, which may still lack the category's required attributes (the values sent are checked).
    private async Task<ServiceError?> ValidateAttributesAsync(Guid tenantId, Guid? categoryId, IReadOnlyList<ProductAttributeCommand> assignments, CancellationToken cancellationToken, bool requireAll = true)
    {
        var valueValidation = await ValidateAttributeValuesAsync(tenantId, assignments, cancellationToken);
        if (valueValidation is not null) return valueValidation;
        if (categoryId is Guid category && requireAll)
        {
            var required = await db.CategoryAttributeRequirements.AsNoTracking().Where(x => x.TenantId == tenantId && x.CategoryId == category && x.IsPanelScoped && x.Role != "OPTION" && x.IsRequired)
                .Select(x => x.AttributeId).ToListAsync(cancellationToken);
            var supplied = assignments.Select(x => x.AttributeId).ToHashSet();
            if (required.Any(id => !supplied.Contains(id))) return new("REQUIRED_ATTRIBUTE_MISSING", "Kategori için zorunlu özellikler eksik.", 422, new Dictionary<string, string[]> { ["attributes"] = ["Tüm zorunlu kategori özelliklerini girin."] });
        }
        return null;
    }

    // KATALOG-9: the attribute definitions and selection values a save names, read once for all its rows (two queries)
    // instead of once per row and once per value.
    private sealed record AttributeLookup(Dictionary<Guid, AttributeDefinition> Definitions, HashSet<(Guid AttributeId, Guid ValueId)> Values);

    private async Task<AttributeLookup> AttributeLookupAsync(Guid tenantId, IEnumerable<ProductAttributeCommand> assignments, CancellationToken cancellationToken)
    {
        var all = assignments.ToList();
        var ids = all.Select(x => x.AttributeId).Distinct().ToArray();
        var valueIds = all.Where(x => x.ValueId is not null).Select(x => x.ValueId!.Value).Distinct().ToArray();
        var definitions = ids.Length == 0 ? [] : await db.AttributeDefinitions.AsNoTracking().Where(x => x.TenantId == tenantId && ids.Contains(x.Id) && x.IsActive).ToDictionaryAsync(x => x.Id, cancellationToken);
        var values = valueIds.Length == 0
            ? []
            : (await db.AttributeValues.AsNoTracking().Where(x => x.TenantId == tenantId && valueIds.Contains(x.Id) && x.IsActive).Select(x => new { x.AttributeId, x.Id }).ToListAsync(cancellationToken))
                .Select(x => (x.AttributeId, x.Id)).ToHashSet();
        return new(definitions, values);
    }

    private async Task<ServiceError?> ValidateAttributeValuesAsync(Guid tenantId, IReadOnlyList<ProductAttributeCommand> assignments, CancellationToken cancellationToken, AttributeLookup? lookup = null)
    {
        if (assignments.Count == 0) return null;
        lookup ??= await AttributeLookupAsync(tenantId, assignments, cancellationToken);
        var ids = assignments.Select(x => x.AttributeId).Distinct().ToArray();
        var definitions = lookup.Definitions;
        if (ids.Any(id => !definitions.ContainsKey(id))) return new("ATTRIBUTE_INVALID", "Etkin olmayan veya bulunmayan ürün özelliği var.", 422,
            new Dictionary<string, string[]> { ["attributes"] = ["Tüm özellikler etkin ve aynı tenant içinde olmalıdır."] });
        foreach (var group in assignments.GroupBy(x => x.AttributeId))
        {
            var definition = definitions[group.Key];
            if (definition.DataType != AttributeDataType.MultiSelect && group.Count() > 1) return new("ATTRIBUTE_ASSIGNMENT_AMBIGUOUS", $"'{definition.Name}' yalnız bir değer kabul eder.", 422);
            var selectedValues = group.Where(x => x.ValueId is not null).Select(x => x.ValueId!.Value).ToList();
            if (selectedValues.Distinct().Count() != selectedValues.Count) return new("ATTRIBUTE_VALUE_DUPLICATE", $"'{definition.Name}' içinde aynı değer tekrarlanamaz.", 422);
        }
        foreach (var assignment in assignments)
        {
            var textValue = string.IsNullOrWhiteSpace(assignment.TextValue) ? null : assignment.TextValue;
            var count = new object?[] { assignment.ValueId, textValue, assignment.NumberValue, assignment.BooleanValue }.Count(x => x is not null);
            if (count != 1) return new("ATTRIBUTE_TYPED_VALUE_REQUIRED", "Her özellik ataması tam bir tipli değer ister.", 422,
                new Dictionary<string, string[]> { ["attributes"] = ["valueId, textValue, numberValue, booleanValue alanlarından tam biri dolu olmalıdır."] });
            var definition = definitions[assignment.AttributeId];
            var typeMatches = definition.DataType switch
            {
                AttributeDataType.Text => textValue is not null,
                AttributeDataType.Number => assignment.NumberValue is not null,
                AttributeDataType.Boolean => assignment.BooleanValue is not null,
                AttributeDataType.SingleSelect or AttributeDataType.MultiSelect => assignment.ValueId is not null,
                _ => false
            };
            if (!typeMatches) return new("ATTRIBUTE_TYPE_MISMATCH", "Özellik değeri tanımlı veri tipiyle eşleşmiyor.", 422);
            if (assignment.ValueId is Guid valueId && !lookup.Values.Contains((assignment.AttributeId, valueId))) return new("ATTRIBUTE_VALUE_INVALID", "Seçim değeri özelliğe ait veya etkin değil.", 422);
        }
        return null;
    }

    private async Task<ServiceError?> ValidateVariantOptionsAsync(Guid tenantId, Guid? categoryId, IReadOnlyList<CreateVariantCommand> variants, CancellationToken cancellationToken)
    {
        var keys = variants.SelectMany(x => x.Options?.Keys ?? Array.Empty<string>())
            .Select(CatalogText.Normalize)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (keys.Length > 2) return new("OPTION_LIMIT_EXCEEDED", "Bir ürün en fazla 2 seçenek grubu kullanabilir.", 422, new Dictionary<string, string[]> { ["variants"] = ["Seçenek gruplarını en fazla 2 başlıkla sınırlayın."] });
        if (categoryId is not Guid category) return null;
        var configuredOptionNames = await (from requirement in db.CategoryAttributeRequirements.AsNoTracking()
                                           join attribute in db.AttributeDefinitions.AsNoTracking() on new { requirement.TenantId, requirement.AttributeId } equals new { attribute.TenantId, AttributeId = attribute.Id }
                                           where requirement.TenantId == tenantId && requirement.CategoryId == category && requirement.Role == "OPTION"
                                           select attribute.Name).ToListAsync(cancellationToken);
        if (configuredOptionNames.Count > 0)
        {
            var allowed = configuredOptionNames.Select(CatalogText.Normalize).ToHashSet(StringComparer.Ordinal);
            if (keys.Any(key => !allowed.Contains(key)))
                return new("OPTION_MAPPING_REQUIRED", "Ürün seçenekleri Eşleştirmeler › Kategori Eşleme › Ürün Seçenekleri bölümünde tanımlanan başlıklardan seçilmelidir.", 422,
                new Dictionary<string, string[]> { ["variants"] = ["Seçenek başlıklarını önce kategori eşlemesinde OPTION olarak işaretleyin."] });
        }
        return null;
    }

    private async Task PersistVariantOptionsAsync(Guid tenantId, Guid productId, IReadOnlyList<ProductVariant> variants, IReadOnlyList<CreateVariantCommand> commands, CancellationToken cancellationToken)
    {
        var optionRows = commands.SelectMany((command, index) => (command.Options ?? new Dictionary<string, string>()).Select(pair => (command, index, pair.Key, pair.Value)))
            .Where(row => !string.IsNullOrWhiteSpace(row.Key) && !string.IsNullOrWhiteSpace(row.Value))
            .GroupBy(row => CatalogText.Normalize(row.Key), StringComparer.Ordinal)
            .Take(2)
            .ToList();
        foreach (var optionGroup in optionRows)
        {
            var first = optionGroup.First();
            var optionKeys = CatalogText.LookupKeys(first.Key);
            var option = db.ProductOptions.Local.FirstOrDefault(x => x.TenantId == tenantId && x.ProductId == productId && CatalogKeyNormalizer.SameKey(x.NormalizedKey, optionGroup.Key))
                ?? await db.ProductOptions.Where(x => x.TenantId == tenantId && x.ProductId == productId && optionKeys.Contains(x.NormalizedKey))
                    .OrderBy(x => x.NormalizedKey == optionGroup.Key ? 0 : 1).ThenBy(x => x.Id).FirstOrDefaultAsync(cancellationToken);
            if (option is null)
            {
                option = new ProductOption { Id = Guid.CreateVersion7(), TenantId = tenantId, ProductId = productId, Label = first.Key.Trim(), NormalizedKey = optionGroup.Key, SortOrder = optionRows.IndexOf(optionGroup) };
                db.ProductOptions.Add(option);
            }
            foreach (var row in optionGroup)
            {
                var valueKey = CatalogText.Normalize(row.Value);
                var valueKeys = CatalogText.LookupKeys(row.Value);
                var optionValue = db.ProductOptionValues.Local.FirstOrDefault(x => x.TenantId == tenantId && x.OptionId == option.Id && CatalogKeyNormalizer.SameKey(x.NormalizedKey, valueKey))
                    ?? await db.ProductOptionValues.Where(x => x.TenantId == tenantId && x.OptionId == option.Id && valueKeys.Contains(x.NormalizedKey))
                        .OrderBy(x => x.NormalizedKey == valueKey ? 0 : 1).ThenBy(x => x.Id).FirstOrDefaultAsync(cancellationToken);
                if (optionValue is null)
                {
                    optionValue = new ProductOptionValue
                    {
                        Id = Guid.CreateVersion7(),
                        TenantId = tenantId,
                        OptionId = option.Id,
                        Label = row.Value.Trim(),
                        NormalizedKey = valueKey,
                        SortOrder = optionGroup.Select(x => CatalogText.Normalize(x.Value)).Distinct(StringComparer.Ordinal).ToList().IndexOf(valueKey)
                    };
                    db.ProductOptionValues.Add(optionValue);
                }
                var variant = variants[row.index];
                var variantOption = db.VariantOptionValues.Local.FirstOrDefault(x => x.TenantId == tenantId && x.VariantId == variant.Id && x.OptionId == option.Id)
                    ?? await db.VariantOptionValues.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.VariantId == variant.Id && x.OptionId == option.Id, cancellationToken);
                if (variantOption is null)
                    db.VariantOptionValues.Add(new VariantOptionValue { Id = Guid.CreateVersion7(), TenantId = tenantId, VariantId = variant.Id, OptionId = option.Id, OptionValueId = optionValue.Id });
                else variantOption.OptionValueId = optionValue.Id;
            }
        }
    }

    // The new colour cards of a family save (ProductFamilyNewColorCard): each takes the opened card's product fields as this
    // save leaves them and its card attributes, a colour attribute (Renk on the card) with the new colour's own value, or
    // left out when that attribute has no such value. They are added to the same SaveChanges as their variants.
    private async Task AddNewColorCardsAsync(Guid tenantId, Product opened, UpdateProductCommand command, IReadOnlyList<ProductVariant> openedRows,
        IReadOnlyList<ProductAttributeCommand> openedAttributes, IReadOnlyList<(Guid Id, string Color)> cards, ProductStatus status, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var openedColors = openedRows.Select(row => ProductFamilyColorOrder.ColorOf(row.OptionSignature)).OfType<string>().DistinctBy(color => CatalogKeyNormalizer.Key(color, 120)).ToList();
        var openedColor = openedColors.Count == 1 ? openedColors[0] : null;
        var attributeIds = openedAttributes.Select(attribute => attribute.AttributeId).Distinct().ToArray();
        var attributeNames = attributeIds.Length == 0 ? [] : await db.AttributeDefinitions.AsNoTracking().Where(x => x.TenantId == tenantId && attributeIds.Contains(x.Id)).Select(x => new { x.Id, x.Name }).ToListAsync(cancellationToken);
        var colorAttributeIds = attributeNames.Where(x => VariantOptionSignature.IsColorName(x.Name) || VariantOptionSignature.IsWebColorName(x.Name)).Select(x => x.Id).ToHashSet();
        var colorValues = colorAttributeIds.Count == 0 ? [] : await db.AttributeValues.AsNoTracking().Where(x => x.TenantId == tenantId && colorAttributeIds.Contains(x.AttributeId) && x.IsActive)
            .Select(x => new { x.Id, x.AttributeId, x.Value, x.SortOrder }).ToListAsync(cancellationToken);
        // KATALOG-14 D5 step B2a: a value the command leaves out is the model's (EffectiveCatalog, as stored before this save),
        // never the opened card's copy.
        var shared = await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && x.Id == opened.Id)
            .Select(x => new { x.WarrantyMonths, x.DeliveryDays, x.VatRate, x.VatInclusion }).SingleAsync(cancellationToken);
        foreach (var (cardId, color) in cards)
        {
            db.Products.Add(new Product
            {
                Id = cardId,
                TenantId = tenantId,
                Title = ProductFamilyNewColorCard.Title(command.Title, openedColor, color),
                Description = command.Description.Trim(),
                BrandId = command.BrandId,
                CategoryId = command.CategoryId,
                DefaultListPrice = command.DefaultListPrice ?? opened.DefaultListPrice,
                DefaultSalePrice = command.DefaultSalePrice ?? opened.DefaultSalePrice,
                WarrantyMonths = WarrantyAfterSave(command, shared.WarrantyMonths),
                DeliveryDays = command.DeliveryDays ?? shared.DeliveryDays ?? ProductDeliveryDays.Default,
                TrendyolWebColorValueId = null,
                VatRate = command.VatRate ?? shared.VatRate,
                VatInclusion = command.VatRate is not null ? NormalizeVatInclusion(command.VatInclusion ?? shared.VatInclusion) : shared.VatInclusion,
                Status = status,
                ArchivedAt = status == ProductStatus.Archived ? now : null,
                CreatedAt = now,
                UpdatedAt = now
            });
            var colorAttributesDone = new HashSet<Guid>();
            foreach (var attribute in openedAttributes)
            {
                if (!colorAttributeIds.Contains(attribute.AttributeId))
                {
                    db.ProductAttributeAssignments.Add(Assignment(tenantId, cardId, null, attribute));
                    continue;
                }
                // A colour attribute holds the new card's one colour, however many values the opened card had in it.
                if (!colorAttributesDone.Add(attribute.AttributeId)) continue;
                if (attribute.ValueId is null && !string.IsNullOrWhiteSpace(attribute.TextValue))
                {
                    db.ProductAttributeAssignments.Add(Assignment(tenantId, cardId, null, attribute with { TextValue = color }));
                    continue;
                }
                var value = colorValues.Where(x => x.AttributeId == attribute.AttributeId && CatalogKeyNormalizer.SameKey(x.Value, color, 320)).OrderBy(x => x.SortOrder).ThenBy(x => x.Id).FirstOrDefault();
                if (value is not null) db.ProductAttributeAssignments.Add(Assignment(tenantId, cardId, null, attribute with { ValueId = value.Id, TextValue = null }));
            }
        }
    }

    // Every new variant gets its MAIN stock row; an opening stock is saved with it, together with its opening ledger row
    // (Açılış Stoğu), in the same save. A new variant sells nowhere yet, so nothing goes to a marketplace.
    private async Task EnsureMainInventoryAsync(Guid tenantId, IReadOnlyList<ProductVariant> variants, IReadOnlyList<decimal?> openingStocks, Guid? actorUserId, string correlationId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var location = await db.InventoryLocations.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Code == "MAIN", cancellationToken);
        if (location is null) { location = new InventoryLocation { Id = Guid.CreateVersion7(), TenantId = tenantId, Code = "MAIN", Name = "Ana Depo", Status = "ACTIVE", Priority = 1 }; db.InventoryLocations.Add(location); }
        for (var index = 0; index < variants.Count; index++)
        {
            var variant = variants[index];
            var opening = decimal.Round(index < openingStocks.Count ? openingStocks[index] ?? 0m : 0m, 4, MidpointRounding.ToEven);
            var item = new InventoryItem { Id = Guid.CreateVersion7(), TenantId = tenantId, VariantId = variant.Id, LocationCode = "MAIN", OnHand = opening, Reserved = 0, Available = InventoryProjection.Available(opening, 0) };
            db.InventoryItems.Add(item);
            if (OpeningStockLedger.FromEditor(tenantId, item.Id, variant.Id, opening, actorUserId, correlationId, now) is { } openingRow) db.StockLedgerEntries.Add(openingRow);
        }
    }
}
