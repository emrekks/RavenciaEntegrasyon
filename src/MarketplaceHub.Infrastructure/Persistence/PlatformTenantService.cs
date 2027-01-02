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
// a code the panel knows only (PlatformTenantProblems), since an error text may hold an order number or a buyer's name.
public sealed partial class PlatformTenantService(IServiceScopeFactory scopes, TimeProvider timeProvider, IConfiguration configuration, TenantHealthReader health, PlatformTenantProblemCounts counts, ISignInBlocks? blocks = null)
{
    internal const string OtherError = PlatformProblemCodes.Other;
    private const int HistoryRows = 50;

    public async Task<PlatformTenantList> ListAsync(CancellationToken cancellationToken)
    {
        List<Guid> ids;
        await using (var scope = scopes.CreateAsyncScope())
            ids = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Tenants.AsNoTracking().OrderBy(tenant => tenant.CreatedAt).ThenBy(tenant => tenant.Id).Select(tenant => tenant.Id).ToListAsync(cancellationToken);
        var rows = new List<PlatformTenantRow>(ids.Count);
        foreach (var id in ids)
        {
            await using var scope = scopes.CreateTenantScope(id);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            if (await db.Tenants.AsNoTracking().SingleOrDefaultAsync(tenant => tenant.Id == id, cancellationToken) is not { } tenant) continue;
            // A closed one has none (PlatformTenantProblems).
            var problems = tenant.Status != RecordStatus.Active ? 0 : await counts.GetOrJudgeAsync(id, () => CountAsync(db, tenant, cancellationToken), cancellationToken);
            rows.Add(await RowAsync(db, tenant, problems, cancellationToken));
        }
        var closed = rows.Count(row => row.ClosedAt is not null);
        return new(rows.Count, rows.Count - closed, closed, rows.Count(row => row.Problems > 0),
            PlatformTenantOwnerService.IsOpeningOn(configuration), TenantDeletionService.IsOn(configuration), SupportSessionService.IsOn(configuration), await health.RoomAsync(cancellationToken), rows);
    }

    private async Task<int> CountAsync(AppDbContext db, Tenant tenant, CancellationToken cancellationToken) =>
        (await PlatformTenantProblems.ReadAsync(db, tenant, blocks, timeProvider.GetUtcNow(), cancellationToken, countOnly: true)).Count;

    public async Task<PlatformTenantDetail?> DetailAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateTenantScope(tenantId);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (await db.Tenants.AsNoTracking().SingleOrDefaultAsync(entry => entry.Id == tenantId, cancellationToken) is not { } tenant) return null;
        var now = timeProvider.GetUtcNow();
        var judged = await PlatformTenantProblems.ReadAsync(db, tenant, blocks, now, cancellationToken);
        counts.Set(tenantId, judged.Count);
        var row = await RowAsync(db, tenant, judged.Count, cancellationToken);
        var history = await (
                from log in db.AuditLogs.AsNoTracking()
                where log.TenantId == tenantId && log.TargetType == nameof(Tenant) && TenantLifecycleService.PlatformActions.Contains(log.Action)
                orderby log.CreatedAt descending
                select new PlatformTenantEvent(log.Action, log.Reason, db.Users.Where(user => user.Id == log.ActorUserId).Select(user => user.DisplayName).FirstOrDefault(), log.CreatedAt))
            .Take(HistoryRows).ToListAsync(cancellationToken);
        var blocked = judged.Problems.Where(problem => problem.Kind == PlatformProblemKinds.OwnerLocked).Select(problem => problem.OwnerUserId!.Value).ToArray();
        var owners = await db.TenantMemberships.AsNoTracking().Where(member => member.TenantId == tenantId && member.Role == MembershipRole.Owner && member.Status == RecordStatus.Active).OrderBy(member => member.CreatedAt)
            .Join(db.Users.AsNoTracking(), member => member.UserId, user => user.Id, (member, user) =>
                new PlatformTenantOwner(user.Id, user.DisplayName, user.Email!, blocked.Contains(user.Id) || user.LockoutEnd != null && user.LockoutEnd > now, user.ForcePasswordChange,
                db.UserSecurities.Any(security => security.UserId == user.Id && security.TotpState == TotpState.Enabled), user.LastLoginAt)).ToListAsync(cancellationToken);
        // One that was declined looks like one that waits, as it does to every inviter.
        var hasher = scope.ServiceProvider.GetRequiredService<TokenHasher>();
        var invited = (await db.TenantInvitations.AsNoTracking().Where(invitation => invitation.TenantId == tenantId && invitation.Role == MembershipRole.Owner).OrderBy(invitation => invitation.CreatedAt).ToListAsync(cancellationToken))
            .Select(invitation => new PlatformTenantInvitedOwner(invitation.DisplayName, invitation.Email, invitation.CreatedAt, invitation.ExpiresAt, invitation.ExpiresAt <= now ? null : InvitationCode.Of(hasher, invitation))).ToList();
        return new(row, await WorkspacePackageService.OfAsync(db, tenant, now, cancellationToken), owners, invited, judged.Problems, judged.Stores, history);
    }

    // Of another workspace only a code is told, never a sentence stored in its place.
    internal static string? CodeOnly(string? stored) => stored is null || CodeShape().IsMatch(stored) ? stored : OtherError;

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

    // The name alone: its short name (Code) stays, which commands and file names use. Nothing on the server keeps a copy of the name; every
    // reader takes it from the row. It is written over the version the administrator read. The history shows the old name beside the new one; a reason that no longer fits after them is cut.
    public async Task<PlatformTenantChange> RenameAsync(Guid tenantId, long version, string name, Guid actorUserId, string reason, string correlationId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateTenantScope(tenantId);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await TenantReopening.Locked(db, tenantId).SingleOrDefaultAsync(cancellationToken) is not { } tenant) return PlatformTenantChange.NotFound;
        // Its deletion was asked for under the name it has.
        if (tenant.DeletionRequestedAt is not null) return PlatformTenantChange.BeingDeleted;
        if (tenant.Version != version) return PlatformTenantChange.Stale;
        if (string.Equals(tenant.DisplayName, name, StringComparison.Ordinal)) return PlatformTenantChange.Already;
        var now = timeProvider.GetUtcNow();
        TenantLifecycleService.Audit(db, tenantId, actorUserId, TenantLifecycleService.RenamedAction, CatalogText.Truncate($"Eski adı: {tenant.DisplayName}, yeni adı: {name}. {reason}", 512), correlationId, now);
        (tenant.DisplayName, tenant.UpdatedAt) = (name, now);
        tenant.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return PlatformTenantChange.Done;
    }

    // A workspace the administrator works in is never closed from here, nor by a command: it ends his sessions, and an account without an open
    // workspace cannot sign in to open it again. The installation's own workspace never is either, whoever works in it.
    internal static async Task<bool> IsOwnAsync(AppDbContext db, Guid tenantId, CancellationToken cancellationToken) =>
        await HostWorkspace.IsHostAsync(db, tenantId, cancellationToken) || await db.TenantMemberships.AsNoTracking().AnyAsync(member => member.TenantId == tenantId && member.Status == RecordStatus.Active
            && db.PlatformAdministrators.Any(administrator => administrator.UserId == member.UserId && administrator.RevokedAt == null), cancellationToken);

    private static async Task<PlatformTenantRow> RowAsync(AppDbContext db, Tenant tenant, int problems, CancellationToken cancellationToken)
    {
        var tenantId = tenant.Id;
        var members = await db.TenantMemberships.AsNoTracking().Where(member => member.TenantId == tenantId && member.Status == RecordStatus.Active)
            .Join(db.Users.AsNoTracking(), member => member.UserId, user => user.Id, (member, user) => new { member.Role, member.CreatedAt, user.DisplayName, user.Email, user.LastLoginAt }).ToListAsync(cancellationToken);
        var owner = members.Where(member => member.Role == MembershipRole.Owner).OrderBy(member => member.CreatedAt).FirstOrDefault();
        // As the package's limit counts them, so the list, the window and the firm's own Paketim show one number.
        var stores = (int)await TenantQuotas.UsedAsync(db, tenantId, TenantQuotaKind.Stores, default, cancellationToken);
        var lastOrderRead = await db.SyncCursors.AsNoTracking().Where(cursor => cursor.TenantId == tenantId && cursor.ResourceType == OrderReadStallPolicy.Resource).MaxAsync(cursor => cursor.LastSuccessAt, cancellationToken);
        // A job between two slices is running, not waiting.
        var waiting = await db.IntegrationJobs.AsNoTracking().CountAsync(job => job.TenantId == tenantId
            && (job.Status == JobStatus.Pending || job.Status == JobStatus.RetryScheduled && job.LastErrorCode != JobExecutionResult.ContinueCode), cancellationToken);
        var state = tenant.DeletedAt is not null ? PlatformTenantStates.Deleted : tenant.DeletionStartedAt is not null ? PlatformTenantStates.Deleting
            : tenant.DeletionRequestedAt is not null ? PlatformTenantStates.DeletionWaits
            : tenant.Status != RecordStatus.Active ? PlatformTenantStates.Closed : tenant.SendHeldSince is not null ? PlatformTenantStates.ReadingOrders : PlatformTenantStates.Active;
        return new(tenant.Id, tenant.Code, tenant.DisplayName, state, await IsOwnAsync(db, tenantId, cancellationToken), owner?.DisplayName, owner?.Email, stores, problems,
            members.Max(member => member.LastLoginAt), lastOrderRead, waiting, tenant.CreatedAt, tenant.Status == RecordStatus.Active ? null : tenant.ClosedAt,
            (await WorkspacePackageService.PackageOfAsync(db, tenant, cancellationToken))?.Name, tenant.Version);
    }

    // The marketplace stores the workspace's own list shows; not the invoice provider, which reads no order.
    internal static IQueryable<PlatformConnection> Stores(AppDbContext db, Guid tenantId) => db.PlatformConnections.AsNoTracking()
        .Where(connection => connection.TenantId == tenantId && connection.Status != ConnectionStatus.Hidden && connection.Status != ConnectionStatus.Deleted
            && OrderReadStallPolicy.MarketplacePlatforms.Contains(connection.PlatformCode));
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

public enum PlatformTenantChange { Done, Already, NotFound, Own, StillRunning, BeingDeleted, NotClosed, WrongName, DeletionIsOff, Stale }

// Own: a workspace the platform administrator works in; it cannot be closed. LastLoginAt: the last sign-in of any of its people, in whichever
// workspace. Problems: what the window lists under Dikkat İsteyenler, less what passes by itself (PlatformTenantProblems.Judged.Count).
// WaitingJobs: queued, waiting for the marketplace or waiting to retry; not one between two slices, which is running. PackageName: null for the
// installation's own workspace, which has no package. Version: what a new name is written over.
public sealed record PlatformTenantRow(Guid Id, string Code, string DisplayName, string State, bool Own, string? OwnerName, string? OwnerEmail, int Stores, int Problems,
    DateTimeOffset? LastLoginAt, DateTimeOffset? LastOrderReadAt, int WaitingJobs, DateTimeOffset CreatedAt, DateTimeOffset? ClosedAt, string? PackageName, long Version);
public sealed record PlatformTenantList(int Total, int Open, int Closed, int Failing, bool OpeningEnabled, bool DeletionEnabled, bool SupportEnabled, InstallationRoom Room, IReadOnlyList<PlatformTenantRow> Items);
public sealed record PlatformTenantEvent(string Action, string? Reason, string? ActorName, DateTimeOffset At);
public sealed record PlatformTenantOwner(Guid UserId, string DisplayName, string Email, bool LockedOut, bool PasswordChangePending, bool MfaEnabled, DateTimeOffset? LastLoginAt);
public sealed record PlatformTenantInvitedOwner(string DisplayName, string Email, DateTimeOffset InvitedAt, DateTimeOffset ExpiresAt, string? Code);
public sealed record PlatformTenantDetail(PlatformTenantRow Tenant, TenantPackageView? Package, IReadOnlyList<PlatformTenantOwner> Owners, IReadOnlyList<PlatformTenantInvitedOwner> InvitedOwners,
    IReadOnlyList<PlatformTenantProblem> Problems, IReadOnlyList<PlatformTenantStore> Stores, IReadOnlyList<PlatformTenantEvent> History);
