using System.Security.Cryptography;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Identity;

// The password an account gets from somebody else (Ayarlar › Kullanıcılar, the platform administrator, the host's command): answered once, for
// them to hand over, and changed at the first sign-in.
public static class OneTimePassword
{
    // 24 characters with every class Identity asks for; the rest from an alphabet without look-alikes.
    public static string New()
    {
        const string upper = "ABCDEFGHJKMNPQRSTUVWXYZ", lower = "abcdefghjkmnpqrstuvwxyz", digits = "23456789", symbols = "#%+=?@";
        const string all = upper + lower + digits + symbols;
        var characters = new List<char> { Pick(upper), Pick(lower), Pick(digits), Pick(symbols) };
        while (characters.Count < 24) characters.Add(Pick(all));
        return new string(characters.OrderBy(_ => RandomNumberGenerator.GetInt32(int.MaxValue)).ToArray());
        static char Pick(string alphabet) => alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
    }

    // A new account with a one-time password, in the caller's transaction; its memberships are the caller's to add.
    public static async Task<(ApplicationUser User, string Password, IdentityResult Result)> CreateAccountAsync(AppDbContext db, UserManager<ApplicationUser> users, string email, string displayName, DateTimeOffset now)
    {
        var password = New();
        var user = new ApplicationUser { Id = Guid.CreateVersion7(), UserName = email, Email = email, EmailConfirmed = true, DisplayName = displayName, ForcePasswordChange = true, CreatedAt = now, UpdatedAt = now };
        var created = await users.CreateAsync(user, password);
        if (created.Succeeded) db.UserSecurities.Add(new UserSecurity { UserId = user.Id, TotpState = TotpState.Disabled });
        return (user, password, created);
    }

    // Replaces the account's password, in the caller's transaction and before its save: every session ends, all its phones stop, in every
    // workspace, and the lockout is lifted. The authenticator stays as it is. Password null: Identity refused it (Errors).
    public static async Task<(string? Password, SessionEnd Ended, IEnumerable<IdentityError> Errors)> ResetAsync(AppDbContext db, UserManager<ApplicationUser> users, ApplicationUser user, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("A password is reset inside the caller's transaction.");
        var password = New();
        var reset = await users.ResetPasswordAsync(user, await users.GeneratePasswordResetTokenAsync(user), password);
        if (!reset.Succeeded) return (null, default, reset.Errors);
        await users.SetLockoutEndDateAsync(user, null);
        await users.ResetAccessFailedCountAsync(user);
        // The user store saved the row; read it again before changing it.
        await db.Entry(user).ReloadAsync(cancellationToken);
        user.ForcePasswordChange = true; user.PasswordChangedAt = now; user.BumpSessionVersion(); user.UpdatedAt = now;
        var sessions = await db.UserSessions.AcrossTenants("UserSession@OneTimePassword.ResetAsync").Where(x => x.UserId == user.Id && x.State != SessionState.Revoked)
            .ExecuteUpdateAsync(x => x.SetProperty(s => s.State, SessionState.Revoked).SetProperty(s => s.RevokedAt, now), cancellationToken);
        // One of an unknown session included.
        return (password, new(sessions, await PushDeviceStore.RemoveForUserAsync(db, user.Id, null, cancellationToken)), []);
    }
}
