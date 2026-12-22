using System.Text;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Imports;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Deep audit 2026-10-20 S24: the Shopify CSV import never rewrites the amounts of an invoiced order,
// and a file that changes nothing leaves the orders (and their versions) as they were. An invoiced order whose
// amounts were never read (0 TL, as Shopify gave them) takes the file's amounts and prices.
[Collection("postgres-integration")]
public sealed class ShopifyOrderCsvImportPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Csv = "Name,Currency,Total,Discount Amount,Lineitem name,Lineitem price,Lineitem sku,Billing Name,Billing City\r\n"
        + "#CSV1,TRY,140.00,10.00,Elbise,150.00,SKU-A,Ada Örnek,İstanbul\r\n"
        + "#CSV2,TRY,140.00,10.00,Elbise,150.00,SKU-B,Can Örnek,Ankara\r\n"
        + "#CSV3,TRY,140.00,10.00,Elbise,150.00,SKU-C,Ece Örnek,İzmir\r\n";

    [PostgreSqlFact]
    public async Task InvoicedOrderKeepsItsAmountsAndARepeatedFileChangesNothing()
    {
        var (tenantId, userId, connectionId, plainId, invoicedId, emptyId) = await SeedAsync();
        try
        {
            await using (var db = fixture.CreateContext())
            {
                var first = await new ShopifyOrderCsvImportService(db, TimeProvider.System).ImportAsync(tenantId, userId, connectionId, new MemoryStream(Encoding.UTF8.GetBytes(Csv)), "csv-1", CancellationToken.None);
                Assert.Null(first.Error);
                Assert.Equal(3, first.Value!.UpdatedOrders);
                Assert.Contains(first.Value.Issues, issue => issue.Contains("birim fiyatları korundu", StringComparison.Ordinal));
                Assert.Contains(first.Value.Issues, issue => issue.Contains("dosyadan dolduruldu", StringComparison.Ordinal));
            }
            long plainVersion;
            await using (var verify = fixture.CreateContext())
            {
                var plain = await verify.Orders.AsNoTracking().SingleAsync(x => x.Id == plainId);
                Assert.Equal((150m, 10m, 140m), (plain.GrossAmount, plain.DiscountAmount, plain.NetAmount));
                plainVersion = plain.Version;
                var invoiced = await verify.Orders.AsNoTracking().SingleAsync(x => x.Id == invoicedId);
                Assert.Equal((55m, 5m, 50m), (invoiced.GrossAmount, invoiced.DiscountAmount, invoiced.NetAmount));
                Assert.Contains("Ankara", invoiced.InvoiceAddressSnapshotJson, StringComparison.Ordinal);
                Assert.Equal(55m, (await verify.OrderLines.AsNoTracking().SingleAsync(x => x.OrderId == invoicedId)).UnitPrice);
                var empty = await verify.Orders.AsNoTracking().SingleAsync(x => x.Id == emptyId);
                Assert.Equal((150m, 10m, 140m), (empty.GrossAmount, empty.DiscountAmount, empty.NetAmount));
                Assert.Equal(150m, (await verify.OrderLines.AsNoTracking().SingleAsync(x => x.OrderId == emptyId)).UnitPrice);
            }

            await using (var again = fixture.CreateContext())
            {
                var second = await new ShopifyOrderCsvImportService(again, TimeProvider.System).ImportAsync(tenantId, userId, connectionId, new MemoryStream(Encoding.UTF8.GetBytes(Csv)), "csv-2", CancellationToken.None);
                Assert.Null(second.Error);
                Assert.Equal(0, second.Value!.UpdatedOrders);
                Assert.Equal(0, second.Value.UpdatedLines);
            }
            await using var final = fixture.CreateContext();
            Assert.Equal(plainVersion, (await final.Orders.AsNoTracking().SingleAsync(x => x.Id == plainId)).Version);
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    // Characterisation of ImportAsync, recorded from the code before it was broken into stages: every refusal (a file over
    // 10 MiB, one that is not UTF-8, one the parser refuses, one without an order, a connection that is not the tenant's
    // Shopify connection, a tenant without one) with its code, text and status, and the result of a file with a matched
    // order, a line that matches none, an order with an invalid amount, an order the panel does not have and a row without
    // an order number, then the same file again.
    [PostgreSqlFact]
    public async Task Golden_refusals_and_import_results_are_as_before()
    {
        var (tenantId, userId, connectionId, _, _, _) = await SeedAsync();
        try
        {
            var actual = new List<string>();
            async Task RunAsync(string step, Guid tenant, Guid? connection, byte[] file)
            {
                await using var db = fixture.CreateContext();
                var result = await new ShopifyOrderCsvImportService(db, TimeProvider.System).ImportAsync(tenant, userId, connection, new MemoryStream(file), $"csv-{step}", CancellationToken.None);
                actual.Add(result.Error is { } error
                    ? $"{step}|refused|{error.Code}|{error.Message}|{error.Status}"
                    : $"{step}|ok|{System.Text.Json.JsonSerializer.Serialize(result.Value, new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })}");
            }
            await RunAsync("too-large", tenantId, connectionId, Encoding.UTF8.GetBytes(new string('a', 10 * 1024 * 1024 + 1)));
            await RunAsync("not-utf8", tenantId, connectionId, [0x4E, 0x61, 0x6D, 0x65, 0x0D, 0x0A, 0xC3, 0x28]);
            await RunAsync("header-only", tenantId, connectionId, Encoding.UTF8.GetBytes("Name,Currency\r\n"));
            await RunAsync("no-orders", tenantId, connectionId, Encoding.UTF8.GetBytes(Csv[..Csv.IndexOf('\n')] + "\n,TRY,140.00,10.00,Elbise,150.00,SKU-A,,\r\n"));
            await RunAsync("other-connection", tenantId, Guid.CreateVersion7(), Encoding.UTF8.GetBytes(Csv));
            await RunAsync("no-connection", Guid.CreateVersion7(), null, Encoding.UTF8.GetBytes(Csv));
            const string mixed = "Name,Currency,Total,Discount Amount,Lineitem name,Lineitem price,Lineitem sku,Billing Name,Billing City\r\n"
                + "#CSV1,TRY,140.00,10.00,Elbise,150.00,SKU-A,Ada Örnek,İstanbul\r\n"
                + "#CSV1,TRY,140.00,10.00,Ceket,90.00,SKU-Z,Ada Örnek,İstanbul\r\n"
                + "#CSV2,TRY,abc,10.00,Elbise,150.00,SKU-B,Can Örnek,Ankara\r\n"
                + "#CSV9,TRY,140.00,10.00,Elbise,150.00,SKU-Q,Deniz Örnek,Bursa\r\n"
                + ",TRY,140.00,10.00,Elbise,150.00,SKU-A,,\r\n";
            await RunAsync("mixed", tenantId, connectionId, Encoding.UTF8.GetBytes(mixed));
            await RunAsync("mixed-again", tenantId, null, Encoding.UTF8.GetBytes(mixed));
            var expected = """"
                too-large|refused|SHOPIFY_CSV_TOO_LARGE|Shopify CSV dosyası en fazla 10 MiB olabilir.|413
                not-utf8|refused|SHOPIFY_CSV_ENCODING_INVALID|Dosya UTF-8 CSV biçiminde okunamadı.|422
                header-only|refused|SHOPIFY_CSV_INVALID|Shopify CSV dosyasında başlık ve en az bir sipariş satırı bulunmalı.|422
                no-orders|refused|SHOPIFY_CSV_NO_ORDERS|CSV dosyasında sipariş numarası olan bir sipariş satırı bulunamadı.|422
                other-connection|refused|SHOPIFY_CONNECTION_INVALID|Seçilen bağlantı bu işletmeye ait bir Shopify bağlantısı değil.|422
                no-connection|refused|SHOPIFY_CONNECTION_NOT_FOUND|Bu işletmeye ait Shopify bağlantısı bulunamadı.|404
                mixed|ok|{"FileRows":5,"FileOrders":3,"MatchedOrders":2,"UpdatedOrders":2,"UpdatedLines":1,"UnmatchedOrders":1,"AmbiguousOrders":0,"UnmatchedLines":1,"UnmatchedOrderNumbers":["#CSV9"],"Issues":["1 faturalanmış siparişin tutarları, ürün satırları ve birim fiyatları korundu; yalnız alıcı ve adres bilgileri aktarıldı.","1 boş veya sipariş numarası olmayan satır atlandı.","1 ürün satırı mevcut sipariş satırlarıyla güvenle eşleşmedi."],"RefusedOrders":0}
                mixed-again|ok|{"FileRows":5,"FileOrders":3,"MatchedOrders":2,"UpdatedOrders":0,"UpdatedLines":0,"UnmatchedOrders":1,"AmbiguousOrders":0,"UnmatchedLines":1,"UnmatchedOrderNumbers":["#CSV9"],"Issues":["1 faturalanmış siparişin tutarları, ürün satırları ve birim fiyatları korundu; yalnız alıcı ve adres bilgileri aktarıldı.","1 boş veya sipariş numarası olmayan satır atlandı.","1 ürün satırı mevcut sipariş satırlarıyla güvenle eşleşmedi."],"RefusedOrders":0}
                """".Split('\n').Select(line => line.TrimEnd('\r')).ToList();
            Assert.Equal(expected, actual);
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    // Forty refused orders: the answer names every one of them, keeps its notes, and the audit record is written though nothing
    // was updated. #CSV2 has an invoice, so its bad amounts and long SKU are not written and do not stop its address.
    [PostgreSqlFact]
    public async Task RefusedOrdersAreAllNamedAndAudited()
    {
        var (tenantId, userId, connectionId, _, invoicedId, _) = await SeedAsync();
        try
        {
            const string header = "Name,Currency,Total,Discount Amount,Lineitem name,Lineitem price,Lineitem sku,Billing City\r\n";
            await using (var db = fixture.CreateContext())
            {
                for (var number = 100; number < 140; number++) db.Orders.Add(ShopifyOrderCsvSeed.Order(tenantId, connectionId, $"#R{number}", 0m, 0m, 0m, DateTimeOffset.UtcNow));
                await db.SaveChangesAsync();
            }
            var bad = string.Concat(Enumerable.Range(100, 40).Select(number => $"#R{number},TRY,\"12,50\",0.00,Elbise,1.00,S,\r\n"));
            async Task<ServiceResult<ShopifyOrderCsvImportResult>> RunAsync(string rows, string id)
            {
                await using var db = fixture.CreateContext();
                return await new ShopifyOrderCsvImportService(db, TimeProvider.System).ImportAsync(tenantId, userId, connectionId, new MemoryStream(Encoding.UTF8.GetBytes(header + rows)), id, CancellationToken.None);
            }

            var some = (await RunAsync($"{bad}#CSV1,TRY,140.00,,Elbise,150.00,SKU-A,\r\n#CSV2,₺,\"9,99\",,Elbise,abc,{new string('s', 200)},Bursa\r\n#CSV9,TRY,1.00,0.00,Elbise,1.00,S,\r\n", "some")).Value!;
            Assert.Equal((40, 1, 2), (some.RefusedOrders, some.UnmatchedOrders, some.MatchedOrders));
            Assert.Equal(["#CSV9"], some.UnmatchedOrderNumbers);
            foreach (var number in Enumerable.Range(100, 40)) Assert.Contains(some.Issues, issue => issue.Contains($"#R{number}", StringComparison.Ordinal));
            Assert.Contains(some.Issues, issue => issue.StartsWith("15 sipariş daha reddedildi: #R125, ", StringComparison.Ordinal));
            Assert.Contains(some.Issues, issue => issue.Contains("birim fiyatları korundu", StringComparison.Ordinal));
            Assert.Contains(some.Issues, issue => issue.Contains("değiştirilmedi: #CSV1.", StringComparison.Ordinal));

            var none = await RunAsync(bad, "none");
            Assert.Equal(("SHOPIFY_CSV_INVALID", 422), (none.Error!.Code, none.Error.Status));
            Assert.Contains("15 sipariş daha reddedildi: #R125, ", none.Error.Message);

            await using var verify = fixture.CreateContext();
            Assert.Contains("Bursa", (await verify.Orders.AsNoTracking().SingleAsync(x => x.Id == invoicedId)).InvoiceAddressSnapshotJson, StringComparison.Ordinal);
            var audits = await verify.AuditLogs.AsNoTracking().Where(x => x.TenantId == tenantId).ToDictionaryAsync(x => x.CorrelationId!, x => x.Reason);
            Assert.StartsWith("orders=43;matched=2;updated=", audits["some"]);
            Assert.Contains(";unmatched=1;ambiguous=0;refused=40:#R100,#R101", audits["some"]);
            Assert.Contains("updated=0;lines=0;unmatched=0;ambiguous=0;refused=40:#R100", audits["none"]);
        }
        finally { await CleanupAsync(tenantId); }
    }

    private async Task<(Guid TenantId, Guid UserId, Guid ConnectionId, Guid PlainId, Guid InvoicedId, Guid EmptyId)> SeedAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"csv-{Guid.NewGuid():N}"[..16], DisplayName = "csv", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "SHOPIFY", Environment = "PRODUCTION", DisplayName = "csv", ExternalStoreId = $"s-{Guid.NewGuid():N}"[..12], Status = "ACTIVE", ApiVersion = "2026-10" };
        Order NewOrder(string number, decimal gross, decimal discount, decimal net) => new Order { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalOrderId = number, OrderNumber = number, Currency = "TRY", GrossAmount = gross, DiscountAmount = discount, NetAmount = net, OrderedAt = now.AddDays(-1), LastRemoteModifiedAt = now.AddDays(-1), CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "NEW", CreatedAt = now, UpdatedAt = now, Version = 1 }.Derived();
        var plain = NewOrder("#CSV1", 0m, 0m, 0m);
        var invoiced = NewOrder("#CSV2", 55m, 5m, 50m);
        var empty = NewOrder("#CSV3", 0m, 0m, 0m);
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.Orders.AddRange(plain, invoiced, empty);
        db.OrderLines.Add(new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = plain.Id, ExternalLineId = "1", Sku = "SKU-A", TitleSnapshot = "Elbise", OrderedQuantity = 1, UnitPrice = 0m, RawStatus = "PAID" });
        db.OrderLines.Add(new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = invoiced.Id, ExternalLineId = "2", Sku = "SKU-B", TitleSnapshot = "Elbise", OrderedQuantity = 1, UnitPrice = 55m, RawStatus = "PAID" });
        db.ShipmentPackages.Add(new ShipmentPackage { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, OrderId = invoiced.Id, ExternalPackageId = "order:2:remainder", Status = ShipmentPackageStatus.New, RawStatus = "UNFULFILLED", StatusOccurredAt = now.AddDays(-1), ManualInvoiceStatus = "UPLOADED", CreatedAt = now, UpdatedAt = now, Version = 1 });
        db.OrderLines.Add(new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = empty.Id, ExternalLineId = "3", Sku = "SKU-C", TitleSnapshot = "Elbise", OrderedQuantity = 1, UnitPrice = 0m, RawStatus = "PAID" });
        db.ShipmentPackages.Add(new ShipmentPackage { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, OrderId = empty.Id, ExternalPackageId = "order:3:remainder", Status = ShipmentPackageStatus.New, RawStatus = "UNFULFILLED", StatusOccurredAt = now.AddDays(-1), ManualInvoiceStatus = "UPLOADED", CreatedAt = now, UpdatedAt = now, Version = 1 });
        await db.SaveChangesAsync();
        return (tenant.Id, Guid.CreateVersion7(), connection.Id, plain.Id, invoiced.Id, empty.Id);
    }

    private async Task CleanupAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.JobAttempts.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.AuditLogs.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OrderLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ShipmentPackages.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Orders.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(row => row.Id == tenantId).ExecuteDeleteAsync();
    }
}
