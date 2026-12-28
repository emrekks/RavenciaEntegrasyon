using System.Diagnostics;
using System.Globalization;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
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
// ARCHIVE pass (PRODUCT_MEDIA_ARCHIVE): the due pictures (no record, a retry whose time came, a damaged copy, the weekly
// re-check of a picture gone at its source) one at a time, a pause between reads, at most ArchiveBatch per run and within
// RunBudget, newest unarchived first. Each picture is saved on its own, so a run cut by a deploy loses nothing and the next
// run starts where it stopped. A run stops early on a 429, on ConsecutiveTransientStop transient failures in a row, on
// ConsecutiveForbiddenStop 403s in a row (those are not recorded: a blocked server is not a lost picture), when a catalogue
// job waits for the slot, when the disk is low, and on a storage fault. A damaged copy is restored from the backup store
// first (no request), from the source otherwise.
// VERIFY pass (PRODUCT_MEDIA_ARCHIVE_VERIFY): removes the records (and files) of pictures whose asset row is gone and the
// leftover files no record points at, reads back the least recently verified files (size and hash), and asks the least
// recently checked sources whether they still serve the same bytes (a conditional GET: 304 or the same hash is unchanged,
// 404/410 marks SourceGoneAt, other bytes become a new version and SourceChangedAt).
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
    private const int OrphanBatch = 500;
    // A file younger than this is never taken for a leftover: a run may be between writing it and saving its record.
    private static readonly TimeSpan LeftoverAge = TimeSpan.FromHours(1);

    public const string StopRunBudget = "RUN_BUDGET";
    public const string StopTransient = "CONSECUTIVE_TRANSIENT_FAILURES";
    public const string StopForbidden = "CONSECUTIVE_FORBIDDEN";
    public const string StopYield = "YIELD_TO_CATALOG";
    public const string StopDiskLow = "DISK_LOW";
    public const string StopStorage = "STORAGE_ERROR";
    public const string StopLockLost = "LOCK_LOST";

    // The job runner's check that its per-tenant advisory lock is still held (its connection alive); the run stops when not.
    internal Func<CancellationToken, Task<bool>>? LockAlive { get; set; }

    public sealed record ArchiveRun(int Checked, int Archived, int Repaired, int NewVersions, int Failed, int SourceGone, bool Stopped, string? StopReason, bool HostBlocked = false, int RepairedFromBackup = 0, int KeptUnverified = 0);

    public sealed record VerifyRun(int Orphans, int FilesChecked, int FilesDamaged, int SourcesChecked, int SourcesGone, int SourcesChanged,
        int SourceFailures, bool Stopped, int Leftovers = 0, int EdgeDifferences = 0, string? StopReason = null, int Upgraded = 0);

    private sealed class DiskLowException(long? available) : Exception($"Free disk space is below the archive's floor ({available} bytes free).");

    // The active linked pictures of the tenant that the archive pass should read now.
    internal IQueryable<FileAsset> DueAssets(Guid tenantId, DateTimeOffset now) => DueAssets(db, tenantId, now);

    // Also read by the scheduler, which queues an archive job only for a tenant with due pictures. A record is settled while
    // it is archived, has no next try (an address that can never be read, a damaged copy the source can no longer restore)
    // or its next try lies ahead (a failure's backoff, the weekly re-check of a picture gone at its source).
    public static IQueryable<FileAsset> DueAssets(AppDbContext db, Guid tenantId, DateTimeOffset now)
    {
        now = now.ToUniversalTime();
        return db.FileAssets.AsNoTracking()
            .Where(asset => asset.TenantId == tenantId && asset.Classification == UrlClassification && asset.Status == FileAssetReferences.ActiveStatus && asset.ArchivedAt == null
                && !db.FileAssetArchives.Any(archive => archive.TenantId == tenantId && archive.AssetRef == asset.Id && archive.Version == 1
                    && (archive.Status == FileAssetArchiveStatus.Archived || archive.NextAttemptAt == null || archive.NextAttemptAt > now)));
    }

    // With its file space full a workspace gets no new copies; one it has is still repaired. Also what the scheduler asks before it queues a run.
    public static async Task<IQueryable<FileAsset>> DueForCopyAsync(AppDbContext db, Guid tenantId, DateTimeOffset now, CancellationToken cancellationToken) =>
        await TenantQuotas.RefusalAsync(db, tenantId, TenantQuotaKind.Storage, 1, cancellationToken) is null ? DueAssets(db, tenantId, now)
            : DueAssets(db, tenantId, now).Where(asset => db.FileAssetArchives.Any(archive => archive.TenantId == tenantId && archive.AssetRef == asset.Id && archive.ArchivePath != null));

    public bool DiskLow(out long? available)
    {
        available = store.AvailableBytes();
        return available is { } free && free < options.MinFreeBytes;
    }

    public async Task<ArchiveRun> ArchiveAsync(Guid tenantId, Guid? jobId, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        if (DiskLow(out var free))
        {
            _log.LogWarning("Picture archive run for tenant {TenantId} skipped: {Free} bytes free, below the floor of {Floor}", tenantId, free, options.MinFreeBytes);
            return new ArchiveRun(0, 0, 0, 0, 0, 0, true, StopDiskLow);
        }
        var start = timeProvider.GetUtcNow();
        var due = await (await DueForCopyAsync(db, tenantId, start, cancellationToken))
            // Never-tried pictures first (a new import is archived before old retries), newest first.
            .OrderBy(asset => db.FileAssetArchives.Any(archive => archive.TenantId == tenantId && archive.AssetRef == asset.Id))
            .ThenByDescending(asset => asset.CreatedAt).ThenBy(asset => asset.Id)
            .Take(options.ArchiveBatch)
            .Select(asset => new { asset.Id, asset.RelativePath })
            .ToListAsync(cancellationToken);
        int done = 0, archived = 0, repaired = 0, fromBackup = 0, versions = 0, failed = 0, gone = 0, transientInRow = 0, keptUnverified = 0;
        var hostBlocked = false;
        // 403 answers are held back until another answer or a probe shows whether the source serves us: either way they are
        // recorded (SOURCE_FORBIDDEN, retried; never "gone"), so they never stay at the head of the queue.
        var forbidden = new List<(Guid Id, string Url, int? Status)>();
        string? stopReason = null;
        await ReportAsync(tenantId, jobId, 0, due.Count, "Görsel arşivi: okunacak görseller sıralandı", 0, 0, cancellationToken);

        async Task FlushForbiddenAsync()
        {
            foreach (var (id, url, status) in forbidden)
                if (await RecordFailureAsync(tenantId, id, url, ProductMediaArchivePolicy.SourceForbidden, status, cancellationToken) is not null)
                    failed++;
            forbidden.Clear();
        }

        foreach (var asset in due)
        {
            if (watch.Elapsed >= options.RunBudget) { stopReason = StopRunBudget; break; }
            if (done > 0 && options.YieldCheckEvery > 0 && done % options.YieldCheckEvery == 0)
            {
                if (LockAlive is { } alive && !await alive(cancellationToken)) { stopReason = StopLockLost; break; }
                if (await CatalogueJobWaitsAsync(cancellationToken)) { stopReason = StopYield; break; }
            }
            cancellationToken.ThrowIfCancellationRequested();
            var now = timeProvider.GetUtcNow();
            var head = await db.FileAssetArchives.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.AssetRef == asset.Id && x.Version == 1, cancellationToken);
            // Another run took it meanwhile.
            if (!ProductMediaArchivePolicy.IsDue(head, now)) { db.ChangeTracker.Clear(); continue; }
            try
            {
                // A damaged copy whose bytes the backup store still holds comes back from there, without a request.
                if (head is { Status: FileAssetArchiveStatus.Damaged, ArchivePath: { } path, SizeBytes: { } size, Sha256: { } sha }
                    && await store.TryReadBackupCopyAsync(tenantId, path, size, sha, cancellationToken) is { } saved)
                {
                    EnsureDiskSpace();
                    await store.WriteAsync(tenantId, path, saved, cancellationToken);
                    MarkRepaired(head, now);
                    if (await SaveAsync(cancellationToken)) { repaired++; fromBackup++; }
                    _log.LogInformation("Picture archive restored the damaged copy of asset {AssetId} from the backup store", asset.Id);
                    continue;
                }
                var (fetch, reason) = await ReadAsync(asset.RelativePath, null, null, cancellationToken);
                done++;
                if (reason == ProductMediaArchivePolicy.SourceForbidden)
                {
                    db.ChangeTracker.Clear();
                    forbidden.Add((asset.Id, asset.RelativePath, fetch?.HttpStatus));
                    if (forbidden.Count >= ProductMediaArchivePolicy.ConsecutiveForbiddenStop)
                    {
                        // Five 403s in a row: a deleted product's pictures side by side, or the host refusing this server? An
                        // address this archive already read on the same host decides.
                        var serving = await ProbeHostAsync(tenantId, asset.RelativePath, cancellationToken);
                        await FlushForbiddenAsync();
                        if (serving != true)
                        {
                            hostBlocked = true;
                            stopReason = StopForbidden;
                            _log.LogWarning("Picture archive run for tenant {TenantId} stopped: five 403 answers in a row and {Probe}; the pictures are recorded as SOURCE_FORBIDDEN and retried",
                                tenantId, serving is null ? "no known-good address of the host to probe" : "a known-good address of the host is refused as well");
                            break;
                        }
                        _log.LogInformation("Picture archive: five 403 answers in a row, but a known-good address of the host answers; recorded per picture, the run goes on");
                    }
                    await PauseAsync(cancellationToken);
                    continue;
                }
                // Any other answer: the source is serving, so the 403s before it were about those pictures.
                db.ChangeTracker.Clear();
                await FlushForbiddenAsync();
                head = await db.FileAssetArchives.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.AssetRef == asset.Id && x.Version == 1, cancellationToken);
                if (reason is null && fetch is { Status: ImageFetchStatus.Ok, Bytes: { } bytes, MimeType: { } mime })
                {
                    transientInRow = 0;
                    var decision = await StoreAsync(tenantId, asset.Id, asset.RelativePath, head, bytes, mime, fetch, now, cancellationToken);
                    if (await SaveAsync(cancellationToken))
                    {
                        switch (decision)
                        {
                            case ProductMediaArchivePolicy.StoreDecision.NewOriginal: archived++; break;
                            case ProductMediaArchivePolicy.StoreDecision.RepairDamaged: repaired++; break;
                            case ProductMediaArchivePolicy.StoreDecision.NewVersion: versions++; break;
                        }
                    }
                }
                else if (reason == ProductMediaArchivePolicy.EdgeVariant && fetch is { Bytes: { } edgeBytes, MimeType: { } edgeMime } && head?.Sha256 is null)
                {
                    // Only edge copies so far. After EdgeVariantKeepAfter tries the largest picture seen is kept anyway,
                    // flagged as not the verified original, so a picture is never left without any copy.
                    transientInRow = 0;
                    var kept = await RecordEdgeVariantAsync(tenantId, asset.Id, asset.RelativePath, edgeBytes, edgeMime, fetch, cancellationToken);
                    if (kept) { archived++; keptUnverified++; } else failed++;
                }
                else
                {
                    reason ??= ProductMediaArchivePolicy.UnexpectedAnswer;
                    db.ChangeTracker.Clear();
                    var status = await RecordFailureAsync(tenantId, asset.Id, asset.RelativePath, reason, fetch?.HttpStatus, cancellationToken);
                    if (status == FileAssetArchiveStatus.SourceGone) gone++;
                    else if (status is not null) failed++;
                    transientInRow = ProductMediaArchivePolicy.IsTransient(reason) ? transientInRow + 1 : 0;
                }
                if (done % 10 == 0) await ReportAsync(tenantId, jobId, done, due.Count, $"Görsel arşivi: {done}/{due.Count} görsel okundu", archived + repaired + versions, failed + gone, cancellationToken);
                if (reason == ProductMediaArchivePolicy.RateLimited) { stopReason = ProductMediaArchivePolicy.RateLimited; break; }
                if (transientInRow >= ProductMediaArchivePolicy.ConsecutiveTransientStop) { stopReason = StopTransient; break; }
                await PauseAsync(cancellationToken);
            }
            catch (DiskLowException exception)
            {
                db.ChangeTracker.Clear();
                stopReason = StopDiskLow;
                _log.LogWarning("Picture archive run for tenant {TenantId} stopped: {Message}", tenantId, exception.Message);
                break;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Our own disk failed (write, read-back): nothing is recorded for the picture, the run stops and the next
                // one tries again; the store has removed its temporary file.
                db.ChangeTracker.Clear();
                stopReason = StopStorage;
                _log.LogError(exception, "Picture archive run for tenant {TenantId} stopped on a storage fault at asset {AssetId}", tenantId, asset.Id);
                break;
            }
        }
        // Fewer than ConsecutiveForbiddenStop 403s at the end of the run: about those pictures, recorded.
        if (forbidden.Count > 0) await FlushForbiddenAsync();
        await ReportAsync(tenantId, jobId, done, due.Count, $"Görsel arşivi: {done}/{due.Count} görsel okundu", archived + repaired + versions, failed + gone, cancellationToken);
        await DeleteReplacedAsync(tenantId, cancellationToken);
        var run = new ArchiveRun(done, archived, repaired, versions, failed, gone, stopReason is not null, stopReason, hostBlocked, fromBackup, keptUnverified);
        _log.LogInformation("Picture archive run for tenant {TenantId}: {Checked} read, {Archived} archived ({KeptUnverified} kept without a verified original), {Repaired} repaired ({FromBackup} from the backup store), {NewVersions} new versions, {Failed} failed, {SourceGone} gone at the source, host blocked {HostBlocked}, stopped {StopReason}, in {ElapsedSeconds:0.0} s",
            tenantId, run.Checked, run.Archived, keptUnverified, run.Repaired, fromBackup, run.NewVersions, run.Failed, run.SourceGone, hostBlocked, stopReason ?? "no", watch.Elapsed.TotalSeconds);
        return run;
    }

    // Asks an address this archive already holds from the same host (conditionally: a 304 costs nothing) whether the host
    // serves this server. True: it answers (the 403s were about those pictures); false: refused or failing as well; null: no
    // such address yet (the first run of a tenant).
    private async Task<bool?> ProbeHostAsync(Guid tenantId, string refusedAddress, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(refusedAddress.Trim(), UriKind.Absolute, out var refused)) return null;
        var prefix = $"https://{refused.Host}/";
        var known = await db.FileAssetArchives.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Version == 1 && x.Status == FileAssetArchiveStatus.Archived && x.SourceUrl.StartsWith(prefix))
            .OrderByDescending(x => x.LastSourceCheckAt).ThenBy(x => x.Id)
            .Select(x => new { x.SourceUrl, x.SourceETag })
            .FirstOrDefaultAsync(cancellationToken);
        if (known is null) return null;
        var (fetch, reason) = await ReadAsync(known.SourceUrl, known.SourceETag, null, cancellationToken);
        return fetch?.Status == ImageFetchStatus.NotModified || reason is null || reason == ProductMediaArchivePolicy.EdgeVariant;
    }

    // An edge copy of a picture that has no copy yet: counted as EDGE_VARIANT (with its retry), the largest picture seen
    // kept in Width/Height (for the log and the record); from the EdgeVariantKeepAfter-th try on, the picture in hand (a
    // readable image) is archived as NOT_VERIFIED_ORIGINAL (OriginalVerified = false). True when it was archived.
    private async Task<bool> RecordEdgeVariantAsync(Guid tenantId, Guid assetId, string url, byte[] bytes, string mime, ImageFetch fetch, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        var now = timeProvider.GetUtcNow();
        var head = await db.FileAssetArchives.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.AssetRef == assetId && x.Version == 1, cancellationToken);
        var failure = ProductMediaArchivePolicy.OnFailure(head?.AttemptCount ?? 0, head?.FailureReason, ProductMediaArchivePolicy.EdgeVariant, now);
        var size = ImageDimensions.TryRead(bytes);
        var area = (long)(size?.Width ?? 0) * (size?.Height ?? 0);
        var largest = (long)(head?.Width ?? 0) * (head?.Height ?? 0);
        if (failure.AttemptCount >= ProductMediaArchivePolicy.EdgeVariantKeepAfter && size is not null)
        {
            if (head is null)
            {
                head = NewRecord(tenantId, assetId, 1, url, FileAssetArchiveStatus.Archived, now);
                db.FileAssetArchives.Add(head);
            }
            await FillAsync(tenantId, head, url, bytes, ProductMediaArchiveStore.Sha256Of(bytes), mime, fetch, now, cancellationToken);
            head.OriginalVerified = false;
            head.AttemptCount = 0;
            _log.LogWarning("Picture archive kept an edge copy of asset {AssetId} after {Attempts} tries without the original (NOT_VERIFIED_ORIGINAL); the verification keeps asking for the original", assetId, failure.AttemptCount);
            return await SaveAsync(cancellationToken);
        }
        if (head is null)
        {
            head = NewRecord(tenantId, assetId, 1, url, failure.Status, now);
            db.FileAssetArchives.Add(head);
        }
        head.Status = failure.Status;
        head.FailureReason = failure.Reason;
        head.AttemptCount = failure.AttemptCount;
        head.NextAttemptAt = failure.NextAttemptAt;
        head.LastAttemptAt = now;
        head.UpdatedAt = now;
        if (area > largest) { head.Width = size!.Value.Width; head.Height = size.Value.Height; }
        _log.LogWarning("Picture archive read an edge copy of asset {AssetId}, not the original (attempt {Attempt}); next try {NextAttemptAt}", assetId, failure.AttemptCount, failure.NextAttemptAt);
        await SaveAsync(cancellationToken);
        return false;
    }

    public async Task<VerifyRun> VerifyAsync(Guid tenantId, Guid? jobId, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        var started = timeProvider.GetUtcNow();
        // Every record of a removed picture goes, batch after batch, within the run's budget.
        var orphans = 0;
        while (watch.Elapsed < options.RunBudget)
        {
            var pass = await RemoveOrphansAsync(db, store, tenantId, OrphanBatch, started, _log, cancellationToken);
            orphans += pass.Removed;
            if (pass.Removed + pass.Refused < OrphanBatch) break;
        }
        if (orphans > 0) _log.LogInformation("Picture archive removed {Count} records (and their files) of pictures that no longer exist", orphans);

        // Files no record points at (a write whose record was never saved) and temporary files of a write that died.
        var recorded = (await db.FileAssetArchives.AsNoTracking().Where(x => x.TenantId == tenantId && x.ArchivePath != null).Select(x => x.ArchivePath!).ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.Ordinal);
        var leftovers = store.SweepLeftovers(tenantId, recorded, LeftoverAge, timeProvider.GetUtcNow());
        if (leftovers > 0) _log.LogInformation("Picture archive removed {Count} leftover files no record points at", leftovers);

        // Our own copies, every version: the least recently verified first. Not one of a removed picture the disk would not delete:
        // checking it would restamp the record whose first refusal the stuck-file problem counts from.
        var files = await db.FileAssetArchives
            .Where(x => x.TenantId == tenantId && x.Status == FileAssetArchiveStatus.Archived && x.ArchivePath != null && x.FailureReason != DeleteRefused)
            .OrderBy(x => x.LastVerifiedAt != null).ThenBy(x => x.LastVerifiedAt).ThenBy(x => x.Id)
            .Take(options.VerifyFileBatch)
            .ToListAsync(cancellationToken);
        var damaged = 0;
        await ReportAsync(tenantId, jobId, 0, files.Count, "Görsel arşivi: arşiv dosyaları denetleniyor", 0, 0, cancellationToken);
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
                // Version 1 is repaired by the next archive pass (from the backup store, else from the source).
                record.NextAttemptAt = record.Version == 1 ? now : null;
                record.AttemptCount = 0;
                _log.LogWarning("Picture archive file of asset {AssetId} version {Version} is damaged ({Reason})", record.AssetRef, record.Version, record.FailureReason);
            }
            record.UpdatedAt = now;
        }
        await SaveAsync(cancellationToken);

        // The sources of archived originals whose picture is still in use: the least recently checked first.
        var checkable = db.FileAssetArchives
            .Where(x => x.TenantId == tenantId && x.Version == 1 && x.Status == FileAssetArchiveStatus.Archived
                && db.FileAssets.Any(asset => asset.TenantId == tenantId && asset.Id == x.AssetRef && asset.Status == FileAssetReferences.ActiveStatus && asset.ArchivedAt == null));
        // Copies kept without a verified original are asked again until the original arrives, but they take at most half of
        // the batch (the least recently asked first), so the verified originals' checks (gone, changed) never stop.
        var unverifiedIds = await checkable.Where(x => x.OriginalVerified == false)
            .OrderBy(x => x.LastSourceCheckAt != null).ThenBy(x => x.LastSourceCheckAt).ThenBy(x => x.Id)
            .Take(options.VerifySourceBatch / 2)
            .Select(x => x.Id)
            .ToListAsync(cancellationToken);
        var verifiedIds = await checkable.Where(x => x.OriginalVerified != false)
            .OrderBy(x => x.LastSourceCheckAt != null).ThenBy(x => x.LastSourceCheckAt).ThenBy(x => x.Id)
            .Take(options.VerifySourceBatch - unverifiedIds.Count)
            .Select(x => x.Id)
            .ToListAsync(cancellationToken);
        // Taken in turn, so a run cut short by its budget still advances both groups.
        var sources = new List<Guid>(unverifiedIds.Count + verifiedIds.Count);
        for (var index = 0; index < Math.Max(unverifiedIds.Count, verifiedIds.Count); index++)
        {
            if (index < unverifiedIds.Count) sources.Add(unverifiedIds[index]);
            if (index < verifiedIds.Count) sources.Add(verifiedIds[index]);
        }
        int checkedSources = 0, gone = 0, changed = 0, edge = 0, sourceFailures = 0, transientInRow = 0, forbiddenInRow = 0, upgraded = 0;
        string? stopReason = null;
        foreach (var id in sources)
        {
            if (watch.Elapsed >= options.RunBudget) { stopReason = StopRunBudget; break; }
            if (checkedSources > 0 && checkedSources % 20 == 0 && LockAlive is { } alive && !await alive(cancellationToken)) { stopReason = StopLockLost; break; }
            cancellationToken.ThrowIfCancellationRequested();
            db.ChangeTracker.Clear();
            var head = await db.FileAssetArchives.SingleAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken);
            var now = timeProvider.GetUtcNow();
            // A copy kept without a verified original asks without a condition (a 304 would never bring the original).
            var unverified = head.OriginalVerified == false;
            var (fetch, reason) = unverified
                ? await ReadAsync(head.SourceUrl, null, null, cancellationToken)
                : await ReadAsync(head.SourceUrl, head.SourceETag, head.SourceETag is null ? head.SourceLastModified : null, cancellationToken);
            checkedSources++;
            head.LastSourceCheckAt = now;
            head.UpdatedAt = now;
            try
            {
                if (fetch?.Status == ImageFetchStatus.NotModified) { head.SourceGoneAt = null; transientInRow = 0; forbiddenInRow = 0; }
                else if (unverified && reason is null && fetch is { Status: ImageFetchStatus.Ok, Bytes: { } original, MimeType: { } originalMime })
                {
                    // The verified original arrived: it takes the place of the kept edge copy (which was never the original).
                    var previous = head.ArchivePath;
                    await FillAsync(tenantId, head, head.SourceUrl, original, ProductMediaArchiveStore.Sha256Of(original), originalMime, fetch, now, cancellationToken);
                    if (previous is not null && previous != head.ArchivePath) _replaced.Add(previous);
                    upgraded++;
                    transientInRow = 0;
                    forbiddenInRow = 0;
                    _log.LogInformation("Picture archive replaced the kept edge copy of asset {AssetId} with the verified original", head.AssetRef);
                }
                else if (reason is null && fetch is { Status: ImageFetchStatus.Ok, Bytes: { } bytes, MimeType: { } mime })
                {
                    head.SourceGoneAt = null;
                    transientInRow = 0;
                    forbiddenInRow = 0;
                    var decision = await StoreAsync(tenantId, head.AssetRef, head.SourceUrl, head, bytes, mime, fetch, now, cancellationToken);
                    if (decision == ProductMediaArchivePolicy.StoreDecision.NewVersion) changed++;
                    if (decision == ProductMediaArchivePolicy.StoreDecision.SameOriginDifferentBytes) edge++;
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
                    forbiddenInRow = 0;
                }
                else
                {
                    if (reason == ProductMediaArchivePolicy.EdgeVariant) edge++; else sourceFailures++;
                    transientInRow = reason is not null && ProductMediaArchivePolicy.IsTransient(reason) ? transientInRow + 1 : 0;
                    forbiddenInRow = reason == ProductMediaArchivePolicy.SourceForbidden ? forbiddenInRow + 1 : 0;
                    _log.LogWarning("Picture source check of asset {AssetId} failed ({Reason}, HTTP {HttpStatus})", head.AssetRef, reason, fetch?.HttpStatus);
                }
            }
            catch (DiskLowException exception)
            {
                db.ChangeTracker.Clear();
                stopReason = StopDiskLow;
                _log.LogWarning("Picture archive verification for tenant {TenantId} stopped: {Message}", tenantId, exception.Message);
                break;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                db.ChangeTracker.Clear();
                stopReason = StopStorage;
                _log.LogError(exception, "Picture archive verification for tenant {TenantId} stopped on a storage fault", tenantId);
                break;
            }
            await SaveAsync(cancellationToken);
            if (checkedSources % 10 == 0) await ReportAsync(tenantId, jobId, checkedSources, sources.Count, $"Görsel arşivi: {checkedSources}/{sources.Count} kaynak denetlendi", checkedSources - sourceFailures, sourceFailures, cancellationToken);
            if (reason == ProductMediaArchivePolicy.RateLimited) { stopReason = ProductMediaArchivePolicy.RateLimited; break; }
            if (transientInRow >= ProductMediaArchivePolicy.ConsecutiveTransientStop) { stopReason = StopTransient; break; }
            if (forbiddenInRow >= ProductMediaArchivePolicy.ConsecutiveForbiddenStop) { stopReason = StopForbidden; break; }
            await PauseAsync(cancellationToken);
        }
        await DeleteReplacedAsync(tenantId, cancellationToken);
        var run = new VerifyRun(orphans, files.Count, damaged, checkedSources, gone, changed, sourceFailures, stopReason is not null, leftovers, edge, stopReason, upgraded);
        _log.LogInformation("Picture archive verification for tenant {TenantId}: {Orphans} orphan records and {Leftovers} leftover files removed, {FilesChecked} files read back ({FilesDamaged} damaged), {SourcesChecked} sources checked ({SourcesGone} newly gone, {SourcesChanged} changed, {EdgeDifferences} other bytes under the same ETag, {SourceFailures} unreadable), stopped {StopReason}, in {ElapsedSeconds:0.0} s",
            tenantId, run.Orphans, leftovers, run.FilesChecked, run.FilesDamaged, run.SourcesChecked, run.SourcesGone, run.SourcesChanged, edge, run.SourceFailures, stopReason ?? "no", watch.Elapsed.TotalSeconds);
        return run;
    }

    // Records (and their files) of pictures whose asset row is gone: purged, or dropped by a reset. Also run by the API's
    // hourly leftover sweep for every tenant, whether the archive is switched on or not, so a reset removes them in any case.
    // The tenant filter is null there. A record goes only once its file is gone: one the disk would not delete stays, marked
    // DeleteRefused with the time of the first refusal (UpdatedAt) and of the last try (LastAttemptAt), and is asked once a pass
    // (passStart), after the records never refused, so refused ones never hold the others back.
    public static async Task<OrphanPass> RemoveOrphansAsync(AppDbContext db, ProductMediaArchiveStore store, Guid? tenantId, int max, DateTimeOffset passStart, ILogger logger, CancellationToken cancellationToken)
    {
        var refused = new Dictionary<Guid, DateTimeOffset>();
        var refusals = 0;
        var orphans = await db.FileAssetArchives.AcrossTenants("FileAssetArchive@ProductMediaArchiveService.RemoveOrphansAsync", "FileAsset@ProductMediaArchiveService.RemoveOrphansAsync")
            .Where(x => (tenantId == null || x.TenantId == tenantId) && !db.FileAssets.Any(asset => asset.Id == x.AssetRef)
                && (x.FailureReason != DeleteRefused || x.LastAttemptAt == null || x.LastAttemptAt < passStart))
            .OrderBy(x => x.FailureReason == DeleteRefused).ThenBy(x => x.FailureReason == DeleteRefused ? x.LastAttemptAt : null).ThenBy(x => x.Id).Take(max).ToListAsync(cancellationToken);
        foreach (var orphan in orphans)
        {
            try { if (orphan.ArchivePath is { } path) store.Delete(orphan.TenantId, path); }
            catch (PrivateFileBoundaryException exception)
            {
                // A path outside the tenant's archive folder is never deleted; its record still goes, so the path is logged.
                logger.LogWarning(exception, "Archived picture {ArchiveId} of tenant {TenantId} names a path outside its folder ({Path}); nothing was deleted and its record is removed.", orphan.Id, orphan.TenantId, orphan.ArchivePath);
            }
            catch (IOException exception)
            {
                if (refusals++ < PurgedFileRetention.LoggedFailures)
                    logger.LogWarning(exception, "Archived picture {ArchiveId} of tenant {TenantId} ({Path}) could not be deleted; its record stays for the next pass.", orphan.Id, orphan.TenantId, orphan.ArchivePath);
                if (orphan.FailureReason != DeleteRefused) orphan.UpdatedAt = passStart;
                orphan.FailureReason = DeleteRefused;
                orphan.LastAttemptAt = passStart;
                if (!refused.TryGetValue(orphan.TenantId, out var since) || orphan.UpdatedAt < since) refused[orphan.TenantId] = orphan.UpdatedAt;
                continue;
            }
            db.FileAssetArchives.Remove(orphan);
        }
        if (orphans.Count > 0) await db.SaveChangesAsync(cancellationToken);
        db.ChangeTracker.Clear();
        return new(orphans.Count - refusals, refusals, refused);
    }

    // FailureReason of an orphan record whose file the disk would not delete.
    internal const string DeleteRefused = "DELETE_REFUSED";

    // RefusedByTenant: when the longest refused file of each tenant was refused first.
    public sealed record OrphanPass(int Removed, int Refused, IReadOnlyDictionary<Guid, DateTimeOffset> RefusedByTenant);

    public async Task<ProductMediaArchiveSummary> SummaryAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var active = db.FileAssets.AsNoTracking().Where(asset => asset.TenantId == tenantId && asset.Classification == UrlClassification && asset.Status == FileAssetReferences.ActiveStatus && asset.ArchivedAt == null);
        var total = await active.CountAsync(cancellationToken);
        var heads = await db.FileAssetArchives.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Version == 1 && active.Any(asset => asset.Id == x.AssetRef))
            .GroupBy(x => new { x.Status, x.FailureReason, Gone = x.SourceGoneAt != null, Changed = x.SourceChangedAt != null, Unverified = x.OriginalVerified == false })
            .Select(group => new { group.Key.Status, group.Key.FailureReason, group.Key.Gone, group.Key.Changed, group.Key.Unverified, Count = group.Count() })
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
            bytes,
            heads.Where(x => x.Status == FileAssetArchiveStatus.Archived && x.Unverified).Sum(x => x.Count));
    }

    // One line for the job's note: the run, then where the whole archive stands.
    public static string Describe(ProductMediaArchiveSummary summary)
    {
        var tr = CultureInfo.GetCultureInfo("tr-TR");
        var reasons = summary.FailedByReason.Count == 0 ? "" : " (" + string.Join(", ", summary.FailedByReason.OrderByDescending(x => x.Value).Select(x => $"{x.Key} {x.Value}")) + ")";
        return $"Arşiv: {summary.Total.ToString("N0", tr)} görselin {summary.Archived.ToString("N0", tr)} tanesi arşivde, {summary.Pending.ToString("N0", tr)} bekliyor, "
            + $"{summary.Failed.ToString("N0", tr)} okunamadı{reasons}, {summary.SourceGone.ToString("N0", tr)} kaynakta yok, "
            + $"{summary.ArchivedSourceGone.ToString("N0", tr)} yalnız arşivde, {summary.SourceChanged.ToString("N0", tr)} kaynakta değişti, {summary.Damaged.ToString("N0", tr)} bozuk, {summary.NotVerifiedOriginal.ToString("N0", tr)} doğrulanmış asıl olmadan saklandı; "
            + $"{(summary.Bytes / 1024d / 1024d).ToString("N1", tr)} MB.";
    }

    // One read with its own time limit (headers and body): a source that trickles its body is a network fault, never a
    // held slot. Every exception but the job's own cancellation becomes a reason, so one odd answer never fails the job.
    private async Task<(ImageFetch? Fetch, string? Reason)> ReadAsync(string address, string? ifNoneMatch, DateTimeOffset? ifModifiedSince, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(address.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo))
            return (null, ProductMediaArchivePolicy.InvalidAddress);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(PictureTimeout);
        try
        {
            var fetch = await source.FetchAsync(uri, ifNoneMatch, ifModifiedSince, limit.Token);
            var reason = ProductMediaArchivePolicy.FailureReason(fetch);
            // A body that is not the original (an edge copy under the original's MD5 ETag) is never archived.
            if (reason is null && fetch is { Status: ImageFetchStatus.Ok, Bytes: { } bytes } && !ProductMediaArchivePolicy.IsOriginal(uri, fetch.ETag, bytes)) reason = ProductMediaArchivePolicy.EdgeVariant;
            return (fetch, reason);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            var reason = ProductMediaArchivePolicy.ReasonFor(exception);
            if (reason == ProductMediaArchivePolicy.UnexpectedAnswer)
                _log.LogWarning(exception, "Picture archive read of {Address} failed unexpectedly", uri.GetLeftPart(UriPartial.Path));
            return (null, reason);
        }
    }

    // The per-picture time limit; tests shorten it.
    internal TimeSpan PictureTimeout { get; init; } = ProductMediaArchivePolicy.PictureTimeout;

    // Writes down a failed read on the picture's version-1 record (a new one when there is none). A damaged copy keeps its
    // status, reason and recorded bytes; only its repair is tried again later. Returns the record's status, or null when the
    // write lost a race with another run.
    private async Task<string?> RecordFailureAsync(Guid tenantId, Guid assetId, string url, string reason, int? httpStatus, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var head = await db.FileAssetArchives.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.AssetRef == assetId && x.Version == 1, cancellationToken);
        var failure = ProductMediaArchivePolicy.OnFailure(head?.AttemptCount ?? 0, head?.Status == FileAssetArchiveStatus.Damaged ? reason : head?.FailureReason, reason, now);
        if (head is null)
        {
            head = NewRecord(tenantId, assetId, 1, url, failure.Status, now);
            db.FileAssetArchives.Add(head);
        }
        if (head.Status != FileAssetArchiveStatus.Damaged)
        {
            head.Status = failure.Status;
            head.FailureReason = failure.Reason;
        }
        head.AttemptCount = failure.AttemptCount;
        head.NextAttemptAt = failure.NextAttemptAt;
        head.LastAttemptAt = now;
        head.UpdatedAt = now;
        var status = head.Status;
        _log.LogWarning("Picture archive could not read asset {AssetId} ({Reason}, HTTP {HttpStatus}, attempt {Attempt}); next try {NextAttemptAt}",
            assetId, reason, httpStatus, failure.AttemptCount, failure.NextAttemptAt);
        return await SaveAsync(cancellationToken) ? status : null;
    }

    // Writes the bytes and records them as the policy decides; version 1 is never overwritten with other bytes.
    private async Task<ProductMediaArchivePolicy.StoreDecision> StoreAsync(Guid tenantId, Guid assetId, string sourceUrl, FileAssetArchive? head, byte[] bytes, string mime, ImageFetch fetch, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var sha = ProductMediaArchiveStore.Sha256Of(bytes);
        // A verified original always takes the place of a copy kept without one (damaged or not): that copy was never the
        // original, so this is not an overwrite of an archived original.
        if (head is { OriginalVerified: false, Sha256: { } kept } && !string.Equals(kept, sha, StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(sourceUrl.Trim(), UriKind.Absolute, out var checkedSource) && ProductMediaArchivePolicy.ChecksOriginal(checkedSource))
        {
            var previous = head.ArchivePath;
            await FillAsync(tenantId, head, sourceUrl, bytes, sha, mime, fetch, now, cancellationToken);
            head.AttemptCount = 0;
            if (previous is not null && previous != head.ArchivePath) _replaced.Add(previous);
            _log.LogInformation("Picture archive replaced the copy of asset {AssetId} kept without a verified original with the verified original", assetId);
            return ProductMediaArchivePolicy.StoreDecision.RepairDamaged;
        }
        var decision = ProductMediaArchivePolicy.Decide(head, sha, fetch.ETag);
        switch (decision)
        {
            case ProductMediaArchivePolicy.StoreDecision.SameBytes:
                // Keep the newest validators for the next conditional check.
                head!.SourceETag = Truncate(fetch.ETag, 256) ?? head.SourceETag;
                head.SourceLastModified = fetch.LastModified?.ToUniversalTime() ?? head.SourceLastModified;
                return decision;
            case ProductMediaArchivePolicy.StoreDecision.SameOriginDifferentBytes:
                _log.LogWarning("Picture source of asset {AssetId} served other bytes under the ETag version 1 was read with; nothing stored (an edge re-encode, not a new picture)", assetId);
                if (head!.Status == FileAssetArchiveStatus.Damaged) head.NextAttemptAt = now + ProductMediaArchivePolicy.RetryCeiling;
                return decision;
            case ProductMediaArchivePolicy.StoreDecision.NewOriginal:
                if (head is null)
                {
                    head = NewRecord(tenantId, assetId, 1, sourceUrl, FileAssetArchiveStatus.Archived, now);
                    db.FileAssetArchives.Add(head);
                }
                await FillAsync(tenantId, head, sourceUrl, bytes, sha, mime, fetch, now, cancellationToken);
                head.AttemptCount = 0;
                return decision;
            case ProductMediaArchivePolicy.StoreDecision.RepairDamaged:
                EnsureDiskSpace();
                await store.WriteAsync(tenantId, head!.ArchivePath!, bytes, cancellationToken);
                MarkRepaired(head, now);
                _log.LogInformation("Picture archive restored the damaged copy of asset {AssetId} from its source (same SHA-256)", assetId);
                return decision;
            default:
                // Other bytes than version 1. Stored once per distinct content as the next version; version 1 is flagged.
                var versions = await db.FileAssetArchives.Where(x => x.TenantId == tenantId && x.AssetRef == assetId && x.Version > 1).ToListAsync(cancellationToken);
                if (versions.All(x => !string.Equals(x.Sha256, sha, StringComparison.OrdinalIgnoreCase))
                    // Full file space: no copy of the new picture now; a later check of the same picture asks again.
                    && await TenantQuotas.RefusalAsync(db, tenantId, TenantQuotaKind.Storage, bytes.LongLength, cancellationToken) is null)
                {
                    var next = NewRecord(tenantId, assetId, (versions.Count == 0 ? 1 : versions.Max(x => x.Version)) + 1, sourceUrl, FileAssetArchiveStatus.Archived, now);
                    db.FileAssetArchives.Add(next);
                    await FillAsync(tenantId, next, sourceUrl, bytes, sha, mime, fetch, now, cancellationToken);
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

    // Files of kept edge copies a verified original replaced; deleted at the end of the run, and only when no record points
    // at them any more (a save that did not go through keeps its file).
    private readonly List<string> _replaced = [];

    private async Task DeleteReplacedAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        foreach (var path in _replaced.Distinct(StringComparer.Ordinal).ToList())
        {
            if (await db.FileAssetArchives.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ArchivePath == path, cancellationToken)) continue;
            try { store.Delete(tenantId, path); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        _replaced.Clear();
    }

    private static void MarkRepaired(FileAssetArchive head, DateTimeOffset now)
    {
        head.Status = FileAssetArchiveStatus.Archived;
        head.FailureReason = null;
        head.NextAttemptAt = null;
        head.AttemptCount = 0;
        head.LastAttemptAt = now;
        head.LastVerifiedAt = now;
        head.UpdatedAt = now;
    }

    private async Task FillAsync(Guid tenantId, FileAssetArchive record, string sourceUrl, byte[] bytes, string sha, string mime, ImageFetch fetch, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var path = ProductMediaArchiveStore.RelativePath(tenantId, record.AssetRef, sha, mime);
        EnsureDiskSpace();
        // The file first (written, moved in place and read back), then the record: a record never points at a file that is
        // not there. A file whose record was not saved is found again by its name on the next run, or swept as a leftover.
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
        record.SourceGoneAt = null;
        // Checked against the ETag where the host allows it (ReadAsync refused anything else there); unknown elsewhere.
        record.OriginalVerified = Uri.TryCreate(sourceUrl.Trim(), UriKind.Absolute, out var source) && ProductMediaArchivePolicy.ChecksOriginal(source) ? true : (bool?)null;
        record.UpdatedAt = now;
    }

    private void EnsureDiskSpace()
    {
        if (DiskLow(out var free)) throw new DiskLowException(free);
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

    // Whether a product read, link check or comparison waits for a catalogue-lane slot right now: the archive then gives its
    // slot back (it is the lane's lowest-priority work) and the next run goes on.
    // Only a job that became runnable within the last half hour counts: one that has waited longer is held by something else
    // (its store's lock, a quota), not by this slot, and must not cut every archive run to YieldCheckEvery pictures.
    // The lane is the installation's, shared by every tenant, so any tenant's waiting job counts: a named all-tenants read (ARC-011).
    private static readonly TimeSpan CatalogueWaitWindow = TimeSpan.FromMinutes(30);

    private Task<bool> CatalogueJobWaitsAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().ToUniversalTime();
        var since = now - CatalogueWaitWindow;
        var types = DispatcherLanes.CatalogJobTypes.Except(JobTypeRegistry.ProductMediaArchiveJobTypes).ToArray();
        return db.IntegrationJobs.AcrossTenants("IntegrationJob@ProductMediaArchiveService.CatalogueJobWaitsAsync").AsNoTracking().AnyAsync(job => types.Contains(job.JobType)
            && (job.Status == JobStatus.Pending || job.Status == JobStatus.RetryScheduled) && job.AvailableAt <= now && job.AvailableAt > since, cancellationToken);
    }

    // Saves and starts the next picture on a clean context. False when a version-1 record another run inserted first
    // (unique key) won: that run's record stays and nothing is counted here.
    private async Task<bool> SaveAsync(CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            _log.LogInformation("Picture archive record was written by another run meanwhile; kept that one");
            return false;
        }
        finally { db.ChangeTracker.Clear(); }
    }

    private async Task PauseAsync(CancellationToken cancellationToken)
    {
        if (options.Pace > TimeSpan.Zero) await Task.Delay(options.Pace, timeProvider, cancellationToken);
    }

    // The job's progress line in İşlem Takibi; nothing when the run has no job (tests, a manual call). The job is the run's own, of the
    // run's tenant: named by both (ARC-011).
    private Task ReportAsync(Guid tenantId, Guid? jobId, int current, int total, string label, int processed, int failed, CancellationToken cancellationToken) =>
        jobId is not { } id
            ? Task.CompletedTask
            : db.IntegrationJobs.Where(job => job.TenantId == tenantId && job.Id == id).ExecuteUpdateAsync(setters => setters
                .SetProperty(job => job.ProgressCurrent, current)
                .SetProperty(job => job.ProgressTotal, (int?)total)
                .SetProperty(job => job.ProgressPercent, (int?)(total == 0 ? 100 : (int)Math.Min(100, current * 100L / total)))
                .SetProperty(job => job.ProgressLabel, label)
                .SetProperty(job => job.ProgressReceived, current)
                .SetProperty(job => job.ProgressProcessed, processed)
                .SetProperty(job => job.ProgressFailed, failed), cancellationToken);

    private static string? Truncate(string? value, int length) => value is null || value.Length <= length ? value : value[..length];
}
