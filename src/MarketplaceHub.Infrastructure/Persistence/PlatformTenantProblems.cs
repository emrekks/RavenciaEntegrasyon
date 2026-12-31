using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using static MarketplaceHub.Infrastructure.Persistence.PlatformTenantFacts;

namespace MarketplaceHub.Infrastructure.Persistence;

// The problems of one workspace and the state of its stores, for the Admin Paneli's window and the badge of its list: one rule for both. Two signs of one
// cause are one line: a refused key takes the silent reads of its store with it. A closed workspace has none.
internal static class PlatformTenantProblems
{
    // A reopened workspace reads its orders first; that takes a while.
    internal static readonly TimeSpan HeldTooLong = TimeSpan.FromMinutes(30);

    // sent: the workspace's notices of the last PlatformTenantNotices.Pause, by PlatformTenantNotices.KeyOf.
    internal sealed record Judged(IReadOnlyList<PlatformTenantProblem> Problems, IReadOnlyList<PlatformTenantStore> Stores)
    {
        // What the badges count: a store the marketplace does not answer for the moment is no problem yet.
        public int Count => Problems.Count(problem => problem.Solver != PlatformProblemSolvers.Itself);
    }

    // countOnly: the problems are the same, the cells have no time of a last send or delivery.
    internal static async Task<Judged> ReadAsync(AppDbContext db, Tenant tenant, ISignInBlocks? blocks, DateTimeOffset now, CancellationToken cancellationToken, bool countOnly = false)
    {
        var facts = await PlatformTenantFacts.ReadAsync(db, tenant, now, countOnly, cancellationToken);
        return Judge(facts, blocks, await SentAsync(db, tenant.Id, now, cancellationToken));
    }

    // When each problem was last told, within the pause.
    internal static async Task<IReadOnlyDictionary<string, DateTimeOffset>> SentAsync(AppDbContext db, Guid tenantId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var since = now - PlatformTenantNotices.Pause;
        var rows = await db.PanelNotifications.AsNoTracking().Where(row => row.TenantId == tenantId && row.CreatedAt > since && row.ClientKey.StartsWith(PanelNotificationPolicy.AdminRequestKeyPrefix))
            .Select(row => new { row.ClientKey, row.CreatedAt }).ToListAsync(cancellationToken);
        return rows.GroupBy(row => string.Join(':', row.ClientKey.Split(':')[..3]) + ":", StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Max(row => row.CreatedAt), StringComparer.Ordinal);
    }

    internal static Judged Judge(PlatformTenantFacts facts, ISignInBlocks? blocks, IReadOnlyDictionary<string, DateTimeOffset> sent)
    {
        if (facts.Tenant.Status != RecordStatus.Active)
            return new([], [.. facts.Connections.Where(store => store.IsStore).Select(store => new PlatformTenantStore(store.Id, store.PlatformCode, store.DisplayName, store.ClosedWithTenant || store.Status != ConnectionStatus.Draft
                ? PlatformStoreStates.Closed : PlatformStoreStates.Untested, null, null))]);
        var found = new Found(facts, sent);
        var states = facts.Connections.ToDictionary(store => store.Id, store => StoreState(facts, store));
        foreach (var store in facts.Connections) StoreProblems(facts, store, states[store.Id], found);
        Workspace(facts, blocks, found);
        var problems = found.Lines.OrderBy(problem => PlatformProblemKinds.RankOf(problem.Kind)).ThenBy(problem => problem.PlatformCode, StringComparer.Ordinal).ThenBy(problem => problem.Since).ToList();
        return new(problems, [.. facts.Connections.Where(store => store.IsStore).Select(store => Store(facts, store, states[store.Id], problems))]);
    }

    private sealed class Found(PlatformTenantFacts facts, IReadOnlyDictionary<string, DateTimeOffset> sent)
    {
        public List<PlatformTenantProblem> Lines { get; } = [];

        public bool Has(Guid? connectionId, params string[] kinds) => Lines.Any(line => line.ConnectionId == connectionId && kinds.Contains(line.Kind));

        public void Add(string kind, StoreRow? store, DateTimeOffset? since, int count = 1, string? code = null, string? area = null, OwnerRow? owner = null, DateTimeOffset? until = null)
        {
            // The installation's own workspace is not told by its own administrator: he opens the page of his own panel that shows it.
            var text = PlatformTenantNotices.Of(kind, store?.Id, store?.PlatformCode, count, code);
            var notice = text is null || facts.IsHost ? null : new PlatformTenantProblemNotice(text.Title, text.Message, sent.TryGetValue(PlatformTenantNotices.KeyOf(kind, store?.Id), out var at) ? at : null);
            // Of a try that waits, only whether the marketplace was silent matters.
            var told = kind == PlatformProblemKinds.Retrying && ApiHealthSignalPolicy.IsRemoteSide(code) ? PlatformProblemCodes.NoAnswer : PlatformProblemCodes.Told(code);
            Lines.Add(new(kind, PlatformProblemKinds.SolverOf(kind), store?.Id, store?.PlatformCode, store?.DisplayName, since, count, told, area, owner?.UserId, owner?.Name, until, notice, facts.IsHost ? text?.Href : null));
        }
    }

    // What the store as a whole does, from its status, its last connection test and, while it works, the reads its marketplace refused since.
    private static (string State, DateTimeOffset? Since) StoreState(PlatformTenantFacts facts, StoreRow store)
    {
        if (store.ReopenState == ReopenStates.Testing) return (PlatformStoreStates.Testing, null);
        var refusal = PlatformProblemCodes.RefusalOf(store.ErrorCode, store.ErrorClass);
        var read = facts.OrderReads.GetValueOrDefault(store.Id);
        if (store.Works)
        {
            var refused = facts.Failures.Where(failure => failure.ConnectionId == store.Id && PlatformReadAreas.Of(failure.JobType) is not null
                && PlatformProblemCodes.RefusalOf(failure.Code) == PlatformRefusal.Credentials && (read is null || failure.Last > read)).ToList();
            if (refused.Count > 0) return (PlatformStoreStates.KeyRejected, Later(refused.Min(failure => failure.First), read));
            // A test that failed before the last successful read says nothing of now.
            if (read > store.LastTestedAt && refusal != PlatformRefusal.Elsewhere) return (PlatformStoreStates.Working, null);
            return refusal switch
            {
                PlatformRefusal.Credentials => (PlatformStoreStates.KeyRejected, read ?? store.LastTestedAt),
                PlatformRefusal.Elsewhere => (PlatformStoreStates.Elsewhere, store.LastTestedAt),
                _ => (PlatformStoreStates.Working, null)
            };
        }
        if (store.Status == ConnectionStatus.Disabled && store.ReopenState is null) return (store.ClosedWithTenant ? PlatformStoreStates.Testing : PlatformStoreStates.Off, null);
        if (store.LastTestedAt is not { } tested) return (PlatformStoreStates.Untested, null);
        return refusal switch
        {
            // Its key was changed after the last test.
            PlatformRefusal.None => (store.ReopenState == ReopenStates.Failed ? PlatformStoreStates.TestFailed : PlatformStoreStates.Untested, null),
            PlatformRefusal.Credentials => (PlatformStoreStates.KeyRejected, tested),
            PlatformRefusal.Access => (PlatformStoreStates.AccessMissing, tested),
            PlatformRefusal.Elsewhere => (PlatformStoreStates.Elsewhere, tested),
            PlatformRefusal.Passing when store.ReopenState is null => (PlatformStoreStates.Testing, tested),
            _ => (PlatformStoreStates.TestFailed, tested)
        };
    }

    private static void StoreProblems(PlatformTenantFacts facts, StoreRow store, (string State, DateTimeOffset? Since) whole, Found found)
    {
        switch (whole.State)
        {
            case PlatformStoreStates.KeyRejected: found.Add(PlatformProblemKinds.KeyRejected, store, whole.Since); break;
            case PlatformStoreStates.AccessMissing: found.Add(PlatformProblemKinds.AccessMissing, store, whole.Since); break;
            case PlatformStoreStates.Untested: found.Add(PlatformProblemKinds.StoreUntested, store, null); break;
            case PlatformStoreStates.TestFailed: found.Add(PlatformProblemKinds.StoreTestFailed, store, whole.Since, code: store.ErrorCode); break;
            case PlatformStoreStates.Elsewhere: found.Add(PlatformProblemKinds.StoreElsewhere, store, whole.Since); break;
            case PlatformStoreStates.Testing when whole.Since is { } since: found.Add(PlatformProblemKinds.Retrying, store, since, code: store.ErrorCode); break;
        }
        // One that is off, or not working yet, sends and reads nothing: what stopped there before is not news.
        if (!store.Works) return;
        // A test it failed since its last read, for a cause that does not pass by itself. The invoice provider has no read: its last test decides.
        if (whole.State == PlatformStoreStates.Working && !(facts.OrderReads.GetValueOrDefault(store.Id) > store.LastTestedAt))
            switch (PlatformProblemCodes.RefusalOf(store.ErrorCode, store.ErrorClass))
            {
                case PlatformRefusal.Access: found.Add(PlatformProblemKinds.AccessMissing, store, store.LastTestedAt); break;
                case PlatformRefusal.Other: found.Add(PlatformProblemKinds.StoreTestFailed, store, store.LastTestedAt, code: store.ErrorCode); break;
            }
        if (!store.IsStore) return;
        if (whole.State == PlatformStoreStates.Working) Reads(facts, store, found);
        Sends(facts, store, whole.State, found);
        if (whole.State == PlatformStoreStates.Working && facts.Matrix.TryGetValue(store.Id, out var row) && !found.Lines.Any(line => line.ConnectionId == store.Id && line.Solver == PlatformProblemSolvers.Admin)
            && row.Cells.Values.Where(cell => cell.State == "warn" && cell.NextAttemptAt is not null).ToList() is { Count: > 0 } waiting)
            found.Add(PlatformProblemKinds.Retrying, store, waiting.Min(cell => cell.LastProblemAt),
                code: (waiting.Find(cell => ApiHealthSignalPolicy.IsRemoteSide(cell.RetryCode)) ?? waiting[0]).RetryCode);
    }

    private static void Reads(PlatformTenantFacts facts, StoreRow store, Found found)
    {
        // While the workspace is being reopened its missing order read is the line of the held sends.
        if (facts.Stalls.FirstOrDefault(stall => stall.ConnectionId == store.Id) is { } stalled && facts.Tenant.SendHeldSince is null) found.Add(PlatformProblemKinds.OrdersStalled, store, stalled.Since);
        var stopped = facts.Failures.Where(failure => failure.ConnectionId == store.Id && !failure.Wall && PlatformReadAreas.Of(failure.JobType) is not null && !ReadSince(facts, store.Id, failure)).ToList();
        var denied = stopped.Where(failure => PlatformProblemCodes.RefusalOf(failure.Code) == PlatformRefusal.Access).ToList();
        if (denied.Count > 0 && !found.Has(store.Id, PlatformProblemKinds.AccessMissing))
            found.Add(PlatformProblemKinds.AccessMissing, store, denied.Min(failure => failure.First), area: PlatformReadAreas.Of(denied[0].JobType));
        foreach (var area in stopped.Except(denied).GroupBy(failure => PlatformReadAreas.Of(failure.JobType)!))
        {
            if (area.Key == PlatformReadAreas.Orders && found.Has(store.Id, PlatformProblemKinds.OrdersStalled)) continue;
            found.Add(PlatformProblemKinds.ReadStopped, store, area.Min(failure => failure.First), area.Sum(failure => failure.Count), Newest(area), area.Key);
        }
        // The returns are read on a schedule: a silence of twice their period, without a failure, is a stop too.
        if (facts.Matrix.TryGetValue(store.Id, out var row) && row.Cells["returns"].SilentSince is { } last
                && !found.Lines.Any(line => line.ConnectionId == store.Id && line.Area == PlatformReadAreas.Returns))
            found.Add(PlatformProblemKinds.ReadStopped, store, last, area: PlatformReadAreas.Returns);
    }

    // OpenJobFailures closes the reads that are one stream per store; these it keeps open although a later one brought everything.
    private static bool ReadSince(PlatformTenantFacts facts, Guid store, FailureRow failure) => PlatformReadAreas.Of(failure.JobType) switch
    {
        PlatformReadAreas.Questions => facts.QuestionReads.GetValueOrDefault(store) > failure.Last,
        PlatformReadAreas.Reference or PlatformReadAreas.Finance => facts.LaterReads.TryGetValue((store, failure.JobType), out var at) && at > failure.Last,
        PlatformReadAreas.Orders when !OpenJobFailures.FlowJobTypes.Contains(failure.JobType) => facts.OrderReads.GetValueOrDefault(store) > failure.Last,
        _ => false
    };

    private static readonly string[] PriceStockJobs = [MarketplaceJobTypes.PriceInventorySync, MarketplaceJobTypes.StockProjectionDispatch];
    private static readonly string[] ProductJobs = [MarketplaceJobTypes.ProductCreate, MarketplaceJobTypes.ProductUpdate, MarketplaceJobTypes.ProductArchive, MarketplaceJobTypes.ProductApprovalReconcile];

    private static void Sends(PlatformTenantFacts facts, StoreRow store, string state, Found found)
    {
        var refused = facts.Rejections.Where(row => row.ConnectionId == store.Id).ToList();
        var stock = refused.Where(row => row.Stock).Select(row => row.VariantId).ToHashSet();
        var price = refused.Where(row => row.Price).Select(row => row.VariantId).ToHashSet();
        void Refused(string kind, IReadOnlyCollection<Guid> variants, IEnumerable<RejectionRow> rows)
        {
            if (variants.Count > 0) found.Add(kind, store, rows.Min(row => row.At), variants.Count, rows.OrderByDescending(row => row.At).First().Code);
        }
        if (stock.Count > 0 && stock.SetEquals(price)) Refused(PlatformProblemKinds.PriceStockRejected, stock, refused);
        else
        {
            Refused(PlatformProblemKinds.PriceRejected, price, refused.Where(row => row.Price));
            Refused(PlatformProblemKinds.StockRejected, stock, refused.Where(row => row.Stock));
        }
        // A size whose new stock was refused differs because of that.
        if (facts.Differences.FirstOrDefault(row => row.ConnectionId == store.Id) is { Variants: { } sizes } difference && sizes.Count(variant => !stock.Contains(variant)) is > 0 and var different)
            found.Add(PlatformProblemKinds.StockDifference, store, difference.ReadAt, different);
        // While the key is refused, a send it stopped is the key's line; once it works again, what stopped then still waits. A send that ended because its
        // lines were refused is told by those lines.
        var failures = facts.Failures.Where(failure => failure.ConnectionId == store.Id && !failure.Wall
            && !(state == PlatformStoreStates.KeyRejected && PlatformProblemCodes.RefusalOf(failure.Code) == PlatformRefusal.Credentials)
            && !(failure.RefusedJobId is { } job && facts.RefusalToldJobs.Contains(job))).ToList();
        void Failed(string kind, List<FailureRow> rows)
        {
            if (rows.Count > 0) found.Add(kind, store, rows.Min(row => row.First), rows.Sum(row => row.Count), Newest(rows));
        }
        Failed(PlatformProblemKinds.SendsFailed, [.. failures.Where(failure => PriceStockJobs.Contains(failure.JobType))]);
        Failed(PlatformProblemKinds.ProductSendFailed, [.. failures.Where(failure => ProductJobs.Contains(failure.JobType))]);
        Failed(PlatformProblemKinds.WorkFailed, [.. failures.Where(IsOtherWork)]);
        foreach (var issue in facts.Issues.Where(issue => issue.ConnectionId == store.Id)) found.Add(issue.Kind, store, issue.First, issue.Count);
        if (facts.UnreadOrders.FirstOrDefault(row => row.ConnectionId == store.Id) is { } orders) found.Add(PlatformProblemKinds.OrdersUnreadable, store, orders.First, orders.Count);
        if (facts.UnreadReturns.FirstOrDefault(row => row.ConnectionId == store.Id) is { } returns) found.Add(PlatformProblemKinds.ReturnsUnreadable, store, returns.First, returns.Count);
        if (facts.Invoices.FirstOrDefault(row => row.ConnectionId == store.Id) is { } invoices) found.Add(PlatformProblemKinds.InvoiceProblem, store, invoices.First, invoices.Count, invoices.ToCorrect ? PlatformProblemCodes.ToCorrect : null);
    }

    // Not a read, a send, or an invoice's work: an invoice is counted by what became of it.
    private static bool IsOtherWork(FailureRow failure) => PlatformReadAreas.Of(failure.JobType) is null && !PriceStockJobs.Contains(failure.JobType) && !ProductJobs.Contains(failure.JobType)
        && !InvoicingJobTypes.All.Contains(failure.JobType);

    private static void Workspace(PlatformTenantFacts facts, ISignInBlocks? blocks, Found found)
    {
        var walls = facts.Failures.Where(failure => failure.Wall).ToList();
        if (walls.Count > 0) found.Add(PlatformProblemKinds.PanelFault, null, walls.Min(failure => failure.First), walls.Sum(failure => failure.Count));
        if (facts.Tenant.SendHeldSince is { } held && facts.Now - held > HeldTooLong) found.Add(PlatformProblemKinds.SendsHeld, null, held);
        var own = facts.Failures.Where(failure => failure.ConnectionId is null && !failure.Wall && IsOtherWork(failure)).ToList();
        if (own.Count > 0) found.Add(PlatformProblemKinds.WorkFailed, null, own.Min(failure => failure.First), own.Sum(failure => failure.Count), Newest(own));
        foreach (var issue in facts.Issues.Where(issue => issue.ConnectionId is null)) found.Add(issue.Kind, null, issue.First, issue.Count);
        if (facts.IsHost) return;
        foreach (var owner in facts.Owners)
        {
            var (block, locked) = (blocks?.Of(owner.UserId), owner.LockoutEnd > facts.Now ? owner.LockoutEnd : null);
            if (block is null && locked is null) continue;
            found.Add(PlatformProblemKinds.OwnerLocked, null, block?.Since, owner: owner, until: locked > block?.Until ? locked : block?.Until ?? locked);
        }
        if (facts.Owners.Count == 0 && !facts.OwnerInvited) found.Add(PlatformProblemKinds.OwnerMissing, null, null);
        if (facts.Package is not { } package) return;
        // The other two limits stop only a new store or a new user, which its own screen says there.
        if (package.Used.Products >= package.Limits.Products) found.Add(PlatformProblemKinds.PackageFull, null, null, package.Limits.Products, area: "PRODUCTS");
        if (package.Used.StorageBytes >= TenantQuotas.Limit(package.Limits, TenantQuotaKind.Storage)) found.Add(PlatformProblemKinds.PackageFull, null, null, package.Limits.StorageGb, area: "STORAGE");
    }

    private static PlatformTenantStore Store(PlatformTenantFacts facts, StoreRow store, (string State, DateTimeOffset? Since) whole, List<PlatformTenantProblem> problems)
    {
        if (whole.State != PlatformStoreStates.Working) return new(store.Id, store.PlatformCode, store.DisplayName, whole.State, whole.Since, null);
        var mine = problems.Where(problem => problem.ConnectionId == store.Id).ToList();
        var cells = facts.Matrix.GetValueOrDefault(store.Id)?.Cells;
        var sent = facts.Sent.FirstOrDefault(row => row.ConnectionId == store.Id);
        // The first line that is about the cell decides it, so a red cell always has its line in the list above.
        PlatformStoreCell Cell(DateTimeOffset? at, params (Func<PlatformTenantProblem, bool> About, string State)[] rules)
        {
            foreach (var (about, state) in rules) if (mine.FirstOrDefault(about) is { } problem) return new(at, state, problem.Count);
            return new(at, PlatformCellStates.Ok, 0);
        }
        // A read that found differences which cannot be named any more: not known, not fine.
        PlatformStoreCell StockCell(PlatformStoreCell cell) => cell.State == PlatformCellStates.Ok && facts.Differences.Any(row => row.ConnectionId == store.Id && row.Variants is null) ? cell with { State = PlatformCellStates.Unknown } : cell;
        static Func<PlatformTenantProblem, bool> Is(params string[] kinds) => problem => kinds.Contains(problem.Kind);
        static Func<PlatformTenantProblem, bool> Stopped(string area) => problem => problem.Area == area;
        var failed = (Is(PlatformProblemKinds.SendsFailed), PlatformCellStates.Failed);
        return new(store.Id, store.PlatformCode, store.DisplayName, whole.State, null, new(
            Cell(facts.OrderReads.GetValueOrDefault(store.Id), (Is(PlatformProblemKinds.OrdersStalled), PlatformCellStates.Stopped), (Stopped(PlatformReadAreas.Orders), PlatformCellStates.Stopped),
                (Is(PlatformProblemKinds.OrdersUnreadable), PlatformCellStates.Unreadable)),
            Cell(cells?["returns"].LastSuccessAt, (Stopped(PlatformReadAreas.Returns), PlatformCellStates.Stopped), (Is(PlatformProblemKinds.ReturnsUnreadable), PlatformCellStates.Unreadable)),
            Cell(facts.QuestionReads.GetValueOrDefault(store.Id), (Stopped(PlatformReadAreas.Questions), PlatformCellStates.Stopped)),
            Cell(cells?["products"].LastSuccessAt, (Stopped(PlatformReadAreas.Products), PlatformCellStates.Stopped), (Is(PlatformProblemKinds.ProductSendFailed), PlatformCellStates.Failed)),
            StockCell(Cell(sent?.Stock, (Is(PlatformProblemKinds.StockRejected, PlatformProblemKinds.PriceStockRejected), PlatformCellStates.Rejected), (Is(PlatformProblemKinds.StockDifference), PlatformCellStates.Different), failed)),
            Cell(sent?.Price, (Is(PlatformProblemKinds.PriceRejected, PlatformProblemKinds.PriceStockRejected), PlatformCellStates.Rejected), failed),
            Cell(facts.Delivered.GetValueOrDefault(store.Id), (problem => problem.Code == PlatformProblemCodes.ToCorrect, PlatformCellStates.ToCorrect), (Is(PlatformProblemKinds.InvoiceProblem), PlatformCellStates.Failed))));
    }

    private static string? Newest(IEnumerable<FailureRow> rows) => rows.OrderByDescending(row => row.Last).First().Code;
    private static DateTimeOffset Later(DateTimeOffset at, DateTimeOffset? other) => other > at ? other.Value : at;
}
