using System.Globalization;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Alerts;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace MarketplaceHub.Infrastructure.Backups;

public enum OffsiteBackupRunResult { NotConfigured, NotDue, Uploaded, AlreadyPresent, Failed, AuthorizationInvalid, Interrupted, WaitingForSet }

// One off-site copy: the newest verified backup set, age-encrypted to the owner's public key while it streams, uploaded to
// the owner's Drive folder, then Drive retention. Never uploads a set whose checksums do not match; deletes only the app's
// own "<set>.tar.age" copies (drive.file cannot reach anything else). Outcomes go to the state row the panel shows; an
// invalid Google authorization stops the copy until the owner reconnects. The owner gets one alert e-mail when the copy
// stops (at once for an invalid authorization, after AlertAfterFailures failed runs otherwise) and one when it works again.
public sealed class OffsiteBackupCopier(
    OffsiteBackupSettingsService settingsService,
    IGoogleDriveApi google,
    IBackupEncryptor encryptor,
    IBackupSetSource sets,
    IPanelNotificationService notifications,
    AlertEmailSettingsService alertSettings,
    IAlertEmailSender alertSender,
    TimeProvider timeProvider,
    ILogger<OffsiteBackupCopier> logger)
{
    public static readonly TimeSpan RunTimeout = TimeSpan.FromHours(2);
    // The slot whose wait for tonight's set was logged (the copier is made anew every minute: one line per night, not sixty).
    private static long waitLoggedSlot;

    public async Task<OffsiteBackupRunResult> RunIfDueAsync(CancellationToken cancellationToken)
    {
        var (notRun, context) = await CheckDueAsync(cancellationToken);
        return notRun ?? await RunAsync(context!, cancellationToken);
    }

    // Whether a copy is due now: NotRun is null when it is (Context is then the run's), else why nothing runs. It only reads,
    // so the worker asks it without the off-site lock and asks again once it holds the lock (RunIfDueAsync).
    public async Task<(OffsiteBackupRunResult? NotRun, OffsiteBackupRunContext? Context)> CheckDueAsync(CancellationToken cancellationToken)
    {
        if (await settingsService.HostTenantAsync(cancellationToken) is not { } tenantId) return (OffsiteBackupRunResult.NotConfigured, null);
        using var part = settingsService.Serve(tenantId);
        var (settings, state) = await settingsService.LoadAsync(tenantId, cancellationToken);
        var (context, _) = settingsService.RunContext(tenantId, settings, state);
        var now = timeProvider.GetUtcNow();
        var next = OffsiteBackupRules.NextRunAt(new OffsiteBackupScheduleState(settings?.Enabled == true, context is not null, state.AuthInvalidAt is not null,
            state.LastAttemptAt, state.ConsecutiveFailures, state.RequestedAt, state.RunningSince), now);
        if (context is null || next is null) return (OffsiteBackupRunResult.NotConfigured, null);
        if (next > now) return (OffsiteBackupRunResult.NotDue, null);
        // The midnight copy carries that evening's set: while the 20:30 UTC backup is still being written (or late) the
        // scheduled run waits for it, checked again every minute, for at most FreshSetWait. Şimdi Gönder never waits.
        var requested = state.RequestedAt is { } at && (state.LastAttemptAt is null || at > state.LastAttemptAt);
        if (!requested && OffsiteBackupRules.AwaitsTonightsSet(now, sets.NewestVerifiedSetTime()))
        {
            var slot = OffsiteBackupRules.LastSlotAtOrBefore(now);
            if (Interlocked.Exchange(ref waitLoggedSlot, slot.UtcTicks) != slot.UtcTicks)
                logger.LogInformation("Off-site backup waits for tonight's backup set (started at or after {Time} UTC), at most until {Until:HH:mm} UTC",
                    OffsiteBackupRules.EveningBackupTime, slot + OffsiteBackupRules.FreshSetWait);
            return (OffsiteBackupRunResult.WaitingForSet, null);
        }
        return (null, context);
    }

    public async Task<OffsiteBackupRunResult> RunAsync(OffsiteBackupRunContext context, CancellationToken cancellationToken)
    {
        var tenantId = context.TenantId;
        using var part = settingsService.Serve(tenantId);
        var started = timeProvider.GetUtcNow();
        DateTimeOffset? previousAttempt = null;
        await settingsService.MutateStateAsync(tenantId, state =>
        {
            previousAttempt = state.LastAttemptAt;
            state.LastAttemptAt = started;
            state.RunningSince = started;
            return true;
        }, cancellationToken);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RunTimeout);
        try
        {
            var accessToken = await google.RefreshAccessTokenAsync(context.Client, context.RefreshToken, timeout.Token);
            var folderId = await settingsService.ResolveFolderAsync(context, accessToken, timeout.Token, fullCopy: true);
            var remote = (await google.ListAsync(accessToken, folderId, timeout.Token)).ToList();
            var (set, notes) = await sets.OpenNewestVerifiedAsync(timeout.Token);
            if (set is null)
                throw new GoogleDriveException("BACKUP_SET_MISSING", $"Sunucuda doğrulanmış yedek seti bulunamadı{(notes.Count > 0 ? ": " + string.Join(" ", notes.Take(3)) : ".")}");
            await using (set)
            {
                foreach (var note in notes) logger.LogWarning("Off-site backup left something out: {Note}", note);
                var objectName = OffsiteBackupRules.ObjectName(set.Name);
                var result = OffsiteBackupRunResult.AlreadyPresent;
                // A copy of this set counts as present only when it is the one this app sent last, byte count and MD5
                // alike (age encryption differs on every run, so only the recorded copy can be checked).
                var (_, state) = await settingsService.LoadAsync(tenantId, timeout.Token);
                var extras = set.ExtrasFingerprint;
                var present = PresentCopy(remote, objectName, state, extras, context.AgeRecipient);
                var otherKeyCopy = state.OtherKeyCopyId;
                long size;
                string? md5;
                if (present is not null)
                {
                    (size, md5) = (present.Size, present.Md5);
                }
                else
                {
                    // The good copy of this set under the key used before is kept beside the new one: only that key opens it, and
                    // the new key may be a wrong one.
                    otherKeyCopy = (KeyChanged(state, context.AgeRecipient) ? PresentCopy(remote, objectName, state)?.Id : null) ?? otherKeyCopy;
                    var stale = remote.Where(item => item.Name == objectName && item.Id != otherKeyCopy).ToList();
                    var uploaded = await google.UploadAsync(accessToken, folderId, objectName,
                        (output, token) => encryptor.EncryptAsync(context.AgeRecipient, (plain, inner) => set.WriteTarAsync(plain, inner), output, token), timeout.Token);
                    if (uploaded.Size <= 0) throw new GoogleDriveException("DRIVE_UPLOAD_EMPTY", "Drive'a yüklenen kopya boş görünüyor.");
                    (size, md5) = (uploaded.Size, uploaded.Md5);
                    // A same-named copy that could not be checked (a broken or older upload) goes once the new one is there.
                    foreach (var item in stale.Where(item => item.Id != uploaded.Id))
                    {
                        await google.DeleteAsync(accessToken, item.Id, timeout.Token);
                        remote.Remove(item);
                    }
                    remote.Add(uploaded);
                    result = OffsiteBackupRunResult.Uploaded;
                    logger.LogInformation("Off-site backup {Set} uploaded to Google Drive ({Bytes} bytes, age-encrypted, from {PlainBytes} plain bytes; parts: {Parts}; extras: {Extras})",
                        set.Name, size, set.PlainBytes, PartSizes(set),
                        string.Join(", ",
                            set.Files.Select(file => file.Name)
                                .Where(file => file.StartsWith("extra/", StringComparison.Ordinal))) is { Length: > 0 } extraNames
                        ? extraNames : "none");
                }

                // Retention only after this run's copy is safely there.
                var deleted = 0;
                foreach (var name in OffsiteBackupRules.SelectForDeletion(remote.Select(item => item.Name), timeProvider.GetUtcNow(), context.KeepDays, context.KeepMonths))
                {
                    foreach (var item in remote.Where(item => item.Name == name).ToList())
                    {
                        await google.DeleteAsync(accessToken, item.Id, timeout.Token);
                        remote.Remove(item);
                        deleted++;
                    }
                }
                if (deleted > 0) logger.LogInformation("Off-site backup retention removed {Count} old copies from Google Drive", deleted);

                var copies = remote.Count(item => OffsiteBackupRules.TryParseObjectName(item.Name, out _, out _));
                // The set (the database) is on Drive: that is recorded first, so nothing the pictures do afterwards can make
                // the set's copy count as failed (and be sent again).
                await SucceededAsync(context, set.Name, size, md5, copies, extras, (present is null ? context.AgeRecipient : state.LastRecipient, otherKeyCopy), WalShippedAt(set), PartBytes(set));
                try
                {
                    await SyncMediaAsync(context, accessToken, folderId, remote, set, timeout.Token);
                }
                catch (Exception exception) when (exception is not OperationCanceledException && exception is not GoogleDriveException { Authorization: true })
                {
                    logger.LogWarning(exception, "Off-site backup of the archived pictures failed; the set's copy stands, the next run goes on");
                    await RecordMediaErrorAsync(context.TenantId, MediaFailure(exception));
                }
                await RecordDriveQuotaAsync(context.TenantId, accessToken, timeout.Token);
                return result;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The worker is stopping (a deploy): the run did not happen, so it is due again at the next start.
            await settingsService.MutateStateAsync(tenantId, state =>
            {
                state.LastAttemptAt = previousAttempt;
                state.RunningSince = null;
                return true;
            }, CancellationToken.None);
            return OffsiteBackupRunResult.Interrupted;
        }
        catch (GoogleDriveException exception) when (exception.Authorization)
        {
            var first = await settingsService.MarkAuthorizationInvalidAsync(tenantId, context.ConnectionId, exception.Message, CancellationToken.None);
            await FailedAsync(context, exception.Message, alertNow: first);
            return OffsiteBackupRunResult.AuthorizationInvalid;
        }
        catch (Exception exception) when (exception is GoogleDriveException or HttpRequestException or IOException or OperationCanceledException or UnauthorizedAccessException or InvalidOperationException)
        {
            var message = exception switch
            {
                GoogleDriveException drive => drive.Message,
                OperationCanceledException => "Gönderim iki saatte bitmedi ve durduruldu.",
                HttpRequestException => "Google'a ulaşılamadı.",
                _ => $"Gönderim tamamlanamadı: {exception.Message}"
            };
            logger.LogWarning(exception, "Off-site backup copy failed: {Message}", message);
            await FailedAsync(context, message, alertNow: false);
            return OffsiteBackupRunResult.Failed;
        }
        catch (Exception exception)
        {
            // Anything unforeseen still ends the run as a failure the panel shows and the alert counts; RunningSince is
            // never left behind.
            logger.LogError(exception, "Off-site backup copy failed unexpectedly");
            await FailedAsync(context, $"Gönderim beklenmeyen bir hatayla durdu ({exception.GetType().Name}).", alertNow: false);
            return OffsiteBackupRunResult.Failed;
        }
    }

    // At most this long per run for the pictures: the first full upload (~1.2 GB) takes several runs; each run goes on where
    // the last stopped, and the set copy (the database) is never held back by it.
    public static readonly TimeSpan MediaBudget = TimeSpan.FromMinutes(45);

    // The picture archive's objects (OffsiteMediaArchive): each picture the set lists that Drive does not hold is encrypted
    // and sent once; objects no set copy on Drive can list any more go. A failure here never fails the set's copy: it is
    // logged and kept in the state (mediaLastError), and the next run tries again. An invalid Google authorization still ends
    // the run as such.
    private static string MediaFailure(Exception exception) => exception switch
    {
        GoogleDriveException drive => drive.Message,
        HttpRequestException => "Google'a ulaşılamadı.",
        OperationCanceledException => "Süre yetmedi; kalanlar sonraki gönderimde gider.",
        _ => exception.Message
    };

    private async Task RecordMediaErrorAsync(Guid tenantId, string? message)
    {
        try
        {
            var now = timeProvider.GetUtcNow();
            await settingsService.MutateStateAsync(tenantId, state =>
            {
                state.MediaLastRunAt = now;
                state.MediaLastError = message is { Length: > 300 } ? message[..300] : message;
                return true;
            }, CancellationToken.None);
        }
        catch (Exception exception) when (DatabaseFaults.IsStoreFault(exception))
        {
            logger.LogWarning(exception, "Off-site picture archive error could not be recorded");
        }
    }

    // The pictures live in their own subfolder of the backup folder, so the set copies are always listed apart and pictures
    // can never crowd them out of a listing.
    public const string MediaFolderName = "media-archive";

    private async Task SyncMediaAsync(OffsiteBackupRunContext context, string accessToken, string folderId, List<DriveObject> remote, VerifiedBackupSet set, CancellationToken cancellationToken)
    {
        if (set.Files.FirstOrDefault(file => file.Name == BackupSetDirectory.MediaManifestFile).Stream is not { } manifestStream || sets.MediaStoreRoot is not { } storeRoot) return;
        manifestStream.Position = 0;
        var manifestLines = new List<string>();
        using (var manifestReader = new StreamReader(manifestStream, leaveOpen: true))
            while (await manifestReader.ReadLineAsync(cancellationToken) is { } line) manifestLines.Add(line);
        // The archive switched off (or empty) and nothing on Drive waiting to be removed: no Drive call at all, and no
        // subfolder is created in the owner's Drive.
        if (OffsiteMediaArchive.ParseManifest(manifestLines).Count == 0)
        {
            var (_, current) = await settingsService.LoadAsync(context.TenantId, cancellationToken);
            if (current.MediaTombstones is not { Count: > 0 } && current.MediaOnDrive is not > 0)
            {
                // No picture to send any more: an old failure is not left on the settings page.
                if (current.MediaLastError is not null) await RecordMediaErrorAsync(context.TenantId, null);
                return;
            }
        }
        var mediaFolderId = await google.FindChildFolderAsync(accessToken, folderId, MediaFolderName, cancellationToken)
            ?? await google.CreateChildFolderAsync(accessToken, folderId, MediaFolderName, cancellationToken);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(MediaBudget);
        int listed = 0, onDrive = 0, uploaded = 0, refused = 0, pending = 0;
        string? error = null;
        Dictionary<string, DateTimeOffset>? tombstones = null;
        try
        {
            var entries = OffsiteMediaArchive.ParseManifest(manifestLines);
            listed = entries.Count;
            var remoteMedia = (await google.ListAsync(accessToken, mediaFolderId, cancellationToken)).Where(item => OffsiteMediaArchive.TryParseObjectName(item.Name, out _)).ToList();
            var listedNames = entries.Select(entry => OffsiteMediaArchive.ObjectName(entry.Path)).ToHashSet(StringComparer.Ordinal);
            foreach (var entry in entries)
            {
                var name = OffsiteMediaArchive.ObjectName(entry.Path);
                var same = remoteMedia.Where(item => item.Name == name).ToList();
                if (same.Any(item => OffsiteMediaArchive.IsWholeEncryption(item.Size, entry.Size))) { onDrive++; continue; }
                if (budget.IsCancellationRequested) { pending++; continue; }
                var file = Path.Combine(storeRoot, entry.Path);
                // Never send a damaged store copy: the bytes must be the ones the name's hash says.
                if (!await OffsiteMediaArchive.MatchesAsync(file, entry.Size, entry.Sha256, budget.Token))
                {
                    refused++;
                    logger.LogWarning("Off-site backup did not send archived picture {Path}: the store copy is missing or does not match its hash", entry.Path);
                    continue;
                }
                DriveObject sent;
                try
                {
                    sent = await google.UploadAsync(accessToken, mediaFolderId, name, async (output, token) =>
                    {
                        await using var plain = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);
                        await encryptor.EncryptAsync(context.AgeRecipient, (input, inner) => plain.CopyToAsync(input, inner), output, token);
                    }, budget.Token);
                }
                catch (OperationCanceledException) when (budget.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    pending++;
                    continue;
                }
                if (!OffsiteMediaArchive.IsWholeEncryption(sent.Size, entry.Size))
                {
                    // Not a whole encryption: it goes again, so a broken object is never taken for a copy.
                    await google.DeleteAsync(accessToken, sent.Id, cancellationToken);
                    refused++;
                    logger.LogWarning("Off-site backup removed a broken upload of {Path} ({Size} bytes on Drive)", entry.Path, sent.Size);
                    continue;
                }
                // A same-named object that was not a whole copy goes once the good one is there.
                foreach (var stale in same)
                {
                    await google.DeleteAsync(accessToken, stale.Id, cancellationToken);
                    remoteMedia.Remove(stale);
                }
                remoteMedia.Add(sent);
                uploaded++;
                onDrive++;
            }

            // Objects the newest set no longer lists go once every set copy on Drive that could list them is gone.
            OffsiteBackupRules.TryParseSetTime(set.Name, out var setTime);
            var (_, state) = await settingsService.LoadAsync(context.TenantId, cancellationToken);
            tombstones = OffsiteMediaArchive.Tombstones(state.MediaTombstones, remoteMedia.Select(item => item.Name), listedNames, setTime);
            var setTimes = remote.Select(item => OffsiteBackupRules.TryParseObjectName(item.Name, out _, out var time) ? time : (DateTimeOffset?)null).Where(time => time is not null).ToList();
            var oldest = setTimes.Count == 0 ? null : setTimes.Min();
            foreach (var name in OffsiteMediaArchive.Deletable(tombstones, oldest))
            {
                foreach (var item in remoteMedia.Where(item => item.Name == name).ToList())
                {
                    await google.DeleteAsync(accessToken, item.Id, cancellationToken);
                }
                tombstones.Remove(name);
            }
        }
        catch (GoogleDriveException exception) when (exception.Authorization) { throw; }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is GoogleDriveException or HttpRequestException or IOException or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException)
        {
            error = MediaFailure(exception);
            if (error.Length > 300) error = error[..300];
            logger.LogWarning(exception, "Off-site backup of the archived pictures stopped; the next run goes on");
        }
        pending += Math.Max(0, listed - onDrive - refused - pending);
        logger.LogInformation("Off-site picture archive: {Listed} listed in set {Set}, {OnDrive} on Drive ({Uploaded} sent now), {Pending} still to send, {Refused} not sent (store copy damaged or broken upload){Error}",
            listed, set.Name, onDrive, uploaded, pending, refused, error is null ? "" : $"; stopped: {error}");
        var now = timeProvider.GetUtcNow();
        await settingsService.MutateStateAsync(context.TenantId, state =>
        {
            state.MediaListed = listed;
            state.MediaOnDrive = onDrive;
            state.MediaPending = pending;
            state.MediaRefused = refused;
            state.MediaLastRunAt = now;
            state.MediaLastError = error;
            if (tombstones is not null) state.MediaTombstones = tombstones.Count == 0 ? null : tombstones;
            return true;
        }, CancellationToken.None);
    }

    // The same-named Drive copy that is the one recorded as sent last (name, set, size and MD5 agree), or null. It is not
    // present either when the host's extras or the owner's age key changed since it was sent (a state from before those were
    // recorded keeps its copy).
    internal static DriveObject? PresentCopy(IEnumerable<DriveObject> remote, string objectName, OffsiteBackupSettingsService.State state, string? extras = null, string? recipient = null) =>
        state.LastMd5 is not { Length: > 0 } md5 || state.LastSet is null || OffsiteBackupRules.ObjectName(state.LastSet) != objectName
        || KeyChanged(state, recipient)
        || extras is not null && state.LastExtras is { } sentExtras && !string.Equals(sentExtras, extras, StringComparison.Ordinal)
            ? null
            : remote.FirstOrDefault(item => item.Name == objectName && item.Size > 0 && item.Size == state.LastSize && string.Equals(item.Md5, md5, StringComparison.OrdinalIgnoreCase));

    private static bool KeyChanged(OffsiteBackupSettingsService.State state, string? recipient) =>
        recipient is not null && state.LastRecipient is { } sentTo && !string.Equals(sentTo, recipient, StringComparison.Ordinal);

    // The write time of the WAL archive part the set carries (wal-archive.sh ship copies it into place after it encrypted the
    // archive, while it holds the WAL lock), or null without one.
    // Plain bytes per file of the set, so a growing set can be traced to its part (the WAL archive extra, the dump, the files).
    internal static IReadOnlyDictionary<string, long> PartBytes(VerifiedBackupSet set) =>
        set.Files.GroupBy(file => file.Name, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Sum(file => file.Stream.Length), StringComparer.Ordinal);

    internal static string PartSizes(VerifiedBackupSet set) =>
        string.Join(", ", PartBytes(set).OrderByDescending(part => part.Value).Select(part => $"{part.Key}={part.Value}"));

    internal static DateTimeOffset? WalShippedAt(VerifiedBackupSet set) =>
        set.Files.FirstOrDefault(file => file.Name.StartsWith("extra/wal/", StringComparison.Ordinal)).Stream is { } stream
            ? new DateTimeOffset(File.GetLastWriteTimeUtc(stream.Name), TimeSpan.Zero)
            : null;

    // What the WAL delta retention may key on (WalDeltaRules.Deletable): the archive's write time, unless it is older than one
    // recorded before or lies in the future (the host clock was set back or forward): then none, and no delta goes until a
    // set copy carries an archive written after every earlier one.
    internal static (DateTimeOffset? ShippedAt, DateTimeOffset? HighWater) ShippedAtToRecord(DateTimeOffset? shippedAt, DateTimeOffset? highWater, DateTimeOffset now) =>
        shippedAt is not { } shipped ? (null, highWater)
        : shipped > now ? (null, highWater)
        : highWater is { } high && shipped < high ? (null, high)
        : (shipped, shipped);

    // Drive's storage after the copy, its retention and the pictures (the figure the panel's notice and the health watch judge:
    // is there room for tomorrow's copy?). A read that fails never fails the copy; it is only logged.
    private async Task RecordDriveQuotaAsync(Guid tenantId, string accessToken, CancellationToken cancellationToken)
    {
        try
        {
            var quota = await google.GetStorageQuotaAsync(accessToken, cancellationToken);
            var now = timeProvider.GetUtcNow();
            await settingsService.MutateStateAsync(tenantId, state =>
            {
                OffsiteBackupSettingsService.RecordDriveQuota(state, quota, now);
                return true;
            }, CancellationToken.None);
            logger.LogInformation("Google Drive storage: {Usage} bytes used of {Limit} ({InDrive} in Drive, {InTrash} in its trash)",
                quota.Usage, quota.Limit?.ToString(CultureInfo.InvariantCulture) ?? "unlimited", quota.UsageInDrive, quota.UsageInDriveTrash);
        }
        catch (Exception exception) when (exception is GoogleDriveException or HttpRequestException or InvalidOperationException or DbUpdateException or NpgsqlException
            || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Google Drive storage could not be read after the copy; the copy stands");
        }
    }

    private async Task SucceededAsync(OffsiteBackupRunContext context, string setName, long size, string? md5, int copies, string extras,
        (string? Recipient, string? OtherKeyCopy) key, DateTimeOffset? walShippedAt, IReadOnlyDictionary<string, long> parts)
    {
        var now = timeProvider.GetUtcNow();
        DateTimeOffset? alertSent = null;
        await settingsService.MutateStateAsync(context.TenantId, state =>
        {
            alertSent = state.AlertSentAt;
            (state.LastWalShippedAt, state.WalShippedHighWater) = ShippedAtToRecord(walShippedAt, state.WalShippedHighWater, now);
            state.LastSuccessAt = now;
            state.LastSet = setName;
            state.LastSize = size;
            OffsiteBackupSettingsService.RecordSetSize(state, setName, size, parts, now);
            state.LastMd5 = md5;
            state.LastExtras = extras;
            (state.LastRecipient, state.OtherKeyCopyId) = key;
            state.LastError = null;
            state.LastErrorAt = null;
            state.ConsecutiveFailures = 0;
            state.FailingSince = null;
            state.RunningSince = null;
            state.AlertSentAt = null;
            state.RemoteCopies = copies;
            return true;
        }, CancellationToken.None);
        if (alertSent is null) return;
        const string message = "Google Drive yedeği yeniden çalışıyor: en yeni yedek seti Drive'a gönderildi.";
        await NotifyAsync(context.TenantId, $"offsite-backup:recovered:{now:yyyyMMddHHmmss}", PanelNotificationSeverities.Success, "Google Drive Yedeği Düzeldi", $"{message} Set {setName}.");
        await EmailAsync(context.TenantId, $"Ravencia: {message} (set {setName})");
    }

    private async Task FailedAsync(OffsiteBackupRunContext context, string message, bool alertNow)
    {
        var now = timeProvider.GetUtcNow();
        var sendAlert = false;
        DateTimeOffset failingSince = now;
        await settingsService.MutateStateAsync(context.TenantId, state =>
        {
            state.LastError = message.Length <= 500 ? message : message[..500];
            state.LastErrorAt = now;
            state.ConsecutiveFailures++;
            state.FailingSince ??= now;
            state.RunningSince = null;
            failingSince = state.FailingSince.Value;
            if (state.AlertSentAt is null && (alertNow || state.ConsecutiveFailures >= OffsiteBackupRules.AlertAfterFailures))
            {
                state.AlertSentAt = now;
                sendAlert = true;
            }
            return true;
        }, CancellationToken.None);
        if (!sendAlert) return;
        // The same key the bell gives the background notice (AttentionNoticeService), so the center keeps one row.
        await NotifyAsync(context.TenantId, AttentionNoticePolicy.OffsiteBackupClientKey(failingSince), PanelNotificationSeverities.Error, AttentionNoticePolicy.OffsiteBackupTitle, $"Google Drive yedeği gönderilemiyor: {message}");
        await EmailAsync(context.TenantId, OffsiteBackupFailureMail.Text(message));
    }

    private async Task NotifyAsync(Guid tenantId, string key, string severity, string title, string message)
    {
        try
        {
            await notifications.SaveAsync(tenantId, Guid.Empty, [new PanelNotificationInput(key, severity, PanelNotificationCategories.Attention, title, message,
                Href: AttentionNoticePolicy.OffsiteBackupHref, ActionLabel: "Ayarlara Git", Shared: true)], CancellationToken.None);
        }
        catch (Exception exception) when (exception is DbUpdateException or NpgsqlException or InvalidOperationException)
        {
            logger.LogWarning(exception, "Off-site backup notification could not be saved");
        }
    }

    private async Task EmailAsync(Guid tenantId, string message)
    {
        try
        {
            if (await alertSettings.LoadCredentialsAsync(tenantId, CancellationToken.None) is not { } credentials)
            {
                logger.LogWarning("Off-site backup alert not e-mailed: Alarm Bildirimleri has no sender saved");
                return;
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await alertSender.SendAsync(credentials, message, timeout.Token);
        }
        catch (Exception exception) when (exception is AlertEmailException or IOException or OperationCanceledException or System.Net.Sockets.SocketException or System.Security.Authentication.AuthenticationException or System.Security.Cryptography.CryptographicException)
        {
            logger.LogWarning(exception, "Off-site backup alert e-mail could not be sent");
        }
    }
}

// The worker's loop: once a minute it asks whether a copy is due (the daily 21:00 UTC slot, a retry, or Şimdi Gönder), without
// any lock; only a due copy takes the PostgreSQL advisory lock OFFSITE1 and asks again under it (another worker may have just
// copied), so two workers (an overlapping deploy) never copy at once. A tick with nothing due never holds the lock: the WAL
// delta turn takes the same lock, and a routine check must not make it skip.
public sealed class OffsiteBackupWorkerService(IServiceScopeFactory scopeFactory, IConfiguration configuration, ILogger<OffsiteBackupWorkerService> logger) : BackgroundService
{
    // pg_try_advisory_lock key: "OFFSITE1" as ASCII. The WAL delta copier takes the same lock (OffsiteWalDeltaWorkerService).
    internal const long LockKey = 0x4F46465349544531;
    private static readonly TimeSpan LockRetryPause = TimeSpan.FromSeconds(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!configuration.GetValue("OffsiteBackup:Enabled", true)) return;
        try { await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("OffsiteBackup:StartDelaySeconds", 60), 0, 3600)), stoppingToken); }
        catch (OperationCanceledException) { return; }
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                var result = await TickAsync(scopeFactory, stoppingToken);
                if (result is not (null or OffsiteBackupRunResult.NotDue or OffsiteBackupRunResult.NotConfigured or OffsiteBackupRunResult.WaitingForSet))
                    logger.LogInformation("Off-site backup run finished: {Result}", result);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            // Whatever else goes wrong is logged and tried again: this loop never stops the worker host.
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Off-site backup check failed; it is tried again in a minute");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    // One tick. Null when a due copy found the lock held (a WAL delta turn or another worker): the next minute asks again.
    internal static async Task<OffsiteBackupRunResult?> TickAsync(IServiceScopeFactory scopeFactory, CancellationToken stoppingToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var copier = scope.ServiceProvider.GetRequiredService<OffsiteBackupCopier>();
        if ((await copier.CheckDueAsync(stoppingToken)).NotRun is { } notRun) return notRun;
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        // Closing the connection releases the lock.
        await using var held = await TryLockAsync(db.Database.GetConnectionString(), TimeSpan.Zero, stoppingToken);
        if (held is null) return null;
        // Asked again under the lock: a copy another worker finished meanwhile is not due any more.
        return await copier.RunIfDueAsync(stoppingToken);
    }

    // Takes OFFSITE1 on a connection of its own, trying again every two seconds for at most `wait`; the returned open connection
    // holds the lock until it is disposed. Null when the lock stayed held by someone else. Not from the pool (Pooling=false, as
    // SchedulerLeadership): a pooled connection keeps its session, and with it the lock, until the pool hands it out again.
    internal static async Task<NpgsqlConnection?> TryLockAsync(string? connectionString, TimeSpan wait, CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false, ApplicationName = "marketplacehub-offsite-lock" }.ConnectionString);
        // Handed over only when the lock is taken; every other way out (lock still held, cancellation, a failure) closes it here.
        var handedOver = false;
        try
        {
            await connection.OpenAsync(cancellationToken);
            var deadline = DateTimeOffset.UtcNow + wait;
            await using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock(@key)", connection);
            command.Parameters.AddWithValue("key", LockKey);
            while (await command.ExecuteScalarAsync(cancellationToken) is not true)
            {
                var left = deadline - DateTimeOffset.UtcNow;
                if (left <= TimeSpan.Zero) return null;
                await Task.Delay(left < LockRetryPause ? left : LockRetryPause, cancellationToken);
            }
            handedOver = true;
            return connection;
        }
        finally
        {
            if (!handedOver) await connection.DisposeAsync();
        }
    }
}
