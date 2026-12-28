using System.Text.Json;
using System.Xml.Linq;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using MarketplaceHub.Infrastructure.Adapters.Pazarama;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using MarketplaceHub.Infrastructure.Adapters.Shopify;
using MarketplaceHub.Infrastructure.Adapters.Trendyol.Mapping;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The customer kept one product of 100 and cancelled another of 100 that was sold at 80. PTT AVM, Pazarama and Shopify take the
// cancelled product's discount out of every total with it, so the totals alone look undiscounted: "Dahil Et" would invoice 200 of the
// 180 he paid (review, 27 Dec 2026). The orders come out of the marketplaces' own mappers here.
public sealed partial class InvoicingWorkspaceWorkflowCharacterizationPostgreSqlTests
{
    private static RemoteOrder PttAvmOrder(int cancelledDiscount)
    {
        static XElement Line(string id, string status, int paid, int discount) => new("SiparisUrun", new XElement("LineItemId", id), new XElement("ToplamIslemAdedi", 1),
            new XElement("KdvDahilToplamTutar", paid), new XElement("IndirimToplam", discount), new XElement("SiparisDurumu", status), new XElement("UrunBarkod", $"BRK-{id}"),
            new XElement("Urun", $"Ürün {id}"), new XElement("KdvOrani", 20));
        return PttAvmOrderMapper.Page(new XElement("Sonuc", new XElement("TedarikciSiparisKontrolV2", new XElement("SiparisNo", "PTT-TEST-271226"), new XElement("IslemTarihi", "2026-12-20T10:00:00"),
            new XElement("SiparisUrunler", Line("1", "tamamlandi", 100, 0), Line("2", "iptal", 100 - cancelledDiscount, cancelledDiscount))))).Items.Single();
    }

    private static RemoteOrder PazaramaOrder(int cancelledDiscount)
    {
        static string Item(string id, int status, int discount) => $$$"""
            {"orderItemId":"{{{id}}}","orderItemStatus":{{{status}}},"quantity":1,"salePrice":{"value":100},"totalPrice":{"value":{{{100 - discount}}}},"discountAmount":{"value":{{{discount}}}},
             "product":{"name":"Ürün {{{id}}}","stockCode":"S{{{id}}}","code":"C{{{id}}}","vatRate":20}}
            """;
        using var json = JsonDocument.Parse($$"""{"data":[{"orderNumber":"1","orderDate":"2026-12-20 10:00","currency":"TL","items":[{{Item("1", 11, 0)}},{{Item("2", 6, cancelledDiscount)}}] }]}""");
        return PazaramaOrderMapper.Page(json.RootElement, 100).Items.Single();
    }

    // Shopify's current totals after the cancellation; the original discount only when a unit came back after it was delivered.
    private static RemoteOrder ShopifyOrder(int originalDiscount, bool returned = false)
    {
        static string Money(decimal amount) => $$$"""{"shopMoney":{"amount":{{{amount}}},"currencyCode":"TRY"}}""";
        static string Line(int id, int current) => $$$"""
            {"id":"gid://shopify/LineItem/{{{id}}}","name":"Ürün {{{id}}}","sku":"S{{{id}}}","quantity":1,"currentQuantity":{{{current}}},"originalUnitPriceSet":{{{Money(100)}}},"taxLines":[{"rate":0.2}],"variant":null}
            """;
        var back = returned ? """,{"quantity":1,"lineItem":{"id":"gid://shopify/LineItem/2"}}""" : "";
        using var json = JsonDocument.Parse($$$"""
            {"id":"gid://shopify/Order/1","name":"#1","createdAt":"2026-12-20T10:00:00Z","updatedAt":"2026-12-21T10:00:00Z","cancelledAt":null,"displayFinancialStatus":"PARTIALLY_REFUNDED","email":null,"phone":null,"taxesIncluded":true,
             "currentTotalPriceSet":{{{Money(100)}}},"currentTotalDiscountsSet":{{{Money(0)}}},"totalDiscountsSet":{{{Money(originalDiscount)}}},
             "lineItems":{"nodes":[{{{Line(1, 1)}}},{{{Line(2, 0)}}}]},"refunds":[],
             "fulfillments":[{"id":"gid://shopify/Fulfillment/1","status":"SUCCESS","createdAt":"2026-12-21T09:00:00Z","updatedAt":"2026-12-21T09:00:00Z","deliveredAt":"2026-12-21T10:00:00Z","trackingInfo":[],
               "fulfillmentLineItems":{"nodes":[{"quantity":1,"lineItem":{"id":"gid://shopify/LineItem/1"}}{{{back}}}]}}]}
            """);
        return ShopifyHttpClient.MapOrder(json.RootElement);
    }

    // The world of an order as its marketplace's mapper reads it: its lines, its totals and those of its live package.
    private World MappedWorld(string code, string platformCode, RemoteOrder remote)
    {
        var world = NewWorld(code, platformCode, remote.NetAmount);
        world.Marketplace.SettingsJson = """{"ExternalWritesEnabled":true,"InvoiceCreationEnabled":true,"PanelInvoices":true}""";
        world.Lines.Clear();
        foreach (var line in remote.Lines)
        {
            var stored = NewLine(world, line.Title, line.Quantity, line.UnitPrice);
            stored.SourceSnapshotJson = line.SourceSnapshotJson;
            stored.VatRate = line.VatRate!.Value;
            stored.CancelledQuantity = line.CancelledQuantity;
            GiveBack(stored, remote.Packages.SelectMany(package => package.Allocations).Where(allocation => allocation.ExternalLineId == line.ExternalLineId).Sum(allocation => allocation.ReturnedQuantity));
            world.Lines.Add(stored);
        }
        (world.Order.GrossAmount, world.Order.DiscountAmount, world.Order.NetAmount) = (remote.GrossAmount, remote.DiscountAmount, remote.NetAmount);
        (world.Package.GrossAmount, world.Package.DiscountAmount, world.Package.NetAmount) = (remote.GrossAmount, remote.DiscountAmount, remote.NetAmount);
        return world;
    }

    // Shopify takes an invoice only with the write scope its connection test recorded.
    private Task WithMappedWorldAsync(World world, Func<Task> body) => WithWorldAsync(world, body, db =>
    {
        if (world.Marketplace.PlatformCode == PlatformCodes.Shopify) db.PlatformCapabilities.Add(new PlatformCapability
        {
            Id = Guid.CreateVersion7(),
            TenantId = world.Tenant.Id,
            ConnectionId = world.Marketplace.Id,
            Code = InvoicingCapabilities.InvoiceDeliver,
            SupportLevel = CapabilitySupportLevel.Supported,
            ApiVersion = world.Marketplace.ApiVersion,
            Environment = world.Marketplace.Environment,
            StoreScope = world.Marketplace.ExternalStoreId,
            SourceUrl = "https://shopify.dev/docs",
            VerifiedAt = fixture.Now
        });
    });

    // The row after "Dahil Et" for the one removed unit.
    private async Task<(InvoiceWorkspacePreviewItem Asked, InvoiceWorkspacePreviewItem Included)> IncludeAllAsync(World world)
    {
        var asked = await RowAsync(world);
        Assert.True(asked.RemovedUnits is not null, asked.BlockedReason);
        return (asked, await RowIncludingAsync(world, InvoiceRemovedUnitChoicePolicy.Choices(asked.RemovedUnits!.Select(units => units with { Included = true }))));
    }

    [PostgreSqlTheory]
    [InlineData("PTTAVM", 20)]
    [InlineData("PAZARAMA", 20)]
    [InlineData("SHOPIFY", 20)]
    // It says no discount now; whether a cancellation sets that field to 0 is not known, so it is no proof.
    [InlineData("PTTAVM", 0)]
    [InlineData("PAZARAMA", 0)]
    [InlineData("SHOPIFY", 0)]
    public async Task ACancelledUnitWhoseDiscountMayBeGoneIsNeverIncluded(string platformCode, int discount)
    {
        var remote = platformCode switch { "PTTAVM" => PttAvmOrder(discount), "PAZARAMA" => PazaramaOrder(discount), _ => ShopifyOrder(discount) };
        // What the marketplace's totals say once the product is cancelled: no trace of its discount.
        Assert.Equal((100m, 0m, 100m), (remote.GrossAmount, remote.DiscountAmount, remote.NetAmount));
        var world = MappedWorld($"dropped-{platformCode.ToLowerInvariant()}-{discount}", platformCode, remote);
        await WithMappedWorldAsync(world, async () =>
        {
            var (asked, included) = await IncludeAllAsync(world);
            Assert.True(asked.CanConfirm, asked.BlockedReason);
            Assert.Equal((100m, 100m), (asked.PayableTotal, included.PayableTotal));
            var units = Assert.Single(included.RemovedUnits!);
            Assert.False(units.CanInclude || units.Included);
            Assert.Equal(InvoiceRemovedUnitChoicePolicy.UnknownDiscountReason, units.Reason);
        });
    }

    private static RemoteOrder TrendyolOrder(int gross, int discount, int cancelled) => TrendyolJsonMapper.Orders($$"""
        {"content":[{"id":1,"shipmentPackageId":1,"orderNumber":"T-1","orderDate":1766225000000,"lastModifiedDate":1766225000000,"currencyCode":"TRY","status":"Created",
         "packageGrossAmount":{{gross}},"packageTotalDiscount":{{discount}},"packageTotalPrice":{{gross - discount}},"lines":[
          {"lineId":1,"quantity":1,"lineUnitPrice":{{gross - discount}},"lineGrossAmount":{{gross}},"lineTotalDiscount":{{discount}},"lineTyDiscount":0,"vatRate":20,"stockCode":"S1","productName":"Ürün 1"},
          {"lineId":2,"quantity":1,"lineUnitPrice":{{cancelled}},"lineGrossAmount":{{cancelled}},"lineTotalDiscount":0,"lineTyDiscount":0,"vatRate":20,"stockCode":"S2","productName":"Ürün 2"}]}]}
        """).Items.Single();

    // 250 less 50 kept beside a cancelled 50: the prices paid add up to the 250 the kept one cost, and "Dahil Et" gave 200 for 250 (review, 27 Dec 2026).
    [PostgreSqlTheory]
    [InlineData(250, 50, false)]
    [InlineData(200, 0, true)]
    public async Task ATrendyolUnitIsIncludedOnlyWhenTheOrderHadNoDiscount(int gross, int discount, bool known)
    {
        var world = MappedWorld($"trendyol-{discount}", "TRENDYOL", TrendyolOrder(gross, discount, 50));
        world.Lines[1].CancelledQuantity = 1m;
        await WithMappedWorldAsync(world, async () =>
        {
            // Stopped as before the question existed, and no choice opens it.
            if (!known) Assert.Equal(InvoiceSaleReturnPolicy.DiscountNotAllocatableCode, (await PreviewAsync(world)).Error?.Code);
            else Assert.Equal((true, 250m), ((await IncludeAllAsync(world)).Included is var included ? (included.CanConfirm, included.PayableTotal) : default));
        });
    }

    // Hepsiburada's price is what the customer paid: a cancelled and a returned unit are included at it, whatever discount the line had.
    [PostgreSqlFact]
    public async Task AHepsiburadaUnitIsIncludedAtThePriceTheCustomerPaid()
    {
        static RemoteOrderLine Line(int id, int paid, int discount)
        {
            object Money(int amount) => new { amount, currency = "TRY" };
            var item = JsonSerializer.SerializeToElement(new
            {
                id = $"{id}",
                merchantSku = $"S{id}",
                name = $"Ürün {id}",
                quantity = 1,
                vatRate = 20,
                unitPrice = Money(paid),
                totalPrice = Money(paid),
                merchantDiscount = new { unitPrice = Money(discount) }
            });
            return HepsiburadaJsonMapper.TryMapLine(item, out var line, out var reason) ? line! : throw new InvalidOperationException(reason);
        }
        var world = MappedWorld("hepsiburada-paid", "HEPSIBURADA", TrendyolOrder(100, 0, 1) with { Lines = [Line(1, 100, 30), Line(2, 80, 20), Line(3, 60, 40)], GrossAmount = 160m, DiscountAmount = 0m, NetAmount = 160m });
        world.Lines[1].CancelledQuantity = 1m;
        GiveBack(world.Lines[2], 1m);
        await WithMappedWorldAsync(world, async () =>
        {
            var (asked, included) = await IncludeAllAsync(world);
            Assert.Equal((true, 100m), (asked.CanConfirm, asked.PayableTotal));
            Assert.All(asked.RemovedUnits!, units => Assert.True(units.CanInclude && !units.Included));
            Assert.True(included.CanConfirm, included.BlockedReason);
            Assert.Equal((240m, 3), (included.PayableTotal, included.Lines.Count));
        });
    }

    // Shopify gives no discount per line, so the mapper gives a returned unit its share of the order's: an estimate, never an amount
    // (100 + 80 paid; the totals say 200 less 10). Without any discount the totals are the amount.
    [PostgreSqlTheory]
    [InlineData(20)]
    [InlineData(0)]
    public async Task AReturnedShopifyUnitIsIncludedOnlyWhenTheOrderHadNoDiscount(int originalDiscount)
    {
        var remote = ShopifyOrder(originalDiscount, returned: true);
        Assert.Equal((200m, originalDiscount / 2m), (remote.GrossAmount, remote.DiscountAmount));
        var world = MappedWorld($"shopify-back-{originalDiscount}", "SHOPIFY", remote);
        await WithMappedWorldAsync(world, async () =>
        {
            var preview = await PreviewAsync(world);
            if (originalDiscount == 0) Assert.Equal(200m, (await IncludeAllAsync(world)).Included.PayableTotal);
            // As before the question existed: the discount's part of the returned unit is not known, so nothing is issued by a guess.
            else Assert.Equal(InvoiceSaleReturnPolicy.DiscountNotAllocatableCode, preview.Error?.Code);
        });
    }
}
