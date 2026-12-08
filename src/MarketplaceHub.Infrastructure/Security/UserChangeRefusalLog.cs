using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;

namespace MarketplaceHub.Infrastructure.Security;

// Ayarlar › Kullanıcılar: an attempt UserManagementPolicy refused is written to ops.audit_logs at once (the API's
// UserManagementEndpoints builds the row). Scoped, on the request's own context (ARC-004), so the save is the same one
// the endpoint's context would make.
public sealed class UserChangeRefusalLog(AppDbContext db)
{
    public async Task RecordAsync(AuditLog entry, CancellationToken cancellationToken)
    {
        db.AuditLogs.Add(entry);
        await db.SaveChangesAsync(cancellationToken);
    }
}
