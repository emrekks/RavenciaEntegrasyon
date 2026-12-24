using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using static MarketplaceHub.Infrastructure.Persistence.CatalogAttributeService;

namespace MarketplaceHub.Infrastructure.Persistence;

// The panel attribute behind a marketplace field a catalog import meets (CatalogAttributeService.EnsureMappedAttribute).
internal static class ImportedAttributeDefinition
{
    // The panel attribute a marketplace field lands on: the one the import already chose for its name, one of the same name,
    // one of the same code or of the same option axis, else a new one; a Web Color field retires the legacy ones.
    // With keepPanelRules (an observe-only read: n11, Pazarama, Hepsiburada, PTT AVM, Shopify) an attribute the panel has keeps its name
    // and its kind: n11 and Pazarama do not say whether a field takes several values, so a multiple choice must not become a single one.
    public static async Task<AttributeDefinition> EnsureAsync(AppDbContext db, TimeProvider timeProvider, Guid tenantId, ReferenceItem remoteCategory, ReferenceItem remoteAttribute,
        IReadOnlyList<ReferenceItem> values, IDictionary<string, AttributeDefinition> importedAttributeLibrary, string codePrefix, bool keepPanelRules, CancellationToken cancellationToken)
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
                SelectionMode = SelectionModeOf(dataType),
                IsActive = true,
                CreatedAt = timeProvider.GetUtcNow(),
                UpdatedAt = timeProvider.GetUtcNow(),
                Version = 1
            };
            db.AttributeDefinitions.Add(attribute);
        }
        else if (!keepPanelRules || !attribute.IsActive)
        {
            if (!keepPanelRules)
                (attribute.Name, attribute.DataType, attribute.SelectionMode) = (canonicalName, dataType, SelectionModeOf(dataType));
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

    internal static bool TakesListValues(AttributeDefinition attribute) => attribute.DataType is AttributeDataType.SingleSelect or AttributeDataType.MultiSelect;

    private static string? SelectionModeOf(AttributeDataType dataType) =>
        dataType == AttributeDataType.MultiSelect ? "MULTI" : dataType == AttributeDataType.SingleSelect ? "SINGLE" : null;
}
