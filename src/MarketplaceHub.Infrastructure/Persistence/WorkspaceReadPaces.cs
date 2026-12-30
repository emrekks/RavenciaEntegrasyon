using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// How often the marketplaces of a workspace are read (tenant plan 5.4): its package's interval, else the application's default. The
// installation gives it, so the workspace's own saves never change it (ConnectionSyncPolicies.CadenceLockedCode). Everything that reads the
// pace reads the connection's own row (connection_sync_policies, full_stock_reconcile_schedules); ApplyAsync writes the package's into those
// rows when the package changes, and again with the scheduler's defaults pass. The installation's own workspace is never touched.
internal static class WorkspaceReadPaces
{
    // The reads a package paces: every scheduled read but the nightly link verification, which has its own window and rhythm
    // (ListingVerificationPolicy).
    private static readonly string[] Reads = ["ORDERS", "ORDER_LIFECYCLE", "ORDER_RECOVERY", "ORDER_CARGO_INFO", "ORDER_RECONCILE_SHORT", "ORDER_RECONCILE_DAILY", "RETURNS", "RETURN_LIFECYCLE",
        "RETURN_RECONCILE_SHORT", "RETURN_RECONCILE_DAILY", "QUESTIONS", "ORDER_INVOICE_RECONCILIATION", "FINANCE", "REFERENCE_DATA"];
    private static readonly string[] Platforms = [PlatformCodes.Trendyol, PlatformCodes.Hepsiburada, PlatformCodes.N11, PlatformCodes.Pazarama, PlatformCodes.PttAvm, PlatformCodes.Shopify];

    // Which marketplace has which read, what it allows and what the application does by itself.
    public static IReadOnlyList<WorkspaceReadRule> Rules(IConfiguration configuration) =>
    [
        .. from platform in Platforms
           from read in Reads
           where ScheduledJobProducer.SupportsScheduledPolicy(platform, read)
           let bounds = SyncCadencePolicy.For(platform, read)!
           select new WorkspaceReadRule(platform, read, bounds.MinimumSeconds, bounds.MaximumSeconds, ScheduledJobProducer.DefaultPolicyValues(configuration, platform, read)!.Value.IntervalSeconds, bounds.RequestsPerRun, bounds.RequestsPerMinute)
    ];

    // Brings the workspace's rows to its package's pace; the rows that send (a write permission, the resend of what waits) are not a read's
    // and stay as they are. A repeat changes nothing. A row the workspace saves at the same moment (it switches
    // the read on or off) is read again.
    public static async Task<bool> ApplyAsync(AppDbContext db, Guid tenantId, IConfiguration configuration, DateTimeOffset now, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            db.ChangeTracker.Clear();
            var tenant = await db.Tenants.AsNoTracking().SingleAsync(row => row.Id == tenantId, cancellationToken);
            if (await WorkspacePackageService.PackageOfAsync(db, tenant, cancellationToken) is not { } package) return false;
            var given = await db.WorkspacePackageCadences.AsNoTracking().Where(row => row.PackageId == package.Id).ToDictionaryAsync(row => (row.PlatformCode, row.ResourceType), row => row.IntervalSeconds, cancellationToken);
            var platforms = await db.PlatformConnections.AsNoTracking().Where(connection => connection.TenantId == tenantId && connection.Status != ConnectionStatus.Deleted)
                .ToDictionaryAsync(connection => connection.Id, connection => connection.PlatformCode, cancellationToken);
            foreach (var policy in await db.ConnectionSyncPolicies.Where(row => row.TenantId == tenantId).ToListAsync(cancellationToken))
                if (!Sends(policy.ResourceType) && platforms.TryGetValue(policy.ConnectionId, out var platform) && ScheduledJobProducer.DefaultPolicyValues(configuration, platform, policy.ResourceType) is { } defaults)
                    Pace(policy, defaults with { IntervalSeconds = given.TryGetValue((platform, policy.ResourceType), out var seconds) ? seconds : defaults.IntervalSeconds });
            foreach (var schedule in await db.FullStockReconcileSchedules.Where(row => row.TenantId == tenantId).ToListAsync(cancellationToken))
                if (platforms.TryGetValue(schedule.ConnectionId, out var platform))
                    Pace(schedule, FullStock(package, platform), now);
            try { return await db.SaveChangesAsync(cancellationToken) > 0; }
            catch (DbUpdateConcurrencyException) when (attempt < 3) { }
        }
    }

    // The scheduler's defaults pass: every workspace but the installation's own. One workspace's failure never stops the pass, which queues every
    // workspace's reads; the next hour tries again.
    public static async Task ApplyToOthersAsync(AppDbContext db, Guid? host, IEnumerable<Guid> tenantIds, IConfiguration configuration, DateTimeOffset now, Action<Exception> onFailure, CancellationToken cancellationToken)
    {
        foreach (var tenantId in tenantIds.Distinct().Where(tenantId => host is not null && tenantId != host))
        {
            using var part = db.ServeTenant(tenantId);
            await ScheduledPolicyIsolation.TryAsync(db, () => ApplyAsync(db, tenantId, configuration, now, cancellationToken), exception => { db.ChangeTracker.Clear(); onFailure(exception); });
        }
    }

    // What a new Stok ve Fiyat Kontrolü schedule of the workspace starts with; null for the installation's own workspace.
    public static async Task<(string Frequency, string? CycleMode)?> FullStockAsync(AppDbContext db, Guid tenantId, string platformCode, CancellationToken cancellationToken) =>
        await WorkspacePackageService.PackageOfAsync(db, await db.Tenants.AsNoTracking().SingleAsync(row => row.Id == tenantId, cancellationToken), cancellationToken) is { } package ? FullStock(package, platformCode) : null;

    // PTT AVM lets nobody read its stock back, so it stays daily in every package. The cycles within a day send the differences only.
    private static (string Frequency, string? CycleMode) FullStock(WorkspacePackage package, string platformCode)
    {
        var frequency = PlatformProfile.TryOfIgnoreCase(platformCode) is { ReadsStockPerVariant: false } ? FullStockReconcilePolicy.Daily : package.FullStockFrequency;
        return (frequency, FullStockReconcilePolicy.SubDaily(frequency) ? FullStockReconcileModes.Diff : null);
    }

    public static bool Sends(string resourceType) => MarketplaceExternalWritePolicies.IsPermissionPolicy(resourceType) || ScheduledJobProducer.IsStockReconcilePolicy(resourceType);

    private static void Pace(ConnectionSyncPolicy policy, (int IntervalSeconds, int OverlapSeconds, int JitterSeconds) pace)
    {
        if ((policy.IntervalSeconds, policy.OverlapSeconds, policy.JitterSeconds) == pace && policy.IdleBackoffEnabled && policy.IdleIntervalSeconds is null) return;
        (policy.IntervalSeconds, policy.OverlapSeconds, policy.JitterSeconds, policy.IdleBackoffEnabled, policy.IdleIntervalSeconds) = (pace.IntervalSeconds, pace.OverlapSeconds, pace.JitterSeconds, true, null);
        policy.BumpVersion();
    }

    // A control the workspace closed stays closed: only what it runs at once it is on again changes.
    private static void Pace(FullStockReconcileSchedule schedule, (string Frequency, string? CycleMode) pace, DateTimeOffset now)
    {
        if (schedule.Frequency == FullStockReconcilePolicy.Off)
        {
            if ((schedule.ClosedFrequency, schedule.ClosedCycleMode) == pace) return;
            (schedule.ClosedFrequency, schedule.ClosedCycleMode) = pace;
        }
        else
        {
            if ((schedule.Frequency, schedule.CycleMode) == pace) return;
            (schedule.Frequency, schedule.CycleMode) = pace;
            // The new pace starts at its next slot, not for one that has already passed today.
            if (FullStockReconcilePolicy.NewestPassedSlot(pace.Frequency, schedule.Hour, schedule.DayOfWeek, now, schedule.Minute) is { } passed) schedule.LastStartedAt = passed;
        }
        schedule.UpdatedAt = now;
        schedule.BumpVersion();
    }
}

// One read of one marketplace: the shortest and longest interval it may be given, the application's own, and what a run costs against what the
// marketplace accepts a minute from one store (null: not documented).
public sealed record WorkspaceReadRule(string PlatformCode, string ResourceType, int MinimumSeconds, int MaximumSeconds, int DefaultSeconds, int? RequestsPerRun, int? RequestsPerMinute);
public sealed record WorkspaceReadPace(string PlatformCode, string ResourceType, int Seconds);
