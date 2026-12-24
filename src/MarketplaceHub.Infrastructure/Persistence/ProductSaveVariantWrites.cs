using System.Data;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using static MarketplaceHub.Infrastructure.Persistence.ProductEditorRules;

namespace MarketplaceHub.Infrastructure.Persistence;

// The product editor save's variant and card writes (split out of ProductEditorSaveService, 19 Dec 2026): variant updates and
// their option rows and attributes, new variants and colour cards, the family status plan, the variant purge, the card itself,
// its attributes and the family's protection. Statements, order, locks and transactions are those of the service's steps.
internal sealed class ProductSaveVariantWrites(AppDbContext db, TimeProvider timeProvider, ProductDeleteService deletes)
{
    private readonly ProductDeleteService _deletes = deletes;
    private readonly ProductSaveReferences references = new(db);
    // The rows the save updates, in the order the save checks and writes them.
    internal async Task<ServiceResult<ProductView>?> ApplyVariantUpdates(ProductSave save, CancellationToken cancellationToken)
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
        var updateAttributes = await ProductAttributeValueRules.LookupAsync(db, tenantId, optionUpdates.SelectMany(update => update.Attributes ?? []), cancellationToken);
        foreach (var update in optionUpdates)
        {
            var attributeValidation = await ProductAttributeValueRules.ValidateAsync(db, tenantId, update.Attributes ?? [], cancellationToken, updateAttributes);
            if (attributeValidation is not null) return ServiceResult<ProductView>.Fail(attributeValidation.Code, attributeValidation.Message, attributeValidation.Status, attributeValidation.FieldErrors);
        }
        if (optionUpdates.Count > 0)
        {
            var optionValidation = await references.ValidateVariantOptionsAsync(tenantId, command.CategoryId,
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
            var optionCommands = productOptionUpdates.Select(update => new CreateVariantCommand(update.Sku, update.Barcode, update.ModelCode, update.Options, Attributes: update.Attributes)).ToList();
            var written = await references.PersistVariantOptionsAsync(tenantId, productOptionUpdates.Key, updatedRows, optionCommands, cancellationToken);
            // Removed only after the write: a row marked for deletion first was found again by its option, given its value and
            // still deleted, which left the variant without its colour and size.
            db.VariantOptionValues.RemoveRange(currentOptions.Where(row => !written.Contains(row)));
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
    internal async Task<ServiceResult<ProductView>?> CreateVariants(ProductSave save, CancellationToken cancellationToken)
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
        var newRowAttributes = await ProductAttributeValueRules.LookupAsync(db, tenantId, variantsToCreate.SelectMany(variant => variant.Attributes ?? []), cancellationToken);
        foreach (var variant in variantsToCreate)
        {
            var variantAttributeValidation = await ProductAttributeValueRules.ValidateAsync(db, tenantId, variant.Attributes ?? [], cancellationToken, newRowAttributes);
            if (variantAttributeValidation is not null) return ServiceResult<ProductView>.Fail(variantAttributeValidation.Code, variantAttributeValidation.Message, variantAttributeValidation.Status, variantAttributeValidation.FieldErrors);
        }
        var optionValidation = await references.ValidateVariantOptionsAsync(tenantId, command.CategoryId, variantsToCreate, cancellationToken);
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

    // The category's required attributes each new row has (its own or the card's): its options (Renk, Beden) always, the others
    // only when a draft goes on sale (ProductSaveChecks: a card already out of draft saves without them).
    private async Task<ServiceResult<ProductView>?> CheckRequiredAttributesOfNewVariants(ProductSave save, CancellationToken cancellationToken)
    {
        var (tenantId, id, command, leavesDraft) = (save.TenantId, save.Id, save.Command, save.LeavesDraft);
        var variantsToCreate = save.VariantsToCreate;
        var globalAssignments = command.Attributes ?? await db.ProductAttributeAssignments.AsNoTracking().Where(x => x.TenantId == tenantId && x.ProductId == id && x.VariantId == null)
            .Select(x => new ProductAttributeCommand(x.AttributeId, x.ValueId, x.TextValue, x.NumberValue, x.BooleanValue, x.SortOrder)).ToListAsync(cancellationToken);
        if (command.CategoryId is Guid categoryId)
        {
            var required = (await references.RequiredAttributesAsync(tenantId, categoryId, withOptions: true, cancellationToken)).Where(attribute => leavesDraft || attribute.IsOption).ToList();
            var globalIds = globalAssignments.Select(x => x.AttributeId).ToHashSet();
            for (var index = 0; index < variantsToCreate.Count; index++)
            {
                var supplied = globalIds.Concat((variantsToCreate[index].Attributes ?? []).Select(x => x.AttributeId)).ToHashSet();
                if (ProductSaveReferences.MissingNames(required, supplied) is { } missing)
                    return ServiceResult<ProductView>.Fail("REQUIRED_ATTRIBUTE_MISSING", $"{index + 1}. varyant için kategori zorunlu özellikleri eksik: {missing}.", 422,
                        new Dictionary<string, string[]> { ["variantsToCreate"] = [$"{index + 1}. varyant için zorunlu özellikleri seçin: {missing}."] });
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
        if (newColorCards.Count > 0) await references.AddNewColorCardsAsync(tenantId, product, command, existingVariants.Where(variant => variant.ProductId == id).ToList(), globalAssignments, newColorCards, newVariantStatus, now, cancellationToken);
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
            await references.PersistVariantOptionsAsync(tenantId, card.Key, [.. card.Select(row => row.variant)], [.. card.Select(row => row.command)], cancellationToken);
        await references.EnsureMainInventoryAsync(tenantId, newVariants, variantsToCreate.Select(x => x.OnHand).ToList(), actorUserId, correlation, now, cancellationToken);
    }

    // O15: a status the user did not change touches nothing; a changed one moves the edited product, its rows and the family products that were on the same status.
    internal async Task PlanFamilyStatus(ProductSave save, CancellationToken cancellationToken)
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
    internal async Task<IDbContextTransaction?> BeginVariantPurgeTransaction(ProductSave save, CancellationToken cancellationToken)
    {
        var variantIdsToDelete = save.VariantIdsToDelete;
        return variantIdsToDelete.Count > 0 && db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken) : null;
    }

    // The rows named for deletion go with everything tied to them; who deleted which row is saved with the save.
    internal async Task<ServiceResult<ProductView>?> PurgeDeletedVariants(ProductSave save, CancellationToken cancellationToken)
    {
        var variantIdsToDelete = save.VariantIdsToDelete;
        if (variantIdsToDelete.Count > 0)
        {
            if (await RefuseDeleteUnderLock(save, cancellationToken) is { } refused) return refused;
            // The stock history again, inside the purge's transaction: an order that took one of the rows since the check keeps it.
            if (await _deletes.VariantDeleteBlockAsync<ProductView>(save.TenantId, save.ExplicitDeleteCards, save.ExplicitDeletes, variantIdsToDelete, cancellationToken) is { } blocked)
            {
                db.ChangeTracker.Clear(); db.ForgetGivenModelFields();
                return blocked;
            }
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
    internal void WriteCard(ProductSave save)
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
        references.GiveEditorModelValues(product, openedCurrent, openedValues, ProductFamilySharedFields.All);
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
            product.ArchivedAt = ArchivedAtAfter(product, productStatus, statusChanged, product.UpdatedAt);
            foreach (var variant in existingVariants.Where(variant => statusChanged && variant.Status != productStatus && (variant.ProductId == id || familyStatusProductIds.Contains(variant.ProductId))))
            { variant.Status = productStatus; variant.UpdatedAt = product.UpdatedAt; variant.BumpVersion(); }
        }
        (save.OpenedValues, save.ChangedAt) = (openedValues, changedAt);
    }

    // When the card was closed, as Toplu Satışa Aç / Kapat writes it: a card that is not closed holds no closing time (one left
    // behind kept its variants out of Eksik Teklifleri Aç); a card already closed keeps what it has.
    private static DateTimeOffset? ArchivedAtAfter(Product card, ProductStatus status, bool statusChanged, DateTimeOffset now) =>
        status != ProductStatus.Archived ? null : statusChanged ? card.ArchivedAt ?? now : card.ArchivedAt;

    // The card's attributes are the ones the save sends.
    internal async Task ReplaceCardAttributes(ProductSave save, CancellationToken cancellationToken)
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
    internal async Task ProtectFamilyProducts(ProductSave save, CancellationToken cancellationToken)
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
                else if (familyStatusProductIds.Contains(sibling.Id)) { sibling.Status = productStatus; sibling.ArchivedAt = ArchivedAtAfter(sibling, productStatus, statusChanged: true, product.UpdatedAt); }
                if (ProductChangeLog.Status(tenantId, sibling.Id, null, siblingStatusBefore, sibling.Status, ProductChangeSources.Editor, actorUserId, null, correlation, changedAt,
                        emptiedFamilyProductIds.Contains(sibling.Id) ? "Tüm varyantları silindi" : "Aynı model kodlu ürünle birlikte") is { } siblingChange)
                    db.ProductChangeEntries.Add(siblingChange);
                sibling.UpdatedAt = product.UpdatedAt;
                sibling.BumpVersion();
            }
            await CatalogLocalEdits.MarkLinksDirtyAsync(db, tenantId, familyProductIdsToProtect, CatalogLocalEdits.ProductField, cancellationToken);
        }
    }
}
