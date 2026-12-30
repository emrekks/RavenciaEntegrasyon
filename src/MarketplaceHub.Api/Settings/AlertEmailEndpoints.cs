using System.Security.Cryptography;
using System.Text;
using MarketplaceHub.Api.Common;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Infrastructure.Alerts;
using MarketplaceHub.Infrastructure.Identity;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Settings;

// Ayarlar › Alarm Bildirimleri of a firm (owner and administrator only; RoleAuthorizationMiddleware) and the host's sync. The settings of
// the installation's own workspace are also the server's: they stand in Admin Paneli › Sunucu › Alarm E-postası, and there only the
// installation's administrator reads or changes them (RequireAdministratorInHostWorkspace).
//   GET  /api/v1/settings/alert-email        sender, recipients, whether an app password is saved (never the password)
//   PUT  /api/v1/settings/alert-email        save; a blank appPassword keeps the saved one; takes the signed-in
//                                            password (and authenticator code) again; audit-logged; removed recipients are told
//   POST /api/v1/settings/alert-email/test   sends the test alert with the saved settings (Gmail SMTPS 465)
//   GET  /internal/alert-settings             host sync: the owner's settings as alert_smtp.txt lines; 204 when none
//   POST /internal/alert-settings/import      host sync: the host file becomes the settings when the panel has none
// The /internal routes answer only requests from the server's own networks (Caddy also returns 404 to public
// sources) that carry the host token from deploy/secrets/alert_sync_token.txt (Alerts:HostSyncToken); without a
// configured token they do not exist (404).
public static class AlertEmailEndpoints
{
    public const string HostTokenHeader = "X-Ravencia-Host-Token";

    public sealed record SaveRequest(string? SenderAddress, List<string?>? Recipients, string? AppPassword,
        string? Password = null, string? Code = null, string? RecoveryCode = null);

    public static IEndpointRouteBuilder MapAlertEmailEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/api/v1/settings/alert-email").WithGates(ApiGate.Elevated, ApiGate.Elevated).RequireAdministratorInHostWorkspace();
        api.MapGet("", GetAsync).Produces<AlertEmailSettingsView>();
        api.MapPut("", SaveAsync).RequireRateLimiting(AuthEndpoints.StepRateLimit)
            .Idempotent("replaces the stored alert e-mail settings; If-Match refuses a stale repeat").Produces<AlertEmailSettingsView>().IfMatch(required: false);
        api.MapPost("/test", TestAsync).NotIdempotent("each call sends a test e-mail").Produces<AlertEmailTestView>();
        endpoints.MapGet("/internal/alert-settings", HostReadAsync);
        endpoints.MapPost("/internal/alert-settings/import", HostImportAsync);
        return endpoints;
    }

    private static async Task<IResult> GetAsync(HttpContext http, AlertEmailSettingsService service)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        var view = await service.GetAsync(tenant.TenantId, http.RequestAborted);
        return Versioned(http, view);
    }

    private static async Task<IResult> SaveAsync(SaveRequest request, HttpContext http, AlertEmailSettingsService service, AlertRecipientNotice notice, HostWorkspace host,
        UserManager<ApplicationUser> users, IDataProtectionProvider protection, TotpService totp, TokenHasher hasher, TimeProvider time)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        if (IfMatchVersion(http, out var expected) is { } invalidEtag) return invalidEtag;
        // What the form got wrong is said before the password step: an authenticator code is accepted once.
        if (AlertEmailRules.Validate(AlertEmailRules.NormalizeAddress(request.SenderAddress), AlertEmailRules.NormalizeRecipients(request.Recipients)) is { } invalid)
            return Problem(http, new("ALERT_EMAIL_SETTINGS_INVALID", invalid, 400));
        // D9: a stored setting is changed only over the version the page read (If-Match), never blind.
        var version = (await service.GetAsync(tenant.TenantId, http.RequestAborted)).Version;
        if (expected is null && version > 0) return SettingsEndpoints.PreconditionRequired(http);
        if (expected is { } read && read != version) return Changed(http);
        if (await AuthEndpoints.ReauthenticateAsync(new AuthEndpoints.ReauthenticateRequest(request.Password ?? string.Empty, request.Code, request.RecoveryCode),
                http, users, protection, totp, hasher, time) is { } refusal) return refusal;
        var before = await SavedCredentialsAsync(service, tenant.TenantId, http.RequestAborted);
        // Read before the save: once the addresses have changed nothing may stand between them and the removed ones' notice.
        var workspace = await service.WorkspaceNameAsync(tenant.TenantId, http.RequestAborted);
        var installation = await host.IsHostAsync(tenant.TenantId, http.RequestAborted);
        try
        {
            var result = await service.SaveAsync(tenant.TenantId, tenant.UserId, http.TraceIdentifier, request.SenderAddress, request.Recipients, request.AppPassword, expected, http.RequestAborted);
            if (result.Settings is not { } saved) return Problem(http, new("ALERT_EMAIL_SETTINGS_INVALID", result.Error ?? "Alarm e-postası ayarları geçersiz.", 400));
            await notice.SendAsync(before, saved.Recipients, workspace, http.User.Identity?.Name is { Length: > 0 } name ? name : "bilinmeyen kullanıcı", installation);
            return Versioned(http, saved);
        }
        catch (DbUpdateException exception) when (exception is DbUpdateConcurrencyException || SettingsEndpoints.IsUniqueViolation(exception))
        {
            return Changed(http);
        }
    }

    private static IResult Changed(HttpContext http) =>
        Problem(http, new("PRECONDITION_FAILED", "Ayarlar başka bir oturumda değişti; sayfayı yenileyip yeniden deneyin.", 412));

    // The settings the removed recipients are told with; a saved password that cannot be read is no reason to refuse the new one.
    private static async Task<AlertEmailCredentials?> SavedCredentialsAsync(AlertEmailSettingsService service, Guid tenantId, CancellationToken cancellationToken)
    {
        try { return await service.LoadCredentialsAsync(tenantId, cancellationToken); }
        catch (AlertEmailException) { return null; }
    }

    private static async Task<IResult> TestAsync(HttpContext http, AlertEmailSettingsService service, IAlertEmailSender sender)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        AlertEmailCredentials? credentials;
        try { credentials = await service.LoadCredentialsAsync(tenant.TenantId, http.RequestAborted); }
        catch (AlertEmailException unreadable) { return Problem(http, new(unreadable.Code, unreadable.Message, 409)); }
        if (credentials is null) return Problem(http, new("ALERT_EMAIL_NOT_CONFIGURED", "Önce gönderen adresi, alıcıları ve uygulama şifresini kaydedin.", 409));
        try
        {
            await sender.SendAsync(credentials, AlertEmailRules.TestMessage(await service.WorkspaceNameAsync(tenant.TenantId, http.RequestAborted)), http.RequestAborted);
        }
        catch (AlertEmailException exception)
        {
            await service.RecordTestAsync(tenant.TenantId, tenant.UserId, http.TraceIdentifier, exception.Message, CancellationToken.None);
            return Problem(http, new(exception.Code, exception.Message, 502));
        }
        await service.RecordTestAsync(tenant.TenantId, tenant.UserId, http.TraceIdentifier, null, CancellationToken.None);
        return Results.Ok(new { sent = true, recipients = credentials.Recipients });
    }

    private static async Task<IResult> HostReadAsync(HttpContext http, AlertEmailSettingsService service, IConfiguration configuration)
    {
        if (!HostAllowed(http, configuration)) return Results.NotFound();
        var credentials = await service.LoadForHostAsync(http.RequestAborted);
        http.Response.Headers.CacheControl = "no-store";
        return credentials is null ? Results.NoContent() : Results.Text(AlertEmailRules.ToHostFile(credentials), "text/plain; charset=utf-8");
    }

    private static async Task<IResult> HostImportAsync(HttpContext http, AlertEmailSettingsService service, IConfiguration configuration)
    {
        if (!HostAllowed(http, configuration)) return Results.NotFound();
        using var reader = new StreamReader(http.Request.Body, Encoding.UTF8);
        var buffer = new char[4096];
        var read = await reader.ReadBlockAsync(buffer, http.RequestAborted);
        if (read >= buffer.Length) return Results.BadRequest();
        var credentials = AlertEmailRules.FromHostFile(new string(buffer, 0, read));
        if (credentials is null) return Results.UnprocessableEntity();
        return await service.ImportFromHostAsync(credentials, http.TraceIdentifier, http.RequestAborted) ? Results.Created() : Results.Conflict();
    }

    // Exposed for tests.
    internal static bool HostAllowed(HttpContext http, IConfiguration configuration)
    {
        var expected = configuration["Alerts:HostSyncToken"];
        if (string.IsNullOrWhiteSpace(expected) || expected.Length < 32) return false;
        if (!FetchMetadata.IsFromServerNetwork(http)) return false;
        var presented = http.Request.Headers[HostTokenHeader].ToString();
        return presented.Length > 0 && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(presented), Encoding.UTF8.GetBytes(expected.Trim()));
    }

    private static IResult Versioned(HttpContext http, AlertEmailSettingsView view)
    {
        if (view.Version > 0) http.Response.Headers.ETag = $"\"v{view.Version}\"";
        return Results.Ok(new { senderAddress = view.SenderAddress, recipients = view.Recipients, appPasswordSaved = view.AppPasswordSaved, updatedAt = view.UpdatedAt, version = view.Version });
    }

}
