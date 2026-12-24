using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Security;

// The reads behind the API's NewSignInNotice (IND-002 c), on the request's own context (ARC-004): the account's completed
// sign-ins as ops.audit_logs records them, and the person's role in the workspace signed into.
public sealed class SignInDeviceHistory(AppDbContext db)
{
    // True when the account has a keyed sign-in history since `since` (other than this session) and none of it carries
    // `devicePart` ("device=<key>;"). An account nobody signed into since then is asked over its whole history: the first
    // sign-in after a long silence is not quieter than any other. A completed sign-in is a successful second factor, or a successful password step
    // that did not stop at the second factor; the audit action names are the API's (AuthAudit).
    public async Task<bool> IsNewDeviceAsync(Guid userId, Guid sessionId, string devicePart, DateTimeOffset since, string loginSucceededAction, string mfaSucceededAction, CancellationToken cancellationToken)
    {
        var session = sessionId.ToString("D");
        var completed = db.AuditLogs.AcrossTenants("AuditLog@SignInDeviceHistory.IsNewDeviceAsync").AsNoTracking().Where(x => x.ActorUserId == userId && x.TargetId != session && x.Reason.Contains("device=")
            && (x.Action == mfaSucceededAction || x.Action == loginSucceededAction && !x.Reason.StartsWith("state=MFA_CHALLENGE")));
        if (await completed.AnyAsync(x => x.CreatedAt >= since, cancellationToken)) completed = completed.Where(x => x.CreatedAt >= since);
        else if (!await completed.AnyAsync(cancellationToken)) return false;
        return !await completed.AnyAsync(x => x.Reason.Contains(devicePart), cancellationToken);
    }

    public Task<MembershipRole?> RoleAsync(Guid tenantId, Guid userId, CancellationToken cancellationToken) =>
        db.TenantMemberships.AsNoTracking().Where(x => x.TenantId == tenantId && x.UserId == userId).Select(x => (MembershipRole?)x.Role).FirstOrDefaultAsync(cancellationToken);
}
