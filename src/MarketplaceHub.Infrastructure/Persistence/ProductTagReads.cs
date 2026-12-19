using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Ürün etiketleri in the products list: the tag filter (a card is kept when its stored model carries any, or all, of the tags)
// and the tags of each row of a page, read in one statement for the whole page. A list without a tag filter runs exactly the
// queries it ran before; the page read adds one statement, none for an empty page.
internal static class ProductTagReads
{
    // The list caches its counts for 15 s (CatalogProductQueryService); a tag-filtered count is keyed by the tenant's tag generation,
    // which every assignment and tag delete of this process moves, so "Toplam N" and "Bu Etikete Sahip Tüm Ürünleri Seç (N)" never
    // show the count from before the change. Lists without a tag filter keep their key (tags do not change them).
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, long> Generations = new();

    public static void TagsChanged(Guid tenantId) => Generations.AddOrUpdate(tenantId, 1, (_, generation) => generation + 1);

    public static string CountKey(Guid tenantId, ProductTagFilter? filter) =>
        filter is null ? "" : $"{Generations.GetValueOrDefault(tenantId)}:{filter.CacheKey}";

    // The filter runs on the cards' stored model link (products.FamilyId), before the list swaps in the rule's model
    // (CatalogProductQueryService.WithRuleModelsAsync), so a tag given to a row finds that row's cards.
    // Etiketsiz: a card whose model carries no link (a card without a model carries none).
    public static IQueryable<CatalogCard> Filter(AppDbContext db, IQueryable<CatalogCard> query, Guid tenantId, ProductTagFilter? filter)
    {
        if (filter is null || filter.TagIds.Count == 0 && !filter.Untagged) return query;
        var tagIds = filter.TagIds.Distinct().ToArray();
        var links = db.Set<ProductModelTag>();
        if (filter.Untagged)
        {
            if (tagIds.Length == 0) return query.Where(card => !links.Any(link => link.TenantId == tenantId && link.ModelId == card.FamilyId));
            if (filter.MatchAll) return query.Where(card => false);
            return query.Where(card => !links.Any(link => link.TenantId == tenantId && link.ModelId == card.FamilyId)
                || links.Any(link => link.TenantId == tenantId && link.ModelId == card.FamilyId && tagIds.Contains(link.TagId)));
        }
        if (!filter.MatchAll)
            return query.Where(card => links.Any(link => link.TenantId == tenantId && link.ModelId == card.FamilyId && tagIds.Contains(link.TagId)));
        // Every asked tag: the model's links among them number as many as the tags (one link per model and tag).
        var needed = tagIds.Length;
        return query.Where(card => links.Count(link => link.TenantId == tenantId && link.ModelId == card.FamilyId && tagIds.Contains(link.TagId)) == needed);
    }

    // Each card of the page with its model's tags (by name, Turkish order), null for a card without one.
    public static async Task<PageResult<ProductView>> WithTagsAsync(AppDbContext db, Guid tenantId, PageResult<ProductView> page, CancellationToken cancellationToken)
    {
        if (page.Items.Count == 0) return page;
        var ids = page.Items.Select(view => view.Id).Distinct().ToArray();
        var rows = await (from card in db.Products.AsNoTracking()
                          join link in db.Set<ProductModelTag>().AsNoTracking() on new { card.TenantId, ModelId = card.FamilyId!.Value } equals new { link.TenantId, link.ModelId }
                          join tag in db.Set<ProductTag>().AsNoTracking() on new { link.TenantId, Id = link.TagId } equals new { tag.TenantId, tag.Id }
                          where card.TenantId == tenantId && link.TenantId == tenantId && tag.TenantId == tenantId && ids.Contains(card.Id)
                          select new { CardId = card.Id, tag.Id, tag.Name })
            .ToListAsync(cancellationToken);
        if (rows.Count == 0) return page;
        var byCard = rows.GroupBy(row => row.CardId).ToDictionary(group => group.Key, group => (IReadOnlyList<ProductTagChipView>)[.. group
            .OrderBy(row => row.Name, ProductTagOrder.Names).ThenBy(row => row.Id).Select(row => new ProductTagChipView(row.Id, row.Name))]);
        return page with { Items = [.. page.Items.Select(view => byCard.TryGetValue(view.Id, out var tags) ? view with { Tags = tags } : view)] };
    }
}

internal static class ProductTagOrder
{
    // Tag names in Turkish alphabetical order, case ignored.
    public static readonly StringComparer Names = StringComparer.Create(new System.Globalization.CultureInfo("tr-TR"), ignoreCase: true);
}
