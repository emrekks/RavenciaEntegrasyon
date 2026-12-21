using System.Text.Json;
using System.Text.Json.Nodes;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// ISLEYICI-1 retry (16 Nov 2026): the failed models of a catalog import are read again one by one
// (ProductImportRetryPolicy). Called at the end of an import, before its staging rows are deleted.
internal sealed partial class CatalogImportService
{
    // A run that is not itself a retry lists the models it could not store and queues their first try.
    private async Task NoteFailedModelsForRetryAsync(Guid tenantId, Guid connectionId, string? platformCode, Guid importJobId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        if (!ProductImportRetryPolicy.Supports(platformCode)) return;
        var failedSnapshots = await db.ProductImportStagingRecords.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.JobId == importJobId && x.State == "FAILED")
            .Select(x => x.SnapshotJson)
            .ToListAsync(cancellationToken);
        var keys = failedSnapshots.Select(RetryLookupKey).Where(key => key is not null).Select(key => key!).ToList();
        var cursor = await cursors.FindAsync(tenantId, connectionId, ProductImportRetryPolicy.CursorResource, cancellationToken);
        if (keys.Count == 0 && cursor?.OpaqueCursor is null) return;
        var now = timeProvider.GetUtcNow();
        var entries = ProductImportRetryPolicy.Note(ProductImportRetryPolicy.Parse(cursor?.OpaqueCursor), keys, now, out var added);
        foreach (var entry in added)
            await QueueProductImportRetryAsync(tenantId, connectionId, platformCode!, payloadJson, correlationId, entry, now, cancellationToken);
        await SaveProductImportRetriesAsync(tenantId, connectionId, cursor, entries, cancellationToken);
    }

    // A retry run takes its model off the list when it stored it, and resolves the PRODUCT_IMPORT_FAILED issues of the
    // products it stored (a catalog import does not resolve them by itself); else it queues the next try (or gives the
    // model up, its issue left open).
    private async Task CompleteProductImportRetryAsync(Guid tenantId, Guid connectionId, string? platformCode, Guid importJobId, string lookupKey, bool stored, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        if (stored)
        {
            var storedProducts = await db.ProductImportStagingRecords.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.JobId == importJobId && x.State == "COMPLETED")
                .Select(x => x.ExternalProductId)
                .Distinct()
                .ToListAsync(cancellationToken);
            foreach (var externalProductId in storedProducts.Where(id => !string.IsNullOrWhiteSpace(id)))
                await ResolveIssue(tenantId, $"product-sync-import:{connectionId}:{externalProductId}", cancellationToken);
        }
        var cursor = await cursors.FindAsync(tenantId, connectionId, ProductImportRetryPolicy.CursorResource, cancellationToken);
        if (cursor?.OpaqueCursor is null) return;
        var now = timeProvider.GetUtcNow();
        var entries = ProductImportRetryPolicy.AfterRetry(ProductImportRetryPolicy.Parse(cursor.OpaqueCursor), lookupKey.Trim(), stored, now, out var next);
        if (next is not null && ProductImportRetryPolicy.Supports(platformCode))
            await QueueProductImportRetryAsync(tenantId, connectionId, platformCode!, payloadJson, correlationId, next, now, cancellationToken);
        await SaveProductImportRetriesAsync(tenantId, connectionId, cursor, entries, cancellationToken);
    }

    private async Task SaveProductImportRetriesAsync(Guid tenantId, Guid connectionId, Domain.SyncCursor? cursor, IReadOnlyList<ProductImportRetryPolicy.Entry> entries, CancellationToken cancellationToken)
    {
        var serialized = ProductImportRetryPolicy.Serialize(entries);
        if (cursor is null && serialized is null) return;
        cursor ??= await cursors.GetAsync(tenantId, connectionId, ProductImportRetryPolicy.CursorResource, cancellationToken);
        if (cursor.OpaqueCursor == serialized) return;
        SyncCursorWrites.SetCursor(cursor, serialized);
        cursor.BumpVersion();
    }

    // The single-product import of one model, due at its try's time: the same choices as the run that failed it, for this
    // product only, marked as a retry. A try is queued once (its dedup key names the try).
    private async Task QueueProductImportRetryAsync(Guid tenantId, Guid connectionId, string platformCode, string payloadJson, string correlationId, ProductImportRetryPolicy.Entry entry, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var jobType = MarketplaceJobTypes.ForPlatform(platformCode, MarketplaceJobTypes.ProductSync);
        var dedup = ProductImportRetryPolicy.JobDedupKey(connectionId, entry.LookupKey, entry.Attempts);
        if (await db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.JobType == jobType && x.JobDedupKey == dedup, cancellationToken)) return;
        db.IntegrationJobs.Add(IntegrationJobFactory.New(new IntegrationJobRequest(tenantId, connectionId, jobType, ProductImportRetryPayload(payloadJson, connectionId, entry.LookupKey), dedup, correlationId, entry.NextAt.ToUniversalTime())
        {
            Priority = JobPriorityPolicy.For(jobType, userInitiated: false),
            TriggerType = "system",
            CreatedAt = now
        }));
    }

    internal static string ProductImportRetryPayload(string payloadJson, Guid connectionId, string lookupKey)
    {
        JsonObject payload;
        try { payload = JsonNode.Parse(payloadJson) as JsonObject ?? []; }
        catch (JsonException) { payload = []; }
        payload["connectionId"] = connectionId;
        payload["full"] = false;
        payload["productLookup"] = lookupKey;
        payload[ProductImportRetryPolicy.PayloadFlag] = true;
        return payload.ToJsonString();
    }

    // The code the marketplace looks the model up by: its productMainId. A snapshot without one cannot be retried alone.
    internal static string? RetryLookupKey(string snapshotJson)
    {
        try
        {
            var snapshot = JsonSerializer.Deserialize<RemoteCatalogProduct>(snapshotJson);
            return string.IsNullOrWhiteSpace(snapshot?.ProductMainId) ? null : snapshot.ProductMainId.Trim();
        }
        catch (JsonException) { return null; }
    }

    private void RewindModelAttempt(ProductSync sync, Exception conflict, string modelKey, int modelAttempt, (int, int, int, int, int, int, int) attemptCounters, ModelAttempt attempt)
    {
        var (importJobId, existingProductExternalIds, existingVariantExternalIds) = (sync.ImportJobId, sync.ExistingProductExternalIds, sync.ExistingVariantExternalIds);
        var (categoryContexts, attemptAddedProductIds, attemptAddedVariantIds) = (sync.CategoryContexts, attempt.AddedProductIds, attempt.AddedVariantIds);
        if (conflict is DbUpdateConcurrencyException versionConflict)
            logger?.LogWarning(conflict, "Product import model {ModelKey} of job {JobId} hit a version conflict; retrying it once. Conflicting rows: {ConflictingRows}", modelKey, importJobId, ConcurrencyConflictRows(versionConflict));
        else
            logger?.LogWarning(conflict, "Product import model {ModelKey} of job {JobId} met another save of the model (deadlock); retrying it (attempt {Attempt})", modelKey, importJobId, modelAttempt);
        db.ChangeTracker.Clear();
        categoryContexts.Clear();
        sync.ImportedAttributeLibrary.Clear();
        (run.ImportProcessedCount, run.ImportSkippedCount, run.AlreadyInPanelCount, run.NewProductCount, run.NewSizeCount, run.UnaddedSizeCount, run.UnchangedVariantCount) = attemptCounters;
        foreach (var id in attemptAddedProductIds) existingProductExternalIds?.Remove(id);
        foreach (var id in attemptAddedVariantIds) existingVariantExternalIds?.Remove(id);
    }

    private async Task FailProductModel(ProductSync sync, string modelKey, List<RemoteCatalogProduct> snapshotGroups, Exception exception, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId, importJobId, categoryContexts) = (sync.TenantId, sync.ConnectionId, sync.ImportJobId, sync.CategoryContexts);
        var conflictRows = exception is DbUpdateConcurrencyException failedConflict ? ConcurrencyConflictRows(failedConflict) : null;
        if (conflictRows is not null)
            logger?.LogWarning(exception, "Product import model {ModelKey} of job {JobId} hit a version conflict again on its retry; its products count as failed. Conflicting rows: {ConflictingRows}", modelKey, importJobId, conflictRows);
        db.ChangeTracker.Clear();
        categoryContexts.Clear();
        sync.ImportedAttributeLibrary.Clear();
        run.ImportFailedCount += snapshotGroups.Count;
        run.FailedCount += snapshotGroups.Count;
        foreach (var snapshot in snapshotGroups) RecordProductRead(snapshot, JobReadOutcomes.Failed, Short(exception.Message, 300));
        foreach (var snapshot in snapshotGroups)
        {
            try
            {
                await RecordProductImportFailure(tenantId, connectionId, snapshot, exception, cancellationToken, conflictRows);
            }
            catch (Exception issueException) when (DatabaseFaults.IsStoreFault(issueException) || issueException is JsonException or NotSupportedException)
            {
                db.ChangeTracker.Clear();
            }
        }
        var stagingError = conflictRows is null ? exception.Message : $"{exception.Message} Çakışan kayıtlar: {conflictRows}";
        await db.ProductImportStagingRecords
            .Where(x => x.TenantId == tenantId && x.JobId == importJobId && x.ModelKey == modelKey && x.State == "STAGED")
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.State, "FAILED").SetProperty(x => x.ErrorSummary, Short(stagingError, 2_000)), cancellationToken);
    }

    // B-5: the import itself never adds a second mapping of a panel category (CatalogAttributeService.FindCategoryMapping,
    // CategoryMappedToAnother); a duplicate can still come from another import of the connection saving the same mapping
    // at the same moment. Only that model fails, with this reason; the next run finds the saved mapping.
    internal static string? ImportFailureReason(Exception root) => ImportFailureReasons.Of(root);

    // The rows a version conflict was about, read from the exception's entries before the change tracker is cleared:
    // table, primary key, state and the version the save expected, e.g. "catalog.products Id=… Modified Version=3".
    internal static string ConcurrencyConflictRows(DbUpdateConcurrencyException conflict)
    {
        var rows = conflict.Entries.Take(5).Select(entry =>
        {
            var type = entry.Metadata;
            var table = type.GetTableName() is { } name ? (type.GetSchema() is { } schema ? $"{schema}.{name}" : name) : type.ClrType.Name;
            var key = type.FindPrimaryKey()?.Properties.Select(property => $"{property.Name}={entry.Property(property.Name).CurrentValue}") ?? [];
            var tokens = type.GetProperties().Where(property => property.IsConcurrencyToken).Select(property => $"{property.Name}={entry.Property(property.Name).OriginalValue}");
            return string.Join(" ", new[] { table }.Concat(key).Append(entry.State.ToString()).Concat(tokens));
        }).ToList();
        if (rows.Count == 0) return "kayıt bilgisi yok";
        var more = conflict.Entries.Count - rows.Count;
        return string.Join("; ", rows) + (more > 0 ? $"; +{more}" : "");
    }
}
