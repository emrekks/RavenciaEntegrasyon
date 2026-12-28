using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace MarketplaceHub.Infrastructure.Backups;

public enum WalDeltaRunResult { NotConfigured, NotPublished, Done, Failed, Locked, Interrupted }

// The 15-minute WAL deltas off the host (wal-archive.sh delta, docs/RUNBOOK-GERI-ALMA.md section 9a). The host publishes
// <backup root>/offsite-extra/wal-delta/<UTC yyyyMMddTHHmmssZ>-<first segment>-<last segment>.tar.age, already age-encrypted, with
// SHA256SUMS and a .verified marker written last (removed while it publishes). Rules:
// - the folder counts only while .verified is there; without it the turn is skipped (no alarm) and the next one goes on;
// - only delta-named *.tar.age files listed in SHA256SUMS, starting with the age header and matching their checksum, are sent,
//   byte for byte (they are encrypted already): a plain file never leaves the host;
// - a file goes once: the Drive copy recorded as sent (name, size and Drive's MD5) or a same-named Drive copy with exactly its
//   bytes counts as sent; a same-named copy that does not match goes once a good one is there;
// - retention: a Drive delta the host no longer holds (the host removes deltas that end before its newest base backup, six
//   hours after they were made) gets
//   a tombstone with the time it was first missing, and goes only once the newest set copy on Drive carries a WAL archive
//   (extra/wal) shipped after that time, i.e. a base backup at least as new; only names this copier sent and that match the
//   delta name pattern are ever deleted.
public static partial class WalDeltaRules
{
    public const string PartName = "wal-delta";
    public const string DriveFolderName = "wal-delta";
    public static readonly TimeSpan TurnInterval = TimeSpan.FromMinutes(15);
    // :10, :25, :40 and :55: three minutes after the host timer (:07, :22, :37, :52), so a turn does not meet a publication.
    public static readonly TimeSpan TurnOffset = TimeSpan.FromMinutes(10);

    [GeneratedRegex(@"^(?<time>[0-9]{8}T[0-9]{6}Z)-(?<first>[0-9A-F]{24})-(?<last>[0-9A-F]{24})[.]tar[.]age\z", RegexOptions.CultureInvariant)]
    private static partial Regex DeltaName();

    public static bool IsDeltaName(string name) => TryParseName(name, out _);

    public static bool TryParseName(string name, out DateTimeOffset time)
    {
        time = default;
        var match = DeltaName().Match(name);
        return match.Success && string.CompareOrdinal(match.Groups["first"].Value, match.Groups["last"].Value) <= 0
            && DateTimeOffset.TryParseExact(match.Groups["time"].Value, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out time);
    }

    // The start of the turn the moment belongs to.
    public static DateTimeOffset TurnOf(DateTimeOffset now)
    {
        var shifted = now.UtcTicks - TurnOffset.Ticks;
        var floored = shifted - (shifted % TurnInterval.Ticks + TurnInterval.Ticks) % TurnInterval.Ticks;
        return new DateTimeOffset(floored + TurnOffset.Ticks, TimeSpan.Zero);
    }

    // Drive deltas the host no longer holds keep the time they were first missing (or get now); ones back on the host or gone
    // from Drive lose theirs.
    public static Dictionary<string, DateTimeOffset> Tombstones(IReadOnlyDictionary<string, DateTimeOffset>? previous, IEnumerable<string> driveNames, IReadOnlySet<string> hostNames, DateTimeOffset now)
    {
        var next = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var name in driveNames.Distinct(StringComparer.Ordinal))
        {
            if (!IsDeltaName(name) || hostNames.Contains(name)) continue;
            next[name] = previous is not null && previous.TryGetValue(name, out var since) ? since : now;
        }
        return next;
    }

    // Tombstoned deltas a newer base backup on Drive replaced: missing on the host (M) before the WAL archive of the newest set
    // copy was shipped (S), sent by this copier and delta-named. Why M < S is enough (docs/RUNBOOK-GERI-ALMA.md 9a): wal-archive.sh
    // runs ship and delta under one flock; ship encrypts the archive and copies it into place while holding it, so the file's
    // write time S is after the moment it read the newest base backup, and no delta can drop a file during a ship. A drop seen
    // at M < S therefore happened before that ship began, so the ship carries a base backup at least as new as the one that made
    // the delta useless. This needs a clock that only moves forward: nothing goes while S or M lies in the future (the clock
    // was set back), and the full copier records no S older than one it recorded before (OffsiteBackupCopier.ShippedAtToRecord).
    // Without a shipped WAL archive nothing goes.
    public static IReadOnlyList<string> Deletable(IReadOnlyDictionary<string, DateTimeOffset> tombstones, IReadOnlyDictionary<string, OffsiteBackupSettingsService.WalDeltaSent>? sent, DateTimeOffset? walShippedAt, DateTimeOffset now) =>
        walShippedAt is not { } shipped || sent is null || shipped > now || tombstones.Values.Any(since => since > now)
            ? []
            : [.. tombstones.Where(pair => pair.Value < shipped && sent.ContainsKey(pair.Key) && IsDeltaName(pair.Key)).Select(pair => pair.Key).Order(StringComparer.Ordinal)];

    // Without a fully successful turn for this long while the copy is on, the deltas are stale: an Error log line (when it
    // starts, then once an hour) and a notice on the panel. Longer than one turn's lock (UploadBudget + FileTimeout) plus a
    // full set copy's usual hold, so a long copy alone does not raise it.
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(90);
    public static readonly TimeSpan StaleRepeat = TimeSpan.FromHours(1);
    // The notice stands only while the worker still checks (the copy switched off stops the checks, so the notice goes).
    public static readonly TimeSpan StaleNoticeLife = TimeSpan.FromHours(1);

    // What the panel and the turn's error say when deltas wait for Drive space (the nightly full copy's reserve comes first).
    public static string SpaceHeldMessage(int held, long heldBytes, long free, long reserve) =>
        $"Google Drive alanı yetmiyor: {held} WAL artığı ({OffsiteBackupRules.FormatSize(heldBytes)}) bekliyor. Drive'da {OffsiteBackupRules.FormatSize(free)} boş; "
        + $"gece tam yedeği için {OffsiteBackupRules.FormatSize(reserve)} ayrılıyor (son kopya + %10) ve tam yedek önceliklidir. Drive'da yer açın ya da saklama süresini kısaltın.";
}

// What the host published: the delta files to send (in SHA256SUMS and present) and every delta name the host still knows
// (present or listed), or null when the folder is missing or is being published (.verified missing).
public sealed record WalDeltaHostFolder(IReadOnlyList<(string Name, string Path, string Sha256)> Files, IReadOnlySet<string> Names)
{
    public static WalDeltaHostFolder? Read(string directory)
    {
        var marker = Path.Combine(directory, BackupSetDirectory.VerifiedMarker);
        if (!File.Exists(marker)) return null;
        Dictionary<string, string> sums;
        HashSet<string> present;
        try
        {
            sums = BackupSetDirectory.ParseSums(File.ReadAllLines(Path.Combine(directory, "SHA256SUMS")));
            present = Directory.EnumerateFiles(directory).Select(Path.GetFileName).OfType<string>().Where(WalDeltaRules.IsDeltaName).ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { return null; }
        // A publication that started meanwhile: this turn is skipped.
        if (!File.Exists(marker)) return null;
        var names = new HashSet<string>(present, StringComparer.Ordinal);
        names.UnionWith(sums.Keys.Where(WalDeltaRules.IsDeltaName));
        var files = sums.Where(pair => WalDeltaRules.IsDeltaName(pair.Key) && present.Contains(pair.Key)).OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => (pair.Key, Path.Combine(directory, pair.Key), pair.Value)).ToList();
        return new WalDeltaHostFolder(files, names);
    }
}

public sealed class OffsiteWalDeltaCopier(
    OffsiteBackupSettingsService settingsService,
    IGoogleDriveApi google,
    IBackupSetSource sets,
    TimeProvider timeProvider,
    ILogger<OffsiteWalDeltaCopier> logger)
{
    // No new upload starts after this much of a turn (the full set copy waits for the shared lock meanwhile); a file already
    // started may take FileTimeout, so one large first delta still gets through.
    public static readonly TimeSpan UploadBudget = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan FileTimeout = TimeSpan.FromMinutes(60);
    private static readonly byte[] AgeHeader = "age-encryption.org/v1\n"u8.ToArray();

    // FileTimeout, shorter only in the tests.
    internal TimeSpan FileLimit { get; init; } = FileTimeout;

    // With the host tenant's Google Drive backup settings (OffsiteBackupSettingsService.HostTenantAsync), while it is switched
    // on and its Google authorization is valid.
    public async Task<WalDeltaRunResult> RunAsync(CancellationToken cancellationToken)
    {
        if (await settingsService.HostTenantAsync(cancellationToken) is not { } tenantId) return WalDeltaRunResult.NotConfigured;
        using var part = settingsService.Serve(tenantId);
        var (settings, state) = await settingsService.LoadAsync(tenantId, cancellationToken);
        if (settings?.Enabled != true || state.AuthInvalidAt is not null) return WalDeltaRunResult.NotConfigured;
        var (context, _) = settingsService.RunContext(tenantId, settings, state);
        return context is null ? WalDeltaRunResult.NotConfigured : await RunAsync(context, cancellationToken);
    }

    public async Task<WalDeltaRunResult> RunAsync(OffsiteBackupRunContext context, CancellationToken cancellationToken)
    {
        using var part = settingsService.Serve(context.TenantId);
        if (sets.ExtraRoot is not { } extraRoot) return WalDeltaRunResult.NotConfigured;
        var directory = Path.Combine(extraRoot, WalDeltaRules.PartName);
        WalDeltaHostFolder? host;
        try { host = WalDeltaHostFolder.Read(directory); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "WAL delta folder could not be read; the next turn tries again");
            return WalDeltaRunResult.NotPublished;
        }
        if (host is null)
        {
            if (Directory.Exists(directory)) logger.LogInformation("WAL delta turn skipped: {Marker} missing (the host is publishing); the next turn goes on", BackupSetDirectory.VerifiedMarker);
            return WalDeltaRunResult.NotPublished;
        }
        var tenantId = context.TenantId;
        var (_, state) = await settingsService.LoadAsync(tenantId, cancellationToken);
        var started = timeProvider.GetUtcNow();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(UploadBudget + FileLimit);
        int uploaded = 0, onDrive = 0, pending = 0, refused = 0, deleted = 0, held = 0;
        long bytes = 0, heldBytes = 0;
        var problems = new List<string>();
        // Drive's storage, read once before the first upload of the turn; the nightly full copy's reserve stays free.
        DriveStorageQuota? quota = null;
        var reserve = OffsiteBackupRules.SetCopyReserve(state.LastSize);
        try
        {
            var accessToken = await google.RefreshAccessTokenAsync(context.Client, context.RefreshToken, timeout.Token);
            var folderId = await settingsService.ResolveFolderAsync(context, accessToken, timeout.Token);
            var deltaFolder = await google.FindChildFolderAsync(accessToken, folderId, WalDeltaRules.DriveFolderName, timeout.Token);
            if (deltaFolder is null && host.Files.Count == 0)
            {
                await RecordAsync(tenantId, started, complete: true, null, 0, state.WalDeltaTombstones);
                return WalDeltaRunResult.Done;
            }
            deltaFolder ??= await google.CreateChildFolderAsync(accessToken, folderId, WalDeltaRules.DriveFolderName, timeout.Token);
            var remote = (await google.ListAsync(accessToken, deltaFolder, timeout.Token)).ToList();
            var sent = new Dictionary<string, OffsiteBackupSettingsService.WalDeltaSent>(state.WalDeltaSent ?? [], StringComparer.Ordinal);

            foreach (var (name, path, sha256) in host.Files)
            {
                var same = remote.Where(item => item.Name == name).ToList();
                if (sent.TryGetValue(name, out var record) && same.Any(item => item.Size > 0 && item.Size == record.Size && string.Equals(item.Md5, record.Md5, StringComparison.OrdinalIgnoreCase)))
                {
                    onDrive++;
                    continue;
                }
                if (timeProvider.GetUtcNow() - started >= UploadBudget) { pending++; continue; }
                // Once one delta did not fit, the later ones wait too (the chain goes in order).
                if (held > 0)
                {
                    held++;
                    heldBytes += SizeOf(path);
                    continue;
                }
                FileStream stream;
                try { stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan); }
                // Removed by the host meanwhile (a newer base backup): nothing to send.
                catch (FileNotFoundException) { continue; }
                await using (stream)
                {
                    var (isAge, actualSha256, md5) = await HashAsync(stream, timeout.Token);
                    if (!isAge || !string.Equals(actualSha256, sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        refused++;
                        var problem = isAge ? $"{name}: sağlama toplamı SHA256SUMS ile tutmuyor; gönderilmedi." : $"{name}: age ile şifrelenmiş değil; gönderilmedi.";
                        problems.Add(problem);
                        logger.LogWarning("WAL delta {Name} not sent: {Problem}", name, isAge ? "checksum does not match SHA256SUMS" : "not age-encrypted");
                        continue;
                    }
                    // A same-named Drive copy with exactly these bytes (sent before its record was kept) counts as sent.
                    var stored = same.FirstOrDefault(item => item.Size == stream.Length && string.Equals(item.Md5, md5, StringComparison.OrdinalIgnoreCase));
                    if (stored is null)
                    {
                        // The nightly full copy comes first: a delta goes only while the free space left after it still holds
                        // the full copy's reserve (unlimited storage always has room). The figure is read once per turn and
                        // what this turn sent is counted against it.
                        quota ??= await google.GetStorageQuotaAsync(accessToken, timeout.Token);
                        if (quota.Free is { } free && free - bytes - stream.Length < reserve)
                        {
                            held++;
                            heldBytes += stream.Length;
                            continue;
                        }
                        stream.Position = 0;
                        using var fileTimeout = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                        fileTimeout.CancelAfter(FileLimit);
                        stored = await google.UploadAsync(accessToken, deltaFolder, name, (output, token) => stream.CopyToAsync(output, 1 << 16, token), fileTimeout.Token);
                        if (stored.Size != stream.Length || !string.Equals(stored.Md5, md5, StringComparison.OrdinalIgnoreCase))
                        {
                            // Not exactly the file: it goes, and the file is sent again next turn.
                            if (stored.Id.Length > 0) await google.DeleteAsync(accessToken, stored.Id, timeout.Token);
                            refused++;
                            problems.Add($"{name}: Drive'daki kopya gönderilen dosyayla tutmuyor; silindi, sonraki turda yeniden gönderilecek.");
                            continue;
                        }
                        uploaded++;
                        bytes += stored.Size;
                        remote.Add(stored);
                    }
                    // A same-named copy that was not this file (a broken earlier upload) goes once the good one is there.
                    foreach (var stale in same.Where(item => item.Id != stored.Id))
                    {
                        await google.DeleteAsync(accessToken, stale.Id, timeout.Token);
                        remote.Remove(stale);
                    }
                    var now = timeProvider.GetUtcNow();
                    sent[name] = new OffsiteBackupSettingsService.WalDeltaSent { Size = stored.Size, Md5 = md5, At = now };
                    await settingsService.MutateStateAsync(tenantId, value =>
                    {
                        (value.WalDeltaSent ??= new(StringComparer.Ordinal))[name] = sent[name];
                        return true;
                    }, CancellationToken.None);
                    onDrive++;
                }
            }

            if (held > 0)
            {
                var free = Math.Max(0, (quota?.Free ?? 0) - bytes);
                problems.Add(WalDeltaRules.SpaceHeldMessage(held, heldBytes, free, reserve));
                logger.LogWarning("WAL delta turn held {Held} delta(s) ({HeldBytes} bytes) back for Drive space: {Free} bytes free, the nightly full copy keeps {Reserve}",
                    held, heldBytes, free, reserve);
            }

            // Retention: deltas a newer base backup on Drive replaced.
            (_, state) = await settingsService.LoadAsync(tenantId, timeout.Token);
            var tombstones = WalDeltaRules.Tombstones(state.WalDeltaTombstones, remote.Select(item => item.Name), host.Names, timeProvider.GetUtcNow());
            var deletable = WalDeltaRules.Deletable(tombstones, sent, state.LastWalShippedAt, timeProvider.GetUtcNow());
            deleted += await DeleteReplacedAsync(accessToken, folderId, deletable, tombstones, remote, state, timeout.Token);
            var driveNames = remote.Select(item => item.Name).ToHashSet(StringComparer.Ordinal);
            await RecordAsync(tenantId, started, complete: problems.Count == 0 && pending == 0, problems.Count == 0 ? null : string.Join(" ", problems),
                remote.Count(item => WalDeltaRules.IsDeltaName(item.Name)), tombstones, keep: name => driveNames.Contains(name) || host.Names.Contains(name), quota, spaceHeld: held > 0);
            logger.LogInformation("WAL delta turn: {OnHost} on the host, {OnDrive} on Drive ({Uploaded} sent now, {Bytes} bytes), {Pending} waiting for the next turn, "
                + "{Held} held back for Drive space, {Refused} not sent, {Deleted} removed by retention",
                host.Files.Count, onDrive, uploaded, bytes, pending, held, refused, deleted);
            return problems.Count == 0 ? WalDeltaRunResult.Done : WalDeltaRunResult.Failed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The worker is stopping (a deploy): what was sent is recorded; the next start goes on.
            return WalDeltaRunResult.Interrupted;
        }
        catch (GoogleDriveException exception) when (exception.Authorization)
        {
            // The same mark the full set copy sets: every off-site copy stops (no turn tries in vain every 15 minutes) and the
            // panel asks the owner to reconnect (AttentionNoticeService) until he does.
            logger.LogError(exception, "WAL delta turn stopped: the Google authorization is no longer valid; nothing is sent until the owner reconnects");
            await settingsService.MarkAuthorizationInvalidAsync(tenantId, context.ConnectionId, exception.Message, CancellationToken.None);
            await RecordFailureAsync(tenantId, started, exception.Message);
            return WalDeltaRunResult.Failed;
        }
        catch (Exception exception) when (exception is GoogleDriveException or HttpRequestException or IOException or OperationCanceledException or UnauthorizedAccessException or InvalidOperationException)
        {
            var message = FailureMessage(exception);
            logger.LogWarning(exception, "WAL delta turn failed after {Uploaded} upload(s): {Message}; the next turn tries again", uploaded, message);
            await RecordFailureAsync(tenantId, started, message);
            return WalDeltaRunResult.Failed;
        }
    }

    // Retention: the deltas a newer base backup replaced go only while that base backup's copy is on Drive; returns how many
    // Drive files went.
    private async Task<int> DeleteReplacedAsync(string accessToken, string folderId, IReadOnlyList<string> deletable, Dictionary<string, DateTimeOffset> tombstones,
        List<DriveObject> remote, OffsiteBackupSettingsService.State state, CancellationToken cancellationToken)
    {
        var deleted = 0;
        if (deletable.Count > 0 && state.LastSet is { } lastSet
            && OffsiteBackupCopier.PresentCopy(await google.ListAsync(accessToken, folderId, cancellationToken), OffsiteBackupRules.ObjectName(lastSet), state) is not null)
        {
            foreach (var name in deletable)
            {
                foreach (var item in remote.Where(item => item.Name == name).ToList())
                {
                    await google.DeleteAsync(accessToken, item.Id, cancellationToken);
                    remote.Remove(item);
                    deleted++;
                }
                tombstones.Remove(name);
            }
        }
        return deleted;
    }

    // The status text of a failed turn.
    private static string FailureMessage(Exception exception) => exception switch
    {
        GoogleDriveException drive => drive.Message,
        OperationCanceledException => "Artık yüklemesi süresinde bitmedi; sonraki turda yeniden denenecek.",
        HttpRequestException => "Google'a ulaşılamadı.",
        _ => $"Artık gönderimi tamamlanamadı: {exception.Message}"
    };

    // After every turn while the copy is on (OffsiteWalDeltaWorkerService): Drive has not been up to date with the host for
    // StaleAfter, counted from the later of the last fully successful turn and watchingSince (this worker's start, so a copy
    // switched on again after a pause starts afresh). Stale: an Error log line when it starts and once per StaleRepeat, and
    // WalDeltaStaleSince/WalDeltaStaleCheckedAt for the panel's notice; back in time: one Information line and the marks go.
    // Nothing while the Drive backup is off or its authorization is invalid (that has its own notice).
    public async Task<bool> CheckFreshnessAsync(DateTimeOffset watchingSince, CancellationToken cancellationToken)
    {
        if (await settingsService.HostTenantAsync(cancellationToken) is not { } tenantId) return false;
        using var part = settingsService.Serve(tenantId);
        var (settings, state) = await settingsService.LoadAsync(tenantId, cancellationToken);
        if (settings?.Enabled != true || state.AuthInvalidAt is not null) return false;
        var now = timeProvider.GetUtcNow();
        var since = state.WalDeltaLastSuccessAt is { } success && success > watchingSince ? success : watchingSince;
        var stale = now - since > WalDeltaRules.StaleAfter;
        if (!stale)
        {
            if (state.WalDeltaStaleSince is null) return false;
            await settingsService.MutateStateAsync(tenantId, value => { value.WalDeltaStaleSince = null; value.WalDeltaStaleLoggedAt = null; value.WalDeltaStaleCheckedAt = null; return true; }, CancellationToken.None);
            logger.LogInformation("WAL deltas on Google Drive are up to date again (last full turn {LastSuccess:O})", state.WalDeltaLastSuccessAt);
            return false;
        }
        var log = state.WalDeltaStaleSince is null || state.WalDeltaStaleLoggedAt is not { } logged || now - logged >= WalDeltaRules.StaleRepeat;
        await settingsService.MutateStateAsync(tenantId, value =>
        {
            value.WalDeltaStaleSince ??= now;
            value.WalDeltaStaleCheckedAt = now;
            if (log) value.WalDeltaStaleLoggedAt = now;
            return true;
        }, CancellationToken.None);
        if (log)
            logger.LogError("WAL deltas on Google Drive are stale: no full turn since {Since:O} (over {Minutes} minutes); last error: {Error}",
                since, (int)WalDeltaRules.StaleAfter.TotalMinutes, state.WalDeltaLastError ?? "none (the host published nothing or the turn was skipped)");
        return true;
    }

    // A host file's size, 0 when the host removed it meanwhile.
    private static long SizeOf(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return 0; }
    }

    // SHA-256 and MD5 of the whole file in one read, and whether it starts with the age header.
    private static async Task<(bool IsAge, string Sha256, string Md5)> HashAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        var buffer = new byte[1 << 16];
        var header = new byte[AgeHeader.Length];
        var headerFilled = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (headerFilled < header.Length)
            {
                var take = Math.Min(read, header.Length - headerFilled);
                Array.Copy(buffer, 0, header, headerFilled, take);
                headerFilled += take;
            }
            sha.AppendData(buffer, 0, read);
            md5.AppendData(buffer, 0, read);
        }
        return (headerFilled == header.Length && header.AsSpan().SequenceEqual(AgeHeader), Convert.ToHexStringLower(sha.GetHashAndReset()), Convert.ToHexStringLower(md5.GetHashAndReset()));
    }

    // complete: every delta the host published is on Drive now (WalDeltaLastSuccessAt: Drive was up to date then). Files left
    // for the next turn by the time budget are no error, but the last success stays as it was.
    // quota: Drive's storage when this turn read it (it had something to send); spaceHeld: deltas waited for the full copy's
    // reserve (WalDeltaSpaceHeldSince, the panel's "Drive Alanı Yetmiyor" notice), cleared by a turn that held none back.
    private async Task RecordAsync(Guid tenantId, DateTimeOffset started, bool complete, string? problem, int onDrive, Dictionary<string, DateTimeOffset>? tombstones,
        Func<string, bool>? keep = null, DriveStorageQuota? quota = null, bool spaceHeld = false)
    {
        var now = timeProvider.GetUtcNow();
        await settingsService.MutateStateAsync(tenantId, state =>
        {
            state.WalDeltaLastRunAt = started;
            if (complete) state.WalDeltaLastSuccessAt = now;
            state.WalDeltaLastError = problem is null ? null : Clip(problem);
            state.WalDeltaOnDrive = onDrive;
            state.WalDeltaTombstones = tombstones is { Count: > 0 } ? tombstones : null;
            if (quota is not null) OffsiteBackupSettingsService.RecordDriveQuota(state, quota, now);
            state.WalDeltaSpaceHeldSince = spaceHeld ? state.WalDeltaSpaceHeldSince ?? now : null;
            if (keep is not null && state.WalDeltaSent is { } sentRecords)
            {
                foreach (var name in sentRecords.Keys.Where(name => !keep(name)).ToList()) sentRecords.Remove(name);
                if (sentRecords.Count == 0) state.WalDeltaSent = null;
            }
            return true;
        }, CancellationToken.None);
    }

    private async Task RecordFailureAsync(Guid tenantId, DateTimeOffset started, string message)
    {
        try
        {
            await settingsService.MutateStateAsync(tenantId, state =>
            {
                state.WalDeltaLastRunAt = started;
                state.WalDeltaLastError = Clip(message);
                return true;
            }, CancellationToken.None);
        }
        catch (Exception exception) when (exception is DbUpdateException or NpgsqlException or InvalidOperationException)
        {
            logger.LogWarning(exception, "WAL delta failure could not be recorded");
        }
    }

    private static string Clip(string value) => value.Length <= 500 ? value : value[..500];
}

// The worker's loop for the deltas: once a minute it looks whether a new turn (:10, :25, :40, :55) began and runs it under the
// off-site copy's PostgreSQL advisory lock (OFFSITE1): never at the same time as the full set copy, and with two workers only
// one of them sends. A held lock is waited for (LockWait, tried every two seconds) before the turn is skipped: a short hold
// (the other worker's turn ending) does not cost a turn, a full set copy still running does. Off unless
// OffsiteBackup:WalDelta:Enabled is true (compose: MARKETPLACEHUB_WAL_DELTA_DRIVE); off, it makes no call at all.
public sealed class OffsiteWalDeltaWorkerService(IServiceScopeFactory scopeFactory, IConfiguration configuration, TimeProvider timeProvider, ILogger<OffsiteWalDeltaWorkerService> logger) : BackgroundService
{
    public const string EnabledKey = "OffsiteBackup:WalDelta:Enabled";
    internal static readonly TimeSpan LockWait = TimeSpan.FromSeconds(30);

    // Only "true" switches it on; empty, missing or anything else is off (an empty value must not stop the worker host).
    internal static bool IsEnabled(IConfiguration configuration) =>
        bool.TryParse(configuration[EnabledKey], out var enabled) && enabled && configuration.GetValue("OffsiteBackup:Enabled", true);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!IsEnabled(configuration)) return;
        logger.LogInformation("WAL delta copy to Google Drive is on (turns at :10, :25, :40 and :55)");
        DateTimeOffset? lastTurn = null;
        var watchingSince = timeProvider.GetUtcNow();
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), timeProvider);
        do
        {
            var turn = WalDeltaRules.TurnOf(timeProvider.GetUtcNow());
            if (turn == lastTurn) continue;
            lastTurn = turn;
            try
            {
                var result = await TickAsync(scopeFactory, LockWait, stoppingToken);
                if (result is WalDeltaRunResult.Locked)
                    logger.LogInformation("WAL delta turn skipped: the off-site copy lock stayed held for {Seconds} s (the full set copy runs)", (int)LockWait.TotalSeconds);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            // Whatever else goes wrong is logged and tried again next turn: this loop never stops the worker host.
            catch (Exception exception)
            {
                logger.LogWarning(exception, "WAL delta turn failed; the next turn tries again");
            }
            // Whatever the turn did (skipped for the lock or a publication included): is Drive still up to date?
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<OffsiteWalDeltaCopier>().CheckFreshnessAsync(watchingSince, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "WAL delta freshness check failed; it runs again after the next turn");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    internal static async Task<WalDeltaRunResult> TickAsync(IServiceScopeFactory scopeFactory, TimeSpan lockWait, CancellationToken stoppingToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        // Closing the connection releases the lock.
        await using var held = await OffsiteBackupWorkerService.TryLockAsync(db.Database.GetConnectionString(), lockWait, stoppingToken);
        if (held is null) return WalDeltaRunResult.Locked;
        return await scope.ServiceProvider.GetRequiredService<OffsiteWalDeltaCopier>().RunAsync(stoppingToken);
    }
}
