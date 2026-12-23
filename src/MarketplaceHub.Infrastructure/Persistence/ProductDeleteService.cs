using System.Data;
using System.Data.Common;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Files;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Deleting cards for good (one, many, the preview of what it cancels) and the rules a product save's variant delete shares
// with it: who may delete, the cards' lock, the stock-history block and the removable placeholder rows. CatalogService
// is built by DI one a scope (AddCatalogClasses) over the scope's DbContext and clock; the facade hands it the ICatalogService delete members.
internal sealed class ProductDeleteService(AppDbContext db, TimeProvider timeProvider)
{
    // Ledger sources written by order and return flows; such a movement is stock history that a delete must keep.
    private static readonly string[] OrderMovementSourceTypes = [OrderInventoryStockPolicy.OrderLineSourceType, "RETURN_CLAIM"];

    private static readonly string[] PendingCatalogWriteJobTypes =
    [
        MarketplaceJobTypes.ProductCreate, MarketplaceJobTypes.ProductUpdate, MarketplaceJobTypes.ProductArchive, MarketplaceJobTypes.ProductApprovalReconcile,
        MarketplaceJobTypes.PriceInventorySync, MarketplaceJobTypes.StockProjectionDispatch
    ];

    // Only a job that will still run counts. Blocked is terminal (a refused publication or bulk price/stock
    // sync stays there for good), so counting it refused the delete forever; such jobs are left as they are.
    private static readonly JobStatus[] PendingJobStatuses = [JobStatus.Pending, JobStatus.Leased, JobStatus.RetryScheduled];

    // Product-scoped job types: the job is about one product (its id in the payload); a job only asks the marketplace
    // (the approval check) writes nothing there, so it may be stopped even while it runs.
    private static readonly string[] ReadOnlyProductJobTypes = [MarketplaceJobTypes.ProductApprovalReconcile];

    // How long a delete waits for a job that is writing to a marketplace to finish before it refuses.
    private const int RunningJobWaitSeconds = 15;

    // D3 (K19): a delete purges the variants' reservations and stock ledger. It is refused while a variant has
    // an active order reservation, has any order or return stock movement (the ledger is history, never purged),
    // or a publication or price/stock job for the product or variant is still pending; the caller archives
    // instead. Returns the Turkish reason ("... bağlı") or null when the delete may proceed.
    internal async Task<string?> StockHistoryDeleteBlockAsync(Guid tenantId, Guid[] productIds, Guid[] variantIds, Guid[] inventoryIds, CancellationToken cancellationToken)
    {
        if (inventoryIds.Length > 0)
        {
            if (await db.StockReservations.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && inventoryIds.Contains(x.InventoryItemId) && x.Status == ReservationStatus.Active, cancellationToken))
                return "açık sipariş rezervasyonuna";
            if (await db.StockLedgerEntries.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && inventoryIds.Contains(x.InventoryItemId) && OrderMovementSourceTypes.Contains(x.SourceType), cancellationToken))
                return "sipariş stok hareketine";
        }
        if (productIds.Length == 0 && variantIds.Length == 0) return null;
        var pendingJobs = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && PendingCatalogWriteJobTypes.Contains(x.JobType) && PendingJobStatuses.Contains(x.Status))
            .Select(x => new { x.JobDedupKey, x.PayloadJson })
            .ToListAsync(cancellationToken);
        if (pendingJobs.Count == 0) return null;
        // Publication dedup keys carry the product id in the N form; payloads serialize ids in the D form.
        var markers = productIds.Select(productId => productId.ToString("N")).Concat(productIds.Concat(variantIds).Select(id => id.ToString("D"))).ToArray();
        return pendingJobs.Any(job => markers.Any(marker => job.JobDedupKey.Contains(marker, StringComparison.OrdinalIgnoreCase) || job.PayloadJson.Contains(marker, StringComparison.OrdinalIgnoreCase)))
            ? "bekleyen yayın veya fiyat-stok işine"
            : null;
    }

    // Why the variants a product save deletes must stay, null when they may go: the return stock dispositions and the stock
    // history above. Asked before the save writes anything and once more inside its purge transaction. inventoryOf: every row
    // that goes, the editor's empty placeholder rows too, whose pending jobs do not count.
    internal async Task<ServiceResult<T>?> VariantDeleteBlockAsync<T>(Guid tenantId, Guid[] productIds, Guid[] variantIds, IReadOnlyCollection<Guid> inventoryOf, CancellationToken cancellationToken)
    {
        var inventoryIds = await db.InventoryItems.AsNoTracking().Where(x => x.TenantId == tenantId && inventoryOf.Contains(x.VariantId)).Select(x => x.Id).ToArrayAsync(cancellationToken);
        if (inventoryIds.Length > 0 && await db.ReturnStockDispositions.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && inventoryIds.Contains(x.InventoryItemId), cancellationToken))
            return CatalogResults.Conflict<T>("VARIANT_DELETE_BLOCKED", "Varyant iade stok hareketine bağlı olduğu için silinemiyor.");
        return await StockHistoryDeleteBlockAsync(tenantId, productIds, variantIds, inventoryIds, cancellationToken) is { } block
            ? CatalogResults.Conflict<T>("VARIANT_DELETE_BLOCKED", $"Varyant {block} bağlı olduğu için silinemiyor. Stok geçmişini korumak için ürünü arşivleyin.")
            : null;
    }

    // Owner, 6 Nov 2026: a card saved before its variants were generated holds an option-less "Tek Ürün" variant; once
    // the editor replaces it with generated variants, the save removes it, but only when nothing is tied to it: no option
    // values, no marketplace link, listing state or offer, no order line, no stock movement, reservation or return, no
    // pending job, and at least one other variant stays. Anything else keeps it (the editor then says so); unlike an
    // explicit variant delete, a kept placeholder never fails the save.
    internal async Task<IReadOnlyList<Guid>> RemovablePlaceholderVariantIdsAsync(Guid tenantId, List<ProductVariant> existingVariants, IReadOnlyList<Guid> placeholderIds, IReadOnlyCollection<Guid> deletingIds, int createdCount, IReadOnlySet<Guid> updatedIds, CancellationToken cancellationToken)
    {
        var candidates = existingVariants
            .Where(variant => placeholderIds.Contains(variant.Id) && !updatedIds.Contains(variant.Id) && IsPlaceholderSignature(variant.OptionSignature))
            .Select(variant => variant.Id)
            .ToList();
        if (candidates.Count == 0) return [];
        var tied = new HashSet<Guid>();
        tied.UnionWith(await db.VariantOptionValues.AsNoTracking().Where(x => x.TenantId == tenantId && candidates.Contains(x.VariantId)).Select(x => x.VariantId).ToListAsync(cancellationToken));
        tied.UnionWith(await db.MarketplaceVariantLinks.AsNoTracking().Where(x => x.TenantId == tenantId && candidates.Contains(x.VariantId)).Select(x => x.VariantId).ToListAsync(cancellationToken));
        tied.UnionWith(await db.MarketplaceListingStates.AsNoTracking().Where(x => x.TenantId == tenantId && candidates.Contains(x.VariantId)).Select(x => x.VariantId).ToListAsync(cancellationToken));
        tied.UnionWith(await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == tenantId && candidates.Contains(x.VariantId)).Select(x => x.VariantId).ToListAsync(cancellationToken));
        tied.UnionWith(await db.OrderLines.AsNoTracking().Where(x => x.TenantId == tenantId && x.VariantId != null && candidates.Contains(x.VariantId.Value)).Select(x => x.VariantId!.Value).ToListAsync(cancellationToken));
        var inventory = await db.InventoryItems.AsNoTracking().Where(x => x.TenantId == tenantId && candidates.Contains(x.VariantId)).Select(x => new { x.Id, x.VariantId }).ToListAsync(cancellationToken);
        var inventoryIds = inventory.Select(x => x.Id).ToArray();
        if (inventoryIds.Length > 0)
        {
            var movedInventoryIds = new HashSet<Guid>();
            movedInventoryIds.UnionWith(await db.StockLedgerEntries.AsNoTracking().Where(x => x.TenantId == tenantId && inventoryIds.Contains(x.InventoryItemId)).Select(x => x.InventoryItemId).ToListAsync(cancellationToken));
            movedInventoryIds.UnionWith(await db.StockReservations.AsNoTracking().Where(x => x.TenantId == tenantId && inventoryIds.Contains(x.InventoryItemId)).Select(x => x.InventoryItemId).ToListAsync(cancellationToken));
            movedInventoryIds.UnionWith(await db.ReturnStockDispositions.AsNoTracking().Where(x => x.TenantId == tenantId && inventoryIds.Contains(x.InventoryItemId)).Select(x => x.InventoryItemId).ToListAsync(cancellationToken));
            tied.UnionWith(inventory.Where(x => movedInventoryIds.Contains(x.Id)).Select(x => x.VariantId));
        }
        var removable = new List<Guid>();
        foreach (var candidate in candidates.Where(candidate => !tied.Contains(candidate)))
        {
            if (await StockHistoryDeleteBlockAsync(tenantId, [], [candidate], [], cancellationToken) is not null) continue;
            var remaining = existingVariants.Count(variant => !deletingIds.Contains(variant.Id) && !removable.Contains(variant.Id) && variant.Id != candidate) + createdCount;
            if (remaining < 1) continue;
            removable.Add(candidate);
        }
        return removable;
    }

    private static bool IsPlaceholderSignature(string? signature) =>
        string.IsNullOrWhiteSpace(signature) || signature.Trim() == "-" || string.Equals(signature.Trim(), "Tek Ürün", StringComparison.OrdinalIgnoreCase);

    public Task<ServiceResult<ProductDeleteResult>> DeleteProductAsync(Guid tenantId, Guid id, long expectedVersion, CancellationToken cancellationToken, Guid? actorUserId = null, string? correlationId = null, bool mayDeleteLive = true) =>
        DeleteProductsAsync(tenantId, [id], expectedVersion, actorUserId, correlationId, mayDeleteLive, cancellationToken);

    public async Task<ServiceResult<ProductDeleteResult>> BulkDeleteProductsAsync(Guid tenantId, BulkProductDeleteCommand command, CancellationToken cancellationToken, Guid? actorUserId = null, string? correlationId = null, bool mayDeleteLive = true)
    {
        var ids = command.ProductIds.Distinct().ToArray();
        if (ids.Length is 0 or > 500) return ServiceResult<ProductDeleteResult>.Fail("BULK_PRODUCT_LIMIT", "Toplu silme işleminde 1-500 ürün seçilebilir.", 422);
        return await DeleteProductsAsync(tenantId, ids, null, actorUserId, correlationId, mayDeleteLive, cancellationToken);
    }

    // The audit row each card deleted for good leaves (B14B-I01): who (ActorUserId), when (CreatedAt) and what (the card,
    // its variants and the jobs cancelled with it). Catalogue data only; nothing of a buyer.
    public const string ProductDeletedAuditAction = "PRODUCT_DELETED";

    // The same for each variant a product save deletes (variantIdsToDelete, and the editor's empty placeholder rows).
    public const string VariantDeletedAuditAction = "VARIANT_DELETED";

    public const string NotDraftDeleteCode = "PRODUCT_DELETE_NOT_DRAFT";

    public const string DraftInUseDeleteCode = "PRODUCT_DELETE_DRAFT_IN_USE";

    // B14B review: deleting cards or variants for good is the owner's and administrators' (I01). Every other role that edits
    // the catalogue may delete a plain draft only: a draft card (ProductDraftPolicy) with no marketplace product or variant
    // link, no channel offer, no stock movement and no order line. A card imported FROM a marketplace with a required field
    // missing is a draft and yet listed, stocked and selling there: not a plain draft. For a card the
    // whole card counts; for variants deleted by a product save, the card's own links and those variants. Null: deletable.
    // Decided again under the delete's own lock (DeleteProductsAsync, the save's purge transaction), so a card put on sale
    // or linked meanwhile is not deleted on an earlier answer.
    internal async Task<ServiceResult<T>?> PlainDraftRefusalAsync<T>(Guid tenantId, IReadOnlyCollection<Guid> productIds, IReadOnlyCollection<Guid>? variantIds, CancellationToken cancellationToken)
    {
        if (await db.Products.AnyAsync(x => x.TenantId == tenantId && productIds.Contains(x.Id) && x.Status != ProductStatus.Draft, cancellationToken))
            return ServiceResult<T>.Fail(NotDraftDeleteCode, "Satışa açılmış ya da kapatılmış bir ürünü veya varyantını yalnız hesap sahibi ve yöneticiler silebilir; taslakları silebilirsiniz.", 403);
        var variants = variantIds?.ToArray() ?? await db.ProductVariants.Where(x => x.TenantId == tenantId && productIds.Contains(x.ProductId)).Select(x => x.Id).ToArrayAsync(cancellationToken);
        var tied = await db.MarketplaceProductLinks.AnyAsync(x => x.TenantId == tenantId && productIds.Contains(x.ProductId), cancellationToken)
            || await db.MarketplaceVariantLinks.AnyAsync(x => x.TenantId == tenantId && variants.Contains(x.VariantId), cancellationToken)
            || await db.ChannelOffers.AnyAsync(x => x.TenantId == tenantId && variants.Contains(x.VariantId), cancellationToken)
            || await db.StockLedgerEntries.AnyAsync(x => x.TenantId == tenantId && db.InventoryItems.Any(item => item.TenantId == tenantId && item.Id == x.InventoryItemId && variants.Contains(item.VariantId)), cancellationToken)
            || await db.OrderLines.AnyAsync(x => x.TenantId == tenantId && x.VariantId != null && variants.Contains(x.VariantId.Value), cancellationToken);
        return tied
            ? ServiceResult<T>.Fail(DraftInUseDeleteCode, "Bu taslak ürün bir pazaryerine bağlı ya da teklifi, stok hareketi veya siparişi var; yalnız hesap sahibi ve yöneticiler silebilir.", 403)
            : null;
    }

    // The cards of a delete, locked until it commits: the decision above and the delete see the same rows.
    internal Task<int> LockCardsAsync(Guid tenantId, Guid[] productIds, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""SELECT 1 FROM catalog.products WHERE "TenantId" = {tenantId} AND "Id" = ANY({productIds}) FOR UPDATE""", cancellationToken);

    // The jobs a delete confirmation names: those it will cancel.
    public async Task<ServiceResult<ProductDeletePreview>> PreviewProductDeleteAsync(Guid tenantId, BulkProductDeleteCommand command, CancellationToken cancellationToken)
    {
        var ids = (command.ProductIds ?? []).Distinct().ToArray();
        if (ids.Length is 0 or > 500) return ServiceResult<ProductDeletePreview>.Fail("BULK_PRODUCT_LIMIT", "Toplu silme işleminde 1-500 ürün seçilebilir.", 422);
        var variantIds = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && ids.Contains(x.ProductId)).Select(x => x.Id).ToArrayAsync(cancellationToken);
        var jobs = await PendingProductJobsAsync(tenantId, ids, variantIds, tracked: false, cancellationToken);
        return ServiceResult<ProductDeletePreview>.Ok(new(jobs.Count));
    }

    // The publication and price/stock jobs still to run for these products or their variants (the product id in its N
    // form in a publication's dedup key; ids in their D form in a payload).
    private async Task<List<IntegrationJob>> PendingProductJobsAsync(Guid tenantId, Guid[] productIds, Guid[] variantIds, bool tracked, CancellationToken cancellationToken)
    {
        if (productIds.Length == 0 && variantIds.Length == 0) return [];
        var query = db.IntegrationJobs.Where(x => x.TenantId == tenantId && PendingCatalogWriteJobTypes.Contains(x.JobType) && PendingJobStatuses.Contains(x.Status));
        var jobs = await (tracked ? query : query.AsNoTracking()).ToListAsync(cancellationToken);
        var markers = productIds.Select(productId => productId.ToString("N")).Concat(productIds.Concat(variantIds).Select(id => id.ToString("D"))).ToArray();
        return jobs.Where(job => markers.Any(marker => job.JobDedupKey.Contains(marker, StringComparison.OrdinalIgnoreCase) || job.PayloadJson.Contains(marker, StringComparison.OrdinalIgnoreCase))).ToList();
    }

    // A price/stock send that also carries other products' lines is theirs too, and so is a request to open or close other
    // products on one marketplace (SaleStatusJobPayload): it is not cancelled with these.
    private static bool JobCoversOnly(IntegrationJob job, HashSet<Guid> productIds, HashSet<Guid> variantIds)
    {
        if (job.JobType == MarketplaceJobTypes.ProductArchive)
            return SaleStatusScope.Read(job.PayloadJson)?.Units is not { } units || units.SelectMany(unit => unit.ProductIds).All(productIds.Contains);
        if (job.JobType != MarketplaceJobTypes.PriceInventorySync) return true;
        try
        {
            var lines = JsonSerializer.Deserialize<PriceInventoryJobPayload>(job.PayloadJson)?.Lines ?? [];
            return lines.All(line => variantIds.Contains(line.VariantId));
        }
        catch (JsonException) { return false; }
    }

    private async Task<ServiceResult<ProductDeleteResult>> DeleteProductsAsync(Guid tenantId, IReadOnlyList<Guid> ids, long? expectedVersion, Guid? actorUserId, string? correlationId, bool mayDeleteLive, CancellationToken cancellationToken)
    {
        // A job that is writing to a marketplace right now is let finish (a few seconds) rather than stopped halfway:
        // its outcome would be lost while the marketplace already holds it. An approval check only reads and is stopped.
        var idArray = ids.ToArray();
        // A role below the owner and administrators: a quick answer before waiting for running jobs; the decision is made
        // again under the lock below.
        if (!mayDeleteLive && await PlainDraftRefusalAsync<ProductDeleteResult>(tenantId, idArray, null, cancellationToken) is { } early) return early;
        var waitVariantIds = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && idArray.Contains(x.ProductId)).Select(x => x.Id).ToArrayAsync(cancellationToken);
        for (var wait = 0; wait < RunningJobWaitSeconds; wait++)
        {
            var running = (await PendingProductJobsAsync(tenantId, idArray, waitVariantIds, tracked: false, cancellationToken))
                .Any(job => job.Status == JobStatus.Leased && !ReadOnlyProductJobTypes.Contains(job.JobType));
            if (!running) break;
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }

        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        await LockCardsAsync(tenantId, idArray, cancellationToken);
        var products = await db.Products
            .Where(x => x.TenantId == tenantId && ids.Contains(x.Id))
            .ToListAsync(cancellationToken);
        if (expectedVersion is not null)
        {
            var product = products.SingleOrDefault(x => x.Id == ids[0]);
            if (product is null) return CatalogResults.NotFound<ProductDeleteResult>();
            if (product.Version != expectedVersion.Value) return CatalogResults.Precondition<ProductDeleteResult>(product.Version);
        }
        else if (products.Count != ids.Count)
        {
            return ServiceResult<ProductDeleteResult>.Fail("BULK_PRODUCT_NOT_FOUND", "Seçilen ürünlerden biri bulunamadı veya bu çalışma alanına ait değil.", 404);
        }

        if (!mayDeleteLive && await PlainDraftRefusalAsync<ProductDeleteResult>(tenantId, idArray, null, cancellationToken) is { } refusal) return refusal;
        var targetIds = products.Select(x => x.Id).ToArray();
        var modelKeys = await ProductModelLinks.KeysOfProductsAsync(db, tenantId, targetIds, cancellationToken);
        var variantRows = await db.ProductVariants.AsNoTracking()
            .Where(x => x.TenantId == tenantId && targetIds.Contains(x.ProductId))
            .Select(x => new { x.Id, x.ProductId, x.Sku })
            .ToListAsync(cancellationToken);
        var variantIds = variantRows.Select(x => x.Id).ToArray();
        // A product is deleted with its whole stock history (the owner's decision, 26 Oct 2026): its order and return
        // stock movements, reservations and return stock dispositions go with it, while the orders and returns
        // themselves stay and only lose their link to the variant. A publication or price/stock job still waiting for the
        // product has sent nothing yet and is cancelled with it; one still writing to a marketplace after the wait above,
        // or a bulk send that carries other products too, refuses the delete for now.
        var pendingJobs = await PendingProductJobsAsync(tenantId, targetIds, variantIds, tracked: true, cancellationToken);
        if (pendingJobs.Any(job => job.Status == JobStatus.Leased && !ReadOnlyProductJobTypes.Contains(job.JobType)))
            return CatalogResults.Conflict<ProductDeleteResult>("PRODUCT_DELETE_JOB_RUNNING", "Ürünün bir işi şu an pazar yerine gönderiliyor; birkaç saniye sonra tekrar deneyin.");
        var (productSet, variantSet) = (targetIds.ToHashSet(), variantIds.ToHashSet());
        if (pendingJobs.Any(job => !JobCoversOnly(job, productSet, variantSet)))
            return CatalogResults.Conflict<ProductDeleteResult>("PRODUCT_DELETE_BLOCKED", "Ürün, başka ürünlerle birlikte bekleyen toplu bir gönderime bağlı; gönderim bitince tekrar deneyin.");
        var cancelledAt = timeProvider.GetUtcNow();
        foreach (var job in pendingJobs)
        {
            await Jobs.JobStateMachine.CloseRunningAttemptAsync(db, job, cancelledAt, "PRODUCT_DELETED", "Ürün katalogdan silindiği için iş durduruldu.", cancellationToken);
            // The lease goes too: a worker still holding it can no longer complete the job.
            Jobs.JobStateMachine.Cancel(db, job, cancelledAt, "PRODUCT_DELETED", "Ürün katalogdan silindiği için iş iptal edildi; pazar yerine bir şey gönderilmedi.", Jobs.JobEvent.Publish, clearLease: true);
        }
        if (pendingJobs.Count > 0) await db.SaveChangesAsync(cancellationToken);
        // The pictures and size charts of the deleted cards: handed to the purge sweep once the delete has committed.
        var fileAssetIds = await db.ProductMedia.AsNoTracking().Where(x => x.TenantId == tenantId && targetIds.Contains(x.ProductId)).Select(x => x.FileAssetId)
            .Union(db.ProductSizeCharts.AsNoTracking().Where(x => x.TenantId == tenantId && targetIds.Contains(x.ProductId) && x.FileAssetId != null).Select(x => x.FileAssetId!.Value))
            .Union(db.ProductSizeCharts.AsNoTracking().Where(x => x.TenantId == tenantId && targetIds.Contains(x.ProductId) && x.LastGeneratedAssetId != null).Select(x => x.LastGeneratedAssetId!.Value))
            .ToListAsync(cancellationToken);

        await PurgeProductRowsAsync(tenantId, targetIds, cancellationToken);
        // KATALOG-14 phase D5b review: a model whose last card went is deleted in the delete's own transaction (with its
        // open warnings settled), so a reconcile that fails afterwards leaves no stale model for a re-import to reuse.
        await ProductModelLinks.DeleteCardlessModelsAsync(db, tenantId, [.. products.Select(x => x.FamilyId).OfType<Guid>().Distinct()], timeProvider.GetUtcNow(), cancellationToken);
        // The deletes above raise no change events of their own (AppDbContext announces only added and changed rows), so each deleted product
        // is announced here, in the same transaction: the report cache (ReportCache) drops the reports its order lines' costs and names were read into, and the open panels refresh.
        var deletedAt = timeProvider.GetUtcNow();
        var correlation = string.IsNullOrWhiteSpace(correlationId) ? Guid.NewGuid().ToString("N") : correlationId;
        foreach (var product in products)
        {
            var skus = variantRows.Where(x => x.ProductId == product.Id).Select(x => x.Sku).ToList();
            var reason = $"Kalıcı silindi: {product.Title}; {skus.Count} varyant ({string.Join(", ", skus.Take(5))}{(skus.Count > 5 ? ", …" : "")}); "
                + $"bu silmede {products.Count} kart, {pendingJobs.Count} bekleyen iş iptal edildi";
            db.AuditLogs.Add(new AuditLog { TenantId = tenantId, ActorUserId = actorUserId, Action = ProductDeletedAuditAction, TargetType = "Product", TargetId = product.Id.ToString("D"), Reason = CatalogText.Truncate(reason, 512), CorrelationId = correlation, CreatedAt = deletedAt });
        }
        foreach (var product in products)
            db.IntegrationOutboxEvents.Add(new IntegrationOutboxEvent
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ResourceType = "products",
                OperationType = "deleted",
                AggregateType = "Product",
                AggregateId = product.Id,
                AggregateVersion = product.Version,
                PayloadJson = JsonSerializer.Serialize(new { aggregateType = "Product", aggregateId = product.Id, version = product.Version }),
                CreatedAt = deletedAt,
                NextAttemptAt = deletedAt
            });
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        CatalogListGenerations.Bump(tenantId);
        // Outside the serializable delete so the check of other owners cannot fail it; a file a failure here leaves
        // ACTIVE is found by the hourly orphan sweep (FileAssetReferences.MarkOrphansAsync).
        try { await FileAssetReferences.MarkForPurgeAsync(db, tenantId, fileAssetIds, timeProvider.GetUtcNow(), cancellationToken); }
        catch (Exception exception) when (exception is DbException or InvalidOperationException) { }
        // Model Kaydı Faz 1: the models of the deleted cards (a model whose last card went is deleted, a group left under
        // one brand is linked); outside the serializable delete for the same reason, a failure leaves only a stale model.
        try { await ProductModelLinks.ReconcileAsync(db, tenantId, modelKeys, timeProvider.GetUtcNow(), cancellationToken); }
        catch (Exception exception) when (exception is DbException or InvalidOperationException) { await ProductModelLinks.RecordLinkFailureAsync(db, tenantId, exception, timeProvider.GetUtcNow()); }
        // Y5 (scan 23 Nov 2026): the open issues of the deleted cards' variants (Web Color, attribute values, offers, PttAVM
        // links) are resolved now, outside the serializable delete; one a failure here leaves is closed by the daily pass.
        try { await OrphanedOperationalIssues.ResolveAsync(db, tenantId, timeProvider.GetUtcNow(), batchSize: 500, maxBatches: 200, OrphanedOperationalIssues.DeleteActor, cancellationToken, subjectGoneOnly: true); }
        catch (Exception exception) when (exception is DbException or InvalidOperationException) { }
        return ServiceResult<ProductDeleteResult>.Ok(new(products.Count, pendingJobs.Count));
    }

    // Every row of the cards, table by table in one batch inside the delete's transaction: the order lines only lose their
    // variant; import, provenance, offers, stock, listing, link, media, attribute, option, variant and dashboard rows and the
    // cards themselves go. The rows go past the save, so the product list's rule check of the tenant (CatalogListGenerations) is dropped here
    // and once more when the delete has committed (DeleteProductsAsync).
    private async Task<int> PurgeProductRowsAsync(Guid tenantId, Guid[] targetIds, CancellationToken cancellationToken)
    {
        var deleted = await db.Database.ExecuteSqlInterpolatedAsync($$"""
            CREATE TEMP TABLE IF NOT EXISTS purge_product_ids ("Id" uuid PRIMARY KEY) ON COMMIT DROP;
            TRUNCATE purge_product_ids;
            INSERT INTO purge_product_ids ("Id") SELECT unnest({{targetIds}});

            -- Sipariş geçmişi korunur; yalnızca silinen varyantla canlı bağlantı kaldırılır.
            UPDATE sales.order_lines
            SET "VariantId"=NULL
            WHERE "TenantId"={{tenantId}}
              AND "VariantId" IN (SELECT v."Id" FROM catalog.product_variants v JOIN purge_product_ids p ON p."Id"=v."ProductId" WHERE v."TenantId"={{tenantId}});

            DELETE FROM catalog.external_identifier_aliases a
            WHERE a."TenantId"={{tenantId}}
              AND ((a."EntityType"='PRODUCT' AND a."LocalId" IN (SELECT "Id" FROM purge_product_ids))
                OR (a."EntityType"='VARIANT' AND a."LocalId" IN (SELECT v."Id" FROM catalog.product_variants v JOIN purge_product_ids p ON p."Id"=v."ProductId")));

            DELETE FROM inventory.channel_price_history h
            USING inventory.channel_offers o, catalog.product_variants v, purge_product_ids p
            WHERE h."TenantId"={{tenantId}} AND h."OfferId"=o."Id" AND o."VariantId"=v."Id" AND v."ProductId"=p."Id";
            DELETE FROM inventory.channel_offers o
            USING catalog.product_variants v, purge_product_ids p
            WHERE o."TenantId"={{tenantId}} AND o."VariantId"=v."Id" AND v."ProductId"=p."Id";
            DELETE FROM inventory.channel_inventory_observations o
            USING catalog.product_variants v, purge_product_ids p
            WHERE o."TenantId"={{tenantId}} AND o."VariantId"=v."Id" AND v."ProductId"=p."Id";
            DELETE FROM inventory.stock_reservations r
            USING inventory.inventory_items i, catalog.product_variants v, purge_product_ids p
            WHERE r."TenantId"={{tenantId}} AND r."InventoryItemId"=i."Id" AND i."VariantId"=v."Id" AND v."ProductId"=p."Id";
            DELETE FROM inventory.stock_ledger_entries l
            USING inventory.inventory_items i, catalog.product_variants v, purge_product_ids p
            WHERE l."TenantId"={{tenantId}} AND l."InventoryItemId"=i."Id" AND i."VariantId"=v."Id" AND v."ProductId"=p."Id";
            DELETE FROM catalog.product_change_entries c
            USING purge_product_ids p
            WHERE c."TenantId"={{tenantId}} AND c."ProductId"=p."Id";
            DELETE FROM sales.return_stock_dispositions d
            USING inventory.inventory_items i, catalog.product_variants v, purge_product_ids p
            WHERE d."TenantId"={{tenantId}} AND d."InventoryItemId"=i."Id" AND i."VariantId"=v."Id" AND v."ProductId"=p."Id";
            DELETE FROM inventory.inventory_items i
            USING catalog.product_variants v, purge_product_ids p
            WHERE i."TenantId"={{tenantId}} AND i."VariantId"=v."Id" AND v."ProductId"=p."Id";

            DELETE FROM catalog.marketplace_listing_states s
            USING catalog.product_variants v, purge_product_ids p
            WHERE s."TenantId"={{tenantId}} AND s."VariantId"=v."Id" AND v."ProductId"=p."Id";
            DELETE FROM catalog.marketplace_variant_links l
            USING catalog.product_variants v, purge_product_ids p
            WHERE l."TenantId"={{tenantId}} AND l."VariantId"=v."Id" AND v."ProductId"=p."Id";
            DELETE FROM catalog.channel_media_order o
            USING catalog.product_media m, purge_product_ids p
            WHERE o."TenantId"={{tenantId}} AND o."MediaId"=m."Id" AND m."ProductId"=p."Id";
            DELETE FROM catalog.channel_listing_profiles p
            USING purge_product_ids targets
            WHERE p."TenantId"={{tenantId}} AND p."ProductId"=targets."Id";
            DELETE FROM catalog.marketplace_product_links l
            USING purge_product_ids p
            WHERE l."TenantId"={{tenantId}} AND l."ProductId"=p."Id";
            DELETE FROM catalog.product_media m
            USING purge_product_ids p
            WHERE m."TenantId"={{tenantId}} AND m."ProductId"=p."Id";
            DELETE FROM catalog.product_attribute_assignments a
            USING purge_product_ids p
            WHERE a."TenantId"={{tenantId}} AND a."ProductId"=p."Id";
            DELETE FROM catalog.variant_option_values x
            USING catalog.product_variants v, purge_product_ids p
            WHERE x."TenantId"={{tenantId}} AND x."VariantId"=v."Id" AND v."ProductId"=p."Id";
            DELETE FROM catalog.product_option_values x
            USING catalog.product_options o, purge_product_ids p
            WHERE x."TenantId"={{tenantId}} AND x."OptionId"=o."Id" AND o."ProductId"=p."Id";
            DELETE FROM catalog.product_options o
            USING purge_product_ids p
            WHERE o."TenantId"={{tenantId}} AND o."ProductId"=p."Id";
            DELETE FROM catalog.product_variants v
            USING purge_product_ids p
            WHERE v."TenantId"={{tenantId}} AND v."ProductId"=p."Id";
            DELETE FROM dashboard.low_stock d
            USING purge_product_ids p
            WHERE d."TenantId"={{tenantId}} AND d."ProductId"=p."Id";
            DELETE FROM catalog.products x
            USING purge_product_ids p
            WHERE x."TenantId"={{tenantId}} AND x."Id"=p."Id";
            """, cancellationToken);
        CatalogListGenerations.Bump(tenantId);
        return deleted;
    }
}
