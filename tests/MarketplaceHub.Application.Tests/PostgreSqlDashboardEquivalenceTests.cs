using System.Globalization;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The overview's per-order figures were rewritten on 10 Nov 2026 so that each is read once (grouped subqueries joined to
// the order) instead of inlined by EF wherever it was used, and a one-day period is now read by the hour only. These
// tests run the old queries (LegacyDashboardPerformanceQueries) and the new ones on the same data and require the same
// rows to the last digit, scale included: partial and whole returns, cancelled lines and packages, split and resent
// packages, Trendyol's payment placeholder, several currencies and stores, micro-export returns with and without a
// statement refund, exchanges, the marketplace's own discounts and Istanbul hour and day boundaries.
[Collection("postgres-integration")]
public sealed class PostgreSqlDashboardEquivalenceTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    // 20 Oct 2026, 10:30 in Istanbul.
    private static readonly DateTimeOffset Now = new(2026, 10, 20, 7, 30, 0, TimeSpan.Zero);
    private const string Timezone = "Europe/Istanbul";

    public static TheoryData<string, string> Periods => new()
    {
        { "2026-10-20", "2026-10-20" }, // today so far, against yesterday until the same time
        { "2026-10-19", "2026-10-19" },
        { "2026-10-15", "2026-10-15" },
        { "2026-10-14", "2026-10-20" },
        { "2026-09-01", "2026-10-20" }
    };

    [PostgreSqlTheory]
    [MemberData(nameof(Periods))]
    public async Task The_rewritten_queries_give_the_old_figures(string from, string to)
    {
        var tenant = NewTenant("dash-eq");
        try
        {
            await SeedAsync(tenant);
            var period = DashboardPerformancePeriod.Resolve(DateOnly.Parse(from, CultureInfo.InvariantCulture), DateOnly.Parse(to, CultureInfo.InvariantCulture), Now, TimeZoneInfo.FindSystemTimeZoneById(Timezone)).Value!;

            await using var db = fixture.CreateContext();
            // Fresh statistics for the planner: on a young test database (a CI shard that starts with this test) the
            // legacy queries otherwise get row estimates from empty tables and ran 5 min instead of 2 (15 Nov 2026).
            await db.Database.ExecuteSqlRawAsync("ANALYZE");
            // The legacy statements are huge (815 KB of SQL), so their cost estimate trips PostgreSQL's JIT, whose
            // compile time is what made each row take 30-40 s on CI. One open connection keeps the setting.
            await db.Database.OpenConnectionAsync();
            await db.Database.ExecuteSqlRawAsync("SET jit = off");
            // The old queries inline every per-order figure and read slowly once the shared test database has filled up
            // (the full run: 30 s timeouts on 13 Nov 2026, alone it passes); the comparison, not the speed, is tested here.
            db.Database.SetCommandTimeout(TimeSpan.FromMinutes(3));
            var service = new DashboardReadService(db, new FixedClock(Now));
            foreach (var hourly in new[] { false, true })
            {
                var old = await LegacyDashboardPerformanceQueries.GroupsAsync(db, tenant.Id, period, Timezone, hourly);
                var rewritten = await service.PerformanceGroupsAsync(tenant.Id, period, Timezone, hourly, CancellationToken.None);
                // The data reaches every rule: returned money, several stores and currencies.
                Assert.Contains(old.Revenue, x => x.ReturnedAmount > 0 && x.Amount > 0);
                Assert.Contains(old.Revenue, x => x.Currency == "EUR");
                Assert.True(old.Revenue.Select(x => x.ConnectionId).Distinct().Count() >= 3);
                Assert.Equal(Text(old.Revenue), Text(rewritten.Revenue));
                Assert.Equal(Text(old.Units), Text(rewritten.Units));
                Assert.Equal(Text(old.Packages), Text(rewritten.Packages));
            }

            // The endpoint's answer: the day rows as the old daily queries gave them, and for one day the old hours.
            var oldDayGroups = await LegacyDashboardPerformanceQueries.GroupsAsync(db, tenant.Id, period, Timezone, hourly: false);
            var oldDays = DashboardReadService.MergePerformanceRows(oldDayGroups.Revenue, oldDayGroups.Units, oldDayGroups.Packages);
            var view = (await service.PerformanceAsync(tenant.Id, period.From, period.To, CancellationToken.None)).Value!;
            Assert.Equal(Text(oldDays.Where(x => x.Day >= period.From && x.Day <= period.To)), Text(view.Current));
            Assert.Equal(Text(oldDays.Where(x => x.Day >= period.PreviousFrom && x.Day <= period.PreviousTo)), Text(view.Previous));
            if (period.From == period.To)
            {
                var oldHourGroups = await LegacyDashboardPerformanceQueries.GroupsAsync(db, tenant.Id, period, Timezone, hourly: true);
                var oldHours = DashboardReadService.MergePerformanceHours(oldHourGroups.Revenue, oldHourGroups.Units, oldHourGroups.Packages);
                var day = period.From.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                Assert.Equal(Text(oldHours.Where(x => x.Hour.StartsWith(day, StringComparison.Ordinal))), Text(view.CurrentHours!));
                Assert.Equal(Text(oldHours.Where(x => !x.Hour.StartsWith(day, StringComparison.Ordinal))), Text(view.PreviousHours!));
                Assert.NotEmpty(view.Current);
            }
            else
            {
                Assert.Null(view.CurrentHours);
                Assert.Null(view.PreviousHours);
            }
        }
        finally
        {
            await DeleteTenantAsync(tenant.Id);
        }
    }

    // Audit 2026-11-15 FATURA-FINANS-4: the reports' order and line rows now read the overview's per-order figures
    // (OrderRevenueQuery) and accepted return claims instead of their own copies. On the same data the rows are the old
    // ones to the last digit, scale included, and the report's revenue is the overview's.
    [PostgreSqlTheory]
    [MemberData(nameof(Periods))]
    public async Task The_report_rows_read_from_the_overviews_figures_give_the_old_rows(string from, string to)
    {
        var tenant = NewTenant("rep-eq");
        try
        {
            await SeedAsync(tenant);
            var period = DashboardPerformancePeriod.Resolve(DateOnly.Parse(from, CultureInfo.InvariantCulture), DateOnly.Parse(to, CultureInfo.InvariantCulture), Now, TimeZoneInfo.FindSystemTimeZoneById(Timezone)).Value!;

            await using var db = fixture.CreateContext();
            await db.Database.ExecuteSqlRawAsync("ANALYZE");
            await db.Database.OpenConnectionAsync();
            await db.Database.ExecuteSqlRawAsync("SET jit = off");
            db.Database.SetCommandTimeout(TimeSpan.FromMinutes(3));
            var tenantId = tenant.Id;
            var allowed = await db.PlatformConnections.Where(x => x.TenantId == tenantId).Select(x => x.Id).ToArrayAsync();
            var start = period.PreviousStart;
            var end = period.CurrentEnd;
            IQueryable<ReportsService.PeriodOrder> PeriodOrders() => from order in db.Orders.AsNoTracking()
                                                                     where order.TenantId == tenantId && allowed.Contains(order.ConnectionId) && order.OrderedAt >= start && order.OrderedAt < end
                                                                     select new ReportsService.PeriodOrder { Order = order, RealAt = order.OrderedAt };

            var oldOrders = await LegacyReportQueries.OrderRows(db, tenantId, PeriodOrders()).ToListAsync();
            var newOrders = await ReportsService.OrderRows(db, tenantId, PeriodOrders()).ToListAsync();
            Assert.NotEmpty(oldOrders);
            Assert.Contains(oldOrders, x => x.PackagesBack > 0 || x.LineBack > 0);
            Assert.Contains(oldOrders, x => !x.ReturnBooked);
            Assert.Equal(Json(oldOrders), Json(newOrders));

            var oldLines = await LegacyReportQueries.LineRows(db, tenantId, PeriodOrders()).ToListAsync();
            var newLines = await ReportsService.LineRows(db, tenantId, PeriodOrders()).ToListAsync();
            Assert.Contains(oldLines, x => x.AcceptedReturnQuantity > 0);
            Assert.Equal(Json(oldLines), Json(newLines));

            // One formula on both pages: the overview's amount and returned amount of each order it counts are the
            // report rows' (ReportBuilder takes the larger of the packages and the lines sent back, as the overview does).
            var overview = await DashboardReadService.PerformanceOrders(db, tenantId, period, Timezone).ToListAsync();
            Assert.NotEmpty(overview);
            var reportById = newOrders.ToDictionary(x => x.Id);
            foreach (var row in overview)
            {
                var report = reportById[row.Id];
                Assert.Equal(row.Amount, report.Amount);
                var linesBack = report.LineValue > 0 ? report.Amount * report.LineBack / report.LineValue : 0m;
                Assert.Equal(Math.Round(row.ReturnedAmount, 6), Math.Round(report.PackagesBack > linesBack ? report.PackagesBack : linesBack, 6));
            }
        }
        finally
        {
            await DeleteTenantAsync(tenant.Id);
        }
    }

    // Audit 2026-11-15 FATURA-FINANS-2 (owner, 15 Nov 2026: one rule, the invoice's): for every claim status, every line
    // status word and spelling, exchanges with and without a refund, the overview's and the reports' accepted return
    // quantity of a line is the one the sale invoice leaves out, in the database as in memory. The old SQL is run beside
    // it: it differs exactly where LegacyAcceptedReturnRule says it did.
    [PostgreSqlFact]
    public async Task The_overview_and_reports_count_a_returned_unit_exactly_when_the_invoice_does()
    {
        var tenant = NewTenant("acc-ret");
        try
        {
            // Hepsiburada: only its exchanges take no units back (ReturnCustomerRequestPolicy.ExchangeNoReturnPlatform, 18 Nov 2026).
            var store = NewConnection(tenant.Id, "HEPSIBURADA", "ACTIVE");
            var order = NewOrder(tenant.Id, store.Id, "matrix", Now, 100m, "DELIVERED");
            var expectedOld = new Dictionary<Guid, bool>();
            var expectedNew = new Dictionary<Guid, bool>();
            var names = new Dictionary<Guid, string>();
            await using (var seed = fixture.CreateContext())
            {
                seed.Tenants.Add(tenant);
                seed.PlatformConnections.Add(store);
                seed.Orders.Add(order);
                var ordinal = 0;
                foreach (var claimStatus in Enum.GetValues<ReturnClaimStatus>())
                    foreach (var lineStatus in AcceptedReturnRuleParityTests.LineStatuses)
                        foreach (var (request, raw) in new (string?, string)[] { (null, "Whatever"), (ReturnCustomerRequestPolicy.Change, "Approved"), (ReturnCustomerRequestPolicy.Change, "Refunded") })
                        {
                            var line = NewLine(order, $"l{++ordinal}", 10m, 3m);
                            seed.OrderLines.Add(line);
                            var claim = new ReturnClaim
                            {
                                Id = Guid.CreateVersion7(),
                                TenantId = tenant.Id,
                                ConnectionId = store.Id,
                                OrderId = order.Id,
                                ExternalClaimId = $"c{ordinal}",
                                Status = claimStatus,
                                RawStatus = raw,
                                CustomerRequest = request,
                                LastRemoteModifiedAt = Now,
                                CreatedAt = Now,
                                UpdatedAt = Now
                            };
                            seed.ReturnClaims.Add(claim);
                            seed.ReturnLines.Add(new ReturnLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ClaimId = claim.Id, OrderLineId = line.Id, ExternalLineId = $"cl{ordinal}", Quantity = 2m, RawStatus = lineStatus });
                            var exchangeKept = request == ReturnCustomerRequestPolicy.Change && raw != "Refunded";
                            expectedOld[line.Id] = !exchangeKept && LegacyAcceptedReturnRule.Counts(claimStatus, lineStatus);
                            expectedNew[line.Id] = !exchangeKept && LegacyAcceptedReturnRule.NewCounts(claimStatus, lineStatus);
                            names[line.Id] = $"{claimStatus}/{lineStatus ?? "null"}/{request ?? "-"}/{raw}";
                        }
                await seed.SaveChangesAsync();
            }

            await using var db = fixture.CreateContext();
            var invoice = await InvoiceSaleReturns.ApprovedClaimQuantitiesAsync(db, tenant.Id, [order.Id], CancellationToken.None);
            var report = await DashboardReadService.AcceptedReturnQuantities(db, tenant.Id).ToDictionaryAsync(x => x.OrderLineId, x => x.Quantity);
            var acceptedClaims = LegacyAcceptedReturnRule.ClaimStatuses;
            var acceptedLines = LegacyAcceptedReturnRule.LineRawStatuses;
            var tenantId = tenant.Id;
            var old = await db.ReturnLines.AsNoTracking()
                .Where(returned => returned.TenantId == tenantId
                    && db.ReturnClaims.Any(claim => claim.TenantId == tenantId && claim.Id == returned.ClaimId && (claim.CustomerRequest != ReturnCustomerRequestPolicy.Change || claim.RawStatus.ToUpper() == ReturnCustomerRequestPolicy.RefundedRawStatus)
                        && (returned.RawStatus == null || returned.RawStatus == ""
                            ? acceptedClaims.Contains(claim.Status)
                            : acceptedLines.Contains(returned.RawStatus.ToUpper()))))
                .GroupBy(returned => returned.OrderLineId)
                .ToDictionaryAsync(group => group.Key, group => group.Sum(returned => returned.Quantity));

            Assert.Equal(expectedNew.Count, expectedOld.Count);
            Assert.Contains(expectedNew, x => x.Value);
            Assert.Contains(expectedNew, x => expectedOld[x.Key] != x.Value);
            Assert.Empty(expectedNew.Where(x => invoice.GetValueOrDefault(x.Key) != (x.Value ? 2m : 0m)).Select(x => "invoice " + names[x.Key]));
            Assert.Empty(expectedNew.Where(x => report.GetValueOrDefault(x.Key) != invoice.GetValueOrDefault(x.Key)).Select(x => "report " + names[x.Key]));
            Assert.Empty(expectedOld.Where(x => old.GetValueOrDefault(x.Key) != (x.Value ? 2m : 0m)).Select(x => "old " + names[x.Key]));
        }
        finally
        {
            await DeleteTenantAsync(tenant.Id);
        }
    }

    // The report's order statement no longer repeats a package read per figure.
    [Fact]
    public void The_report_order_statement_reads_each_source_once()
    {
        using var db = DashboardOrderVisibilityTests.MetadataOnlyContext();
        var tenantId = Guid.NewGuid();
        var orders = db.Orders.Where(x => x.TenantId == tenantId).Select(order => new ReportsService.PeriodOrder { Order = order, RealAt = order.OrderedAt });
        var sql = ReportsService.OrderRows(db, tenantId, orders).ToQueryString();
        var legacySql = LegacyReportQueries.OrderRows(db, tenantId, orders).ToQueryString();
        Assert.True(Count(sql, "shipment_packages") <= 6, $"{Count(sql, "shipment_packages")} package reads");
        Assert.True(Count(sql, "shipment_packages") < Count(legacySql, "shipment_packages"), $"{Count(sql, "shipment_packages")} against {Count(legacySql, "shipment_packages")}");
        Assert.Equal(1, Count(sql, "return_lines"));
    }

    private static List<string> Json<T>(IEnumerable<T> rows) => rows.Select(row => System.Text.Json.JsonSerializer.Serialize(row)).OrderBy(x => x, StringComparer.Ordinal).ToList();

    // The statement stays one screen of SQL: every source is read once, not once per use.
    [Fact]
    public void The_revenue_statement_reads_each_source_once()
    {
        using var db = DashboardOrderVisibilityTests.MetadataOnlyContext();
        var period = DashboardPerformancePeriod.Resolve(new DateOnly(2026, 10, 14), new DateOnly(2026, 10, 20), Now, TimeZoneInfo.FindSystemTimeZoneById(Timezone)).Value!;
        var orders = DashboardReadService.PerformanceOrders(db, Guid.NewGuid(), period, Timezone);
        var revenueSql = DashboardReadService.RevenueQuery(orders).ToQueryString();
        var legacySql = DashboardReadService.RevenueQuery(LegacyDashboardPerformanceQueries.PerformanceOrders(db, Guid.NewGuid(), period, Timezone)).ToQueryString();

        // 815 KB with 1,434 package reads before; 74 KB with 6 after (the CASE arithmetic of the amount, repeated by EF,
        // is what is left of the size: 2.5 ms of planning against 234 ms on the same database).
        Assert.True(revenueSql.Length < 100_000, $"{revenueSql.Length} characters");
        Assert.True(revenueSql.Length * 10 < legacySql.Length, $"{revenueSql.Length} against {legacySql.Length}");
        Assert.True(Count(revenueSql, "shipment_packages") <= 6, $"{Count(revenueSql, "shipment_packages")} package reads");
        Assert.Equal(1, Count(revenueSql, "return_lines"));
        Assert.Equal(1, Count(revenueSql, "marketplace_finance_transactions"));
    }

    private static int Count(string text, string word)
    {
        var count = 0;
        for (var index = text.IndexOf(word, StringComparison.Ordinal); index >= 0; index = text.IndexOf(word, index + word.Length, StringComparison.Ordinal)) count++;
        return count;
    }

    // Decimals compared as text, so a different scale (12.50 against 12.5) fails as well.
    private static List<string> Text<T>(IEnumerable<T> rows) => rows.Select(row => row!.ToString()!).OrderBy(x => x, StringComparer.Ordinal).ToList();

    private async Task SeedAsync(Tenant tenant)
    {
        var trendyol = NewConnection(tenant.Id, "TRENDYOL", "ACTIVE");
        var hepsiburada = NewConnection(tenant.Id, "HEPSIBURADA", "ACTIVE");
        var paused = NewConnection(tenant.Id, "N11", "DRAFT");
        var hidden = NewConnection(tenant.Id, "PAZARAMA", "HIDDEN");
        var stage = NewConnection(tenant.Id, "HEPSIBURADA", "ACTIVE");
        stage.Environment = "STAGE";
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.AddRange(trendyol, hepsiburada, paused, hidden, stage);

        var ordinal = 0;
        // Times across both periods of every case, with Istanbul's day (21:00Z) and hour edges.
        DateTimeOffset[] times =
        [
            new(2026, 10, 20, 7, 29, 59, TimeSpan.Zero), new(2026, 10, 20, 7, 30, 0, TimeSpan.Zero), new(2026, 10, 19, 21, 0, 0, TimeSpan.Zero),
            new(2026, 10, 19, 20, 59, 59, TimeSpan.Zero), new(2026, 10, 19, 7, 0, 0, TimeSpan.Zero), new(2026, 10, 19, 6, 59, 59, TimeSpan.Zero),
            new(2026, 10, 15, 9, 0, 0, TimeSpan.Zero), new(2026, 10, 15, 20, 30, 0, TimeSpan.Zero), new(2026, 10, 14, 22, 30, 0, TimeSpan.Zero),
            new(2026, 10, 14, 10, 15, 0, TimeSpan.Zero), new(2026, 10, 10, 12, 0, 0, TimeSpan.Zero), new(2026, 10, 3, 4, 0, 0, TimeSpan.Zero),
            new(2026, 9, 20, 15, 45, 0, TimeSpan.Zero), new(2026, 8, 5, 8, 0, 0, TimeSpan.Zero)
        ];
        foreach (var at in times)
        {
            Order Add(PlatformConnection store, decimal amount, string status = "DELIVERED", string currency = "TRY")
            {
                var order = NewOrder(tenant.Id, store.Id, $"o{++ordinal}", at, amount, status);
                order.Currency = currency;
                db.Orders.Add(order);
                return order;
            }
            OrderLine Line(Order order, decimal price, decimal quantity, decimal? discount = null, decimal cancelled = 0m, decimal returned = 0m)
            {
                var line = NewLine(order, $"l{++ordinal}", price, quantity);
                line.PlatformDiscount = discount;
                line.CancelledQuantity = cancelled;
                line.ShippedQuantity = returned;
                line.DeliveredQuantity = returned;
                line.ReturnedQuantity = returned;
                db.OrderLines.Add(line);
                return line;
            }
            ShipmentPackage Package(Order order, string id, decimal net, decimal gross, ShipmentPackageStatus status, string? origin = null)
            {
                var package = NewPackage(order, id, net, status);
                package.GrossAmount = gross;
                package.OriginExternalPackageId = origin;
                db.ShipmentPackages.Add(package);
                return package;
            }
            void Claim(Order order, OrderLine line, decimal quantity, ReturnClaimStatus status, string? lineStatus = null, string? request = null, string raw = "Completed")
            {
                var claim = new ReturnClaim
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenant.Id,
                    ConnectionId = order.ConnectionId,
                    OrderId = order.Id,
                    ExternalClaimId = $"c{++ordinal}",
                    Status = status,
                    RawStatus = raw,
                    CustomerRequest = request,
                    LastRemoteModifiedAt = Now,
                    CreatedAt = Now,
                    UpdatedAt = Now
                };
                db.ReturnClaims.Add(claim);
                db.ReturnLines.Add(new ReturnLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ClaimId = claim.Id, OrderLineId = line.Id, ExternalLineId = $"cl{++ordinal}", Quantity = quantity, RawStatus = lineStatus });
            }

            // A plain sale with two lines, one partly cancelled.
            var plain = Add(trendyol, 449.90m);
            Line(plain, 199.95m, 2m);
            Line(plain, 50m, 3m, cancelled: 1m);
            Package(plain, $"p{++ordinal}", 449.90m, 520m, ShipmentPackageStatus.Delivered);

            // A split order: one package cancelled; a resent package replaces its original.
            var split = Add(trendyol, 900m);
            Line(split, 300m, 3m, discount: 12.35m);
            Package(split, $"p{++ordinal}", 300m, 330m, ShipmentPackageStatus.Delivered);
            Package(split, $"p{++ordinal}", 300m, 330m, ShipmentPackageStatus.Cancelled);
            var original = Package(split, $"p{++ordinal}", 300m, 330m, ShipmentPackageStatus.Returned);
            Package(split, $"p{++ordinal}", 300m, 330m, ShipmentPackageStatus.Shipped, origin: original.ExternalPackageId);

            // Trendyol's payment placeholder beside its real package.
            var placeholder = Add(trendyol, 250m);
            Line(placeholder, 250m, 1m);
            Package(placeholder, "0", 250m, 250m, ShipmentPackageStatus.New);
            Package(placeholder, $"p{++ordinal}", 250m, 275m, ShipmentPackageStatus.Delivered);

            // A partial return through an accepted claim, a rejected line beside it, and a returned package whose line
            // carries the marketplace's discount.
            var partial = Add(hepsiburada, 1094.15m);
            var kept = Line(partial, 694.15m, 1m, discount: 194.85m);
            var back = Line(partial, 400m, 1m, discount: 20m);
            var returnedPackage = Package(partial, $"p{++ordinal}", 400m, 400m, ShipmentPackageStatus.Returned);
            Package(partial, $"p{++ordinal}", 694.15m, 694.15m, ShipmentPackageStatus.Delivered);
            db.PackageLineAllocations.Add(new PackageLineAllocation { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PackageId = returnedPackage.Id, OrderLineId = back.Id, AllocatedQuantity = 1m, SourceEventId = $"s{++ordinal}" });
            Claim(partial, back, 1m, ReturnClaimStatus.Completed);
            Claim(partial, kept, 1m, ReturnClaimStatus.Completed, lineStatus: "Rejected");

            // Every claim and line status combination live had on 15 Nov 2026 (FATURA-FINANS-2): Approved/Accepted,
            // Completed/no status (a refund request), InTransit/Created, Rejected/Rejected and Requested/Created.
            var liveCombinations = Add(hepsiburada, 1500m);
            Package(liveCombinations, $"p{++ordinal}", 1500m, 1500m, ShipmentPackageStatus.Delivered);
            Claim(liveCombinations, Line(liveCombinations, 100m, 2m), 1m, ReturnClaimStatus.Approved, lineStatus: "Accepted", raw: "Accepted");
            Claim(liveCombinations, Line(liveCombinations, 200m, 1m), 1m, ReturnClaimStatus.Completed, request: "REFUND", raw: "Refunded");
            Claim(liveCombinations, Line(liveCombinations, 300m, 1m), 1m, ReturnClaimStatus.InTransit, lineStatus: "Created", raw: "Created");
            Claim(liveCombinations, Line(liveCombinations, 400m, 1m), 1m, ReturnClaimStatus.Rejected, lineStatus: "Rejected", raw: "Rejected");
            Claim(liveCombinations, Line(liveCombinations, 400m, 1m), 1m, ReturnClaimStatus.Requested, lineStatus: "Created", raw: "Created");

            // Returned quantities on the line only, an exchange not refunded and one refunded.
            // On Hepsiburada: only its exchanges take no units back (ReturnCustomerRequestPolicy.ExchangeNoReturnPlatform).
            var exchanged = Add(hepsiburada, 777.77m);
            var exchangeLine = Line(exchanged, 259.259m, 3m, returned: 1m);
            Package(exchanged, $"p{++ordinal}", 777.77m, 800m, ShipmentPackageStatus.Delivered);
            Claim(exchanged, exchangeLine, 1m, ReturnClaimStatus.Approved, request: ReturnCustomerRequestPolicy.Change, raw: "Approved");
            Claim(exchanged, exchangeLine, 2m, ReturnClaimStatus.Approved, lineStatus: "accepted", request: ReturnCustomerRequestPolicy.Change, raw: "Refunded");

            // A whole return, and a cancelled order (not counted).
            var whole = Add(trendyol, 333.33m, "RETURNED");
            Line(whole, 333.33m, 1m, returned: 1m);
            Package(whole, $"p{++ordinal}", 333.33m, 350m, ShipmentPackageStatus.Returned);
            var cancelledOrder = Add(trendyol, 120m, "CANCELLED");
            Line(cancelledOrder, 120m, 1m, cancelled: 1m);

            // Micro-export returns: Romania with no statement refund keeps its sale, Azerbaijan's statement refunded it.
            var romania = Add(trendyol, 584.75m, "RETURNED");
            romania.StoreFrontCode = "RO";
            var romaniaLine = Line(romania, 584.75m, 1m, returned: 1m);
            Package(romania, $"p{++ordinal}", 584.75m, 600m, ShipmentPackageStatus.Returned);
            Claim(romania, romaniaLine, 1m, ReturnClaimStatus.Completed);
            var azerbaijan = Add(trendyol, 410m);
            azerbaijan.StoreFrontCode = "AZ";
            var azerbaijanLine = Line(azerbaijan, 205m, 2m, returned: 1m);
            Package(azerbaijan, $"p{++ordinal}", 410m, 410m, ShipmentPackageStatus.Delivered);
            Claim(azerbaijan, azerbaijanLine, 1m, ReturnClaimStatus.Completed);
            db.MarketplaceFinanceTransactions.Add(new MarketplaceFinanceTransaction
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                ConnectionId = trendyol.Id,
                PlatformCode = "TRENDYOL",
                Source = "SETTLEMENTS",
                ExternalId = $"f{++ordinal}",
                RequestedType = "Return",
                TransactionType = "İade",
                Category = MarketplaceFinanceCategories.Return,
                TransactionDate = Now,
                OrderNumber = azerbaijan.OrderNumber,
                Debt = 205m,
                RawJson = "{}",
                FirstSeenAt = Now,
                UpdatedAt = Now
            });

            // Other currencies and stores; an order with no packages, one whose packages carry no amount, one without lines.
            var euro = Add(trendyol, 49.99m, currency: "EUR");
            Line(euro, 49.99m, 1m);
            Package(euro, $"p{++ordinal}", 49.99m, 59.99m, ShipmentPackageStatus.Delivered);
            var unpackaged = Add(paused, 625m);
            Line(unpackaged, 312.5m, 2m, discount: 25m);
            var unpriced = Add(hepsiburada, 199m);
            Line(unpriced, 99.5m, 2m);
            Package(unpriced, $"p{++ordinal}", 0m, 0m, ShipmentPackageStatus.Delivered);
            var noLines = Add(trendyol, 88.88m);
            noLines.NetAmount = 0m;
            Package(noLines, $"p{++ordinal}", 0m, 88.88m, ShipmentPackageStatus.Delivered);
            Line(Add(hidden, 500m), 500m, 1m);
            Line(Add(stage, 1m), 1m, 1m);
        }
        await db.SaveChangesAsync();
    }

    private static Tenant NewTenant(string code) => new()
    {
        Id = Guid.CreateVersion7(),
        Code = $"{code}-{Guid.NewGuid():N}"[..20],
        DisplayName = code,
        Status = RecordStatus.Active,
        Timezone = Timezone,
        CreatedAt = Now,
        UpdatedAt = Now,
        Version = 1
    };

    private static PlatformConnection NewConnection(Guid tenantId, string platformCode, string status) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = platformCode,
        Environment = "PRODUCTION",
        DisplayName = $"{platformCode} {status}",
        ExternalStoreId = $"store-{Guid.NewGuid():N}",
        Status = status,
        ApiVersion = "V1"
    };

    private static Order NewOrder(Guid tenantId, Guid connectionId, string code, DateTimeOffset orderedAt, decimal amount, string status) => new Order
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        ConnectionId = connectionId,
        ExternalOrderId = code,
        OrderNumber = code,
        Currency = "TRY",
        GrossAmount = amount,
        NetAmount = amount,
        OrderedAt = orderedAt,
        LastRemoteModifiedAt = orderedAt,
        CustomerSnapshotJson = "{}",
        ShipmentAddressSnapshotJson = "{}",
        InvoiceAddressSnapshotJson = "{}",
        DerivedStatus = status,
        CreatedAt = Now,
        UpdatedAt = Now,
        Version = 1
    }.Derived();

    private static ShipmentPackage NewPackage(Order order, string externalId, decimal amount, ShipmentPackageStatus status) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = order.TenantId,
        ConnectionId = order.ConnectionId,
        OrderId = order.Id,
        ExternalPackageId = externalId,
        GrossAmount = amount,
        NetAmount = amount,
        Status = status,
        RawStatus = status.ToString(),
        StatusOccurredAt = Now,
        MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.NotInvoiced,
        CreatedAt = Now,
        UpdatedAt = Now,
        Version = 1
    };

    private static OrderLine NewLine(Order order, string externalId, decimal unitPrice, decimal quantity) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = order.TenantId,
        OrderId = order.Id,
        ExternalLineId = externalId,
        Sku = externalId,
        TitleSnapshot = externalId,
        OrderedQuantity = quantity,
        UnitPrice = unitPrice,
        VatRate = 20m,
        RawStatus = "Delivered"
    };

    private async Task DeleteTenantAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.IntegrationOutboxEvents.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.MarketplaceFinanceTransactions.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PackageLineAllocations.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnClaims.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OrderLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ShipmentPackages.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Orders.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.DashboardSnapshots.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(row => row.Id == tenantId).ExecuteDeleteAsync();
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
