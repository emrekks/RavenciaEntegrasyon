using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Pazarama;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The administrator's line is the fact the workspace's own screens show, and what is not known is never shown as fine.
public sealed partial class PlatformTenantProblemsPostgreSqlTests
{
    // Faturalar's own rules: an order that needs no invoice is left out only when none was issued, and a mark holds for the situation it was made for.
    [PostgreSqlFact]
    public async Task AnInvoiceIsAProblemHere_WhileFaturalarCallsItOne()
    {
        var firm = await SeedFirmAsync();
        var now = DateTimeOffset.UtcNow;
        var refused = InvoiceReviewPolicy.ReasonKey("creation-refused", "TEST_REFUSED");
        await InFirm(firm, db =>
        {
            Reads(db, firm, now);
            var billing = new Billing(db, firm);
            // Returned after it was issued: it needs a correction. Refused, with nothing issued: it needs none. A cancelled order is only in İptaller.
            billing.Sale("returned-issued", InvoiceStatus.AdjustmentRequired, issued: true, returned: true);
            billing.Sale("cancelled-issued", InvoiceStatus.AdjustmentRequired, issued: true, cancelled: true);
            billing.Sale("returned-refused", InvoiceStatus.Rejected, returned: true);
            billing.Sale("cancelled-refused", InvoiceStatus.Rejected, cancelled: true);
            // Marked for this refusal; for an earlier one; and before the old invoice was found.
            billing.Sale("marked", InvoiceStatus.Rejected, mark: refused);
            billing.Sale("marked-before", InvoiceStatus.Rejected, mark: InvoiceReviewPolicy.ReasonKey("creation-refused", "TEST_OTHER"));
            billing.Sale("marked-old-found", InvoiceStatus.Rejected, mark: refused, oldFound: true);
            billing.Sale("marked-old-known", InvoiceStatus.Rejected, mark: refused + InvoiceReviewPolicy.ReplacedInvoiceKeySuffix, oldFound: true);
        });
        var line = Assert.Single((await JudgeAsync(firm)).Problems);
        Assert.Equal((PlatformProblemKinds.InvoiceProblem, 3, null), (line.Kind, line.Count, line.Code));
    }

    // Invoices that were issued and only wait for a cancellation or a return invoice are not told as failed ones.
    [PostgreSqlFact]
    public async Task InvoicesThatOnlyWaitForACorrectionAreToldAsThat()
    {
        var firm = await SeedFirmAsync();
        await InFirm(firm, db =>
        {
            Reads(db, firm, DateTimeOffset.UtcNow);
            new Billing(db, firm).Sale("returned-issued", InvoiceStatus.AdjustmentRequired, issued: true, returned: true);
        });
        var judged = await JudgeAsync(firm);
        var line = Assert.Single(judged.Problems);
        Assert.Equal((PlatformProblemKinds.InvoiceProblem, 1, PlatformProblemCodes.ToCorrect), (line.Kind, line.Count, line.Code));
        Assert.Contains("Düzeltme Bekliyor", line.Notice!.Title, StringComparison.Ordinal);
        Assert.Equal((PlatformCellStates.ToCorrect, 1), (judged.Stores[0].Cells!.Invoices.State, judged.Stores[0].Cells!.Invoices.Count));
    }

    // A refusal is over when the panel sends that listing nothing any more or wants what the marketplace holds. The workspace's own Sorunlar tab and its
    // send log tell the same ones as the window.
    [PostgreSqlFact]
    public async Task ARefusalThatSaysNothingOfTodayIsNotCounted_AndTheFirmsOwnScreensShowTheSameOnes()
    {
        var firm = await SeedFirmAsync();
        var now = DateTimeOffset.UtcNow;
        Guid[] sizes = [];
        await InFirm(firm, db =>
        {
            Reads(db, firm, now);
            sizes = [.. Enumerable.Range(0, 10).Select(index => Variant(db, firm.Tenant, $"S{index}"))];
            foreach (var (size, index) in sizes.Select((size, index) => (size, index)))
            {
                var link = Link(firm, size);
                // Archived on Trendyol, cut by the owner, not found any more; closed only for its stock of 0, which still goes.
                (link.SaleState, link.SaleStateReason) = index switch { 1 => (ListingSaleState.OffSale, ListingSaleState.Archived), 4 => (ListingSaleState.OffSale, ListingSaleState.StockZero), _ => (null, null) };
                link.HealthStatus = index switch { 2 => MarketplaceVariantLinkHealth.Unlinked, 3 => MarketplaceVariantLinkHealth.NotFound, _ => null };
                db.MarketplaceVariantLinks.Add(link);
                var offer = Offer(db, firm, size, index == 5 ? "PASSIVE" : "ACTIVE");
                // Its stock is back at what Trendyol holds; so it is, but by a state from before the refusal; it still wants another one; a later read saw another one there.
                if (index >= 6) State(db, firm, size, offer, desired: index == 8 ? 4 : 5, confirmed: 5, index == 7 ? now.AddHours(-9) : now.AddHours(-1), observed: index == 9 ? 4 : null);
                Sent(db, firm, size, now.AddHours(-3), PriceStockSendResults.Rejected, stock: (5, 4));
                // Refused twice: still one size.
                if (index == 0) Sent(db, firm, size, now.AddHours(-2), PriceStockSendResults.Rejected, stock: (5, 3));
            }
        });
        Guid[] standing = [sizes[0], sizes[4], sizes[7], sizes[8], sizes[9]];
        var line = Assert.Single((await JudgeAsync(firm)).Problems);
        Assert.Equal((PlatformProblemKinds.StockRejected, standing.Length), (line.Kind, line.Count));

        await using var scope = fixture.Host!.Services.GetRequiredService<IServiceScopeFactory>().CreateTenantScope(firm.Tenant);
        var elsewhere = Assert.Single(await scope.ServiceProvider.GetRequiredService<IOperationalProblemService>().ElsewhereAsync(firm.Tenant, CancellationToken.None));
        Assert.Equal((line.Kind, line.Count, "Trendyol: 5 Stok Reddedildi", $"/jobs?sekme=loglar&kayit=gonderimler&ret=STOCK_REJECTED&magaza={firm.Store:D}"), (elsewhere.Kind, elsewhere.Count, elsewhere.Title, elsewhere.Href));
        var log = scope.ServiceProvider.GetRequiredService<IPriceStockSendLogService>();
        Assert.Equal(standing.Order(), (await log.PageAsync(firm.Tenant, new PriceStockSendLogQuery(ConnectionId: firm.Store, Standing: line.Kind), CancellationToken.None)).Value!.Items.Select(row => row.VariantId).Order());
        Assert.Equal(standing.Length, Assert.Single((await log.CountsAsync(firm.Tenant, new PriceStockSendLogQuery(ConnectionId: firm.Store, Standing: line.Kind), CancellationToken.None)).Value!).Count);
        Assert.Empty((await log.PageAsync(firm.Tenant, new PriceStockSendLogQuery(Standing: PlatformProblemKinds.PriceRejected), CancellationToken.None)).Value!.Items);
        Assert.Equal(sizes.Length + 1, (await log.PageAsync(firm.Tenant, new PriceStockSendLogQuery(), CancellationToken.None)).Value!.Items.Count);
    }

    private static Guid Offer(AppDbContext db, Firm firm, Guid variant, string status)
    {
        var id = Guid.CreateVersion7();
        db.ChannelOffers.Add(new ChannelOffer { Id = id, TenantId = firm.Tenant, ConnectionId = firm.Store, VariantId = variant, ListPrice = 100, SalePrice = 100, Currency = "TRY", VatInclusion = "INCLUDED", RoundingMode = "NONE", Status = status });
        return id;
    }

    private static void State(AppDbContext db, Firm firm, Guid variant, Guid offer, decimal desired, decimal confirmed, DateTimeOffset at, decimal? observed) => db.OfferWriteStates.Add(new OfferWriteState
    {
        OfferId = offer,
        TenantId = firm.Tenant,
        ConnectionId = firm.Store,
        VariantId = variant,
        StockMode = OfferLaneModes.Send,
        StockDesired = desired,
        StockConfirmed = confirmed,
        StockConfirmedAt = at,
        ObservedStock = observed,
        ObservedAt = observed is null ? null : at.AddMinutes(30),
        StockConfirmedState = OfferConfirmedStates.Confirmed,
        PriceConfirmedState = OfferConfirmedStates.None,
        CreatedAt = at,
        UpdatedAt = at
    });

    // A refused size takes only the failure of its own send with it, and the workspace's "Görüldü" takes both.
    [PostgreSqlFact]
    public async Task ARefusedSizeHidesNoOtherFailedSend_AndASendMarkedAsSeenIsNotTold()
    {
        var firm = await SeedFirmAsync();
        var now = DateTimeOffset.UtcNow;
        var (partly, mixed) = (Guid.Empty, Guid.Empty);
        await InFirm(firm, db =>
        {
            Reads(db, firm, now);
            var sizes = Enumerable.Range(0, 4).Select(index => Variant(db, firm.Tenant, $"S{index}")).ToArray();
            partly = Job(db, firm, MarketplaceJobTypes.PriceInventorySync, JobStatus.ManualReview, "PRICE_INVENTORY_PARTIAL_FAILURE", Secret, now.AddHours(-3));
            Sent(db, firm, sizes[0], now.AddHours(-3), PriceStockSendResults.Rejected, stock: (5, 4), price: (100, 90), job: partly);
            // Trendyol refused this one for its price alone.
            Sent(db, firm, sizes[1], now.AddHours(-3), PriceStockSendResults.Rejected, stock: (5, 4), price: (100, 90), job: partly, code: TrendyolPriceRefusal.Code);
        });
        Assert.Equal([("PRICE_REJECTED", 2), ("STOCK_REJECTED", 1)], (await JudgeAsync(firm)).Problems.Select(line => (line.Kind, line.Count)));

        await InFirm(firm, db =>
        {
            Failed(db, firm, MarketplaceJobTypes.PriceInventorySync, "TRENDYOL_TIMEOUT", now.AddHours(-2));
            // One line refused, one without an answer: the send is told too.
            mixed = Job(db, firm, MarketplaceJobTypes.PriceInventorySync, JobStatus.ManualReview, "PRICE_INVENTORY_PARTIAL_FAILURE", Secret, now.AddHours(-1));
            Sent(db, firm, Variant(db, firm.Tenant, "S4"), now.AddHours(-1), PriceStockSendResults.Rejected, price: (100, 90), job: mixed);
            Sent(db, firm, Variant(db, firm.Tenant, "S5"), now.AddHours(-1), PriceStockSendResults.Unknown, price: (100, 90), job: mixed);
        });
        Assert.Equal([("PRICE_REJECTED", 3), ("STOCK_REJECTED", 1), ("SENDS_FAILED", 2)], (await JudgeAsync(firm)).Problems.Select(line => (line.Kind, line.Count)));

        await InFirm(firm, db => db.IntegrationJobAcknowledgements.AddRange(new[] { partly, mixed }.Select(job =>
            new IntegrationJobAcknowledgement { Id = Guid.CreateVersion7(), TenantId = firm.Tenant, JobId = job, AcknowledgedByUserId = firm.Owner, AcknowledgedAt = now })));
        Assert.Equal([("SENDS_FAILED", 1)], (await JudgeAsync(firm)).Problems.Select(line => (line.Kind, line.Count)));
    }

    // Pazarama takes price and stock in two requests and names the one it refused.
    [PostgreSqlFact]
    public async Task ARefusalThatNamesItsValueIsToldForThatValueAlone()
    {
        var firm = await SeedFirmAsync();
        var now = DateTimeOffset.UtcNow;
        await InFirm(firm, db =>
        {
            Reads(db, firm, now);
            foreach (var (size, code) in new[] { ("S0", PazaramaBatchMapper.PriceRejected), ("S1", PazaramaBatchMapper.PriceRejected), ("S2", PazaramaBatchMapper.StockRejected) })
                Sent(db, firm, Variant(db, firm.Tenant, size), now.AddHours(-1), PriceStockSendResults.Rejected, stock: (5, 4), price: (100, 90), code: code);
        });
        Assert.Equal([("PRICE_REJECTED", 2), ("STOCK_REJECTED", 1)], (await JudgeAsync(firm)).Problems.Select(line => (line.Kind, line.Count)));
        await InFirm(firm, db => Sent(db, firm, Variant(db, firm.Tenant, "S3"), now.AddHours(-1), PriceStockSendResults.Rejected, stock: (5, 4), price: (100, 90), code: PazaramaBatchMapper.PriceAndStockRejected));
        Assert.Equal([("PRICE_REJECTED", 3), ("STOCK_REJECTED", 2)], (await JudgeAsync(firm)).Problems.Select(line => (line.Kind, line.Count)));
    }

    // Refused at the value the marketplace already held: no changed value to tell it by, so its send is told, until the size is taken.
    [PostgreSqlFact]
    public async Task ARefusedLineThatChangedNothingLeavesItsSendTold_UntilTheSizeIsTaken()
    {
        var firm = await SeedFirmAsync();
        var now = DateTimeOffset.UtcNow;
        var same = Guid.Empty;
        await InFirm(firm, db =>
        {
            Reads(db, firm, now);
            var send = Job(db, firm, MarketplaceJobTypes.PriceInventorySync, JobStatus.Blocked, "PRICE_INVENTORY_REJECTED", Secret, now.AddHours(-2));
            same = Variant(db, firm.Tenant, "S1");
            Sent(db, firm, Variant(db, firm.Tenant, "S0"), now.AddHours(-2), PriceStockSendResults.Rejected, price: (100, 90), job: send);
            Sent(db, firm, same, now.AddHours(-2), PriceStockSendResults.Rejected, stock: (5, 5), price: (100, 100), job: send);
        });
        Assert.Equal([("PRICE_REJECTED", 1), ("SENDS_FAILED", 1)], (await JudgeAsync(firm)).Problems.Select(line => (line.Kind, line.Count)));
        await InFirm(firm, db => Sent(db, firm, same, now.AddHours(-1), PriceStockSendResults.Unchanged, stock: (5, 5), price: (100, 100)));
        Assert.Equal([("PRICE_REJECTED", 1)], (await JudgeAsync(firm)).Problems.Select(line => (line.Kind, line.Count)));
    }

    [PostgreSqlTheory]
    [InlineData(9, PlatformCellStates.Unknown)]
    [InlineData(0, PlatformCellStates.Ok)]
    public async Task AComparisonWhoseRowsAreGoneIsNotKnown_UnlessNothingDiffered(int different, string expected)
    {
        var firm = await SeedFirmAsync();
        var now = DateTimeOffset.UtcNow;
        await InFirm(firm, db =>
        {
            Reads(db, firm, now);
            Comparison(db, firm, now.AddHours(-4), different, purged: now.AddHours(-1));
        });
        var judged = await JudgeAsync(firm);
        Assert.Empty(judged.Problems);
        Assert.Equal(expected, judged.Stores[0].Cells!.Stock.State);
    }

    // The invoice provider reads nothing: its own last test decides. A try that waits says that the marketplace is silent only when it was. A silent
    // return read is told with the time of the one that is silent.
    [PostgreSqlFact]
    public async Task TheInvoiceProvidersLastTest_AWaitingTry_AndASilentReturnReadAreToldAsTheyAre()
    {
        var firm = await SeedFirmAsync();
        var now = DateTimeOffset.UtcNow;
        await InFirm(firm, db =>
        {
            Reads(db, firm, now);
            db.PlatformConnections.Add(Store(firm.Tenant, PlatformCodes.TrendyolEFaturam, ConnectionStatus.Active, "TRENDYOL_EFATURAM_CONTRACT_INVALID"));
            Waiting(db, firm, MarketplaceJobTypes.QuestionSync, "TEST_WAITS", now);
            Waiting(db, firm, MarketplaceJobTypes.ProductSync, "TEST_WAITS", now);
        });
        var judged = await JudgeAsync(firm);
        Assert.Equal([("STORE_TEST_FAILED", "TRENDYOL_EFATURAM"), ("RETRYING", "TRENDYOL")], judged.Problems.Select(line => (line.Kind, line.PlatformCode!)));
        Assert.Equal("OTHER", judged.Problems[1].Code);
        Assert.Contains("E-Faturam", judged.Problems[0].Notice!.Title, StringComparison.Ordinal);

        await InFirm(firm, db =>
        {
            Waiting(db, firm, MarketplaceJobTypes.ReturnSync, "TRENDYOL_TIMEOUT", now);
            Succeeded(db, firm, MarketplaceJobTypes.ReturnSync, now.AddDays(-3));
            Succeeded(db, firm, MarketplaceJobTypes.ReturnReconciliation, now.AddMinutes(-5));
        });
        judged = await JudgeAsync(firm);
        var silent = Assert.Single(judged.Problems, line => line.Kind == PlatformProblemKinds.ReadStopped);
        Assert.Equal(PlatformReadAreas.Returns, silent.Area);
        Assert.InRange(silent.Since!.Value, now.AddDays(-3).AddMinutes(-1), now.AddDays(-3).AddMinutes(1));
    }

    [PostgreSqlFact]
    public async Task WhatTheAdministratorAsksPushesNoSecurityNoticeOutOfTheBell()
    {
        var firm = await SeedFirmAsync();
        var now = DateTimeOffset.UtcNow;
        PanelNotification Row(string key, DateTimeOffset at) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = firm.Tenant,
            UserId = firm.Owner,
            ClientKey = key,
            Severity = PanelNotificationSeverities.Warning,
            Category = "JOB",
            Title = "Uydurma",
            Message = "Uydurma",
            CreatedAt = at,
            UpdatedAt = at
        };
        await InFirm(firm, db =>
        {
            db.PanelNotifications.Add(Row($"{PanelNotificationPolicy.SecurityKeyPrefix}window-test", now.AddDays(-1)));
            for (var index = 0; index <= NewOrderNoticePolicy.ListLimit; index++) db.PanelNotifications.Add(Row($"{PanelNotificationPolicy.AdminRequestKeyPrefix}WORK_FAILED:-:{index}", now.AddMinutes(-index)));
        });
        var bell = await BellAsync(firm.Tenant, firm.Owner);
        Assert.Contains(bell, row => row.ClientKey.StartsWith(PanelNotificationPolicy.SecurityKeyPrefix, StringComparison.Ordinal));
        Assert.Equal(NewOrderNoticePolicy.ListLimit, bell.Count(row => row.ClientKey.StartsWith(PanelNotificationPolicy.AdminRequestKeyPrefix, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task OfThePollsThatFindNoCountOneJudges()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var counts = new PlatformTenantProblemCounts(cache);
        var (tenant, judged, ready) = (Guid.CreateVersion7(), 0, new TaskCompletionSource());
        async Task<int> Judge() { Interlocked.Increment(ref judged); await ready.Task; return 7; }
        var polls = Enumerable.Range(0, 5).Select(_ => counts.GetOrJudgeAsync(tenant, Judge, default)).ToList();
        ready.SetResult();
        Assert.All(await Task.WhenAll(polls), count => Assert.Equal(7, count));
        Assert.Equal(1, judged);
    }

    private static void Waiting(AppDbContext db, Firm firm, string type, string code, DateTimeOffset now)
    {
        var job = IntegrationJobFactory.New(new(firm.Tenant, firm.Store, type, "{}", $"window-{Guid.NewGuid():N}", "window-test", now.AddMinutes(5)) { CreatedAt = now.AddHours(-1) });
        (job.Status, job.LastErrorCode) = (JobStatus.RetryScheduled, code);
        db.IntegrationJobs.Add(job);
    }

    // Invented sales with an invoice each, all of one order line and one package.
    private sealed class Billing
    {
        private readonly AppDbContext db;
        private readonly Firm firm;
        private readonly DateTimeOffset now = DateTimeOffset.UtcNow;
        private readonly PlatformConnection provider;
        private readonly LegalEntityProfile profile;
        private readonly InvoicePolicy policy;

        public Billing(AppDbContext db, Firm firm)
        {
            (this.db, this.firm) = (db, firm);
            provider = Store(firm.Tenant, PlatformCodes.TrendyolEFaturam, ConnectionStatus.Active);
            profile = new() { Id = Guid.CreateVersion7(), TenantId = firm.Tenant, Title = "Uydurma", ProtectedTaxId = "protected", MaskedTaxId = "E-Faturam", AddressSnapshotJson = "{}", ContactSnapshotJson = "{}", Status = "ACTIVE", CreatedAt = now, UpdatedAt = now };
            policy = new() { Id = Guid.CreateVersion7(), TenantId = firm.Tenant, ProviderConnectionId = provider.Id, TriggerState = "MANUAL_CONFIRMED", PackageScope = "SHIPMENT_PACKAGE", DueRule = "IMMEDIATE", RoundingRule = "LINE_HALF_AWAY_FROM_ZERO", AdjustmentRule = "REJECT_OVER_ONE_KURUS", CreatedAt = now, UpdatedAt = now };
            db.AddRange(provider, profile, policy);
        }

        public void Sale(string number, InvoiceStatus status, bool issued = false, bool returned = false, bool cancelled = false, string? mark = null, bool oldFound = false)
        {
            var (order, line, package) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
            db.Orders.Add(new Order
            {
                Id = order,
                TenantId = firm.Tenant,
                ConnectionId = firm.Store,
                ExternalOrderId = number,
                OrderNumber = number,
                Currency = "TRY",
                GrossAmount = 100,
                NetAmount = 100,
                OrderedAt = now.AddDays(-5),
                LastRemoteModifiedAt = now.AddDays(-5),
                CustomerSnapshotJson = "{}",
                ShipmentAddressSnapshotJson = "{}",
                InvoiceAddressSnapshotJson = "{}",
                DerivedStatus = cancelled ? "CANCELLED" : "DELIVERED",
                CreatedAt = now,
                UpdatedAt = now
            }.Derived());
            db.OrderLines.Add(new OrderLine { Id = line, TenantId = firm.Tenant, OrderId = order, ExternalLineId = number, Sku = "S", TitleSnapshot = "Uydurma", OrderedQuantity = 1, CancelledQuantity = cancelled ? 1 : 0, UnitPrice = 100, VatRate = 20, SourceSnapshotJson = "{}", RawStatus = "X" });
            var state = cancelled ? ShipmentPackageStatus.Cancelled : ShipmentPackageStatus.Delivered;
            db.ShipmentPackages.Add(new ShipmentPackage { Id = package, TenantId = firm.Tenant, ConnectionId = firm.Store, OrderId = order, ExternalPackageId = number, GrossAmount = 100, NetAmount = 100, Status = state, RawStatus = state.ToString(), StatusOccurredAt = now.AddDays(-2), MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.NotInvoiced, CreatedAt = now, UpdatedAt = now });
            if (returned)
            {
                var claim = Guid.CreateVersion7();
                db.ReturnClaims.Add(new ReturnClaim { Id = claim, TenantId = firm.Tenant, ConnectionId = firm.Store, OrderId = order, ExternalClaimId = number, Status = ReturnClaimStatus.Approved, RawStatus = "Accepted", LastRemoteModifiedAt = now.AddDays(-1), CreatedAt = now, UpdatedAt = now });
                db.ReturnLines.Add(new ReturnLine { Id = Guid.CreateVersion7(), TenantId = firm.Tenant, ClaimId = claim, OrderLineId = line, ExternalLineId = number, Quantity = 1, RawStatus = "Accepted" });
            }
            var invoice = Add("SALE", status, issued ? null : "TEST_REFUSED");
            if (oldFound) Add("REPLACED", InvoiceStatus.ManualReview, InvoiceReplacedDraftRead.FoundCode);
            if (mark is not null) db.InvoiceReviewMarks.Add(new InvoiceReviewMark { Id = Guid.CreateVersion7(), TenantId = firm.Tenant, PackageId = package, InvoiceId = invoice, ReasonKey = mark, MarkedByUserId = firm.Owner, MarkedAt = now });

            Guid Add(string purpose, InvoiceStatus invoiceStatus, string? code)
            {
                var id = Guid.CreateVersion7();
                db.Invoices.Add(new Invoice
                {
                    Id = id,
                    TenantId = firm.Tenant,
                    OrderId = order,
                    PackageId = package,
                    ProviderConnectionId = provider.Id,
                    LegalEntityProfileId = profile.Id,
                    InvoicePolicyId = policy.Id,
                    InvoiceType = "EARSIVFATURA",
                    SequencePurpose = purpose,
                    Status = invoiceStatus,
                    Currency = "TRY",
                    TaxExclusiveTotal = 80,
                    TaxTotal = 20,
                    PayableTotal = 100,
                    Note = "test",
                    IdempotencyKey = $"window:{id:N}",
                    LastErrorCode = code,
                    ExternalReference = issued ? number : null,
                    CreatedAt = now,
                    UpdatedAt = now
                });
                return id;
            }
        }
    }
}
