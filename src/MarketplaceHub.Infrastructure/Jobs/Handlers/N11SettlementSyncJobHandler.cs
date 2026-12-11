using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Jobs.Handlers;

// Reads a production n11 store's settlements (hakediş) into the finance table, read only: the settlement days of the
// last LookbackDays and the coming AheadDays, then each day's order item lines. A day is read again while it is recent
// (its lines and status still change) or until it was read once; DaysPerRun older days a slice, the rest continue
// (PlanDays). Days older than LookbackDays are read once, back to the store's oldest order (BackfillAsync).
public sealed class N11SettlementSyncJobHandler(AppDbContext db, IN11SettlementPort settlements, TimeProvider timeProvider, IConfiguration configuration) : IJobHandler
{
    internal const string Source = "N11_SETTLEMENT";
    internal const string RequestedType = "SettlementDetail";
    internal const string FailureCode = "N11_SETTLEMENT_SYNC_FAILED";
    // The cursor of the one-off read of older settlement days (BackfillAsync).
    internal const string BackfillResource = "N11_SETTLEMENT_BACKFILL";
    // A guard against a paging answer that never ends.
    internal const int MaximumPages = 100;
    // ISLEYICI-7 (16 Nov 2026): a list or a day that reaches MaximumPages with pages left fails with its own code; before,
    // the loop ended quietly, the day was stored as read and the backfill cursor moved past the days not listed.
    internal const string PageCapCode = "N11_SETTLEMENT_PAGE_CAP";

    private static AdapterError PageCap(string what) => new(AdapterErrorClass.ContractViolation, PageCapCode,
        $"N11 {what} {MaximumPages} sayfayı aştı; kalan kayıtlar okunmadı ve aralık okunmuş sayılmadı.", null, null, null);

    public bool Handles(string jobType) => jobType == MarketplaceJobTypes.N11SettlementSync;

    public async Task<JobOutcome> HandleAsync(JobRequest request, CancellationToken cancellationToken)
    {
        var connection = await db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == request.TenantId && x.Id == request.ConnectionId)
            .Select(x => new { x.PlatformCode, x.Environment })
            .SingleOrDefaultAsync(cancellationToken);
        if (connection is null || !string.Equals(connection.PlatformCode, PlatformCodes.N11, StringComparison.OrdinalIgnoreCase))
            return new(JobExecutionResult.Blocked("N11_SETTLEMENT_CONNECTION_INVALID", "Hakediş okuması yalnız N11 bağlantısında çalışır."), new());
        if (!string.Equals(connection.Environment, "PRODUCTION", StringComparison.OrdinalIgnoreCase))
            return new(JobExecutionResult.Blocked("N11_SETTLEMENT_PRODUCTION_ONLY", "Hakediş okuması yalnız canlı (production) N11 mağazasında çalışır."), new());

        var now = timeProvider.GetUtcNow().ToUniversalTime();
        var today = PayoutBuilder.Day(now);
        var context = new AdapterContext(request.TenantId, request.ConnectionId, request.CorrelationId, $"n11-settlement:{request.ConnectionId:N}", now.AddMinutes(10), Operation: IntegrationOperation.Automatic);
        var tally = new Tally();
        var lookback = today.AddDays(-Setting("LookbackDays", 45, 1, 180));

        var days = await ListDaysAsync(context, lookback, today.AddDays(Setting("AheadDays", 30, 0, 90)), tally, cancellationToken);
        if (days.Error is not null) return await FailAsync(request, days.Error, now, tally.Telemetry(1), cancellationToken);

        // The days read before, by the day their lines are due; a recent one is read again.
        var statuses = await ReadDaysAsync(request, cancellationToken);
        var read = statuses.Keys.ToHashSet(StringComparer.Ordinal);
        var recent = today.AddDays(-Setting("RereadDays", 7, 0, 30));
        var plan = PlanDays(days.Days, read, recent, Setting("DaysPerRun", 10, 1, 60), statuses);
        var olderStored = 0;
        foreach (var day in plan.Recent.Concat(plan.Older))
        {
            var stored = await ReadDayAsync(request, context, day, days.Days.FirstOrDefault(x => x.SettlementDate == day)?.Status, now, tally, cancellationToken);
            if (stored.Error is not null) return await FailAsync(request, stored.Error, now, tally.Telemetry(1), cancellationToken);
            // Only an unread older day carries the run on (a day read again for its remittance or status never does).
            if (plan.Older.Contains(day) && stored.Lines > 0) olderStored++;
        }
        // Only unread older days carry a run on, and only while a slice stores one of them: a day that answers without
        // lines stays unread, and continuing on it would read the same days forever.
        if (plan.MoreOlder && olderStored > 0)
            return new(JobExecutionResult.Continue("N11 hakediş günleri okunuyor; sonraki günler birkaç saniye içinde okunacak."), tally.Telemetry(0));
        if (await BackfillAsync(request, context, lookback, read, now, tally, cancellationToken))
            return new(JobExecutionResult.Continue("N11 geçmiş hakediş günleri okunuyor; sonraki dilim birkaç saniye içinde okunacak."), tally.Telemetry(0));
        await ResolveIssueAsync(request.TenantId, FailureKey(request.ConnectionId), now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return new(JobExecutionResult.Success(), tally.Telemetry(0));
    }

    // The one-off read of the settlement days older than the regular list (a new store's history, or what a reset
    // deleted: 15 Nov 2026 the August orders' September settlements never came back), back to the store's oldest order,
    // since a settlement day always comes after its order. BackfillDays a slice, newest first. The oldest day reached is
    // kept in a cursor of its own (sync_cursors, BackfillResource), not told by the stored lines; both resets delete the
    // cursor with the lines, so the history is read again. A failure here never fails the run: the regular read stands,
    // the cursor names the error (three in a row raise the failing-read notice) and the slice is tried again next run.
    // Returns whether older days are left for another slice.
    private async Task<bool> BackfillAsync(JobRequest request, AdapterContext context, DateOnly lookback, IReadOnlySet<string> read, DateTimeOffset now, Tally tally, CancellationToken cancellationToken)
    {
        var oldestOrder = await db.Orders.AsNoTracking()
            .Where(x => x.TenantId == request.TenantId && x.ConnectionId == request.ConnectionId)
            .MinAsync(x => (DateTimeOffset?)x.OrderedAt, cancellationToken);
        var cursor = await BackfillCursorAsync(request, cancellationToken);
        // A pause longer than LookbackDays (a passive connection): the days settled meanwhile lie between the regular
        // list and the oldest day the history read reached, so neither read lists them. The history read walks down from
        // the regular list again (days already read are skipped; listing costs one call per window), once per gap.
        if (cursor is not null && RewalkAfterGap(await HepsiburadaFinanceSyncJobHandler.LastFinanceSuccessAsync(db, request.TenantId, request.ConnectionId, cancellationToken), lookback, cursor.LastSuccessAt))
        {
            SyncCursorWrites.SetWatermark(cursor, null);
            cursor.BumpVersion();
        }
        var reached = cursor?.LastModifiedWatermark is { } watermark ? PayoutBuilder.Day(watermark) : (DateOnly?)null;
        if (NextBackfillWindow(reached, lookback, oldestOrder is { } oldest ? PayoutBuilder.Day(oldest) : null, Setting("BackfillDays", 45, 1, 75)) is not { } window)
            return false;

        var days = await ListDaysAsync(context, window.Start, window.End, tally, cancellationToken);
        var error = days.Error;
        if (error is null)
        {
            var listed = days.Days.Where(x => x.SettlementDate is { } day && day >= window.Start && day <= window.End)
                .GroupBy(x => x.SettlementDate!.Value).OrderByDescending(x => x.Key);
            foreach (var day in listed)
            {
                if (read.Contains(Key(day.Key))) continue;
                var stored = await ReadDayAsync(request, context, day.Key, day.First().Status, now, tally, cancellationToken);
                if (stored.Error is null) continue;
                error = stored.Error;
                break;
            }
        }
        // The days stored before a failure stay; the window is read again next run, its stored days skipped.
        if (error is not null) db.ChangeTracker.Clear();
        cursor = await BackfillCursorAsync(request, cancellationToken)
            ?? db.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = request.TenantId, ConnectionId = request.ConnectionId, ResourceType = BackfillResource, Version = 1 }).Entity;
        cursor.LastAttemptAt = now;
        if (error is not null)
        {
            cursor.LastError = Short($"{error.Code}: {error.SafeMessage}", 1000);
            cursor.LastErrorAt = now;
            cursor.ConsecutiveFailureCount++;
            await db.SaveChangesAsync(cancellationToken);
            return false;
        }
        SyncCursorWrites.SetWatermark(cursor, PayoutBuilder.DayStart(window.Start).ToUniversalTime());
        SyncCursorWrites.MarkSuccess(cursor, now);
        cursor.LastSliceAt = now;
        cursor.LastError = null;
        cursor.LastErrorAt = null;
        cursor.ConsecutiveFailureCount = 0;
        cursor.LastRequestCount = tally.Requests;
        cursor.LastReceivedCount = tally.Received;
        await db.SaveChangesAsync(cancellationToken);
        return !window.Last;
    }

    private Task<SyncCursor?> BackfillCursorAsync(JobRequest request, CancellationToken cancellationToken) =>
        db.SyncCursors.SingleOrDefaultAsync(x => x.TenantId == request.TenantId && x.ConnectionId == request.ConnectionId && x.ResourceType == BackfillResource, cancellationToken);

    // The last completed settlement read is older than the regular list's first day, and the history read has not run
    // since (a slice of it sets its own LastSuccessAt, so a re-walk under way is never restarted).
    internal static bool RewalkAfterGap(DateTimeOffset? lastFinanceSuccess, DateOnly lookback, DateTimeOffset? backfillLastSuccess) =>
        lastFinanceSuccess is { } last && PayoutBuilder.Day(last) < lookback && (backfillLastSuccess is null || backfillLastSuccess <= last);

    internal sealed record BackfillWindow(DateOnly Start, DateOnly End, bool Last);

    // The next slice of older settlement days: the windowDays before the oldest day reached (at first the regular list's
    // first day), not before the store's oldest order. Null when nothing older is left. windowDays stays within the
    // 75-day range the regular list (45 back + 30 ahead) has asked n11 for since 4 Nov 2026 without a refusal; n11's
    // SettlementService.wsdl names no longest range.
    internal static BackfillWindow? NextBackfillWindow(DateOnly? reached, DateOnly lookback, DateOnly? oldestOrder, int windowDays)
    {
        if (oldestOrder is not { } oldest) return null;
        var end = (reached ?? lookback).AddDays(-1);
        if (end < oldest) return null;
        var start = end.AddDays(-(Math.Max(1, windowDays) - 1));
        return start <= oldest ? new(oldest, end, true) : new(start, end, false);
    }

    private async Task<(List<RemoteSettlementDay> Days, AdapterError? Error)> ListDaysAsync(AdapterContext context, DateOnly start, DateOnly end, Tally tally, CancellationToken cancellationToken)
    {
        var days = new List<RemoteSettlementDay>();
        for (var page = 0; page < MaximumPages; page++)
        {
            tally.Requests++;
            var listed = await settlements.GetSettlementDaysAsync(context, start, end, page, cancellationToken);
            if (!listed.IsSuccess) return (days, listed.Error!);
            days.AddRange(listed.Value!.Items);
            if (listed.Value.Items.Count == 0 || page + 1 >= listed.Value.PageCount) return (days, null);
        }
        return (days, PageCap("hakediş günleri"));
    }

    // The days read before (by the key after the last ':' of their lines' ids) with the status their lines were stored with.
    private async Task<Dictionary<string, string?>> ReadDaysAsync(JobRequest request, CancellationToken cancellationToken) =>
        (await db.MarketplaceFinanceTransactions.AsNoTracking()
            .Where(x => x.TenantId == request.TenantId && x.ConnectionId == request.ConnectionId && x.Source == Source)
            .Select(x => new { x.ExternalId, x.TransactionType })
            .ToListAsync(cancellationToken))
        .GroupBy(x => x.ExternalId[(x.ExternalId.LastIndexOf(':') + 1)..], StringComparer.Ordinal)
        .ToDictionary(group => group.Key, group => group.Select(x => x.TransactionType).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)), StringComparer.Ordinal);

    // Reads one settlement day's lines and stores them in one save. Lines: how many lines n11 gave for the day.
    private async Task<(int Lines, AdapterError? Error)> ReadDayAsync(JobRequest request, AdapterContext context, DateOnly day, string? status, DateTimeOffset now, Tally tally, CancellationToken cancellationToken)
    {
        var lines = new List<RemoteSettlementItem>();
        var skipped = new List<RemoteSkippedFinanceRecord>();
        var pagesEnded = false;
        for (var page = 0; page < MaximumPages; page++)
        {
            tally.Requests++;
            var detail = await settlements.GetSettlementItemsAsync(context, day, page, cancellationToken);
            if (!detail.IsSuccess) return (0, detail.Error!);
            lines.AddRange(detail.Value!.Items);
            // A line is stored by its id and day; a skipped one is named the same way.
            skipped.AddRange(detail.Value.Skipped.Select(x => x.Key.StartsWith('#') ? x : x with { Key = ExternalId(x.Key, day) }));
            status = detail.Value.Status ?? status;
            if (detail.Value.Items.Count + detail.Value.Skipped.Count == 0 || page + 1 >= detail.Value.PageCount) { pagesEnded = true; break; }
        }
        // The day is not stored (so not taken as read) with lines left unread.
        if (!pagesEnded) return (0, PageCap("hakediş satırları"));
        tally.Received += lines.Count + skipped.Count;
        var records = Records(lines, day);
        var ids = records.Select(x => x.Id).ToList();
        await FinanceRecordIssues.RecordAsync(db, request.TenantId, request.ConnectionId, "N11", skipped, ids, now, cancellationToken);
        var stored = await db.MarketplaceFinanceTransactions
            .Where(x => x.TenantId == request.TenantId && x.ConnectionId == request.ConnectionId && x.Source == Source && ids.Contains(x.ExternalId))
            .ToDictionaryAsync(x => x.ExternalId, StringComparer.Ordinal, cancellationToken);
        foreach (var (id, line) in records)
        {
            var category = line.SettlementAmount < 0 ? MarketplaceFinanceCategories.Return : MarketplaceFinanceCategories.Sale;
            var commission = Commission(line.Commission, null, line.PaymentAmount, category, SellerDiscount(line.RawJson));
            if (!stored.TryGetValue(id, out var row))
            {
                row = new MarketplaceFinanceTransaction
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = request.TenantId,
                    ConnectionId = request.ConnectionId,
                    PlatformCode = PlatformCodes.N11,
                    Source = Source,
                    ExternalId = id,
                    RequestedType = RequestedType,
                    Category = MarketplaceFinanceCategories.Sale,
                    RawJson = line.RawJson,
                    FirstSeenAt = now
                };
                db.MarketplaceFinanceTransactions.Add(row);
                tally.Inserted++;
                request.Reads?.Add("FINANCE", new JobReadRecord(id, null, status, JobReadOutcomes.New));
            }
            // A row stored before its rate had a field of its own (CommissionRate null), or with a commission worked out
            // before 9 Dec 2026 on the paid amount before the seller's discount, is written again.
            else if (row.RawJson == line.RawJson && row.TransactionType == Short(status, 200) && row.CommissionRate is not null && row.CommissionAmount == commission)
            {
                request.Reads?.Add("FINANCE", new JobReadRecord(id, row.OrderNumber, status, JobReadOutcomes.Unchanged));
                continue;
            }
            else
            {
                tally.Updated++;
                request.Reads?.Add("FINANCE", new JobReadRecord(id, row.OrderNumber, status, JobReadOutcomes.Updated));
            }
            // What the line pays: n11's settlement amount; the debt is what n11 kept back from the line's payment.
            row.TransactionType = Short(status, 200);
            row.Category = category;
            row.TransactionDate = (line.CompletedAt ?? PayoutBuilder.DayStart(day)).ToUniversalTime();
            row.OrderNumber = Short(line.OrderNumber, 128);
            row.Credit = line.PaymentAmount;
            row.Debt = line.DeductionAmount;
            row.CommissionRate = line.Commission;
            row.CommissionAmount = commission;
            row.SellerRevenue = line.SettlementAmount;
            row.PaymentDate = PayoutBuilder.DayStart(line.RemittanceDate ?? day);
            row.RawJson = line.RawJson;
            row.UpdatedAt = now;
        }
        // One save per day: its lines together.
        await db.SaveChangesAsync(cancellationToken);
        return (lines.Count, null);
    }

    private sealed class Tally
    {
        public int Requests { get; set; }
        public int Received { get; set; }
        public int Inserted { get; set; }
        public int Updated { get; set; }
        public JobTelemetry Telemetry(int failed) => new(Requests, Received, Inserted, Updated, Inserted + Updated, failed);
    }

    // n11's settlement "commission" is a rate in per cent, not an amount (live 5 Nov 2026: "20.34" on every line, the
    // order line's commissionRate too). n11 charges it on the paid amount less the seller's discount: live 9 Dec 2026,
    // all 28 lines, deductionAmount = (paymentAmount − sellerDiscount) × rate + adFee + adFeeVat + serviceFee +
    // serviceFeeVat + sellerDiscount + 1 % withholding of the VAT-free amount, to the kuruş on 27 (one carries 24.09 TL
    // more that no field names); e.g. 899 paid, 100 discount: 799 × 20.34 % = 162.52, not 182.86. The line's commission
    // is a cost to the seller: charged on a sale line, given back on a return line. Rows stored before 5 Nov 2026 hold
    // the rate in CommissionAmount and no CommissionRate; legacyAmount takes that rate. Null when no rate is known, or
    // the seller discount is not (SellerDiscount), or the discount is above the paid amount: unknown, never guessed.
    internal static decimal? Commission(decimal? rate, decimal? legacyAmount, decimal paymentAmount, string category, decimal? sellerDiscount)
    {
        if ((rate ?? legacyAmount) is not { } percent || sellerDiscount is not { } discount) return null;
        var charged = Math.Abs(paymentAmount) - Math.Abs(discount);
        if (charged < 0m) return null;
        var amount = Math.Round(charged * Math.Abs(percent) / 100m, 2, MidpointRounding.AwayFromZero);
        return category == MarketplaceFinanceCategories.Return ? -amount : amount;
    }

    // The seller's discount on a stored settlement line (its RawJson, N11SettlementMapper.RawJson): sellerDiscount. Null
    // (unknown) when the line cannot be read, when sellerDiscount or sellerCouponDiscount is missing, empty or not a
    // number (every live line carries both, 9 Dec 2026), or when it carries a sellerCouponDiscount: no live line has had
    // one yet, so whether n11 takes the coupon off the commission base is not known.
    internal static decimal? SellerDiscount(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson)) return null;
        try
        {
            using var json = System.Text.Json.JsonDocument.Parse(rawJson);
            if (json.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
            decimal? Field(string name) =>
                !json.RootElement.TryGetProperty(name, out var value) ? null
                : value.ValueKind == System.Text.Json.JsonValueKind.Number ? value.GetDecimal()
                : value.ValueKind == System.Text.Json.JsonValueKind.String ? Adapters.RemoteJson.ParseDecimal(value.GetString())
                : null;
            if (Field("sellerCouponDiscount") is not 0m) return null;
            return Field("sellerDiscount") is { } discount ? Math.Abs(discount) : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    internal sealed record SettlementDayPlan(IReadOnlyList<DateOnly> Recent, IReadOnlyList<DateOnly> Older, bool MoreOlder);

    // Recent and coming days (lines and status still change) are read on every run, all of them; older days only until
    // they were read once, perRun of them a slice, newest first. Before 6 Nov 2026 both shared one perRun list sorted
    // newest first, so ten or more recent and coming days filled every slice, the run continued on the same days
    // forever and no older day was ever read.
    // B14A-02 (7 Dec 2026): a day is also read on every run while its remittance day is recent or to come, and a day read
    // before is read once more when n11 lists it with another status than its lines were stored with. n11 remitted the
    // settlement day 26 Nov 2026 on 3 Dec (22 Oct on 30 Oct): measured from the settlement day alone it left the recent
    // days before it was paid and stayed Wait_Remittance. A status n11 does not list (or none stored) decides nothing.
    // `statuses`: the stored status of each day read before, by its key.
    internal static SettlementDayPlan PlanDays(IEnumerable<RemoteSettlementDay> days, IReadOnlySet<string> read, DateOnly recent, int perRun,
        IReadOnlyDictionary<string, string?>? statuses = null)
    {
        var listed = days.Where(x => x.SettlementDate is not null).GroupBy(x => x.SettlementDate!.Value)
            .Select(group => (Day: group.Key, Remitted: group.Max(x => x.RemittanceDate), Status: group.Select(x => x.Status).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x))))
            .OrderByDescending(x => x.Day).ToList();
        bool StatusChanged((DateOnly Day, DateOnly? Remitted, string? Status) day) =>
            day.Status is { } listedStatus && statuses is not null && statuses.TryGetValue(Key(day.Day), out var stored) && !string.IsNullOrWhiteSpace(stored)
            && !string.Equals(stored.Trim(), listedStatus.Trim(), StringComparison.OrdinalIgnoreCase);
        bool Refresh((DateOnly Day, DateOnly? Remitted, string? Status) day) => day.Day >= recent || day.Remitted >= recent || StatusChanged(day);
        var older = listed.Where(day => !Refresh(day) && !read.Contains(Key(day.Day))).Select(day => day.Day).ToList();
        return new(listed.Where(Refresh).Select(day => day.Day).ToList(), older.Take(perRun).ToList(), older.Count > perRun);
    }

    // A day's lines by the id each is stored under. A sale and a return of the same order item on one day are two records
    // (a return line pays a negative settlement amount): both are kept, so the day nets to what n11 pays. Only a line
    // listed twice under the same id is one record.
    internal static IReadOnlyList<(string Id, RemoteSettlementItem Line)> Records(IEnumerable<RemoteSettlementItem> lines, DateOnly day) =>
        lines.Select(line => (Id: ExternalId(line.OrderItemId, day, line.SettlementAmount < 0), Line: line)).DistinctBy(x => x.Id, StringComparer.Ordinal).ToList();

    // The day stays after the last ':' (the days read before are told by it); a return line carries its kind before it.
    internal static string ExternalId(string orderItemId, DateOnly day, bool isReturn = false) =>
        isReturn ? $"{Short(orderItemId, 100)}:RETURN:{Key(day)}" : $"{Short(orderItemId, 100)}:{Key(day)}";

    private static string Key(DateOnly day) => day.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);

    internal static string FailureKey(Guid connectionId) => $"n11-settlement:{connectionId:N}";

    private async Task<JobOutcome> FailAsync(JobRequest request, AdapterError error, DateTimeOffset now, JobTelemetry telemetry, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        var key = FailureKey(request.ConnectionId);
        var summary = Short($"N11 hakediş kayıtları okunamadı ({error.Code}: {error.SafeMessage}); okunan günler kaydedildi, kalanlar sonraki çalışmada yeniden denenecek.", 1000)!;
        // ISLEYICI-12 point 5: the shared IssueRecorder.
        await new IssueRecorder(db).RecordAsync(request.TenantId, key, FailureCode, summary, now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return new(JobExecutionResult.FromAdapterError(error), telemetry);
    }

    private Task ResolveIssueAsync(Guid tenantId, string key, DateTimeOffset now, CancellationToken cancellationToken) =>
        new IssueRecorder(db).ResolveAsync(tenantId, key, now, cancellationToken, IssueResolveStamps.ResolvedAt | IssueResolveStamps.LastSeenAt);

    private int Setting(string name, int fallback, int minimum, int maximum) =>
        Math.Clamp(configuration.GetValue($"MarketplaceSync:N11Settlement:{name}", fallback), minimum, maximum);

    private static string? Short(string? value, int length) => TextValues.Truncate(value, length);
}
