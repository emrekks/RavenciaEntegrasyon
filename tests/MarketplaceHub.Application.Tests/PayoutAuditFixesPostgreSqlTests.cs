using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Pazarama;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using MarketplaceHub.Infrastructure.Jobs.Handlers;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The Hakediş findings of the read-only review of 7 Dec 2026 against PostgreSQL: the finance reads store and refresh
// what the marketplaces list (B14A-01, -02, -14) and the payout view places a fee invoice by its cargo (B14A-11).
[Collection("postgres-integration")]
public sealed class PayoutAuditFixesPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    // Monday 7 Dec 2026 12:00 Istanbul.
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 9, 0, 0, TimeSpan.Zero);
    private const string Code = "26304OYNJ07139258";

    // B14A-01: live, order 674544454 kept only the refund under the shared trxCode. The next read turns that row back
    // into the sale and adds the refund beside it; a further read changes nothing.
    [PostgreSqlFact]
    public async Task A_pazarama_refund_written_over_its_sale_is_split_by_the_next_read()
    {
        var (tenant, connection) = await SeedAsync("PAZARAMA", "pzr-split");
        try
        {
            await using (var seed = fixture.CreateContext())
            {
                seed.Orders.Add(NewOrder(tenant.Id, connection.Id, "674544454", Now.AddDays(-37), "RETURNED"));
                // The row as it stands live: the refund under the bare code.
                seed.MarketplaceFinanceTransactions.Add(new MarketplaceFinanceTransaction
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenant.Id,
                    ConnectionId = connection.Id,
                    PlatformCode = "PAZARAMA",
                    Source = PazaramaFinanceSyncJobHandler.Source,
                    ExternalId = Code,
                    RequestedType = PazaramaFinanceSyncJobHandler.RequestedType,
                    TransactionType = "İade",
                    Category = MarketplaceFinanceCategories.Return,
                    TransactionDate = new DateTimeOffset(2026, 11, 5, 21, 0, 0, TimeSpan.Zero),
                    OrderNumber = "674544454",
                    Debt = 725m,
                    CommissionAmount = -104.40m,
                    SellerRevenue = -614.01m,
                    PaymentDate = new DateTimeOffset(2026, 12, 13, 21, 0, 0, TimeSpan.Zero),
                    RawJson = "{}",
                    FirstSeenAt = Now.AddDays(-20),
                    UpdatedAt = Now.AddDays(-1)
                });
                await seed.SaveChangesAsync();
            }
            var port = new PazaramaPort();

            var first = await RunPazaramaAsync(tenant.Id, connection.Id, port);
            Assert.True(first.Result.Succeeded, first.Result.ErrorSummary);
            Assert.Equal((1, 1), (first.Telemetry.Inserted, first.Telemetry.Updated));
            var rows = await PazaramaRowsAsync(tenant.Id);
            Assert.Equal([Code, $"{Code}:RETURN"], rows.Select(x => x.ExternalId));
            Assert.Equal(("Satış", MarketplaceFinanceCategories.Sale, 725m, 0m, 493.41m), (rows[0].TransactionType, rows[0].Category, rows[0].Credit, rows[0].Debt, rows[0].SellerRevenue));
            Assert.Equal(("İade", MarketplaceFinanceCategories.Return, 0m, 725m, -614.01m), (rows[1].TransactionType, rows[1].Category, rows[1].Credit, rows[1].Debt, rows[1].SellerRevenue));

            var second = await RunPazaramaAsync(tenant.Id, connection.Id, port);
            Assert.True(second.Result.Succeeded, second.Result.ErrorSummary);
            Assert.Equal(0, second.Telemetry.Inserted);
            var again = await PazaramaRowsAsync(tenant.Id);
            Assert.Equal(rows.Select(x => (x.ExternalId, x.RawJson, x.SellerRevenue)), again.Select(x => (x.ExternalId, x.RawJson, x.SellerRevenue)));

            // The Hakediş counts the sale, the refund and the refund's cargo debt: 493.41 − 614.01 − 224.66.
            await using var db = fixture.CreateContext();
            var lines = (await new PayoutsService(db, new FixedClock(Now)).LinesAsync(tenant.Id, new PayoutQuery([], null, false),
                new PayoutLinesQuery(null, null, null, null, "674544454", 0), CancellationToken.None)).Value!;
            Assert.Equal(3, lines.TotalCount);
            Assert.Equal(-345.26m, lines.Net);
        }
        finally
        {
            await CleanAsync(tenant.Id);
        }
    }

    // Review follow-up of B14A-01: an order whose one partial refund was stored under "{code}:RETURN" gets a second partial
    // refund under the same code. The stored refund is renamed into the pair (same row), the new one is added: three rows,
    // never a stale fourth; a further read changes nothing.
    [PostgreSqlFact]
    public async Task A_second_pazarama_partial_refund_under_one_code_renames_the_stored_one_and_adds_itself()
    {
        var (tenant, connection) = await SeedAsync("PAZARAMA", "pzr-partial");
        try
        {
            Guid storedRefund;
            await using (var seed = fixture.CreateContext())
            {
                seed.Orders.Add(NewOrder(tenant.Id, connection.Id, "674544454", Now.AddDays(-37), "DELIVERED"));
                var row = new MarketplaceFinanceTransaction
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenant.Id,
                    ConnectionId = connection.Id,
                    PlatformCode = "PAZARAMA",
                    Source = PazaramaFinanceSyncJobHandler.Source,
                    ExternalId = $"{Code}:RETURN",
                    RequestedType = PazaramaFinanceSyncJobHandler.RequestedType,
                    Category = MarketplaceFinanceCategories.Return,
                    OrderNumber = "674544454",
                    TransactionDate = new DateTimeOffset(2026, 11, 5, 21, 0, 0, TimeSpan.Zero),
                    Debt = 300m,
                    SellerRevenue = -250m,
                    RawJson = "{}",
                    FirstSeenAt = Now.AddDays(-20),
                    UpdatedAt = Now.AddDays(-1)
                };
                storedRefund = row.Id;
                seed.MarketplaceFinanceTransactions.Add(row);
                await seed.SaveChangesAsync();
            }
            var port = new PazaramaPort { Answer = """
                {"data":{"transactionList":[
                  {"orderId":674544454,"trxCode":"26304OYNJ07139258","amount":725,"commissionAmount":-104.39,"allowanceAmount":493.41,"status":"Satış","transactionDate":"2026-10-31T00:00:00","transferredDate":"2026-12-14T00:00:00"},
                  {"orderId":674544454,"trxCode":"26304OYNJ07139258","amount":-300,"commissionAmount":43.2,"allowanceAmount":-250,"status":"İade","transactionDate":"2026-11-06T00:00:00","transferredDate":"2026-12-14T00:00:00"},
                  {"orderId":674544454,"trxCode":"26304OYNJ07139258","amount":-200,"commissionAmount":28.8,"allowanceAmount":-170,"status":"İade","transactionDate":"2026-11-12T00:00:00","transferredDate":"2026-12-24T00:00:00"}]},
                 "success":true}
                """ };

            var first = await RunPazaramaAsync(tenant.Id, connection.Id, port);
            Assert.True(first.Result.Succeeded, first.Result.ErrorSummary);
            var rows = await PazaramaRowsAsync(tenant.Id);
            Assert.Equal([Code, $"{Code}:RETURN:20261106-0", $"{Code}:RETURN:20261112-0"], rows.Select(x => x.ExternalId));
            Assert.Equal(storedRefund, rows[1].Id);
            Assert.Equal([493.41m, -250m, -170m], rows.Select(x => x.SellerRevenue!.Value));

            var second = await RunPazaramaAsync(tenant.Id, connection.Id, port);
            Assert.True(second.Result.Succeeded, second.Result.ErrorSummary);
            Assert.Equal(0, second.Telemetry.Inserted);
            Assert.Equal(rows.Select(x => (x.Id, x.ExternalId, x.RawJson)), (await PazaramaRowsAsync(tenant.Id)).Select(x => (x.Id, x.ExternalId, x.RawJson)));
        }
        finally
        {
            await CleanAsync(tenant.Id);
        }
    }

    // A refund Pazarama says it has collected: the paid day keeps its sales' amount, and the day's records list the refund last,
    // outside their sum. A search adds up everything it finds.
    [PostgreSqlFact]
    public async Task A_collected_pazarama_refund_is_listed_on_its_paid_day_outside_the_day_s_amount()
    {
        var (tenant, connection) = await SeedAsync("PAZARAMA", "pzr-collected");
        try
        {
            var paidOn = new DateTimeOffset(2026, 12, 2, 21, 0, 0, TimeSpan.Zero);
            MarketplaceFinanceTransaction Row(string id, string word, decimal amount, decimal allowance, int day) => new()
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                ConnectionId = connection.Id,
                PlatformCode = "PAZARAMA",
                Source = PazaramaFinanceSyncJobHandler.Source,
                ExternalId = id,
                RequestedType = PazaramaFinanceSyncJobHandler.RequestedType,
                TransactionType = word,
                Category = amount < 0 ? MarketplaceFinanceCategories.Return : MarketplaceFinanceCategories.Sale,
                OrderNumber = "O-1",
                TransactionDate = new DateTimeOffset(2026, 11, day, 9, 0, 0, TimeSpan.Zero),
                PaymentDate = paidOn,
                Credit = Math.Max(0m, amount),
                Debt = Math.Max(0m, -amount),
                SellerRevenue = allowance,
                RawJson = "{}",
                FirstSeenAt = Now,
                UpdatedAt = Now
            };
            await using (var seed = fixture.CreateContext())
            {
                seed.MarketplaceFinanceTransactions.AddRange(Row("R1", "İade - Tahsil edildi", -725m, -614.01m, 3), Row("S1", "Ödeme Yapıldı", 725m, 488.60m, 10));
                await seed.SaveChangesAsync();
            }

            await using var db = fixture.CreateContext();
            var service = new PayoutsService(db, new FixedClock(Now));
            var scope = new PayoutQuery([], null, false);
            var past = Assert.Single((await service.SummaryAsync(tenant.Id, scope, CancellationToken.None)).Value!.Past);
            Assert.Equal((new DateOnly(2026, 12, 3), 488.60m, 1), (past.Day, past.Amount, past.Records));

            var day = (await service.LinesAsync(tenant.Id, scope, new PayoutLinesQuery(connection.Id, null, past.Day, past.Region, null, 0, past.Kind), CancellationToken.None)).Value!;
            Assert.Equal(["S1", "R1"], day.Items.Select(x => x.ExternalId));
            Assert.Equal((past.Amount, -614.01m, 2), (day.Net, day.Collected, day.TotalCount));

            var found = (await service.LinesAsync(tenant.Id, scope, new PayoutLinesQuery(null, null, null, null, "O-1", 0), CancellationToken.None)).Value!;
            Assert.Equal((488.60m - 614.01m, null), (found.Net, found.Collected));
        }
        finally
        {
            await CleanAsync(tenant.Id);
        }
    }

    private static string Answer(params string[] lines) =>
        $$"""{"data":{"transactionList":[{{string.Join(",", lines)}}]},"success":true}""";

    private const string SaleLine = """{"orderId":674544454,"trxCode":"26304OYNJ07139258","amount":725,"commissionAmount":-104.39,"allowanceAmount":493.41,"status":"Satış","transactionDate":"2026-10-31T00:00:00","transferredDate":"2026-12-14T00:00:00"}""";

    private static string RefundLine(int amount, decimal allowance, string day, string? trxId = null) =>
        $$"""{"orderId":674544454,"trxCode":"26304OYNJ07139258"{{(trxId is null ? "" : $",\"trxId\":\"{trxId}\"")}},"amount":{{-amount}},"commissionAmount":10,"allowanceAmount":{{allowance.ToString(System.Globalization.CultureInfo.InvariantCulture)}},"status":"İade","transactionDate":"{{day}}T00:00:00","transferredDate":"2026-12-24T00:00:00"}""";

    // Re-review of B14A-01: the stored rows of an order follow the latest complete answer in both directions. Two partial
    // refunds stored apart, then Pazarama lists one: the matching row is renamed to the single key, the other is marked
    // not listed (kept, out of every total, named in an issue) instead of standing beside a new double. Three reads are
    // stable; listed again, the row counts again and the issue closes. A trxId appearing later renames, never doubles.
    [PostgreSqlFact]
    public async Task Pazarama_rows_follow_the_latest_answer_when_a_code_carries_fewer_or_renamed_movements()
    {
        var (tenant, connection) = await SeedAsync("PAZARAMA", "pzr-shrink");
        try
        {
            await using (var seed = fixture.CreateContext())
            {
                seed.Orders.Add(NewOrder(tenant.Id, connection.Id, "674544454", Now.AddDays(-37), "DELIVERED"));
                await seed.SaveChangesAsync();
            }
            var port = new PazaramaPort { Answer = Answer(SaleLine, RefundLine(300, -250m, "2026-11-06"), RefundLine(200, -170m, "2026-11-12")) };
            Assert.True((await RunPazaramaAsync(tenant.Id, connection.Id, port)).Result.Succeeded);
            var two = await PazaramaRowsAsync(tenant.Id);
            Assert.Equal([Code, $"{Code}:RETURN:20261106-0", $"{Code}:RETURN:20261112-0"], two.Select(x => x.ExternalId));

            // Pazarama lists one refund now: three reads.
            port.Answer = Answer(SaleLine, RefundLine(300, -250m, "2026-11-06"));
            for (var read = 0; read < 3; read++)
            {
                var outcome = await RunPazaramaAsync(tenant.Id, connection.Id, port);
                Assert.True(outcome.Result.Succeeded, outcome.Result.ErrorSummary);
                Assert.Equal(0, outcome.Telemetry.Inserted);
                var rows = await PazaramaRowsAsync(tenant.Id);
                Assert.Equal([Code, $"{Code}:RETURN", $"{Code}:RETURN:20261112-0"], rows.Select(x => x.ExternalId));
                Assert.Equal(two[1].Id, rows[1].Id);
                Assert.Equal([null, null, PazaramaFinanceSyncJobHandler.NotListed], rows.Select(x => x.TransactionSubType));
                await using var db = fixture.CreateContext();
                var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.DedupeKey == PazaramaFinanceSyncJobHandler.NotListedKey(connection.Id));
                Assert.Equal((IssueStatus.Open, PazaramaFinanceSyncJobHandler.NotListedCode), (issue.Status, issue.Code));
                Assert.Contains($"{Code}:RETURN:20261112-0", issue.Summary, StringComparison.Ordinal);
                // The Hakediş counts the sale and the listed refund only (and its cargo debt: none sent).
                var lines = (await new PayoutsService(db, new FixedClock(Now)).LinesAsync(tenant.Id, new PayoutQuery([], null, false),
                    new PayoutLinesQuery(null, null, null, null, "674544454", 0), CancellationToken.None)).Value!;
                Assert.Equal((2, 243.41m), (lines.TotalCount, lines.Net));
            }

            // Listed again: the marked row counts again, the issue closes.
            port.Answer = Answer(SaleLine, RefundLine(300, -250m, "2026-11-06"), RefundLine(200, -170m, "2026-11-12"));
            Assert.True((await RunPazaramaAsync(tenant.Id, connection.Id, port)).Result.Succeeded);
            var back = await PazaramaRowsAsync(tenant.Id);
            Assert.Equal([Code, $"{Code}:RETURN:20261106-0", $"{Code}:RETURN:20261112-0"], back.Select(x => x.ExternalId));
            Assert.All(back, x => Assert.Null(x.TransactionSubType));
            Assert.Equal(two.Select(x => x.Id), back.Select(x => x.Id));

            // A trxId appears: the rows are renamed to it, nothing is added or marked.
            port.Answer = Answer(SaleLine, RefundLine(300, -250m, "2026-11-06", "t-b"), RefundLine(200, -170m, "2026-11-12", "t-a"));
            var renamed = await RunPazaramaAsync(tenant.Id, connection.Id, port);
            Assert.Equal(0, renamed.Telemetry.Inserted);
            var byId = (await PazaramaRowsAsync(tenant.Id)).ToDictionary(x => x.Id);
            Assert.Equal($"{Code}:RETURN:t-b", byId[two[1].Id].ExternalId);
            Assert.Equal($"{Code}:RETURN:t-a", byId[two[2].Id].ExternalId);
            Assert.All(byId.Values, x => Assert.Null(x.TransactionSubType));
            await using (var db = fixture.CreateContext())
                Assert.Equal(IssueStatus.Resolved, (await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.DedupeKey == PazaramaFinanceSyncJobHandler.NotListedKey(connection.Id))).Status);
        }
        finally
        {
            await CleanAsync(tenant.Id);
        }
    }

    // B14A-02: live, n11 remitted the settlement day 26 Nov 2026 on 3 Dec; the day was stored Wait_Remittance on 3 Dec
    // and, older than the seven recent days by its settlement day, never read again. Today 7 Dec it is read again.
    [PostgreSqlFact]
    public async Task An_n11_day_remitted_late_is_read_again_and_turns_success()
    {
        var (tenant, connection) = await SeedAsync("N11", "n11-late");
        var day = new DateOnly(2026, 11, 26);
        try
        {
            await using (var seed = fixture.CreateContext())
            {
                seed.MarketplaceFinanceTransactions.Add(new MarketplaceFinanceTransaction
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenant.Id,
                    ConnectionId = connection.Id,
                    PlatformCode = "N11",
                    Source = N11SettlementSyncJobHandler.Source,
                    ExternalId = N11SettlementSyncJobHandler.ExternalId("998877", day),
                    RequestedType = N11SettlementSyncJobHandler.RequestedType,
                    TransactionType = "Wait_Remittance",
                    Category = MarketplaceFinanceCategories.Sale,
                    TransactionDate = PayoutBuilder.DayStart(day),
                    OrderNumber = "o998877",
                    Credit = 599m,
                    Debt = 219.80m,
                    CommissionRate = 20.34m,
                    SellerRevenue = 379.20m,
                    PaymentDate = PayoutBuilder.DayStart(new DateOnly(2026, 12, 3)),
                    RawJson = N11Port.Raw,
                    FirstSeenAt = Now.AddDays(-4),
                    UpdatedAt = Now.AddDays(-4)
                });
                await seed.SaveChangesAsync();
            }
            var port = new N11Port(day, new DateOnly(2026, 12, 3));

            await using (var db = fixture.CreateContext())
            {
                var outcome = await new N11SettlementSyncJobHandler(db, port, new FixedClock(Now), new ConfigurationBuilder().Build())
                    .HandleAsync(new JobRequest(tenant.Id, connection.Id, MarketplaceJobTypes.N11SettlementSync, "{}", "test", null), CancellationToken.None);
                Assert.True(outcome.Result.Succeeded, outcome.Result.ErrorSummary);
                Assert.False(outcome.Result.Continues);
            }
            Assert.Contains(day, port.ItemReads);
            await using var check = fixture.CreateContext();
            var row = await check.MarketplaceFinanceTransactions.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
            Assert.Equal(("Success", 379.20m, PayoutBuilder.DayStart(new DateOnly(2026, 12, 3))), (row.TransactionType, row.SellerRevenue, row.PaymentDate));
        }
        finally
        {
            await CleanAsync(tenant.Id);
        }
    }

    // B14A-14: a stored WillBePaid record Hepsiburada no longer lists (neither WillBePaid nor Paid) is named in an issue,
    // left as it is. The issue stays open after the record's due day has left the window read (review follow-up: before,
    // it closed by itself while the record stayed in the balance as overdue); listed again (paid), it is resolved.
    [PostgreSqlFact]
    public async Task A_hepsiburada_will_be_paid_record_no_longer_listed_is_named_and_kept()
    {
        var (tenant, connection) = await SeedAsync("HEPSIBURADA", "hb-dropped");
        try
        {
            await using (var seed = fixture.CreateContext())
            {
                seed.MarketplaceFinanceTransactions.AddRange(
                    HepsiburadaRow(tenant.Id, connection.Id, "HB-DROP", Now.AddDays(8)),
                    HepsiburadaRow(tenant.Id, connection.Id, "HB-KEPT", Now.AddDays(8)),
                    // Due after the window read (90 days ahead): not asked for, says nothing.
                    HepsiburadaRow(tenant.Id, connection.Id, "HB-LATER", Now.AddDays(120)));
                await seed.SaveChangesAsync();
            }
            var port = new HepsiburadaPort { WillBePaid = ["HB-KEPT"] };

            var first = await RunHepsiburadaAsync(tenant.Id, connection.Id, port);
            Assert.True(first.Result.Succeeded, first.Result.ErrorSummary);
            await using (var db = fixture.CreateContext())
            {
                var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.DedupeKey == HepsiburadaFinanceSyncJobHandler.DroppedKey(connection.Id));
                Assert.Equal((IssueStatus.Open, HepsiburadaFinanceSyncJobHandler.DroppedCode), (issue.Status, issue.Code));
                Assert.Contains("HB-DROP", issue.Summary, StringComparison.Ordinal);
                Assert.DoesNotContain("HB-KEPT", issue.Summary, StringComparison.Ordinal);
                Assert.DoesNotContain("HB-LATER", issue.Summary, StringComparison.Ordinal);
                // Nothing is deleted or changed: unknown stays unknown.
                var dropped = await db.MarketplaceFinanceTransactions.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ExternalId == "HB-DROP");
                Assert.Equal(("WillBePaid", 100m, Now.AddDays(-30)), (dropped.TransactionSubType, dropped.Credit, dropped.UpdatedAt));
            }

            // 80 days on, its due day lies before the 60-day window: still named, still open.
            var later = await RunHepsiburadaAsync(tenant.Id, connection.Id, port, Now.AddDays(80));
            Assert.True(later.Result.Succeeded, later.Result.ErrorSummary);
            await using (var db = fixture.CreateContext())
            {
                var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.DedupeKey == HepsiburadaFinanceSyncJobHandler.DroppedKey(connection.Id));
                Assert.Equal(IssueStatus.Open, issue.Status);
                Assert.Contains("HB-DROP", issue.Summary, StringComparison.Ordinal);
            }

            port.Paid = ["HB-DROP"];
            var second = await RunHepsiburadaAsync(tenant.Id, connection.Id, port);
            Assert.True(second.Result.Succeeded, second.Result.ErrorSummary);
            await using (var db = fixture.CreateContext())
            {
                var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.DedupeKey == HepsiburadaFinanceSyncJobHandler.DroppedKey(connection.Id));
                Assert.Equal(IssueStatus.Resolved, issue.Status);
                Assert.Equal("Paid", (await db.MarketplaceFinanceTransactions.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ExternalId == "HB-DROP")).TransactionSubType);
            }
        }
        finally
        {
            await CleanAsync(tenant.Id);
        }
    }

    // B14A-11: live 6 Dec 2026, an Avrupa cargo invoice of 2 Bulgarian parcels (196.68) and the 26.38 platform fee billed
    // with it on the Türkiye account. The fee stands in Avrupa in the summary, in its day's lines and when searched alone.
    [PostgreSqlFact]
    public async Task An_avrupa_parcels_platform_fee_is_placed_by_its_cargo_invoice_in_the_view()
    {
        var (tenant, connection) = await SeedAsync("TRENDYOL", "ty-fee-region");
        var billed = new DateTimeOffset(2026, 12, 6, 21, 31, 0, TimeSpan.Zero);
        try
        {
            await using (var seed = fixture.CreateContext())
            {
                seed.MarketplaceFinanceTransactions.AddRange(
                    TrendyolRow(tenant.Id, connection.Id, "S-1", TrendyolFinanceRequestContract.Settlements, "Sale", MarketplaceFinanceCategories.Sale, 0m, billed.AddDays(-20), "EU-1", "Bulgaristan", "CEE-OLD"),
                    TrendyolRow(tenant.Id, connection.Id, "S-2", TrendyolFinanceRequestContract.Settlements, "Sale", MarketplaceFinanceCategories.Sale, 0m, billed.AddDays(-20), "EU-2", "Bulgaristan", "CEE-OLD"),
                    TrendyolRow(tenant.Id, connection.Id, "K-BG", TrendyolFinanceRequestContract.OtherFinancials, "Kargo Fatura", MarketplaceFinanceCategories.Cargo, 196.68m, billed),
                    TrendyolRow(tenant.Id, connection.Id, "F-2", TrendyolFinanceRequestContract.OtherFinancials, "Platform Hizmet Bedeli", MarketplaceFinanceCategories.ServiceFee, 26.38m, billed.AddMinutes(6)));
                seed.MarketplaceCargoInvoiceItems.AddRange(
                    new MarketplaceCargoInvoiceItem { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, InvoiceSerialNumber = "K-BG", LineNo = 1, OrderNumber = "EU-1", Amount = 98.34m, RawJson = "{}", FetchedAt = billed },
                    new MarketplaceCargoInvoiceItem { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, InvoiceSerialNumber = "K-BG", LineNo = 2, OrderNumber = "EU-2", Amount = 98.34m, RawJson = "{}", FetchedAt = billed });
                seed.MarketplacePayoutOrders.AddRange(
                    new MarketplacePayoutOrder { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, PlatformCode = "TRENDYOL", ExternalId = "CEE-OLD", Amount = 0m, PayoutDate = new DateTimeOffset(2026, 11, 23, 3, 5, 0, TimeSpan.Zero), RegionCode = "CEE", RegionName = "Avrupa", RawJson = "{}", FirstSeenAt = Now, UpdatedAt = Now, LinesReadAt = Now },
                    new MarketplacePayoutOrder { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, PlatformCode = "TRENDYOL", ExternalId = "TR-OLD", Amount = 0m, PayoutDate = new DateTimeOffset(2026, 12, 3, 1, 21, 0, TimeSpan.Zero), RegionCode = "TR", RegionName = "Türkiye, Körfez", RawJson = "{}", FirstSeenAt = Now, UpdatedAt = Now, LinesReadAt = Now });
                await seed.SaveChangesAsync();
            }
            await using var db = fixture.CreateContext();
            var service = new PayoutsService(db, new FixedClock(Now));
            var scope = new PayoutQuery([], null, false);

            var view = (await service.SummaryAsync(tenant.Id, scope, CancellationToken.None)).Value!;
            var europe = Assert.Single(view.Upcoming, group => group.Region == PayoutBuilder.Europe);
            Assert.Equal((new DateOnly(2026, 12, 28), -223.06m, 2), (europe.Day, europe.Amount, europe.Records));
            Assert.DoesNotContain(view.Upcoming, group => group.Region == PayoutBuilder.TrGulf);

            var day = (await service.LinesAsync(tenant.Id, scope, new PayoutLinesQuery(null, null, new DateOnly(2026, 12, 28), PayoutBuilder.Europe, null, 0), CancellationToken.None)).Value!;
            Assert.Equal(["K-BG", "F-2"], day.Items.Select(line => line.ExternalId));
            var alone = Assert.Single((await service.LinesAsync(tenant.Id, scope, new PayoutLinesQuery(null, null, null, null, "F-2", 0), CancellationToken.None)).Value!.Items);
            Assert.Equal(PayoutBuilder.Europe, alone.Region);
        }
        finally
        {
            await CleanAsync(tenant.Id);
        }
    }

    private static MarketplaceFinanceTransaction TrendyolRow(Guid tenantId, Guid connectionId, string id, string source, string type, string category, decimal debt, DateTimeOffset billed,
        string? order = null, string country = "Türkiye", string? payout = null) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = connectionId,
            PlatformCode = "TRENDYOL",
            Source = source,
            ExternalId = id,
            InvoiceNumber = source == TrendyolFinanceRequestContract.OtherFinancials ? id : null,
            RequestedType = source == TrendyolFinanceRequestContract.OtherFinancials ? TrendyolFinanceCategorizer.DeductionInvoices : type,
            TransactionType = type,
            Category = category,
            TransactionDate = billed,
            OrderNumber = order,
            Debt = debt,
            Credit = source == TrendyolFinanceRequestContract.Settlements ? 100m : 0m,
            SellerRevenue = source == TrendyolFinanceRequestContract.Settlements ? 80m : null,
            PaymentOrderId = payout,
            PaymentDate = billed.AddDays(-1),
            Country = country,
            Affiliate = "TRENDYOLTR",
            RawJson = "{}",
            FirstSeenAt = Now,
            UpdatedAt = Now
        };

    private static MarketplaceFinanceTransaction HepsiburadaRow(Guid tenantId, Guid connectionId, string id, DateTimeOffset due) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        ConnectionId = connectionId,
        PlatformCode = "HEPSIBURADA",
        Source = HepsiburadaFinanceSyncJobHandler.Source,
        ExternalId = id,
        RequestedType = "Payment",
        TransactionType = "Payment",
        TransactionSubType = "WillBePaid",
        Category = MarketplaceFinanceCategories.Sale,
        TransactionDate = due.AddDays(-20),
        OrderNumber = $"o-{id}",
        Credit = 100m,
        PaymentDate = due,
        RawJson = HepsiburadaPort.Raw(id, "WillBePaid"),
        FirstSeenAt = Now.AddDays(-30),
        UpdatedAt = Now.AddDays(-30)
    };

    private static Order NewOrder(Guid tenantId, Guid connectionId, string number, DateTimeOffset orderedAt, string status) => new Order
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        ConnectionId = connectionId,
        ExternalOrderId = number,
        OrderNumber = number,
        Currency = "TRY",
        OrderedAt = orderedAt,
        LastRemoteModifiedAt = orderedAt,
        CustomerSnapshotJson = "{}",
        ShipmentAddressSnapshotJson = "{}",
        InvoiceAddressSnapshotJson = "{}",
        DerivedStatus = status,
        CreatedAt = orderedAt,
        UpdatedAt = orderedAt,
        Version = 1
    }.Derived();

    private async Task<(Tenant Tenant, PlatformConnection Connection)> SeedAsync(string platform, string code)
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}"[..20], DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = Now, UpdatedAt = Now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platform, Environment = "PRODUCTION", DisplayName = code, ExternalStoreId = $"s-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1" };
        await using var seed = fixture.CreateContext();
        seed.Tenants.Add(tenant);
        seed.PlatformConnections.Add(connection);
        await seed.SaveChangesAsync();
        return (tenant, connection);
    }

    private async Task CleanAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.MarketplaceCargoInvoiceItems.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.MarketplaceFinanceTransactions.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.MarketplacePayoutOrders.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.SyncCursors.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OperationalIssues.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Orders.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(row => row.Id == tenantId).ExecuteDeleteAsync();
    }

    private async Task<JobOutcome> RunPazaramaAsync(Guid tenantId, Guid connectionId, PazaramaPort port)
    {
        await using var db = fixture.CreateContext();
        return await new PazaramaFinanceSyncJobHandler(db, port, new FixedClock(Now), new ConfigurationBuilder().Build())
            .HandleAsync(new JobRequest(tenantId, connectionId, MarketplaceJobTypes.PazaramaFinanceSync, "{}", "test", null), CancellationToken.None);
    }

    private async Task<List<MarketplaceFinanceTransaction>> PazaramaRowsAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        return await db.MarketplaceFinanceTransactions.AsNoTracking().Where(x => x.TenantId == tenantId).OrderBy(x => x.ExternalId).ToListAsync();
    }

    private async Task<JobOutcome> RunHepsiburadaAsync(Guid tenantId, Guid connectionId, HepsiburadaPort port, DateTimeOffset? at = null)
    {
        await using var db = fixture.CreateContext();
        return await new HepsiburadaFinanceSyncJobHandler(db, port, new FixedClock(at ?? Now), new ConfigurationBuilder().Build())
            .HandleAsync(new JobRequest(tenantId, connectionId, MarketplaceJobTypes.HepsiburadaFinanceSync, "{}", "test", null), CancellationToken.None);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    // Pazarama answers the returned order with its sale and its refund under one trxCode, as live.
    private sealed class PazaramaPort : IOrderFinancePort
    {
        public string Answer { get; set; } = PayoutAuditFixesTests.ReturnedOrderAnswer;

        public Task<AdapterResult<RemoteOrderFinance>> GetOrderFinanceAsync(AdapterContext context, string orderNumber, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
        {
            using var document = JsonDocument.Parse(Answer);
            return Task.FromResult(AdapterResult<RemoteOrderFinance>.Success(PazaramaFinanceMapper.Finance(document.RootElement, long.Parse(orderNumber, System.Globalization.CultureInfo.InvariantCulture))));
        }
    }

    // n11 lists the settlement day paid now, with the line stored while it waited.
    private sealed class N11Port(DateOnly day, DateOnly remitted) : IN11SettlementPort
    {
        public const string Raw = """{"orderItemId":"998877"}""";
        public List<DateOnly> ItemReads { get; } = [];

        public Task<AdapterResult<RemoteSettlementDayPage>> GetSettlementDaysAsync(AdapterContext context, DateOnly start, DateOnly end, int page, CancellationToken cancellationToken)
        {
            List<RemoteSettlementDay> days = day >= start && day <= end ? [new(day, remitted, "Success", 599m, 219.80m, 379.20m)] : [];
            return Task.FromResult(AdapterResult<RemoteSettlementDayPage>.Success(new(days, page, 1)));
        }

        public Task<AdapterResult<RemoteSettlementItemPage>> GetSettlementItemsAsync(AdapterContext context, DateOnly asked, int page, CancellationToken cancellationToken)
        {
            ItemReads.Add(asked);
            List<RemoteSettlementItem> items = asked == day
                ? [new("998877", "o998877", 20.34m, 0m, 0m, 0m, 0m, 219.80m, 599m, 379.20m, null, day, remitted, remitted, Raw)]
                : [];
            return Task.FromResult(AdapterResult<RemoteSettlementItemPage>.Success(new(items, page, 1, "Success")));
        }
    }

    // Every window answers the ids named, waiting or paid.
    private sealed class HepsiburadaPort : IHepsiburadaFinancePort
    {
        public string[] WillBePaid { get; set; } = [];
        public string[] Paid { get; set; } = [];

        public static string Raw(string id, string status) => $$"""{"id":"{{id}}","status":"{{status}}"}""";

        public Task<AdapterResult<RemoteFinanceRecordPage>> GetFinanceRecordsAsync(AdapterContext context, string status, bool byDueDate, DateTimeOffset start, DateTimeOffset end, int offset, CancellationToken cancellationToken)
        {
            var due = Now.AddDays(8);
            var items = (status == "WillBePaid" ? WillBePaid : Paid)
                .Select(id => new RemoteFinanceRecord(id, "Payment", "Payment", status, $"o-{id}", null, null, null, 100m, 100m, "TRY", true, due.AddDays(-20), null, due,
                    status == "Paid" ? Now.AddDays(-1) : null, Raw(id, status)))
                .ToList();
            return Task.FromResult(AdapterResult<RemoteFinanceRecordPage>.Success(new(items, items.Count)));
        }
    }
}
