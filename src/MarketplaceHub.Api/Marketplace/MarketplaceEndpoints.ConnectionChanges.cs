using MarketplaceHub.Api.Common;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Marketplace;

// The changes a person makes to a connection: its settings, its keys, on or off. Each one that was saved leaves an audit line (L11-02,
// ConnectionAuditTrail): who, when, which connection, which setting from what to what; a key's value never. The line is written with
// CancellationToken.None: a browser that left after the save does not take it away.
public static partial class MarketplaceEndpoints
{
    private static async Task<IResult> UpdateConnectionAsync(Guid id, UpdateConnectionCommand command, HttpContext http, IMarketplaceConnectionService service, ConnectionAuditTrail audit)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        if (!TryIfMatch(http, out var version, out var failure)) return failure!;
        var before = await service.GetAsync(tenant.TenantId, id, http.RequestAborted);
        // The platform administrator in the firm's panel: the invoice switches stay the firm's (SupportSettings).
        if (SupportSessionMiddleware.IsSupport(http))
        {
            if (before.Value is { } seen && (command.InvoiceCreationEnabled is { } creates && creates != seen.InvoiceCreationEnabled || command.InvoiceTrackingEnabled is { } tracks && tracks != seen.InvoiceTrackingEnabled))
                return Problem(http, new(SupportSessionMiddleware.RefusedCode, SupportSessionMiddleware.RefusedMessage, StatusCodes.Status403Forbidden));
            command = command with { InvoiceCreationEnabled = null, InvoiceTrackingEnabled = null };
        }
        var result = await service.UpdateAsync(tenant.TenantId, id, version, command, http.RequestAborted, RoleAuthorizationMiddleware.IsElevated(tenant.Role));
        if (result is { Succeeded: true, Value: { } after } && before.Value is { } old && ConnectionAuditTrail.SettingChanges(old, after) is { Length: > 0 } changes)
            await audit.RecordAsync(tenant.TenantId, tenant.UserId, ConnectionAuditTrail.SettingsChanged, id, changes, http.TraceIdentifier, CancellationToken.None);
        // The role refusal is the panel's own 403, not a marketplace's (which WithEtag reports as 502).
        return result.Error is { Code: "PERMISSION_DENIED" } denied ? Problem(http, denied) : WithEtag(http, result, x => x.Version);
    }

    private static async Task<IResult> SaveCredentialAsync(Guid id, CredentialCommand command, HttpContext http, ConnectionCredentialSave save,
        IMarketplaceConnectionService service, ConnectionOpeningService opening, ConnectionAuditTrail audit)
    {
        if (Tenant(http) is not { } tenant || RequireIdempotency(http) is not null) return MissingContext(http);
        if (!TryIfMatch(http, out var version, out var failure)) return failure!;
        var before = await service.GetAsync(tenant.TenantId, id, http.RequestAborted);
        var result = await save.SaveAsync(tenant.TenantId, id, version, command, http.TraceIdentifier, http.RequestAborted);
        // Keys kept although the marketplace did not accept them changed too (SavedUnverifiedCode answers with an error).
        var unverified = result.Error?.Code == ConnectionCredentialSave.SavedUnverifiedCode;
        if ((result.Succeeded || unverified) && before.Value is { } old)
            await audit.RecordAsync(tenant.TenantId, tenant.UserId, ConnectionAuditTrail.CredentialChanged, id,
                $"{old.PlatformCode}: API bilgileri {(old.HasCredential ? "değişti" : "kaydedildi")}{(unverified ? ", doğrulanamadı" : "")}.", http.TraceIdentifier, CancellationToken.None);
        // The keys passed: a store that is not open yet opens now. One that cannot this minute stays verified and is opened by the panel later.
        if (result is { Succeeded: true, Value.Status: ConnectionStatus.Verified })
        {
            var opened = await opening.OpenAsync(tenant.TenantId, id, tenant.UserId, http.TraceIdentifier, http.RequestAborted);
            result = opened is { Succeeded: true } ? opened : await service.GetAsync(tenant.TenantId, id, CancellationToken.None);
        }
        return WithEtag(http, result, x => x.Version);
    }

    private static async Task<IResult> SetConnectionActiveAsync(Guid id, ActiveCommand command, HttpContext http, IMarketplaceConnectionService service, ConnectionOpeningService opening, ConnectionAuditTrail audit)
    {
        if (Tenant(http) is not { } tenant || RequireIdempotency(http) is not null) return MissingContext(http);
        if (!TryIfMatch(http, out var version, out var failure)) return failure!;
        var before = await service.GetAsync(tenant.TenantId, id, http.RequestAborted);
        var result = command.Active ? await opening.ActivateAsync(tenant.TenantId, id, version, http.TraceIdentifier, http.RequestAborted)
            : await service.SetActiveAsync(tenant.TenantId, id, version, false, http.RequestAborted);
        if (result is { Succeeded: true, Value: { } after } && before.Value is { } old && old.Status != after.Status)
            await audit.RecordAsync(tenant.TenantId, tenant.UserId, command.Active ? ConnectionAuditTrail.Activated : ConnectionAuditTrail.Deactivated, id,
                $"{after.PlatformCode}: durum {old.Status} → {after.Status}.", http.TraceIdentifier, CancellationToken.None);
        return WithEtag(http, result, x => x.Version);
    }
}
