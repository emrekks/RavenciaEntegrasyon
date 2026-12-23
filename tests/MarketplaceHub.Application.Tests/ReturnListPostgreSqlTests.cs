using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Audit 2026-10-19 W4 and İ13: the Returns page's cards, filters, counts and paging come from the
// server, and returns carry the amounts the marketplace wrote for the returned lines.
[Collection("postgres-integration")]
public sealed class ReturnListPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task Summary_counts_cards_per_tab_with_every_filter_but_the_tab_and_lists_the_tabs_choices()
    {
        var seed = await SeedAsync();
        try
        {
            await using var db = fixture.CreateContext();
            var service = NewService(db);

            var all = await service.ReturnSummaryAsync(seed.TenantId, new ReturnListQuery(), CancellationToken.None);
            Assert.Equal(4, all.TabCounts["ALL"]);
            Assert.Equal(1, all.TabCounts["ACTION_REQUIRED"]);
            Assert.Equal(2, all.TabCounts["APPROVED"]);
            Assert.Equal(1, all.TabCounts["SHIPPING"]);
            Assert.Equal(0, all.TabCounts["REVIEW"]);
            Assert.Equal(["TRENDYOL", "N11"], all.Platforms.Select(x => x.PlatformCode));
            Assert.Equal(["Aras Kargo", "Yurtiçi Kargo"], all.CargoProviders);
            Assert.Equal(["SIZE", "Beğenmedim"], all.Reasons.Select(x => x.Value));
            // The n11 claim without an invoice waits for one, as on the Orders page (n11 shows no invoice; scan 25 Nov 2026 C-5).
            Assert.Equal(["FATURA_BILINMIYOR", "FATURA_KONTROLDE", "FATURA_BEKLIYOR"], all.InvoiceStatuses);
            Assert.Equal(4, all.UnfilteredCount);
            // Each choice's count is the cards that choice lists under the other filters.
            Assert.Equal(4, all.PlatformCounts!.Values.Sum());
            foreach (var (platform, count) in all.PlatformCounts)
                Assert.Equal(count, (await service.ReturnSummaryAsync(seed.TenantId, new ReturnListQuery(Platforms: [platform]), CancellationToken.None)).TabCounts["ALL"]);
            foreach (var (cargo, count) in all.CargoCounts!)
                Assert.Equal(count, (await service.ReturnSummaryAsync(seed.TenantId, new ReturnListQuery(Cargo: cargo), CancellationToken.None)).TabCounts["ALL"]);
            foreach (var (reason, count) in all.ReasonCounts!)
                Assert.Equal(count, (await service.ReturnSummaryAsync(seed.TenantId, new ReturnListQuery(ReasonKey: reason), CancellationToken.None)).TabCounts["ALL"]);
            foreach (var (label, count) in all.InvoiceStatusCounts!)
                Assert.Equal(count, (await service.ReturnSummaryAsync(seed.TenantId, new ReturnListQuery(InvoiceStatus: label), CancellationToken.None)).TabCounts["ALL"]);

            var n11 = await service.ReturnSummaryAsync(seed.TenantId, new ReturnListQuery(Platforms: ["N11"]), CancellationToken.None);
            Assert.Equal((1, 1), (n11.TabCounts["ALL"], n11.TabCounts["APPROVED"]));
            // The choices still come from the unfiltered tab.
            Assert.Equal(4, n11.UnfilteredCount);
            Assert.Equal(2, n11.Platforms.Count);

            var invoiced = await service.ReturnSummaryAsync(seed.TenantId, new ReturnListQuery(InvoiceStatus: "FATURA_KONTROLDE"), CancellationToken.None);
            Assert.Equal((1, 1), (invoiced.TabCounts["ALL"], invoiced.TabCounts["SHIPPING"]));

            var approvedTab = await service.ReturnSummaryAsync(seed.TenantId, new ReturnListQuery(Status: "APPROVED"), CancellationToken.None);
            Assert.Equal(4, approvedTab.TabCounts["ALL"]);
            Assert.Equal(2, approvedTab.UnfilteredCount);
            Assert.Equal(["Aras Kargo"], approvedTab.CargoProviders);
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    [PostgreSqlFact]
    public async Task List_pages_cards_by_cursor_or_page_and_carries_the_refund_amounts()
    {
        var seed = await SeedAsync();
        try
        {
            await using var db = fixture.CreateContext();
            var service = NewService(db);

            var first = await service.ReturnsAsync(seed.TenantId, 2, null, new ReturnListQuery(), false, CancellationToken.None);
            Assert.Equal(4, first.TotalCount);
            Assert.True(first.HasMore);
            Assert.Equal([$"{seed.SplitClaimId:D}:waiting", $"{seed.SplitClaimId:D}:approved"], first.Items.Select(x => x.RowKey));
            var waiting = first.Items[0];
            var approved = first.Items[1];
            Assert.Equal("ACTION_REQUIRED", waiting.Status);
            Assert.Equal([seed.SecondLineId], waiting.Lines!.Select(x => x.Id));
            // The amounts Trendyol wrote on the lines (a 50 unit sold, 10 off, 40 invoiced), never the order's totals.
            Assert.Equal(new ReturnAmountsView(50m, 10m, 40m, null), waiting.ReturnAmounts);
            Assert.Equal("APPROVED", approved.Status);
            Assert.Equal(new ReturnAmountsView(100m, 20m, 80m, null), approved.ReturnAmounts);

            var second = await service.ReturnsAsync(seed.TenantId, 2, first.NextCursor, new ReturnListQuery(), false, CancellationToken.None);
            Assert.False(second.HasMore);
            Assert.Null(second.NextCursor);
            Assert.Equal([seed.TransitClaimId, seed.N11ClaimId], second.Items.Select(x => x.Id));
            Assert.Equal(100m, second.Items[0].ReturnAmounts!.InvoicedAmount);
            // The n11 line has no marketplace snapshot: its amounts stay unknown.
            Assert.Null(second.Items[1].ReturnAmounts);
            var jumped = await service.ReturnsAsync(seed.TenantId, 2, null, new ReturnListQuery(), false, CancellationToken.None, page: 2);
            Assert.Equal(second.Items.Select(x => x.Id), jumped.Items.Select(x => x.Id));

            var detail = await service.ReturnAsync(seed.TenantId, seed.SplitClaimId, CancellationToken.None);
            Assert.Equal(new ReturnAmountsView(150m, 30m, 120m, null), detail.Value!.ReturnAmounts);
            Assert.Equal([40m, 80m], detail.Value.Lines!.Select(x => x.ReturnAmounts!.InvoicedAmount!.Value).Order());
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    [PostgreSqlFact]
    public async Task List_applies_the_tab_search_filters_and_the_approved_sort()
    {
        var seed = await SeedAsync();
        try
        {
            await using var db = fixture.CreateContext();
            var service = NewService(db);

            var approved = await service.ReturnsAsync(seed.TenantId, 20, null, new ReturnListQuery(Status: "APPROVED", Sort: "ORDERED_ASC"), false, CancellationToken.None);
            Assert.Equal([$"{seed.SplitClaimId:D}:approved", null], approved.Items.Select(x => x.RowKey));
            Assert.Equal([seed.SplitClaimId, seed.N11ClaimId], approved.Items.Select(x => x.Id));
            var newestFirst = await service.ReturnsAsync(seed.TenantId, 20, null, new ReturnListQuery(Status: "APPROVED", Sort: "ORDERED_DESC"), false, CancellationToken.None);
            Assert.Equal([seed.N11ClaimId, seed.SplitClaimId], newestFirst.Items.Select(x => x.Id));

            var actionRequired = await service.ReturnsAsync(seed.TenantId, 20, null, new ReturnListQuery(Status: "ACTION_REQUIRED"), false, CancellationToken.None);
            Assert.Equal([$"{seed.SplitClaimId:D}:waiting"], actionRequired.Items.Select(x => x.RowKey));

            var byName = await service.ReturnsAsync(seed.TenantId, 20, null, new ReturnListQuery(Search: "Ayşe"), false, CancellationToken.None);
            Assert.Equal(2, byName.TotalCount);
            Assert.All(byName.Items, item => Assert.Equal(seed.SplitClaimId, item.Id));
            var byEmail = await service.ReturnsAsync(seed.TenantId, 20, null, new ReturnListQuery(Search: "ayse@example"), false, CancellationToken.None);
            Assert.Empty(byEmail.Items);
            var bySku = await service.ReturnsAsync(seed.TenantId, 20, null, new ReturnListQuery(Search: "RET-SKU-3"), false, CancellationToken.None);
            Assert.Equal([seed.TransitClaimId], bySku.Items.Select(x => x.Id));
            // The reason is searched ignoring case the Turkish way, whatever the database locale (O3).
            var byReason = await service.ReturnsAsync(seed.TenantId, 20, null, new ReturnListQuery(Search: "BEĞENMEDİM"), false, CancellationToken.None);
            Assert.Equal([seed.TransitClaimId], byReason.Items.Select(x => x.Id));
            var byReasonText = await service.ReturnsAsync(seed.TenantId, 20, null, new ReturnListQuery(Search: "KÜÇÜK"), false, CancellationToken.None);
            Assert.All(byReasonText.Items, item => Assert.Equal(seed.SplitClaimId, item.Id));
            Assert.Equal(2, byReasonText.TotalCount);

            var filtered = await service.ReturnsAsync(seed.TenantId, 20, null, new ReturnListQuery(Platforms: ["TRENDYOL"], Cargo: "Aras Kargo", ReasonKey: "SIZE"), false, CancellationToken.None);
            Assert.Equal(2, filtered.TotalCount);
            var invoiced = await service.ReturnsAsync(seed.TenantId, 20, null, new ReturnListQuery(InvoiceStatus: "FATURA_KONTROLDE"), false, CancellationToken.None);
            Assert.Equal([seed.TransitClaimId], invoiced.Items.Select(x => x.Id));
            var none = await service.ReturnsAsync(seed.TenantId, 20, null, new ReturnListQuery(Platforms: ["__NONE__"]), false, CancellationToken.None);
            Assert.Equal(0, none.TotalCount);
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // Owner, 11 Nov 2026: "İade Talep Tarihi" filters by the claim's own request date in Istanbul days, the default order
    // is the newest request, and a claim without a request date is left out only while a range is set.
    [PostgreSqlFact]
    public async Task The_request_date_filters_the_list_and_the_counts_by_istanbul_days_and_sorts_the_list()
    {
        var seed = await SeedAsync();
        try
        {
            await using (var setup = fixture.CreateContext())
            {
                // 3 Nov 00:30 Istanbul is still 2 Nov in UTC; 5 Nov 10:00 UTC; the n11 claim has no request date.
                (await setup.ReturnClaims.SingleAsync(x => x.Id == seed.SplitClaimId)).RequestedAt = new DateTimeOffset(2026, 11, 2, 21, 30, 0, TimeSpan.Zero);
                (await setup.ReturnClaims.SingleAsync(x => x.Id == seed.TransitClaimId)).RequestedAt = new DateTimeOffset(2026, 11, 5, 10, 0, 0, TimeSpan.Zero);
                await setup.SaveChangesAsync();
            }
            await using var db = fixture.CreateContext();
            var service = NewService(db);
            var istanbul = TimeSpan.FromHours(3);

            var nov3 = new ReturnListQuery(DateFrom: new DateTimeOffset(2026, 11, 3, 0, 0, 0, istanbul), DateTo: new DateTimeOffset(2026, 11, 3, 23, 59, 59, 999, istanbul));
            var day = await service.ReturnsAsync(seed.TenantId, 20, null, nov3, false, CancellationToken.None);
            Assert.All(day.Items, item => Assert.Equal(seed.SplitClaimId, item.Id));
            Assert.Equal(2, day.TotalCount);
            Assert.Equal(2, (await service.ReturnSummaryAsync(seed.TenantId, nov3, CancellationToken.None)).TabCounts["ALL"]);

            var wide = new ReturnListQuery(DateFrom: new DateTimeOffset(2026, 1, 1, 0, 0, 0, istanbul), DateTo: new DateTimeOffset(2026, 12, 31, 23, 59, 59, istanbul));
            Assert.DoesNotContain(seed.N11ClaimId, (await service.ReturnsAsync(seed.TenantId, 20, null, wide, false, CancellationToken.None)).Items.Select(x => x.Id));
            Assert.Equal(3, (await service.ReturnSummaryAsync(seed.TenantId, wide, CancellationToken.None)).TabCounts["ALL"]);

            var all = await service.ReturnsAsync(seed.TenantId, 20, null, new ReturnListQuery(), false, CancellationToken.None);
            Assert.Equal([seed.TransitClaimId, seed.SplitClaimId, seed.SplitClaimId, seed.N11ClaimId], all.Items.Select(x => x.Id));
            Assert.Equal(new DateTimeOffset(2026, 11, 5, 10, 0, 0, TimeSpan.Zero), all.Items[0].RequestedAt);
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // Scan 25 Nov 2026 C-3: the Analiz tab counted the claims with an unknown status word and listed none; a split claim's
    // rejected line was on neither card, and a line without a status counted as waiting even on an approved claim.
    [PostgreSqlFact]
    public async Task The_analysis_tab_lists_what_it_counts_and_a_split_claim_loses_no_line()
    {
        var seed = await SeedAsync();
        try
        {
            await using (var setup = fixture.CreateContext())
            {
                var transit = await setup.ReturnClaims.SingleAsync(x => x.Id == seed.TransitClaimId);
                transit.Status = ReturnClaimStatus.Unknown;
                transit.RawStatus = "SomethingNew";
                var split = await setup.ReturnClaims.SingleAsync(x => x.Id == seed.SplitClaimId);
                var line = await setup.OrderLines.SingleAsync(x => x.Id == seed.FirstLineId);
                var third = new OrderLine { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, OrderId = line.OrderId, ExternalLineId = "RET-SKU-5", Sku = "RET-SKU-5", TitleSnapshot = "Ürün RET-SKU-5", OrderedQuantity = 1m, DeliveredQuantity = 1m, ShippedQuantity = 1m, UnitPrice = 10m, VatRate = 20m, RawStatus = "Delivered" };
                setup.OrderLines.Add(third);
                setup.ReturnLines.Add(new ReturnLine { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ClaimId = split.Id, OrderLineId = third.Id, ExternalLineId = "r-RET-SKU-5", Quantity = 1m, RawStatus = "Rejected" });
                await setup.SaveChangesAsync();
            }
            foreach (var stale in new[] { false, true })
            {
                // Both ways the page is built: from the card columns, and computed from the lines when a column is stale.
                if (stale)
                    await using (var breaker = fixture.CreateContext())
                        await breaker.ReturnClaims.Where(x => x.TenantId == seed.TenantId).ExecuteUpdateAsync(set => set.SetProperty(x => x.CardSplit, (bool?)null));
                await using var db = fixture.CreateContext();
                var service = NewService(db);
                var review = await service.ReturnsAsync(seed.TenantId, 20, null, new ReturnListQuery(Status: "REVIEW"), false, CancellationToken.None);
                Assert.Equal([seed.TransitClaimId], review.Items.Select(x => x.Id));
                Assert.Equal(1, (await service.ReturnSummaryAsync(seed.TenantId, new ReturnListQuery(), CancellationToken.None)).TabCounts["REVIEW"]);

                var waiting = await service.ReturnsAsync(seed.TenantId, 20, null, new ReturnListQuery(Status: "ACTION_REQUIRED"), false, CancellationToken.None);
                var card = Assert.Single(waiting.Items);
                Assert.Equal(2, card.Lines!.Count);
                Assert.Contains(seed.SecondLineId, card.Lines.Select(x => x.Id));
                Assert.Equal([seed.SplitClaimId], (await service.ReturnsAsync(seed.TenantId, 20, null, new ReturnListQuery(Search: "RET-SKU-5"), false, CancellationToken.None)).Items.Select(x => x.Id).Distinct());
            }
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // Scan 25 Nov 2026 C-4: a partly cancelled order's returned unit showed "0 adet" (the page takes the cancelled units off
    // the quantity). A return card's line carries its returned units and no cancelled ones.
    [PostgreSqlFact]
    public async Task A_return_line_of_a_partly_cancelled_order_shows_its_returned_units()
    {
        var seed = await SeedAsync();
        try
        {
            await using (var setup = fixture.CreateContext())
                await setup.OrderLines.Where(line => line.Id == seed.SecondLineId).ExecuteUpdateAsync(set => set.SetProperty(line => line.CancelledQuantity, 1m));
            await using var db = fixture.CreateContext();
            var page = await NewService(db).ReturnsAsync(seed.TenantId, 20, null, new ReturnListQuery(Status: "ACTION_REQUIRED"), false, CancellationToken.None);
            var line = Assert.Single(Assert.Single(page.Items).Lines!);
            Assert.Equal(seed.SecondLineId, line.Id);
            Assert.Equal((1m, 0m), (line.OrderedQuantity, line.CancelledQuantity));
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // L91-4: an exchange made (rejected on the marketplace, listed with the approved ones) sorts by its last change; it had no
    // date and came last in "En Yeni Onay". Both ways the page is sorted: by the card columns, and without them.
    [PostgreSqlFact]
    public async Task An_exchange_made_takes_its_place_in_the_newest_approval_order()
    {
        var seed = await SeedAsync();
        try
        {
            await using (var setup = fixture.CreateContext())
            {
                var exchange = await setup.ReturnClaims.SingleAsync(x => x.Id == seed.TransitClaimId);
                (exchange.Status, exchange.RawStatus) = (ReturnClaimStatus.Rejected, "Rejected");
                (exchange.CustomerRequest, exchange.ResolvedWith) = (ReturnCustomerRequestPolicy.Change, ReturnCustomerRequestPolicy.Change);
                exchange.LastRemoteModifiedAt = fixture.Now.AddDays(-1);
                (await setup.ReturnClaims.SingleAsync(x => x.Id == seed.N11ClaimId)).LastRemoteModifiedAt = fixture.Now.AddDays(-2);
                await setup.SaveChangesAsync();
            }
            foreach (var unfilled in new[] { false, true })
            {
                if (unfilled)
                    await using (var breaker = fixture.CreateContext())
                        await breaker.ReturnClaims.Where(x => x.TenantId == seed.TenantId).ExecuteUpdateAsync(set => set.SetProperty(x => x.TabGroup, (string?)null).SetProperty(x => x.CardSplit, (bool?)null).SetProperty(x => x.ApprovedAt, (DateTimeOffset?)null));
                await using var db = fixture.CreateContext();
                Assert.Equal(!unfilled, (await NewService(db).ReturnQueries.ReturnColumnStateAsync(seed.TenantId, CancellationToken.None)).Fresh);
                var newest = await NewService(db).ReturnsAsync(seed.TenantId, 20, null, new ReturnListQuery(Status: "APPROVED", Sort: "APPROVED_DESC"), false, CancellationToken.None);
                Assert.Equal([seed.TransitClaimId, seed.N11ClaimId], newest.Items.Select(x => x.Id).Where(id => id != seed.SplitClaimId));
            }
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // L23-4: a store that sells on Shopify alone sees its returns too.
    [PostgreSqlFact]
    public async Task The_page_lists_the_returns_of_a_store_with_only_shopify_connected()
    {
        var seed = await SeedAsync();
        try
        {
            await using (var setup = fixture.CreateContext())
            {
                await setup.PlatformConnections.Where(x => x.TenantId == seed.TenantId && x.PlatformCode == "N11").ExecuteUpdateAsync(set => set.SetProperty(x => x.PlatformCode, "SHOPIFY"));
                await setup.PlatformConnections.Where(x => x.TenantId == seed.TenantId && x.PlatformCode == "TRENDYOL").ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, "DISABLED"));
            }
            await using var db = fixture.CreateContext();
            var service = NewService(db);
            var page = await service.ReturnsAsync(seed.TenantId, 20, null, new ReturnListQuery(), false, CancellationToken.None);
            Assert.Equal([seed.N11ClaimId], page.Items.Select(x => x.Id));
            Assert.Equal(1, (await service.ReturnSummaryAsync(seed.TenantId, new ReturnListQuery(), CancellationToken.None)).TabCounts["ALL"]);
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    private static MarketplaceSalesService NewService(AppDbContext db) =>
        new(db, new CursorCodec(new EphemeralDataProtectionProvider(), TimeProvider.System), new ConfigurationBuilder().Build(), null!, null!, null!, null!, TimeProvider.System);

    private sealed record Seed(Guid TenantId, Guid SplitClaimId, Guid TransitClaimId, Guid N11ClaimId, Guid FirstLineId, Guid SecondLineId);

    private async Task<Seed> SeedAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"return-list-{Guid.NewGuid():N}", DisplayName = "return-list", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        PlatformConnection Connection(string platform, string name) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platform, Environment = "PRODUCTION", DisplayName = name, ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1" };
        var trendyol = Connection("TRENDYOL", "Trendyol Mağaza");
        var n11 = Connection("N11", "N11 Mağaza");
        Order NewOrder(PlatformConnection connection, string number, decimal gross, decimal discount, string customer, DateTimeOffset orderedAt) => new Order
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            ExternalOrderId = number,
            OrderNumber = number,
            Currency = "TRY",
            GrossAmount = gross,
            DiscountAmount = discount,
            NetAmount = gross - discount,
            OrderedAt = orderedAt,
            LastRemoteModifiedAt = orderedAt,
            CustomerSnapshotJson = customer,
            ShipmentAddressSnapshotJson = "{}",
            InvoiceAddressSnapshotJson = "{}",
            DerivedStatus = "DELIVERED",
            CreatedAt = now,
            UpdatedAt = now,
            Version = 1
        }.Derived();
        OrderLine NewLine(Order order, string sku, decimal quantity, decimal price, string? snapshot = null) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = order.Id, ExternalLineId = sku, Sku = sku, TitleSnapshot = $"Ürün {sku}", OrderedQuantity = quantity, DeliveredQuantity = quantity, ShippedQuantity = quantity, UnitPrice = price, VatRate = 20m, RawStatus = "Delivered", SourceSnapshotJson = snapshot };
        // Claims made in the same millisecond get random-order ids; one millisecond apart they sort in the order made.
        var claimTick = 0;
        ReturnClaim NewClaim(PlatformConnection connection, Order order, ReturnClaimStatus status, string raw, string? cargo, string? reasonCode, string? reasonText) => new()
        {
            Id = Guid.CreateVersion7(now.AddMilliseconds(++claimTick)),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            OrderId = order.Id,
            ExternalClaimId = $"claim-{Guid.NewGuid():N}",
            Status = status,
            RawStatus = raw,
            CargoProviderName = cargo,
            ReasonCode = reasonCode,
            ReasonText = reasonText,
            LastRemoteModifiedAt = now,
            CreatedAt = now,
            UpdatedAt = now,
            Version = 1
        };
        ReturnLine NewReturnLine(ReturnClaim claim, OrderLine line, decimal quantity, string? raw) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ClaimId = claim.Id, OrderLineId = line.Id, ExternalLineId = $"r-{line.Sku}", Quantity = quantity, RawStatus = raw };

        var splitOrder = NewOrder(trendyol, "RET-1001", 200m, 40m, """{"customerFirstName":"Ayşe","customerLastName":"Yılmaz","customerEmail":"ayse@example.com"}""", now.AddDays(-10));
        var firstLine = NewLine(splitOrder, "RET-SKU-1", 1m, 100m, """{"quantity":1,"amount":100,"discount":20,"price":80}""");
        var secondLine = NewLine(splitOrder, "RET-SKU-2", 2m, 50m, """{"quantity":2,"amount":50,"discount":10,"price":40}""");
        var transitOrder = NewOrder(trendyol, "RET-1002", 100m, 0m, """{"customerFirstName":"Mehmet"}""", now.AddDays(-8));
        var transitLine = NewLine(transitOrder, "RET-SKU-3", 1m, 100m, """{"quantity":1,"amount":100,"discount":0,"price":100}""");
        var n11Order = NewOrder(n11, "RET-1003", 50m, 0m, """{"customerFirstName":"Can"}""", now.AddDays(-5));
        var n11Line = NewLine(n11Order, "RET-SKU-4", 1m, 50m);
        var splitClaim = NewClaim(trendyol, splitOrder, ReturnClaimStatus.ActionRequired, "WaitingInAction", " Aras Kargo", "SIZE", "Beden küçük");
        var transitClaim = NewClaim(trendyol, transitOrder, ReturnClaimStatus.InTransit, "InTransit", "Yurtiçi", null, "Beğenmedim");
        var n11Claim = NewClaim(n11, n11Order, ReturnClaimStatus.Approved, "Approved", null, "SIZE", null);

        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.AddRange(trendyol, n11);
        db.Orders.AddRange(splitOrder, transitOrder, n11Order);
        db.OrderLines.AddRange(firstLine, secondLine, transitLine, n11Line);
        db.ShipmentPackages.Add(new ShipmentPackage
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = trendyol.Id,
            OrderId = transitOrder.Id,
            ExternalPackageId = "ret-pkg-2",
            GrossAmount = 100m,
            NetAmount = 100m,
            Status = ShipmentPackageStatus.Delivered,
            RawStatus = "Delivered",
            StatusOccurredAt = now.AddDays(-7),
            MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Invoiced,
            CreatedAt = now,
            UpdatedAt = now,
            Version = 1
        });
        db.ReturnClaims.AddRange(splitClaim, transitClaim, n11Claim);
        db.ReturnLines.AddRange(
            NewReturnLine(splitClaim, firstLine, 1m, "Accepted"),
            NewReturnLine(splitClaim, secondLine, 1m, "WaitingInAction"),
            NewReturnLine(transitClaim, transitLine, 1m, null),
            NewReturnLine(n11Claim, n11Line, 1m, null));
        await db.SaveChangesAsync();
        return new(tenant.Id, splitClaim.Id, transitClaim.Id, n11Claim.Id, firstLine.Id, secondLine.Id);
    }

    // Every row these tests create is removed; nothing here queues a job, but any found is removed too.
    private async Task CleanupAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.JobAttempts.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnDecisions.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnClaims.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ShipmentPackages.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OrderLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Orders.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(row => row.Id == tenantId).ExecuteDeleteAsync();
    }
}
