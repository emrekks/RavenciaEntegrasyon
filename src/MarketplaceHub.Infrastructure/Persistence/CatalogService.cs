using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Shopify;
using MarketplaceHub.Infrastructure.Files;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed partial class CatalogService(AppDbContext db, CursorCodec cursors, IConfiguration configuration, TimeProvider timeProvider, IMemoryCache countCache, CategoryRequirementsCache? requirementsCache = null, ILogger<CatalogService>? logger = null) : ICatalogService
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
        var name = command.Name.Trim(); if (name.Length is < 1 or > 160) return Invalid<CategoryView>("name", "Kategori adı 1-160 karakter olmalıdır.");
        Category? parent = null;
        if (command.ParentId is Guid parentId)
        {
            parent = await db.Categories.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == parentId, cancellationToken);
            if (parent is null) return NotFound<CategoryView>();
        }
        var normalized = Normalize(name);
        var keys = LookupKeys(name);
        var existing = await db.Categories.Where(x => x.TenantId == tenantId && x.ParentId == command.ParentId && keys.Contains(x.NormalizedName)).OrderBy(x => x.NormalizedName == normalized ? 0 : 1).ThenBy(x => x.Id).FirstOrDefaultAsync(cancellationToken);
        if (existing?.IsActive == true) return Conflict<CategoryView>("CATEGORY_DUPLICATE", "Aynı üst kategoride bu ad zaten var.");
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
        return category is null ? NotFound<CategoryView>() : ServiceResult<CategoryView>.Ok(MapCategory(category));
    }

    public async Task<ServiceResult<CategoryView>> UpdateCategoryAsync(Guid tenantId, Guid id, long expectedVersion, UpdateCategoryCommand command, CancellationToken cancellationToken)
    {
        var category = await db.Categories.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken); if (category is null) return NotFound<CategoryView>();
        if (category.Version != expectedVersion) return Precondition<CategoryView>(category.Version);
        if (command.ParentId == id) return Conflict<CategoryView>("CATEGORY_PARENT_CYCLE", "Kategori kendisinin üst kategorisi olamaz.");
        Category? parent = null;
        if (command.ParentId is Guid parentId)
        {
            parent = await db.Categories.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == parentId, cancellationToken); if (parent is null) return NotFound<CategoryView>();
            var descendants = await DescendantIdsAsync(tenantId, id, cancellationToken); if (descendants.Contains(parentId)) return Conflict<CategoryView>("CATEGORY_PARENT_CYCLE", "Kategori kendi altına taşınamaz.");
        }
        var normalized = Normalize(command.Name); var nameKeys = LookupKeys(command.Name); if (await db.Categories.AnyAsync(x => x.TenantId == tenantId && x.Id != id && x.ParentId == command.ParentId && nameKeys.Contains(x.NormalizedName), cancellationToken)) return Conflict<CategoryView>("CATEGORY_DUPLICATE", "Aynı üst kategoride bu ad zaten var.");
        var previousParent = category.ParentId; category.Name = command.Name.Trim(); category.NormalizedName = normalized; category.ParentId = command.ParentId; category.Path = parent is null ? category.Name : $"{parent.Path} / {category.Name}"; category.Depth = parent is null ? 0 : parent.Depth + 1; category.IsActive = command.IsActive; category.BumpVersion(); category.UpdatedAt = timeProvider.GetUtcNow();
        await RebuildDescendantPathsAsync(category, cancellationToken); await RefreshLeafAsync(tenantId, previousParent, cancellationToken); await RefreshLeafAsync(tenantId, command.ParentId, cancellationToken); await db.SaveChangesAsync(cancellationToken); return ServiceResult<CategoryView>.Ok(MapCategory(category));
    }

    public async Task<PageResult<BrandView>> ListBrandsAsync(Guid tenantId, int limit, string? after, CancellationToken cancellationToken)
    {
        var afterId = Decode(after); var query = db.Brands.AsNoTracking().Where(x => x.TenantId == tenantId); if (afterId != Guid.Empty) query = query.Where(x => x.Id.CompareTo(afterId) > 0);
        var rows = await query.OrderBy(x => x.Id).Take(limit + 1).ToListAsync(cancellationToken); return Page(rows, limit, MapBrand);
    }

    public async Task<ServiceResult<BrandView>> CreateBrandAsync(Guid tenantId, CreateBrandCommand command, CancellationToken cancellationToken)
    {
        var name = command.Name.Trim(); if (name.Length is < 1 or > 160) return Invalid<BrandView>("name", "Marka adı 1-160 karakter olmalıdır."); var normalized = Normalize(name); var keys = LookupKeys(name);
        if (await db.Brands.AnyAsync(x => x.TenantId == tenantId && keys.Contains(x.NormalizedName), cancellationToken)) return Conflict<BrandView>("BRAND_DUPLICATE", "Bu marka zaten var.");
        var now = timeProvider.GetUtcNow(); var brand = new Brand { Id = Guid.CreateVersion7(), TenantId = tenantId, Name = name, NormalizedName = normalized, CreatedAt = now, UpdatedAt = now };
        db.Brands.Add(brand); await db.SaveChangesAsync(cancellationToken); return ServiceResult<BrandView>.Ok(MapBrand(brand));
    }

    public async Task<ServiceResult<BrandView>> GetBrandAsync(Guid tenantId, Guid id, CancellationToken cancellationToken)
    {
        var brand = await db.Brands.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken);
        return brand is null ? NotFound<BrandView>() : ServiceResult<BrandView>.Ok(MapBrand(brand));
    }

    public async Task<ServiceResult<BrandView>> UpdateBrandAsync(Guid tenantId, Guid id, long expectedVersion, UpdateBrandCommand command, CancellationToken cancellationToken)
    {
        var brand = await db.Brands.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken); if (brand is null) return NotFound<BrandView>(); if (brand.Version != expectedVersion) return Precondition<BrandView>(brand.Version);
        var normalized = Normalize(command.Name); var nameKeys = LookupKeys(command.Name); if (await db.Brands.AnyAsync(x => x.TenantId == tenantId && x.Id != id && nameKeys.Contains(x.NormalizedName), cancellationToken)) return Conflict<BrandView>("BRAND_DUPLICATE", "Bu marka zaten var.");
        brand.Name = command.Name.Trim(); brand.NormalizedName = normalized; brand.IsActive = command.IsActive; brand.UpdatedAt = timeProvider.GetUtcNow(); brand.BumpVersion(); await db.SaveChangesAsync(cancellationToken); return ServiceResult<BrandView>.Ok(MapBrand(brand));
    }

    public async Task<PageResult<AttributeView>> ListAttributesAsync(Guid tenantId, int limit, string? after, CancellationToken cancellationToken)
    {
        var afterId = Decode(after); var query = db.AttributeDefinitions.AsNoTracking().Where(x => x.TenantId == tenantId && x.IsActive); if (afterId != Guid.Empty) query = query.Where(x => x.Id.CompareTo(afterId) > 0);
        var rows = await query.OrderBy(x => x.Id).Take(limit + 1).ToListAsync(cancellationToken); var ids = rows.Take(limit).Select(x => x.Id).ToArray(); var values = await db.AttributeValues.AsNoTracking().Where(x => x.TenantId == tenantId && ids.Contains(x.AttributeId)).OrderBy(x => x.SortOrder).ToListAsync(cancellationToken);
        var roleRows = await db.CategoryAttributeRequirements.AsNoTracking().Where(x => x.TenantId == tenantId && ids.Contains(x.AttributeId) && (x.IsPanelScoped || x.Role == "OPTION")).Select(x => new { x.AttributeId, x.Role }).ToListAsync(cancellationToken);
        var roles = roleRows.GroupBy(x => x.AttributeId).ToDictionary(group => group.Key, group => (IReadOnlyList<string>)group.Select(x => NormalizeRequirementRole(x.Role)).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList());
        return Page(rows, limit, attribute => MapAttribute(attribute, values.Where(x => x.AttributeId == attribute.Id), roles.GetValueOrDefault(attribute.Id)));
    }

    public async Task<ServiceResult<AttributeView>> CreateAttributeAsync(Guid tenantId, CreateAttributeCommand command, CancellationToken cancellationToken)
    {
        if (!TryAttributeType(command.DataType, out var dataType)) return Invalid<AttributeView>("dataType", "İzinli tipler TEXT, NUMBER, SINGLE_SELECT, MULTI_SELECT ve BOOLEAN'dır.");
        var code = NormalizeCode(command.Code); if (code.Length is < 1 or > 96) return Invalid<AttributeView>("code", "Özellik kodu geçersizdir.");
        var requestedValues = command.Values
            .Select(value => new { Value = value.Value.Trim(), NormalizedValue = NormalizeValue(value.Value), value.SortOrder })
            .ToList();
        if (requestedValues.GroupBy(value => value.NormalizedValue).Any(group => group.Count() > 1)) return Invalid<AttributeView>("values", "Aynı özellik değeri tekrarlanamaz.");
        if (dataType is AttributeDataType.SingleSelect or AttributeDataType.MultiSelect && requestedValues.Count == 0) return Invalid<AttributeView>("values", "Seçimli özellik en az bir değer ister.");

        var now = timeProvider.GetUtcNow();
        var existingAttribute = await db.AttributeDefinitions.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Code == code, cancellationToken);
        if (existingAttribute is not null)
        {
            if (existingAttribute.IsActive) return Conflict<AttributeView>("ATTRIBUTE_DUPLICATE", "Bu özellik kodu zaten var.");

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
        var name = command.Name?.Trim() ?? "";
        if (name.Length is < 1 or > 160) return Invalid<AttributeView>("name", "Özellik adı 1-160 karakter olmalıdır.");
        var attribute = await db.AttributeDefinitions.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == attributeId && x.IsActive, cancellationToken);
        if (attribute is null) return NotFound<AttributeView>();
        if (attribute.Version != expectedVersion) return Precondition<AttributeView>(attribute.Version);
        var key = Normalize(name);
        var others = await db.AttributeDefinitions.AsNoTracking().Where(x => x.TenantId == tenantId && x.IsActive && x.Id != attributeId).Select(x => x.Name).ToListAsync(cancellationToken);
        if (others.Any(other => Normalize(other) == key)) return Conflict<AttributeView>("ATTRIBUTE_NAME_DUPLICATE", "Bu adda başka bir özellik var.");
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
        if (attribute is null) return NotFound<AttributeView>();
        if (attribute.Version != expectedVersion) return Precondition<AttributeView>(attribute.Version);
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
        if (attribute is null) return NotFound<AttributeView>();
        if (attribute.DataType == AttributeDataType.Text)
        {
            attribute.DataType = AttributeDataType.SingleSelect;
            attribute.SelectionMode = "SINGLE";
        }
        else if (attribute.DataType is not (AttributeDataType.SingleSelect or AttributeDataType.MultiSelect))
        {
            return Invalid<AttributeView>("values", "Yalnız metin veya seçim tipindeki özelliklere seçenek değeri eklenebilir.");
        }
        var normalized = values.Select(x => NormalizeValue(x.Value)).ToArray();
        if (normalized.Length == 0 || normalized.Any(string.IsNullOrWhiteSpace) || normalized.Distinct().Count() != normalized.Length) return Invalid<AttributeView>("values", "En az bir benzersiz ve boş olmayan seçenek değeri girin.");
        var existing = await db.AttributeValues.Where(x => x.TenantId == tenantId && x.AttributeId == attributeId).OrderBy(x => x.SortOrder).ToListAsync(cancellationToken);
        if (existing.Any(x => x.IsActive && normalized.Any(key => CatalogKeyNormalizer.SameKey(x.NormalizedValue, key, 320)))) return Conflict<AttributeView>("ATTRIBUTE_VALUE_DUPLICATE", "Seçenek değerlerinden biri bu özellikte zaten var.");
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
        var optionNameKeys = LookupKeys(attribute.Name);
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
        if (attribute.Version != expectedVersion) return Precondition<AttributeView>(attribute.Version);
        var normalized = NormalizeValue(command.Value);
        if (string.IsNullOrWhiteSpace(normalized)) return Invalid<AttributeView>("value", "Değer boş olamaz.");
        var value = await db.AttributeValues.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.AttributeId == attributeId && x.Id == valueId && x.IsActive, cancellationToken);
        if (value is null) return ServiceResult<AttributeView>.Fail("ATTRIBUTE_VALUE_NOT_FOUND", "Seçenek değeri bulunamadı.", 404);
        var valueKeys = LookupKeys(command.Value, 320);
        if (await db.AttributeValues.AnyAsync(x => x.TenantId == tenantId && x.AttributeId == attributeId && x.IsActive && x.Id != valueId && valueKeys.Contains(x.NormalizedValue), cancellationToken))
            return Conflict<AttributeView>("ATTRIBUTE_VALUE_DUPLICATE", "Bu özellikte aynı değer zaten var.");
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
        if (attribute.Version != expectedVersion) return Precondition<AttributeView>(attribute.Version);

        var values = await db.AttributeValues
            .Where(x => x.TenantId == tenantId && x.AttributeId == attributeId && x.IsActive)
            .OrderBy(x => x.SortOrder)
            .ThenBy(x => x.Id)
            .ToListAsync(cancellationToken);
        var requestedIds = command.ValueIds?.ToArray() ?? [];
        if (requestedIds.Length != values.Count || requestedIds.Distinct().Count() != requestedIds.Length || values.Any(value => !requestedIds.Contains(value.Id)))
            return Invalid<AttributeView>("valueIds", "Değer sıralaması bu özelliğin etkin değerlerinin tamamını içermelidir.");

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
        if (!await db.Categories.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.Id == categoryId, cancellationToken)) return NotFound<IReadOnlyList<CategoryAttributeRequirementView>>();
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
            .ToDictionary(group => group.Key, group => (IReadOnlyList<string>)group.Select(x => NormalizeRequirementRole(x.Role)).Distinct(StringComparer.Ordinal).ToList());
        var valuesByAttribute = values.ToLookup(value => value.AttributeId);
        var attributeLookup = attributes.ToDictionary(x => x.Id, x => MapAttribute(x, valuesByAttribute[x.Id], roles.GetValueOrDefault(x.Id)));
        IReadOnlyList<CategoryAttributeRequirementView> result = requirements.Where(x => attributeLookup.ContainsKey(x.AttributeId)).Select(x => new CategoryAttributeRequirementView(x.AttributeId, x.IsRequired, x.AllowsCustomValue, x.DisplayOrder, attributeLookup[x.AttributeId], NormalizeRequirementRole(x.Role), webColorAttributeIds.Contains(x.AttributeId))).ToList();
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
                                 join item in db.ReferenceItems.AsNoTracking()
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
            .Where(item => IsWebColorAttributeName(item.Name))
            .Select(item => item.LocalId)
            .ToHashSet();
    }

    public async Task<ServiceResult<IReadOnlyList<AttributeRequirementCommand>>> ReplaceRequirementsAsync(Guid tenantId, Guid categoryId, long expectedVersion, IReadOnlyList<AttributeRequirementCommand> requirements, CancellationToken cancellationToken)
    {
        var category = await db.Categories.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == categoryId, cancellationToken); if (category is null) return NotFound<IReadOnlyList<AttributeRequirementCommand>>(); if (category.Version != expectedVersion) return Precondition<IReadOnlyList<AttributeRequirementCommand>>(category.Version);
        if (requirements.Select(x => x.AttributeId).Distinct().Count() != requirements.Count) return Invalid<IReadOnlyList<AttributeRequirementCommand>>("requirements", "Özellik gereksinimi tekrarlanamaz.");
        var optionCount = requirements.Count(x => string.Equals(NormalizeRequirementRole(x.Role), "OPTION", StringComparison.Ordinal));
        if (optionCount > 2) return Invalid<IReadOnlyList<AttributeRequirementCommand>>("requirements", "Bir kategoride en fazla 2 seçenek grubu tanımlanabilir.");
        var ids = requirements.Select(x => x.AttributeId).ToArray(); if (await db.AttributeDefinitions.CountAsync(x => x.TenantId == tenantId && ids.Contains(x.Id) && x.IsActive, cancellationToken) != ids.Length) return Invalid<IReadOnlyList<AttributeRequirementCommand>>("requirements", "Etkin olmayan veya bulunmayan özellik vardır.");
        var current = await db.CategoryAttributeRequirements.Where(x => x.TenantId == tenantId && x.CategoryId == categoryId).ToListAsync(cancellationToken); db.CategoryAttributeRequirements.RemoveRange(current); db.CategoryAttributeRequirements.AddRange(requirements.Select(x => new CategoryAttributeRequirement { Id = Guid.CreateVersion7(), TenantId = tenantId, CategoryId = categoryId, AttributeId = x.AttributeId, IsRequired = x.IsRequired, AllowsCustomValue = x.AllowsCustomValue, IsPanelScoped = true, Role = NormalizeRequirementRole(x.Role), DisplayOrder = x.DisplayOrder })); category.BumpVersion(); category.UpdatedAt = timeProvider.GetUtcNow(); await db.SaveChangesAsync(cancellationToken); return ServiceResult<IReadOnlyList<AttributeRequirementCommand>>.Ok(requirements);
    }

    public Task<PageResult<ProductView>> ListProductsAsync(Guid tenantId, int limit, string? after, string? status, string? search, string? platform, string? stock, string? sort, CancellationToken cancellationToken) =>
        ListProductsAsync(tenantId, limit, after, status, search, platform, stock, sort, sqlPaging: true, cancellationToken);

    // sqlPaging false: the in-memory grouping, never a request's path since P6: the reference the database list is tested
    // against (KATALOG-10).
    internal async Task<PageResult<ProductView>> ListProductsAsync(Guid tenantId, int limit, string? after, string? status, string? search, string? platform, string? stock, string? sort, bool sqlPaging, CancellationToken cancellationToken)
    {
        var hasPlatformStatusFilter = TryProductPlatformFilter(platform?.Trim() ?? string.Empty, out var platformFilterCode, out var platformFilterState);
        var query = VisibleProducts(tenantId);
        ApplyProductFilters(ref query, tenantId, status, platform);
        // P6 (PRF-015): while the stored model links do not give the model-code rule's grouping, the cards carry the rule's
        // model instead of their link (WithRuleModelsAsync), so the database list below groups them as the rule does.
        if (sqlPaging && !await FamilyIdMatchesModelCodeRuleCachedAsync(tenantId, cancellationToken))
            query = await WithRuleModelsAsync(tenantId, query, cancellationToken);
        // The search keeps whole models: a card matched by one variant's stock code or barcode, one colour's code or its
        // title brings every card of its model the other filters keep, so the card shows all its colours and sizes and the
        // count counts models, not matches.
        var searchText = search?.Trim();
        var searchMatches = string.IsNullOrEmpty(searchText) ? null : ProductSearchMatches(query, tenantId, searchText);
        var countKey = $"catalog:product-family-count:v3:{tenantId:N}:{status?.Trim()}:{search?.Trim()}:{platform?.Trim()}:{stock?.Trim()}";
        var cachedCount = hasPlatformStatusFilter ? null : countCache.Get(countKey);
        var catalogSort = ProductCatalogSort.Parse(sort);
        var afterCreatedAt = default(DateTimeOffset);
        var afterId = Guid.Empty;
        ProductCatalogSortKey? afterSortKey = null;
        if (!string.IsNullOrWhiteSpace(after))
        {
            var validCursor = catalogSort is null
                ? cursors.TryDecodeProduct(after, out afterCreatedAt, out afterId)
                : cursors.TryDecodeProductSort(after, catalogSort.Value, out var sortKey) && (afterSortKey = sortKey) is not null;
            if (!validCursor) throw new ArgumentException("Cursor geçersiz veya süresi dolmuş.", nameof(after));
        }
        // KATALOG-10: the models are paged in SQL by COALESCE(FamilyId, Id).
        // KATALOG-10 (round 7): the stock filters, the platform-state filters and the price and stock sorts too: the filters
        // narrow the cards in the database, the sorts read one metric per model from the database and order those rows.
        // KATALOG-10 (round 8): the platform state too, by the same rules written once as expressions
        // (ApplyPlatformStateFilterInSqlAsync); the in-memory reference below keeps them compiled.
        // P6: every request, the sorted pages ordered and cut in the database as well.
        if (sqlPaging)
        {
            if (searchMatches is not null)
            {
                // The matched models are read once (the list composes count, heads and pages over the query).
                var matchedFamilies = await searchMatches.Select(product => product.FamilyId ?? product.Id).Distinct().ToArrayAsync(cancellationToken);
                query = query.Where(product => matchedFamilies.Contains(product.FamilyId ?? product.Id));
            }
            if (!string.IsNullOrWhiteSpace(stock)) query = await ApplyStockFilterInSqlAsync(tenantId, query, stock, cancellationToken);
            if (hasPlatformStatusFilter) query = await ApplyPlatformStateFilterInSqlAsync(tenantId, query, platformFilterCode, platformFilterState, cancellationToken);
            return catalogSort is null
                ? await ListProductFamiliesInSqlAsync(tenantId, query, afterCreatedAt, afterId, limit, countKey, cachedCount as int?, cancellationToken)
                : await ListSortedProductFamiliesInSqlAsync(tenantId, query, catalogSort, afterSortKey, limit, countKey, cachedCount as int?, cancellationToken);
        }
        // The in-memory reference (tests only): the family grouping by the model-code rule, the stock and platform filters
        // and the paging over the whole filtered catalog, on narrow rows; full rows are read only for the page. A platform
        // refresh updates the card content but must not reshuffle the catalog: insertion order, not UpdatedAt.
        var allProducts = await query.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Select(ProductShape).ToListAsync(cancellationToken);
        var allProductIds = allProducts.Select(x => x.Id).ToArray();
        var allVariants = await VariantShapes(tenantId).Where(x => query.Any(product => product.Id == x.ProductId)).ToListAsync(cancellationToken);
        var inventoryByVariant = await db.InventoryItems.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.LocationCode == "MAIN" && query.Any(product => db.ProductVariants.Any(variant => variant.TenantId == tenantId && variant.Id == x.VariantId && variant.ProductId == product.Id)))
            .GroupBy(x => x.VariantId)
            .Select(group => new { VariantId = group.Key, TotalStock = group.Sum(x => x.OnHand) })
            .ToDictionaryAsync(x => x.VariantId, x => x.TotalStock, cancellationToken);
        if (searchMatches is not null)
        {
            // The models of the matched cards by the model-code rule, every card of them kept.
            var matchedIds = (await searchMatches.Select(product => product.Id).ToArrayAsync(cancellationToken)).ToHashSet();
            var variantsByProductForSearch = allVariants
                .GroupBy(x => x.ProductId)
                .ToDictionary(group => group.Key, group => (IReadOnlyList<ProductVariant>)group.ToList());
            string FamilyKeyOf(CatalogCard product) => ProductFamilyKey(product, variantsByProductForSearch.GetValueOrDefault(product.Id) ?? []);
            var matchedFamilyKeys = allProducts.Where(product => matchedIds.Contains(product.Id)).Select(FamilyKeyOf).ToHashSet(StringComparer.Ordinal);
            allProducts = allProducts.Where(product => matchedFamilyKeys.Contains(FamilyKeyOf(product))).ToList();
            allProductIds = allProducts.Select(x => x.Id).ToArray();
            var keptIds = allProductIds.ToHashSet();
            allVariants = allVariants.Where(x => keptIds.Contains(x.ProductId)).ToList();
        }
        if (!string.IsNullOrWhiteSpace(stock))
        {
            var variantsByProductForFilter = allVariants
                .GroupBy(x => x.ProductId)
                .ToDictionary(group => group.Key, group => (IReadOnlyList<ProductVariant>)group.ToList());
            var stockByProduct = variantsByProductForFilter.ToDictionary(x => x.Key, x => ProductStockPolicy.TotalStock(x.Value, inventoryByVariant));
            // GAP and LOW are decided per model (the list groups by model code): the models whose cards still have stock.
            var stockedModels = allProducts
                .Where(product => !ProductDraftPolicy.IsDraft(product.Status) && stockByProduct.GetValueOrDefault(product.Id) > 0)
                .Select(product => ProductFamilyKey(product, variantsByProductForFilter.GetValueOrDefault(product.Id) ?? []))
                .ToHashSet(StringComparer.Ordinal);
            // A stock filter shows the cards the stock counts count (ProductSummaryAsync): never a draft.
            allProducts = allProducts.Where(product => !ProductDraftPolicy.IsDraft(product.Status) && stock.Trim().ToUpperInvariant() switch
            {
                "OUT" => stockByProduct.GetValueOrDefault(product.Id) <= 0,
                // A colour with at least half its variants sold out while the model still has stock (a colour sold out in
                // every size too, a one-size colour among them).
                "LOW" => stockedModels.Contains(ProductFamilyKey(product, variantsByProductForFilter.GetValueOrDefault(product.Id) ?? []))
                    && ProductStockPolicy.IsLowStock(variantsByProductForFilter.GetValueOrDefault(product.Id) ?? [], inventoryByVariant),
                // Some variant sold out while the model still has stock (one size of a colour is enough; a colour sold out
                // in every size is listed too, so a model of one-size colours shows its sold-out colours).
                "GAP" => stockedModels.Contains(ProductFamilyKey(product, variantsByProductForFilter.GetValueOrDefault(product.Id) ?? []))
                    && ProductStockPolicy.HasSoldOutVariant(variantsByProductForFilter.GetValueOrDefault(product.Id) ?? [], inventoryByVariant),
                "OK" => stockByProduct.GetValueOrDefault(product.Id) > 0
                    && !ProductStockPolicy.IsLowStock(variantsByProductForFilter.GetValueOrDefault(product.Id) ?? [], inventoryByVariant),
                _ => true
            }).ToList();
            allProductIds = allProducts.Select(x => x.Id).ToArray();
            allVariants = allVariants.Where(x => allProductIds.Contains(x.ProductId)).ToList();
        }
        if (hasPlatformStatusFilter)
        {
            var kept = await PlatformStateProductIdsAsync(tenantId, allProducts, allVariants, platformFilterCode, platformFilterState, cancellationToken);
            allProducts = allProducts.Where(product => kept.Contains(product.Id)).ToList();
            allProductIds = allProducts.Select(x => x.Id).ToArray();
            allVariants = allVariants.Where(x => allProductIds.Contains(x.ProductId)).ToList();
        }
        var variantsByProduct = allVariants.GroupBy(x => x.ProductId).ToDictionary(x => x.Key, x => x.ToList());
        var families = allProducts
            .GroupBy(product => ProductFamilyKey(product, variantsByProduct.GetValueOrDefault(product.Id) ?? []), StringComparer.Ordinal)
            .Select(group => new ProductFamily(group.Key, group.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).First(), group.ToList()))
            .OrderByDescending(x => x.Primary.CreatedAt).ThenByDescending(x => x.Primary.Id)
            .ToList();
        var totalCount = cachedCount is int count ? count : families.Count;
        if (cachedCount is not int)
            countCache.Set(countKey, totalCount, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(15), Size = 1 });
        if (catalogSort is not null)
            return await ListSortedProductFamiliesAsync(tenantId, query, families, variantsByProduct, inventoryByVariant, catalogSort, afterSortKey, limit, totalCount, cancellationToken);
        var pageFamilies = families
            .Where(x => afterId == Guid.Empty || x.Primary.CreatedAt < afterCreatedAt || x.Primary.CreatedAt == afterCreatedAt && x.Primary.Id.CompareTo(afterId) < 0)
            .Take(limit)
            .ToList();
        var pageProductIds = pageFamilies.SelectMany(x => x.Products).Select(x => x.Id).ToArray();
        var fullProducts = await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && pageProductIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, cancellationToken);
        var products = pageProductIds.Where(fullProducts.ContainsKey).Select(productId => fullProducts[productId]).ToList();
        var variants = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && pageProductIds.Contains(x.ProductId)).ToListAsync(cancellationToken);
        var views = await WithFamilyImagesAsync(tenantId, await BuildProductViewsAsync(tenantId, products, variants, cancellationToken, listShape: true), cancellationToken);
        var lastFamily = pageFamilies.LastOrDefault();
        var hasMore = lastFamily is not null && families.Any(x => x.Primary.CreatedAt < lastFamily.Primary.CreatedAt || x.Primary.CreatedAt == lastFamily.Primary.CreatedAt && x.Primary.Id.CompareTo(lastFamily.Primary.Id) < 0);
        return new(views, hasMore ? cursors.EncodeProduct(lastFamily!.Primary.CreatedAt, lastFamily.Primary.Id) : null, hasMore, totalCount);
    }

    // Price and stock sorting run over every card of the filtered catalog, by the values the card shows: the lowest
    // effective sale price of its variants (BuildProductViewsAsync: channel offer, else variant, else product default)
    // and the total MAIN stock. The cursor carries the last card's value, so page 2 continues where page 1 ended.
    private async Task<PageResult<ProductView>> ListSortedProductFamiliesAsync(Guid tenantId, IQueryable<CatalogCard> query, IReadOnlyList<ProductFamily> families, IReadOnlyDictionary<Guid, List<ProductVariant>> variantsByProduct, IReadOnlyDictionary<Guid, decimal> inventoryByVariant, ProductCatalogSort catalogSort, ProductCatalogSortKey? afterSortKey, int limit, int totalCount, CancellationToken cancellationToken)
    {
        var offerPriceByVariant = new Dictionary<Guid, decimal>();
        if (catalogSort.ByPrice)
        {
            // The card takes each variant's first offer, active ones first (BuildProductViewsAsync's order).
            var offers = await db.ChannelOffers.AsNoTracking()
                .Where(x => x.TenantId == tenantId && query.Any(product => db.ProductVariants.Any(variant => variant.TenantId == tenantId && variant.Id == x.VariantId && variant.ProductId == product.Id)))
                .OrderByDescending(x => x.Status == "ACTIVE").ThenBy(x => x.Id)
                .Select(x => new { x.VariantId, x.SalePrice })
                .ToListAsync(cancellationToken);
            foreach (var offer in offers) offerPriceByVariant.TryAdd(offer.VariantId, offer.SalePrice);
        }
        decimal? FamilyMetric(ProductFamily family)
        {
            var familyVariants = family.Products.SelectMany(product => (variantsByProduct.GetValueOrDefault(product.Id) ?? []).Select(variant => (product, variant))).ToList();
            if (catalogSort.ByPrice)
                return CatalogPricePolicy.MinimumPositivePrice(familyVariants.Select(item => CatalogPricePolicy.EffectiveSalePrice(offerPriceByVariant.TryGetValue(item.variant.Id, out var salePrice) ? salePrice : null, item.variant.DefaultSalePrice, item.product.DefaultSalePrice)));
            var stocked = familyVariants.Where(item => inventoryByVariant.ContainsKey(item.variant.Id)).ToList();
            return stocked.Count == 0 ? null : stocked.Sum(item => inventoryByVariant[item.variant.Id]);
        }
        var ordered = families
            .Select(family => (Family: family, Key: new ProductCatalogSortKey(FamilyMetric(family), family.Primary.CreatedAt, family.Primary.Id)))
            .OrderBy(item => item.Key, catalogSort)
            .ToList();
        var pageItems = ordered
            .Where(item => afterSortKey is not { } afterKey || catalogSort.Compare(item.Key, afterKey) > 0)
            .Take(limit)
            .ToList();
        var pageProductIds = pageItems.SelectMany(item => item.Family.Products).Select(x => x.Id).ToArray();
        var fullProducts = await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && pageProductIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, cancellationToken);
        var products = pageProductIds.Where(fullProducts.ContainsKey).Select(productId => fullProducts[productId]).ToList();
        var variants = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && pageProductIds.Contains(x.ProductId)).ToListAsync(cancellationToken);
        var views = await WithFamilyImagesAsync(tenantId, await BuildProductViewsAsync(tenantId, products, variants, cancellationToken, listShape: true), cancellationToken);
        var hasMore = pageItems.Count > 0 && catalogSort.Compare(ordered[^1].Key, pageItems[^1].Key) > 0;
        return new(views, hasMore ? cursors.EncodeProductSort(catalogSort.Value, pageItems[^1].Key) : null, hasMore, totalCount);
    }

    private sealed record ProductFamily(string Key, CatalogCard Primary, IReadOnlyList<CatalogCard> Products);

    // Narrow rows for catalog-wide grouping and counting; never saved or shown as they are.
    private static readonly System.Linq.Expressions.Expression<Func<CatalogCard, CatalogCard>> ProductShape = x => new CatalogCard { Id = x.Id, TenantId = x.TenantId, Title = "", Description = "", BrandId = x.BrandId, Status = x.Status, CreatedAt = x.CreatedAt, UpdatedAt = x.UpdatedAt, Version = x.Version, DefaultSalePrice = x.DefaultSalePrice };
    private IQueryable<ProductVariant> VariantShapes(Guid tenantId) => db.ProductVariants.AsNoTracking()
        .Where(x => x.TenantId == tenantId)
        // KATALOG-1: in the card's row order, so the list reads a card's model code from the same row the model link does.
        .OrderBy(x => x.SortOrder).ThenBy(x => x.Id)
        .Select(x => new ProductVariant { Id = x.Id, TenantId = x.TenantId, ProductId = x.ProductId, Sku = "", SkuNormalized = "", ModelCode = x.ModelCode, OptionSignature = x.OptionSignature, Status = x.Status, DefaultSalePrice = x.DefaultSalePrice });

    private static string ProductFamilyKey(CatalogCard product, IReadOnlyList<ProductVariant> variants)
    {
        var modelCode = variants.Select(x => x.ModelCode).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
        return ProductFamilyKeyPolicy.FamilyKey(product.Id, product.BrandId, modelCode);
    }

    // KATALOG-10 (round 7): the counts worked out in the database: each card's MAIN stock is summed there; only the cards
    // of stocked models read their narrow variant rows, for the colour groups of the low-stock count (ProductStockPolicy).
    public async Task<ProductSummaryView> ProductSummaryAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var main = db.InventoryItems.Where(item => item.TenantId == tenantId && item.LocationCode == "MAIN");
        var variants = db.ProductVariants.Where(variant => variant.TenantId == tenantId);
        var cards = VisibleProducts(tenantId).Select(product => new
        {
            product.Id,
            product.Status,
            Model = product.FamilyId ?? product.Id,
            Total = main.Where(item => variants.Any(variant => variant.Id == item.VariantId && variant.ProductId == product.Id)).Sum(item => (decimal?)item.OnHand) ?? 0m
        });
        // One narrow row per card (its id, status, model and summed stock); the variants stay in the database.
        var totals = await cards.ToListAsync(cancellationToken);
        var countedCards = totals.Where(card => !ProductDraftPolicy.IsDraft(card.Status)).ToList();
        // Düşük Stok is decided per model (as the LOW filter): the cards of the models that still have stock.
        var stockedModels = countedCards.Where(card => card.Total > 0m).Select(card => card.Model).ToHashSet();
        var candidates = countedCards.Where(card => stockedModels.Contains(card.Model)).Select(card => card.Id).ToArray();
        var rows = await variants.Where(variant => candidates.Contains(variant.ProductId))
            .Select(variant => new { variant.Id, variant.ProductId, variant.OptionSignature, Stock = main.Where(item => item.VariantId == variant.Id).Sum(item => (decimal?)item.OnHand) })
            .ToListAsync(cancellationToken);
        var stockByVariant = rows.Where(row => row.Stock is not null).ToDictionary(row => row.Id, row => row.Stock!.Value);
        var low = rows.GroupBy(row => row.ProductId)
            .Count(group => ProductStockPolicy.IsLowStock(group.Select(row => new ProductVariant { Id = row.Id, TenantId = tenantId, ProductId = row.ProductId, Sku = "", SkuNormalized = "", OptionSignature = row.OptionSignature }), stockByVariant));
        return new(totals.Count, totals.Count(card => card.Status == ProductStatus.Active), countedCards.Count(card => card.Total <= 0m), low,
            await SummaryPlatformsAsync(tenantId, cancellationToken), countedCards.Sum(card => Math.Max(0, card.Total)));
    }

    private Task<List<string>> SummaryPlatformsAsync(Guid tenantId, CancellationToken cancellationToken) =>
        (from profile in db.ChannelListingProfiles.AsNoTracking()
         join connection in db.PlatformConnections.AsNoTracking()
             on new { profile.TenantId, profile.ConnectionId } equals new { connection.TenantId, ConnectionId = connection.Id }
         where profile.TenantId == tenantId && profile.Enabled && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")
         select connection.DisplayName)
            .Distinct()
            .OrderBy(x => x)
            .ToListAsync(cancellationToken);

    // The counts worked out over every card and variant in memory: the reference ProductSummaryAsync is tested against.
    internal async Task<ProductSummaryView> ProductSummaryInMemoryAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var products = await VisibleProducts(tenantId)
            .Select(x => new { x.Id, x.Status, x.BrandId })
            .ToListAsync(cancellationToken);
        // K7 (partial): only the columns the stock counts need.
        var variants = await VariantShapes(tenantId).ToListAsync(cancellationToken);
        var inventoryByVariant = await db.InventoryItems.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.LocationCode == "MAIN")
            .GroupBy(x => x.VariantId)
            .Select(group => new { VariantId = group.Key, TotalStock = group.Sum(x => x.OnHand) })
            .ToDictionaryAsync(x => x.VariantId, x => x.TotalStock, cancellationToken);
        var stockByProduct = variants
            .GroupBy(x => x.ProductId)
            .ToDictionary(group => group.Key, group => ProductStockPolicy.TotalStock(group, inventoryByVariant));
        var variantsByProduct = variants
            .GroupBy(x => x.ProductId)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<ProductVariant>)group.ToList());
        var platforms = await (from profile in db.ChannelListingProfiles.AsNoTracking()
                               join connection in db.PlatformConnections.AsNoTracking()
                                   on new { profile.TenantId, profile.ConnectionId } equals new { connection.TenantId, ConnectionId = connection.Id }
                               where profile.TenantId == tenantId && profile.Enabled && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")
                               select connection.DisplayName)
            .Distinct()
            .OrderBy(x => x)
            .ToListAsync(cancellationToken);
        // A draft is listed (Tüm Ürünler, Taslak) but not counted in the stock figures (ProductDraftPolicy).
        var stocked = products.Where(x => !ProductDraftPolicy.IsDraft(x.Status)).ToList();
        // Düşük Stok per model, as the LOW filter decides it: the models (model-code rule) whose cards still have stock.
        string ModelKey(Guid id, Guid? brandId) => ProductFamilyKeyPolicy.FamilyKey(id, brandId,
            (variantsByProduct.GetValueOrDefault(id) ?? []).Select(x => x.ModelCode).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)));
        var stockedModels = stocked.Where(x => stockByProduct.GetValueOrDefault(x.Id) > 0).Select(x => ModelKey(x.Id, x.BrandId)).ToHashSet(StringComparer.Ordinal);

        return new(
            products.Count,
            products.Count(x => x.Status == ProductStatus.Active),
            stocked.Count(x => stockByProduct.GetValueOrDefault(x.Id) <= 0),
            stocked.Count(x => stockedModels.Contains(ModelKey(x.Id, x.BrandId))
                && ProductStockPolicy.IsLowStock(variantsByProduct.GetValueOrDefault(x.Id) ?? [], inventoryByVariant)),
            platforms,
            stocked.Sum(x => Math.Max(0, stockByProduct.GetValueOrDefault(x.Id))));
    }

    public async Task<ServiceResult<BulkProductStatusResult>> BulkSetStatusAsync(Guid tenantId, BulkProductStatusCommand command, CancellationToken cancellationToken, Guid? actorUserId = null, string? correlationId = null)
    {
        var ids = command.ProductIds.Distinct().ToArray();
        if (ids.Length is 0 or > 500) return ServiceResult<BulkProductStatusResult>.Fail("BULK_PRODUCT_LIMIT", "Toplu işlemde 1-500 ürün seçilebilir.", 422);
        if (!Enum.TryParse<ProductStatus>(command.Status, true, out var status) || status == ProductStatus.Draft)
            return ServiceResult<BulkProductStatusResult>.Fail("BULK_PRODUCT_STATUS_INVALID", "Toplu işlem yalnız ACTIVE veya ARCHIVED durumuna izin verir.", 422);

        var products = await db.Products.Where(x => x.TenantId == tenantId && ids.Contains(x.Id)).ToListAsync(cancellationToken);
        if (products.Count != ids.Length) return ServiceResult<BulkProductStatusResult>.Fail("BULK_PRODUCT_NOT_FOUND", "Seçilen ürünlerden biri bulunamadı veya bu çalışma alanına ait değil.", 404);
        // A draft goes on sale only from its editor, with every rule met (ProductDraftPolicy): the bulk change leaves it as it is.
        products.RemoveAll(product => ProductDraftPolicy.IsDraft(product.Status));
        // A closed card goes on sale only with every required field (ProductRequiredFields). Owner, 13 Nov 2026: "Eksik
        // olanı atlasın, bildirsin": the complete cards are opened, each incomplete one is skipped and returned with what
        // it misses (the panel notifies it).
        List<RequiredFieldsSkippedProduct> skipped = [];
        if (status == ProductStatus.Active
            && await IncompleteCardsAsync(tenantId, [.. products.Where(product => product.Status != ProductStatus.Active).Select(product => product.Id)], cancellationToken) is { Count: > 0 } incomplete)
        {
            skipped = [.. incomplete.Select(SkippedFor)];
            var skippedIds = incomplete.Select(item => item.Product.Id).ToHashSet();
            products.RemoveAll(product => skippedIds.Contains(product.Id));
        }
        var correlation = string.IsNullOrWhiteSpace(correlationId) ? Guid.NewGuid().ToString("N") : correlationId;
        await ApplyBulkStatusAsync(tenantId, products, status, actorUserId, correlation, timeProvider.GetUtcNow(), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<BulkProductStatusResult>.Ok(new(products.Count, skipped));
    }

    private static RequiredFieldsSkippedProduct SkippedFor(IncompleteCard card) =>
        new(card.Product.Id, card.Product.Title.Trim(), card.ModelCode, [.. card.Gaps.Select(gap => gap.Label)]);

    private sealed record IncompleteCard(CatalogCard Product, IReadOnlyList<ProductRequiredFields.Gap> Gaps, string? ModelCode);

    // The stored cards that miss a required field (ProductRequiredFields), with what they miss and their model code (the
    // first variant's), in the given order.
    private async Task<List<IncompleteCard>> IncompleteCardsAsync(Guid tenantId, IReadOnlyList<Guid> productIds, CancellationToken cancellationToken)
    {
        if (productIds.Count == 0) return [];
        var ids = productIds.Distinct().ToArray();
        // The desi as every reader sees it (its model's, EffectiveCatalog.Variants).
        var rows = (await EffectiveCatalog.Variants(db).Where(x => x.TenantId == tenantId && ids.Contains(x.ProductId))
                .OrderBy(x => x.SortOrder).ThenBy(x => x.Id)
                .Select(x => new { x.ProductId, Row = new ProductRequiredFields.Row(x.Sku, x.Barcode, x.ModelCode, x.Desi, x.DefaultListPrice, x.DefaultSalePrice) }).ToListAsync(cancellationToken))
            .GroupBy(x => x.ProductId).ToDictionary(group => group.Key, group => group.Select(x => x.Row).ToList());
        var result = new List<IncompleteCard>();
        // The cards' shared values as every reader sees them (EffectiveCatalog); the caller keeps the tracked cards.
        var effective = await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && ids.Contains(x.Id)).ToDictionaryAsync(x => x.Id, cancellationToken);
        foreach (var productId in productIds)
        {
            if (effective.GetValueOrDefault(productId) is not { } product) continue;
            var productRows = rows.GetValueOrDefault(product.Id) ?? [];
            var gaps = ProductRequiredFields.Missing(new ProductRequiredFields.Card(product.Title, product.BrandId, product.CategoryId, WarrantyGiven: product.WarrantyMonths is not null, DeliveryDaysGiven: product.DeliveryDays is not null,
                product.DefaultListPrice, product.DefaultSalePrice, productRows, VatGiven: product.VatRate is not null && !string.IsNullOrWhiteSpace(product.VatInclusion)));
            if (gaps.Count > 0) result.Add(new(product, gaps, productRows.Select(row => row.ModelCode?.Trim()).FirstOrDefault(code => !string.IsNullOrEmpty(code))));
        }
        return result;
    }

    // D4 (K8): the bulk change moves the same rows as the editor's status change: the product, its sale rows and its
    // marketplace links (a local edit). Archive and activate are both status flips only, so an archived product comes
    // back with its variants and images on activation. Drafts are left out by the caller. Nothing is saved here.
    private async Task ApplyBulkStatusAsync(Guid tenantId, IReadOnlyList<Product> products, ProductStatus status, Guid? actorUserId, string correlation, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var changedProductIds = products.Where(product => product.Status != status).Select(product => product.Id).ToArray();
        var variants = changedProductIds.Length == 0
            ? []
            : await db.ProductVariants.Where(x => x.TenantId == tenantId && changedProductIds.Contains(x.ProductId) && x.Status != status).ToListAsync(cancellationToken);
        foreach (var product in products)
        {
            if (ProductChangeLog.Status(tenantId, product.Id, null, product.Status, status, ProductChangeSources.BulkEdit, actorUserId, null, correlation, now) is { } change)
                db.ProductChangeEntries.Add(change);
            product.Status = status;
            product.ArchivedAt = status == ProductStatus.Archived ? product.ArchivedAt ?? now : null;
            product.UpdatedAt = now;
            product.BumpVersion();
        }
        foreach (var variant in variants) { variant.Status = status; variant.UpdatedAt = now; variant.BumpVersion(); }
        await CatalogLocalEdits.MarkLinksDirtyAsync(db, tenantId, changedProductIds, CatalogLocalEdits.ProductField, cancellationToken);
    }

    // Ledger sources written by order and return flows; such a movement is stock history that a delete must keep.
    private static readonly string[] OrderMovementSourceTypes = ["ORDER_LINE", "RETURN_CLAIM"];

    private static readonly string[] PendingCatalogWriteJobTypes =
    [
        MarketplaceJobTypes.ProductCreate, MarketplaceJobTypes.ProductUpdate, MarketplaceJobTypes.ProductArchive, MarketplaceJobTypes.ProductApprovalReconcile,
        MarketplaceJobTypes.PriceInventorySync, MarketplaceJobTypes.StockProjectionDispatch
    ];

    // Only a job that will still run counts. Blocked is terminal (a refused publication or bulk price/stock
    // sync stays there for good), so counting it refused the delete forever; such jobs are left as they are.
    private static readonly JobStatus[] PendingJobStatuses = [JobStatus.Pending, JobStatus.Leased, JobStatus.RetryScheduled];
    // How long a delete waits for a job that is writing to a marketplace to finish before it refuses.
    private const int RunningJobWaitSeconds = 15;

    // D3 (K19): a delete purges the variants' reservations and stock ledger. It is refused while a variant has
    // an active order reservation, has any order or return stock movement (the ledger is history, never purged),
    // or a publication or price/stock job for the product or variant is still pending; the caller archives
    // instead. Returns the Turkish reason ("... bağlı") or null when the delete may proceed.
    private async Task<string?> StockHistoryDeleteBlockAsync(Guid tenantId, Guid[] productIds, Guid[] variantIds, Guid[] inventoryIds, CancellationToken cancellationToken)
    {
        if (inventoryIds.Length > 0)
        {
            if (await db.StockReservations.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && inventoryIds.Contains(x.InventoryItemId) && x.Status == ReservationStatus.Active, cancellationToken))
                return "açık sipariş rezervasyonuna";
            if (await db.StockLedgerEntries.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && inventoryIds.Contains(x.InventoryItemId) && OrderMovementSourceTypes.Contains(x.SourceType), cancellationToken))
                return "sipariş stok hareketine";
        }
        if (productIds.Length == 0 && variantIds.Length == 0) return null;
        var pendingJobs = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && PendingCatalogWriteJobTypes.Contains(x.JobType) && PendingJobStatuses.Contains(x.Status))
            .Select(x => new { x.JobDedupKey, x.PayloadJson })
            .ToListAsync(cancellationToken);
        if (pendingJobs.Count == 0) return null;
        // Publication dedup keys carry the product id in the N form; payloads serialize ids in the D form.
        var markers = productIds.Select(productId => productId.ToString("N")).Concat(productIds.Concat(variantIds).Select(id => id.ToString("D"))).ToArray();
        return pendingJobs.Any(job => markers.Any(marker => job.JobDedupKey.Contains(marker, StringComparison.OrdinalIgnoreCase) || job.PayloadJson.Contains(marker, StringComparison.OrdinalIgnoreCase)))
            ? "bekleyen yayın veya fiyat-stok işine"
            : null;
    }

    // Owner, 6 Nov 2026: a card saved before its variants were generated holds an option-less "Tek Ürün" variant; once
    // the editor replaces it with generated variants, the save removes it, but only when nothing is tied to it: no option
    // values, no marketplace link, listing state or offer, no order line, no stock movement, reservation or return, no
    // pending job, and at least one other variant stays. Anything else keeps it (the editor then says so); unlike an
    // explicit variant delete, a kept placeholder never fails the save.
    private async Task<IReadOnlyList<Guid>> RemovablePlaceholderVariantIdsAsync(Guid tenantId, List<ProductVariant> existingVariants, IReadOnlyList<Guid> placeholderIds, IReadOnlyCollection<Guid> deletingIds, int createdCount, IReadOnlySet<Guid> updatedIds, CancellationToken cancellationToken)
    {
        var candidates = existingVariants
            .Where(variant => placeholderIds.Contains(variant.Id) && !updatedIds.Contains(variant.Id) && IsPlaceholderSignature(variant.OptionSignature))
            .Select(variant => variant.Id)
            .ToList();
        if (candidates.Count == 0) return [];
        var tied = new HashSet<Guid>();
        tied.UnionWith(await db.VariantOptionValues.AsNoTracking().Where(x => x.TenantId == tenantId && candidates.Contains(x.VariantId)).Select(x => x.VariantId).ToListAsync(cancellationToken));
        tied.UnionWith(await db.MarketplaceVariantLinks.AsNoTracking().Where(x => x.TenantId == tenantId && candidates.Contains(x.VariantId)).Select(x => x.VariantId).ToListAsync(cancellationToken));
        tied.UnionWith(await db.MarketplaceListingStates.AsNoTracking().Where(x => x.TenantId == tenantId && candidates.Contains(x.VariantId)).Select(x => x.VariantId).ToListAsync(cancellationToken));
        tied.UnionWith(await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == tenantId && candidates.Contains(x.VariantId)).Select(x => x.VariantId).ToListAsync(cancellationToken));
        tied.UnionWith(await db.OrderLines.AsNoTracking().Where(x => x.TenantId == tenantId && x.VariantId != null && candidates.Contains(x.VariantId.Value)).Select(x => x.VariantId!.Value).ToListAsync(cancellationToken));
        var inventory = await db.InventoryItems.AsNoTracking().Where(x => x.TenantId == tenantId && candidates.Contains(x.VariantId)).Select(x => new { x.Id, x.VariantId }).ToListAsync(cancellationToken);
        var inventoryIds = inventory.Select(x => x.Id).ToArray();
        if (inventoryIds.Length > 0)
        {
            var movedInventoryIds = new HashSet<Guid>();
            movedInventoryIds.UnionWith(await db.StockLedgerEntries.AsNoTracking().Where(x => x.TenantId == tenantId && inventoryIds.Contains(x.InventoryItemId)).Select(x => x.InventoryItemId).ToListAsync(cancellationToken));
            movedInventoryIds.UnionWith(await db.StockReservations.AsNoTracking().Where(x => x.TenantId == tenantId && inventoryIds.Contains(x.InventoryItemId)).Select(x => x.InventoryItemId).ToListAsync(cancellationToken));
            movedInventoryIds.UnionWith(await db.ReturnStockDispositions.AsNoTracking().Where(x => x.TenantId == tenantId && inventoryIds.Contains(x.InventoryItemId)).Select(x => x.InventoryItemId).ToListAsync(cancellationToken));
            tied.UnionWith(inventory.Where(x => movedInventoryIds.Contains(x.Id)).Select(x => x.VariantId));
        }
        var removable = new List<Guid>();
        foreach (var candidate in candidates.Where(candidate => !tied.Contains(candidate)))
        {
            if (await StockHistoryDeleteBlockAsync(tenantId, [], [candidate], [], cancellationToken) is not null) continue;
            var remaining = existingVariants.Count(variant => !deletingIds.Contains(variant.Id) && !removable.Contains(variant.Id) && variant.Id != candidate) + createdCount;
            if (remaining < 1) continue;
            removable.Add(candidate);
        }
        return removable;
    }

    private static bool IsPlaceholderSignature(string? signature) =>
        string.IsNullOrWhiteSpace(signature) || signature.Trim() == "-" || string.Equals(signature.Trim(), "Tek Ürün", StringComparison.OrdinalIgnoreCase);

    public Task<ServiceResult<ProductDeleteResult>> DeleteProductAsync(Guid tenantId, Guid id, long expectedVersion, CancellationToken cancellationToken, Guid? actorUserId = null, string? correlationId = null, bool mayDeleteLive = true) =>
        DeleteProductsAsync(tenantId, [id], expectedVersion, actorUserId, correlationId, mayDeleteLive, cancellationToken);

    public async Task<ServiceResult<ProductDeleteResult>> BulkDeleteProductsAsync(Guid tenantId, BulkProductDeleteCommand command, CancellationToken cancellationToken, Guid? actorUserId = null, string? correlationId = null, bool mayDeleteLive = true)
    {
        var ids = command.ProductIds.Distinct().ToArray();
        if (ids.Length is 0 or > 500) return ServiceResult<ProductDeleteResult>.Fail("BULK_PRODUCT_LIMIT", "Toplu silme işleminde 1-500 ürün seçilebilir.", 422);
        return await DeleteProductsAsync(tenantId, ids, null, actorUserId, correlationId, mayDeleteLive, cancellationToken);
    }

    // The audit row each card deleted for good leaves (B14B-I01): who (ActorUserId), when (CreatedAt) and what (the card,
    // its variants and the jobs cancelled with it). Catalogue data only; nothing of a buyer.
    public const string ProductDeletedAuditAction = "PRODUCT_DELETED";
    // The same for each variant a product save deletes (variantIdsToDelete, and the editor's empty placeholder rows).
    public const string VariantDeletedAuditAction = "VARIANT_DELETED";
    public const string NotDraftDeleteCode = "PRODUCT_DELETE_NOT_DRAFT";
    public const string DraftInUseDeleteCode = "PRODUCT_DELETE_DRAFT_IN_USE";

    // B14B review: deleting cards or variants for good is the owner's and administrators' (I01). Every other role that edits
    // the catalogue may delete a plain draft only: a draft card (ProductDraftPolicy) with no marketplace product or variant
    // link, no channel offer, no stock movement and no order line. A card imported FROM a marketplace with a required field
    // missing is a draft and yet listed, stocked and selling there (ImportJobProcessor): not a plain draft. For a card the
    // whole card counts; for variants deleted by a product save, the card's own links and those variants. Null: deletable.
    // Decided again under the delete's own lock (DeleteProductsAsync, the save's purge transaction), so a card put on sale
    // or linked meanwhile is not deleted on an earlier answer.
    private async Task<ServiceResult<T>?> PlainDraftRefusalAsync<T>(Guid tenantId, IReadOnlyCollection<Guid> productIds, IReadOnlyCollection<Guid>? variantIds, CancellationToken cancellationToken)
    {
        if (await db.Products.AnyAsync(x => x.TenantId == tenantId && productIds.Contains(x.Id) && x.Status != ProductStatus.Draft, cancellationToken))
            return ServiceResult<T>.Fail(NotDraftDeleteCode, "Satışa açılmış ya da kapatılmış bir ürünü veya varyantını yalnız hesap sahibi ve yöneticiler silebilir; taslakları silebilirsiniz.", 403);
        var variants = variantIds?.ToArray() ?? await db.ProductVariants.Where(x => x.TenantId == tenantId && productIds.Contains(x.ProductId)).Select(x => x.Id).ToArrayAsync(cancellationToken);
        var tied = await db.MarketplaceProductLinks.AnyAsync(x => x.TenantId == tenantId && productIds.Contains(x.ProductId), cancellationToken)
            || await db.MarketplaceVariantLinks.AnyAsync(x => x.TenantId == tenantId && variants.Contains(x.VariantId), cancellationToken)
            || await db.ChannelOffers.AnyAsync(x => x.TenantId == tenantId && variants.Contains(x.VariantId), cancellationToken)
            || await db.StockLedgerEntries.AnyAsync(x => x.TenantId == tenantId && db.InventoryItems.Any(item => item.TenantId == tenantId && item.Id == x.InventoryItemId && variants.Contains(item.VariantId)), cancellationToken)
            || await db.OrderLines.AnyAsync(x => x.TenantId == tenantId && x.VariantId != null && variants.Contains(x.VariantId.Value), cancellationToken);
        return tied
            ? ServiceResult<T>.Fail(DraftInUseDeleteCode, "Bu taslak ürün bir pazaryerine bağlı ya da teklifi, stok hareketi veya siparişi var; yalnız hesap sahibi ve yöneticiler silebilir.", 403)
            : null;
    }

    // The cards of a delete, locked until it commits: the decision above and the delete see the same rows.
    private Task<int> LockCardsAsync(Guid tenantId, Guid[] productIds, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""SELECT 1 FROM catalog.products WHERE "TenantId" = {tenantId} AND "Id" = ANY({productIds}) FOR UPDATE""", cancellationToken);


    // The jobs a delete confirmation names: those it will cancel.
    public async Task<ServiceResult<ProductDeletePreview>> PreviewProductDeleteAsync(Guid tenantId, BulkProductDeleteCommand command, CancellationToken cancellationToken)
    {
        var ids = (command.ProductIds ?? []).Distinct().ToArray();
        if (ids.Length is 0 or > 500) return ServiceResult<ProductDeletePreview>.Fail("BULK_PRODUCT_LIMIT", "Toplu silme işleminde 1-500 ürün seçilebilir.", 422);
        var variantIds = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && ids.Contains(x.ProductId)).Select(x => x.Id).ToArrayAsync(cancellationToken);
        var jobs = await PendingProductJobsAsync(tenantId, ids, variantIds, tracked: false, cancellationToken);
        return ServiceResult<ProductDeletePreview>.Ok(new(jobs.Count));
    }

    // Product-scoped job types: the job is about one product (its id in the payload); a job only asks the marketplace
    // (the approval check) writes nothing there, so it may be stopped even while it runs.
    private static readonly string[] ReadOnlyProductJobTypes = [MarketplaceJobTypes.ProductApprovalReconcile];

    // The publication and price/stock jobs still to run for these products or their variants (the product id in its N
    // form in a publication's dedup key; ids in their D form in a payload).
    private async Task<List<IntegrationJob>> PendingProductJobsAsync(Guid tenantId, Guid[] productIds, Guid[] variantIds, bool tracked, CancellationToken cancellationToken)
    {
        if (productIds.Length == 0 && variantIds.Length == 0) return [];
        var query = db.IntegrationJobs.Where(x => x.TenantId == tenantId && PendingCatalogWriteJobTypes.Contains(x.JobType) && PendingJobStatuses.Contains(x.Status));
        var jobs = await (tracked ? query : query.AsNoTracking()).ToListAsync(cancellationToken);
        var markers = productIds.Select(productId => productId.ToString("N")).Concat(productIds.Concat(variantIds).Select(id => id.ToString("D"))).ToArray();
        return jobs.Where(job => markers.Any(marker => job.JobDedupKey.Contains(marker, StringComparison.OrdinalIgnoreCase) || job.PayloadJson.Contains(marker, StringComparison.OrdinalIgnoreCase))).ToList();
    }

    // A price/stock send that also carries other products' lines is theirs too: it is not cancelled with these.
    private static bool JobCoversOnly(IntegrationJob job, HashSet<Guid> variantIds)
    {
        if (job.JobType != MarketplaceJobTypes.PriceInventorySync) return true;
        try
        {
            var lines = JsonSerializer.Deserialize<PriceInventoryJobPayload>(job.PayloadJson)?.Lines ?? [];
            return lines.All(line => variantIds.Contains(line.VariantId));
        }
        catch (JsonException) { return false; }
    }

    private async Task<ServiceResult<ProductDeleteResult>> DeleteProductsAsync(Guid tenantId, IReadOnlyList<Guid> ids, long? expectedVersion, Guid? actorUserId, string? correlationId, bool mayDeleteLive, CancellationToken cancellationToken)
    {
        // A job that is writing to a marketplace right now is let finish (a few seconds) rather than stopped halfway:
        // its outcome would be lost while the marketplace already holds it. An approval check only reads and is stopped.
        var idArray = ids.ToArray();
        // A role below the owner and administrators: a quick answer before waiting for running jobs; the decision is made
        // again under the lock below.
        if (!mayDeleteLive && await PlainDraftRefusalAsync<ProductDeleteResult>(tenantId, idArray, null, cancellationToken) is { } early) return early;
        var waitVariantIds = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && idArray.Contains(x.ProductId)).Select(x => x.Id).ToArrayAsync(cancellationToken);
        for (var wait = 0; wait < RunningJobWaitSeconds; wait++)
        {
            var running = (await PendingProductJobsAsync(tenantId, idArray, waitVariantIds, tracked: false, cancellationToken))
                .Any(job => job.Status == JobStatus.Leased && !ReadOnlyProductJobTypes.Contains(job.JobType));
            if (!running) break;
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }

        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        await LockCardsAsync(tenantId, idArray, cancellationToken);
        var products = await db.Products
            .Where(x => x.TenantId == tenantId && ids.Contains(x.Id))
            .ToListAsync(cancellationToken);
        if (expectedVersion is not null)
        {
            var product = products.SingleOrDefault(x => x.Id == ids[0]);
            if (product is null) return NotFound<ProductDeleteResult>();
            if (product.Version != expectedVersion.Value) return Precondition<ProductDeleteResult>(product.Version);
        }
        else if (products.Count != ids.Count)
        {
            return ServiceResult<ProductDeleteResult>.Fail("BULK_PRODUCT_NOT_FOUND", "Seçilen ürünlerden biri bulunamadı veya bu çalışma alanına ait değil.", 404);
        }

        if (!mayDeleteLive && await PlainDraftRefusalAsync<ProductDeleteResult>(tenantId, idArray, null, cancellationToken) is { } refusal) return refusal;
        var targetIds = products.Select(x => x.Id).ToArray();
        var modelKeys = await ProductModelLinks.KeysOfProductsAsync(db, tenantId, targetIds, cancellationToken);
        var variantRows = await db.ProductVariants.AsNoTracking()
            .Where(x => x.TenantId == tenantId && targetIds.Contains(x.ProductId))
            .Select(x => new { x.Id, x.ProductId, x.Sku })
            .ToListAsync(cancellationToken);
        var variantIds = variantRows.Select(x => x.Id).ToArray();
        // A product is deleted with its whole stock history (the owner's decision, 26 Oct 2026): its order and return
        // stock movements, reservations and return stock dispositions go with it, while the orders and returns
        // themselves stay and only lose their link to the variant. A publication or price/stock job still waiting for the
        // product has sent nothing yet and is cancelled with it; one still writing to a marketplace after the wait above,
        // or a bulk send that carries other products too, refuses the delete for now.
        var pendingJobs = await PendingProductJobsAsync(tenantId, targetIds, variantIds, tracked: true, cancellationToken);
        if (pendingJobs.Any(job => job.Status == JobStatus.Leased && !ReadOnlyProductJobTypes.Contains(job.JobType)))
            return Conflict<ProductDeleteResult>("PRODUCT_DELETE_JOB_RUNNING", "Ürünün bir işi şu an pazar yerine gönderiliyor; birkaç saniye sonra tekrar deneyin.");
        var variantSet = variantIds.ToHashSet();
        if (pendingJobs.Any(job => !JobCoversOnly(job, variantSet)))
            return Conflict<ProductDeleteResult>("PRODUCT_DELETE_BLOCKED", "Ürün, başka ürünlerle birlikte bekleyen toplu bir fiyat-stok gönderimine bağlı; gönderim bitince tekrar deneyin.");
        var cancelledAt = timeProvider.GetUtcNow();
        foreach (var job in pendingJobs)
        {
            await Jobs.JobStateMachine.CloseRunningAttemptAsync(db, job, cancelledAt, "PRODUCT_DELETED", "Ürün katalogdan silindiği için iş durduruldu.", cancellationToken);
            // The lease goes too: a worker still holding it can no longer complete the job.
            Jobs.JobStateMachine.Cancel(db, job, cancelledAt, "PRODUCT_DELETED", "Ürün katalogdan silindiği için iş iptal edildi; pazar yerine bir şey gönderilmedi.", Jobs.JobEvent.Publish, clearLease: true);
        }
        if (pendingJobs.Count > 0) await db.SaveChangesAsync(cancellationToken);
        // The pictures and size charts of the deleted cards: handed to the purge sweep once the delete has committed.
        var fileAssetIds = await db.ProductMedia.AsNoTracking().Where(x => x.TenantId == tenantId && targetIds.Contains(x.ProductId)).Select(x => x.FileAssetId)
            .Union(db.ProductSizeCharts.AsNoTracking().Where(x => x.TenantId == tenantId && targetIds.Contains(x.ProductId) && x.FileAssetId != null).Select(x => x.FileAssetId!.Value))
            .Union(db.ProductSizeCharts.AsNoTracking().Where(x => x.TenantId == tenantId && targetIds.Contains(x.ProductId) && x.LastGeneratedAssetId != null).Select(x => x.LastGeneratedAssetId!.Value))
            .ToListAsync(cancellationToken);

        await db.Database.ExecuteSqlInterpolatedAsync($$"""
            CREATE TEMP TABLE IF NOT EXISTS purge_product_ids ("Id" uuid PRIMARY KEY) ON COMMIT DROP;
            TRUNCATE purge_product_ids;
            INSERT INTO purge_product_ids ("Id") SELECT unnest({{targetIds}});

            -- Sipariş geçmişi korunur; yalnızca silinen varyantla canlı bağlantı kaldırılır.
            UPDATE sales.order_lines
            SET "VariantId"=NULL
            WHERE "TenantId"={{tenantId}}
              AND "VariantId" IN (SELECT v."Id" FROM catalog.product_variants v JOIN purge_product_ids p ON p."Id"=v."ProductId" WHERE v."TenantId"={{tenantId}});

            DELETE FROM catalog.import_decisions
            WHERE "TenantId"={{tenantId}}
              AND "CandidateId" IN (
                  SELECT c."Id" FROM catalog.import_match_candidates c
                  WHERE c."TenantId"={{tenantId}}
                    AND (c."ProductId" IN (SELECT "Id" FROM purge_product_ids)
                      OR c."VariantId" IN (SELECT v."Id" FROM catalog.product_variants v JOIN purge_product_ids p ON p."Id"=v."ProductId")));
            DELETE FROM catalog.import_match_candidates c
            WHERE c."TenantId"={{tenantId}}
              AND (c."ProductId" IN (SELECT "Id" FROM purge_product_ids)
                OR c."VariantId" IN (SELECT v."Id" FROM catalog.product_variants v JOIN purge_product_ids p ON p."Id"=v."ProductId"));
            DELETE FROM catalog.field_provenance f
            WHERE f."TenantId"={{tenantId}}
              AND (f."ProductId" IN (SELECT "Id" FROM purge_product_ids)
                OR f."VariantId" IN (SELECT v."Id" FROM catalog.product_variants v JOIN purge_product_ids p ON p."Id"=v."ProductId"));
            DELETE FROM catalog.external_identifier_aliases a
            WHERE a."TenantId"={{tenantId}}
              AND ((a."EntityType"='PRODUCT' AND a."LocalId" IN (SELECT "Id" FROM purge_product_ids))
                OR (a."EntityType"='VARIANT' AND a."LocalId" IN (SELECT v."Id" FROM catalog.product_variants v JOIN purge_product_ids p ON p."Id"=v."ProductId")));

            DELETE FROM inventory.channel_price_history h
            USING inventory.channel_offers o, catalog.product_variants v, purge_product_ids p
            WHERE h."TenantId"={{tenantId}} AND h."OfferId"=o."Id" AND o."VariantId"=v."Id" AND v."ProductId"=p."Id";
            DELETE FROM inventory.channel_offers o
            USING catalog.product_variants v, purge_product_ids p
            WHERE o."TenantId"={{tenantId}} AND o."VariantId"=v."Id" AND v."ProductId"=p."Id";
            DELETE FROM inventory.channel_inventory_observations o
            USING catalog.product_variants v, purge_product_ids p
            WHERE o."TenantId"={{tenantId}} AND o."VariantId"=v."Id" AND v."ProductId"=p."Id";
            DELETE FROM inventory.stock_reservations r
            USING inventory.inventory_items i, catalog.product_variants v, purge_product_ids p
            WHERE r."TenantId"={{tenantId}} AND r."InventoryItemId"=i."Id" AND i."VariantId"=v."Id" AND v."ProductId"=p."Id";
            DELETE FROM inventory.stock_ledger_entries l
            USING inventory.inventory_items i, catalog.product_variants v, purge_product_ids p
            WHERE l."TenantId"={{tenantId}} AND l."InventoryItemId"=i."Id" AND i."VariantId"=v."Id" AND v."ProductId"=p."Id";
            DELETE FROM catalog.product_change_entries c
            USING purge_product_ids p
            WHERE c."TenantId"={{tenantId}} AND c."ProductId"=p."Id";
            DELETE FROM sales.return_stock_dispositions d
            USING inventory.inventory_items i, catalog.product_variants v, purge_product_ids p
            WHERE d."TenantId"={{tenantId}} AND d."InventoryItemId"=i."Id" AND i."VariantId"=v."Id" AND v."ProductId"=p."Id";
            DELETE FROM inventory.inventory_items i
            USING catalog.product_variants v, purge_product_ids p
            WHERE i."TenantId"={{tenantId}} AND i."VariantId"=v."Id" AND v."ProductId"=p."Id";

            DELETE FROM catalog.marketplace_listing_states s
            USING catalog.product_variants v, purge_product_ids p
            WHERE s."TenantId"={{tenantId}} AND s."VariantId"=v."Id" AND v."ProductId"=p."Id";
            DELETE FROM catalog.marketplace_variant_links l
            USING catalog.product_variants v, purge_product_ids p
            WHERE l."TenantId"={{tenantId}} AND l."VariantId"=v."Id" AND v."ProductId"=p."Id";
            DELETE FROM catalog.channel_media_order o
            USING catalog.product_media m, purge_product_ids p
            WHERE o."TenantId"={{tenantId}} AND o."MediaId"=m."Id" AND m."ProductId"=p."Id";
            DELETE FROM catalog.channel_listing_profiles p
            USING purge_product_ids targets
            WHERE p."TenantId"={{tenantId}} AND p."ProductId"=targets."Id";
            DELETE FROM catalog.marketplace_product_links l
            USING purge_product_ids p
            WHERE l."TenantId"={{tenantId}} AND l."ProductId"=p."Id";
            DELETE FROM catalog.product_media m
            USING purge_product_ids p
            WHERE m."TenantId"={{tenantId}} AND m."ProductId"=p."Id";
            DELETE FROM catalog.product_attribute_assignments a
            USING purge_product_ids p
            WHERE a."TenantId"={{tenantId}} AND a."ProductId"=p."Id";
            DELETE FROM catalog.variant_option_values x
            USING catalog.product_variants v, purge_product_ids p
            WHERE x."TenantId"={{tenantId}} AND x."VariantId"=v."Id" AND v."ProductId"=p."Id";
            DELETE FROM catalog.product_option_values x
            USING catalog.product_options o, purge_product_ids p
            WHERE x."TenantId"={{tenantId}} AND x."OptionId"=o."Id" AND o."ProductId"=p."Id";
            DELETE FROM catalog.product_options o
            USING purge_product_ids p
            WHERE o."TenantId"={{tenantId}} AND o."ProductId"=p."Id";
            DELETE FROM catalog.product_variants v
            USING purge_product_ids p
            WHERE v."TenantId"={{tenantId}} AND v."ProductId"=p."Id";
            DELETE FROM dashboard.low_stock d
            USING purge_product_ids p
            WHERE d."TenantId"={{tenantId}} AND d."ProductId"=p."Id";
            DELETE FROM catalog.products x
            USING purge_product_ids p
            WHERE x."TenantId"={{tenantId}} AND x."Id"=p."Id";
            """, cancellationToken);
        // KATALOG-14 phase D5b review: a model whose last card went is deleted in the delete's own transaction (with its
        // open warnings settled), so a reconcile that fails afterwards leaves no stale model for a re-import to reuse.
        await ProductModelLinks.DeleteCardlessModelsAsync(db, tenantId, [.. products.Select(x => x.FamilyId).OfType<Guid>().Distinct()], timeProvider.GetUtcNow(), cancellationToken);
        // The deletes above raise no change events of their own (AppDbContext announces only added and changed rows), so
        // each deleted product is announced here, in the same transaction: the report cache (ReportCache) drops the
        // reports its order lines' costs and names were read into, and the open panels refresh.
        var deletedAt = timeProvider.GetUtcNow();
        var correlation = string.IsNullOrWhiteSpace(correlationId) ? Guid.NewGuid().ToString("N") : correlationId;
        foreach (var product in products)
        {
            var skus = variantRows.Where(x => x.ProductId == product.Id).Select(x => x.Sku).ToList();
            var reason = $"Kalıcı silindi: {product.Title}; {skus.Count} varyant ({string.Join(", ", skus.Take(5))}{(skus.Count > 5 ? ", …" : "")}); "
                + $"bu silmede {products.Count} kart, {pendingJobs.Count} bekleyen iş iptal edildi";
            db.AuditLogs.Add(new AuditLog { TenantId = tenantId, ActorUserId = actorUserId, Action = ProductDeletedAuditAction, TargetType = "Product", TargetId = product.Id.ToString("D"), Reason = Truncate(reason, 512), CorrelationId = correlation, CreatedAt = deletedAt });
        }
        foreach (var product in products)
            db.IntegrationOutboxEvents.Add(new IntegrationOutboxEvent
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ResourceType = "products",
                OperationType = "deleted",
                AggregateType = "Product",
                AggregateId = product.Id,
                AggregateVersion = product.Version,
                PayloadJson = JsonSerializer.Serialize(new { aggregateType = "Product", aggregateId = product.Id, version = product.Version }),
                CreatedAt = deletedAt,
                NextAttemptAt = deletedAt
            });
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        // Outside the serializable delete so the check of other owners cannot fail it; a file a failure here leaves
        // ACTIVE is found by the hourly orphan sweep (FileAssetReferences.MarkOrphansAsync).
        try { await FileAssetReferences.MarkForPurgeAsync(db, tenantId, fileAssetIds, timeProvider.GetUtcNow(), cancellationToken); }
        catch (Exception exception) when (exception is DbException or InvalidOperationException) { }
        // Model Kaydı Faz 1: the models of the deleted cards (a model whose last card went is deleted, a group left under
        // one brand is linked); outside the serializable delete for the same reason, a failure leaves only a stale model.
        try { await ProductModelLinks.ReconcileAsync(db, tenantId, modelKeys, timeProvider.GetUtcNow(), cancellationToken); }
        catch (Exception exception) when (exception is DbException or InvalidOperationException) { await ProductModelLinks.RecordLinkFailureAsync(db, tenantId, exception, timeProvider.GetUtcNow()); }
        // Y5 (scan 23 Nov 2026): the open issues of the deleted cards' variants (Web Color, attribute values, offers, PttAVM
        // links) are resolved now, outside the serializable delete; one a failure here leaves is closed by the daily pass.
        try { await OrphanedOperationalIssues.ResolveAsync(db, tenantId, timeProvider.GetUtcNow(), batchSize: 500, maxBatches: 200, OrphanedOperationalIssues.DeleteActor, cancellationToken, subjectGoneOnly: true); }
        catch (Exception exception) when (exception is DbException or InvalidOperationException) { }
        return ServiceResult<ProductDeleteResult>.Ok(new(products.Count, pendingJobs.Count));
    }

    internal const string WarrantyClearConflictMessage = "Garanti süresi aynı kayıtta hem girilip hem boşaltılamaz.";

    // Garanti Süresi after an editor save (owner, 15 Nov 2026: 0 and empty differ): the value sent, 0 included; empty on
    // an explicit ClearWarrantyMonths (a draft saved with the field emptied); else the card's own.
    private static int? WarrantyAfterSave(UpdateProductCommand command, int? current) =>
        command.WarrantyMonths ?? (command.ClearWarrantyMonths ? null : current);

    public async Task<ServiceResult<ProductView>> CreateProductAsync(Guid tenantId, CreateProductCommand command, CancellationToken cancellationToken, Guid? actorUserId = null, string? correlationId = null)
    {
        if (command.DefaultListPrice is < 0 || command.DefaultSalePrice is < 0) return Invalid<ProductView>("prices", "Fiyat negatif olamaz.");
        if (command.WarrantyMonths is < 0 or > 240) return Invalid<ProductView>("warrantyMonths", "Garanti süresi 0-240 ay arasında olmalıdır.");
        if (command.DeliveryDays is { } deliveryDays && !ProductDeliveryDays.IsValid(deliveryDays)) return Invalid<ProductView>("deliveryDays", ProductDeliveryDays.InvalidMessage);
        // Taslak Olarak Kaydet: the card is kept before it is complete, so what a marketplace needs (KDV, the category's
        // required attributes) may still be missing. Malformed values, the stock codes and their uniqueness are checked as always.
        if (!TryParseEditorStatus(command.Status, out var requestedStatus)) return Invalid<ProductView>("status", StatusInvalidMessage);
        var draft = requestedStatus == ProductStatus.Draft;
        // KDV Oranı and KDV Dahil mi are required on a new card: a marketplace offer starts from them, never from a guess.
        if (command.VatRate is null && !draft) return Invalid<ProductView>("vatRate", VatRateRequired);
        if (command.VatRate is not null && string.IsNullOrWhiteSpace(command.VatInclusion)) return Invalid<ProductView>("vatInclusion", VatInclusionRequired);
        if (ValidateProductVat(command.VatRate, command.VatInclusion) is { } vatError) return Invalid<ProductView>(vatError.Field, vatError.Message);
        if (command.TrendyolWebColorValueId is Guid webColorValueId && webColorValueId != Guid.Empty && !await db.AttributeValues.AnyAsync(x => x.TenantId == tenantId && x.Id == webColorValueId && x.IsActive, cancellationToken)) return Invalid<ProductView>("trendyolWebColorValueId", "Trendyol Web Color değeri bulunamadı.");
        if (command.DefaultListPrice is decimal listPrice && command.DefaultSalePrice is decimal salePrice && listPrice < salePrice) return Invalid<ProductView>("prices", "Liste fiyatı satış fiyatından küçük olamaz.");
        if (command.Variants.Any(variant => variant.DefaultListPrice is < 0 || variant.DefaultSalePrice is < 0)) return Invalid<ProductView>("variants", "Varyant fiyatı negatif olamaz.");
        if (command.Variants.Any(variant => variant.DefaultListPrice is decimal variantList && variant.DefaultSalePrice is decimal variantSale && variantList < variantSale)) return Invalid<ProductView>("variants", "Varyant liste fiyatı satış fiyatından küçük olamaz.");
        var validation = await ValidateProductReferencesAsync(tenantId, command.Title, command.CategoryId, command.BrandId, cancellationToken);
        if (validation is not null) return ServiceResult<ProductView>.Fail(validation.Code, validation.Message, validation.Status, validation.FieldErrors);
        if (command.Variants.Count == 0) return Invalid<ProductView>("variants", "Ürün en az bir satış varyantı ister.");
        if (command.Variants.Count > 1000) return Invalid<ProductView>("variants", "Tek ürün kaydında en fazla 1000 varyant oluşturulabilir.");
        if (command.Variants.Any(variant => !OpeningStockValid(variant.OnHand))) return Invalid<ProductView>("stock", OpeningStockInvalid);
        if (command.Variants.Any(variant => variant.Desi is > ProductDesi.Maximum)) return Invalid<ProductView>(ProductRequiredFields.Desi, ProductDesi.TooLargeMessage);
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
        var normalizedSkus = command.Variants.Select(x => Normalize(x.Sku)).ToArray();
        if (normalizedSkus.Any(string.IsNullOrWhiteSpace) || normalizedSkus.Distinct().Count() != normalizedSkus.Length) return Invalid<ProductView>("variants", "SKU boş veya tekrarlı olamaz.");
        var createSkuClashes = await VariantCodeAvailability.FindAsync(db, db.ProductVariants.Where(x => x.TenantId == tenantId), [.. command.Variants.Select(x => x.Sku)], [], cancellationToken);
        if (createSkuClashes.Count > 0) return CodeConflict<ProductView>("SKU_CONFLICT_REVIEW_REQUIRED", "Stok kodu başka bir üründe kullanılıyor", createSkuClashes);
        var normalizedBarcodes = command.Variants.Select(x => NormalizeBarcode(x.Barcode)).OfType<string>().ToArray();
        if (normalizedBarcodes.Distinct().Count() != normalizedBarcodes.Length) return Conflict<ProductView>("BARCODE_CONFLICT_REVIEW_REQUIRED", "Barkodlar ürün içinde benzersiz olmalıdır.");
        var createBarcodeClashes = await VariantCodeAvailability.FindAsync(db, db.ProductVariants.Where(x => x.TenantId == tenantId), [], [.. command.Variants.Select(x => x.Barcode).OfType<string>().Where(x => !string.IsNullOrWhiteSpace(x))], cancellationToken);
        if (createBarcodeClashes.Count > 0) return CodeConflict<ProductView>("BARCODE_CONFLICT_REVIEW_REQUIRED", "Barkod başka bir üründe kullanılıyor", createBarcodeClashes);

        var now = timeProvider.GetUtcNow();
        var productStatus = requestedStatus ?? ProductStatus.Draft; var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenantId, Title = command.Title.Trim(), Description = command.Description.Trim(), BrandId = command.BrandId, CategoryId = command.CategoryId, DefaultListPrice = command.DefaultListPrice, DefaultSalePrice = command.DefaultSalePrice, WarrantyMonths = command.WarrantyMonths, DeliveryDays = command.DeliveryDays ?? ProductDeliveryDays.Default, TrendyolWebColorValueId = command.TrendyolWebColorValueId is Guid createWebColor && createWebColor != Guid.Empty ? createWebColor : null, VatRate = command.VatRate, VatInclusion = command.VatRate is null ? null : NormalizeVatInclusion(command.VatInclusion), Status = productStatus, CreatedAt = now, UpdatedAt = now };
        if (command.Variants.Any(variant => variant.CostPrice is < 0)) return Invalid<ProductView>("variants", "Maliyet negatif olamaz.");
        var variants = command.Variants.Select((variant, index) => new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenantId, ProductId = product.Id, SortOrder = index, Sku = variant.Sku.Trim(), SkuNormalized = Normalize(variant.Sku), Barcode = NullTrim(variant.Barcode), BarcodeNormalized = NormalizeBarcode(variant.Barcode), ModelCode = NullTrim(variant.ModelCode), OptionSignature = Signature(variant.Options), Status = productStatus, Weight = PositiveOrNull(variant.Weight), Width = PositiveOrNull(variant.Width), Height = PositiveOrNull(variant.Height), Length = PositiveOrNull(variant.Length), Desi = PositiveOrNull(variant.Desi), CostPrice = PositiveOrNull(variant.CostPrice), DefaultListPrice = variant.DefaultListPrice, DefaultSalePrice = variant.DefaultSalePrice, CreatedAt = now, UpdatedAt = now }).ToList();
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

    // Hepsiburada and Shopify address a variant by their own code (hbSku, variant id); the product editor shows
    // them for every variant of the colour family it edits.
    private static readonly string[] MarketplaceCodePlatforms = ["HEPSIBURADA", "SHOPIFY"];

    public async Task<ServiceResult<ProductMarketplaceCodesView>> GetProductMarketplaceCodesAsync(Guid tenantId, Guid id, CancellationToken cancellationToken)
    {
        var product = await VisibleProducts(tenantId).SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (product is null) return NotFound<ProductMarketplaceCodesView>();
        var modelCode = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && x.ProductId == id && x.ModelCode != null && x.ModelCode != "")
            .OrderBy(x => x.SortOrder).ThenBy(x => x.Id).Select(x => x.ModelCode).FirstOrDefaultAsync(cancellationToken);
        var familyProductIds = await VisibleFamilyProductIdsAsync(tenantId, product.BrandId, modelCode?.Trim(), cancellationToken, product.FamilyId);
        if (!familyProductIds.Contains(id)) familyProductIds.Add(id);
        var variants = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && familyProductIds.Contains(x.ProductId))
            .OrderBy(x => x.SortOrder).ThenBy(x => x.Id).Select(x => new { x.Id, x.Sku, x.Barcode }).ToListAsync(cancellationToken);
        var connections = await db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && MarketplaceCodePlatforms.Contains(x.PlatformCode) && (x.Status == "ACTIVE" || x.Status == "VERIFIED"))
            .OrderBy(x => x.PlatformCode).ThenBy(x => x.DisplayName)
            .Select(x => new MarketplaceCodeConnectionView(x.Id, x.PlatformCode, x.DisplayName)).ToListAsync(cancellationToken);
        var variantIds = variants.Select(x => x.Id).ToArray();
        var connectionIds = connections.Select(x => x.ConnectionId).ToArray();
        var links = await db.MarketplaceVariantLinks.AsNoTracking()
            .Where(x => x.TenantId == tenantId && variantIds.Contains(x.VariantId) && connectionIds.Contains(x.ConnectionId))
            .Select(x => new { x.VariantId, Code = new VariantMarketplaceCodeView(x.ConnectionId, x.ExternalId, x.ExternalBarcode, x.ExternalSku, x.LastSeenAt, x.HealthStatus, x.HealthReason) })
            .ToListAsync(cancellationToken);
        var codesByVariant = links.GroupBy(x => x.VariantId).ToDictionary(group => group.Key, group => (IReadOnlyList<VariantMarketplaceCodeView>)group.Select(x => x.Code).ToList());
        return ServiceResult<ProductMarketplaceCodesView>.Ok(new(connections,
            variants.Select(x => new VariantMarketplaceCodesView(x.Id, x.Sku, x.Barcode, codesByVariant.GetValueOrDefault(x.Id) ?? [])).ToList()));
    }

    private const int MaxMarketplaceCodeChanges = 1000;
    // Shopify's variant id as a number, from the id itself, its gid or an admin link ending in /variants/{id}.
    private static readonly System.Text.RegularExpressions.Regex ShopifyVariantId = new(@"^(?:gid://shopify/ProductVariant/|.*/variants/)?(\d{1,20})(?:[/?#].*)?$",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));

    // Codes typed in the product editor. A code links the variant on that Hepsiburada (hbSku) or Shopify (variant id)
    // connection, an empty one removes the link. The marketplace's barcode and stock code described the previous code,
    // so a changed link starts without them and the next product import reads them; until then price and stock skip it.
    public async Task<ServiceResult<ProductMarketplaceCodesView>> UpdateProductMarketplaceCodesAsync(Guid tenantId, Guid id, UpdateMarketplaceCodesCommand command, CancellationToken cancellationToken)
    {
        var current = await GetProductMarketplaceCodesAsync(tenantId, id, cancellationToken);
        if (!current.Succeeded) return current;
        var changes = command.Codes ?? [];
        if (changes.Count == 0) return Invalid<ProductMarketplaceCodesView>("codes", "Kaydedilecek kod yok.");
        if (changes.Count > MaxMarketplaceCodeChanges) return Invalid<ProductMarketplaceCodesView>("codes", $"Tek seferde en fazla {MaxMarketplaceCodeChanges} kod kaydedilebilir.");
        var variants = current.Value!.Variants.ToDictionary(x => x.VariantId);
        var connections = current.Value.Connections.ToDictionary(x => x.ConnectionId);
        var wanted = new Dictionary<(Guid VariantId, Guid ConnectionId), string?>();
        foreach (var change in changes)
        {
            var field = MarketplaceCodeField(change.VariantId, change.ConnectionId);
            if (!variants.ContainsKey(change.VariantId) || !connections.TryGetValue(change.ConnectionId, out var connection))
                return Invalid<ProductMarketplaceCodesView>(field, "Varyant veya bağlantı bu ürüne ait değil; pencereyi yenileyin.");
            var code = MarketplaceCode(connection.PlatformCode, change.Code, out var error);
            if (error is not null) return Invalid<ProductMarketplaceCodesView>(field, error);
            if (!wanted.TryAdd((change.VariantId, change.ConnectionId), code)) return Invalid<ProductMarketplaceCodesView>(field, "Aynı varyantın kodu iki kez gönderildi.");
        }
        // One code links one variant on a connection.
        if (wanted.Where(x => x.Value is not null).GroupBy(x => (x.Key.ConnectionId, x.Value)).FirstOrDefault(group => group.Count() > 1) is { } repeated)
            return Invalid<ProductMarketplaceCodesView>(MarketplaceCodeField(repeated.Last().Key.VariantId, repeated.Key.ConnectionId), $"'{repeated.Key.Value}' kodu birden fazla varyanta yazıldı.");

        var variantIds = wanted.Keys.Select(x => x.VariantId).Distinct().ToArray();
        var connectionIds = wanted.Keys.Select(x => x.ConnectionId).Distinct().ToArray();
        var codes = wanted.Values.OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        var links = await db.MarketplaceVariantLinks
            .Where(x => x.TenantId == tenantId && connectionIds.Contains(x.ConnectionId) && (variantIds.Contains(x.VariantId) || codes.Contains(x.ExternalId)))
            .ToListAsync(cancellationToken);
        // A code another variant holds and keeps is refused; one that variant gives up in this same save may move.
        foreach (var ((variantId, connectionId), code) in wanted)
        {
            if (code is null || links.FirstOrDefault(x => x.ConnectionId == connectionId && x.VariantId != variantId && string.Equals(x.ExternalId, code, StringComparison.Ordinal)) is not { } holder) continue;
            if (wanted.TryGetValue((holder.VariantId, connectionId), out var holderCode) && !string.Equals(holderCode, code, StringComparison.Ordinal)) continue;
            var holderSku = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == holder.VariantId).Select(x => x.Sku).FirstOrDefaultAsync(cancellationToken);
            var message = $"'{code}' kodu {(holderSku is null ? "başka bir varyanta" : $"{holderSku} stok kodlu varyanta")} bağlı.";
            return ServiceResult<ProductMarketplaceCodesView>.Fail("MARKETPLACE_CODE_IN_USE", message, 409, new Dictionary<string, string[]> { [MarketplaceCodeField(variantId, connectionId)] = [message] });
        }
        // Changed and removed links go first, so two variants swapping codes never meet the unique index half done.
        var added = new List<MarketplaceVariantLink>();
        var readdressed = new HashSet<(Guid TenantId, Guid ConnectionId, Guid VariantId)>();
        foreach (var ((variantId, connectionId), code) in wanted)
        {
            var existing = links.FirstOrDefault(x => x.ConnectionId == connectionId && x.VariantId == variantId);
            if (existing is not null && string.Equals(existing.ExternalId, code, StringComparison.Ordinal))
            {
                // The same code saved again over a link the owner removed (UNLINKED) links it again, unverified.
                if (existing.HealthStatus == MarketplaceVariantLinkHealth.Unlinked)
                {
                    existing.HealthStatus = MarketplaceVariantLinkHealth.Unverified;
                    existing.HealthReason = null;
                    existing.HealthChangedAt = timeProvider.GetUtcNow();
                    existing.BumpVersion();
                }
                continue;
            }
            // K-3: what was sent went to the old code (or, without a link, the fallback code); the new one gets it again.
            readdressed.Add((tenantId, connectionId, variantId));
            if (existing is not null) db.MarketplaceVariantLinks.Remove(existing);
            // A typed code is unverified until an import reads it; the change time keeps a scan or push that began
            // before it from judging the new code.
            if (code is not null) added.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, VariantId = variantId, ExternalId = code, HealthStatus = MarketplaceVariantLinkHealth.Unverified, HealthChangedAt = timeProvider.GetUtcNow(), Version = 1 });
        }
        if (readdressed.Count > 0)
        {
            foreach (var offer in await ChannelOfferSendMarks.Candidates(db, readdressed).ToListAsync(cancellationToken))
                if (readdressed.Contains((offer.TenantId, offer.ConnectionId, offer.VariantId))) ChannelOfferSendMarks.Reset(offer);
            // The last known marketplace values were the old listing's: the variant's new code knows none yet.
            var readdressedVariants = readdressed.Select(x => x.VariantId).Distinct().ToArray();
            var knownValues = await db.MarketplaceKnownListingValues.Where(x => x.TenantId == tenantId && readdressedVariants.Contains(x.VariantId)).ToListAsync(cancellationToken);
            db.MarketplaceKnownListingValues.RemoveRange(knownValues.Where(x => readdressed.Contains((x.TenantId, x.ConnectionId, x.VariantId))));
        }
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            db.MarketplaceVariantLinks.AddRange(added);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            await transaction.RollbackAsync(cancellationToken);
            db.ChangeTracker.Clear(); db.ForgetGivenModelFields();
            return Conflict<ProductMarketplaceCodesView>("MARKETPLACE_CODES_CHANGED", "Kodlar bu sırada başka bir işlemde (örneğin ürün çekimi) değişti; pencereyi yenileyip yeniden kaydedin.");
        }
        return await GetProductMarketplaceCodesAsync(tenantId, id, cancellationToken);
    }

    internal static string MarketplaceCodeField(Guid variantId, Guid connectionId) => $"{variantId:D}:{connectionId:D}";

    // Hepsiburada's hbSku as typed (no spaces); Shopify's variant id as a number. Empty means no link.
    internal static string? MarketplaceCode(string platformCode, string? value, out string? error)
    {
        error = null;
        var code = value?.Trim();
        if (string.IsNullOrEmpty(code)) return null;
        if (platformCode == "SHOPIFY")
        {
            if (ShopifyVariantId.Match(code) is { Success: true } match) return match.Groups[1].Value;
            error = "Shopify Variant ID yalnız rakamlardan oluşur (örneğin 44026663600212).";
            return null;
        }
        if (code.Length > 160 || code.Any(char.IsWhiteSpace))
        {
            error = "Kod boşluk içeremez ve en fazla 160 karakter olabilir.";
            return null;
        }
        return code;
    }

    public async Task<ServiceResult<ProductView>> GetProductAsync(Guid tenantId, Guid id, CancellationToken cancellationToken)
    {
        var product = await VisibleProducts(tenantId).SingleOrDefaultAsync(x => x.Id == id, cancellationToken); if (product is null) return NotFound<ProductView>();
        var ownVariants = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && x.ProductId == id)
            .OrderBy(x => x.SortOrder).ThenBy(x => x.Id).ToListAsync(cancellationToken);
        var modelCode = ownVariants.Select(x => x.ModelCode).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x))?.Trim();
        var familyProductIds = await VisibleFamilyProductIdsAsync(tenantId, product.BrandId, modelCode, cancellationToken, product.FamilyId);
        if (!familyProductIds.Contains(id)) familyProductIds.Add(id);
        var familyProducts = await VisibleProducts(tenantId)
            .Where(x => familyProductIds.Contains(x.Id))
            .OrderBy(x => x.Id == id ? 0 : 1)
            .ThenBy(x => x.CreatedAt)
            .ToListAsync(cancellationToken);
        var familyVariants = await db.ProductVariants.AsNoTracking()
            .Where(x => x.TenantId == tenantId && familyProductIds.Contains(x.ProductId))
            .ToListAsync(cancellationToken);
        var familyViews = await BuildProductViewsAsync(tenantId, familyProducts, familyVariants, cancellationToken, id);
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
        var priceChangedProductIds = new HashSet<Guid>();
        var product = await db.Products.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken); if (product is null) return NotFound<ProductView>(); if (product.Version != expectedVersion) return Precondition<ProductView>(product.Version);
        var effectiveListPrice = command.DefaultListPrice ?? product.DefaultListPrice;
        var effectiveSalePrice = command.DefaultSalePrice ?? product.DefaultSalePrice;
        if (command.DefaultListPrice is < 0 || command.DefaultSalePrice is < 0) return Invalid<ProductView>("prices", "Fiyat negatif olamaz.");
        if (command.WarrantyMonths is < 0 or > 240) return Invalid<ProductView>("warrantyMonths", "Garanti süresi 0-240 ay arasında olmalıdır.");
        if (command.ClearWarrantyMonths && command.WarrantyMonths is not null) return Invalid<ProductView>("warrantyMonths", WarrantyClearConflictMessage);
        if (command.DeliveryDays is { } deliveryDays && !ProductDeliveryDays.IsValid(deliveryDays)) return Invalid<ProductView>("deliveryDays", ProductDeliveryDays.InvalidMessage);
        // A card stays a draft only while it is one (ProductDraftPolicy); a draft may still lack its KDV and the category's
        // required attributes. Only an explicit "DRAFT" (Taslak Olarak Kaydet) relaxes the checks; a save that leaves out
        // the status is checked in full.
        // KATALOG-4: an unknown status ("PASSIVE") is refused, never read as a draft; "active" is ACTIVE.
        if (!TryParseEditorStatus(command.Status, out var requestedStatus)) return Invalid<ProductView>("status", StatusInvalidMessage);
        var keepsDraft = requestedStatus == ProductStatus.Draft;
        if (keepsDraft && !ProductDraftPolicy.MayBecomeDraft(product.Status)) return Conflict<ProductView>(ProductDraftPolicy.DraftNotAllowedCode, ProductDraftPolicy.DraftNotAllowedMessage);
        // KATALOG-14 phase D5 B2: what the card holds today (VAT, warranty, delivery days) is its model's, read through
        // EffectiveCatalog as every reader; the tracked card's copy columns are not read for a check or a kept value.
        var modelShared = await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && x.Id == id)
            .Select(x => new { x.Description, x.CategoryId, x.VatRate, x.VatInclusion, x.WarrantyMonths, x.DeliveryDays }).SingleAsync(cancellationToken);
        // A card with no VAT yet must get one on this save; a card that has one keeps it when the rate is left out.
        if (command.VatRate is null && modelShared.VatRate is null && !keepsDraft) return Invalid<ProductView>("vatRate", VatRateRequired);
        if (command.VatRate is not null && string.IsNullOrWhiteSpace(command.VatInclusion) && string.IsNullOrWhiteSpace(modelShared.VatInclusion)) return Invalid<ProductView>("vatInclusion", VatInclusionRequired);
        if (ValidateProductVat(command.VatRate, command.VatInclusion) is { } vatError) return Invalid<ProductView>(vatError.Field, vatError.Message);
        if (command.TrendyolWebColorValueId is Guid webColorValueId && webColorValueId != Guid.Empty && !await db.AttributeValues.AnyAsync(x => x.TenantId == tenantId && x.Id == webColorValueId && x.IsActive, cancellationToken)) return Invalid<ProductView>("trendyolWebColorValueId", "Trendyol Web Color değeri bulunamadı.");
        if (effectiveListPrice is decimal listPrice && effectiveSalePrice is decimal salePrice && listPrice < salePrice) return Invalid<ProductView>("prices", "Liste fiyatı satış fiyatından küçük olamaz.");
        var validation = await ValidateProductReferencesAsync(tenantId, command.Title, command.CategoryId, command.BrandId, cancellationToken); if (validation is not null) return ServiceResult<ProductView>.Fail(validation.Code, validation.Message, validation.Status, validation.FieldErrors);
        if (command.Attributes is not null)
        {
            var attributeValidation = await ValidateAttributesAsync(tenantId, command.CategoryId, command.Attributes, cancellationToken, requireAll: !keepsDraft); if (attributeValidation is not null) return ServiceResult<ProductView>.Fail(attributeValidation.Code, attributeValidation.Message, attributeValidation.Status, attributeValidation.FieldErrors);
        }
        var variantsToCreate = command.VariantsToCreate ?? [];
        var variantUpdates = command.VariantUpdates ?? [];
        if (variantUpdates.Any(variant => variant.CostPrice is < 0) || variantsToCreate.Any(variant => variant.CostPrice is < 0)) return Invalid<ProductView>("variants", "Maliyet negatif olamaz.");
        if (variantsToCreate.Any(variant => !OpeningStockValid(variant.OnHand))) return Invalid<ProductView>("stock", OpeningStockInvalid);
        if (variantUpdates.Any(variant => variant.Desi is <= 0)) return Invalid<ProductView>("variants", "Desi sıfırdan büyük olmalıdır.");
        if (variantUpdates.Any(variant => variant.Desi is > ProductDesi.Maximum) || variantsToCreate.Any(variant => variant.Desi is > ProductDesi.Maximum)) return Invalid<ProductView>(ProductRequiredFields.Desi, ProductDesi.TooLargeMessage);
        if (variantUpdates.Any(variant => variant.DefaultListPrice is < 0 || variant.DefaultSalePrice is < 0) || variantsToCreate.Any(variant => variant.DefaultListPrice is < 0 || variant.DefaultSalePrice is < 0)) return Invalid<ProductView>("variants", "Varyant fiyatı negatif olamaz.");
        if (variantsToCreate.Any(variant => variant.DefaultListPrice is decimal variantList && variant.DefaultSalePrice is decimal variantSale && variantList < variantSale)) return Invalid<ProductView>("variantsToCreate", "Varyant liste fiyatı satış fiyatından küçük olamaz.");
        // Status updates apply to every existing sale row as well. Load the rows
        // whenever status is present; otherwise a save that only changes the
        // product status leaves its variants on their previous status.
        var familyVariantProductIds = await ProductFamilyProductIdsAsync(tenantId, product, cancellationToken);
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
        if (variantIdsToDelete.Count > 0)
        {
            if (variantIdsToDelete.Any(deleteId => existingVariants.All(existing => existing.Id != deleteId))) return Invalid<ProductView>("variantIdsToDelete", "Silinecek varyant bu ürün ailesinde bulunamadı.");
            if (variantUpdates.Any(update => variantIdsToDelete.Contains(update.Id))) return Invalid<ProductView>("variantIdsToDelete", "Aynı varyant hem güncellenip hem silinemez.");
            if (existingVariants.Count(existing => !variantIdsToDelete.Contains(existing.Id)) + variantsToCreate.Count < 1) return Invalid<ProductView>("variantIdsToDelete", "Ürünün en az bir varyantı kalmalıdır; silmeden önce yeni varyant oluşturun.");
            // B14B review: a variant deleted for good (its offers, links and stock history go with it) is the owner's and
            // administrators' to delete, except one of a draft card.
            explicitDeleteCards = [.. existingVariants.Where(existing => variantIdsToDelete.Contains(existing.Id)).Select(existing => existing.ProductId).Distinct()];
            if (!mayDeleteLive && await PlainDraftRefusalAsync<ProductView>(tenantId, explicitDeleteCards, [.. variantIdsToDelete], cancellationToken) is { } variantRefusal)
                return variantRefusal;
            var deletingInventoryIds = await db.InventoryItems.AsNoTracking().Where(x => x.TenantId == tenantId && variantIdsToDelete.Contains(x.VariantId)).Select(x => x.Id).ToArrayAsync(cancellationToken);
            if (deletingInventoryIds.Length > 0 && await db.ReturnStockDispositions.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && deletingInventoryIds.Contains(x.InventoryItemId), cancellationToken))
                return Conflict<ProductView>("VARIANT_DELETE_BLOCKED", "Varyant iade stok hareketine bağlı olduğu için silinemiyor.");
            var deletingProductIds = existingVariants.Where(existing => variantIdsToDelete.Contains(existing.Id)).Select(existing => existing.ProductId).Distinct().ToArray();
            var variantDeleteBlock = await StockHistoryDeleteBlockAsync(tenantId, deletingProductIds, [.. variantIdsToDelete], deletingInventoryIds, cancellationToken);
            if (variantDeleteBlock is not null)
                return Conflict<ProductView>("VARIANT_DELETE_BLOCKED", $"Varyant {variantDeleteBlock} bağlı olduğu için silinemiyor. Stok geçmişini korumak için ürünü arşivleyin.");
        }
        if (placeholderIdsToDelete.Count > 0)
            variantIdsToDelete.AddRange(await RemovablePlaceholderVariantIdsAsync(tenantId, existingVariants, placeholderIdsToDelete, variantIdsToDelete, variantsToCreate.Count, variantUpdates.Select(update => update.Id).ToHashSet(), cancellationToken));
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
                    return new ProductRequiredFields.Row(update.Sku, update.Barcode, update.ModelCode, update.Desi ?? (stored is null ? null : storedDesi.GetValueOrDefault(stored.Id)), update.DefaultListPrice ?? stored?.DefaultListPrice, update.DefaultSalePrice ?? stored?.DefaultSalePrice);
                }),
                .. variantsToCreate.Select(variant => new ProductRequiredFields.Row(variant.Sku, variant.Barcode, variant.ModelCode, variant.Desi, variant.DefaultListPrice, variant.DefaultSalePrice))];
            if (requiredRows.Count == 0)
                requiredRows = await EffectiveCatalog.Variants(db).Where(x => x.TenantId == tenantId && x.ProductId == id && !variantIdsToDelete.Contains(x.Id))
                    .Select(x => new ProductRequiredFields.Row(x.Sku, x.Barcode, x.ModelCode, x.Desi, x.DefaultListPrice, x.DefaultSalePrice)).ToListAsync(cancellationToken);
            var updateGaps = ProductRequiredFields.Missing(new ProductRequiredFields.Card(command.Title, command.BrandId, command.CategoryId, WarrantyGiven: WarrantyAfterSave(command, modelShared.WarrantyMonths) is not null, DeliveryDaysGiven: (command.DeliveryDays ?? modelShared.DeliveryDays) is not null, cardListPrice, cardSalePrice, requiredRows));
            if (updateGaps.Count > 0) return ProductRequiredFields.Refusal<ProductView>(updateGaps);
        }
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
        var changedVariantIds = new HashSet<Guid>();
        foreach (var update in variantUpdates)
        {
            var existing = existingVariants.SingleOrDefault(variant => variant.Id == update.Id);
            if (existing is null) continue;
            // K2: the products import bumps only the variant's version, so the product version above does not see
            // it. A sent cost or desi is written only over the value the editor was loaded with; one set meanwhile
            // is refused instead of silently overwritten. A value already equal to the sent one is no conflict.
            if (update.CostPrice is decimal sentCost && existing.CostPrice != PositiveOrNull(sentCost) && existing.CostPrice != update.LoadedCostPrice)
                return Conflict<ProductView>("VARIANT_COST_CHANGED", $"{existing.Sku} varyantının maliyeti bu form açıkken başka bir işlemle (ör. ürün içe aktarma) değişti; güncel maliyet {(existing.CostPrice is decimal storedCost ? storedCost.ToString("0.##", System.Globalization.CultureInfo.GetCultureInfo("tr-TR")) + " TL" : "boş")}. Sayfayı yenileyip maliyeti tekrar girin.");
            var existingDesi = storedDesi.GetValueOrDefault(existing.Id);
            if (update.Desi is decimal sentDesi && existingDesi != sentDesi && existingDesi != update.LoadedDesi)
                return Conflict<ProductView>("VARIANT_DESI_CHANGED", $"{existing.Sku} varyantının desisi bu form açıkken başka bir işlemle (ör. ürün içe aktarma) değişti; güncel desi {(existingDesi is decimal storedDesiValue ? storedDesiValue.ToString("0.##", System.Globalization.CultureInfo.GetCultureInfo("tr-TR")) : "boş")}. Sayfayı yenileyip desiyi tekrar girin.");
            var effectiveVariantListPrice = update.DefaultListPrice ?? existing.DefaultListPrice ?? product.DefaultListPrice;
            var effectiveVariantSalePrice = update.DefaultSalePrice ?? existing.DefaultSalePrice ?? product.DefaultSalePrice;
            if (effectiveVariantListPrice is decimal variantList && effectiveVariantSalePrice is decimal variantSale && variantList < variantSale)
                return Invalid<ProductView>("variantUpdates", "Varyant liste fiyatı satış fiyatından küçük olamaz.");
        }
        if (variantUpdates.Count > 0)
        {
            if (variantUpdates.Select(x => x.Id).Distinct().Count() != variantUpdates.Count || variantUpdates.Any(x => !existingVariants.Any(existing => existing.Id == x.Id))) return Invalid<ProductView>("variantUpdates", "Güncellenecek varyant ürün kaydına ait değil.");
            var optionUpdates = variantUpdates.Where(x => x.Options is not null).ToList();
            var updateAttributes = await AttributeLookupAsync(tenantId, optionUpdates.SelectMany(update => update.Attributes ?? []), cancellationToken);
            foreach (var update in optionUpdates)
            {
                var attributeValidation = await ValidateAttributeValuesAsync(tenantId, update.Attributes ?? [], cancellationToken, updateAttributes);
                if (attributeValidation is not null) return ServiceResult<ProductView>.Fail(attributeValidation.Code, attributeValidation.Message, attributeValidation.Status, attributeValidation.FieldErrors);
            }
            if (optionUpdates.Count > 0)
            {
                var optionValidation = await ValidateVariantOptionsAsync(tenantId, command.CategoryId, optionUpdates.Select(update => new CreateVariantCommand(update.Sku, update.Barcode, update.ModelCode, update.Options, Attributes: update.Attributes)).ToList(), cancellationToken);
                if (optionValidation is not null) return ServiceResult<ProductView>.Fail(optionValidation.Code, optionValidation.Message, optionValidation.Status, optionValidation.FieldErrors);
            }
            var updatesById = variantUpdates.ToDictionary(x => x.Id);
            var proposedSkus = existingVariants.Where(variant => !variantIdsToDelete.Contains(variant.Id)).Select(variant => Normalize(updatesById.TryGetValue(variant.Id, out var update) ? update.Sku : variant.Sku)).ToArray();
            if (proposedSkus.Any(string.IsNullOrWhiteSpace) || proposedSkus.Distinct().Count() != proposedSkus.Length) return Invalid<ProductView>("variantUpdates", "Stok kodları boş veya tekrarlı olamaz.");
            var proposedBarcodes = existingVariants.Where(variant => !variantIdsToDelete.Contains(variant.Id)).Select(variant => updatesById.TryGetValue(variant.Id, out var update) ? NormalizeBarcode(update.Barcode) : NormalizeBarcode(variant.Barcode)).OfType<string>().ToArray();
            if (proposedBarcodes.Distinct().Count() != proposedBarcodes.Length) return Conflict<ProductView>("BARCODE_CONFLICT_REVIEW_REQUIRED", "Barkodlar ürün içinde benzersiz olmalıdır.");
            var proposedSkuValues = existingVariants.Where(variant => !variantIdsToDelete.Contains(variant.Id)).Select(variant => updatesById.TryGetValue(variant.Id, out var update) ? update.Sku : variant.Sku).ToArray();
            var proposedBarcodeValues = existingVariants.Where(variant => !variantIdsToDelete.Contains(variant.Id)).Select(variant => updatesById.TryGetValue(variant.Id, out var update) ? update.Barcode : variant.Barcode).OfType<string>().Where(value => !string.IsNullOrWhiteSpace(value)).ToArray();
            var updateClashes = await VariantCodeAvailability.FindAsync(db, db.ProductVariants.Where(x => x.TenantId == tenantId && !familyVariantProductIds.Contains(x.ProductId)), proposedSkuValues, proposedBarcodeValues, cancellationToken);
            if (updateClashes.Count > 0) return CodeConflict<ProductView>("VARIANT_CODE_CONFLICT_REVIEW_REQUIRED", "Stok kodu veya barkod başka bir üründe kullanılıyor", updateClashes);
            // C-9: a row whose model code changes to one another product (outside this family save) holds is refused.
            var changedModelCodes = ModelCodeUniquenessPolicy.ChangedCodes(variantUpdates.Select(update => (existingVariants.Single(x => x.Id == update.Id).ModelCode, update.ModelCode)));
            if (changedModelCodes.Count > 0 && await ModelCodeOwnership.FindOtherAsync(db, tenantId, command.BrandId, changedModelCodes, familyVariantProductIds, cancellationToken) is { } changedHolder)
            {
                var changeMessage = ModelCodeUniquenessPolicy.ChangeMessage(changedHolder.Title);
                return ServiceResult<ProductView>.Fail(ModelCodeUniquenessPolicy.ChangeConflictCode, changeMessage, 409, new Dictionary<string, string[]> { [ModelCodeUniquenessPolicy.Field] = [changeMessage] });
            }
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
                    return Conflict<ProductView>("VARIANT_CHANGED", $"{variant.Sku} varyantı siz düzenlerken panelde başka bir işlemle güncellendi, örneğin aynı modelin başka bir rengi kaydedildi ya da hızlı fiyat değişti. Değişiklikleriniz kaydedilmedi; sayfayı yenileyip tekrar deneyin.");
            }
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
                if (CatalogKeyNormalizer.SameKey(variant.SkuNormalized, update.Sku)) variant.SkuNormalized = Normalize(update.Sku);
                if (variant.BarcodeNormalized is not null && CatalogKeyNormalizer.SameKey(variant.BarcodeNormalized, update.Barcode)) variant.BarcodeNormalized = NormalizeBarcode(update.Barcode);
                if (!dataChanged && variant.SortOrder == Math.Max(0, update.SortOrder)) continue;
                var pricesBefore = (variant.DefaultListPrice, variant.DefaultSalePrice);
                variant.Sku = update.Sku.Trim(); variant.SkuNormalized = Normalize(update.Sku); variant.Barcode = NullTrim(update.Barcode); variant.BarcodeNormalized = NormalizeBarcode(update.Barcode); variant.ModelCode = NullTrim(update.ModelCode); if (update.CostPrice is decimal variantCost) variant.CostPrice = PositiveOrNull(variantCost); if (update.Desi is decimal variantDesi && storedDesi.GetValueOrDefault(variant.Id) != variantDesi) db.GiveModelDesi(variant, variantDesi); if (update.DefaultListPrice is decimal variantDefaultListPrice) variant.DefaultListPrice = variantDefaultListPrice; if (update.DefaultSalePrice is decimal variantDefaultSalePrice) variant.DefaultSalePrice = variantDefaultSalePrice; variant.SortOrder = Math.Max(0, update.SortOrder);
                if (update.Options is not null) variant.OptionSignature = Signature(update.Options);
                if (ProductChangeLog.DefaultPrice(tenantId, variant.ProductId, variant.Id, pricesBefore, (variant.DefaultListPrice, variant.DefaultSalePrice), ProductChangeSources.Editor, actorUserId, correlation, updatedAt) is { } priceChange)
                {
                    db.ProductChangeEntries.Add(priceChange);
                    priceChangedProductIds.Add(variant.ProductId);
                }
                variant.UpdatedAt = updatedAt; variant.BumpVersion();
            }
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
            var attributeUpdates = variantUpdates.Where(update => update.Attributes is not null && changedVariantIds.Contains(update.Id)).ToList();
            if (attributeUpdates.Count > 0)
            {
                var updatedIds = attributeUpdates.Select(update => update.Id).ToArray();
                var currentAssignments = await db.ProductAttributeAssignments.Where(x => x.TenantId == tenantId && updatedIds.Contains(x.VariantId ?? Guid.Empty)).ToListAsync(cancellationToken);
                db.ProductAttributeAssignments.RemoveRange(currentAssignments);
                foreach (var update in attributeUpdates) db.ProductAttributeAssignments.AddRange((update.Attributes ?? []).Select(attribute => Assignment(tenantId, existingVariants.Single(variant => variant.Id == update.Id).ProductId, update.Id, attribute)));
            }
        }
        // A new row goes to the family card of its own colour, not to the opened card (ProductFamilyVariantPlacement); a
        // colour no card of the family holds yet gets its own new card in this save (ProductFamilyNewColorCard).
        var newVariantProductIds = new List<Guid>();
        var newColorCards = new List<(Guid Id, string Color)>();
        if (variantsToCreate.Count > 0)
        {
            if (existingVariants.Count + variantsToCreate.Count > 1000) return Invalid<ProductView>("variantsToCreate", "Tek ürün kaydında en fazla 1000 varyant oluşturulabilir.");
            // A new row repeating the options of a row the family keeps (or of another new row) would be a second
            // variant of the same colour and size; the editor adds only the combinations that are missing.
            var keptOptionKeys = existingVariants.Where(variant => !variantIdsToDelete.Contains(variant.Id)).Select(variant => ProductFamilyVariantPlacement.OptionKey(variant.OptionSignature)).OfType<string>().ToHashSet(StringComparer.Ordinal);
            var duplicateRows = new List<string>();
            foreach (var variant in variantsToCreate)
            {
                if (ProductFamilyVariantPlacement.OptionKey(variant.Options) is not string optionKey) continue;
                if (!keptOptionKeys.Add(optionKey)) duplicateRows.Add(Signature(variant.Options));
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
                var familyModelCode = existingVariants.Where(variant => variant.ProductId == id && !string.IsNullOrWhiteSpace(variant.ModelCode)).OrderBy(variant => variant.SortOrder).ThenBy(variant => variant.Id).Select(variant => variant.ModelCode).FirstOrDefault()
                    ?? existingVariants.Select(variant => variant.ModelCode).FirstOrDefault(code => !string.IsNullOrWhiteSpace(code));
                if (string.IsNullOrWhiteSpace(familyModelCode) || variantsToCreate.Where((_, index) => placement.RowColorsWithoutCard[index] is not null).Any(variant => !CatalogKeyNormalizer.SameKey(variant.ModelCode, familyModelCode)))
                    return Invalid<ProductView>("variantsToCreate", ProductFamilyVariantPlacement.NewCardModelCodeMessage(familyModelCode));
                newColorCards = [.. placement.ColorsWithoutCard.Select(color => (Guid.CreateVersion7(), color))];
            }
            newVariantProductIds = [.. placement.ProductIds.Select((productId, index) => placement.RowColorsWithoutCard[index] is string color ? newColorCards.First(card => card.Color == color).Id : productId)];
            var newRowAttributes = await AttributeLookupAsync(tenantId, variantsToCreate.SelectMany(variant => variant.Attributes ?? []), cancellationToken);
            foreach (var variant in variantsToCreate)
            {
                var variantAttributeValidation = await ValidateAttributeValuesAsync(tenantId, variant.Attributes ?? [], cancellationToken, newRowAttributes);
                if (variantAttributeValidation is not null) return ServiceResult<ProductView>.Fail(variantAttributeValidation.Code, variantAttributeValidation.Message, variantAttributeValidation.Status, variantAttributeValidation.FieldErrors);
            }
            var optionValidation = await ValidateVariantOptionsAsync(tenantId, command.CategoryId, variantsToCreate, cancellationToken);
            if (optionValidation is not null) return ServiceResult<ProductView>.Fail(optionValidation.Code, optionValidation.Message, optionValidation.Status, optionValidation.FieldErrors);
            var normalizedSkus = variantsToCreate.Select(x => Normalize(x.Sku)).ToArray();
            if (normalizedSkus.Any(string.IsNullOrWhiteSpace) || normalizedSkus.Distinct().Count() != normalizedSkus.Length) return Invalid<ProductView>("variantsToCreate", "SKU boş veya tekrarlı olamaz.");
            var newSkuClashes = await VariantCodeAvailability.FindAsync(db, db.ProductVariants.Where(x => x.TenantId == tenantId && !familyVariantProductIds.Contains(x.ProductId)), [.. variantsToCreate.Select(x => x.Sku)], [], cancellationToken);
            if (newSkuClashes.Count > 0) return CodeConflict<ProductView>("SKU_CONFLICT_REVIEW_REQUIRED", "Stok kodu başka bir varyantta kullanılıyor", newSkuClashes);
            var normalizedBarcodes = variantsToCreate.Select(x => NormalizeBarcode(x.Barcode)).OfType<string>().ToArray();
            if (normalizedBarcodes.Distinct().Count() != normalizedBarcodes.Length) return Conflict<ProductView>("BARCODE_CONFLICT_REVIEW_REQUIRED", "Barkodlar ürün içinde benzersiz olmalıdır.");
            var newBarcodeClashes = await VariantCodeAvailability.FindAsync(db, db.ProductVariants.Where(x => x.TenantId == tenantId && !familyVariantProductIds.Contains(x.ProductId)), [], [.. variantsToCreate.Select(x => x.Barcode).OfType<string>().Where(x => !string.IsNullOrWhiteSpace(x))], cancellationToken);
            if (newBarcodeClashes.Count > 0) return CodeConflict<ProductView>("BARCODE_CONFLICT_REVIEW_REQUIRED", "Barkod başka bir varyantta kullanılıyor", newBarcodeClashes);

            var globalAssignments = command.Attributes ?? await db.ProductAttributeAssignments.AsNoTracking().Where(x => x.TenantId == tenantId && x.ProductId == id && x.VariantId == null).Select(x => new ProductAttributeCommand(x.AttributeId, x.ValueId, x.TextValue, x.NumberValue, x.BooleanValue, x.SortOrder)).ToListAsync(cancellationToken);
            if (command.CategoryId is Guid categoryId)
            {
                var requiredAttributeIds = await db.CategoryAttributeRequirements.AsNoTracking().Where(x => x.TenantId == tenantId && x.CategoryId == categoryId && (x.IsPanelScoped || x.Role == "OPTION") && x.IsRequired).Select(x => x.AttributeId).ToListAsync(cancellationToken);
                var globalIds = globalAssignments.Select(x => x.AttributeId).ToHashSet();
                for (var index = 0; index < variantsToCreate.Count; index++)
                {
                    var supplied = globalIds.Concat((variantsToCreate[index].Attributes ?? []).Select(x => x.AttributeId)).ToHashSet();
                    if (requiredAttributeIds.Any(requiredId => !supplied.Contains(requiredId))) return ServiceResult<ProductView>.Fail("REQUIRED_ATTRIBUTE_MISSING", $"{index + 1}. varyant için kategori zorunlu özellikleri eksik.", 422, new Dictionary<string, string[]> { ["variantsToCreate"] = [$"{index + 1}. varyant için tüm zorunlu özellikleri seçin."] });
                }
            }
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
            var newVariants = variantsToCreate.Select((variant, index) => new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenantId, ProductId = newVariantProductIds[index], SortOrder = Math.Max(0, variant.SortOrder), Sku = variant.Sku.Trim(), SkuNormalized = Normalize(variant.Sku), Barcode = NullTrim(variant.Barcode), BarcodeNormalized = NormalizeBarcode(variant.Barcode), ModelCode = NullTrim(variant.ModelCode), OptionSignature = Signature(variant.Options), Status = StatusOnCard(newVariantProductIds[index]), Weight = PositiveOrNull(variant.Weight), Width = PositiveOrNull(variant.Width), Height = PositiveOrNull(variant.Height), Length = PositiveOrNull(variant.Length), Desi = PositiveOrNull(variant.Desi), CostPrice = PositiveOrNull(variant.CostPrice), DefaultListPrice = variant.DefaultListPrice, DefaultSalePrice = variant.DefaultSalePrice, CreatedAt = now, UpdatedAt = now }).ToList();
            db.ProductVariants.AddRange(newVariants);
            for (var index = 0; index < newVariants.Count; index++) db.ProductAttributeAssignments.AddRange((variantsToCreate[index].Attributes ?? []).Select(x => Assignment(tenantId, newVariants[index].ProductId, newVariants[index].Id, x)));
            // Options are kept per card: each card's new rows go into that card's option values.
            foreach (var card in newVariants.Select((variant, index) => (variant, command: variantsToCreate[index])).GroupBy(row => row.variant.ProductId))
                await PersistVariantOptionsAsync(tenantId, card.Key, [.. card.Select(row => row.variant)], [.. card.Select(row => row.command)], cancellationToken);
            await EnsureMainInventoryAsync(tenantId, newVariants, variantsToCreate.Select(x => x.OnHand).ToList(), actorUserId, correlation, now, cancellationToken);
        }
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
            foreach (var incomplete in await IncompleteCardsAsync(tenantId, [.. movingSiblings.Select(x => x.Id)], cancellationToken)) familyStatusProductIds.Remove(incomplete.Product.Id);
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
        await using var variantPurgeTransaction = variantIdsToDelete.Count > 0 && db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken) : null;
        if (variantIdsToDelete.Count > 0)
        {
            // The decision on the named variants again, under the lock of their cards (B14B review): a card put on sale or
            // linked since the check above is not deleted from.
            if (!mayDeleteLive && explicitDeletes.Length > 0)
            {
                await LockCardsAsync(tenantId, explicitDeleteCards, cancellationToken);
                if (await PlainDraftRefusalAsync<ProductView>(tenantId, explicitDeleteCards, explicitDeletes, cancellationToken) is { } lockedRefusal)
                {
                    db.ChangeTracker.Clear(); db.ForgetGivenModelFields();
                    return lockedRefusal;
                }
            }
            var purgeIds = variantIdsToDelete.ToArray();
            await db.Database.ExecuteSqlInterpolatedAsync($$"""
                CREATE TEMP TABLE IF NOT EXISTS purge_variant_ids ("Id" uuid PRIMARY KEY) ON COMMIT DROP;
                TRUNCATE purge_variant_ids;
                INSERT INTO purge_variant_ids ("Id") SELECT unnest({{purgeIds}});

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
                    Action = VariantDeletedAuditAction,
                    TargetType = "ProductVariant",
                    TargetId = removed.Id.ToString("D"),
                    Reason = Truncate($"Kalıcı silindi: {removed.Sku} ({removed.OptionSignature}); ürün {removed.ProductId:D}", 512),
                    CorrelationId = correlation,
                    CreatedAt = removedAt
                });
            }
        }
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
        if (command.Attributes is not null)
        {
            var currentAssignments = await db.ProductAttributeAssignments.Where(x => x.TenantId == tenantId && x.ProductId == id && x.VariantId == null).ToListAsync(cancellationToken);
            db.ProductAttributeAssignments.RemoveRange(currentAssignments);
            db.ProductAttributeAssignments.AddRange(command.Attributes.Select(x => Assignment(tenantId, id, null, x)));
        }
        if (!await ApplyFamilySharedFieldsAsync(tenantId, product, openedValues, command, familyVariantProductIds, cancellationToken))
        {
            // Nothing is saved: the tracked changes and the given model fields are dropped and a started variant purge rolls
            // back on dispose.
            db.ChangeTracker.Clear(); db.ForgetGivenModelFields();
            return Conflict<ProductView>(FamilyChangedCode, FamilyChangedMessage);
        }
        await MarkMarketplaceLinksDirtyAsync(tenantId, id, cancellationToken);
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
            return Precondition<ProductView>(product.Version);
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
                Conflict<T>("SAVE_CONFLICT_RETRY", "Bu ürün aynı anda başka bir kayıtla değişti (öznitelik ya da görsel sırası); hiçbir değişiklik kaydedilmedi. Sayfayı yenileyip tekrar deneyin."),
            Npgsql.PostgresErrorCodes.UniqueViolation when exception is DbUpdateException =>
                Conflict<T>("VARIANT_CODE_CONFLICT_REVIEW_REQUIRED", "Stok kodu veya barkod kayıt sırasında başka bir ürüne verildi; hiçbir değişiklik kaydedilmedi. Sayfayı yenileyip tekrar deneyin."),
            // Review (18 Nov 2026): a lock wait that ran out (55P03, ProductModelLinks.ModelLockTimeout: another save holds the
            // model's row) is the same race; the save's transaction is rolled back, nothing of it stands.
            _ when SerializableWriteRetry.IsLockConflict(exception) =>
                Conflict<T>("SAVE_CONFLICT_RETRY", "Kayıt aynı anda başka bir işlemle çakıştı; hiçbir değişiklik kaydedilmedi. Tekrar deneyin."),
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
        if (command.SalePrice <= 0) return Invalid<VariantDefaultPricesView>("salePrice", "Satış fiyatı sıfırdan büyük olmalıdır.");
        if (command.ListPrice < command.SalePrice) return Invalid<VariantDefaultPricesView>("listPrice", "Liste fiyatı satış fiyatından küçük olamaz.");
        if (command.ListPrice > MaxDefaultPrice) return Invalid<VariantDefaultPricesView>("listPrice", "Fiyat çok büyük.");
        if (decimal.Round(command.ListPrice, 2) != command.ListPrice || decimal.Round(command.SalePrice, 2) != command.SalePrice) return Invalid<VariantDefaultPricesView>("prices", "Fiyat en fazla iki ondalık basamak içerebilir.");
        var variant = await db.ProductVariants.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == variantId, cancellationToken);
        if (variant is null) return NotFound<VariantDefaultPricesView>();
        if (variant.Version != expectedVersion) return Precondition<VariantDefaultPricesView>(variant.Version);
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
        db.AuditLogs.Add(new AuditLog { TenantId = tenantId, ActorUserId = userId, Action = "VARIANT_DEFAULT_PRICE_CHANGED", TargetType = "ProductVariant", TargetId = variant.Id.ToString("D"), Reason = Truncate($"{reason}: {variant.Sku} liste {Money(previous.DefaultListPrice)} → {Money(command.ListPrice)}, satış {Money(previous.DefaultSalePrice)} → {Money(command.SalePrice)}", 512), CorrelationId = correlationId, CreatedAt = now });
        try { await db.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear(); db.ForgetGivenModelFields();
            var current = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == variantId).Select(x => x.Version).SingleOrDefaultAsync(cancellationToken);
            return Precondition<VariantDefaultPricesView>(current);
        }
        return ServiceResult<VariantDefaultPricesView>.Ok(new(variant.Id, variant.ProductId, variant.DefaultListPrice, variant.DefaultSalePrice, variant.Version, product.Version));
    }

    private const decimal MaxDefaultPrice = 100_000_000m;
    private static string Truncate(string value, int length) => value.Length <= length ? value : value[..length];

    private Task MarkMarketplaceLinksDirtyAsync(Guid tenantId, Guid productId, CancellationToken cancellationToken) =>
        CatalogLocalEdits.MarkLinksDirtyAsync(db, tenantId, [productId], CatalogLocalEdits.ProductField, cancellationToken);

    public async Task<ServiceResult<ListingProfileView>> GetListingProfileAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken)
    {
        var profile = await db.ChannelListingProfiles.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ProductId == productId && x.ConnectionId == connectionId, cancellationToken); return profile is null ? NotFound<ListingProfileView>() : ServiceResult<ListingProfileView>.Ok(MapProfile(profile));
    }

    public async Task<ServiceResult<ListingProfileView>> UpsertListingProfileAsync(Guid tenantId, Guid productId, Guid connectionId, long? expectedVersion, UpsertListingProfileCommand command, CancellationToken cancellationToken)
    {
        if (!await db.Products.AnyAsync(x => x.TenantId == tenantId && x.Id == productId, cancellationToken) || !await db.PlatformConnections.AnyAsync(x => x.TenantId == tenantId && x.Id == connectionId, cancellationToken)) return NotFound<ListingProfileView>();
        var profile = await db.ChannelListingProfiles.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ProductId == productId && x.ConnectionId == connectionId, cancellationToken);
        if (profile is null)
        {
            if (expectedVersion is not null) return NotFound<ListingProfileView>(); profile = new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = tenantId, ProductId = productId, ConnectionId = connectionId, DesiredStatus = "DRAFT", ActualStatus = "UNKNOWN" }; db.ChannelListingProfiles.Add(profile);
        }
        else if (expectedVersion is null || profile.Version != expectedVersion) return expectedVersion is null ? ServiceResult<ListingProfileView>.Fail("PRECONDITION_REQUIRED", "Kaydın sürümü gönderilmedi; sayfayı yenileyip yeniden deneyin.", 428) : Precondition<ListingProfileView>(profile.Version);
        profile.TitleOverride = NullTrim(command.TitleOverride); profile.DescriptionOverride = NullTrim(command.DescriptionOverride); profile.ExternalCategoryId = NullTrim(command.ExternalCategoryId); profile.ExternalBrandId = NullTrim(command.ExternalBrandId); profile.DeliveryTimeDays = command.DeliveryTimeDays; profile.Enabled = command.Enabled; if (expectedVersion is not null) profile.BumpVersion(); await db.SaveChangesAsync(cancellationToken); return ServiceResult<ListingProfileView>.Ok(MapProfile(profile));
    }

    public async Task<ServiceResult<BulkPublicationResult>> EnqueueBulkPublicationAsync(Guid tenantId, Guid userId, BulkPublicationCommand command, string idempotencyKey, string correlationId, CancellationToken cancellationToken)
    {
        var productIds = (command.ProductIds ?? []).Distinct().ToList();
        var connectionIds = (command.ConnectionIds ?? []).Distinct().ToList();
        if (productIds.Count == 0 || connectionIds.Count == 0) return Invalid<BulkPublicationResult>("productIds", "En az bir ürün ve bir platform seçin.");
        if (productIds.Count > 1000) return Invalid<BulkPublicationResult>("productIds", "Tek seferde en fazla 1000 ürün kartı yayınlanabilir.");
        var selected = await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && productIds.Contains(x.Id)).ToListAsync(cancellationToken);
        var connections = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && connectionIds.Contains(x.Id)).Select(x => new { x.Id, x.PlatformCode, x.SettingsJson }).ToListAsync(cancellationToken);
        if (connections.Count != connectionIds.Count) return Invalid<BulkPublicationResult>("connectionIds", "Seçilen platform bulunamadı.");
        var queued = 0; var skipped = 0; var failed = new List<BulkPublicationFailure>(); var jobs = new List<BulkPublicationJob>();
        // A card deleted since the list loaded it is reported on its own instead of refusing every other card of the slice.
        foreach (var missingId in productIds.Where(id => selected.All(product => product.Id != id)))
            foreach (var connectionId in connectionIds)
                failed.Add(new(missingId, "", connectionId, "PRODUCT_NOT_FOUND", "Ürün kartı bulunamadı; silinmiş olabilir. Listeyi yenileyip yeniden seçin."));
        var selectedIds = selected.Select(x => x.Id).ToHashSet();
        // PTT AVM and Shopify send a model family as one product that carries every colour card, so a selected card goes
        // with the cards of its family, as in the editor: each card gets a job of its own that follows the family's send.
        var familyIds = new HashSet<Guid>();
        if (connections.Any(x => SendsModelFamily(x.PlatformCode)))
            foreach (var product in selected.Where(product => !familyIds.Contains(product.Id)))
                familyIds.UnionWith(await ProductFamilyProductIdsAsync(tenantId, product, cancellationToken));
        familyIds.ExceptWith(selectedIds);
        var products = familyIds.Count == 0 ? selected
            : [.. selected, .. await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && familyIds.Contains(x.Id) && x.Status == ProductStatus.Active).ToListAsync(cancellationToken)];
        // A selected draft is refused on its own (no price, profile or job is written for it); the other cards go on.
        foreach (var draftCard in products.Where(x => ProductDraftPolicy.IsDraft(x.Status)))
            foreach (var connectionId in connectionIds)
                failed.Add(new(draftCard.Id, draftCard.Title, connectionId, ProductDraftPolicy.SendBlockedCode, ProductDraftPolicy.SendBlockedMessage));
        products = [.. products.Where(x => !ProductDraftPolicy.IsDraft(x.Status))];
        var cardIds = products.Select(x => x.Id).ToList();
        var variants = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && cardIds.Contains(x.ProductId)).ToListAsync(cancellationToken);
        var variantIds = variants.Select(x => x.Id).ToList();
        var offers = await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == tenantId && variantIds.Contains(x.VariantId)).ToListAsync(cancellationToken);
        var links = await db.MarketplaceVariantLinks.AsNoTracking().Where(x => x.TenantId == tenantId && variantIds.Contains(x.VariantId)).KnownOnMarketplace(db, tenantId).Select(x => new { x.ConnectionId, x.VariantId, x.HealthStatus }).ToListAsync(cancellationToken);
        var profiles = await db.ChannelListingProfiles.AsNoTracking().Where(x => x.TenantId == tenantId && cardIds.Contains(x.ProductId) && connectionIds.Contains(x.ConnectionId)).ToListAsync(cancellationToken);
        var brandOf = products.ToDictionary(x => x.Id, x => x.BrandId);
        // An offer of another colour card of the variant's model family (same brand and model code) among this request's cards.
        ChannelOffer? FamilyOffer(ProductVariant variant, Guid? brandId)
        {
            var modelCode = variant.ModelCode?.Trim();
            if (string.IsNullOrEmpty(modelCode)) return null;
            return offers.FirstOrDefault(offer => variants.Any(item => item.Id == offer.VariantId && item.ProductId != variant.ProductId
                && string.Equals(item.ModelCode?.Trim(), modelCode, StringComparison.OrdinalIgnoreCase) && brandOf.GetValueOrDefault(item.ProductId) == brandId));
        }
        // Every card is priced and given its listing profile before any is queued: a PTT AVM or Shopify family request
        // needs the price of every card of the family, so a card queued before its siblings were priced was refused
        // (live 2026-10-29: MZ053TCD, eight cards; seven refused with CHANNEL_OFFER_REQUIRED, only the last went out).
        var running = await RunningPublicationWorkAsync(tenantId, connectionIds, cancellationToken);
        var ready = new List<(CatalogCard Product, Guid ConnectionId)>();
        foreach (var product in products.OrderBy(x => x.Title, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.CreatedAt).ThenBy(x => x.Id))
        {
            var productVariants = variants.Where(x => x.ProductId == product.Id).ToList();
            foreach (var connectionId in connectionIds)
            {
                // A family card the user did not select goes only where the family is one product.
                if (!selectedIds.Contains(product.Id) && !SendsModelFamily(connections.Single(x => x.Id == connectionId).PlatformCode)) continue;
                // A card already on this marketplace (a variant matched there, live, or still being published) is left as it is.
                // One with a variant the marketplace no longer knows (Bulunamadı, Kısmen Yayında) goes again, unless a send
                // of it is still running.
                var profile = profiles.FirstOrDefault(x => x.ProductId == product.Id && x.ConnectionId == connectionId);
                var cardLinks = links.Where(link => link.ConnectionId == connectionId && productVariants.Any(variant => variant.Id == link.VariantId)).ToList();
                var hasMissingVariant = cardLinks.Any(link => ProductListingHealth.CountsAsMissing(link.HealthStatus, product.Status == ProductStatus.Archived, profile?.ActualStatus));
                // A card the marketplace refused is not on it, though an import linked its variants: it goes again.
                var refused = profile?.ActualStatus?.Trim().ToUpperInvariant() is "REJECTED" or "PARTIAL_REJECTED";
                // A card whose send or approval check still runs is left too, whatever its status says: a partly refused card
                // (PARTIAL_FAILURE) still has its accepted variants under review (scan 2 Dec 2026, UK-2).
                if (IsPlatformUpdateInProgress(profile?.ActualStatus)
                    || !hasMissingVariant && !refused && (cardLinks.Count > 0 || profile?.ActualStatus?.Trim().ToUpperInvariant() is "LIVE" or "ACTIVE" or "ON_SALE")
                    || running.Writes.Contains((connectionId, product.Id))
                    || profile is not null && running.Checks.Contains((connectionId, profile.Id)) && connections.Single(x => x.Id == connectionId).PlatformCode != "PTTAVM")
                {
                    if (selectedIds.Contains(product.Id)) skipped++;
                    continue;
                }
                // The marketplace price follows the general price, as in the editor. The VAT comes from the product card
                // (KDV Oranı and KDV Dahil mi, saved in the editor), else from the variant's offer on another marketplace,
                // else from an offer of another variant of the card or of its model family (same brand and model code),
                // else from the connection's DefaultVatRate. Unknown stays unknown: the card is refused, never guessed.
                (string Code, string Message)? priceError = null;
                var newOffers = new List<ChannelOffer>();
                var connectionDefaultVat = ConnectionDefaults.VatRate(connections.Single(x => x.Id == connectionId).SettingsJson);
                foreach (var variant in productVariants.Where(variant => !offers.Any(offer => offer.VariantId == variant.Id && offer.ConnectionId == connectionId)))
                {
                    var cardOffer = offers.FirstOrDefault(offer => offer.VariantId == variant.Id) ?? offers.FirstOrDefault(offer => productVariants.Any(item => item.Id == offer.VariantId));
                    var salePrice = variant.DefaultSalePrice ?? product.DefaultSalePrice ?? cardOffer?.SalePrice;
                    var listPrice = variant.DefaultListPrice ?? product.DefaultListPrice ?? cardOffer?.ListPrice ?? salePrice;
                    if (salePrice is not > 0 || listPrice is null || listPrice < salePrice)
                    {
                        priceError = ("CHANNEL_OFFER_REQUIRED", salePrice is not > 0
                            ? $"'{variant.Sku}' için genel satış fiyatı yok; ürünü editörde açıp fiyatını kaydedin."
                            : $"'{variant.Sku}' için liste fiyatı satış fiyatından düşük; ürünü editörde açıp fiyatını düzeltin.");
                        break;
                    }
                    var vatSource = cardOffer ?? FamilyOffer(variant, product.BrandId);
                    var vatRate = product.VatRate ?? vatSource?.VatRate ?? connectionDefaultVat;
                    var vatInclusion = (product.VatRate is not null ? product.VatInclusion : vatSource?.VatInclusion) ?? "INCLUDED";
                    if (vatRate is null)
                    {
                        priceError = ("VAT_RATE_REQUIRED", "Ürün kartında KDV oranı yok; ürünü açıp KDV Oranı seçip kaydedin.");
                        break;
                    }
                    newOffers.Add(new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, VariantId = variant.Id, ListPrice = listPrice.Value, SalePrice = salePrice.Value, Currency = vatSource?.Currency ?? "TRY", VatRate = vatRate.Value, VatInclusion = vatInclusion, RoundingMode = vatSource?.RoundingMode ?? "HALF_EVEN", SafetyStock = vatSource?.SafetyStock ?? 0, Status = "ACTIVE", PriceVersion = 1, Version = 1 });
                }
                if (priceError is { } refusal)
                {
                    failed.Add(new(product.Id, product.Title, connectionId, refusal.Code, refusal.Message));
                    continue;
                }
                foreach (var offer in newOffers)
                {
                    db.ChannelOffers.Add(offer);
                    db.ChannelPriceHistory.Add(new ChannelPriceHistory { Id = Guid.CreateVersion7(), TenantId = tenantId, OfferId = offer.Id, PriceVersion = 1, ListPrice = offer.ListPrice, SalePrice = offer.SalePrice, Currency = offer.Currency, Reason = "Toplu yayın fiyatı", ActorSource = $"USER:{userId:D}", EffectiveAt = timeProvider.GetUtcNow() });
                }
                offers.AddRange(newOffers);
                var trackedProfile = await db.ChannelListingProfiles.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ProductId == product.Id && x.ConnectionId == connectionId, cancellationToken);
                if (trackedProfile is null) db.ChannelListingProfiles.Add(new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = tenantId, ProductId = product.Id, ConnectionId = connectionId, DesiredStatus = "DRAFT", ActualStatus = "UNKNOWN", Enabled = true });
                else if (!trackedProfile.Enabled) { trackedProfile.Enabled = true; trackedProfile.BumpVersion(); }
                await db.SaveChangesAsync(cancellationToken);
                db.ChangeTracker.Clear(); db.ForgetGivenModelFields();
                ready.Add((product, connectionId));
            }
        }
        foreach (var (product, connectionId) in ready)
        {
            var enqueued = await EnqueuePublicationAsync(tenantId, product.Id, connectionId, $"{idempotencyKey}:{product.Id:N}:{connectionId:N}", correlationId, cancellationToken);
            db.ChangeTracker.Clear(); db.ForgetGivenModelFields();
            if (enqueued.Succeeded) { queued++; jobs.Add(new(product.Id, connectionId, enqueued.Value)); }
            else failed.Add(new(product.Id, product.Title, connectionId, enqueued.Error!.Code, enqueued.Error.Message));
        }
        return ServiceResult<BulkPublicationResult>.Ok(new(queued, skipped, failed, jobs));
    }

    // Whether a variant of the card is one the marketplace no longer knows there (ProductListingHealth.CountsAsMissing).
    private async Task<bool> HasMissingVariantAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken)
    {
        var product = await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && x.Id == productId).Select(x => new { x.Status }).SingleOrDefaultAsync(cancellationToken);
        if (product is null || product.Status == ProductStatus.Archived) return false;
        var brokenHealth = await db.MarketplaceVariantLinks.AsNoTracking()
            .Where(link => link.TenantId == tenantId && link.ConnectionId == connectionId
                && (link.HealthStatus == MarketplaceVariantLinkHealth.NotFound || link.HealthStatus == MarketplaceVariantLinkHealth.Rejected)
                && db.ProductVariants.Any(variant => variant.TenantId == tenantId && variant.Id == link.VariantId && variant.ProductId == productId))
            .KnownOnMarketplace(db, tenantId)
            .Select(link => link.HealthStatus)
            .FirstOrDefaultAsync(cancellationToken);
        if (brokenHealth is null) return false;
        var profileStatus = await db.ChannelListingProfiles.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ProductId == productId && x.ConnectionId == connectionId)
            .Select(x => x.ActualStatus)
            .FirstOrDefaultAsync(cancellationToken);
        return ProductListingHealth.CountsAsMissing(brokenHealth, productArchived: false, profileStatus);
    }

    // A draft is never sent to a marketplace (ProductDraftPolicy): no publication, product update or price/stock send.
    private Task<bool> IsDraftProductAsync(Guid tenantId, Guid productId, CancellationToken cancellationToken) =>
        EffectiveCatalog.Products(db).AnyAsync(x => x.TenantId == tenantId && x.Id == productId && x.Status == ProductStatus.Draft, cancellationToken);

    private static ServiceResult<T> DraftSendBlocked<T>() => ServiceResult<T>.Fail(ProductDraftPolicy.SendBlockedCode, ProductDraftPolicy.SendBlockedMessage, 422);

    // A Trendyol card imported from the unapproved list: an imported profile and a product link that is no approved
    // contentId (that list gives none; ProductUpdateComposer.ApprovedContentId).
    private async Task<bool> IsTrendyolUnapprovedImportAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken)
    {
        var platformCode = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId).Select(x => x.PlatformCode).SingleOrDefaultAsync(cancellationToken);
        if (platformCode != "TRENDYOL") return false;
        var linkId = await db.MarketplaceProductLinks.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ProductId == productId).Select(x => x.ExternalId).SingleOrDefaultAsync(cancellationToken);
        if (ProductUpdateComposer.ApprovedContentId(linkId) is not null) return false;
        var imported = await db.ChannelListingProfiles.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ProductId == productId && x.ConnectionId == connectionId && x.Source == ChannelListingProfileSource.MarketplaceImport, cancellationToken);
        if (imported && linkId is not null) return true;
        // A card whose variants Trendyol still reviews or refused (their listing APPROVAL_PENDING or REJECTED) is on its
        // unapproved list whoever sent it: a create would send the same barcodes again (owner, 15 Nov 2026: MZ056).
        var variantIds = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && x.ProductId == productId).Select(x => x.Id).ToArrayAsync(cancellationToken);
        return (await ProductUpdateComposer.HeldVariantIdsAsync(db, tenantId, connectionId, variantIds, cancellationToken)).Length > 0;
    }

    // The marketplaces where one product carries a model family's every colour card (one request sends them all).
    private static bool SendsModelFamily(string platformCode) => platformCode is "PTTAVM" or "SHOPIFY";

    public async Task<ServiceResult<Guid>> EnqueuePublicationAsync(Guid tenantId, Guid productId, Guid connectionId, string idempotencyKey, string correlationId, CancellationToken cancellationToken) =>
        JobIdOf(await EnqueuePublicationAsync(tenantId, productId, connectionId, idempotencyKey, correlationId, shopifyUpdateOnly: false, cancellationToken));

    public Task<ServiceResult<PublicationEnqueued>> EnqueuePublicationWithSkippedAsync(Guid tenantId, Guid productId, Guid connectionId, string idempotencyKey, string correlationId, CancellationToken cancellationToken) =>
        EnqueuePublicationAsync(tenantId, productId, connectionId, idempotencyKey, correlationId, shopifyUpdateOnly: false, cancellationToken);

    private static ServiceResult<Guid> JobIdOf(ServiceResult<PublicationEnqueued> result) =>
        result.Succeeded ? ServiceResult<Guid>.Ok(result.Value!.JobId) : ServiceResult<Guid>.Fail(result.Error!.Code, result.Error.Message, result.Error.Status, result.Error.FieldErrors);

    internal const string ShopifyMatchedOutsidePanelMessage = "Bu renk kartı Shopify'da panelden açılmamış bir ürüne eşleşmiş; eksik varyantlar o ürüne panelden eklenemez (yanına ikinci bir ürün açılırdı), gönderim yapılmadı. Eksik varyantları Shopify yönetim panelinden ürüne ekleyin.";

    // The card has a variant Shopify knows (a link not broken) but none the panel's own send put live there.
    private async Task<bool> ShopifyCardMatchedOutsidePanelAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken)
    {
        var variantIds = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && x.ProductId == productId && x.Status != ProductStatus.Archived).Select(x => x.Id).ToListAsync(cancellationToken);
        var matched = await db.MarketplaceVariantLinks.AsNoTracking().AnyAsync(link => link.TenantId == tenantId && link.ConnectionId == connectionId && variantIds.Contains(link.VariantId)
            && link.HealthStatus != MarketplaceVariantLinkHealth.NotFound && link.HealthStatus != MarketplaceVariantLinkHealth.Rejected, cancellationToken);
        if (!matched) return false;
        var publishedHere = await (from listing in db.ChannelListingVariants.AsNoTracking()
                                   join profile in db.ChannelListingProfiles.AsNoTracking() on new { listing.TenantId, Id = listing.ProfileId } equals new { profile.TenantId, profile.Id }
                                   where listing.TenantId == tenantId && profile.ConnectionId == connectionId && profile.ProductId == productId && listing.ActualStatus == "LIVE"
                                   select listing.Id).AnyAsync(cancellationToken);
        return !publishedHere;
    }

    // shopifyUpdateOnly: "Platformlarda Güncelle" on Shopify, the same productSet marked so it only writes a product that is
    // already there (ShopifyHttpClient.UpdateOnlyKey).
    private async Task<ServiceResult<PublicationEnqueued>> EnqueuePublicationAsync(Guid tenantId, Guid productId, Guid connectionId, string idempotencyKey, string correlationId, bool shopifyUpdateOnly, CancellationToken cancellationToken)
    {
        if (await IsDraftProductAsync(tenantId, productId, cancellationToken)) return DraftSendBlocked<PublicationEnqueued>();
        // A card whose approval check still follows accepted variants is not sent again meanwhile: a send of its other
        // variants takes them out of that check, which then stops as superseded and leaves the accepted ones unfollowed
        // (review of 2 Dec 2026). PTT AVM is the exception: its send retires the waiting check and goes again whole.
        if (await ApprovalCheckHoldsCardAsync(tenantId, productId, connectionId, cancellationToken))
            return ServiceResult<PublicationEnqueued>.Fail(PublicationWriteInProgressCode, PublicationWriteInProgressMessage, 409);
        // A product Trendyol holds on its unapproved list (imported from it, waiting or rejected) is already there: a
        // create would send the same barcodes again. Yayınla sends the whole card to unapproved-bulk-update instead,
        // which puts a rejected product back into review (owner, 14 Nov 2026; offline doc "Ürün Filtreleme - Onaysız
        // Ürün v2").
        if (!shopifyUpdateOnly && await IsTrendyolUnapprovedImportAsync(tenantId, productId, connectionId, cancellationToken))
        {
            var update = await EnqueueProductUpdateCoreAsync(tenantId, productId, connectionId, idempotencyKey, correlationId, cancellationToken, fields: null);
            return update.Succeeded
                ? ServiceResult<PublicationEnqueued>.Ok(new(update.Value, []))
                : ServiceResult<PublicationEnqueued>.Fail(update.Error!.Code, update.Error.Message, update.Error.Status, update.Error.FieldErrors);
        }
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId, cancellationToken);
        if (connection is null || connection.PlatformCode is not ("TRENDYOL" or "HEPSIBURADA" or "SHOPIFY" or "N11" or "PAZARAMA" or "PTTAVM") || !IntegrationRuntimePolicy.IsManualProductWriteReady(connection)) return ServiceResult<PublicationEnqueued>.Fail("ACTIVE_CONNECTION_REQUIRED", "Yayın için etkin bir mağaza bağlantısı gerekir; bağlantıyı Entegrasyonlar ekranından etkinleştirin.", 422);
        if (!IntegrationRuntimePolicy.IsSupportedEnvironment(connection)) return ServiceResult<PublicationEnqueued>.Fail("ENVIRONMENT_INVALID", "Yayın yalnız test ya da canlı mağaza bağlantısında yapılabilir.", 422);
        if (IntegrationRuntimePolicy.IsProduction(connection) && !WritesEnabled(connection.SettingsJson)) return ServiceResult<PublicationEnqueued>.Fail("EXTERNAL_WRITES_DISABLED", "Global veya connection dış yazma anahtarı kapalı.", 422);
        if (connection.PlatformCode == "SHOPIFY")
        {
            if (!WritesEnabled(connection.SettingsJson)) return ServiceResult<PublicationEnqueued>.Fail("EXTERNAL_WRITES_DISABLED", "Shopify ürün yayınlamak için global ve bağlantı dış yazma anahtarları açık olmalıdır.", 422);
            if (!await HasShopifyPublicationEvidenceAsync(connection, cancellationToken)) return ServiceResult<PublicationEnqueued>.Fail("SHOPIFY_PUBLICATION_SCOPES_REQUIRED", "Shopify ürün yayını için PRODUCT_WRITE, INVENTORY_WRITE, PUBLICATION_READ ve PUBLICATION_WRITE izinleri aynı bağlantı/ortamda doğrulanmalıdır.", 422);
        }
        if (connection.PlatformCode == "HEPSIBURADA")
        {
            if (!string.Equals(configuration["Hepsiburada:AuthenticationMode"], "BASIC", StringComparison.OrdinalIgnoreCase)) return ServiceResult<PublicationEnqueued>.Fail("HEPSIBURADA_AUTHENTICATION_UNVERIFIED", "Hepsiburada giriş bilgileri test hesabında doğrulanana kadar ürün yayını başlatılamaz.", 422);
            if (!await HasHepsiburadaPublicationEvidenceAsync(connection, cancellationToken)) return ServiceResult<PublicationEnqueued>.Fail("HEPSIBURADA_WRITE_CAPABILITY_EVIDENCE_REQUIRED", "Hepsiburada bağlantısında bu mağaza ve ortam için doğrulanmış fiyat ve stok yazma kanıtı yok; Entegrasyonlar'dan bağlantıyı test edin.", 422);
        }
        // n11 has no sandbox, so write evidence can only follow a first live write; the
        // global and connection write switches are the gate for product create.
        if (connection.PlatformCode == "N11" && !WritesEnabled(connection.SettingsJson)) return ServiceResult<PublicationEnqueued>.Fail("EXTERNAL_WRITES_DISABLED", "N11'de ürün açmak için global ve bağlantı dış yazma anahtarları açık olmalıdır.", 422);
        if (connection.PlatformCode == "PAZARAMA" && !WritesEnabled(connection.SettingsJson)) return ServiceResult<PublicationEnqueued>.Fail("EXTERNAL_WRITES_DISABLED", "Pazarama'da ürün açmak için global ve bağlantı dış yazma anahtarları açık olmalıdır.", 422);
        if (connection.PlatformCode == "PTTAVM" && !WritesEnabled(connection.SettingsJson)) return ServiceResult<PublicationEnqueued>.Fail("EXTERNAL_WRITES_DISABLED", "PttAVM'ye ürün göndermek için global ve bağlantı dış yazma anahtarları açık olmalıdır.", 422);
        if (connection.PlatformCode == "PTTAVM" && PttAvmManualWritePolicy.Decide(masterWritesEnabled: true, await db.ConnectionSyncPolicies.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == MarketplaceExternalWritePolicies.Manual)
                .Select(x => (bool?)x.Enabled)
                .SingleOrDefaultAsync(cancellationToken)) != PttAvmManualWriteDecision.Allowed)
            return ServiceResult<PublicationEnqueued>.Fail(PttAvmManualWritePolicy.DisabledCode, PttAvmManualWritePolicy.DisabledMessage, 422);
        // A Shopify product the panel did not open (matched by an import) has another handle: the family's productSet
        // would open a second product beside it instead of adding the missing variants to it.
        if (connection.PlatformCode == "SHOPIFY" && !shopifyUpdateOnly && await ShopifyCardMatchedOutsidePanelAsync(tenantId, productId, connectionId, cancellationToken))
            return ServiceResult<PublicationEnqueued>.Fail("SHOPIFY_PRODUCT_NOT_PANEL_OWNED", ShopifyMatchedOutsidePanelMessage, 409);
        // Yayınla sends a matched card's variants not on the marketplace yet (PublicationUnsentVariants); n11 keeps its own
        // rule, and PTT AVM and Shopify send the whole family, their adapters adding only what the product lacks.
        var draftResult = connection.PlatformCode == "SHOPIFY"
            ? await new ShopifyProductPublicationComposer(db, configuration).BuildAsync(tenantId, productId, connectionId, cancellationToken)
            : await new ProductPublicationComposer(db, configuration).BuildAsync(tenantId, productId, connectionId, cancellationToken, onlyUnsentVariants: true);
        if (!draftResult.Succeeded) return ServiceResult<PublicationEnqueued>.Fail(draftResult.Error!.Code, draftResult.Error.Message, draftResult.Error.Status, draftResult.Error.FieldErrors);
        var draft = draftResult.Value!;
        if (shopifyUpdateOnly) draft = draft with { PayloadJson = ShopifyHttpClient.MarkUpdateOnly(draft.PayloadJson) };
        var dedup = $"product-create:{connectionId:N}:{productId:N}:{draft.PayloadHash}";
        var existing = await db.IntegrationJobs.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.JobType == MarketplaceJobTypes.ProductCreate && x.JobDedupKey == dedup, cancellationToken);
        // A PTT AVM family send that finished may still not have done what it should (PTT AVM ignored the variants of an
        // earlier request): a resend goes out again. The adapter reads PTT AVM first and adds only the variants it lacks,
        // and sends nothing when it holds them all.
        var isPttAvm = connection.PlatformCode == "PTTAVM";
        // A card whose variant the marketplace no longer knows goes again even when its payload did not change: the
        // earlier send succeeded, but what it created is gone.
        if (existing is not null && await ReuseOrRetirePublicationJobAsync(existing, dedup, reuseSucceeded: !isPttAvm && !await HasMissingVariantAsync(tenantId, productId, connectionId, cancellationToken), cancellationToken))
        {
            await transaction.CommitAsync(cancellationToken);
            return ServiceResult<PublicationEnqueued>.Ok(new(existing.Id, draft.SkippedVariants));
        }
        // Another send of the card (a create with an older payload, an update or an archive) still running would answer for
        // the same barcodes: a second create is not queued beside it (scan 2 Dec 2026, UK-1; Durumu Yenile's rule).
        if (await HasRunningProductWriteAsync(tenantId, productId, connectionId, cancellationToken))
            return ServiceResult<PublicationEnqueued>.Fail(PublicationWriteInProgressCode, PublicationWriteInProgressMessage, 409);

        var profile = await db.ChannelListingProfiles.SingleAsync(x => x.TenantId == tenantId && x.Id == draft.ProfileId && x.ConnectionId == connectionId, cancellationToken);
        if (isPttAvm) await RetireWaitingApprovalChecksAsync(tenantId, connectionId, profile.Id, cancellationToken);
        profile.ExternalCategoryId = draft.ExternalCategoryId;
        profile.ExternalBrandId = draft.ExternalBrandId;
        profile.DesiredStatus = "LIVE";
        profile.ActualStatus = "QUEUED";
        // A send that only adds barcodes to a card Trendyol split into colour contents keeps that mark, so a later update
        // still writes the card content by content.
        if (!draft.AddsToListing) profile.LastRejectionCode = null;
        profile.BumpVersion();

        foreach (var variant in draft.Variants)
        {
            var listing = await db.ChannelListingVariants.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ProfileId == profile.Id && x.VariantId == variant.VariantId, cancellationToken);
            if (listing is null)
            {
                listing = new ChannelListingVariant { Id = Guid.CreateVersion7(), TenantId = tenantId, ProfileId = profile.Id, VariantId = variant.VariantId, DesiredStatus = "LIVE", ActualStatus = "QUEUED" };
                db.ChannelListingVariants.Add(listing);
            }
            listing.ExternalSku = variant.Sku;
            listing.ExternalBarcode = string.IsNullOrWhiteSpace(variant.Barcode) ? null : variant.Barcode;
            listing.DesiredStatus = "LIVE";
            listing.ActualStatus = "QUEUED";
            listing.RejectionCode = null;

            var state = await db.MarketplaceListingStates.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.VariantId == variant.VariantId, cancellationToken);
            if (state is null)
            {
                state = new MarketplaceListingState { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, VariantId = variant.VariantId, DesiredStatus = "LIVE", ActualStatus = "QUEUED", Version = 1 };
                db.MarketplaceListingStates.Add(state);
            }
            else state.BumpVersion();
            state.DesiredStatus = "LIVE";
            state.ActualStatus = "QUEUED";
            state.LastRejectionCode = null;
            state.PayloadHash = draft.PayloadHash;
        }

        var jobId = Guid.CreateVersion7();
        var now = timeProvider.GetUtcNow();
        var payload = JsonSerializer.Serialize(new ProductPublicationJobPayload(jobId, productId, profile.Id, "SUBMIT", draft.PayloadHash, draft.PayloadJson, null, null));
        Jobs.JobEnqueuer.Add(db, new IntegrationJobRequest(tenantId, connectionId, MarketplaceJobTypes.ProductCreate, payload, dedup, correlationId, now)
        {
            Id = jobId,
            EffectIdempotencyKey = $"{dedup}:{NormalizeKey(idempotencyKey)}",
            Priority = JobPriorityPolicy.For(MarketplaceJobTypes.ProductCreate, userInitiated: true),
            TriggerType = "user",
            MaxAttempts = 10,
            CreatedAt = timeProvider.GetUtcNow()
        });
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return ServiceResult<PublicationEnqueued>.Ok(new(jobId, draft.SkippedVariants));
        }
        catch (DbUpdateException)
        {
            await transaction.RollbackAsync(cancellationToken);
            db.ChangeTracker.Clear(); db.ForgetGivenModelFields();
            var concurrent = await db.IntegrationJobs.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.JobType == MarketplaceJobTypes.ProductCreate && x.JobDedupKey == dedup, cancellationToken);
            if (concurrent is not null) return ServiceResult<PublicationEnqueued>.Ok(new(concurrent.Id, draft.SkippedVariants));
            throw;
        }
    }

    // A product matched to a marketplace listing gets its listing profile only from a product sync that reads the
    // products' information (ImportedListingProfiles); the update never makes one (owner decision 6 Nov 2026), and a card
    // without one is refused with what to run (ImportedListingProfiles.MissingPublicationMessage). On such a profile the
    // card's values go: a field the update sends that the card lacks stops it here, before anything is queued, and the
    // notices say where the card's value went in place of the profile's.
    public async Task<ServiceResult<ProductUpdateQueued>> EnqueueProductUpdateWithNoticesAsync(Guid tenantId, Guid productId, Guid connectionId, string idempotencyKey, string correlationId, CancellationToken cancellationToken, IReadOnlyCollection<string>? fields = null, Guid? sendGroupId = null)
    {
        var card = await ImportedProfileCardAsync(tenantId, productId, connectionId, cancellationToken);
        if (card is not null && ImportedProfileCardFallbacks.EmptyCardField(card.PlatformCode, card.PlatformName, card.ShortLabel, card.Source, card.ProfileDeliveryDays, card.CardDeliveryDays, fields) is { } empty)
            return ServiceResult<ProductUpdateQueued>.Fail(ImportedProfileCardFallbacks.EmptyCardFieldCode, empty, 422, new Dictionary<string, string[]> { ["deliveryDays"] = [empty] });
        // The variants the update left out (a Hepsiburada variant not on Hepsiburada yet), named back to the panel.
        var skipped = new List<ProductUpdateSkippedVariant>();
        var queued = await EnqueueProductUpdateCoreAsync(tenantId, productId, connectionId, idempotencyKey, correlationId, cancellationToken, fields, sendGroupId, skipped);
        if (!queued.Succeeded) return ServiceResult<ProductUpdateQueued>.Fail(queued.Error!.Code, queued.Error.Message, queued.Error.Status, queued.Error.FieldErrors);
        var notices = card is null ? [] : ImportedProfileCardFallbacks.Notices(card.PlatformCode, card.PlatformName, card.LongLabel, card.Source, card.ProfileDeliveryDays, card.ProfileWarranty, card.CardDeliveryDays, card.CardWarrantyMonths, fields);
        return ServiceResult<ProductUpdateQueued>.Ok(new(queued.Value, notices, skipped));
    }

    private sealed record ImportedProfileCard(string PlatformCode, string PlatformName, string ShortLabel, string LongLabel, string? Source, int? ProfileDeliveryDays, string? ProfileWarranty, int? CardDeliveryDays, int? CardWarrantyMonths);

    // The card and its marketplace-import profile, or null when the profile is the panel's own (or there is none).
    private async Task<ImportedProfileCard?> ImportedProfileCardAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken)
    {
        var profile = await db.ChannelListingProfiles.AsNoTracking().Where(x => x.TenantId == tenantId && x.ProductId == productId && x.ConnectionId == connectionId)
            .Select(x => new { x.Source, x.DeliveryTimeDays, x.Warranty }).SingleOrDefaultAsync(cancellationToken);
        if (profile?.Source != ChannelListingProfileSource.MarketplaceImport) return null;
        var product = await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && x.Id == productId).Select(x => new { x.Title, x.DeliveryDays, x.WarrantyMonths }).SingleOrDefaultAsync(cancellationToken);
        var platformCode = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId).Select(x => x.PlatformCode).SingleOrDefaultAsync(cancellationToken);
        if (product is null || platformCode is null) return null;
        var modelCode = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && x.ProductId == productId && x.ModelCode != null).OrderBy(x => x.SortOrder).Select(x => x.ModelCode).FirstOrDefaultAsync(cancellationToken);
        var title = product.Title.Trim();
        var shortLabel = string.IsNullOrWhiteSpace(modelCode) ? title : modelCode.Trim();
        var longLabel = string.IsNullOrWhiteSpace(modelCode) ? title : $"{modelCode.Trim()} ({title})";
        return new(platformCode, ListingVerificationPolicy.PlatformName(platformCode), shortLabel, longLabel, profile.Source, profile.DeliveryTimeDays, profile.Warranty, product.DeliveryDays, product.WarrantyMonths);
    }

    // skipped, when given, receives the variants the update leaves out (ProductUpdateDraft.SkippedVariants).
    private async Task<ServiceResult<Guid>> EnqueueProductUpdateCoreAsync(Guid tenantId, Guid productId, Guid connectionId, string idempotencyKey, string correlationId, CancellationToken cancellationToken, IReadOnlyCollection<string>? fields, Guid? sendGroupId = null, List<ProductUpdateSkippedVariant>? skipped = null)
    {
        // Shopify takes the product whole (ShopifyProductPublicationComposer): an update is the publication's productSet again
        // under the handle the panel gave the product, which Shopify applies to that product in place. The picked fields do
        // not narrow it (price and stock ride along), and the send never creates a product.
        if (await IsDraftProductAsync(tenantId, productId, cancellationToken)) return DraftSendBlocked<Guid>();
        var platformCode = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId).Select(x => x.PlatformCode).SingleOrDefaultAsync(cancellationToken);
        if (platformCode == "SHOPIFY") return JobIdOf(await EnqueuePublicationAsync(tenantId, productId, connectionId, idempotencyKey, correlationId, shopifyUpdateOnly: true, cancellationToken));
        if (platformCode == "PTTAVM") return await EnqueuePttAvmProductUpdateAsync(tenantId, productId, connectionId, idempotencyKey, correlationId, fields, cancellationToken);
        var sections = ProductUpdateFields.Sections(fields);
        if (!sections.Succeeded) return ServiceResult<Guid>.Fail(sections.Error!.Code, sections.Error.Message, sections.Error.Status);
        // Pazarama takes the VAT rate alone (no content update API): a pick without it has nothing to send there.
        if (platformCode == "PAZARAMA" && fields is not null && !fields.Any(field => string.Equals(field?.Trim(), ProductUpdateFields.VatRate, StringComparison.OrdinalIgnoreCase)))
            return ServiceResult<Guid>.Fail("PRODUCT_UPDATE_FIELDS_UNSUPPORTED", "Pazarama'ya API ile yalnız KDV oranı güncellenebilir.", 422);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId, cancellationToken);
        if (connection is null || connection.PlatformCode is not ("TRENDYOL" or "HEPSIBURADA" or "PAZARAMA" or "N11") || !IntegrationRuntimePolicy.IsManualProductWriteReady(connection)) return ServiceResult<Guid>.Fail("ACTIVE_CONNECTION_REQUIRED", "Güncelleme için etkin bir mağaza bağlantısı gerekir; bağlantıyı Entegrasyonlar ekranından etkinleştirin.", 422);
        if (!IntegrationRuntimePolicy.IsSupportedEnvironment(connection)) return ServiceResult<Guid>.Fail("ENVIRONMENT_INVALID", "Güncelleme yalnız test ya da canlı mağaza bağlantısında yapılabilir.", 422);
        // Pazarama writes need both write switches in any environment, as its product create does.
        if ((IntegrationRuntimePolicy.IsProduction(connection) || connection.PlatformCode == "PAZARAMA") && !WritesEnabled(connection.SettingsJson)) return ServiceResult<Guid>.Fail("EXTERNAL_WRITES_DISABLED", "Global veya connection dış yazma anahtarı kapalı.", 422);
        // n11 has no sandbox: the global and connection write switches are the gate, as for an n11 product create. Its
        // update takes the picked fields one by one (N11ProductUpdateComposer), not the Trendyol request sections.
        if (connection.PlatformCode == "N11" && !WritesEnabled(connection.SettingsJson)) return ServiceResult<Guid>.Fail("EXTERNAL_WRITES_DISABLED", "N11'de ürün güncellemek için global ve bağlantı dış yazma anahtarları açık olmalıdır.", 422);
        var build = connection.PlatformCode == "N11"
            ? await new N11ProductUpdateComposer(db, configuration).BuildAsync(tenantId, productId, connectionId, fields, cancellationToken)
            : await new ProductUpdateComposer(db, configuration).BuildAsync(tenantId, productId, connectionId, cancellationToken, sections.Value);
        if (!build.Succeeded) return ServiceResult<Guid>.Fail(build.Error!.Code, build.Error.Message, build.Error.Status, build.Error.FieldErrors);
        var draft = build.Value!;
        if (draft.SkippedVariants is { } leftOut) skipped?.AddRange(leftOut);
        var dedup = $"product-update:{connectionId:N}:{productId:N}:{draft.Publication.PayloadHash}";
        var existing = await db.IntegrationJobs.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.JobType == MarketplaceJobTypes.ProductUpdate && x.JobDedupKey == dedup, cancellationToken);
        if (existing is not null && await ReuseOrRetirePublicationJobAsync(existing, dedup, reuseSucceeded: false, cancellationToken)) { await transaction.CommitAsync(cancellationToken); return ServiceResult<Guid>.Ok(existing.Id); }

        var profile = await db.ChannelListingProfiles.SingleAsync(x => x.TenantId == tenantId && x.Id == draft.ProfileId, cancellationToken);
        profile.DesiredStatus = "LIVE"; profile.ActualStatus = "UPDATE_QUEUED"; profile.LastRejectionCode = null; profile.BumpVersion();
        // Only the variants the update sends take its hash; a variant it leaves out keeps its own state (and hash).
        var states = await db.MarketplaceListingStates.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && draft.Variants.Select(v => v.VariantId).Contains(x.VariantId)).ToListAsync(cancellationToken);
        foreach (var state in states) { state.DesiredStatus = "LIVE"; state.PayloadHash = draft.Publication.PayloadHash; state.BumpVersion(); }

        var jobId = Guid.CreateVersion7();
        var now = timeProvider.GetUtcNow();
        var phase = draft.Publication.Mode == "APPROVED" ? "SUBMIT_CONTENT" : "SUBMIT_UNAPPROVED";
        // Trendyol sends the cards of one send together (TrendyolUpdateGroups); other marketplaces keep one request a card.
        var group = connection.PlatformCode == "TRENDYOL" && sendGroupId is { } groupId && groupId != Guid.Empty ? groupId : (Guid?)null;
        var payload = JsonSerializer.Serialize(new ProductUpdateJobPayload(jobId, productId, profile.Id, phase, draft.Publication.Mode, draft.Publication.PayloadHash, draft.Publication.UnapprovedPayloadJson, draft.Publication.ApprovedContentPayloadJson, draft.Publication.ApprovedVariantPayloadJson, draft.Publication.ApprovedDeliveryPayloadJson, null, null, SendGroupId: group, NotSentVariantIds: draft.SkippedVariantIds is { Count: > 0 } ? draft.SkippedVariantIds : null));
        Jobs.JobEnqueuer.Add(db, new IntegrationJobRequest(tenantId, connectionId, MarketplaceJobTypes.ProductUpdate, payload, dedup, correlationId, now) { Id = jobId, EffectIdempotencyKey = $"{dedup}:{NormalizeKey(idempotencyKey)}", Priority = JobPriorityPolicy.For(MarketplaceJobTypes.ProductUpdate, userInitiated: true), TriggerType = "user", MaxAttempts = 12, CreatedAt = now });
        return await SavePublicationJobAsync(transaction, tenantId, MarketplaceJobTypes.ProductUpdate, dedup, jobId, cancellationToken);
    }

    // Pazarama: close (or reopen) mapped products for sale by barcode. There is no listing profile behind a
    // mapped product, so the job carries the barcodes itself; the connection write switch is the gate.
    public async Task<ServiceResult<Guid>> EnqueuePazaramaSaleStatusAsync(Guid tenantId, Guid connectionId, IReadOnlyList<string> barcodes, bool close, string idempotencyKey, string correlationId, CancellationToken cancellationToken)
    {
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId && x.PlatformCode == "PAZARAMA", cancellationToken);
        if (connection is null || !IntegrationRuntimePolicy.IsManualProductWriteReady(connection)) return ServiceResult<Guid>.Fail("ACTIVE_CONNECTION_REQUIRED", "Satışa açma/kapatma için aktif veya doğrulanmış bir Pazarama bağlantısı gerekir.", 422);
        if (!WritesEnabled(connection.SettingsJson)) return ServiceResult<Guid>.Fail("EXTERNAL_WRITES_DISABLED", "Global veya connection dış yazma anahtarı kapalı.", 422);
        var normalized = barcodes.Select(x => x?.Trim() ?? "").Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.Ordinal).ToList();
        if (normalized.Count is < 1 or > 100) return ServiceResult<Guid>.Fail("VALIDATION_FAILED", "Bir istekte 1-100 barkod gönderilebilir.", 422);
        // K28: the stored barcode may differ in case from the one sent; compare upper-cased on both sides.
        var upperBarcodes = normalized.Select(code => code.ToUpperInvariant()).ToArray();
        var linked = await db.MarketplaceVariantLinks.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && upperBarcodes.Contains(x.ExternalId.Trim().ToUpper())).Select(x => x.ExternalId).ToListAsync(cancellationToken);
        var unknown = normalized.Where(code => !linked.Any(external => string.Equals(external.Trim(), code, StringComparison.OrdinalIgnoreCase))).ToList();
        if (unknown.Count > 0) return ServiceResult<Guid>.Fail("PAZARAMA_BARCODE_NOT_LINKED", $"Şu barkodlar panelde bir varyanta bağlı değil: {string.Join(", ", unknown.Take(5))}{(unknown.Count > 5 ? " …" : "")}. Önce Pazarama ürün eşleştirmesini çalıştırın.", 404);

        var dedup = $"pazarama-sale:{connectionId:N}:{close}:{Hash(string.Join('|', normalized))}";
        // K1: the job is saved under "{dedup}:{jobId}", so an open one is found by that prefix.
        var openPrefix = dedup + ":";
        var existing = await db.IntegrationJobs.AsNoTracking().FirstOrDefaultAsync(x => x.TenantId == tenantId && x.JobType == MarketplaceJobTypes.ProductArchive && x.JobDedupKey.StartsWith(openPrefix) && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled), cancellationToken);
        if (existing is not null) return ServiceResult<Guid>.Ok(existing.Id);
        var jobId = Guid.CreateVersion7(); var now = timeProvider.GetUtcNow();
        var payload = JsonSerializer.Serialize(new PazaramaSaleStatusJobPayload(jobId, normalized, close, now));
        Jobs.JobEnqueuer.Add(db, new IntegrationJobRequest(tenantId, connectionId, MarketplaceJobTypes.ProductArchive, payload, dedup + ":" + jobId.ToString("N"), correlationId, now) { Id = jobId, EffectIdempotencyKey = $"{dedup}:{NormalizeKey(idempotencyKey)}", Priority = JobPriorityPolicy.For(MarketplaceJobTypes.ProductArchive, userInitiated: true), TriggerType = "user", MaxAttempts = 3, CreatedAt = now });
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<Guid>.Ok(jobId);
    }

    public async Task<ServiceResult<Guid>> RequestPublicationStatusRefreshAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken)
    {
        var result = await RequestCardPublicationStatusRefreshAsync(tenantId, productId, connectionId, cancellationToken);
        if (!result.Succeeded) return result;
        // Shopify, n11, Pazarama (one groupCode) and PTT AVM (one product under the parent barcode) hold a model family's
        // colour cards in one marketplace product, so one refresh reads all the cards: each sibling with a publication on
        // this connection gets its own read-only check (one that cannot is skipped).
        var platformCode = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId).Select(x => x.PlatformCode).SingleAsync(cancellationToken);
        if (platformCode is not ("SHOPIFY" or "N11" or "PAZARAMA" or "PTTAVM")) return result;
        var product = await EffectiveCatalog.Products(db).SingleAsync(x => x.TenantId == tenantId && x.Id == productId, cancellationToken);
        var familyIds = await ProductFamilyProductIdsAsync(tenantId, product, cancellationToken);
        // On PTT AVM a card the family's send carried may have no listing profile at all: it is taken into that send.
        var siblings = platformCode == "PTTAVM" ? familyIds.Where(id => id != productId).ToList() : await db.ChannelListingProfiles.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && familyIds.Contains(x.ProductId) && x.ProductId != productId)
            .Select(x => x.ProductId)
            .ToListAsync(cancellationToken);
        foreach (var siblingId in siblings)
        {
            db.ChangeTracker.Clear(); db.ForgetGivenModelFields();
            await RequestCardPublicationStatusRefreshAsync(tenantId, siblingId, connectionId, cancellationToken);
        }
        return result;
    }

    private async Task<ServiceResult<Guid>> RequestCardPublicationStatusRefreshAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId, cancellationToken);
        // Trendyol, Hepsiburada, Shopify, n11, Pazarama and PTT AVM read the publication state back; Hepsiburada by the
        // tracking id of its last import, Shopify and n11 by each variant's stock code, Trendyol, Pazarama and PTT AVM by
        // barcode. A refusal names the store and why it was refused (PublicationStatusRefreshPolicy).
        var refusal = PublicationStatusRefreshPolicy.Refusal(connection);
        if (connection is null || refusal is not null)
            return ServiceResult<Guid>.Fail("ACTIVE_CONNECTION_REQUIRED", refusal ?? "Bağlantı bulunamadı; yayın durumu sorgulanamadı.", 422);
        var platformName = PublicationStatusRefreshPolicy.PlatformName(connection.PlatformCode);
        if (connection.PlatformCode == "PTTAVM" && await AdoptPttAvmFamilySendAsync(tenantId, productId, connectionId, cancellationToken) is { } adoptionRefusal)
            return adoptionRefusal;

        var profile = await db.ChannelListingProfiles.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ProductId == productId && x.ConnectionId == connectionId, cancellationToken);
        if (profile is null || !await db.Products.AnyAsync(x => x.TenantId == tenantId && x.Id == productId, cancellationToken))
            return ServiceResult<Guid>.Fail("PUBLICATION_PROFILE_REQUIRED", "Bu ürün ve mağaza için önce bir yayın işi başlatılmalıdır.", 404);

        var listingVariants = await db.ChannelListingVariants.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ProfileId == profile.Id)
            .Select(x => x.VariantId)
            .ToListAsync(cancellationToken);
        if (listingVariants.Count == 0)
            return ServiceResult<Guid>.Fail("PUBLICATION_STATE_REQUIRED", $"Güncellenecek {platformName} yayın kaydı bulunamadı.", 409);

        var states = await db.MarketplaceListingStates
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && listingVariants.Contains(x.VariantId))
            .ToListAsync(cancellationToken);
        // A variant live from an earlier publication keeps that payload's hash when only refused siblings were sent again;
        // the check follows the newer payload the other variants carry.
        var pendingStates = states.Where(x => !string.Equals(x.ActualStatus, "LIVE", StringComparison.Ordinal)).ToList();
        var payloadHashes = (pendingStates.Count > 0 ? pendingStates : states).Select(x => x.PayloadHash).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).ToArray();
        if (states.Count != listingVariants.Count || payloadHashes.Length != 1)
            return ServiceResult<Guid>.Fail("PUBLICATION_STATE_REQUIRED", $"Yayın durumu eşitlenemedi; önce ürünü {platformName} pazaryerine gönderin.", 409);

        var productJobs = await db.IntegrationJobs.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId
            && (x.JobType == MarketplaceJobTypes.ProductCreate || x.JobType == MarketplaceJobTypes.ProductUpdate || x.JobType == MarketplaceJobTypes.ProductArchive)
            && (x.JobDedupKey.StartsWith($"product-create:{connectionId:N}:{productId:N}:")
                || x.JobDedupKey.StartsWith($"product-update:{connectionId:N}:{productId:N}:")
                || x.JobDedupKey.StartsWith($"product-archive:{connectionId:N}:{productId:N}:")))
            .ToListAsync(cancellationToken);
        if (productJobs.Any(x => x.Status is JobStatus.Pending or JobStatus.Leased or JobStatus.RetryScheduled))
            return ServiceResult<Guid>.Fail("PUBLICATION_WRITE_IN_PROGRESS", "Ürün için devam eden bir yayın veya güncelleme var. İşlem tamamlandıktan sonra durumu yenileyin.", 409);

        // Hepsiburada answers the state of a product import by its tracking id, kept on the last create or update job.
        string? trackingId = null;
        if (connection.PlatformCode == "HEPSIBURADA")
        {
            trackingId = productJobs.OrderByDescending(x => x.CreatedAt).Select(x => ExternalOperationIdOf(x.PayloadJson)).FirstOrDefault(id => !string.IsNullOrWhiteSpace(id));
            if (trackingId is null)
                return ServiceResult<Guid>.Fail("PUBLICATION_STATE_REQUIRED", "Hepsiburada takip kodu bulunamadı; ürünü Hepsiburada'ya yeniden gönderin.", 409);
        }

        var payloadHash = payloadHashes[0]!;
        var approvalDedup = $"product-approval:{connectionId:N}:{profile.Id:N}:{payloadHash}";
        var manualPrefix = $"{approvalDedup}:manual-v";
        var approvalJobs = await db.IntegrationJobs.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId
            && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile
            && (x.JobDedupKey == approvalDedup || x.JobDedupKey.StartsWith(manualPrefix)))
            .OrderByDescending(x => x.CreatedAt)
            .ToListAsync(cancellationToken);
        var leased = approvalJobs.FirstOrDefault(x => x.Status == JobStatus.Leased);
        if (leased is not null)
        {
            await transaction.CommitAsync(cancellationToken);
            return ServiceResult<Guid>.Ok(leased.Id);
        }
        var existing = approvalJobs.FirstOrDefault();
        if (existing?.Status is JobStatus.Pending or JobStatus.RetryScheduled)
        {
            Jobs.JobStateMachine.Requeue(db, existing, timeProvider.GetUtcNow(), Jobs.JobEvent.Publish);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return ServiceResult<Guid>.Ok(existing.Id);
            }
            catch (DbUpdateConcurrencyException)
            {
                await transaction.RollbackAsync(cancellationToken);
                db.ChangeTracker.Clear(); db.ForgetGivenModelFields();
                return ServiceResult<Guid>.Fail("PUBLICATION_REFRESH_CONFLICT", "Yayın durumu aynı anda güncellendi. Biraz sonra yeniden deneyin.", 409);
            }
        }

        var now = timeProvider.GetUtcNow();
        profile.BumpVersion();
        var jobId = Guid.CreateVersion7();
        var dedup = existing is null ? approvalDedup : $"{manualPrefix}{profile.Version}";
        var payload = JsonSerializer.Serialize(new ProductApprovalReconciliationJobPayload(jobId, productId, profile.Id, payloadHash, now, now.AddDays(7), trackingId));
        Jobs.JobEnqueuer.Add(db, new IntegrationJobRequest(tenantId, connectionId, MarketplaceJobTypes.ProductApprovalReconcile, payload, dedup, $"publication-status:{productId:N}", now)
        {
            Id = jobId,
            Priority = JobPriorityPolicy.For(MarketplaceJobTypes.ProductApprovalReconcile, userInitiated: true),
            TriggerType = "user",
            MaxAttempts = (7 * 24 * 12) + 1,
            CreatedAt = now
        });
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return ServiceResult<Guid>.Ok(jobId);
        }
        catch (DbUpdateConcurrencyException)
        {
            await transaction.RollbackAsync(cancellationToken);
            db.ChangeTracker.Clear(); db.ForgetGivenModelFields();
            return ServiceResult<Guid>.Fail("PUBLICATION_REFRESH_CONFLICT", "Yayın durumu aynı anda güncellendi. Biraz sonra yeniden deneyin.", 409);
        }
        catch (DbUpdateException)
        {
            await transaction.RollbackAsync(cancellationToken);
            db.ChangeTracker.Clear(); db.ForgetGivenModelFields();
            return ServiceResult<Guid>.Fail("PUBLICATION_REFRESH_CONFLICT", "Yayın durumu aynı anda yenilendi. Sayfayı yenileyip tekrar deneyin.", 409);
        }
    }

    // A PTT AVM colour card without a publication of its own (no listing variant on this connection) whose variants
    // the family's latest send carried and finished (PttAvmFamilySend.Carrying) is taken into that send, as the job of
    // its own would have followed it: profile, listing variants and listing states record the send (BATCH_SUBMITTED,
    // the send's payload hash), and the check the refresh then queues reads every variant's state from PTT AVM. Nothing
    // is assumed about PTT AVM: the card's state stays the send's until that check reads it. Any other card is left as
    // it is. Runs in the refresh's transaction; a refusal is returned while the family is being sent.
    private async Task<ServiceResult<Guid>?> AdoptPttAvmFamilySendAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken)
    {
        var product = await EffectiveCatalog.Products(db).SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == productId, cancellationToken);
        if (product is null || product.Status == ProductStatus.Archived) return null;
        var profile = await db.ChannelListingProfiles.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ProductId == productId && x.ConnectionId == connectionId, cancellationToken);
        if (profile is not null && await db.ChannelListingVariants.AnyAsync(x => x.TenantId == tenantId && x.ProfileId == profile.Id, cancellationToken)) return null;
        var variants = await db.ProductVariants.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ProductId == productId && x.Status != ProductStatus.Archived)
            .OrderBy(x => x.SortOrder).ThenBy(x => x.Id)
            .ToListAsync(cancellationToken);
        if (variants.Count == 0 || variants.Any(x => string.IsNullOrWhiteSpace(x.Barcode) || string.IsNullOrWhiteSpace(x.Sku))) return null;

        var familyKeys = (await ProductFamilyProductIdsAsync(tenantId, product, cancellationToken)).Select(id => id.ToString("N")).ToList();
        var prefix = $"product-create:{connectionId:N}:";
        var jobs = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.JobType == MarketplaceJobTypes.ProductCreate
                && x.JobDedupKey.StartsWith(prefix) && familyKeys.Contains(x.JobDedupKey.Substring(prefix.Length, 32)))
            .Select(x => new { x.Status, x.PayloadJson, x.CreatedAt })
            .ToListAsync(cancellationToken);
        if (jobs.Any(x => x.Status is JobStatus.Pending or JobStatus.Leased or JobStatus.RetryScheduled))
            return ServiceResult<Guid>.Fail("PUBLICATION_WRITE_IN_PROGRESS", "Model ailesi PttAVM'ye gönderiliyor. Gönderim tamamlandıktan sonra durumu yenileyin.", 409);
        var send = PttAvmFamilySend.Carrying(variants.Select(x => x.Barcode!.Trim()).ToList(), jobs.Select(x => (x.PayloadJson, x.Status == JobStatus.Succeeded, x.CreatedAt)));
        if (send is null) return null;

        if (profile is null)
        {
            profile = new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = tenantId, ProductId = productId, ConnectionId = connectionId, Enabled = true, DesiredStatus = "LIVE", ActualStatus = "BATCH_SUBMITTED", Version = 1 };
            db.ChannelListingProfiles.Add(profile);
        }
        else
        {
            profile.DesiredStatus = "LIVE";
            profile.ActualStatus = "BATCH_SUBMITTED";
            profile.LastRejectionCode = null;
            profile.BumpVersion();
        }
        var variantIds = variants.Select(x => x.Id).ToArray();
        var states = await db.MarketplaceListingStates.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && variantIds.Contains(x.VariantId)).ToDictionaryAsync(x => x.VariantId, cancellationToken);
        foreach (var variant in variants)
        {
            db.ChannelListingVariants.Add(new ChannelListingVariant { Id = Guid.CreateVersion7(), TenantId = tenantId, ProfileId = profile.Id, VariantId = variant.Id, ExternalSku = variant.Sku.Trim(), ExternalBarcode = variant.Barcode!.Trim(), DesiredStatus = "LIVE", ActualStatus = "BATCH_SUBMITTED" });
            if (!states.TryGetValue(variant.Id, out var state))
            {
                state = new MarketplaceListingState { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, VariantId = variant.Id, DesiredStatus = "LIVE", ActualStatus = "BATCH_SUBMITTED", Version = 1 };
                db.MarketplaceListingStates.Add(state);
            }
            else state.BumpVersion();
            state.DesiredStatus = "LIVE";
            state.ActualStatus = "BATCH_SUBMITTED";
            state.LastRejectionCode = null;
            state.PayloadHash = send.PayloadHash;
        }
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    public async Task<ServiceResult<PublicationStatusView>> GetPublicationStatusAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken)
    {
        if (!await EffectiveCatalog.Products(db).AnyAsync(x => x.TenantId == tenantId && x.Id == productId, cancellationToken) || !await db.PlatformConnections.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.Id == connectionId, cancellationToken)) return NotFound<PublicationStatusView>();
        var profile = await db.ChannelListingProfiles.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ProductId == productId && x.ConnectionId == connectionId, cancellationToken);
        IReadOnlyList<PublicationLineView> lines = profile is null ? Array.Empty<PublicationLineView>() : await (from listing in db.ChannelListingVariants.AsNoTracking()
                                                                                                                 join variant in db.ProductVariants.AsNoTracking() on new { listing.TenantId, listing.VariantId } equals new { variant.TenantId, VariantId = variant.Id }
                                                                                                                 where listing.TenantId == tenantId && listing.ProfileId == profile.Id
                                                                                                                 orderby variant.Sku
                                                                                                                 select new PublicationLineView(variant.Id, variant.Sku, variant.Barcode, listing.DesiredStatus, listing.ActualStatus, listing.RejectionCode)).ToListAsync(cancellationToken);
        var createPrefix = $"product-create:{connectionId:N}:{productId:N}:";
        var hasProfile = profile is not null;
        var approvalPrefix = hasProfile ? $"product-approval:{connectionId:N}:{profile!.Id:N}:" : "";
        var job = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && ((x.JobType == MarketplaceJobTypes.ProductCreate && x.JobDedupKey.StartsWith(createPrefix)) || (x.JobType == MarketplaceJobTypes.ProductUpdate && x.JobDedupKey.StartsWith($"product-update:{connectionId:N}:{productId:N}:")) || (x.JobType == MarketplaceJobTypes.ProductArchive && x.JobDedupKey.StartsWith($"product-archive:{connectionId:N}:{productId:N}:")) || (hasProfile && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile && x.JobDedupKey.StartsWith(approvalPrefix))))
            .OrderByDescending(x => x.CreatedAt).FirstOrDefaultAsync(cancellationToken);
        return ServiceResult<PublicationStatusView>.Ok(new(productId, connectionId, profile?.Id, profile?.DesiredStatus, profile?.ActualStatus, profile?.LastRejectionCode, job?.Id, job is null ? null : JobWire(job.Status), lines));
    }

    // The products list's rejection reason: the profile's last one, only while the card's status is a refusal.
    internal static string? PlatformRejectionReason(string? status, string? lastRejectionCode) =>
        status?.Trim().ToUpperInvariant() is "REJECTED" or "PARTIAL_REJECTED" && !string.IsNullOrWhiteSpace(lastRejectionCode)
            ? lastRejectionCode.Trim()
            : null;

    // A variant listing's rejection reason, only while the listing itself is refused.
    internal static string? VariantRejectionReason(string? listingStatus, string? rejectionCode) =>
        listingStatus?.Trim().ToUpperInvariant() == "REJECTED" && !string.IsNullOrWhiteSpace(rejectionCode) ? rejectionCode.Trim() : null;

    internal static bool IsPlatformUpdateInProgress(string? status) => ProductListingHealth.IsUpdateInFlight(status) || status?.Trim().ToUpperInvariant() is
        "QUEUED" or "UPDATE_QUEUED" or "BATCH_SUBMITTED" or "BATCH_IN_PROGRESS" or ProductBatchResultPolicy.ResultUnknownStatus or "CREATE_ACCEPTED" or "IMPORT_SUBMITTED" or "IMPORT_IN_PROGRESS" or "IMPORT_ACCEPTED" or "UPDATE_SUBMITTED" or "UPDATE_IN_PROGRESS" or
        "APPROVAL_PENDING" or "APPROVAL_PARTIAL_PENDING" or "ARCHIVE_QUEUED" or "ARCHIVE_BATCH_SUBMITTED" or "ARCHIVE_RECONCILING" or
        "UNARCHIVE_QUEUED";

    private bool WritesEnabled(string settingsJson)
    {
        if (!configuration.GetValue<bool>("FeatureFlags:ExternalWrites")) return false;
        return ConnectionSettings.ExternalWritesEnabled(settingsJson);
    }

    private static string? ExternalOperationIdOf(string payloadJson)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("ExternalOperationId", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    private async Task<bool> HasHepsiburadaPublicationEvidenceAsync(PlatformConnection connection, CancellationToken cancellationToken)
    {
        // A STAGE (SIT) connection does not require PRODUCT_WRITE: that evidence is produced by the SIT
        // product import itself. PRICE_WRITE/INVENTORY_WRITE stay required; PRODUCTION requires all three.
        var required = HepsiburadaStageCertificationPolicy.PublicationEvidenceCapabilities(connection);
        var capabilities = await db.PlatformCapabilities.AsNoTracking()
            .Where(x => x.TenantId == connection.TenantId && x.ConnectionId == connection.Id && required.Contains(x.Code))
            .ToListAsync(cancellationToken);
        return required.All(code => CapabilityEvidencePolicy.IsVerifiedWriteCapability(capabilities.SingleOrDefault(x => x.Code == code), connection, code));
    }

    private async Task<bool> HasShopifyPublicationEvidenceAsync(PlatformConnection connection, CancellationToken cancellationToken)
    {
        var required = new[]
        {
            MarketplaceCapabilities.ProductWrite,
            MarketplaceCapabilities.InventoryWrite,
            MarketplaceCapabilities.PublicationRead,
            MarketplaceCapabilities.PublicationWrite
        };
        var capabilities = await db.PlatformCapabilities.AsNoTracking()
            .Where(x => x.TenantId == connection.TenantId && x.ConnectionId == connection.Id && required.Contains(x.Code))
            .ToListAsync(cancellationToken);
        return required.All(code => CapabilityEvidencePolicy.IsVerifiedWriteCapability(capabilities.SingleOrDefault(x => x.Code == code), connection, code));
    }
    private static string NormalizeKey(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.Trim())));
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    // K6: a queued or running job with the same payload is reused. A finished one (blocked, cancelled, dead,
    // manual review, or a succeeded update/archive) gives up its dedup key ("...:retired:{id}") so the same
    // payload can be queued again; before, a Blocked or Cancelled create was returned forever and an update
    // or archive hit the unique (TenantId, JobType, JobDedupKey) index with a 500. A succeeded create is still
    // reused, so the same product payload is never submitted twice.
    private async Task<bool> ReuseOrRetirePublicationJobAsync(IntegrationJob job, string dedup, bool reuseSucceeded, CancellationToken cancellationToken)
    {
        if (job.Status is JobStatus.Pending or JobStatus.Leased or JobStatus.RetryScheduled || reuseSucceeded && job.Status == JobStatus.Succeeded) return true;
        var retiredKey = $"{dedup}:retired:{job.Id:N}";
        await db.IntegrationJobs
            .Where(x => x.TenantId == job.TenantId && x.Id == job.Id && x.JobDedupKey == dedup)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.JobDedupKey, retiredKey), cancellationToken);
        return false;
    }

    internal const string PublicationWriteInProgressCode = "PUBLICATION_WRITE_IN_PROGRESS";

    internal const string PublicationWriteInProgressMessage = "Ürün için devam eden bir yayın, güncelleme ya da onay kontrolü var. İş bitince yeniden deneyin ya da İşlem Takibi'nden işi iptal edin.";

    // The card's approval check on this connection still runs (PTT AVM excepted: a send there retires it).
    private async Task<bool> ApprovalCheckHoldsCardAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken)
    {
        var platformCode = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId).Select(x => x.PlatformCode).SingleOrDefaultAsync(cancellationToken);
        if (platformCode is null or "PTTAVM") return false;
        var profileId = await db.ChannelListingProfiles.AsNoTracking().Where(x => x.TenantId == tenantId && x.ProductId == productId && x.ConnectionId == connectionId).Select(x => (Guid?)x.Id).SingleOrDefaultAsync(cancellationToken);
        return profileId is { } id && await HasWaitingApprovalCheckAsync(tenantId, connectionId, id, cancellationToken);
    }

    // A product create, update or archive of the card on this connection still queued, running or waiting to retry.
    private Task<bool> HasRunningProductWriteAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken) =>
        db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId
            && (x.JobType == MarketplaceJobTypes.ProductCreate || x.JobType == MarketplaceJobTypes.ProductUpdate || x.JobType == MarketplaceJobTypes.ProductArchive)
            && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled)
            && (x.JobDedupKey.StartsWith($"product-create:{connectionId:N}:{productId:N}:")
                || x.JobDedupKey.StartsWith($"product-update:{connectionId:N}:{productId:N}:")
                || x.JobDedupKey.StartsWith($"product-archive:{connectionId:N}:{productId:N}:")), cancellationToken);

    // The product writes (connection, product) and approval checks (connection, listing profile) still queued, running or
    // waiting on these connections, read once for a bulk publication (from their dedup keys, "<kind>:<connection>:<id>:...").
    private async Task<(HashSet<(Guid, Guid)> Writes, HashSet<(Guid, Guid)> Checks)> RunningPublicationWorkAsync(Guid tenantId, IReadOnlyCollection<Guid> connectionIds, CancellationToken cancellationToken)
    {
        var keys = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId != null && connectionIds.Contains(x.ConnectionId.Value)
                && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled)
                && (x.JobType == MarketplaceJobTypes.ProductCreate || x.JobType == MarketplaceJobTypes.ProductUpdate || x.JobType == MarketplaceJobTypes.ProductArchive || x.JobType == MarketplaceJobTypes.ProductApprovalReconcile))
            .Select(x => x.JobDedupKey)
            .ToListAsync(cancellationToken);
        var writes = new HashSet<(Guid, Guid)>();
        var checks = new HashSet<(Guid, Guid)>();
        foreach (var parts in keys.Select(key => key.Split(':')))
        {
            if (parts.Length < 3 || !Guid.TryParseExact(parts[1], "N", out var connection) || !Guid.TryParseExact(parts[2], "N", out var id)) continue;
            if (parts[0] is "product-create" or "product-update" or "product-archive") writes.Add((connection, id));
            else if (parts[0] == "product-approval") checks.Add((connection, id));
        }
        return (writes, checks);
    }

    // An approval check of the card's listing on this connection still queued, running or waiting for its next read.
    private Task<bool> HasWaitingApprovalCheckAsync(Guid tenantId, Guid connectionId, Guid profileId, CancellationToken cancellationToken) =>
        db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile
            && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled)
            && x.JobDedupKey.StartsWith($"product-approval:{connectionId:N}:{profileId:N}:"), cancellationToken);

    // A card sent again stops its waiting approval checks: they follow the earlier send (a family whose variants PTT AVM
    // never added waits seven days for nothing) and would mark the card while the new send is out. Their dedup key is
    // freed so the new send's own check can be queued under it.
    private async Task RetireWaitingApprovalChecksAsync(Guid tenantId, Guid connectionId, Guid profileId, CancellationToken cancellationToken)
    {
        var prefix = $"product-approval:{connectionId:N}:{profileId:N}:";
        var waiting = await db.IntegrationJobs
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile
                && x.JobDedupKey.StartsWith(prefix) && (x.Status == JobStatus.Pending || x.Status == JobStatus.RetryScheduled))
            .ToListAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        foreach (var check in waiting)
        {
            Jobs.JobStateMachine.Cancel(db, check, now, "PRODUCT_APPROVAL_SUPERSEDED", "Ürün yeniden gönderildi; eski onay kontrolü kapatıldı.", Jobs.JobEvent.Publish);
            check.JobDedupKey = $"{check.JobDedupKey}:resent:{check.Id:N}";
        }
    }

    // A concurrent request that queued the same payload first wins; its job is returned instead of a 500.
    private async Task<ServiceResult<Guid>> SavePublicationJobAsync(Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction, Guid tenantId, string jobType, string dedup, Guid jobId, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return ServiceResult<Guid>.Ok(jobId);
        }
        catch (DbUpdateException)
        {
            await transaction.RollbackAsync(cancellationToken);
            db.ChangeTracker.Clear(); db.ForgetGivenModelFields();
            var concurrent = await db.IntegrationJobs.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.JobType == jobType && x.JobDedupKey == dedup, cancellationToken);
            if (concurrent is not null) return ServiceResult<Guid>.Ok(concurrent.Id);
            throw;
        }
    }
    private static string JobWire(JobStatus value) => value switch { JobStatus.RetryScheduled => "RETRY_SCHEDULED", JobStatus.ManualReview => "MANUAL_REVIEW", _ => value.ToString().ToUpperInvariant() };

    private Task<List<Guid>> ProductFamilyProductIdsAsync(Guid tenantId, Product product, CancellationToken cancellationToken) =>
        ProductFamilyProductIdsAsync(tenantId, product.Id, product.BrandId, product.FamilyId, cancellationToken);

    private Task<List<Guid>> ProductFamilyProductIdsAsync(Guid tenantId, CatalogCard product, CancellationToken cancellationToken) =>
        ProductFamilyProductIdsAsync(tenantId, product.Id, product.BrandId, product.FamilyId, cancellationToken);

    private async Task<List<Guid>> ProductFamilyProductIdsAsync(Guid tenantId, Guid productId, Guid? brandId, Guid? familyId, CancellationToken cancellationToken)
    {
        var modelCode = await db.ProductVariants.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ProductId == productId && x.ModelCode != null)
            .OrderBy(x => x.SortOrder).ThenBy(x => x.Id)
            .Select(x => x.ModelCode)
            .FirstOrDefaultAsync(cancellationToken);
        var ids = await VisibleFamilyProductIdsAsync(tenantId, brandId, modelCode, cancellationToken, familyId);
        if (!ids.Contains(productId)) ids.Add(productId);
        return ids;
    }

    // D9: the visible products of the same brand whose model code has the same key. With the opened card's model
    // (Model Kaydı Faz 1, familyId): the model's linked cards, plus the rule's unlinked ones, less a card of another model.
    private async Task<List<Guid>> VisibleFamilyProductIdsAsync(Guid tenantId, Guid? brandId, string? modelCode, CancellationToken cancellationToken, Guid? familyId = null)
    {
        var ruleIds = await ProductFamilyScope.ProductIdsAsync(db, tenantId, brandId, modelCode,
            from siblingVariant in db.ProductVariants.AsNoTracking()
            join siblingProduct in VisibleProducts(tenantId) on siblingVariant.ProductId equals siblingProduct.Id
            select siblingVariant,
            cancellationToken);
        return await ProductModelLinks.FamilyAwareAsync(db, tenantId, familyId, ruleIds, VisibleProducts(tenantId), cancellationToken);
    }

    // listShape: the products list's slim card (GET /products). It carries what the list screens show (the card's platform
    // marks and sale state, prices, stock, options, the first picture) and leaves out what only the product editor reads
    // through GET /products/{id}: the description, the card attributes and options, the card's picture strip and size
    // chart, each variant's per-marketplace offers (platformStatuses) and every variant picture past the first. A
    // 20-family page was 2.45 MB with them (9 Nov 2026).
    private async Task<IReadOnlyList<ProductView>> BuildProductViewsAsync(Guid tenantId, IReadOnlyList<CatalogCard> products, IReadOnlyList<ProductVariant> storedVariants, CancellationToken cancellationToken, Guid? variantAttributeProductId = null, bool listShape = false)
    {
        if (products.Count == 0) return [];
        // KATALOG-14 D5 step B2a: every view shows the model's desi (EffectiveCatalog), never the variant's copy.
        var variants = await EffectiveCatalog.WithModelDesiAsync(db, tenantId, storedVariants, cancellationToken);
        var productIds = products.Select(x => x.Id).ToArray();
        var variantIds = variants.Select(x => x.Id).ToArray();
        var inventories = await db.InventoryItems.AsNoTracking().Where(x => x.TenantId == tenantId && variantIds.Contains(x.VariantId) && x.LocationCode == "MAIN").ToListAsync(cancellationToken);
        var offers = await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == tenantId && variantIds.Contains(x.VariantId)).OrderByDescending(x => x.Status == "ACTIVE").ThenBy(x => x.Id).ToListAsync(cancellationToken);
        var profiles = await db.ChannelListingProfiles.AsNoTracking().Where(x => x.TenantId == tenantId && productIds.Contains(x.ProductId) && x.Enabled
            && db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == x.ConnectionId && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED"))).ToListAsync(cancellationToken);
        var variantLinks = await db.MarketplaceVariantLinks.AsNoTracking()
            .Where(x => x.TenantId == tenantId && variantIds.Contains(x.VariantId))
            .KnownOnMarketplace(db, tenantId)
            .Select(x => new { x.ConnectionId, x.VariantId, x.HealthStatus, x.SaleState, x.SaleStateReason })
            .ToListAsync(cancellationToken);
        var profileIds = profiles.Select(x => x.Id).ToArray();
        var listingVariants = await db.ChannelListingVariants.AsNoTracking()
            .Where(x => x.TenantId == tenantId && profileIds.Contains(x.ProfileId) && variantIds.Contains(x.VariantId))
            .Select(x => new { x.ProfileId, x.VariantId, x.ActualStatus, x.RejectionCode })
            .ToListAsync(cancellationToken);
        var productAttributes = listShape ? [] : await db.ProductAttributeAssignments.AsNoTracking()
            .Where(x => x.TenantId == tenantId && productIds.Contains(x.ProductId) && x.VariantId == null)
            .OrderBy(x => x.SortOrder)
            .ToListAsync(cancellationToken);
        var variantAttributeRows = variantAttributeProductId is Guid attributeProductId
            ? await db.ProductAttributeAssignments.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ProductId == attributeProductId && x.VariantId != null && variantIds.Contains(x.VariantId.Value))
                .OrderBy(x => x.SortOrder)
                .Select(x => new { VariantId = x.VariantId!.Value, Assignment = new ProductAttributeAssignmentView(x.AttributeId, x.ValueId, x.TextValue, x.NumberValue, x.BooleanValue, x.SortOrder) })
                .ToListAsync(cancellationToken)
            : [];
        var variantAttributesByVariant = variantAttributeRows
            .GroupBy(x => x.VariantId)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<ProductAttributeAssignmentView>)group.Select(x => x.Assignment).ToList());
        var productOptions = listShape ? [] : await db.ProductOptions.AsNoTracking()
            .Where(x => x.TenantId == tenantId && productIds.Contains(x.ProductId))
            .OrderBy(x => x.SortOrder)
            .ToListAsync(cancellationToken);
        var optionIds = productOptions.Select(x => x.Id).ToArray();
        var optionValues = await db.ProductOptionValues.AsNoTracking()
            .Where(x => x.TenantId == tenantId && optionIds.Contains(x.OptionId))
            .OrderBy(x => x.SortOrder)
            .ToListAsync(cancellationToken);
        var variantOptionRows = await (from assignment in db.VariantOptionValues.AsNoTracking()
                                       join option in db.ProductOptions.AsNoTracking() on new { assignment.TenantId, assignment.OptionId } equals new { option.TenantId, OptionId = option.Id }
                                       join value in db.ProductOptionValues.AsNoTracking() on new { assignment.TenantId, assignment.OptionValueId } equals new { value.TenantId, OptionValueId = value.Id }
                                       where assignment.TenantId == tenantId && variantIds.Contains(assignment.VariantId) && productIds.Contains(option.ProductId)
                                       select new { assignment.VariantId, OptionLabel = option.Label, ValueLabel = value.Label }).ToListAsync(cancellationToken);
        var variantOptionsByVariant = variantOptionRows
            .GroupBy(item => item.VariantId)
            .ToDictionary(group => group.Key, group => (IReadOnlyDictionary<string, string>)group
                .GroupBy(item => item.OptionLabel, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(option => option.Key, option => option.Last().ValueLabel, StringComparer.OrdinalIgnoreCase));
        var connections = await db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && (x.Status == "ACTIVE" || x.Status == "VERIFIED") && (x.PlatformCode == "TRENDYOL" || x.PlatformCode == "SHOPIFY" || x.PlatformCode == "HEPSIBURADA" || x.PlatformCode == "N11" || x.PlatformCode == "PAZARAMA" || x.PlatformCode == "PTTAVM"))
            .ToDictionaryAsync(x => x.Id, x => new { x.DisplayName, x.PlatformCode }, cancellationToken);
        var media = await (from item in db.ProductMedia.AsNoTracking()
                           join asset in db.FileAssets.AsNoTracking() on new { item.TenantId, item.FileAssetId } equals new { asset.TenantId, FileAssetId = asset.Id }
                           where item.TenantId == tenantId && productIds.Contains(item.ProductId) && item.Status == "ACTIVE" && asset.Status == "ACTIVE" && (asset.Classification == "PRODUCT_MEDIA_URL" || asset.Classification == "PRODUCT_MEDIA")
                           orderby item.SortOrder, item.VariantId, item.Id
                           select new { item.ProductId, item.VariantId, item.MediaRole, item.SortOrder, MediaId = item.Id, asset.Id, asset.Classification, Url = asset.RelativePath }).ToListAsync(cancellationToken);
        // Each card's size chart (one of its active pictures), always its last picture everywhere it is listed.
        var sizeChartAssetByProduct = await db.ProductSizeCharts.AsNoTracking()
            .Where(x => x.TenantId == tenantId && productIds.Contains(x.ProductId) && x.FileAssetId != null)
            .ToDictionaryAsync(x => x.ProductId, x => x.FileAssetId!.Value, cancellationToken);
        var sizeChartUrlByProduct = media
            .Where(item => sizeChartAssetByProduct.TryGetValue(item.ProductId, out var chartAssetId) && item.Id == chartAssetId)
            .GroupBy(item => item.ProductId)
            .ToDictionary(group => group.Key, group => CatalogMediaDisplay.Url(group.First().Id, group.First().Classification, group.First().Url));
        var mediaUrlsByVariant = media.Where(x => x.VariantId is not null)
            .GroupBy(x => x.VariantId!.Value)
            .ToDictionary(group => group.Key, group => SizeCharts.SizeChartPlacement.Last(CatalogImageIdentity.DistinctDisplayUrls(group.Select(item => CatalogMediaDisplay.Url(item.Id, item.Classification, item.Url))), sizeChartUrlByProduct.GetValueOrDefault(group.First().ProductId)));
        // The card's pictures (mediaUrls) in its strip's order (CatalogFamilyMedia.StripUrls), the same rule the editor,
        // the family strip and the marketplace payloads read.
        var mediaRowsByProduct = media
            .GroupBy(item => item.ProductId)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<CatalogFamilyMedia.Row>)group
                .Select(item => new CatalogFamilyMedia.Row(item.MediaId, item.ProductId, item.VariantId, item.SortOrder, CatalogMediaDisplay.Url(item.Id, item.Classification, item.Url)))
                .ToList());
        var customMediaOrderProductIds = media
            .Where(item => item.MediaRole.StartsWith("ORDERED_", StringComparison.Ordinal))
            .Select(item => item.ProductId)
            .ToHashSet();
        var categoryIds = products.Select(x => x.CategoryId).OfType<Guid>().Distinct().ToArray();
        var categoryPathById = categoryIds.Length == 0
            ? new Dictionary<Guid, string>()
            : await db.Categories.AsNoTracking()
                .Where(x => x.TenantId == tenantId && categoryIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.Path, cancellationToken);
        // The card's front picture is the first picture its variants go out with (PublicationVariantMedia, the
        // assignment rule the marketplace payloads use): a gallery holding other colours' pictures (live MZ051BYC Siyah)
        // no longer shows them.
        var mediaByProduct = media.GroupBy(item => item.ProductId).ToDictionary(group => group.Key, group => group.ToList());
        var activeVariantsByProduct = variants.Where(x => x.Status != ProductStatus.Archived)
            .GroupBy(x => x.ProductId)
            .ToDictionary(group => group.Key, group => group.OrderBy(x => x.SortOrder).ThenBy(x => x.CreatedAt).ThenBy(x => x.Id).ToList());
        var publicationColours = await PublicationColours.LoadManyAsync(db, tenantId,
            [.. products.Where(product => mediaByProduct.ContainsKey(product.Id) && activeVariantsByProduct.ContainsKey(product.Id))
                .Select(product => (product, (IReadOnlyCollection<CatalogVariant>)activeVariantsByProduct[product.Id]))], cancellationToken);
        var inventoryByVariant = inventories.GroupBy(x => x.VariantId).ToDictionary(x => x.Key, x => x.First());
        var offerByVariant = offers.GroupBy(x => x.VariantId).ToDictionary(x => x.Key, x => x.First());
        var offerByVariantConnection = offers.ToDictionary(x => (x.VariantId, x.ConnectionId));
        // Each card's variants, profiles, links and listings and each profile's listings by one lookup, in their read order:
        // the list once scanned every one of them per card, variant and connection (a 443-card Düşük Stok page: tens of
        // millions of comparisons).
        var variantsByProduct = variants.ToLookup(x => x.ProductId);
        var profilesByProduct = profiles.ToLookup(x => x.ProductId);
        var productOfVariant = variants.ToDictionary(x => x.Id, x => x.ProductId);
        var linksByProduct = variantLinks.Where(x => productOfVariant.ContainsKey(x.VariantId)).ToLookup(x => productOfVariant[x.VariantId]);
        var listingsByVariant = listingVariants.ToLookup(x => x.VariantId);
        var listingsByProfile = listingVariants.ToLookup(x => x.ProfileId);
        return products.Select(product =>
        {
            // Product variants are inserted in the marketplace response order.
            // Sorting by SKU made the gallery jump between colours (for example
            // black, green, black) even though Trendyol sent each colour as a
            // contiguous block.
            var productVariants = variantsByProduct[product.Id]
                .OrderBy(x => x.SortOrder)
                .ThenBy(x => x.CreatedAt)
                .ThenBy(x => x.Id)
                .ToList();
            var productVariantIds = productVariants.Select(x => x.Id).ToHashSet();
            var productProfiles = profilesByProduct[product.Id].ToList();
            // A variant the marketplace still reviews or refused (its listing APPROVAL_PENDING or REJECTED: Trendyol's
            // unapproved list) is not on sale there, though an import linked it: it is not matched, so the card reads
            // "Reddedildi" / "Onay Bekliyor", not "Yayında", and Yayınla can send it again (owner, 14 Nov 2026: MZ056).
            var heldLinks = productVariants.SelectMany(variant => listingsByVariant[variant.Id])
                .Where(x => ImportedApprovalStates.IsHeldListing(x.ActualStatus))
                .Select(x => (x.VariantId, ConnectionId: productProfiles.FirstOrDefault(profile => profile.Id == x.ProfileId)?.ConnectionId))
                .Where(x => x.ConnectionId is not null)
                .Select(x => (x.VariantId, x.ConnectionId!.Value))
                .ToHashSet();
            var productLinks = linksByProduct[product.Id].Where(x => !heldLinks.Contains((x.VariantId, x.ConnectionId))).ToList();
            // The variants the marketplace no longer knows, per connection: neither matched nor live there.
            var productArchived = product.Status == ProductStatus.Archived;
            var missingLinks = productLinks
                .Where(x => ProductListingHealth.CountsAsMissing(x.HealthStatus, productArchived, productProfiles.FirstOrDefault(profile => profile.ConnectionId == x.ConnectionId)?.ActualStatus))
                .Select(x => (x.VariantId, x.ConnectionId))
                .ToHashSet();
            var variantViews = productVariants.Select(variant =>
            {
                inventoryByVariant.TryGetValue(variant.Id, out var inventory); offerByVariant.TryGetValue(variant.Id, out var offer);
                var linkedConnectionIds = productLinks.Where(x => x.VariantId == variant.Id && !missingLinks.Contains((x.VariantId, x.ConnectionId))).Select(x => x.ConnectionId).ToHashSet();
                var listingConnectionIds = listingsByVariant[variant.Id]
                    .Select(x => productProfiles.FirstOrDefault(profile => profile.Id == x.ProfileId)?.ConnectionId)
                    .OfType<Guid>()
                    .Where(connectionId => !missingLinks.Contains((variant.Id, connectionId)))
                    .ToHashSet();
                // Present on a connection: a healthy link, or a LIVE listing (a family send lists colour cards that get
                // no link of their own; live 2026-10-29 MZ053TCD on PTT AVM: 24 LIVE variants, 9 links).
                var liveListingConnectionIds = listingsByVariant[variant.Id]
                    .Where(x => x.ActualStatus == "LIVE")
                    .Select(x => productProfiles.FirstOrDefault(profile => profile.Id == x.ProfileId)?.ConnectionId)
                    .OfType<Guid>()
                    .Where(connectionId => !missingLinks.Contains((variant.Id, connectionId)))
                    .ToHashSet();
                var variantPlatformStatuses = listShape ? null : connections
                    .OrderBy(connection => connection.Value.PlatformCode)
                    .ThenBy(connection => connection.Value.DisplayName)
                    .Select(connection =>
                    {
                        var connectionId = connection.Key;
                        var profile = productProfiles.FirstOrDefault(x => x.ConnectionId == connectionId);
                        var isLinked = linkedConnectionIds.Contains(connectionId) || listingConnectionIds.Contains(connectionId);
                        var isMissing = missingLinks.Contains((variant.Id, connectionId));
                        offerByVariantConnection.TryGetValue((variant.Id, connectionId), out var channelOffer);
                        // The sale state rides on the variant's link; a variant the marketplace no longer knows has none.
                        var saleLink = isMissing ? null : productLinks.FirstOrDefault(x => x.VariantId == variant.Id && x.ConnectionId == connectionId);
                        var listing = profile is null ? null : listingsByVariant[variant.Id].FirstOrDefault(x => x.ProfileId == profile.Id);
                        return new ProductVariantPlatformStatusView(
                            connection.Value.DisplayName,
                            connection.Value.PlatformCode,
                            isLinked,
                            isMissing ? ProductListingHealth.NotFound : profile?.ActualStatus ?? (isLinked ? "LINKED" : "UNLINKED"),
                            connectionId,
                            channelOffer?.Id,
                            channelOffer?.ListPrice,
                            channelOffer?.SalePrice,
                            channelOffer?.Currency,
                            channelOffer?.VatRate,
                            channelOffer?.VatInclusion,
                            channelOffer?.RoundingMode,
                            channelOffer?.SafetyStock,
                            channelOffer?.Version,
                            linkedConnectionIds.Contains(connectionId) || liveListingConnectionIds.Contains(connectionId),
                            isMissing,
                            channelOffer?.Status,
                            channelOffer?.FollowsPanelPrice,
                            saleLink?.SaleState,
                            saleLink?.SaleStateReason,
                            listing?.ActualStatus,
                            VariantRejectionReason(listing?.ActualStatus, listing?.RejectionCode));
                    })
                    .ToList();
                return ListVariantShape(listShape, new ProductVariantView(variant.Id, variant.Sku, variant.Barcode, variant.ModelCode, variant.OptionSignature, variant.Status.ToString().ToUpperInvariant(), variant.Version, variant.Weight, variant.Width, variant.Height, variant.Length, variant.Desi, variant.CostPrice, inventory?.OnHand ?? 0, inventory?.Available ?? 0, inventory?.Version, offer?.Id, offer?.ListPrice, offer?.SalePrice, offer?.Currency, offer?.Status, offer?.PriceVersion, offer?.Version, offer?.VatRate, offer?.VatInclusion, offer?.RoundingMode, offer?.SafetyStock, VariantMediaUrls(mediaUrlsByVariant.GetValueOrDefault(variant.Id), listShape), variantOptionsByVariant.GetValueOrDefault(variant.Id), variantPlatformStatuses, variant.DefaultListPrice, variant.DefaultSalePrice, variantAttributesByVariant.GetValueOrDefault(variant.Id), variant.ProductId));
            }).ToList();
            var productConnectionIds = connections.Keys.ToList();
            var platformStatuses = productConnectionIds
                .Select(connectionId =>
                {
                    var profile = productProfiles.FirstOrDefault(x => x.ConnectionId == connectionId);
                    var linkedVariantIds = productLinks.Where(x => x.ConnectionId == connectionId).Select(x => x.VariantId).ToHashSet();
                    // A listed variant counts only once it is live there: one the marketplace refused (n11 MZ059YNC-03)
                    // or one still queued is not matched, so a 23 of 24 card does not read 24 of 24.
                    if (profile is not null)
                    {
                        foreach (var listing in listingsByProfile[profile.Id].Where(x => x.ActualStatus == "LIVE")) linkedVariantIds.Add(listing.VariantId);
                    }
                    // A variant the marketplace no longer knows is not matched there, even with a LIVE listing behind it.
                    var missingVariantCount = linkedVariantIds.RemoveWhere(variantId => missingLinks.Contains((variantId, connectionId)));
                    // A variant whose listing waits for a person (MANUAL_REVIEW: the marketplace's answer could not be
                    // settled, e.g. Trendyol's approval check found another product id) is not counted live there: the
                    // mark says "İncelemede" (owner, 15 Nov 2026: MZ056 Mürdüm read as matched).
                    var reviewVariantCount = profile is null ? 0 : linkedVariantIds.RemoveWhere(variantId => listingsByProfile[profile.Id].Any(x => x.VariantId == variantId && x.ActualStatus == "MANUAL_REVIEW"));

                    var matchedVariantCount = linkedVariantIds.Count;
                    var status = ProductListingHealth.Status(profile?.ActualStatus, matchedVariantCount, missingVariantCount, productVariantIds.Count);
                    var connection = connections[connectionId];
                    // The sale state of the matched variants, from their links (a variant matched only through a LIVE
                    // listing has no link and stays unknown).
                    var saleLinks = productLinks.Where(x => x.ConnectionId == connectionId && linkedVariantIds.Contains(x.VariantId)).ToList();
                    var updating = ProductListingHealth.IsUpdateInFlight(profile?.ActualStatus);
                    var rejectedVariantCount = profile is null ? 0 : listingsByProfile[profile.Id].Where(x => productVariantIds.Contains(x.VariantId) && x.ActualStatus == ImportedApprovalStates.Rejected).Select(x => x.VariantId).Distinct().Count();
                    return new ProductPlatformStatusView(connection.DisplayName, status, matchedVariantCount, productVariantIds.Count, IsPlatformUpdateInProgress(profile?.ActualStatus), connection.PlatformCode, missingVariantCount,
                        saleLinks.Count(x => x.SaleState == ListingSaleState.OnSale),
                        saleLinks.Count(x => x.SaleState == ListingSaleState.OffSale),
                        saleLinks.Count(x => x.SaleState == ListingSaleState.OffSale && x.SaleStateReason == ListingSaleState.StockZero),
                        ListingSaleState.ClosedBeyondStockReasonCounts(saleLinks.Select(x => (x.SaleState, x.SaleStateReason))),
                        PlatformRejectionReason(status, profile?.LastRejectionCode),
                        // The variants the marketplace refused or still reviews there (their listing's state), for the
                        // list mark's breakdown; they are in neither the matched nor the missing count. A refused variant of
                        // a card whose update is on its way was sent again: "Onaya Gönderildi", not "Reddedildi", until
                        // the marketplace answers (ProductListingHealth.UpdateInFlightStatuses).
                        updating ? 0 : rejectedVariantCount,
                        profile is null ? 0 : listingsByProfile[profile.Id].Where(x => productVariantIds.Contains(x.VariantId) && x.ActualStatus == ImportedApprovalStates.Pending).Select(x => x.VariantId).Distinct().Count())
                    {
                        ResubmittedVariantCount = updating ? rejectedVariantCount : 0,
                        UpdatingVariantCount = updating ? matchedVariantCount : 0,
                        ReviewVariantCount = reviewVariantCount
                    };
                })
                .OrderBy(x => x.Platform, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var activePlatforms = platformStatuses.Select(x => x.Platform).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList();
            // The card's front picture is never its size chart while it has another picture.
            var chartAssetId = sizeChartAssetByProduct.TryGetValue(product.Id, out var chartAsset) ? chartAsset : (Guid?)null;
            var published = publicationColours.TryGetValue(product.Id, out var colours)
                ? PublicationVariantMedia.ForCard(mediaByProduct[product.Id], activeVariantsByProduct[product.Id].Select(variant => variant.Id), x => x.VariantId, x => x.Id, chartAssetId, colours).FirstOrDefault(x => x.Id != chartAssetId)
                : null;
            var productMedia = mediaByProduct.GetValueOrDefault(product.Id) ?? [];
            var image = (published is null ? null : CatalogMediaDisplay.Url(published.Id, published.Classification, published.Url))
                ?? productMedia.Where(x => x.VariantId == null && x.Id != chartAssetId).Select(item => CatalogMediaDisplay.Url(item.Id, item.Classification, item.Url)).FirstOrDefault()
                ?? productMedia.Where(x => x.Id != chartAssetId).Select(item => CatalogMediaDisplay.Url(item.Id, item.Classification, item.Url)).FirstOrDefault()
                ?? productMedia.Select(item => CatalogMediaDisplay.Url(item.Id, item.Classification, item.Url)).FirstOrDefault();
            var sizeChartUrl = sizeChartUrlByProduct.GetValueOrDefault(product.Id);
            var prices = variantViews.Select(variant => CatalogPricePolicy.EffectiveSalePrice(variant.SalePrice, variant.DefaultSalePrice, product.DefaultSalePrice));
            var currency = variantViews.Select(x => x.Currency).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)) ?? "TRY";
            var modelCode = variantViews.Select(x => x.ModelCode).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
            var attributes = productAttributes.Where(x => x.ProductId == product.Id && x.VariantId is null)
                .Select(x => new ProductAttributeAssignmentView(x.AttributeId, x.ValueId, x.TextValue, x.NumberValue, x.BooleanValue, x.SortOrder))
                .ToList();
            var options = productOptions.Where(x => x.ProductId == product.Id)
                .Select(option => new ProductOptionView(option.Id, option.Label, optionValues.Where(value => value.OptionId == option.Id).Select(value => new ProductOptionValueView(value.Id, value.Label)).ToList()))
                .ToList();
            var hasCustomMediaOrder = customMediaOrderProductIds.Contains(product.Id);
            if (listShape)
                return new ProductView(product.Id, product.Title, string.Empty, product.BrandId, product.CategoryId, product.Status.ToString().ToUpperInvariant(), product.UpdatedAt, product.Version, variantViews, image, variantViews.Sum(x => x.OnHand), CatalogPricePolicy.MinimumPositivePrice(prices), currency, modelCode, activePlatforms, null, null, null, null, platformStatuses, product.CategoryId is Guid listCategoryId ? categoryPathById.GetValueOrDefault(listCategoryId) : null, null, hasCustomMediaOrder, product.DefaultListPrice, product.DefaultSalePrice, product.WarrantyMonths, product.TrendyolWebColorValueId, product.VatRate, product.VatInclusion, product.DeliveryDays) { FamilyKey = ProductFamilyKeyPolicy.FamilyKey(product.Id, product.BrandId, modelCode) };
            return new ProductView(product.Id, product.Title, product.Description, product.BrandId, product.CategoryId, product.Status.ToString().ToUpperInvariant(), product.UpdatedAt, product.Version, variantViews, image, variantViews.Sum(x => x.OnHand), CatalogPricePolicy.MinimumPositivePrice(prices), currency, modelCode, activePlatforms, attributes, options, SizeCharts.SizeChartPlacement.Last(CatalogFamilyMedia.StripUrls(mediaRowsByProduct.GetValueOrDefault(product.Id) ?? [], hasCustomMediaOrder, variantViews.Select(variant => variant.Id).ToList()), sizeChartUrl), null, platformStatuses, product.CategoryId is Guid categoryId ? categoryPathById.GetValueOrDefault(categoryId) : null, null, hasCustomMediaOrder, product.DefaultListPrice, product.DefaultSalePrice, product.WarrantyMonths, product.TrendyolWebColorValueId, product.VatRate, product.VatInclusion, product.DeliveryDays) { SizeChartUrl = sizeChartUrl };
        }).ToList();
    }

    // The list's variant keeps what the list and the quick edit window's first copy show (code, options, stock, prices,
    // version); the dimensions, cost and the first offer's VAT, rounding, safety stock, ids and versions are read with
    // the product by id (the quick edit window refuses a price save until then: panelPriceTarget, quickPriceTarget).
    private static ProductVariantView ListVariantShape(bool listShape, ProductVariantView view) => !listShape ? view : view with
    {
        Weight = null,
        Width = null,
        Height = null,
        Length = null,
        Desi = null,
        CostPrice = null,
        InventoryVersion = null,
        OfferId = null,
        OfferStatus = null,
        PriceVersion = null,
        OfferVersion = null,
        VatRate = null,
        VatInclusion = null,
        RoundingMode = null,
        SafetyStock = null
    };
    // The list keeps a variant's first picture only (the low-stock window's fallback when the card has none).
    private static IReadOnlyList<string>? VariantMediaUrls(IReadOnlyList<string>? urls, bool listShape) => listShape && urls is { Count: > 1 } ? [urls[0]] : urls;
    private static decimal? PositiveOrNull(decimal? value) => value is > 0 ? value : null;
    private const string VatRateRequired = "KDV oranı zorunludur.";
    private const string VatInclusionRequired = "KDV dahil bilgisi zorunludur.";
    // The product card's VAT: a rate 0-100 and, when given, INCLUDED or EXCLUDED.
    private static (string Field, string Message)? ValidateProductVat(decimal? vatRate, string? vatInclusion)
    {
        if (vatRate is < 0 or > 100) return ("vatRate", "KDV oranı 0 ile 100 arasında olmalıdır.");
        if (!string.IsNullOrWhiteSpace(vatInclusion) && vatInclusion.Trim().ToUpperInvariant() is not ("INCLUDED" or "EXCLUDED")) return ("vatInclusion", "KDV dahil bilgisi INCLUDED veya EXCLUDED olmalıdır.");
        return null;
    }
    private static string NormalizeVatInclusion(string? vatInclusion) => vatInclusion?.Trim().ToUpperInvariant() == "EXCLUDED" ? "EXCLUDED" : "INCLUDED";

    // O15: whether an editor row carries a change to the stored variant's sale data (codes, model
    // code, prices, options, variant attributes). The row order alone is not a marketplace change.
    private static bool VariantDataChanged(ProductVariant variant, decimal? storedDesi, UpdateVariantCommand update, IEnumerable<ProductAttributeAssignment> storedAttributes)
    {
        if (!string.Equals(variant.Sku, update.Sku.Trim(), StringComparison.Ordinal)) return true;
        if (!string.Equals(variant.Barcode, NullTrim(update.Barcode), StringComparison.Ordinal)) return true;
        if (!string.Equals(variant.ModelCode, NullTrim(update.ModelCode), StringComparison.Ordinal)) return true;
        // An unsent cost (null) leaves the stored one as it is; the editor sends only a cost the user changed.
        if (update.CostPrice is decimal cost && variant.CostPrice != PositiveOrNull(cost)) return true;
        if (update.Desi is decimal desi && storedDesi != desi) return true;
        if (update.DefaultListPrice is decimal listPrice && variant.DefaultListPrice != listPrice) return true;
        if (update.DefaultSalePrice is decimal salePrice && variant.DefaultSalePrice != salePrice) return true;
        if (update.Options is not null)
        {
            var stored = VariantOptionSignature.ParseKeyed(variant.OptionSignature);
            var proposed = VariantOptionSignature.ParseKeyed(Signature(update.Options));
            if (stored.Count != proposed.Count || stored.Any(pair => !proposed.TryGetValue(pair.Key, out var value) || !string.Equals(value, pair.Value, StringComparison.Ordinal))) return true;
        }
        if (update.Attributes is not null)
        {
            static string AttributeKey(Guid attributeId, Guid? valueId, string? text, decimal? number, bool? boolean) =>
                $"{attributeId:N}|{valueId:N}|{(string.IsNullOrWhiteSpace(text) ? "" : text.Trim())}|{number?.ToString("G29", System.Globalization.CultureInfo.InvariantCulture)}|{boolean}";
            var stored = storedAttributes.Select(x => AttributeKey(x.AttributeId, x.ValueId, x.TextValue, x.NumberValue, x.BooleanValue)).Order(StringComparer.Ordinal).ToList();
            var proposed = update.Attributes.Select(x => AttributeKey(x.AttributeId, x.ValueId, x.TextValue, x.NumberValue, x.BooleanValue)).Order(StringComparer.Ordinal).ToList();
            if (!stored.SequenceEqual(proposed, StringComparer.Ordinal)) return true;
        }
        return false;
    }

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
            .Select(Normalize)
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
            var allowed = configuredOptionNames.Select(Normalize).ToHashSet(StringComparer.Ordinal);
            if (keys.Any(key => !allowed.Contains(key))) return new("OPTION_MAPPING_REQUIRED", "Ürün seçenekleri Eşleştirmeler › Kategori Eşleme › Ürün Seçenekleri bölümünde tanımlanan başlıklardan seçilmelidir.", 422, new Dictionary<string, string[]> { ["variants"] = ["Seçenek başlıklarını önce kategori eşlemesinde OPTION olarak işaretleyin."] });
        }
        return null;
    }

    private async Task PersistVariantOptionsAsync(Guid tenantId, Guid productId, IReadOnlyList<ProductVariant> variants, IReadOnlyList<CreateVariantCommand> commands, CancellationToken cancellationToken)
    {
        var optionRows = commands.SelectMany((command, index) => (command.Options ?? new Dictionary<string, string>()).Select(pair => (command, index, pair.Key, pair.Value)))
            .Where(row => !string.IsNullOrWhiteSpace(row.Key) && !string.IsNullOrWhiteSpace(row.Value))
            .GroupBy(row => Normalize(row.Key), StringComparer.Ordinal)
            .Take(2)
            .ToList();
        foreach (var optionGroup in optionRows)
        {
            var first = optionGroup.First();
            var optionKeys = LookupKeys(first.Key);
            var option = db.ProductOptions.Local.FirstOrDefault(x => x.TenantId == tenantId && x.ProductId == productId && CatalogKeyNormalizer.SameKey(x.NormalizedKey, optionGroup.Key))
                ?? await db.ProductOptions.Where(x => x.TenantId == tenantId && x.ProductId == productId && optionKeys.Contains(x.NormalizedKey)).OrderBy(x => x.NormalizedKey == optionGroup.Key ? 0 : 1).ThenBy(x => x.Id).FirstOrDefaultAsync(cancellationToken);
            if (option is null)
            {
                option = new ProductOption { Id = Guid.CreateVersion7(), TenantId = tenantId, ProductId = productId, Label = first.Key.Trim(), NormalizedKey = optionGroup.Key, SortOrder = optionRows.IndexOf(optionGroup) };
                db.ProductOptions.Add(option);
            }
            foreach (var row in optionGroup)
            {
                var valueKey = Normalize(row.Value);
                var valueKeys = LookupKeys(row.Value);
                var optionValue = db.ProductOptionValues.Local.FirstOrDefault(x => x.TenantId == tenantId && x.OptionId == option.Id && CatalogKeyNormalizer.SameKey(x.NormalizedKey, valueKey))
                    ?? await db.ProductOptionValues.Where(x => x.TenantId == tenantId && x.OptionId == option.Id && valueKeys.Contains(x.NormalizedKey)).OrderBy(x => x.NormalizedKey == valueKey ? 0 : 1).ThenBy(x => x.Id).FirstOrDefaultAsync(cancellationToken);
                if (optionValue is null)
                {
                    optionValue = new ProductOptionValue { Id = Guid.CreateVersion7(), TenantId = tenantId, OptionId = option.Id, Label = row.Value.Trim(), NormalizedKey = valueKey, SortOrder = optionGroup.Select(x => Normalize(x.Value)).Distinct(StringComparer.Ordinal).ToList().IndexOf(valueKey) };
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

    private IQueryable<CatalogCard> VisibleProducts(Guid tenantId) => EffectiveCatalog.Products(db).Where(product =>
        product.TenantId == tenantId
        && (!db.MarketplaceProductLinks.Any(link => link.TenantId == tenantId && link.ProductId == product.Id)
            || db.MarketplaceProductLinks.Any(link => link.TenantId == tenantId && link.ProductId == product.Id
                && db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == link.ConnectionId && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")))));

    // The search is not applied here: it picks models, not cards (ProductSearchMatches, ListProductsAsync).
    private void ApplyProductFilters(ref IQueryable<CatalogCard> query, Guid tenantId, string? status, string? platform)
    {
        if (!string.IsNullOrWhiteSpace(status) && TryProductStatus(status, out var parsed))
            query = query.Where(x => x.Status == parsed);

        if (!string.IsNullOrWhiteSpace(platform))
        {
            var platformFilter = platform.Trim();
            if (!TryProductPlatformFilter(platformFilter, out _, out _))
            {
                var platformName = platformFilter;
                query = query.Where(product => db.ChannelListingProfiles.Any(profile =>
                    profile.TenantId == tenantId && profile.ProductId == product.Id && profile.Enabled &&
                    db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == profile.ConnectionId && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED") && connection.DisplayName == platformName)));
            }
        }
    }

    // The cards of the query whose title, or one of whose variants' stock code, barcode or model code, holds the search text.
    // The list shows the whole model of every such card (owner 30 Nov 2026: a stock code search brings the card with all its
    // colours and sizes, as the unfiltered list shows it), so these cards name the models, never the cards shown.
    private IQueryable<CatalogCard> ProductSearchMatches(IQueryable<CatalogCard> query, Guid tenantId, string search)
    {
        // K23: "%" and "_" typed by the user are literal characters, not wildcards. The title ignores case the Turkish way
        // (TurkishSearchText): "istanbul" finds "İSTANBUL", "ışık" finds "IŞIK"; the codes are matched as typed.
        search = TurkishSearchText.Bounded(search);
        var pattern = $"%{EscapeLike(search)}%";
        var folded = TurkishSearchText.LikePattern(search);
        return query.Where(product =>
            EF.Functions.ILike(TurkishSearchText.Folded(product.Title)!, folded, LikeEscape) ||
            db.ProductVariants.Any(variant => variant.TenantId == tenantId && variant.ProductId == product.Id &&
                (EF.Functions.ILike(variant.Sku, pattern, LikeEscape) ||
                 (variant.Barcode != null && EF.Functions.ILike(variant.Barcode, pattern, LikeEscape)) ||
                 (variant.ModelCode != null && EF.Functions.ILike(variant.ModelCode, pattern, LikeEscape)))));
    }

    // The catalog's variants matched on a marketplace (a variant link or a listing on one of its active connections) and
    // those the marketplace no longer knows (a NOT_FOUND or REJECTED link, as the product views count them). A missing
    // variant is matched only through another connection of the same marketplace where it still holds. OffSale: matched
    // variants whose link says the marketplace closed them to sale for a reason other than a stock of 0.
    private async Task<(HashSet<Guid> Matched, HashSet<Guid> Missing, HashSet<Guid> OffSale)> PlatformVariantStatesAsync(Guid tenantId, string platformCode, IReadOnlyList<CatalogCard> products, IReadOnlyList<ProductVariant> variants, CancellationToken cancellationToken)
    {
        if (variants.Count == 0) return ([], [], []);
        var variantIds = variants.Select(variant => variant.Id).ToArray();
        var connectionIds = db.PlatformConnections
            .Where(connection => connection.TenantId == tenantId && connection.PlatformCode == platformCode && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED"))
            .Select(connection => connection.Id);
        var links = await db.MarketplaceVariantLinks.AsNoTracking()
            .Where(link => link.TenantId == tenantId && connectionIds.Contains(link.ConnectionId) && variantIds.Contains(link.VariantId))
            .KnownOnMarketplace(db, tenantId)
            .Select(link => new { link.VariantId, link.ConnectionId, link.HealthStatus, link.SaleState, link.SaleStateReason })
            .ToListAsync(cancellationToken);
        var listings = await (from listing in db.ChannelListingVariants.AsNoTracking()
                              join profile in db.ChannelListingProfiles.AsNoTracking() on new { listing.TenantId, Id = listing.ProfileId } equals new { profile.TenantId, profile.Id }
                              where listing.TenantId == tenantId && profile.Enabled && connectionIds.Contains(profile.ConnectionId) && variantIds.Contains(listing.VariantId)
                              select new { listing.VariantId, profile.ConnectionId, listing.ActualStatus }).Distinct().ToListAsync(cancellationToken);
        // A variant the marketplace still reviews or refused is not matched there (ImportedApprovalStates.IsHeldListing).
        var held = listings.Where(listing => ImportedApprovalStates.IsHeldListing(listing.ActualStatus)).Select(listing => (listing.VariantId, listing.ConnectionId)).ToHashSet();
        links = links.Where(link => !held.Contains((link.VariantId, link.ConnectionId))).ToList();
        listings = listings.Where(listing => !held.Contains((listing.VariantId, listing.ConnectionId))).ToList();
        var brokenLinks = links.Where(link => MarketplaceVariantLinkHealth.IsBroken(link.HealthStatus)).ToList();
        var archivedProfiles = new HashSet<(Guid ProductId, Guid ConnectionId)>();
        if (brokenLinks.Count > 0)
        {
            var brokenVariantIds = brokenLinks.Select(link => link.VariantId).ToHashSet();
            var brokenProductIds = variants.Where(variant => brokenVariantIds.Contains(variant.Id)).Select(variant => variant.ProductId).Distinct().ToArray();
            var archived = await db.ChannelListingProfiles.AsNoTracking()
                .Where(profile => profile.TenantId == tenantId && profile.Enabled && profile.ActualStatus == "ARCHIVED" && brokenProductIds.Contains(profile.ProductId) && connectionIds.Contains(profile.ConnectionId))
                .Select(profile => new { profile.ProductId, profile.ConnectionId })
                .ToListAsync(cancellationToken);
            archivedProfiles = archived.Select(profile => (profile.ProductId, profile.ConnectionId)).ToHashSet();
        }
        var productByVariant = variants.ToDictionary(variant => variant.Id, variant => variant.ProductId);
        var archivedProductIds = products.Where(product => product.Status == ProductStatus.Archived).Select(product => product.Id).ToHashSet();
        var missingLinks = brokenLinks
            .Where(link => productByVariant.TryGetValue(link.VariantId, out var productId)
                && ProductListingHealth.CountsAsMissing(link.HealthStatus, archivedProductIds.Contains(productId), archivedProfiles.Contains((productId, link.ConnectionId)) ? "ARCHIVED" : null))
            .Select(link => (link.VariantId, link.ConnectionId))
            .ToHashSet();
        var matched = links.Where(link => !missingLinks.Contains((link.VariantId, link.ConnectionId))).Select(link => link.VariantId)
            .Concat(listings.Where(listing => !missingLinks.Contains((listing.VariantId, listing.ConnectionId))).Select(listing => listing.VariantId))
            .ToHashSet();
        var missing = missingLinks.Select(link => link.VariantId).Where(variantId => !matched.Contains(variantId)).ToHashSet();
        var offSale = links
            .Where(link => !missingLinks.Contains((link.VariantId, link.ConnectionId)) && ListingSaleState.ClosedBeyondStock(link.SaleState, link.SaleStateReason))
            .Select(link => link.VariantId)
            .ToHashSet();
        return (matched, missing, offSale);
    }

    private static bool PlatformFilterMatchesFamily(IEnumerable<Guid> familyVariantIds, IReadOnlySet<Guid> matchedVariantIds, IReadOnlySet<Guid> missingVariantIds, IReadOnlySet<Guid> offSaleVariantIds, string platformState)
    {
        var variantIds = familyVariantIds.Distinct().ToArray();
        return ProductListingHealth.MatchesFilter(platformState, variantIds.Length, variantIds.Count(matchedVariantIds.Contains), variantIds.Count(missingVariantIds.Contains), variantIds.Count(offSaleVariantIds.Contains));
    }

    internal const string AllPlatformsFilterCode = "ALL";
    internal static readonly string[] ProductFilterPlatformCodes = ["TRENDYOL", "SHOPIFY", "HEPSIBURADA", "N11", "PAZARAMA", "PTTAVM"];

    internal static bool TryProductPlatformFilter(string value, out string platformCode, out string platformState)
    {
        var parts = value.Split(':', 2, StringSplitOptions.TrimEntries);
        platformCode = parts.Length == 2 ? parts[0].ToUpperInvariant() : string.Empty;
        platformState = parts.Length == 2 ? parts[1].ToUpperInvariant() : string.Empty;
        return (ProductFilterPlatformCodes.Contains(platformCode) || platformCode == AllPlatformsFilterCode)
            && platformState is "ACTIVE" or "PARTIAL" or "PASSIVE" or ProductListingHealth.NotFound or ProductListingHealth.OffSale or ProductListingHealth.Error or ProductListingHealth.Waiting;
    }

    // The products whose enabled publication on one of the marketplace's active connections is in one of these states,
    // or has a listing in it (a refused colour card's listing REJECTED under an imported profile).
    private async Task<HashSet<Guid>> PlatformFlaggedProductIdsAsync(Guid tenantId, string platformCode, IReadOnlyCollection<Guid> productIds, IReadOnlyCollection<string> statuses, CancellationToken cancellationToken)
    {
        if (productIds.Count == 0) return [];
        var ids = productIds.ToArray();
        var byProfile = await PlatformFlaggedByProfile(tenantId, platformCode, db.Products.Where(product => product.TenantId == tenantId && ids.Contains(product.Id)).Select(product => product.Id), statuses).ToListAsync(cancellationToken);
        var byListing = await PlatformFlaggedByListing(tenantId, platformCode, db.Products.Where(product => product.TenantId == tenantId && ids.Contains(product.Id)).Select(product => product.Id), statuses).ToListAsync(cancellationToken);
        return [.. byProfile, .. byListing];
    }

    private IQueryable<Guid> PlatformActiveConnectionIds(Guid tenantId, string platformCode) => db.PlatformConnections
        .Where(connection => connection.TenantId == tenantId && connection.PlatformCode == platformCode && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED"))
        .Select(connection => connection.Id);

    // The products (of productIds) whose enabled publication on one of the marketplace's active connections is in one of
    // these states (KATALOG-10: one query, run as it is by the in-memory reference and inside the database filter).
    private IQueryable<Guid> PlatformFlaggedByProfile(Guid tenantId, string platformCode, IQueryable<Guid> productIds, IReadOnlyCollection<string> statuses)
    {
        var states = statuses.ToArray();
        var connectionIds = PlatformActiveConnectionIds(tenantId, platformCode);
        return db.ChannelListingProfiles.AsNoTracking()
            .Where(profile => profile.TenantId == tenantId && profile.Enabled && connectionIds.Contains(profile.ConnectionId) && productIds.Contains(profile.ProductId) && states.Contains(profile.ActualStatus))
            .Select(profile => profile.ProductId);
    }

    // The products (of productIds) with a listing in one of these states under an enabled publication there. A refused
    // variant whose card's update is on its way was sent again (the list mark's "Onaya Gönderildi"): it is waiting, not
    // failed, until the marketplace answers.
    private IQueryable<Guid> PlatformFlaggedByListing(Guid tenantId, string platformCode, IQueryable<Guid> productIds, IReadOnlyCollection<string> statuses)
    {
        var states = statuses.ToArray();
        var connectionIds = PlatformActiveConnectionIds(tenantId, platformCode);
        var inFlight = ProductListingHealth.UpdateInFlightStatuses.ToArray();
        var waiting = states.Contains(ImportedApprovalStates.Pending);
        return from listing in db.ChannelListingVariants.AsNoTracking()
               join profile in db.ChannelListingProfiles.AsNoTracking() on new { listing.TenantId, Id = listing.ProfileId } equals new { profile.TenantId, profile.Id }
               where listing.TenantId == tenantId && profile.Enabled && connectionIds.Contains(profile.ConnectionId) && productIds.Contains(profile.ProductId)
                   && (states.Contains(listing.ActualStatus) && !(listing.ActualStatus == ImportedApprovalStates.Rejected && inFlight.Contains(profile.ActualStatus))
                       || waiting && listing.ActualStatus == ImportedApprovalStates.Rejected && inFlight.Contains(profile.ActualStatus))
               select profile.ProductId;
    }

    private Guid Decode(string? cursor) => cursors.TryDecode(cursor, out var id) ? id : throw new ArgumentException("Cursor geçersiz veya süresi dolmuş.", nameof(cursor));
    private PageResult<TView> Page<TEntity, TView>(List<TEntity> rows, int limit, Func<TEntity, TView> map) where TEntity : class { var hasMore = rows.Count > limit; var items = rows.Take(limit).Select(map).ToList(); var next = hasMore ? cursors.Encode((Guid)typeof(TEntity).GetProperty("Id")!.GetValue(rows[limit - 1])!) : null; return new(items, next, hasMore); }
    // Shared catalog key (CatalogKeyNormalizer) for codes, names and option keys; attribute values allow 320.
    private static string Normalize(string value) => CatalogKeyNormalizer.Key(value);
    private static string NormalizeValue(string value) => CatalogKeyNormalizer.Key(value, 320);
    private static string? NormalizeBarcode(string? value) => CatalogKeyNormalizer.Key(value) is { Length: > 0 } key ? key : null;
    private static string[] LookupKeys(string? value, int maximum = CatalogKeyNormalizer.DefaultMaximum) => CatalogKeyNormalizer.LookupKeys(value, maximum);
    // Attribute codes are identifiers chosen by the user, not matching keys; they keep their old form.
    private static string NormalizeCode(string value) => value.Trim().ToUpperInvariant();
    private static string NormalizeRequirementRole(string? value) => string.Equals(value?.Trim(), "OPTION", StringComparison.OrdinalIgnoreCase) ? "OPTION" : "ATTRIBUTE";
    internal static bool IsWebColorAttributeName(string? value)
    {
        var normalized = value?.Replace(" ", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal).Replace("_", "", StringComparison.Ordinal).ToUpperInvariant();
        return normalized is "WEBCOLOR" or "WEBCOLOUR" or "WEBRENK";
    }
    private const string LikeEscape = "\\";
    internal static string EscapeLike(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);
    private static string? NullTrim(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static string Signature(IReadOnlyDictionary<string, string>? options) => VariantOptionSignature.Build(options, empty: "-");
    private static bool TryAttributeType(string value, out AttributeDataType result) { result = value.Trim().ToUpperInvariant() switch { "TEXT" => AttributeDataType.Text, "NUMBER" => AttributeDataType.Number, "SINGLE_SELECT" => AttributeDataType.SingleSelect, "MULTI_SELECT" => AttributeDataType.MultiSelect, "BOOLEAN" => AttributeDataType.Boolean, _ => (AttributeDataType)(-1) }; return Enum.IsDefined(result); }
    private static bool TryProductStatus(string value, out ProductStatus result) => Enum.TryParse(value, true, out result);
    private static CategoryView MapCategory(Category value) => new(value.Id, value.ParentId, value.Name, value.Path, value.Depth, value.IsLeaf, value.IsActive, value.Version);
    private static BrandView MapBrand(Brand value) => new(value.Id, value.Name, value.IsActive, value.Version);
    private static AttributeView MapAttribute(AttributeDefinition value, IEnumerable<AttributeValue> values, IReadOnlyList<string>? roles = null) => new(value.Id, value.Code, value.Name, value.DataType switch { AttributeDataType.SingleSelect => "SINGLE_SELECT", AttributeDataType.MultiSelect => "MULTI_SELECT", _ => value.DataType.ToString().ToUpperInvariant() }, value.SelectionMode, value.Unit, value.IsActive, value.Version, values.Select(x => new AttributeValueView(x.Id, x.Value, x.SortOrder, x.IsActive)).ToList(), roles);
    private static ListingProfileView MapProfile(ChannelListingProfile value) => new(value.Id, value.ProductId, value.ConnectionId, value.TitleOverride, value.DescriptionOverride, value.ExternalCategoryId, value.ExternalBrandId, value.DeliveryTimeDays, value.Enabled, value.DesiredStatus, value.ActualStatus, value.Version);
    // KATALOG-4: the status a product create or save asks for. Null keeps the card's (a create: draft); ACTIVE, ARCHIVED or
    // DRAFT in any case; any other text is refused rather than read as a draft.
    internal const string StatusInvalidMessage = "Durum ACTIVE, ARCHIVED veya DRAFT olmalıdır.";
    internal static bool TryParseEditorStatus(string? value, out ProductStatus? status)
    {
        status = null;
        if (value is null) return true;
        switch (value.Trim().ToUpperInvariant())
        {
            case "ACTIVE": status = ProductStatus.Active; return true;
            case "ARCHIVED": status = ProductStatus.Archived; return true;
            case "DRAFT": status = ProductStatus.Draft; return true;
            default: return false;
        }
    }

    private static ServiceResult<T> Invalid<T>(string field, string message) => ServiceResult<T>.Fail("VALIDATION_FAILED", message, 422, new Dictionary<string, string[]> { [field] = [message] });
    private static ServiceResult<T> NotFound<T>() => ServiceResult<T>.Fail("RESOURCE_NOT_FOUND", "Kayıt bulunamadı.", 404);
    private static ServiceResult<T> Conflict<T>(string code, string message) => ServiceResult<T>.Fail(code, message, 409);
    // A code clash names each code and the card holding it; the editor marks the rows from the field errors.
    private static ServiceResult<T> CodeConflict<T>(string code, string lead, IReadOnlyCollection<VariantCodeAvailability.TakenVariantCode> taken)
    {
        var (message, fields) = VariantCodeAvailability.Describe(lead, taken);
        return ServiceResult<T>.Fail(code, message, 409, fields);
    }
    private static ServiceResult<T> Precondition<T>(long version) => ServiceResult<T>.Fail("CONCURRENCY_CONFLICT", "Kayıt siz düzenlerken başka bir işlemle güncellendi. Sayfayı yenileyip tekrar deneyin.", 412);
}
