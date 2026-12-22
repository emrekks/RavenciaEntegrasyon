using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Imports;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The Shopify order CSV and the order reads that follow it, end to end (review of 22 Dec 2026, B03 to B05): the file never
// leaves an amount behind that a later read would write over the marketplace's own. Amounts are gross, discount, net and the
// line's unit price.
[Collection("postgres-integration")]
public sealed class ShopifyOrderCsvAmountsPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Header = "Name,Currency,Total,Discount Amount,Lineitem name,Lineitem price,Lineitem sku,Billing Name,Billing City\r\n";

    // B03: 100 net, invoiced; the file says 180. The order and its line stay, and a later read gives what it gives an order
    // that never saw a file (today: the marketplace's 0/0/0 is written, invoiced or not).
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnInvoicedOrder_IsAfterTheFileAndTheReadsWhatItIsWithoutTheFile(bool withFile)
    {
        var (order, line) = await SeedAsync(invoiced: true);
        try
        {
            if (withFile)
            {
                var result = await ImportAsync(order, $"{Header}#S1,USD,180.00,0.00,Başka Ad,180.00,SKU-1,Ada Kaya,Ankara\r\n");
                Assert.Contains(result.Issues, x => x.Contains("ürün satırları ve birim fiyatları korundu; yalnız alıcı ve adres", StringComparison.Ordinal));
                Assert.Equal((1, 0), (result.UpdatedOrders, result.UpdatedLines));
                await using var db = fixture.CreateContext();
                var stored = await db.Orders.AsNoTracking().SingleAsync(x => x.Id == order.Id);
                Assert.Equal("TRY", stored.Currency);
                Assert.Contains("Ankara", stored.InvoiceAddressSnapshotJson, StringComparison.Ordinal);
                Assert.Contains("Ada Kaya", stored.CustomerSnapshotJson, StringComparison.Ordinal);
                Assert.DoesNotContain("180", stored.CustomerSnapshotJson, StringComparison.Ordinal);
                Assert.DoesNotContain("USD", stored.CustomerSnapshotJson, StringComparison.Ordinal);
                var storedLine = await db.OrderLines.AsNoTracking().SingleAsync(x => x.OrderId == order.Id);
                Assert.Equal(("SKU-1", "Elbise"), (storedLine.Sku, storedLine.TitleSnapshot));
                Assert.False(ShopifyOrderCsvSnapshotPolicy.HasImport(storedLine.SourceSnapshotJson));
            }
            Assert.Equal((110m, 10m, 100m, 110m), await AmountsAsync(order));
            var at = DateTimeOffset.UtcNow;
            Assert.Equal((0m, 0m, 0m, 0m), await SyncAsync(order, line, at, 0m, 0m, 0m, 0m));
            Assert.Equal((110m, 10m, 100m, 110m), await SyncAsync(order, line, at.AddMinutes(1), 110m, 10m, 100m, 110m));
        }
        finally { await DeleteAsync(order.TenantId); }
    }

    // The file first, the invoice later: uninvoiced import 180, a right read 110/10/100, an invoice, the file again, then the
    // order is cancelled and reads 0/0/0. It ends where an order that never saw a file ends.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFileBeforeTheInvoice_LeavesNothingForAReadAfterIt(bool withFile)
    {
        var (order, line) = await SeedAsync(invoiced: false);
        try
        {
            var csv = $"{Header}#S1,TRY,180.00,0.00,Elbise,180.00,SKU-1,Ada Kaya,Ankara\r\n";
            var at = DateTimeOffset.UtcNow;
            if (withFile)
            {
                await ImportAsync(order, csv);
                Assert.Equal((180m, 0m, 180m, 180m), await AmountsAsync(order));
            }
            Assert.Equal((110m, 10m, 100m, 110m), await SyncAsync(order, line, at, 110m, 10m, 100m, 110m));
            Assert.Equal((false, false), await KeepsAsync(order));
            await InvoiceAsync(order);
            if (withFile) await ImportAsync(order, csv);
            Assert.Equal((110m, 10m, 100m, 110m), await AmountsAsync(order));
            Assert.Equal((0m, 0m, 0m, 0m), await SyncAsync(order, line, at.AddMinutes(1), 0m, 0m, 0m, 0m));
        }
        finally { await DeleteAsync(order.TenantId); }
    }

    // Kept amounts that are still there when the invoice is cut (no right read came between) are not used either.
    [PostgreSqlFact]
    public async Task AnInvoice_EndsTheKeptAmounts()
    {
        var (order, line) = await SeedAsync(invoiced: false, amounts: false);
        try
        {
            await ImportAsync(order, $"{Header}#S1,TRY,180.00,0.00,Elbise,180.00,SKU-1,Ada Kaya,Ankara\r\n");
            Assert.Equal((true, true), await KeepsAsync(order));
            await InvoiceAsync(order);
            Assert.Equal((0m, 0m, 0m, 0m), await SyncAsync(order, line, DateTimeOffset.UtcNow, 0m, 0m, 0m, 0m));
            Assert.Equal((false, false), await KeepsAsync(order));
        }
        finally { await DeleteAsync(order.TenantId); }
    }

    // One rule for the order and its line, without an invoice: the kept price is used only where the kept amounts are, both only
    // in the read's currency, and a newer file with a part of the amounts drops both.
    [PostgreSqlTheory]
    [InlineData("TRY", 0, 180)]
    [InlineData("USD", 0, 0)]
    [InlineData("TRY", 100, 0)]
    public async Task TheLinesKeptPrice_FollowsTheOrdersKeptAmounts(string currency, int remoteNet, int price)
    {
        var (order, line) = await SeedAsync(invoiced: false, amounts: false);
        try
        {
            await ImportAsync(order, $"{Header}#S1,{currency},180.00,0.00,Elbise,180.00,SKU-1,Ada Kaya,Ankara\r\n");
            var expected = remoteNet == 0 ? price : remoteNet;
            Assert.Equal(((decimal)expected, 0m, (decimal)expected, (decimal)price), await SyncAsync(order, line, DateTimeOffset.UtcNow, remoteNet, 0m, remoteNet, 0m));
        }
        finally { await DeleteAsync(order.TenantId); }
    }

    [PostgreSqlFact]
    public async Task APartOfTheAmounts_DropsTheOrdersAndTheLinesKeptOnes()
    {
        var (order, line) = await SeedAsync(invoiced: false, amounts: false);
        try
        {
            await ImportAsync(order, $"{Header}#S1,TRY,180.00,0.00,Elbise,180.00,SKU-1,Ada Kaya,Ankara\r\n");
            // A file that says nothing about money leaves them.
            await ImportAsync(order, "Name,Lineitem name,Lineitem sku\r\n#S1,Elbise,SKU-1\r\n");
            Assert.Equal((true, true), await KeepsAsync(order));
            await ImportAsync(order, "Name,Lineitem name,Lineitem sku,Total\r\n#S1,Elbise,SKU-1,170.00\r\n");
            Assert.Equal((false, false), await KeepsAsync(order));
            Assert.Equal((0m, 0m, 0m, 0m), await SyncAsync(order, line, DateTimeOffset.UtcNow, 0m, 0m, 0m, 0m));
        }
        finally { await DeleteAsync(order.TenantId); }
    }

    // The exception: an invoiced order whose amounts were never read takes the file's amounts and prices; they are not kept, so
    // the next read says what it says. Its SKU and name stay (the invoice's line is matched by them).
    [PostgreSqlFact]
    public async Task AnInvoicedOrderWithoutAmounts_TakesTheFilesAmountsAndKeepsItsLineIdentity()
    {
        var (order, line) = await SeedAsync(invoiced: true, amounts: false);
        try
        {
            // Found by its name alone: the file's SKU is not written.
            await ImportAsync(order, $"{Header}#S1,TRY,100.00,10.00,Elbise,110.00,SKU-BASKA,Ada Örnek,Ankara\r\n");
            Assert.Equal((110m, 10m, 100m, 110m), await AmountsAsync(order));
            await using (var db = fixture.CreateContext())
                Assert.Equal("SKU-1", (await db.OrderLines.AsNoTracking().SingleAsync(x => x.OrderId == order.Id)).Sku);
            Assert.Equal((false, false), await KeepsAsync(order));
            Assert.Equal((0m, 0m, 0m, 0m), await SyncAsync(order, line, DateTimeOffset.UtcNow, 0m, 0m, 0m, 0m));
        }
        finally { await DeleteAsync(order.TenantId); }
    }

    // B05: without a discount the file's amounts are unknown; the order keeps its own and three right reads leave them right.
    [PostgreSqlTheory]
    [InlineData("Name,Lineitem name,Lineitem sku,Total,Lineitem price\r\n#S1,Elbise,SKU-1,100.00,100.00\r\n")]
    [InlineData("Name,Lineitem name,Lineitem sku,Total,Discount Amount,Lineitem price\r\n#S1,Elbise,SKU-1,100.00,,100.00\r\n")]
    public async Task AMissingDiscount_LeavesTheAmountsAloneNowAndAfterEveryRead(string csv)
    {
        var (order, line) = await SeedAsync(invoiced: false);
        try
        {
            var result = await ImportAsync(order, csv);
            Assert.Contains(result.Issues, x => x.Contains("'Discount Amount' değeri dosyada yok", StringComparison.Ordinal));
            Assert.Equal((110m, 10m, 100m, 110m), await AmountsAsync(order));
            for (var minute = 1; minute <= 3; minute++)
                Assert.Equal((110m, 10m, 100m, 110m), await SyncAsync(order, line, DateTimeOffset.UtcNow.AddMinutes(minute), 110m, 10m, 100m, 110m));
        }
        finally { await DeleteAsync(order.TenantId); }
    }

    // An explicit 0.00 is a discount of 0, and the marketplace's next right read still wins.
    [PostgreSqlFact]
    public async Task AnExplicitZeroDiscount_IsWrittenAndTheNextRightReadWins()
    {
        var (order, line) = await SeedAsync(invoiced: false);
        try
        {
            await ImportAsync(order, $"{Header}#S1,TRY,100.00,0.00,Elbise,100.00,SKU-1,Ada Örnek,Ankara\r\n");
            Assert.Equal((100m, 0m, 100m, 100m), await AmountsAsync(order));
            Assert.Equal((110m, 10m, 100m, 110m), await SyncAsync(order, line, DateTimeOffset.UtcNow, 110m, 10m, 100m, 110m));
        }
        finally { await DeleteAsync(order.TenantId); }
    }

    // B04: "12,50" was stored as 1250. Nothing of such a file is stored and the answer names the row and the column.
    [PostgreSqlTheory]
    [InlineData("\"12,50\"")]
    [InlineData("1.234")]
    [InlineData("-5.00")]
    public async Task AnAmountThatIsNotAPlainAmount_StoresNothing(string cell)
    {
        var (order, _) = await SeedAsync(invoiced: false);
        try
        {
            var (_, error) = await TryImportAsync(order, $"{Header}#S1,TRY,{cell},0.00,Elbise,{cell},SKU-1,Ada Örnek,Ankara\r\n");
            Assert.Equal(("SHOPIFY_CSV_INVALID", 422), (error!.Code, error.Status));
            Assert.Contains("CSV 2. satır, 'Total' sütunu", error.Message);
            Assert.Contains("CSV 2. satır, 'Lineitem price' sütunu", error.Message);
            Assert.Equal((110m, 10m, 100m, 110m), await AmountsAsync(order));
        }
        finally { await DeleteAsync(order.TenantId); }
    }

    private async Task<(Order Order, OrderLine Line)> SeedAsync(bool invoiced, bool amounts = true)
    {
        var now = DateTimeOffset.UtcNow;
        var at = now.AddDays(-2);
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"csv-{Guid.NewGuid():N}", DisplayName = "csv", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = ShopifyOrderCsvSeed.Connection(tenant.Id);
        var (gross, discount, net) = amounts ? (110m, 10m, 100m) : (0m, 0m, 0m);
        var order = ShopifyOrderCsvSeed.Order(tenant.Id, connection.Id, "#S1", gross, discount, net, at);
        var line = ShopifyOrderCsvSeed.Line(order, "1", gross);
        await using var db = fixture.CreateContext();
        db.AddRange(tenant, connection, order, line);
        if (invoiced)
            db.Add(InvoicedPackage(order, now));
        await db.SaveChangesAsync();
        return (order, line);
    }

    // The package carries an invoice uploaded by hand; a read may have made it already.
    private async Task InvoiceAsync(Order order)
    {
        await using var db = fixture.CreateContext();
        if (await db.ShipmentPackages.Where(x => x.OrderId == order.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ManualInvoiceStatus, "UPLOADED")) > 0) return;
        db.Add(InvoicedPackage(order, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
    }

    // Whether the order's and the line's snapshot still keep the file's amounts.
    private async Task<(bool Order, bool Line)> KeepsAsync(Order order)
    {
        await using var db = fixture.CreateContext();
        return (ShopifyOrderCsvSnapshotPolicy.ImportedAmount((await db.Orders.AsNoTracking().SingleAsync(x => x.Id == order.Id)).CustomerSnapshotJson, "netTotal") is not null,
            ShopifyOrderCsvSnapshotPolicy.ImportedAmount((await db.OrderLines.AsNoTracking().SingleAsync(x => x.OrderId == order.Id)).SourceSnapshotJson, "unitPrice") is not null);
    }

    private static ShipmentPackage InvoicedPackage(Order order, DateTimeOffset now) => new() { Id = Guid.CreateVersion7(), TenantId = order.TenantId, ConnectionId = order.ConnectionId, OrderId = order.Id, ExternalPackageId = "order:1:remainder", Status = ShipmentPackageStatus.New, RawStatus = "UNFULFILLED", ManualInvoiceStatus = "UPLOADED", StatusOccurredAt = order.OrderedAt, CreatedAt = now, UpdatedAt = now, Version = 1 };

    private async Task<(ShopifyOrderCsvImportResult? Result, ServiceError? Error)> TryImportAsync(Order order, string csv)
    {
        await using var db = fixture.CreateContext();
        var result = await new ShopifyOrderCsvImportService(db, TimeProvider.System)
            .ImportAsync(order.TenantId, Guid.CreateVersion7(), order.ConnectionId, new MemoryStream(Encoding.UTF8.GetBytes(csv)), "csv", CancellationToken.None);
        return (result.Value, result.Error);
    }

    private async Task<ShopifyOrderCsvImportResult> ImportAsync(Order order, string csv)
    {
        var (result, error) = await TryImportAsync(order, csv);
        Assert.Null(error);
        return result!;
    }

    // One order read through the order ingestion, as the sync does it.
    private async Task<(decimal Gross, decimal Discount, decimal Net, decimal Price)> SyncAsync(Order order, OrderLine line, DateTimeOffset at, decimal gross, decimal discount, decimal net, decimal price)
    {
        var remote = new RemoteOrder(order.ExternalOrderId, order.OrderNumber, order.OrderedAt, at, "TRY", gross, discount, net, "{}", "{}", "{}",
            [new RemoteOrderLine(line.ExternalLineId, line.Sku, null, line.TitleSnapshot, 1m, price, 20m, "PAID")],
            [new RemotePackage("order:1:remainder", null, "UNFULFILLED", at, null, null, [new RemotePackageAllocation(line.ExternalLineId, 1m, 0m, 0m, 0m, 0m)])], "{}", PaymentStatus: "PAID");
        await using (var db = fixture.CreateContext())
        {
            var service = new OrderIngestionService(db, new IssueRecorder(db), new SyncCursorStore(db), fixture.TimeProvider, null, new JobRunContext());
            Assert.True(await service.UpsertOrder(order.TenantId, order.ConnectionId, remote, CancellationToken.None), "the read was refused");
            await db.SaveChangesAsync();
        }
        return await AmountsAsync(order);
    }

    private async Task<(decimal Gross, decimal Discount, decimal Net, decimal Price)> AmountsAsync(Order order)
    {
        await using var db = fixture.CreateContext();
        var stored = await db.Orders.AsNoTracking().SingleAsync(x => x.Id == order.Id);
        return (stored.GrossAmount, stored.DiscountAmount, stored.NetAmount, (await db.OrderLines.AsNoTracking().SingleAsync(x => x.OrderId == order.Id)).UnitPrice);
    }

    // The order's history is append-only, so the tenant of this throwaway database stays; its connection is only closed.
    private async Task DeleteAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.PlatformConnections.Where(x => x.TenantId == tenantId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, "DISABLED"));
    }
}

internal static class ShopifyOrderCsvSeed
{
    public static PlatformConnection Connection(Guid tenantId) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = PlatformCodes.Shopify,
        Environment = "PRODUCTION",
        DisplayName = "csv",
        ExternalStoreId = $"s-{Guid.NewGuid():N}",
        Status = "ACTIVE",
        ApiVersion = "2026-10",
        Version = 1
    };

    public static Order Order(Guid tenantId, Guid connectionId, string number, decimal gross, decimal discount, decimal net, DateTimeOffset at) => new Order
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        ConnectionId = connectionId,
        ExternalOrderId = number,
        OrderNumber = number,
        Currency = "TRY",
        GrossAmount = gross,
        DiscountAmount = discount,
        NetAmount = net,
        OrderedAt = at,
        LastRemoteModifiedAt = at,
        CustomerSnapshotJson = "{}",
        ShipmentAddressSnapshotJson = "{}",
        InvoiceAddressSnapshotJson = "{}",
        DerivedStatus = "NEW",
        CreatedAt = at,
        UpdatedAt = at,
        Version = 1
    }.Derived();

    public static OrderLine Line(Order order, string externalId, decimal price) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = order.TenantId,
        OrderId = order.Id,
        ExternalLineId = externalId,
        Sku = $"SKU-{externalId}",
        TitleSnapshot = "Elbise",
        OrderedQuantity = 1m,
        UnitPrice = price,
        VatRate = 20m,
        RawStatus = "PAID"
    };
}

// Through the API: a negative amount or a currency that is no code used to fail the database's constraint, answer 500 and drop
// the whole file. Now the order's row is refused and the file's other orders are imported.
[Collection("postgres-integration")]
public sealed class ShopifyOrderCsvImportEndpointPostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    [PostgreSqlTheory]
    [InlineData("TRY,-5.00", "'Total' sütunu: '-5.00' eksi tutar")]
    [InlineData("TL,5.00", "'Currency' sütunu: 'TL' para birimi kodu değil")]
    public async Task OneBadRow_IsNamedAndTheOtherOrdersAreImported(string cells, string said)
    {
        var connection = ShopifyOrderCsvSeed.Connection(fixture.TenantId);
        var good = ShopifyOrderCsvSeed.Order(fixture.TenantId, connection.Id, "#N1", 0m, 0m, 0m, DateTimeOffset.UtcNow);
        var bad = ShopifyOrderCsvSeed.Order(fixture.TenantId, connection.Id, "#N2", 0m, 0m, 0m, DateTimeOffset.UtcNow);
        await using (var db = Db())
        {
            db.AddRange(connection, good, bad, ShopifyOrderCsvSeed.Line(good, "1", 0m), ShopifyOrderCsvSeed.Line(bad, "2", 0m));
            await db.SaveChangesAsync();
        }
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Administrator, ownNetwork: true);
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
        using (client)
        {
            const string header = "Name,Currency,Total,Discount Amount,Lineitem name,Lineitem sku,Lineitem price\r\n";
            var badRow = $"#N2,{cells},0.00,Elbise,SKU-2,5.00\r\n";
            var (status, answer) = await PostAsync(client, csrf, connection.Id, $"{header}#N1,TRY,100.00,0.00,Elbise,SKU-1,100.00\r\n{badRow}");
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Contains($"CSV 3. satır, {said}", answer.GetProperty("issues").EnumerateArray().Single().GetString());
            await using (var db = Db())
            {
                Assert.Equal(100m, (await db.Orders.AsNoTracking().SingleAsync(x => x.Id == good.Id)).NetAmount);
                Assert.Equal(0m, (await db.Orders.AsNoTracking().SingleAsync(x => x.Id == bad.Id)).NetAmount);
            }

            // Nothing left to import: 422, naming the row.
            (status, answer) = await PostAsync(client, csrf, connection.Id, header + badRow);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
            Assert.Equal("SHOPIFY_CSV_INVALID", answer.GetProperty("code").GetString());
            Assert.Contains($"CSV 2. satır, {said}", answer.GetProperty("title").GetString());
        }
    }

    private static AppDbContext Db() => new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(PostgreSqlTenantIsolationFixture.ConnectionString()).Options);

    private static async Task<(HttpStatusCode Status, JsonElement Answer)> PostAsync(HttpClient client, string csrf, Guid connectionId, string csv)
    {
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(csv));
        file.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
        using var form = new MultipartFormDataContent { { file, "file", "siparis.csv" }, { new StringContent(connectionId.ToString("D")), "connectionId" } };
        using var request = ApiTestHost.Json(HttpMethod.Post, "/api/v1/orders/shopify-csv-import", csrf, null);
        request.Content = form;
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        using var response = await client.SendAsync(request);
        return (response.StatusCode, JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone());
    }
}
