using System.Data;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using static MarketplaceHub.Infrastructure.Persistence.ProductEditorRules;

namespace MarketplaceHub.Infrastructure.Persistence;

// The product editor save's loading and checks before anything is written (split out of ProductEditorSaveService, 19 Dec 2026):
// the card, its fields, model fields and references, the family's variants, the variant deletes and the required fields and codes.
// Each step reads or refuses over the ProductSave state exactly as it did inside the service.
internal sealed class ProductSaveChecks(AppDbContext db, ProductDeleteService deletes)
{
    private readonly ProductDeleteService _deletes = deletes;
    private readonly ProductSaveReferences references = new(db);
    // The stored card the save applies to; a card that is gone is not found, one changed since the editor read it is a precondition failure (412).
    internal async Task<ServiceResult<ProductView>?> LoadProductToUpdate(ProductSave save, CancellationToken cancellationToken)
    {
        var (tenantId, id, expectedVersion) = (save.TenantId, save.Id, save.ExpectedVersion);
        var product = await db.Products.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken);
        if (product is null) return CatalogResults.NotFound<ProductView>();
        if (product.Version != expectedVersion) return CatalogResults.Precondition<ProductView>(product.Version);
        save.Product = product;
        return null;
    }

    // The card's own fields: prices, warranty, delivery days and the status the save asks for (an unknown one is refused, a draft only for a draft).
    internal ServiceResult<ProductView>? CheckCardFields(ProductSave save)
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
        save.LeavesDraft = product.Status == ProductStatus.Draft && !keepsDraft;
        return null;
    }

    // What the card holds today of its model's fields, the VAT and Web Color the save names, the prices together, and the references and attributes it names.
    internal async Task<ServiceResult<ProductView>?> CheckModelFieldsAndReferences(ProductSave save, CancellationToken cancellationToken)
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
        var validation = await references.ValidateProductReferencesAsync(tenantId, command.Title, command.CategoryId, command.BrandId, cancellationToken);
        if (validation is not null) return ServiceResult<ProductView>.Fail(validation.Code, validation.Message, validation.Status, validation.FieldErrors);
        if (command.Attributes is not null)
        {
            // An empty required attribute stops only a draft going on sale (owner, 23 Dec 2026). A card already out of draft saves
            // without it: the editor names it, and a marketplace request that needs it stays behind (RequiredAttributeGaps).
            var attributeValidation = await references.ValidateAttributesAsync(tenantId, command.CategoryId, command.Attributes, cancellationToken, requireAll: save.LeavesDraft);
            if (attributeValidation is not null) return ServiceResult<ProductView>.Fail(attributeValidation.Code, attributeValidation.Message, attributeValidation.Status, attributeValidation.FieldErrors);
        }
        save.ModelShared = modelShared;
        return null;
    }

    // The new and updated rows alone: costs, opening stock, desi and row prices.
    internal ServiceResult<ProductView>? CheckVariantFields(ProductSave save)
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
    internal async Task LoadFamilyVariants(ProductSave save, CancellationToken cancellationToken)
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
    internal async Task<ServiceResult<ProductView>?> CheckVariantDeletes(ProductSave save, CancellationToken cancellationToken)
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
    internal async Task RemovePlaceholderRows(ProductSave save, CancellationToken cancellationToken)
    {
        var tenantId = save.TenantId;
        var (variantsToCreate, variantUpdates) = (save.VariantsToCreate, save.VariantUpdates);
        var (variantIdsToDelete, existingVariants, placeholderIdsToDelete) = (save.VariantIdsToDelete, save.ExistingVariants, save.PlaceholderIdsToDelete);
        if (placeholderIdsToDelete.Count > 0)
            variantIdsToDelete.AddRange(await _deletes.RemovablePlaceholderVariantIdsAsync(tenantId, existingVariants, placeholderIdsToDelete, variantIdsToDelete, variantsToCreate.Count,
                variantUpdates.Select(update => update.Id).ToHashSet(), cancellationToken));
    }

    // The required fields of a card that stays on sale or closed (see the comment on the rows below).
    internal async Task<ServiceResult<ProductView>?> CheckRequiredFields(ProductSave save, CancellationToken cancellationToken)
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
    internal ServiceResult<ProductView>? CheckModelCodes(ProductSave save)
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
    internal ServiceResult<ProductView>? CheckCodesInSave(ProductSave save)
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
    internal ServiceResult<ProductView>? CheckVariantRows(ProductSave save)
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
}
