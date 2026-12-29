using System.Text.RegularExpressions;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MarketplaceHub.Infrastructure.Persistence;

// The installation's workspaces as the platform administrator sees and changes them (tenant plan 2.3): the one place behind the platform
// endpoints and the server's `tenant` commands. It reads each workspace in a scope of its own (CreateTenantScope), so no query here passes the
// tenant filter, and it says how a workspace runs, never what it sells or to whom: no product, order, customer or invoice, and of a failure
// its code only, since an error text may hold an order number or a buyer's name.
public sealed partial class PlatformTenantService(IServiceScopeFactory scopes, TimeProvider timeProvider, IConfiguration configuration, TenantHealthReader health)
{
    // The failures of the last days a workspace's detail counts.
    public static readonly TimeSpan ErrorWindow = TimeSpan.FromDays(7);
    private const int ErrorCodes = 10;
    private const int HistoryRows = 50;
    // A stored code that is a sentence: a marketplace that answers without a code leaves its text in that column.
    public const string OtherError = "OTHER";
    private static readonly JobStatus[] Unfinished = [JobStatus.Pending, JobStatus.Leased, JobStatus.RetryScheduled, JobStatus.Blocked, JobStatus.ManualReview, JobStatus.Dead];

    public async Task<PlatformTenantList> ListAsync(CancellationToken cancellationToken)
    {
        List<Guid> ids;
        await using (var scope = scopes.CreateAsyncScope())
            ids = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Tenants.AsNoTracking().OrderBy(tenant => tenant.CreatedAt).ThenBy(tenant => tenant.Id).Select(tenant => tenant.Id).ToListAsync(cancellationToken);
        var rows = new List<PlatformTenantRow>(ids.Count);
        foreach (var id in ids)
        {
            await using var scope = scopes.CreateTenantScope(id);
            if (await RowAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), id, cancellationToken) is { } row) rows.Add(row);
        }
        var closed = rows.Count(row => row.ClosedAt is not null);
        return new(rows.Count, rows.Count - closed, closed, rows.Count(row => row.FailingStores > 0), PlatformTenantOwnerService.IsOpeningOn(configuration), TenantDeletionService.IsOn(configuration), await health.RoomAsync(cancellationToken), rows);
    }

    public async Task<PlatformTenantDetail?> DetailAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateTenantScope(tenantId);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (await RowAsync(db, tenantId, cancellationToken) is not { } row) return null;
        var now = timeProvider.GetUtcNow();
        var connections = await Stores(db, tenantId).Select(connection => new { connection.Id, connection.PlatformCode, connection.DisplayName, connection.Status, connection.LastErrorCode }).ToListAsync(cancellationToken);
        var reads = await db.SyncCursors.AsNoTracking().Where(cursor => cursor.TenantId == tenantId && cursor.ResourceType == OrderReadStallPolicy.Resource)
            .Select(cursor => new { cursor.ConnectionId, cursor.LastSuccessAt }).ToDictionaryAsync(cursor => cursor.ConnectionId, cursor => cursor.LastSuccessAt, cancellationToken);
        var stalled = await StalledAsync(db, tenantId, now, cancellationToken);
        var queue = await db.IntegrationJobs.AsNoTracking().Where(job => job.TenantId == tenantId && Unfinished.Contains(job.Status))
            .GroupBy(job => job.Status).Select(group => new { Status = group.Key, Count = group.Count() }).ToListAsync(cancellationToken);
        var since = now - ErrorWindow;
        // Jobs that ended as a failure; one a switch of the workspace stopped, or a newer job replaced, is none (OpenJobFailures).
        var errors = await db.IntegrationJobs.AsNoTracking()
            .Where(job => job.TenantId == tenantId && OpenJobFailures.FailedStatuses.Contains(job.Status) && job.CompletedAt >= since && job.LastErrorCode != null
                && !OpenJobFailures.SettingBlockCodes.Contains(job.LastErrorCode) && !OpenJobFailures.ReplacedCodes.Contains(job.LastErrorCode))
            .GroupBy(job => job.LastErrorCode!).Select(group => new { Code = group.Key, Count = group.Count(), LastAt = group.Max(job => job.CompletedAt) })
            .ToListAsync(cancellationToken);
        var history = await (
                from log in db.AuditLogs.AsNoTracking()
                where log.TenantId == tenantId && log.TargetType == nameof(Tenant) && TenantLifecycleService.PlatformActions.Contains(log.Action)
                orderby log.CreatedAt descending
                select new PlatformTenantEvent(log.Action, log.Reason, db.Users.Where(user => user.Id == log.ActorUserId).Select(user => user.DisplayName).FirstOrDefault(), log.CreatedAt))
            .Take(HistoryRows).ToListAsync(cancellationToken);
        var owners = await db.TenantMemberships.AsNoTracking().Where(member => member.TenantId == tenantId && member.Role == MembershipRole.Owner && member.Status == RecordStatus.Active).OrderBy(member => member.CreatedAt)
            .Join(db.Users.AsNoTracking(), member => member.UserId, user => user.Id, (member, user) => new PlatformTenantOwner(user.Id, user.DisplayName, user.Email!, user.LockoutEnd != null && user.LockoutEnd > now, user.ForcePasswordChange,
                db.UserSecurities.Any(security => security.UserId == user.Id && security.TotpState == TotpState.Enabled), user.LastLoginAt)).ToListAsync(cancellationToken);
        // One that was declined looks like one that waits, as it does to every inviter.
        var hasher = scope.ServiceProvider.GetRequiredService<TokenHasher>();
        var invited = (await db.TenantInvitations.AsNoTracking().Where(invitation => invitation.TenantId == tenantId && invitation.Role == MembershipRole.Owner).OrderBy(invitation => invitation.CreatedAt).ToListAsync(cancellationToken))
            .Select(invitation => new PlatformTenantInvitedOwner(invitation.DisplayName, invitation.Email, invitation.CreatedAt, invitation.ExpiresAt, invitation.ExpiresAt <= now ? null : InvitationCode.Of(hasher, invitation))).ToList();
        var tenant = await db.Tenants.AsNoTracking().SingleAsync(entry => entry.Id == tenantId, cancellationToken);
        return new(row, await WorkspacePackageService.OfAsync(db, tenant, row.Stores, now, cancellationToken), owners, invited,
            [.. connections.OrderBy(store => store.PlatformCode, StringComparer.Ordinal).ThenBy(store => store.DisplayName, StringComparer.Ordinal)
                .Select(store => new PlatformTenantStore(store.PlatformCode, store.DisplayName, store.Status, CodeOnly(store.LastErrorCode), reads.GetValueOrDefault(store.Id), stalled.Contains(store.Id)))],
            [.. queue.OrderBy(entry => entry.Status).Select(entry => new PlatformTenantQueue(JobOperationsService.Wire(entry.Status), entry.Count))],
            [.. errors.GroupBy(error => CodeOnly(error.Code)!, StringComparer.Ordinal).Select(group => new PlatformTenantError(group.Key, group.Sum(error => error.Count), group.Max(error => error.LastAt)))
                .OrderByDescending(error => error.Count).ThenBy(error => error.Code, StringComparer.Ordinal).Take(ErrorCodes)],
            await HostWorkspace.IsHostAsync(db, tenantId, cancellationToken) ? null : await AutomaticWritesAsync(db, tenantId, cancellationToken), history);
    }

    private static async Task<PlatformTenantAutomaticWrites> AutomaticWritesAsync(AppDbContext db, Guid tenantId, CancellationToken cancellationToken) =>
        new(await AutomaticWritePermit.Row(db, tenantId).Select(setting => (DateTimeOffset?)setting.UpdatedAt).SingleOrDefaultAsync(cancellationToken),
            await OpenAutomaticStores(db, tenantId).CountAsync(cancellationToken));

    private static IQueryable<Guid> OpenAutomaticStores(AppDbContext db, Guid tenantId) => db.ConnectionSyncPolicies.AsNoTracking().Where(policy => policy.TenantId == tenantId && policy.Enabled
            && (policy.ResourceType == MarketplaceExternalWritePolicies.Price || policy.ResourceType == MarketplaceExternalWritePolicies.Stock))
        .Select(policy => policy.ConnectionId).Distinct();

    private static string? CodeOnly(string? stored) => stored is null || CodeShape().IsMatch(stored) ? stored : OtherError;

    [GeneratedRegex(@"^[A-Z0-9_]{1,96}\z", RegexOptions.CultureInvariant)]
    private static partial Regex CodeShape();

    // The workspace a server command names by its code; its code is unique in the installation.
    public async Task<Guid?> FindAsync(string code, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Tenants.AsNoTracking().Where(tenant => tenant.Code == code.Trim()).Select(tenant => (Guid?)tenant.Id).SingleOrDefaultAsync(cancellationToken);
    }

    // actorUserId: null for a server command. The reason stays in the installation's record; no screen of the workspace shows it.
    public async Task<PlatformTenantChange> CloseAsync(Guid tenantId, Guid? actorUserId, string reason, string correlationId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateTenantScope(tenantId);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (!await db.Tenants.AsNoTracking().AnyAsync(tenant => tenant.Id == tenantId, cancellationToken)) return PlatformTenantChange.NotFound;
        if (await IsOwnAsync(db, tenantId, cancellationToken)) return PlatformTenantChange.Own;
        return await scope.ServiceProvider.GetRequiredService<TenantLifecycleService>().CloseAsync(tenantId, actorUserId, reason, correlationId, cancellationToken) ? PlatformTenantChange.Done : PlatformTenantChange.Already;
    }

    public async Task<PlatformTenantChange> ReopenAsync(Guid tenantId, Guid? actorUserId, string reason, string correlationId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateTenantScope(tenantId);
        if (!await scope.ServiceProvider.GetRequiredService<AppDbContext>().Tenants.AsNoTracking().AnyAsync(tenant => tenant.Id == tenantId, cancellationToken)) return PlatformTenantChange.NotFound;
        return await scope.ServiceProvider.GetRequiredService<TenantLifecycleService>().ReopenAsync(tenantId, actorUserId, reason, correlationId, cancellationToken) switch
        {
            TenantReopenResult.Reopened => PlatformTenantChange.Done,
            TenantReopenResult.StillRunning => PlatformTenantChange.StillRunning,
            TenantReopenResult.BeingDeleted => PlatformTenantChange.BeingDeleted,
            _ => PlatformTenantChange.Already
        };
    }

    // Whether the workspace may switch its automatic price and stock sending on (AutomaticWritePermit). Taking the permit back also switches off what is on and
    // cancels what waits to be sent, in the same save (StopAllAutomaticWritesAsync); its stock then changes on no marketplace until somebody sends it by hand.
    // Without a permit it still stops what is on (a workspace that had it on before there were permits).
    public async Task<PlatformTenantChange> PermitAutomaticWritesAsync(Guid tenantId, bool permitted, Guid actorUserId, string reason, string correlationId, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            // A switch turned on or off at the same moment (AutomaticWritePermit.Hold): read again, so what was just turned on is stopped too.
            try { return await TryPermitAutomaticWritesAsync(tenantId, permitted, actorUserId, reason, correlationId, cancellationToken); }
            catch (DbUpdateConcurrencyException) when (attempt < 5) { }
        }
    }

    private async Task<PlatformTenantChange> TryPermitAutomaticWritesAsync(Guid tenantId, bool permitted, Guid actorUserId, string reason, string correlationId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateTenantScope(tenantId);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (!await db.Tenants.AsNoTracking().AnyAsync(tenant => tenant.Id == tenantId && tenant.DeletionStartedAt == null, cancellationToken)) return PlatformTenantChange.NotFound;
        if (await HostWorkspace.IsHostAsync(db, tenantId, cancellationToken)) return PlatformTenantChange.Host;
        var settings = scope.ServiceProvider.GetRequiredService<TenantSettingStore>();
        var given = await settings.FindForWriteAsync(tenantId, AutomaticWritePermit.SettingKey, cancellationToken);
        if (permitted ? given is not null : given is null && await OpenAutomaticStores(db, tenantId).CountAsync(cancellationToken) == 0) return PlatformTenantChange.Already;
        TenantLifecycleService.Audit(db, tenantId, actorUserId, permitted ? TenantLifecycleService.AutomaticWritesPermittedAction : TenantLifecycleService.AutomaticWritesWithdrawnAction, reason, correlationId, timeProvider.GetUtcNow());
        if (permitted)
        {
            settings.Put(null, tenantId, AutomaticWritePermit.SettingKey, "true");
            return await settings.TrySaveAsync(cancellationToken) ? PlatformTenantChange.Done : PlatformTenantChange.Already;
        }
        if (given is not null) db.TenantSettings.Remove(given);
        await scope.ServiceProvider.GetRequiredService<IPriceStockMonitorService>().StopAllAutomaticWritesAsync(tenantId, actorUserId, correlationId, cancellationToken);
        return PlatformTenantChange.Done;
    }

    // A workspace the administrator works in is never closed from here, nor by a command: it ends his sessions, and an account without an open
    // workspace cannot sign in to open it again. The installation's own workspace never is either, whoever works in it.
    internal static async Task<bool> IsOwnAsync(AppDbContext db, Guid tenantId, CancellationToken cancellationToken) =>
        await HostWorkspace.IsHostAsync(db, tenantId, cancellationToken) || await db.TenantMemberships.AsNoTracking().AnyAsync(member => member.TenantId == tenantId && member.Status == RecordStatus.Active
            && db.PlatformAdministrators.Any(administrator => administrator.UserId == member.UserId && administrator.RevokedAt == null), cancellationToken);

    private async Task<PlatformTenantRow?> RowAsync(AppDbContext db, Guid tenantId, CancellationToken cancellationToken)
    {
        if (await db.Tenants.AsNoTracking().SingleOrDefaultAsync(tenant => tenant.Id == tenantId, cancellationToken) is not { } tenant) return null;
        var now = timeProvider.GetUtcNow();
        var members = await db.TenantMemberships.AsNoTracking().Where(member => member.TenantId == tenantId && member.Status == RecordStatus.Active)
            .Join(db.Users.AsNoTracking(), member => member.UserId, user => user.Id, (member, user) => new { member.Role, member.CreatedAt, user.DisplayName, user.Email, user.LastLoginAt }).ToListAsync(cancellationToken);
        var owner = members.Where(member => member.Role == MembershipRole.Owner).OrderBy(member => member.CreatedAt).FirstOrDefault();
        var stores = await Stores(db, tenantId).Select(connection => new { connection.Id, connection.Status, connection.LastErrorCode }).ToListAsync(cancellationToken);
        var stalled = await StalledAsync(db, tenantId, now, cancellationToken);
        var lastOrderRead = await db.SyncCursors.AsNoTracking().Where(cursor => cursor.TenantId == tenantId && cursor.ResourceType == OrderReadStallPolicy.Resource).MaxAsync(cursor => cursor.LastSuccessAt, cancellationToken);
        var waiting = await db.IntegrationJobs.AsNoTracking().CountAsync(job => job.TenantId == tenantId && (job.Status == JobStatus.Pending || job.Status == JobStatus.RetryScheduled), cancellationToken);
        var state = tenant.DeletedAt is not null ? PlatformTenantStates.Deleted : tenant.DeletionStartedAt is not null ? PlatformTenantStates.Deleting
            : tenant.DeletionRequestedAt is not null ? PlatformTenantStates.DeletionWaits
            : tenant.Status != RecordStatus.Active ? PlatformTenantStates.Closed : tenant.SendHeldSince is not null ? PlatformTenantStates.ReadingOrders : PlatformTenantStates.Active;
        return new(tenant.Id, tenant.Code, tenant.DisplayName, state, await IsOwnAsync(db, tenantId, cancellationToken), owner?.DisplayName, owner?.Email, stores.Count,
            stores.Count(store => stalled.Contains(store.Id) || store.Status is ConnectionStatus.Active or ConnectionStatus.Verified && store.LastErrorCode is not null),
            members.Max(member => member.LastLoginAt), lastOrderRead, waiting, tenant.CreatedAt, tenant.Status == RecordStatus.Active ? null : tenant.ClosedAt,
            (await WorkspacePackageService.PackageOfAsync(db, tenant, cancellationToken))?.Name);
    }

    // The marketplace stores the workspace's own list shows; not the invoice provider, which reads no order.
    private static IQueryable<PlatformConnection> Stores(AppDbContext db, Guid tenantId) => db.PlatformConnections.AsNoTracking()
        .Where(connection => connection.TenantId == tenantId && connection.Status != ConnectionStatus.Hidden && connection.Status != ConnectionStatus.Deleted
            && OrderReadStallPolicy.MarketplacePlatforms.Contains(connection.PlatformCode));

    private static async Task<HashSet<Guid>> StalledAsync(AppDbContext db, Guid tenantId, DateTimeOffset now, CancellationToken cancellationToken) =>
        [.. (await OrderReadStalls.FindAsync(db, tenantId, now, cancellationToken)).Select(judged => judged.ConnectionId)];
}

public static class PlatformTenantStates
{
    public const string Active = "ACTIVE";
    public const string Closed = "CLOSED";
    // Closed, and to be deleted for good (TenantDeletionService): it waits for the night's backup and can be taken back; then it is under way; then gone.
    public const string DeletionWaits = "DELETION_WAITS";
    public const string Deleting = "DELETING";
    public const string Deleted = "DELETED";
    // Open again; it sends no stock, price or product until its stores' orders are read (Tenant.SendHeldSince).
    public const string ReadingOrders = "READING_ORDERS";
}

public enum PlatformTenantChange { Done, Already, NotFound, Own, StillRunning, BeingDeleted, NotClosed, WrongName, DeletionIsOff, Host }

// Own: a workspace the platform administrator works in; it cannot be closed. LastLoginAt: the last sign-in of any of its people, in whichever
// workspace. WaitingJobs: queued or waiting to retry. PackageName: null for the installation's own workspace, which has no package.
public sealed record PlatformTenantRow(Guid Id, string Code, string DisplayName, string State, bool Own, string? OwnerName, string? OwnerEmail, int Stores, int FailingStores,
    DateTimeOffset? LastLoginAt, DateTimeOffset? LastOrderReadAt, int WaitingJobs, DateTimeOffset CreatedAt, DateTimeOffset? ClosedAt, string? PackageName);
public sealed record PlatformTenantList(int Total, int Open, int Closed, int Failing, bool OpeningEnabled, bool DeletionEnabled, InstallationRoom Room, IReadOnlyList<PlatformTenantRow> Items);
public sealed record PlatformTenantStore(string PlatformCode, string DisplayName, string Status, string? ErrorCode, DateTimeOffset? LastOrderReadAt, bool OrderReadStalled);
public sealed record PlatformTenantQueue(string Status, int Count);
public sealed record PlatformTenantError(string Code, int Count, DateTimeOffset? LastAt);
public sealed record PlatformTenantEvent(string Action, string? Reason, string? ActorName, DateTimeOffset At);
public sealed record PlatformTenantOwner(Guid UserId, string DisplayName, string Email, bool LockedOut, bool PasswordChangePending, bool MfaEnabled, DateTimeOffset? LastLoginAt);
public sealed record PlatformTenantInvitedOwner(string DisplayName, string Email, DateTimeOffset InvitedAt, DateTimeOffset ExpiresAt, string? Code);
// PermittedAt: since when the workspace may switch its automatic price and stock sending on; null: it may not. OpenStores: how many of its stores have it on.
public sealed record PlatformTenantAutomaticWrites(DateTimeOffset? PermittedAt, int OpenStores);
// AutomaticWrites: null for the installation's own workspace, which needs no permit.
public sealed record PlatformTenantDetail(PlatformTenantRow Tenant, TenantPackageView? Package, IReadOnlyList<PlatformTenantOwner> Owners, IReadOnlyList<PlatformTenantInvitedOwner> InvitedOwners,
    IReadOnlyList<PlatformTenantStore> Stores, IReadOnlyList<PlatformTenantQueue> Queue, IReadOnlyList<PlatformTenantError> Errors, PlatformTenantAutomaticWrites? AutomaticWrites, IReadOnlyList<PlatformTenantEvent> History);
