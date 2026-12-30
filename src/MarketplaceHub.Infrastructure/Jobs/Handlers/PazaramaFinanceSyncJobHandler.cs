using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Jobs.Handlers;

// Reads the money movements of a production Pazarama store's recent orders (order/paymentAgreement: sale, refund,
// commission, cargo debt, withholding) into the finance table, read only, so the reports take Pazarama's commission
// from it: the order service sends none. Pazarama answers one order at a time, so a run asks for the orders of the
// last days that have no movement stored yet first, then the stored ones again (a refund is written later).
public sealed class PazaramaFinanceSyncJobHandler(AppDbContext db, IOrderFinancePort finance, TimeProvider timeProvider, IConfiguration configuration) : IJobHandler
{
    internal const string Source = "PAZARAMA_AGREEMENT";
    internal const string RequestedType = "PaymentAgreement";
    internal const string FailureCode = "PAZARAMA_FINANCE_SYNC_FAILED";

    public bool Handles(string jobType) => jobType == MarketplaceJobTypes.PazaramaFinanceSync;

    public async Task<JobOutcome> HandleAsync(JobRequest request, CancellationToken cancellationToken)
    {
        var connection = await db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == request.TenantId && x.Id == request.ConnectionId)
            .Select(x => new { x.PlatformCode, x.Environment })
            .SingleOrDefaultAsync(cancellationToken);
        if (connection is null || !string.Equals(connection.PlatformCode, PlatformCodes.Pazarama, StringComparison.OrdinalIgnoreCase))
            return new(JobExecutionResult.Blocked("PAZARAMA_FINANCE_CONNECTION_INVALID", "Finans okuması yalnız Pazarama bağlantısında çalışır."), new());
        if (!string.Equals(connection.Environment, "PRODUCTION", StringComparison.OrdinalIgnoreCase))
            return new(JobExecutionResult.Blocked("PAZARAMA_FINANCE_PRODUCTION_ONLY", "Finans okuması yalnız canlı (production) Pazarama mağazasında çalışır."), new());

        var now = timeProvider.GetUtcNow().ToUniversalTime();
        // After a gap longer than the window the orders back to a day before the last successful finance read are asked
        // too (the activation's order read has stored them), never past FinanceGapPolicy.MaximumLookbackDays; the run still
        // asks for OrdersPerRun orders at most (Due), so the wider set is worked through over several runs.
        var lookbackDays = Setting("LookbackDays", 60, 1, FinanceGapPolicy.MaximumLookbackDays);
        var fixedStart = now.AddDays(-lookbackDays);
        var since = FinanceGapPolicy.Since(now, lookbackDays, await HepsiburadaFinanceSyncJobHandler.LastFinanceSuccessAsync(db, request.TenantId, request.ConnectionId, cancellationToken));
        var orders = await db.Orders.AsNoTracking()
            .Where(x => x.TenantId == request.TenantId && x.ConnectionId == request.ConnectionId && x.OrderedAt >= since && x.DerivedStatus != "CANCELLED")
            .Select(x => new { x.OrderNumber, x.OrderedAt })
            .ToListAsync(cancellationToken);
        var numbers = orders.Select(x => x.OrderNumber).ToList();
        var stored = await db.MarketplaceFinanceTransactions
            .Where(x => x.TenantId == request.TenantId && x.ConnectionId == request.ConnectionId && x.Source == Source && x.OrderNumber != null && numbers.Contains(x.OrderNumber))
            .ToListAsync(cancellationToken);
        var refreshed = stored.GroupBy(x => x.OrderNumber!, StringComparer.Ordinal)
            .ToDictionary(x => x.Key, x => x.Min(row => row.UpdatedAt), StringComparer.Ordinal);
        var interval = await db.ConnectionSyncPolicies.AsNoTracking()
            .Where(x => x.TenantId == request.TenantId && x.ConnectionId == request.ConnectionId && x.ResourceType == "FINANCE")
            .Select(x => (int?)x.IntervalSeconds)
            .SingleOrDefaultAsync(cancellationToken) ?? DefaultIntervalSeconds;
        // A widened run goes on in slices within the same interval: its rotation also moves with the gap orders read so far,
        // so a slice asks the next block of unread orders instead of the same idle ones again.
        var rotation = Rotation(now, interval) + (since < fixedStart ? orders.Count(x => x.OrderedAt < fixedStart && refreshed.ContainsKey(x.OrderNumber)) : 0);
        var due = Due(orders.Select(x => (x.OrderNumber, x.OrderedAt)), refreshed, Setting("OrdersPerRun", 100, 1, 500), rotation);

        var context = new AdapterContext(request.TenantId, request.ConnectionId, request.CorrelationId, $"pazarama-finance:{request.ConnectionId:N}", now.AddMinutes(10), Operation: IntegrationOperation.Automatic);
        int requests = 0, received = 0, inserted = 0, updated = 0;
        var failed = new HashSet<string>(StringComparer.Ordinal);
        var skipped = new List<RemoteSkippedFinanceRecord>();
        var storedCodes = new List<string>();
        foreach (var order in due)
        {
            requests++;
            var result = await finance.GetOrderFinanceAsync(context, order.OrderNumber, order.OrderedAt.AddDays(-1), now.AddDays(1), cancellationToken);
            if (!result.IsSuccess && OrderOnly(result.Error!))
            {
                // Pazarama refused this one order (not the connection, not a quota): it is named and the others are read.
                await UpsertIssueAsync(request.TenantId, $"{FailureKey(request.ConnectionId)}:{Short(order.OrderNumber, 64)}",
                    $"Pazarama finans hareketleri {order.OrderNumber} numaralı siparişte okunamadı ({result.Error!.Code}: {result.Error.SafeMessage}); diğer siparişler okundu, bu sipariş sonraki çalışmada yeniden denenecek.", now, cancellationToken);
                failed.Add(order.OrderNumber);
                continue;
            }
            if (!result.IsSuccess)
            {
                await FinanceRecordIssues.RecordAsync(db, request.TenantId, request.ConnectionId, "Pazarama", skipped, storedCodes, now, cancellationToken);
                // What was read so far is kept; the rest waits for the next run.
                await UpsertIssueAsync(request.TenantId, FailureKey(request.ConnectionId),
                    $"Pazarama finans hareketleri {order.OrderNumber} numaralı siparişte okunamadı ({result.Error!.Code}: {result.Error.SafeMessage}); sonraki çalışmada yeniden denenecek.", now, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
                return new(JobExecutionResult.FromAdapterError(result.Error), new(requests, received, inserted, updated, inserted + updated, 1));
            }
            // Movements without a code, an amount, an allowance or a date are not stored; they are named in issues.
            skipped.AddRange(result.Value!.Skipped);
            received += result.Value.Skipped.Count;
            var keys = Keys(result.Value.Transactions);
            var reserved = keys.Select(x => x.Key).ToHashSet(StringComparer.Ordinal);
            var own = stored.Where(x => x.OrderNumber == order.OrderNumber).ToList();
            var matched = new HashSet<Guid>();
            // Exact keys first, so a row is never taken from the movement it belongs to.
            var rows = keys.Select(x => own.FirstOrDefault(row => row.ExternalId == x.Key)).ToArray();
            foreach (var row in rows.OfType<MarketplaceFinanceTransaction>()) matched.Add(row.Id);
            for (var index = 0; index < result.Value.Transactions.Count; index++)
            {
                var movement = result.Value.Transactions[index];
                var (key, single) = keys[index];
                received++;
                storedCodes.Add(movement.TransactionCode);
                var row = rows[index];
                // A row of this order stored under another key of the same code and kind (the code carried one movement
                // of a kind and now carries more, or fewer, or a trxId appeared) is this movement's, renamed: never a
                // stale double beside it. The closest by day and amount is taken.
                if (row is null && Adoptable(own, matched, reserved, single, movement) is { } earlier)
                {
                    earlier.ExternalId = key;
                    row = earlier;
                }
                if (row is not null) matched.Add(row.Id);
                if (row is null)
                {
                    row = new MarketplaceFinanceTransaction
                    {
                        Id = Guid.CreateVersion7(),
                        TenantId = request.TenantId,
                        ConnectionId = request.ConnectionId,
                        PlatformCode = PlatformCodes.Pazarama,
                        Source = Source,
                        ExternalId = key,
                        RequestedType = RequestedType,
                        Category = MarketplaceFinanceCategories.Sale,
                        RawJson = "{}",
                        FirstSeenAt = now
                    };
                    db.MarketplaceFinanceTransactions.Add(row);
                    stored.Add(row);
                    inserted++;
                    request.Reads?.Add("FINANCE", new JobReadRecord(key, order.OrderNumber, movement.Status, JobReadOutcomes.New));
                }
                else
                {
                    updated++;
                    request.Reads?.Add("FINANCE", new JobReadRecord(key, order.OrderNumber, movement.Status,
                        row.RawJson == JsonSerializer.Serialize(movement) ? JobReadOutcomes.Unchanged : JobReadOutcomes.Updated));
                }
                Fill(row, movement, order.OrderNumber, now);
            }
            // The rows of the order this complete answer no longer lists (nor names as incomplete) are marked: they leave the
            // totals until Pazarama lists them again (NotListed). An answer without any movement says nothing of the order.
            if (result.Value.Transactions.Count + result.Value.Skipped.Count == 0) continue;
            var incomplete = result.Value.Skipped.Where(x => x.Key is not null).Select(x => CodeOf(x.Key)).ToHashSet(StringComparer.Ordinal);
            foreach (var row in own.Where(x => !matched.Contains(x.Id) && !incomplete.Contains(CodeOf(x.ExternalId)) && x.TransactionSubType != NotListed))
            {
                row.TransactionSubType = NotListed;
                row.UpdatedAt = now;
                updated++;
            }
        }
        await FinanceRecordIssues.RecordAsync(db, request.TenantId, request.ConnectionId, "Pazarama", skipped, storedCodes, now, cancellationToken);
        await ResolveIssueAsync(request.TenantId, FailureKey(request.ConnectionId), now, cancellationToken);
        // An order refused before and read now closes its own issue.
        var readKeys = due.Where(x => !failed.Contains(x.OrderNumber)).Select(x => $"{FailureKey(request.ConnectionId)}:{Short(x.OrderNumber, 64)}").ToList();
        foreach (var issue in await db.OperationalIssues.Where(x => x.TenantId == request.TenantId && x.Status != IssueStatus.Resolved && readKeys.Contains(x.DedupeKey)).ToListAsync(cancellationToken))
        {
            issue.Status = IssueStatus.Resolved;
            issue.LastSeenAt = now;
            issue.ResolvedAt = now;
        }
        await db.SaveChangesAsync(cancellationToken);
        await RecordNotListedAsync(request.TenantId, request.ConnectionId, now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        // A widened run is a slice while orders of the gap (older than the fixed window) are still unread and this slice
        // stored movements for some: the last success stays where it was, so the next slice keeps the wide range. An order
        // Pazarama answers without a movement stays unread and never keeps the run going on its own.
        var dueNumbers = due.Select(x => x.OrderNumber).ToHashSet(StringComparer.Ordinal);
        if (since < fixedStart && inserted > 0
            && orders.Any(x => x.OrderedAt < fixedStart && !refreshed.ContainsKey(x.OrderNumber) && !dueNumbers.Contains(x.OrderNumber)))
            return new(JobExecutionResult.Continue("Pazarama pasif dönem finans hareketleri okunuyor; sonraki siparişler birkaç saniye içinde okunacak."), new(requests, received, inserted, updated, inserted + updated, failed.Count));
        return new(JobExecutionResult.Success(), new(requests, received, inserted, updated, inserted + updated, failed.Count));
    }

    // Orders without a stored movement first, the newest of them first; then the read ones, the one refreshed longest
    // ago first. Before 6 Nov 2026 the read ones went newest first, so past OrdersPerRun orders in the lookback the
    // older ones were never read again (late refunds, the payout day `transferredDate`).
    // An order Pazarama answers with no movement yet (not delivered, no payment agreement) stays unread, so unread orders
    // alone could fill every run: past OrdersPerRun of them the stored ones were never refreshed and the unread ones past
    // the newest were never reached. When both kinds are waiting, unread orders take at most half the run, and when
    // there are more of them than that, the run reads the next block of them (rotation counts the runs), so every unread
    // order is asked again within a few runs.
    internal static List<(string OrderNumber, DateTimeOffset OrderedAt)> Due(IEnumerable<(string OrderNumber, DateTimeOffset OrderedAt)> orders, IReadOnlyDictionary<string, DateTimeOffset> refreshed, int perRun, long rotation = 0)
    {
        var list = orders.ToList();
        var unread = list.Where(x => !refreshed.ContainsKey(x.OrderNumber)).OrderByDescending(x => x.OrderedAt).ThenBy(x => x.OrderNumber, StringComparer.Ordinal).ToList();
        var read = list.Where(x => refreshed.ContainsKey(x.OrderNumber)).OrderBy(x => refreshed[x.OrderNumber]).ThenByDescending(x => x.OrderedAt).ToList();
        var unreadBudget = Math.Min(unread.Count, read.Count == 0 ? perRun : Math.Max(Math.Max(1, perRun / 2), perRun - read.Count));
        var due = new List<(string OrderNumber, DateTimeOffset OrderedAt)>(perRun);
        if (unreadBudget > 0)
        {
            var start = unread.Count <= unreadBudget ? 0 : (int)(Math.Abs(rotation) % unread.Count * unreadBudget % unread.Count);
            for (var index = 0; index < unreadBudget; index++) due.Add(unread[(start + index) % unread.Count]);
        }
        due.AddRange(read.Take(perRun - due.Count));
        return due;
    }

    // Which block of the unread orders a run reads: the store's runs since the epoch, at the interval it is read at. Counted in
    // six hours for a store read every twelve, every second block would never be asked.
    internal static long Rotation(DateTimeOffset now, int intervalSeconds) => now.ToUnixTimeSeconds() / Math.Max(1, intervalSeconds);
    private const int DefaultIntervalSeconds = 21_600;

    // A refusal of one order (not found, refused, an answer that cannot be read) does not stop the others; a quota,
    // network, server or credential failure does, as the next order would meet it too.
    internal static bool OrderOnly(AdapterError error) =>
        error.Class is AdapterErrorClass.NotFound or AdapterErrorClass.Validation or AdapterErrorClass.ContractViolation or AdapterErrorClass.BusinessConflict;

    // The id a movement is stored under. Pazarama sends a sale and its refund under one trxCode (live 23 Nov-7 Dec 2026:
    // orders 674000002 and 739000001 listed "Satış" +725 and "İade" −725 with the same code; the refund, read last, was
    // written over the sale and the sale's allowance was lost). A refund (a negative amount, filed RETURN by Fill) is
    // kept under "{code}:RETURN", as n11's return lines are (N11SettlementSyncJobHandler.ExternalId); a sale keeps the
    // bare code, so a row a refund overwrote turns back into its sale on the next read and the refund is added beside it.
    internal static string Key(RemoteFinanceTransaction movement) =>
        movement.Amount < 0 ? $"{Short(movement.TransactionCode, 120)}:RETURN" : Short(movement.TransactionCode, 128)!;

    // The keys of one order's movements, in their order, each with the single key of its kind (Key). A code with one sale
    // and at most one refund keeps those keys: every row stored so far (one movement of a kind per code) keeps its id.
    // When Pazarama lists two or more movements of one kind under one code (two partial refunds, instalments), each gets
    // "{single}:{part}": its trxId when it sent one of its own (not the code itself), else its Istanbul transaction day
    // and instalment number ("20261106-0"); movements alike in all of these are numbered in a fixed order (date,
    // instalment, amount, allowance, then the answer's order: only a movement identical in all of them moves), "#2"...
    // The row stored under the single key while the code had one such movement is renamed into the group by the handler.
    internal static List<(string Key, string Single)> Keys(IReadOnlyList<RemoteFinanceTransaction> movements)
    {
        var keys = new (string Key, string Single)[movements.Count];
        foreach (var group in movements.Select((movement, index) => (Movement: movement, Index: index)).GroupBy(x => (x.Movement.TransactionCode, Refund: x.Movement.Amount < 0)))
        {
            var single = Key(group.First().Movement);
            if (group.Count() == 1)
            {
                keys[group.First().Index] = (single, single);
                continue;
            }
            var stem = group.Key.Refund ? $"{Short(group.Key.TransactionCode, 60)}:RETURN" : Short(group.Key.TransactionCode, 60)!;
            var used = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (movement, index) in group.OrderBy(x => x.Movement.TransactionDate).ThenBy(x => x.Movement.Installments).ThenBy(x => x.Movement.Amount)
                         .ThenBy(x => x.Movement.Allowance).ThenBy(x => x.Index))
            {
                var part = !string.IsNullOrWhiteSpace(movement.MovementId) && !string.Equals(movement.MovementId.Trim(), group.Key.TransactionCode, StringComparison.Ordinal)
                    ? Short(movement.MovementId.Trim(), 50)!
                    : $"{movement.TransactionDate.ToOffset(TurkeyTime.Offset):yyyyMMdd}-{movement.Installments.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
                var key = $"{stem}:{part}";
                for (var number = 2; !used.Add(key); number++) key = $"{stem}:{part}#{number.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
                keys[index] = (key, single);
            }
        }
        return [.. keys];
    }

    // The code a stored id starts with (codes carry no ':'), cut as Keys cuts it.
    internal static string CodeOf(string externalId) => Short(externalId.Split(':')[0], 60)!;

    // Whether a stored id is a refund's: "{code}:RETURN…", or a bare code holding a refund (stored before 7 Dec 2026).
    private static bool RefundRow(MarketplaceFinanceTransaction row) =>
        row.ExternalId.Contains(":RETURN", StringComparison.Ordinal) || !row.ExternalId.Contains(':', StringComparison.Ordinal) && row.Category == MarketplaceFinanceCategories.Return;

    // A row of the order, not taken by another movement of this answer nor stored under one of its keys, of the same code
    // and kind as the movement: the one stored for it under another key. The closest first: same day and amount, same
    // amount, same day, then the oldest. Null when there is none.
    internal static MarketplaceFinanceTransaction? Adoptable(IEnumerable<MarketplaceFinanceTransaction> own, IReadOnlySet<Guid> matched, IReadOnlySet<string> reserved, string single, RemoteFinanceTransaction movement)
    {
        var code = CodeOf(single);
        var refund = movement.Amount < 0;
        var amount = Math.Abs(movement.Amount);
        var day = movement.TransactionDate.ToUniversalTime();
        return own.Where(row => !matched.Contains(row.Id) && !reserved.Contains(row.ExternalId) && CodeOf(row.ExternalId) == code && RefundRow(row) == refund)
            .OrderByDescending(row => (row.Credit + row.Debt == amount ? 2 : 0) + (row.TransactionDate == day ? 1 : 0))
            .ThenBy(row => row.FirstSeenAt).ThenBy(row => row.ExternalId, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    // A stored movement the latest complete answer for its order no longer lists (B14A-01 review, 7 Dec 2026): it may
    // have been withdrawn or replaced, or Pazarama may list it again; that is not known. It is neither deleted nor counted:
    // it leaves the Hakediş balance, its payout days and cargo debts (PayoutBuilder.Counts) and makes the order's real
    // commission unknown in the reports (estimated instead), and PAZARAMA_FINANCE_MOVEMENT_NOT_LISTED names it. Listed
    // again (by its key or adopted), Fill clears the mark and it counts as before.
    internal const string NotListed = "NOT_LISTED";
    internal const string NotListedCode = "PAZARAMA_FINANCE_MOVEMENT_NOT_LISTED";

    internal static string NotListedKey(Guid connectionId) => $"pazarama-finance-not-listed:{connectionId:N}";

    private async Task RecordNotListedAsync(Guid tenantId, Guid connectionId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var rows = await db.MarketplaceFinanceTransactions.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Source == Source && x.TransactionSubType == NotListed)
            .OrderBy(x => x.OrderNumber).ThenBy(x => x.ExternalId)
            .Select(x => new { x.OrderNumber, x.ExternalId, x.TransactionType, x.SellerRevenue })
            .ToListAsync(cancellationToken);
        if (rows.Count == 0)
        {
            await ResolveIssueAsync(tenantId, NotListedKey(connectionId), now, cancellationToken);
            return;
        }
        var lira = System.Globalization.CultureInfo.GetCultureInfo("tr-TR");
        var named = string.Join(", ", rows.Take(10).Select(x => $"sipariş {x.OrderNumber} {x.TransactionType} ({x.ExternalId}, hakediş {(x.SellerRevenue ?? 0m).ToString("N2", lira)} TL)"));
        await UpsertIssueAsync(tenantId, NotListedKey(connectionId),
            $"Pazarama {rows.Count} finans hareketini artık listelemiyor: {named}{(rows.Count > 10 ? " ve diğerleri" : "")}. Bu hareketler silinmedi; hakediş bakiyesine, ödeme günlerine ve sipariş komisyonuna katılmıyor. Pazarama yeniden listelerse kendiliğinden geri gelir; Pazarama panelinden kontrol edin.",
            now, cancellationToken, NotListedCode);
    }

    // A sale credits the seller and a refund debits it; the commission is kept as the cost to the seller (Pazarama
    // sends it negative on a sale, positive when a refund gives it back), as the payout takes it off; null when the
    // movement did not send it (the reports then estimate the order's commission).
    internal static void Fill(MarketplaceFinanceTransaction row, RemoteFinanceTransaction movement, string orderNumber, DateTimeOffset now)
    {
        row.TransactionType = Short(movement.Status, 200);
        row.Category = movement.Amount < 0 ? MarketplaceFinanceCategories.Return : MarketplaceFinanceCategories.Sale;
        row.TransactionDate = movement.TransactionDate.ToUniversalTime();
        row.OrderNumber = orderNumber;
        row.Credit = Math.Max(0m, movement.Amount);
        row.Debt = Math.Max(0m, -movement.Amount);
        row.CommissionAmount = -movement.Commission;
        row.SellerRevenue = movement.Allowance;
        row.PaymentDate = movement.TransferredDate?.ToUniversalTime();
        row.RawJson = JsonSerializer.Serialize(movement);
        // Listed: whatever a former answer left out, it counts again.
        row.TransactionSubType = null;
        row.UpdatedAt = now;
    }

    internal static string FailureKey(Guid connectionId) => $"pazarama-finance:{connectionId:N}";

    // ISLEYICI-12 point 5: issues go through the shared IssueRecorder, as before cut to 1,000 characters, a resolve
    // stamping ResolvedAt and LastSeenAt.
    private Task UpsertIssueAsync(Guid tenantId, string key, string summary, DateTimeOffset now, CancellationToken cancellationToken, string code = FailureCode) =>
        new IssueRecorder(db).RecordAsync(tenantId, key, code, Short(summary, 1000)!, now, cancellationToken);

    private Task ResolveIssueAsync(Guid tenantId, string key, DateTimeOffset now, CancellationToken cancellationToken) =>
        new IssueRecorder(db).ResolveAsync(tenantId, key, now, cancellationToken, IssueResolveStamps.ResolvedAt | IssueResolveStamps.LastSeenAt);

    private int Setting(string name, int fallback, int minimum, int maximum) =>
        Math.Clamp(configuration.GetValue($"MarketplaceSync:PazaramaFinance:{name}", fallback), minimum, maximum);

    private static string? Short(string? value, int length) => TextValues.Truncate(value, length);
}
