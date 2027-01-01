using System.Net.Mail;
using MarketplaceHub.Api.Common;
using MarketplaceHub.Api.Operations;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Identity;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Settings;

// Ayarlar › Kullanıcılar: the workspace's users, managed by the owner and administrators only
// (RoleAuthorizationMiddleware: every /api/v1/settings/users route is Elevated, reads included).
//   GET  /api/v1/settings/users                          name, e-mail, role, 2FA, last sign-in, state; pending invitations
//   POST /api/v1/settings/users                          add (Idempotency-Key): a new account gets a one-time password
//                                                        (shown once, changed at the first sign-in); an existing account
//                                                        is invited and joins only when it accepts with the invitation's
//                                                        code (API-GUVENLIK-6, InvitationCode)
//   DELETE /api/v1/settings/users/invitations/{id}       Daveti Geri Çek: the pending invitation is removed
//   PUT  /api/v1/settings/users/{id}/role                change the role in this workspace
//   PUT  /api/v1/settings/users/{id}/status              Pasife Al / Etkinleştir (the membership in this workspace); an account of another
//                                                       workspace too is invited back instead (200 with the code)
//   POST /api/v1/settings/users/{id}/password-reset      a new one-time password, sessions ended
//   POST /api/v1/settings/users/{id}/mfa-reset           authenticator and recovery codes removed, sessions ended
//   POST /api/v1/settings/users/{id}/sessions/revoke     Oturumları Kapat
// The panel sends no e-mail invitations (there is no mail service for users), so the one-time password is
// shown once to the person who made it, for them to hand over. Every change takes the caller's password (and
// authenticator code when it is on) again and is written to ops.audit_logs.
// Safety (UserManagementPolicy): nobody changes their own account here (Güvenlik is for that), an administrator
// cannot touch an owner or another administrator or make an owner, the last active owner is never demoted or
// disabled, and the account-wide resets (password, authenticator) are refused for an account that belongs to another
// workspace too.
public static class UserManagementEndpoints
{
    public const string Created = "USER_CREATED";
    // Written before invitations (16 Nov 2026) when an existing account was added at once; kept for reading old logs.
    public const string MembershipAdded = "USER_MEMBERSHIP_ADDED";
    public const string Invited = "USER_INVITED";
    public const string InvitationWithdrawn = "USER_INVITATION_WITHDRAWN";
    public const string InvitationAccepted = "USER_INVITATION_ACCEPTED";
    public const string InvitationDeclined = "USER_INVITATION_DECLINED";
    public const string InvitationRevoked = "USER_INVITATION_REVOKED";
    public const string RoleChanged = "USER_ROLE_CHANGED";
    public const string Disabled = "USER_DISABLED";
    public const string Enabled = "USER_ENABLED";
    public const string PasswordReset = "USER_PASSWORD_RESET";
    public const string MfaReset = "USER_MFA_RESET";
    public const string SessionsRevoked = "USER_SESSIONS_REVOKED";
    // An attempt the rules refused (UserManagementPolicy): who tried what on whom.
    public const string ChangeRefused = "USER_CHANGE_REFUSED";

    public sealed record CreateRequest(string? Email, string? DisplayName, string? Role, string? Password, string? Code = null, string? RecoveryCode = null);
    public sealed record RoleRequest(string? Role, string? Password, string? Code = null, string? RecoveryCode = null);
    public sealed record StatusRequest(bool Active, string? Password, string? Code = null, string? RecoveryCode = null);
    public sealed record ReauthRequest(string? Password, string? Code = null, string? RecoveryCode = null);

    public static IEndpointRouteBuilder MapUserManagementEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/settings/users").WithGates(ApiGate.Elevated, ApiGate.Elevated);
        group.MapGet("", ListAsync).Produces<TenantUsersView>();
        // A repeat with the same key is answered IDEMPOTENCY_RESPONSE_WITHHELD: the one-time password is never stored
        // for a replay (SecretResponseRoutes).
        group.MapPost("", CreateAsync).RequireRateLimiting(AuthEndpoints.StepRateLimit).RequireIdempotencyKey().Produces<AddedBody>();
        group.MapDelete("/invitations/{invitationId:guid}", WithdrawInvitationAsync).RequireRateLimiting(AuthEndpoints.StepRateLimit).Idempotent(WriteReasons.Removes).Produces(StatusCodes.Status204NoContent);
        group.MapPut("/{id:guid}/role", ChangeRoleAsync).RequireRateLimiting(AuthEndpoints.StepRateLimit).Idempotent("sets the role the body names").Produces(StatusCodes.Status204NoContent);
        group.MapPut("/{id:guid}/status", ChangeStatusAsync).RequireRateLimiting(AuthEndpoints.StepRateLimit)
            .Idempotent("sets the active state the body names; a second invitation is refused (409 INVITATION_PENDING)").Produces<AddedBody>().Produces(StatusCodes.Status204NoContent);
        group.MapPost("/{id:guid}/password-reset", ResetPasswordAsync).RequireRateLimiting(AuthEndpoints.StepRateLimit)
            .NotIdempotent("each call issues a new one-time temporary password and ends the user's sessions").Produces<TemporaryPasswordView>();
        group.MapPost("/{id:guid}/mfa-reset", ResetMfaAsync).RequireRateLimiting(AuthEndpoints.StepRateLimit).Idempotent("clears the user's second factor; a repeat finds it cleared").Produces(StatusCodes.Status204NoContent);
        group.MapPost("/{id:guid}/sessions/revoke", RevokeSessionsAsync).RequireRateLimiting(AuthEndpoints.StepRateLimit).Idempotent("ends the user's open sessions; a repeat ends none").Produces<SessionsRevokedView>();
        return endpoints;
    }

    private static async Task<IResult> ListAsync(HttpContext http, AppDbContext db, TokenHasher hasher, TimeProvider time)
    {
        if (Tenant(http) is not { } tenant) return ApiProblems.Unauthenticated(http);
        var now = time.GetUtcNow();
        var rows = await (
            from membership in db.TenantMemberships.AsNoTracking()
            where membership.TenantId == tenant.TenantId
            join user in db.Users.AsNoTracking() on membership.UserId equals user.Id
            select new
            {
                user.Id,
                user.DisplayName,
                user.Email,
                membership.Role,
                MembershipStatus = membership.Status,
                UserStatus = user.Status,
                user.LastLoginAt,
                user.LockoutEnd,
                user.ForcePasswordChange,
                user.CreatedAt,
                Totp = db.UserSecurities.Where(security => security.UserId == user.Id).Select(security => (TotpState?)security.TotpState).FirstOrDefault(),
                OpenSessions = db.UserSessions.Count(session => session.UserId == user.Id && session.TenantId == tenant.TenantId && session.State != SessionState.Revoked && session.ExpiresAt > now && session.AbsoluteExpiresAt > now)
            }).ToListAsync(http.RequestAborted);
        // A person who also belongs to another workspace: this one is told of the sign-ins into itself alone.
        var people = rows.Select(x => x.Id).ToList();
        var elsewhere = await db.TenantMemberships.AcrossTenants("TenantMembership@UserManagementEndpoints.ListAsync").AsNoTracking().Where(x => people.Contains(x.UserId) && x.TenantId != tenant.TenantId)
            .Select(x => x.UserId).Distinct().ToListAsync(http.RequestAborted);
        var signInsHere = elsewhere.Count == 0 ? [] : await db.UserSessions.AsNoTracking().Where(x => x.TenantId == tenant.TenantId && elsewhere.Contains(x.UserId))
            .GroupBy(x => x.UserId).Select(x => new { UserId = x.Key, At = x.Max(session => session.IssuedAt) }).ToDictionaryAsync(x => x.UserId, x => (DateTimeOffset?)x.At, http.RequestAborted);
        var items = rows
            .OrderBy(x => x.MembershipStatus == RecordStatus.Active ? 0 : 1).ThenBy(x => x.Role).ThenBy(x => x.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .Select(x => new
            {
                id = x.Id,
                displayName = x.DisplayName,
                email = x.Email,
                role = RoleWire(x.Role),
                active = x.MembershipStatus == RecordStatus.Active && x.UserStatus == "ACTIVE",
                lockedOut = x.LockoutEnd is { } end && end > now,
                mfaEnabled = x.Totp == TotpState.Enabled,
                passwordChangePending = x.ForcePasswordChange,
                lastLoginAt = elsewhere.Contains(x.Id) ? signInsHere.GetValueOrDefault(x.Id) : x.LastLoginAt,
                createdAt = x.CreatedAt,
                openSessions = x.OpenSessions,
                self = x.Id == tenant.UserId
            });
        // The code opens the firm to whoever has it, so a look at its panel (SupportView) does not show it.
        // The name and e-mail the inviter typed, not the account's own: the list tells nothing about the account.
        var invitationRows = await db.TenantInvitations.AsNoTracking().Where(x => x.TenantId == tenant.TenantId).ToListAsync(http.RequestAborted);
        var invitations = invitationRows
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id)
            .Select(x => new TenantInvitationView(x.Id, x.DisplayName, x.Email, RoleWire(x.Role), x.CreatedAt, x.ExpiresAt, x.ExpiresAt <= now,
                x.ExpiresAt <= now || SupportView.IsOpen || (x.Role == MembershipRole.Owner && !IsOwner(tenant)) ? null : InvitationCode.Of(hasher, x)));
        return Results.Ok(new { currentUserId = tenant.UserId, currentRole = tenant.Role, items, invitations });
    }

    // Withdrawing only takes back an offer that grants nothing yet, so it asks for no password; an administrator cannot
    // withdraw an invitation to the owner role, as they cannot change an owner.
    private static async Task<IResult> WithdrawInvitationAsync(Guid invitationId, HttpContext http, AppDbContext db, TimeProvider time)
    {
        if (Tenant(http) is not { } tenant) return ApiProblems.Unauthenticated(http);
        var invitation = await db.TenantInvitations.SingleOrDefaultAsync(x => x.Id == invitationId && x.TenantId == tenant.TenantId, http.RequestAborted);
        if (invitation is null) return Results.NoContent();
        if (invitation.Role == MembershipRole.Owner && !IsOwner(tenant)) return Refused("OWNER_PROTECTED", "Sahip rolündeki bir daveti yalnız bir sahip geri çekebilir.");
        var now = time.GetUtcNow();
        if (await db.TenantInvitations.Where(x => x.Id == invitation.Id).ExecuteDeleteAsync(http.RequestAborted) == 1)
        {
            Audit(db, http, tenant, InvitationWithdrawn, invitation.UserId, $"role={RoleWire(invitation.Role)}; invitation={invitation.Id:D}", now);
            await db.SaveChangesAsync(http.RequestAborted);
        }
        return Results.NoContent();
    }

    private static async Task<IResult> CreateAsync(CreateRequest request, HttpContext http, AppDbContext db, UserManager<ApplicationUser> users, IDataProtectionProvider protection, TotpService totp, TokenHasher hasher, TimeProvider time)
    {
        if (Tenant(http) is not { } tenant) return ApiProblems.Unauthenticated(http);
        if (RequireIdempotency(http) is { } missingKey) return missingKey;
        var email = request.Email?.Trim() ?? string.Empty;
        var displayName = TypedName.Clean(request.DisplayName);
        if (!IsEmail(email)) return Invalid("Geçerli bir e-posta adresi girin.");
        if (displayName.Length is 0 or > 160) return Invalid("Ad Soyad 1-160 karakter olmalıdır.");
        if (ParseRole(request.Role) is not { } role) return Invalid("Geçerli bir rol seçin.");
        if (role == MembershipRole.Owner && !IsOwner(tenant)) return Refused("OWNER_ROLE_RESERVED", "Sahip rolünü yalnız bir sahip verebilir.");
        if (await ReauthAsync(request.Password, request.Code, request.RecoveryCode, http, users, protection, totp, hasher, time) is { } refusal) return refusal;

        await using var place = await TenantQuotas.HoldAsync(db, tenant.TenantId, TenantQuotaKind.Users, http.RequestAborted);
        var now = time.GetUtcNow();
        var existing = await users.FindByEmailAsync(email);
        if (existing is not null)
        {
            if (await db.TenantMemberships.AnyAsync(x => x.TenantId == tenant.TenantId && x.UserId == existing.Id, http.RequestAborted))
                return Conflict("USER_ALREADY_MEMBER", "Bu e-posta adresiyle bir kullanıcı bu çalışma alanında zaten var.");
            // API-GUVENLIK-6 (owner decision 16 Nov 2026): an existing account is invited, never added. The invitation grants
            // nothing until the person accepts it after signing in (WorkspaceInvitationEndpoints).
            return await InviteAsync(existing.Id, email, displayName, role, tenant, http, db, hasher, now);
        }

        if (await TenantQuotas.RefusalAsync(db, tenant.TenantId, TenantQuotaKind.Users, 1, http.RequestAborted) is { } full) return Conflict(TenantQuotas.ReachedCode, full);
        await using var transaction = await db.Database.BeginTransactionAsync(http.RequestAborted);
        var (user, temporary, created) = await OneTimePassword.CreateAccountAsync(db, users, email, displayName, now);
        if (!created.Succeeded)
        {
            // An account made by someone else meanwhile: the answer does not say that an account exists (API-GUVENLIK-6).
            return created.Errors.Any(x => x.Code is "DuplicateEmail" or "DuplicateUserName")
                ? Conflict("USER_ADD_FAILED", "Kullanıcı şu anda eklenemedi; listeyi yenileyip yeniden deneyin.")
                : Invalid("Kullanıcı oluşturulamadı: " + string.Join(", ", created.Errors.Select(x => x.Code)));
        }
        db.TenantMemberships.Add(new TenantMembership { Id = Guid.CreateVersion7(), TenantId = tenant.TenantId, UserId = user.Id, Role = role, CreatedAt = now, UpdatedAt = now });
        Audit(db, http, tenant, Created, user.Id, $"role={RoleWire(role)}; one-time-password", now);
        await db.SaveChangesAsync(http.RequestAborted);
        await transaction.CommitAsync(http.RequestAborted);
        return AddedResponse(temporary);
    }

    // The invitation of an account that exists already: a new one, or its expired or long-declined row renewed in place. The caller holds the
    // users' quota (TenantQuotas.HoldAsync) and has asked for the password again.
    private static async Task<IResult> InviteAsync(Guid userId, string email, string displayName, MembershipRole role, TenantContext tenant, HttpContext http, AppDbContext db, TokenHasher hasher, DateTimeOffset now)
    {
        var invitation = await db.TenantInvitations.SingleOrDefaultAsync(x => x.TenantId == tenant.TenantId && x.UserId == userId, http.RequestAborted);
        // A declined invitation answers like a pending one for TenantInvitation.DeclineQuiet: the inviter does not learn
        // it was declined, and the invited person is not asked again at every sign-in.
        if (invitation is not null && (invitation.DeclinedAt is { } declined ? declined > now - TenantInvitation.DeclineQuiet : invitation.ExpiresAt > now))
            return Conflict("INVITATION_PENDING", "Bu e-posta adresine bu çalışma alanından gönderilmiş, yanıt bekleyen bir davet var.");
        // An invitation that still runs has its place already.
        if (invitation is null || invitation.ExpiresAt <= now)
            if (await TenantQuotas.RefusalAsync(db, tenant.TenantId, TenantQuotaKind.Users, 1, http.RequestAborted) is { } noPlace) return Conflict(TenantQuotas.ReachedCode, noPlace);
        if (invitation is null)
        {
            invitation = new TenantInvitation { Id = Guid.CreateVersion7(), TenantId = tenant.TenantId, UserId = userId, Email = email, DisplayName = displayName };
            db.TenantInvitations.Add(invitation);
        }
        // An expired (or long-declined) invitation is renewed in place: the same row, a new role, name and period.
        invitation.Role = role; invitation.Email = email; invitation.DisplayName = displayName; invitation.InvitedByUserId = tenant.UserId;
        invitation.CreatedAt = now; invitation.ExpiresAt = now.Add(TenantInvitation.Lifetime); invitation.DeclinedAt = null;
        Audit(db, http, tenant, Invited, userId, $"role={RoleWire(role)}; invitation={invitation.Id:D}; expires={invitation.ExpiresAt:O}", now);
        try { await db.SaveChangesAsync(http.RequestAborted); }
        catch (DbUpdateException) { return Conflict("USER_ADD_FAILED", "Kullanıcı şu anda eklenemedi; listeyi yenileyip yeniden deneyin."); }
        return AddedResponse(null, InvitationCode.Of(hasher, invitation));
    }

    // API-GUVENLIK-6: adding a user answers in one shape whether the e-mail was new or an existing account was invited:
    // no account id and no "existing account" flag. Only a new account carries the one-time password, because that is
    // how the inviter hands the new account over; so the body itself tells the inviter "an invitation was sent" (an
    // existing account) from "an account was made" (owner accepted, 16 Nov 2026). Nothing here hides that difference,
    // in the body or in timing; what stays hidden is the account itself, which joins nothing before it accepts.
    internal static IResult AddedResponse(string? temporaryPassword, string? invitationCode = null) => Results.Ok(new AddedBody(true, temporaryPassword, invitationCode));

    // InvitationCode: what the inviter tells the invited person, who types it to accept.
    internal sealed record AddedBody(bool Added, string? TemporaryPassword, string? InvitationCode);

    private static async Task<IResult> ChangeRoleAsync(Guid id, RoleRequest request, HttpContext http, AppDbContext db,
        UserManager<ApplicationUser> users, IDataProtectionProvider protection, TotpService totp, TokenHasher hasher, TimeProvider time,
        UserChangeRefusalLog refusals)
    {
        if (Tenant(http) is not { } tenant) return ApiProblems.Unauthenticated(http);
        if (ParseRole(request.Role) is not { } role) return Invalid("Geçerli bir rol seçin.");
        if (await TargetAsync(id, tenant, db, http) is not { } membership) return ApiProblems.NotFound(http, "Kullanıcı bulunamadı.");
        if (await RefuseAsync(refusals, http, tenant, membership, UserManagementAction.ChangeRole, time, role) is { } refused) return refused;
        if (membership.Role == role) return Results.NoContent();
        var ownerChange = UserManagementPolicy.TakesAwayAnOwner(UserManagementAction.ChangeRole, membership.Role, role);
        if (ownerChange && await IsLastActiveOwnerAsync(membership, db, http)) return Conflict("LAST_OWNER", "Çalışma alanının son etkin sahibinin rolü değiştirilemez.");
        if (await ReauthAsync(request.Password, request.Code, request.RecoveryCode, http, users, protection, totp, hasher, time) is { } refusal) return refusal;
        await using var transaction = ownerChange ? await LockMembershipsAsync(db, tenant.TenantId, http.RequestAborted) : await db.Database.BeginTransactionAsync(http.RequestAborted);
        if (ownerChange && await IsLastActiveOwnerAsync(membership, db, http)) return Conflict("LAST_OWNER", "Çalışma alanının son etkin sahibinin rolü değiştirilemez.");
        var now = time.GetUtcNow();
        var previous = membership.Role;
        membership.Role = role; membership.UpdatedAt = now; membership.BumpVersion();
        // A passive person who was asked to accept again comes back in the role he has now.
        await db.TenantInvitations.Where(x => x.TenantId == tenant.TenantId && x.UserId == membership.UserId).ExecuteUpdateAsync(x => x.SetProperty(i => i.Role, role), http.RequestAborted);
        var revoked = UserManagementPolicy.EndsSessions(UserManagementAction.ChangeRole, previous, role) ? await RevokeWorkspaceSessionsAsync(membership.UserId, tenant.TenantId, db, now, http.RequestAborted) : default;
        Audit(db, http, tenant, RoleChanged, membership.UserId, $"from={RoleWire(previous)}; to={RoleWire(role)}; {revoked}", now);
        // Security review 16 Nov 2026: invitations the user can no longer give stop with the demotion. Below the elevated
        // roles all of them; an owner made administrator, those to the owner role.
        if (role is not (MembershipRole.Owner or MembershipRole.Administrator))
            await WithdrawInvitationsOfAsync(db, http, tenant, membership.UserId, ownerOnly: false, "inviter-demoted", now);
        else if (role == MembershipRole.Administrator && previous == MembershipRole.Owner)
            await WithdrawInvitationsOfAsync(db, http, tenant, membership.UserId, ownerOnly: true, "inviter-demoted", now);
        await db.SaveChangesAsync(http.RequestAborted);
        await transaction.CommitAsync(http.RequestAborted);
        return Results.NoContent();
    }

    private static async Task<IResult> ChangeStatusAsync(Guid id, StatusRequest request, HttpContext http, AppDbContext db,
        UserManager<ApplicationUser> users, IDataProtectionProvider protection, TotpService totp, TokenHasher hasher, TimeProvider time,
        UserChangeRefusalLog refusals, TenantSecurityPolicy securityPolicy)
    {
        if (Tenant(http) is not { } tenant) return ApiProblems.Unauthenticated(http);
        if (await TargetAsync(id, tenant, db, http) is not { } membership) return ApiProblems.NotFound(http, "Kullanıcı bulunamadı.");
        var action = request.Active ? UserManagementAction.Enable : UserManagementAction.Disable;
        if (await RefuseAsync(refusals, http, tenant, membership, action, time) is { } refused) return refused;
        var target = request.Active ? RecordStatus.Active : RecordStatus.Disabled;
        if (membership.Status == target) return Results.NoContent();
        await using var place = request.Active ? await TenantQuotas.HoldAsync(db, tenant.TenantId, TenantQuotaKind.Users, http.RequestAborted) : null;
        // An account with a membership anywhere else, active or not, is not opened here by this workspace alone: while it was passive here, that
        // other workspace could have reset its password (SharedAccountAsync counted no active membership), and whoever did would come in as the
        // person. He accepts with the invitation's code, as when he was added (owner, 1 Jan 2027).
        if (request.Active && await SharedAccountAsync(membership, db, http, activeOnly: false))
        {
            if (await ReauthAsync(request.Password, request.Code, request.RecoveryCode, http, users, protection, totp, hasher, time) is { } refusedInvitation) return refusedInvitation;
            return await users.FindByIdAsync(membership.UserId.ToString()) is { Email: { Length: > 0 } email } person
                ? await InviteAsync(person.Id, email, person.DisplayName, membership.Role, tenant, http, db, hasher, time.GetUtcNow())
                : ApiProblems.NotFound(http, "Kullanıcı bulunamadı.");
        }
        if (request.Active && await TenantQuotas.RefusalAsync(db, tenant.TenantId, TenantQuotaKind.Users, 1, http.RequestAborted) is { } full) return Conflict(TenantQuotas.ReachedCode, full);
        // Without a working membership the account that manages every workspace could not sign in at all, and nobody but that other owner could undo it.
        if (!request.Active && await securityPolicy.IsPlatformAdministratorsLastWorkspaceAsync(membership.UserId, tenant.TenantId, http.RequestAborted))
            return Conflict("USER_IS_PLATFORM_ADMINISTRATOR", "Bu hesap Admin Paneli'ni yönetiyor ve girebildiği tek çalışma alanı burası; pasife alınamaz.");
        var ownerChange = UserManagementPolicy.TakesAwayAnOwner(action, membership.Role, null);
        if (ownerChange && await IsLastActiveOwnerAsync(membership, db, http)) return Conflict("LAST_OWNER", "Çalışma alanının son etkin sahibi pasife alınamaz.");
        if (await ReauthAsync(request.Password, request.Code, request.RecoveryCode, http, users, protection, totp, hasher, time) is { } refusal) return refusal;
        await using var transaction = ownerChange ? await LockMembershipsAsync(db, tenant.TenantId, http.RequestAborted) : await db.Database.BeginTransactionAsync(http.RequestAborted);
        if (ownerChange && await IsLastActiveOwnerAsync(membership, db, http)) return Conflict("LAST_OWNER", "Çalışma alanının son etkin sahibi pasife alınamaz.");
        var now = time.GetUtcNow();
        membership.Status = target; membership.UpdatedAt = now; membership.BumpVersion();
        var revoked = request.Active ? default : await RevokeWorkspaceSessionsAsync(membership.UserId, tenant.TenantId, db, now, http.RequestAborted);
        // And so do the push notifications of this workspace on all the user's phones, one of an unknown session included.
        if (!request.Active) revoked = revoked with { Phones = revoked.Phones + await PushDeviceStore.RemoveForUserAsync(db, membership.UserId, tenant.TenantId, http.RequestAborted) };
        Audit(db, http, tenant, request.Active ? Enabled : Disabled, membership.UserId, request.Active ? "membership-active" : $"membership-disabled; {revoked}", now);
        // Security review 16 Nov 2026: a deactivated user's outstanding invitations stop with them.
        if (!request.Active) await WithdrawInvitationsOfAsync(db, http, tenant, membership.UserId, ownerOnly: false, "inviter-disabled", now);
        // Accepting one opens the membership again (WorkspaceInvitationEndpoints), so none older than this may stay.
        if (!request.Active) await db.TenantInvitations.Where(x => x.TenantId == tenant.TenantId && x.UserId == membership.UserId).ExecuteDeleteAsync(http.RequestAborted);
        await db.SaveChangesAsync(http.RequestAborted);
        await transaction.CommitAsync(http.RequestAborted);
        return Results.NoContent();
    }

    private static async Task<IResult> ResetPasswordAsync(Guid id, ReauthRequest request, HttpContext http, AppDbContext db,
        UserManager<ApplicationUser> users, IDataProtectionProvider protection, TotpService totp, TokenHasher hasher, TimeProvider time,
        UserChangeRefusalLog refusals, TenantSecurityPolicy securityPolicy)
    {
        if (Tenant(http) is not { } tenant) return ApiProblems.Unauthenticated(http);
        if (await TargetAsync(id, tenant, db, http) is not { } membership) return ApiProblems.NotFound(http, "Kullanıcı bulunamadı.");
        if (await RefuseAsync(refusals, http, tenant, membership, UserManagementAction.ResetPassword, time) is { } refused) return refused;
        if (await SharedAccountAsync(membership, db, http)) return Conflict("USER_IN_OTHER_WORKSPACE", "Bu hesap başka bir çalışma alanına da üye; parolası buradan sıfırlanamaz.");
        // The account that manages every workspace is not recovered from inside one: another owner here who reset its password or second factor
        // could sign in as it. The server's own command does it (identity reset-password, reset-mfa).
        if (await securityPolicy.IsPlatformAdministratorAsync(membership.UserId, http.RequestAborted)) return Conflict("USER_IS_PLATFORM_ADMINISTRATOR", "Bu hesap Admin Paneli'ni yönetiyor; parolası buradan sıfırlanamaz.");
        if (await ReauthAsync(request.Password, request.Code, request.RecoveryCode, http, users, protection, totp, hasher, time) is { } refusal) return refusal;
        var user = await users.FindByIdAsync(membership.UserId.ToString());
        if (user is null) return ApiProblems.NotFound(http, "Kullanıcı bulunamadı.");
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(http.RequestAborted);
        var (temporary, revoked, errors) = await OneTimePassword.ResetAsync(db, users, user, now, http.RequestAborted);
        if (temporary is null) return Invalid("Parola sıfırlanamadı: " + string.Join(", ", errors.Select(x => x.Code)));
        Audit(db, http, tenant, PasswordReset, user.Id, $"one-time-password; {revoked}", now);
        await db.SaveChangesAsync(http.RequestAborted);
        await transaction.CommitAsync(http.RequestAborted);
        return Results.Ok(new { temporaryPassword = temporary });
    }

    private static async Task<IResult> ResetMfaAsync(Guid id, ReauthRequest request, HttpContext http, AppDbContext db,
        UserManager<ApplicationUser> users, IDataProtectionProvider protection, TotpService totp, TokenHasher hasher, TimeProvider time,
        UserChangeRefusalLog refusals, TenantSecurityPolicy securityPolicy)
    {
        if (Tenant(http) is not { } tenant) return ApiProblems.Unauthenticated(http);
        if (await TargetAsync(id, tenant, db, http) is not { } membership) return ApiProblems.NotFound(http, "Kullanıcı bulunamadı.");
        if (await RefuseAsync(refusals, http, tenant, membership, UserManagementAction.ResetMfa, time) is { } refused) return refused;
        if (await SharedAccountAsync(membership, db, http)) return Conflict("USER_IN_OTHER_WORKSPACE", "Bu hesap başka bir çalışma alanına da üye; iki adımlı doğrulaması buradan sıfırlanamaz.");
        if (await securityPolicy.IsPlatformAdministratorAsync(membership.UserId, http.RequestAborted)) return Conflict("USER_IS_PLATFORM_ADMINISTRATOR", "Bu hesap Admin Paneli'ni yönetiyor; iki adımlı doğrulaması buradan sıfırlanamaz.");
        if (await ReauthAsync(request.Password, request.Code, request.RecoveryCode, http, users, protection, totp, hasher, time) is { } refusal) return refusal;
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(http.RequestAborted);
        var user = await db.Users.SingleAsync(x => x.Id == membership.UserId, http.RequestAborted);
        var revoked = await SecondFactorReset.ClearAsync(db, user, now, http.RequestAborted);
        Audit(db, http, tenant, MfaReset, user.Id, $"authenticator-and-recovery-codes-removed; {revoked}", now);
        await db.SaveChangesAsync(http.RequestAborted);
        await transaction.CommitAsync(http.RequestAborted);
        return Results.NoContent();
    }

    private static async Task<IResult> RevokeSessionsAsync(Guid id, ReauthRequest request, HttpContext http, AppDbContext db,
        UserManager<ApplicationUser> users, IDataProtectionProvider protection, TotpService totp, TokenHasher hasher, TimeProvider time,
        UserChangeRefusalLog refusals)
    {
        if (Tenant(http) is not { } tenant) return ApiProblems.Unauthenticated(http);
        if (await TargetAsync(id, tenant, db, http) is not { } membership) return ApiProblems.NotFound(http, "Kullanıcı bulunamadı.");
        if (await RefuseAsync(refusals, http, tenant, membership, UserManagementAction.RevokeSessions, time) is { } refused) return refused;
        if (await ReauthAsync(request.Password, request.Code, request.RecoveryCode, http, users, protection, totp, hasher, time) is { } refusal) return refusal;
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(http.RequestAborted);
        var revoked = await RevokeWorkspaceSessionsAsync(membership.UserId, tenant.TenantId, db, now, http.RequestAborted);
        Audit(db, http, tenant, SessionsRevoked, membership.UserId, revoked.ToString(), now);
        await db.SaveChangesAsync(http.RequestAborted);
        await transaction.CommitAsync(http.RequestAborted);
        return Results.Ok(new { revoked = revoked.Sessions });
    }

    // Removes the inviter's outstanding (not declined) invitations of this workspace, each audited as withdrawn. Declined
    // rows stay: they only hold the re-invite quiet period and grant nothing.
    private static async Task<int> WithdrawInvitationsOfAsync(AppDbContext db, HttpContext http, TenantContext actor, Guid inviterId, bool ownerOnly, string reason, DateTimeOffset now)
    {
        var outstanding = await db.TenantInvitations
            .Where(x => x.TenantId == actor.TenantId && x.InvitedByUserId == inviterId && x.DeclinedAt == null && (!ownerOnly || x.Role == MembershipRole.Owner))
            .ToListAsync(http.RequestAborted);
        foreach (var invitation in outstanding)
        {
            db.TenantInvitations.Remove(invitation);
            Audit(db, http, actor, InvitationWithdrawn, invitation.UserId, $"role={RoleWire(invitation.Role)}; invitation={invitation.Id:D}; {reason}; inviter={inviterId:D}", now);
        }
        return outstanding.Count;
    }

    // Who may change whom (UserManagementPolicy), before anything is checked or counted. A refusal is recorded in
    // ops.audit_logs too: an attempt on an account the caller may not change is worth seeing afterwards.
    private static async Task<IResult?> RefuseAsync(UserChangeRefusalLog refusals, HttpContext http, TenantContext actor, TenantMembership target, UserManagementAction action, TimeProvider time, MembershipRole? newRole = null)
    {
        if (UserManagementPolicy.Decide(actor.Role, target.UserId == actor.UserId, target.Role, action, newRole) is not { } refusal) return null;
        var to = newRole is { } role ? $"; to={RoleWire(role)}" : string.Empty;
        await refusals.RecordAsync(AuditEntry(http, actor, ChangeRefused, target.UserId, $"action={action}; code={refusal.Code}; target-role={RoleWire(target.Role)}{to}", time.GetUtcNow()), http.RequestAborted);
        return Refused(refusal.Code, refusal.Message);
    }

    private static Task<TenantMembership?> TargetAsync(Guid userId, TenantContext tenant, AppDbContext db, HttpContext http) =>
        db.TenantMemberships.SingleOrDefaultAsync(x => x.TenantId == tenant.TenantId && x.UserId == userId, http.RequestAborted);

    // API-GUVENLIK-5: demoting or disabling an owner re-checks "another active owner remains" under a lock on the
    // workspace's memberships, held until the change commits. Two owners demoting each other at once used to pass the
    // check both (it ran before the seconds-long re-authentication) and leave the workspace without an owner; now the
    // second waits for the first and sees its result. The rows are locked in one order, so two changes cannot deadlock.
    private static async Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction> LockMembershipsAsync(AppDbContext db, Guid tenantId, CancellationToken cancellationToken)
    {
        var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM iam.tenant_memberships WHERE \"TenantId\" = {tenantId} ORDER BY \"Id\" FOR UPDATE", cancellationToken);
        return transaction;
    }

    // An active owner is one whose membership and account are both active.
    private static async Task<bool> IsLastActiveOwnerAsync(TenantMembership membership, AppDbContext db, HttpContext http) =>
        !await db.TenantMemberships.AnyAsync(x => x.TenantId == membership.TenantId && x.UserId != membership.UserId && x.Role == MembershipRole.Owner && x.Status == RecordStatus.Active
            && db.Users.Any(user => user.Id == x.UserId && user.Status == "ACTIVE"), http.RequestAborted);

    private static Task<bool> SharedAccountAsync(TenantMembership membership, AppDbContext db, HttpContext http, bool activeOnly = true) =>
        db.TenantMemberships.AcrossTenants("TenantMembership@UserManagementEndpoints.SharedAccountAsync")
            .AnyAsync(x => x.UserId == membership.UserId && x.TenantId != membership.TenantId && (!activeOnly || x.Status == RecordStatus.Active), http.RequestAborted);

    // Sessions in this workspace, and those still before a workspace was chosen, with the phones they registered. A session keeps its
    // workspace for life, so the user's sessions and phones in another workspace stay.
    private static async Task<SessionEnd> RevokeWorkspaceSessionsAsync(Guid userId, Guid tenantId, AppDbContext db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var open = db.UserSessions.Where(x => x.UserId == userId && (x.TenantId == tenantId || x.TenantId == null) && x.State != SessionState.Revoked);
        var ids = await open.Select(x => x.Id).ToListAsync(cancellationToken);
        var ended = await open.Where(x => ids.Contains(x.Id))
            .ExecuteUpdateAsync(x => x.SetProperty(s => s.State, SessionState.Revoked).SetProperty(s => s.RevokedAt, now), cancellationToken);
        return await SessionEnd.WithPhonesAsync(db, userId, ids, ended, cancellationToken);
    }

    private static Task<IResult?> ReauthAsync(string? password, string? code, string? recoveryCode, HttpContext http, UserManager<ApplicationUser> users, IDataProtectionProvider protection, TotpService totp, TokenHasher hasher, TimeProvider time) =>
        AuthEndpoints.ReauthenticateAsync(new AuthEndpoints.ReauthenticateRequest(password ?? string.Empty, code, recoveryCode), http, users, protection, totp, hasher, time);

    private static void Audit(AppDbContext db, HttpContext http, TenantContext actor, string action, Guid targetUserId, string reason, DateTimeOffset now) =>
        db.AuditLogs.Add(AuditEntry(http, actor, action, targetUserId, reason, now));

    private static AuditLog AuditEntry(HttpContext http, TenantContext actor, string action, Guid targetUserId, string reason, DateTimeOffset now)
    {
        var detail = $"{reason}; ip={http.Connection.RemoteIpAddress?.ToString() ?? "unknown"}";
        return new AuditLog
        {
            TenantId = actor.TenantId,
            ActorUserId = actor.UserId,
            Action = action,
            TargetType = "User",
            TargetId = targetUserId.ToString("D"),
            Reason = detail.Length > 512 ? detail[..512] : detail,
            CorrelationId = http.TraceIdentifier,
            CreatedAt = now
        };
    }

    internal static MembershipRole? ParseRole(string? role) => role?.Trim().Replace("_", string.Empty, StringComparison.Ordinal).ToUpperInvariant() switch
    {
        "OWNER" => MembershipRole.Owner,
        "ADMINISTRATOR" => MembershipRole.Administrator,
        "OPERATIONS" => MembershipRole.Operations,
        "ACCOUNTING" => MembershipRole.Accounting,
        "READONLY" => MembershipRole.ReadOnly,
        _ => null
    };

    internal static string RoleWire(MembershipRole role) => role.ToString().ToUpperInvariant();

    private static bool IsOwner(TenantContext tenant) => string.Equals(tenant.Role, "OWNER", StringComparison.OrdinalIgnoreCase);

    internal static bool IsEmail(string value)
    {
        if (value.Length is < 3 or > 256 || value.Contains(' ', StringComparison.Ordinal)) return false;
        return MailAddress.TryCreate(value, out var parsed) && string.Equals(parsed.Address, value, StringComparison.OrdinalIgnoreCase) && parsed.Host.Contains('.', StringComparison.Ordinal);
    }

    private static IResult Invalid(string message) => ApiProblems.Of(null, "INVALID_REQUEST", message, 400);
    private static IResult Refused(string code, string message) => ApiProblems.Of(null, code, message, 403);
    private static IResult Conflict(string code, string message) => ApiProblems.Of(null, code, message, 409);
}
