using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Genel Bakış › Entegrasyon Durumu: "Görüldü Olarak İşaretle" (owner, 1 Dec 2026). The owner's statement that he has seen
// the failures of a connection's data flows up to the newest one the panel showed him (DashboardIntegrationMatrix leaves
// them out from then on). It writes the mark and its audit record only: no job is retried, cancelled or removed, and
// İşlem Takibi still lists them.
public static class IntegrationFailureAcknowledgements
{
    public const string AuditAction = "INTEGRATION_FAILURES_ACKNOWLEDGED";

    public static async Task<ServiceResult<DashboardIntegrationAcknowledgeResult>> AcknowledgeAsync(AppDbContext db, Guid tenantId, Guid userId, DashboardIntegrationAcknowledgeCommand command, DateTimeOffset now, string correlationId, CancellationToken cancellationToken)
    {
        var flows = DashboardIntegrationMatrix.Kinds.Select(kind => kind.Key).ToHashSet(StringComparer.Ordinal);
        var items = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var item in command.Items ?? [])
        {
            var flow = item.Flow?.Trim().ToLowerInvariant() ?? string.Empty;
            if (!flows.Contains(flow))
                return ServiceResult<DashboardIntegrationAcknowledgeResult>.Fail("INTEGRATION_ACK_FLOW_INVALID", "İşaretlenecek akış tanınmadı.", 400);
            // Never later than now: a mark covers failures that already happened.
            var upTo = item.UpTo.ToUniversalTime();
            if (upTo > now) upTo = now.ToUniversalTime();
            items[flow] = items.TryGetValue(flow, out var known) && known > upTo ? known : upTo;
        }
        if (items.Count == 0)
            return ServiceResult<DashboardIntegrationAcknowledgeResult>.Fail("INTEGRATION_ACK_SELECTION_INVALID", "İşaretlenecek bir akış seçin.", 400);
        if (!await db.PlatformConnections.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.Id == command.ConnectionId, cancellationToken))
            return ServiceResult<DashboardIntegrationAcknowledgeResult>.Fail("CONNECTION_NOT_FOUND", "Bağlantı bulunamadı.", 404);
        try
        {
            return await AcknowledgeOnceAsync(db, tenantId, userId, command.ConnectionId, items, now.ToUniversalTime(), correlationId, cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
        {
            // Two marks of the same flow at once: the other one stands; this one is read again and moves it forward if later.
            db.ChangeTracker.Clear();
            return await AcknowledgeOnceAsync(db, tenantId, userId, command.ConnectionId, items, now.ToUniversalTime(), correlationId, cancellationToken);
        }
    }

    private static async Task<ServiceResult<DashboardIntegrationAcknowledgeResult>> AcknowledgeOnceAsync(AppDbContext db, Guid tenantId, Guid userId, Guid connectionId, IReadOnlyDictionary<string, DateTimeOffset> items, DateTimeOffset now, string correlationId, CancellationToken cancellationToken)
    {
        var flows = items.Keys.ToArray();
        var existing = await db.IntegrationFailureAcknowledgements
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && flows.Contains(x.Flow))
            .ToDictionaryAsync(x => x.Flow, StringComparer.Ordinal, cancellationToken);
        var userName = await db.Users.AsNoTracking().Where(user => user.Id == userId).Select(user => user.DisplayName).SingleOrDefaultAsync(cancellationToken);
        int acknowledged = 0, unchanged = 0;
        foreach (var (flow, upTo) in items)
        {
            if (existing.TryGetValue(flow, out var mark) && mark.AcknowledgedUpTo >= upTo) { unchanged++; continue; }
            if (mark is null)
            {
                mark = new IntegrationFailureAcknowledgement { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, Flow = flow };
                db.IntegrationFailureAcknowledgements.Add(mark);
            }
            mark.AcknowledgedUpTo = upTo;
            mark.AcknowledgedByUserId = userId;
            mark.AcknowledgedByName = userName;
            mark.AcknowledgedAt = now;
            db.AuditLogs.Add(new AuditLog
            {
                TenantId = tenantId,
                ActorUserId = userId,
                Action = AuditAction,
                TargetType = "PlatformConnection",
                TargetId = connectionId.ToString("D"),
                Reason = $"{flow} · {upTo:O}",
                CorrelationId = correlationId,
                CreatedAt = now
            });
            acknowledged++;
        }
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<DashboardIntegrationAcknowledgeResult>.Ok(new(acknowledged, unchanged));
    }
}
