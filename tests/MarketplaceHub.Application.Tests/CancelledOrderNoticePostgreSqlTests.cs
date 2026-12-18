using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// "Sipariş İptal Edildi" (owner, 28 Nov 2026): an order the owner already had as work and that the marketplace cancels
// leaves one shared bell notice per store and run (CancelledOrderNoticePolicy). Invented order numbers only.
[Collection("postgres-integration")]
public sealed class CancelledOrderNoticePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task AnOrderCancelledAfterItWasWorkIsAnnouncedOnce()
    {
        var (tenant, connection) = await SeedAsync();
        await SetHotCursorAsync(tenant.Id, connection.Id, completed: true);
        var now = DateTimeOffset.UtcNow;
        await RunAsync(tenant.Id, connection.Id, Remote("CNC-A-0001", now.AddHours(-3)));
        Assert.Empty(await CancelNoticesAsync(tenant.Id));

        await RunAsync(tenant.Id, connection.Id, Remote("CNC-A-0001", now.AddHours(-3), now.AddMinutes(-5), "Cancelled"));
        var row = Assert.Single(await CancelNoticesAsync(tenant.Id));
        Assert.Null(row.UserId);
        Assert.Equal(("ORDER", "WARNING", "Sipariş İptal Edildi", 1), (row.Category, row.Severity, row.Title, row.Count));
        Assert.Equal(("1 Pazarama siparişi iptal edildi ve stok değişmedi.", "/orders?search=CNC-A-0001", "Siparişe Git"), (row.Message, row.Href, row.ActionLabel));
        // The card shows the order on its subject row; the sentence does not repeat it.
        Assert.DoesNotContain("CNC-A-0001", row.Message, StringComparison.Ordinal);
        Assert.Equal("CNC-A-0001", System.Text.Json.JsonDocument.Parse(row.Payload!).RootElement.GetProperty("subject").GetProperty("label").GetString());

        // The cancelled order read again in another run: nothing new.
        await RunAsync(tenant.Id, connection.Id, Remote("CNC-A-0001", now.AddHours(-3), now.AddMinutes(-1), "Cancelled"));
        Assert.Single(await CancelNoticesAsync(tenant.Id));
    }

    [PostgreSqlFact]
    public async Task AwaitingPaymentFirstSightAndOldCancellationsAreSilent()
    {
        var (tenant, connection) = await SeedAsync();
        await SetHotCursorAsync(tenant.Id, connection.Id, completed: true);
        var now = DateTimeOffset.UtcNow;
        // Cancelled while awaiting payment (never announced as new).
        await RunAsync(tenant.Id, connection.Id, Remote("CNC-P-0001", now.AddHours(-2), status: "Awaiting"));
        await RunAsync(tenant.Id, connection.Id, Remote("CNC-P-0001", now.AddHours(-2), now.AddMinutes(-5), "Cancelled"));
        // First seen already cancelled.
        await RunAsync(tenant.Id, connection.Id, Remote("CNC-P-0002", now.AddHours(-2), status: "Cancelled", quantityCancelled: false));
        // Placed more than 30 days ago.
        await RunAsync(tenant.Id, connection.Id, Remote("CNC-P-0003", now.AddDays(-40)));
        await RunAsync(tenant.Id, connection.Id, Remote("CNC-P-0003", now.AddDays(-40), now.AddMinutes(-2), "Cancelled"));
        await using (var db = fixture.CreateContext())
            Assert.Equal(3, await db.Orders.CountAsync(x => x.TenantId == tenant.Id && x.DerivedStatus == "CANCELLED"));
        Assert.Empty(await CancelNoticesAsync(tenant.Id));
    }

    [PostgreSqlFact]
    public async Task NothingIsAnnouncedWhileTheStoreCatchesUp()
    {
        var (tenant, connection) = await SeedAsync();
        await SetHotCursorAsync(tenant.Id, connection.Id, completed: false);
        var now = DateTimeOffset.UtcNow;
        await RunAsync(tenant.Id, connection.Id, Remote("CNC-C-0001", now.AddHours(-3)));
        await RunAsync(tenant.Id, connection.Id, Remote("CNC-C-0001", now.AddHours(-3), now.AddMinutes(-5), "Cancelled"));
        Assert.Empty(await CancelNoticesAsync(tenant.Id));
    }

    [PostgreSqlFact]
    public async Task TwoStoresInOneRunLeaveTwoNotices()
    {
        var (tenant, first) = await SeedAsync();
        var second = await AddConnectionAsync(tenant.Id, "İkinci Mağaza");
        await SetHotCursorAsync(tenant.Id, first.Id, completed: true);
        await SetHotCursorAsync(tenant.Id, second.Id, completed: true);
        var now = DateTimeOffset.UtcNow;
        await using (var db = fixture.CreateContext())
        {
            var processor = Processor(db);
            processor.BeginNewOrderNotices(false, "{}");
            await processor.UpsertOrders(tenant.Id, first.Id, [Remote("CNC-T-0001", now.AddHours(-4)), Remote("CNC-T-0002", now.AddHours(-4))], CancellationToken.None);
            await processor.UpsertOrders(tenant.Id, second.Id, [Remote("CNC-T-0003", now.AddHours(-4))], CancellationToken.None);
            await processor.RecordNewOrderNoticesAsync(tenant.Id);
        }
        await using (var db = fixture.CreateContext())
        {
            var processor = Processor(db);
            processor.BeginNewOrderNotices(false, "{}");
            await processor.UpsertOrders(tenant.Id, first.Id, [Remote("CNC-T-0001", now.AddHours(-4), now.AddMinutes(-3), "Cancelled"), Remote("CNC-T-0002", now.AddHours(-4), now.AddMinutes(-3), "Cancelled")], CancellationToken.None);
            await processor.UpsertOrders(tenant.Id, second.Id, [Remote("CNC-T-0003", now.AddHours(-4), now.AddMinutes(-3), "Cancelled")], CancellationToken.None);
            await processor.RecordNewOrderNoticesAsync(tenant.Id);
        }
        var rows = await CancelNoticesAsync(tenant.Id);
        Assert.Equal(2, rows.Count);
        var many = rows.Single(x => x.ClientKey.Contains(first.Id.ToString("N"), StringComparison.Ordinal));
        Assert.Equal(("2 Pazarama siparişi iptal edildi ve stok değişmedi.", CancelledOrderNoticePolicy.CancelledTabHref), (many.Message, many.Href));
        Assert.Equal("İkinci Mağaza", rows.Single(x => x != many).StoreName);
    }

    // Kısmi İptal as the İptal card counts it: not cancelled whole, a stored line with a cancelled quantity. Announced once,
    // when the first line is cancelled; the rest cancelled later is announced as the order's cancellation.
    [PostgreSqlFact]
    public async Task APartialCancellationIsAnnouncedOnceAndTheLaterWholeCancellationAgain()
    {
        var (tenant, connection) = await SeedAsync();
        await SetHotCursorAsync(tenant.Id, connection.Id, completed: true);
        var now = DateTimeOffset.UtcNow;
        await RunAsync(tenant.Id, connection.Id, TwoLines("CNC-K-0001", now.AddHours(-5), now.AddHours(-5), "Created", cancelSecond: false));
        await RunAsync(tenant.Id, connection.Id, TwoLines("CNC-K-0001", now.AddHours(-5), now.AddMinutes(-20), "Created", cancelSecond: true));
        await using (var db = fixture.CreateContext())
        {
            var order = await db.Orders.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ExternalOrderId == "CNC-K-0001");
            Assert.NotEqual("CANCELLED", order.DerivedStatus);
            Assert.True(await db.OrderLines.AnyAsync(x => x.OrderId == order.Id && x.CancelledQuantity > 0));
        }
        var partial = Assert.Single(await CancelNoticesAsync(tenant.Id));
        Assert.Equal("1 Pazarama siparişinde kısmi iptal var ve stok değişmedi.", partial.Message);

        // Read again: nothing.
        await RunAsync(tenant.Id, connection.Id, TwoLines("CNC-K-0001", now.AddHours(-5), now.AddMinutes(-15), "Created", cancelSecond: true));
        Assert.Single(await CancelNoticesAsync(tenant.Id));

        // The rest is cancelled: the order's cancellation.
        await RunAsync(tenant.Id, connection.Id, TwoLines("CNC-K-0001", now.AddHours(-5), now.AddMinutes(-10), "Cancelled", cancelSecond: true, cancelFirst: true));
        var rows = await CancelNoticesAsync(tenant.Id);
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, row => row.Message == "1 Pazarama siparişi iptal edildi ve stok değişmedi.");
    }

    // Owner, 6 Dec 2026: the notice says whether the cancelled units went back to panel stock, from the ledger rows the run
    // stored. A matched line gives its unit back; an unmatched line (the tests above) leaves "stok değişmedi".
    [PostgreSqlFact]
    public async Task AWholeCancellationOfAMatchedLineSaysTheUnitWentBackToStock()
    {
        var (tenant, connection) = await SeedAsync();
        await SetHotCursorAsync(tenant.Id, connection.Id, completed: true);
        var item = await AddStockedVariantAsync(tenant.Id, "SKU-CANCEL", 10m);
        var now = DateTimeOffset.UtcNow;
        await RunAsync(tenant.Id, connection.Id, Remote("CNC-S-0001", now.AddHours(-3)));
        Assert.Equal(9m, await OnHandAsync(item));

        await RunAsync(tenant.Id, connection.Id, Remote("CNC-S-0001", now.AddHours(-3), now.AddMinutes(-5), "Cancelled"));
        Assert.Equal(10m, await OnHandAsync(item));
        var row = Assert.Single(await CancelNoticesAsync(tenant.Id));
        Assert.Equal("1 Pazarama siparişi iptal edildi ve 1 adet ürün stoğa geri eklendi.", row.Message);
    }

    [PostgreSqlFact]
    public async Task APartialCancellationOfAMatchedLineSaysTheUnitWentBackToStock()
    {
        var (tenant, connection) = await SeedAsync();
        await SetHotCursorAsync(tenant.Id, connection.Id, completed: true);
        var item = await AddStockedVariantAsync(tenant.Id, "SKU-CANCEL-2", 5m);
        var now = DateTimeOffset.UtcNow;
        await RunAsync(tenant.Id, connection.Id, TwoLines("CNC-SK-0001", now.AddHours(-5), now.AddHours(-5), "Created", cancelSecond: false));
        Assert.Equal(4m, await OnHandAsync(item));

        await RunAsync(tenant.Id, connection.Id, TwoLines("CNC-SK-0001", now.AddHours(-5), now.AddMinutes(-20), "Created", cancelSecond: true));
        Assert.Equal(5m, await OnHandAsync(item));
        var row = Assert.Single(await CancelNoticesAsync(tenant.Id));
        Assert.Equal("1 Pazarama siparişinde kısmi iptal var ve 1 adet ürün stoğa geri eklendi.", row.Message);
    }

    [PostgreSqlFact]
    public async Task ACancellationAfterTheUnitAlreadyCameBackSaysTheStockDidNotChange()
    {
        // The matched line came cancelled on the first read, so panel stock never gave its unit; the order's later
        // cancellation (of its unmatched line) gives nothing back and the notice says the stock did not change.
        var (tenant, connection) = await SeedAsync();
        await SetHotCursorAsync(tenant.Id, connection.Id, completed: true);
        var item = await AddStockedVariantAsync(tenant.Id, "SKU-CANCEL-2", 5m);
        var now = DateTimeOffset.UtcNow;
        await RunAsync(tenant.Id, connection.Id, TwoLines("CNC-SU-0001", now.AddHours(-5), now.AddHours(-5), "Created", cancelSecond: true));
        Assert.Equal(5m, await OnHandAsync(item));
        Assert.Empty(await CancelNoticesAsync(tenant.Id));

        await RunAsync(tenant.Id, connection.Id, TwoLines("CNC-SU-0001", now.AddHours(-5), now.AddMinutes(-10), "Cancelled", cancelSecond: true, cancelFirst: true));
        Assert.Equal(5m, await OnHandAsync(item));
        var row = Assert.Single(await CancelNoticesAsync(tenant.Id));
        Assert.Equal("1 Pazarama siparişi iptal edildi ve stok değişmedi.", row.Message);
    }

    [PostgreSqlFact]
    public async Task ACancelledOrderWithAnIssuedInvoiceSaysTheInvoiceNeedsTheOwner()
    {
        var (tenant, connection) = await SeedAsync();
        await SetHotCursorAsync(tenant.Id, connection.Id, completed: true);
        var now = DateTimeOffset.UtcNow;
        await RunAsync(tenant.Id, connection.Id, Remote("CNC-F-0001", now.AddHours(-6)));
        await using (var db = fixture.CreateContext())
        {
            var order = await db.Orders.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ExternalOrderId == "CNC-F-0001");
            var provider = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL_EFATURAM", Environment = "PRODUCTION", DisplayName = "E-Faturam", ExternalStoreId = $"efaturam-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}" };
            var profile = new LegalEntityProfile { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "cnc-profile", ProtectedTaxId = "protected", MaskedTaxId = "E-Faturam", AddressSnapshotJson = "{}", ContactSnapshotJson = "{}", Status = "ACTIVE", CreatedAt = now, UpdatedAt = now };
            var policy = new InvoicePolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProviderConnectionId = provider.Id, TriggerState = "MANUAL_CONFIRMED", PackageScope = "SHIPMENT_PACKAGE", DueRule = "IMMEDIATE", RoundingRule = "LINE_HALF_AWAY_FROM_ZERO", AdjustmentRule = "REJECT_OVER_ONE_KURUS", CreatedAt = now, UpdatedAt = now };
            db.PlatformConnections.Add(provider);
            db.LegalEntityProfiles.Add(profile);
            db.InvoicePolicies.Add(policy);
            db.Invoices.Add(new Invoice
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                OrderId = order.Id,
                ProviderConnectionId = provider.Id,
                LegalEntityProfileId = profile.Id,
                InvoicePolicyId = policy.Id,
                InvoiceType = "EARSIVFATURA",
                SequencePurpose = "SALE",
                Status = InvoiceStatus.Completed,
                Currency = "TRY",
                TaxExclusiveTotal = 100m,
                TaxTotal = 20m,
                PayableTotal = 120m,
                Note = "test",
                IdempotencyKey = $"cnc-invoice:{Guid.NewGuid():N}",
                InvoiceNumber = "TST2026000000001",
                ExternalReference = "ext-cnc-1",
                IssuedAt = now.AddHours(-2),
                CreatedAt = now.AddHours(-2),
                UpdatedAt = now.AddHours(-2)
            });
            await db.SaveChangesAsync();
        }
        await RunAsync(tenant.Id, connection.Id, Remote("CNC-F-0001", now.AddHours(-6), now.AddMinutes(-4), "Cancelled"));
        var row = Assert.Single(await CancelNoticesAsync(tenant.Id));
        Assert.Equal("1 Pazarama siparişi iptal edildi ve stok değişmedi; kesilmiş faturası için e-Arşiv iptali veya iade faturası gerekiyor.", row.Message);
        // The invoice itself is left to its own flow.
        await using var check = fixture.CreateContext();
        Assert.Equal(InvoiceStatus.Completed, (await check.Invoices.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id)).Status);
    }

    [PostgreSqlFact]
    public async Task TheBellListsOnlyItsOwnTenantsCancellationsAndBrowsersCannotWriteThem()
    {
        var (tenantA, connectionA) = await SeedAsync();
        var (tenantB, connectionB) = await SeedAsync();
        foreach (var (tenantId, connectionId, number) in new[] { (tenantA.Id, connectionA.Id, "CNC-I-0001"), (tenantB.Id, connectionB.Id, "CNC-I-0002") })
        {
            await SetHotCursorAsync(tenantId, connectionId, completed: true);
            var now = DateTimeOffset.UtcNow;
            await RunAsync(tenantId, connectionId, Remote(number, now.AddHours(-2)));
            await RunAsync(tenantId, connectionId, Remote(number, now.AddHours(-2), now.AddMinutes(-1), "Cancelled"));
        }
        var user = Guid.CreateVersion7();
        Assert.True(PanelNotificationPolicy.IsServerKey($"{CancelledOrderNoticePolicy.KeyPrefix}x"));
        await using var db = fixture.CreateContext();
        var service = new PanelNotificationService(db, fixture.TimeProvider);
        var listedA = (await service.NewOrdersAsync(tenantA.Id, user, CancellationToken.None)).Where(x => x.ClientKey.StartsWith(CancelledOrderNoticePolicy.KeyPrefix, StringComparison.Ordinal)).ToList();
        Assert.Equal("1 Pazarama siparişi iptal edildi ve stok değişmedi.", Assert.Single(listedA).Message);
        Assert.True(listedA[0].Shared);
        Assert.DoesNotContain(await service.NewOrdersAsync(tenantB.Id, user, CancellationToken.None), x => (x.Href ?? "").Contains("CNC-I-0001", StringComparison.Ordinal));
    }

    [PostgreSqlFact]
    public async Task AFailedNoticeWriteNeverFailsTheCancellation()
    {
        var (tenant, connection) = await SeedAsync();
        await SetHotCursorAsync(tenant.Id, connection.Id, completed: true);
        var suffix = connection.Id.ToString("N");
        await using (var db = fixture.CreateContext())
        {
            // The suffix is a Guid's hex digits, nothing a caller typed.
            var create = $"""
                CREATE FUNCTION ops.refuse_cancel_notice_{suffix}() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN IF NEW."ClientKey" LIKE 'cancelled-orders:{suffix}%' THEN RAISE EXCEPTION 'refused for the test'; END IF; RETURN NEW; END $$;
                CREATE TRIGGER refuse_cancel_notice_{suffix} BEFORE INSERT ON ops.panel_notifications FOR EACH ROW EXECUTE FUNCTION ops.refuse_cancel_notice_{suffix}();
                """;
            await db.Database.ExecuteSqlRawAsync(create);
        }
        try
        {
            var now = DateTimeOffset.UtcNow;
            await RunAsync(tenant.Id, connection.Id, Remote("CNC-X-0001", now.AddHours(-2)));
            await RunAsync(tenant.Id, connection.Id, Remote("CNC-X-0001", now.AddHours(-2), now.AddMinutes(-1), "Cancelled"));
            await using var check = fixture.CreateContext();
            Assert.Equal("CANCELLED", (await check.Orders.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id)).DerivedStatus);
            Assert.Empty(await CancelNoticesAsync(tenant.Id));
            // The new-order notice of the same store was written all the same.
            Assert.True(await check.PanelNotifications.AnyAsync(x => x.TenantId == tenant.Id && x.ClientKey.StartsWith(NewOrderNoticePolicy.KeyPrefix)));
        }
        finally
        {
            await using var db = fixture.CreateContext();
            var drop = $"DROP TRIGGER IF EXISTS refuse_cancel_notice_{suffix} ON ops.panel_notifications; DROP FUNCTION IF EXISTS ops.refuse_cancel_notice_{suffix}();";
            await db.Database.ExecuteSqlRawAsync(drop);
        }
    }

    // Review of 28 Nov 2026: two runs read the same cancellation at once. Both see it; the save of one loses on the order's
    // concurrency token. Only the run whose own save stored the change announces it. The two saves are held until both
    // runs have reached them (a gate in front of SaveChanges), so the race is the same on every run, with no clock.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TwoRunsReadingTheSameCancellationAtOnceAnnounceItOnce(bool whole)
    {
        var (tenant, connection) = await SeedAsync();
        await SetHotCursorAsync(tenant.Id, connection.Id, completed: true);
        var now = DateTimeOffset.UtcNow;
        var number = whole ? "CNC-R-0001" : "CNC-R-0002";
        await RunAsync(tenant.Id, connection.Id, TwoLines(number, now.AddHours(-3), now.AddHours(-3), "Created", cancelSecond: false));
        var cancelled = whole
            ? TwoLines(number, now.AddHours(-3), now.AddMinutes(-5), "Cancelled", cancelSecond: true, cancelFirst: true)
            : TwoLines(number, now.AddHours(-3), now.AddMinutes(-5), "Created", cancelSecond: true);
        var gate = new SaveGate(2);
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
        {
            await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(ConnectionString).AddInterceptors(gate).Options);
            var processor = Processor(db);
            processor.BeginNewOrderNotices(false, "{}");
            try
            {
                await processor.UpsertOrders(tenant.Id, connection.Id, [cancelled], CancellationToken.None);
                return true;
            }
            catch (DbUpdateException)
            {
                return false;
            }
            finally
            {
                // As ProcessAsync does in its finally, also after a failed save.
                await processor.RecordNewOrderNoticesAsync(tenant.Id);
            }
        })));
        Assert.Equal([false, true], outcomes.Order());
        Assert.Single(await CancelNoticesAsync(tenant.Id));
    }

    // Owner, 8 Dec 2026 ("Hangileri geri eklendiyse yazsaydı"): the card names the cancelled products and what each gave
    // back to stock, from the ledger rows the run stored, and its "Sonuç" is the cancellation's own outcome.
    [PostgreSqlFact]
    public async Task TheCardListsTheProductThatWentBackToStockAndTheCancellationsOutcome()
    {
        var (tenant, connection) = await SeedAsync();
        await SetHotCursorAsync(tenant.Id, connection.Id, completed: true);
        await AddStockedVariantAsync(tenant.Id, "SKU-CANCEL", 10m, "Kadın Penye Bluz", "MZ030", "Renk: Hardal | Beden: XL");
        var now = DateTimeOffset.UtcNow;
        await RunAsync(tenant.Id, connection.Id, Remote("CNC-L-0001", now.AddHours(-3)));
        await RunAsync(tenant.Id, connection.Id, Remote("CNC-L-0001", now.AddHours(-3), now.AddMinutes(-5), "Cancelled"));
        var card = Card(Assert.Single(await CancelNoticesAsync(tenant.Id)));
        Assert.Equal(("İptal işlendi ve 1 adet stoğa eklendi", "success"), (card.GetProperty("outcome").GetProperty("value").GetString(), card.GetProperty("outcome").GetProperty("tone").GetString()));
        var order = Assert.Single(card.GetProperty("stockReturns").EnumerateArray());
        Assert.Equal("CNC-L-0001", order.GetProperty("orderNumber").GetString());
        var line = Assert.Single(order.GetProperty("lines").EnumerateArray());
        Assert.Equal((1m, 1m, "MZ030", "Kadın Penye Bluz", "Hardal / XL", "SKU-CANCEL"),
            (line.GetProperty("quantity").GetDecimal(), line.GetProperty("returned").GetDecimal(), line.GetProperty("modelCode").GetString(), line.GetProperty("name").GetString(), line.GetProperty("variant").GetString(), line.GetProperty("barcode").GetString()));
        Assert.False(line.TryGetProperty("note", out _));
    }

    [PostgreSqlFact]
    public async Task ALineThatGaveNothingBackSaysSoAndWhy()
    {
        // The matched line came cancelled on the first read (stock never gave its unit); the unmatched one has no panel
        // product. Both are listed with nothing returned and the reason the stored rows tell.
        var (tenant, connection) = await SeedAsync();
        await SetHotCursorAsync(tenant.Id, connection.Id, completed: true);
        await AddStockedVariantAsync(tenant.Id, "SKU-CANCEL-2", 5m, "Viskon Bluz", "MZ018", "Renk: Yeşil | Beden: XL");
        var now = DateTimeOffset.UtcNow;
        await RunAsync(tenant.Id, connection.Id, TwoLines("CNC-LN-0001", now.AddHours(-5), now.AddHours(-5), "Created", cancelSecond: true));
        await RunAsync(tenant.Id, connection.Id, TwoLines("CNC-LN-0001", now.AddHours(-5), now.AddMinutes(-10), "Cancelled", cancelSecond: true, cancelFirst: true));
        var card = Card(Assert.Single(await CancelNoticesAsync(tenant.Id)));
        Assert.Equal("İptal işlendi, stok değişmedi", card.GetProperty("outcome").GetProperty("value").GetString());
        Assert.False(card.GetProperty("outcome").TryGetProperty("tone", out _));
        var lines = Assert.Single(card.GetProperty("stockReturns").EnumerateArray()).GetProperty("lines").EnumerateArray().ToList();
        Assert.Equal(2, lines.Count);
        Assert.Equal(("Deneme Ürünü 1", 1m, 0m, "Ürün eşleşmemiş"), (lines[0].GetProperty("name").GetString(), lines[0].GetProperty("quantity").GetDecimal(), lines[0].GetProperty("returned").GetDecimal(), lines[0].GetProperty("note").GetString()));
        Assert.False(lines[0].TryGetProperty("modelCode", out _));
        Assert.Equal(("Viskon Bluz", 0m, "Stoktan düşülmemişti"), (lines[1].GetProperty("name").GetString(), lines[1].GetProperty("returned").GetDecimal(), lines[1].GetProperty("note").GetString()));
    }

    [PostgreSqlFact]
    public async Task APartialCancellationListsOnlyTheCancelledLine()
    {
        var (tenant, connection) = await SeedAsync();
        await SetHotCursorAsync(tenant.Id, connection.Id, completed: true);
        await AddStockedVariantAsync(tenant.Id, "SKU-CANCEL-2", 5m, "Viskon Bluz", "MZ018", "Renk: Yeşil | Beden: XL");
        var now = DateTimeOffset.UtcNow;
        await RunAsync(tenant.Id, connection.Id, TwoLines("CNC-LP-0001", now.AddHours(-5), now.AddHours(-5), "Created", cancelSecond: false));
        await RunAsync(tenant.Id, connection.Id, TwoLines("CNC-LP-0001", now.AddHours(-5), now.AddMinutes(-20), "Created", cancelSecond: true));
        var card = Card(Assert.Single(await CancelNoticesAsync(tenant.Id)));
        var line = Assert.Single(Assert.Single(card.GetProperty("stockReturns").EnumerateArray()).GetProperty("lines").EnumerateArray());
        Assert.Equal(("MZ018", 1m, 1m), (line.GetProperty("modelCode").GetString(), line.GetProperty("quantity").GetDecimal(), line.GetProperty("returned").GetDecimal()));
    }

    [PostgreSqlFact]
    public async Task SeveralOrdersInOneNoticeAreGroupedByOrder()
    {
        var (tenant, connection) = await SeedAsync();
        await SetHotCursorAsync(tenant.Id, connection.Id, completed: true);
        await AddStockedVariantAsync(tenant.Id, "SKU-CANCEL", 10m, "Kadın Penye Bluz", "MZ030", "Renk: Hardal | Beden: XL");
        var now = DateTimeOffset.UtcNow;
        await RunAsync(tenant.Id, connection.Id, Remote("CNC-G-0001", now.AddHours(-4)), Remote("CNC-G-0002", now.AddHours(-3)));
        await RunAsync(tenant.Id, connection.Id, Remote("CNC-G-0001", now.AddHours(-4), now.AddMinutes(-3), "Cancelled"), Remote("CNC-G-0002", now.AddHours(-3), now.AddMinutes(-3), "Cancelled"));
        var row = Assert.Single(await CancelNoticesAsync(tenant.Id));
        Assert.Equal("2 Pazarama siparişi iptal edildi ve 2 adet ürün stoğa geri eklendi.", row.Message);
        var groups = Card(row).GetProperty("stockReturns").EnumerateArray().ToList();
        Assert.Equal(["CNC-G-0002", "CNC-G-0001"], groups.Select(x => x.GetProperty("orderNumber").GetString()));
        Assert.All(groups, group => Assert.Equal(1m, Assert.Single(group.GetProperty("lines").EnumerateArray()).GetProperty("returned").GetDecimal()));
    }

    // Owner, 15 Dec 2026: an order's lines are listed in the marketplace's line order on every screen (OrderLineOrdering).
    // The card's product list was in stock code order. The lines here come in another order than their numbers (10, 9, 2),
    // with stock codes that sort the other way round, so neither the stored order, the stock codes nor the numbers read as
    // text ("10" before "2") give the order asserted.
    [PostgreSqlFact]
    public async Task TheCardListsAnOrdersProductsInTheMarketplacesLineOrder()
    {
        var (tenant, connection) = await SeedAsync();
        await SetHotCursorAsync(tenant.Id, connection.Id, completed: true);
        var now = DateTimeOffset.UtcNow;
        (string LineId, string Sku, string Title)[] lines = [("10", "SKU-A", "Kazak"), ("9", "SKU-B", "Etek"), ("2", "SKU-C", "Bluz")];
        RemoteOrder Read(DateTimeOffset modifiedAt, string status, decimal cancelled) => new("CNC-O-0001", "CNC-O-0001", now.AddHours(-3), modifiedAt, "TRY", 300m, 0m, 300m, "{}", "{}", "{}",
            [.. lines.Select(line => new RemoteOrderLine(line.LineId, line.Sku, null, line.Title, 1m, 100m, 20m, status, CancelledQuantity: cancelled))],
            [new RemotePackage("pkg-CNC-O-0001", null, status, modifiedAt, null, null, [.. lines.Select(line => new RemotePackageAllocation(line.LineId, 1m - cancelled, cancelled, 0m, 0m, 0m))], 300m, 0m, 300m)],
            "{}");
        await RunAsync(tenant.Id, connection.Id, Read(now.AddHours(-3), "Created", 0m));
        await RunAsync(tenant.Id, connection.Id, Read(now.AddMinutes(-5), "Cancelled", 1m));
        var card = Card(Assert.Single(await CancelNoticesAsync(tenant.Id)));
        var listed = Assert.Single(card.GetProperty("stockReturns").EnumerateArray()).GetProperty("lines").EnumerateArray().Select(line => line.GetProperty("name").GetString()).ToList();
        Assert.Equal(["Bluz", "Etek", "Kazak"], listed);
    }

    [Fact]
    public void TheOutcomeIsTheCancellationsOwn()
    {
        Assert.Equal(("İptal işlendi ve 2 adet stoğa eklendi", "success"), CancelledOrderNoticePolicy.Outcome(2m, 0));
        Assert.Equal(("İptal işlendi, stok değişmedi", (string?)null), CancelledOrderNoticePolicy.Outcome(0m, 0));
        Assert.Equal(("İptal işlendi", (string?)null), CancelledOrderNoticePolicy.Outcome(null, 0));
        Assert.Equal(("İptal işlendi ve 1 adet stoğa eklendi; fatura için işlem gerekiyor", (string?)null), CancelledOrderNoticePolicy.Outcome(1m, 1));
    }

    [Fact]
    public void TheShortNoteNamesTheFirstReasonThatHolds()
    {
        Assert.Equal("Ürün eşleşmemiş", CancelledOrderNoticePolicy.StockReturnShortNote(false, false, true, 1m, true, false));
        Assert.Equal("Stok kaydı yok", CancelledOrderNoticePolicy.StockReturnShortNote(true, false, true, 1m, true, false));
        Assert.Equal("Daha önce eklenmişti", CancelledOrderNoticePolicy.StockReturnShortNote(true, true, true, 1m, true, false));
        Assert.Equal("Kargoya verilmişti", CancelledOrderNoticePolicy.StockReturnShortNote(true, true, false, 1m, true, false));
        Assert.Equal("Stok yetmemişti", CancelledOrderNoticePolicy.StockReturnShortNote(true, true, false, 0m, true, false));
        Assert.Equal("Stoktan düşülmemişti", CancelledOrderNoticePolicy.StockReturnShortNote(true, true, false, 0m, false, false));
        Assert.Null(CancelledOrderNoticePolicy.StockReturnShortNote(true, true, false, 0m, false, true));
    }

    private static System.Text.Json.JsonElement Card(PanelNotification row) => System.Text.Json.JsonDocument.Parse(row.Payload!).RootElement;

    // Holds every context's first SaveChanges until `parties` of them have arrived.
    private sealed class SaveGate(int parties) : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        private readonly TaskCompletionSource all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly HashSet<DbContext> arrived = [];

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            bool first;
            lock (arrived)
            {
                first = eventData.Context is not null && arrived.Add(eventData.Context);
                if (arrived.Count >= parties) all.TrySetResult();
            }
            if (first) await all.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            return result;
        }
    }

    private static string ConnectionString => Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")
        ?? "Host=localhost;Port=5432;Database=marketplacehub;Username=marketplacehub;Password=development-only";

    [Fact]
    public void TheWholeCancellationStatusesAreTheİptalCards() =>
        Assert.Equal(DashboardRevenuePolicy.CancelledStatuses, CancelledOrderNoticePolicy.CancelledStatuses);

    private async Task<List<PanelNotification>> CancelNoticesAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        return await db.PanelNotifications.AsNoTracking().Where(x => x.TenantId == tenantId && x.ClientKey.StartsWith(CancelledOrderNoticePolicy.KeyPrefix)).ToListAsync();
    }

    private async Task RunAsync(Guid tenantId, Guid connectionId, params RemoteOrder[] orders)
    {
        await using var db = fixture.CreateContext();
        var processor = Processor(db);
        processor.BeginNewOrderNotices(false, "{}");
        await processor.UpsertOrders(tenantId, connectionId, orders, CancellationToken.None);
        await processor.RecordNewOrderNoticesAsync(tenantId);
    }

    private MarketplaceJobProcessor Processor(AppDbContext db) =>
        new(db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);

    // An invented one-line, one-package order in the package statuses Pazarama's mapper uses. A cancelled unit is sent as cancelled and
    // no longer allocated, as the mappers send it (allocated + cancelled is the line's ordered quantity).
    private static RemoteOrder Remote(string number, DateTimeOffset orderedAt, DateTimeOffset? modifiedAt = null, string status = "Created", bool quantityCancelled = true)
    {
        var modified = modifiedAt ?? orderedAt;
        var cancelled = status == "Cancelled" && quantityCancelled ? 1m : 0m;
        return new RemoteOrder(number, number, orderedAt, modified, "TRY", 100m, 0m, 100m, "{}", "{}", "{}",
            [new RemoteOrderLine($"{number}-1", "SKU-CANCEL", null, "Deneme Ürünü", 1m, 100m, 20m, status, CancelledQuantity: cancelled)],
            [new RemotePackage($"pkg-{number}", null, status, modified, null, null, [new RemotePackageAllocation($"{number}-1", 1m - cancelled, cancelled, 0m, 0m, 0m)], 100m, 0m, 100m)],
            "{}");
    }

    // Two lines in one package; the second (and the first) can come back cancelled.
    private static RemoteOrder TwoLines(string number, DateTimeOffset orderedAt, DateTimeOffset modifiedAt, string status, bool cancelSecond, bool cancelFirst = false)
    {
        var first = cancelFirst ? 1m : 0m;
        var second = cancelSecond ? 1m : 0m;
        return new RemoteOrder(number, number, orderedAt, modifiedAt, "TRY", 200m, 0m, 200m, "{}", "{}", "{}",
            [new RemoteOrderLine($"{number}-1", "SKU-CANCEL-1", null, "Deneme Ürünü 1", 1m, 100m, 20m, cancelFirst ? "Cancelled" : "Created", CancelledQuantity: first),
             new RemoteOrderLine($"{number}-2", "SKU-CANCEL-2", null, "Deneme Ürünü 2", 1m, 100m, 20m, cancelSecond ? "Cancelled" : "Created", CancelledQuantity: second)],
            [new RemotePackage($"pkg-{number}", null, status, modifiedAt, null, null,
                [new RemotePackageAllocation($"{number}-1", 1m - first, first, 0m, 0m, 0m), new RemotePackageAllocation($"{number}-2", 1m - second, second, 0m, 0m, 0m)], 200m, 0m, 200m)],
            "{}");
    }

    // A panel variant with stock in MAIN that an order line of this SKU matches.
    private async Task<Guid> AddStockedVariantAsync(Guid tenantId, string sku, decimal onHand, string? title = null, string? modelCode = null, string? options = null)
    {
        var now = fixture.Now;
        await using var db = fixture.CreateContext();
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenantId, Title = title ?? sku, Description = "", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenantId, ProductId = product.Id, Sku = sku, SkuNormalized = CatalogKeyNormalizer.Key(sku), Barcode = sku, ModelCode = modelCode, OptionSignature = options ?? sku, CreatedAt = now, UpdatedAt = now };
        var item = new InventoryItem { Id = Guid.CreateVersion7(), TenantId = tenantId, VariantId = variant.Id, LocationCode = "MAIN", OnHand = onHand, Available = onHand };
        db.Products.Add(product);
        db.ProductVariants.Add(variant);
        db.InventoryItems.Add(item);
        await db.SaveChangesAsync();
        return item.Id;
    }

    private async Task<decimal> OnHandAsync(Guid itemId)
    {
        await using var db = fixture.CreateContext();
        return await db.InventoryItems.AsNoTracking().Where(x => x.Id == itemId).Select(x => x.OnHand).SingleAsync();
    }

    private async Task SetHotCursorAsync(Guid tenantId, Guid connectionId, bool completed)
    {
        await using var db = fixture.CreateContext();
        var now = DateTimeOffset.UtcNow;
        db.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ResourceType = NewOrderNoticePolicy.CaughtUpCursor, LastAttemptAt = now, LastSliceAt = now, LastSuccessAt = completed ? now : null });
        await db.SaveChangesAsync();
    }

    private async Task<(Tenant Tenant, PlatformConnection Connection)> SeedAsync()
    {
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"cnc-{Guid.NewGuid():N}", DisplayName = "cancelled-order-notice", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        await using (var db = fixture.CreateContext())
        {
            db.Tenants.Add(tenant);
            await db.SaveChangesAsync();
        }
        return (tenant, await AddConnectionAsync(tenant.Id, "PAZARAMA"));
    }

    private async Task<PlatformConnection> AddConnectionAsync(Guid tenantId, string displayName)
    {
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenantId, PublicId = Guid.CreateVersion7(), PlatformCode = "PAZARAMA", Environment = "PRODUCTION", DisplayName = displayName, ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}" };
        await using var db = fixture.CreateContext();
        db.PlatformConnections.Add(connection);
        await db.SaveChangesAsync();
        return connection;
    }
}
