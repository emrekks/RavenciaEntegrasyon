using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The phones that receive push notifications (PushDevice). The caller owns the transaction, so a removal commits together with what
// caused it (signing out, an ended session, a changed password, a disabled membership). Removing a device takes its waiting deliveries with it
// (cascade). A token is compared in lowercase; it is a secret and never logged.
public static class PushDeviceStore
{
    // Per user and tenant; one more removes the phone not seen for the longest time.
    public const int MaximumDevices = 10;
    // The app registers at every start, so a phone unseen for this long no longer has it.
    public static readonly TimeSpan Retention = TimeSpan.FromDays(180);

    // The same phone of the same owner keeps its row and passes to the session that registers it now; under another user or tenant it is a new device and the previous owner's row goes.
    public static async Task RegisterAsync(AppDbContext db, Guid tenantId, Guid userId, Guid? sessionId, string token, string environment, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("A phone is registered inside the caller's transaction (its locks last as long).");
        token = token.ToLowerInvariant();
        // Two registrations of one phone, or two new phones of one user, wait for each other: always the phone's lock first.
        await LockAsync(db, $"push-device:{token}:{environment}", cancellationToken);
        await LockAsync(db, $"push-devices-of:{tenantId:N}:{userId:N}", cancellationToken);
        await db.PushDevices.AcrossTenants("PushDevice@PushDeviceStore.RegisterAsync")
            .Where(x => x.DeviceToken == token && x.Environment == environment && (x.TenantId != tenantId || x.UserId != userId))
            .ExecuteDeleteAsync(cancellationToken);
        var known = await db.PushDevices
            .Where(x => x.TenantId == tenantId && x.UserId == userId && x.DeviceToken == token && x.Environment == environment)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.LastSeenAt, now).SetProperty(x => x.SessionId, sessionId), cancellationToken);
        if (known > 0) return;

        var kept = db.PushDevices.Where(x => x.TenantId == tenantId && x.UserId == userId).OrderByDescending(x => x.LastSeenAt).ThenByDescending(x => x.Id).Select(x => x.Id).Take(MaximumDevices - 1);
        await db.PushDevices.Where(x => x.TenantId == tenantId && x.UserId == userId && !kept.Contains(x.Id)).ExecuteDeleteAsync(cancellationToken);
        db.PushDevices.Add(new PushDevice
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            UserId = userId,
            DeviceToken = token,
            Environment = environment,
            SessionId = sessionId,
            CreatedAt = now,
            LastSeenAt = now
        });
        await db.SaveChangesAsync(cancellationToken);
    }

    // "Bildirimleri Kapat": the user's own phone in this tenant only.
    public static Task<int> RemoveOwnAsync(AppDbContext db, Guid tenantId, Guid userId, string token, CancellationToken cancellationToken)
    {
        token = token.ToLowerInvariant();
        return db.PushDevices.Where(x => x.TenantId == tenantId && x.UserId == userId && x.DeviceToken == token).ExecuteDeleteAsync(cancellationToken);
    }

    // "Çıkış Yap" on the phone, whoever it is registered to: holding the token is the proof.
    public static Task<int> RemoveByTokenAsync(AppDbContext db, string token, CancellationToken cancellationToken)
    {
        token = token.ToLowerInvariant();
        return db.PushDevices.AcrossTenants("PushDevice@PushDeviceStore.RemoveByTokenAsync").Where(x => x.DeviceToken == token).ExecuteDeleteAsync(cancellationToken);
    }

    // A disabled membership (that tenant) or a changed password (null: every tenant).
    public static Task<int> RemoveForUserAsync(AppDbContext db, Guid userId, Guid? tenantId, CancellationToken cancellationToken) =>
        db.PushDevices.AcrossTenants("PushDevice@PushDeviceStore.RemoveForUserAsync").Where(x => x.UserId == userId && (tenantId == null || x.TenantId == tenantId)).ExecuteDeleteAsync(cancellationToken);

    // "Oturumu Sonlandır", "Diğer Tüm Oturumları Kapat" and an administrator ending them (SessionEnd): the phones these sessions
    // registered. The caller has already ended them in the same transaction (PushSettingsService.RegisterDeviceAsync). A phone without a
    // known session stays.
    public static Task<int> RemoveForSessionsAsync(AppDbContext db, Guid userId, IReadOnlyCollection<Guid> sessionIds, CancellationToken cancellationToken) =>
        db.PushDevices.AcrossTenants("PushDevice@PushDeviceStore.RemoveForSessionsAsync")
            .Where(x => x.UserId == userId && x.SessionId != null && sessionIds.Contains(x.SessionId.Value))
            .ExecuteDeleteAsync(cancellationToken);

    // "Paneli Tamamen Sıfırla": the phones of the workspace's ended sessions, whoever they belong to; the same order and transaction.
    public static Task<int> RemoveForTenantSessionsAsync(AppDbContext db, Guid tenantId, IReadOnlyCollection<Guid> sessionIds, CancellationToken cancellationToken) =>
        db.PushDevices.Where(x => x.TenantId == tenantId && x.SessionId != null && sessionIds.Contains(x.SessionId.Value)).ExecuteDeleteAsync(cancellationToken);

    // The hourly retention pass, every tenant.
    public static Task<int> PurgeAsync(AppDbContext db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var cutoff = now - Retention;
        return db.PushDevices.AcrossTenants("PushDevice@PushDeviceStore.PurgeAsync").Where(x => x.LastSeenAt < cutoff).ExecuteDeleteAsync(cancellationToken);
    }

    private static Task<int> LockAsync(AppDbContext db, string key, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", cancellationToken);
}
