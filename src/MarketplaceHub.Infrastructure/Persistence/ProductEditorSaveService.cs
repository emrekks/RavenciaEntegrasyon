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
    private readonly ProductSaveReferences references = new(db);
    private readonly ProductSaveChecks checks = new(db, deletes);
    private readonly ProductSaveVariantWrites writes = new(db, timeProvider, deletes);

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
        var validation = await references.ValidateProductReferencesAsync(tenantId, command.Title, command.CategoryId, command.BrandId, cancellationToken);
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
        var createAttributes = await ProductAttributeValueRules.LookupAsync(db, tenantId, globalAssignments.Concat(command.Variants.SelectMany(variant => variant.Attributes ?? [])), cancellationToken);
        var globalAttributeValidation = await ProductAttributeValueRules.ValidateAsync(db, tenantId, globalAssignments, cancellationToken, createAttributes);
        if (globalAttributeValidation is not null) return ServiceResult<ProductView>.Fail(globalAttributeValidation.Code, globalAttributeValidation.Message, globalAttributeValidation.Status, globalAttributeValidation.FieldErrors);
        foreach (var variant in command.Variants)
        {
            var variantAttributeValidation = await ProductAttributeValueRules.ValidateAsync(db, tenantId, variant.Attributes ?? [], cancellationToken, createAttributes);
            if (variantAttributeValidation is not null) return ServiceResult<ProductView>.Fail(variantAttributeValidation.Code, variantAttributeValidation.Message, variantAttributeValidation.Status, variantAttributeValidation.FieldErrors);
        }
        var optionValidation = await references.ValidateVariantOptionsAsync(tenantId, command.CategoryId, command.Variants, cancellationToken);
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
        await references.PersistVariantOptionsAsync(tenantId, product.Id, variants, command.Variants, cancellationToken);
        await references.EnsureMainInventoryAsync(tenantId, variants, command.Variants.Select(x => x.OnHand).ToList(), actorUserId,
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
            if (write ? references.GiveEditorModelValues(sibling, current, openedValues, fields, warranty) : EditorModelValuesDiffer(current, openedValues, fields, warranty))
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
        if (await checks.LoadProductToUpdate(save, cancellationToken) is { } notLoaded) return notLoaded;
        var product = save.Product;
        if (checks.CheckCardFields(save) is { } cardRefused) return cardRefused;
        if (await checks.CheckModelFieldsAndReferences(save, cancellationToken) is { } fieldsRefused) return fieldsRefused;
        if (checks.CheckVariantFields(save) is { } rowsRefused) return rowsRefused;
        await checks.LoadFamilyVariants(save, cancellationToken);
        var familyVariantProductIds = save.FamilyVariantProductIds;
        if (await checks.CheckVariantDeletes(save, cancellationToken) is { } deleteRefused) return deleteRefused;
        await checks.RemovePlaceholderRows(save, cancellationToken);
        if (await checks.CheckRequiredFields(save, cancellationToken) is { } requiredRefused) return requiredRefused;
        if (checks.CheckModelCodes(save) is { } codeRefused) return codeRefused;
        if (checks.CheckCodesInSave(save) is { } duplicateRefused) return duplicateRefused;
        if (checks.CheckVariantRows(save) is { } rowRefused) return rowRefused;
        if (save.VariantUpdates.Count > 0 && await writes.ApplyVariantUpdates(save, cancellationToken) is { } updateRefused) return updateRefused;
        if (save.VariantsToCreate.Count > 0 && await writes.CreateVariants(save, cancellationToken) is { } createRefused) return createRefused;
        await writes.PlanFamilyStatus(save, cancellationToken);
        await using var variantPurgeTransaction = await writes.BeginVariantPurgeTransaction(save, cancellationToken);
        if (await writes.PurgeDeletedVariants(save, cancellationToken) is { } purgeRefused) return purgeRefused;
        writes.WriteCard(save);
        var openedValues = save.OpenedValues;
        await writes.ReplaceCardAttributes(save, cancellationToken);
        if (!await ApplyFamilySharedFieldsAsync(tenantId, product, openedValues, command, familyVariantProductIds, cancellationToken))
        {
            // Nothing is saved: the tracked changes and the given model fields are dropped and a started variant purge rolls
            // back on dispose.
            db.ChangeTracker.Clear(); db.ForgetGivenModelFields();
            return CatalogResults.Conflict<ProductView>(FamilyChangedCode, FamilyChangedMessage);
        }
        await MarkMarketplaceLinksDirtyAsync(tenantId, id, cancellationToken);
        await writes.ProtectFamilyProducts(save, cancellationToken);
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
}
