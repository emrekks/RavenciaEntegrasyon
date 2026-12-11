using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Jobs.Handlers;

// Reads a production Hepsiburada store's accounting records into the finance table, read only: the ones to be paid
// (WillBePaid) by their due day, from LookbackDays back to AheadDays ahead, and the paid ones (Paid) by their payment
// day over the last LookbackDays. A record is stored by its id; read again it is updated (its status turns Paid).
// Hepsiburada's own status is kept in TransactionSubType. All of a run's pages are read before anything is written.
public sealed class HepsiburadaFinanceSyncJobHandler(AppDbContext db, IHepsiburadaFinancePort finance, TimeProvider timeProvider, IConfiguration configuration) : IJobHandler
{
    internal const string Source = "HEPSIBURADA_TRANSACTIONS";
    internal const string FailureCode = "HEPSIBURADA_FINANCE_SYNC_FAILED";
    internal const string DroppedCode = "HEPSIBURADA_FINANCE_RECORD_DROPPED";
    private const string WillBePaid = "WillBePaid";
    // A guard against a paging answer that never ends: 300 pages of 100.
    internal const int MaximumPages = 300;
    // ISLEYICI-7 (16 Nov 2026): a window that reaches MaximumPages with pages left fails the run with its own code; before,
    // the loop ended quietly and the records read so far were written as the whole run.
    internal const string PageCapCode = "HEPSIBURADA_FINANCE_PAGE_CAP";
    private static readonly AdapterError PageCap = new(AdapterErrorClass.ContractViolation, PageCapCode,
        $"Hepsiburada muhasebe kayıtları {MaximumPages} sayfayı aştı; kalan kayıtlar okunmadı ve aralık okunmuş sayılmadı.", null, null, null);
    private const int PageSize = Adapters.Hepsiburada.HepsiburadaHttpClient.FinancePageSize;
    private const int WindowDays = 30;

    public bool Handles(string jobType) => jobType == MarketplaceJobTypes.HepsiburadaFinanceSync;

    public async Task<JobOutcome> HandleAsync(JobRequest request, CancellationToken cancellationToken)
    {
        var connection = await db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == request.TenantId && x.Id == request.ConnectionId)
            .Select(x => new { x.PlatformCode, x.Environment })
            .SingleOrDefaultAsync(cancellationToken);
        if (connection is null || !string.Equals(connection.PlatformCode, PlatformCodes.Hepsiburada, StringComparison.OrdinalIgnoreCase))
            return new(JobExecutionResult.Blocked("HEPSIBURADA_FINANCE_CONNECTION_INVALID", "Muhasebe okuması yalnız Hepsiburada bağlantısında çalışır."), new());
        if (!string.Equals(connection.Environment, "PRODUCTION", StringComparison.OrdinalIgnoreCase))
            return new(JobExecutionResult.Blocked("HEPSIBURADA_FINANCE_PRODUCTION_ONLY", "Muhasebe okuması yalnız canlı (production) Hepsiburada mağazasında çalışır."), new());

        var now = timeProvider.GetUtcNow().ToUniversalTime();
        // After a gap longer than the window (a passive connection, a long outage) the run goes back to a day before the
        // last successful finance read, never past FinanceGapPolicy.MaximumLookbackDays (Hepsiburada documents no oldest day).
        var back = FinanceGapPolicy.Since(now, Setting("LookbackDays", 60, 1, FinanceGapPolicy.MaximumLookbackDays), await LastFinanceSuccessAsync(db, request.TenantId, request.ConnectionId, cancellationToken));
        var context = new AdapterContext(request.TenantId, request.ConnectionId, request.CorrelationId, $"hepsiburada-finance:{request.ConnectionId:N}", now.AddMinutes(10), Operation: IntegrationOperation.Automatic);
        var requests = 0;
        var records = new Dictionary<string, RemoteFinanceRecord>(StringComparer.Ordinal);
        var skipped = new List<RemoteSkippedFinanceRecord>();
        var willBePaidEnd = now.AddDays(Setting("AheadDays", 90, 1, 365));
        foreach (var (status, byDueDate, start, end) in new[] { (WillBePaid, true, back, willBePaidEnd), ("Paid", false, back, now.AddDays(1)) })
        {
            // A month at most per query, as the guide's example asks: consecutive windows of WindowDays calendar days.
            for (var from = start; from < end; from = from.AddDays(WindowDays))
            {
                var to = from.AddDays(WindowDays - 1) < end ? from.AddDays(WindowDays - 1) : end;
                var pagesEnded = false;
                for (var page = 0; page < MaximumPages; page++)
                {
                    requests++;
                    var result = await finance.GetFinanceRecordsAsync(context, status, byDueDate, from, to, page * PageSize, cancellationToken);
                    if (!result.IsSuccess) return await FailAsync(request, result.Error!, now, new(requests, records.Count, 0, 0, 0, 1), cancellationToken);
                    foreach (var item in result.Value!.Items) records[item.Id] = item;
                    skipped.AddRange(result.Value.Skipped);
                    // A skipped record still fills its place on the page.
                    if (result.Value.Items.Count + result.Value.Skipped.Count < PageSize || result.Value.Count is { } total && (page + 1) * PageSize >= total) { pagesEnded = true; break; }
                }
                // ISLEYICI-7: a window cut at the cap is not taken as read; nothing of the run is written.
                if (!pagesEnded) return await FailAsync(request, PageCap, now, new(requests, records.Count, 0, 0, 0, 1), cancellationToken);
            }
        }

        int inserted = 0, updated = 0;
        var ids = records.Keys.ToList();
        var stored = new Dictionary<string, MarketplaceFinanceTransaction>(StringComparer.Ordinal);
        foreach (var chunk in ids.Chunk(1000))
            foreach (var row in await db.MarketplaceFinanceTransactions
                         .Where(x => x.TenantId == request.TenantId && x.ConnectionId == request.ConnectionId && x.Source == Source && chunk.Contains(x.ExternalId))
                         .ToListAsync(cancellationToken))
                stored[row.ExternalId] = row;
        foreach (var record in records.Values)
        {
            if (!stored.TryGetValue(record.Id, out var row))
            {
                row = new MarketplaceFinanceTransaction
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = request.TenantId,
                    ConnectionId = request.ConnectionId,
                    PlatformCode = PlatformCodes.Hepsiburada,
                    Source = Source,
                    ExternalId = Short(record.Id, 128)!,
                    RequestedType = Short(record.Category ?? record.TransactionType ?? "Record", 64)!,
                    Category = MarketplaceFinanceCategories.Other,
                    RawJson = record.RawJson,
                    FirstSeenAt = now
                };
                db.MarketplaceFinanceTransactions.Add(row);
                inserted++;
                Apply(row, record, now);
                request.Reads?.Add("FINANCE", new JobReadRecord(record.Id, row.OrderNumber, record.TransactionType, JobReadOutcomes.New));
                continue;
            }
            if (row.RawJson == record.RawJson)
            {
                request.Reads?.Add("FINANCE", new JobReadRecord(record.Id, row.OrderNumber, record.TransactionType, JobReadOutcomes.Unchanged));
                continue;
            }
            updated++;
            Apply(row, record, now);
            request.Reads?.Add("FINANCE", new JobReadRecord(record.Id, row.OrderNumber, record.TransactionType, JobReadOutcomes.Updated));
        }
        // A record skipped in one window and stored in another (read again complete) is not reported.
        var incomplete = skipped.Where(x => !records.ContainsKey(x.Key)).ToList();
        await FinanceRecordIssues.RecordAsync(db, request.TenantId, request.ConnectionId, "Hepsiburada", incomplete, records.Keys, now, cancellationToken);
        await RecordDroppedAsync(request, records.Keys.Concat(skipped.Select(x => x.Key)).ToHashSet(StringComparer.Ordinal), willBePaidEnd, now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await ResolveIssueAsync(request.TenantId, FailureKey(request.ConnectionId), now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return new(JobExecutionResult.Success(), new(requests, records.Count + incomplete.Count, inserted, updated, inserted + updated, 0));
    }

    // Income pays the seller (credit), an expense charges them (debt); a record that does not say keeps its sign. The
    // mapper keeps only records with an amount and a day (HepsiburadaFinanceMapper.Page); one without is never stored.
    internal static void Apply(MarketplaceFinanceTransaction row, RemoteFinanceRecord record, DateTimeOffset now)
    {
        var amount = record.Amount ?? throw new InvalidOperationException("A Hepsiburada finance record without an amount is not stored.");
        var transactionDate = record.InvoiceDate ?? record.OrderDate ?? record.DueDate ?? throw new InvalidOperationException("A Hepsiburada finance record without a day is not stored.");
        var credit = record.IsIncome switch { true => Math.Abs(amount), false => 0m, null => Math.Max(amount, 0m) };
        var debt = record.IsIncome switch { true => 0m, false => Math.Abs(amount), null => Math.Max(-amount, 0m) };
        row.TransactionType = Short(record.TransactionType, 200);
        row.TransactionSubType = Short(record.Status, 64);
        row.Category = Category(record.TransactionType);
        row.TransactionDate = transactionDate.ToUniversalTime();
        row.OrderNumber = Short(record.OrderNumber, 128);
        row.ShipmentPackageId = Short(record.PackageNumber, 128);
        row.Barcode = Short(record.Sku, 160);
        row.InvoiceNumber = Short(record.InvoiceNumber, 64);
        row.Currency = Short(record.Currency, 8);
        row.Credit = credit;
        row.Debt = debt;
        row.PaymentDate = (record.PaymentDate ?? record.DueDate)?.ToUniversalTime();
        row.RawJson = record.RawJson;
        row.UpdatedAt = now;
    }

    // The kind of a record by Hepsiburada's documented types (Payment, Return, Commission...); OTHER otherwise.
    internal static string Category(string? type) => type switch
    {
        "Payment" => MarketplaceFinanceCategories.Sale,
        "Return" => MarketplaceFinanceCategories.Return,
        "Commission" or "CommissionRefund" or "CommissionInvoiceRefund" or "CommissionCorrection" => MarketplaceFinanceCategories.Commission,
        "ShipmentCostSharingExpense" or "ShipmentCostSharingIncome" or "ReturnShipmentCostSharingExpense" or "DropShipmentCostSharingExpense" or "DropShipmentCostSharingIncome" or "CargoCostRefund"
            => MarketplaceFinanceCategories.Cargo,
        "ProcessingFeeExpense" or "ProcessingFeeExpenseRefund" or "DeliveryProcessingFee" or "DeliveryProcessingFeeRefund" or "ReturnDeliveryProcessingFee" => MarketplaceFinanceCategories.ServiceFee,
        // The documented ad types (hepsiburada-api-son.md:19628-19680). AdBalanceTopUpFromAllowance only moves the payout
        // into the ad balance (not the spend), so it stays OTHER.
        "AdSharingExpense" or "AdSharingExpenseRefund" or "MarketingExpense" or "MarketingExpenseRefund" or "SponsorshipFee" or "FacebookAdExpense"
            or "MarketingSupportParticipation" or "MarketingSupportParticipationRefund" => MarketplaceFinanceCategories.Advertising,
        "Stoppage" => MarketplaceFinanceCategories.Stoppage,
        "CampaignDiscount" or "CampaignDiscountRefund" => MarketplaceFinanceCategories.Discount,
        _ => MarketplaceFinanceCategories.Other
    };

    internal static string FailureKey(Guid connectionId) => $"hepsiburada-finance:{connectionId:N}";

    internal static string DroppedKey(Guid connectionId) => $"hepsiburada-finance-dropped:{connectionId:N}";

    // B14A-14 (7 Dec 2026): a stored record still waiting (WillBePaid), due before the end of the window this complete run
    // read, that came back neither as WillBePaid nor as Paid: Hepsiburada no longer lists it, or it fell due before the
    // window and was never seen paid. What became of it is not known (unknown stays unknown), so the record is neither
    // deleted nor changed and stays in the balance (overdue once past its day); an issue names it for the owner to check
    // in Hepsiburada's panel. There is no lower bound: the issue stays open while such a record is still WillBePaid, also
    // after its due day has left the window, and is resolved once none is left (it was listed again, or turned Paid). The
    // window's last day is left out (its edge is Hepsiburada's calendar day).
    private async Task RecordDroppedAsync(JobRequest request, IReadOnlySet<string> listed, DateTimeOffset to, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var end = to.AddDays(-1).ToUniversalTime();
        var waiting = await db.MarketplaceFinanceTransactions.AsNoTracking()
            .Where(x => x.TenantId == request.TenantId && x.ConnectionId == request.ConnectionId && x.Source == Source && x.TransactionSubType == WillBePaid
                && x.PaymentDate != null && x.PaymentDate <= end)
            .Select(x => new { x.ExternalId, x.OrderNumber })
            .ToListAsync(cancellationToken);
        var dropped = waiting.Where(x => !listed.Contains(x.ExternalId)).OrderBy(x => x.ExternalId, StringComparer.Ordinal).ToList();
        if (dropped.Count == 0)
        {
            await new IssueRecorder(db).ResolveAsync(request.TenantId, DroppedKey(request.ConnectionId), now, cancellationToken, IssueResolveStamps.ResolvedAt | IssueResolveStamps.LastSeenAt);
            return;
        }
        var named = string.Join(", ", dropped.Take(10).Select(x => x.OrderNumber is null ? x.ExternalId : $"{x.ExternalId} (sipariş {x.OrderNumber})"));
        await new IssueRecorder(db).RecordAsync(request.TenantId, DroppedKey(request.ConnectionId), DroppedCode,
            Short($"Hepsiburada ödenecek (WillBePaid) {dropped.Count} muhasebe kaydını artık listelemiyor ve ödendiğini de bildirmedi: {named}{(dropped.Count > 10 ? " ve diğerleri" : "")}. Kayıtlar silinmedi ve hakediş bakiyesinde duruyor; Hepsiburada panelinden kontrol edin.",
                1000)!,
            now, cancellationToken);
    }

    // The last completed finance read of the connection (the FINANCE cursor the job processor keeps; this run's own
    // completion is recorded after it returns). Shared with the Pazarama and n11 finance reads.
    internal static Task<DateTimeOffset?> LastFinanceSuccessAsync(AppDbContext db, Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        db.SyncCursors.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == "FINANCE")
            .Select(x => x.LastSuccessAt)
            .FirstOrDefaultAsync(cancellationToken);

    private async Task<JobOutcome> FailAsync(JobRequest request, AdapterError error, DateTimeOffset now, JobTelemetry telemetry, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        var key = FailureKey(request.ConnectionId);
        var summary = Short($"Hepsiburada muhasebe kayıtları okunamadı ({error.Code}: {error.SafeMessage}); hiçbir kayıt yazılmadı, sonraki çalışmada yeniden denenecek.", 1000)!;
        // ISLEYICI-12 point 5: the shared IssueRecorder.
        await new IssueRecorder(db).RecordAsync(request.TenantId, key, FailureCode, summary, now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return new(JobExecutionResult.FromAdapterError(error), telemetry);
    }

    private Task ResolveIssueAsync(Guid tenantId, string key, DateTimeOffset now, CancellationToken cancellationToken) =>
        new IssueRecorder(db).ResolveAsync(tenantId, key, now, cancellationToken, IssueResolveStamps.ResolvedAt | IssueResolveStamps.LastSeenAt);

    private int Setting(string name, int fallback, int minimum, int maximum) =>
        Math.Clamp(configuration.GetValue($"MarketplaceSync:HepsiburadaFinance:{name}", fallback), minimum, maximum);

    private static string? Short(string? value, int length) => TextValues.Truncate(value, length);
}
