using System.Data;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using static MarketplaceHub.Infrastructure.Persistence.ProductEditorRules;

namespace MarketplaceHub.Infrastructure.Persistence;

// The product editor save's reference checks and shared writes (split out of ProductEditorSaveService, 19 Dec 2026): the
// title, category, brand, attribute and variant option checks, the variant option rows, the new colour cards, the main inventory
// rows and the model fields a card is given. Stateless over the scope's DbContext; the save service and its stage classes each
// build one.
internal sealed class ProductSaveReferences(AppDbContext db)
{
    internal bool GiveEditorModelValues(Product card, EditorModelValues current, EditorModelValues values, IReadOnlyCollection<string> fields, bool warranty = true)
    {
        var given = false;
        if (fields.Contains(ProductFamilySharedFields.Description) && current.Description != values.Description) { db.GiveModelDescription(card, values.Description); given = true; }
        if (fields.Contains(ProductFamilySharedFields.Category) && current.CategoryId != values.CategoryId) { db.GiveModelCategory(card, values.CategoryId); given = true; }
        if (fields.Contains(ProductFamilySharedFields.Vat) && (current.VatRate, current.VatInclusion) != (values.VatRate, values.VatInclusion)) { db.GiveModelVat(card, values.VatRate, values.VatInclusion); given = true; }
        if (warranty && fields.Contains(ProductFamilySharedFields.Warranty) && current.WarrantyMonths != values.WarrantyMonths) { db.GiveModelWarranty(card, values.WarrantyMonths); given = true; }
        if (fields.Contains(ProductFamilySharedFields.DeliveryDays) && current.DeliveryDays != values.DeliveryDays) { db.GiveModelDeliveryDays(card, values.DeliveryDays); given = true; }
        return given;
    }

    internal async Task<ServiceError?> ValidateProductReferencesAsync(Guid tenantId, string title, Guid? categoryId, Guid? brandId, CancellationToken cancellationToken)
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
    internal async Task<ServiceError?> ValidateAttributesAsync(Guid tenantId, Guid? categoryId, IReadOnlyList<ProductAttributeCommand> assignments, CancellationToken cancellationToken, bool requireAll = true)
    {
        var valueValidation = await ProductAttributeValueRules.ValidateAsync(db, tenantId, assignments, cancellationToken);
        if (valueValidation is not null) return valueValidation;
        if (categoryId is Guid category && requireAll)
        {
            var required = await RequiredAttributesAsync(tenantId, category, withOptions: false, cancellationToken);
            if (MissingNames(required, assignments.Select(x => x.AttributeId).ToHashSet()) is { } missing)
                return new("REQUIRED_ATTRIBUTE_MISSING", $"Kategori için zorunlu özellikler eksik: {missing}.", 422, new Dictionary<string, string[]> { ["attributes"] = [$"Zorunlu kategori özelliklerini girin: {missing}."] });
        }
        return null;
    }

    internal sealed record RequiredAttribute(Guid Id, string Name, bool IsOption);

    // The attributes the category requires, in the order its form shows them; withOptions: its variant options too.
    internal Task<List<RequiredAttribute>> RequiredAttributesAsync(Guid tenantId, Guid categoryId, bool withOptions, CancellationToken cancellationToken) =>
        (from requirement in db.CategoryAttributeRequirements.AsNoTracking()
         join attribute in db.AttributeDefinitions.AsNoTracking() on new { requirement.TenantId, requirement.AttributeId } equals new { attribute.TenantId, AttributeId = attribute.Id }
         where requirement.TenantId == tenantId && requirement.CategoryId == categoryId && requirement.IsRequired
             && (withOptions ? requirement.IsPanelScoped || requirement.Role == "OPTION" : requirement.IsPanelScoped && requirement.Role != "OPTION")
         orderby requirement.DisplayOrder, attribute.Name, attribute.Id
         select new RequiredAttribute(attribute.Id, attribute.Name, requirement.Role == "OPTION")).ToListAsync(cancellationToken);

    // The names of the required attributes without a value, for the refusal; null when none is missing.
    internal static string? MissingNames(IReadOnlyCollection<RequiredAttribute> required, HashSet<Guid> supplied)
    {
        var missing = required.Where(attribute => !supplied.Contains(attribute.Id)).Select(attribute => attribute.Name).ToList();
        return missing.Count == 0 ? null : string.Join(", ", missing);
    }

    internal async Task<ServiceError?> ValidateVariantOptionsAsync(Guid tenantId, Guid? categoryId, IReadOnlyList<CreateVariantCommand> variants, CancellationToken cancellationToken)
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

    // Answers with the option rows the variants hold now (kept, rewritten or new), so an update removes only the others.
    internal async Task<HashSet<VariantOptionValue>> PersistVariantOptionsAsync(Guid tenantId, Guid productId, IReadOnlyList<ProductVariant> variants, IReadOnlyList<CreateVariantCommand> commands, CancellationToken cancellationToken)
    {
        var optionRows = commands.SelectMany((command, index) => (command.Options ?? new Dictionary<string, string>()).Select(pair => (command, index, pair.Key, pair.Value)))
            .Where(row => !string.IsNullOrWhiteSpace(row.Key) && !string.IsNullOrWhiteSpace(row.Value))
            .GroupBy(row => CatalogText.Normalize(row.Key), StringComparer.Ordinal)
            .Take(2)
            .ToList();
        var written = new HashSet<VariantOptionValue>();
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
                {
                    variantOption = new VariantOptionValue { Id = Guid.CreateVersion7(), TenantId = tenantId, VariantId = variant.Id, OptionId = option.Id, OptionValueId = optionValue.Id };
                    db.VariantOptionValues.Add(variantOption);
                }
                else variantOption.OptionValueId = optionValue.Id;
                written.Add(variantOption);
            }
        }
        return written;
    }

    // The new colour cards of a family save (ProductFamilyNewColorCard): each takes the opened card's product fields as this
    // save leaves them and its card attributes, a colour attribute (Renk on the card) with the new colour's own value, or
    // left out when that attribute has no such value. They are added to the same SaveChanges as their variants.
    internal async Task AddNewColorCardsAsync(Guid tenantId, Product opened, UpdateProductCommand command, IReadOnlyList<ProductVariant> openedRows,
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
    internal async Task EnsureMainInventoryAsync(Guid tenantId, IReadOnlyList<ProductVariant> variants, IReadOnlyList<decimal?> openingStocks, Guid? actorUserId, string correlationId, DateTimeOffset now, CancellationToken cancellationToken)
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
