using System.Globalization;
using System.Text.RegularExpressions;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Identity;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace MarketplaceHub.Infrastructure.Persistence;

// The platform administrator opens a workspace and hands it to its owner (tenant plan 2.3). Like PlatformTenantService it works in a scope of
// the workspace concerned. Opening is off until the installation says otherwise (OpeningKey).
// The owner is a new account with a one-time password, or, when the e-mail has an account already, an invitation: nobody is added to a
// workspace without accepting it (owner decision 16 Nov 2026).
public sealed partial class PlatformTenantOwnerService(IServiceScopeFactory scopes, IConfiguration configuration, TimeProvider timeProvider, TenantHealthReader health, ISignInBlocks? blocks = null)
{
    public const string OpeningKey = "Platform:TenantOpeningEnabled";
    public const int NameLength = 160;
    // The same actions Ayarlar › Kullanıcılar records.
    private const string UserCreated = "USER_CREATED", UserInvited = "USER_INVITED", UserPasswordReset = "USER_PASSWORD_RESET", UserMfaReset = "USER_MFA_RESET", UserUnlocked = "USER_UNLOCKED";
    private static readonly TimeZoneInfo Istanbul = DashboardReadService.ResolveTimezone("Europe/Istanbul");

    public static bool IsOpeningOn(IConfiguration configuration) => configuration.GetValue(OpeningKey, false);

    public async Task<PlatformOwnerResult> OpenAsync(Guid actorUserId, string displayName, string code, PlatformOwner owner, string reason, string correlationId, CancellationToken cancellationToken)
    {
        if (!IsOpeningOn(configuration)) return new(PlatformOwnerOutcome.OpeningIsOff);
        if ((await health.RoomAsync(cancellationToken)).Full) return new(PlatformOwnerOutcome.NoRoom);
        var now = timeProvider.GetUtcNow();
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = code, DisplayName = displayName, CreatedAt = now, UpdatedAt = now };
        await using var scope = scopes.CreateTenantScope(tenant.Id);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        db.Tenants.Add(tenant);
        // The unique code is what makes a repeat of the same request open no second workspace.
        try { await db.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation }) { return new(PlatformOwnerOutcome.CodeTaken); }
        var given = await GiveAsync(scope.ServiceProvider, tenant.Id, owner, actorUserId, now, cancellationToken);
        if (given.Outcome is not PlatformOwnerOutcome.Done) return given;
        Record(db, tenant.Id, actorUserId, TenantLifecycleService.OpenedAction, reason, correlationId, now);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return given with { TenantId = tenant.Id };
    }

    // For a workspace nobody owns yet: its owner never accepted, or the e-mail was wrong. The invitations to own it that still wait are replaced.
    public async Task<PlatformOwnerResult> SetOwnerAsync(Guid tenantId, Guid actorUserId, PlatformOwner owner, string reason, string correlationId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateTenantScope(tenantId);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = timeProvider.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Held until the end: of two at once the second sees what the first one gave.
        if (await db.Tenants.FromSqlInterpolated($"SELECT * FROM iam.tenants WHERE \"Id\" = {tenantId} FOR UPDATE").AsNoTracking().SingleOrDefaultAsync(cancellationToken) is not { } tenant) return new(PlatformOwnerOutcome.NotFound);
        // Nobody signs in to a closed one, and an invitation to it cannot be accepted.
        if (tenant.Status != RecordStatus.Active) return new(PlatformOwnerOutcome.Closed);
        if (await db.TenantMemberships.AnyAsync(member => member.TenantId == tenantId && member.Role == MembershipRole.Owner && member.Status == RecordStatus.Active, cancellationToken))
            return new(PlatformOwnerOutcome.HasOwner);
        var given = await GiveAsync(scope.ServiceProvider, tenantId, owner, actorUserId, now, cancellationToken);
        if (given.Outcome is not PlatformOwnerOutcome.Done) return given;
        Record(db, tenantId, actorUserId, TenantLifecycleService.OwnerSetAction, reason, correlationId, now);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return given with { TenantId = tenantId };
    }

    // The two ways into a workspace of somebody else: a new password lets whoever has it sign in as its owner, and without the second factor the
    // password alone does. So both keep the same rules (ResetAsync): the owner's account of that workspace, never one that manages the
    // installation and never in the installation's own workspace; recorded twice, every session of the account ends, and the owners and
    // administrators there are told, on the panel and by e-mail (Notice; the caller sends it).
    public Task<PlatformOwnerResult> ResetPasswordAsync(Guid tenantId, Guid userId, Guid actorUserId, string reason, string correlationId, CancellationToken cancellationToken) =>
        ResetAsync(tenantId, userId, actorUserId, reason, correlationId, new(TenantLifecycleService.OwnerPasswordResetAction, UserPasswordReset, "owner-password-reset", NoticeTitle, "parolası"), async (db, users, user, now) =>
        {
            // It must be changed at the first sign-in; the second factor stays.
            var (password, ended, errors) = await OneTimePassword.ResetAsync(db, users, user, now, cancellationToken);
            return password is null ? (new(PlatformOwnerOutcome.AccountRefused, Refusal: Codes(errors)), string.Empty)
                : (new(PlatformOwnerOutcome.Done, tenantId, password), $"platform; one-time-password; {ended}");
        }, cancellationToken);

    // For an owner whose authenticator and recovery codes are lost; the password stays. An account whose second factor is not on (a setup
    // begun and not confirmed is not) is refused, so a repeat ends no session and tells nobody again.
    public Task<PlatformOwnerResult> ResetMfaAsync(Guid tenantId, Guid userId, Guid actorUserId, string reason, string correlationId, CancellationToken cancellationToken) =>
        ResetAsync(tenantId, userId, actorUserId, reason, correlationId, new(TenantLifecycleService.OwnerMfaResetAction, UserMfaReset, "owner-mfa-reset", MfaNoticeTitle, "iki adımlı doğrulaması"), async (db, _, user, now) =>
            await db.UserSecurities.AsNoTracking().AnyAsync(row => row.UserId == user.Id && row.TotpState == TotpState.Enabled, cancellationToken)
                ? (new(PlatformOwnerOutcome.Done, tenantId), $"platform; authenticator-and-recovery-codes-removed; {await SecondFactorReset.ClearAsync(db, user, now, cancellationToken)}")
                : (new(PlatformOwnerOutcome.MfaIsOff), string.Empty), cancellationToken);

    // "Kilidi Aç": the owner may try to sign in again at once; the password, the second factor and the open sessions stay. The same rules hold,
    // since it gives whoever guesses at that account new tries.
    public async Task<PlatformOwnerResult> UnlockAsync(Guid tenantId, Guid userId, Guid actorUserId, string reason, string correlationId, CancellationToken cancellationToken)
    {
        var result = await ResetAsync(tenantId, userId, actorUserId, reason, correlationId, new(TenantLifecycleService.OwnerUnlockedAction, UserUnlocked, "owner-unlock", UnlockNoticeTitle, "giriş engeli", "kaldırıldı"), (_, _, user, now) =>
        {
            var locked = user.LockoutEnd > now;
            if (!locked && blocks?.Of(userId) is null) return Task.FromResult((new PlatformOwnerResult(PlatformOwnerOutcome.NotLocked), string.Empty));
            (user.LockoutEnd, user.AccessFailedCount) = (null, 0);
            return Task.FromResult((new PlatformOwnerResult(PlatformOwnerOutcome.Done, tenantId), $"platform; sign-in-block-removed; account-lockout={(locked ? "yes" : "no")}"));
        }, cancellationToken);
        // The blocks of the networks are the process's own: they go once the record of it stands.
        if (result.Outcome is PlatformOwnerOutcome.Done) blocks?.Clear(userId);
        return result;
    }

    private sealed record OwnerReset(string Action, string UserAction, string NoticeKey, string Title, string What, string Did = "sıfırlandı");

    private async Task<PlatformOwnerResult> ResetAsync(Guid tenantId, Guid userId, Guid actorUserId, string reason, string correlationId, OwnerReset kind,
        Func<AppDbContext, UserManager<ApplicationUser>, ApplicationUser, DateTimeOffset, Task<(PlatformOwnerResult Result, string Detail)>> work, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateTenantScope(tenantId);
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<AppDbContext>();
        var users = services.GetRequiredService<UserManager<ApplicationUser>>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Held until the end: nobody gets into the account of a person who is losing the ownership at this moment.
        if (await db.TenantMemberships.FromSqlInterpolated($"SELECT * FROM iam.tenant_memberships WHERE \"TenantId\" = {tenantId} AND \"UserId\" = {userId} FOR SHARE")
            .AsNoTracking().SingleOrDefaultAsync(cancellationToken) is not { Role: MembershipRole.Owner, Status: RecordStatus.Active }) return new(PlatformOwnerOutcome.NotFound);
        // His own is changed in Güvenlik, or by the server's command.
        if (await services.GetRequiredService<TenantSecurityPolicy>().IsPlatformAdministratorAsync(userId, cancellationToken)) return new(PlatformOwnerOutcome.Administrator);
        // The password and the second factor belong to the account: reset through another workspace of his, they would open the installation's own.
        if (await HostWorkspace.IsHostAsync(db, tenantId, cancellationToken) || await HostWorkspace.HasMemberAsync(db, userId, cancellationToken)) return new(PlatformOwnerOutcome.Host);
        if (await users.FindByIdAsync(userId.ToString()) is not { } user) return new(PlatformOwnerOutcome.NotFound);
        var now = timeProvider.GetUtcNow();
        var (result, detail) = await work(db, users, user, now);
        if (result.Outcome is not PlatformOwnerOutcome.Done) return result;
        Record(db, tenantId, actorUserId, kind.Action, reason, correlationId, now);
        RecordUser(db, tenantId, actorUserId, user.Id, kind.UserAction, detail, correlationId, now);
        await db.SaveChangesAsync(cancellationToken);
        var notice = PlatformContact.After(Notice(string.IsNullOrWhiteSpace(user.DisplayName) ? user.Email! : user.DisplayName, kind.What, now, kind.Did), await PlatformContact.TextAsync(db, cancellationToken));
        var told = await db.TenantMemberships.Where(member => member.TenantId == tenantId && member.Status == RecordStatus.Active && (member.Role == MembershipRole.Owner || member.Role == MembershipRole.Administrator))
            .Select(member => member.UserId).ToListAsync(cancellationToken);
        var bell = services.GetRequiredService<IPanelNotificationService>();
        foreach (var member in told)
        {
            // A key belongs to one person in a workspace: a second person's notice with the same key is not written.
            var key = $"{PanelNotificationPolicy.SecurityKeyPrefix}{kind.NoticeKey}:{user.Id:N}:{now.ToUnixTimeSeconds()}:{member:N}";
            await bell.SaveAsync(tenantId, member, [new PanelNotificationInput(key, PanelNotificationSeverities.Warning, "ACCOUNT", kind.Title, notice)], cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return result with { Notice = notice };
    }

    public const string NoticeTitle = "Sahip Parolası Sıfırlandı";
    public const string MfaNoticeTitle = "Sahibin İki Adımlı Doğrulaması Sıfırlandı";

    public const string UnlockNoticeTitle = "Sahibin Giriş Engeli Kaldırıldı";

    internal static string Notice(string who, string what, DateTimeOffset at, string did = "sıfırlandı") =>
        $"{who} hesabının {what} yazılımın yöneticisi tarafından {did}: {TimeZoneInfo.ConvertTime(at, Istanbul).ToString("d MMMM yyyy HH:mm", CultureInfo.GetCultureInfo("tr-TR"))} (TSİ). Haberiniz yoksa yazılımın yöneticisiyle görüşün.";

    // Lower case letters, digits and single hyphens inside; it goes into commands and file names.
    public static bool IsCode(string code) => code.Length is >= 3 and <= 40 && CodeShape().IsMatch(code);

    [GeneratedRegex(@"^[a-z0-9]+(-[a-z0-9]+)*\z", RegexOptions.CultureInvariant)]
    private static partial Regex CodeShape();

    private static async Task<PlatformOwnerResult> GiveAsync(IServiceProvider services, Guid tenantId, PlatformOwner owner, Guid actorUserId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var (db, users) = (services.GetRequiredService<AppDbContext>(), services.GetRequiredService<UserManager<ApplicationUser>>());
        var correlation = Guid.NewGuid().ToString("N");
        if (await users.FindByEmailAsync(owner.Email) is not { } existing)
        {
            ApplicationUser user; string password; IdentityResult created;
            try { (user, password, created) = await OneTimePassword.CreateAccountAsync(db, users, owner.Email, owner.Name, now); }
            // Another request opened an account with this e-mail a moment ago; the next try finds it and invites it.
            catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation }) { return new(PlatformOwnerOutcome.EmailJustTaken); }
            // The same, seen by Identity's own check a moment earlier.
            if (created.Errors.Any(error => error.Code is nameof(IdentityErrorDescriber.DuplicateEmail) or nameof(IdentityErrorDescriber.DuplicateUserName))) return new(PlatformOwnerOutcome.EmailJustTaken);
            if (!created.Succeeded) return new(PlatformOwnerOutcome.AccountRefused, Refusal: Codes(created.Errors));
            await WithdrawWaitingAsync(db, tenantId, null, cancellationToken);
            db.TenantMemberships.Add(new TenantMembership { Id = Guid.CreateVersion7(), TenantId = tenantId, UserId = user.Id, Role = MembershipRole.Owner, CreatedAt = now, UpdatedAt = now });
            RecordUser(db, tenantId, actorUserId, user.Id, UserCreated, "platform; role=OWNER; one-time-password", correlation, now);
            return new(PlatformOwnerOutcome.Done, tenantId, password);
        }
        // He manages the workspaces without being a member of them; one he owned could no longer be closed from here.
        if (await services.GetRequiredService<TenantSecurityPolicy>().IsPlatformAdministratorAsync(existing.Id, cancellationToken)) return new(PlatformOwnerOutcome.AdministratorAsOwner);
        if (await db.TenantMemberships.AnyAsync(member => member.TenantId == tenantId && member.UserId == existing.Id, cancellationToken)) return new(PlatformOwnerOutcome.AlreadyMember);
        await WithdrawWaitingAsync(db, tenantId, existing.Id, cancellationToken);
        var invitation = await db.TenantInvitations.SingleOrDefaultAsync(row => row.TenantId == tenantId && row.UserId == existing.Id, cancellationToken);
        // As for any inviter: a declined one is not asked again at once (TenantInvitation.DeclineQuiet).
        if (invitation?.DeclinedAt is { } declined && declined > now - TenantInvitation.DeclineQuiet) return new(PlatformOwnerOutcome.InvitationWaits);
        if (invitation is null)
        {
            invitation = new TenantInvitation { Id = Guid.CreateVersion7(), TenantId = tenantId, UserId = existing.Id, Email = owner.Email, DisplayName = owner.Name };
            db.TenantInvitations.Add(invitation);
        }
        (invitation.Role, invitation.Email, invitation.DisplayName, invitation.InvitedByUserId) = (MembershipRole.Owner, owner.Email, owner.Name, actorUserId);
        (invitation.CreatedAt, invitation.ExpiresAt, invitation.DeclinedAt) = (now, now + TenantInvitation.Lifetime, null);
        RecordUser(db, tenantId, actorUserId, existing.Id, UserInvited, $"platform; role=OWNER; invitation={invitation.Id:D}; expires={invitation.ExpiresAt:O}", correlation, now);
        return new(PlatformOwnerOutcome.Done, tenantId, Invited: true, InvitationCode: InvitationCode.Of(services.GetRequiredService<TokenHasher>(), invitation));
    }

    private static Task<int> WithdrawWaitingAsync(AppDbContext db, Guid tenantId, Guid? exceptUserId, CancellationToken cancellationToken) =>
        db.TenantInvitations.Where(row => row.TenantId == tenantId && row.Role == MembershipRole.Owner && row.DeclinedAt == null && row.UserId != exceptUserId).ExecuteDeleteAsync(cancellationToken);

    private static string Codes(IEnumerable<IdentityError> errors) => string.Join(", ", errors.Select(error => error.Code));

    private static void Record(AppDbContext db, Guid tenantId, Guid actorUserId, string action, string reason, string correlationId, DateTimeOffset now) =>
        db.AuditLogs.Add(new AuditLog { TenantId = tenantId, ActorUserId = actorUserId, Action = action, TargetType = nameof(Tenant), TargetId = tenantId.ToString("D"), Reason = reason, CorrelationId = correlationId, CreatedAt = now });

    private static void RecordUser(AppDbContext db, Guid tenantId, Guid actorUserId, Guid userId, string action, string detail, string correlationId, DateTimeOffset now) =>
        db.AuditLogs.Add(new AuditLog { TenantId = tenantId, ActorUserId = actorUserId, Action = action, TargetType = "User", TargetId = userId.ToString("D"), Reason = detail, CorrelationId = correlationId, CreatedAt = now });
}

public sealed record PlatformOwner(string Name, string Email);
public enum PlatformOwnerOutcome { Done, OpeningIsOff, NoRoom, CodeTaken, NotFound, HasOwner, AlreadyMember, InvitationWaits, AccountRefused, Administrator, AdministratorAsOwner, Closed, EmailJustTaken, Host, MfaIsOff, NotLocked }
// Invited: the e-mail had an account, which joins when it accepts with InvitationCode; else Password, once. Refusal: Identity's codes.
public sealed record PlatformOwnerResult(PlatformOwnerOutcome Outcome, Guid TenantId = default, string? Password = null, bool Invited = false, string? Refusal = null, string? Notice = null, string? InvitationCode = null);
