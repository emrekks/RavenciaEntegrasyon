using System.Security.Claims;
using System.Text;
using MarketplaceHub.Api.Common;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Identity;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using QRCoder;

namespace MarketplaceHub.Api.Security;

public static class AuthEndpoints
{
    // Rate limit policies (Program.cs): sign-in per sending network; the steps after it (second factor,
    // password change, authenticator changes) per session, in a bucket of their own.
    public const string SignInRateLimit = "auth";
    public const string StepRateLimit = "auth-step";
    internal const string TotpPurpose = "MarketplaceHub.Totp.v1";

    public static RouteGroupBuilder MapAuthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/auth").WithGates(ApiGate.Open, ApiGate.Open);
        group.MapGet("/csrf", (HttpResponse response) => Results.Ok(new { token = RequestSecurityMiddleware.IssueCsrf(response) })).Produces<CsrfTokenView>();
        group.MapPost("/login", LoginAsync).RequireRateLimiting(SignInRateLimit).NotIdempotent("each sign-in opens a new session and is audited as its own attempt").Produces<SignInView>();
        group.MapPost("/logout", LogoutAsync).Idempotent("ends the current session; a repeat finds none").Produces(StatusCodes.Status204NoContent);
        group.MapPost("/support/end", EndSupportAsync).Idempotent("gives the administrator's own session back; a repeat finds it given back").Produces(StatusCodes.Status204NoContent);
        group.MapPost("/change-password", ChangePasswordAsync).RequireRateLimiting(StepRateLimit).NotIdempotent("checks the current password, which the first call changed").Produces<SessionStateView>();
        group.MapGet("/me", MeAsync).Produces<CurrentUserView>();
        group.MapGet("/security-status", SecurityStatusAsync).Produces<SecurityStatusView>();
        group.MapGet("/sessions", SessionsAsync).Produces<IReadOnlyList<SignInSessionView>>();
        group.MapPost("/mfa/setup", MfaSetupAsync).RequireRateLimiting(StepRateLimit).NotIdempotent("each call issues a new authenticator secret").Produces<MfaSetupView>();
        group.MapPost("/mfa/confirm", MfaConfirmAsync).RequireRateLimiting(StepRateLimit).NotIdempotent("issues new one-time recovery codes; a one-time code is accepted once").Produces<RecoveryCodesView>();
        group.MapPost("/mfa/challenge", MfaChallengeAsync).RequireRateLimiting(StepRateLimit).NotIdempotent("a one-time code is accepted once; each attempt counts toward the lockout").Produces<SessionStateView>();
        group.MapPost("/mfa/disable", MfaDisableAsync).RequireRateLimiting(StepRateLimit).Idempotent("turns the second factor off; a repeat is refused (409) and changes nothing").Produces(StatusCodes.Status204NoContent);
        group.MapPost("/recovery-codes/regenerate", RecoveryRegenerateAsync).RequireRateLimiting(StepRateLimit).NotIdempotent("each call replaces the recovery codes with new ones").Produces<RecoveryCodesView>();
        group.MapPost("/sessions/{id:guid}/revoke", RevokeSessionAsync).Idempotent("ends the named session; a repeat finds it ended").Produces(StatusCodes.Status204NoContent);
        group.MapPost("/sessions/revoke-others", RevokeOthersAsync).Idempotent("ends the other sessions; a repeat ends none").Produces(StatusCodes.Status204NoContent);
        group.MapDelete("/sessions/{id:guid}", DeleteClosedSessionAsync).Idempotent("removes a closed session from the list").Produces(StatusCodes.Status204NoContent);
        group.MapDelete("/sessions/closed", DeleteClosedSessionsAsync).Idempotent("removes the closed sessions from the list").Produces(StatusCodes.Status204NoContent);
        return group;
    }

    private static async Task<IResult> LoginAsync(LoginRequest request, HttpContext context, UserManager<ApplicationUser> users, AppDbContext db, TokenHasher hasher, TimeProvider time, NewSignInNotice notice, SignInDeviceHistory history)
    {
        // A body without the fields used to reach request.Email.Trim() and fail with 500.
        if (string.IsNullOrWhiteSpace(request.Email) || string.IsNullOrEmpty(request.Password)) return InvalidBody("E-posta ve parola zorunludur.");
        var user = await users.FindByEmailAsync(request.Email.Trim());
        var now = time.GetUtcNow();
        // A blocked network, an unknown or inactive account and a wrong password all get the same answer
        // (and take as long). Nothing is counted for an attempt that never reaches the password, so
        // attempts from elsewhere cannot use up the owner's (see SignInThrottle).
        if (user is null || user.Status != "ACTIVE" || await PasswordCheck.IsBlockedAsync(context, users, user))
        {
            // The answer takes as long as a wrong password: it does not tell which accounts exist.
            DummyHash.Verify(users, request.Password);
            // The typed e-mail is not recorded: users sometimes type their password into it.
            AuthAudit.Record(db, context, AuthAudit.LoginFailed, user?.Id, null, user is null ? "unknown-account" : user.Status != "ACTIVE" ? "inactive-account" : "locked-out", now);
            await db.SaveChangesAsync(context.RequestAborted);
            return InvalidCredentials();
        }
        if (!await users.CheckPasswordAsync(user, request.Password))
        {
            var failure = await PasswordCheck.RegisterFailureAsync(context, users, user);
            AuthAudit.Record(db, context, AuthAudit.LoginFailed, user.Id, null, "wrong-password", now);
            if (failure.Any) AuthAudit.Record(db, context, AuthAudit.AccountLockedOut, user.Id, null, "failed-sign-ins", now);
            await db.SaveChangesAsync(context.RequestAborted);
            return InvalidCredentials();
        }
        var security = await db.UserSecurities.SingleAsync(x => x.UserId == user.Id, context.RequestAborted);
        // The second factor comes before a forced password change: a stolen password alone must not be
        // enough to set a new one.
        var state = security.TotpState == TotpState.Enabled ? SessionState.MfaChallenge : user.ForcePasswordChange ? SessionState.PasswordChangeRequired : SessionState.Active;
        // Without an authenticator the password completes the sign-in; with one, the counters are reset
        // only when the code passes (MfaChallengeAsync), so codes cannot be guessed by signing in again.
        if (state != SessionState.MfaChallenge) await PasswordCheck.RegisterSuccessAsync(context, users, user);
        var memberships = await ActiveTenantMemberships(db, user.Id).OrderBy(x => x.CreatedAt).ToListAsync(context.RequestAborted);
        var membership = request.TenantId is Guid requestedTenant
            ? memberships.SingleOrDefault(x => x.TenantId == requestedTenant)
            : memberships.Count == 1 ? memberships[0] : null;
        if (membership is null)
        {
            var invited = memberships.Count == 0 && await PendingInvitations.AnyAsync(db, user.Id, now, context.RequestAborted);
            if (memberships.Count == 0 && !invited)
            {
                AuthAudit.Record(db, context, AuthAudit.LoginFailed, user.Id, null, "no-active-workspace", now);
                await db.SaveChangesAsync(context.RequestAborted);
                return Problem("TENANT_NOT_AVAILABLE", "Kullanıcı için aktif çalışma alanı bulunamadı.", 403);
            }
            // G8: the password alone does not show which workspaces an account with an authenticator belongs to. Its
            // session starts without one and the names are listed after the second factor (MfaChallengeAsync).
            if (state != SessionState.MfaChallenge && !invited) return await TenantSelectionRequiredAsync(context, db, memberships);
        }
        var raw = TokenHasher.NewToken(); var sessionId = Guid.NewGuid();
        // The device is recorded with every sign-in; a completed one from a device not seen before is announced (NewSignInNotice).
        var device = SignInDevice.Of(context);
        AuthAudit.Record(db, context, AuthAudit.LoginSucceeded, user.Id, membership?.TenantId, $"state={SessionStateWire(state)}; {NewSignInNotice.ReasonPart(device)}", now, sessionId);
        var newSession = new UserSession
        {
            Id = sessionId,
            UserId = user.Id,
            TenantId = membership?.TenantId,
            State = state,
            TokenHash = hasher.Hash(raw),
            SessionVersion = user.SessionVersion,
            IssuedAt = now,
            LastSeenAt = now,
            AbsoluteExpiresAt = SessionLifetime.AbsoluteExpiry(now, request.RememberMe)
        };
        newSession.ExpiresAt = SessionLifetime.IdleExpiry(newSession, now);
        db.UserSessions.Add(newSession);
        user.LastLoginAt = now; await db.SaveChangesAsync(context.RequestAborted);
        SetSessionCookie(context.Response, raw, SessionLifetime.CookieExpiry(newSession));
        if (state != SessionState.MfaChallenge && membership is not null) await notice.AfterSignInAsync(history, user.Id, membership.TenantId, sessionId, DisplayName(user), device, now);
        return Results.Ok(new { state = SessionStateWire(state), mustChangePassword = user.ForcePasswordChange, passwordChangedAt = user.PasswordChangedAt });
    }

    // The app names its phone, whose push registration goes in one transaction with the session: the session first, so a registration
    // still under way is refused or removed (PushSettingsService.RegisterDeviceAsync). The app also signs out without a live session (an
    // expired one, a refused sign-in), so the phone is found by its token: whoever holds it is the phone. An unreadable token is
    // ignored, and without a phone and a session signing out needs no database.
    private static async Task<IResult> LogoutAsync(LogoutRequest? request, HttpContext context, AppDbContext db, TimeProvider time, SupportSessionService support)
    {
        var deviceToken = PushDeviceTokens.Normalize(request?.DeviceToken);
        await using var transaction = deviceToken is null ? null : await db.Database.BeginTransactionAsync(context.RequestAborted);
        if (CurrentSession(context) is { SupportOfSessionId: null } session)
        {
            session.State = SessionState.Revoked; session.RevokedAt = time.GetUtcNow();
            AuthAudit.Record(db, context, AuthAudit.SessionRevoked, session.UserId, session.TenantId, "logout", session.RevokedAt.Value, session.Id);
            await db.SaveChangesAsync(context.RequestAborted);
        }
        // In a firm's panel, or with the cookie of a look that is over: his own session, which waits behind it, ends too.
        else if (context.Request.Cookies.TryGetValue(SessionAuthMiddleware.CookieName(context), out var token))
            await support.SignOutAsync(token, (ownDb, own, now) => AuthAudit.Record(ownDb, context, AuthAudit.SessionRevoked, own.UserId, own.TenantId, "logout", now, own.Id));
        if (deviceToken is not null && transaction is not null)
        {
            await PushDeviceStore.RemoveByTokenAsync(db, deviceToken, context.RequestAborted);
            await transaction.CommitAsync(context.RequestAborted);
        }
        context.Response.Cookies.Delete(SessionAuthMiddleware.CookieName(context), new CookieOptions { Secure = SecureCookie(context), Path = "/" });
        return Results.NoContent();
    }

    // "Kendi Panelime Dön", and the end of the hour: the cookie of the support session is exchanged for the administrator's own session. A cookie
    // that names no support session is left as it is: another tab has already gone back.
    private static async Task<IResult> EndSupportAsync(HttpContext context, SupportSessionService support)
    {
        if (CurrentSession(context) is { SupportOfSessionId: null }) return Results.NoContent();
        if (!context.Request.Cookies.TryGetValue(SessionAuthMiddleware.CookieName(context), out var token)
            || await support.EndAsync(token, SessionLifetime.IdleExpiry) is not { } given)
            return Problem("AUTHENTICATION_REQUIRED", "Kendi oturumunuz da sona erdi; yeniden giriş yapın.", 401);
        SetSessionCookie(context.Response, given.Token, SessionLifetime.CookieExpiry(given.Own));
        return Results.NoContent();
    }

    private static async Task<IResult> ChangePasswordAsync(ChangePasswordRequest request, HttpContext context, UserManager<ApplicationUser> users, AppDbContext db, TokenHasher hasher, TimeProvider time)
    {
        var session = RequireSession(context, SessionState.PasswordChangeRequired, SessionState.Active); if (session is null) return Forbidden(context);
        if (string.IsNullOrEmpty(request.CurrentPassword) || request.NewPassword is null) return InvalidBody("Mevcut ve yeni parola zorunludur.");
        var user = await users.FindByIdAsync(session.UserId.ToString()); if (user is null) return Forbidden(context);
        if (session.TenantId is Guid currentTenantId && !await HasActiveTenantMembershipAsync(db, user.Id, currentTenantId, context.RequestAborted))
            return Problem("TENANT_NOT_AVAILABLE", "Aktif çalışma alanı bulunamadı.", 403);
        // The current password is checked first and counts towards the same limits as a sign-in, so this
        // endpoint cannot be used to guess it.
        if (!await PasswordCheck.VerifyAsync(context, users, user, request.CurrentPassword))
        {
            var now = time.GetUtcNow();
            AuthAudit.Record(db, context, AuthAudit.PasswordChangeFailed, user.Id, session.TenantId, "wrong-current-password", now, session.Id);
            if (await PasswordCheck.IsBlockedAsync(context, users, user)) AuthAudit.Record(db, context, AuthAudit.AccountLockedOut, user.Id, session.TenantId, "failed-password-change", now);
            await db.SaveChangesAsync(CancellationToken.None);
            return Problem("CURRENT_PASSWORD_INVALID", "Mevcut parola doğrulanamadı.", 400);
        }
        if (!PasswordPolicy.IsAcceptable(request.NewPassword, user.Email, user.DisplayName) || string.Equals(request.NewPassword, request.CurrentPassword, StringComparison.Ordinal))
        {
            AuthAudit.Record(db, context, AuthAudit.PasswordChangeFailed, user.Id, session.TenantId, "policy", time.GetUtcNow(), session.Id);
            await db.SaveChangesAsync(context.RequestAborted);
            return Problem("PASSWORD_POLICY_FAILED", "Yeni parola 15-64 karakter olmalı; yaygın bir parola, tekrar eden ya da ardışık karakterler, adınız veya e-postanız ve mevcut parolanız olmamalıdır.", 400);
        }
        // The password, the end of the other sessions and the phones: all of it or none (a database error undoes the password too).
        await using var transaction = await db.Database.BeginTransactionAsync(CancellationToken.None);
        var result = await users.ChangePasswordAsync(user, request.CurrentPassword, request.NewPassword);
        if (!result.Succeeded)
        {
            AuthAudit.Record(db, context, AuthAudit.PasswordChangeFailed, user.Id, session.TenantId, string.Join(',', result.Errors.Select(x => x.Code)), time.GetUtcNow(), session.Id);
            await db.SaveChangesAsync(context.RequestAborted); await transaction.CommitAsync(context.RequestAborted);
            return ApiProblems.Of(context, new("PASSWORD_CHANGE_FAILED", "Parola değiştirilemedi; yeni parola büyük ve küçük harf, rakam ve simge içermelidir.", 400, result.Errors.ToDictionary(x => x.Code, x => new[] { x.Description })));
        }
        // A changed password is the answer to a lost phone: its session ends and then its push registration goes, in every workspace, in
        // this order, so it cannot register again in between (PushSettingsService.RegisterDeviceAsync). The new password is accepted, so
        // from here on nothing stops when the client disconnects. This session's row is locked before the phones, as a registration does.
        AuthAudit.Record(db, context, AuthAudit.PasswordChanged, user.Id, session.TenantId, "other-sessions-revoked", time.GetUtcNow(), session.Id);
        user.ForcePasswordChange = false; user.PasswordChangedAt = time.GetUtcNow(); user.BumpSessionVersion();
        await db.Database.ExecuteSqlAsync($"""SELECT 1 FROM iam.user_sessions WHERE "Id" = {session.Id} FOR UPDATE""", CancellationToken.None);
        await db.UserSessions.AcrossTenants("UserSession@AuthEndpoints.ChangePasswordAsync").Where(x => x.UserId == user.Id && x.Id != session.Id && x.State != SessionState.Revoked)
            .ExecuteUpdateAsync(x => x.SetProperty(s => s.State, SessionState.Revoked).SetProperty(s => s.RevokedAt, time.GetUtcNow()),
                CancellationToken.None);
        await PushDeviceStore.RemoveForUserAsync(db, user.Id, null, CancellationToken.None);
        var security = await db.UserSecurities.SingleAsync(x => x.UserId == user.Id, CancellationToken.None);
        // With an authenticator the second factor was asked before the change (see LoginAsync); a session
        // that has not passed it on record (opened before that order) still has to.
        // The session's own record, by the session's id: written before a workspace was chosen or under the one the session had then.
        var secondFactorPassed = security.TotpState != TotpState.Enabled || await db.AuditLogs.AcrossTenants("AuditLog@AuthEndpoints.ChangePasswordAsync").AsNoTracking()
            .AnyAsync(x => x.Action == AuthAudit.MfaSucceeded && x.TargetId == session.Id.ToString("D"), CancellationToken.None);
        session.SessionVersion = user.SessionVersion; session.State = secondFactorPassed ? SessionState.Active : SessionState.MfaChallenge;
        if (secondFactorPassed) await PasswordCheck.RegisterSuccessAsync(context, users, user);
        if (session.TenantId is null)
        {
            // Signed in for an invitation (LoginAsync, FinishMfaSignInAsync: with several workspaces one was chosen before this step). A
            // workspace that has opened since is taken only when it is the one there is: never chosen for the person. Without one the password
            // is changed all the same, and the session reaches its invitations alone.
            var opened = await ActiveTenantMemberships(db, user.Id).OrderBy(x => x.CreatedAt).Take(2).ToListAsync(CancellationToken.None);
            session.TenantId = opened.Count == 1 ? opened[0].TenantId : null;
        }
        session.ExpiresAt = SessionLifetime.IdleExpiry(session, time.GetUtcNow());
        var raw = TokenHasher.NewToken(); session.TokenHash = hasher.Hash(raw);
        await db.SaveChangesAsync(CancellationToken.None); await transaction.CommitAsync(CancellationToken.None); SetSessionCookie(context.Response, raw, SessionLifetime.CookieExpiry(session));
        return Results.Ok(new { state = SessionStateWire(session.State) });
    }

    // twoFactorEnabled and mfaRequired feed the panel's reminder for an owner or administrator without an authenticator.
    private static async Task<IResult> MeAsync(HttpContext context, AppDbContext db, IConfiguration configuration, TenantSecurityPolicy securityPolicy, HostWorkspace host)
    {
        var session = CurrentSession(context); if (session is null) return ApiProblems.Of(context, "AUTHENTICATION_REQUIRED", "Oturum bulunamadı.", 401);
        Guid? activeTenantId = session.State == SessionState.Active && Guid.TryParse(context.User.FindFirstValue("tenant_id"), out var tenantId) ? tenantId : null;
        var user = await db.Users.AsNoTracking().Where(x => x.Id == session.UserId)
            .Select(x => new { x.Id, x.Email, x.DisplayName, WorkspaceName = db.Tenants.Where(tenant => tenant.Id == activeTenantId).Select(tenant => tenant.DisplayName).FirstOrDefault() })
            .SingleAsync(context.RequestAborted);
        var role = context.User.FindFirstValue(ClaimTypes.Role);
        var twoFactorEnabled = context.User.FindFirstValue(SessionAuthMiddleware.MfaClaim) == "enabled";
        var mfaRequired = role is "OWNER" or "ADMINISTRATOR" && await securityPolicy.RequiresMfaAsync(configuration, activeTenantId, context.RequestAborted);
        var platformAdministrator = RoleAuthorizationMiddleware.IsPlatformAdministrator(context.User);
        var hostWorkspace = activeTenantId is { } workspaceId && await host.IsHostAsync(workspaceId, context.RequestAborted);
        return Results.Ok(new
        {
            user.Id,
            user.Email,
            user.DisplayName,
            role,
            state = SessionStateWire(session.State),
            tenantId = activeTenantId,
            user.WorkspaceName,
            twoFactorEnabled,
            mfaRequired,
            platformAdministrator,
            hostWorkspace,
            support = session.SupportOfSessionId is null ? null : new SupportSessionView(user.WorkspaceName ?? string.Empty, session.AbsoluteExpiresAt)
        });
    }

    private static async Task<IResult> SecurityStatusAsync(HttpContext context, AppDbContext db, IConfiguration configuration, TenantSecurityPolicy securityPolicy)
    {
        var session = RequireSession(context, SessionState.Active); if (session is null) return Forbidden(context);
        var security = await db.UserSecurities.AsNoTracking().SingleAsync(x => x.UserId == session.UserId, context.RequestAborted);
        var remaining = await db.RecoveryCodes.CountAsync(x => x.UserId == session.UserId && x.BatchId == security.RecoveryBatchId && x.UsedAt == null && x.InvalidatedAt == null, context.RequestAborted);
        var mfaRequired = await securityPolicy.RequiresMfaOfUserAsync(configuration, session.UserId, context.RequestAborted);
        return Results.Ok(new { totpState = security.TotpState.ToString().ToUpperInvariant(), recoveryCodesRemaining = remaining, mfaRequired });
    }

    private static async Task<IResult> SessionsAsync(HttpContext context, AppDbContext db)
    {
        var session = RequireSession(context, SessionState.Active); if (session is null) return Forbidden(context);
        var sessions = await db.UserSessions.AcrossTenants("UserSession@AuthEndpoints.SessionsAsync").AsNoTracking().Where(x => x.UserId == session.UserId).OrderByDescending(x => x.IssuedAt)
            .Select(x => new { x.Id, x.State, x.IssuedAt, x.LastSeenAt, x.ExpiresAt, current = x.Id == session.Id }).ToListAsync(context.RequestAborted);
        var response = sessions.Select(x => new { x.Id, state = SessionStateWire(x.State), x.IssuedAt, x.LastSeenAt, x.ExpiresAt, x.current });
        return Results.Ok(response);
    }

    // Starting an authenticator setup takes the password, and with an authenticator already on, a current
    // code (or a recovery code) too: a session cookie alone, stolen right after sign-in, cannot swap in
    // the attacker's authenticator.
    private static async Task<IResult> MfaSetupAsync(ReauthenticateRequest? request, HttpContext context, UserManager<ApplicationUser> users,
        AppDbContext db, IDataProtectionProvider protection, TotpService totp, TokenHasher hasher, TimeProvider time)
    {
        var session = RequireSession(context, SessionState.Active); if (session is null) return Forbidden(context);
        request ??= new ReauthenticateRequest(string.Empty);
        var user = await users.FindByIdAsync(session.UserId.ToString());
        if (user is null || !await PasswordCheck.VerifyAsync(context, users, user, request.Password)) return await PasswordRecheckFailedAsync(session, user, users, db, context, time);
        var security = await db.UserSecurities.SingleAsync(x => x.UserId == session.UserId, context.RequestAborted);
        var replacing = security.TotpState == TotpState.Enabled;
        if (replacing && !await ValidateSecondFactorAsync(request, session.UserId, security, context, db, protection, totp, hasher, time))
            return await SecondFactorFailedAsync(session, user, users, db, context, time, SecondFactorMethod(request));
        MfaAttemptPolicy.RegisterSuccess(session);
        await PasswordCheck.RegisterSuccessAsync(context, users, user);
        var now = time.GetUtcNow();
        var secret = totp.NewSecret(); var base32 = Base32(secret); var expires = now.AddMinutes(10);
        var protectedSecret = ProtectTotp(protection, session.UserId, secret);
        if (replacing)
        {
            // Keep the currently enforced factor active while a replacement is
            // being scanned. Abandoning setup must never downgrade MFA.
            security.PendingProtectedTotpSecret = protectedSecret;
            security.PendingEnrollmentExpiresAt = expires;
        }
        else
        {
            security.TotpState = TotpState.Pending;
            security.ProtectedTotpSecret = null;
            security.EnrollmentExpiresAt = null;
            security.PendingProtectedTotpSecret = protectedSecret;
            security.PendingEnrollmentExpiresAt = expires;
        }
        security.BumpVersion();
        AuthAudit.Record(db, context, AuthAudit.MfaSetupStarted, session.UserId, session.TenantId, replacing ? "replacement" : "first", now, session.Id);
        await db.SaveChangesAsync(context.RequestAborted);
        var uri = $"otpauth://totp/MarketplaceHub:{Uri.EscapeDataString(user.Email ?? user.Id.ToString())}?secret={base32}&issuer=MarketplaceHub&digits=6&period=30";
        using var generator = new QRCodeGenerator(); using var data = generator.CreateQrCode(uri, QRCodeGenerator.ECCLevel.Q); var svg = new SvgQRCode(data).GetGraphic(4);
        return Results.Ok(new { otpauthUri = uri, secret = GroupedKey(base32), qrSvg = svg, expiresAt = expires });
    }

    // Confirming an authenticator ends every other session with its phone (UserSessionStore) and replaces the recovery codes:
    // earlier codes and sessions belong to the authenticator (or the state) being replaced. Until then the old one stays in force.
    // A wrong code counts and is recorded like the sign-in's (any of the person's sessions may confirm, also one that did not start it).
    private static async Task<IResult> MfaConfirmAsync(CodeRequest request, HttpContext context, UserManager<ApplicationUser> users, AppDbContext db, IDataProtectionProvider protection, TotpService totp, TokenHasher hasher, TimeProvider time)
    {
        var session = RequireSession(context, SessionState.Active); if (session is null) return Forbidden(context);
        var security = await db.UserSecurities.SingleAsync(x => x.UserId == session.UserId, context.RequestAborted);
        var pendingSecret = security.PendingProtectedTotpSecret ?? (security.TotpState == TotpState.Pending ? security.ProtectedTotpSecret : null);
        var pendingExpiresAt = security.PendingEnrollmentExpiresAt ?? (security.TotpState == TotpState.Pending ? security.EnrollmentExpiresAt : null);
        if (pendingExpiresAt <= time.GetUtcNow() || pendingSecret is null) return Problem("MFA_ENROLLMENT_NOT_PENDING", "Bekleyen bir doğrulayıcı kurulumu yok.", 409);
        var secret = UnprotectTotp(protection, session.UserId, pendingSecret);
        var user = await db.Users.SingleAsync(x => x.Id == session.UserId, context.RequestAborted);
        if (!totp.TryValidate(secret, request.Code ?? string.Empty, null, out var step) || await PasswordCheck.IsBlockedAsync(context, users, user, signedIn: true))
            return await SecondFactorFailedAsync(session, user, users, db, context, time, "new-totp", Problem("MFA_CODE_INVALID", "Doğrulama kodu geçersiz.", 400));
        MfaAttemptPolicy.RegisterSuccess(session);
        await PasswordCheck.RegisterSuccessAsync(context, users, user);
        var now = time.GetUtcNow();
        var replacing = security.TotpState == TotpState.Enabled;
        await using var transaction = await db.Database.BeginTransactionAsync(context.RequestAborted);
        security.TotpState = TotpState.Enabled; security.ProtectedTotpSecret = pendingSecret; security.EnrollmentExpiresAt = null;
        security.PendingProtectedTotpSecret = null; security.PendingEnrollmentExpiresAt = null; security.LastAcceptedTimeStep = step;
        security.BumpVersion();
        user.BumpSessionVersion(); session.SessionVersion = user.SessionVersion;
        await db.SaveChangesAsync(context.RequestAborted);
        var revoked = await UserSessionStore.EndOthersAsync(db, session.UserId, session.Id, now, context.RequestAborted);
        await db.RecoveryCodes.Where(x => x.UserId == session.UserId && x.InvalidatedAt == null).ExecuteUpdateAsync(x => x.SetProperty(c => c.InvalidatedAt, now), context.RequestAborted);
        AuthAudit.Record(db, context, replacing ? AuthAudit.MfaReplaced : AuthAudit.MfaEnabled, session.UserId, session.TenantId, $"totp; previous-recovery-codes-invalidated; other-sessions-revoked={revoked.Sessions}", now, session.Id);
        var codes = ReplaceRecoveryCodes(db, security, hasher, now); await db.SaveChangesAsync(context.RequestAborted); await transaction.CommitAsync(context.RequestAborted);
        return Results.Ok(new { recoveryCodes = codes });
    }

    private static async Task<IResult> MfaChallengeAsync(CodeRequest request, HttpContext context, UserManager<ApplicationUser> users,
        AppDbContext db, IDataProtectionProvider protection, TotpService totp, TokenHasher hasher, TimeProvider time, NewSignInNotice notice,
        SignInDeviceHistory history)
    {
        var session = RequireSession(context, SessionState.MfaChallenge); if (session is null) return Forbidden(context);
        if (session.TenantId is Guid currentTenantId && !await HasActiveTenantMembershipAsync(db, session.UserId, currentTenantId, context.RequestAborted))
            return Problem("TENANT_NOT_AVAILABLE", "Aktif çalışma alanı bulunamadı.", 403);
        var user = await users.FindByIdAsync(session.UserId.ToString()); if (user is null) return Forbidden(context);
        // The password already passed from this network: only this network's own block (wrong codes or
        // passwords from it) stops the sign-in here, not failures from elsewhere.
        if (await PasswordCheck.IsBlockedAsync(context, users, user, signedIn: true)) return await EndSessionAfterFailuresAsync(session, db, context, time, "network-blocked");
        // The second factor already passed in this session and only the workspace is still to be chosen (G8).
        if (session.TenantId is null && await db.AuditLogs.AcrossTenants("AuditLog@AuthEndpoints.MfaChallengeAsync").AsNoTracking().AnyAsync(x => x.Action == AuthAudit.MfaSucceeded && x.TargetId == session.Id.ToString("D"), context.RequestAborted))
            return await FinishMfaSignInAsync(session, user, request.TenantId, db, context, time, hasher, notice, history);
        var security = await db.UserSecurities.SingleAsync(x => x.UserId == session.UserId, context.RequestAborted);
        var accepted = false;
        if (request.RecoveryCode is { Length: > 0 })
        {
            accepted = await ConsumeRecoveryCodeAsync(db.RecoveryCodes, request.RecoveryCode, session.UserId, security, hasher, time, context.RequestAborted);
        }
        // On without a stored secret: no code can be right, so that is said and no wrong code is counted.
        else if (security is { TotpState: TotpState.Enabled, ProtectedTotpSecret: null })
            return Problem("MFA_SECRET_MISSING", "Doğrulama uygulamanızın kaydı eksik olduğu için kod denetlenemiyor. Kurtarma kodunuzla girin; kurtarma kodunuz yoksa hesabınızın iki adımlı doğrulaması sıfırlanmalı.", 409);
        else if (security.TotpState == TotpState.Enabled && security.ProtectedTotpSecret is not null)
        {
            var secret = UnprotectTotp(protection, session.UserId, security.ProtectedTotpSecret);
            if (totp.TryValidate(secret, request.Code ?? string.Empty, security.LastAcceptedTimeStep, out var step))
                accepted = await SpendStepAsync(db.UserSecurities, security, step, context.RequestAborted);
        }
        if (!accepted)
            return await SecondFactorFailedAsync(session, user, users, db, context, time, request.RecoveryCode is { Length: > 0 } ? "recovery-code" : "totp",
                Problem("MFA_CHALLENGE_INVALID", "Doğrulama kodu veya kurtarma kodu geçersiz.", 400));
        MfaAttemptPolicy.RegisterSuccess(session);
        await PasswordCheck.RegisterSuccessAsync(context, users, user);
        // Also the record FinishMfaSignInAsync's workspace step (and ChangePasswordAsync) looks for.
        AuthAudit.Record(db, context, AuthAudit.MfaSucceeded, session.UserId, session.TenantId,
            $"{(request.RecoveryCode is { Length: > 0 } ? "recovery-code" : "totp")}; {NewSignInNotice.ReasonPart(SignInDevice.Of(context))}",
            time.GetUtcNow(), session.Id);
        return await FinishMfaSignInAsync(session, user, request.TenantId, db, context, time, hasher, notice, history);
    }

    // After the second factor: a session that started without a workspace (an account with several and an authenticator,
    // G8) takes the one requested, or the only one. With several and none chosen it stays at this step, the second
    // factor recorded as passed, and the answer lists the workspaces by name; the next request only names one.
    private static async Task<IResult> FinishMfaSignInAsync(UserSession session, ApplicationUser user, Guid? requestedTenantId, AppDbContext db,
        HttpContext context, TimeProvider time, TokenHasher hasher, NewSignInNotice notice, SignInDeviceHistory history)
    {
        if (session.TenantId is null)
        {
            var memberships = await ActiveTenantMemberships(db, session.UserId).OrderBy(x => x.CreatedAt).ToListAsync(context.RequestAborted);
            var membership = requestedTenantId is Guid requested ? memberships.SingleOrDefault(x => x.TenantId == requested) : memberships.Count == 1 ? memberships[0] : null;
            if (membership is null && (memberships.Count > 0 || !await PendingInvitations.AnyAsync(db, session.UserId, time.GetUtcNow(), context.RequestAborted)))
            {
                await db.SaveChangesAsync(context.RequestAborted);
                return memberships.Count == 0
                    ? Problem("TENANT_NOT_AVAILABLE", "Aktif çalışma alanı bulunamadı.", 403)
                    : await TenantSelectionRequiredAsync(context, db, memberships);
            }
            session.TenantId = membership?.TenantId;
        }
        // A forced password change follows the second factor.
        session.State = user.ForcePasswordChange ? SessionState.PasswordChangeRequired : SessionState.Active;
        session.ExpiresAt = SessionLifetime.IdleExpiry(session, time.GetUtcNow());
        // The session's token changes as it gains the second factor (as after a password change): a token seen before
        // the step, the half-signed-in cookie, signs nothing in.
        var raw = TokenHasher.NewToken(); session.TokenHash = hasher.Hash(raw);
        await db.SaveChangesAsync(context.RequestAborted); SetSessionCookie(context.Response, raw, SessionLifetime.CookieExpiry(session));
        if (session.TenantId is Guid signedInTenant) await notice.AfterSignInAsync(history, user.Id, signedInTenant, session.Id, DisplayName(user), SignInDevice.Of(context), time.GetUtcNow());
        return Results.Ok(new { state = SessionStateWire(session.State) });
    }

    private static string DisplayName(ApplicationUser user) => string.IsNullOrWhiteSpace(user.DisplayName) ? user.Email ?? user.Id.ToString("D") : user.DisplayName;

    private static async Task<IResult> TenantSelectionRequiredAsync(HttpContext context, AppDbContext db, IReadOnlyList<TenantMembership> memberships)
    {
        var tenantIds = memberships.Select(x => x.TenantId).ToArray();
        var tenants = await db.Tenants.AsNoTracking().Where(x => x.Status == RecordStatus.Active && tenantIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, context.RequestAborted);
        return ApiProblems.Of(context, "TENANT_SELECTION_REQUIRED", "Devam etmek için bir çalışma alanı seçin.", 409, new Dictionary<string,
            object?>
        {
            ["tenants"] = memberships.Select(x =>
                new { id = x.TenantId, displayName = tenants.GetValueOrDefault(x.TenantId)?.DisplayName ?? x.TenantId.ToString("D") })
                .ToList()
        });
    }

    // Refused while a workspace of the account requires the second factor of its role, before the password and the code are
    // looked at (a code works once). Turning it off ends every other session with its phone; all of it is saved or none.
    private static async Task<IResult> MfaDisableAsync(ReauthenticateRequest request, HttpContext context, UserManager<ApplicationUser> users,
        AppDbContext db, IDataProtectionProvider protection, TotpService totp, TokenHasher hasher, TimeProvider time, IConfiguration configuration, TenantSecurityPolicy securityPolicy)
    {
        var session = RequireSession(context, SessionState.Active); if (session is null) return Forbidden(context);
        if (await securityPolicy.RequiresMfaOfUserAsync(configuration, session.UserId, context.RequestAborted))
            return Problem("MFA_DISABLE_NOT_ALLOWED", "Bu hesap için iki adımlı doğrulama zorunlu; kapatılamaz.", 409);
        var user = await users.FindByIdAsync(session.UserId.ToString()); if (user is null || !await PasswordCheck.VerifyAsync(context, users, user, request.Password)) return await PasswordRecheckFailedAsync(session, user, users, db, context, time);
        var security = await db.UserSecurities.SingleAsync(x => x.UserId == user.Id, context.RequestAborted);
        if (security.TotpState != TotpState.Enabled) return Problem("MFA_NOT_ENABLED", "İki adımlı doğrulama açık değil.", 409);
        if (!await ValidateSecondFactorAsync(request, session.UserId, security, context, db, protection, totp, hasher, time))
            return await SecondFactorFailedAsync(session, user, users, db, context, time, SecondFactorMethod(request));
        MfaAttemptPolicy.RegisterSuccess(session);
        await PasswordCheck.RegisterSuccessAsync(context, users, user);
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(context.RequestAborted);
        security.TotpState = TotpState.Disabled; security.ProtectedTotpSecret = null; security.EnrollmentExpiresAt = null;
        security.PendingProtectedTotpSecret = null; security.PendingEnrollmentExpiresAt = null; security.LastAcceptedTimeStep = null;
        security.RecoveryBatchId = null; security.BumpVersion();
        user.BumpSessionVersion(); session.SessionVersion = user.SessionVersion;
        await db.SaveChangesAsync(context.RequestAborted);
        await db.RecoveryCodes.Where(x => x.UserId == user.Id && x.InvalidatedAt == null).ExecuteUpdateAsync(x => x.SetProperty(c => c.InvalidatedAt, now), context.RequestAborted);
        var revoked = await UserSessionStore.EndOthersAsync(db, user.Id, session.Id, now, context.RequestAborted);
        AuthAudit.Record(db, context, AuthAudit.MfaDisabled, user.Id, session.TenantId, $"recovery-codes-invalidated; other-sessions-revoked={revoked.Sessions}", now, session.Id);
        await db.SaveChangesAsync(context.RequestAborted); await transaction.CommitAsync(context.RequestAborted);
        return Results.NoContent();
    }

    private static async Task<IResult> RecoveryRegenerateAsync(ReauthenticateRequest request, HttpContext context,
        UserManager<ApplicationUser> users, AppDbContext db, IDataProtectionProvider protection, TotpService totp, TokenHasher hasher,
        TimeProvider time)
    {
        var session = RequireSession(context, SessionState.Active); if (session is null) return Forbidden(context);
        var user = await users.FindByIdAsync(session.UserId.ToString()); if (user is null || !await PasswordCheck.VerifyAsync(context, users, user, request.Password)) return await PasswordRecheckFailedAsync(session, user, users, db, context, time);
        var security = await db.UserSecurities.SingleAsync(x => x.UserId == user.Id, context.RequestAborted); if (security.TotpState != TotpState.Enabled) return Problem("MFA_NOT_ENABLED", "İki adımlı doğrulama açık değil.", 409);
        if (!await ValidateSecondFactorAsync(request, session.UserId, security, context, db, protection, totp, hasher, time))
            return await SecondFactorFailedAsync(session, user, users, db, context, time, SecondFactorMethod(request));
        MfaAttemptPolicy.RegisterSuccess(session);
        await PasswordCheck.RegisterSuccessAsync(context, users, user);
        AuthAudit.Record(db, context, AuthAudit.RecoveryCodesRegenerated, user.Id, session.TenantId, "previous-codes-invalidated", time.GetUtcNow(), session.Id);
        await using var transaction = await db.Database.BeginTransactionAsync(context.RequestAborted);
        await db.RecoveryCodes.Where(x => x.UserId == user.Id && x.InvalidatedAt == null).ExecuteUpdateAsync(x => x.SetProperty(c => c.InvalidatedAt, time.GetUtcNow()), context.RequestAborted);
        // The version moves with the set: of two renewals at the same moment one is refused, so the codes a person was shown are the valid ones.
        security.BumpVersion();
        var codes = ReplaceRecoveryCodes(db, security, hasher, time.GetUtcNow()); await db.SaveChangesAsync(context.RequestAborted); await transaction.CommitAsync(context.RequestAborted);
        return Results.Ok(new { recoveryCodes = codes });
    }

    private static async Task<IResult> RevokeSessionAsync(Guid id, HttpContext context, AppDbContext db, TimeProvider time)
    {
        var current = RequireSession(context, SessionState.Active); if (current is null) return Forbidden(context);
        var target = await db.UserSessions.AcrossTenants("UserSession@AuthEndpoints.RevokeSessionAsync")
            .SingleOrDefaultAsync(x => x.Id == id && x.UserId == current.UserId, context.RequestAborted); if (target is null) return ApiProblems.NotFound(context, "Oturum bulunamadı.");
        // The session ends first, then the phone it registered loses its notifications (PushSettingsService.RegisterDeviceAsync).
        await using var transaction = await db.Database.BeginTransactionAsync(context.RequestAborted);
        target.State = SessionState.Revoked; target.RevokedAt = time.GetUtcNow();
        AuthAudit.Record(db, context, AuthAudit.SessionRevoked, current.UserId, current.TenantId, target.Id == current.Id ? "current-session" : "by-user", target.RevokedAt.Value, target.Id);
        await db.SaveChangesAsync(context.RequestAborted);
        await PushDeviceStore.RemoveForSessionsAsync(db, current.UserId, [target.Id], context.RequestAborted);
        await transaction.CommitAsync(context.RequestAborted);
        return Results.NoContent();
    }

    private static async Task<IResult> RevokeOthersAsync(HttpContext context, AppDbContext db, TimeProvider time)
    {
        var current = RequireSession(context, SessionState.Active); if (current is null) return Forbidden(context);
        await using var transaction = await db.Database.BeginTransactionAsync(context.RequestAborted);
        var revoked = await UserSessionStore.EndOthersAsync(db, current.UserId, current.Id, time.GetUtcNow(), context.RequestAborted);
        AuthAudit.Record(db, context, AuthAudit.OtherSessionsRevoked, current.UserId, current.TenantId, $"count={revoked.Sessions}", time.GetUtcNow(), current.Id);
        await db.SaveChangesAsync(context.RequestAborted);
        await transaction.CommitAsync(context.RequestAborted);
        return Results.NoContent();
    }

    private static async Task<IResult> DeleteClosedSessionAsync(Guid id, HttpContext context, AppDbContext db)
    {
        var current = RequireSession(context, SessionState.Active); if (current is null) return Forbidden(context);
        if (id == current.Id) return Problem("CURRENT_SESSION_DELETE_REFUSED", "Açık olan oturum silinemez.", 409);
        var deleted = await db.UserSessions.AcrossTenants("UserSession@AuthEndpoints.DeleteClosedSessionAsync")
            .Where(x => x.Id == id && x.UserId == current.UserId && x.State == SessionState.Revoked)
            .ExecuteDeleteAsync(context.RequestAborted);
        return deleted == 1 ? Results.NoContent() : Problem("SESSION_NOT_CLOSED", "Yalnız kapanmış oturumlar silinebilir.", 409);
    }

    private static async Task<IResult> DeleteClosedSessionsAsync(HttpContext context, AppDbContext db)
    {
        var current = RequireSession(context, SessionState.Active); if (current is null) return Forbidden(context);
        await db.UserSessions.AcrossTenants("UserSession@AuthEndpoints.DeleteClosedSessionsAsync")
            .Where(x => x.UserId == current.UserId && x.Id != current.Id && x.State == SessionState.Revoked)
            .ExecuteDeleteAsync(context.RequestAborted);
        return Results.NoContent();
    }

    // A wrong TOTP or recovery code counts in the session (the fifth ends it) and towards the account and
    // network limits. A sign-in still at the MFA step also ends when its network gets blocked; failures
    // from other networks never end a session.
    private static async Task<IResult> SecondFactorFailedAsync(UserSession session, ApplicationUser user, UserManager<ApplicationUser> users, AppDbContext db, HttpContext context, TimeProvider time, string method, IResult? refusal = null)
    {
        var now = time.GetUtcNow();
        var challenge = session.State == SessionState.MfaChallenge;
        // Counting writes the whole user row. A change confirmed while the code was being checked has moved its session version: written back
        // from before, it would sign out the person who made the change. (ApplicationUser.BumpSessionVersion refuses what still slips in between.)
        await db.Entry(user).ReloadAsync(CancellationToken.None);
        var failure = await PasswordCheck.RegisterFailureAsync(context, users, user);
        var ended = MfaAttemptPolicy.RegisterFailure(session, now);
        AuthAudit.Record(db, context, AuthAudit.MfaFailed, session.UserId, session.TenantId, $"{method}; attempt={session.MfaFailedAttempts}", now, session.Id);
        if (failure.Any) AuthAudit.Record(db, context, AuthAudit.AccountLockedOut, session.UserId, session.TenantId, "failed-second-factor", now);
        if (ended || failure.NetworkBlocked && challenge) return await EndSessionAfterFailuresAsync(session, db, context, time, ended ? "too-many-second-factor-failures" : "network-blocked");
        await db.SaveChangesAsync(CancellationToken.None);
        return refusal ?? Problem("SECOND_FACTOR_FAILED", "İkinci doğrulama kodu kabul edilmedi.", 401);
    }

    private static async Task<IResult> EndSessionAfterFailuresAsync(UserSession session, AppDbContext db, HttpContext context, TimeProvider time, string reason)
    {
        var now = time.GetUtcNow();
        // The session ends first, then the phone it registered loses its notifications (as in RevokeSessionAsync).
        await using var transaction = await db.Database.BeginTransactionAsync(CancellationToken.None);
        MfaAttemptPolicy.Revoke(session, now);
        AuthAudit.Record(db, context, AuthAudit.SessionRevoked, session.UserId, session.TenantId, reason, now, session.Id);
        await db.SaveChangesAsync(CancellationToken.None);
        await PushDeviceStore.RemoveForSessionsAsync(db, session.UserId, [session.Id], CancellationToken.None);
        await transaction.CommitAsync(CancellationToken.None);
        context.Response.Cookies.Delete(SessionAuthMiddleware.CookieName(context), new CookieOptions { Secure = SecureCookie(context), Path = "/" });
        return Problem("MFA_ATTEMPTS_EXCEEDED", "Doğrulama tamamlanamadı ve oturum kapatıldı; yeniden giriş yapın.", 401);
    }

    // PasswordCheck already counted the wrong password towards the limits.
    private static async Task<IResult> PasswordRecheckFailedAsync(UserSession session, ApplicationUser? user, UserManager<ApplicationUser> users, AppDbContext db, HttpContext context, TimeProvider time)
    {
        var now = time.GetUtcNow();
        AuthAudit.Record(db, context, AuthAudit.ReauthenticationFailed, session.UserId, session.TenantId, "password", now, session.Id);
        if (user is not null && await PasswordCheck.IsBlockedAsync(context, users, user)) AuthAudit.Record(db, context, AuthAudit.AccountLockedOut, session.UserId, session.TenantId, "failed-reauthentication", now);
        await db.SaveChangesAsync(CancellationToken.None);
        return Problem("REAUTHENTICATION_FAILED", "Parola doğrulanamadı.", 401);
    }

    // The re-check other areas ask for before an account change (Ayarlar › Kullanıcılar): the signed-in user's
    // password, and with an authenticator on, its current code or a recovery code, counted like the steps above.
    // Null when it passed; otherwise the refusal to return. It counts and records on the request's own context (the
    // scoped one every endpoint and service of the request shares), so a caller needs no AppDbContext of its own (ARC-004).
    internal static async Task<IResult?> ReauthenticateAsync(ReauthenticateRequest request, HttpContext context, UserManager<ApplicationUser> users, IDataProtectionProvider protection, TotpService totp, TokenHasher hasher, TimeProvider time)
    {
        var session = RequireSession(context, SessionState.Active); if (session is null) return Forbidden(context);
        var db = context.RequestServices.GetRequiredService<AppDbContext>();
        var user = await users.FindByIdAsync(session.UserId.ToString());
        if (user is null || !await PasswordCheck.VerifyAsync(context, users, user, request.Password)) return await PasswordRecheckFailedAsync(session, user, users, db, context, time);
        var security = await db.UserSecurities.SingleAsync(x => x.UserId == user.Id, context.RequestAborted);
        if (security.TotpState == TotpState.Enabled && !await ValidateSecondFactorAsync(request, session.UserId, security, context, db, protection, totp, hasher, time))
            return await SecondFactorFailedAsync(session, user, users, db, context, time, SecondFactorMethod(request));
        MfaAttemptPolicy.RegisterSuccess(session);
        await PasswordCheck.RegisterSuccessAsync(context, users, user);
        return null;
    }

    // The re-check that asks for the authenticator alone, for "Paneline Gir" (SupportSessionEndpoints; the owner's decision of 31 Dec 2026): a code or
    // a recovery code, spent once and counted like the ones above. An account without an enabled authenticator is refused, so it never
    // passes without a code. The counters of wrong passwords stay as they are: only a step that also asked for the password clears them.
    // Null when it passed; otherwise the refusal to return.
    internal static async Task<IResult?> ReauthenticateByCodeAsync(string? code, string? recoveryCode, HttpContext context, UserManager<ApplicationUser> users,
        IDataProtectionProvider protection, TotpService totp, TokenHasher hasher, TimeProvider time)
    {
        var session = RequireSession(context, SessionState.Active); if (session is null) return Forbidden(context);
        var db = context.RequestServices.GetRequiredService<AppDbContext>();
        var user = await users.FindByIdAsync(session.UserId.ToString()); if (user is null) return Forbidden(context);
        var request = new ReauthenticateRequest(string.Empty, code, recoveryCode);
        // The network's own block after wrong tries: nothing is checked, and the try is still written down.
        if (await PasswordCheck.IsBlockedAsync(context, users, user, signedIn: true))
        {
            AuthAudit.Record(db, context, AuthAudit.MfaFailed, session.UserId, session.TenantId, $"{SecondFactorMethod(request)}; network-blocked", time.GetUtcNow(), session.Id);
            await db.SaveChangesAsync(CancellationToken.None);
            return Problem("RATE_LIMITED", "Çok fazla yanlış deneme yapıldı. Bir süre sonra yeniden deneyin.", 429);
        }
        var security = await db.UserSecurities.SingleAsync(x => x.UserId == user.Id, context.RequestAborted);
        if (security.TotpState != TotpState.Enabled) return Problem("MFA_ENROLLMENT_REQUIRED", ElevatedRoleMfaMiddleware.PlatformMessage, 403);
        if (!await ValidateSecondFactorAsync(request, session.UserId, security, context, db, protection, totp, hasher, time))
            return await SecondFactorFailedAsync(session, user, users, db, context, time, SecondFactorMethod(request), Problem("SECOND_FACTOR_FAILED", "Doğrulama kodu kabul edilmedi.", 401));
        if (session.MfaFailedAttempts == 0) return null;
        MfaAttemptPolicy.RegisterSuccess(session);
        await db.SaveChangesAsync(CancellationToken.None);
        return null;
    }

    // The re-check before a reset that empties data (Paneli Tamamen Sıfırla, a connection's Tam Sıfırlama, Bağlantıyı
    // Sil). One passed re-check covers this session's resets for RecentReauthentication.Window, so Ayarlar › Veri can run
    // several marketplaces' resets and the category cleanup in a row with one password and one authenticator code (the
    // code is refused a second time). A request without a password is refused before anything is counted.
    internal static async Task<IResult?> ReauthenticateForResetAsync(string? password, string? code, string? recoveryCode, HttpContext context,
        UserManager<ApplicationUser> users, IDataProtectionProvider protection, TotpService totp, TokenHasher hasher, TimeProvider time)
    {
        var session = CurrentSession(context);
        if (session is not null && RecentReauthentication.IsFresh(session.Id, time.GetUtcNow())) return null;
        if (string.IsNullOrEmpty(password))
            return Problem("REAUTHENTICATION_REQUIRED", "Bu işlem için parolanızı (iki adımlı doğrulama açıksa kodunuzu da) yeniden girin.", 400);
        var refusal = await ReauthenticateAsync(new ReauthenticateRequest(password, code, recoveryCode), context, users, protection, totp, hasher, time);
        if (refusal is null && session is not null) RecentReauthentication.Mark(session.Id, time.GetUtcNow());
        return refusal;
    }

    private static string SecondFactorMethod(ReauthenticateRequest request) => string.IsNullOrWhiteSpace(request.RecoveryCode) ? "totp" : "recovery-code";

    private static async Task<bool> ValidateSecondFactorAsync(ReauthenticateRequest request, Guid userId, UserSecurity security, HttpContext context,
        AppDbContext db, IDataProtectionProvider protection, TotpService totp, TokenHasher hasher, TimeProvider time)
    {
        if (!string.IsNullOrWhiteSpace(request.RecoveryCode))
            return await ConsumeRecoveryCodeAsync(db.RecoveryCodes, request.RecoveryCode, userId, security, hasher, time, context.RequestAborted);
        if (string.IsNullOrWhiteSpace(request.Code) || security.ProtectedTotpSecret is null) return false;
        var secret = UnprotectTotp(protection, userId, security.ProtectedTotpSecret);
        if (!totp.TryValidate(secret, request.Code, security.LastAcceptedTimeStep, out var step)) return false;
        if (!await SpendStepAsync(db.UserSecurities, security, step, context.RequestAborted)) return false;
        // The step went past the change tracker and moved the row's version: without reading it again the caller's own change to
        // the row (a new, replaced or removed authenticator, new recovery codes) is refused as another session's (409).
        // A replacement confirmed just before this read is seen here; one confirmed after it is refused by the version.
        var checkedAgainst = security.ProtectedTotpSecret;
        await db.Entry(security).ReloadAsync(context.RequestAborted);
        return security.TotpState == TotpState.Enabled && security.ProtectedTotpSecret == checkedAgainst;
    }

    // Spends the step of a code, once, and only while the authenticator the code was checked against is still the account's: one replaced or
    // turned off since the row was read makes the code a wrong one. Not by the row's version: another sign-in meanwhile moves that too.
    // Neither off nor pending instead of "is Enabled": a stored state this version does not know (TotpStateConverter) is no "ENABLED" in SQL.
    private static async Task<bool> SpendStepAsync(IQueryable<UserSecurity> rows, UserSecurity read, long step, CancellationToken cancellationToken) =>
        await rows.Where(x => x.UserId == read.UserId && x.TotpState != TotpState.Disabled && x.TotpState != TotpState.Pending && x.ProtectedTotpSecret == read.ProtectedTotpSecret
                && (x.LastAcceptedTimeStep == null || x.LastAcceptedTimeStep < step))
            .ExecuteUpdateAsync(update => update.SetProperty(x => x.LastAcceptedTimeStep, step).SetProperty(x => x.Version, x => x.Version + 1), cancellationToken) == 1;

    // Only a code of the current set counts: a code of an earlier set (before the authenticator was
    // replaced or the codes regenerated) is refused even if its row was somehow not invalidated.
    private static async Task<bool> ConsumeRecoveryCodeAsync(IQueryable<RecoveryCode> rows, string code, Guid userId, UserSecurity security, TokenHasher hasher, TimeProvider time, CancellationToken cancellationToken)
    {
        if (security.RecoveryBatchId is not Guid batch) return false;
        var digests = RecoveryCodes.Digests(hasher, code);
        var consumed = await rows.Where(x => x.UserId == userId && x.BatchId == batch && digests.Contains(x.CodeDigest) && x.UsedAt == null && x.InvalidatedAt == null)
            .ExecuteUpdateAsync(update => update.SetProperty(x => x.UsedAt, time.GetUtcNow()), cancellationToken);
        return consumed == 1;
    }

    private static List<string> ReplaceRecoveryCodes(AppDbContext db, UserSecurity security, TokenHasher hasher, DateTimeOffset now)
    {
        var batch = Guid.NewGuid(); var codes = Enumerable.Range(0, RecoveryCodes.Count).Select(_ => RecoveryCodes.NewCode()).ToList();
        db.RecoveryCodes.AddRange(codes.Select(code => new RecoveryCode { Id = Guid.NewGuid(), UserId = security.UserId, BatchId = batch, CodeDigest = hasher.Hash(RecoveryCodes.Canonical(code)), CreatedAt = now }));
        security.RecoveryBatchId = batch;
        return codes;
    }

    // Authenticator secrets are bound to their user (BoundSecret); secrets stored before that still read.
    internal static string ProtectTotp(IDataProtectionProvider protection, Guid userId, byte[] secret) =>
        BoundSecret.Protect(protection.CreateProtector(TotpPurpose), BoundSecret.UserScope(userId), Convert.ToBase64String(secret));

    internal static byte[] UnprotectTotp(IDataProtectionProvider protection, Guid userId, string stored) =>
        Convert.FromBase64String(BoundSecret.Unprotect(protection.CreateProtector(TotpPurpose), BoundSecret.UserScope(userId), stored));

    private static UserSession? CurrentSession(HttpContext context) => context.Items["UserSession"] as UserSession;
    private static UserSession? RequireSession(HttpContext context, params SessionState[] allowed) => CurrentSession(context) is { } session && allowed.Contains(session.State) ? session : null;
    // No session at all is "signed out" (401, the panel shows the sign-in screen); a session at another
    // step is refused (403).
    private static IResult Forbidden(HttpContext context) => CurrentSession(context) is null
        ? Problem("AUTHENTICATION_REQUIRED", "Oturum bulunamadı.", 401)
        : Problem("SESSION_STATE_FORBIDDEN", "Oturumun şu anki adımı bu işleme izin vermiyor.", 403);
    private static IResult Problem(string code, string message, int status) => ApiProblems.Of(null, code, message, status);
    private static IResult InvalidCredentials() => Problem("INVALID_CREDENTIALS", "E-posta veya parola hatalı.", 401);
    private static IResult InvalidBody(string message) => Problem("INVALID_REQUEST", message, 400);
    private static IQueryable<TenantMembership> ActiveTenantMemberships(AppDbContext db, Guid userId) =>
        db.TenantMemberships.AcrossTenants("TenantMembership@AuthEndpoints.ActiveTenantMemberships").AsNoTracking()
            .Where(x => x.UserId == userId && x.Status == RecordStatus.Active)
            .Join(db.Tenants.AsNoTracking().Where(x => x.Status == RecordStatus.Active), membership => membership.TenantId, tenant => tenant.Id, (membership, _) => membership);
    private static Task<bool> HasActiveTenantMembershipAsync(AppDbContext db, Guid userId, Guid tenantId, CancellationToken cancellationToken) =>
        ActiveTenantMemberships(db, userId).AnyAsync(x => x.TenantId == tenantId, cancellationToken);
    internal static void SetSessionCookie(HttpResponse response, string token, DateTimeOffset? expires) =>
        response.Cookies.Append(SessionAuthMiddleware.CookieName(response.HttpContext), token,
            new CookieOptions
            {
                HttpOnly = true,
                Secure = SecureCookie(response.HttpContext),
                SameSite = SameSiteMode.Lax,
                Path = "/",
                Expires = expires
            });
    private static bool SecureCookie(HttpContext context) => !string.Equals(context.RequestServices.GetRequiredService<IConfiguration>()["MARKETPLACEHUB_ENVIRONMENT"], "PILOT_LOCAL", StringComparison.OrdinalIgnoreCase) || context.Request.IsHttps;
    internal static string Base32(byte[] data)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567"; var output = new StringBuilder();
        var buffer = 0; var bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b; bits += 8;
            while (bits >= 5)
            {
                output.Append(alphabet[(buffer >> (bits - 5)) & 31]); bits -= 5;
            }
        }
        if (bits > 0) output.Append(alphabet[(buffer << (5 - bits)) & 31]);
        return output.ToString();
    }
    // The setup key in groups of four, as authenticator apps show it for typing in by hand.
    internal static string GroupedKey(string base32) => string.Join(' ', base32.Chunk(4).Select(chunk => new string(chunk)));
    private static string SessionStateWire(SessionState state) => state switch { SessionState.PasswordChangeRequired => "PASSWORD_CHANGE_REQUIRED", SessionState.MfaChallenge => "MFA_CHALLENGE", SessionState.Active => "ACTIVE", _ => "REVOKED" };

    public sealed record LoginRequest(string Email, string Password, Guid? TenantId = null, bool RememberMe = false);
    public sealed record ChangePasswordRequest(string CurrentPassword, string NewPassword);
    public sealed record CodeRequest(string Code, string? RecoveryCode = null, Guid? TenantId = null);
    public sealed record ReauthenticateRequest(string Password, string? Code = null, string? RecoveryCode = null);
}
