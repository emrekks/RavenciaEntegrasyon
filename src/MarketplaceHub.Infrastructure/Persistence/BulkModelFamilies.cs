using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The models behind a bulk write's selected cards (Toplu Değer Ata, the one-attribute write): moved as it was from
// CatalogBulkEditService so both reach the same cards.
internal static class BulkModelFamilies
{
    internal sealed record Card(Guid Id, Guid? BrandId, string Title);
    internal sealed record Family(string Model, IReadOnlyList<Guid> ProductIds);

    // The selected cards grouped by model (one brand and model code), each with every visible colour card of the model. A card without a model code is a model of its own, named by its title.
    internal static async Task<List<Family>> ResolveAsync(AppDbContext db, Guid tenantId, IReadOnlyList<Card> selected, CancellationToken cancellationToken)
    {
        var selectedIds = selected.Select(x => x.Id).ToArray();
        var codes = (await db.ProductVariants.AsNoTracking()
                .Where(x => x.TenantId == tenantId && selectedIds.Contains(x.ProductId) && x.ModelCode != null && x.ModelCode != "")
                .Select(x => new { x.ProductId, x.ModelCode, x.SortOrder, x.Id }).ToListAsync(cancellationToken))
            .GroupBy(x => x.ProductId)
            .ToDictionary(group => group.Key, group => group.OrderBy(x => x.SortOrder).ThenBy(x => x.Id).First().ModelCode!.Trim());
        var candidatesByKey = new Dictionary<string, List<(Guid Id, Guid? BrandId, ProductStatus Status)>>(StringComparer.Ordinal);
        if (codes.Count > 0)
        {
            // KATALOG-8: only the cards that may hold one of the selected keys are read; the key still decides below.
            var candidates = ModelCodeOwnership.ProductIdsWithKeys(db, tenantId, ModelCodeUniquenessPolicy.Keys(codes.Values));
            var rows = await (from variant in db.ProductVariants.AsNoTracking()
                              join product in CatalogQueries.VisibleProducts(db, tenantId) on variant.ProductId equals product.Id
                              where variant.TenantId == tenantId && variant.ModelCode != null && variant.ModelCode != "" && candidates.Contains(product.Id)
                              select new { product.Id, product.BrandId, product.Status, variant.ModelCode }).Distinct().ToListAsync(cancellationToken);
            foreach (var row in rows)
            {
                if (ProductFamilyKeyPolicy.ModelCodeKey(row.ModelCode) is not { } key) continue;
                if (!candidatesByKey.TryGetValue(key, out var list)) candidatesByKey[key] = list = [];
                list.Add((row.Id, row.BrandId, row.Status));
            }
        }

        var families = new List<Family>();
        var placed = new HashSet<Guid>();
        foreach (var card in selected)
        {
            if (placed.Contains(card.Id)) continue;
            var code = codes.GetValueOrDefault(card.Id);
            if (ProductFamilyKeyPolicy.ModelCodeKey(code) is not { } key)
            {
                placed.Add(card.Id);
                families.Add(new(card.Title.Trim(), [card.Id]));
                continue;
            }
            // The selected card always belongs to its model, even when another marketplace's link hides it from the list.
            var members = new List<Guid> { card.Id };
            members.AddRange((candidatesByKey.GetValueOrDefault(key) ?? [])
                .Where(candidate => candidate.BrandId == card.BrandId)
                .Select(candidate => candidate.Id));
            members.AddRange(selected.Where(other => ProductFamilyKeyPolicy.ModelCodeKey(codes.GetValueOrDefault(other.Id)) == key && other.BrandId == card.BrandId).Select(other => other.Id));
            var ids = members.Where(id => !placed.Contains(id)).Distinct().ToList();
            placed.UnionWith(ids);
            families.Add(new(code!, ids));
        }
        return families;
    }
}
