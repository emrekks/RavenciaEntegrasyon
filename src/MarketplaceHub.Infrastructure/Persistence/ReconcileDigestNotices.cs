using System.Text.Json;
using MarketplaceHub.Application;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Writes the morning's one notice of what the hourly "Yalnız Farkı Gönder" cycles closed yesterday (ReconcileDigestPolicy), once a
// tenant and day, none for a day without a figure. The numbers come from the cycles' stored lines, by the time each was judged:
// - closed: a line judged CLOSED or CLOSED_PANEL_MOVED that a send of its run carried;
// - open: an offer whose newest judgement of the day is a real open one (NightlyReconcileOutcomes.CountsAsProblem) or that the
//   cycles stopped sending after three sends (HOURLY_DAMPED), and that the day's last trusted read still lists.
// Told in neither: what waits for confirmation or an approval, what a cycle stopped at its cap held (ReconcileCaps tells it), what no later read judged (the cycle before the day's deep run
// among them), a difference that went away without a judged send. The deep run's lines have their own record (ReconcileOpenDiff).
public static class ReconcileDigestNotices
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // The worker's own memory of the last day it told or found empty: the pass runs every five minutes, and a day's figures no longer
    // change once it is over, so each morning reads them once (a restart once more). A pass that fails marks nothing.
    public sealed class Memory
    {
        private DateOnly? done;

        public async Task<int> RaiseAsync(AppDbContext db, DateTimeOffset now, CancellationToken cancellationToken)
        {
            if (ReconcileDigestPolicy.DayDue(now) is not { } day || day == done) return 0;
            var written = await ReconcileDigestNotices.RaiseAsync(db, now, cancellationToken);
            done = day;
            return written;
        }
    }

    // Returns how many notices were written.
    public static async Task<int> RaiseAsync(AppDbContext db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (ReconcileDigestPolicy.DayDue(now) is not { } day) return 0;
        var written = 0;
        foreach (var tenantId in await TenantGate.OpenTenants(db).Select(x => x.Id).ToListAsync(cancellationToken))
        {
            using var part = db.ServeTenant(tenantId);
            written += await RaiseAsync(db, tenantId, day, now, cancellationToken);
        }
        return written;
    }

    private static async Task<int> RaiseAsync(AppDbContext db, Guid tenantId, DateOnly day, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var key = ReconcileDigestPolicy.ClientKey(day);
        if (await db.PanelNotifications.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ClientKey == key, cancellationToken)) return 0;
        var stores = await StoresAsync(db, tenantId, day, cancellationToken);
        if (stores.Count == 0) return 0;
        var (closed, open) = (stores.Sum(x => x.Closed), stores.Sum(x => x.Open));
        var severity = open > 0 ? PanelNotificationSeverities.Warning : PanelNotificationSeverities.Success;
        var message = ReconcileDigestPolicy.Message(day, closed, open);
        // The bell's card (shared/notifications.ts AppNotification): each store is a row of its Ayrıntı.
        var payload = JsonSerializer.Serialize(new
        {
            id = key,
            message,
            kind = open > 0 ? "warning" : "success",
            createdAt = now,
            read = false,
            title = ReconcileDigestPolicy.Title,
            operation = "Stok ve Fiyat Kontrolü",
            href = ReconcileDigestPolicy.Href,
            actionLabel = ReconcileDigestPolicy.ActionLabel,
            groupKey = key,
            recorded = true,
            source = "Otomatik",
            details = stores.Select(x => new { label = x.Name, value = ReconcileDigestPolicy.StoreText(x), tone = x.Open > 0 ? "error" : "success" }),
            digest = new { closed, open }
        }, Json);
        return await ServerNotices.WriteAsync(db, new ServerNotices.Notice(tenantId, key, severity, JobFailureAlertPolicy.Category, ReconcileDigestPolicy.Title, message,
            ReconcileDigestPolicy.Href, ReconcileDigestPolicy.ActionLabel, Payload: payload, At: now), ServerNotices.Repeat.Keep, cancellationToken);
    }

    private static readonly string[] Judgements = [.. NightlyReconcileOutcomes.ClosedCodes, .. NightlyReconcileOutcomes.RealOpenCodes, HourlyDecisions.Damped];

    // The day's figures of each store that has one, by name.
    internal static async Task<IReadOnlyList<ReconcileDigestPolicy.Store>> StoresAsync(AppDbContext db, Guid tenantId, DateOnly day, CancellationToken cancellationToken)
    {
        var (from, to) = ReconcileDigestPolicy.Window(day);
        // A cycle's lines are judged by the next trusted read: a cycle of the day before may be judged on the day.
        var earliest = from.AddDays(-1);
        var runs = await db.FullStockReconcileRuns.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Cycle == FullStockReconcileCycles.Hourly && x.Mode == FullStockReconcileModes.Diff && x.CreatedAt >= earliest && x.CreatedAt < to)
            .Select(x => new { x.Id, x.ConnectionId, x.CreatedAt, Trusted = x.ListingsRead != null && (x.Breaker == null || x.Breaker == HourlyBreakers.DiffCap) })
            .ToDictionaryAsync(x => x.Id, cancellationToken);
        if (runs.Count == 0) return [];
        var runIds = runs.Keys.ToArray();
        var judged = (await db.FullStockReconcileLines.AsNoTracking()
                .Where(x => x.TenantId == tenantId && runIds.Contains(x.RunId) && x.UpdatedAt >= from && x.UpdatedAt < to && x.Outcome != null && Judgements.Contains(x.Outcome))
                .Select(x => new { x.RunId, x.VariantId, Outcome = x.Outcome!, x.ReadOutcome, x.MarketStockAtRead, x.SendResult, x.UpdatedAt }).ToListAsync(cancellationToken))
            .GroupBy(x => runs[x.RunId].ConnectionId).ToList();
        if (judged.Count == 0) return [];
        var lastReads = runs.Values.Where(x => x.Trusted && x.CreatedAt >= from).GroupBy(x => x.ConnectionId)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).First().Id);
        var lastIds = lastReads.Values.ToArray();
        var listed = (await db.FullStockReconcileLines.AsNoTracking().Where(x => x.TenantId == tenantId && lastIds.Contains(x.RunId)).Select(x => new { x.RunId, x.VariantId }).ToListAsync(cancellationToken))
            .Select(x => (x.RunId, x.VariantId)).ToHashSet();
        var names = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId).Select(x => new { x.Id, x.DisplayName }).ToDictionaryAsync(x => x.Id, x => x.DisplayName, cancellationToken);
        return [.. judged.Select(store => new ReconcileDigestPolicy.Store(names.GetValueOrDefault(store.Key) ?? "Mağaza",
                store.Count(x => NightlyReconcileOutcomes.ClosedCodes.Contains(x.Outcome) && x.SendResult is not null),
                store.GroupBy(x => x.VariantId).Select(offer => offer.OrderBy(x => x.UpdatedAt).ThenBy(x => runs[x.RunId].CreatedAt).Last())
                    .Count(x => (x.Outcome == HourlyDecisions.Damped || NightlyReconcileOutcomes.CountsAsProblem(x.Outcome, x.ReadOutcome, x.MarketStockAtRead))
                        && (!lastReads.TryGetValue(store.Key, out var lastRead) || listed.Contains((lastRead, x.VariantId))))))
            .Where(x => x.Closed + x.Open > 0).OrderBy(x => x.Name, StringComparer.Ordinal)];
    }
}
