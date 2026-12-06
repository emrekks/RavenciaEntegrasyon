using System.Diagnostics;
using System.Globalization;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace MarketplaceHub.Infrastructure.Files;

// Phase 1 of the picture archive (owner, 6 Dec 2026: "görsel kısmını proflaştır, hata olmasın"): every linked picture
// (PRODUCT_MEDIA_URL, today all on Trendyol's CDN) gets a copy of its original on our own storage, recorded with its size,
// SHA-256, type, pixel size and the source's validators, so a picture the CDN drops is not lost. The archive only reads:
// what the panel shows and what any marketplace receives stay exactly as they were (the asset rows are never written).
//
// ARCHIVE pass (PRODUCT_MEDIA_ARCHIVE): the due pictures (no record, a retry whose time came, a damaged copy) one at a time,
// a pause between reads, at most ArchiveBatch per run and within RunBudget, newest unarchived first. Each picture is saved
// on its own, so a run cut by a deploy loses nothing and the next run starts where it stopped. A 429 stops the run; so do
// ConsecutiveTransientStop failures in a row.
// VERIFY pass (PRODUCT_MEDIA_ARCHIVE_VERIFY): removes the records (and files) of pictures whose asset row is gone, reads
// back the least recently verified files (size and hash), and asks the least recently checked sources whether they still
// serve the same bytes (a conditional GET: 304 or the same hash is unchanged, "not found" marks SourceGoneAt, other bytes
// become a new version and SourceChangedAt).
public sealed class ProductMediaArchiveService(
    AppDbContext db,
    ProductMediaArchiveStore store,
    IProductMediaSource source,
    TimeProvider timeProvider,
    ProductMediaArchiveOptions options,
    ILogger<ProductMediaArchiveService>? logger = null)
{
    private readonly ILogger _log = (ILogger?)logger ?? NullLogger.Instance;
    private const string UrlClassification = "PRODUCT_MEDIA_URL";
    private const int OrphanBatch = 200;

    public sealed record ArchiveRun(int Checked, int Archived, int Repaired, int NewVersions, int Failed, int SourceGone, bool Stopped, string? StopReason);

    public sealed record VerifyRun(int Orphans, int FilesChecked, int FilesDamaged, int SourcesChecked, int SourcesGone, int SourcesChanged, int SourceFailures, bool Stopped);

    // The active linked pictures of the tenant that the archive pass should read now.
    internal IQueryable<FileAsset> DueAssets(Guid tenantId, DateTimeOffset now) => DueAssets(db, tenantId, now);

    // Also read by the scheduler, which queues an archive job only for a tenant with due pictures.
    public static IQueryable<FileAsset> DueAssets(AppDbContext db, Guid tenantId, DateTimeOffset now)
    {
        now = now.ToUniversalTime();
        return db.FileAssets.AsNoTracking()
            .Where(asset => asset.TenantId == tenantId && asset.Classification == UrlClassification && asset.Status == FileAssetReferences.ActiveStatus && asset.ArchivedAt == null
                && !db.FileAssetArchives.Any(archive => archive.TenantId == tenantId && archive.AssetRef == asset.Id && archive.Version == 1
                    && (archive.Status == FileAssetArchiveStatus.Archived || archive.Status == FileAssetArchiveStatus.SourceGone
                        || archive.NextAttemptAt == null || archive.NextAttemptAt > now)));
    }

    public async Task<ArchiveRun> ArchiveAsync(Guid tenantId, Guid? jobId, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        var start = timeProvider.GetUtcNow();
        var due = await DueAssets(tenantId, start)
            // Never-tried pictures first (a new import is archived before old retries), newest first.
            .OrderBy(asset => db.FileAssetArchives.Any(archive => archive.TenantId == tenantId && archive.AssetRef == asset.Id))
            .ThenByDescending(asset => asset.CreatedAt).ThenBy(asset => asset.Id)
            .Take(options.ArchiveBatch)
            .Select(asset => new { asset.Id, asset.RelativePath })
            .ToListAsync(cancellationToken);
        int done = 0, archived = 0, repaired = 0, versions = 0, failed = 0, gone = 0, transientInRow = 0;
        string? stopReason = null;
        await ReportAsync(jobId, 0, due.Count, "Görsel arşivi: okunacak görseller sıralandı", 0, 0, cancellationToken);
        foreach (var asset in due)
        {
            if (watch.Elapsed >= options.RunBudget) { stopReason = "RUN_BUDGET"; break; }
            cancellationToken.ThrowIfCancellationRequested();
            var now = timeProvider.GetUtcNow();
            var head = await db.FileAssetArchives.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.AssetRef == asset.Id && x.Version == 1, cancellationToken);
            // Another run took it meanwhile.
            if (!ProductMediaArchivePolicy.IsDue(head, now)) { db.ChangeTracker.Clear(); continue; }
            var (fetch, reason) = await ReadAsync(asset.RelativePath, null, null, cancellationToken);
            done++;
            if (fetch is { Status: ImageFetchStatus.Ok, Bytes: { } bytes, MimeType: { } mime })
            {
                transientInRow = 0;
                switch (await StoreAsync(tenantId, asset.Id, asset.RelativePath, head, bytes, mime, fetch, now, cancellationToken))
                {
                    case ProductMediaArchivePolicy.StoreDecision.NewOriginal: archived++; break;
                    case ProductMediaArchivePolicy.StoreDecision.RepairDamaged: repaired++; break;
                    case ProductMediaArchivePolicy.StoreDecision.NewVersion: versions++; break;
                }
            }
            else
            {
                reason ??= ProductMediaArchivePolicy.UnexpectedAnswer;
                var failure = ProductMediaArchivePolicy.OnFailure(head?.AttemptCount ?? 0, reason, now);
                if (head is null)
                {
                    head = NewRecord(tenantId, asset.Id, 1, asset.RelativePath, failure.Status, now);
                    db.FileAssetArchives.Add(head);
                }
                // A damaged copy keeps its status, its reason and its recorded bytes; only its repair is tried again later.
                if (head.Status != FileAssetArchiveStatus.Damaged)
                {
                    head.Status = failure.Status;
                    head.FailureReason = failure.Reason;
                }
                head.AttemptCount = failure.AttemptCount;
                head.NextAttemptAt = failure.NextAttemptAt;
                head.LastAttemptAt = now;
                head.UpdatedAt = now;
                if (failure.Status == FileAssetArchiveStatus.SourceGone) gone++; else failed++;
                _log.LogWarning("Picture archive could not read asset {AssetId} ({Reason}, HTTP {HttpStatus}, attempt {Attempt}); next try {NextAttemptAt}",
                    asset.Id, reason, fetch?.HttpStatus, head.AttemptCount, failure.NextAttemptAt);
                transientInRow = ProductMediaArchivePolicy.IsTransient(reason) ? transientInRow + 1 : 0;
            }
            await SaveAsync(cancellationToken);
            if (done % 10 == 0) await ReportAsync(jobId, done, due.Count, $"Görsel arşivi: {done}/{due.Count} görsel okundu", archived + repaired + versions, failed + gone, cancellationToken);
            if (reason == ProductMediaArchivePolicy.RateLimited) { stopReason = ProductMediaArchivePolicy.RateLimited; break; }
            if (transientInRow >= ProductMediaArchivePolicy.ConsecutiveTransientStop) { stopReason = "CONSECUTIVE_TRANSIENT_FAILURES"; break; }
            await PauseAsync(cancellationToken);
        }
        await ReportAsync(jobId, done, due.Count, $"Görsel arşivi: {done}/{due.Count} görsel okundu", archived + repaired + versions, failed + gone, cancellationToken);
        var run = new ArchiveRun(done, archived, repaired, versions, failed, gone, stopReason is not null, stopReason);
        _log.LogInformation("Picture archive run for tenant {TenantId}: {Checked} read, {Archived} archived, {Repaired} repaired, {NewVersions} new versions, {Failed} failed, {SourceGone} gone at the source, stopped {StopReason}, in {ElapsedSeconds:0.0} s",
            tenantId, run.Checked, run.Archived, run.Repaired, run.NewVersions, run.Failed, run.SourceGone, stopReason ?? "no", watch.Elapsed.TotalSeconds);
        return run;
    }

    public async Task<VerifyRun> VerifyAsync(Guid tenantId, Guid? jobId, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        var orphans = await RemoveOrphansAsync(tenantId, cancellationToken);

        // Our own copies: the least recently verified first.
        var files = await db.FileAssetArchives
            .Where(x => x.TenantId == tenantId && x.Status == FileAssetArchiveStatus.Archived && x.ArchivePath != null)
            .OrderBy(x => x.LastVerifiedAt != null).ThenBy(x => x.LastVerifiedAt).ThenBy(x => x.Id)
            .Take(options.VerifyFileBatch)
            .ToListAsync(cancellationToken);
        var damaged = 0;
        await ReportAsync(jobId, 0, files.Count, "Görsel arşivi: arşiv dosyaları denetleniyor", 0, 0, cancellationToken);
        foreach (var record in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var now = timeProvider.GetUtcNow();
            var check = await store.CheckAsync(tenantId, record.ArchivePath!, record.SizeBytes ?? -1, record.Sha256 ?? "", cancellationToken);
            if (check == ProductMediaArchiveStore.Check.Ok) record.LastVerifiedAt = now;
            else
            {
                damaged++;
                record.Status = FileAssetArchiveStatus.Damaged;
                record.FailureReason = check switch
                {
                    ProductMediaArchiveStore.Check.Missing => ProductMediaArchivePolicy.ArchiveMissing,
                    ProductMediaArchiveStore.Check.SizeMismatch => ProductMediaArchivePolicy.ArchiveSizeMismatch,
                    _ => ProductMediaArchivePolicy.ArchiveHashMismatch
                };
                // Version 1 is repaired by the next archive pass from the source if it still serves the same bytes.
                record.NextAttemptAt = record.Version == 1 ? now : null;
                record.AttemptCount = 0;
                _log.LogWarning("Picture archive file of asset {AssetId} version {Version} is damaged ({Reason})", record.AssetRef, record.Version, record.FailureReason);
            }
            record.UpdatedAt = now;
        }
        await SaveAsync(cancellationToken);

        // The sources of archived originals whose picture is still in use: the least recently checked first.
        var sources = await db.FileAssetArchives
            .Where(x => x.TenantId == tenantId && x.Version == 1 && x.Status == FileAssetArchiveStatus.Archived
                && db.FileAssets.Any(asset => asset.TenantId == tenantId && asset.Id == x.AssetRef && asset.Status == FileAssetReferences.ActiveStatus && asset.ArchivedAt == null))
            .OrderBy(x => x.LastSourceCheckAt != null).ThenBy(x => x.LastSourceCheckAt).ThenBy(x => x.Id)
            .Take(options.VerifySourceBatch)
            .Select(x => x.Id)
            .ToListAsync(cancellationToken);
        int checkedSources = 0, gone = 0, changed = 0, sourceFailures = 0, transientInRow = 0;
        var stopped = false;
        foreach (var id in sources)
        {
            if (watch.Elapsed >= options.RunBudget) { stopped = true; break; }
            cancellationToken.ThrowIfCancellationRequested();
            db.ChangeTracker.Clear();
            var head = await db.FileAssetArchives.SingleAsync(x => x.Id == id, cancellationToken);
            var now = timeProvider.GetUtcNow();
            var (fetch, reason) = await ReadAsync(head.SourceUrl, head.SourceETag, head.SourceETag is null ? head.SourceLastModified : null, cancellationToken);
            checkedSources++;
            head.LastSourceCheckAt = now;
            head.UpdatedAt = now;
            if (fetch?.Status == ImageFetchStatus.NotModified) { head.SourceGoneAt = null; transientInRow = 0; }
            else if (fetch is { Status: ImageFetchStatus.Ok, Bytes: { } bytes, MimeType: { } mime })
            {
                head.SourceGoneAt = null;
                transientInRow = 0;
                if (await StoreAsync(tenantId, head.AssetRef, head.SourceUrl, head, bytes, mime, fetch, now, cancellationToken) == ProductMediaArchivePolicy.StoreDecision.NewVersion) changed++;
            }
            else if (reason == ProductMediaArchivePolicy.SourceNotFound)
            {
                if (head.SourceGoneAt is null)
                {
                    gone++;
                    _log.LogWarning("Picture source of asset {AssetId} answers HTTP {HttpStatus}: the archived copy is now the only one", head.AssetRef, fetch?.HttpStatus);
                }
                head.SourceGoneAt ??= now;
                transientInRow = 0;
            }
            else
            {
                sourceFailures++;
                transientInRow = reason is not null && ProductMediaArchivePolicy.IsTransient(reason) ? transientInRow + 1 : 0;
                _log.LogWarning("Picture source check of asset {AssetId} failed ({Reason}, HTTP {HttpStatus})", head.AssetRef, reason, fetch?.HttpStatus);
            }
            await SaveAsync(cancellationToken);
            if (checkedSources % 10 == 0) await ReportAsync(jobId, checkedSources, sources.Count, $"Görsel arşivi: {checkedSources}/{sources.Count} kaynak denetlendi", checkedSources - sourceFailures, sourceFailures, cancellationToken);
            if (reason == ProductMediaArchivePolicy.RateLimited || transientInRow >= ProductMediaArchivePolicy.ConsecutiveTransientStop) { stopped = true; break; }
            await PauseAsync(cancellationToken);
        }
        var run = new VerifyRun(orphans, files.Count, damaged, checkedSources, gone, changed, sourceFailures, stopped);
        _log.LogInformation("Picture archive verification for tenant {TenantId}: {Orphans} orphan records removed, {FilesChecked} files read back ({FilesDamaged} damaged), {SourcesChecked} sources checked ({SourcesGone} newly gone, {SourcesChanged} changed, {SourceFailures} unreadable), stopped {Stopped}, in {ElapsedSeconds:0.0} s",
            tenantId, run.Orphans, run.FilesChecked, run.FilesDamaged, run.SourcesChecked, run.SourcesGone, run.SourcesChanged, run.SourceFailures, stopped, watch.Elapsed.TotalSeconds);
        return run;
    }

    public async Task<ProductMediaArchiveSummary> SummaryAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var active = db.FileAssets.AsNoTracking().Where(asset => asset.TenantId == tenantId && asset.Classification == UrlClassification && asset.Status == FileAssetReferences.ActiveStatus && asset.ArchivedAt == null);
        var total = await active.CountAsync(cancellationToken);
        var heads = await db.FileAssetArchives.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Version == 1 && active.Any(asset => asset.Id == x.AssetRef))
            .GroupBy(x => new { x.Status, x.FailureReason, Gone = x.SourceGoneAt != null, Changed = x.SourceChangedAt != null })
            .Select(group => new { group.Key.Status, group.Key.FailureReason, group.Key.Gone, group.Key.Changed, Count = group.Count() })
            .ToListAsync(cancellationToken);
        var bytes = await db.FileAssetArchives.AsNoTracking().Where(x => x.TenantId == tenantId && x.ArchivePath != null).SumAsync(x => x.SizeBytes ?? 0, cancellationToken);
        int Count(string status) => heads.Where(x => x.Status == status).Sum(x => x.Count);
        var failedByReason = heads.Where(x => x.Status == FileAssetArchiveStatus.Failed)
            .GroupBy(x => x.FailureReason ?? ProductMediaArchivePolicy.UnexpectedAnswer, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Sum(x => x.Count), StringComparer.Ordinal);
        return new ProductMediaArchiveSummary(
            total,
            Count(FileAssetArchiveStatus.Archived),
            Math.Max(0, total - heads.Sum(x => x.Count)),
            Count(FileAssetArchiveStatus.Failed),
            failedByReason,
            Count(FileAssetArchiveStatus.SourceGone),
            heads.Where(x => x.Status == FileAssetArchiveStatus.Archived && x.Gone).Sum(x => x.Count),
            heads.Where(x => x.Changed).Sum(x => x.Count),
            Count(FileAssetArchiveStatus.Damaged),
            bytes);
    }

    // One line for the job's note: the run, then where the whole archive stands.
    public static string Describe(ProductMediaArchiveSummary summary)
    {
        var tr = CultureInfo.GetCultureInfo("tr-TR");
        var reasons = summary.FailedByReason.Count == 0 ? "" : " (" + string.Join(", ", summary.FailedByReason.OrderByDescending(x => x.Value).Select(x => $"{x.Key} {x.Value}")) + ")";
        return $"Arşiv: {summary.Total.ToString("N0", tr)} görselin {summary.Archived.ToString("N0", tr)} tanesi arşivde, {summary.Pending.ToString("N0", tr)} bekliyor, "
            + $"{summary.Failed.ToString("N0", tr)} okunamadı{reasons}, {summary.SourceGone.ToString("N0", tr)} kaynakta yok, "
            + $"{summary.ArchivedSourceGone.ToString("N0", tr)} yalnız arşivde, {summary.SourceChanged.ToString("N0", tr)} kaynakta değişti, {summary.Damaged.ToString("N0", tr)} bozuk; "
            + $"{(summary.Bytes / 1024d / 1024d).ToString("N1", tr)} MB.";
    }

    private async Task<(ImageFetch? Fetch, string? Reason)> ReadAsync(string address, string? ifNoneMatch, DateTimeOffset? ifModifiedSince, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(address.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo))
            return (null, ProductMediaArchivePolicy.InvalidAddress);
        try
        {
            var fetch = await source.FetchAsync(uri, ifNoneMatch, ifModifiedSince, cancellationToken);
            return (fetch, ProductMediaArchivePolicy.FailureReason(fetch));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        // A timeout (TaskCanceledException without our token), DNS, connect, refused address or a dropped connection.
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or IOException or System.Net.Sockets.SocketException)
        {
            return (null, ProductMediaArchivePolicy.ReasonFor(exception));
        }
    }

    // Writes the bytes and records them as the policy decides; version 1 is never overwritten with other bytes.
    private async Task<ProductMediaArchivePolicy.StoreDecision> StoreAsync(Guid tenantId, Guid assetId, string sourceUrl, FileAssetArchive? head, byte[] bytes, string mime, ImageFetch fetch, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var sha = ProductMediaArchiveStore.Sha256Of(bytes);
        var decision = ProductMediaArchivePolicy.Decide(head, sha);
        switch (decision)
        {
            case ProductMediaArchivePolicy.StoreDecision.SameBytes:
                // Keep the newest validators for the next conditional check.
                head!.SourceETag = Truncate(fetch.ETag, 256) ?? head.SourceETag;
                head.SourceLastModified = fetch.LastModified?.ToUniversalTime() ?? head.SourceLastModified;
                return decision;
            case ProductMediaArchivePolicy.StoreDecision.NewOriginal:
                if (head is null)
                {
                    head = NewRecord(tenantId, assetId, 1, sourceUrl, FileAssetArchiveStatus.Archived, now);
                    db.FileAssetArchives.Add(head);
                }
                await FillAsync(tenantId, head, sourceUrl, bytes, sha, mime, fetch, now, cancellationToken);
                head.AttemptCount++;
                return decision;
            case ProductMediaArchivePolicy.StoreDecision.RepairDamaged:
                await store.WriteAsync(tenantId, head!.ArchivePath!, bytes, cancellationToken);
                head.Status = FileAssetArchiveStatus.Archived;
                head.FailureReason = null;
                head.NextAttemptAt = null;
                head.LastAttemptAt = now;
                head.LastVerifiedAt = now;
                head.UpdatedAt = now;
                _log.LogInformation("Picture archive restored the damaged copy of asset {AssetId} from its source (same SHA-256)", assetId);
                return decision;
            default:
                // Other bytes than version 1. Stored once per distinct content as the next version; version 1 is flagged.
                var versions = await db.FileAssetArchives.Where(x => x.TenantId == tenantId && x.AssetRef == assetId && x.Version > 1).ToListAsync(cancellationToken);
                if (versions.All(x => !string.Equals(x.Sha256, sha, StringComparison.OrdinalIgnoreCase)))
                {
                    var next = NewRecord(tenantId, assetId, (versions.Count == 0 ? 1 : versions.Max(x => x.Version)) + 1, sourceUrl, FileAssetArchiveStatus.Archived, now);
                    db.FileAssetArchives.Add(next);
                    await FillAsync(tenantId, next, sourceUrl, bytes, sha, mime, fetch, now, cancellationToken);
                    next.AttemptCount = 1;
                    _log.LogWarning("Picture source of asset {AssetId} now serves other bytes; kept as version {Version}, version 1 unchanged", assetId, next.Version);
                }
                head!.SourceChangedAt ??= now;
                head.UpdatedAt = now;
                if (head.Status == FileAssetArchiveStatus.Damaged)
                {
                    // The damaged first copy can no longer be restored from the source.
                    head.FailureReason = ProductMediaArchivePolicy.DamagedSourceChanged;
                    head.NextAttemptAt = null;
                    head.LastAttemptAt = now;
                }
                return decision;
        }
    }

    private async Task FillAsync(Guid tenantId, FileAssetArchive record, string sourceUrl, byte[] bytes, string sha, string mime, ImageFetch fetch, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var path = ProductMediaArchiveStore.RelativePath(tenantId, record.AssetRef, sha, mime);
        // The file first, then the record: a record never points at a file that is not there. A file whose record was not
        // saved is found again by its name (same asset, same hash) on the next run.
        await store.WriteAsync(tenantId, path, bytes, cancellationToken);
        var size = ImageDimensions.TryRead(bytes);
        record.Status = FileAssetArchiveStatus.Archived;
        record.SourceUrl = Truncate(sourceUrl, 512)!;
        record.ArchivePath = path;
        record.SizeBytes = bytes.LongLength;
        record.Sha256 = sha;
        record.MimeType = mime;
        record.Width = size?.Width;
        record.Height = size?.Height;
        record.FetchedAt = now;
        record.SourceETag = Truncate(fetch.ETag, 256);
        record.SourceLastModified = fetch.LastModified?.ToUniversalTime();
        record.FailureReason = null;
        record.NextAttemptAt = null;
        record.LastAttemptAt = now;
        record.LastVerifiedAt = now;
        record.LastSourceCheckAt = now;
        record.UpdatedAt = now;
    }

    private static FileAssetArchive NewRecord(Guid tenantId, Guid assetId, int version, string sourceUrl, string status, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        AssetRef = assetId,
        Version = version,
        Status = status,
        SourceUrl = Truncate(sourceUrl, 512)!,
        CreatedAt = now,
        UpdatedAt = now
    };

    // Records of pictures whose asset row is gone (purged, or a factory reset dropped it): their files go, then the records.
    private async Task<int> RemoveOrphansAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var orphans = await db.FileAssetArchives
            .Where(x => x.TenantId == tenantId && !db.FileAssets.Any(asset => asset.Id == x.AssetRef))
            .OrderBy(x => x.Id).Take(OrphanBatch).ToListAsync(cancellationToken);
        foreach (var orphan in orphans)
        {
            // A path outside the tenant's archive folder is never deleted; its record still goes.
            try { if (orphan.ArchivePath is { } path) store.Delete(tenantId, path); }
            catch (UnauthorizedAccessException) { }
            db.FileAssetArchives.Remove(orphan);
        }
        await SaveAsync(cancellationToken);
        if (orphans.Count > 0) _log.LogInformation("Picture archive removed {Count} records (and their files) of pictures that no longer exist", orphans.Count);
        return orphans.Count;
    }

    // Saves and starts the next picture on a clean context. A version-1 record another run inserted first (unique key) is
    // left to that run.
    private async Task SaveAsync(CancellationToken cancellationToken)
    {
        try { await db.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            _log.LogInformation("Picture archive record was written by another run meanwhile; kept that one");
        }
        finally { db.ChangeTracker.Clear(); }
    }

    private async Task PauseAsync(CancellationToken cancellationToken)
    {
        if (options.Pace > TimeSpan.Zero) await Task.Delay(options.Pace, timeProvider, cancellationToken);
    }

    // The job's progress line in İşlem Takibi; nothing when the run has no job (tests, a manual call).
    private Task ReportAsync(Guid? jobId, int current, int total, string label, int processed, int failed, CancellationToken cancellationToken) =>
        jobId is not { } id
            ? Task.CompletedTask
            : db.IntegrationJobs.Where(job => job.Id == id).ExecuteUpdateAsync(setters => setters
                .SetProperty(job => job.ProgressCurrent, current)
                .SetProperty(job => job.ProgressTotal, (int?)total)
                .SetProperty(job => job.ProgressPercent, (int?)(total == 0 ? 100 : (int)Math.Min(100, current * 100L / total)))
                .SetProperty(job => job.ProgressLabel, label)
                .SetProperty(job => job.ProgressReceived, current)
                .SetProperty(job => job.ProgressProcessed, processed)
                .SetProperty(job => job.ProgressFailed, failed), cancellationToken);

    private static string? Truncate(string? value, int length) => value is null || value.Length <= length ? value : value[..length];
}
