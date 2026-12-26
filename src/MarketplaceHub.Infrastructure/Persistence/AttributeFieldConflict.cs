using System.Globalization;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Two panel attributes mapped to ONE marketplace field of a category would send two values for one field: the publication
// and a mapping save refuse it and name the field, the attributes and the category, so the person can find and fix it. One
// panel attribute mapped to SEVERAL fields of a category is allowed (owner, 17 Dec 2026: Kalıp → Hepsiburada "Kalıp" and
// "Kesim Kalıbı"): each field takes the value through its own value mapping. The answer carries the field, the category
// and the panel attributes, so the panel opens the category fields window on that field.
internal static class AttributeFieldConflict
{
    public const string Code = "ATTRIBUTE_MAPPING_AMBIGUOUS";
    public const string ExternalAttributeKey = PublicationRefusalFields.ExternalAttribute;
    public const string CategoryKey = "categoryExternalId";
    public const string LocalAttributesKey = "localAttributeIds";

    // The first field (by id) that two or more panel attributes are mapped to, or null. Field ids are exact strings, compared
    // Ordinal as UX_attribute_mappings_field compares them (live had no two ids differing only in case, 17 Dec 2026).
    public static IGrouping<string, AttributeMapping>? Find(IEnumerable<AttributeMapping> mappings) =>
        mappings.GroupBy(x => x.ExternalId, StringComparer.Ordinal)
            .Where(group => group.Select(x => x.LocalId).Distinct().Count() > 1)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .FirstOrDefault();

    // A panel attribute's mappings in a stable order (by field id), so a payload with several fields is built the same way
    // every time; one mapping stays the one mapping.
    public static Dictionary<Guid, IReadOnlyList<AttributeMapping>> ByLocalId(IEnumerable<AttributeMapping> mappings) =>
        mappings.GroupBy(x => x.LocalId)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<AttributeMapping>)group.OrderBy(x => x.ExternalId, StringComparer.Ordinal).ToList());

    public static async Task<ServiceResult<T>> RefusalAsync<T>(AppDbContext db, Guid tenantId, Guid connectionId, string platformName, string categoryExternalId,
        IGrouping<string, AttributeMapping> conflict, IEnumerable<ReferenceItem> remoteAttributes, CancellationToken cancellationToken)
    {
        var attributes = await OrderedAttributesAsync(db, tenantId, [.. conflict.Select(x => x.LocalId).Distinct()], cancellationToken);
        var categoryName = await CategoryNameAsync(db, tenantId, connectionId, categoryExternalId, cancellationToken);
        return Refusal<T>(platformName, categoryName, categoryExternalId, conflict.Key, remoteAttributes, attributes);
    }

    // The refusal of a field two panel attributes hold, the attributes named and listed by name, then id, so the same conflict
    // reads the same on every run.
    public static ServiceResult<T> Refusal<T>(string platformName, string categoryName, string categoryExternalId, string fieldExternalId,
        IEnumerable<ReferenceItem> remoteAttributes, IEnumerable<(Guid Id, string Name)> attributes)
    {
        var fieldName = remoteAttributes.FirstOrDefault(x => string.Equals(x.ExternalId, fieldExternalId, StringComparison.Ordinal))?.Name ?? fieldExternalId;
        var ordered = Ordered(attributes);
        return ServiceResult<T>.Fail(Code, Message(platformName, categoryName, fieldName, [.. ordered.Select(x => x.Name)]), 409, Fields(fieldExternalId, categoryExternalId, ordered.Select(x => x.Id)))
            .On(fieldExternalId, fieldName);
    }

    public static IReadOnlyList<(Guid Id, string Name)> Ordered(IEnumerable<(Guid Id, string Name)> attributes) =>
        [.. attributes.OrderBy(x => x.Name, StringComparer.Create(CultureInfo.GetCultureInfo("tr-TR"), false)).ThenBy(x => x.Id)];

    // "Hepsiburada, Tunik kategorisi: 'Kalıp' alanına iki panel özelliği eşli (Kalıp, Kesim). Birini kaldırın."
    public static string Message(string platformName, string categoryName, string fieldName, IReadOnlyList<string> attributeNames)
    {
        var count = attributeNames.Count == 2 ? "iki" : attributeNames.Count.ToString(CultureInfo.InvariantCulture);
        return $"{platformName}, {categoryName} kategorisi: '{fieldName}' alanına {count} panel özelliği eşli ({string.Join(", ", attributeNames)}). Birini kaldırın.";
    }

    // A save that would map a second panel attribute to a field another one already holds.
    public static string TakenMessage(string platformName, string categoryName, string fieldName, string otherAttributeName) =>
        $"{platformName}, {categoryName} kategorisi: '{fieldName}' alanı zaten '{otherAttributeName}' panel özelliğine eşli. Önce o eşlemeyi kaldırın.";

    public static Dictionary<string, string[]> Fields(string externalAttributeId, string categoryExternalId, IEnumerable<Guid> localIds) => new()
    {
        [ExternalAttributeKey] = [externalAttributeId],
        [CategoryKey] = [categoryExternalId],
        [LocalAttributesKey] = [.. localIds.Select(id => id.ToString())]
    };

    public static async Task<IReadOnlyList<string>> AttributeNamesAsync(AppDbContext db, Guid tenantId, IReadOnlyCollection<Guid> localIds, CancellationToken cancellationToken) =>
        [.. (await OrderedAttributesAsync(db, tenantId, localIds, cancellationToken)).Select(x => x.Name)];

    // The names of the panel attributes mapped to a field the category's current list no longer holds, by attribute: read once, and only when there is one.
    public static async Task<IReadOnlyDictionary<Guid, string>> StaleNamesAsync(AppDbContext db, Guid tenantId, IEnumerable<AttributeMapping> mappings, Func<string, bool> holds, CancellationToken cancellationToken)
    {
        Guid[] stale = [.. mappings.Where(mapping => !holds(mapping.ExternalId)).Select(mapping => mapping.LocalId).Distinct()];
        return stale.Length == 0 ? new Dictionary<Guid, string>() : (await OrderedAttributesAsync(db, tenantId, stale, cancellationToken)).ToDictionary(x => x.Id, x => x.Name);
    }

    public static string StaleMessage(string platformName, string attributeName) => $"'{attributeName}' özelliğinin eşlendiği alan {platformName} kategorisinin güncel özellikleri arasında bulunamadı; eşlemeyi yenileyin.";

    // The panel attributes by name (Turkish order), then by id; an attribute not found is named by its id.
    public static async Task<IReadOnlyList<(Guid Id, string Name)>> OrderedAttributesAsync(AppDbContext db, Guid tenantId, IReadOnlyCollection<Guid> localIds, CancellationToken cancellationToken)
    {
        var rows = await db.AttributeDefinitions.AsNoTracking()
            .Where(x => x.TenantId == tenantId && localIds.Contains(x.Id))
            .Select(x => new { x.Id, x.Name })
            .ToListAsync(cancellationToken);
        return Ordered(localIds.Select(id => (Id: id, Name: rows.FirstOrDefault(row => row.Id == id)?.Name.Trim() ?? id.ToString())));
    }

    // The category's name in the store's current category list; its id when the list does not hold it.
    public static async Task<string> CategoryNameAsync(AppDbContext db, Guid tenantId, Guid connectionId, string categoryExternalId, CancellationToken cancellationToken)
    {
        var name = await db.ReferenceEntriesOf(tenantId)
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == "CATEGORIES" && x.ExternalId == categoryExternalId)
            .Join(db.ReferenceSnapshots.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == "CATEGORIES" && x.IsCurrent),
                item => item.SnapshotId, snapshot => snapshot.Id, (item, _) => item.Name)
            .FirstOrDefaultAsync(cancellationToken);
        return string.IsNullOrWhiteSpace(name) ? categoryExternalId : name.Trim();
    }

    // A field's own value refusal, named after the field when the panel attribute feeds several fields (the message alone
    // would not say which one lacks the value); with one field the refusal stays exactly as it was.
    public static ServiceResult<TOut> ForField<TIn, TOut>(ServiceResult<TIn> failed, string fieldName, bool severalFields)
    {
        var error = failed.Error!;
        // A message that already names the field ("'Kalıp' serbest değer kabul etmiyor", "'Kesim Kalıbı: Regular' için …") is not
        // prefixed again.
        var named = error.Message.Contains($"'{fieldName}'", StringComparison.Ordinal) || error.Message.Contains($"'{fieldName}: ", StringComparison.Ordinal);
        var message = severalFields && !named ? $"'{fieldName}' alanı: {error.Message}" : error.Message;
        return ServiceResult<TOut>.Fail(error.Code, message, error.Status, error.FieldErrors);
    }
}
