using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// The brand picker of Eşleştirmeler (ReferenceDataService forwards to it): a summary, a search and a lookup of the current brand
// list, and the unmapped brands. ARC-010 phase 3: with References:SharedStore:Reads on (SharedReferenceReads, on by default)
// the list comes from the shared store while it holds exactly the connection's list.
internal sealed class BrandReferenceReader(AppDbContext db, IConfiguration? configuration)
{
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

    // A list in the shared store (every shared brand list since D6/D7): prefix matches from its (ListId, NormalizedName COLLATE "C")
    // index in name order, contains matches from its trigram index (AddSharedReferenceBrandSearchIndexes), an id from its key. A
    // connection's own rows (a RETIRED- list, a list the store does not hold) lost their two search indexes with D7 (migration
    // DropConnectionCopiesOfSharedReferenceLists): read through the unique (TenantId, SnapshotId, ResourceType, ExternalId) index; such
    // a list is small, except a whole brand list a connection keeps while another connection still reads the store's version
    // (SharedReferenceHolders; never on live with one connection per marketplace), searched without them until the store moves.
    // No query reads the whole list of the store.
    public async Task<ServiceResult<ReferenceSliceView>> SearchBrandsAsync(Guid tenantId, Guid connectionId, string? query, int? limit, CancellationToken cancellationToken)
    {
        var take = limit is null ? DefaultBrandSearchLimit : Math.Clamp(limit.Value, 1, MaximumBrandSearchLimit);
        var snapshotResult = await CurrentBrandSnapshotAsync(tenantId, connectionId, cancellationToken);
        if (!snapshotResult.Succeeded) return new ServiceResult<ReferenceSliceView>(null, snapshotResult.Error);
        var snapshot = snapshotResult.Value!;
        var text = (query ?? "").Trim();
        if (text.Length > 160) text = text[..160];
        var items = BrandItems(tenantId, snapshot).Where(x => x.IsActive);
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
        var rows = await BrandItems(tenantId, snapshot).Where(x => ids.Contains(x.ExternalId)).Select(BrandRow).ToListAsync(cancellationToken);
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
            ? await BrandItems(tenantId, snapshot.Value!).Where(x => ids.Contains(x.ExternalId)).Select(x => new { x.ExternalId, x.Name }).ToDictionaryAsync(x => x.ExternalId, x => x.Name, StringComparer.Ordinal, cancellationToken)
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

    // The connection's current brand list; SharedListId is the shared list that holds exactly that list (same ContentHash and
    // entry count), looked up by every path while References:SharedStore:Reads is on (SharedReferenceReads). The id, time and count
    // shown are always the connection's own: a brand mapping keeps pointing at the connection's snapshot.
    internal sealed record BrandSnapshot(Guid Id, DateTimeOffset FetchedAt, int ItemCount, string ContentHash, Guid? SharedListId)
    {
        public ReferenceSliceView Slice(IReadOnlyList<ReferenceItemView> items) => new(Id, Brands, FetchedAt, ItemCount, items);
    }

    // The columns the brand readers use, from either table, so each reader's query is written once.
    internal sealed class BrandEntry
    {
        public required string ExternalId { get; init; }
        public string? ParentExternalId { get; init; }
        public required string Name { get; init; }
        public required string NormalizedName { get; init; }
        public required string Path { get; init; }
        public int Depth { get; init; }
        public bool IsLeaf { get; init; }
        public bool IsActive { get; init; }
        public bool? IsRequired { get; init; }
        public bool? AllowsCustomValue { get; init; }
        public bool? AllowsMultipleValues { get; init; }
    }

    private static readonly System.Linq.Expressions.Expression<Func<BrandEntry, BrandSearchRow>> BrandRow = x =>
        new BrandSearchRow(x.NormalizedName, new ReferenceItemView(x.ExternalId, x.ParentExternalId, x.Name, x.Path, x.Depth, x.IsLeaf, x.IsActive, x.IsRequired, x.AllowsCustomValue, x.AllowsMultipleValues));

    // The connection's own rows ("BRANDS" stays a literal in the SQL, so the partial brand indexes apply), or the shared list's
    // when the snapshot found one. The projection adds no SQL of its own: the readers' filters land on the table's columns.
    private IQueryable<BrandEntry> BrandItems(Guid tenantId, BrandSnapshot snapshot) =>
        snapshot.SharedListId is { } listId
            ? db.Set<SharedReferenceItem>().AsNoTracking().Where(x => x.ListId == listId)
                .Select(x => new BrandEntry
                {
                    ExternalId = x.ExternalId,
                    ParentExternalId = x.ParentExternalId,
                    Name = x.Name,
                    NormalizedName = x.NormalizedName,
                    Path = x.Path,
                    Depth = x.Depth,
                    IsLeaf = x.IsLeaf,
                    IsActive = x.IsActive,
                    IsRequired = x.IsRequired,
                    AllowsCustomValue = x.AllowsCustomValue,
                    AllowsMultipleValues = x.AllowsMultipleValues
                })
            : db.ReferenceItems.AsNoTracking().Where(x => x.TenantId == tenantId && x.SnapshotId == snapshot.Id && x.ResourceType == "BRANDS")
                .Select(x => new BrandEntry
                {
                    ExternalId = x.ExternalId,
                    ParentExternalId = x.ParentExternalId,
                    Name = x.Name,
                    NormalizedName = x.NormalizedName,
                    Path = x.Path,
                    Depth = x.Depth,
                    IsLeaf = x.IsLeaf,
                    IsActive = x.IsActive,
                    IsRequired = x.IsRequired,
                    AllowsCustomValue = x.AllowsCustomValue,
                    AllowsMultipleValues = x.AllowsMultipleValues
                });

    private async Task<ServiceResult<BrandSnapshot>> CurrentBrandSnapshotAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        if (!await VisibleConnectionAsync(tenantId, connectionId, cancellationToken)) return NotFound<BrandSnapshot>();
        var snapshot = await db.ReferenceSnapshots.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == Brands && x.ScopeExternalId == "" && x.IsCurrent)
            .OrderByDescending(x => x.FetchedAt)
            .Select(x => new BrandSnapshot(x.Id, x.FetchedAt, x.ItemCount, x.ContentHash, null))
            .FirstOrDefaultAsync(cancellationToken);
        if (snapshot is null)
            return ServiceResult<BrandSnapshot>.Fail("REFERENCE_SNAPSHOT_UNAVAILABLE", "Bu mağazanın kategori ve özellik listesi henüz alınmadı; Eşleştirmeler › Kategori Eşleme'de Senkronize Et ile listeyi yenileyin.", 422);
        // D6: a connection that keeps no rows of its list (it lives in the store only) reads the store whatever the switch says; the switch
        // off sends only a connection that still has its own rows to them.
        var ownRows = await db.ReferenceItems.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.SnapshotId == snapshot.Id, cancellationToken);
        if (!SharedReferenceReads.IsOn(configuration) && ownRows) return ServiceResult<BrandSnapshot>.Ok(snapshot);
        var listId = await SharedReferenceReads.ListForAsync(db, tenantId, connectionId, Brands, "", snapshot.ContentHash, snapshot.ItemCount, cancellationToken);
        // No rows of its own and the store's lookup failed (or holds no list of this version): an error, never an empty list that reads
        // as "no brand matches".
        if (listId is null && !ownRows && snapshot.ItemCount > 0)
            return ServiceResult<BrandSnapshot>.Fail("REFERENCE_LIST_UNAVAILABLE", "Marka listesi şu anda okunamadı; birkaç dakika sonra yeniden deneyin.", 503);
        return ServiceResult<BrandSnapshot>.Ok(snapshot with { SharedListId = listId });
    }

    private Task<bool> VisibleConnectionAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        db.PlatformConnections.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.Id == connectionId && (x.Status == ConnectionStatus.Active || x.Status == ConnectionStatus.Verified), cancellationToken);

    private static ServiceResult<T> NotFound<T>() => ServiceResult<T>.Fail("RESOURCE_NOT_FOUND", "Kayıt bulunamadı.", 404);
}
