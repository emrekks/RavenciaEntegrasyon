using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using MarketplaceHub.Infrastructure.Jobs.Handlers;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

[Collection("postgres-integration")]
public sealed class TrendyolFinanceSyncPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Now = new(2026, 10, 23, 12, 0, 0, TimeSpan.Zero);

    [PostgreSqlFact]
    public async Task A_backfill_runs_in_slices_and_a_second_run_stores_nothing_twice()
    {
        var (tenantId, connectionId) = await SeedAsync("fin-backfill");
        try
        {
            var port = new FakeFinancePort();
            var slices = 0;
            JobOutcome outcome;
            do
            {
                outcome = await RunAsync(tenantId, connectionId, port, Now);
                slices++;
            }
            while (outcome.Result.Continues && slices < 10);
            Assert.True(outcome.Result.Succeeded, outcome.Result.ErrorSummary);
            // 90 days in 15-day windows, two windows a slice.
            Assert.Equal(3, slices);

            await using (var db = fixture.CreateContext())
            {
                var state = await db.MarketplaceFinanceSyncStates.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId);
                Assert.Equal(Now.AddDays(-90), state.CoveredFrom);
                Assert.Equal(Now, state.CoveredThrough);
                Assert.Equal(Now, state.LastSyncedAt);
                Assert.Equal(20, await db.MarketplaceFinanceTransactions.CountAsync(x => x.TenantId == tenantId && x.Source != MarketplaceFinanceSources.MoneyMovements));
                Assert.Equal(10, await db.MarketplaceFinanceTransactions.CountAsync(x => x.TenantId == tenantId && x.Category == MarketplaceFinanceCategories.Cargo));
                Assert.Equal(20, await db.MarketplaceCargoInvoiceItems.CountAsync(x => x.TenantId == tenantId));
            }

            // The next day's run reads the last three days again: the record two days back is neither added twice nor
            // changed, and its cargo lines are not read again.
            var cargoReads = port.CargoReads;
            outcome = await RunAsync(tenantId, connectionId, port, Now.AddDays(1));
            Assert.True(outcome.Result.Succeeded, outcome.Result.ErrorSummary);
            Assert.Equal(2, outcome.Telemetry.Received);
            Assert.Equal(0, outcome.Telemetry.Inserted);
            Assert.Equal(0, outcome.Telemetry.Updated);
            await using (var db = fixture.CreateContext())
            {
                Assert.Equal(20, await db.MarketplaceFinanceTransactions.CountAsync(x => x.TenantId == tenantId && x.Source != MarketplaceFinanceSources.MoneyMovements));
                Assert.Equal(20, await db.MarketplaceCargoInvoiceItems.CountAsync(x => x.TenantId == tenantId));
                Assert.Equal(Now.AddDays(1), (await db.MarketplaceFinanceSyncStates.AsNoTracking().SingleAsync(x => x.TenantId == tenantId)).LastSyncedAt);
            }
            Assert.Equal(cargoReads, port.CargoReads);
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    // 02-4: a cargo invoice whose lines answer without a list waits alone behind one issue; the other invoices and the dates are
    // stored and the job succeeds. It is asked again a day later, also when its record has left the dates read.
    [PostgreSqlTheory]
    [InlineData("CONTRACT")]
    [InlineData("PAGE_CAP")]
    public async Task A_cargo_invoice_without_readable_lines_holds_back_only_itself(string failure)
    {
        var (tenantId, connectionId) = await SeedAsync("fin-cargo-held");
        try
        {
            var serial = $"INV-{Now.AddDays(-40).AddHours(1):yyyyMMdd}";
            var port = new FakeFinancePort { FailCargoOf = serial, FailCargoWith = failure };
            async Task<(IssueStatus Status, int Lines, int LinesOfIt)> ReadAsync(DateTimeOffset now)
            {
                JobOutcome outcome;
                var slices = 0;
                do outcome = await RunAsync(tenantId, connectionId, port, now); while (outcome.Result.Continues && ++slices < 10);
                Assert.True(outcome.Result.Succeeded, outcome.Result.ErrorSummary);
                await using var db = fixture.CreateContext();
                Assert.Equal(now, (await db.MarketplaceFinanceSyncStates.AsNoTracking().SingleAsync(x => x.TenantId == tenantId)).CoveredThrough);
                var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.Code == TrendyolFinanceSyncJobHandler.CargoLinesFailureCode);
                Assert.Equal(TrendyolFinanceSyncJobHandler.CargoLinesKey(connectionId, serial), issue.DedupeKey);
                return (issue.Status, await db.MarketplaceCargoInvoiceItems.CountAsync(x => x.TenantId == tenantId), await db.MarketplaceCargoInvoiceItems.CountAsync(x => x.TenantId == tenantId && x.InvoiceSerialNumber == serial));
            }

            Assert.Equal((IssueStatus.Open, 18, 0), await ReadAsync(Now));
            var asked = port.FailedCargoReads;
            Assert.Equal((IssueStatus.Open, 18, 0), await ReadAsync(Now.AddHours(6)));
            Assert.Equal(asked, port.FailedCargoReads);
            // The owner's "Görüldü" is a mark, not a state (SeenMarks): the invoice waits, is asked again and closes as before.
            await using (var db = fixture.CreateContext())
            {
                SeenMarks.Mark(await db.OperationalIssues.SingleAsync(x => x.TenantId == tenantId && x.Code == TrendyolFinanceSyncJobHandler.CargoLinesFailureCode), Now, null, "Sahip");
                await db.SaveChangesAsync();
            }
            Assert.Equal((IssueStatus.Open, 18, 0), await ReadAsync(Now.AddHours(7)));
            Assert.Equal(asked, port.FailedCargoReads);
            Assert.Equal((IssueStatus.Open, 18, 0), await ReadAsync(Now.AddHours(25)));
            Assert.Equal(asked + 1, port.FailedCargoReads);
            port.FailCargoOf = null;
            Assert.Equal((IssueStatus.Resolved, 20, 2), await ReadAsync(Now.AddHours(50)));
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    [PostgreSqlFact]
    public async Task A_window_that_fails_part_way_stores_nothing_of_it_and_opens_an_issue()
    {
        var (tenantId, connectionId) = await SeedAsync("fin-failure");
        try
        {
            // The second window's returns fail after its sales were read.
            var port = new FakeFinancePort { FailReturnsFrom = Now.AddDays(-75) };
            var outcome = await RunAsync(tenantId, connectionId, port, Now);
            Assert.False(outcome.Result.Succeeded);
            Assert.False(outcome.Result.Continues);

            await using var db = fixture.CreateContext();
            var state = await db.MarketplaceFinanceSyncStates.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId);
            // Only the first window is stored and covered.
            Assert.Equal(Now.AddDays(-75), state.CoveredThrough);
            Assert.Null(state.LastSyncedAt);
            Assert.NotNull(state.LastError);
            Assert.Equal(4, await db.MarketplaceFinanceTransactions.CountAsync(x => x.TenantId == tenantId));
            var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.DedupeKey == TrendyolFinanceSyncJobHandler.FailureKey(connectionId));
            Assert.Equal(IssueStatus.Open, issue.Status);
            Assert.Equal(TrendyolFinanceSyncJobHandler.FailureCode, issue.Code);
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    // ISLEYICI-7 (15 Nov 2026): a window whose pages pass the page cap is not written as read.
    [PostgreSqlFact]
    public async Task A_window_past_the_page_cap_is_not_written_and_opens_an_issue()
    {
        var (tenantId, connectionId) = await SeedAsync("fin-pagecap");
        try
        {
            var port = new FakeFinancePort { SalesTotalPages = 201 };
            var outcome = await RunAsync(tenantId, connectionId, port, Now);
            Assert.False(outcome.Result.Succeeded);
            Assert.Equal(TrendyolFinanceSyncJobHandler.PageCapCode, outcome.Result.ErrorCode);

            await using var db = fixture.CreateContext();
            var state = await db.MarketplaceFinanceSyncStates.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId);
            Assert.Null(state.CoveredThrough);
            Assert.Equal(0, await db.MarketplaceFinanceTransactions.CountAsync(x => x.TenantId == tenantId));
            var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.DedupeKey == TrendyolFinanceSyncJobHandler.FailureKey(connectionId));
            Assert.Equal(IssueStatus.Open, issue.Status);
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    [PostgreSqlFact]
    public async Task A_payout_is_stored_and_its_records_get_its_id_once_a_day_has_passed()
    {
        var (tenantId, connectionId) = await SeedAsync("fin-payout");
        try
        {
            var port = new FakeFinancePort();
            JobOutcome outcome;
            var slices = 0;
            do
            {
                outcome = await RunAsync(tenantId, connectionId, port, Now);
                slices++;
            }
            while (outcome.Result.Continues && slices < 10);
            Assert.True(outcome.Result.Succeeded, outcome.Result.ErrorSummary);

            await using (var db = fixture.CreateContext())
            {
                var payout = await db.MarketplacePayoutOrders.AsNoTracking().SingleAsync(x => x.TenantId == tenantId);
                Assert.Equal("PO-1", payout.ExternalId);
                Assert.Equal(78.5m, payout.Amount);
                Assert.Equal("TR", payout.RegionCode);
                Assert.Equal(Now, payout.LinesReadAt);
                var sale = await db.MarketplaceFinanceTransactions.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.ExternalId == $"sale-{Now.AddDays(-2):yyyyMMdd}");
                Assert.Equal("PO-1", sale.PaymentOrderId);
                Assert.Equal("Bulgaristan", sale.Country);
                Assert.Equal("TRENDYOLTR", sale.Affiliate);
                Assert.Equal("CIS-1", sale.InvoiceNumber);
                Assert.Equal(MarketplaceFinanceCategories.Sale, sale.Category);
                // The payout's own record is a money movement, apart from the statement's costs.
                var paid = await db.MarketplaceFinanceTransactions.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.ExternalId == "PAY-1");
                Assert.Equal(MarketplaceFinanceSources.MoneyMovements, paid.Source);
                Assert.Equal(MarketplaceFinanceCategories.Transfer, paid.Category);
                // Asked by payout id, Trendyol ignores the service-fee filter: it is not sent (4 Nov 2026).
                Assert.False(port.PayoutReadAskedSubType);
            }

            // Ten minutes later: the statement is not read again, the payout's records neither.
            var recordReads = port.PayoutRecordReads;
            outcome = await RunAsync(tenantId, connectionId, port, Now.AddMinutes(10));
            Assert.True(outcome.Result.Succeeded, outcome.Result.ErrorSummary);
            Assert.Equal(1, outcome.Telemetry.Requests);
            Assert.Equal(recordReads, port.PayoutRecordReads);
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    // B-9 (25 Nov 2026): the newest payout's records fail on every run (Trendyol does not know it); the older payout is
    // read all the same, and the failing one waits a day behind its issue instead of being asked again at once.
    // Closure audit (26 Nov 2026): a payout whose answer breaks the contract, or runs past the page cap, is held back the same
    // way; before, it stopped the payout reads and blocked the older payouts.
    [PostgreSqlTheory]
    [InlineData("NOT_FOUND")]
    [InlineData("CONTRACT")]
    [InlineData("PAGE_CAP")]
    // B14A-12 (7 Dec 2026): a first-page 400 for a type the connection has records of (here every type of the payout,
    // its sales among them) is the payout's failure; before, the payout was written as read without those records.
    [InlineData("BAD_REQUEST")]
    public async Task A_payout_that_keeps_failing_is_held_back_and_the_older_one_is_read(string failure)
    {
        var (tenantId, connectionId) = await SeedAsync("fin-payout-held");
        try
        {
            var port = new FakeFinancePort { OlderPayout = true, FailRecordsOf = "PO-1", FailRecordsWith = failure };
            JobOutcome outcome;
            var slices = 0;
            do
            {
                outcome = await RunAsync(tenantId, connectionId, port, Now);
                slices++;
            }
            while (outcome.Result.Continues && slices < 10);
            Assert.True(outcome.Result.Succeeded, outcome.Result.ErrorSummary);

            await using (var db = fixture.CreateContext())
            {
                var payouts = await db.MarketplacePayoutOrders.AsNoTracking().Where(x => x.TenantId == tenantId).ToDictionaryAsync(x => x.ExternalId);
                Assert.Null(payouts["PO-1"].LinesReadAt);
                Assert.Equal(Now, payouts["PO-0"].LinesReadAt);
                var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.DedupeKey == TrendyolFinanceSyncJobHandler.PayoutLinesKey(connectionId, "PO-1"));
                Assert.Equal(IssueStatus.Open, issue.Status);
                Assert.Equal(TrendyolFinanceSyncJobHandler.PayoutLinesFailureCode, issue.Code);
                if (failure == "PAGE_CAP") Assert.Contains("sayfayı aştı", issue.Summary, StringComparison.Ordinal);
            }

            // An hour later the held-back payout is not asked again; a day later it is.
            var failedReads = port.FailedRecordReads;
            outcome = await RunAsync(tenantId, connectionId, port, Now.AddHours(1));
            Assert.True(outcome.Result.Succeeded, outcome.Result.ErrorSummary);
            Assert.Equal(failedReads, port.FailedRecordReads);
            outcome = await RunAsync(tenantId, connectionId, port, Now.AddDays(1).AddHours(1));
            Assert.True(outcome.Result.Succeeded, outcome.Result.ErrorSummary);
            Assert.Equal(failedReads + 1, port.FailedRecordReads);

            // Review of 25 Nov 2026: once the payout has left the 90-day read window it is not asked again, and its issue
            // stays open but no longer promises a retry: it sends the owner to Trendyol's panel.
            var beforeWindowEnd = port.FailedRecordReads;
            slices = 0;
            do
            {
                outcome = await RunAsync(tenantId, connectionId, port, Now.AddDays(95));
                slices++;
            }
            while (outcome.Result.Continues && slices < 60);
            Assert.True(outcome.Result.Succeeded, outcome.Result.ErrorSummary);
            Assert.Equal(beforeWindowEnd, port.FailedRecordReads);
            await using (var db = fixture.CreateContext())
            {
                var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.DedupeKey == TrendyolFinanceSyncJobHandler.PayoutLinesKey(connectionId, "PO-1"));
                Assert.Equal(IssueStatus.Open, issue.Status);
                Assert.Equal(TrendyolFinanceSyncJobHandler.PayoutOutOfWindowSummary("PO-1"), issue.Summary);
                Assert.DoesNotContain("yeniden denenecek", issue.Summary, StringComparison.Ordinal);
            }
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    // B14A-12: a first-page 400 for a type the connection has no record of still says "no records of that type": the
    // payout is read with its other records, as before.
    [PostgreSqlFact]
    public async Task A_payout_read_skips_a_type_refused_that_the_connection_has_no_record_of()
    {
        var (tenantId, connectionId) = await SeedAsync("fin-payout-400");
        try
        {
            var port = new FakeFinancePort { BadRequestType = "Return" };
            JobOutcome outcome;
            var slices = 0;
            do
            {
                outcome = await RunAsync(tenantId, connectionId, port, Now);
                slices++;
            }
            while (outcome.Result.Continues && slices < 10);
            Assert.True(outcome.Result.Succeeded, outcome.Result.ErrorSummary);

            await using var db = fixture.CreateContext();
            var payout = await db.MarketplacePayoutOrders.AsNoTracking().SingleAsync(x => x.TenantId == tenantId);
            Assert.Equal(Now, payout.LinesReadAt);
            Assert.Equal("PO-1", (await db.MarketplaceFinanceTransactions.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.ExternalId == $"sale-{Now.AddDays(-2):yyyyMMdd}")).PaymentOrderId);
            Assert.False(await db.OperationalIssues.AnyAsync(x => x.TenantId == tenantId && x.DedupeKey == TrendyolFinanceSyncJobHandler.PayoutLinesKey(connectionId, "PO-1")));
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    // B14A-11 review follow-up: an evening whose platform fee invoice stands beside an Avrupa cargo invoice and does not
    // make parcels × the fee per parcel (a changed tariff) opens one issue; the next run that finds none resolves it.
    [PostgreSqlFact]
    public async Task An_avrupa_fee_invoice_matching_no_cargo_invoice_opens_an_issue_that_closes_by_itself()
    {
        var (tenantId, connectionId) = await SeedAsync("fin-fee-region");
        try
        {
            var billed = Now.AddDays(-5);
            MarketplaceFinanceTransaction Row(string id, string source, string type, string category, decimal debt, string? order = null) => new()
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
                TransactionDate = source == TrendyolFinanceRequestContract.OtherFinancials ? billed : billed.AddDays(-20),
                OrderNumber = order,
                Debt = debt,
                Credit = source == TrendyolFinanceRequestContract.Settlements ? 100m : 0m,
                PaymentOrderId = source == TrendyolFinanceRequestContract.Settlements ? "CEE-OLD" : null,
                PaymentDate = billed.AddDays(-1),
                Country = source == TrendyolFinanceRequestContract.Settlements ? "Bulgaristan" : "Türkiye",
                Affiliate = "TRENDYOLTR",
                RawJson = "{}",
                FirstSeenAt = Now,
                UpdatedAt = Now
            };
            Guid fee;
            await using (var seed = fixture.CreateContext())
            {
                var feeRow = Row("F-2", TrendyolFinanceRequestContract.OtherFinancials, "Platform Hizmet Bedeli", MarketplaceFinanceCategories.ServiceFee, 28.00m);
                fee = feeRow.Id;
                seed.MarketplaceFinanceTransactions.AddRange(
                    Row("S-EU-1", TrendyolFinanceRequestContract.Settlements, "Sale", MarketplaceFinanceCategories.Sale, 0m, "EU-1"),
                    Row("S-EU-2", TrendyolFinanceRequestContract.Settlements, "Sale", MarketplaceFinanceCategories.Sale, 0m, "EU-2"),
                    Row("K-BG", TrendyolFinanceRequestContract.OtherFinancials, "Kargo Fatura", MarketplaceFinanceCategories.Cargo, 196.68m),
                    feeRow);
                seed.MarketplaceCargoInvoiceItems.AddRange(
                    new MarketplaceCargoInvoiceItem { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, InvoiceSerialNumber = "K-BG", LineNo = 1, OrderNumber = "EU-1", Amount = 98.34m, RawJson = "{}", FetchedAt = billed },
                    new MarketplaceCargoInvoiceItem { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, InvoiceSerialNumber = "K-BG", LineNo = 2, OrderNumber = "EU-2", Amount = 98.34m, RawJson = "{}", FetchedAt = billed });
                await seed.SaveChangesAsync();
            }

            var port = new FakeFinancePort();
            JobOutcome outcome;
            var slices = 0;
            do
            {
                outcome = await RunAsync(tenantId, connectionId, port, Now);
                slices++;
            }
            while (outcome.Result.Continues && slices < 10);
            Assert.True(outcome.Result.Succeeded, outcome.Result.ErrorSummary);
            await using (var db = fixture.CreateContext())
            {
                var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.DedupeKey == TrendyolFinanceSyncJobHandler.FeeRegionKey(connectionId));
                Assert.Equal((IssueStatus.Open, TrendyolFinanceSyncJobHandler.FeeRegionCode), (issue.Status, issue.Code));
                Assert.Contains("13,19", issue.Summary, StringComparison.Ordinal);
                // The fee at the known tariff: the next run finds every night matched.
                await db.MarketplaceFinanceTransactions.Where(x => x.Id == fee).ExecuteUpdateAsync(x => x.SetProperty(row => row.Debt, 26.38m));
            }
            outcome = await RunAsync(tenantId, connectionId, port, Now.AddMinutes(10));
            Assert.True(outcome.Result.Succeeded, outcome.Result.ErrorSummary);
            await using (var db = fixture.CreateContext())
                Assert.Equal(IssueStatus.Resolved, (await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.DedupeKey == TrendyolFinanceSyncJobHandler.FeeRegionKey(connectionId))).Status);
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    private async Task<JobOutcome> RunAsync(
Guid tenantId, Guid connectionId, FakeFinancePort port, DateTimeOffset now)
    {
        await using var db = fixture.CreateContext();
        var handler = new TrendyolFinanceSyncJobHandler(db, port, new FixedClock(now), new ConfigurationBuilder().Build());
        return await handler.HandleAsync(new JobRequest(tenantId, connectionId, MarketplaceJobTypes.TrendyolFinanceSync, "{}", "test", null), CancellationToken.None);
    }

    private async Task<(Guid TenantId, Guid ConnectionId)> SeedAsync(string code)
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}"[..20], DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = Now, UpdatedAt = Now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = code, ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1" };
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        await db.SaveChangesAsync();
        return (tenant.Id, connection.Id);
    }

    private async Task CleanupAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.MarketplaceCargoInvoiceItems.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.MarketplaceFinanceTransactions.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.MarketplacePayoutOrders.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.MarketplaceFinanceSyncStates.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OperationalIssues.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(row => row.Id == tenantId).ExecuteDeleteAsync();
    }

    // A sale and a cargo invoice (with two lines) on each of ten days: every tenth day of the backfill and one two days
    // before Now, which the next day's run reads again.
    private sealed class FakeFinancePort : ITrendyolFinancePort
    {
        private static readonly DateTimeOffset[] Days = [.. Enumerable.Range(0, 9).Select(k => Now.AddDays(-90 + 10 * k).AddHours(1)), Now.AddDays(-2).AddHours(1)];

        public DateTimeOffset? FailReturnsFrom { get; init; }
        // Every sales read answers this many pages, one record each (the page cap test).
        public int? SalesTotalPages { get; init; }
        public int CargoReads { get; private set; }
        // The cargo invoice whose lines fail, how (as FailRecordsWith), and how often it was asked (first pages only).
        public string? FailCargoOf { get; set; }
        public string FailCargoWith { get; init; } = "CONTRACT";
        public int FailedCargoReads { get; private set; }
        public int PayoutPageReads { get; private set; }
        public int PayoutRecordReads { get; private set; }
        public bool PayoutReadAskedSubType { get; private set; }
        // A second payout, three days older than PO-1 (B-9).
        public bool OlderPayout { get; init; }
        // The payout whose records fail, how (NOT_FOUND: a 404; CONTRACT: an answer that breaks the contract; PAGE_CAP: pages
        // that never end), and how often it was asked (first pages only).
        public string? FailRecordsOf { get; init; }
        public string FailRecordsWith { get; init; } = "NOT_FOUND";
        // A type every payout read answers with a first-page 400 (B14A-12).
        public string? BadRequestType { get; init; }

        private static AdapterResult<RemoteStatementPage> BadRequest() =>
            AdapterResult<RemoteStatementPage>.Failure(new(AdapterErrorClass.Validation, "BAD_REQUEST", "İstek geçersiz.", 400, null, null));
        public int FailedRecordReads { get; private set; }

        public Task<AdapterResult<RemoteStatementPage>> GetSettlementsAsync(AdapterContext context, string transactionType, DateTimeOffset start, DateTimeOffset end, int page, CancellationToken cancellationToken)
        {
            if (transactionType == "Return" && FailReturnsFrom is { } from && start >= from)
                return Task.FromResult(AdapterResult<RemoteStatementPage>.Failure(new(AdapterErrorClass.Remote5xx, "REMOTE_SERVER_ERROR", "Platform geçici sunucu hatası verdi.", 503, null, null)));
            if (transactionType == "Sale" && SalesTotalPages is { } totalPages)
                return Task.FromResult(AdapterResult<RemoteStatementPage>.Success(new([SaleRecord(start.AddMinutes(page), null)], page, totalPages, totalPages)));
            var items = transactionType == "Sale"
                ? Days.Where(day => day >= start && day < end).Select(day => SaleRecord(day, payoutsRead && day == PaidDay ? "PO-1" : null)).ToArray()
                : [];
            return Task.FromResult(AdapterResult<RemoteStatementPage>.Success(new(items, 0, 1, items.Length)));
        }

        // The sale two days before Now is the one PO-1 paid; once the payout is made, every read of it carries the payout id.
        private static readonly DateTimeOffset PaidDay = Now.AddDays(-2).AddHours(1);
        private bool payoutsRead;

        private static RemoteStatementRecord SaleRecord(DateTimeOffset day, string? payout) =>
            new($"sale-{day:yyyyMMdd}", TrendyolFinanceRequestContract.Settlements, "Sale", null, "Satış", day, "Satış", $"order-{day:yyyyMMdd}", null, "BAR-1",
                0m, 100m, 21.5m, 21.5m, 78.5m, payout, null, $$"""{"id":"sale-{{day:yyyyMMdd}}","paymentOrderId":"{{payout}}"}""", "Bulgaristan", "TRENDYOLTR", "TRY", "CIS-1");

        public Task<AdapterResult<RemoteStatementPage>> GetOtherFinancialsAsync(AdapterContext context, string transactionType, string? transactionSubType, DateTimeOffset start, DateTimeOffset end, int page, CancellationToken cancellationToken)
        {
            var items = transactionType == TrendyolFinanceCategorizer.DeductionInvoices && transactionSubType is null
                ? Days.Where(day => day >= start && day < end).Select(day => new RemoteStatementRecord($"INV-{day:yyyyMMdd}", TrendyolFinanceRequestContract.OtherFinancials, transactionType, null, "Kargo Faturası", day,
                    null, null, null, null, 68.48m, 0m, null, null, null, null, null, $$"""{"id":"INV-{{day:yyyyMMdd}}"}""")).ToArray()
                : [];
            return Task.FromResult(AdapterResult<RemoteStatementPage>.Success(new(items, 0, 1, items.Length)));
        }

        public Task<AdapterResult<RemotePayoutOrderPage>> GetPayoutOrdersAsync(AdapterContext context, int page, CancellationToken cancellationToken)
        {
            PayoutPageReads++;
            RemotePayoutOrder[] items = OlderPayout
                ? [new("PO-1", "PAID", "PAYMENT", 78.5m, Now.AddDays(-2).AddHours(3), "TR", "Türkiye", """{"id":"PO-1"}"""),
                    new("PO-0", "PAID", "PAYMENT", 10m, Now.AddDays(-5), "TR", "Türkiye", """{"id":"PO-0"}""")]
                : [new("PO-1", "PAID", "PAYMENT", 78.5m, Now.AddDays(-2).AddHours(3), "TR", "Türkiye", """{"id":"PO-1"}""")];
            return Task.FromResult(AdapterResult<RemotePayoutOrderPage>.Success(new(items, 0, 1)));
        }

        // The payout PO-1 paid the sale two days before Now; the payout itself is a PaymentOrder money movement.
        public Task<AdapterResult<RemoteStatementPage>> GetPayoutRecordsAsync(AdapterContext context, string source, string transactionType, string? transactionSubType, string paymentOrderId, int page, CancellationToken cancellationToken)
        {
            PayoutRecordReads++;
            if (paymentOrderId == FailRecordsOf)
            {
                if (page == 0) FailedRecordReads++;
                return Task.FromResult(FailRecordsWith switch
                {
                    "CONTRACT" => AdapterResult<RemoteStatementPage>.Failure(new(AdapterErrorClass.ContractViolation, "CONTRACT_VIOLATION", "Yanıt beklenen biçimde değil.", 200, null, null)),
                    "BAD_REQUEST" => BadRequest(),
                    "PAGE_CAP" => AdapterResult<RemoteStatementPage>.Success(new([new($"cap-{page}", source, transactionType, null, "Satış", PaidDay, null, null, null, null,
                        1m, 0m, null, null, null, paymentOrderId, null, $$"""{"id":"cap-{{page}}"}""")], page, int.MaxValue, int.MaxValue)),
                    _ => AdapterResult<RemoteStatementPage>.Failure(new(AdapterErrorClass.NotFound, "NOT_FOUND", "Kayıt bulunamadı.", 404, null, null))
                });
            }
            if (transactionType == BadRequestType) return Task.FromResult(BadRequest());
            PayoutReadAskedSubType |= transactionSubType is not null;
            payoutsRead = true;
            RemoteStatementRecord[] items = (source, transactionType) switch
            {
                (TrendyolFinanceRequestContract.Settlements, "Sale") => [SaleRecord(PaidDay, paymentOrderId)],
                (MarketplaceFinanceSources.MoneyMovements, "PaymentOrder") => [new("PAY-1", source, "PaymentOrder", null, "Ödeme", PaidDay.AddDays(1), null, null, null, null,
                    78.5m, 0m, null, null, null, paymentOrderId, null, """{"id":"PAY-1"}""")],
                _ => []
            };
            return Task.FromResult(AdapterResult<RemoteStatementPage>.Success(new(items, 0, 1, items.Length)));
        }

        public Task<AdapterResult<RemoteCargoInvoicePage>> GetCargoInvoiceItemsAsync(AdapterContext context, string invoiceSerialNumber, int page, CancellationToken cancellationToken)
        {
            CargoReads++;
            if (invoiceSerialNumber == FailCargoOf)
            {
                if (page == 0) FailedCargoReads++;
                return Task.FromResult(FailCargoWith == "PAGE_CAP"
                    ? AdapterResult<RemoteCargoInvoicePage>.Success(new([new("Gönderi Kargo Bedeli", "1", "order-1", 1m, 1, "{}")], page, int.MaxValue))
                    : AdapterResult<RemoteCargoInvoicePage>.Failure(new(AdapterErrorClass.ContractViolation, "CONTRACT_VIOLATION", "Yanıt beklenen biçimde değil.", null, null, null)));
            }
            RemoteCargoInvoiceItem[] items =
            [
                new("Gönderi Kargo Bedeli", "7260001151141191", $"order-{invoiceSerialNumber[4..]}", 34.24m, 1, "{}"),
                new("İade Kargo Bedeli", "7265609146531138", $"order-{invoiceSerialNumber[4..]}", 34.24m, 1, "{}")
            ];
            return Task.FromResult(AdapterResult<RemoteCargoInvoicePage>.Success(new(items, 0, 1)));
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
