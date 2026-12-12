using System.Data;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed partial class CatalogService
{
    private async Task<ServiceError?> ValidateProductReferencesAsync(Guid tenantId, string title, Guid? categoryId, Guid? brandId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(title) || title.Trim().Length > 320) return new("PRODUCT_VALIDATION_FAILED", "Ürün başlığı geçersizdir.", 422, new Dictionary<string, string[]> { ["title"] = ["Başlık zorunludur ve en fazla 320 karakterdir."] });
        if (categoryId is Guid category && !await db.Categories.AnyAsync(x => x.TenantId == tenantId && x.Id == category && x.IsActive && x.IsLeaf, cancellationToken)) return new("CATEGORY_LEAF_REQUIRED", "Yalnız etkin yaprak kategori seçilebilir.", 422, new Dictionary<string, string[]> { ["categoryId"] = ["Kategori etkin bir yaprak olmalıdır."] });
        if (brandId is Guid brand && !await db.Brands.AnyAsync(x => x.TenantId == tenantId && x.Id == brand && x.IsActive, cancellationToken)) return new("BRAND_ACTIVE_REQUIRED", "Seçilen marka etkin değildir.", 422, new Dictionary<string, string[]> { ["brandId"] = ["Etkin marka seçin."] }); return null;
    }

    // requireAll: false for a draft, which may still lack the category's required attributes (the values sent are checked).
    private async Task<ServiceError?> ValidateAttributesAsync(Guid tenantId, Guid? categoryId, IReadOnlyList<ProductAttributeCommand> assignments, CancellationToken cancellationToken, bool requireAll = true)
    {
        var valueValidation = await ValidateAttributeValuesAsync(tenantId, assignments, cancellationToken);
        if (valueValidation is not null) return valueValidation;
        if (categoryId is Guid category && requireAll)
        {
            var required = await db.CategoryAttributeRequirements.AsNoTracking().Where(x => x.TenantId == tenantId && x.CategoryId == category && x.IsPanelScoped && x.Role != "OPTION" && x.IsRequired).Select(x => x.AttributeId).ToListAsync(cancellationToken);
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
        if (ids.Any(id => !definitions.ContainsKey(id))) return new("ATTRIBUTE_INVALID", "Etkin olmayan veya bulunmayan ürün özelliği var.", 422, new Dictionary<string, string[]> { ["attributes"] = ["Tüm özellikler etkin ve aynı tenant içinde olmalıdır."] });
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
            if (count != 1) return new("ATTRIBUTE_TYPED_VALUE_REQUIRED", "Her özellik ataması tam bir tipli değer ister.", 422, new Dictionary<string, string[]> { ["attributes"] = ["valueId, textValue, numberValue, booleanValue alanlarından tam biri dolu olmalıdır."] });
            var definition = definitions[assignment.AttributeId];
            var typeMatches = definition.DataType switch { AttributeDataType.Text => textValue is not null, AttributeDataType.Number => assignment.NumberValue is not null, AttributeDataType.Boolean => assignment.BooleanValue is not null, AttributeDataType.SingleSelect or AttributeDataType.MultiSelect => assignment.ValueId is not null, _ => false };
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
            if (keys.Any(key => !allowed.Contains(key))) return new("OPTION_MAPPING_REQUIRED", "Ürün seçenekleri Eşleştirmeler › Kategori Eşleme › Ürün Seçenekleri bölümünde tanımlanan başlıklardan seçilmelidir.", 422, new Dictionary<string, string[]> { ["variants"] = ["Seçenek başlıklarını önce kategori eşlemesinde OPTION olarak işaretleyin."] });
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
                ?? await db.ProductOptions.Where(x => x.TenantId == tenantId && x.ProductId == productId && optionKeys.Contains(x.NormalizedKey)).OrderBy(x => x.NormalizedKey == optionGroup.Key ? 0 : 1).ThenBy(x => x.Id).FirstOrDefaultAsync(cancellationToken);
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
                    ?? await db.ProductOptionValues.Where(x => x.TenantId == tenantId && x.OptionId == option.Id && valueKeys.Contains(x.NormalizedKey)).OrderBy(x => x.NormalizedKey == valueKey ? 0 : 1).ThenBy(x => x.Id).FirstOrDefaultAsync(cancellationToken);
                if (optionValue is null)
                {
                    optionValue = new ProductOptionValue { Id = Guid.CreateVersion7(), TenantId = tenantId, OptionId = option.Id, Label = row.Value.Trim(), NormalizedKey = valueKey, SortOrder = optionGroup.Select(x => CatalogText.Normalize(x.Value)).Distinct(StringComparer.Ordinal).ToList().IndexOf(valueKey) };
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
    private async Task AddNewColorCardsAsync(Guid tenantId, Product opened, UpdateProductCommand command, IReadOnlyList<ProductVariant> openedRows, IReadOnlyList<ProductAttributeCommand> openedAttributes, IReadOnlyList<(Guid Id, string Color)> cards, ProductStatus status, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var openedColors = openedRows.Select(row => ProductFamilyColorOrder.ColorOf(row.OptionSignature)).OfType<string>().DistinctBy(color => CatalogKeyNormalizer.Key(color, 120)).ToList();
        var openedColor = openedColors.Count == 1 ? openedColors[0] : null;
        var attributeIds = openedAttributes.Select(attribute => attribute.AttributeId).Distinct().ToArray();
        var attributeNames = attributeIds.Length == 0 ? [] : await db.AttributeDefinitions.AsNoTracking().Where(x => x.TenantId == tenantId && attributeIds.Contains(x.Id)).Select(x => new { x.Id, x.Name }).ToListAsync(cancellationToken);
        var colorAttributeIds = attributeNames.Where(x => VariantOptionSignature.IsColorName(x.Name) || VariantOptionSignature.IsWebColorName(x.Name)).Select(x => x.Id).ToHashSet();
        var colorValues = colorAttributeIds.Count == 0 ? [] : await db.AttributeValues.AsNoTracking().Where(x => x.TenantId == tenantId && colorAttributeIds.Contains(x.AttributeId) && x.IsActive).Select(x => new { x.Id, x.AttributeId, x.Value, x.SortOrder }).ToListAsync(cancellationToken);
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

    private static ProductAttributeAssignment Assignment(Guid tenantId, Guid productId, Guid? variantId, ProductAttributeCommand value) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        ProductId = productId,
        VariantId = variantId,
        AttributeId = value.AttributeId,
        ValueId = value.ValueId,
        TextValue = string.IsNullOrWhiteSpace(value.TextValue) ? null : value.TextValue.Trim(),
        NumberValue = value.NumberValue,
        BooleanValue = value.BooleanValue,
        SortOrder = value.SortOrder
    };

    private const string OpeningStockInvalid = "Açılış stoğu 0 ile 1.000.000.000 arasında olmalıdır.";

    private static bool OpeningStockValid(decimal? onHand) => onHand is null or (>= 0 and <= 1_000_000_000m);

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

    private async Task<HashSet<Guid>> DescendantIdsAsync(Guid tenantId, Guid parentId, CancellationToken cancellationToken)
    {
        var all = await db.Categories.AsNoTracking().Where(x => x.TenantId == tenantId).Select(x => new { x.Id, x.ParentId }).ToListAsync(cancellationToken); var result = new HashSet<Guid>(); var pending = new Queue<Guid>(); pending.Enqueue(parentId); while (pending.TryDequeue(out var id)) foreach (var child in all.Where(x => x.ParentId == id)) if (result.Add(child.Id)) pending.Enqueue(child.Id); return result;
    }

    private async Task RebuildDescendantPathsAsync(Category root, CancellationToken cancellationToken)
    {
        var all = await db.Categories.Where(x => x.TenantId == root.TenantId).ToListAsync(cancellationToken); var queue = new Queue<Category>(); queue.Enqueue(root); while (queue.TryDequeue(out var parent)) foreach (var child in all.Where(x => x.ParentId == parent.Id)) { child.Path = $"{parent.Path} / {child.Name}"; child.Depth = parent.Depth + 1; child.BumpVersion(); child.UpdatedAt = timeProvider.GetUtcNow(); queue.Enqueue(child); }
    }

    private async Task RefreshLeafAsync(Guid tenantId, Guid? id, CancellationToken cancellationToken)
    {
        if (id is not Guid categoryId) return; var parent = await db.Categories.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == categoryId, cancellationToken); if (parent is not null) parent.IsLeaf = !await db.Categories.AnyAsync(x => x.TenantId == tenantId && x.ParentId == categoryId && x.IsActive, cancellationToken);
    }
}
