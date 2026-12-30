using System.Globalization;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The notification center's background notices (AttentionNoticeView), read from the state itself on every call:
// product cards whose approval check ran out of time and a stopped Google Drive copy. Nothing is written;
// a notice disappears as soon as its cause does.
public sealed class AttentionNoticeService(AppDbContext db) : IAttentionNoticeService
{
    private const int MaxItemsPerNotice = 50;

    public async Task<IReadOnlyList<AttentionNoticeView>> ListAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var connections = await db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && (x.Status == "ACTIVE" || x.Status == "VERIFIED"))
            .Select(x => new { x.Id, x.PlatformCode, x.DisplayName })
            .ToListAsync(cancellationToken);
        if (connections.Count == 0) return await WithOffsiteBackupAsync(tenantId, [], cancellationToken);
        var byId = connections.ToDictionary(x => x.Id);
        var connectionIds = connections.Select(x => x.Id).ToArray();
        var notices = new List<AttentionNoticeView>();

        // A read failing run after run is a problem record now (SYNC_FAILING, plan 2 Dec 2026 stage 5): it rings once through the
        // issue alerts (OperationalIssueAlerts) and is listed in İşlem Takibi › Sorunlar, so it is no longer a notice here.
        var expired = await db.ChannelListingProfiles.AsNoTracking()
            .Where(x => x.TenantId == tenantId && connectionIds.Contains(x.ConnectionId)
                && x.ActualStatus == "MANUAL_REVIEW" && x.LastRejectionCode == AttentionNoticePolicy.ApprovalDeadlineExpiredCode)
            .Select(x => new { x.Id, x.ConnectionId, x.ProductId })
            .ToListAsync(cancellationToken);
        if (expired.Count > 0)
        {
            var profileIds = expired.Select(x => x.Id).ToArray();
            var productIds = expired.Select(x => x.ProductId).Distinct().ToArray();
            var titles = await EffectiveCatalog.Products(db)
                .Where(x => x.TenantId == tenantId && productIds.Contains(x.Id))
                .Select(x => new { x.Id, x.Title })
                .ToDictionaryAsync(x => x.Id, x => x.Title, cancellationToken);
            var barcodes = (await db.ChannelListingVariants.AsNoTracking()
                    .Where(x => x.TenantId == tenantId && profileIds.Contains(x.ProfileId))
                    .Select(x => new { x.ProfileId, x.ExternalBarcode, x.ExternalSku })
                    .ToListAsync(cancellationToken))
                .GroupBy(x => x.ProfileId)
                .ToDictionary(group => group.Key, group => (IReadOnlyList<string>)group
                    .Select(x => (x.ExternalBarcode ?? x.ExternalSku)?.Trim())
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Select(x => x!)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Order(StringComparer.Ordinal)
                    .ToList());
            var expiredConnectionIds = expired.Select(x => x.ConnectionId).Distinct().ToArray();
            var checks = (await db.IntegrationJobs.AsNoTracking()
                    .Where(x => x.TenantId == tenantId && x.ConnectionId != null && expiredConnectionIds.Contains(x.ConnectionId.Value)
                        && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile && x.Status == JobStatus.ManualReview
                        && x.LastErrorCode == AttentionNoticePolicy.ApprovalDeadlineExpiredCode)
                    .Select(x => new { ConnectionId = x.ConnectionId!.Value, x.CompletedAt })
                    .ToListAsync(cancellationToken))
                .GroupBy(x => x.ConnectionId)
                .ToDictionary(group => group.Key, group => (Count: group.Count(), Last: group.Max(x => x.CompletedAt)));
            foreach (var group in expired.GroupBy(x => x.ConnectionId).OrderBy(x => x.Key))
            {
                var connection = byId[group.Key];
                var marketplace = AttentionNoticePolicy.PlatformName(connection.PlatformCode);
                var items = group
                    .Select(x => new AttentionNoticeItemView(x.ProductId, titles.GetValueOrDefault(x.ProductId) ?? "Ürün", barcodes.GetValueOrDefault(x.Id) ?? []))
                    .OrderBy(x => x.Label, StringComparer.Create(CultureInfo.GetCultureInfo("tr-TR"), true))
                    .Take(MaxItemsPerNotice)
                    .ToList();
                var check = checks.GetValueOrDefault(group.Key);
                notices.Add(new AttentionNoticeView(
                    $"approval-expired:{group.Key:N}",
                    // A card that joins or leaves the list raises the notice again.
                    string.Join(',', group.Select(x => x.Id.ToString("N")).Order(StringComparer.Ordinal)),
                    AttentionNoticePolicy.ApprovalDeadlineExpiredCode,
                    AttentionNoticePolicy.ExpiredTitle(marketplace),
                    AttentionNoticePolicy.ExpiredMessage(marketplace, group.Count()),
                    group.Key,
                    connection.PlatformCode,
                    connection.DisplayName,
                    "PRODUCT_APPROVAL",
                    check.Count,
                    check.Last,
                    null,
                    AttentionNoticePolicy.ApprovalDeadlineExpiredCode,
                    items));
            }
        }
        return await WithOffsiteBackupAsync(tenantId, notices, cancellationToken);
    }

    // The notices of the Google Drive copy alone (AdminNoticePolicy.BackupAttentionPrefix).
    internal Task<IReadOnlyList<AttentionNoticeView>> OffsiteBackupAsync(Guid tenantId, CancellationToken cancellationToken) => WithOffsiteBackupAsync(tenantId, [], cancellationToken);

    // The Google Drive copy has stopped: an invalid Google authorization, or failed runs that already alerted the owner.
    private async Task<IReadOnlyList<AttentionNoticeView>> WithOffsiteBackupAsync(Guid tenantId, List<AttentionNoticeView> notices, CancellationToken cancellationToken)
    {
        var rows = await db.TenantSettings.AsNoTracking()
            .Where(x => x.TenantId == tenantId && (x.Key == Backups.OffsiteBackupSettingsService.SettingKey || x.Key == Backups.OffsiteBackupSettingsService.StateKey))
            .ToListAsync(cancellationToken);
        var settings = Backups.OffsiteBackupSettingsService.ReadSettings(rows.FirstOrDefault(x => x.Key == Backups.OffsiteBackupSettingsService.SettingKey));
        var state = Backups.OffsiteBackupSettingsService.ReadState(rows.FirstOrDefault(x => x.Key == Backups.OffsiteBackupSettingsService.StateKey));
        if (settings?.Enabled != true || state is null || state.ConnectionId is null) return notices;
        var since = state.AuthInvalidAt ?? (state.AlertSentAt is not null ? state.FailingSince : null);
        if (since is null)
        {
            var now = DateTimeOffset.UtcNow;
            // Deltas held back for space make the deltas stale too: one notice for it, the space one.
            if (state.WalDeltaSpaceHeldSince is null && WalDeltaStaleNotice(state, now) is { } stale) notices.Insert(0, stale);
            if (DriveSpaceNotice(state, now) is { } space) notices.Insert(0, space);
        }
        if (since is not { } failingSince) return notices;
        var message = state.AuthInvalidAt is not null
            ? $"Google Drive yedeği durdu ({(state.AuthError ?? "Google yetkisi geçersiz").Trim().TrimEnd('.')}); kurulumun yöneticisi Admin Paneli › Sunucu › Yedek sayfasından Google ile yeniden bağlanmalı."
            : $"Google Drive yedeği {state.ConsecutiveFailures} denemedir gönderilemiyor: {state.LastError}";
        notices.Insert(0, new AttentionNoticeView(
            AttentionNoticePolicy.OffsiteBackupKey,
            AttentionNoticePolicy.OffsiteBackupRevision(failingSince),
            AttentionNoticePolicy.OffsiteBackupFailingCode,
            AttentionNoticePolicy.OffsiteBackupTitle,
            message,
            Guid.Empty,
            string.Empty,
            "Google Drive Yedeği",
            "OFFSITE_BACKUP",
            Math.Max(state.ConsecutiveFailures, 1),
            state.LastAttemptAt,
            state.LastSuccessAt,
            state.AuthError ?? state.LastError,
            []));
        return notices;
    }


    // The 15-minute WAL deltas have not reached Drive for WalDeltaRules.StaleAfter (OffsiteWalDeltaCopier.CheckFreshnessAsync),
    // while the worker still checks (the copy switched off stops the checks and the notice goes). Its own key beside the set
    // copy's notice, the same code (the panel opens the backup settings); not shown while the set copy's own notice stands.
    internal static AttentionNoticeView? WalDeltaStaleNotice(Backups.OffsiteBackupSettingsService.State state, DateTimeOffset now) =>
        state.WalDeltaStaleSince is not { } staleSince || state.WalDeltaStaleCheckedAt is not { } checkedAt || now - checkedAt > Backups.WalDeltaRules.StaleNoticeLife
            ? null
            : new AttentionNoticeView(
                AttentionNoticePolicy.OffsiteBackupKey + "-wal-delta",
                AttentionNoticePolicy.OffsiteBackupRevision(staleSince),
                AttentionNoticePolicy.OffsiteBackupFailingCode,
                "WAL Artıkları Drive'a Gitmiyor",
                $"15 dakikalık WAL artıkları {(int)Backups.WalDeltaRules.StaleAfter.TotalMinutes} dakikadan uzun süredir Google Drive'a gönderilemedi"
                    + (state.WalDeltaLastError is { Length: > 0 } error ? $": {error}" : "; sunucu artık yayımlamıyor olabilir (RUNBOOK-GERI-ALMA 9a).")
                    + " Tam yedek seti her gece gitmeye devam eder.",
                Guid.Empty,
                string.Empty,
                "Google Drive Yedeği",
                "OFFSITE_BACKUP",
                1,
                state.WalDeltaLastRunAt,
                state.WalDeltaLastSuccessAt,
                state.WalDeltaLastError,
                []);

    // Google Drive has less room than the nightly full copy needs (OffsiteBackupRules.SetCopyReserve, the full copy comes
    // first): WAL deltas wait for it (while the worker still runs turns), or the storage the last set copy or delta turn read
    // is short (while that read is at most DriveSpaceNoticeLife old: the set copy reads it every night). Its own key beside the
    // set copy's notice, the same code (the panel opens the backup settings).
    internal static readonly TimeSpan DriveSpaceNoticeLife = TimeSpan.FromHours(26);

    internal static AttentionNoticeView? DriveSpaceNotice(Backups.OffsiteBackupSettingsService.State state, DateTimeOffset now)
    {
        string message;
        DateTimeOffset since;
        if (state.WalDeltaSpaceHeldSince is { } heldSince && state.WalDeltaLastRunAt is { } lastRun && now - lastRun <= Backups.WalDeltaRules.StaleNoticeLife)
        {
            since = heldSince;
            message = state.WalDeltaLastError is { Length: > 0 } error ? error : "Google Drive alanı yetmiyor: WAL artıkları gece tam yedeğine yer kalsın diye bekliyor.";
        }
        else if (state.DriveSpaceShortSince is { } shortSince && state.DriveQuotaCheckedAt is { } checkedAt && now - checkedAt <= DriveSpaceNoticeLife
            && state.DriveQuotaLimit is { } limit && state.DriveQuotaUsage is { } usage)
        {
            since = shortSince;
            message = $"Google Drive'da {OffsiteBackupRules.FormatSize(Math.Max(0, limit - usage))} boş kaldı; gece tam yedeği yaklaşık "
                + $"{OffsiteBackupRules.FormatSize(OffsiteBackupRules.SetCopyReserve(state.LastSize))} istiyor. Drive'da yer açın (çöp kutusu da yer tutar) "
                + "ya da saklama süresini kısaltın; yoksa gece yedeği Drive'a gidemez.";
        }
        else if (state.DriveFullSoonSince is { } soonSince && state.DriveQuotaCheckedAt is { } soonChecked && now - soonChecked <= DriveSpaceNoticeLife
            && state.DriveNightsLeft is { } nightsLeft && state.DriveQuotaLimit is { } soonLimit && state.DriveQuotaUsage is { } soonUsage)
        {
            // Not short yet: the sets grow, so the next copies will not fit (OffsiteBackupRules.NightsUntilFull).
            since = soonSince;
            message = $"Google Drive'da {OffsiteBackupRules.FormatSize(Math.Max(0, soonLimit - soonUsage))} boş var; son gecelerin büyümesi sürerse "
                + $"{nightsLeft} gece içinde dolacak (son set {OffsiteBackupRules.FormatSize(state.LastSize ?? 0)}). Drive'da yer açın ya da saklama süresini kısaltın.";
        }
        else return null;
        return new AttentionNoticeView(
            AttentionNoticePolicy.OffsiteBackupKey + "-drive-space",
            AttentionNoticePolicy.OffsiteBackupRevision(since),
            AttentionNoticePolicy.OffsiteBackupFailingCode,
            "Drive Alanı Yetmiyor",
            message,
            Guid.Empty,
            string.Empty,
            "Google Drive Yedeği",
            "OFFSITE_BACKUP",
            1,
            state.DriveQuotaCheckedAt,
            since,
            null,
            []);
    }
}
