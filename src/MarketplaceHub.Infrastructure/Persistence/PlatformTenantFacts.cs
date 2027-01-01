using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// What PlatformTenantProblems judges, read once in the workspace's own scope. Counts, times and codes alone: a stored error text is asked only
// whether it names the wall between workspaces, and never leaves the database.
internal sealed class PlatformTenantFacts
{
    // As far back as the dashboard's matrix looks: older than this is no news of today.
    internal static readonly TimeSpan Window = DashboardIntegrationMatrix.Window;

    internal sealed record StoreRow(Guid Id, string PlatformCode, string DisplayName, string Status, DateTimeOffset? LastTestedAt, string? ErrorCode, string? ErrorClass, string? ReopenState, bool ClosedWithTenant)
    {
        public bool IsStore => OrderReadStallPolicy.MarketplacePlatforms.Contains(PlatformCode);
        public bool Works => ConnectionStatus.IsOperational(Status);
    }
    internal sealed record FailureRow(Guid? ConnectionId, string JobType, string? Code, bool Wall, int Count, DateTimeOffset First, DateTimeOffset Last);
    internal sealed record SentRow(Guid ConnectionId, DateTimeOffset? Stock, DateTimeOffset? Price);
    internal sealed record CountRow(Guid ConnectionId, int Count, DateTimeOffset First);
    internal sealed record OwnerRow(Guid UserId, string Name, DateTimeOffset? LockoutEnd);

    public required DateTimeOffset Now { get; init; }
    public required Tenant Tenant { get; init; }
    public required bool IsHost { get; init; }
    public required IReadOnlyList<StoreRow> Connections { get; init; }
    public required IReadOnlyDictionary<Guid, DateTimeOffset?> OrderReads { get; init; }
    public required IReadOnlyDictionary<Guid, DateTimeOffset?> QuestionReads { get; init; }
    public required IReadOnlyList<OrderReadStalls.Judged> Stalls { get; init; }
    public required IReadOnlyDictionary<Guid, DashboardIntegrationRowView> Matrix { get; init; }
    public required IReadOnlyList<FailureRow> Failures { get; init; }
    // The newest success of a read that OpenJobFailures keeps open after one (ReadsKeptOpen).
    public required IReadOnlyDictionary<(Guid, string), DateTimeOffset> LaterReads { get; init; }
    public required IReadOnlyList<SentRow> Sent { get; init; }
    public required IReadOnlyList<CountRow> UnreadOrders { get; init; }
    public required IReadOnlyList<CountRow> UnreadReturns { get; init; }
    public required IReadOnlyDictionary<Guid, DateTimeOffset?> Delivered { get; init; }
    public required IReadOnlyList<OwnerRow> Owners { get; init; }
    public required bool OwnerInvited { get; init; }
    public required TenantPackageView? Package { get; init; }

    private static readonly string[] ReadsKeptOpen = [MarketplaceJobTypes.ReferenceSync, MarketplaceJobTypes.HepsiburadaReferenceSync, MarketplaceJobTypes.N11ReferenceSync, MarketplaceJobTypes.PazaramaReferenceSync,
        MarketplaceJobTypes.PttAvmReferenceSync, MarketplaceJobTypes.TrendyolFinanceSync, MarketplaceJobTypes.PazaramaFinanceSync, MarketplaceJobTypes.N11SettlementSync, MarketplaceJobTypes.HepsiburadaFinanceSync];

    // countOnly: the times of the last sends and deliveries are left out; no problem is judged from them.
    internal static async Task<PlatformTenantFacts> ReadAsync(AppDbContext db, Tenant tenant, DateTimeOffset now, bool countOnly, CancellationToken cancellationToken)
    {
        var connections = await db.PlatformConnections.AsNoTracking().Where(row => row.TenantId == tenant.Id && row.Status != ConnectionStatus.Hidden && row.Status != ConnectionStatus.Deleted)
            .OrderBy(row => row.PlatformCode).ThenBy(row => row.DisplayName)
            .Select(row => new StoreRow(row.Id, row.PlatformCode, row.DisplayName, row.Status, row.LastTestedAt, row.LastErrorCode, row.LastErrorClass, row.ReopenState, row.StatusBeforeTenantClose != null))
            .ToListAsync(cancellationToken);
        var working = connections.Where(row => row.IsStore && row.Works).Select(row => row.Id).ToArray();
        var failures = await FailuresAsync(db, tenant.Id, cancellationToken);
        return new()
        {
            Now = now,
            Tenant = tenant,
            IsHost = await HostWorkspace.IsHostAsync(db, tenant.Id, cancellationToken),
            Connections = connections,
            OrderReads = await db.SyncCursors.AsNoTracking().Where(cursor => cursor.TenantId == tenant.Id && cursor.ResourceType == OrderReadStallPolicy.Resource)
                .Select(cursor => new { cursor.ConnectionId, cursor.LastSuccessAt }).ToDictionaryAsync(cursor => cursor.ConnectionId, cursor => cursor.LastSuccessAt, cancellationToken),
            QuestionReads = await db.MarketplaceQuestionSyncStates.AsNoTracking().Where(state => state.TenantId == tenant.Id)
                .Select(state => new { state.ConnectionId, state.LastSuccessAt }).ToDictionaryAsync(state => state.ConnectionId, state => state.LastSuccessAt, cancellationToken),
            Stalls = await OrderReadStalls.FindAsync(db, tenant.Id, now, cancellationToken),
            Matrix = (await DashboardIntegrationMatrix.QueryAsync(db, tenant.Id, now, cancellationToken)).ToDictionary(row => row.ConnectionId),
            Failures = failures,
            LaterReads = await LaterReadsAsync(db, tenant.Id, failures, now, cancellationToken),
            Sent = countOnly ? [] : await SentAsync(db, tenant.Id, working, now, cancellationToken),
            UnreadOrders = await OrderQuarantine.Unseen(db, tenant.Id, now).GroupBy(entry => entry.ConnectionId)
                .Select(group => new CountRow(group.Key, group.Count(), group.Min(entry => entry.FirstSeenAt))).ToListAsync(cancellationToken),
            UnreadReturns = await ReturnQuarantine.Unseen(db, tenant.Id).GroupBy(entry => entry.ConnectionId)
                .Select(group => new CountRow(group.Key, group.Count(), group.Min(entry => entry.FirstSeenAt))).ToListAsync(cancellationToken),
            Delivered = countOnly ? new Dictionary<Guid, DateTimeOffset?>() : await DeliveredAsync(db, tenant.Id, working, now, cancellationToken),
            Owners = await db.TenantMemberships.AsNoTracking().Where(member => member.TenantId == tenant.Id && member.Role == MembershipRole.Owner && member.Status == RecordStatus.Active).OrderBy(member => member.CreatedAt)
                .Join(db.Users.AsNoTracking(), member => member.UserId, user => user.Id, (member, user) => new OwnerRow(user.Id, user.DisplayName, user.LockoutEnd)).ToListAsync(cancellationToken),
            OwnerInvited = await db.TenantInvitations.AsNoTracking().AnyAsync(invitation => invitation.TenantId == tenant.Id && invitation.Role == MembershipRole.Owner && invitation.ExpiresAt > now, cancellationToken),
            Package = await WorkspacePackageService.OfAsync(db, tenant, connections.Count(row => row.IsStore), now, cancellationToken)
        };
    }

    // Of the failures the workspace's own İşlem Takibi still counts, those that are the panel's to look at, by store, work and code: a read that stopped, a
    // work that died after its last try, one stopped by the store's key or permission or by the panel's own fault, and what the wall between workspaces
    // refused. Any other that is blocked or awaits review was refused for what it asked, or waits for a decision of its people: theirs alone.
    private static async Task<List<FailureRow>> FailuresAsync(AppDbContext db, Guid tenantId, CancellationToken cancellationToken)
    {
        var reads = PlatformReadAreas.JobTypes;
        var rows = await OpenJobFailures.Query(db, tenantId)
            .Select(job => new
            {
                job.ConnectionId,
                job.JobType,
                job.LastErrorCode,
                Died = job.Status == JobStatus.Dead,
                Wall = job.LastErrorSummary != null && (job.LastErrorSummary.Contains("TENANT_WRITE_REFUSED") || job.LastErrorSummary.Contains("TENANT_SCOPE_MISSING")),
                At = job.CompletedAt ?? job.CreatedAt
            })
            .GroupBy(job => new { job.ConnectionId, job.JobType, job.LastErrorCode, job.Wall, job.Died })
            .Select(group => new { group.Key.Died, Row = new FailureRow(group.Key.ConnectionId, group.Key.JobType, group.Key.LastErrorCode, group.Key.Wall, group.Count(), group.Min(job => job.At), group.Max(job => job.At)) })
            .ToListAsync(cancellationToken);
        return [.. rows.Where(row => row.Died || row.Row.Wall || reads.Contains(row.Row.JobType) || PlatformProblemCodes.IsPanelFault(row.Row.Code)
            || PlatformProblemCodes.RefusalOf(row.Row.Code) is PlatformRefusal.Credentials or PlatformRefusal.Access).Select(row => row.Row)];
    }

    private static async Task<IReadOnlyDictionary<(Guid, string), DateTimeOffset>> LaterReadsAsync(AppDbContext db, Guid tenantId, List<FailureRow> failures, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var types = failures.Select(failure => failure.JobType).Where(ReadsKeptOpen.Contains).Distinct().ToArray();
        if (types.Length == 0) return new Dictionary<(Guid, string), DateTimeOffset>();
        var since = now - Window;
        return (await db.IntegrationJobs.AsNoTracking().ExcludingInlineRuns()
                .Where(job => job.TenantId == tenantId && job.ConnectionId != null && types.Contains(job.JobType) && job.Status == JobStatus.Succeeded && job.CompletedAt >= since
                    && (job.LastErrorCode == null || job.LastErrorCode != MarketplaceSyncExecutionLock.CoalescedCode))
                .GroupBy(job => new { job.ConnectionId, job.JobType }).Select(group => new { group.Key.ConnectionId, group.Key.JobType, At = group.Max(job => job.CompletedAt) }).ToListAsync(cancellationToken))
            .ToDictionary(row => (row.ConnectionId!.Value, row.JobType), row => row.At!.Value);
    }

    // Stock and price go in one send; a line counts for the value it changed.
    private static async Task<IReadOnlyList<SentRow>> SentAsync(AppDbContext db, Guid tenantId, Guid[] stores, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (stores.Length == 0) return [];
        var (since, taken) = (now - Window, OpenJobFailures.TakenResults);
        return await db.PriceStockSendLogs.AsNoTracking().Where(line => line.TenantId == tenantId && stores.Contains(line.ConnectionId) && line.CreatedAt >= since && taken.Contains(line.Result))
            .GroupBy(line => line.ConnectionId).Select(group => new SentRow(group.Key,
                group.Max(line => line.NewQuantity != null && line.NewQuantity != line.PreviousQuantity ? line.CompletedAt ?? line.CreatedAt : (DateTimeOffset?)null),
                group.Max(line => line.NewSalePrice != null && line.NewSalePrice != line.PreviousSalePrice || line.NewListPrice != null && line.NewListPrice != line.PreviousListPrice
                    ? line.CompletedAt ?? line.CreatedAt : (DateTimeOffset?)null)))
            .ToListAsync(cancellationToken);
    }

    // The panel's own invoices and the ones added by hand, together; like the sends, as far back as Window.
    private static async Task<IReadOnlyDictionary<Guid, DateTimeOffset?>> DeliveredAsync(AppDbContext db, Guid tenantId, Guid[] stores, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (stores.Length == 0) return new Dictionary<Guid, DateTimeOffset?>();
        var since = now - Window;
        var own = await db.MarketplaceDeliveryStates.AsNoTracking().Where(state => state.TenantId == tenantId && stores.Contains(state.ConnectionId) && state.Status == DeliveredState && state.CompletedAt >= since)
            .GroupBy(state => state.ConnectionId).Select(group => new { group.Key, At = group.Max(state => state.CompletedAt) }).ToListAsync(cancellationToken);
        var manual = await db.ManualOrderInvoiceDeliveryStates.AsNoTracking().Where(state => state.TenantId == tenantId && stores.Contains(state.ConnectionId) && state.Status == DeliveredState && state.CompletedAt >= since)
            .GroupBy(state => state.ConnectionId).Select(group => new { group.Key, At = group.Max(state => state.CompletedAt) }).ToListAsync(cancellationToken);
        return own.Concat(manual).GroupBy(row => row.Key).ToDictionary(group => group.Key, group => group.Max(row => row.At));
    }

    // MarketplaceDeliveryState.Status and ManualOrderInvoiceDeliveryState.Status: the marketplace has the invoice.
    internal const string DeliveredState = "CONFIRMED";
}
