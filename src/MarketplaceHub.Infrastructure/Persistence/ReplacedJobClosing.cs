using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// A job that stopped before any call because a newer job carries its change ends cancelled (JobLeaseService.SupersededStopCodes). The ones
// that stopped before that rule reached their code stayed blocked with nothing left to settle (live 1 Jan 2027: 61 price/stock sends of
// 15 and 19 Dec). They end the same way here: only the status changes, the job keeps its code, its words and its end time. Nothing is sent
// and no offer, stock or price changes. Idempotent: a closed job is not blocked any more.
public static class ReplacedJobClosing
{
    // The sync cursor that keeps where each connection's sweep stopped (FailedJobSweep).
    internal const string CursorResource = "REPLACED_JOB_CLOSING";

    internal static async Task<int> CloseAsync(AppDbContext db, DateTimeOffset now, CancellationToken cancellationToken, Guid? tenantId = null)
    {
        var codes = JobLeaseService.SupersededStopCodes.ToArray();
        var byTenant = new Dictionary<Guid, int>();
        var closed = await FailedJobSweep.PagesAsync(db, CursorResource,
            x => x.Status == JobStatus.Blocked && x.LastErrorCode != null && codes.Contains(x.LastErrorCode),
            now, page => ClosePageAsync(db, page, codes, byTenant, now, cancellationToken), cancellationToken, tenantId);
        await Jobs.JobStateMachine.PublishBulkAsync(db, byTenant, now, JobStatus.Cancelled, cancellationToken);
        return closed;
    }

    private static async Task<int> ClosePageAsync(AppDbContext db, IReadOnlyList<FailedJobSweep.FailedJob> page, string[] codes, Dictionary<Guid, int> byTenant, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var closed = 0;
        foreach (var tenant in page.GroupBy(x => x.TenantId))
        {
            using var part = db.ServeTenant(tenant.Key);
            var ids = tenant.Select(x => x.Id).ToArray();
            var blocked = db.IntegrationJobs.Where(x => x.TenantId == tenant.Key && ids.Contains(x.Id) && x.Status == JobStatus.Blocked && x.LastErrorCode != null && codes.Contains(x.LastErrorCode));
            var words = await blocked.AsNoTracking().Select(x => new { Code = x.LastErrorCode!, x.LastErrorSummary }).Distinct().ToListAsync(cancellationToken);
            foreach (var said in words)
            {
                var count = await Jobs.JobStateMachine.CancelWhereAsync(blocked.Where(x => x.LastErrorCode == said.Code && x.LastErrorSummary == said.LastErrorSummary),
                    now, said.Code, said.LastErrorSummary ?? "Yerini daha yeni bir iş aldı.", keepEarlierCompletedAt: true, cancellationToken);
                closed += count;
                byTenant[tenant.Key] = byTenant.GetValueOrDefault(tenant.Key) + count;
            }
        }
        return closed;
    }
}
