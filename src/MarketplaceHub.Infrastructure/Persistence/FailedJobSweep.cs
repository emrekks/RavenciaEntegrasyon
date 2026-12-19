using System.Globalization;
using System.Linq.Expressions;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The read side of the sweeps that close old failed jobs a later success answers (PublicationJobSupersession,
// ProductWriteSupersession). Each connection's failures are read a page at a time in (CreatedAt, Id) order from where
// the last pass stopped, kept in the connection's sync cursor of the sweep (OpaqueCursor "ticks|id"); at the end it
// starts over. A pass reads at most MaxRows failures, the connections swept longest ago first. Before (scan 2 Dec 2026,
// UK-3 and its review) every pass read the oldest 500 failures, so 500 that nothing answers (cards nobody sent again)
// hid every newer one for good.
internal static class FailedJobSweep
{
    internal const int PageSize = 500;

    internal const int MaxRows = 4 * PageSize;

    internal sealed record FailedJob(Guid Id, Guid TenantId, Guid ConnectionId, string JobType, JobStatus Status, DateTimeOffset CreatedAt, string PayloadJson);

    // tenantId: only that tenant's connections (tests); the worker sweeps every tenant.
    internal static async Task<int> PagesAsync(AppDbContext db, string resourceType, Expression<Func<IntegrationJob, bool>> failed, DateTimeOffset now,
        Func<IReadOnlyList<FailedJob>, Task<int>> handle, CancellationToken cancellationToken, Guid? tenantId = null)
    {
        var scope = db.IntegrationJobs.AcrossTenants("IntegrationJob@FailedJobSweep.PagesAsync").AsNoTracking().Where(failed).Where(x => x.ConnectionId != null);
        if (tenantId is { } onlyTenant) scope = scope.Where(x => x.TenantId == onlyTenant);
        var connections = await scope.Select(x => new { x.TenantId, ConnectionId = x.ConnectionId!.Value }).Distinct().ToListAsync(cancellationToken);
        if (connections.Count == 0) return 0;
        var cursorQuery = db.SyncCursors.AcrossTenants("SyncCursor@FailedJobSweep.PagesAsync").Where(x => x.ResourceType == resourceType);
        if (tenantId is { } cursorTenant) cursorQuery = cursorQuery.Where(x => x.TenantId == cursorTenant);
        var cursors = (await cursorQuery.ToListAsync(cancellationToken)).ToDictionary(x => (x.TenantId, x.ConnectionId));
        var handled = 0;
        var budget = MaxRows;
        foreach (var connection in connections.OrderBy(x => cursors.GetValueOrDefault((x.TenantId, x.ConnectionId))?.LastAttemptAt ?? DateTimeOffset.MinValue).ThenBy(x => x.ConnectionId))
        {
            if (budget <= 0) break;
            if (!cursors.TryGetValue((connection.TenantId, connection.ConnectionId), out var cursor))
            {
                cursor = new SyncCursor { Id = Guid.CreateVersion7(), TenantId = connection.TenantId, ConnectionId = connection.ConnectionId, ResourceType = resourceType, Version = 1 };
                db.SyncCursors.Add(cursor);
            }
            var position = Parse(cursor.OpaqueCursor);
            while (budget > 0)
            {
                var query = scope.Where(x => x.TenantId == connection.TenantId && x.ConnectionId == connection.ConnectionId);
                if (position is { } after) query = query.Where(x => x.CreatedAt > after.At || x.CreatedAt == after.At && x.Id.CompareTo(after.Id) > 0);
                var take = Math.Min(PageSize, budget);
                var rows = await query.OrderBy(x => x.CreatedAt).ThenBy(x => x.Id)
                    .Select(x => new FailedJob(x.Id, x.TenantId, x.ConnectionId!.Value, x.JobType, x.Status, x.CreatedAt, x.PayloadJson))
                    .Take(take)
                    .ToListAsync(cancellationToken);
                budget -= Math.Max(1, rows.Count);
                if (rows.Count > 0) handled += await handle(rows);
                if (rows.Count < take) { position = null; break; }
                position = (rows[^1].CreatedAt, rows[^1].Id);
            }
            SyncCursorWrites.SetCursor(cursor, position is { } kept ? $"{kept.At.UtcTicks.ToString(CultureInfo.InvariantCulture)}|{kept.Id:N}" : null);
            cursor.LastAttemptAt = now;
            cursor.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
        }
        return handled;
    }

    private static (DateTimeOffset At, Guid Id)? Parse(string? cursor)
    {
        var parts = cursor?.Split('|');
        return parts is { Length: 2 } && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) && Guid.TryParse(parts[1], out var id)
            ? (new DateTimeOffset(ticks, TimeSpan.Zero), id)
            : null;
    }
}
