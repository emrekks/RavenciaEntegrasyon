using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// İadeler › Okunamayan İadeler (ReturnQuarantinePolicy): the list, the problem count and "Görüldü", as the order
// quarantine's (OrderQuarantineActions). There is no "Yeniden Oku": every return read lists the claim again and tries it.
public static class ReturnQuarantineActions
{
    public const string SeenAction = "RETURN_QUARANTINE_SEEN";
    public const int ListLimit = 500;

    private sealed record Row(ReturnQuarantineEntry Entry, string? StoreName, Guid? ReturnClaimId);

    // The open rows, newest sighting first; includeResolved adds the rows resolved in the last 30 days.
    public static async Task<ReturnQuarantinePageView> ListAsync(AppDbContext db, Guid tenantId, DateTimeOffset now, bool includeResolved, CancellationToken cancellationToken)
    {
        var since = now.ToUniversalTime() - ReturnQuarantinePolicy.ResolvedWindow;
        var rows = await db.ReturnQuarantine.AsNoTracking()
            .Where(x => x.TenantId == tenantId && (x.Status != ReturnQuarantinePolicy.Resolved || includeResolved && x.ResolvedAt >= since))
            .Where(x => db.PlatformConnections.Any(c => c.TenantId == x.TenantId && c.Id == x.ConnectionId && c.Status != ConnectionLeftovers.DeletedStatus))
            .OrderBy(x => x.Status == ReturnQuarantinePolicy.Resolved ? 1 : 0).ThenByDescending(x => x.LastSeenAt).ThenBy(x => x.Id)
            .Take(ListLimit)
            .Select(x => new Row(x,
                db.PlatformConnections.Where(c => c.TenantId == x.TenantId && c.Id == x.ConnectionId).Select(c => c.DisplayName).FirstOrDefault(),
                db.ReturnClaims.Where(r => r.TenantId == x.TenantId && r.ConnectionId == x.ConnectionId && r.ExternalClaimId == x.ExternalClaimId).Select(r => (Guid?)r.Id).FirstOrDefault()))
            .ToListAsync(cancellationToken);
        var count = await CountAsync(db, tenantId, cancellationToken);
        return new(rows.Select(View).ToList(), count.OpenCount, count.UnseenCount);
    }

    public static async Task<ReturnQuarantineCountView> CountAsync(AppDbContext db, Guid tenantId, CancellationToken cancellationToken) =>
        new(await ReturnQuarantine.Open(db, tenantId).CountAsync(cancellationToken), await ReturnQuarantine.Unseen(db, tenantId).CountAsync(cancellationToken));

    // "Görüldü": the open rows chosen stop counting as a problem.
    public static async Task<ServiceResult<ReturnQuarantineSeenResult>> MarkSeenAsync(AppDbContext db, Guid tenantId, Guid userId, ReturnQuarantineSeenCommand command, DateTimeOffset now, string correlationId, CancellationToken cancellationToken)
    {
        var ids = (command.Ids ?? []).Where(id => id != Guid.Empty).Distinct().ToArray();
        if (ids.Length is 0 or > ReturnQuarantineSeenCommand.Maximum)
            return ServiceResult<ReturnQuarantineSeenResult>.Fail("RETURN_QUARANTINE_SELECTION_INVALID", $"İşaretlemek için 1 ile {ReturnQuarantineSeenCommand.Maximum} arasında kayıt seçin.", 400);
        now = now.ToUniversalTime();
        var rows = await db.ReturnQuarantine.Where(x => x.TenantId == tenantId && ids.Contains(x.Id) && x.Status != ReturnQuarantinePolicy.Resolved && x.SeenAt == null).ToListAsync(cancellationToken);
        foreach (var row in rows)
        {
            row.SeenAt = now;
            row.SeenByUserId = userId;
            db.AuditLogs.Add(new AuditLog
            {
                TenantId = tenantId,
                ActorUserId = userId,
                Action = SeenAction,
                TargetType = "ReturnQuarantine",
                TargetId = row.Id.ToString("D"),
                Reason = $"{row.PlatformCode} · {row.ExternalClaimId}",
                CorrelationId = correlationId,
                CreatedAt = now
            });
        }
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<ReturnQuarantineSeenResult>.Ok(new(rows.Count));
    }

    private static ReturnQuarantineView View(Row row)
    {
        var entry = row.Entry;
        return new(entry.Id, entry.ConnectionId, entry.PlatformCode, row.StoreName, entry.ExternalClaimId, entry.ReasonCode, ReturnQuarantinePolicy.Reason(entry.ReasonCode),
            entry.Status, ReturnQuarantinePolicy.StatusLabel(entry.Status), entry.AttemptCount, entry.FirstSeenAt, entry.LastSeenAt, entry.SeenAt, entry.ResolvedAt, row.ReturnClaimId);
    }
}
