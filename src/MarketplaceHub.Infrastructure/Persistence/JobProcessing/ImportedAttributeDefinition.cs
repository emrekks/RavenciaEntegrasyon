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
        var canonicalName = CanonicalName(remoteAttribute.Name);
        var code = FieldCode(codePrefix, remoteCategory, remoteAttribute);
        var dataType = values.Count > 0
            ? (remoteAttribute.AllowsMultipleValues == true ? AttributeDataType.MultiSelect : AttributeDataType.SingleSelect)
            : AttributeDataType.Text;
        var attributeKey = NormalizeCatalogKey(canonicalName, 160);
        var attribute = importedAttributeLibrary.TryGetValue(attributeKey, out var sharedAttribute)
            ? sharedAttribute
            : db.AttributeDefinitions.Local.FirstOrDefault(x => x.TenantId == tenantId && x.IsActive && NormalizeCatalogKey(x.Name, 160) == attributeKey);
        // The stored ones of that name, one still in use first; the removed ones are taken last (below).
        var named = attribute is not null ? [] : (await db.AttributeDefinitions.Where(x => x.TenantId == tenantId).OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToListAsync(cancellationToken))
            .Where(x => NormalizeCatalogKey(x.Name, 160) == attributeKey).ToList();
        attribute ??= named.FirstOrDefault(x => x.IsActive)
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
        // One the owner removed under that name opens again rather than a second one beside it (a pull that leaves it closed never asks: LeftClosedAsync).
        attribute ??= named.OrderByDescending(x => x.UpdatedAt).FirstOrDefault();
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

    // VD3-2 (owner, 24 Dec 2026: "Ürün bilgilerini güncelle diye çektiysem marka da gelmeli"): the marketplace fields whose panel attribute
    // the owner removed (Eşleştirmeler), by external id. A pull without "Mevcut Ürün Bilgilerini Güncelle" ticked leaves them out; one with it
    // opens them again. Each comes with that closed attribute (what a removed Renk or Beden still names, CatalogAttributeService). The
    // attribute of a field is looked up in EnsureAsync's order.
    public static async Task<IReadOnlyDictionary<string, AttributeDefinition>> LeftClosedAsync(AppDbContext db, Guid tenantId, ReferenceItem remoteCategory, IReadOnlyCollection<ReferenceItem> fields,
        CancellationToken cancellationToken, string codePrefix = "TRD")
    {
        var stored = await db.AttributeDefinitions.AsNoTracking().Where(x => x.TenantId == tenantId).ToListAsync(cancellationToken);
        if (stored.All(x => x.IsActive)) return new Dictionary<string, AttributeDefinition>();
        var activeNames = stored.Where(x => x.IsActive).Select(x => x.Name).Concat(db.AttributeDefinitions.Local.Where(x => x.TenantId == tenantId && x.IsActive).Select(x => x.Name)).ToList();
        var activeKeys = activeNames.Select(name => NormalizeCatalogKey(name, 160)).ToHashSet(StringComparer.Ordinal);
        var activeAxes = activeNames.Select(VariantOptionAxis).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var closed = stored.Where(x => !x.IsActive).OrderByDescending(x => x.UpdatedAt).ThenBy(x => x.Id).ToList();
        return fields.Select(field => (field.ExternalId, Closed: LeftClosed(field))).Where(x => x.Closed is not null).ToDictionary(x => x.ExternalId, x => x.Closed!, StringComparer.Ordinal);

        AttributeDefinition? LeftClosed(ReferenceItem field)
        {
            var key = NormalizeCatalogKey(CanonicalName(field.Name), 160);
            if (activeKeys.Contains(key)) return null;
            var code = FieldCode(codePrefix, remoteCategory, field);
            if (stored.FirstOrDefault(x => x.Code == code) is { } own) return own.IsActive ? null : own;
            return VariantOptionAxis(field.Name) is { } axis && activeAxes.Contains(axis) ? null : closed.FirstOrDefault(x => NormalizeCatalogKey(x.Name, 160) == key);
        }
    }

    private static string CanonicalName(string fieldName) => IsWebColorOptionKey(fieldName) ? "Renk" : VariantOptionAxis(fieldName) switch
    {
        "COLOR" => "Renk",
        "SIZE" => "Beden",
        _ => Short(fieldName, 160)
    };

    private static string FieldCode(string codePrefix, ReferenceItem remoteCategory, ReferenceItem field) => Short($"{codePrefix}_{remoteCategory.ExternalId}_{field.ExternalId}", 96);

    internal static bool TakesListValues(AttributeDefinition attribute) => attribute.DataType is AttributeDataType.SingleSelect or AttributeDataType.MultiSelect;

    private static string? SelectionModeOf(AttributeDataType dataType) =>
        dataType == AttributeDataType.MultiSelect ? "MULTI" : dataType == AttributeDataType.SingleSelect ? "SINGLE" : null;
}
