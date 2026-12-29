using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Whether a workspace may switch its automatic price and stock sending on (PRICE_WRITE, STOCK_WRITE): the platform administrator gives it in
// Admin Paneli, so a new workspace's wrong stock or price does not reach a marketplace before he has looked. It is asked where the switch is
// turned on (ConnectionSyncPolicies); taking it back switches off what is on (PlatformTenantService). The installation's own workspace needs none.
internal static class AutomaticWritePermit
{
    // The row is the permit, UpdatedAt when it was given; who gave it is in the workspace's history (AUTOMATIC_WRITES_*).
    public const string SettingKey = "automatic-price-stock-writes";
    public const string MissingCode = "AUTOMATIC_WRITES_NOT_PERMITTED";
    public const string MissingMessage = "Otomatik fiyat ve stok gönderimini açma izni henüz verilmedi; izni yazılımın yöneticisi verir. Ürünler ekranından elle gönderebilirsiniz.";

    public static async Task<bool> IsGivenAsync(AppDbContext db, Guid tenantId, CancellationToken cancellationToken) =>
        await HostWorkspace.IsHostAsync(db, tenantId, cancellationToken) || await Row(db, tenantId).AnyAsync(cancellationToken);

    // For a save that switches the sending on: the permit is read tracked and, once the save is ready, marked (Hold), so its version token joins that save. A take-back
    // running meanwhile then either stops the switch (the permit is gone, the save is refused) or is refused itself and runs again, now seeing the switch.
    public static async Task<(bool Given, TenantSetting? Row)> FindForSwitchAsync(AppDbContext db, Guid tenantId, CancellationToken cancellationToken)
    {
        if (await HostWorkspace.IsHostAsync(db, tenantId, cancellationToken)) return (true, null);
        var row = await db.TenantSettings.SingleOrDefaultAsync(setting => setting.TenantId == tenantId && setting.Key == SettingKey, cancellationToken);
        return (row is not null, row);
    }

    public static void Hold(AppDbContext db, TenantSetting? row)
    {
        if (row is not null && db.Entry(row).State == EntityState.Unchanged) row.BumpVersion();
    }

    public static IQueryable<TenantSetting> Row(AppDbContext db, Guid tenantId) =>
        db.TenantSettings.AsNoTracking().Where(setting => setting.TenantId == tenantId && setting.Key == SettingKey);
}
