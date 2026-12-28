using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Files;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// Kalıcı Olarak Sil (tenant plan 6.2): a closed workspace's rows, files and people leave the installation; its name and its record of what was
// done stay. The platform administrator asks for it (RequestAsync), and the worker carries it out (AdvanceAsync): only once a verified backup
// that began after the closing is there, since nothing else brings the workspace back (docs/RUNBOOK-GERI-ALMA.md section 3b). Until then the
// request can be taken back. Off until the installation says otherwise (EnabledKey).
// What it does can be done again from the start: a pass that breaks off, or finds a row left, is followed by the next one.
public sealed class TenantDeletionService(IServiceScopeFactory scopes, TimeProvider timeProvider, IConfiguration configuration, ILogger<TenantDeletionService> logger)
{
    public const string EnabledKey = "Platform:TenantDeletionEnabled";
    // The night's backup, with room for the next one's running.
    internal static readonly TimeSpan BackupGoodFor = TimeSpan.FromHours(26);
    // The time an archive (TenantExport) has to be written before the rows and files it is made of may go.
    internal static readonly TimeSpan ExportTakes = TimeSpan.FromHours(1);
    private static readonly TimeSpan StatementTimeout = TimeSpan.FromMinutes(10);

    private sealed record LinkRow(string Child, string Parent);

    public static bool IsOn(IConfiguration configuration) => configuration.GetValue(EnabledKey, false);

    // name: the workspace's name as the administrator typed it.
    public async Task<PlatformTenantChange> RequestAsync(Guid tenantId, Guid actorUserId, string? name, string reason, string correlationId, CancellationToken cancellationToken)
    {
        if (!IsOn(configuration)) return PlatformTenantChange.DeletionIsOff;
        await using var scope = scopes.CreateTenantScope(tenantId);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await TenantReopening.Locked(db, tenantId).SingleOrDefaultAsync(cancellationToken) is not { } tenant) return PlatformTenantChange.NotFound;
        if (await HostWorkspace.IsHostAsync(db, tenantId, cancellationToken) || await PlatformTenantService.IsOwnAsync(db, tenantId, cancellationToken)) return PlatformTenantChange.Own;
        if (tenant.Status != RecordStatus.Disabled) return PlatformTenantChange.NotClosed;
        if (tenant.DeletionRequestedAt is not null) return PlatformTenantChange.Already;
        if (!string.Equals(name?.Trim(), tenant.DisplayName.Trim(), StringComparison.Ordinal)) return PlatformTenantChange.WrongName;
        var now = timeProvider.GetUtcNow();
        (tenant.DeletionRequestedAt, tenant.UpdatedAt) = (now, now);
        tenant.BumpVersion();
        TenantLifecycleService.Audit(db, tenantId, actorUserId, TenantLifecycleService.DeletionRequestedAction, reason, correlationId, now);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return PlatformTenantChange.Done;
    }

    // Already: nothing was asked for. BeingDeleted: it has begun, and what is gone comes back from the backup only.
    public async Task<PlatformTenantChange> CancelAsync(Guid tenantId, Guid actorUserId, string reason, string correlationId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateTenantScope(tenantId);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await TenantReopening.Locked(db, tenantId).SingleOrDefaultAsync(cancellationToken) is not { } tenant) return PlatformTenantChange.NotFound;
        if (tenant.DeletionStartedAt is not null) return PlatformTenantChange.BeingDeleted;
        if (tenant.DeletionRequestedAt is null) return PlatformTenantChange.Already;
        var now = timeProvider.GetUtcNow();
        (tenant.DeletionRequestedAt, tenant.UpdatedAt) = (null, now);
        tenant.BumpVersion();
        TenantLifecycleService.Audit(db, tenantId, actorUserId, TenantLifecycleService.DeletionCancelledAction, reason, correlationId, now);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return PlatformTenantChange.Done;
    }

    // The worker's pass, by the scheduler's leader alone. newestBackup: when the newest verified set began, null when that is not known.
    public async Task AdvanceAsync(DateTimeOffset? newestBackup, CancellationToken cancellationToken)
    {
        List<Guid> asked;
        await using (var scope = scopes.CreateAsyncScope())
            asked = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Tenants.AsNoTracking().Where(tenant => tenant.DeletionRequestedAt != null && tenant.DeletedAt == null)
                .OrderBy(tenant => tenant.DeletionRequestedAt).Select(tenant => tenant.Id).ToListAsync(cancellationToken);
        foreach (var tenant in asked)
            // One that breaks off is not in the way of the others.
            await TryAsync(tenant, "the pass", async () =>
            {
                if (await BeginAsync(tenant, newestBackup, cancellationToken)) await DeleteAsync(tenant, cancellationToken);
            }, cancellationToken);
    }

    private async Task<bool> TryAsync(Guid tenantId, string what, Func<Task> step, CancellationToken cancellationToken)
    {
        try
        {
            await step();
            return true;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(exception, "The permanent deletion of tenant {TenantId}: {What} broke off", tenantId, what);
            return false;
        }
    }

    // False: it still waits. One that has begun goes on whatever the switch and the backup say now.
    private async Task<bool> BeginAsync(Guid tenantId, DateTimeOffset? newestBackup, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateTenantScope(tenantId);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await TenantReopening.Locked(db, tenantId).SingleOrDefaultAsync(cancellationToken) is not { Status: RecordStatus.Disabled, DeletionRequestedAt: not null, DeletedAt: null } tenant) return false;
        if (await HostWorkspace.IsHostAsync(db, tenantId, cancellationToken) || await PlatformTenantService.IsOwnAsync(db, tenantId, cancellationToken)) return false;
        if (tenant.DeletionStartedAt is not null) return true;
        var now = timeProvider.GetUtcNow();
        if (!IsOn(configuration) || !IsBackedUp(newestBackup, tenant.ClosedAt, now)) return false;
        // A write that was running at the closing records its answer after it (ClosedTenantJobs): the backup has to be newer than that as well.
        if (await db.IntegrationJobs.AnyAsync(job => job.TenantId == tenantId && job.Status == JobStatus.Leased, cancellationToken)) return false;
        if (await db.IntegrationJobs.AnyAsync(job => job.TenantId == tenantId && job.CompletedAt >= newestBackup, cancellationToken)
            // A run the closing stopped goes back to the queue with no end of its own; every change of a job, an order or an invoice is told here.
            || await db.IntegrationOutboxEvents.AnyAsync(told => told.TenantId == tenantId && told.CreatedAt >= newestBackup, cancellationToken)) return false;
        // Its archive may still be on its way to the administrator; the export takes the same lock.
        var exporting = now - ExportTakes;
        if (await db.AuditLogs.AnyAsync(entry => entry.TenantId == tenantId && entry.Action == TenantLifecycleService.ExportedAction && entry.CreatedAt > exporting, cancellationToken)) return false;
        (tenant.DeletionStartedAt, tenant.UpdatedAt) = (now, now);
        tenant.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        logger.LogWarning("The permanent deletion of tenant {TenantId} begins; the backup it can come back from began at {Backup}", tenantId, newestBackup);
        return true;
    }

    // Nothing begins in a closed workspace any more. What was still running at the closing is asked separately (BeginAsync).
    internal static bool IsBackedUp(DateTimeOffset? newestBackup, DateTimeOffset? closedAt, DateTimeOffset now) =>
        newestBackup is { } began && closedAt is { } closed && began > closed && now - began <= BackupGoodFor;

    private async Task DeleteAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateTenantScope(tenantId);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.SetCommandTimeout(StatementTimeout);
        await RemoveWebhooksAsync(scope.ServiceProvider, db, tenantId, cancellationToken);
        var tables = await InOrderAsync(db, cancellationToken);
        long rows = 0;
        foreach (var table in tables) rows += await DeleteRowsAsync(db, table, tenantId, cancellationToken);
        var people = await DeletePeopleAsync(db, tenantId, cancellationToken);
        DeleteFiles(tenantId);
        foreach (var table in tables)
            if (await AnyRowAsync(db, table, tenantId, cancellationToken))
            {
                logger.LogWarning("The permanent deletion of tenant {TenantId} goes on with the next pass: {Table} has a row of it again", tenantId, table.Name);
                return;
            }
        var now = timeProvider.GetUtcNow();
        db.ChangeTracker.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var tenant = await TenantReopening.Locked(db, tenantId).SingleAsync(cancellationToken);
        (tenant.DeletedAt, tenant.UpdatedAt) = (now, now);
        tenant.BumpVersion();
        TenantLifecycleService.Audit(db, tenantId, null, TenantLifecycleService.DeletedAction, "Kayıtları, dosyaları ve kullanıcıları silindi.", "tenant-deletion", now);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        logger.LogWarning("Tenant {TenantId} is deleted for good: {Rows} rows, {People} people", tenantId, rows, people);
        await TellHostAsync(tenant, now, cancellationToken);
    }

    // While the stores' passwords are still there. One that cannot be removed does not stop the deletion: the record names the store, and the
    // marketplace gets no answer at that address any more.
    private async Task RemoveWebhooksAsync(IServiceProvider services, AppDbContext db, Guid tenantId, CancellationToken cancellationToken)
    {
        var stores = await db.PlatformConnections.AsNoTracking().Where(connection => connection.TenantId == tenantId && connection.Status != ConnectionStatus.Deleted
            && db.WebhookSubscriptions.Any(webhook => webhook.TenantId == tenantId && webhook.ConnectionId == connection.Id)).OrderBy(connection => connection.Id).ToListAsync(cancellationToken);
        if (stores.Count == 0) return;
        var maintenance = services.GetRequiredService<OperationalDataMaintenanceService>();
        var left = new List<string>();
        using (TenantGate.BeginFarewell(db))
            foreach (var store in stores)
            {
                string? notice = null;
                var asked = await TryAsync(tenantId, $"the webhook of connection {store.Id}", async () => notice = await maintenance.CloseMarketplaceWebhookAsync(store, "tenant-deletion", cancellationToken), cancellationToken);
                if (!asked || notice is not null) left.Add(store.DisplayName);
                db.ChangeTracker.Clear();
            }
        if (left.Count == 0) return;
        var names = string.Join(", ", left);
        TenantLifecycleService.Audit(db, tenantId, null, TenantLifecycleService.WebhooksLeftAction, names.Length > 512 ? names[..512] : names, "tenant-deletion", services.GetRequiredService<TimeProvider>().GetUtcNow());
        await db.SaveChangesAsync(cancellationToken);
    }

    // The tables with rows of a workspace, each before the ones its rows point at. Not the memberships and the people (DeletePeopleAsync), nor
    // what stays: the workspace's own row and the record of what was done.
    internal static async Task<IReadOnlyList<TenantTables.Table>> InOrderAsync(AppDbContext db, CancellationToken cancellationToken)
    {
        var existing = (await db.Database.SqlQuery<string>($"""
            SELECT space.nspname || '.' || entry.relname AS "Value" FROM pg_class entry JOIN pg_namespace space ON space.oid = entry.relnamespace WHERE entry.relkind IN ('r', 'p')
            """).ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);
        var links = await db.Database.SqlQuery<LinkRow>($"""
            SELECT child_space.nspname || '.' || child.relname AS "Child", parent_space.nspname || '.' || parent.relname AS "Parent"
            FROM pg_constraint link
            JOIN pg_class child ON child.oid = link.conrelid JOIN pg_namespace child_space ON child_space.oid = child.relnamespace
            JOIN pg_class parent ON parent.oid = link.confrelid JOIN pg_namespace parent_space ON parent_space.oid = parent.relnamespace
            WHERE link.contype = 'f' AND link.conrelid <> link.confrelid
            """).ToListAsync(cancellationToken);
        // Those told by their store or job come first: without it nobody knows whose they are. Then the webhooks, before the stores' passwords: a pass
        // that goes on after one that broke off does not find a webhook it could no longer remove.
        var waiting = TenantTables.All.Where(table => table.Key is "tenant" or "connection" or "job" && table.Name is not (TenantTables.Memberships or TenantTables.AuditLogs) && existing.Contains(table.Name))
            .OrderBy(table => table.Key == "tenant").ThenBy(table => table.Name != TenantTables.Webhooks).ToList();
        var ordered = new List<TenantTables.Table>(waiting.Count);
        while (waiting.Count > 0)
        {
            var free = waiting.Where(table => table.Key != "tenant" || !links.Any(link => link.Parent == table.Name && waiting.Any(other => other.Name == link.Child))).ToList();
            if (free.Count == 0) throw new InvalidOperationException($"Tables that point at each other: {string.Join(", ", waiting.Select(table => table.Name))}.");
            ordered.AddRange(free);
            waiting.RemoveAll(free.Contains);
        }
        return ordered;
    }

    internal static string RowsOf(TenantTables.Table table) => table.Key switch
    {
        "connection" => "\"ConnectionId\" IN (SELECT store.\"Id\" FROM integration.platform_connections store WHERE store.\"TenantId\" = {0})",
        "job" => "\"JobId\" IN (SELECT job.\"Id\" FROM integration.jobs job WHERE job.\"TenantId\" = {0})",
        _ => "\"TenantId\" = {0}"
    };

    // Each table by itself: a workspace of a million rows holds no single long transaction. The names come from the embedded list.
#pragma warning disable EF1002
    private static Task<int> DeleteRowsAsync(AppDbContext db, TenantTables.Table table, Guid tenantId, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlRawAsync($"DELETE FROM {table.Name} WHERE {RowsOf(table)}", [tenantId], cancellationToken);

    private static Task<bool> AnyRowAsync(AppDbContext db, TenantTables.Table table, Guid tenantId, CancellationToken cancellationToken) =>
        db.Database.SqlQueryRaw<bool>($"SELECT EXISTS (SELECT 1 FROM {table.Name} WHERE {RowsOf(table)}) AS \"Value\"", tenantId).SingleAsync(cancellationToken);
#pragma warning restore EF1002

    // The memberships and, with them, the accounts that belong nowhere else: no other workspace, no invitation to one, not who manages the
    // installation. In one transaction: without the membership nobody knows any more that the account was this workspace's.
    private static async Task<int> DeletePeopleAsync(AppDbContext db, Guid tenantId, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Another workspace that invites or adds one of them meanwhile is waited for, and is seen by the question that follows.
        await db.Database.SqlQuery<Guid>($"""
            SELECT person."Id" AS "Value" FROM iam.users person WHERE person."Id" IN (SELECT member."UserId" FROM iam.tenant_memberships member WHERE member."TenantId" = {tenantId}) ORDER BY person."Id" FOR UPDATE
            """).ToListAsync(cancellationToken);
        var people = await db.Database.SqlQuery<Guid>($"""
            SELECT member."UserId" AS "Value" FROM iam.tenant_memberships member WHERE member."TenantId" = {tenantId}
              AND NOT EXISTS (SELECT 1 FROM iam.tenant_memberships elsewhere WHERE elsewhere."UserId" = member."UserId" AND elsewhere."TenantId" <> {tenantId})
              AND NOT EXISTS (SELECT 1 FROM iam.tenant_invitations asked WHERE asked."UserId" = member."UserId" AND asked."TenantId" <> {tenantId})
              AND NOT EXISTS (SELECT 1 FROM iam.platform_administrators administrator WHERE administrator."UserId" = member."UserId")
              AND NOT EXISTS (SELECT 1 FROM iam.bootstrap_state marker WHERE marker."OwnerUserId" = member."UserId")
            """).ToArrayAsync(cancellationToken);
        await db.Database.ExecuteSqlAsync($"""DELETE FROM iam.tenant_memberships WHERE "TenantId" = {tenantId}""", cancellationToken);
        // Its codes, sign-ins and phones go with the account.
        var gone = await db.Database.ExecuteSqlAsync($"""DELETE FROM iam.users WHERE "Id" = ANY({people})""", cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return gone;
    }

    // Every private file of a workspace lies in a folder of its own (PrivateFileStorage).
    private void DeleteFiles(Guid tenantId)
    {
        var folder = Path.Combine(Path.GetFullPath(PrivateFileStorage.RootFrom(configuration)), tenantId.ToString("N"));
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
    }

    private async Task TellHostAsync(Tenant tenant, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (await HostWorkspace.FindAsync(db, cancellationToken) is not { } host) return;
        using var part = db.ServeTenant(host);
        await ServerNotices.WriteAsync(db, TenantHealthReader.Notice(host, $"{InstallationRoomPolicy.KeyPrefix}deleted:{tenant.Id:N}", PanelNotificationSeverities.Info, "Kiracı kalıcı olarak silindi",
            $"{tenant.DisplayName} firmasının kayıtları, dosyaları ve kullanıcıları silindi. Yedeklerdeki kopyaları kendi saklama sürelerinin sonunda silinir.", now), ServerNotices.Repeat.Keep, cancellationToken);
    }
}
