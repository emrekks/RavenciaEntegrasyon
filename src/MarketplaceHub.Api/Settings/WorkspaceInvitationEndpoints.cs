using MarketplaceHub.Api.Common;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Api.Settings;

// API-GUVENLIK-6 (owner decision 16 Nov 2026): the invited side. Ayarlar › Kullanıcılar invites an existing account
// instead of adding it (UserManagementEndpoints.CreateAsync); the person sees the invitation after signing in to a
// workspace of their own and answers it here.
//   GET  /api/v1/auth/invitations                 the signed-in account's own unexpired invitations
//   POST /api/v1/auth/invitations/{id}/accept     Kabul Et, with the code the inviter told the person (InvitationCode): the membership
//                                                 is added; the workspace is chosen at sign-in, or, when the account had none to
//                                                 sign in to, the session goes on in it
//   POST /api/v1/auth/invitations/{id}/decline    Reddet: the invitation is removed
// Each takes a fully signed-in session (state Active) and touches only invitations addressed to that account. An
// invitation is a row of iam.tenant_invitations, never a membership, so until it is accepted no membership check (the
// sign-in's workspace list, the session's role, the realtime hub, the user guards) sees it.
public static class WorkspaceInvitationEndpoints
{
    public sealed record AcceptRequest(string? Code);

    public static IEndpointRouteBuilder MapWorkspaceInvitationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/auth/invitations").WithGates(ApiGate.Open, ApiGate.Open);
        group.MapGet("", ListAsync).Produces<IReadOnlyList<MyInvitationView>>();
        group.MapPost("/{id:guid}/accept", AcceptAsync).RequireRateLimiting(AuthEndpoints.StepRateLimit)
            .Idempotent("accepts the invitation once and removes it; a repeat finds no invitation (404) and changes nothing").Produces<InvitationAcceptedView>();
        group.MapPost("/{id:guid}/decline", DeclineAsync).RequireRateLimiting(AuthEndpoints.StepRateLimit)
            .Idempotent("removes the invitation; a repeat finds it removed").Produces(StatusCodes.Status204NoContent);
        return endpoints;
    }

    private static async Task<IResult> ListAsync(HttpContext http, AppDbContext db, TimeProvider time)
    {
        if (ActiveSession(http) is not { } session) return Refusal(http);
        var now = time.GetUtcNow();
        var rows = await (
            from invitation in db.TenantInvitations.AcrossTenants("TenantInvitation@WorkspaceInvitationEndpoints.ListAsync").AsNoTracking()
            where invitation.UserId == session.UserId && invitation.DeclinedAt == null && invitation.ExpiresAt > now
            join tenant in db.Tenants.AsNoTracking() on invitation.TenantId equals tenant.Id
            where tenant.Status == RecordStatus.Active
            select new
            {
                invitation.Id,
                tenant.DisplayName,
                InvitedBy = db.Users.Where(user => user.Id == invitation.InvitedByUserId).Select(user => user.DisplayName).FirstOrDefault(),
                invitation.Role,
                invitation.CreatedAt,
                invitation.ExpiresAt
            }).ToListAsync(http.RequestAborted);
        return Results.Ok(rows.OrderBy(x => x.CreatedAt).ThenBy(x => x.Id)
            .Select(x => new MyInvitationView(x.Id, x.DisplayName, x.InvitedBy ?? "Çalışma alanı yöneticisi", UserManagementEndpoints.RoleWire(x.Role), x.CreatedAt, x.ExpiresAt)).ToList());
    }

    private static async Task<IResult> AcceptAsync(Guid id, AcceptRequest? request, HttpContext http, AppDbContext db, TokenHasher hasher, TimeProvider time)
    {
        if (ActiveSession(http) is not { } session) return Refusal(http);
        var now = time.GetUtcNow();
        var invitation = await db.TenantInvitations.AcrossTenants("TenantInvitation@WorkspaceInvitationEndpoints.AcceptAsync").AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == id && x.UserId == session.UserId && x.DeclinedAt == null, http.RequestAborted);
        if (invitation is null) return NotFound();
        if (invitation.ExpiresAt <= now)
            return ApiProblems.Of(null, "INVITATION_EXPIRED", "Bu davetin süresi doldu; çalışma alanının yöneticisinden yeniden davet isteyin.", 409);
        if (!InvitationCode.Matches(hasher, invitation, request?.Code)) return ApiProblems.Of(null, "INVITATION_CODE_WRONG", "Davet kodu yanlış; kodu sizi davet eden kişiden isteyin.", 400);
        await using var transaction = await db.Database.BeginTransactionAsync(http.RequestAborted);
        // Held until this commits: a workspace that is being closed takes no member and no session after its sessions were ended.
        var tenant = await db.Tenants.FromSqlInterpolated($"SELECT * FROM iam.tenants WHERE \"Id\" = {invitation.TenantId} FOR SHARE").AsNoTracking().SingleOrDefaultAsync(http.RequestAborted);
        if (tenant?.Status != RecordStatus.Active) return ApiProblems.Of(null, "INVITATION_WORKSPACE_UNAVAILABLE", "Bu çalışma alanı artık kullanılmıyor.", 409);

        // The inviter's authority is checked again now, not only when the invitation was sent: a deactivated or demoted
        // inviter's invitations grant nothing (security review 16 Nov 2026). Their membership row is held FOR SHARE until
        // this commits, so a demotion running at the same moment waits and then sees the membership this one adds.
        if (!await InviterMayStillGrantAsync(db, invitation, http.RequestAborted))
        {
            await db.TenantInvitations.AcrossTenants("TenantInvitation@WorkspaceInvitationEndpoints.AcceptAsync").Where(x => x.Id == invitation.Id).ExecuteDeleteAsync(http.RequestAborted);
            Audit(db, http, invitation, session.UserId, UserManagementEndpoints.InvitationRevoked, now);
            await db.SaveChangesAsync(http.RequestAborted);
            await transaction.CommitAsync(http.RequestAborted);
            return ApiProblems.Of(null, "INVITATION_REVOKED", "Bu davet artık geçerli değil; davet eden kişinin yetkisi değişti. Çalışma alanının yöneticisinden yeniden davet isteyin.", 409);
        }
        // Removing the row is the claim: of two accepts at once only one removes it and adds the membership.
        if (await db.TenantInvitations.AcrossTenants("TenantInvitation@WorkspaceInvitationEndpoints.AcceptAsync").Where(x => x.Id == invitation.Id && x.UserId == session.UserId && x.DeclinedAt == null && x.ExpiresAt > now)
            .ExecuteDeleteAsync(http.RequestAborted) != 1)
            return NotFound();
        // A passive membership opens again: Etkinleştir sent the invitation for it (UserManagementEndpoints.ChangeStatusAsync), and Pasife Al removes
        // every older one. An active one made meanwhile is left as it is.
        var earlier = await db.TenantMemberships.AcrossTenants("TenantMembership@WorkspaceInvitationEndpoints.AcceptAsync").Where(x => x.TenantId == invitation.TenantId && x.UserId == session.UserId)
            .SingleOrDefaultAsync(http.RequestAborted);
        if (earlier is null)
            db.TenantMemberships.Add(new TenantMembership { Id = Guid.CreateVersion7(), TenantId = invitation.TenantId, UserId = session.UserId, Role = invitation.Role, CreatedAt = now, UpdatedAt = now });
        else if (earlier.Status != RecordStatus.Active)
        {
            // In the role it has now: a change of it meanwhile holds (ChangeRoleAsync keeps the invitation in step).
            (earlier.Status, earlier.UpdatedAt) = (RecordStatus.Active, now);
            earlier.BumpVersion();
        }
        Audit(db, http, invitation, session.UserId, UserManagementEndpoints.InvitationAccepted, now);
        // Signed in without a workspace (PendingInvitations): the session goes on in this one.
        session.TenantId ??= invitation.TenantId;
        await db.SaveChangesAsync(http.RequestAborted);
        await transaction.CommitAsync(http.RequestAborted);
        return Results.Ok(new InvitationAcceptedView(tenant.Id, tenant.DisplayName));
    }

    private static async Task<IResult> DeclineAsync(Guid id, HttpContext http, AppDbContext db, TimeProvider time)
    {
        if (ActiveSession(http) is not { } session) return Refusal(http);
        var invitation = await db.TenantInvitations.AcrossTenants("TenantInvitation@WorkspaceInvitationEndpoints.DeclineAsync").AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && x.UserId == session.UserId, http.RequestAborted);
        if (invitation is null) return Results.NoContent();
        var now = time.GetUtcNow();
        // The declined row stays (never shown to the invited person again, never acceptable) so that for
        // TenantInvitation.DeclineQuiet the same workspace cannot send it again at once: the prompt would reopen at every
        // sign-in. The inviter is answered as for a pending invitation and does not learn it was declined.
        if (await db.TenantInvitations.AcrossTenants("TenantInvitation@WorkspaceInvitationEndpoints.DeclineAsync").Where(x => x.Id == invitation.Id && x.UserId == session.UserId && x.DeclinedAt == null)
                .ExecuteUpdateAsync(x => x.SetProperty(i => i.DeclinedAt, now), http.RequestAborted) == 1)
        {
            Audit(db, http, invitation, session.UserId, UserManagementEndpoints.InvitationDeclined, now);
            await db.SaveChangesAsync(http.RequestAborted);
        }
        return Results.NoContent();
    }

    // The inviter still holds an active membership of this workspace, with an active account, in a role that may give the
    // invitation's role: an owner invitation takes an owner, any other an owner or an administrator. The platform administrator opens
    // workspaces without joining them: where they have no membership of any status, they may give any role as long as the right lasts.
    internal static async Task<bool> InviterMayStillGrantAsync(AppDbContext db, TenantInvitation invitation, CancellationToken cancellationToken)
    {
        if (invitation.InvitedByUserId == Guid.Empty) return false;
        var roles = await db.Database.SqlQuery<string>($"""
            SELECT CASE WHEN m."Status" = 'ACTIVE' AND u."Status" = 'ACTIVE' THEN m."Role" ELSE '' END AS "Value" FROM iam.tenant_memberships m JOIN iam.users u ON u."Id" = m."UserId"
            WHERE m."TenantId" = {invitation.TenantId} AND m."UserId" = {invitation.InvitedByUserId}
            FOR SHARE OF m
            """).ToListAsync(cancellationToken);
        if (roles.Count == 0)
            return await db.PlatformAdministrators.AnyAsync(x => x.UserId == invitation.InvitedByUserId && x.RevokedAt == null && db.Users.Any(user => user.Id == x.UserId && user.Status == "ACTIVE"), cancellationToken);
        if (roles is not [{ Length: > 0 }]) return false;
        var role = UserManagementEndpoints.ParseRole(roles[0]);
        return invitation.Role == MembershipRole.Owner ? role == MembershipRole.Owner : role is MembershipRole.Owner or MembershipRole.Administrator;
    }

    // The workspace that invited sees the answer in its own log; the invited account is the actor.
    private static void Audit(AppDbContext db, HttpContext http, TenantInvitation invitation, Guid userId, string action, DateTimeOffset now)
    {
        var detail = $"role={UserManagementEndpoints.RoleWire(invitation.Role)}; invitation={invitation.Id:D}; ip={http.Connection.RemoteIpAddress?.ToString() ?? "unknown"}";
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = invitation.TenantId,
            ActorUserId = userId,
            Action = action,
            TargetType = "User",
            TargetId = userId.ToString("D"),
            Reason = detail.Length > 512 ? detail[..512] : detail,
            CorrelationId = http.TraceIdentifier,
            CreatedAt = now
        });
    }

    private static UserSession? ActiveSession(HttpContext http) =>
        http.Items["UserSession"] is UserSession { State: SessionState.Active } session && (session.TenantId is null || http.User.FindFirst("tenant_id") is not null) ? session : null;

    // No session: signed out (401); a session still at the password or second-factor step: refused (403).
    private static IResult Refusal(HttpContext http) => http.Items["UserSession"] is null
        ? ApiProblems.Of(null, "AUTHENTICATION_REQUIRED", "Oturum bulunamadı.", 401)
        : ApiProblems.Of(null, "SESSION_STATE_FORBIDDEN", "Oturumun şu anki adımı bu işleme izin vermiyor.", 403);

    private static IResult NotFound() => ApiProblems.Of(null, "INVITATION_NOT_FOUND", "Davet bulunamadı; geri çekilmiş ya da yanıtlanmış olabilir.", 404);
}
