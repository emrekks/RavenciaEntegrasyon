using MarketplaceHub.Application;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Who asks: the kinds offered depend on Elevated (owner or administrator), the APNs Key ID is shown to the owner only.
// SessionId: the session the request came with, which a registration depends on.
public sealed record PushCaller(Guid TenantId, Guid UserId, Guid SessionId, bool Elevated, bool Owner);

// Phone notifications as the panel sets them (PushEndpoints): a person's kind switches and phones, and the tenant's APNs key.
public sealed class PushSettingsService(AppDbContext db, PushApnsStore apns, TimeProvider timeProvider)
{
    private static readonly ServiceError DeviceInvalid = new("PUSH_DEVICE_INVALID", "Telefonun bildirim kaydı geçersiz.", 400);

    public async Task<PushSettingsView> GetAsync(PushCaller caller, CancellationToken cancellationToken)
    {
        var chosen = await db.PushKindPreferences.AsNoTracking().Where(x => x.TenantId == caller.TenantId && x.UserId == caller.UserId).ToDictionaryAsync(x => x.Kind, x => x.Enabled, cancellationToken);
        var devices = await db.PushDevices.CountAsync(x => x.TenantId == caller.TenantId && x.UserId == caller.UserId, cancellationToken);
        var keyId = await db.PushApnsCredentials.AsNoTracking().Where(x => x.TenantId == caller.TenantId).Select(x => x.KeyId).SingleOrDefaultAsync(cancellationToken);
        return new(keyId is not null, devices, [.. Offered(caller).Select(kind => new PushKindView(kind.Code, kind.Label, chosen.GetValueOrDefault(kind.Code, kind.DefaultOn)))], caller.Owner ? keyId : null);
    }

    // The same count a push carries (PushSender), so the icon does not jump when the app opens.
    public async Task<PushBadgeView> BadgeAsync(PushCaller caller, CancellationToken cancellationToken) =>
        new(await PanelNotificationService.UnreadInBellAsync(db, caller.TenantId, caller.UserId, caller.Elevated, timeProvider.GetUtcNow(), cancellationToken));

    // Only the kinds the request names change; one that is not offered to the caller refuses the whole request.
    public async Task<ServiceError?> SaveKindsAsync(PushCaller caller, IReadOnlyDictionary<string, bool>? kinds, CancellationToken cancellationToken)
    {
        var offered = Offered(caller).Select(kind => kind.Code).ToHashSet(StringComparer.Ordinal);
        if (kinds is null || !kinds.Keys.All(offered.Contains)) return new("PUSH_KIND_INVALID", "Bildirim türü geçersiz.", 400);
        var (codes, enabled) = (kinds.Keys.ToArray(), kinds.Values.ToArray());
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO ops.push_kind_preferences ("TenantId", "UserId", "Kind", "Enabled", "UpdatedAt")
            SELECT {caller.TenantId}, {caller.UserId}, kind, enabled, {timeProvider.GetUtcNow()} FROM unnest({codes}, {enabled}) AS chosen(kind, enabled)
            ON CONFLICT ("TenantId", "UserId", "Kind") DO UPDATE SET "Enabled" = EXCLUDED."Enabled", "UpdatedAt" = EXCLUDED."UpdatedAt"
            """, cancellationToken);
        return null;
    }

    // The caller's session is locked first and must still be live: whatever ends sessions and then removes phones (a changed password, a
    // disabled membership, signing out) either waits for this registration and removes it, or comes first and it is refused.
    public async Task<ServiceError?> RegisterDeviceAsync(PushCaller caller, PushDeviceRequest request, CancellationToken cancellationToken)
    {
        if (Valid(request) is not { } token) return DeviceInvalid;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var live = await db.Database.SqlQuery<int>($"""
            SELECT 1 AS "Value" FROM iam.user_sessions
            WHERE "Id" = {caller.SessionId} AND "UserId" = {caller.UserId} AND "TenantId" = {caller.TenantId} AND "State" = 'ACTIVE'
            FOR SHARE
            """).ToListAsync(cancellationToken);
        if (live.Count == 0) return new("AUTHENTICATION_REQUIRED", "Oturumunuz sona erdi; yeniden giriş yapın.", 401);
        await PushDeviceStore.RegisterAsync(db, caller.TenantId, caller.UserId, token, request.Environment, timeProvider.GetUtcNow(), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return null;
    }

    public async Task<ServiceError?> RemoveDeviceAsync(PushCaller caller, PushDeviceRequest request, CancellationToken cancellationToken)
    {
        if (Valid(request) is not { } token) return DeviceInvalid;
        await PushDeviceStore.RemoveOwnAsync(db, caller.TenantId, caller.UserId, token, cancellationToken);
        return null;
    }

    public async Task<ServiceError?> SaveApnsAsync(PushCaller caller, PushApnsRequest request, string correlationId, CancellationToken cancellationToken) =>
        await apns.SaveAsync(db, caller.TenantId, caller.UserId, correlationId, request, cancellationToken) is { } error ? new("PUSH_APNS_INVALID", error, 400) : null;

    public Task RemoveApnsAsync(PushCaller caller, string correlationId, CancellationToken cancellationToken) =>
        apns.RemoveAsync(db, caller.TenantId, caller.UserId, correlationId, cancellationToken);

    private static IEnumerable<PushKind> Offered(PushCaller caller) => PushKinds.All.Where(kind => caller.Elevated || !kind.ElevatedOnly);

    private static string? Valid(PushDeviceRequest request) =>
        MarketplaceHub.Domain.PushEnvironments.All.Contains(request.Environment, StringComparer.Ordinal) ? PushDeviceTokens.Normalize(request.Token) : null;
}
