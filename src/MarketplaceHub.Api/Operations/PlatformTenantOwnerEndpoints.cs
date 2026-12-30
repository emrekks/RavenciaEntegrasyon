using MarketplaceHub.Api.Common;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Api.Settings;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Identity;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Operations;

// A workspace and its owner, for the platform administrator alone (PlatformTenantOwnerService; no screen calls it yet).
//   POST /api/v1/platform/tenants                                       Yeni Firma; refused while Platform:TenantOpeningEnabled is off
//   POST /api/v1/platform/tenants/{id}/owner                            names the owner of a workspace that has none yet
//   POST /api/v1/platform/tenants/{id}/owners/{userId}/password-reset   Sahip Parolasını Sıfırla
//   POST /api/v1/platform/tenants/{id}/owners/{userId}/mfa-reset        İki Adımlı Doğrulamayı Sıfırla
//   POST /api/v1/platform/tenants/{id}/owners/{userId}/unlock           Kilidi Aç
// Each asks for the password (and the code) again. A one-time password is answered once and never stored for a replay (SecretResponseRoutes).
public static class PlatformTenantOwnerEndpoints
{
    // Code: the authenticator's, as in every other request; the workspace's own short name is ShortName.
    public sealed record OpenRequest(string? DisplayName, string? ShortName, string? OwnerName, string? OwnerEmail, string? Reason, string? Password, string? Code = null, string? RecoveryCode = null);
    public sealed record OwnerRequest(string? OwnerName, string? OwnerEmail, string? Reason, string? Password, string? Code = null, string? RecoveryCode = null);
    // Invited: the e-mail has an account, which sees the invitation when it signs in and accepts it with InvitationCode; else TemporaryPassword is the new account's.
    public sealed record OwnerGivenView(Guid TenantId, bool Invited, string? TemporaryPassword, string? InvitationCode);

    public static IEndpointRouteBuilder MapPlatformTenantOwnerEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/platform/tenants").WithGates(ApiGate.Platform, ApiGate.Platform);
        group.MapPost("", OpenAsync).RequireRateLimiting(AuthEndpoints.StepRateLimit).RequireIdempotencyKey().Produces<OwnerGivenView>();
        group.MapPost("/{id:guid}/owner", SetOwnerAsync).RequireRateLimiting(AuthEndpoints.StepRateLimit).RequireIdempotencyKey().Produces<OwnerGivenView>();
        group.MapPost("/{id:guid}/owners/{userId:guid}/password-reset", ResetPasswordAsync).RequireRateLimiting(AuthEndpoints.StepRateLimit)
            .NotIdempotent("each call issues a new one-time temporary password and ends the owner's sessions").Produces<TemporaryPasswordView>();
        group.MapPost("/{id:guid}/owners/{userId:guid}/mfa-reset", ResetMfaAsync).RequireRateLimiting(AuthEndpoints.StepRateLimit)
            .Idempotent("clears the owner's second factor; a repeat is refused (409) and changes nothing").Produces(StatusCodes.Status204NoContent);
        group.MapPost("/{id:guid}/owners/{userId:guid}/unlock", UnlockAsync).RequireRateLimiting(AuthEndpoints.StepRateLimit)
            .Idempotent("lifts the owner's sign-in block; a repeat finds none (409) and changes nothing").Produces(StatusCodes.Status204NoContent);
        return endpoints;
    }

    private static async Task<IResult> OpenAsync(OpenRequest request, PlatformTenantOwnerService owners, HttpContext http, UserManager<ApplicationUser> users, IDataProtectionProvider protection, TotpService totp, TokenHasher hasher,
        TimeProvider time)
    {
        if (RequireIdempotency(http) is { } missingKey) return missingKey;
        var shortName = request.ShortName?.Trim() ?? string.Empty;
        if (PlatformTenantEndpoints.NameOf(request.DisplayName) is not { } displayName) return Invalid(PlatformTenantEndpoints.NameMessage);
        if (!PlatformTenantOwnerService.IsCode(shortName)) return Invalid("Kısa ad 3-40 karakter olmalı; yalnız küçük harf (a-z), rakam ve aralarda tek tire içerebilir.");
        if (Owner(request.OwnerName, request.OwnerEmail) is not { } owner) return Invalid(OwnerMessage);
        return await RunAsync(request.Reason, new(request.Password ?? string.Empty, request.Code, request.RecoveryCode), http, users, protection, totp, hasher, time,
            (actor, reason) => owners.OpenAsync(actor, displayName, shortName, owner, reason, http.TraceIdentifier, http.RequestAborted), Given);
    }

    private static async Task<IResult> SetOwnerAsync(Guid id, OwnerRequest request, PlatformTenantOwnerService owners, HttpContext http, UserManager<ApplicationUser> users, IDataProtectionProvider protection, TotpService totp, TokenHasher hasher,
        TimeProvider time)
    {
        if (RequireIdempotency(http) is { } missingKey) return missingKey;
        if (Owner(request.OwnerName, request.OwnerEmail) is not { } owner) return Invalid(OwnerMessage);
        return await RunAsync(request.Reason, new(request.Password ?? string.Empty, request.Code, request.RecoveryCode), http, users, protection, totp, hasher, time,
            (actor, reason) => owners.SetOwnerAsync(id, actor, owner, reason, http.TraceIdentifier, http.RequestAborted), Given);
    }

    private static Task<IResult> ResetPasswordAsync(Guid id, Guid userId, PlatformTenantEndpoints.ChangeRequest request, PlatformTenantOwnerService owners, NewSignInNotice mail, HttpContext http, UserManager<ApplicationUser> users,
        IDataProtectionProvider protection, TotpService totp, TokenHasher hasher, TimeProvider time) =>
        RunAsync(request.Reason, new(request.Password ?? string.Empty, request.Code, request.RecoveryCode), http, users, protection, totp, hasher, time,
            (actor, reason) => owners.ResetPasswordAsync(id, userId, actor, reason, http.TraceIdentifier, http.RequestAborted), given =>
            {
                _ = Task.Run(() => mail.MailAsync(id, userId, PlatformTenantOwnerService.NoticeTitle, given.Notice!));
                return Results.Ok(new TemporaryPasswordView(given.Password!));
            });

    private static Task<IResult> ResetMfaAsync(Guid id, Guid userId, PlatformTenantEndpoints.ChangeRequest request, PlatformTenantOwnerService owners, NewSignInNotice mail, HttpContext http, UserManager<ApplicationUser> users,
        IDataProtectionProvider protection, TotpService totp, TokenHasher hasher, TimeProvider time) =>
        RunAsync(request.Reason, new(request.Password ?? string.Empty, request.Code, request.RecoveryCode), http, users, protection, totp, hasher, time,
            (actor, reason) => owners.ResetMfaAsync(id, userId, actor, reason, http.TraceIdentifier, http.RequestAborted), given =>
            {
                _ = Task.Run(() => mail.MailAsync(id, userId, PlatformTenantOwnerService.MfaNoticeTitle, given.Notice!));
                return Results.NoContent();
            });

    private static Task<IResult> UnlockAsync(Guid id, Guid userId, PlatformTenantEndpoints.ChangeRequest request, PlatformTenantOwnerService owners, PlatformTenantProblemCounts counts, HttpContext http, UserManager<ApplicationUser> users,
        IDataProtectionProvider protection, TotpService totp, TokenHasher hasher, TimeProvider time) =>
        RunAsync(request.Reason, new(request.Password ?? string.Empty, request.Code, request.RecoveryCode), http, users, protection, totp, hasher, time,
            (actor, reason) => owners.UnlockAsync(id, userId, actor, reason, http.TraceIdentifier, http.RequestAborted), _ =>
            {
                counts.Forget(id);
                return Results.NoContent();
            });

    private static async Task<IResult> RunAsync(string? reasonText, AuthEndpoints.ReauthenticateRequest reauthentication, HttpContext http, UserManager<ApplicationUser> users, IDataProtectionProvider protection, TotpService totp, TokenHasher hasher,
        TimeProvider time, Func<Guid, string, Task<PlatformOwnerResult>> work, Func<PlatformOwnerResult, IResult> done)
    {
        if (http.Items["UserSession"] is not UserSession session) return ApiProblems.Unauthenticated(http);
        var reason = reasonText?.Trim() ?? string.Empty;
        if (reason.Length is 0 or > PlatformTenantEndpoints.ReasonLength) return Invalid($"Nedeni yazın (en çok {PlatformTenantEndpoints.ReasonLength} karakter).");
        if (await AuthEndpoints.ReauthenticateAsync(reauthentication, http, users, protection, totp, hasher, time) is { } refusal) return refusal;
        var result = await work(session.UserId, reason);
        return result.Outcome switch
        {
            PlatformOwnerOutcome.Done => done(result),
            PlatformOwnerOutcome.OpeningIsOff => ApiProblems.Of(null, "PLATFORM_TENANT_OPENING_OFF", "Yeni firma açma bu kurulumda kapalı.", 409),
            PlatformOwnerOutcome.NoRoom => ApiProblems.Of(null, "PLATFORM_TENANT_NO_ROOM", "Sunucu doluluk sınırını aştı; yeni firma açılamıyor. Aşılan sınır Admin Paneli'nde yazar.", 409),
            PlatformOwnerOutcome.CodeTaken => ApiProblems.Of(null, "PLATFORM_TENANT_CODE_TAKEN", "Bu kısa ad kullanılıyor; başka bir kısa ad yazın.", 409),
            PlatformOwnerOutcome.HasOwner => ApiProblems.Of(null, "PLATFORM_TENANT_HAS_OWNER", "Bu çalışma alanının sahibi var; yeni sahibi oradaki sahip ekler.", 409),
            PlatformOwnerOutcome.AlreadyMember => ApiProblems.Of(null, "USER_ALREADY_MEMBER", "Bu e-posta adresiyle bir kullanıcı bu çalışma alanında zaten var.", 409),
            PlatformOwnerOutcome.InvitationWaits => ApiProblems.Of(null, "INVITATION_PENDING", "Bu e-posta adresine bu çalışma alanından gönderilmiş, yanıt bekleyen bir davet var.", 409),
            PlatformOwnerOutcome.Administrator => ApiProblems.Of(null, "USER_IS_PLATFORM_ADMINISTRATOR", "Bu hesap Admin Paneli'ni yönetiyor; girişi buradan değiştirilemez.", 409),
            PlatformOwnerOutcome.Host => ApiProblems.Of(null, "PLATFORM_TENANT_IS_OWN",
                "Kendi çalışma alanınızda çalışan hesap buradan sıfırlanamaz; Ayarlar › Kullanıcılar'ı kullanın. Başka bir firmada da çalışıyorsa önce kendi çalışma alanınızda Pasife Alın.", 409),
            PlatformOwnerOutcome.MfaIsOff => ApiProblems.Of(null, "PLATFORM_OWNER_MFA_OFF", "Bu hesabın iki adımlı doğrulaması açık değil.", 409),
            PlatformOwnerOutcome.NotLocked => ApiProblems.Of(null, "PLATFORM_OWNER_NOT_LOCKED", "Bu hesabın girişi engelli değil; engel kendiliğinden kalkmış olabilir.", 409),
            PlatformOwnerOutcome.AdministratorAsOwner => ApiProblems.Of(null, "PLATFORM_TENANT_OWNER_IS_ADMINISTRATOR", "Bu hesap Admin Paneli'ni yönetiyor; bir firmanın sahibi yapılamaz. Başka bir e-posta yazın.", 409),
            PlatformOwnerOutcome.Closed => ApiProblems.Of(null, "PLATFORM_TENANT_CLOSED", "Bu çalışma alanı kapalı; önce Aktif Et, sonra sahip atayın.", 409),
            PlatformOwnerOutcome.EmailJustTaken => ApiProblems.Of(null, "PLATFORM_TENANT_OWNER_EMAIL_TAKEN", "Bu e-postaya az önce bir hesap açıldı; yeniden deneyin, hesaba davet gider.", 409),
            PlatformOwnerOutcome.AccountRefused => Invalid("Hesap için parola oluşturulamadı: " + result.Refusal),
            _ => ApiProblems.Of(null, "PLATFORM_TENANT_NOT_FOUND", "Firma ya da sahibi bulunamadı.", 404)
        };
    }

    private const string OwnerMessage = "Sahibin adını (en çok 160 karakter) ve geçerli bir e-posta adresini yazın.";

    private static PlatformOwner? Owner(string? name, string? email) =>
        (TypedName.Clean(name), email?.Trim()) is ({ Length: > 0 and <= PlatformTenantOwnerService.NameLength } ownerName, { } ownerEmail) && UserManagementEndpoints.IsEmail(ownerEmail) ? new(ownerName, ownerEmail) : null;

    private static IResult Given(PlatformOwnerResult given) => Results.Ok(new OwnerGivenView(given.TenantId, given.Invited, given.Password, given.InvitationCode));

    private static IResult Invalid(string message) => ApiProblems.Of(null, "INVALID_REQUEST", message, 400);
}
