using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Identity;
using MarketplaceHub.Infrastructure.Persistence;

namespace MarketplaceHub.Application.Tests;

// The rows the push notification tests start from.
internal static class PushTestData
{
    public static Tenant NewTenant()
    {
        var now = DateTimeOffset.UtcNow;
        return new Tenant { Id = Guid.CreateVersion7(), Code = $"push-{Guid.NewGuid():N}", DisplayName = "push", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
    }

    public static ApplicationUser NewUser()
    {
        var (id, now) = (Guid.CreateVersion7(), DateTimeOffset.UtcNow);
        var email = $"push-{id:N}@example.test";
        return new ApplicationUser { Id = id, UserName = email, NormalizedUserName = email.ToUpperInvariant(), Email = email, NormalizedEmail = email.ToUpperInvariant(), DisplayName = "Push", SecurityStamp = Guid.NewGuid().ToString("N"), CreatedAt = now, UpdatedAt = now };
    }

    public static async Task<(Guid Tenant, Guid User)> SeedAsync(AppDbContext db)
    {
        var (tenant, user) = (NewTenant(), NewUser());
        db.Tenants.Add(tenant);
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return (tenant.Id, user.Id);
    }
}
