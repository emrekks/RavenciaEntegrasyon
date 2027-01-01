using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

internal sealed partial class ReferenceSyncService
{
    // ISLEYICI-11 (16 Nov 2026): reference pages in one read, guards against a list that never ends with empty pages
    // (the item limits never fill then). 1,000 items a page reach MaxReferenceItems in 500 pages, 2,000 brands a page
    // MaxBrandReferenceItems in 1,000. A page here is one answer of the adapter: Trendyol's holds several of the
    // marketplace's brand pages (TrendyolHttpClient.ReadBrandPagesAsync).
    internal const int ReferencePageCap = 2_000;
    internal const int BrandReferencePageCap = 5_000;
    private static readonly PageGuard BrandReferencePageGuard = new(MaxPages: BrandReferencePageCap, StopOnRepeatedCursor: true);

    internal static string ContentHashOf(IEnumerable<RemoteReferenceItem> items) =>
        Hash(JsonSerializer.Serialize(items.OrderBy(x => x.ExternalId, StringComparer.Ordinal)
            .Select(x => new { x.ExternalId, x.ParentExternalId, x.Name, x.Path, x.Depth, x.IsLeaf, x.IsActive, x.IsRequired, x.AllowsCustomValue, x.AllowsMultipleValues })));

    // mayReuse: the list is wanted for the work, not asked for by name on the screen (SharedReferenceReuse).
    internal async Task<bool> SyncReferences(Guid tenantId, Guid connectionId, string payloadJson, string correlationId, CancellationToken cancellationToken, bool mayReuse = false)
    {
        var (resourceType, parentExternalId) = ReferenceResource(payloadJson);
        if (!await IsValidReferenceScope(tenantId, connectionId, resourceType, parentExternalId, cancellationToken)) return false;
        if (resourceType == "BRANDS") return await new SharedBrandList(db, sharedStore, Shrink, timeProvider).TakeAsync(tenantId, connectionId, run.JobId, RevalidateMappingsForCurrentSnapshotAsync, cancellationToken)
            || await SyncBrandReferences(tenantId, connectionId, correlationId, cancellationToken);
        var reused = mayReuse ? await SharedReferenceReuse.FindAsync(db, sharedStore, tenantId, connectionId, resourceType, parentExternalId, timeProvider, cancellationToken) : null;
        var items = reused?.Items ?? [];
        var visitedCursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        while (reused is null && !cancellationToken.IsCancellationRequested)
        {
            TrackRequest();
            var pageSize = resourceType == "BRANDS" ? 2000 : 1000;
            var result = await references.ReadAsync(Context(tenantId, connectionId, correlationId, $"reference-sync:{resourceType}:{parentExternalId}:{cursor}"), new(resourceType, parentExternalId), new(cursor, pageSize), cancellationToken);
            if (!result.IsSuccess) { TrackResultFailure(result.Error); throw JobProcessingException.FromAdapter(result.Error!); }
            foreach (var _ in result.Value!.Items) TrackReceived();
            items.AddRange(result.Value!.Items);
            if (items.Count > MaxReferenceItems) throw new JobProcessingException(JobExecutionResult.ManualReview("REFERENCE_RESULT_LIMIT_EXCEEDED", "Referans yanıtı güvenli işleme sınırını aştı."));
            cursor = result.Value.NextCursor;
            if (!result.Value.HasMore) break;
            if (string.IsNullOrWhiteSpace(cursor) || !visitedCursors.Add(cursor)) throw new JobProcessingException(JobExecutionResult.ManualReview("REFERENCE_CURSOR_INVALID", "Referans sayfalama imleci eksik veya yinelendi."));
            // ISLEYICI-11: empty pages under ever new cursors fill neither the item limit nor the visited set's repeat check.
            if (visitedCursors.Count >= ReferencePageCap) throw new JobProcessingException(JobExecutionResult.ManualReview("REFERENCE_PAGE_CAP",
                $"Referans listesi {ReferencePageCap} sayfayı aştı; okuma durduruldu, paneldeki mevcut liste korunuyor."));
        }

        cancellationToken.ThrowIfCancellationRequested();
        // Shopify's categories are the store's product types, read from its products: a store with none answers an empty
        // list, and a type a panel category is mapped to that no product carries yet (typed on Eşleştirmeler, created by
        // the first publication) stays in the list so its mapping holds.
        var shopifyProductTypes = resourceType == "CATEGORIES"
            && await db.PlatformConnections.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.Id == connectionId && x.PlatformCode == PlatformCodes.Shopify, cancellationToken);
        if (shopifyProductTypes)
        {
            var listed = items.Select(x => x.ExternalId).ToHashSet(StringComparer.Ordinal);
            var mappedTypes = await db.CategoryMappings.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ScopeExternalId == "" && x.Status == "VERIFIED")
                .Select(x => x.ExternalId).Distinct().ToListAsync(cancellationToken);
            foreach (var mappedType in mappedTypes.Where(x => !listed.Contains(x) && ShopifyProductTypeNames.Clean(x) is not null))
                items.Add(new RemoteReferenceItem("CATEGORIES", mappedType, null, mappedType.Trim(), mappedType.Trim(), 0, true, true, JsonSerializer.Serialize(mappedType)));
        }
        if (items.Count == 0 && resourceType is "CATEGORIES" or "BRANDS"
            && !shopifyProductTypes) throw new JobProcessingException(JobExecutionResult.Blocked("REFERENCE_EMPTY_RESPONSE",
                $"Marketplace {resourceType} salt-okunur çağrısı boş koleksiyon döndürdü; mevcut snapshot korunuyor."));
        if (items.Any(x => !string.Equals(x.ResourceType, resourceType, StringComparison.Ordinal) || string.IsNullOrWhiteSpace(x.ExternalId)
            || string.IsNullOrWhiteSpace(x.Name))) throw new JobProcessingException(JobExecutionResult.ManualReview("REFERENCE_CONTRACT_INVALID",
            "Referans yanıtı zorunlu kimlik, ad veya kapsam sözleşmesini sağlamıyor."));
        var ordered = items.OrderBy(x => x.ExternalId, StringComparer.Ordinal).ToList();
        if (resourceType == "ATTRIBUTE_VALUES")
        {
            if (!TryDeduplicateRepeatedEnumValues(ordered, out var uniqueValues))
                throw new JobProcessingException(JobExecutionResult.ManualReview("REFERENCE_IDENTIFIERS_DUPLICATE", "Hepsiburada değer yanıtı aynı uzak kimliği farklı seçenek bilgileriyle döndürdü; snapshot korunuyor."));
            ordered = uniqueValues.ToList();
        }
        if (ordered.Select(x => x.ExternalId).Distinct(StringComparer.Ordinal)
            .Count() != ordered.Count) throw new JobProcessingException(JobExecutionResult.ManualReview("REFERENCE_IDENTIFIERS_DUPLICATE",
                "Referans yanıtı yinelenen uzak kimlik içeriyor."));
        var identifiers = ordered.Select(x => x.ExternalId).ToHashSet(StringComparer.Ordinal);
        var scopeIsValid = resourceType == "CATEGORIES"
            ? ordered.All(x => x.ParentExternalId is null || (!string.Equals(x.ExternalId, x.ParentExternalId, StringComparison.Ordinal) && identifiers.Contains(x.ParentExternalId)))
            : ordered.All(x => string.Equals(x.ParentExternalId ?? "", parentExternalId ?? "", StringComparison.Ordinal));
        if (!scopeIsValid) throw new JobProcessingException(JobExecutionResult.ManualReview("REFERENCE_CONTRACT_INVALID", "Referans yanıtı geçerli kapsam veya kategori hiyerarşisi sağlamıyor."));
        var contentHash = ContentHashOf(ordered);
        var now = timeProvider.GetUtcNow();
        var fetchedAt = reused?.FetchedAt ?? now;
        var scope = parentExternalId ?? "";
        // 28-2: a list far below the one it would replace is not taken (the brand list's rule); Shopify's types are the store's own.
        var toStore = shopifyProductTypes || await Shrink.HoldAsync(tenantId, connectionId, resourceType, scope, ordered.Count, now, cancellationToken);
        var sourceVersion = await SourceVersionAsync(tenantId, connectionId, cancellationToken);

        // Reference refresh can be invoked while the caller already owns a transaction.
        // In that case, participate in it instead of trying to begin a nested transaction.
        await using var transaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;
        // D6: a shared list goes into the store only (SharedReferenceWriter; null: the connection's rows as before).
        var shared = await SharedReferenceWriter.ForAsync(db, sharedStore, tenantId, connectionId, resourceType, scope, cancellationToken);
        var snapshots = await db.ReferenceSnapshots.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == resourceType && x.ScopeExternalId == scope).ToListAsync(cancellationToken);
        var snapshot = snapshots.SingleOrDefault(x => x.ContentHash == contentHash);
        foreach (var current in snapshots.Where(x => x.IsCurrent && x.Id != snapshot?.Id)) current.IsCurrent = false;
        if (snapshot is null)
        {
            snapshot = new ReferenceSnapshot
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ConnectionId = connectionId,
                ResourceType = resourceType,
                ScopeExternalId = scope,
                SourceVersion = sourceVersion,
                ContentHash = contentHash,
                FetchedAt = fetchedAt,
                IsCurrent = true,
                ItemCount = ordered.Count
            };
            db.ReferenceSnapshots.Add(snapshot);
        }
        else
        {
            snapshot.IsCurrent = true;
            snapshot.FetchedAt = fetchedAt;
            snapshot.SourceVersion = sourceVersion;
        }
        // The entries the connection's mappings on its earlier snapshots point at, read before the list changes (D6: those snapshots may
        // keep no rows of their own; their entries are the store's version until it moves).
        var previous = await ReferenceMappingArchive.PreviousEntriesAsync(db, tenantId, connectionId, resourceType, scope, snapshot.Id, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        var ownRows = await ConnectionReferenceRows.AnyAsync(db, tenantId, snapshot.Id, cancellationToken);
        // D6: a shared list goes into the store. The connection keeps rows of it only when another connection still reads the store's
        // other version (SharedReferenceHolders: WriteAsync false) or the read keeps the connection's rows (shared null: the rollback
        // setting, the store off, Shopify); a snapshot without rows then gets them, a list read again unchanged included.
        if (shared is not null && toStore && await shared.WriteAsync(ordered, contentHash, sourceVersion, fetchedAt, cancellationToken, reused is not null))
        {
            // The store holds exactly this list now: rows the snapshot still keeps (read before D6) are the same entries; they go.
            if (ownRows) await shared.DropConnectionRowsAsync(snapshot.Id, cancellationToken);
        }
        else if (!ownRows)
        {
            ConnectionReferenceRows.Add(db, tenantId, connectionId, snapshot.Id, resourceType, ordered);
            await db.SaveChangesAsync(cancellationToken);
        }
        await RevalidateMappingsForCurrentSnapshotAsync(tenantId, connectionId, resourceType, scope, snapshot, now, cancellationToken, previous);
        // A category's attribute or value list just arrived: fill it from the connection-wide templates.
        if (resourceType == "CATEGORY_ATTRIBUTES")
            await MappingTemplateFiller.FillCategoryAsync(db, tenantId, connectionId, scope, now, cancellationToken);
        else if (resourceType == "ATTRIBUTE_VALUES")
            await MappingTemplateFiller.FillValuesAsync(db, tenantId, connectionId, scope, now, cancellationToken);
        await Shrink.ResolveAsync(tenantId, connectionId, resourceType, scope, now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await ReferenceMappingArchive.RetireFromRowlessSnapshotsAsync(db, tenantId, connectionId, resourceType, scope, previous, snapshot.Id, now, cancellationToken);
        if (sharedStore is not null && shared is null && toStore) await sharedStore.CopyAsync(tenantId, snapshot.Id, cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private async Task RevalidateMappingsForCurrentSnapshotAsync(
        Guid tenantId,
        Guid connectionId,
        string resourceType,
        string scope,
        ReferenceSnapshot currentSnapshot,
        DateTimeOffset now,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<(Guid SnapshotId, string ExternalId), ReferenceItem>? preloaded = null)
    {
        switch (resourceType)
        {
            case "CATEGORIES":
                await RevalidateSnapshotMappingsAsync(
                    db.CategoryMappings,
                    tenantId, connectionId, resourceType, scope, currentSnapshot, now, preloaded,
                    (localIds, token) => db.Categories.AsNoTracking()
                        .Where(x => x.TenantId == tenantId && localIds.Contains(x.Id) && x.IsActive && x.IsLeaf)
                        .Select(x => x.Id).ToHashSetAsync(token),
                    cancellationToken);
                break;
            case "BRANDS":
                await RevalidateSnapshotMappingsAsync(
                    db.BrandMappings,
                    tenantId, connectionId, resourceType, scope, currentSnapshot, now, preloaded,
                    (localIds, token) => db.Brands.AsNoTracking()
                        .Where(x => x.TenantId == tenantId && localIds.Contains(x.Id) && x.IsActive)
                        .Select(x => x.Id).ToHashSetAsync(token),
                    cancellationToken);
                break;
            case "CATEGORY_ATTRIBUTES":
                await RevalidateSnapshotMappingsAsync(
                    db.AttributeMappings,
                    tenantId, connectionId, resourceType, scope, currentSnapshot, now, preloaded,
                    (localIds, token) => db.AttributeDefinitions.AsNoTracking()
                        .Where(x => x.TenantId == tenantId && localIds.Contains(x.Id) && x.IsActive)
                        .Select(x => x.Id).ToHashSetAsync(token),
                    cancellationToken);
                break;
            case "ATTRIBUTE_VALUES":
                await RevalidateSnapshotMappingsAsync(
                    db.AttributeValueMappings,
                    tenantId, connectionId, resourceType, scope, currentSnapshot, now, preloaded,
                    (localIds, token) => db.AttributeValues.AsNoTracking()
                        .Where(x => x.TenantId == tenantId && localIds.Contains(x.Id) && x.IsActive)
                        .Select(x => x.Id).ToHashSetAsync(token),
                    cancellationToken);
                break;
        }
    }

    private async Task RevalidateSnapshotMappingsAsync<TMapping>(
        IQueryable<TMapping> mappingQuery,
        Guid tenantId,
        Guid connectionId,
        string resourceType,
        string scope,
        ReferenceSnapshot currentSnapshot,
        DateTimeOffset now,
        IReadOnlyDictionary<(Guid SnapshotId, string ExternalId), ReferenceItem>? preloaded,
        Func<Guid[], CancellationToken, Task<HashSet<Guid>>> loadActiveLocalIds,
        CancellationToken cancellationToken)
        where TMapping : CatalogMapping
    {
        var mappings = await mappingQuery
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ScopeExternalId == scope
                && x.Status == "VERIFIED" && x.SnapshotId != currentSnapshot.Id)
            .ToListAsync(cancellationToken);
        if (mappings.Count == 0) return;

        var oldSnapshotIds = mappings.Select(x => x.SnapshotId).Distinct().ToArray();
        var externalIds = mappings.Select(x => x.ExternalId).Distinct().ToArray();
        var validOldSnapshotIds = await db.ReferenceSnapshots.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == resourceType
                && x.ScopeExternalId == scope && oldSnapshotIds.Contains(x.Id))
            .Select(x => x.Id)
            .ToHashSetAsync(cancellationToken);
        var activeLocalIds = await loadActiveLocalIds(mappings.Select(x => x.LocalId).Distinct().ToArray(), cancellationToken);
        // D6: a shared list written into the store before this point was read beforehand (ReferenceMappingArchive.PreviousEntriesAsync).
        var previousByMapping = preloaded ?? (await db.ReferenceEntriesOf(tenantId)
            .Where(x => x.TenantId == tenantId && x.ResourceType == resourceType
                && validOldSnapshotIds.Contains(x.SnapshotId) && externalIds.Contains(x.ExternalId))
            .ToListAsync(cancellationToken)).ToDictionary(x => (x.SnapshotId, x.ExternalId));
        var currentItems = await db.ReferenceEntriesOf(tenantId)
            .Where(x => x.TenantId == tenantId && x.SnapshotId == currentSnapshot.Id
                && x.ResourceType == resourceType && externalIds.Contains(x.ExternalId))
            .ToDictionaryAsync(x => x.ExternalId, cancellationToken);

        foreach (var mapping in mappings)
        {
            if (!activeLocalIds.Contains(mapping.LocalId)
                || !validOldSnapshotIds.Contains(mapping.SnapshotId)
                || !previousByMapping.TryGetValue((mapping.SnapshotId, mapping.ExternalId), out var previous)
                || !currentItems.TryGetValue(mapping.ExternalId, out var current)
                || !ReferenceMappingRevalidationPolicy.CanRevalidate(resourceType, previous, current))
                continue;

            // VerifiedAt stays the time the value was chosen: of two values of one colour the newest choice is sent, and a renewed list
            // that gave every mapping the same time let an older choice win (scan 1 Jan 2027).
            mapping.SnapshotId = currentSnapshot.Id;
            mapping.VerifiedAt ??= now;
            mapping.BumpVersion();
        }
    }

    internal static bool TryDeduplicateRepeatedEnumValues(IReadOnlyCollection<RemoteReferenceItem> items, out IReadOnlyList<RemoteReferenceItem> uniqueItems)
    {
        var byId = new Dictionary<string, RemoteReferenceItem>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (!byId.TryGetValue(item.ExternalId, out var existing))
            {
                byId.Add(item.ExternalId, item);
                continue;
            }
            if (!string.Equals(existing.ParentExternalId, item.ParentExternalId, StringComparison.Ordinal)
                || !string.Equals(existing.Name, item.Name, StringComparison.Ordinal)
                || !string.Equals(existing.Path, item.Path, StringComparison.Ordinal)
                || existing.Depth != item.Depth || existing.IsLeaf != item.IsLeaf || existing.IsActive != item.IsActive
                || existing.IsRequired != item.IsRequired || existing.AllowsCustomValue != item.AllowsCustomValue
                || existing.AllowsMultipleValues != item.AllowsMultipleValues)
            {
                uniqueItems = [];
                return false;
            }
        }
        uniqueItems = byId.Values.OrderBy(x => x.ExternalId, StringComparer.Ordinal).ToArray();
        return true;
    }

    // The whole brand list, page by page, each page's items once (an id met again on a later page is skipped, the first
    // one kept). Every guard of the read throws, so a list read only in part never reaches its caller's last step: a
    // failed page, a broken item, the item limit, a repeated or missing cursor, the page cap and a cancellation.
    private async IAsyncEnumerable<List<RemoteReferenceItem>> ReadBrandPagesAsync(Guid tenantId, Guid connectionId, string correlationId, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        var itemCount = 0;
        var brandWalk = new PageWalk(BrandReferencePageGuard);
        do
        {
            TrackRequest();
            const int pageSize = 2000;
            var result = await references.ReadAsync(Context(tenantId, connectionId, correlationId, $"reference-sync:BRANDS::{cursor}"), new("BRANDS", null), new(cursor, pageSize), cancellationToken);
            if (!result.IsSuccess) { TrackResultFailure(result.Error); throw JobProcessingException.FromAdapter(result.Error!); }
            run.RequestCount += result.Value!.ExtraRequests;
            var pageItems = result.Value.Items;
            if (itemCount > MaxBrandReferenceItems - pageItems.Count) throw new JobProcessingException(JobExecutionResult.ManualReview("REFERENCE_RESULT_LIMIT_EXCEEDED", "Trendyol marka referansı güvenli işleme sınırını aştı."));
            var uniquePageItems = new List<RemoteReferenceItem>(pageItems.Count);
            foreach (var item in pageItems)
            {
                TrackReceived();
                if (!string.Equals(item.ResourceType, "BRANDS", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(item.ExternalId) || string.IsNullOrWhiteSpace(item.Name) || item.ParentExternalId is not null)
                    throw new JobProcessingException(JobExecutionResult.ManualReview("REFERENCE_CONTRACT_INVALID", "Marka referans yanıtı zorunlu kimlik, ad veya kapsam sözleşmesini sağlamıyor."));
                if (seen.Add(item.ExternalId)) uniquePageItems.Add(item);
            }
            itemCount += uniquePageItems.Count;
            yield return uniquePageItems;
            // ISLEYICI-11: a next cursor equal to the one just read (its items are already seen, so the item limit never
            // fills) or a list that never ends stops the read; the current brand list is kept.
            switch (brandWalk.After(cursor, result.Value.HasMore ? result.Value.NextCursor : null))
            {
                case PagedReadStop.RepeatedCursor:
                    throw new JobProcessingException(JobExecutionResult.ManualReview("REFERENCE_CURSOR_INVALID", "Marka referans sayfalama imleci yinelendi."));
                case PagedReadStop.PageCap:
                    throw new JobProcessingException(JobExecutionResult.ManualReview("REFERENCE_PAGE_CAP", $"Marka listesi {BrandReferencePageCap} sayfayı aştı; okuma durduruldu, paneldeki mevcut liste korunuyor."));
            }
            cursor = result.Value.NextCursor;
            if (!result.Value.HasMore) break;
            if (string.IsNullOrWhiteSpace(cursor)) throw new JobProcessingException(JobExecutionResult.ManualReview("REFERENCE_CURSOR_INVALID", "Marka referans sayfalama imleci eksik döndü."));
        } while (!cancellationToken.IsCancellationRequested);
        cancellationToken.ThrowIfCancellationRequested();
    }

    private async Task<bool> SyncBrandReferences(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken)
    {
        // Kuyruk Faz 1B (27 Nov 2026): with the switch on (the default) a list read again changes the current snapshot in
        // place, row by row (ReferenceSyncService.BrandDiff); the first list of a connection is still stored whole below.
        // D6: a shared brand list the connection keeps no rows of is compared with the store's list and changed there
        // (SharedReferenceWriter.SyncBrandsByDiffAsync). A connection that still keeps its rows (read before D6, or with the rollback
        // setting) takes the connection's diff path, its rows change in place and the copy follows (SharedReferenceStore.CopyAsync).
        var shared = await SharedReferenceWriter.ForAsync(db, sharedStore, tenantId, connectionId, "BRANDS", "", cancellationToken);
        if (brandDiffWrites)
        {
            var keepsRows = shared is null || await ConnectionReferenceRows.CurrentBrandSnapshotKeepsRowsAsync(db, tenantId, connectionId, cancellationToken);
            if (keepsRows ? await SyncBrandReferencesByDiffAsync(tenantId, connectionId, correlationId, cancellationToken)
                : await shared!.SyncBrandsByDiffAsync(ReadBrandPagesAsync(tenantId, connectionId, correlationId, cancellationToken), BrandHooks(tenantId, connectionId), timeProvider, run, cancellationToken))
                return true;
        }
        var sourceVersion = await SourceVersionAsync(tenantId, connectionId, cancellationToken);
        var now = timeProvider.GetUtcNow();
        // While the read agrees with the current snapshot nothing is written (MarketplaceJobProcessor.BrandReferences).
        var stored = await LoadStoredBrandListAsync(tenantId, connectionId, cancellationToken);
        ReferenceSnapshot? staging = null;
        async Task OpenStagingAsync(int agreeingRows)
        {
            staging = new ReferenceSnapshot
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ConnectionId = connectionId,
                ResourceType = "BRANDS",
                SourceVersion = sourceVersion,
                ContentHash = $"PENDING-{Guid.CreateVersion7():N}",
                FetchedAt = now,
                IsCurrent = false,
                ItemCount = 0
            };
            db.ReferenceSnapshots.Add(staging);
            await db.SaveChangesAsync(cancellationToken);
            db.ChangeTracker.Clear();
            if (stored is not null) await CopyStoredBrandRowsAsync(tenantId, stored.SnapshotId, staging.Id, agreeingRows, cancellationToken);
        }
        if (stored is null) await OpenStagingAsync(0);

        var itemCount = 0;
        try
        {
            await foreach (var uniquePageItems in ReadBrandPagesAsync(tenantId, connectionId, correlationId, cancellationToken))
            {
                if (staging is null && stored is not null)
                    for (var index = 0; index < uniquePageItems.Count; index++)
                        if (!SameBrandRow(stored, itemCount + index, uniquePageItems[index]))
                        {
                            await OpenStagingAsync(itemCount);
                            break;
                        }
                for (var index = 0; staging is not null && index < uniquePageItems.Count; index++)
                {
                    var item = uniquePageItems[index];
                    db.ReferenceItems.Add(new ReferenceItem
                    {
                        Id = Guid.CreateVersion7(),
                        TenantId = tenantId,
                        ConnectionId = connectionId,
                        SnapshotId = staging.Id,
                        ResourceType = "BRANDS",
                        ExternalId = item.ExternalId,
                        ParentExternalId = null,
                        Name = item.Name,
                        NormalizedName = item.Name.Trim().ToUpperInvariant(),
                        Path = item.Path,
                        Depth = item.Depth,
                        IsLeaf = item.IsLeaf,
                        IsActive = item.IsActive,
                        IsRequired = item.IsRequired,
                        AllowsCustomValue = item.AllowsCustomValue,
                        AllowsMultipleValues = item.AllowsMultipleValues,
                        PayloadHash = Hash(item.RawJson),
                        SortOrder = itemCount + index
                    });
                }
                itemCount += uniquePageItems.Count;
                if (staging is not null)
                {
                    await db.SaveChangesAsync(cancellationToken);
                    db.ChangeTracker.Clear();
                }
            }

            if (itemCount == 0) throw new JobProcessingException(JobExecutionResult.Blocked("REFERENCE_EMPTY_RESPONSE", "Trendyol BRANDS salt-okunur çağrısı boş koleksiyon döndürdü; mevcut snapshot korunuyor."));
            // Scan 4 Dec 2026, B9: a list much shorter than the stored one is not taken here either (the diff path's rule);
            // the staging rows are removed below and the stored list stays current. D6: held against the connection's rows, its current
            // snapshot's count (one that keeps no rows reads the store's list) or, with no list of its own yet, the store's list it would replace
            // (ConnectionReferenceRows.ShrinkBaselineAsync); the store takes the read only when it holds against the store too.
            var heldAgainst = Math.Max(stored?.Digests.Length ?? 0, await ConnectionReferenceRows.ShrinkBaselineAsync(db, sharedStore, tenantId, connectionId, ReferenceListShrink.Brands, "", now, cancellationToken));
            if (heldAgainst > 0) await RefuseUntrustedBrandListAsync(tenantId, connectionId, heldAgainst, itemCount, now, cancellationToken);
            var toStore = await Shrink.StoreTakesAsync(tenantId, connectionId, ReferenceListShrink.Brands, "", itemCount, now, cancellationToken);
            // Fewer items than the current snapshot holds: the list changed after all.
            if (staging is null && itemCount != stored!.Digests.Length) await OpenStagingAsync(itemCount);
            // Every item agreed with the current snapshot: its hash is the read's hash.
            var contentHash = staging is null ? stored!.ContentHash : await HashReferenceItemsAsync(tenantId, staging.Id, cancellationToken);
            var stagingId = staging?.Id;
            // Reference refresh can be invoked while the caller already owns a transaction.
            // In that case, participate in it instead of trying to begin a nested transaction.
            await using var transaction = db.Database.CurrentTransaction is null
                ? await db.Database.BeginTransactionAsync(cancellationToken)
                : null;
            var snapshots = await db.ReferenceSnapshots.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == "BRANDS" && x.ScopeExternalId == "").ToListAsync(cancellationToken);
            var existing = snapshots.SingleOrDefault(x => x.Id != stagingId && x.ContentHash == contentHash);
            var current = existing ?? snapshots.Single(x => x.Id == stagingId);
            foreach (var snapshot in snapshots.Where(x => x.IsCurrent && x.Id != current.Id)) snapshot.IsCurrent = false;
            current.ContentHash = contentHash;
            current.SourceVersion = sourceVersion;
            current.FetchedAt = now;
            current.ItemCount = itemCount;
            current.IsCurrent = true;
            if (existing is not null && stagingId is not null) db.ReferenceSnapshots.Remove(snapshots.Single(x => x.Id == stagingId));
            // The mapped entries are read before the list changes. D6: the staged rows go into the store before the staging snapshot goes,
            // unless another active connection still reads the store's other version (CopyFromSnapshotAsync false) or the store does not take the
            // read (toStore); then, and with the rollback setting, they stay the connection's own, and an existing snapshot of the same list that
            // keeps no rows takes them. Copied, the list is the store's: the current snapshot's rows go, an existing one's too.
            var previous = await ReferenceMappingArchive.PreviousEntriesAsync(db, tenantId, connectionId, "BRANDS", "", current.Id, cancellationToken);
            var copied = shared is not null && toStore && await shared.CopyFromSnapshotAsync(stagingId ?? current.Id, contentHash, itemCount, sourceVersion, now, cancellationToken);
            if (!copied && existing is not null && stagingId is { } moving
                && !await ConnectionReferenceRows.AnyAsync(db, tenantId, existing.Id, cancellationToken))
                await ConnectionReferenceRows.MoveAsync(db, tenantId, moving, existing.Id, cancellationToken);
            // A taken list ends an earlier refused shrink (and uses up an approval of it), as on the diff path.
            await Shrink.ResolveAsync(tenantId, connectionId, ReferenceListShrink.Brands, "", now, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            if (copied) await shared!.DropConnectionRowsAsync(current.Id, cancellationToken);
            await RevalidateMappingsForCurrentSnapshotAsync(tenantId, connectionId, "BRANDS", "", current, now, cancellationToken, previous);
            await db.SaveChangesAsync(cancellationToken);
            await ReferenceMappingArchive.RetireFromRowlessSnapshotsAsync(db, tenantId, connectionId, "BRANDS", "", previous, current.Id, now, cancellationToken);
            if (sharedStore is not null && shared is null && toStore) await sharedStore.CopyAsync(tenantId, current.Id, cancellationToken);
            if (transaction is not null) await transaction.CommitAsync(cancellationToken);
            return true;
        }
        catch
        {
            db.ChangeTracker.Clear();
            if (staging is null) throw;
            try
            {
                var stagingId = staging.Id;
                var orphan = await db.ReferenceSnapshots.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == stagingId && !x.IsCurrent, CancellationToken.None);
                if (orphan is not null)
                {
                    db.ReferenceSnapshots.Remove(orphan);
                    await db.SaveChangesAsync(CancellationToken.None);
                }
            }
            catch (Exception cleanup) when (DatabaseFaults.IsStoreFault(cleanup)) { db.ChangeTracker.Clear(); }
            throw;
        }
    }

    // One hash for the connection's rows and the store's (SharedReferenceWriter.HashAsync): the same list hashes alike either way.
    private Task<string> HashReferenceItemsAsync(Guid tenantId, Guid snapshotId, CancellationToken cancellationToken) =>
        SharedReferenceWriter.HashAsync(db.ReferenceItems.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.SnapshotId == snapshotId && x.ResourceType == "BRANDS")
            .OrderBy(x => x.ExternalId)
            .Select(x => new { x.ExternalId, x.ParentExternalId, x.Name, x.Path, x.Depth, x.IsLeaf, x.IsActive, x.IsRequired, x.AllowsCustomValue, x.AllowsMultipleValues })
            .AsAsyncEnumerable(), cancellationToken);

    private SharedReferenceWriter.BrandDiffHooks BrandHooks(Guid tenantId, Guid connectionId) => new(
        (stored, read, now, token) => RefuseUntrustedBrandListAsync(tenantId, connectionId, stored, read, now, token),
        token => SourceVersionAsync(tenantId, connectionId, token),
        (snapshot, now, token) => RevalidateMappingsForCurrentSnapshotAsync(tenantId, connectionId, "BRANDS", "", snapshot, now, token),
        (now, token) => Shrink.ResolveAsync(tenantId, connectionId, ReferenceListShrink.Brands, "", now, token));

    private async Task<string> SourceVersionAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        await db.PlatformCapabilities.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Code == MarketplaceCapabilities.ReferenceRead)
            .Select(x => x.SourceVersion).SingleOrDefaultAsync(cancellationToken)
        ?? await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId).Select(x => x.ApiVersion).SingleAsync(cancellationToken);

    private static (string ResourceType, string? ParentExternalId) ReferenceResource(string payloadJson)
    {
        try
        {
            using var payload = JsonDocument.Parse(payloadJson);
            var resourceType = payload.RootElement.TryGetProperty("resourceType", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim().ToUpperInvariant() : "CATEGORIES";
            var parent = payload.RootElement.TryGetProperty("parentExternalId", out var parentValue) && parentValue.ValueKind == JsonValueKind.String ? parentValue.GetString()?.Trim() : null;
            return (resourceType, string.IsNullOrWhiteSpace(parent) ? null : parent);
        }
        catch (JsonException) { return ("", null); }
    }

    private async Task<bool> IsValidReferenceScope(Guid tenantId, Guid connectionId, string resourceType, string? parentExternalId, CancellationToken cancellationToken)
    {
        if (resourceType is "CATEGORIES" or "BRANDS") return parentExternalId is null;
        if (resourceType == "CATEGORY_ATTRIBUTES" && parentExternalId is not null)
            return await db.ReferenceEntriesOf(tenantId).AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == "CATEGORIES" && x.ExternalId == parentExternalId && x.IsLeaf && x.IsActive
                && db.ReferenceSnapshots.Any(snapshot => snapshot.TenantId == tenantId && snapshot.Id == x.SnapshotId && snapshot.IsCurrent && snapshot.ScopeExternalId == ""), cancellationToken);
        if (resourceType != "ATTRIBUTE_VALUES" || parentExternalId is null) return false;
        var parts = parentExternalId.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 2) return false;
        return await db.ReferenceEntriesOf(tenantId).AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == "CATEGORY_ATTRIBUTES" && x.ExternalId == parts[1] && x.ParentExternalId == parts[0]
            && db.ReferenceSnapshots.Any(snapshot => snapshot.TenantId == tenantId && snapshot.Id == x.SnapshotId && snapshot.IsCurrent && snapshot.ScopeExternalId == parts[0]), cancellationToken);
    }
}
