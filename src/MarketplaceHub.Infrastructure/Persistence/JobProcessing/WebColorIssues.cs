using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The two "Web Color atanmadı" warnings of the product import: product-web-color-mapping:{product}:{variant}:{panel colour value}
// (the colour has no Web Color match) and product-web-color-value:{product}:{variant}:{colour} (the panel has no such colour).
// Only a variant that is not live on the marketplace is warned of (owner, 30 Dec 2026): a live one has its Web Color there.
// They do not close by age (owner, 25 Dec 2026), and an unchanged listing is not written again, so what settles them closes them:
// here once a run writes the variant's Web Color or finds it live, and in the daily pass (OrphanedOperationalIssues). A closed one is not
// opened again by itself when the link breaks later: the publish card then names the missing match (the send's own check).
internal sealed class WebColorIssues
{
    public const string MappingRequiredCode = "PRODUCT_WEBCOLOR_MAPPING_REQUIRED";
    public const string ValueUnmappedCode = "PRODUCT_WEBCOLOR_VALUE_UNMAPPED";
    public const string MappingPrefix = "product-web-color-mapping:";
    public const string ValuePrefix = "product-web-color-value:";
    public const string MappedDetail = "rengin Web Color eşlemesi artık var.";
    public const string LiveDetail = "varyant pazaryerinde yayında.";
    public static readonly string[] Codes = [MappingRequiredCode, ValueUnmappedCode];

    // The open keys, read once for the run: a listing without a warning costs no query.
    private HashSet<string>? open;
    // The variants of a card with an open warning that are live on every store it can come from, read once for the card.
    private (Guid ProductId, HashSet<Guid> Variants)? liveOfCard;

    private async Task<List<string>> OpenOfAsync(AppDbContext db, Guid tenantId, Guid productId, Guid? variantId, CancellationToken cancellationToken)
    {
        open ??= (await db.OperationalIssues.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Status != IssueStatus.Resolved && Codes.Contains(x.Code))
            .Select(x => x.DedupeKey).ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);
        if (open.Count == 0) return [];
        string[] prefixes = [.. new[] { MappingPrefix, ValuePrefix }.Select(prefix => variantId is null ? $"{prefix}{productId}:" : $"{prefix}{productId}:{variantId}:")];
        return [.. open.Where(key => prefixes.Any(prefix => key.StartsWith(prefix, StringComparison.Ordinal)))];
    }

    // The import wrote the variant's Web Color: what it warned of the variant before, under this or an earlier colour, is over.
    public async Task ResolveOfVariantAsync(AppDbContext db, Guid tenantId, Guid productId, Guid variantId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // Saved with the variant's own write; a write that fails leaves the warning open and in the set.
        foreach (var key in await OpenOfAsync(db, tenantId, productId, variantId, cancellationToken))
            await new IssueRecorder(db).ResolveAsync(tenantId, key, now, cancellationToken);
    }

    // The variant is live on the store being read. The warning does not say which store it came from, so it closes only where the daily
    // pass would close it (LiveAsync: live on every store that lists a Web Color); else two stores would open and close it in turn.
    public async Task ResolveOfLiveVariantAsync(AppDbContext db, Guid tenantId, Guid productId, Guid variantId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var keys = await OpenOfAsync(db, tenantId, productId, variantId, cancellationToken);
        if (keys.Count == 0) return;
        if (liveOfCard?.ProductId != productId)
            liveOfCard = (productId, await LiveAsync(db, tenantId, [.. (await OpenOfAsync(db, tenantId, productId, null, cancellationToken)).Select(VariantOf).OfType<Guid>().Distinct()], cancellationToken));
        if (!liveOfCard.Value.Variants.Contains(variantId)) return;
        var suffix = OrphanedOperationalIssues.SuffixOf(OrphanedOperationalIssues.ConditionCleared, LiveDetail, OrphanedOperationalIssues.ImportActor);
        foreach (var key in keys)
        {
            await new IssueRecorder(db).ResolveAsync(tenantId, key, now, cancellationToken);
            if (db.OperationalIssues.Local.FirstOrDefault(x => x.TenantId == tenantId && x.DedupeKey == key) is { } issue && !issue.Summary.EndsWith(suffix, StringComparison.Ordinal))
                issue.Summary += suffix;
        }
    }

    // Whether the listing being read shows the variant live (ProductListingHealth.IsMatched). The listing's own answer comes first: one of
    // the unapproved list is not live, whatever its state is called, and on the approved list a state an earlier import wrote is over.
    public static async Task<bool> IsLiveAsync(AppDbContext db, Guid tenantId, Guid connectionId, Product product, Guid variantId, RemoteCatalogProduct? listing, CancellationToken cancellationToken)
    {
        if (listing is { IsPendingApproval: true }) return false;
        var link = db.MarketplaceVariantLinks.Local.FirstOrDefault(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.VariantId == variantId)
            ?? await db.MarketplaceVariantLinks.AsNoTracking().FirstOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.VariantId == variantId, cancellationToken);
        var rows = await (from row in db.ChannelListingVariants.AsNoTracking()
                          join profile in db.ChannelListingProfiles.AsNoTracking() on new { row.TenantId, Id = row.ProfileId } equals new { profile.TenantId, profile.Id }
                          where row.TenantId == tenantId && row.VariantId == variantId && profile.ConnectionId == connectionId && profile.Enabled
                          select new { row.ActualStatus, ProfileStatus = profile.ActualStatus, profile.Source }).ToListAsync(cancellationToken);
        var approved = listing is { IsPendingApproval: false };
        var statuses = rows.Where(x => !approved || x.Source != ChannelListingProfileSource.MarketplaceImport || !ImportedApprovalStates.IsHeldListing(x.ActualStatus)).Select(x => x.ActualStatus).ToList();
        return ProductListingHealth.IsMatched(link is not null, link?.HealthStatus, statuses, product.Status == ProductStatus.Archived, rows.FirstOrDefault()?.ProfileStatus);
    }

    // The daily pass: the warnings whose colour is matched now, and those of a variant that is live. How many it closed, by code.
    public static async Task<Dictionary<string, int>> ResolveSettledAsync(AppDbContext db, Guid? tenantId, DateTimeOffset now, int batchSize, int maxBatches, string actor, CancellationToken cancellationToken)
    {
        var resolved = new Dictionary<string, int>(StringComparer.Ordinal);
        var after = Guid.Empty;
        for (var batch = 0; batch < maxBatches; batch++)
        {
            var issues = await db.OperationalIssues.AcrossTenants("OperationalIssue@WebColorIssues.ResolveSettledAsync").AsNoTracking()
                .Where(x => x.Status != IssueStatus.Resolved && x.TenantId != null && (tenantId == null || x.TenantId == tenantId)
                    && Codes.Contains(x.Code) && (x.DedupeKey.StartsWith(MappingPrefix) || x.DedupeKey.StartsWith(ValuePrefix)) && x.Id > after)
                .OrderBy(x => x.Id).Take(batchSize)
                .Select(x => new { x.Id, TenantId = x.TenantId!.Value, x.Code, x.DedupeKey, x.LastSeenAt })
                .ToListAsync(cancellationToken);
            if (issues.Count == 0) break;
            after = issues[^1].Id;
            foreach (var tenant in issues.GroupBy(issue => issue.TenantId))
            {
                using var part = db.ServeTenant(tenant.Key);
                var keys = tenant.Where(issue => issue.Code == MappingRequiredCode).Select(issue => Parse(issue.DedupeKey)).OfType<(Guid ProductId, Guid ValueId)>().Distinct().ToList();
                var mapped = await MappedAsync(db, tenant.Key, keys, cancellationToken);
                var live = await LiveAsync(db, tenant.Key, [.. tenant.Select(issue => VariantOf(issue.DedupeKey)).OfType<Guid>().Distinct()], cancellationToken);
                foreach (var issue in tenant)
                {
                    var detail = issue.Code == MappingRequiredCode && Parse(issue.DedupeKey) is { } key && mapped.Contains(key) ? MappedDetail
                        : VariantOf(issue.DedupeKey) is { } variantId && live.Contains(variantId) ? LiveDetail : null;
                    if (detail is null) continue;
                    var suffix = OrphanedOperationalIssues.SuffixOf(OrphanedOperationalIssues.ConditionCleared, detail, actor);
                    // Only an issue the import has not written again since it was read.
                    var closed = await db.OperationalIssues
                        .Where(x => x.TenantId == tenant.Key && x.Id == issue.Id && x.Status != IssueStatus.Resolved && x.LastSeenAt == issue.LastSeenAt)
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(x => x.Status, IssueStatus.Resolved)
                            .SetProperty(x => x.ResolvedAt, now)
                            .SetProperty(x => x.Summary, x => x.Summary + suffix), cancellationToken);
                    if (closed > 0) resolved[issue.Code] = resolved.GetValueOrDefault(issue.Code) + closed;
                }
            }
            if (issues.Count < batchSize) break;
        }
        return resolved;
    }

    private static Guid? VariantOf(string key) => key.Split(':') is { Length: >= 4 } parts && Guid.TryParse(parts[2], out var variantId) ? variantId : null;

    // The variants that are live wherever such a warning can come from (the key names no store): on every store that lists a Web Color at
    // all and holds a link or a listing of the variant, and on one at least. A store without a Web Color field says nothing here.
    // It sees only what is stored: a listing of the unapproved list counts as not live once its state is written (waiting, refused). One
    // whose state the panel does not know is stored nowhere (ImportedApprovalStates.ApplyAsync), so here it reads as a linked variant.
    private static async Task<HashSet<Guid>> LiveAsync(AppDbContext db, Guid tenantId, IReadOnlyList<Guid> variantIds, CancellationToken cancellationToken)
    {
        if (variantIds.Count == 0) return [];
        var fields = await (from snapshot in db.ReferenceSnapshots.AsNoTracking()
                            join item in db.ReferenceEntriesOf(tenantId) on snapshot.Id equals item.SnapshotId
                            where snapshot.TenantId == tenantId && snapshot.IsCurrent && snapshot.ResourceType == "CATEGORY_ATTRIBUTES" && item.IsActive && item.Name.ToUpper().Contains("WEB")
                            select new { snapshot.ConnectionId, item.Name }).Distinct().ToListAsync(cancellationToken);
        var listing = fields.Where(field => CatalogAttributeService.IsWebColorOptionKey(field.Name)).Select(field => field.ConnectionId).Distinct().ToArray();
        var stores = await db.PlatformConnections.AsNoTracking().Where(store => store.TenantId == tenantId && listing.Contains(store.Id) && store.Status != ConnectionStatus.Deleted).Select(store => store.Id).ToListAsync(cancellationToken);
        var links = (await db.MarketplaceVariantLinks.AsNoTracking()
                .Where(x => x.TenantId == tenantId && stores.Contains(x.ConnectionId) && variantIds.Contains(x.VariantId))
                .Select(x => new { x.VariantId, x.ConnectionId, x.HealthStatus }).ToListAsync(cancellationToken))
            .ToDictionary(x => (x.VariantId, x.ConnectionId), x => x.HealthStatus);
        var rows = (await (from row in db.ChannelListingVariants.AsNoTracking()
                           join profile in db.ChannelListingProfiles.AsNoTracking() on new { row.TenantId, Id = row.ProfileId } equals new { profile.TenantId, profile.Id }
                           where row.TenantId == tenantId && variantIds.Contains(row.VariantId) && stores.Contains(profile.ConnectionId) && profile.Enabled
                           select new { row.VariantId, profile.ConnectionId, row.ActualStatus, ProfileStatus = profile.ActualStatus }).ToListAsync(cancellationToken))
            .ToLookup(x => (x.VariantId, x.ConnectionId));
        var archived = (await (from variant in db.ProductVariants.AsNoTracking()
                               join card in db.Products.AsNoTracking() on new { variant.TenantId, Id = variant.ProductId } equals new { card.TenantId, card.Id }
                               where variant.TenantId == tenantId && variantIds.Contains(variant.Id) && card.Status == ProductStatus.Archived
                               select variant.Id).ToListAsync(cancellationToken)).ToHashSet();
        return links.Keys.Concat(rows.Select(x => x.Key)).Distinct()
            .GroupBy(place => place.VariantId)
            .Where(variant => variant.All(place => ProductListingHealth.IsMatched(links.ContainsKey(place), links.GetValueOrDefault(place), [.. rows[place].Select(x => x.ActualStatus)],
                archived.Contains(place.VariantId), rows[place].FirstOrDefault()?.ProfileStatus)))
            .Select(variant => variant.Key).ToHashSet();
    }

    private static (Guid ProductId, Guid ValueId)? Parse(string key)
    {
        var parts = key.Split(':');
        return parts.Length == 4 && Guid.TryParse(parts[1], out var productId) && Guid.TryParse(parts[3], out var valueId) ? (productId, valueId) : null;
    }

    // The keys whose colour is matched now: on every store where the product's category is matched and lists a Web Color, the colour
    // has a verified match there (what ResolveWebColorExternalIdAsync asks first). One store without it, or none that lists a Web
    // Color, leaves the warning open.
    private static async Task<HashSet<(Guid ProductId, Guid ValueId)>> MappedAsync(AppDbContext db, Guid tenantId, IReadOnlyList<(Guid ProductId, Guid ValueId)> keys, CancellationToken cancellationToken)
    {
        var productIds = keys.Select(key => key.ProductId).Distinct().ToArray();
        var valueIds = keys.Select(key => key.ValueId).Distinct().ToArray();
        var categoryOf = await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && productIds.Contains(x.Id) && x.CategoryId != null)
            .Select(x => new { x.Id, CategoryId = x.CategoryId!.Value }).ToDictionaryAsync(x => x.Id, x => x.CategoryId, cancellationToken);
        var categoryIds = categoryOf.Values.Distinct().ToArray();
        var stores = await db.PlatformConnections.AsNoTracking().Where(connection => connection.TenantId == tenantId && connection.Status != ConnectionStatus.Deleted).Select(connection => connection.Id).ToListAsync(cancellationToken);
        var categories = await db.CategoryMappings.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Status == "VERIFIED" && categoryIds.Contains(x.LocalId) && stores.Contains(x.ConnectionId))
            .Select(x => new { x.ConnectionId, x.LocalId, x.ExternalId }).ToListAsync(cancellationToken);
        var scopes = categories.Select(x => x.ExternalId).Distinct().ToArray();
        // The Web Color field of each store's category, by the name the marketplace gives it.
        var webColors = (await (from snapshot in db.ReferenceSnapshots.AsNoTracking()
                                join item in db.ReferenceEntriesOf(tenantId) on snapshot.Id equals item.SnapshotId
                                where snapshot.TenantId == tenantId && snapshot.IsCurrent && snapshot.ResourceType == "CATEGORY_ATTRIBUTES" && scopes.Contains(snapshot.ScopeExternalId) && item.IsActive
                                select new { snapshot.ConnectionId, snapshot.ScopeExternalId, item.ExternalId, item.Name }).ToListAsync(cancellationToken))
            .Where(item => CatalogAttributeService.IsWebColorOptionKey(item.Name))
            .ToLookup(item => (item.ConnectionId, item.ScopeExternalId), item => $"{item.ScopeExternalId}/{item.ExternalId}");
        var matches = (await db.AttributeValueMappings.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.Status == "VERIFIED" && valueIds.Contains(x.LocalId))
                .Select(x => new { x.ConnectionId, x.ScopeExternalId, x.LocalId }).ToListAsync(cancellationToken))
            .Select(x => (x.ConnectionId, x.ScopeExternalId, x.LocalId)).ToHashSet();
        return keys.Where(key =>
        {
            if (!categoryOf.TryGetValue(key.ProductId, out var categoryId)) return false;
            var fields = categories.Where(x => x.LocalId == categoryId).SelectMany(x => webColors[(x.ConnectionId, x.ExternalId)].Select(scope => (x.ConnectionId, scope))).ToList();
            return fields.Count > 0 && fields.All(field => matches.Contains((field.ConnectionId, field.scope, key.ValueId)));
        }).ToHashSet();
    }
}
