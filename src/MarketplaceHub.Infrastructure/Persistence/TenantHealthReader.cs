using System.Globalization;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Backups;
using MarketplaceHub.Infrastructure.Files;
using MarketplaceHub.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// How the installation carries its workspaces (tenant plan 5.3): the figures past which no new one is opened (InstallationRoomPolicy), and
// what the installation's own bell says of the others.
public sealed class TenantHealthReader(IServiceScopeFactory scopes, TimeProvider timeProvider, IConfiguration configuration, ILogger<TenantHealthReader> logger)
{
    public static readonly TimeSpan QueueWindow = TimeSpan.FromMinutes(30);
    // The nightly copy reads Drive's storage; an older figure says nothing about today.
    private static readonly TimeSpan BackupReadFor = TimeSpan.FromDays(3);
    // The lanes whose wait one workspace alone never brings to the limit; the others pass it today with the installation alone (tenant plan 5.3).
    private static readonly string[] JudgedLanes = [DispatcherLanes.OrderReads, DispatcherLanes.Returns, DispatcherLanes.Background, DispatcherLanes.Bulk];

    private sealed record ConnectionsRow(int Used, int Most);

    // Each figure is read by itself: one that cannot be read is unknown, it neither stops an opening nor fails the page or the loop.
    public async Task<InstallationRoom> RoomAsync(CancellationToken cancellationToken)
    {
        // Every database of the server: they share its connection limit.
        var connections = await ReadAsync(InstallationRoomPolicy.Connections, null, async (db, _, token) =>
        {
            var row = await db.Database.SqlQuery<ConnectionsRow>($"""SELECT sum(numbackends)::int AS "Used", current_setting('max_connections')::int AS "Most" FROM pg_stat_database""").SingleAsync(token);
            return 100d * row.Used / row.Most;
        }, cancellationToken);
        var (known, host) = await SideRead.TryAsync("Installation workspace", async token =>
        {
            await using var scope = scopes.CreateAsyncScope();
            return await HostWorkspace.FindAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), token);
        }, logger, cancellationToken);
        double? backup = null, queue = null;
        if (known && host is { } own)
        {
            backup = await ReadAsync(InstallationRoomPolicy.Backup, own, async (db, now, token) => BackupPercent(OffsiteBackupSettingsService.ReadState(await db.TenantSettings.AsNoTracking()
                .SingleOrDefaultAsync(row => row.TenantId == own && row.Key == OffsiteBackupSettingsService.StateKey, token)), now), cancellationToken);
            // The jobs any worker copy parked wait for a marketplace's quota, not for a slot.
            queue = await ReadAsync(InstallationRoomPolicy.Queue, own, async (db, _, token) =>
                QueueSeconds(await new LaneWaitMonitor(db, timeProvider, configuration).SnapshotAsync(own, QueueWindow, token, JobQuotaPark.SharedOnly)), cancellationToken);
        }
        return new([
            Measure(InstallationRoomPolicy.Disk, DiskPercent(PrivateFileStorage.RootFrom(configuration))),
            Measure(InstallationRoomPolicy.Backup, backup),
            Measure(InstallationRoomPolicy.Queue, queue),
            Measure(InstallationRoomPolicy.Connections, connections)
        ]);
    }

    private async Task<double?> ReadAsync(string code, Guid? tenant, Func<AppDbContext, DateTimeOffset, CancellationToken, Task<double?>> read, CancellationToken cancellationToken) =>
        (await SideRead.TryAsync($"Installation room {code}", async token =>
        {
            await using var scope = tenant is { } own ? scopes.CreateTenantScope(own) : scopes.CreateAsyncScope();
            return await read(scope.ServiceProvider.GetRequiredService<AppDbContext>(), timeProvider.GetUtcNow(), token);
        }, logger, cancellationToken)).Value;

    private InstallationRoomMeasure Measure(string code, double? value)
    {
        // A limit that is not a number is not used.
        var limit = double.TryParse(configuration[$"{InstallationRoomPolicy.LimitKeyPrefix}{code}"], NumberStyles.Float, CultureInfo.InvariantCulture, out var set) ? set : InstallationRoomPolicy.DefaultLimitOf(code);
        double? shown = value is { } read ? Math.Round(read, 1) : null;
        return new(code, shown, limit, InstallationRoomPolicy.IsOver(shown, limit));
    }

    // The disk the private files are on is the server's own; counted as df does.
    private static double? DiskPercent(string root)
    {
        try
        {
            var drive = new DriveInfo(root);
            var used = drive.TotalSize - drive.TotalFreeSpace;
            return used + drive.AvailableFreeSpace > 0 ? 100d * used / (used + drive.AvailableFreeSpace) : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    internal static double? BackupPercent(OffsiteBackupSettingsService.State? state, DateTimeOffset now) =>
        state?.DriveQuotaCheckedAt is not { } at || now - at > BackupReadFor ? null
            : state.DriveQuotaLimit is not { } limit ? 0
            : limit > 0 && state.DriveQuotaUsage is { } used ? 100d * used / limit : null;

    // A lane that started nothing in the window is told by its longest waiting job, so one that stands still is not taken for a quiet one. Not the
    // bulk lane: a person's bulk work (150 invoices approved at once) queues there on purpose and is in no p95 (LaneWaitTargets).
    internal static double? QueueSeconds(IReadOnlyList<LaneWaitMonitor.LaneWait> waits)
    {
        var judged = waits.Where(wait => JudgedLanes.Contains(wait.Lane)).ToList();
        return judged.Count == 0 ? null : judged.Max(wait => wait.RecentP95WaitSeconds ?? (wait.Lane == DispatcherLanes.Bulk ? null : wait.OldestWaitSeconds) ?? 0);
    }

    // What the Admin Paneli's bell says (AdminNoticePolicy), in the installation's own workspace: the Google Drive copy that stands still (so it
    // is told while no panel is open), and, once there is another open workspace, no room for a new one, orders that are not read, a new store
    // that is not set up to its end (NewStoreStalls), a package that is full and an owner's first sign-in. Returns how many notices were written; one that is there already is not written again.
    public async Task<int> TellHostAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (await HostWorkspace.FindAsync(db, cancellationToken) is not { } host) return 0;
        using (db.ServeTenant(host))
        {
            var backup = await new AttentionNoticeService(db).OffsiteBackupAsync(host, cancellationToken);
            await scope.ServiceProvider.GetRequiredService<IPanelNotificationService>().SaveAsync(host, Guid.Empty, [.. backup.Select(AttentionNoticePolicy.CenterInput)], cancellationToken);
        }
        var others = await db.Tenants.AsNoTracking().Where(tenant => tenant.Id != host && tenant.Status == RecordStatus.Active).OrderBy(tenant => tenant.CreatedAt).ToListAsync(cancellationToken);
        if (others.Count == 0) return 0;
        var notices = new List<ServerNotices.Notice>();
        foreach (var measure in (await RoomAsync(cancellationToken)).Measures)
            if (measure is { Over: true, Value: { } value })
                notices.Add(new(host, InstallationRoomPolicy.ClientKey(measure.Code, now), PanelNotificationSeverities.Warning, JobFailureAlertPolicy.Category, InstallationRoomPolicy.Title,
                    InstallationRoomPolicy.Message(measure.Code, value, measure.Limit), InstallationRoomPolicy.ServerHref, InstallationRoomPolicy.ServerActionLabel, At: now));
        var stalled = (await OrderReadStalls.FindAsync(db, null, now, cancellationToken)).ToLookup(store => store.TenantId);
        var told = await ToldOfUnsentAsync(db, host, now, cancellationToken);
        foreach (var tenant in others)
        {
            if (stalled[tenant.Id].ToList() is { Count: > 0 } stores)
                notices.Add(Notice(host, tenant, InstallationRoomPolicy.StalledClientKey(tenant.Id, now), PanelNotificationSeverities.Error, InstallationRoomPolicy.StalledTitle, InstallationRoomPolicy.StalledMessage(tenant.DisplayName,
                    [.. stores.Select(store => MarketplaceDisplayNames.Of(store.PlatformCode, store.PlatformCode)).Distinct().Order(StringComparer.Ordinal)]), now));
            // What cannot be read of one firm keeps nothing from the others.
            var (_, own) = await SideRead.TryAsync($"Notices about workspace {tenant.Id}", async token => await OfFirmAsync(host, tenant, now, token), logger, cancellationToken);
            notices.AddRange(own ?? []);
            // Each by itself: a store with much to judge costs the firm no other notice.
            var (_, stalls) = await SideRead.TryAsync($"Store setup of workspace {tenant.Id}", token => StallsAsync(tenant.Id, db => NewStoreStalls.FindAsync(db, tenant.Id, now, token)), logger, cancellationToken);
            var (_, unsent) = await SideRead.TryAsync($"Unsent offers of workspace {tenant.Id}", token => StallsAsync(tenant.Id, db => NewStoreStalls.FindUnsentAsync(db, tenant.Id, now, told, token)), logger, cancellationToken);
            foreach (var stall in (stalls ?? []).Concat(unsent ?? []))
                notices.Add(Notice(host, tenant, InstallationRoomPolicy.SetupClientKey(stall.Store.Id, stall.Step, now), PanelNotificationSeverities.Warning, InstallationRoomPolicy.SetupTitle,
                    InstallationRoomPolicy.SetupMessage(tenant.DisplayName, MarketplaceDisplayNames.Of(stall.Store.PlatformCode, stall.Store.PlatformCode), stall.Step, stall.Count), now));
        }
        using var part = db.ServeTenant(host);
        var written = 0;
        foreach (var notice in notices) written += await ServerNotices.WriteAsync(db, notice, ServerNotices.Repeat.Keep, cancellationToken);
        return written;
    }

    // The stores whose unsent offers were told this week.
    private static async Task<IReadOnlySet<Guid>> ToldOfUnsentAsync(AppDbContext db, Guid host, DateTimeOffset now, CancellationToken cancellationToken)
    {
        using var part = db.ServeTenant(host);
        var keys = await db.PanelNotifications.AsNoTracking().Where(row => row.TenantId == host && row.ClientKey.StartsWith(InstallationRoomPolicy.SetupPrefix)).Select(row => row.ClientKey).ToListAsync(cancellationToken);
        return keys.Select(key => (Key: key, Store: Guid.TryParse(key.Split(':')[2], out var store) ? store : Guid.Empty))
            .Where(row => row.Key == InstallationRoomPolicy.SetupClientKey(row.Store, NewStoreSetupSteps.Unsent, now)).Select(row => row.Store).ToHashSet();
    }

    private async Task<IReadOnlyList<NewStoreStalls.Stall>> StallsAsync(Guid tenant, Func<AppDbContext, Task<IReadOnlyList<NewStoreStalls.Stall>>> find)
    {
        await using var scope = scopes.CreateTenantScope(tenant);
        return await find(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private async Task<List<ServerNotices.Notice>> OfFirmAsync(Guid host, Tenant tenant, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateTenantScope(tenant.Id);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var notices = new List<ServerNotices.Notice>();
        // While the limits only count, a full package stops nobody.
        if (db.Quotas is { Enforces: true } quotas && await quotas.LimitsAsync(db, tenant.Id, cancellationToken) is { } limits)
        {
            if (await quotas.UsedAsync(db, tenant.Id, TenantQuotaKind.Products, cancellationToken) >= limits.Products)
                notices.Add(Notice(host, tenant, InstallationRoomPolicy.FullClientKey(tenant.Id, "PRODUCTS", limits.Products), PanelNotificationSeverities.Warning, InstallationRoomPolicy.ProductsFullTitle,
                    InstallationRoomPolicy.ProductsFullMessage(tenant.DisplayName, limits.Products), now));
            if (await quotas.UsedAsync(db, tenant.Id, TenantQuotaKind.Storage, cancellationToken) >= TenantQuotas.Limit(limits, TenantQuotaKind.Storage))
                notices.Add(Notice(host, tenant, InstallationRoomPolicy.FullClientKey(tenant.Id, "STORAGE", limits.StorageGb), PanelNotificationSeverities.Warning, InstallationRoomPolicy.StorageFullTitle,
                    InstallationRoomPolicy.StorageFullMessage(tenant.DisplayName, limits.StorageGb), now));
        }
        // The first session of any of its owners in this workspace. The person who manages the installation is no news.
        var owners = db.TenantMemberships.Where(member => member.TenantId == tenant.Id && member.Role == MembershipRole.Owner && member.Status == RecordStatus.Active
            && !db.PlatformAdministrators.Any(administrator => administrator.UserId == member.UserId)).Select(member => member.UserId);
        var first = await db.UserSessions.AsNoTracking().Where(session => session.TenantId == tenant.Id && owners.Contains(session.UserId))
            .OrderBy(session => session.IssuedAt).Select(session => new { session.IssuedAt, Owner = db.Users.Where(user => user.Id == session.UserId).Select(user => user.DisplayName).FirstOrDefault() })
            .FirstOrDefaultAsync(cancellationToken);
        // A person may delete their closed sessions; the audit log keeps what an owner did here before the oldest one left.
        if (first is not null && now - first.IssuedAt <= InstallationRoomPolicy.FirstSignInNews
            && !await db.AuditLogs.AsNoTracking().AnyAsync(entry => entry.TenantId == tenant.Id && entry.CreatedAt < first.IssuedAt && entry.ActorUserId != null && owners.Contains(entry.ActorUserId.Value), cancellationToken))
            notices.Add(Notice(host, tenant, InstallationRoomPolicy.FirstSignInClientKey(tenant.Id), PanelNotificationSeverities.Info, InstallationRoomPolicy.FirstSignInTitle,
                InstallationRoomPolicy.FirstSignInMessage(tenant.DisplayName, string.IsNullOrWhiteSpace(first.Owner) ? "Sahibi" : first.Owner), now));
        return notices;
    }

    // A notice of the Admin Paneli about one firm; it opens the firm's window.
    internal static ServerNotices.Notice Notice(Guid host, Tenant firm, string key, string severity, string title, string message, DateTimeOffset now) =>
        new(host, key, severity, JobFailureAlertPolicy.Category, title, message, InstallationRoomPolicy.FirmHref(firm.Id), InstallationRoomPolicy.FirmActionLabel, StoreName: firm.DisplayName, At: now);
}

public sealed record InstallationRoom(IReadOnlyList<InstallationRoomMeasure> Measures)
{
    public bool Full => Measures.Any(measure => measure.Over);
}

// Value: null when it could not be read. Percent; seconds for the queue.
public sealed record InstallationRoomMeasure(string Code, double? Value, double Limit, bool Over);
