using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Identity;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Application.Tests;

// Makes a test's tenant the installation's own workspace (HostWorkspace). The marker is one row of the whole database, as on live, so it
// moves to the tenant that asked last; ForgetAsync lets that tenant's rows be deleted again.
internal static class HostMarker
{
    public static async Task SetAsync(AppDbContext db, Guid tenantId, Guid? ownerUserId = null)
    {
        await db.BootstrapStates.Where(x => x.Key == HostWorkspace.BootstrapKey).ExecuteDeleteAsync();
        var now = DateTimeOffset.UtcNow;
        if (ownerUserId is null)
        {
            var name = $"host-{Guid.NewGuid():N}";
            var user = new ApplicationUser { Id = Guid.CreateVersion7(), UserName = name, NormalizedUserName = name.ToUpperInvariant(), Email = $"{name}@example.invalid", NormalizedEmail = $"{name}@example.invalid".ToUpperInvariant(), DisplayName = "Host", CreatedAt = now, UpdatedAt = now };
            db.Users.Add(user);
            ownerUserId = user.Id;
        }
        db.BootstrapStates.Add(new BootstrapState { Key = HostWorkspace.BootstrapKey, CompletedAt = now, TenantId = tenantId, OwnerUserId = ownerUserId.Value, ConfigurationFingerprint = "00" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    public static Task ForgetAsync(AppDbContext db, Guid tenantId) => db.BootstrapStates.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
}
