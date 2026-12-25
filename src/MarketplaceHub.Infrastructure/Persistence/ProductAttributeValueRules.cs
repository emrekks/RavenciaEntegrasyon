using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// What a category attribute value may be (the definition is the tenant's and active, the value is the attribute's own, one
// value unless it is a multiple choice, one typed value that fits the data type): moved as it was from
// ProductEditorSaveService so the editor's save and the one-attribute write (ProductBulkAttributeService) refuse alike.
internal static class ProductAttributeValueRules
{
    // KATALOG-9: the attribute definitions and selection values a save names, read once for all its rows (two queries)
    // instead of once per row and once per value.
    internal sealed record Lookup(Dictionary<Guid, AttributeDefinition> Definitions, HashSet<(Guid AttributeId, Guid ValueId)> Values);

    internal static async Task<Lookup> LookupAsync(AppDbContext db, Guid tenantId, IEnumerable<ProductAttributeCommand> assignments, CancellationToken cancellationToken)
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

    internal static async Task<ServiceError?> ValidateAsync(AppDbContext db, Guid tenantId, IReadOnlyList<ProductAttributeCommand> assignments, CancellationToken cancellationToken, Lookup? lookup = null)
    {
        if (assignments.Count == 0) return null;
        lookup ??= await LookupAsync(db, tenantId, assignments, cancellationToken);
        var ids = assignments.Select(x => x.AttributeId).Distinct().ToArray();
        var definitions = lookup.Definitions;
        if (ids.Any(id => !definitions.ContainsKey(id))) return new("ATTRIBUTE_INVALID", "Etkin olmayan veya bulunmayan ürün özelliği var.", 422,
            new Dictionary<string, string[]> { ["attributes"] = ["Seçilen özelliklerin tümü etkin ve bu çalışma alanında tanımlı olmalıdır."] });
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
            if (count != 1) return new("ATTRIBUTE_TYPED_VALUE_REQUIRED", "Her özellik ataması tam bir tipli değer ister.", 422,
                new Dictionary<string, string[]> { ["attributes"] = ["valueId, textValue, numberValue, booleanValue alanlarından tam biri dolu olmalıdır."] });
            var definition = definitions[assignment.AttributeId];
            var typeMatches = definition.DataType switch
            {
                AttributeDataType.Text => textValue is not null,
                AttributeDataType.Number => assignment.NumberValue is not null,
                AttributeDataType.Boolean => assignment.BooleanValue is not null,
                AttributeDataType.SingleSelect or AttributeDataType.MultiSelect => assignment.ValueId is not null,
                _ => false
            };
            if (!typeMatches) return new("ATTRIBUTE_TYPE_MISMATCH", "Özellik değeri tanımlı veri tipiyle eşleşmiyor.", 422);
            if (assignment.ValueId is Guid valueId && !lookup.Values.Contains((assignment.AttributeId, valueId))) return new("ATTRIBUTE_VALUE_INVALID", "Seçim değeri özelliğe ait veya etkin değil.", 422);
        }
        return null;
    }
}
