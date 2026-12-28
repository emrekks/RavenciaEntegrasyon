using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Backups;
using MarketplaceHub.Infrastructure.Files;
using MarketplaceHub.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MarketplaceHub.Infrastructure.Persistence;

// How the installation carries its workspaces (tenant plan 5.3): the figures past which no new one is opened (InstallationRoomPolicy), and
// what the installation's own bell says of the others.
public sealed class TenantHealthReader(IServiceScopeFactory scopes, TimeProvider timeProvider, IConfiguration configuration)
{
    public static readonly TimeSpan QueueWindow = TimeSpan.FromMinutes(30);
    // The nightly copy reads Drive's storage; an older figure says nothing about today.
    private static readonly TimeSpan BackupReadFor = TimeSpan.FromDays(3);
    // The lanes whose wait one workspace alone never brings to the limit; the others pass it today with the installation alone (tenant plan 5.3).
    private static readonly string[] JudgedLanes = [DispatcherLanes.OrderReads, DispatcherLanes.Returns, DispatcherLanes.Background, DispatcherLanes.Bulk];

    private sealed record ConnectionsRow(int Used, int Most);

    public async Task<InstallationRoom> RoomAsync(CancellationToken cancellationToken)
    {
        Guid? host;
        ConnectionsRow connections;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            host = await HostWorkspace.FindAsync(db, cancellationToken);
            // Every database of the server: they share its connection limit.
            connections = await db.Database.SqlQuery<ConnectionsRow>($"""SELECT sum(numbackends)::int AS "Used", current_setting('max_connections')::int AS "Most" FROM pg_stat_database""").SingleAsync(cancellationToken);
        }
        double? backup = null, queue = null;
        if (host is { } own)
        {
            await using var scope = scopes.CreateTenantScope(own);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            backup = BackupPercent(OffsiteBackupSettingsService.ReadState(await db.TenantSettings.AsNoTracking()
                .SingleOrDefaultAsync(row => row.TenantId == own && row.Key == OffsiteBackupSettingsService.StateKey, cancellationToken)), timeProvider.GetUtcNow());
            queue = QueueSeconds(await new LaneWaitMonitor(db, timeProvider, configuration).SnapshotAsync(own, QueueWindow, cancellationToken));
        }
        return new([
            Measure(InstallationRoomPolicy.Disk, DiskPercent(PrivateFileStorage.RootFrom(configuration))),
            Measure(InstallationRoomPolicy.Backup, backup),
            Measure(InstallationRoomPolicy.Queue, queue),
            Measure(InstallationRoomPolicy.Connections, 100d * connections.Used / connections.Most)
        ]);
    }

    private InstallationRoomMeasure Measure(string code, double? value)
    {
        var limit = configuration.GetValue($"{InstallationRoomPolicy.LimitKeyPrefix}{code}", InstallationRoomPolicy.DefaultLimitOf(code));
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

    // A lane that started nothing in the window is told by its longest waiting job, so one that stands still is not taken for a quiet one.
    internal static double? QueueSeconds(IReadOnlyList<LaneWaitMonitor.LaneWait> waits)
    {
        var judged = waits.Where(wait => JudgedLanes.Contains(wait.Lane)).ToList();
        return judged.Count == 0 ? null : judged.Max(wait => wait.RecentP95WaitSeconds ?? wait.OldestWaitSeconds ?? 0);
    }

    // The bell of the installation's own workspace: no room for a new one, and another workspace whose orders are not read. Once a day each;
    // nothing while there is no other open workspace. Returns how many notices were written.
    public async Task<int> TellHostAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (await HostWorkspace.FindAsync(db, cancellationToken) is not { } host || !await db.Tenants.AsNoTracking().AnyAsync(tenant => tenant.Id != host && tenant.Status == RecordStatus.Active, cancellationToken)) return 0;
        var notices = new List<ServerNotices.Notice>();
        foreach (var measure in (await RoomAsync(cancellationToken)).Measures)
            if (measure is { Over: true, Value: { } value })
                notices.Add(Notice(host, InstallationRoomPolicy.ClientKey(measure.Code, now), PanelNotificationSeverities.Warning, InstallationRoomPolicy.Title, InstallationRoomPolicy.Message(measure.Code, value, measure.Limit), now));
        var stalled = (await OrderReadStalls.FindAsync(db, null, now, cancellationToken)).Where(store => store.TenantId != host).ToList();
        var workspaces = stalled.Select(store => store.TenantId).Distinct().ToArray();
        var names = await db.Tenants.AsNoTracking().Where(tenant => workspaces.Contains(tenant.Id)).ToDictionaryAsync(tenant => tenant.Id, tenant => tenant.DisplayName, cancellationToken);
        foreach (var stores in stalled.GroupBy(store => store.TenantId))
            notices.Add(Notice(host, InstallationRoomPolicy.StalledClientKey(stores.Key, now), PanelNotificationSeverities.Error, InstallationRoomPolicy.StalledTitle, InstallationRoomPolicy.StalledMessage(names[stores.Key],
                [.. stores.Select(store => MarketplaceDisplayNames.Of(store.PlatformCode, store.PlatformCode)).Distinct().Order(StringComparer.Ordinal)]), now));
        using var part = db.ServeTenant(host);
        var written = 0;
        foreach (var notice in notices) written += await ServerNotices.WriteAsync(db, notice, ServerNotices.Repeat.Keep, cancellationToken);
        return written;
    }

    private static ServerNotices.Notice Notice(Guid host, string key, string severity, string title, string message, DateTimeOffset now) =>
        new(host, key, severity, JobFailureAlertPolicy.Category, title, message, InstallationRoomPolicy.Href, InstallationRoomPolicy.ActionLabel, At: now, Payload: JsonSerializer.Serialize(new
        {
            id = key,
            message,
            kind = severity == PanelNotificationSeverities.Error ? "error" : "warning",
            createdAt = now,
            read = false,
            title,
            operation = "Kiracılar",
            href = InstallationRoomPolicy.Href,
            actionLabel = InstallationRoomPolicy.ActionLabel,
            groupKey = key,
            recorded = true,
            source = "Otomatik"
        }, JsonSerializerOptions.Web));
}

public sealed record InstallationRoom(IReadOnlyList<InstallationRoomMeasure> Measures)
{
    public bool Full => Measures.Any(measure => measure.Over);
}

// Value: null when it could not be read. Percent; seconds for the queue.
public sealed record InstallationRoomMeasure(string Code, double? Value, double Limit, bool Over);
