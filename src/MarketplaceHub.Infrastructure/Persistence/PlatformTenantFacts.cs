using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// What PlatformTenantProblems judges, read once in the workspace's own scope. Counts, times and codes alone: a stored error text is asked only
// whether it names the wall between workspaces, and never leaves the database.
internal sealed class PlatformTenantFacts
{
    // As far back as the dashboard's matrix looks: a refusal or a difference older than this is no news of today.
    internal static readonly TimeSpan Window = DashboardIntegrationMatrix.Window;

    internal sealed record StoreRow(Guid Id, string PlatformCode, string DisplayName, string Status, DateTimeOffset? LastTestedAt, string? ErrorCode, string? ErrorClass, string? ReopenState, bool ClosedWithTenant)
    {
        public bool IsStore => OrderReadStallPolicy.MarketplacePlatforms.Contains(PlatformCode);
        public bool Works => ConnectionStatus.IsOperational(Status);
    }
    internal sealed record FailureRow(Guid? ConnectionId, string JobType, string? Code, bool Wall, int Count, DateTimeOffset First, DateTimeOffset Last);
    internal sealed record RejectionRow(Guid ConnectionId, Guid VariantId, DateTimeOffset At, string? Code, bool Stock, bool Price);
    internal sealed record DifferenceRow(Guid ConnectionId, DateTimeOffset ReadAt, IReadOnlyList<Guid> Variants);
    internal sealed record SentRow(Guid ConnectionId, DateTimeOffset? Stock, DateTimeOffset? Price);
    internal sealed record IssueRow(Guid? ConnectionId, string Kind, int Count, DateTimeOffset First);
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
    public required IReadOnlyList<RejectionRow> Rejections { get; init; }
    public required IReadOnlyList<DifferenceRow> Differences { get; init; }
    public required IReadOnlyList<SentRow> Sent { get; init; }
    public required IReadOnlyList<IssueRow> Issues { get; init; }
    public required IReadOnlyList<CountRow> UnreadOrders { get; init; }
    public required IReadOnlyList<CountRow> UnreadReturns { get; init; }
    public required IReadOnlyList<CountRow> Invoices { get; init; }
    public required IReadOnlyDictionary<Guid, DateTimeOffset?> Delivered { get; init; }
    public required IReadOnlyList<OwnerRow> Owners { get; init; }
    public required bool OwnerInvited { get; init; }
    public required TenantPackageView? Package { get; init; }

    private static readonly string[] OwnIssueKinds = [OperationalIssueKinds.ListingMissing, OperationalIssueKinds.OfferUnsendable, OperationalIssueKinds.OrderLineUnmatched, OperationalIssueKinds.StockShortfall];
    private static readonly string[] ReadsKeptOpen = [MarketplaceJobTypes.ReferenceSync, MarketplaceJobTypes.HepsiburadaReferenceSync, MarketplaceJobTypes.N11ReferenceSync, MarketplaceJobTypes.PazaramaReferenceSync,
        MarketplaceJobTypes.PttAvmReferenceSync, MarketplaceJobTypes.TrendyolFinanceSync, MarketplaceJobTypes.PazaramaFinanceSync, MarketplaceJobTypes.N11SettlementSync, MarketplaceJobTypes.HepsiburadaFinanceSync];

    internal static async Task<PlatformTenantFacts> ReadAsync(AppDbContext db, Tenant tenant, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var connections = await db.PlatformConnections.AsNoTracking().Where(row => row.TenantId == tenant.Id && row.Status != ConnectionStatus.Hidden && row.Status != ConnectionStatus.Deleted)
            .OrderBy(row => row.PlatformCode).ThenBy(row => row.DisplayName)
            .Select(row => new StoreRow(row.Id, row.PlatformCode, row.DisplayName, row.Status, row.LastTestedAt, row.LastErrorCode, row.LastErrorClass, row.ReopenState, row.StatusBeforeTenantClose != null))
            .ToListAsync(cancellationToken);
        var working = connections.Where(row => row.IsStore && row.Works).Select(row => row.Id).ToArray();
        var failures = await FailuresAsync(db, tenant.Id, cancellationToken);
        var issues = await IssuesAsync(db, tenant.Id, cancellationToken);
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
            Rejections = await RejectionsAsync(db, tenant.Id, working, now, cancellationToken),
            Differences = await DifferencesAsync(db, tenant.Id, working, now, cancellationToken),
            Sent = await SentAsync(db, tenant.Id, working, now, cancellationToken),
            Issues = issues,
            UnreadOrders = await OrderQuarantine.Unseen(db, tenant.Id, now).GroupBy(entry => entry.ConnectionId)
                .Select(group => new CountRow(group.Key, group.Count(), group.Min(entry => entry.FirstSeenAt))).ToListAsync(cancellationToken),
            UnreadReturns = await ReturnQuarantine.Unseen(db, tenant.Id).GroupBy(entry => entry.ConnectionId)
                .Select(group => new CountRow(group.Key, group.Count(), group.Min(entry => entry.FirstSeenAt))).ToListAsync(cancellationToken),
            Invoices = await InvoicesAsync(db, tenant.Id, cancellationToken),
            Delivered = await DeliveredAsync(db, tenant.Id, working, cancellationToken),
            Owners = await db.TenantMemberships.AsNoTracking().Where(member => member.TenantId == tenant.Id && member.Role == MembershipRole.Owner && member.Status == RecordStatus.Active).OrderBy(member => member.CreatedAt)
                .Join(db.Users.AsNoTracking(), member => member.UserId, user => user.Id, (member, user) => new OwnerRow(user.Id, user.DisplayName, user.LockoutEnd)).ToListAsync(cancellationToken),
            OwnerInvited = await db.TenantInvitations.AsNoTracking().AnyAsync(invitation => invitation.TenantId == tenant.Id && invitation.Role == MembershipRole.Owner && invitation.ExpiresAt > now, cancellationToken),
            Package = await WorkspacePackageService.OfAsync(db, tenant, connections.Count(row => row.IsStore), now, cancellationToken)
        };
    }

    // The failures the workspace's own İşlem Takibi still counts, by store, work and code.
    private static Task<List<FailureRow>> FailuresAsync(AppDbContext db, Guid tenantId, CancellationToken cancellationToken) =>
        OpenJobFailures.Query(db, tenantId)
            .Select(job => new
            {
                job.ConnectionId,
                job.JobType,
                job.LastErrorCode,
                Wall = job.LastErrorSummary != null && (job.LastErrorSummary.Contains("TENANT_WRITE_REFUSED") || job.LastErrorSummary.Contains("TENANT_SCOPE_MISSING")),
                At = job.CompletedAt ?? job.CreatedAt
            })
            .GroupBy(job => new { job.ConnectionId, job.JobType, job.LastErrorCode, job.Wall })
            .Select(group => new FailureRow(group.Key.ConnectionId, group.Key.JobType, group.Key.LastErrorCode, group.Key.Wall, group.Count(), group.Min(job => job.At), group.Max(job => job.At)))
            .ToListAsync(cancellationToken);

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

    // A size whose changed price or stock the marketplace refused, and which it has not taken since. A refusal does not say which of the two it
    // was for: it counts for the one that changed, or for both. A size the panel has no longer, or whose listing is already a record of the
    // Sorunlar list, is left out.
    private static async Task<IReadOnlyList<RejectionRow>> RejectionsAsync(AppDbContext db, Guid tenantId, Guid[] stores, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (stores.Length == 0) return [];
        var since = now - Window;
        var taken = OpenJobFailures.TakenResults;
        var rows = await db.PriceStockSendLogs.AsNoTracking()
            .Where(line => line.TenantId == tenantId && stores.Contains(line.ConnectionId) && line.CreatedAt >= since && line.Result == PriceStockSendResults.Rejected
                && db.ProductVariants.Any(variant => variant.TenantId == tenantId && variant.Id == line.VariantId))
            .Select(line => new
            {
                line.ConnectionId,
                line.VariantId,
                line.CreatedAt,
                line.ErrorCode,
                Stock = line.NewQuantity != null && line.NewQuantity != line.PreviousQuantity
                    && !db.PriceStockSendLogs.Any(later => later.TenantId == tenantId && later.ConnectionId == line.ConnectionId && later.VariantId == line.VariantId && later.CreatedAt > line.CreatedAt
                        && taken.Contains(later.Result) && later.NewQuantity != null),
                Price = (line.NewSalePrice != null && line.NewSalePrice != line.PreviousSalePrice || line.NewListPrice != null && line.NewListPrice != line.PreviousListPrice)
                    && !db.PriceStockSendLogs.Any(later => later.TenantId == tenantId && later.ConnectionId == line.ConnectionId && later.VariantId == line.VariantId && later.CreatedAt > line.CreatedAt
                        && taken.Contains(later.Result) && later.NewSalePrice != null)
            })
            .Where(line => line.Stock || line.Price).ToListAsync(cancellationToken);
        if (rows.Count == 0) return [];
        var perVariant = OperationalProblems.VariantKinds;
        var listed = (await OperationalProblems.Counted(db, tenantId).Where(issue => perVariant.Contains(issue.Kind) && issue.ConnectionId != null && issue.Subject != null)
                .Select(issue => new { issue.ConnectionId, issue.Subject }).ToListAsync(cancellationToken))
            .Where(issue => Guid.TryParse(issue.Subject, out _)).Select(issue => (issue.ConnectionId!.Value, Guid.Parse(issue.Subject!))).ToHashSet();
        return [.. rows.Where(row => !listed.Contains((row.ConnectionId, row.VariantId))).Select(row => new RejectionRow(row.ConnectionId, row.VariantId, row.CreatedAt, row.ErrorCode, row.Stock, row.Price))];
    }

    // The sizes whose stock differed when the whole store was last read, less those sent since or on their way now. A read whose rows are gone
    // (RowsPurgedAt) says nothing: MarketplaceComparisonRun.Different counts prices too.
    private static async Task<IReadOnlyList<DifferenceRow>> DifferencesAsync(AppDbContext db, Guid tenantId, Guid[] stores, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (stores.Length == 0) return [];
        var since = now - Window;
        var runs = await db.MarketplaceComparisonRuns.AsNoTracking()
            .Where(run => run.TenantId == tenantId && stores.Contains(run.ConnectionId) && run.Scope == MarketplaceComparisonPolicy.ScopeAll && run.Status == MarketplaceComparisonStatuses.Completed
                && (run.Error == null || run.Error == "") && run.CompletedAt >= since && ("," + run.Fields + ",").Contains("," + MarketplaceComparisonFields.Stock + ","))
            .GroupBy(run => run.ConnectionId).Select(group => group.OrderByDescending(run => run.CompletedAt).Select(run => new { run.Id, run.ConnectionId, run.CompletedAt, run.RowsPurgedAt }).First())
            .ToListAsync(cancellationToken);
        var differences = new List<DifferenceRow>();
        string[] sent = [.. OpenJobFailures.TakenResults, PriceStockSendResults.Submitted];
        JobStatus[] open = [JobStatus.Pending, JobStatus.Leased, JobStatus.RetryScheduled];
        foreach (var run in runs)
        {
            if (run.RowsPurgedAt is not null || run.CompletedAt is not { } readAt) continue;
            var variants = await db.MarketplaceComparisonRows.AsNoTracking()
                .Where(row => row.TenantId == tenantId && row.RunId == run.Id && row.Outcome == MarketplaceComparisonOutcomes.Different && row.DifferingFields != null
                    && row.DifferingFields.Contains("," + MarketplaceComparisonFields.Stock + ",") && row.VariantId != null
                    && !db.OfferWriteStates.Any(state => state.TenantId == tenantId && state.ConnectionId == run.ConnectionId && state.VariantId == row.VariantId && (state.StockConfirmedAt > readAt
                        || state.StockInFlightJobId != null && db.IntegrationJobs.Any(job => job.TenantId == tenantId && job.Id == state.StockInFlightJobId && open.Contains(job.Status))))
                    && !db.PriceStockSendLogs.Any(line => line.TenantId == tenantId && line.ConnectionId == run.ConnectionId && line.VariantId == row.VariantId && line.CreatedAt > readAt && line.NewQuantity != null
                        && sent.Contains(line.Result)))
                .Select(row => row.VariantId!.Value).Distinct().ToListAsync(cancellationToken);
            if (variants.Count > 0) differences.Add(new(run.ConnectionId, readAt, variants));
        }
        return differences;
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

    // The open records of the workspace's Sorunlar list, counted as it lists them: a product's sizes are one row.
    private static async Task<IReadOnlyList<IssueRow>> IssuesAsync(AppDbContext db, Guid tenantId, CancellationToken cancellationToken)
    {
        var kinds = OwnIssueKinds;
        var open = OperationalProblems.Counted(db, tenantId).Where(issue => kinds.Contains(issue.Kind));
        var first = await open.GroupBy(issue => new { issue.ConnectionId, issue.Kind }).Select(group => new { group.Key.ConnectionId, group.Key.Kind, At = group.Min(issue => issue.FirstSeenAt) }).ToListAsync(cancellationToken);
        if (first.Count == 0) return [];
        var rows = await OperationalProblems.ListRowsAsync(db, tenantId, open, cancellationToken);
        return [.. rows.GroupBy(row => (row[0].ConnectionId, row[0].Kind))
            .Select(group => new IssueRow(group.Key.ConnectionId, group.Key.Kind!, group.Count(), first.FirstOrDefault(row => row.ConnectionId == group.Key.ConnectionId && row.Kind == group.Key.Kind)?.At ?? default))];
    }

    // The invoices the workspace's Faturalar calls a problem (InvoiceProblemNotices.StateOf), less those marked there and those whose order needs none.
    private static async Task<IReadOnlyList<CountRow>> InvoicesAsync(AppDbContext db, Guid tenantId, CancellationToken cancellationToken)
    {
        InvoiceStatus[] doubtful = [InvoiceStatus.ValidationFailed, InvoiceStatus.Submitting, InvoiceStatus.UnknownResult, InvoiceStatus.Accepted, InvoiceStatus.Rejected, InvoiceStatus.MarketplacePending,
            InvoiceStatus.MarketplaceFailed, InvoiceStatus.AdjustmentRequired, InvoiceStatus.ManualReview];
        var candidates = await db.Invoices.AsNoTracking()
            .Where(invoice => invoice.TenantId == tenantId && invoice.SequencePurpose == "SALE" && invoice.OriginalInvoiceId == null && doubtful.Contains(invoice.Status)
                && !db.InvoiceReviewMarks.Any(mark => mark.TenantId == tenantId && mark.InvoiceId == invoice.Id))
            .Join(db.Orders.AsNoTracking().Where(order => order.TenantId == tenantId), invoice => invoice.OrderId, order => order.Id, (invoice, order) => new
            {
                invoice.OrderId,
                order.ConnectionId,
                invoice.Status,
                invoice.LastErrorCode,
                invoice.ExternalReference,
                invoice.DeliveryRetryAttempts,
                invoice.DeliveryRetryNextAt,
                invoice.UpdatedAt,
                MayHaveIssued = db.InvoiceSubmissionAttempts.Where(InvoiceBillingRules.MayHaveIssued).Any(attempt => attempt.TenantId == tenantId && attempt.InvoiceId == invoice.Id)
            }).ToListAsync(cancellationToken);
        var problems = candidates
            .Where(invoice => InvoiceProblemNotices.StateOf(invoice.Status, invoice.LastErrorCode, invoice.ExternalReference, invoice.DeliveryRetryAttempts, invoice.DeliveryRetryNextAt, invoice.MayHaveIssued) is not null).ToList();
        if (problems.Count == 0) return [];
        var due = await InvoiceNoInvoiceDueReader.OrderKindsAsync(db, tenantId, [.. problems.Select(invoice => invoice.OrderId)], cancellationToken);
        return [.. problems.Where(invoice => due.GetValueOrDefault(invoice.OrderId) == NoInvoiceDueKind.None).GroupBy(invoice => invoice.ConnectionId)
            .Select(group => new CountRow(group.Key, group.Count(), group.Min(invoice => invoice.UpdatedAt)))];
    }

    // The panel's own invoices and the ones added by hand, together.
    private static async Task<IReadOnlyDictionary<Guid, DateTimeOffset?>> DeliveredAsync(AppDbContext db, Guid tenantId, Guid[] stores, CancellationToken cancellationToken)
    {
        if (stores.Length == 0) return new Dictionary<Guid, DateTimeOffset?>();
        var own = await db.MarketplaceDeliveryStates.AsNoTracking().Where(state => state.TenantId == tenantId && stores.Contains(state.ConnectionId) && state.Status == DeliveredState)
            .GroupBy(state => state.ConnectionId).Select(group => new { group.Key, At = group.Max(state => state.CompletedAt) }).ToListAsync(cancellationToken);
        var manual = await db.ManualOrderInvoiceDeliveryStates.AsNoTracking().Where(state => state.TenantId == tenantId && stores.Contains(state.ConnectionId) && state.Status == DeliveredState)
            .GroupBy(state => state.ConnectionId).Select(group => new { group.Key, At = group.Max(state => state.CompletedAt) }).ToListAsync(cancellationToken);
        return own.Concat(manual).GroupBy(row => row.Key).ToDictionary(group => group.Key, group => group.Max(row => row.At));
    }

    // MarketplaceDeliveryState.Status and ManualOrderInvoiceDeliveryState.Status: the marketplace has the invoice.
    internal const string DeliveredState = "CONFIRMED";
}
