using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Jobs.Handlers;

// Reads a production Trendyol store's accounting records (current account statement) and the lines of its cargo
// invoices into the finance tables, read only. A run covers the dates TrendyolFinanceSyncPlan.Range gives, window by
// window (at most 15 days each); a window is written only once all of it was read, in one save that also moves the
// coverage, so a failure never leaves a window half stored and marked done. Long runs continue in slices.
public sealed class TrendyolFinanceSyncJobHandler(AppDbContext db, ITrendyolFinancePort finance, TimeProvider timeProvider, IConfiguration configuration) : IJobHandler
{
    internal const string FailureCode = "TRENDYOL_FINANCE_SYNC_FAILED";
    internal const string RejectedTypesCode = "TRENDYOL_FINANCE_TYPE_REJECTED";
    internal const string PayoutFailureCode = "TRENDYOL_PAYOUT_SYNC_FAILED";
    // A guard against a paging answer that never ends; 200 pages of 500 is far beyond a 15-day window of one store.
    private const int MaximumPages = 200;
    // A read that reaches MaximumPages with pages left fails (ISLEYICI-7, 15 Nov 2026): before, the loop ended quietly and
    // the window was written as read, so the records past the cap were never read.
    internal const string PageCapCode = "TRENDYOL_FINANCE_PAGE_CAP";

    private static AdapterError PageCap(string what) => new(AdapterErrorClass.ContractViolation, PageCapCode,
        $"Trendyol {what} {MaximumPages} sayfayı aştı; kalan kayıtlar okunmadı ve aralık okunmuş sayılmadı.", null, null, null);
    // Ten payouts a page: 400 payouts, years of weekly payouts in several regions.
    private const int MaximumPayoutPages = 40;
    private static readonly TimeSpan StatementFreshFor = TimeSpan.FromMinutes(30);
    // The last page: an empty one, or the one totalPages names. A page that sent no totalPages is unknown (B-2): it
    // is followed while it comes back full, so a full first page is never taken as the last one.
    internal static bool LastPage(int page, int received, int? totalPages, int pageSize) =>
        received == 0 || (totalPages is { } total ? page + 1 >= total : received < pageSize);

    public bool Handles(string jobType) => jobType == MarketplaceJobTypes.TrendyolFinanceSync;

    public async Task<JobOutcome> HandleAsync(JobRequest request, CancellationToken cancellationToken)
    {
        var connection = await db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == request.TenantId && x.Id == request.ConnectionId)
            .Select(x => new { x.PlatformCode, x.Environment })
            .SingleOrDefaultAsync(cancellationToken);
        if (connection is null || !string.Equals(connection.PlatformCode, PlatformCodes.Trendyol, StringComparison.OrdinalIgnoreCase))
            return new(JobExecutionResult.Blocked("TRENDYOL_FINANCE_CONNECTION_INVALID", "Finans okuması yalnız Trendyol bağlantısında çalışır."), new());
        if (!string.Equals(connection.Environment, "PRODUCTION", StringComparison.OrdinalIgnoreCase))
            return new(JobExecutionResult.Blocked("TRENDYOL_FINANCE_PRODUCTION_ONLY", "Finans okuması yalnız canlı (production) Trendyol mağazasında çalışır."), new());

        var state = await db.MarketplaceFinanceSyncStates.SingleOrDefaultAsync(x => x.TenantId == request.TenantId && x.ConnectionId == request.ConnectionId, cancellationToken);
        if (state is null)
        {
            state = new MarketplaceFinanceSyncState { TenantId = request.TenantId, ConnectionId = request.ConnectionId };
            db.MarketplaceFinanceSyncStates.Add(state);
        }
        var now = timeProvider.GetUtcNow().ToUniversalTime();
        var range = TrendyolFinanceSyncPlan.Range(state.CoveredFrom, state.CoveredThrough, state.LastSyncedAt, now,
            Setting("BackfillDays", 90, 1, 365), Setting("OverlapDays", 3, 0, 14));
        // A statement read finished minutes ago is not read again: the payout slices that follow it carry on with the payouts only.
        var fresh = state.LastSyncedAt is { } synced && now - synced < StatementFreshFor && state.CoveredThrough is { } through && through <= synced;
        var windows = range is { } dates && !fresh ? TrendyolFinanceSyncPlan.Windows(dates.Start, dates.End, TrendyolFinanceRequestContract.MaximumWindow) : [];
        var perSlice = Setting("WindowsPerSlice", 2, 1, 10);
        var telemetry = new Counter();
        var rejected = new SortedSet<string>(StringComparer.Ordinal);
        var context = new AdapterContext(request.TenantId, request.ConnectionId, request.CorrelationId, $"trendyol-finance:{request.ConnectionId:N}", now.AddMinutes(10), Operation: IntegrationOperation.Automatic);

        foreach (var window in windows.Take(perSlice))
        {
            var read = await ReadWindowAsync(request, context, window.Start, window.End, telemetry, rejected, cancellationToken);
            if (read.Error is { } error)
            {
                // Nothing of the window was written; only the failure is.
                db.ChangeTracker.Clear();
                await RecordFailureAsync(request, window, error, now, cancellationToken);
                return new(JobExecutionResult.FromAdapterError(error), telemetry.ToTelemetry(failed: 1));
            }
            var last = window == windows[^1];
            await WriteWindowAsync(request, state, window, read, last ? now : null, last ? rejected : null, telemetry, now, cancellationToken);
        }
        if (windows.Count > perSlice)
            return new(JobExecutionResult.Continue("Trendyol finans kayıtları okunuyor; sonraki tarih aralığı birkaç saniye içinde okunacak."), telemetry.ToTelemetry());

        if (windows.Count == 0 && !fresh)
        {
            state.LastSyncedAt = now;
            state.BumpVersion();
        }

        // The statement is current; now the payouts and the records each one paid, without the types refused before.
        var skip = new SortedSet<string>(rejected, StringComparer.Ordinal);
        if (windows.Count == 0) skip.UnionWith((state.RejectedTypes ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        var payouts = await SyncPayoutsAsync(request, context, skip, now, telemetry, cancellationToken);
        if (payouts.Error is { } payoutError)
        {
            await db.SaveChangesAsync(cancellationToken);
            return new(JobExecutionResult.FromAdapterError(payoutError), telemetry.ToTelemetry(failed: 1));
        }
        if (payouts.Continues)
        {
            await db.SaveChangesAsync(cancellationToken);
            return new(JobExecutionResult.Continue("Trendyol ödeme kayıtları okunuyor; sonraki ödeme birkaç saniye içinde okunacak."), telemetry.ToTelemetry());
        }
        await ResolveIssueAsync(request.TenantId, FailureKey(request.ConnectionId), now, cancellationToken);
        // A run that read no statement window knows nothing new about refused types.
        if (windows.Count > 0 && rejected.Count == 0) await ResolveIssueAsync(request.TenantId, RejectedKey(request.ConnectionId), now, cancellationToken);
        else if (windows.Count > 0) await UpsertIssueAsync(request.TenantId, RejectedKey(request.ConnectionId), RejectedTypesCode,
            $"Trendyol şu finans kayıt türlerini kabul etmedi; bu türlerin kayıtları okunamadı: {string.Join(", ", rejected)}.", now, cancellationToken);
        await CheckFeeRegionsAsync(request, now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return new(JobExecutionResult.Success(), telemetry.ToTelemetry());
    }

    internal const string FeeRegionCode = "TRENDYOL_FEE_REGION_UNMATCHED";

    internal static string FeeRegionKey(Guid connectionId) => $"trendyol-fee-region:{connectionId:N}";

    // B14A-11 follow-up (7 Dec 2026): the Hakediş places an Avrupa parcel's platform fee invoice by parcels × the fee per
    // parcel (PayoutBuilder.WithServiceFeeRegions). A changed fee would stop that match without a word, so a night of the
    // last FeeRegionDays whose open fee invoices stand beside Avrupa cargo invoices and none matches opens one issue; it is
    // resolved by the first run that finds no such night.
    private async Task CheckFeeRegionsAsync(JobRequest request, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var nights = await new PayoutsService(db, timeProvider).UnmatchedFeeNightsAsync(request.TenantId, request.ConnectionId, now.AddDays(-Setting("FeeRegionDays", 14, 1, 90)), cancellationToken);
        if (nights.Count == 0)
        {
            await ResolveIssueAsync(request.TenantId, FeeRegionKey(request.ConnectionId), now, cancellationToken);
            return;
        }
        var days = string.Join(", ", nights.Select(day => day.ToString("d MMMM", System.Globalization.CultureInfo.GetCultureInfo("tr-TR"))));
        await UpsertIssueAsync(request.TenantId, FeeRegionKey(request.ConnectionId), FeeRegionCode,
            $"Trendyol'un {days} gecesi kestiği Avrupa kargo faturalarının yanındaki platform hizmet bedeli faturalarından hiçbiri koli sayısı × {ReportCosts.PlatformServiceFeePerOrder.ToString("0.00", System.Globalization.CultureInfo.GetCultureInfo("tr-TR"))} TL tutmadı; bu faturalar Hakediş'te Türkiye-Körfez'de duruyor. Koli başı hizmet bedeli değişmiş olabilir.", now, cancellationToken);
    }

    // Every statement query, one type each: settlements, other financials, the platform service fee among the deduction
    // invoices and the money movements. `skip`: the types Trendyol refused before (a payout read does not ask again).
    private static IEnumerable<(string Source, string Type, string? SubType)> Queries(IReadOnlySet<string>? skip) =>
        TrendyolFinanceCategorizer.SettlementTypes.Select(type => (Source: TrendyolFinanceRequestContract.Settlements, Type: type, SubType: (string?)null))
            .Concat(TrendyolFinanceCategorizer.OtherFinancialTypes.Select(type => (Source: TrendyolFinanceRequestContract.OtherFinancials, Type: type, SubType: (string?)null)))
            // After all deduction invoices: the ones that are the platform service fee.
            .Append((Source: TrendyolFinanceRequestContract.OtherFinancials, Type: TrendyolFinanceCategorizer.DeductionInvoices, SubType: (string?)TrendyolFinanceCategorizer.PlatformServiceFee))
            .Concat(TrendyolFinanceCategorizer.MoneyMovementTypes.Select(type => (Source: MarketplaceFinanceSources.MoneyMovements, Type: type, SubType: (string?)null)))
            .Where(query => skip is null || !skip.Contains(query.SubType is null ? query.Type : $"{query.Type}/{query.SubType}"));

    private sealed record PayoutRead(bool Continues, AdapterError? Error);

    // Reads Trendyol's paid payouts (every page, at most MaximumPayoutPages) and stores them, then the records of the
    // recent payouts not read yet by their id: Trendyol fills the payout id in on a record only after the payout, often
    // after the statement window that read the record was closed. A payout is read a day after it was made (the
    // documentation's advice) and only within the backfill days. Two payouts a slice; the rest continue.
    // Failures that retrying cannot mend (the service refused or does not exist) open an issue and leave the statement
    // run successful; the others are retried.
    private async Task<PayoutRead> SyncPayoutsAsync(JobRequest request, AdapterContext context, IReadOnlySet<string> rejected, DateTimeOffset now, Counter telemetry, CancellationToken cancellationToken)
    {
        var remote = new List<RemotePayoutOrder>();
        for (var page = 0; page < MaximumPayoutPages; page++)
        {
            telemetry.Requests++;
            var result = await finance.GetPayoutOrdersAsync(context, page, cancellationToken);
            if (!result.IsSuccess) return await PayoutFailureAsync(request, result.Error!, now, cancellationToken);
            remote.AddRange(result.Value!.Items);
            if (LastPage(page, result.Value.Items.Count, result.Value.TotalPages, TrendyolFinanceRequestContract.PayoutOrderPageSize)) break;
        }
        var ids = remote.Select(x => x.ExternalId).Distinct(StringComparer.Ordinal).ToList();
        var stored = (await db.MarketplacePayoutOrders
                .Where(x => x.TenantId == request.TenantId && x.ConnectionId == request.ConnectionId && ids.Contains(x.ExternalId))
                .ToListAsync(cancellationToken))
            .ToDictionary(x => x.ExternalId, StringComparer.Ordinal);
        foreach (var item in remote.DistinctBy(x => x.ExternalId))
        {
            if (!stored.TryGetValue(item.ExternalId, out var row))
            {
                row = new MarketplacePayoutOrder
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = request.TenantId,
                    ConnectionId = request.ConnectionId,
                    PlatformCode = PlatformCodes.Trendyol,
                    ExternalId = Short(item.ExternalId, 64)!,
                    RawJson = item.RawJson,
                    FirstSeenAt = now,
                    UpdatedAt = now
                };
                db.MarketplacePayoutOrders.Add(row);
                stored[item.ExternalId] = row;
            }
            else if (row.RawJson == item.RawJson) continue;
            row.Status = Short(item.Status, 32);
            row.PaymentType = Short(item.PaymentType, 32);
            row.Amount = item.Amount;
            row.PayoutDate = item.PayoutDate?.ToUniversalTime();
            row.RegionCode = Short(item.RegionCode, 16);
            row.RegionName = Short(item.RegionName, 64);
            row.RawJson = item.RawJson;
            row.UpdatedAt = now;
        }
        await db.SaveChangesAsync(cancellationToken);

        var readyBefore = now.AddDays(-1);
        var since = now.AddDays(-Setting("BackfillDays", 90, 1, 365));
        // B-9 (25 Nov 2026): a payout whose records failed for a reason of its own (the payout was not found or its query
        // refused, its answer broke the contract or ran past the page cap) is held back for PayoutRetryHours behind its open issue, so the payouts after it are still read; before,
        // the newest payout failed first on every run and the older ones were never reached.
        var lineIssues = await new IssueRecorder(db).ByPrefixAsync(request.TenantId, PayoutLinesFailureCode, PayoutLinesKeyPrefix(request.ConnectionId), cancellationToken);
        await MarkPayoutsOutOfWindowAsync(request, lineIssues, since, cancellationToken);
        var retryAfter = now.AddHours(-Setting("PayoutRetryHours", 24, 1, 168));
        var pending = (await db.MarketplacePayoutOrders
            .Where(x => x.TenantId == request.TenantId && x.ConnectionId == request.ConnectionId && x.LinesReadAt == null
                && x.PayoutDate != null && x.PayoutDate <= readyBefore && x.PayoutDate >= since)
            .OrderByDescending(x => x.PayoutDate)
            .ToListAsync(cancellationToken))
            .Where(x => !(lineIssues.TryGetValue(PayoutLinesKey(request.ConnectionId, x.ExternalId), out var issue)
                && issue.Status == IssueStatus.Open && issue.LastSeenAt > retryAfter))
            .ToList();
        var perSlice = Setting("PayoutsPerSlice", 2, 1, 10);
        foreach (var payout in pending.Take(perSlice))
        {
            var heldBack = false;
            var records = new List<RemoteStatementRecord>();
            var skipped = new List<RemoteSkippedFinanceRecord>();
            // Not the service-fee filter: asked by payout id, Trendyol ignores transactionSubType and answers every deduction
            // invoice of the payout (4 Nov 2026: 95 cargo invoices came back marked as platform service fees).
            foreach (var query in Queries(rejected).Where(query => query.SubType is null))
            {
                var pagesEnded = false;
                for (var page = 0; page < MaximumPages; page++)
                {
                    telemetry.Requests++;
                    var result = await finance.GetPayoutRecordsAsync(context, query.Source, query.Type, query.SubType, payout.ExternalId, page, cancellationToken);
                    if (!result.IsSuccess)
                    {
                        // B14A-12 (7 Dec 2026): as in the window read, a first-page 400 says "no records of this type" only for
                        // a type the connection has no record of; for a type read before it is this payout's failure, held
                        // back below. Before, the payout was written as read without that type's records, which then never
                        // got the payout's id and turned overdue.
                        if (page == 0 && result.Error!.Class == AdapterErrorClass.Validation && result.Error.HttpStatus == 400
                            && !await HasRecordsOfTypeAsync(request, query.Type, cancellationToken)) { pagesEnded = true; break; }
                        if (OfThePayout(result.Error!))
                        {
                            await HoldBackPayoutAsync(request, payout.ExternalId, result.Error!, now, cancellationToken);
                            heldBack = true;
                            break;
                        }
                        db.ChangeTracker.Clear();
                        return await PayoutFailureAsync(request, result.Error!, now, cancellationToken);
                    }
                    var value = result.Value!;
                    records.AddRange(query.Source == MarketplaceFinanceSources.MoneyMovements ? value.Items.Select(x => x with { Source = query.Source }) : value.Items);
                    skipped.AddRange(value.Skipped);
                    telemetry.Received += value.Items.Count + value.Skipped.Count;
                    if (LastPage(page, value.Items.Count + value.Skipped.Count, value.TotalPages, TrendyolFinanceRequestContract.PageSize)) { pagesEnded = true; break; }
                }
                if (heldBack) break;
                // The payout is not marked read with records left unread: one that runs past the page cap is held back
                // like a payout Trendyol does not know (closure audit, 26 Nov 2026), so the older payouts are still read.
                if (!pagesEnded)
                {
                    await HoldBackPayoutAsync(request, payout.ExternalId, new(AdapterErrorClass.ContractViolation, PageCapCode,
                        $"kayıtlar {MaximumPages} sayfayı aştı, hiçbiri kaydedilmedi", null, null, null), now, cancellationToken);
                    heldBack = true;
                    break;
                }
            }
            // Nothing of a held-back payout is stored; its issue is saved and the next payout is read.
            if (heldBack)
            {
                await db.SaveChangesAsync(cancellationToken);
                continue;
            }
            await ResolveIssueAsync(request.TenantId, PayoutLinesKey(request.ConnectionId, payout.ExternalId), now, cancellationToken);
            var collected = TrendyolFinanceSyncPlan.Collect(records);
            await FinanceRecordIssues.RecordAsync(db, request.TenantId, request.ConnectionId, "Trendyol", skipped, records.Select(x => x.ExternalId), now, cancellationToken);
            var keys = collected.Keys.Select(x => x.ExternalId).Distinct(StringComparer.Ordinal).ToList();
            var rows = new Dictionary<(string Source, string ExternalId), MarketplaceFinanceTransaction>();
            foreach (var chunk in keys.Chunk(1000))
                foreach (var row in await db.MarketplaceFinanceTransactions
                             .Where(x => x.TenantId == request.TenantId && x.ConnectionId == request.ConnectionId && chunk.Contains(x.ExternalId))
                             .ToListAsync(cancellationToken))
                    rows[(row.Source, row.ExternalId)] = row;
            var (added, updated) = TrendyolFinanceSyncPlan.Merge(rows, collected.Values, request.TenantId, request.ConnectionId, now);
            db.MarketplaceFinanceTransactions.AddRange(added);
            payout.LinesReadAt = now;
            payout.UpdatedAt = now;
            // One save per payout: its records and its read mark together.
            await db.SaveChangesAsync(cancellationToken);
            telemetry.Inserted += added.Count;
            telemetry.Updated += updated;
        }
        await ResolveIssueAsync(request.TenantId, PayoutFailureKey(request.ConnectionId), now, cancellationToken);
        return new(pending.Count > perSlice, null);
    }

    private async Task<PayoutRead> PayoutFailureAsync(JobRequest request, AdapterError error, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await UpsertIssueAsync(request.TenantId, PayoutFailureKey(request.ConnectionId), PayoutFailureCode,
            $"Trendyol ödeme kayıtları okunamadı ({error.Code}: {error.SafeMessage}); cari hesap kayıtları okundu, ödemeler sonraki çalışmada yeniden denenecek.", now, cancellationToken);
        var lasting = error.Class is AdapterErrorClass.Validation or AdapterErrorClass.NotFound or AdapterErrorClass.NotSupported or AdapterErrorClass.Authentication;
        return new(false, lasting ? null : error);
    }

    // A failure of one payout's own query: the payout is unknown to Trendyol, its query is refused, or its answer breaks the
    // contract (closure audit, 26 Nov 2026: before, such a payout failed first on every run and blocked the older ones). A
    // sign-in, rate limit, service or network failure is the connection's and stops the payout reads as before.
    internal static bool OfThePayout(AdapterError error) => error.Class is AdapterErrorClass.NotFound or AdapterErrorClass.Validation or AdapterErrorClass.ContractViolation;

    private Task HoldBackPayoutAsync(JobRequest request, string payoutId, AdapterError error, DateTimeOffset now, CancellationToken cancellationToken) =>
        UpsertIssueAsync(request.TenantId, PayoutLinesKey(request.ConnectionId, payoutId), PayoutLinesFailureCode,
            $"Trendyol {payoutId} numaralı ödemenin kayıtları okunamadı ({error.Code}: {error.SafeMessage}); diğer ödemeler okunmaya devam ediyor, bu ödeme bir gün sonra yeniden denenecek.", now, cancellationToken);

    internal static string PayoutOutOfWindowSummary(string payoutId) =>
        $"Trendyol {payoutId} numaralı ödemenin kayıtları okunamadı ve ödeme okuma aralığının dışına çıktı; artık yeniden denenmiyor. Bu ödemenin kayıtlarını Trendyol panelinden kontrol edin.";

    // Review of 25 Nov 2026: a held-back payout that has left the read window (older than the backfill days) is never
    // tried again, so its issue stops promising a retry: it stays open (the owner must see it) and says to check the
    // payout in Trendyol's panel. Only the text changes; the issue is resolved only if the payout is ever read.
    private async Task MarkPayoutsOutOfWindowAsync(JobRequest request, IReadOnlyDictionary<string, OperationalIssue> lineIssues, DateTimeOffset since, CancellationToken cancellationToken)
    {
        var prefix = PayoutLinesKeyPrefix(request.ConnectionId);
        var open = lineIssues.Values.Where(issue => issue.Status == IssueStatus.Open && issue.DedupeKey.StartsWith(prefix, StringComparison.Ordinal))
            .ToDictionary(issue => issue.DedupeKey[prefix.Length..], StringComparer.Ordinal);
        if (open.Count == 0) return;
        var ids = open.Keys.ToList();
        var gone = await db.MarketplacePayoutOrders.AsNoTracking()
            .Where(x => x.TenantId == request.TenantId && x.ConnectionId == request.ConnectionId && ids.Contains(x.ExternalId)
                && x.LinesReadAt == null && x.PayoutDate != null && x.PayoutDate < since)
            .Select(x => x.ExternalId)
            .ToListAsync(cancellationToken);
        var changed = false;
        foreach (var payoutId in gone)
        {
            var summary = PayoutOutOfWindowSummary(payoutId);
            if (open[payoutId].Summary == summary) continue;
            open[payoutId].Summary = summary;
            changed = true;
        }
        if (changed) await db.SaveChangesAsync(cancellationToken);
    }

    private sealed record WindowRead(List<RemoteStatementRecord> Records, Dictionary<string, List<RemoteCargoInvoiceItem>> CargoItems, AdapterError? Error)
    {
        // The records the pages sent without an id, a main amount or a date: not stored, named in issues.
        public List<RemoteSkippedFinanceRecord> Skipped { get; init; } = [];
        // The cargo invoices whose lines could not be read (each waits behind its own issue), and the ones that had waited and answered.
        public Dictionary<string, AdapterError> HeldCargo { get; init; } = [];
        public List<string> AnsweredCargo { get; init; } = [];
    }

    // A failure of one cargo invoice's own lines: its answer breaks the contract (no list and no count) or never ends. It
    // says nothing about the store's other records, so the window is still written and the invoice alone waits.
    internal static bool OfTheCargoInvoice(AdapterError error) => error.Class is AdapterErrorClass.ContractViolation;

    private Task<bool> HasRecordsOfTypeAsync(JobRequest request, string type, CancellationToken cancellationToken) =>
        db.MarketplaceFinanceTransactions.AsNoTracking()
            .AnyAsync(x => x.TenantId == request.TenantId && x.ConnectionId == request.ConnectionId && x.PlatformCode == PlatformCodes.Trendyol && x.RequestedType == type, cancellationToken);

    private async Task<WindowRead> ReadWindowAsync(JobRequest request, AdapterContext context, DateTimeOffset start, DateTimeOffset end, Counter telemetry,
        SortedSet<string> rejected, CancellationToken cancellationToken)
    {
        var skipped = new List<RemoteSkippedFinanceRecord>();
        var records = new List<RemoteStatementRecord>();
        var cargo = new Dictionary<string, List<RemoteCargoInvoiceItem>>(StringComparer.Ordinal);
        foreach (var query in Queries(null))
        {
            var pagesEnded = false;
            for (var page = 0; page < MaximumPages; page++)
            {
                telemetry.Requests++;
                var result = query.Source == TrendyolFinanceRequestContract.Settlements
                    ? await finance.GetSettlementsAsync(context, query.Type, start, end, page, cancellationToken)
                    : await finance.GetOtherFinancialsAsync(context, query.Type, query.SubType, start, end, page, cancellationToken);
                if (!result.IsSuccess)
                {
                    // A type (or the service-fee filter) Trendyol does not take is skipped and reported; it cannot get
                    // better by retrying. Any other failure leaves the whole window unread.
                    // A type the connection already has records of was taken before: its 400 is this window's failure,
                    // not a refusal of the type (before 6 Nov 2026 the window was written as read without that type,
                    // and the next run started three days before its end, so the type's records there were never read).
                    if (page == 0 && result.Error!.Class == AdapterErrorClass.Validation && result.Error.HttpStatus == 400
                        && !(query.SubType is null && await HasRecordsOfTypeAsync(request, query.Type, cancellationToken)))
                    {
                        rejected.Add(query.SubType is null ? query.Type : $"{query.Type}/{query.SubType}");
                        pagesEnded = true;
                        break;
                    }
                    return new(records, cargo, result.Error);
                }
                var value = result.Value!;
                records.AddRange(query.Source == MarketplaceFinanceSources.MoneyMovements ? value.Items.Select(x => x with { Source = query.Source }) : value.Items);
                skipped.AddRange(value.Skipped);
                telemetry.Received += value.Items.Count + value.Skipped.Count;
                if (LastPage(page, value.Items.Count + value.Skipped.Count, value.TotalPages, TrendyolFinanceRequestContract.PageSize)) { pagesEnded = true; break; }
            }
            if (!pagesEnded) return new(records, cargo, PageCap("cari hesap kayıtları"));
        }

        // The lines of the cargo invoices not read before (an invoice's lines do not change once issued).
        var serials = records
            .Where(x => TrendyolFinanceCategorizer.IsCargoInvoice(x.Source, x.RequestedType, TrendyolFinanceCategorizer.Categorize(x.Source, x.RequestedType, x.TransactionSubType, x.TransactionType, x.Description)))
            .Select(x => x.ExternalId).Distinct(StringComparer.Ordinal).ToList();
        // An invoice held back before is asked again once PayoutRetryHours passed, also when its record has left the dates read.
        var lineIssues = (await new IssueRecorder(db).ByPrefixAsync(request.TenantId, CargoLinesFailureCode, CargoLinesKeyPrefix(request.ConnectionId), cancellationToken))
            .Values.Where(issue => issue.Status == IssueStatus.Open)
            .ToDictionary(issue => issue.DedupeKey[CargoLinesKeyPrefix(request.ConnectionId).Length..], StringComparer.Ordinal);
        var retryAfter = timeProvider.GetUtcNow().AddHours(-Setting("PayoutRetryHours", 24, 1, 168));
        serials = serials.Union(lineIssues.Keys, StringComparer.Ordinal)
            .Where(serial => !(lineIssues.TryGetValue(serial, out var issue) && issue.LastSeenAt > retryAfter)).ToList();
        var held = new Dictionary<string, AdapterError>(StringComparer.Ordinal);
        if (serials.Count > 0)
        {
            var known = await db.MarketplaceCargoInvoiceItems.AsNoTracking()
                .Where(x => x.TenantId == request.TenantId && x.ConnectionId == request.ConnectionId && serials.Contains(x.InvoiceSerialNumber))
                .Select(x => x.InvoiceSerialNumber).Distinct().ToListAsync(cancellationToken);
            foreach (var serial in serials.Except(known, StringComparer.Ordinal))
            {
                var items = new List<RemoteCargoInvoiceItem>();
                var pagesEnded = false;
                AdapterError? failure = null;
                for (var page = 0; page < MaximumPages; page++)
                {
                    telemetry.Requests++;
                    var result = await finance.GetCargoInvoiceItemsAsync(context, serial, page, cancellationToken);
                    if (!result.IsSuccess)
                    {
                        // No lines for this serial: the invoice stays a store-level cost by its date.
                        if (result.Error!.Class == AdapterErrorClass.NotFound) { pagesEnded = true; break; }
                        if (!OfTheCargoInvoice(result.Error)) return new(records, cargo, result.Error);
                        failure = result.Error;
                        break;
                    }
                    items.AddRange(result.Value!.Items);
                    if (LastPage(page, result.Value.Items.Count, result.Value.TotalPages, TrendyolFinanceRequestContract.PageSize)) { pagesEnded = true; break; }
                }
                if (!pagesEnded)
                {
                    held[serial] = failure ?? PageCap("kargo faturası satırları");
                    continue;
                }
                cargo[serial] = items;
            }
        }
        return new(records, cargo, null) { Skipped = skipped, HeldCargo = held, AnsweredCargo = [.. cargo.Keys.Where(lineIssues.ContainsKey)] };
    }

    private async Task WriteWindowAsync(JobRequest request, MarketplaceFinanceSyncState state, (DateTimeOffset Start, DateTimeOffset End) window, WindowRead read,
        DateTimeOffset? finishedAt, SortedSet<string>? rejected, Counter telemetry, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var collected = TrendyolFinanceSyncPlan.Collect(read.Records);
        var ids = collected.Keys.Select(x => x.ExternalId).Distinct(StringComparer.Ordinal).ToList();
        var stored = new Dictionary<(string Source, string ExternalId), MarketplaceFinanceTransaction>();
        foreach (var chunk in ids.Chunk(1000))
            foreach (var row in await db.MarketplaceFinanceTransactions
                         .Where(x => x.TenantId == request.TenantId && x.ConnectionId == request.ConnectionId && chunk.Contains(x.ExternalId))
                         .ToListAsync(cancellationToken))
                stored[(row.Source, row.ExternalId)] = row;
        var (added, updated) = TrendyolFinanceSyncPlan.Merge(stored, collected.Values, request.TenantId, request.ConnectionId, now, request.Reads);
        db.MarketplaceFinanceTransactions.AddRange(added);
        await FinanceRecordIssues.RecordAsync(db, request.TenantId, request.ConnectionId, "Trendyol", read.Skipped, read.Records.Select(x => x.ExternalId), now, cancellationToken);

        foreach (var (serial, error) in read.HeldCargo)
            await UpsertIssueAsync(request.TenantId, CargoLinesKey(request.ConnectionId, serial), CargoLinesFailureCode,
                $"Trendyol {serial} numaralı kargo faturasının satırları okunamadı ({error.Code}: {error.SafeMessage}); diğer finans kayıtları okunmaya devam ediyor, bu fatura bir gün sonra yeniden denenecek.", now, cancellationToken);
        foreach (var serial in read.AnsweredCargo)
            await ResolveIssueAsync(request.TenantId, CargoLinesKey(request.ConnectionId, serial), now, cancellationToken);
        if (read.CargoItems.Count > 0)
        {
            var serials = read.CargoItems.Keys.ToList();
            db.MarketplaceCargoInvoiceItems.RemoveRange(await db.MarketplaceCargoInvoiceItems
                .Where(x => x.TenantId == request.TenantId && x.ConnectionId == request.ConnectionId && serials.Contains(x.InvoiceSerialNumber))
                .ToListAsync(cancellationToken));
            // A cargo invoice's lines are read again whole each time; the job detail names the invoice and its line count.
            foreach (var (serial, items) in read.CargoItems)
                request.Reads?.Add("FINANCE", new JobReadRecord(serial, $"{items.Count} kargo kalemi", "Kargo Faturası", JobReadOutcomes.Updated));
            foreach (var (serial, items) in read.CargoItems)
                db.MarketplaceCargoInvoiceItems.AddRange(items.Select((item, index) => new MarketplaceCargoInvoiceItem
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = request.TenantId,
                    ConnectionId = request.ConnectionId,
                    InvoiceSerialNumber = serial,
                    LineNo = index,
                    ShipmentPackageType = Short(item.ShipmentPackageType, 120),
                    ParcelUniqueId = Short(item.ParcelUniqueId, 64),
                    OrderNumber = Short(item.OrderNumber, 128),
                    Amount = item.Amount,
                    Desi = item.Desi,
                    RawJson = item.RawJson,
                    FetchedAt = now
                }));
        }

        state.CoveredFrom = state.CoveredFrom is { } from && from < window.Start ? from : window.Start;
        state.CoveredThrough = state.CoveredThrough is { } through && through > window.End ? through : window.End;
        if (finishedAt is { } finished)
        {
            state.LastSyncedAt = finished;
            state.RejectedTypes = rejected is { Count: > 0 } ? Short(string.Join(",", rejected), 1000) : null;
            state.LastError = null;
            state.LastErrorAt = null;
        }
        state.BumpVersion();
        // One save: the records, the cargo lines and the coverage are stored together or not at all.
        await db.SaveChangesAsync(cancellationToken);
        telemetry.Inserted += added.Count;
        telemetry.Updated += updated;
    }

    private async Task RecordFailureAsync(JobRequest request, (DateTimeOffset Start, DateTimeOffset End) window, AdapterError error, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var state = await db.MarketplaceFinanceSyncStates.SingleOrDefaultAsync(x => x.TenantId == request.TenantId && x.ConnectionId == request.ConnectionId, cancellationToken);
        if (state is null)
        {
            state = new MarketplaceFinanceSyncState { TenantId = request.TenantId, ConnectionId = request.ConnectionId };
            db.MarketplaceFinanceSyncStates.Add(state);
        }
        var summary = $"Trendyol finans kayıtları {window.Start:yyyy-MM-dd}–{window.End:yyyy-MM-dd} aralığı için okunamadı ({error.Code}: {error.SafeMessage}); bu aralık kaydedilmedi, sonraki çalışmada yeniden denenecek.";
        state.LastError = Short(summary, 1024);
        state.LastErrorAt = now;
        state.BumpVersion();
        await UpsertIssueAsync(request.TenantId, FailureKey(request.ConnectionId), FailureCode, summary, now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
    }

    internal static string FailureKey(Guid connectionId) => $"trendyol-finance:{connectionId:N}";
    internal static string RejectedKey(Guid connectionId) => $"trendyol-finance-types:{connectionId:N}";
    internal static string PayoutFailureKey(Guid connectionId) => $"trendyol-payouts:{connectionId:N}";
    internal const string PayoutLinesFailureCode = "TRENDYOL_PAYOUT_LINES_FAILED";
    internal static string PayoutLinesKeyPrefix(Guid connectionId) => $"trendyol-payout-lines:{connectionId:N}:";
    internal static string PayoutLinesKey(Guid connectionId, string payoutId) => PayoutLinesKeyPrefix(connectionId) + payoutId;
    internal const string CargoLinesFailureCode = "TRENDYOL_CARGO_INVOICE_LINES_FAILED";
    internal static string CargoLinesKeyPrefix(Guid connectionId) => $"trendyol-cargo-invoice-lines:{connectionId:N}:";
    internal static string CargoLinesKey(Guid connectionId, string serial) => CargoLinesKeyPrefix(connectionId) + serial;

    // ISLEYICI-12 point 5: issues go through the shared IssueRecorder; this handler's summaries are cut to 1,000
    // characters and a resolve stamps ResolvedAt and LastSeenAt, as before.
    private Task UpsertIssueAsync(Guid tenantId, string key, string code, string summary, DateTimeOffset now, CancellationToken cancellationToken) =>
        new IssueRecorder(db).RecordAsync(tenantId, key, code, Short(summary, 1000)!, now, cancellationToken);

    private Task ResolveIssueAsync(Guid tenantId, string key, DateTimeOffset now, CancellationToken cancellationToken) =>
        new IssueRecorder(db).ResolveAsync(tenantId, key, now, cancellationToken, IssueResolveStamps.ResolvedAt | IssueResolveStamps.LastSeenAt);

    private int Setting(string name, int fallback, int minimum, int maximum) =>
        Math.Clamp(configuration.GetValue($"MarketplaceSync:TrendyolFinance:{name}", fallback), minimum, maximum);

    private static string? Short(string? value, int length) => TextValues.Truncate(value, length);

    private sealed class Counter
    {
        public int Requests;
        public int Received;
        public int Inserted;
        public int Updated;

        public JobTelemetry ToTelemetry(int failed = 0) => new(Requests, Received, Inserted, Updated, Inserted + Updated, failed);
    }
}
