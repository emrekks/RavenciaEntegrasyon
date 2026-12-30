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

    private readonly WebColorIssues webColorIssues = new();

    private ListingWebColor? listingWebColor;
    public ListingWebColor ListingWebColor => listingWebColor ??= new(db, timeProvider, this, webColorIssues);

    // The run's reference read.
    private Task<bool> SyncReferences(Guid tenantId, Guid connectionId, string payloadJson, string correlationId, CancellationToken cancellationToken) =>
        referenceSync.SyncReferences(tenantId, connectionId, payloadJson, correlationId, cancellationToken, mayReuse: true);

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
        string codePrefix = "TRD", bool keepPanelRequirements = false, bool reopenClosed = true)
    {
        var attribute = await ImportedAttributeDefinition.EnsureAsync(db, timeProvider, tenantId, remoteCategory, remoteAttribute, values, importedAttributeLibrary, codePrefix, keepPanelRequirements, cancellationToken);
        var role = await EnsureAttributeRequirementAsync(tenantId, category, remoteAttribute, attribute, keepPanelRequirements, cancellationToken);
        await EnsureAttributeMappingAsync(tenantId, connectionId, remoteCategory, attributeSnapshot, remoteAttribute, attribute, cancellationToken);

        // Web Color is a marketplace presentation field, not a second local
        // option group. Its many-to-one value mapping is maintained explicitly
        // in the mapping workspace (for example Mürdüm -> Mor), so importing
        // the remote list must not create marketplace-named values under the
        // panel's Renk attribute or overwrite those custom mappings.
        if (IsWebColorOptionKey(remoteAttribute.Name))
            return new LocalCategoryAttribute(attribute, remoteAttribute, values, role);

        // A text (or number) attribute the panel keeps takes no list; its value is written as text (UpsertProductAttributeAssignments).
        if (values.Count == 0 || role != "OPTION" && !ImportedAttributeDefinition.TakesListValues(attribute)) return new LocalCategoryAttribute(attribute, remoteAttribute, values, role);
        await EnsureAttributeValuesAsync(tenantId, connectionId, remoteCategory, remoteAttribute, attribute, values, reopenClosed, cancellationToken);
        return new LocalCategoryAttribute(attribute, remoteAttribute, values, role);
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

    // The field's values under the attribute, and their value mappings where the value scope has a current snapshot. A value the owner
    // removed stays removed, its mapping untouched, unless reopenClosed (VD3-2).
    private async Task EnsureAttributeValuesAsync(Guid tenantId, Guid connectionId, ReferenceItem remoteCategory, ReferenceItem remoteAttribute,
        AttributeDefinition attribute, IReadOnlyList<ReferenceItem> values, bool reopenClosed, CancellationToken cancellationToken)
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
        // 25-2: names the shared key cannot tell apart are one panel value (one row per key), and one of them names and maps it: the one
        // with the panel value's size marks (SizeMarks: 36 is not 36") that SameNamedReference picks. The others are left to the owner.
        var byName = await SameNamedReference.ReadAsync(db, tenantId, connectionId, remoteAttribute.ExternalId, values, SizeMarks.ValueKey, cancellationToken);
        foreach (var remoteValue in values)
        {
            var normalizedValue = NormalizeCatalogKey(remoteValue.Name, 320);
            var valueKeys = CatalogLookupKeys(remoteValue.Name, 320);
            var value = db.AttributeValues.Local.FirstOrDefault(x => x.TenantId == tenantId && x.AttributeId == attribute.Id && CatalogKeyNormalizer.SameKey(x.NormalizedValue, normalizedValue, 320))
                ?? storedValues.Track(storedValues.First(valueKeys, normalizedValue));
            if (value is { IsActive: false } && !reopenClosed) continue;
            // A value the panel does not hold yet is opened by the name without a mark when the list has both.
            var panelName = value?.Value ?? (SizeMarks.Of(remoteValue.Name).Length == 0 ? null : values.FirstOrDefault(x => SizeMarks.ValueKey(x.Name) == $"{normalizedValue}\n"))?.Name ?? remoteValue.Name;
            var namesValue = normalizedValue.Length == 0 || byName.Find(SizeMarks.ValueKey(panelName), panelName)?.ExternalId == remoteValue.ExternalId;
            if (value is null && namesValue)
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
            else if (value is not null)
            {
                if (namesValue) (value.Value, value.SortOrder) = (Short(remoteValue.Name, 320), remoteValue.SortOrder ?? value.SortOrder);
                value.IsActive = true;
                value.BumpVersion();
            }
            if (valueSnapshot is null || storedMappings is null) continue;
            var valueMapping = value is null ? null
                : db.AttributeValueMappings.Local.FirstOrDefault(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.LocalId == value.Id && x.ScopeExternalId == valueScope && x.ExternalId == remoteValue.ExternalId)
                ?? storedMappings.Track(storedMappings.Exact(value.Id, remoteValue.ExternalId));
            valueMapping ??= db.AttributeValueMappings.Local.FirstOrDefault(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ScopeExternalId == valueScope && x.ExternalId == remoteValue.ExternalId)
                ?? storedMappings.Track(storedMappings.FirstByLocalId(remoteValue.ExternalId));
            if (valueMapping is null)
            {
                // 25-4: a panel value already mapped to a value of this list keeps that choice; its namesake is not put beside it, where
                // the newer mapping would be the one sent (ProductPublicationComposer.ChooseExternalValue).
                if (value is null || !namesValue || storedMappings.HasChoice(value.Id, valueSnapshot.Id)) continue;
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
            }
            else
            {
                // The time of the choice decides between several mappings of one value: a verified one met again keeps its own.
                if (valueMapping.Status != "VERIFIED" || valueMapping.VerifiedAt is null) valueMapping.VerifiedAt = timeProvider.GetUtcNow();
                valueMapping.SnapshotId = valueSnapshot.Id;
                valueMapping.ExternalId = remoteValue.ExternalId;
                valueMapping.Status = "VERIFIED";
                valueMapping.BumpVersion();
            }
        }
    }
}
