using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The panel's catalog taxonomy: categories (and their tree), brands, attributes with their values, and each category's
// attribute requirements. DI builds one a scope (AddCatalogClasses) over the scope's DbContext, cursor codec, clock and requirements
// cache; the facade hands the ICatalogService taxonomy members to it.
internal sealed class CatalogTaxonomyService(AppDbContext db, CursorCodec cursors, TimeProvider timeProvider, CategoryRequirementsCache? requirementsCache)
{
    public async Task<PageResult<CategoryView>> ListCategoriesAsync(Guid tenantId, int limit, string? after, CancellationToken cancellationToken)
    {
        var afterId = Decode(after); var query = db.Categories.AsNoTracking().Where(x => x.TenantId == tenantId);
        if (afterId != Guid.Empty) query = query.Where(x => x.Id.CompareTo(afterId) > 0);
        var rows = await query.OrderBy(x => x.Id).Take(limit + 1).ToListAsync(cancellationToken);
        return Page(rows, limit, MapCategory);
    }

    public async Task<ServiceResult<CategoryView>> CreateCategoryAsync(Guid tenantId, CreateCategoryCommand command, CancellationToken cancellationToken)
    {
        var name = command.Name.Trim(); if (CategoryNameError(name) is { } invalidName) return invalidName;
        Category? parent = null;
        if (command.ParentId is Guid parentId)
        {
            parent = await db.Categories.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == parentId, cancellationToken);
            if (parent is null) return CatalogResults.NotFound<CategoryView>();
        }
        var normalized = CatalogText.Normalize(name);
        var keys = CatalogText.LookupKeys(name);
        var existing = await db.Categories.Where(x => x.TenantId == tenantId && x.ParentId == command.ParentId && keys.Contains(x.NormalizedName)).OrderBy(x => x.NormalizedName == normalized ? 0 : 1).ThenBy(x => x.Id).FirstOrDefaultAsync(cancellationToken);
        if (existing?.IsActive == true) return CatalogResults.Conflict<CategoryView>("CATEGORY_DUPLICATE", "Aynı üst kategoride bu ad zaten var.");
        var now = timeProvider.GetUtcNow();
        if (existing is not null)
        {
            existing.Name = name; existing.Path = parent is null ? name : $"{parent.Path} / {name}"; existing.Depth = parent is null ? 0 : parent.Depth + 1; existing.IsActive = true; existing.IsLeaf = !await db.Categories.AnyAsync(x => x.TenantId == tenantId && x.ParentId == existing.Id && x.IsActive, cancellationToken); existing.BumpVersion(); existing.UpdatedAt = now;
            if (parent is not null) { parent.IsLeaf = false; parent.BumpVersion(); parent.UpdatedAt = now; }
            await db.SaveChangesAsync(cancellationToken); return ServiceResult<CategoryView>.Ok(MapCategory(existing));
        }
        var category = new Category { Id = Guid.CreateVersion7(), TenantId = tenantId, ParentId = parent?.Id, Name = name, NormalizedName = normalized, Path = parent is null ? name : $"{parent.Path} / {name}", Depth = parent is null ? 0 : parent.Depth + 1, IsLeaf = true, IsActive = true, CreatedAt = now, UpdatedAt = now };
        db.Categories.Add(category); if (parent is not null) { parent.IsLeaf = false; parent.BumpVersion(); parent.UpdatedAt = now; }
        await db.SaveChangesAsync(cancellationToken); return ServiceResult<CategoryView>.Ok(MapCategory(category));
    }

    public async Task<ServiceResult<CategoryView>> GetCategoryAsync(Guid tenantId, Guid id, CancellationToken cancellationToken)
    {
        var category = await db.Categories.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken);
        return category is null ? CatalogResults.NotFound<CategoryView>() : ServiceResult<CategoryView>.Ok(MapCategory(category));
    }

    public async Task<ServiceResult<CategoryView>> UpdateCategoryAsync(Guid tenantId, Guid id, long expectedVersion, UpdateCategoryCommand command, CancellationToken cancellationToken)
    {
        var name = command.Name.Trim(); if (CategoryNameError(name) is { } invalidName) return invalidName;
        var category = await db.Categories.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken); if (category is null) return CatalogResults.NotFound<CategoryView>();
        if (category.Version != expectedVersion) return CatalogResults.Precondition<CategoryView>(category.Version);
        if (command.ParentId == id) return CatalogResults.Conflict<CategoryView>("CATEGORY_PARENT_CYCLE", "Kategori kendisinin üst kategorisi olamaz.");
        Category? parent = null;
        if (command.ParentId is Guid parentId)
        {
            parent = await db.Categories.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == parentId, cancellationToken); if (parent is null) return CatalogResults.NotFound<CategoryView>();
            var descendants = await DescendantIdsAsync(tenantId, id, cancellationToken); if (descendants.Contains(parentId)) return CatalogResults.Conflict<CategoryView>("CATEGORY_PARENT_CYCLE", "Kategori kendi altına taşınamaz.");
        }
        var normalized = CatalogText.Normalize(name); var nameKeys = CatalogText.LookupKeys(name); if (await db.Categories.AnyAsync(x => x.TenantId == tenantId && x.Id != id && x.ParentId == command.ParentId && nameKeys.Contains(x.NormalizedName), cancellationToken)) return CatalogResults.Conflict<CategoryView>("CATEGORY_DUPLICATE", "Aynı üst kategoride bu ad zaten var.");
        var previousParent = category.ParentId; category.Name = name; category.NormalizedName = normalized; category.ParentId = command.ParentId; category.Path = parent is null ? category.Name : $"{parent.Path} / {category.Name}"; category.Depth = parent is null ? 0 : parent.Depth + 1; category.IsActive = command.IsActive; category.BumpVersion(); category.UpdatedAt = timeProvider.GetUtcNow();
        await RebuildDescendantPathsAsync(category, cancellationToken); await RefreshLeafAsync(tenantId, previousParent, category, cancellationToken); await RefreshLeafAsync(tenantId, command.ParentId, category, cancellationToken); await db.SaveChangesAsync(cancellationToken); return ServiceResult<CategoryView>.Ok(MapCategory(category));
    }

    public async Task<PageResult<BrandView>> ListBrandsAsync(Guid tenantId, int limit, string? after, CancellationToken cancellationToken)
    {
        var afterId = Decode(after); var query = db.Brands.AsNoTracking().Where(x => x.TenantId == tenantId); if (afterId != Guid.Empty) query = query.Where(x => x.Id.CompareTo(afterId) > 0);
        var rows = await query.OrderBy(x => x.Id).Take(limit + 1).ToListAsync(cancellationToken); return Page(rows, limit, MapBrand);
    }

    public async Task<ServiceResult<BrandView>> CreateBrandAsync(Guid tenantId, CreateBrandCommand command, CancellationToken cancellationToken)
    {
        var name = command.Name.Trim(); if (BrandNameError(name) is { } invalidName) return invalidName; var normalized = CatalogText.Normalize(name); var keys = CatalogText.LookupKeys(name);
        if (await db.Brands.AnyAsync(x => x.TenantId == tenantId && keys.Contains(x.NormalizedName), cancellationToken)) return CatalogResults.Conflict<BrandView>("BRAND_DUPLICATE", "Bu marka zaten var.");
        var now = timeProvider.GetUtcNow(); var brand = new Brand { Id = Guid.CreateVersion7(), TenantId = tenantId, Name = name, NormalizedName = normalized, CreatedAt = now, UpdatedAt = now };
        db.Brands.Add(brand); await db.SaveChangesAsync(cancellationToken); return ServiceResult<BrandView>.Ok(MapBrand(brand));
    }

    public async Task<ServiceResult<BrandView>> GetBrandAsync(Guid tenantId, Guid id, CancellationToken cancellationToken)
    {
        var brand = await db.Brands.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken);
        return brand is null ? CatalogResults.NotFound<BrandView>() : ServiceResult<BrandView>.Ok(MapBrand(brand));
    }

    public async Task<ServiceResult<BrandView>> UpdateBrandAsync(Guid tenantId, Guid id, long expectedVersion, UpdateBrandCommand command, CancellationToken cancellationToken)
    {
        var name = command.Name.Trim(); if (BrandNameError(name) is { } invalidName) return invalidName;
        var brand = await db.Brands.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken); if (brand is null) return CatalogResults.NotFound<BrandView>(); if (brand.Version != expectedVersion) return CatalogResults.Precondition<BrandView>(brand.Version);
        var normalized = CatalogText.Normalize(name); var nameKeys = CatalogText.LookupKeys(name); if (await db.Brands.AnyAsync(x => x.TenantId == tenantId && x.Id != id && nameKeys.Contains(x.NormalizedName), cancellationToken)) return CatalogResults.Conflict<BrandView>("BRAND_DUPLICATE", "Bu marka zaten var.");
        brand.Name = name; brand.NormalizedName = normalized; brand.IsActive = command.IsActive; brand.UpdatedAt = timeProvider.GetUtcNow(); brand.BumpVersion(); await db.SaveChangesAsync(cancellationToken); return ServiceResult<BrandView>.Ok(MapBrand(brand));
    }

    public async Task<PageResult<AttributeView>> ListAttributesAsync(Guid tenantId, int limit, string? after, CancellationToken cancellationToken)
    {
        var afterId = Decode(after); var query = db.AttributeDefinitions.AsNoTracking().Where(x => x.TenantId == tenantId && x.IsActive); if (afterId != Guid.Empty) query = query.Where(x => x.Id.CompareTo(afterId) > 0);
        var rows = await query.OrderBy(x => x.Id).Take(limit + 1).ToListAsync(cancellationToken); var ids = rows.Take(limit).Select(x => x.Id).ToArray(); var values = await db.AttributeValues.AsNoTracking().Where(x => x.TenantId == tenantId && ids.Contains(x.AttributeId)).OrderBy(x => x.SortOrder).ToListAsync(cancellationToken);
        var roleRows = await db.CategoryAttributeRequirements.AsNoTracking().Where(x => x.TenantId == tenantId && ids.Contains(x.AttributeId) && (x.IsPanelScoped || x.Role == "OPTION")).Select(x => new { x.AttributeId, x.Role }).ToListAsync(cancellationToken);
        var roles = roleRows.GroupBy(x => x.AttributeId).ToDictionary(group => group.Key, group => (IReadOnlyList<string>)group.Select(x => CatalogText.NormalizeRequirementRole(x.Role)).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList());
        return Page(rows, limit, attribute => MapAttribute(attribute, values.Where(x => x.AttributeId == attribute.Id), roles.GetValueOrDefault(attribute.Id)));
    }

    // The columns of an attribute value and an attribute name; a longer one is refused here, not by the database (a 500).
    private const int AttributeValueMaximum = 320;
    private const string AttributeValueTooLong = "Özellik değeri en fazla 320 karakter olabilir.";

    private static ServiceResult<AttributeView>? AttributeNameError(string? name) =>
        name?.Trim().Length is >= 1 and <= 160 ? null : CatalogResults.Invalid<AttributeView>("name", "Özellik adı 1-160 karakter olmalıdır.");

    public async Task<ServiceResult<AttributeView>> CreateAttributeAsync(Guid tenantId, CreateAttributeCommand command, CancellationToken cancellationToken)
    {
        if (!CatalogText.TryAttributeType(command.DataType, out var dataType)) return CatalogResults.Invalid<AttributeView>("dataType", "İzinli tipler TEXT, NUMBER, SINGLE_SELECT, MULTI_SELECT ve BOOLEAN'dır.");
        var code = CatalogText.NormalizeCode(command.Code); if (code.Length is < 1 or > 96) return CatalogResults.Invalid<AttributeView>("code", "Özellik kodu geçersizdir.");
        var requestedValues = command.Values
            .Select(value => new { Value = value.Value.Trim(), NormalizedValue = CatalogText.NormalizeValue(value.Value), value.SortOrder })
            .ToList();
        if (AttributeNameError(command.Name) is { } invalidName) return invalidName;
        if (requestedValues.Any(value => value.Value.Length > AttributeValueMaximum)) return CatalogResults.Invalid<AttributeView>("values", AttributeValueTooLong);
        if (requestedValues.GroupBy(value => value.NormalizedValue).Any(group => group.Count() > 1)) return CatalogResults.Invalid<AttributeView>("values", "Aynı özellik değeri tekrarlanamaz.");
        if (dataType is AttributeDataType.SingleSelect or AttributeDataType.MultiSelect && requestedValues.Count == 0) return CatalogResults.Invalid<AttributeView>("values", "Seçimli özellik en az bir değer ister.");

        var now = timeProvider.GetUtcNow();
        var existingAttribute = await db.AttributeDefinitions.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Code == code, cancellationToken);
        if (existingAttribute is not null)
        {
            if (existingAttribute.IsActive) return CatalogResults.Conflict<AttributeView>("ATTRIBUTE_DUPLICATE", "Bu özellik kodu zaten var.");

            existingAttribute.IsActive = true;
            existingAttribute.Name = command.Name.Trim();
            existingAttribute.DataType = dataType;
            existingAttribute.SelectionMode = command.SelectionMode;
            existingAttribute.Unit = command.Unit;
            existingAttribute.BumpVersion();
            existingAttribute.UpdatedAt = now;

            var existingValues = await db.AttributeValues
                .Where(x => x.TenantId == tenantId && x.AttributeId == existingAttribute.Id)
                .OrderBy(x => x.SortOrder)
                .ToListAsync(cancellationToken);
            foreach (var requestedValue in requestedValues)
            {
                var previousValue = existingValues.FirstOrDefault(value => CatalogKeyNormalizer.SameKey(value.NormalizedValue, requestedValue.NormalizedValue, 320));
                if (previousValue is not null)
                {
                    previousValue.IsActive = true;
                    previousValue.Value = requestedValue.Value;
                    previousValue.SortOrder = requestedValue.SortOrder;
                }
                else
                {
                    var restoredValue = new AttributeValue
                    {
                        Id = Guid.CreateVersion7(),
                        TenantId = tenantId,
                        AttributeId = existingAttribute.Id,
                        Value = requestedValue.Value,
                        NormalizedValue = requestedValue.NormalizedValue,
                        SortOrder = requestedValue.SortOrder,
                        IsActive = true
                    };
                    existingValues.Add(restoredValue);
                    db.AttributeValues.Add(restoredValue);
                }
            }

            await db.SaveChangesAsync(cancellationToken);
            return ServiceResult<AttributeView>.Ok(MapAttribute(existingAttribute, existingValues));
        }

        var attribute = new AttributeDefinition { Id = Guid.CreateVersion7(), TenantId = tenantId, Code = code, Name = command.Name.Trim(), DataType = dataType, SelectionMode = command.SelectionMode, Unit = command.Unit, CreatedAt = now, UpdatedAt = now };
        var values = requestedValues.Select(value => new AttributeValue { Id = Guid.CreateVersion7(), TenantId = tenantId, AttributeId = attribute.Id, Value = value.Value, NormalizedValue = value.NormalizedValue, SortOrder = value.SortOrder }).ToList();
        db.AttributeDefinitions.Add(attribute); db.AttributeValues.AddRange(values); await db.SaveChangesAsync(cancellationToken); return ServiceResult<AttributeView>.Ok(MapAttribute(attribute, values));
    }

    public async Task<ServiceResult<AttributeView>> RenameAttributeAsync(Guid tenantId, Guid attributeId, long expectedVersion, RenameAttributeCommand command, CancellationToken cancellationToken)
    {
        if (AttributeNameError(command.Name) is { } invalidName) return invalidName;
        var name = command.Name.Trim();
        var attribute = await db.AttributeDefinitions.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == attributeId && x.IsActive, cancellationToken);
        if (attribute is null) return CatalogResults.NotFound<AttributeView>();
        if (attribute.Version != expectedVersion) return CatalogResults.Precondition<AttributeView>(attribute.Version);
        var key = CatalogText.Normalize(name);
        var others = await db.AttributeDefinitions.AsNoTracking().Where(x => x.TenantId == tenantId && x.IsActive && x.Id != attributeId).Select(x => x.Name).ToListAsync(cancellationToken);
        if (others.Any(other => CatalogText.Normalize(other) == key)) return CatalogResults.Conflict<AttributeView>("ATTRIBUTE_NAME_DUPLICATE", "Bu adda başka bir özellik var.");
        if (attribute.Name != name)
        {
            attribute.Name = name;
            attribute.BumpVersion();
            attribute.UpdatedAt = timeProvider.GetUtcNow();
            await db.SaveChangesAsync(cancellationToken);
        }
        var values = await db.AttributeValues.AsNoTracking().Where(x => x.TenantId == tenantId && x.AttributeId == attributeId && x.IsActive).OrderBy(x => x.SortOrder).ToListAsync(cancellationToken);
        return ServiceResult<AttributeView>.Ok(MapAttribute(attribute, values));
    }

    public async Task<ServiceResult<AttributeView>> DeactivateAttributeAsync(Guid tenantId, Guid attributeId, long expectedVersion, CancellationToken cancellationToken)
    {
        var attribute = await db.AttributeDefinitions.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == attributeId && x.IsActive, cancellationToken);
        if (attribute is null) return CatalogResults.NotFound<AttributeView>();
        if (attribute.Version != expectedVersion) return CatalogResults.Precondition<AttributeView>(attribute.Version);
        attribute.IsActive = false;
        attribute.BumpVersion();
        attribute.UpdatedAt = timeProvider.GetUtcNow();
        var values = await db.AttributeValues
            .Where(x => x.TenantId == tenantId && x.AttributeId == attributeId && x.IsActive)
            .OrderBy(x => x.SortOrder)
            .ToListAsync(cancellationToken);
        foreach (var value in values) value.IsActive = false;
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<AttributeView>.Ok(MapAttribute(attribute, values));
    }

    public async Task<ServiceResult<AttributeView>> AddAttributeValuesAsync(Guid tenantId, Guid attributeId, IReadOnlyList<CreateAttributeValueCommand> values, CancellationToken cancellationToken)
    {
        var attribute = await db.AttributeDefinitions.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == attributeId && x.IsActive, cancellationToken);
        if (attribute is null) return CatalogResults.NotFound<AttributeView>();
        if (attribute.DataType == AttributeDataType.Text)
        {
            attribute.DataType = AttributeDataType.SingleSelect;
            attribute.SelectionMode = "SINGLE";
        }
        else if (attribute.DataType is not (AttributeDataType.SingleSelect or AttributeDataType.MultiSelect))
        {
            return CatalogResults.Invalid<AttributeView>("values", "Yalnız metin veya seçim tipindeki özelliklere seçenek değeri eklenebilir.");
        }
        var normalized = values.Select(x => CatalogText.NormalizeValue(x.Value)).ToArray();
        if (normalized.Length == 0 || normalized.Any(string.IsNullOrWhiteSpace) || normalized.Distinct().Count() != normalized.Length) return CatalogResults.Invalid<AttributeView>("values", "En az bir benzersiz ve boş olmayan seçenek değeri girin.");
        if (values.Any(x => x.Value.Trim().Length > AttributeValueMaximum)) return CatalogResults.Invalid<AttributeView>("values", AttributeValueTooLong);
        var existing = await db.AttributeValues.Where(x => x.TenantId == tenantId && x.AttributeId == attributeId).OrderBy(x => x.SortOrder).ToListAsync(cancellationToken);
        if (existing.Any(x => x.IsActive && normalized.Any(key => CatalogKeyNormalizer.SameKey(x.NormalizedValue, key, 320))))
            return CatalogResults.Conflict<AttributeView>("ATTRIBUTE_VALUE_DUPLICATE", "Seçenek değerlerinden biri bu özellikte zaten var.");
        var nextSort = existing.Count == 0 ? 0 : existing.Max(x => x.SortOrder) + 1;
        var now = timeProvider.GetUtcNow();
        var additions = new List<AttributeValue>();
        foreach (var (value, index) in values.Select((value, index) => (value, index)))
        {
            var normalizedValue = normalized[index];
            var inactiveValue = existing.FirstOrDefault(item => !item.IsActive && CatalogKeyNormalizer.SameKey(item.NormalizedValue, normalizedValue, 320));
            if (inactiveValue is not null)
            {
                inactiveValue.IsActive = true;
                inactiveValue.Value = value.Value.Trim();
                inactiveValue.SortOrder = nextSort + index;
                continue;
            }

            additions.Add(new AttributeValue { Id = Guid.CreateVersion7(), TenantId = tenantId, AttributeId = attributeId, Value = value.Value.Trim(), NormalizedValue = normalizedValue, SortOrder = nextSort + index, IsActive = true });
        }
        db.AttributeValues.AddRange(additions); attribute.BumpVersion(); attribute.UpdatedAt = now; await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<AttributeView>.Ok(MapAttribute(attribute, existing.Concat(additions)));
    }

    // Values of a panel attribute that products actually use: as a product/variant attribute, or as a
    // variant option of the same name (e.g. option "Renk" with value "Siyah" for attribute Renk).
    // The value mapping screen lists these first, so a 120-value attribute shows the 14 in use.
    public async Task<ServiceResult<IReadOnlyList<Guid>>> UsedAttributeValueIdsAsync(Guid tenantId, Guid attributeId, CancellationToken cancellationToken)
    {
        var attribute = await db.AttributeDefinitions.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == attributeId && x.IsActive, cancellationToken);
        if (attribute is null) return ServiceResult<IReadOnlyList<Guid>>.Fail("ATTRIBUTE_NOT_FOUND", "Özellik bulunamadı.", 404);
        var assigned = await db.ProductAttributeAssignments.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.AttributeId == attributeId && x.ValueId != null)
            .Select(x => x.ValueId!.Value)
            .Distinct()
            .ToListAsync(cancellationToken);
        var optionNameKeys = CatalogText.LookupKeys(attribute.Name);
        var optionValueKeys = await (from option in db.ProductOptions.AsNoTracking()
                                     join optionValue in db.ProductOptionValues.AsNoTracking() on new { option.TenantId, OptionId = option.Id } equals new { optionValue.TenantId, optionValue.OptionId }
                                     where option.TenantId == tenantId && optionNameKeys.Contains(option.NormalizedKey)
                                     select optionValue.NormalizedKey)
            .Distinct()
            .ToListAsync(cancellationToken);
        var assignedIds = assigned.ToHashSet();
        // Option values and attribute values may be stored in the shared or the legacy form; compare both
        // as shared keys.
        var optionKeys = optionValueKeys.Select(value => CatalogKeyNormalizer.Key(value)).ToHashSet(StringComparer.Ordinal);
        var used = (await db.AttributeValues.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.AttributeId == attributeId && x.IsActive)
                .Select(x => new { x.Id, x.NormalizedValue })
                .ToListAsync(cancellationToken))
            .Where(value => assignedIds.Contains(value.Id) || optionKeys.Contains(CatalogKeyNormalizer.Key(value.NormalizedValue)))
            .Select(value => value.Id)
            .ToList();
        return ServiceResult<IReadOnlyList<Guid>>.Ok(used);
    }

    public async Task<ServiceResult<AttributeView>> DeactivateAttributeValueAsync(Guid tenantId, Guid attributeId, Guid valueId, CancellationToken cancellationToken)
    {
        var attribute = await db.AttributeDefinitions.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == attributeId && x.IsActive, cancellationToken);
        if (attribute is null) return ServiceResult<AttributeView>.Fail("ATTRIBUTE_NOT_FOUND", "Özellik bulunamadı.", 404);
        var value = await db.AttributeValues.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == valueId && x.AttributeId == attributeId, cancellationToken);
        if (value is null) return ServiceResult<AttributeView>.Fail("ATTRIBUTE_VALUE_NOT_FOUND", "Seçenek değeri bulunamadı.", 404);
        value.IsActive = false;
        attribute.BumpVersion();
        attribute.UpdatedAt = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
        var values = await db.AttributeValues.AsNoTracking().Where(x => x.TenantId == tenantId && x.AttributeId == attributeId).OrderBy(x => x.SortOrder).ToListAsync(cancellationToken);
        return ServiceResult<AttributeView>.Ok(MapAttribute(attribute, values));
    }

    public async Task<ServiceResult<AttributeView>> UpdateAttributeValueAsync(Guid tenantId, Guid attributeId, Guid valueId, long expectedVersion, UpdateAttributeValueCommand command, CancellationToken cancellationToken)
    {
        var attribute = await db.AttributeDefinitions.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == attributeId && x.IsActive, cancellationToken);
        if (attribute is null) return ServiceResult<AttributeView>.Fail("ATTRIBUTE_NOT_FOUND", "Özellik bulunamadı.", 404);
        if (attribute.Version != expectedVersion) return CatalogResults.Precondition<AttributeView>(attribute.Version);
        var normalized = CatalogText.NormalizeValue(command.Value);
        if (string.IsNullOrWhiteSpace(normalized)) return CatalogResults.Invalid<AttributeView>("value", "Değer boş olamaz.");
        if (command.Value.Trim().Length > AttributeValueMaximum) return CatalogResults.Invalid<AttributeView>("value", AttributeValueTooLong);
        var value = await db.AttributeValues.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.AttributeId == attributeId && x.Id == valueId && x.IsActive, cancellationToken);
        if (value is null) return ServiceResult<AttributeView>.Fail("ATTRIBUTE_VALUE_NOT_FOUND", "Seçenek değeri bulunamadı.", 404);
        var valueKeys = CatalogText.LookupKeys(command.Value, 320);
        var holders = await db.AttributeValues.AsNoTracking().Where(x => x.TenantId == tenantId && x.AttributeId == attributeId && x.Id != valueId && valueKeys.Contains(x.NormalizedValue))
            .Select(x => new { x.Value, x.IsActive }).ToListAsync(cancellationToken);
        if (holders.Any(x => x.IsActive)) return CatalogResults.Conflict<AttributeView>("ATTRIBUTE_VALUE_DUPLICATE", "Bu özellikte aynı değer zaten var.");
        // A removed value keeps its name (its products and mappings still point at it, the unique index covers it), so the name
        // is taken back by adding that value again (AddAttributeValuesAsync reopens it), never by another value.
        if (holders.FirstOrDefault() is { } removed)
            return CatalogResults.Conflict<AttributeView>("ATTRIBUTE_VALUE_DUPLICATE", $"\"{removed.Value}\" adı bu özellikten daha önce kaldırılmış bir değere ait. Bu adı kullanmak için \"{removed.Value}\" değerini yeniden ekleyin.");
        value.Value = command.Value.Trim();
        value.NormalizedValue = normalized;
        value.SortOrder = command.SortOrder;
        attribute.BumpVersion();
        attribute.UpdatedAt = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
        var values = await db.AttributeValues.AsNoTracking().Where(x => x.TenantId == tenantId && x.AttributeId == attributeId).OrderBy(x => x.SortOrder).ThenBy(x => x.Id).ToListAsync(cancellationToken);
        return ServiceResult<AttributeView>.Ok(MapAttribute(attribute, values));
    }

    public async Task<ServiceResult<AttributeView>> ReorderAttributeValuesAsync(Guid tenantId, Guid attributeId, long expectedVersion, ReorderAttributeValuesCommand command, CancellationToken cancellationToken)
    {
        var attribute = await db.AttributeDefinitions.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == attributeId && x.IsActive, cancellationToken);
        if (attribute is null) return ServiceResult<AttributeView>.Fail("ATTRIBUTE_NOT_FOUND", "Özellik bulunamadı.", 404);
        if (attribute.Version != expectedVersion) return CatalogResults.Precondition<AttributeView>(attribute.Version);

        var values = await db.AttributeValues
            .Where(x => x.TenantId == tenantId && x.AttributeId == attributeId && x.IsActive)
            .OrderBy(x => x.SortOrder)
            .ThenBy(x => x.Id)
            .ToListAsync(cancellationToken);
        var requestedIds = command.ValueIds?.ToArray() ?? [];
        if (requestedIds.Length != values.Count || requestedIds.Distinct().Count() != requestedIds.Length || values.Any(value => !requestedIds.Contains(value.Id)))
            return CatalogResults.Invalid<AttributeView>("valueIds", "Değer sıralaması bu özelliğin etkin değerlerinin tamamını içermelidir.");

        var valuesById = values.ToDictionary(value => value.Id);
        for (var index = 0; index < requestedIds.Length; index++) valuesById[requestedIds[index]].SortOrder = index;
        attribute.BumpVersion();
        attribute.UpdatedAt = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
        var result = await db.AttributeValues.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.AttributeId == attributeId)
            .OrderBy(x => x.SortOrder)
            .ThenBy(x => x.Id)
            .ToListAsync(cancellationToken);
        return ServiceResult<AttributeView>.Ok(MapAttribute(attribute, result));
    }

    public async Task<ServiceResult<IReadOnlyList<CategoryAttributeRequirementView>>> GetRequirementsAsync(Guid tenantId, Guid categoryId, CancellationToken cancellationToken)
    {
        if (requirementsCache?.TryGet(tenantId, categoryId, out var cached) == true) return ServiceResult<IReadOnlyList<CategoryAttributeRequirementView>>.Ok(cached);
        var generation = requirementsCache?.CurrentGeneration ?? CancellationToken.None;
        if (!await db.Categories.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.Id == categoryId, cancellationToken)) return CatalogResults.NotFound<IReadOnlyList<CategoryAttributeRequirementView>>();
        var requirements = await db.CategoryAttributeRequirements.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.CategoryId == categoryId && (x.IsPanelScoped || x.Role == "OPTION"))
            .OrderBy(x => x.DisplayOrder)
            .ToListAsync(cancellationToken);
        var attributeIds = requirements.Select(x => x.AttributeId).Distinct().ToArray();
        var attributes = await db.AttributeDefinitions.AsNoTracking()
            .Where(x => x.TenantId == tenantId && attributeIds.Contains(x.Id) && x.IsActive)
            .OrderBy(x => x.Name)
            .ToListAsync(cancellationToken);
        var values = await db.AttributeValues.AsNoTracking()
            .Where(x => x.TenantId == tenantId && attributeIds.Contains(x.AttributeId) && x.IsActive)
            .OrderBy(x => x.SortOrder).ThenBy(x => x.Value)
            .ToListAsync(cancellationToken);
        var webColorAttributeIds = await FindWebColorAttributeIdsAsync(tenantId, categoryId, attributeIds, cancellationToken);
        var roles = requirements
            .GroupBy(x => x.AttributeId)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<string>)group.Select(x => CatalogText.NormalizeRequirementRole(x.Role)).Distinct(StringComparer.Ordinal).ToList());
        var valuesByAttribute = values.ToLookup(value => value.AttributeId);
        var attributeLookup = attributes.ToDictionary(x => x.Id, x => MapAttribute(x, valuesByAttribute[x.Id], roles.GetValueOrDefault(x.Id)));
        IReadOnlyList<CategoryAttributeRequirementView> result = requirements.Where(x => attributeLookup.ContainsKey(x.AttributeId)).Select(x => new CategoryAttributeRequirementView(x.AttributeId, x.IsRequired, x.AllowsCustomValue, x.DisplayOrder, attributeLookup[x.AttributeId], CatalogText.NormalizeRequirementRole(x.Role), webColorAttributeIds.Contains(x.AttributeId))).ToList();
        requirementsCache?.Set(tenantId, categoryId, generation, result);
        return ServiceResult<IReadOnlyList<CategoryAttributeRequirementView>>.Ok(result);
    }

    private async Task<HashSet<Guid>> FindWebColorAttributeIdsAsync(Guid tenantId, Guid categoryId, IReadOnlyCollection<Guid> attributeIds, CancellationToken cancellationToken)
    {
        if (attributeIds.Count == 0) return [];

        var categoryScopes = await db.CategoryMappings.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.LocalId == categoryId && x.Status == "VERIFIED")
            .Select(x => x.ExternalId)
            .Distinct()
            .ToArrayAsync(cancellationToken);
        if (categoryScopes.Length == 0) return [];

        var mappedNames = await (from mapping in db.AttributeMappings.AsNoTracking()
                                 join item in db.ReferenceEntriesOf(tenantId)
                                     on new { mapping.TenantId, mapping.SnapshotId, mapping.ExternalId }
                                     equals new { item.TenantId, item.SnapshotId, item.ExternalId }
                                 where mapping.TenantId == tenantId
                                     && attributeIds.Contains(mapping.LocalId)
                                     && categoryScopes.Contains(mapping.ScopeExternalId)
                                     && mapping.Status == "VERIFIED"
                                     && item.ResourceType == "CATEGORY_ATTRIBUTES"
                                     && item.IsActive
                                 select new { mapping.LocalId, item.Name })
            .ToListAsync(cancellationToken);

        return mappedNames
            .Where(item => CatalogText.IsWebColorAttributeName(item.Name))
            .Select(item => item.LocalId)
            .ToHashSet();
    }

    public async Task<ServiceResult<IReadOnlyList<AttributeRequirementCommand>>> ReplaceRequirementsAsync(Guid tenantId, Guid categoryId, long expectedVersion, IReadOnlyList<AttributeRequirementCommand> requirements, CancellationToken cancellationToken)
    {
        var category = await db.Categories.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == categoryId, cancellationToken); if (category is null) return CatalogResults.NotFound<IReadOnlyList<AttributeRequirementCommand>>(); if (category.Version != expectedVersion) return CatalogResults.Precondition<IReadOnlyList<AttributeRequirementCommand>>(category.Version);
        if (requirements.Select(x => x.AttributeId).Distinct().Count() != requirements.Count) return CatalogResults.Invalid<IReadOnlyList<AttributeRequirementCommand>>("requirements", "Özellik gereksinimi tekrarlanamaz.");
        var optionCount = requirements.Count(x => string.Equals(CatalogText.NormalizeRequirementRole(x.Role), "OPTION", StringComparison.Ordinal));
        if (optionCount > 2) return CatalogResults.Invalid<IReadOnlyList<AttributeRequirementCommand>>("requirements", "Bir kategoride en fazla 2 seçenek grubu tanımlanabilir.");
        var ids = requirements.Select(x => x.AttributeId).ToArray(); if (await db.AttributeDefinitions.CountAsync(x => x.TenantId == tenantId && ids.Contains(x.Id) && x.IsActive, cancellationToken) != ids.Length) return CatalogResults.Invalid<IReadOnlyList<AttributeRequirementCommand>>("requirements", "Etkin olmayan veya bulunmayan özellik vardır.");
        var current = await db.CategoryAttributeRequirements.Where(x => x.TenantId == tenantId && x.CategoryId == categoryId).ToListAsync(cancellationToken); db.CategoryAttributeRequirements.RemoveRange(current); db.CategoryAttributeRequirements.AddRange(requirements.Select(x => new CategoryAttributeRequirement { Id = Guid.CreateVersion7(), TenantId = tenantId, CategoryId = categoryId, AttributeId = x.AttributeId, IsRequired = x.IsRequired, AllowsCustomValue = x.AllowsCustomValue, IsPanelScoped = true, Role = CatalogText.NormalizeRequirementRole(x.Role), DisplayOrder = x.DisplayOrder })); category.BumpVersion(); category.UpdatedAt = timeProvider.GetUtcNow(); await db.SaveChangesAsync(cancellationToken); return ServiceResult<IReadOnlyList<AttributeRequirementCommand>>.Ok(requirements);
    }

    private Guid Decode(string? cursor) => cursors.TryDecode(cursor, out var id) ? id : throw new ArgumentException("Cursor geçersiz veya süresi dolmuş.", nameof(cursor));

    private PageResult<TView> Page<TEntity, TView>(List<TEntity> rows, int limit, Func<TEntity, TView> map) where TEntity : class { var hasMore = rows.Count > limit; var items = rows.Take(limit).Select(map).ToList(); var next = hasMore ? cursors.Encode((Guid)typeof(TEntity).GetProperty("Id")!.GetValue(rows[limit - 1])!) : null; return new(items, next, hasMore); }

    private static CategoryView MapCategory(Category value) => new(value.Id, value.ParentId, value.Name, value.Path, value.Depth, value.IsLeaf, value.IsActive, value.Version);

    private static BrandView MapBrand(Brand value) => new(value.Id, value.Name, value.IsActive, value.Version);

    private static AttributeView MapAttribute(AttributeDefinition value, IEnumerable<AttributeValue> values, IReadOnlyList<string>? roles = null) => new(value.Id, value.Code, value.Name, value.DataType switch { AttributeDataType.SingleSelect => "SINGLE_SELECT", AttributeDataType.MultiSelect => "MULTI_SELECT", _ => value.DataType.ToString().ToUpperInvariant() }, value.SelectionMode, value.Unit, value.IsActive, value.Version, values.Select(x => new AttributeValueView(x.Id, x.Value, x.SortOrder, x.IsActive)).ToList(), roles);

    private async Task<HashSet<Guid>> DescendantIdsAsync(Guid tenantId, Guid parentId, CancellationToken cancellationToken)
    {
        var all = await db.Categories.AsNoTracking().Where(x => x.TenantId == tenantId).Select(x => new { x.Id, x.ParentId }).ToListAsync(cancellationToken); var result = new HashSet<Guid>(); var pending = new Queue<Guid>(); pending.Enqueue(parentId); while (pending.TryDequeue(out var id)) foreach (var child in all.Where(x => x.ParentId == id)) if (result.Add(child.Id)) pending.Enqueue(child.Id); return result;
    }

    private async Task RebuildDescendantPathsAsync(Category root, CancellationToken cancellationToken)
    {
        var all = await db.Categories.Where(x => x.TenantId == root.TenantId).ToListAsync(cancellationToken); var queue = new Queue<Category>(); queue.Enqueue(root); while (queue.TryDequeue(out var parent)) foreach (var child in all.Where(x => x.ParentId == parent.Id)) { child.Path = $"{parent.Path} / {child.Name}"; child.Depth = parent.Depth + 1; child.BumpVersion(); child.UpdatedAt = timeProvider.GetUtcNow(); queue.Enqueue(child); }
    }

    // A category is a leaf while no active category sits under it. The edited category is taken as it stands in memory: the
    // database still holds its old parent and state until the save that follows, so asking the database alone left a new
    // parent marked as a leaf and an emptied old parent marked as none.
    private async Task RefreshLeafAsync(Guid tenantId, Guid? id, Category edited, CancellationToken cancellationToken)
    {
        if (id is not Guid categoryId) return;
        var parent = await db.Categories.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == categoryId, cancellationToken);
        if (parent is null) return;
        var isLeaf = !(edited.ParentId == categoryId && edited.IsActive)
            && !await db.Categories.AnyAsync(x => x.TenantId == tenantId && x.ParentId == categoryId && x.IsActive && x.Id != edited.Id, cancellationToken);
        if (parent.IsLeaf == isLeaf) return;
        parent.IsLeaf = isLeaf; parent.BumpVersion(); parent.UpdatedAt = timeProvider.GetUtcNow();
    }

    // A category name, on create and on update alike: trimmed, 1-160 characters.
    private static ServiceResult<CategoryView>? CategoryNameError(string name) =>
        name.Length is < 1 or > 160 ? CatalogResults.Invalid<CategoryView>("name", "Kategori adı 1-160 karakter olmalıdır.") : null;

    // A brand name, on create and on update alike: trimmed, 1-160 characters.
    private static ServiceResult<BrandView>? BrandNameError(string name) =>
        name.Length is < 1 or > 160 ? CatalogResults.Invalid<BrandView>("name", "Marka adı 1-160 karakter olmalıdır.") : null;
}
