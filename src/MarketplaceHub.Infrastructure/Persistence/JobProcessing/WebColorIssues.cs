using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The two "Web Color atanmadı" warnings of the product import: product-web-color-mapping:{product}:{variant}:{panel colour value}
// (the colour has no Web Color match) and product-web-color-value:{product}:{variant}:{colour} (the panel has no such colour).
// They do not close by age (owner, 25 Dec 2026), and an unchanged listing is not written again, so the match itself closes them:
// here once a run writes the variant's Web Color, and in the daily pass (OrphanedOperationalIssues).
internal sealed class WebColorIssues
{
    public const string MappingRequiredCode = "PRODUCT_WEBCOLOR_MAPPING_REQUIRED";
    public const string ValueUnmappedCode = "PRODUCT_WEBCOLOR_VALUE_UNMAPPED";
    public const string MappingPrefix = "product-web-color-mapping:";
    public const string ValuePrefix = "product-web-color-value:";
    public const string MappedDetail = "rengin Web Color eşlemesi artık var.";
    public static readonly string[] Codes = [MappingRequiredCode, ValueUnmappedCode];

    // The open keys, read once for the run: a listing without a warning costs no query.
    private HashSet<string>? open;

    private async Task<HashSet<string>> OpenAsync(AppDbContext db, Guid tenantId, CancellationToken cancellationToken) =>
        open ??= (await db.OperationalIssues.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Status != IssueStatus.Resolved && Codes.Contains(x.Code))
            .Select(x => x.DedupeKey).ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);

    // Whether a colour of the card was found without a Web Color match before this run.
    public async Task<bool> IsWarnedAsync(AppDbContext db, Guid tenantId, Guid productId, CancellationToken cancellationToken)
    {
        var prefix = $"{MappingPrefix}{productId}:";
        return (await OpenAsync(db, tenantId, cancellationToken)).Any(key => key.StartsWith(prefix, StringComparison.Ordinal));
    }

    // The import wrote the variant's Web Color: what it warned of the variant before, under this or an earlier colour, is over.
    public async Task ResolveOfVariantAsync(AppDbContext db, Guid tenantId, Guid productId, Guid variantId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var open = await OpenAsync(db, tenantId, cancellationToken);
        if (open.Count == 0) return;
        string[] prefixes = [$"{MappingPrefix}{productId}:{variantId}:", $"{ValuePrefix}{productId}:{variantId}:"];
        foreach (var key in open.Where(key => prefixes.Any(prefix => key.StartsWith(prefix, StringComparison.Ordinal))).ToList())
        {
            // Saved with the variant's own write; a write that fails leaves the warning open and in the set.
            await new IssueRecorder(db).ResolveAsync(tenantId, key, now, cancellationToken);
        }
    }

    // The "no Web Color match" warnings whose colour is matched now: on every store where the product's category is matched and
    // lists a Web Color, the colour has a verified match there (what ResolveWebColorExternalIdAsync asks first). One store without
    // it, or none that lists a Web Color, leaves the warning open.
    public static async Task<int> ResolveMappedAsync(AppDbContext db, Guid? tenantId, DateTimeOffset now, int batchSize, int maxBatches, string suffix, CancellationToken cancellationToken)
    {
        var resolved = 0;
        var after = Guid.Empty;
        for (var batch = 0; batch < maxBatches; batch++)
        {
            var issues = await db.OperationalIssues.AcrossTenants("OperationalIssue@WebColorIssues.ResolveMappedAsync").AsNoTracking()
                .Where(x => x.Status != IssueStatus.Resolved && x.TenantId != null && (tenantId == null || x.TenantId == tenantId)
                    && x.Code == MappingRequiredCode && x.DedupeKey.StartsWith(MappingPrefix) && x.Id > after)
                .OrderBy(x => x.Id).Take(batchSize)
                .Select(x => new { x.Id, TenantId = x.TenantId!.Value, x.DedupeKey, x.LastSeenAt })
                .ToListAsync(cancellationToken);
            if (issues.Count == 0) break;
            after = issues[^1].Id;
            foreach (var tenant in issues.GroupBy(issue => issue.TenantId))
            {
                using var part = db.ServeTenant(tenant.Key);
                var keyed = tenant.Select(issue => (Issue: issue, Key: Parse(issue.DedupeKey))).Where(x => x.Key is not null).Select(x => (x.Issue, Key: x.Key!.Value)).ToList();
                var mapped = await MappedAsync(db, tenant.Key, [.. keyed.Select(x => x.Key).Distinct()], cancellationToken);
                foreach (var (issue, _) in keyed.Where(x => mapped.Contains(x.Key)))
                    // Only an issue the import has not written again since it was read.
                    resolved += await db.OperationalIssues
                        .Where(x => x.TenantId == tenant.Key && x.Id == issue.Id && x.Status != IssueStatus.Resolved && x.LastSeenAt == issue.LastSeenAt)
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(x => x.Status, IssueStatus.Resolved)
                            .SetProperty(x => x.ResolvedAt, now)
                            .SetProperty(x => x.Summary, x => x.Summary + suffix), cancellationToken);
            }
            if (issues.Count < batchSize) break;
        }
        return resolved;
    }

    private static (Guid ProductId, Guid ValueId)? Parse(string key)
    {
        var parts = key.Split(':');
        return parts.Length == 4 && Guid.TryParse(parts[1], out var productId) && Guid.TryParse(parts[3], out var valueId) ? (productId, valueId) : null;
    }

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
