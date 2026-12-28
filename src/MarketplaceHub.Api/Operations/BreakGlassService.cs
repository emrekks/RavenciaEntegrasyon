using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Identity;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Api.Operations;

// Host-side recovery for a single owner who cannot sign in: run inside the API container with
// MARKETPLACEHUB_BREAK_GLASS_AUTHORIZED=true and a reason, e.g.
//   identity reset-mfa <email> "<reason>"
//   identity reset-password <email> "<reason>"
public sealed class BreakGlassService(AppDbContext db, TimeProvider timeProvider, UserManager<ApplicationUser> users)
{
    public async Task ResetMfaAsync(string email, string reason, CancellationToken cancellationToken)
    {
        EnsureAuthorized(reason);
        var user = await FindAsync(email, cancellationToken);
        var security = await db.UserSecurities.SingleAsync(x => x.UserId == user.Id, cancellationToken);
        var now = timeProvider.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        security.TotpState = TotpState.Disabled; security.ProtectedTotpSecret = null; security.EnrollmentExpiresAt = null;
        security.PendingProtectedTotpSecret = null; security.PendingEnrollmentExpiresAt = null; security.LastAcceptedTimeStep = null;
        security.RecoveryBatchId = null; security.BumpVersion();
        await db.RecoveryCodes.Where(x => x.UserId == user.Id && x.InvalidatedAt == null).ExecuteUpdateAsync(x => x.SetProperty(c => c.InvalidatedAt, now), cancellationToken);
        user.BumpSessionVersion();
        var open = db.UserSessions.AcrossTenants("UserSession@BreakGlassService.ResetMfaAsync").Where(x => x.UserId == user.Id && x.State != SessionState.Revoked);
        var ids = await open.Select(x => x.Id).ToListAsync(cancellationToken);
        var ended = await open.Where(x => ids.Contains(x.Id))
            .ExecuteUpdateAsync(x => x.SetProperty(s => s.State, SessionState.Revoked).SetProperty(s => s.RevokedAt, now), cancellationToken);
        await SessionEnd.WithPhonesAsync(db, user.Id, ids, ended, cancellationToken);
        db.AuditLogs.Add(new AuditLog { ActorUserId = null, Action = "IDENTITY_MFA_BREAK_GLASS_RESET", TargetType = "User", TargetId = user.Id.ToString(), Reason = reason, CorrelationId = Guid.NewGuid().ToString("N"), CreatedAt = now });
        await db.SaveChangesAsync(cancellationToken); await transaction.CommitAsync(cancellationToken);
    }

    // Sets a one-time password (returned once, for the operator to hand over), as OneTimePassword.ResetAsync says.
    public async Task<string> ResetPasswordAsync(string email, string reason, CancellationToken cancellationToken)
    {
        EnsureAuthorized(reason);
        var user = await FindAsync(email, cancellationToken);
        var now = timeProvider.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (temporary, _, errors) = await OneTimePassword.ResetAsync(db, users, user, now, cancellationToken);
        if (temporary is null) throw new InvalidOperationException("Password reset failed: " + string.Join(", ", errors.Select(error => error.Code)));
        db.AuditLogs.Add(new AuditLog { ActorUserId = null, Action = "IDENTITY_PASSWORD_BREAK_GLASS_RESET", TargetType = "User", TargetId = user.Id.ToString(), Reason = reason, CorrelationId = Guid.NewGuid().ToString("N"), CreatedAt = now });
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return temporary;
    }

    internal static void EnsureAuthorized(string reason)
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("MARKETPLACEHUB_BREAK_GLASS_AUTHORIZED"), "true", StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Break-glass OS authorization is absent.");
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 512) throw new ArgumentException("A bounded audit reason is required.", nameof(reason));
    }

    private async Task<ApplicationUser> FindAsync(string email, CancellationToken cancellationToken) =>
        await db.Users.SingleOrDefaultAsync(x => x.NormalizedEmail == email.Trim().ToUpperInvariant(), cancellationToken) ?? throw new InvalidOperationException("User not found.");
}
