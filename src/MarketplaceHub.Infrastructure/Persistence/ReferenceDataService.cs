using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed class ReferenceDataService(AppDbContext db, TimeProvider timeProvider) : IReferenceDataService
{
    public async Task<ServiceResult<ReferenceDataView>> ListAsync(Guid tenantId, Guid connectionId, string resourceType, string? parentExternalId, CancellationToken cancellationToken)
    {
        if (!await VisibleConnectionAsync(tenantId, connectionId, cancellationToken)) return NotFound<ReferenceDataView>();
        var scope = string.IsNullOrWhiteSpace(parentExternalId) ? "" : parentExternalId.Trim();
        var snapshot = await db.ReferenceSnapshots.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == resourceType && x.ScopeExternalId == scope
                && x.IsCurrent)
            .OrderByDescending(x => x.FetchedAt).Select(x => new { x.Id, x.ResourceType, x.FetchedAt }).FirstOrDefaultAsync(cancellationToken);
        if (snapshot is null) return ServiceResult<ReferenceDataView>.Fail("REFERENCE_SNAPSHOT_UNAVAILABLE", "Bu mağazanın kategori ve özellik listesi henüz alınmadı; Eşleştirmeler › Kategori Eşleme'de Senkronize Et ile listeyi yenileyin.", 422);
        var query = db.ReferenceItems.AsNoTracking().Where(x => x.TenantId == tenantId && x.SnapshotId == snapshot.Id && x.ResourceType == resourceType);
        if (parentExternalId is not null) query = query.Where(x => x.ParentExternalId == parentExternalId);
        var rows = await query.OrderBy(x => x.SortOrder).ThenBy(x => x.Name)
            .Select(x =>
                new ReferenceItemView(x.ExternalId, x.ParentExternalId, x.Name, x.Path, x.Depth, x.IsLeaf, x.IsActive, x.IsRequired,
                    x.AllowsCustomValue, x.AllowsMultipleValues))
            .ToListAsync(cancellationToken);
        return ServiceResult<ReferenceDataView>.Ok(new(snapshot.Id, snapshot.ResourceType, snapshot.FetchedAt, rows));
    }

    // The batch reads take at most this many fields, each id at most 256 characters (a category has ~60 fields).
    internal const int MaximumBatchAttributeIds = 200;
    private const string AttributeValues = "ATTRIBUTE_VALUES";

    public async Task<ServiceResult<ReferenceDataView>> FindCategoryAsync(Guid tenantId, Guid connectionId, string externalId, CancellationToken cancellationToken)
    {
        if (!await VisibleConnectionAsync(tenantId, connectionId, cancellationToken)) return NotFound<ReferenceDataView>();
        var id = (externalId ?? "").Trim();
        if (id.Length is 0 or > 256) return ServiceResult<ReferenceDataView>.Fail("VALIDATION_FAILED", "Kategori kimliği 1-256 karakter olmalıdır.", 422);
        var snapshot = await db.ReferenceSnapshots.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == "CATEGORIES" && x.ScopeExternalId == ""
                && x.IsCurrent)
            .OrderByDescending(x => x.FetchedAt).Select(x => new { x.Id, x.ResourceType, x.FetchedAt }).FirstOrDefaultAsync(cancellationToken);
        if (snapshot is null) return ServiceResult<ReferenceDataView>.Fail("REFERENCE_SNAPSHOT_UNAVAILABLE", "Bu mağazanın kategori ve özellik listesi henüz alınmadı; Eşleştirmeler › Kategori Eşleme'de Senkronize Et ile listeyi yenileyin.", 422);
        var rows = await db.ReferenceItems.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.SnapshotId == snapshot.Id && x.ResourceType == "CATEGORIES" && x.ExternalId == id)
            .OrderBy(x => x.SortOrder).ThenBy(x => x.Name)
            .Select(x =>
                new ReferenceItemView(x.ExternalId, x.ParentExternalId, x.Name, x.Path, x.Depth, x.IsLeaf, x.IsActive, x.IsRequired,
                    x.AllowsCustomValue, x.AllowsMultipleValues))
            .ToListAsync(cancellationToken);
        return ServiceResult<ReferenceDataView>.Ok(new(snapshot.Id, snapshot.ResourceType, snapshot.FetchedAt, rows));
    }

    public async Task<ServiceResult<IReadOnlyDictionary<string,
        ReferenceDataView>>> ListAttributeValueReferencesAsync(Guid tenantId, Guid connectionId, string categoryExternalId,
            IReadOnlyCollection<string> attributeExternalIds, CancellationToken cancellationToken)
    {
        if (!await VisibleConnectionAsync(tenantId, connectionId, cancellationToken)) return NotFound<IReadOnlyDictionary<string, ReferenceDataView>>();
        var request = BatchScopes(categoryExternalId, attributeExternalIds);
        if (request.Error is { } error) return new ServiceResult<IReadOnlyDictionary<string, ReferenceDataView>>(null, error);
        var scopes = request.Scopes.Keys.ToArray();
        // The newest current snapshot of each scope, as ListAsync picks it.
        var snapshots = (await db.ReferenceSnapshots.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == AttributeValues && x.IsCurrent && scopes.Contains(x.ScopeExternalId))
                .Select(x => new { x.Id, x.ScopeExternalId, x.ResourceType, x.FetchedAt })
                .ToListAsync(cancellationToken))
            .GroupBy(x => x.ScopeExternalId, StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(x => x.FetchedAt).First())
            .ToList();
        var snapshotIds = snapshots.Select(x => x.Id).ToArray();
        var rows = snapshotIds.Length == 0 ? [] : await db.ReferenceItems.AsNoTracking()
            .Where(x => x.TenantId == tenantId && snapshotIds.Contains(x.SnapshotId) && x.ResourceType == AttributeValues && scopes.Contains(x.ParentExternalId!))
            .OrderBy(x => x.SortOrder).ThenBy(x => x.Name)
            .Select(x => new { x.SnapshotId, x.ParentExternalId, View = new ReferenceItemView(x.ExternalId, x.ParentExternalId, x.Name, x.Path, x.Depth, x.IsLeaf, x.IsActive, x.IsRequired, x.AllowsCustomValue, x.AllowsMultipleValues) })
            .ToListAsync(cancellationToken);
        var result = new Dictionary<string, ReferenceDataView>(StringComparer.Ordinal);
        foreach (var snapshot in snapshots)
            result[request.Scopes[snapshot.ScopeExternalId]] = new(snapshot.Id, snapshot.ResourceType, snapshot.FetchedAt, rows.Where(x => x.SnapshotId == snapshot.Id && x.ParentExternalId == snapshot.ScopeExternalId).Select(x => x.View).ToList());
        return ServiceResult<IReadOnlyDictionary<string, ReferenceDataView>>.Ok(result);
    }

    public async Task<ServiceResult<IReadOnlyDictionary<string,
        IReadOnlyList<CatalogMappingView>>>> ListAttributeValueMappingsAsync(Guid tenantId, Guid connectionId, string categoryExternalId,
            IReadOnlyCollection<string> attributeExternalIds, CancellationToken cancellationToken)
    {
        if (!await VisibleConnectionAsync(tenantId, connectionId, cancellationToken)) return NotFound<IReadOnlyDictionary<string, IReadOnlyList<CatalogMappingView>>>();
        var request = BatchScopes(categoryExternalId, attributeExternalIds);
        if (request.Error is { } error) return new ServiceResult<IReadOnlyDictionary<string, IReadOnlyList<CatalogMappingView>>>(null, error);
        var scopes = request.Scopes.Keys.ToArray();
        var entities = await db.AttributeValueMappings.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && scopes.Contains(x.ScopeExternalId))
            .OrderBy(x => x.LocalId)
            .ToListAsync(cancellationToken);
        var result = request.Scopes.ToDictionary(
            pair => pair.Value,
            pair => (IReadOnlyList<CatalogMappingView>)entities.Where(x => x.ScopeExternalId == pair.Key).Select(item => Map(item)).ToList(),
            StringComparer.Ordinal);
        return ServiceResult<IReadOnlyDictionary<string, IReadOnlyList<CatalogMappingView>>>.Ok(result);
    }

    // The "{category}/{field}" value scopes of a batch read, each with the field id it answers under.
    private static (IReadOnlyDictionary<string, string> Scopes, ServiceError? Error) BatchScopes(string? categoryExternalId, IReadOnlyCollection<string> attributeExternalIds)
    {
        var category = (categoryExternalId ?? "").Trim();
        if (category.Length is 0 or > 256) return (new Dictionary<string, string>(), new("VALIDATION_FAILED", "Kategori kimliği 1-256 karakter olmalıdır.", 422));
        var ids = attributeExternalIds.Select(x => x.Trim()).Where(x => x.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length > MaximumBatchAttributeIds) return (new Dictionary<string, string>(), new("VALIDATION_FAILED", $"En fazla {MaximumBatchAttributeIds} özellik kimliği sorgulanabilir.", 422));
        if (ids.Any(x => x.Length > 256)) return (new Dictionary<string, string>(), new("VALIDATION_FAILED", "Özellik kimliği en fazla 256 karakterdir.", 422));
        return (ids.ToDictionary(id => $"{category}/{id}", id => id, StringComparer.Ordinal), null);
    }

    internal const int DefaultBrandSearchLimit = 50;
    internal const int MaximumBrandSearchLimit = 100;
    internal const int MaximumBrandLookupIds = 500;
    // A contains search needs three characters: the trigram index has nothing to narrow a shorter one with.
    internal const int MinimumContainsSearchLength = 3;
    private const string Brands = "BRANDS";

    public async Task<ServiceResult<ReferenceSliceView>> BrandSummaryAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        var snapshot = await CurrentBrandSnapshotAsync(tenantId, connectionId, cancellationToken);
        return snapshot.Succeeded ? ServiceResult<ReferenceSliceView>.Ok(snapshot.Value!.Slice([])) : new ServiceResult<ReferenceSliceView>(null, snapshot.Error);
    }

    // Prefix matches come from the (TenantId, SnapshotId, NormalizedName COLLATE "C") index in name order, contains
    // matches from the trigram index (both partial on BRANDS, migration AddBrandReferenceSearchIndexes), an id from
    // the unique (TenantId, SnapshotId, ResourceType, ExternalId) index. No query reads the whole snapshot.
    public async Task<ServiceResult<ReferenceSliceView>> SearchBrandsAsync(Guid tenantId, Guid connectionId, string? query, int? limit, CancellationToken cancellationToken)
    {
        var take = limit is null ? DefaultBrandSearchLimit : Math.Clamp(limit.Value, 1, MaximumBrandSearchLimit);
        var snapshotResult = await CurrentBrandSnapshotAsync(tenantId, connectionId, cancellationToken);
        if (!snapshotResult.Succeeded) return new ServiceResult<ReferenceSliceView>(null, snapshotResult.Error);
        var snapshot = snapshotResult.Value!;
        var text = (query ?? "").Trim();
        if (text.Length > 160) text = text[..160];
        var items = BrandItems(tenantId, snapshot.Id).Where(x => x.IsActive);
        if (text.Length == 0)
        {
            var first = await items.OrderBy(x => EF.Functions.Collate(x.NormalizedName, "C")).Take(take).Select(BrandRow).ToListAsync(cancellationToken);
            return ServiceResult<ReferenceSliceView>.Ok(snapshot.Slice(first.Select(x => x.View).ToList()));
        }

        var keys = BrandSearchKeys(text);
        var found = new Dictionary<string, BrandSearchRow>(StringComparer.Ordinal);
        void Add(IEnumerable<BrandSearchRow> rows) { foreach (var row in rows) found.TryAdd(row.View.ExternalId, row); }
        Add(await items.Where(x => x.ExternalId == text).Select(BrandRow).ToListAsync(cancellationToken));
        // One ordered index range per spelling; an OR of them would sort every prefix match before the limit.
        foreach (var key in keys)
        {
            var prefix = EscapeLike(key) + "%";
            Add(await items.Where(x => EF.Functions.Like(EF.Functions.Collate(x.NormalizedName, "C"), prefix, LikeEscape))
                .OrderBy(x => EF.Functions.Collate(x.NormalizedName, "C")).Take(take).Select(BrandRow).ToListAsync(cancellationToken));
        }
        if (found.Count < take && text.Length >= MinimumContainsSearchLength)
            foreach (var key in keys)
            {
                var fragment = "%" + EscapeLike(key) + "%";
                // No ORDER BY: the matches are ranked below, and an ordered read would fetch every match first.
                Add(await items.Where(x => EF.Functions.Like(x.NormalizedName, fragment, LikeEscape)).Take(MaximumBrandSearchLimit * 2).Select(BrandRow).ToListAsync(cancellationToken));
            }
        var ranked = found.Values
            .OrderBy(row => BrandSearchRank(row, text, keys))
            .ThenBy(row => row.NormalizedName.Length)
            .ThenBy(row => row.NormalizedName, StringComparer.Ordinal)
            .ThenBy(row => row.View.ExternalId, StringComparer.Ordinal)
            .Take(take)
            .Select(row => row.View)
            .ToList();
        return ServiceResult<ReferenceSliceView>.Ok(snapshot.Slice(ranked));
    }

    public async Task<ServiceResult<ReferenceSliceView>> LookupBrandsAsync(Guid tenantId, Guid connectionId, IReadOnlyCollection<string> externalIds, CancellationToken cancellationToken)
    {
        var ids = externalIds.Select(x => x.Trim()).Where(x => x.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length > MaximumBrandLookupIds) return ServiceResult<ReferenceSliceView>.Fail("VALIDATION_FAILED", $"En fazla {MaximumBrandLookupIds} marka kimliği sorgulanabilir.", 422);
        if (ids.Any(x => x.Length > 256)) return ServiceResult<ReferenceSliceView>.Fail("VALIDATION_FAILED", "Marka kimliği en fazla 256 karakterdir.", 422);
        var snapshotResult = await CurrentBrandSnapshotAsync(tenantId, connectionId, cancellationToken);
        if (!snapshotResult.Succeeded) return new ServiceResult<ReferenceSliceView>(null, snapshotResult.Error);
        var snapshot = snapshotResult.Value!;
        if (ids.Length == 0) return ServiceResult<ReferenceSliceView>.Ok(snapshot.Slice([]));
        var rows = await BrandItems(tenantId, snapshot.Id).Where(x => ids.Contains(x.ExternalId)).Select(BrandRow).ToListAsync(cancellationToken);
        return ServiceResult<ReferenceSliceView>.Ok(snapshot.Slice(rows.OrderBy(x => x.NormalizedName, StringComparer.Ordinal).Select(x => x.View).ToList()));
    }

    internal const int MaximumUnmappedBrands = 200;

    public async Task<ServiceResult<IReadOnlyList<UnmappedMarketplaceBrandView>>> UnmappedBrandsAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        if (!await VisibleConnectionAsync(tenantId, connectionId, cancellationToken)) return NotFound<IReadOnlyList<UnmappedMarketplaceBrandView>>();
        var prefix = ImportedBrandRule.IssueKeyPrefix(connectionId);
        var issues = await db.OperationalIssues.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Code == ImportedBrandRule.IssueCode && x.Status != IssueStatus.Resolved && x.DedupeKey.StartsWith(prefix))
            .OrderByDescending(x => x.LastSeenAt)
            .Take(MaximumUnmappedBrands * 2)
            .Select(x => new { x.DedupeKey, x.Summary, x.OccurrenceCount, x.LastSeenAt })
            .ToListAsync(cancellationToken);
        var rows = issues.Select(x => (ExternalId: x.DedupeKey[prefix.Length..], x.Summary, x.OccurrenceCount, x.LastSeenAt)).Where(x => x.ExternalId.Length > 0).ToList();
        if (rows.Count == 0) return ServiceResult<IReadOnlyList<UnmappedMarketplaceBrandView>>.Ok([]);
        var ids = rows.Select(x => x.ExternalId).Distinct(StringComparer.Ordinal).ToArray();
        // A brand the user has mapped since the import met it is no longer listed.
        var mapped = await db.BrandMappings.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ScopeExternalId == "" && x.Status == "VERIFIED" && ids.Contains(x.ExternalId))
            .Select(x => x.ExternalId).Distinct().ToListAsync(cancellationToken);
        var snapshot = await CurrentBrandSnapshotAsync(tenantId, connectionId, cancellationToken);
        var names = snapshot.Succeeded
            ? await BrandItems(tenantId, snapshot.Value!.Id).Where(x => ids.Contains(x.ExternalId)).Select(x => new { x.ExternalId, x.Name }).ToDictionaryAsync(x => x.ExternalId, x => x.Name, StringComparer.Ordinal, cancellationToken)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        IReadOnlyList<UnmappedMarketplaceBrandView> result = rows
            .Where(x => !mapped.Contains(x.ExternalId, StringComparer.Ordinal))
            .Select(x => new UnmappedMarketplaceBrandView(x.ExternalId, names.GetValueOrDefault(x.ExternalId) ?? ImportedBrandRule.NameFromSummary(x.Summary), x.OccurrenceCount, x.LastSeenAt))
            .Take(MaximumUnmappedBrands)
            .ToList();
        return ServiceResult<IReadOnlyList<UnmappedMarketplaceBrandView>>.Ok(result);
    }

    // The spellings a typed brand can be stored under. Names are stored as Name.Trim().ToUpperInvariant(), which keeps
    // "ı" and "İ" as they are: an "i" may be stored as "I" (written on a Latin layout) or "İ", an "ı" as "ı" or "I".
    internal static IReadOnlyList<string> BrandSearchKeys(string query)
    {
        var turkishCulture = System.Globalization.CultureInfo.GetCultureInfo("tr-TR");
        var text = query.Trim();
        var invariant = text.ToUpperInvariant();
        return new[] { invariant, text.ToUpper(turkishCulture), invariant.Replace('İ', 'I'), text.ToLower(turkishCulture).ToUpperInvariant() }
            .Where(x => x.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
    }

    // EF writes ESCAPE '' (none) unless one is given; the patterns escape with a backslash.
    private const string LikeEscape = "\\";
    internal static string EscapeLike(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);

    // 0 the id itself, 1 the whole name, 2 the name's start, 3 a word's start, 4 anywhere in the name.
    internal static int BrandSearchRank(BrandSearchRow row, string query, IReadOnlyList<string> keys)
    {
        if (string.Equals(row.View.ExternalId, query, StringComparison.Ordinal)) return 0;
        if (keys.Any(key => string.Equals(row.NormalizedName, key, StringComparison.Ordinal))) return 1;
        if (keys.Any(key => row.NormalizedName.StartsWith(key, StringComparison.Ordinal))) return 2;
        if (keys.Any(key => row.NormalizedName.Contains(" " + key, StringComparison.Ordinal))) return 3;
        return 4;
    }

    internal sealed record BrandSearchRow(string NormalizedName, ReferenceItemView View);

    internal sealed record BrandSnapshot(Guid Id, DateTimeOffset FetchedAt, int ItemCount)
    {
        public ReferenceSliceView Slice(IReadOnlyList<ReferenceItemView> items) => new(Id, Brands, FetchedAt, ItemCount, items);
    }

    private static readonly System.Linq.Expressions.Expression<Func<ReferenceItem, BrandSearchRow>> BrandRow = x =>
        new BrandSearchRow(x.NormalizedName, new ReferenceItemView(x.ExternalId, x.ParentExternalId, x.Name, x.Path, x.Depth, x.IsLeaf, x.IsActive, x.IsRequired, x.AllowsCustomValue, x.AllowsMultipleValues));

    // "BRANDS" stays a literal in the SQL, so the partial brand indexes apply.
    private IQueryable<ReferenceItem> BrandItems(Guid tenantId, Guid snapshotId) =>
        db.ReferenceItems.AsNoTracking().Where(x => x.TenantId == tenantId && x.SnapshotId == snapshotId && x.ResourceType == "BRANDS");

    private async Task<ServiceResult<BrandSnapshot>> CurrentBrandSnapshotAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        if (!await VisibleConnectionAsync(tenantId, connectionId, cancellationToken)) return NotFound<BrandSnapshot>();
        var snapshot = await db.ReferenceSnapshots.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == Brands && x.ScopeExternalId == "" && x.IsCurrent)
            .OrderByDescending(x => x.FetchedAt)
            .Select(x => new BrandSnapshot(x.Id, x.FetchedAt, x.ItemCount))
            .FirstOrDefaultAsync(cancellationToken);
        return snapshot is null
            ? ServiceResult<BrandSnapshot>.Fail("REFERENCE_SNAPSHOT_UNAVAILABLE", "Bu mağazanın kategori ve özellik listesi henüz alınmadı; Eşleştirmeler › Kategori Eşleme'de Senkronize Et ile listeyi yenileyin.", 422)
            : ServiceResult<BrandSnapshot>.Ok(snapshot);
    }

    public async Task<ServiceResult<IReadOnlyList<CatalogMappingView>>> ListMappingsAsync(Guid tenantId, string mappingType, Guid connectionId, string? scopeExternalId, CancellationToken cancellationToken)
    {
        if (!await VisibleConnectionAsync(tenantId, connectionId, cancellationToken)) return NotFound<IReadOnlyList<CatalogMappingView>>();
        var scope = string.IsNullOrWhiteSpace(scopeExternalId) ? "" : scopeExternalId.Trim();
        var query = Query(mappingType).AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId);
        // The mapping centre's read-only overview intentionally uses '*' to show
        // already saved category-scoped mappings before a category is selected.
        if (scope != "*") query = query.Where(x => x.ScopeExternalId == scope);
        var entities = await query.OrderBy(x => x.LocalId).ToListAsync(cancellationToken);
        if (mappingType != "categories" || entities.Count == 0) return ServiceResult<IReadOnlyList<CatalogMappingView>>.Ok(entities.Select(item => Map(item)).ToList());

        var categoryExternalIds = entities.Select(x => x.ExternalId).Distinct().ToArray();
        var attributeSnapshots = await db.ReferenceSnapshots.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == "CATEGORY_ATTRIBUTES" && x.IsCurrent && categoryExternalIds.Contains(x.ScopeExternalId))
            .Select(x => new { x.Id, x.ScopeExternalId })
            .ToListAsync(cancellationToken);
        var attributeSnapshotIds = attributeSnapshots.Select(x => x.Id).ToArray();
        var requiredAttributes = await db.ReferenceItems.AsNoTracking()
            .Where(x => x.TenantId == tenantId && attributeSnapshotIds.Contains(x.SnapshotId) && x.ResourceType == "CATEGORY_ATTRIBUTES" && x.IsActive && x.IsRequired == true)
            .Select(x => new { x.SnapshotId, x.ExternalId, x.AllowsCustomValue })
            .ToListAsync(cancellationToken);
        var mappedAttributes = await db.AttributeMappings.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Status == "VERIFIED" && categoryExternalIds.Contains(x.ScopeExternalId))
            .Select(x => new { x.ScopeExternalId, x.SnapshotId, x.ExternalId })
            .ToListAsync(cancellationToken);
        var requirements = requiredAttributes.Select(item => new RequiredAttributeMappingReference(item.SnapshotId, item.ExternalId)).ToArray();
        // A required attribute with a connection default (e.g. Menşei = TR) is covered without a mapping, by the rule the
        // senders apply (ResolveAttributeDefaultsAsync in every publication composer): a list default only while its value is
        // active in the category's current value list, a free-text one only where the attribute takes free text (never on
        // Pazarama). Scan, 13 Nov 2026: every default counted, so the list said "0 eksik" and the send failed.
        var platformCode = await db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Id == connectionId)
            .Select(x => x.PlatformCode)
            .SingleAsync(cancellationToken);
        var defaults = await db.ConnectionAttributeDefaults.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId)
            .Select(x => new { x.ExternalAttributeId, x.ExternalValueId, x.CustomValue, x.SourceField })
            .ToListAsync(cancellationToken);
        var valueScopes = attributeSnapshots.SelectMany(snapshot => defaults.Where(x => !string.IsNullOrWhiteSpace(x.ExternalValueId))
            .Select(x => $"{snapshot.ScopeExternalId}/{x.ExternalAttributeId}")).Distinct().ToArray();
        var defaultValueIds = defaults.Select(x => x.ExternalValueId).OfType<string>().Distinct().ToArray();
        var offeredValues = valueScopes.Length == 0 ? [] : (await (from snapshot in db.ReferenceSnapshots.AsNoTracking()
                                                                   join item in db.ReferenceItems.AsNoTracking() on snapshot.Id equals item.SnapshotId
                                                                   where snapshot.TenantId == tenantId && snapshot.ConnectionId == connectionId && snapshot.ResourceType == "ATTRIBUTE_VALUES"
                                                                       && snapshot.IsCurrent && valueScopes.Contains(snapshot.ScopeExternalId)
                                                                       && item.TenantId == tenantId && item.ResourceType == "ATTRIBUTE_VALUES" && item.IsActive && defaultValueIds.Contains(item.ExternalId)
                                                                   select new { snapshot.ScopeExternalId, item.ExternalId }).ToListAsync(cancellationToken))
            .Select(x => (x.ScopeExternalId, x.ExternalId)).ToHashSet();
        var freeText = requiredAttributes.Where(x => x.AllowsCustomValue == true).Select(x => (x.SnapshotId, x.ExternalId)).ToHashSet();
        bool DefaultUsable(Guid snapshotId, string category, string attributeId) => defaults.Any(item => item.ExternalAttributeId == attributeId
            && (!string.IsNullOrWhiteSpace(item.ExternalValueId)
                ? offeredValues.Contains(($"{category}/{attributeId}", item.ExternalValueId))
                // Free text, or a product field (ProductFieldSources: the model code, ...) sent as free text.
                : platformCode != PlatformCodes.Pazarama && (!string.IsNullOrWhiteSpace(item.CustomValue) || item.SourceField is { } source && ProductFieldSources.All.Contains(source))
                    && freeText.Contains((snapshotId, attributeId))));
        var verifiedMappings = mappedAttributes.Select(item => new RequiredAttributeMappingReference(item.SnapshotId, item.ExternalId))
            .Concat(attributeSnapshots.SelectMany(snapshot => defaults.Select(x => x.ExternalAttributeId).Distinct()
                .Where(attributeId => DefaultUsable(snapshot.Id, snapshot.ScopeExternalId, attributeId))
                .Select(attributeId => new RequiredAttributeMappingReference(snapshot.Id, attributeId))))
            // n11's Marka is always sent from the product brand (N11ProductPublicationComposer), so it needs no mapping either.
            .Concat(platformCode == PlatformCodes.N11 ? attributeSnapshots.Select(snapshot => new RequiredAttributeMappingReference(snapshot.Id, N11ProductPublicationComposer.BrandAttributeId)) : [])
            .ToArray();
        var missingByScope = attributeSnapshots.ToDictionary(
            snapshot => snapshot.ScopeExternalId,
            snapshot => RequiredAttributeMappingPolicy.CountMissing(snapshot.Id, requirements, verifiedMappings));
        var checkedScopes = attributeSnapshots.Select(x => x.ScopeExternalId).ToHashSet(StringComparer.Ordinal);
        return ServiceResult<IReadOnlyList<CatalogMappingView>>.Ok(entities.Select(item => Map(item, checkedScopes.Contains(item.ExternalId) ? missingByScope.GetValueOrDefault(item.ExternalId) : null)).ToList());
    }

    public async Task<ServiceResult<IReadOnlyDictionary<string, IReadOnlyList<Guid>>>> AttributeValueMappingProgressAsync(Guid tenantId, Guid connectionId, string categoryExternalId, CancellationToken cancellationToken)
    {
        if (!await VisibleConnectionAsync(tenantId, connectionId, cancellationToken)) return NotFound<IReadOnlyDictionary<string, IReadOnlyList<Guid>>>();
        var category = (categoryExternalId ?? "").Trim();
        if (category.Length == 0) return ServiceResult<IReadOnlyDictionary<string, IReadOnlyList<Guid>>>.Fail("VALIDATION_FAILED", "Kategori zorunludur.", 422);
        // A value scope is "{category}/{field}". StartsWith becomes LIKE 'prefix%' (Npgsql escapes the wildcards);
        // live 2026-11-07: 1.5 ms over the 21,922 rows, no index needed.
        var prefix = category + "/";
        var rows = await db.AttributeValueMappings.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ScopeExternalId.StartsWith(prefix))
            .Select(x => new { x.ScopeExternalId, x.LocalId })
            .ToListAsync(cancellationToken);
        return ServiceResult<IReadOnlyDictionary<string, IReadOnlyList<Guid>>>.Ok(GroupValueMappingProgress(category, rows.Select(x => (x.ScopeExternalId, x.LocalId))));
    }

    // The mapped panel values of a category's value scopes ("{category}/{field}"), by field, each value once.
    public static IReadOnlyDictionary<string, IReadOnlyList<Guid>> GroupValueMappingProgress(string categoryExternalId, IEnumerable<(string Scope, Guid LocalId)> rows)
    {
        var prefix = categoryExternalId + "/";
        return rows
            .Where(x => x.Scope.StartsWith(prefix, StringComparison.Ordinal) && x.Scope.Length > prefix.Length)
            .GroupBy(x => x.Scope[prefix.Length..], StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<Guid>)group.Select(x => x.LocalId).Distinct().ToList(), StringComparer.Ordinal);
    }

    public async Task<ServiceResult<CatalogMappingView?>> GetMappingAsync(Guid tenantId, string mappingType, Guid localId, Guid connectionId, string? scopeExternalId, string? externalId, CancellationToken cancellationToken)
    {
        if (!await VisibleConnectionAsync(tenantId, connectionId, cancellationToken)) return NotFound<CatalogMappingView?>();
        var scope = string.IsNullOrWhiteSpace(scopeExternalId) ? "" : scopeExternalId.Trim();
        var query = Query(mappingType).AsNoTracking().Where(x => x.TenantId == tenantId && x.LocalId == localId && x.ConnectionId == connectionId && x.ScopeExternalId == scope);
        if (!string.IsNullOrWhiteSpace(externalId)) query = query.Where(x => x.ExternalId == externalId.Trim());
        var mappings = await query.OrderBy(x => x.ExternalId).Take(2).ToListAsync(cancellationToken);
        if (mappings.Count > 1) return ServiceResult<CatalogMappingView?>.Fail("MAPPING_EXTERNAL_ID_REQUIRED", "Bu panel değerinin birden fazla pazar yeri değeri var; externalId belirtilmelidir.", 409);
        var mapping = mappings.SingleOrDefault();
        return ServiceResult<CatalogMappingView?>.Ok(mapping is null ? null : Map(mapping));
    }

    internal const string BrandReferenceChangedCode = "REFERENCE_ITEM_CHANGED";
    internal const string BrandReferenceChangedMessage = "Marka Listesi Değişti, Yeniden Seçin: seçtiğiniz pazaryeri markası siz seçtikten sonra değişti ya da listeden kalktı. Liste yenilendi; markayı yeniden seçip kaydedin.";

    public async Task<ServiceResult<BrandListShrinkView?>> BrandListShrinkAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        if (!await VisibleConnectionAsync(tenantId, connectionId, cancellationToken)) return NotFound<BrandListShrinkView?>();
        var issue = await OpenBrandListShrinkIssueAsync(tenantId, connectionId, tracked: false, cancellationToken);
        return ServiceResult<BrandListShrinkView?>.Ok(issue is null ? null : await ShrinkViewAsync(tenantId, connectionId, issue, cancellationToken));
    }

    public async Task<ServiceResult<BrandListShrinkView>> ApproveBrandListShrinkAsync(Guid tenantId, Guid? actorUserId, Guid connectionId, string correlationId, CancellationToken cancellationToken)
    {
        if (!await VisibleConnectionAsync(tenantId, connectionId, cancellationToken)) return NotFound<BrandListShrinkView>();
        var issue = await OpenBrandListShrinkIssueAsync(tenantId, connectionId, tracked: true, cancellationToken);
        if (issue is null) return ServiceResult<BrandListShrinkView>.Fail("BRAND_LIST_SHRINK_NOT_FOUND", "Bu mağazanın onay bekleyen bir marka listesi küçülmesi yok.", 404);
        var now = timeProvider.GetUtcNow();
        // The approval is the acknowledged issue; its LastSeenAt is the approval time (ReferenceSyncService.IsLiveShrinkApproval).
        issue.Status = IssueStatus.Acknowledged;
        issue.LastSeenAt = now;
        var reason = $"Marka listesi küçülmesi onaylandı; sonraki okuma bir kez uygular. {issue.Summary}";
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = tenantId,
            ActorUserId = actorUserId,
            Action = "REFERENCE_LIST_SHRINK_APPROVED",
            TargetType = "PlatformConnection",
            TargetId = connectionId.ToString(),
            Reason = reason.Length <= 512 ? reason : reason[..512],
            CorrelationId = correlationId,
            CreatedAt = now
        });
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<BrandListShrinkView>.Ok(await ShrinkViewAsync(tenantId, connectionId, issue, cancellationToken));
    }

    private Task<OperationalIssue?> OpenBrandListShrinkIssueAsync(Guid tenantId, Guid connectionId, bool tracked, CancellationToken cancellationToken)
    {
        var key = ReferenceSyncService.BrandListShrankIssueKey(connectionId);
        var query = tracked ? db.OperationalIssues : db.OperationalIssues.AsNoTracking();
        return query.Where(x => x.TenantId == tenantId && x.DedupeKey == key && x.Status != IssueStatus.Resolved).OrderByDescending(x => x.LastSeenAt).FirstOrDefaultAsync(cancellationToken);
    }

    private async Task<BrandListShrinkView> ShrinkViewAsync(Guid tenantId, Guid connectionId, OperationalIssue issue, CancellationToken cancellationToken)
    {
        var currentCount = await db.ReferenceSnapshots.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == Brands && x.ScopeExternalId == "" && x.IsCurrent)
            .OrderByDescending(x => x.FetchedAt).Select(x => x.ItemCount).FirstOrDefaultAsync(cancellationToken);
        var approvedAt = issue.Status == IssueStatus.Acknowledged ? issue.LastSeenAt : (DateTimeOffset?)null;
        return new(connectionId, currentCount, issue.LastSeenAt, issue.Summary, approvedAt, approvedAt + ReferenceSyncService.BrandListShrinkApprovalLifetime);
    }

    public async Task<ServiceResult<CatalogMappingView>> UpsertMappingAsync(Guid tenantId, string mappingType, Guid localId, long? expectedVersion, UpsertCatalogMappingCommand command, CancellationToken cancellationToken)
    {
        if (!await VisibleConnectionAsync(tenantId, command.ConnectionId, cancellationToken)) return NotFound<CatalogMappingView>();
        if (!await LocalExistsAsync(tenantId, mappingType, localId, cancellationToken)) return NotFound<CatalogMappingView>();
        if (!string.Equals(command.Status, "VERIFIED", StringComparison.Ordinal)) return ServiceResult<CatalogMappingView>.Fail("MAPPING_STATUS_INVALID", "Panelden yalnız doğrulanmış eşleme kaydedilebilir.", 422);
        var snapshot = await db.ReferenceSnapshots.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == command.ConnectionId && x.Id == command.SnapshotId && x.IsCurrent, cancellationToken);
        if (snapshot is null) return ServiceResult<CatalogMappingView>.Fail("REFERENCE_SNAPSHOT_UNAVAILABLE", "Eşleme için bu mağazanın güncel kategori ve özellik listesi gerekir; listeyi yenileyip yeniden deneyin.", 422);
        var expectedResource = mappingType switch { "categories" => "CATEGORIES", "brands" => "BRANDS", "attributes" => "CATEGORY_ATTRIBUTES", "attribute-values" => "ATTRIBUTE_VALUES", _ => "" };
        if (!string.Equals(snapshot.ResourceType, expectedResource, StringComparison.Ordinal)) return ServiceResult<CatalogMappingView>
            .Fail("REFERENCE_RESOURCE_MISMATCH", "Seçilen liste bu eşleme türüyle uyuşmuyor; sayfayı yenileyip yeniden deneyin.", 422);
        var external = await db.ReferenceItems.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.SnapshotId == command.SnapshotId && x.ResourceType == expectedResource && x.ExternalId == command.ExternalId, cancellationToken);
        // Shopify's categories are the store's product types (free text): a type the user types that the store does not
        // hold yet joins the list and the first publication creates it in the store (owner decision 14 Nov 2026).
        var shopifyProductTypes = mappingType == "categories" && await IsShopifyAsync(tenantId, command.ConnectionId, cancellationToken);
        if (external is null && shopifyProductTypes)
        {
            var typed = ShopifyProductTypeNames.Clean(command.ExternalId);
            if (typed is null) return ServiceResult<CatalogMappingView>.Fail("SHOPIFY_PRODUCT_TYPE_INVALID", $"Shopify ürün türü 1-{ShopifyProductTypeNames.MaximumLength} karakter olmalı ve kontrol karakteri içermemelidir.", 422);
            external = await ShopifyProductTypeEntryAsync(tenantId, snapshot, typed, cancellationToken);
        }
        // Kuyruk Faz 1B (review O1): the brand list is updated in place, so the snapshot id no longer tells a page read
        // before a rename from a current one. The brand is bound only while its current row carries the name the user
        // chose; a renamed or vanished brand, or a client that sends no name, is refused and the page reads the list again.
        if (mappingType == "brands" && (external is null || command.ExternalName is null || !string.Equals(external.Name, command.ExternalName, StringComparison.Ordinal)))
            return ServiceResult<CatalogMappingView>.Fail(BrandReferenceChangedCode, BrandReferenceChangedMessage, 409);
        if (external is null) return ServiceResult<CatalogMappingView>.Fail("EXTERNAL_REFERENCE_NOT_FOUND", "Seçilen pazaryeri değeri güncel listede bulunamadı; listeyi yenileyip yeniden seçin.", 422);
        if (mappingType == "categories" && (!external.IsLeaf || !external.IsActive)) return ServiceResult<CatalogMappingView>
            .Fail("ACTIVE_LEAF_CATEGORY_REQUIRED", "Ürün eşlemesi yalnız etkin, en alt düzeydeki bir kategoriye yapılabilir; alt kategori seçin.",
                422);

        var scope = snapshot.ScopeExternalId;
        // A Shopify product type is kept exactly as the store holds it: publication sends it back as productType.
        var externalId = shopifyProductTypes ? external.ExternalId : command.ExternalId.Trim();
        var mapping = await Query(mappingType).SingleOrDefaultAsync(x => x.TenantId == tenantId && x.LocalId == localId && x.ConnectionId == command.ConnectionId && x.ScopeExternalId == scope && x.ExternalId == externalId, cancellationToken);
        if (mapping is null && mappingType != "attribute-values" && expectedVersion is not null)
        {
            var legacyMapping = await Query(mappingType).SingleOrDefaultAsync(x => x.TenantId == tenantId && x.LocalId == localId && x.ConnectionId == command.ConnectionId && x.ScopeExternalId == scope, cancellationToken);
            if (legacyMapping is not null && legacyMapping.Version == expectedVersion) mapping = legacyMapping;
        }
        // K25: a category or brand maps to one remote record per scope (unique index); a second one is a
        // conflict the user resolves by editing the existing mapping, not a 500.
        if (mapping is null && mappingType is ("categories" or "brands")
            && await Query(mappingType).AnyAsync(x => x.TenantId == tenantId && x.LocalId == localId && x.ConnectionId == command.ConnectionId && x.ScopeExternalId == scope, cancellationToken))
            return ServiceResult<CatalogMappingView>.Fail("MAPPING_EXISTS", "Bu kayıt için eşleme zaten var; mevcut eşlemeyi düzenleyin.", 409);
        if (mapping is null)
        {
            mapping = New(mappingType);
            mapping.Id = Guid.CreateVersion7(); mapping.TenantId = tenantId; mapping.LocalId = localId; mapping.ConnectionId = command.ConnectionId; mapping.ScopeExternalId = scope;
            db.Add(mapping);
        }
        else
        {
            if (expectedVersion is null) return ServiceResult<CatalogMappingView>.Fail("PRECONDITION_REQUIRED", "Kaydın sürümü gönderilmedi; sayfayı yenileyip yeniden deneyin.", 428);
            if (mapping.Version != expectedVersion) return ServiceResult<CatalogMappingView>.Fail("CONCURRENCY_CONFLICT", "Kayıt siz düzenlerken başka bir işlemle güncellendi. Sayfayı yenileyip tekrar deneyin.", 412);
            mapping.BumpVersion();
            if (mappingType == "attribute-values") mapping.LocalId = localId;
        }
        mapping.SnapshotId = command.SnapshotId; mapping.ExternalId = externalId; mapping.Status = command.Status.Trim(); mapping.VerifiedAt = timeProvider.GetUtcNow();
        // A mapping a user saves is theirs, even if it was filled from the template before; it also
        // becomes the connection-wide template for the other categories.
        if (mapping is BrandMapping brandMapping) brandMapping.Source = MappingSources.Manual;
        if (mapping is AttributeValueMapping valueMapping)
        {
            valueMapping.Source = MappingSources.Manual;
            if (command.UpdateTemplate)
            {
                await MappingTemplateStore.RecordValueAsync(db, tenantId, command.ConnectionId, scope, localId, externalId, mapping.VerifiedAt.Value, cancellationToken);
                await MappingTemplateFiller.FillValueInOtherCategoriesAsync(db, tenantId, command.ConnectionId, scope, localId, externalId, mapping.VerifiedAt.Value, cancellationToken);
            }
            await MappingTemplateFiller.RemoveDismissalAsync(db, tenantId, command.ConnectionId, MappingTemplateFiller.ValueKind, scope, localId, cancellationToken);
        }
        AttributeMapping? replaced = null;
        if (mappingType == "attributes")
        {
            var role = NormalizeRequirementRole(command.Role);
            if (role is not ("ATTRIBUTE" or "OPTION")) return ServiceResult<CatalogMappingView>.Fail("MAPPING_ROLE_INVALID", "Özellik eşleme rolü ATTRIBUTE veya OPTION olmalıdır.", 422);

            // Every panel category mapped to this marketplace category lists the attribute, as the template filler does
            // (MappingTemplateFiller.FillAttributesAsync); an option group goes in only when every one of them has room
            // for it, checked before anything is written (scan, 13 Nov 2026: one category picked at random got it).
            var categoryIds = await db.CategoryMappings.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == command.ConnectionId && x.ExternalId == scope && x.Status == "VERIFIED")
                .Select(x => x.LocalId).Distinct().OrderBy(x => x)
                .ToListAsync(cancellationToken);
            var requirements = await db.CategoryAttributeRequirements
                .Where(x => x.TenantId == tenantId && categoryIds.Contains(x.CategoryId) && x.AttributeId == localId)
                .ToDictionaryAsync(x => x.CategoryId, cancellationToken);
            if (role == "OPTION")
            {
                foreach (var categoryId in categoryIds.Where(id => requirements.GetValueOrDefault(id)?.Role != "OPTION"))
                {
                    var optionCount = await db.CategoryAttributeRequirements.CountAsync(x => x.TenantId == tenantId && x.CategoryId == categoryId && x.Role == "OPTION" && x.AttributeId != localId, cancellationToken);
                    if (optionCount >= 2) return ServiceResult<CatalogMappingView>.Fail("OPTION_LIMIT_EXCEEDED", "Bir kategoride en fazla 2 seçenek grubu tanımlanabilir.", 422);
                }
            }
            var field = await TakeFieldAsync(tenantId, command, localId, scope, externalId, external.Name, cancellationToken);
            if (field.Refusal is { } fieldRefusal) return fieldRefusal;
            replaced = field.Replaced;

            // Only now, every check passed: the template and the user's earlier removal go with this save (scan: a refused
            // mapping had already deleted the removal, so the next sync brought the removed mapping back).
            if (mapping is AttributeMapping attributeMapping)
            {
                attributeMapping.Source = MappingSources.Manual;
                if (command.UpdateTemplate)
                    await MappingTemplateStore.RecordAttributeAsync(db, tenantId, command.ConnectionId, externalId, localId, role, mapping.VerifiedAt.Value, cancellationToken);
                await MappingTemplateFiller.RemoveDismissalAsync(db, tenantId, command.ConnectionId, MappingTemplateFiller.AttributeKind, scope, localId, cancellationToken);
            }

            foreach (var categoryId in categoryIds)
            {
                var requirement = requirements.GetValueOrDefault(categoryId);
                if (requirement is null)
                {
                    db.CategoryAttributeRequirements.Add(new CategoryAttributeRequirement
                    {
                        Id = Guid.CreateVersion7(),
                        TenantId = tenantId,
                        CategoryId = categoryId,
                        AttributeId = localId,
                        IsRequired = external.IsRequired == true,
                        AllowsCustomValue = external.AllowsCustomValue == true,
                        IsPanelScoped = true,
                        Role = role,
                        DisplayOrder = external.SortOrder ?? 0,
                        Version = 1
                    });
                }
                else if (!requirement.IsPanelScoped || requirement.Role != role || requirement.IsRequired != (external.IsRequired == true)
                    || requirement.AllowsCustomValue != (external.AllowsCustomValue == true)
                    || requirement.DisplayOrder != (external.SortOrder ?? requirement.DisplayOrder))
                {
                    requirement.IsPanelScoped = true;
                    requirement.Role = role;
                    requirement.IsRequired = external.IsRequired == true;
                    requirement.AllowsCustomValue = external.AllowsCustomValue == true;
                    requirement.DisplayOrder = external.SortOrder ?? requirement.DisplayOrder;
                    requirement.BumpVersion();
                }
            }
        }
        // A marketplace brand the import listed as unmapped is settled by the user's mapping.
        if (mappingType == "brands" && scope.Length == 0)
        {
            var issueKey = ImportedBrandRule.IssueKey(command.ConnectionId, externalId);
            foreach (var issue in await db.OperationalIssues.Where(x => x.TenantId == tenantId && x.DedupeKey == issueKey && x.Status != IssueStatus.Resolved).ToListAsync(cancellationToken))
            {
                issue.Status = IssueStatus.Resolved;
                issue.ResolvedAt = timeProvider.GetUtcNow();
            }
        }
        await db.SaveChangesAsync(cancellationToken);
        // The attribute the field was taken from leaves the template as a removal would (DeleteMappingAsync).
        if (replaced is not null)
            await MappingTemplateStore.ForgetAttributeAsync(db, tenantId, command.ConnectionId, replaced.ExternalId, replaced.LocalId, replaced.Id, cancellationToken);
        // A newly mapped category inherits the attribute and value decisions made for the other
        // categories of this connection (see MappingTemplateFiller).
        if (mappingType == "categories")
        {
            await MappingTemplateFiller.FillCategoryAsync(db, tenantId, command.ConnectionId, externalId, timeProvider.GetUtcNow(), cancellationToken);
            // The category's marketplace fields and their value lists are read in the background, so the attribute
            // mapping and the product form have them without a button (skipped when a copy younger than a day is there).
            await ConnectionReferencePlan.QueueForSavedCategoryMappingAsync(db, tenantId, command.ConnectionId, externalId, $"mapping-reference:{command.ConnectionId:N}:{externalId}", timeProvider.GetUtcNow(), cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        return ServiceResult<CatalogMappingView>.Ok(Map(mapping));
    }

    // Two panel attributes on one marketplace field of a category would send two values for it (owner, 17 Dec 2026): a save
    // that would make it so is refused, naming the field and the attribute holding it. The attribute the person takes the
    // field from (ReplacesLocalId, at the version they saw) is removed in the same save, with the removal remembered as
    // DeleteMappingAsync does. One panel attribute on several fields is allowed: nothing here looks at the attribute's other fields.
    private async Task<(ServiceResult<CatalogMappingView>? Refusal, AttributeMapping? Replaced)> TakeFieldAsync(Guid tenantId, UpsertCatalogMappingCommand command, Guid localId,
        string scope, string externalId, string fieldName, CancellationToken cancellationToken)
    {
        var holders = await db.AttributeMappings
            .Where(x => x.TenantId == tenantId && x.ConnectionId == command.ConnectionId && x.ScopeExternalId == scope && x.ExternalId == externalId
                && x.LocalId != localId && x.Status == "VERIFIED")
            .OrderBy(x => x.Id)
            .ToListAsync(cancellationToken);
        var replaced = command.ReplacesLocalId is Guid replacesId ? holders.FirstOrDefault(x => x.LocalId == replacesId) : null;
        if (replaced is not null && replaced.Version != command.ReplacesVersion)
            return (ServiceResult<CatalogMappingView>.Fail("CONCURRENCY_CONFLICT", "Kayıt siz düzenlerken başka bir işlemle güncellendi. Sayfayı yenileyip tekrar deneyin.", 412), null);
        if (holders.FirstOrDefault(x => x != replaced) is { } holder)
        {
            var platformCode = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == command.ConnectionId).Select(x => x.PlatformCode).FirstOrDefaultAsync(cancellationToken);
            var holderName = (await AttributeFieldConflict.AttributeNamesAsync(db, tenantId, [holder.LocalId], cancellationToken))[0];
            var categoryName = await AttributeFieldConflict.CategoryNameAsync(db, tenantId, command.ConnectionId, scope, cancellationToken);
            var message = AttributeFieldConflict.TakenMessage(ListingVerificationPolicy.PlatformName(platformCode), categoryName, fieldName, holderName);
            return (ServiceResult<CatalogMappingView>.Fail(AttributeFieldConflict.Code, message, 409, AttributeFieldConflict.Fields(externalId, scope, [holder.LocalId, localId])), null);
        }
        if (replaced is not null)
        {
            db.AttributeMappings.Remove(replaced);
            await MappingTemplateFiller.DismissAsync(db, tenantId, command.ConnectionId, MappingTemplateFiller.AttributeKind, scope, replaced.LocalId, timeProvider.GetUtcNow(), cancellationToken);
        }
        return (null, replaced);
    }

    // Platform bridge: on the other connections, which marketplace attribute names the panel
    // attribute is mapped to (e.g. Kumaş → Trendyol "Materyal") and which value names its values are
    // mapped to (Siyah → "Siyah"). The target connection is left out.
    public async Task<ServiceResult<MarketplaceNameHintsView>> MarketplaceNameHintsAsync(Guid tenantId, Guid localAttributeId, Guid targetConnectionId, CancellationToken cancellationToken)
    {
        if (!await db.AttributeDefinitions.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.Id == localAttributeId, cancellationToken))
            return NotFound<MarketplaceNameHintsView>();
        var attributeTemplates = await db.AttributeMappingTemplates.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId != targetConnectionId && x.LocalAttributeId == localAttributeId)
            .Select(x => new { x.ConnectionId, x.ExternalAttributeId })
            .ToListAsync(cancellationToken);
        // reference_items holds ~10M rows and is indexed by snapshot, so every lookup goes through
        // one current snapshot (any category of the attribute: Trendyol ids and names are stable).
        var attributeNames = new List<string>();
        foreach (var connectionTemplates in attributeTemplates.GroupBy(x => x.ConnectionId))
        {
            var snapshotIds = await db.ReferenceSnapshots.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionTemplates.Key && x.ResourceType == "CATEGORY_ATTRIBUTES" && x.IsCurrent)
                .Select(x => x.Id)
                .ToListAsync(cancellationToken);
            var externalIds = connectionTemplates.Select(x => x.ExternalAttributeId).Distinct().ToArray();
            attributeNames.AddRange(await db.ReferenceItems.AsNoTracking()
                .Where(x => x.TenantId == tenantId && snapshotIds.Contains(x.SnapshotId) && x.ResourceType == "CATEGORY_ATTRIBUTES" && externalIds.Contains(x.ExternalId))
                .Select(x => x.Name.Trim())
                .Distinct()
                .ToListAsync(cancellationToken));
        }

        var localValueIds = await db.AttributeValues.AsNoTracking().Where(x => x.TenantId == tenantId && x.AttributeId == localAttributeId && x.IsActive).Select(x => x.Id).ToListAsync(cancellationToken);
        var valueTemplates = await db.AttributeValueMappingTemplates.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId != targetConnectionId && localValueIds.Contains(x.LocalValueId))
            .Select(x => new { x.ConnectionId, x.ExternalAttributeId, x.LocalValueId, x.ExternalValueId })
            .ToListAsync(cancellationToken);
        var valueNames = new Dictionary<Guid, IReadOnlyList<string>>();
        foreach (var connectionTemplates in valueTemplates.GroupBy(x => (x.ConnectionId, x.ExternalAttributeId)))
        {
            var suffix = "/" + connectionTemplates.Key.ExternalAttributeId;
            var snapshotIds = await db.ReferenceSnapshots.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionTemplates.Key.ConnectionId && x.ResourceType == "ATTRIBUTE_VALUES" && x.IsCurrent && x.ScopeExternalId.EndsWith(suffix))
                .OrderByDescending(x => x.ItemCount)
                .Select(x => x.Id)
                .Take(3)
                .ToListAsync(cancellationToken);
            var externalIds = connectionTemplates.Select(x => x.ExternalValueId).Distinct().ToArray();
            var names = (await db.ReferenceItems.AsNoTracking()
                    .Where(x => x.TenantId == tenantId && snapshotIds.Contains(x.SnapshotId) && x.ResourceType == "ATTRIBUTE_VALUES" && externalIds.Contains(x.ExternalId))
                    .Select(x => new { x.ExternalId, x.Name })
                    .ToListAsync(cancellationToken))
                .GroupBy(x => x.ExternalId)
                .ToDictionary(group => group.Key, group => group.First().Name.Trim());
            foreach (var template in connectionTemplates)
            {
                if (!names.TryGetValue(template.ExternalValueId, out var name) || name.Length == 0) continue;
                var current = valueNames.TryGetValue(template.LocalValueId, out var existing) ? existing : [];
                if (!current.Contains(name, StringComparer.OrdinalIgnoreCase)) valueNames[template.LocalValueId] = [.. current, name];
            }
        }
        return ServiceResult<MarketplaceNameHintsView>.Ok(new(attributeNames.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), valueNames));
    }

    public async Task<ServiceResult<IReadOnlyDictionary<Guid, IReadOnlyList<string>>>> AttributeNameHintsAsync(Guid tenantId, Guid targetConnectionId, CancellationToken cancellationToken)
    {
        var templates = await db.AttributeMappingTemplates.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId != targetConnectionId)
            .Select(x => new { x.ConnectionId, x.ExternalAttributeId, x.LocalAttributeId })
            .ToListAsync(cancellationToken);
        var hints = new Dictionary<Guid, IReadOnlyList<string>>();
        foreach (var connectionTemplates in templates.GroupBy(x => x.ConnectionId))
        {
            // Through the current attribute snapshots: reference_items is only indexed by snapshot.
            var snapshotIds = await db.ReferenceSnapshots.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionTemplates.Key && x.ResourceType == "CATEGORY_ATTRIBUTES" && x.IsCurrent)
                .Select(x => x.Id)
                .ToListAsync(cancellationToken);
            var externalIds = connectionTemplates.Select(x => x.ExternalAttributeId).Distinct().ToArray();
            var names = (await db.ReferenceItems.AsNoTracking()
                    .Where(x => x.TenantId == tenantId && snapshotIds.Contains(x.SnapshotId) && x.ResourceType == "CATEGORY_ATTRIBUTES" && externalIds.Contains(x.ExternalId))
                    .Select(x => new { x.ExternalId, x.Name })
                    .ToListAsync(cancellationToken))
                .GroupBy(x => x.ExternalId)
                .ToDictionary(group => group.Key, group => group.First().Name.Trim());
            foreach (var template in connectionTemplates)
            {
                if (!names.TryGetValue(template.ExternalAttributeId, out var name) || name.Length == 0) continue;
                var current = hints.TryGetValue(template.LocalAttributeId, out var existing) ? existing : [];
                if (!current.Contains(name, StringComparer.OrdinalIgnoreCase)) hints[template.LocalAttributeId] = [.. current, name];
            }
        }
        return ServiceResult<IReadOnlyDictionary<Guid, IReadOnlyList<string>>>.Ok(hints);
    }

    public async Task<ServiceResult<MappingConflictsView>> ListMappingConflictsAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        if (!await VisibleConnectionAsync(tenantId, connectionId, cancellationToken)) return NotFound<MappingConflictsView>();
        var mappings = await db.AttributeValueMappings.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Status == "VERIFIED")
            .Select(x => new { x.LocalId, x.ScopeExternalId, x.ExternalId, x.Version, x.VerifiedAt })
            .ToListAsync(cancellationToken);
        var rows = mappings
            .Select(x => new { x.LocalId, x.ScopeExternalId, x.ExternalId, x.Version, x.VerifiedAt, Category = x.ScopeExternalId.Split('/')[0], Attribute = MappingTemplateStore.AttributeOfValueScope(x.ScopeExternalId) ?? "" })
            .Where(x => x.Attribute.Length > 0)
            .ToList();
        // Hepsiburada's deliberate several values per panel value are not conflicts (MappingConflictRules).
        var platformCode = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId).Select(x => x.PlatformCode).SingleOrDefaultAsync(cancellationToken);
        var sameCategory = rows.GroupBy(x => (x.ScopeExternalId, x.LocalId)).Where(group => MappingConflictRules.IsSameCategoryConflict(platformCode, group.Select(x => x.ExternalId))).ToList();
        var crossCategory = rows.GroupBy(x => (x.Attribute, x.LocalId)).Where(group => MappingConflictRules.IsCrossCategoryConflict(platformCode, group.Select(x => (x.Category, x.ExternalId)))).ToList();
        if (sameCategory.Count == 0 && crossCategory.Count == 0) return ServiceResult<MappingConflictsView>.Ok(new([], []));

        // Names for display: panel values, categories, attributes and values from the current snapshots.
        var localIds = sameCategory.Select(group => group.Key.LocalId).Concat(crossCategory.Select(group => group.Key.LocalId)).Distinct().ToArray();
        var localNames = await db.AttributeValues.AsNoTracking().Where(x => x.TenantId == tenantId && localIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.Value, cancellationToken);
        var scopes = sameCategory.SelectMany(group => group.Select(x => x.ScopeExternalId)).Concat(crossCategory.SelectMany(group => group.Select(x => x.ScopeExternalId))).Distinct().ToArray();
        var categories = scopes.Select(scope => scope.Split('/')[0]).Distinct().ToArray();
        var snapshots = await db.ReferenceSnapshots.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.IsCurrent
                && ((x.ResourceType == "ATTRIBUTE_VALUES" && scopes.Contains(x.ScopeExternalId)) || (x.ResourceType == "CATEGORY_ATTRIBUTES" && categories.Contains(x.ScopeExternalId)) || (x.ResourceType == "CATEGORIES" && x.ScopeExternalId == "")))
            .Select(x => new { x.Id, x.ResourceType, x.ScopeExternalId })
            .ToListAsync(cancellationToken);
        var snapshotIds = snapshots.Select(x => x.Id).ToArray();
        var conflictRows = sameCategory.SelectMany(group => group).Concat(crossCategory.SelectMany(group => group)).ToList();
        var valueIds = conflictRows.Select(x => x.ExternalId).Distinct().ToArray();
        var attributeIds = conflictRows.Select(x => x.Attribute).Distinct().ToArray();
        var items = await db.ReferenceItems.AsNoTracking()
            .Where(x => x.TenantId == tenantId && snapshotIds.Contains(x.SnapshotId)
                && ((x.ResourceType == "CATEGORIES" && categories.Contains(x.ExternalId))
                    || (x.ResourceType == "CATEGORY_ATTRIBUTES" && attributeIds.Contains(x.ExternalId))
                    || (x.ResourceType == "ATTRIBUTE_VALUES" && valueIds.Contains(x.ExternalId))))
            .Select(x => new { x.SnapshotId, x.ExternalId, x.Name })
            .ToListAsync(cancellationToken);
        var snapshotById = snapshots.ToDictionary(x => x.Id);
        var names = items.GroupBy(x => (snapshotById[x.SnapshotId].ResourceType, snapshotById[x.SnapshotId].ScopeExternalId, x.ExternalId)).ToDictionary(group => group.Key, group => group.First().Name);
        string Name(string resourceType, string scope, string externalId) => names.TryGetValue((resourceType, scope, externalId), out var name) ? name : externalId;
        var templates = await db.AttributeValueMappingTemplates.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && localIds.Contains(x.LocalValueId))
            .ToDictionaryAsync(x => (x.ExternalAttributeId, x.LocalValueId), x => x.ExternalValueId, cancellationToken);

        var same = sameCategory.Select(group =>
        {
            var (scope, localId) = group.Key;
            var category = scope.Split('/')[0];
            var attribute = MappingTemplateStore.AttributeOfValueScope(scope)!;
            return new MappingConflictView(scope, Name("CATEGORIES", "", category), Name("CATEGORY_ATTRIBUTES", category, attribute), localId, localNames.GetValueOrDefault(localId, ""),
                group.OrderByDescending(x => x.VerifiedAt).Select(x => new MappingConflictOptionView(x.ExternalId, Name("ATTRIBUTE_VALUES", scope, x.ExternalId), x.Version, x.VerifiedAt, 1)).ToList(),
                templates.GetValueOrDefault((attribute, localId)));
        }).OrderBy(x => x.CategoryName).ThenBy(x => x.AttributeName).ThenBy(x => x.LocalValueName).ToList();
        var cross = crossCategory.Select(group =>
        {
            var (attribute, localId) = group.Key;
            var sample = group.First();
            return new MappingConflictView("", "", Name("CATEGORY_ATTRIBUTES", sample.Category, attribute), localId, localNames.GetValueOrDefault(localId, ""),
                group.GroupBy(x => x.ExternalId).OrderByDescending(values => values.Count())
                    .Select(values => new MappingConflictOptionView(values.Key, Name("ATTRIBUTE_VALUES", values.First().ScopeExternalId, values.Key), 0, values.Max(x => x.VerifiedAt), values.Select(x => x.Category).Distinct().Count(),
                        values.OrderBy(x => x.ScopeExternalId, StringComparer.Ordinal).Select(x => new MappingConflictScopeView(x.ScopeExternalId, Name("CATEGORIES", "", x.Category), x.Version)).ToList()))
                    .ToList(),
                templates.GetValueOrDefault((attribute, localId)));
        }).OrderBy(x => x.AttributeName).ThenBy(x => x.LocalValueName).ToList();
        return ServiceResult<MappingConflictsView>.Ok(new(same, cross));
    }

    public async Task<ServiceResult<IReadOnlyList<ConnectionAttributeDefaultView>>> ListAttributeDefaultsAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        if (!await VisibleConnectionAsync(tenantId, connectionId, cancellationToken)) return NotFound<IReadOnlyList<ConnectionAttributeDefaultView>>();
        var rows = await db.ConnectionAttributeDefaults.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId)
            .OrderBy(x => x.AttributeName)
            .ToListAsync(cancellationToken);
        return ServiceResult<IReadOnlyList<ConnectionAttributeDefaultView>>.Ok(rows.Select(MapDefault).ToList());
    }

    public async Task<ServiceResult<ConnectionAttributeDefaultView>> UpsertAttributeDefaultAsync(Guid tenantId, Guid connectionId, string externalAttributeId, UpsertConnectionAttributeDefaultCommand command, CancellationToken cancellationToken)
    {
        if (!await VisibleConnectionAsync(tenantId, connectionId, cancellationToken)) return NotFound<ConnectionAttributeDefaultView>();
        var attributeId = externalAttributeId.Trim();
        var attributeName = command.AttributeName?.Trim() ?? "";
        var valueId = string.IsNullOrWhiteSpace(command.ExternalValueId) ? null : command.ExternalValueId.Trim();
        var customValue = string.IsNullOrWhiteSpace(command.CustomValue) ? null : command.CustomValue.Trim();
        var sourceField = string.IsNullOrWhiteSpace(command.SourceField) ? null : command.SourceField.Trim().ToUpperInvariant();
        if (attributeId.Length is 0 or > 256 || attributeName.Length is 0 or > 256)
            return ServiceResult<ConnectionAttributeDefaultView>.Fail("ATTRIBUTE_DEFAULT_INVALID", "Varsayılan için pazaryeri özelliği ve adı gereklidir.", 422);
        if (new[] { valueId, customValue, sourceField }.Count(value => value is not null) != 1)
            return ServiceResult<ConnectionAttributeDefaultView>.Fail("ATTRIBUTE_DEFAULT_VALUE_REQUIRED", "Varsayılan için listeden bir değer, serbest metin ya da bir ürün bilgisi seçilmelidir.", 422);
        if (sourceField is not null && !ProductFieldSources.All.Contains(sourceField))
            return ServiceResult<ConnectionAttributeDefaultView>.Fail("ATTRIBUTE_DEFAULT_SOURCE_INVALID", "Ürün bilgisi olarak Model Kodu, Stok Kodu, Barkod veya Ürün Adı seçilebilir.", 422);
        // Pazarama and the others send listed value ids only, so a product field could never reach them.
        if (sourceField is not null && !await db.PlatformConnections.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.Id == connectionId && ProductFieldSources.Platforms.Contains(x.PlatformCode), cancellationToken))
            return ServiceResult<ConnectionAttributeDefaultView>.Fail("ATTRIBUTE_DEFAULT_SOURCE_UNSUPPORTED", "Ürün bilgisi bu pazaryerinde kullanılamaz.", 422);
        if ((valueId?.Length ?? 0) > 256 || (customValue?.Length ?? 0) > 320 || (command.ValueName?.Trim().Length ?? 0) > 320)
            return ServiceResult<ConnectionAttributeDefaultView>.Fail("ATTRIBUTE_DEFAULT_INVALID", "Varsayılan değer çok uzun.", 422);
        var row = await db.ConnectionAttributeDefaults.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ExternalAttributeId == attributeId, cancellationToken);
        if (row is null)
        {
            row = new ConnectionAttributeDefault { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ExternalAttributeId = attributeId, AttributeName = attributeName, Version = 1 };
            db.ConnectionAttributeDefaults.Add(row);
        }
        else row.BumpVersion();
        row.AttributeName = attributeName;
        row.ExternalValueId = valueId;
        row.ValueName = valueId is null ? null : command.ValueName?.Trim();
        row.CustomValue = customValue;
        row.SourceField = sourceField;
        row.UpdatedAt = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<ConnectionAttributeDefaultView>.Ok(MapDefault(row));
    }

    public async Task<ServiceResult<bool>> DeleteAttributeDefaultAsync(Guid tenantId, Guid connectionId, string externalAttributeId, CancellationToken cancellationToken)
    {
        if (!await VisibleConnectionAsync(tenantId, connectionId, cancellationToken)) return NotFound<bool>();
        var attributeId = externalAttributeId.Trim();
        var removed = await db.ConnectionAttributeDefaults.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ExternalAttributeId == attributeId).ExecuteDeleteAsync(cancellationToken);
        return removed == 0 ? NotFound<bool>() : ServiceResult<bool>.Ok(true);
    }

    private static ConnectionAttributeDefaultView MapDefault(ConnectionAttributeDefault value) =>
        new(value.ExternalAttributeId, value.AttributeName, value.ExternalValueId, value.ValueName, value.CustomValue, value.UpdatedAt,
            value.Version, value.SourceField);

    private Task<bool> IsShopifyAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        db.PlatformConnections.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.Id == connectionId && x.PlatformCode == PlatformCodes.Shopify, cancellationToken);

    // The current list's entry for a typed Shopify product type: the store's own spelling when it already holds the type
    // (by ShopifyProductTypeNames.Key), else a new flat entry added to the list.
    private async Task<ReferenceItem> ShopifyProductTypeEntryAsync(Guid tenantId, ReferenceSnapshot snapshot, string typed, CancellationToken cancellationToken)
    {
        var items = await db.ReferenceItems.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.SnapshotId == snapshot.Id && x.ResourceType == "CATEGORIES")
            .ToListAsync(cancellationToken);
        var key = ShopifyProductTypeNames.Key(typed);
        var known = items.Where(x => x.ParentExternalId == null && ShopifyProductTypeNames.Key(x.ExternalId) == key)
            .OrderByDescending(x => x.IsActive).ThenBy(x => x.ExternalId == typed ? 0 : 1).ThenBy(x => x.ExternalId, StringComparer.Ordinal)
            .FirstOrDefault();
        if (known is not null) return known;
        var item = new ReferenceItem
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = snapshot.ConnectionId,
            SnapshotId = snapshot.Id,
            ResourceType = "CATEGORIES",
            ExternalId = typed,
            ParentExternalId = null,
            Name = typed,
            NormalizedName = typed.ToUpperInvariant(),
            Path = typed,
            Depth = 0,
            IsLeaf = true,
            IsActive = true,
            PayloadHash = ShopifyProductTypeNames.PayloadHash(typed),
            SortOrder = items.Count
        };
        db.ReferenceItems.Add(item);
        var tracked = await db.ReferenceSnapshots.SingleAsync(x => x.TenantId == tenantId && x.Id == snapshot.Id, cancellationToken);
        tracked.ItemCount = items.Count + 1;
        return item;
    }

    // "Birebir Eşle" on Eşleştirmeler › Kategori Eşleme › Shopify: every active leaf panel category without a mapping on
    // this store whose name is one of the store's product types gets it. A user action; it never changes a mapping and
    // never creates a type. With apply false it only counts, for the confirmation.
    public async Task<ServiceResult<ShopifyExactCategoryMatchView>> ExactMatchShopifyCategoriesAsync(Guid tenantId, Guid connectionId, bool apply, CancellationToken cancellationToken)
    {
        if (!await VisibleConnectionAsync(tenantId, connectionId, cancellationToken)) return NotFound<ShopifyExactCategoryMatchView>();
        if (!await IsShopifyAsync(tenantId, connectionId, cancellationToken)) return ServiceResult<ShopifyExactCategoryMatchView>.Fail("SHOPIFY_CONNECTION_REQUIRED", "Birebir eşleme yalnız Shopify bağlantısında yapılır.", 422);
        var snapshot = await db.ReferenceSnapshots.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == "CATEGORIES" && x.ScopeExternalId == "" && x.IsCurrent, cancellationToken);
        if (snapshot is null) return ServiceResult<ShopifyExactCategoryMatchView>.Fail("REFERENCE_SNAPSHOT_UNAVAILABLE", "Shopify ürün türü listesi henüz alınmamış; önce Senkronize Et ile listeyi alın.", 422);
        var productTypes = await db.ReferenceItems.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.SnapshotId == snapshot.Id && x.ResourceType == "CATEGORIES" && x.IsActive && x.IsLeaf && x.ParentExternalId == null)
            .Select(x => x.ExternalId)
            .ToListAsync(cancellationToken);
        var mappedIds = db.CategoryMappings.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ScopeExternalId == "").Select(x => x.LocalId);
        var unmapped = await db.Categories.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.IsActive && x.IsLeaf && !mappedIds.Contains(x.Id))
            .Select(x => new { x.Id, x.Name })
            .ToListAsync(cancellationToken);
        var plan = ShopifyProductTypeNames.PlanExactMatches(unmapped.Select(x => (x.Id, x.Name)), productTypes);
        if (apply && plan.Matches.Count > 0)
        {
            var now = timeProvider.GetUtcNow();
            foreach (var match in plan.Matches)
                db.CategoryMappings.Add(new CategoryMapping
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenantId,
                    ConnectionId = connectionId,
                    SnapshotId = snapshot.Id,
                    LocalId = match.CategoryId,
                    ScopeExternalId = "",
                    ExternalId = match.ProductType,
                    Status = "VERIFIED",
                    VerifiedAt = now,
                    Version = 1
                });
            try { await db.SaveChangesAsync(cancellationToken); }
            catch (DbUpdateException)
            {
                return ServiceResult<ShopifyExactCategoryMatchView>.Fail("CONCURRENCY_CONFLICT", "Eşlemeler bu sırada başka bir işlemle değişti; sayfayı yenileyip yeniden deneyin.", 409);
            }
        }
        return ServiceResult<ShopifyExactCategoryMatchView>.Ok(new(
            plan.Matches.Count, plan.WithoutTypeCount, plan.AmbiguousCount, apply && plan.Matches.Count > 0,
            plan.Matches.Select(x => new ShopifyExactCategoryMatchItem(x.CategoryId, x.CategoryName, x.ProductType)).ToList()));
    }

    public async Task<ServiceResult<bool>> DeleteMappingAsync(Guid tenantId, string mappingType, Guid localId, Guid connectionId, string? scopeExternalId, string? externalId, long expectedVersion, CancellationToken cancellationToken)
    {
        if (!await VisibleConnectionAsync(tenantId, connectionId, cancellationToken)) return NotFound<bool>();
        var scope = string.IsNullOrWhiteSpace(scopeExternalId) ? "" : scopeExternalId.Trim();
        var query = Query(mappingType).Where(x => x.TenantId == tenantId && x.LocalId == localId && x.ConnectionId == connectionId && x.ScopeExternalId == scope);
        if (!string.IsNullOrWhiteSpace(externalId)) query = query.Where(x => x.ExternalId == externalId.Trim());
        var candidates = await query.OrderBy(x => x.ExternalId).Take(2).ToListAsync(cancellationToken);
        if (candidates.Count > 1) return ServiceResult<bool>.Fail("MAPPING_EXTERNAL_ID_REQUIRED", "Bu panel değerinin birden fazla pazar yeri değeri var; externalId belirtilmelidir.", 409);
        var mapping = candidates.SingleOrDefault();
        if (mapping is null) return NotFound<bool>();
        if (mapping.Version != expectedVersion) return ServiceResult<bool>.Fail("CONCURRENCY_CONFLICT", "Kayıt siz düzenlerken başka bir işlemle güncellendi. Sayfayı yenileyip tekrar deneyin.", 412);
        db.Remove(mapping);
        // The user removed it from this category: the template fill must not bring it back here.
        if (mapping is AttributeValueMapping)
            await MappingTemplateFiller.DismissAsync(db, tenantId, connectionId, MappingTemplateFiller.ValueKind, mapping.ScopeExternalId, mapping.LocalId, timeProvider.GetUtcNow(), cancellationToken);
        else if (mapping is AttributeMapping)
            await MappingTemplateFiller.DismissAsync(db, tenantId, connectionId, MappingTemplateFiller.AttributeKind, mapping.ScopeExternalId, mapping.LocalId, timeProvider.GetUtcNow(), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        if (mapping is AttributeValueMapping)
            await MappingTemplateStore.ForgetValueAsync(db, tenantId, connectionId, mapping.ScopeExternalId, mapping.LocalId, mapping.ExternalId, mapping.Id, cancellationToken);
        else if (mapping is AttributeMapping)
            await MappingTemplateStore.ForgetAttributeAsync(db, tenantId, connectionId, mapping.ExternalId, mapping.LocalId, mapping.Id, cancellationToken);
        return ServiceResult<bool>.Ok(true);
    }

    private IQueryable<CatalogMapping> Query(string type) => type switch
    {
        "categories" => db.CategoryMappings,
        "brands" => db.BrandMappings,
        "attributes" => db.AttributeMappings,
        "attribute-values" => db.AttributeValueMappings,
        _ => throw new ArgumentException("Geçersiz mapping türü.", nameof(type))
    };

    private static CatalogMapping New(string type) => type switch
    {
        "categories" => new CategoryMapping { ExternalId = "", Status = "" },
        "brands" => new BrandMapping { ExternalId = "", Status = "" },
        "attributes" => new AttributeMapping { ExternalId = "", Status = "" },
        "attribute-values" => new AttributeValueMapping { ExternalId = "", Status = "" },
        _ => throw new ArgumentException("Geçersiz mapping türü.", nameof(type))
    };

    private Task<bool> LocalExistsAsync(Guid tenantId, string type, Guid localId, CancellationToken cancellationToken) => type switch
    {
        "categories" => db.Categories.AnyAsync(x => x.TenantId == tenantId && x.Id == localId && x.IsActive && x.IsLeaf, cancellationToken),
        "brands" => db.Brands.AnyAsync(x => x.TenantId == tenantId && x.Id == localId && x.IsActive, cancellationToken),
        "attributes" => db.AttributeDefinitions.AnyAsync(x => x.TenantId == tenantId && x.Id == localId && x.IsActive, cancellationToken),
        "attribute-values" => db.AttributeValues.AnyAsync(x => x.TenantId == tenantId && x.Id == localId && x.IsActive, cancellationToken),
        _ => Task.FromResult(false)
    };

    private Task<bool> VisibleConnectionAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        db.PlatformConnections.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.Id == connectionId && (x.Status == "ACTIVE" || x.Status == "VERIFIED"), cancellationToken);

    private static CatalogMappingView Map(CatalogMapping value, int? missingRequiredAttributeCount = null) =>
        new(value.Id, value.ConnectionId, value.SnapshotId, value.LocalId, value.ScopeExternalId, value.ExternalId, value.Status, value.VerifiedAt,
            value.Version, missingRequiredAttributeCount,
        value switch { AttributeValueMapping valueMapping => valueMapping.Source, AttributeMapping attributeMapping => attributeMapping.Source, _ => null });
    private static string NormalizeRequirementRole(string? value) => string.Equals(value?.Trim(), "OPTION", StringComparison.OrdinalIgnoreCase)
        ? "OPTION" : string.Equals(value?.Trim(), "ATTRIBUTE", StringComparison.OrdinalIgnoreCase) ? "ATTRIBUTE" : value?.Trim().ToUpperInvariant()
        ?? "";
    private static ServiceResult<T> NotFound<T>() => ServiceResult<T>.Fail("RESOURCE_NOT_FOUND", "Kayıt bulunamadı.", 404);
}
