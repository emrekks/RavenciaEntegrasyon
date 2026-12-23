using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// ISLEYICI-9 stage 3d step 1 (16 Nov 2026): the catalog attribute machinery the product import and the catalog structure
// import share, moved out of the job processor as it was: the reference snapshots a read needs (read through the run's
// ReferenceSyncService, round 10 step 2; before that a delegate to the processor's reference read), the
// category attribute contexts, the mapped categories, attributes and values, the web colour value mappings, the product
// attribute assignments, and the option-key and catalog-key helpers. Mappings stay the user's: the machinery uses the
// mappings the user made and the marketplace's own lists; it looks no brand or category up by name.
internal sealed partial class CatalogAttributeService(
    AppDbContext db,
    TimeProvider timeProvider,
    ReferenceSyncService referenceSync,
    JobRunContext run)
{
    public JobRunContext Run => run;

    // The run's reference read.
    private Task<bool> SyncReferences(Guid tenantId, Guid connectionId, string payloadJson, string correlationId, CancellationToken cancellationToken) =>
        referenceSync.SyncReferences(tenantId, connectionId, payloadJson, correlationId, cancellationToken);

    internal static bool IsWebColorOptionKey(string value)
    {
        var normalized = NormalizeCatalogKey(value, 320).Replace("-", "", StringComparison.Ordinal);
        return normalized is "WEBCOLOR" or "WEBCOLOUR" or "WEBRENK";
    }

    internal static string? VariantOptionAxis(string value)
    {
        if (IsColorOptionKey(value)) return "COLOR";
        if (IsSizeOptionKey(value)) return "SIZE";
        return null;
    }

    internal static string? ObservedVariantValueAxis(string value) => VariantOptionAxis(value);

    internal static bool IsColorOptionKey(string value)
    {
        var normalized = NormalizeCatalogKey(value, 320).Replace(" ", "", StringComparison.Ordinal);
        return normalized is "RENK" or "COLOR" or "COLOUR";
    }

    internal static bool IsRealColorOptionKey(string value) => IsColorOptionKey(value) && !IsWebColorOptionKey(value);

    internal static bool IsSizeOptionKey(string value)
    {
        var normalized = NormalizeCatalogKey(value, 320).Replace(" ", "", StringComparison.Ordinal);
        return normalized is "BEDEN" or "SIZE" or "SIZ" or "NUMARA" or "NUMBER";
    }

    internal static string CategoryLeafName(string? name, string? path)
    {
        var source = string.IsNullOrWhiteSpace(path) ? name : path;
        var segments = source?.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
        return Short(segments.Length > 0 ? segments[^1] : name, 160);
    }

    internal static string Short(string? value, int maximum) => string.IsNullOrWhiteSpace(value) ? "" : value.Trim().Length <= maximum ? value.Trim() : value.Trim()[..maximum];

    // The shared catalog key (CatalogKeyNormalizer); the panel uses the same one, so SKU, barcode, option,
    // brand and category keys written here and there agree.
    internal static string NormalizeCatalogKey(string? value, int maximum) => CatalogKeyNormalizer.Key(value, maximum);

    internal static string[] CatalogLookupKeys(string? value, int maximum = CatalogKeyNormalizer.DefaultMaximum) => CatalogKeyNormalizer.LookupKeys(value, maximum);

    internal static bool IsVariantOptionName(string value) => VariantOptionAxis(value) is not null;

    internal static bool IsCatalogProductOption(LocalCategoryAttribute mapped, string remoteName) =>
        mapped.Role == "OPTION" || IsVariantOptionName(remoteName);

    internal static bool TryGetMappedAttribute(IReadOnlyDictionary<string, LocalCategoryAttribute> attributes, string remoteName, out LocalCategoryAttribute mapped)
    {
        if (attributes.TryGetValue(NormalizeCatalogKey(remoteName, 320), out var direct)
            && (IsWebColorOptionKey(remoteName) || !IsWebColorOptionKey(direct.Remote.Name)))
        {
            mapped = direct;
            return true;
        }

        var axis = VariantOptionAxis(remoteName);
        if (axis is null)
        {
            mapped = null!;
            return false;
        }

        var wantsWebColor = IsWebColorOptionKey(remoteName);
        mapped = attributes.Values
            .Where(item => VariantOptionAxis(item.Remote.Name) == axis || VariantOptionAxis(item.Definition.Name) == axis)
            .OrderByDescending(item => IsWebColorOptionKey(item.Remote.Name) == wantsWebColor)
            .ThenByDescending(item => item.Role == "OPTION")
            .FirstOrDefault()!;
        // If the feed contains the real Renk field but only Web Color is
        // mapped locally, do not silently replace the real value with the
        // marketplace presentation value. The caller can preserve the raw
        // Renk value instead.
        if (mapped is not null && !wantsWebColor && IsWebColorOptionKey(mapped.Remote.Name))
        {
            mapped = null!;
            return false;
        }
        return mapped is not null;
    }

    private Task RecordIssue(Guid tenantId, string key, string code, string summary, CancellationToken cancellationToken) =>
        new IssueRecorder(db).RecordAsync(tenantId, key, code, summary, timeProvider.GetUtcNow(), cancellationToken);

    internal async Task<LocalCategoryAttribute> EnsureMappedAttribute(
        Guid tenantId,
        Guid connectionId,
        Category category,
        ReferenceItem remoteCategory,
        ReferenceSnapshot attributeSnapshot,
        ReferenceItem remoteAttribute,
        IReadOnlyList<ReferenceItem> values,
        IDictionary<string, AttributeDefinition> importedAttributeLibrary,
        CancellationToken cancellationToken,
        string codePrefix = "TRD",
        bool keepPanelRequirements = false)
    {
        var attribute = await EnsureAttributeDefinitionAsync(tenantId, remoteCategory, remoteAttribute, values, importedAttributeLibrary, codePrefix, cancellationToken);
        var role = await EnsureAttributeRequirementAsync(tenantId, category, remoteAttribute, attribute, keepPanelRequirements, cancellationToken);
        await EnsureAttributeMappingAsync(tenantId, connectionId, remoteCategory, attributeSnapshot, remoteAttribute, attribute, cancellationToken);

        // Web Color is a marketplace presentation field, not a second local
        // option group. Its many-to-one value mapping is maintained explicitly
        // in the mapping workspace (for example Mürdüm -> Mor), so importing
        // the remote list must not create marketplace-named values under the
        // panel's Renk attribute or overwrite those custom mappings.
        if (IsWebColorOptionKey(remoteAttribute.Name))
            return new LocalCategoryAttribute(attribute, remoteAttribute, values, role);

        if (values.Count == 0) return new LocalCategoryAttribute(attribute, remoteAttribute, values, role);
        await EnsureAttributeValuesAsync(tenantId, connectionId, remoteCategory, remoteAttribute, attribute, values, cancellationToken);
        return new LocalCategoryAttribute(attribute, remoteAttribute, values, role);
    }

    // The panel attribute a marketplace field lands on: the one the import already chose for its name, one of the same name,
    // one of the same code or of the same option axis, else a new one; a Web Color field retires the legacy ones.
    private async Task<AttributeDefinition> EnsureAttributeDefinitionAsync(Guid tenantId, ReferenceItem remoteCategory, ReferenceItem remoteAttribute,
        IReadOnlyList<ReferenceItem> values, IDictionary<string, AttributeDefinition> importedAttributeLibrary, string codePrefix, CancellationToken cancellationToken)
    {
        var optionAxis = VariantOptionAxis(remoteAttribute.Name);
        var canonicalName = IsWebColorOptionKey(remoteAttribute.Name) ? "Renk" : optionAxis switch
        {
            "COLOR" => "Renk",
            "SIZE" => "Beden",
            _ => Short(remoteAttribute.Name, 160)
        };
        var code = Short($"{codePrefix}_{remoteCategory.ExternalId}_{remoteAttribute.ExternalId}", 96);
        var dataType = values.Count > 0
            ? (remoteAttribute.AllowsMultipleValues == true ? AttributeDataType.MultiSelect : AttributeDataType.SingleSelect)
            : AttributeDataType.Text;
        var attributeKey = NormalizeCatalogKey(canonicalName, 160);
        var attribute = importedAttributeLibrary.TryGetValue(attributeKey, out var sharedAttribute)
            ? sharedAttribute
            : db.AttributeDefinitions.Local.FirstOrDefault(x => x.TenantId == tenantId && x.IsActive && NormalizeCatalogKey(x.Name, 160) == attributeKey)
                ?? (await db.AttributeDefinitions
                    .Where(x => x.TenantId == tenantId && x.IsActive)
                    .OrderBy(x => x.CreatedAt)
                    .ThenBy(x => x.Id)
                    .ToListAsync(cancellationToken))
                    .FirstOrDefault(x => NormalizeCatalogKey(x.Name, 160) == attributeKey)
                ?? db.AttributeDefinitions.Local.FirstOrDefault(x => x.TenantId == tenantId && x.Code == code)
                ?? await db.AttributeDefinitions.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Code == code, cancellationToken);
        if (values.Count == 0 && attribute is not null && (attribute.DataType is AttributeDataType.SingleSelect or AttributeDataType.MultiSelect))
            dataType = attribute.DataType;
        if (attribute is null && optionAxis is not null)
        {
            var existingAttributes = await db.AttributeDefinitions
                .Where(x => x.TenantId == tenantId && x.IsActive)
                .OrderBy(x => x.CreatedAt)
                .ToListAsync(cancellationToken);
            attribute = db.AttributeDefinitions.Local.FirstOrDefault(x => x.TenantId == tenantId && x.IsActive && VariantOptionAxis(x.Name) == optionAxis)
                ?? existingAttributes.FirstOrDefault(x => VariantOptionAxis(x.Name) == optionAxis);
        }
        if (attribute is null)
        {
            attribute = new AttributeDefinition
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                Code = code,
                Name = canonicalName,
                DataType = dataType,
                SelectionMode = dataType == AttributeDataType.MultiSelect ? "MULTI" : dataType == AttributeDataType.SingleSelect
                ? "SINGLE" : null,
                IsActive = true,
                CreatedAt = timeProvider.GetUtcNow(),
                UpdatedAt = timeProvider.GetUtcNow(),
                Version = 1
            };
            db.AttributeDefinitions.Add(attribute);
        }
        else
        {
            attribute.Name = canonicalName;
            attribute.DataType = dataType;
            attribute.SelectionMode = dataType == AttributeDataType.MultiSelect ? "MULTI" : dataType == AttributeDataType.SingleSelect ? "SINGLE" : null;
            attribute.IsActive = true;
            attribute.UpdatedAt = timeProvider.GetUtcNow();
            attribute.BumpVersion();
        }
        importedAttributeLibrary[attributeKey] = attribute;

        if (IsWebColorOptionKey(remoteAttribute.Name))
        {
            var legacyColorAttributes = await db.AttributeDefinitions
                .Where(x => x.TenantId == tenantId && x.IsActive && x.Id != attribute.Id)
                .ToListAsync(cancellationToken);
            foreach (var legacyColorAttribute in legacyColorAttributes.Where(x => IsWebColorOptionKey(x.Name)))
            {
                legacyColorAttribute.IsActive = false;
                legacyColorAttribute.UpdatedAt = timeProvider.GetUtcNow();
                legacyColorAttribute.BumpVersion();
            }
        }
        return attribute;
    }

    // The category's requirement of the attribute, opened or refreshed. Returns its role. With keepPanelRequirements (an
    // observe-only read: n11, Pazarama, Hepsiburada, PTT AVM) the panel category keeps its own rule: a stored requirement is not
    // touched, and a field new to it is opened as optional, so a product save never starts asking for what it did not ask for
    // before. A category this very read opens has no rule of its own yet and takes the marketplace's.
    private async Task<string> EnsureAttributeRequirementAsync(Guid tenantId, Category category, ReferenceItem remoteAttribute, AttributeDefinition attribute,
        bool keepPanelRequirements, CancellationToken cancellationToken)
    {
        // The same canonical option can be represented by multiple marketplace
        // fields. Reuse a requirement already added in this import context
        // before querying the database, otherwise two pending inserts can
        // violate the category/attribute uniqueness constraint on SaveChanges.
        var requirement = db.CategoryAttributeRequirements.Local.FirstOrDefault(x =>
                x.TenantId == tenantId
                && x.CategoryId == category.Id
                && x.AttributeId == attribute.Id)
            ?? await db.CategoryAttributeRequirements.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.CategoryId == category.Id && x.AttributeId == attribute.Id, cancellationToken);
        // Web Color may share the panel Renk source with the real Renk
        // option. Never let that presentation field demote an existing
        // variant-option requirement to a plain attribute.
        var role = requirement?.Role == "OPTION" || IsVariantOptionName(remoteAttribute.Name) ? "OPTION" : "ATTRIBUTE";
        if (requirement is null)
            db.CategoryAttributeRequirements.Add(new CategoryAttributeRequirement
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                CategoryId = category.Id,
                AttributeId = attribute.Id,
                IsRequired = remoteAttribute.IsRequired == true && (!keepPanelRequirements || db.Entry(category).State == EntityState.Added),
                AllowsCustomValue = remoteAttribute.AllowsCustomValue == true,
                IsPanelScoped = true,
                DisplayOrder = remoteAttribute.SortOrder ?? 0,
                Role = role,
                Version = 1
            });
        else if (!keepPanelRequirements)
        {
            requirement.IsRequired = remoteAttribute.IsRequired == true;
            requirement.AllowsCustomValue = remoteAttribute.AllowsCustomValue == true;
            requirement.DisplayOrder = remoteAttribute.SortOrder ?? requirement.DisplayOrder;
            requirement.Role = role;
            requirement.IsPanelScoped = true;
            requirement.BumpVersion();
        }
        return role;
    }

    // The attribute mapping of the marketplace field in its category, opened or verified again.
    private async Task EnsureAttributeMappingAsync(Guid tenantId, Guid connectionId, ReferenceItem remoteCategory, ReferenceSnapshot attributeSnapshot,
        ReferenceItem remoteAttribute, AttributeDefinition attribute, CancellationToken cancellationToken)
    {
        // Several fields (the real color slicer and Web Color) can share one panel attribute, so both mappings stay, pending in this
        // batch or not; two attributes never share a field (AttributeFieldHolders.ImportLeavesFieldAsync, UX_attribute_mappings_field).
        var attributeMapping = db.AttributeMappings.Local.FirstOrDefault(x =>
                x.TenantId == tenantId
                && x.ConnectionId == connectionId
                && x.LocalId == attribute.Id
                && x.ScopeExternalId == remoteCategory.ExternalId
                && x.ExternalId == remoteAttribute.ExternalId)
            ?? await db.AttributeMappings.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId
                && x.LocalId == attribute.Id && x.ScopeExternalId == remoteCategory.ExternalId && x.ExternalId == remoteAttribute.ExternalId,
                cancellationToken);
        if (await AttributeFieldHolders.ImportLeavesFieldAsync(db, timeProvider.GetUtcNow(), tenantId, connectionId, remoteCategory, remoteAttribute, attribute, attributeMapping, cancellationToken)) return;
        if (attributeMapping is null)
            db.AttributeMappings.Add(new AttributeMapping
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ConnectionId = connectionId,
                SnapshotId = attributeSnapshot.Id,
                LocalId = attribute.Id,
                ScopeExternalId = remoteCategory.ExternalId,
                ExternalId = remoteAttribute.ExternalId,
                Status = "VERIFIED",
                Source = MappingSources.Import,
                VerifiedAt = timeProvider.GetUtcNow(),
                Version = 1
            });
        else
        {
            attributeMapping.SnapshotId = attributeSnapshot.Id;
            attributeMapping.ExternalId = remoteAttribute.ExternalId;
            attributeMapping.Status = "VERIFIED";
            attributeMapping.VerifiedAt = timeProvider.GetUtcNow();
            attributeMapping.BumpVersion();
        }
    }

    // The field's values under the attribute, and their value mappings where the value scope has a current snapshot.
    private async Task EnsureAttributeValuesAsync(Guid tenantId, Guid connectionId, ReferenceItem remoteCategory, ReferenceItem remoteAttribute,
        AttributeDefinition attribute, IReadOnlyList<ReferenceItem> values, CancellationToken cancellationToken)
    {
        // The attribute's stored values, its value scope's current snapshot and the scope's stored value mappings are read
        // once for the whole value list (a Trendyol attribute can list hundreds of values and the import rebuilds every
        // category context per model, live 12 Nov 2026: ~4,000 queries per model). Each value below picks from them what
        // its own queries used to return (StoredAttributeValues); nothing in this loop saves, so the rows stay as read.
        var valueScope = $"{remoteCategory.ExternalId}/{remoteAttribute.ExternalId}";
        var storedValues = await StoredAttributeValues.ReadAsync(db, tenantId, attribute.Id, values.SelectMany(remoteValue => CatalogLookupKeys(remoteValue.Name, 320)), cancellationToken);
        var valueSnapshot = await db.ReferenceSnapshots.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == "ATTRIBUTE_VALUES"
                && x.ScopeExternalId == valueScope && x.IsCurrent)
            .OrderByDescending(x => x.FetchedAt).FirstOrDefaultAsync(cancellationToken);
        var storedMappings = valueSnapshot is null
            ? null
            : await StoredAttributeValueMappings.ReadAsync(db, tenantId, connectionId, valueScope, cancellationToken);
        foreach (var remoteValue in values)
        {
            var normalizedValue = NormalizeCatalogKey(remoteValue.Name, 320);
            var valueKeys = CatalogLookupKeys(remoteValue.Name, 320);
            var value = db.AttributeValues.Local.FirstOrDefault(x => x.TenantId == tenantId && x.AttributeId == attribute.Id && CatalogKeyNormalizer.SameKey(x.NormalizedValue, normalizedValue, 320))
                ?? storedValues.Track(storedValues.First(valueKeys, normalizedValue));
            if (value is null)
            {
                value = new AttributeValue
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenantId,
                    AttributeId = attribute.Id,
                    Value = Short(remoteValue.Name, 320),
                    NormalizedValue = normalizedValue,
                    SortOrder = remoteValue.SortOrder ?? 0,
                    IsActive = true,
                    Version = 1
                };
                db.AttributeValues.Add(value);
            }
            else
            {
                value.Value = Short(remoteValue.Name, 320);
                value.SortOrder = remoteValue.SortOrder ?? value.SortOrder;
                value.IsActive = true;
                value.BumpVersion();
            }
            if (valueSnapshot is null || storedMappings is null) continue;
            var valueMapping = db.AttributeValueMappings.Local.FirstOrDefault(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.LocalId == value.Id && x.ScopeExternalId == valueScope && x.ExternalId == remoteValue.ExternalId)
                ?? storedMappings.Track(storedMappings.Exact(value.Id, remoteValue.ExternalId));
            valueMapping ??= db.AttributeValueMappings.Local.FirstOrDefault(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ScopeExternalId == valueScope && x.ExternalId == remoteValue.ExternalId)
                ?? storedMappings.Track(storedMappings.FirstByLocalId(remoteValue.ExternalId));
            if (valueMapping is null)
                db.AttributeValueMappings.Add(new AttributeValueMapping
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenantId,
                    ConnectionId = connectionId,
                    SnapshotId = valueSnapshot.Id,
                    LocalId = value.Id,
                    ScopeExternalId = valueScope,
                    ExternalId = remoteValue.ExternalId,
                    Status = "VERIFIED",
                    VerifiedAt = timeProvider.GetUtcNow(),
                    Version = 1
                });
            else
            {
                valueMapping.SnapshotId = valueSnapshot.Id;
                valueMapping.ExternalId = remoteValue.ExternalId;
                valueMapping.Status = "VERIFIED";
                valueMapping.VerifiedAt = timeProvider.GetUtcNow();
                valueMapping.BumpVersion();
            }
        }
    }
}
