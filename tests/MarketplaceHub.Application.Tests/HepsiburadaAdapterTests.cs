using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using MarketplaceHub.Infrastructure.Imports;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class HepsiburadaAdapterTests
{
    [Fact]
    public void PackageAndShipmentEndpointsUseOfficialMerchantAndPackageScopedRoutes()
    {
        Assert.Equal("packages/merchantid/merchant%2F17/packagenumber/PKG%2F1/changablecargocompanies", HepsiburadaHttpClient.ChangeableCargoCompanies("merchant/17", "PKG/1"));
        Assert.Equal("packages/merchantid/merchant%2F17/packagenumber/PKG%2F1/changecargocompany", HepsiburadaHttpClient.ChangeCargoCompany("merchant/17", "PKG/1"));
        Assert.Equal("packages/merchantid/merchant%2F17/packagenumber/PKG%2F1/unpack", HepsiburadaHttpClient.UnpackPackage("merchant/17", "PKG/1"));
        Assert.Equal("packages/merchantid/merchant%2F17/packagenumber/PKG%2F1", HepsiburadaHttpClient.PackageTrackingInfo("merchant/17", "PKG/1"));
        var context = new HepsiburadaRequestContext(
            new MarketplaceHub.Domain.PlatformConnection { PlatformCode = "HEPSIBURADA", Environment = "STAGE", DisplayName = "fixture", ExternalStoreId = "merchant/17", Status = "ACTIVE", ApiVersion = "V1.0" },
            new Uri("https://oms.example/"), new Uri("https://listing.example/"), "integrator", "key");
        Assert.Equal("packages/merchantid/merchant%2F17/shipped?offset=10&limit=10", HepsiburadaHttpClient.PackagesByStatus(context, "shipped", "offset=10&limit=10"));
        Assert.Equal("lineitems/merchantid/merchant%2F17/packageablewith/lineitemid/line%2F1", HepsiburadaHttpClient.PackageableLineItems("merchant/17", "line/1"));
        Assert.Equal("packages/merchantid/merchant%2F17", HepsiburadaHttpClient.CreatePackage("merchant/17"));
        Assert.Equal("packages/merchantid/merchant%2F17/packagenumber/PKG%2F1/labels?format=zpl", HepsiburadaHttpClient.PackageLabel("merchant/17", "PKG/1"));
        Assert.Equal("packages/merchantid/merchant%2F17/packagenumber/PKG%2F1/labels?format=base64zpl", HepsiburadaHttpClient.PackageLabel("merchant/17", "PKG/1", "BASE64ZPL"));
        Assert.Equal("packages/merchantid/merchant%2F17/packagenumber/PKG%2F1/labels?format=pdf", HepsiburadaHttpClient.PackageLabel("merchant/17", "PKG/1", "PDF"));
        Assert.Equal("packages/merchantid/merchant%2F17/packagenumber/PKG%2F1/labels?format=png", HepsiburadaHttpClient.PackageLabel("merchant/17", "PKG/1", "PNG"));
        Assert.Equal("packages/merchantid/merchant%2F17/packagenumber/PKG%2F1/labels?format=jpg", HepsiburadaHttpClient.PackageLabel("merchant/17", "PKG/1", "JPG"));
    }

    [Fact]
    public void PackageMappersAndCreatePayloadKeepEligibleLinesAndOfficialFields()
    {
        using var carriersJson = JsonDocument.Parse("""{"data":[{"shortName":"HEPSIJET","name":"HepsiJet"},{"shortName":"ARAS","name":"Aras Kargo"}]}""");
        using var linesJson = JsonDocument.Parse("""{"items":[{"lineItemId":"line-2","quantity":3}]}""");
        using var packageJson = JsonDocument.Parse("""{"data":{"packageNumber":"PKG-91"}}""");
        var carriers = HepsiburadaJsonMapper.ChangeableCargoCompanies(carriersJson.RootElement);
        var lines = HepsiburadaJsonMapper.PackageableLineItems(linesJson.RootElement);
        var result = HepsiburadaJsonMapper.PackageNumber(packageJson.RootElement);
        var command = new CreateOrderPackageCommand("BARCODE-9", "ARAS", "carrier-1", "SELLER", 2, 1, "warehouse-address", "standard", [new("line-1", 1), new("line-2", 3)]);
        using var payload = JsonDocument.Parse(HepsiburadaHttpClient.CreatePackagePayload(command));

        Assert.Equal(new[] { "HEPSIJET", "ARAS" }, carriers.Select(carrier => carrier.ShortName).ToArray());
        Assert.Equal("line-2", Assert.Single(lines).LineItemId);
        Assert.Equal(3, lines[0].Quantity);
        Assert.Equal("PKG-91", result);
        Assert.True(payload.RootElement.TryGetProperty("lineItemRequests", out var requests));
        Assert.Equal("line-1", requests[0].GetProperty("id").GetString());
        Assert.Equal(3, requests[1].GetProperty("quantity").GetInt32());
        Assert.Equal("warehouse-address", payload.RootElement.GetProperty("warehouse").GetProperty("shippingAddressLabel").GetString());
        Assert.True(HepsiburadaHttpClient.ValidOrderPackageCommand(command));
        Assert.False(HepsiburadaHttpClient.ValidOrderPackageCommand(command with { LineItems = [new("line-1", 1), new("line-1", 2)] }));

        // Only the lines, desi and parcel count are required; empty optional fields and the warehouse stay out of the body.
        var bare = new CreateOrderPackageCommand(null, null, null, null, 1, 1, null, null, [new("line-1", 1)]);
        using var barePayload = JsonDocument.Parse(HepsiburadaHttpClient.CreatePackagePayload(bare));
        Assert.True(HepsiburadaHttpClient.ValidOrderPackageCommand(bare));
        Assert.Equal(["deci", "lineItemRequests", "parcelQuantity"], barePayload.RootElement.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.False(HepsiburadaHttpClient.ValidOrderPackageCommand(bare with { Barcode = "BAR CODE" }));
    }

    [Fact]
    public void ProductUpdateEndpointAndPayloadRequireUniqueMerchantAndHepsiburadaSkus()
    {
        const string valid = """{"merchantId":"merchant-17","items":[{"hbSku":"HB-1","merchantSku":"SKU-ONE","productName":"Ürün","productDescription":"Açıklama","barcode":"4006381333931","attributes":{"renk_variant_property":"Mavi","00000Z9":"Akrilik","Boy":"Standart"},"image1":"https://cdn.example.com/new.jpg"}]}""";

        Assert.Equal("/ticket-api/api/integrator/import?version=1", HepsiburadaHttpClient.ProductUpdateUpload());
        Assert.Equal("/ticket-api/api/integrator/status/trace%2F1?version=1&page=2&size=100", HepsiburadaHttpClient.ProductUpdateStatus("trace/1", 2, 100));
        Assert.True(HepsiburadaHttpClient.ValidProductUpdatePayload(valid, "merchant-17"));
        Assert.False(HepsiburadaHttpClient.ValidProductUpdatePayload(valid, "other-merchant"));
        Assert.False(HepsiburadaHttpClient.ValidProductUpdatePayload(valid.Replace("\"hbSku\":\"HB-1\"", "\"hbSku\":\" \"", StringComparison.Ordinal), "merchant-17"));
        Assert.False(HepsiburadaHttpClient.ValidProductUpdatePayload(valid.Replace("https://cdn.example.com/new.jpg", "http://cdn.example.com/new.jpg", StringComparison.Ordinal), "merchant-17"));
        Assert.False(HepsiburadaHttpClient.ValidProductUpdatePayload(valid.Replace("\"Boy\":", "\"Boy Ölçüsü\":", StringComparison.Ordinal), "merchant-17"));
        Assert.False(HepsiburadaHttpClient.ValidProductUpdatePayload(valid.Replace("\"Standart\"", "[\"Standart\"]", StringComparison.Ordinal), "merchant-17"));
        Assert.False(HepsiburadaHttpClient.ValidProductUpdatePayload("not-json", "merchant-17"));
    }

    [Fact]
    public void InventoryUploadUsesMerchantScopedEndpointAndXmlWithBothRemoteIdentifiers()
    {
        var context = new HepsiburadaRequestContext(new MarketplaceHub.Domain.PlatformConnection
        {
            Id = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            PublicId = Guid.NewGuid(),
            PlatformCode = "HEPSIBURADA",
            Environment = "STAGE",
            DisplayName = "SIT",
            ExternalStoreId = "merchant/17",
            Status = "ACTIVE",
            ApiVersion = "v1"
        }, new Uri("https://oms.example/"), new Uri("https://listing.example/"), "user", "secret");
        const string payload = """{"merchantId":"merchant/17","items":[{"hepsiburadaSku":"HB-1","merchantSku":"SKU-ONE","price":118.97,"availableStock":9}]}""";

        Assert.Equal("listings/merchantid/merchant%2F17/inventory-uploads", HepsiburadaHttpClient.InventoryUpload(context));
        Assert.Equal("listings/merchantid/merchant%2F17/inventory-uploads/id/upload%2F71", HepsiburadaHttpClient.InventoryUploadStatus(context, "upload/71"));
        Assert.True(HepsiburadaHttpClient.ValidPriceInventoryPayload(payload, "merchant/17"));
        var xml = HepsiburadaHttpClient.BuildInventoryUploadXml(payload);
        Assert.Contains("<HepsiburadaSku>HB-1</HepsiburadaSku>", xml, StringComparison.Ordinal);
        Assert.Contains("<MerchantSku>SKU-ONE</MerchantSku>", xml, StringComparison.Ordinal);
        Assert.Contains("<Price>118,97</Price>", xml, StringComparison.Ordinal);
        Assert.Contains("<AvailableStock>9</AvailableStock>", xml, StringComparison.Ordinal);
    }

    [Fact]
    public void InventoryUploadMapperTracksAsyncStatusAndMapsRejectedLinesByMerchantSku()
    {
        using var accepted = JsonDocument.Parse("""{"data":{"inventoryUploadId":71}}""");
        Assert.Equal("71", HepsiburadaJsonMapper.InventoryUploadId(accepted.RootElement));

        using var processing = JsonDocument.Parse("""{"status":"PROCESSING","errors":[]}""");
        Assert.Equal("IN_PROGRESS", HepsiburadaJsonMapper.InventoryUploadStatus(processing.RootElement, "71").Status);

        using var completed = JsonDocument.Parse("""{"status":"COMPLETED","errors":[{"merchantSku":"SKU-TWO","hepsiburadaSku":"HB-2","errors":[{"string":"OutOfPriceRange"}]}]}""");
        var mapped = HepsiburadaJsonMapper.InventoryUploadStatus(completed.RootElement, "71");

        Assert.Equal("COMPLETED", mapped.Status);
        var line = Assert.Single(mapped.Lines);
        Assert.Equal("SKU-TWO", line.ExternalKey);
        Assert.False(line.Succeeded);
        Assert.Equal("OutOfPriceRange", line.ErrorCode);
        Assert.Equal("LISTING_INVENTORY:71", mapped.ExternalOperationId);
        Assert.False(mapped.UnlistedLinesUnconfirmed);
    }

    // A failed upload (or any error state) that names no SKU applied nothing: it is refused whole, never "completed with
    // no refused line", which would record every price and stock as sent.
    [Theory]
    [InlineData("""{"status":"Failed"}""")]
    [InlineData("""{"status":"Failed","errors":[]}""")]
    [InlineData("""{"status":"FAILED","errors":null}""")]
    [InlineData("""{"status":"PARTIAL_SUCCESS","errors":[]}""")]
    [InlineData("""{"status":"Completed With Errors"}""")]
    public void AnInventoryUploadThatFailedWithoutSkuErrorsIsRejected(string body)
    {
        using var failed = JsonDocument.Parse(body);

        var mapped = HepsiburadaJsonMapper.InventoryUploadStatus(failed.RootElement, "71");

        Assert.Equal("REJECTED", mapped.Status);
        Assert.Empty(mapped.Lines);
    }

    // A failed upload that names refused SKUs keeps them line by line; the SKUs it leaves out are not confirmed.
    [Fact]
    public void AnInventoryUploadThatFailedWithSkuErrorsLeavesTheOthersUnconfirmed()
    {
        using var failed = JsonDocument.Parse("""{"status":"Failed","errors":[{"merchantSku":"SKU-TWO","hepsiburadaSku":"HB-2","errors":["OutOfPriceRange"]}]}""");
        using var done = JsonDocument.Parse("""{"status":"Done","errors":[{"merchantSku":"SKU-TWO","hepsiburadaSku":"HB-2","errors":["OutOfPriceRange"]}]}""");
        using var doneClean = JsonDocument.Parse("""{"status":"Done","errors":[]}""");

        var mapped = HepsiburadaJsonMapper.InventoryUploadStatus(failed.RootElement, "71");

        Assert.Equal("COMPLETED", mapped.Status);
        Assert.True(mapped.UnlistedLinesUnconfirmed);
        Assert.Equal(("SKU-TWO", false, "OutOfPriceRange"), (Assert.Single(mapped.Lines).ExternalKey, mapped.Lines[0].Succeeded, mapped.Lines[0].ErrorCode));
        Assert.False(HepsiburadaJsonMapper.InventoryUploadStatus(done.RootElement, "71").UnlistedLinesUnconfirmed);
        var clean = HepsiburadaJsonMapper.InventoryUploadStatus(doneClean.RootElement, "71");
        Assert.Equal(("COMPLETED", 0, false), (clean.Status, clean.Lines.Count, clean.UnlistedLinesUnconfirmed));
    }

    [Fact]
    public void StageTestOrderUsesTheOfficialStubHostRouteAndMerchantBoundHBSku()
    {
        var context = new HepsiburadaRequestContext(new MarketplaceHub.Domain.PlatformConnection
        {
            Id = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            PublicId = Guid.NewGuid(),
            PlatformCode = "HEPSIBURADA",
            Environment = "STAGE",
            DisplayName = "SIT",
            ExternalStoreId = "merchant/17",
            Status = "ACTIVE",
            ApiVersion = "v1"
        }, new Uri("https://oms.example/"), new Uri("https://listing.example/"), "user", "secret");
        using var payload = JsonDocument.Parse(HepsiburadaHttpClient.TestOrderPayload("merchant/17", "1234567890", "HB-1", DateTimeOffset.Parse("2026-09-30T12:00:00Z")));

        Assert.Equal("orders/merchantId/merchant%2F17", HepsiburadaHttpClient.StageTestOrder(context, "merchant/17"));
        Assert.True(HepsiburadaHttpClient.ValidTestOrderSku("HB-1"));
        Assert.False(HepsiburadaHttpClient.ValidTestOrderSku("HB SKU"));
        Assert.Equal("1234567890", payload.RootElement.GetProperty("OrderNumber").GetString());
        Assert.Equal("HB-1", payload.RootElement.GetProperty("LineItems")[0].GetProperty("Sku").GetString());
        Assert.Equal("merchant/17", payload.RootElement.GetProperty("LineItems")[0].GetProperty("MerchantId").GetString());
    }

    [Fact]
    public void PriceInventoryPayload_RequiresMerchantScopeUniqueSkusAndCentsPrecision()
    {
        const string valid = """{"merchantId":"merchant-17","items":[{"hepsiburadaSku":"HB-1","merchantSku":"SKU-ONE","price":14.5,"availableStock":0}]}""";
        const string duplicate = """{"merchantId":"merchant-17","items":[{"hepsiburadaSku":"HB-1","merchantSku":"SKU-ONE","price":14.5,"availableStock":0},{"hepsiburadaSku":"HB-2","merchantSku":"sku-one","price":15,"availableStock":2}]}""";
        Assert.True(HepsiburadaHttpClient.ValidPriceInventoryPayload(valid, "merchant-17"));
        Assert.False(HepsiburadaHttpClient.ValidPriceInventoryPayload(valid, "other-merchant"));
        Assert.False(HepsiburadaHttpClient.ValidPriceInventoryPayload(valid.Replace("\"availableStock\":0", "\"availableStock\":-1", StringComparison.Ordinal), "merchant-17"));
        Assert.False(HepsiburadaHttpClient.ValidPriceInventoryPayload(valid.Replace("\"price\":14.5", "\"price\":14.555", StringComparison.Ordinal), "merchant-17"));
        Assert.False(HepsiburadaHttpClient.ValidPriceInventoryPayload(duplicate, "merchant-17"));
    }

    [Fact]
    public void ListingMapper_UsesMerchantIdentifiersAndKeepsCatalogObservations()
    {
        using var json = JsonDocument.Parse("""
        {
          "items": [{
            "productId": "product-17",
            "hbSku": "hb-17",
            "merchantSku": "merchant-17",
            "barcode": "8690000000170",
            "productName": "Test product",
            "status": "ACTIVE",
            "price": 199.5,
            "availableStock": 4
          }],
          "totalCount": 1
        }
        """);

        var page = HepsiburadaJsonMapper.ListingPage(json.RootElement);
        var product = HepsiburadaJsonMapper.CatalogProduct(page.Items.Single());

        Assert.Equal(1, page.TotalCount);
        Assert.Equal("product-17", product.ExternalProductId);
        Assert.Equal("Test product", product.Title);
        Assert.Equal("hb-17", product.Variants.Single().ExternalVariantId);
        Assert.Equal("merchant-17", product.Variants.Single().Sku);
        Assert.Equal("8690000000170", product.Variants.Single().Barcode);
        Assert.Equal(199.5m, product.Variants.Single().SalePrice);
        Assert.Equal(4m, product.Variants.Single().StockQuantity);
    }

    [Fact]
    public void ListingVariantIsIdentifiedByItsHepsiburadaSku()
    {
        // The live listing names the variant's own code "hepsiburadaSku" beside the seller's merchantSku.
        using var json = JsonDocument.Parse("""
        { "items": [{ "hepsiburadaSku": "HBCV0000HANLRA", "merchantSku": "QUDE2410307", "barcode": "8690000000307", "productName": "Bluz" }] }
        """);

        var product = HepsiburadaJsonMapper.CatalogProduct(HepsiburadaJsonMapper.ListingPage(json.RootElement).Items.Single());

        var variant = product.Variants.Single();
        Assert.Equal("HBCV0000HANLRA", variant.ExternalVariantId);
        Assert.Equal("QUDE2410307", variant.Sku);
        Assert.Equal("8690000000307", variant.Barcode);
        // The product keeps the identity earlier imports linked it by.
        Assert.Equal("QUDE2410307", product.ExternalProductId);
    }

    [Theory]
    [InlineData("productImageUrlFormat", "https://cdn.example.test/product-image.jpg")]
    [InlineData("emaProductImageUrlFormat", "https://cdn.example.test/ema-image.jpg")]
    public void ListingMapperReadsHepsiburadaImageUrlAliases(string field, string imageUrl)
    {
        using var json = JsonDocument.Parse($$"""
        {
          "items": [{
            "productId": "product-18",
            "hbSku": "hb-18",
            "merchantSku": "merchant-18",
            "productName": "Image test",
            "{{field}}": "{{imageUrl}}"
          }]
        }
        """);

        var product = HepsiburadaJsonMapper.CatalogProduct(HepsiburadaJsonMapper.ListingPage(json.RootElement).Items.Single());

        Assert.Equal(new[] { imageUrl }, product.ImageUrls);
        Assert.Equal(new[] { imageUrl }, product.Variants.Single().ImageUrls);
    }

    [Fact]
    public void ListingLookupTriesProductIdThenHepsiburadaSku()
    {
        Assert.Equal(new[] { "productId=HBCV0000DTYGZD", "hbSkuList=HBCV0000DTYGZD", "merchantSkuList=HBCV0000DTYGZD" }, HepsiburadaHttpClient.ListingLookupQueries(" HBCV0000DTYGZD "));
        Assert.Empty(HepsiburadaHttpClient.ListingLookupQueries("  "));
    }

    [Fact]
    public void ListingLookupFallsBackOnMissingProductIdOrEmptyFirstPageOnly()
    {
        Assert.True(HepsiburadaHttpClient.ShouldTryNextListingLookup(0, 2, null, 0, AdapterErrorClass.NotFound));
        Assert.True(HepsiburadaHttpClient.ShouldTryNextListingLookup(0, 2, null, 0, null));
        Assert.False(HepsiburadaHttpClient.ShouldTryNextListingLookup(0, 2, null, 0, AdapterErrorClass.Authentication));
        Assert.False(HepsiburadaHttpClient.ShouldTryNextListingLookup(0, 2, "20", 0, AdapterErrorClass.NotFound));
        Assert.False(HepsiburadaHttpClient.ShouldTryNextListingLookup(1, 2, null, 0, AdapterErrorClass.NotFound));
    }

    [Fact]
    public void ListingLookupAcceptsMerchantSkuAndHepsiburadaSkuForOrderImageReads()
    {
        using var json = JsonDocument.Parse("""
        {
          "productId": "product-17",
          "hbSku": "HBCV0000DTYGZD",
          "merchantSku": "HBCV0000DTYGZD",
          "barcode": "8690000000170",
          "productName": "Order image test",
          "productImageUrlFormat": "https://cdn.example.test/order-image.jpg"
        }
        """);
        var product = HepsiburadaJsonMapper.CatalogProduct(json.RootElement);

        Assert.True(HepsiburadaHttpClient.ListingProductMatchesLookup(product, "HBCV0000DTYGZD"));
        Assert.True(HepsiburadaHttpClient.ListingProductMatchesLookup(product, "8690000000170"));
        Assert.True(HepsiburadaHttpClient.ListingProductMatchesLookup(product, "product-17"));
        Assert.False(HepsiburadaHttpClient.ListingProductMatchesLookup(product, "different-sku"));
        Assert.Equal("https://cdn.example.test/order-image.jpg", product.ImageUrls.Single());
    }

    [Fact]
    public void ProductImportMapper_TracksIdAndMapsPartialResultsByMerchantSku()
    {
        using var tracking = JsonDocument.Parse("""{"success":true,"data":{"trackingId":"trace-71"}}""");
        Assert.Equal("trace-71", HepsiburadaJsonMapper.ProductImportTrackingId(tracking.RootElement));

        using var result = JsonDocument.Parse("""
        {
          "importStatus": "SUCCESS",
          "totalElements": 2,
          "data": [
            { "merchantSku": "SKU-ONE", "productStatus": "İncelenecek", "hbSku": "HB-1" },
            { "merchantSku": "SKU-TWO", "productStatus": "MISSING_INFO", "validationResults": [{ "attributeName": "Renk", "message": "Renk zorunlu" }] }
          ]
        }
        """);

        var mapped = HepsiburadaJsonMapper.ProductImportStatus(result.RootElement, "trace-71");

        Assert.Equal("COMPLETED", mapped.Status);
        Assert.Equal(2, HepsiburadaJsonMapper.ProductImportTotalCount(result.RootElement));
        Assert.Equal("SKU-ONE", mapped.Lines[0].ExternalKey);
        Assert.True(mapped.Lines[0].Succeeded);
        Assert.Equal("HB-1", mapped.Lines[0].ExternalId);
        Assert.Equal("SKU-TWO", mapped.Lines[1].ExternalKey);
        Assert.False(mapped.Lines[1].Succeeded);
        Assert.Equal("Renk zorunlu", mapped.Lines[1].ErrorCode);
    }

    [Fact]
    public void ProductImportMapper_KeepsProcessingStateAndRejectsDuplicateMerchantSkus()
    {
        using var processing = JsonDocument.Parse("""{"importStatus":"PROCESSING","data":[]}""");
        Assert.Equal("IN_PROGRESS", HepsiburadaJsonMapper.ProductImportStatus(processing.RootElement, "trace-72").Status);

        using var duplicate = JsonDocument.Parse("""
        { "importStatus": "SUCCESS", "data": [
          { "merchantSku": "DUPLICATE", "productStatus": "WAITING" },
          { "merchantSku": "duplicate", "productStatus": "WAITING" }
        ] }
        """);
        Assert.Throws<JsonException>(() => HepsiburadaJsonMapper.ProductImportStatus(duplicate.RootElement, "trace-73"));
    }

    [Theory]
    [InlineData("İncelenecek", true)]
    [InlineData("Görev açılmış", true)]
    [InlineData("Ürün bilgileri eksik", false)]
    [InlineData("Satışa Hazır", true)]
    public void ProductImportMapper_RecognizesDocumentedLocalizedProductStatuses(string status, bool succeeded)
    {
        var jsonText = JsonSerializer.Serialize(new { importStatus = "SUCCESS", data = new[] { new { merchantSku = "SKU-ONE", productStatus = status } } });
        using var json = JsonDocument.Parse(jsonText);

        var line = HepsiburadaJsonMapper.ProductImportStatus(json.RootElement, "trace-status").Lines.Single();

        Assert.Equal(succeeded, line.Succeeded);
    }

    // "Görev açılmış" and the matched states wait like any review, but Hepsiburada says more than "waiting": the line carries
    // the state as Hepsiburada wrote it and what its open task asks for (taskDetails[].reason).
    [Theory]
    [InlineData("Görev açılmış", true)]
    [InlineData("Eşleşen", true)]
    [InlineData("İncelenecek", false)]
    [InlineData("Satışa Hazır", false)]
    public void ProductImportMapper_KeepsWhatHepsiburadaAsksForOnAWaitingLine(string status, bool named)
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new { importStatus = "SUCCESS", data = new[] { new { merchantSku = "SKU-ONE", productStatus = status, taskDetails = new[] { new { reason = "Görsel eksik", url = "https://example.test" } } } } }));

        var line = Assert.Single(HepsiburadaJsonMapper.ProductImportStatus(json.RootElement, "trace-task").Lines);

        Assert.True(line.Succeeded);
        Assert.Equal(named ? [$"Hepsiburada'daki durumu: {status}", "Görsel eksik"] : null, line.Reasons);
    }

    [Fact]
    public void ProductImportMapper_AnUnknownProductStatusIsNoAnswerForItsOwnLineOnly()
    {
        using var json = JsonDocument.Parse("""{"importStatus":"SUCCESS","data":[{"merchantSku":"SKU-ONE","productStatus":"unseen status"},{"merchantSku":"SKU-TWO","productStatus":"MATCHED"},{"merchantSku":"SKU-THREE","productStatus":"REJECTED"}]}""");

        var lines = HepsiburadaJsonMapper.ProductImportStatus(json.RootElement, "trace-unknown").Lines;

        // Neither accepted nor refused: asked again, as a line still in process.
        Assert.Equal([("SKU-ONE", false, true, null), ("SKU-TWO", true, false, null)], lines.Take(2).Select(line => (line.ExternalKey, line.Succeeded, line.Retryable, line.ErrorCode)));
        Assert.Equal(("SKU-THREE", false, false), (lines[2].ExternalKey, lines[2].Succeeded, lines[2].Retryable));
    }

    [Fact]
    public void ProductImportStatus_ReadsTheImportStatusEachDocumentedLineCarries()
    {
        using var lines = JsonDocument.Parse("""
        { "success": true, "code": 0, "totalElements": 2, "data": [
          { "itemOrderID": 1, "merchantSku": "SKU-ONE", "productStatus": "İncelenecek", "importStatus": "SUCCESS", "hbSku": "HB-1" },
          { "itemOrderID": 2, "merchantSku": "SKU-TWO", "productStatus": "Ürün bilgileri eksik", "importStatus": "SUCCESS", "validationResults": [{ "attributeName": "Renk", "message": "Renk değeri geçersiz" }] }
        ] }
        """);
        var mapped = HepsiburadaJsonMapper.ProductImportStatus(lines.RootElement, "trace-lines");
        Assert.Equal("COMPLETED", mapped.Status);
        Assert.True(mapped.Lines[0].Succeeded);
        Assert.Equal("Renk değeri geçersiz", mapped.Lines[1].ErrorCode);

        using var processing = JsonDocument.Parse("""{ "data": [ { "merchantSku": "SKU-ONE", "productStatus": "İncelenecek", "importStatus": "SUCCESS" }, { "merchantSku": "SKU-TWO", "productStatus": "İncelenecek", "importStatus": "PROCESSING" } ] }""");
        Assert.Equal("IN_PROGRESS", HepsiburadaJsonMapper.ProductImportStatus(processing.RootElement, "trace-processing").Status);
    }

    // Live 1 Dec 2026: two colour sends ended in manual review on a line with an empty productStatus but its importStatus,
    // importMessages and validationResults present. The line is read by its documented importStatus (ImportStatusDTO).
    [Fact]
    public void ProductImportStatus_ReadsALineWithoutProductStatusByItsImportStatus()
    {
        using var failed = JsonDocument.Parse("""
        { "success": true, "code": 0, "totalElements": 2, "data": [
          { "itemOrderID": 1, "merchantSku": "SKU-ONE", "productStatus": "İncelenecek", "importStatus": "SUCCESS", "hbSku": "HB-1" },
          { "itemOrderID": 2, "merchantSku": "SKU-TWO", "productStatus": "", "importStatus": "FAILED",
            "importMessages": [{ "severity": "WARNING", "message": "Uyarı metni" }, { "severity": "ERROR", "message": "Barkod başka bir üründe kayıtlı" }],
            "validationResults": [{ "attributeName": "Barcode", "message": "Geçersiz" }], "rejectReasonsMessages": [] }
        ] }
        """);
        var mapped = HepsiburadaJsonMapper.ProductImportStatus(failed.RootElement, "trace-failed-line");
        Assert.Equal("COMPLETED", mapped.Status);
        Assert.True(mapped.Lines[0].Succeeded);
        var refused = mapped.Lines[1];
        Assert.False(refused.Succeeded);
        Assert.False(refused.Retryable);
        Assert.Equal("IMPORT_FAILED", refused.Status);
        Assert.Equal("Barkod başka bir üründe kayıtlı", refused.ErrorCode);
        Assert.Equal(["Barkod başka bir üründe kayıtlı", "Uyarı metni", "Barcode: Geçersiz"], refused.Reasons);

        // Still processing: no answer yet, the whole file waits.
        using var processing = JsonDocument.Parse("""{ "data": [ { "merchantSku": "SKU-ONE", "productStatus": null, "importStatus": "PROCESSING" } ] }""");
        var waiting = HepsiburadaJsonMapper.ProductImportStatus(processing.RootElement, "trace-processing-line");
        Assert.Equal("IN_PROGRESS", waiting.Status);
        Assert.True(waiting.Lines[0].Retryable);

        // SUCCESS without a product status, or no importStatus at all, is undocumented: unknown, never guessed.
        using var success = JsonDocument.Parse("""{ "data": [ { "merchantSku": "SKU-ONE", "productStatus": "", "importStatus": "SUCCESS" }, { "merchantSku": "SKU-TWO", "productStatus": "WAITING", "importStatus": "SUCCESS" } ] }""");
        var error = Assert.Throws<JsonException>(() => HepsiburadaJsonMapper.ProductImportStatus(success.RootElement, "trace-success-empty"));
        Assert.Contains("importStatus: SUCCESS", error.Message, StringComparison.Ordinal);

        // The stored summary names the status values before the long field list (the job keeps 512 characters).
        var shape = HepsiburadaJsonMapper.ProductImportStatusShape(failed.RootElement);
        Assert.True(shape.IndexOf("aktarım=FAILED", StringComparison.Ordinal) < shape.IndexOf("satır alanları", StringComparison.Ordinal), shape);
    }

    // Golden of the HEPSIBURADA_PRODUCT_STATUS_CONTRACT_INVALID answers live recorded (audit QA-006, read from the job
    // attempts read-only on 8 Dec 2026; only the shape was stored: field names, counts, status words). The page envelope and
    // the line fields below are exactly the ones live named, in their order, values synthetic: the import status page with
    // a line whose productStatus is empty. It is read today (the 1 Dec fix by importStatus), and its shape summary still names
    // the live fields in the same words, so an answer of this shape that breaks again is told the same way.
    [Fact]
    public void ProductImportStatus_TheLiveContractInvalidShapeOfFirstDecemberIsReadAndDescribedAlike()
    {
        using var live = JsonDocument.Parse("""
        { "success": true, "code": 0, "version": 1, "message": null, "totalElements": 2, "totalPages": 1, "number": 0, "numberOfElements": 2, "first": true, "last": true,
          "data": [
            { "itemOrderID": 1, "merchant": "m-1", "merchantSku": "SKU-ONE", "hbSku": "HBV0000000001", "barcode": "B-1", "productStatus": "", "productName": "Ürün",
              "variantGroupId": "G-1", "categoryId": 1, "taskDetails": [], "validationResults": [{ "attributeName": "Renk", "message": "Renk değeri geçersiz" }],
              "rejectReasonsMessages": null, "importStatus": "FAILED", "importMessages": [{ "severity": "ERROR", "message": "Barkod başka bir üründe kayıtlı" }],
              "matchedHbProductInfo": null, "videoStatus": null },
            { "itemOrderID": 2, "merchant": "m-1", "merchantSku": "SKU-TWO", "hbSku": "HBV0000000002", "barcode": "B-2", "productStatus": "İncelenecek", "productName": "Ürün",
              "variantGroupId": "G-1", "categoryId": 1, "taskDetails": [], "validationResults": [], "rejectReasonsMessages": null, "importStatus": "SUCCESS",
              "importMessages": [], "matchedHbProductInfo": null, "videoStatus": null }
          ] }
        """);

        var mapped = HepsiburadaJsonMapper.ProductImportStatus(live.RootElement, "trace-live-shape");
        Assert.Equal("COMPLETED", mapped.Status);
        Assert.Equal(["SKU-ONE", "SKU-TWO"], mapped.Lines.Select(line => line.ExternalKey));
        Assert.Equal(("IMPORT_FAILED", false, false), (mapped.Lines[0].Status, mapped.Lines[0].Succeeded, mapped.Lines[0].Retryable));
        Assert.Equal("Barkod başka bir üründe kayıtlı", mapped.Lines[0].ErrorCode);
        Assert.True(mapped.Lines[1].Succeeded);

        var shape = HepsiburadaJsonMapper.ProductImportStatusShape(live.RootElement);
        Assert.StartsWith("alanlar: success,code,version,message,totalElements,totalPages,number,numberOfElements,first,last,data; satır: 2; ", shape, StringComparison.Ordinal);
        Assert.EndsWith("satır alanları: itemOrderID,merchant,merchantSku,hbSku,barcode,productStatus(boş),productName,variantGroupId,categoryId,taskDetails,validationResults,rejectReasonsMessages(boş),importStatus,importMessages,matchedHbProductInfo(boş),videoStatus(boş)", shape, StringComparison.Ordinal);

        // The same page with a line that has neither a product status nor a known importStatus is still unknown, never guessed.
        using var unknown = JsonDocument.Parse(live.RootElement.GetRawText().Replace("\"FAILED\"", "\"SUCCESS\"", StringComparison.Ordinal));
        Assert.Throws<JsonException>(() => HepsiburadaJsonMapper.ProductImportStatus(unknown.RootElement, "trace-live-shape-unknown"));
    }

    [Fact]
    public void ProductImportStatus_ReadsDoneAndDescribesAnAnswerItCannotRead()
    {
        using var done = JsonDocument.Parse("""{"importStatus":"DONE","data":[{"merchantSku":"SKU-ONE","productStatus":"WAITING"}]}""");
        Assert.Equal("COMPLETED", HepsiburadaJsonMapper.ProductImportStatus(done.RootElement, "trace-done").Status);

        using var unknown = JsonDocument.Parse("""{"success":true,"totalElements":1,"data":[{"merchantSku":"SKU-ONE","productStatus":"Yeni Durum"}]}""");
        Assert.Throws<JsonException>(() => HepsiburadaJsonMapper.ProductImportStatus(unknown.RootElement, "trace-unknown"));
        var shape = HepsiburadaJsonMapper.ProductImportStatusShape(unknown.RootElement);
        Assert.Contains("alanlar: success,totalElements,data", shape, StringComparison.Ordinal);
        Assert.Contains("satır: 1", shape, StringComparison.Ordinal);
        Assert.Contains("ürün=Yeni Durum", shape, StringComparison.Ordinal);
        Assert.Contains("satır alanları: merchantSku,productStatus", shape, StringComparison.Ordinal);

        using var bare = JsonDocument.Parse("""{"data":[{"itemOrderID":1,"merchantSku":null,"sku":"SKU-ONE"}]}""");
        Assert.Contains("satır alanları: itemOrderID,merchantSku(boş),sku", HepsiburadaJsonMapper.ProductImportStatusShape(bare.RootElement), StringComparison.Ordinal);
    }

    [Fact]
    public void ProductImportPayload_RequiresExactMerchantAndSafePriceStockAndImageValues()
    {
        const string valid = """[{"categoryId":11,"merchant":"merchant-17","attributes":{"merchantSku":"SKU-ONE","VaryantGroupID":"MODEL-1","Barcode":"4006381333931","UrunAdi":"Nike Shoe","UrunAciklamasi":"Shoe description","Marka":"Nike","tax_vat_rate":"20","price":"14,50","stock":"2","Image1":"https://cdn.example.com/item.jpg"}}]""";
        Assert.True(HepsiburadaHttpClient.ValidProductImportPayload(valid, "merchant-17"));
        Assert.False(HepsiburadaHttpClient.ValidProductImportPayload(valid.Replace("merchant-17", "other-merchant", StringComparison.Ordinal), "merchant-17"));
        Assert.False(HepsiburadaHttpClient.ValidProductImportPayload(valid.Replace("14,50", "0", StringComparison.Ordinal), "merchant-17"));
        Assert.False(HepsiburadaHttpClient.ValidProductImportPayload(valid.Replace("14,50", "14.50", StringComparison.Ordinal), "merchant-17"));
        Assert.False(HepsiburadaHttpClient.ValidProductImportPayload(valid.Replace("\"categoryId\":11", "\"categoryId\":\"11\"", StringComparison.Ordinal), "merchant-17"));
        Assert.False(HepsiburadaHttpClient.ValidProductImportPayload(valid.Replace("\"Image1\":\"https://cdn.example.com/item.jpg\"", "\"Image1\":[\"https://cdn.example.com/item.jpg\"]", StringComparison.Ordinal), "merchant-17"));
        Assert.False(HepsiburadaHttpClient.ValidProductImportPayload(valid.Replace("\"Nike Shoe\"", "\"Shoe by Nike\"", StringComparison.Ordinal), "merchant-17"));
        // The seller's own barcode is accepted like an EAN-13 (the composer's rule); one with a space is not.
        Assert.True(HepsiburadaHttpClient.ValidProductImportPayload(valid.Replace("4006381333931", "MZ059YNC-15", StringComparison.Ordinal), "merchant-17"));
        Assert.False(HepsiburadaHttpClient.ValidProductImportPayload(valid.Replace("4006381333931", "MZ059 YNC", StringComparison.Ordinal), "merchant-17"));
        Assert.False(HepsiburadaHttpClient.ValidProductImportPayload(valid.Replace("https://cdn.example.com/item.jpg", "http://cdn.example.com/item.jpg", StringComparison.Ordinal), "merchant-17"));
    }

    [Theory]
    [InlineData("plain sku", "PLAIN-SKU")]
    [InlineData("  abc  123 ", "ABC-123")]
    [InlineData("", null)]
    public void MerchantSku_IsUppercaseAndWhitespaceFree(string input, string? expected) =>
        Assert.Equal(expected, HepsiburadaProductPublicationComposer.NormalizeMerchantSku(input));

    // Hepsiburada keeps the seller's own barcode, such as one built from the model code, as well as an EAN-13.
    [Theory]
    [InlineData("RYP004-01", true)]
    [InlineData("4006381333931", true)]
    [InlineData("MZDT002ECD06", true)]
    [InlineData("KZK 001", false)]
    [InlineData("", false)]
    [InlineData("A12345678901234567890123456789012345678901", false)]
    public void Barcode_TakesTheSellersOwnCode(string value, bool expected) =>
        Assert.Equal(expected, HepsiburadaProductPublicationComposer.IsValidBarcode(value));

    [Theory]
    [InlineData("12345", "12345")]
    [InlineData("renk_variant_property", "renk_variant_property")]
    [InlineData("color-size", "color-size")]
    [InlineData("", null)]
    [InlineData("bad/id", null)]
    public void AttributeImportKey_UsesTheRemoteAttributeIdentifier(string attributeId, string? expected) =>
        Assert.Equal(expected, HepsiburadaProductPublicationComposer.AttributeImportKey(attributeId));

    [Fact]
    public void ReferenceMapper_MapsActiveCategoryTreeAndCategoryAttributes()
    {
        using var categories = JsonDocument.Parse("""
        {
          "totalElements": 2,
          "totalPages": 1,
          "number": 0,
          "data": [
            { "categoryId": 10, "name": "Elektronik", "parentCategoryId": null, "paths": "Elektronik", "leaf": false, "status": "ACTIVE", "available": true },
            { "categoryId": 11, "name": "Telefonlar", "parentCategoryId": 10, "paths": "Elektronik > Telefonlar", "leaf": true, "status": "ACTIVE", "available": true }
          ]
        }
        """);
        using var attributes = JsonDocument.Parse("""
        {
          "data": [
            { "id": "color", "name": "Renk", "mandatory": true, "type": "enum", "multiValue": false },
            { "id": "material", "name": "Malzeme", "mandatory": false, "type": "string", "multiValue": true },
            { "id": "00000MU", "name": "Paket Görseli (ön)", "mandatory": true, "type": "image", "multiValue": false },
            { "id": "untyped", "name": "Tipsiz", "mandatory": false, "multiValue": false }
          ]
        }
        """);

        var categoryPage = HepsiburadaJsonMapper.References("CATEGORIES", categories.RootElement, null, 0, 1000);
        var attributePage = HepsiburadaJsonMapper.References("CATEGORY_ATTRIBUTES", attributes.RootElement, "11", 0, 1000);

        Assert.Equal(2, categoryPage.TotalCount);
        Assert.False(categoryPage.HasMore);
        Assert.Null(categoryPage.Items[1].ParentExternalId);
        Assert.Equal("Elektronik > Telefonlar", categoryPage.Items[1].Path);
        Assert.Equal(1, categoryPage.Items[1].Depth);
        Assert.True(categoryPage.Items[1].IsLeaf);
        Assert.True(categoryPage.Items[1].IsActive);
        Assert.True(attributePage.Items[0].IsRequired);
        Assert.False(attributePage.Items[0].AllowsCustomValue);
        Assert.False(attributePage.Items[0].AllowsMultipleValues);
        Assert.True(attributePage.Items[1].AllowsCustomValue);
        Assert.True(attributePage.Items[1].AllowsMultipleValues);
        Assert.True(attributePage.Items[2].AllowsCustomValue);
        Assert.False(attributePage.Items[3].AllowsCustomValue);
    }

    [Fact]
    public void ReferenceMapper_BuildsCategoryPathFromPathSegments()
    {
        using var categories = JsonDocument.Parse("""
        {
          "data": [
            { "categoryId": 101, "name": "Bluz", "paths": ["Kadın", "Giyim", "Bluz"], "leaf": true, "status": "ACTIVE", "available": true },
            { "categoryId": 202, "name": "Bluz", "paths": [{ "name": "Kadın" }, { "name": "Büyük Beden" }, { "name": "Bluz" }], "leaf": true, "status": "ACTIVE", "available": true }
          ]
        }
        """);

        var page = HepsiburadaJsonMapper.References("CATEGORIES", categories.RootElement, null, 0, 1000);

        Assert.Equal("Kadın > Giyim > Bluz", page.Items[0].Path);
        Assert.Equal("Kadın > Büyük Beden > Bluz", page.Items[1].Path);
        Assert.NotEqual(page.Items[0].Path, page.Items[1].Path);
    }

    [Fact]
    public void ReferenceMapper_BuildsCategoryPathFromNestedParentsAndAppendsMissingLeaf()
    {
        using var categories = JsonDocument.Parse("""
        {
          "data": [
            { "categoryId": 303, "name": "Bluz", "parentCategory": { "categoryId": 20, "name": "Giyim", "parentCategory": { "categoryId": 10, "name": "Kadın" } }, "leaf": true, "status": "ACTIVE", "available": true },
            { "categoryId": 404, "name": "Bluz", "paths": "Kadın > Büyük Beden", "leaf": true, "status": "ACTIVE", "available": true }
          ]
        }
        """);

        var page = HepsiburadaJsonMapper.References("CATEGORIES", categories.RootElement, null, 0, 1000);

        Assert.Equal("Kadın > Giyim > Bluz", page.Items[0].Path);
        Assert.Equal("Kadın > Büyük Beden > Bluz", page.Items[1].Path);
    }

    [Fact]
    public void ProductPublication_SelectsAnExactAliasAndRejectsAmbiguousOutboundValues()
    {
        Assert.Equal("Erkek", HepsiburadaProductPublicationComposer.SelectOutboundEnumValue("Erkek", ["Kadın", "Erkek"]));
        Assert.Equal("Kadın", HepsiburadaProductPublicationComposer.SelectOutboundEnumValue("Kadın / Kız", ["Kadın"]));
        Assert.Null(HepsiburadaProductPublicationComposer.SelectOutboundEnumValue("Kadın / Kız", ["Kadın", "Kız Çocuk"]));
        Assert.Null(HepsiburadaProductPublicationComposer.SelectOutboundEnumValue("Erkek", ["Erkek", "Erkek"]));
    }

    [Fact]
    public void ReferenceMapper_UsesEnumValueIdentityAndPaginatesByPageNumber()
    {
        using var json = JsonDocument.Parse("""
        {
          "totalElements": 1201,
          "totalPages": 2,
          "data": { "content": [
            { "id": "blue-id", "value": "Mavi" },
            { "id": "red-id", "value": "Kırmızı" }
          ] }
        }
        """);

        var page = HepsiburadaJsonMapper.References("ATTRIBUTE_VALUES", json.RootElement, "11/color", 0, 1000);

        Assert.Equal("blue-id", page.Items[0].ExternalId);
        Assert.Equal("Mavi", page.Items[0].Name);
        Assert.Equal("11/color", page.Items[0].ParentExternalId);
        Assert.Equal("1", page.NextCursor);
        Assert.True(page.HasMore);
        Assert.Equal(1201, page.TotalCount);
    }

    [Fact]
    public void ReferenceMapper_MapsDocumentedEnumValuesFromNamedAndSingleItemData()
    {
        using var listJson = JsonDocument.Parse("""
        {
          "success": true,
          "code": 0,
          "totalElements": 1,
          "totalPages": 1,
          "data": { "enumValues": [ { "value": "Kadın" } ] }
        }
        """);
        using var singleJson = JsonDocument.Parse("""
        {
          "success": true,
          "data": { "id": "male", "value": "Erkek" }
        }
        """);

        var listPage = HepsiburadaJsonMapper.References("ATTRIBUTE_VALUES", listJson.RootElement, "12087195/cinsiyet", 0, 1000);
        var singlePage = HepsiburadaJsonMapper.References("ATTRIBUTE_VALUES", singleJson.RootElement, "12087195/cinsiyet", 0, 1000);

        Assert.Equal("Kadın", Assert.Single(listPage.Items).ExternalId);
        Assert.Equal("Kadın", listPage.Items[0].Name);
        Assert.Equal("male", Assert.Single(singlePage.Items).ExternalId);
        Assert.Equal("Erkek", singlePage.Items[0].Name);
    }

    [Fact]
    public void ReferenceSync_DeduplicatesRepeatedEnumOptionsButRejectsConflictingRows()
    {
        var option = new RemoteReferenceItem("ATTRIBUTE_VALUES", "Kadın", "12087195/cinsiyet", "Kadın", "Kadın", 0, true, true, "{\"value\":\"Kadın\"}");
        var duplicate = option with { RawJson = "{\"value\":\"Kadın\",\"source\":\"duplicate\"}" };
        var success = ReferenceSyncService.TryDeduplicateRepeatedEnumValues([option, duplicate], out var unique);
        Assert.True(success);
        Assert.Same(option, Assert.Single(unique));

        var conflicting = option with { Name = "Kadın (farklı)" };
        var rejected = ReferenceSyncService.TryDeduplicateRepeatedEnumValues([option, conflicting], out var none);
        Assert.False(rejected);
        Assert.Empty(none);
    }

    [Fact]
    public void ReferenceMapper_RecognizesHepsiburadaReferenceApiErrors()
    {
        using var errorJson = JsonDocument.Parse("""
        {
          "success": false,
          "code": 2001,
          "message": "Property is not enum",
          "data": null
        }
        """);
        using var successJson = JsonDocument.Parse("""
        {
          "success": true,
          "code": 0,
          "data": []
        }
        """);

        Assert.Equal(2001, HepsiburadaJsonMapper.ReferenceApiErrorCode(errorJson.RootElement));
        Assert.Null(HepsiburadaJsonMapper.ReferenceApiErrorCode(successJson.RootElement));
    }

    [Fact]
    public void ReferenceMapper_ReportsOnlyFieldNamesAndKindsForMalformedValues()
    {
        using var json = JsonDocument.Parse("""
        {
          "success": true,
          "data": { "values": [ { "id": "private-id", "label": "Kadın" } ] }
        }
        """);

        var error = Assert.Throws<JsonException>(() => HepsiburadaJsonMapper.References("ATTRIBUTE_VALUES", json.RootElement, "11/gender", 0, 1000));

        Assert.Contains("id:string", error.Message, StringComparison.Ordinal);
        Assert.Contains("label:string", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("private-id", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Kadın", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OrderMapper_UsesOrderNumberAndDoesNotInventPackageTimestamp()
    {
        using var json = JsonDocument.Parse("""
        {
          "orderNumber": "HB-2026-17",
          "orderDate": "2026-09-28T12:15:00Z",
          "totalPrice": 120.0,
          "items": [{
            "id": "line-1",
            "merchantSku": "merchant-17",
            "barcode": "8690000000170",
            "name": "Test product",
            "quantity": 2,
            "price": 60.0,
            "vatRate": 20,
            "status": "Open"
          }],
          "packages": [{ "packageNumber": "pkg-1", "status": "Shipped", "items": [{ "orderLineId": "line-1", "quantity": 2 }] }]
        }
        """);

        var order = HepsiburadaJsonMapper.Order(json.RootElement, "HB-2026-17");

        Assert.Equal("HB-2026-17", order.ExternalOrderId);
        Assert.Equal(order.OrderedAt, order.LastModifiedAt);
        Assert.Equal("merchant-17", order.Lines.Single().Sku);
        Assert.Equal("pkg-1", order.Packages.Single().ExternalPackageId);
        Assert.Equal(order.OrderedAt, order.Packages.Single().OccurredAt);
        Assert.Equal(2m, order.Packages.Single().Allocations.Single().AllocatedQuantity);
        Assert.Equal("Open", order.LifecycleStatus);
    }

    // ADAPTOR-TY-HB-6: a payment or order status Hepsiburada did not send is unknown, not "Received" / "NOT_CANCELLED".
    [Fact]
    public void OrderWithoutPaymentOrStatus_KeepsThemUnknown()
    {
        using var json = JsonDocument.Parse("""
        {
          "orderNumber": "HB-2026-24",
          "orderDate": "2026-09-28T12:15:00Z",
          "items": [ { "id": "line-24", "merchantSku": "SKU-24", "quantity": 1, "price": 10.0 } ]
        }
        """);
        using var sent = JsonDocument.Parse("""
        {
          "orderNumber": "HB-2026-25",
          "orderDate": "2026-09-28T12:15:00Z",
          "status": "Cancelled",
          "paymentStatus": "Paid",
          "items": [ { "id": "line-25", "merchantSku": "SKU-25", "quantity": 1, "price": 10.0, "status": "Cancelled" } ]
        }
        """);

        var unknown = HepsiburadaJsonMapper.Order(json.RootElement, "HB-2026-24");
        var known = HepsiburadaJsonMapper.Order(sent.RootElement, "HB-2026-25");

        Assert.Null(unknown.LifecycleStatus);
        Assert.Equal("UNKNOWN", unknown.PaymentStatus);
        Assert.Equal("UNKNOWN", unknown.CancellationStatus);
        Assert.Equal("UNKNOWN", unknown.RefundStatus);
        Assert.Equal("Paid", known.PaymentStatus);
        Assert.Equal("CANCELLED", known.CancellationStatus);
    }

    [Fact]
    public void OrderMapper_TakesTheLinesProductBarcodeNotThePackagesCargoBarcode()
    {
        using var json = JsonDocument.Parse("""
        {
          "orderNumber": "HB-2026-23",
          "orderDate": "2026-09-28T12:15:00Z",
          "items": [
            { "id": "line-23a", "merchantSku": "SKU-05", "barcode": "62755312362914", "productBarcode": "00SKU05", "quantity": 1, "price": 10.0, "status": "Open" },
            { "id": "line-23b", "merchantSku": "SKU-20", "barcode": "62755312362914", "productBarcode": "00SKU20", "quantity": 1, "price": 10.0, "status": "Open" },
            { "id": "line-23c", "merchantSku": "SKU-30", "barcode": "8690000000300", "productBarcode": "", "quantity": 1, "price": 10.0, "status": "Open" }
          ]
        }
        """);

        var order = HepsiburadaJsonMapper.Order(json.RootElement, "HB-2026-23");

        Assert.Equal(new string?[] { "00SKU05", "00SKU20", "8690000000300" }, order.Lines.Select(line => line.Barcode));
    }

    [Fact]
    public void OrderMapperReadsDueDateAndInvoiceStateFromDetailLineItems()
    {
        using var json = JsonDocument.Parse("""
        {
          "orderNumber": "HB-DETAIL-21",
          "orderDate": "2026-09-28T12:15:00Z",
          "status": "ClaimCreated",
          "items": [{
            "id": "line-21",
            "merchantSku": "merchant-21",
            "name": "Detail product",
            "quantity": 1,
            "price": 120.0,
            "status": "ClaimCreated",
            "dueDate": "2026-10-02T12:00:00Z",
            "hasInvoice": false,
            "imageUrl": "https://productimages.hepsiburada.net/test/hb-21.jpg"
          }]
        }
        """);

        var order = HepsiburadaJsonMapper.Order(json.RootElement, "HB-DETAIL-21");

        Assert.Equal(new DateTimeOffset(2026, 10, 2, 12, 0, 0, TimeSpan.Zero), order.ShipmentDueAt);
        Assert.Null(order.LifecycleStatus);
        Assert.Empty(order.Packages);
        using var customer = JsonDocument.Parse(order.CustomerSnapshotJson);
        Assert.Equal("NOT_INVOICED", customer.RootElement.GetProperty("marketplaceInvoiceStatus").GetString());
        using var line = JsonDocument.Parse(Assert.Single(order.Lines).SourceSnapshotJson);
        Assert.Equal("https://productimages.hepsiburada.net/test/hb-21.jpg", line.RootElement.GetProperty("imageUrl").GetString());
    }

    [Fact]
    public void OrderMapperCarriesChangedInvoiceLinkAndNumberFromPackageReadback()
    {
        using var json = JsonDocument.Parse("""
        {
          "orderNumber": "HB-INVOICE-CHANGE",
          "orderDate": "2026-09-28T12:15:00Z",
          "packages": [{
            "packageNumber": "PKG-CHANGE",
            "status": "Delivered",
            "hasInvoice": true,
            "invoiceNumber": "HB-NEW-42",
            "invoiceLink": "https://documents.example.test/hb-new-42.pdf",
            "items": [{ "orderLineId": "line-1", "quantity": 1 }]
          }],
          "items": [{ "id": "line-1", "merchantSku": "sku-1", "quantity": 1, "price": 20 }]
        }
        """);

        var invoice = Assert.Single(HepsiburadaJsonMapper.Order(json.RootElement, "HB-INVOICE-CHANGE").Packages).Invoice;

        Assert.NotNull(invoice);
        Assert.Equal("INVOICED", invoice.RawStatus);
        Assert.Equal("HB-NEW-42", invoice.InvoiceNumber);
        Assert.Equal("https://documents.example.test/hb-new-42.pdf", invoice.InvoiceUrl);
    }

    [Fact]
    public void OrderMapperDetectsRemovedHepsiburadaInvoiceFromPackageReadback()
    {
        using var json = JsonDocument.Parse("""
        {
          "orderNumber": "HB-INVOICE-REMOVED",
          "orderDate": "2026-09-28T12:15:00Z",
          "packages": [{
            "packageNumber": "PKG-REMOVED",
            "status": "Delivered",
            "invoiceStatus": "NOT_UPLOADED",
            "items": [{ "orderLineId": "line-1", "quantity": 1 }]
          }],
          "items": [{ "id": "line-1", "merchantSku": "sku-1", "quantity": 1, "price": 20 }]
        }
        """);

        var invoice = Assert.Single(HepsiburadaJsonMapper.Order(json.RootElement, "HB-INVOICE-REMOVED").Packages).Invoice;

        Assert.NotNull(invoice);
        Assert.Equal("NOT_INVOICED", invoice.RawStatus);
        Assert.Null(invoice.InvoiceNumber);
        Assert.Null(invoice.InvoiceUrl);
    }

    [Fact]
    public void OrderMapperUsesConsistentLineItemLifecycleStatusWhenOrderStatusIsAbsent()
    {
        using var json = JsonDocument.Parse("""
        {
          "orderNumber": "HB-DETAIL-22",
          "orderDate": "2026-09-28T12:15:00Z",
          "items": [
            { "id": "line-22-a", "merchantSku": "sku-22-a", "quantity": 1, "price": 20, "status": "Delivered" },
            { "id": "line-22-b", "merchantSku": "sku-22-b", "quantity": 1, "price": 30, "status": "Delivered" }
          ]
        }
        """);

        var order = HepsiburadaJsonMapper.Order(json.RootElement, "HB-DETAIL-22");

        Assert.Equal("Delivered", order.LifecycleStatus);
    }

    [Fact]
    public void OrderMapperPreservesTopLevelCustomerNameWhenCustomerObjectIsPresent()
    {
        using var json = JsonDocument.Parse("""
        {
          "orderNumber": "HB-DETAIL-CUSTOMER",
          "orderDate": "2026-09-28T12:15:00Z",
          "customerName": "Aylin Örnek",
          "customer": { "customerId": "customer-17" },
          "invoice": { "address": { "companyName": "Aylin Örnek", "billingCity": "İstanbul", "taxNumber": "1234567890" } },
          "items": [{ "id": "line-customer", "merchantSku": "sku-customer", "quantity": 1, "price": 20 }]
        }
        """);

        var order = HepsiburadaJsonMapper.Order(json.RootElement, "HB-DETAIL-CUSTOMER");
        using var customer = JsonDocument.Parse(order.CustomerSnapshotJson);
        using var invoiceAddress = JsonDocument.Parse(order.InvoiceAddressSnapshotJson);

        Assert.Equal("Aylin Örnek", customer.RootElement.GetProperty("name").GetString());
        Assert.Equal("customer-17", customer.RootElement.GetProperty("customerId").GetString());
        Assert.Equal("İstanbul", invoiceAddress.RootElement.GetProperty("billingCity").GetString());
    }

    [Fact]
    public void OrderMapperMergesInvoiceEnvelopeIdentityFieldsWithNestedAddress()
    {
        using var json = JsonDocument.Parse("""
        {
          "orderNumber": "HB-INVOICE-ENVELOPE",
          "orderDate": "2026-09-28T12:15:00Z",
          "invoice": {
            "identityNo": "10987654321",
            "isCorporate": false,
            "address": { "city": "İstanbul", "district": "Şişli", "fullAddress": "Test adres" }
          },
          "items": [{ "id": "line-invoice-envelope", "merchantSku": "sku-invoice-envelope", "quantity": 1, "price": 20 }]
        }
        """);

        var order = HepsiburadaJsonMapper.Order(json.RootElement, "HB-INVOICE-ENVELOPE");
        using var invoiceAddress = JsonDocument.Parse(order.InvoiceAddressSnapshotJson);

        Assert.Equal("10987654321", invoiceAddress.RootElement.GetProperty("identityNo").GetString());
        Assert.False(invoiceAddress.RootElement.GetProperty("isCorporate").GetBoolean());
        Assert.Equal("İstanbul", invoiceAddress.RootElement.GetProperty("city").GetString());
        Assert.Equal("Test adres", invoiceAddress.RootElement.GetProperty("fullAddress").GetString());
    }

    [Fact]
    public void PackageOrderMapperMergesInvoiceEnvelopeIdentityFieldsWithNestedAddress()
    {
        using var json = JsonDocument.Parse("""
        {
          "orderNumber": "HB-PACKAGE-INVOICE-ENVELOPE",
          "packageNumber": "5000031600",
          "status": "Delivered",
          "orderDate": "2026-09-28T12:15:00Z",
          "invoice": {
            "identityNo": "10987654321",
            "address": { "city": "İstanbul", "district": "Şişli" }
          },
          "lineItems": [{ "lineItemId": "line-package-envelope", "merchantSku": "sku-package-envelope", "quantity": 1, "price": 20 }]
        }
        """);

        var result = HepsiburadaJsonMapper.OrderPackage(json.RootElement);
        using var invoiceAddress = JsonDocument.Parse(result.OrderSnapshot!.InvoiceAddressSnapshotJson);

        Assert.Equal("10987654321", invoiceAddress.RootElement.GetProperty("identityNo").GetString());
        Assert.Equal("İstanbul", invoiceAddress.RootElement.GetProperty("city").GetString());
    }

    [Fact]
    public void PackageOrderMapperKeepsFlatInvoiceFieldsWhenAddressIsAString()
    {
        using var json = JsonDocument.Parse("""
        {
          "orderNumber": "HB-PACKAGE-FLAT-INVOICE",
          "packageNumber": "5000031601",
          "status": "Delivered",
          "orderDate": "2026-09-28T12:15:00Z",
          "invoice": {
            "turkishIdentityNumber": "10987654321",
            "isCorporate": false,
            "address": "Örnek Cadde No:1",
            "city": "Konya",
            "town": "Selçuklu",
            "name": "Ayşe Örnek"
          },
          "lineItems": [{ "lineItemId": "line-flat-invoice", "merchantSku": "sku-flat-invoice", "quantity": 1, "price": 20 }]
        }
        """);

        var result = HepsiburadaJsonMapper.OrderPackage(json.RootElement);
        using var invoiceAddress = JsonDocument.Parse(result.OrderSnapshot!.InvoiceAddressSnapshotJson);

        Assert.Equal(JsonValueKind.Object, invoiceAddress.RootElement.ValueKind);
        Assert.Equal("Örnek Cadde No:1", invoiceAddress.RootElement.GetProperty("address").GetString());
        Assert.Equal("Konya", invoiceAddress.RootElement.GetProperty("city").GetString());
        Assert.Equal("Selçuklu", invoiceAddress.RootElement.GetProperty("town").GetString());
        Assert.Equal("10987654321", invoiceAddress.RootElement.GetProperty("turkishIdentityNumber").GetString());
    }

    [Fact]
    public void OrderMapperKeepsOrderLifecycleSeparateFromClaimCreatedLineStatus()
    {
        using var json = JsonDocument.Parse("""
        {
          "orderNumber": "HB-DETAIL-24",
          "orderDate": "2026-09-28T12:15:00Z",
          "status": "Open",
          "items": [
            { "id": "line-24-a", "merchantSku": "sku-24-a", "quantity": 1, "price": 20, "status": "ClaimCreated" }
          ]
        }
        """);

        var order = HepsiburadaJsonMapper.Order(json.RootElement, "HB-DETAIL-24");

        Assert.Equal("Open", order.LifecycleStatus);
        Assert.Equal(ShipmentPackageStatus.New, HepsiburadaOrderLifecycleStatusPolicy.FromRemote(order.LifecycleStatus));
    }

    [Fact]
    public void OrderMapperDoesNotUseClaimCreatedAsLifecycleWhenOrderAndLineStatusesAreClaims()
    {
        using var json = JsonDocument.Parse("""
        {
          "orderNumber": "HB-DETAIL-26",
          "orderDate": "2026-09-28T12:15:00Z",
          "status": "ClaimCreated",
          "items": [
            { "id": "line-26-a", "merchantSku": "sku-26-a", "quantity": 1, "price": 20, "status": "ClaimCreated" }
          ]
        }
        """);

        var order = HepsiburadaJsonMapper.Order(json.RootElement, "HB-DETAIL-26");

        Assert.Null(order.LifecycleStatus);
    }

    [Fact]
    public void OrderLifecycleDoesNotTurnAClaimLineIntoAnUndeliveredOrder()
    {
        var status = HepsiburadaOrderLifecycleStatusPolicy.Reconcile("NEW", "Open", ["ClaimCreated"]);

        Assert.Equal(ShipmentPackageStatus.New, status);
    }

    [Fact]
    public void OrderLifecycleRepairsOldClaimAsHoldProjectionWhenDetailStillSaysOpen()
    {
        var status = HepsiburadaOrderLifecycleStatusPolicy.Reconcile("ON_HOLD", "Open", ["ClaimCreated"]);

        Assert.Equal(ShipmentPackageStatus.New, status);
    }

    [Fact]
    public void OrderLifecycleReconcileDoesNotRegressDeliveredOrderForOldClaimLine()
    {
        var status = HepsiburadaOrderLifecycleStatusPolicy.Reconcile("DELIVERED", "Open", ["ClaimCreated"]);

        Assert.Null(status);
    }

    [Fact]
    // Item 6: an undelivered Hepsiburada order is Teslim Edilemedi like every other marketplace's, not Askıda, so the
    // sale-invoice gate stops it.
    public void HepsiburadaUndeliveredPackagesMakeAnUndeliveredOrderAsElsewhere()
    {
        Assert.Equal(ShipmentPackageStatus.Undelivered, ShipmentPackageStatusPolicy.FromRemote("Undelivered"));
        Assert.Equal(ShipmentPackageStatus.Undelivered,
            HepsiburadaOrderLifecycleStatusPolicy.AggregatePackages([ShipmentPackageStatus.Shipped, ShipmentPackageStatus.Undelivered]));
        Assert.Equal(ShipmentPackageStatusPolicy.Aggregate([ShipmentPackageStatus.Delivered, ShipmentPackageStatus.Undelivered]),
            HepsiburadaOrderLifecycleStatusPolicy.AggregatePackages([ShipmentPackageStatus.Delivered, ShipmentPackageStatus.Undelivered]));
        Assert.Equal(ShipmentPackageStatus.Delivered,
            HepsiburadaOrderLifecycleStatusPolicy.AggregatePackages([ShipmentPackageStatus.Delivered]));
        Assert.Equal(ShipmentPackageStatus.ManualReview,
            HepsiburadaOrderLifecycleStatusPolicy.AggregatePackages([ShipmentPackageStatus.ManualReview, ShipmentPackageStatus.Undelivered]));

        var lifecycle = HepsiburadaOrderLifecycleStatusPolicy.FromRemote("Undelivered");
        Assert.Equal(ShipmentPackageStatus.Undelivered, lifecycle);
        Assert.Equal(ShipmentPackageStatus.Undelivered, HepsiburadaOrderLifecycleStatusPolicy.Reconcile("SHIPPED", "Undelivered"));
        Assert.True(DashboardMetricPolicy.IsSaleInvoiceBlockedPackage(lifecycle!.Value));
        Assert.True(DashboardMetricPolicy.IsSaleInvoiceBlockedOrder("UNDELIVERED"));
        Assert.False(DashboardMetricPolicy.IsSaleInvoiceBlockedOrder("ON_HOLD"));
    }

    // Item 6: without a package an unknown lifecycle status is reviewed, never a new order; a read of a known order
    // that carries no status keeps the order's status; a known status replaces the review.
    [Fact]
    public void AnUnknownLifecycleStatusWithoutAPackageIsReviewedNotNew()
    {
        Assert.Equal("MANUAL_REVIEW", HepsiburadaOrderLifecycleStatusPolicy.UnknownUnpackagedStatus("NEW", isNewOrder: true, isFresh: true, "FutureProviderStatus"));
        Assert.Equal("MANUAL_REVIEW", HepsiburadaOrderLifecycleStatusPolicy.UnknownUnpackagedStatus("NEW", isNewOrder: true, isFresh: true, null));
        Assert.Equal("MANUAL_REVIEW", HepsiburadaOrderLifecycleStatusPolicy.UnknownUnpackagedStatus("NEW", isNewOrder: false, isFresh: true, "FutureProviderStatus"));
        Assert.Equal("SHIPPED", HepsiburadaOrderLifecycleStatusPolicy.UnknownUnpackagedStatus("SHIPPED", isNewOrder: false, isFresh: true, null));
        Assert.Equal("SHIPPED", HepsiburadaOrderLifecycleStatusPolicy.UnknownUnpackagedStatus("SHIPPED", isNewOrder: false, isFresh: false, "FutureProviderStatus"));
        Assert.Null(HepsiburadaOrderLifecycleStatusPolicy.UnknownUnpackagedStatus("NEW", isNewOrder: true, isFresh: true, "Open"));

        Assert.Null(HepsiburadaOrderLifecycleStatusPolicy.UnpackagedBaseline("MANUAL_REVIEW"));
        Assert.Equal(ShipmentPackageStatus.Shipped, HepsiburadaOrderLifecycleStatusPolicy.Reconcile(
            HepsiburadaOrderLifecycleStatusPolicy.UnpackagedBaseline("MANUAL_REVIEW"), "Shipped"));
        Assert.Equal("NEW", HepsiburadaOrderLifecycleStatusPolicy.UnpackagedBaseline("NEW"));
    }

    [Fact]
    public void OrderMapperDoesNotAssumeOpenWhenDetailStatusesAreMissing()
    {
        using var json = JsonDocument.Parse("""
        {
          "orderNumber": "HB-DETAIL-25",
          "orderDate": "2026-09-28T12:15:00Z",
          "items": [
            { "id": "line-25-a", "merchantSku": "sku-25-a", "quantity": 1, "price": 20 }
          ]
        }
        """);

        var order = HepsiburadaJsonMapper.Order(json.RootElement, "HB-DETAIL-25");

        Assert.Null(order.LifecycleStatus);
    }

    [Fact]
    public void OrderMapperIgnoresClaimStatusWhenOtherLinesConfirmOrderDelivery()
    {
        using var json = JsonDocument.Parse("""
        {
          "orderNumber": "HB-DETAIL-23",
          "orderDate": "2026-09-28T12:15:00Z",
          "items": [
            { "id": "line-23-a", "merchantSku": "sku-23-a", "quantity": 1, "price": 20, "status": "Delivered" },
            { "id": "line-23-b", "merchantSku": "sku-23-b", "quantity": 1, "price": 30, "status": "ClaimCreated" }
          ]
        }
        """);

        var order = HepsiburadaJsonMapper.Order(json.RootElement, "HB-DETAIL-23");

        Assert.Equal("Delivered", order.LifecycleStatus);
    }

    [Fact]
    public void PaidOrderListMapperUsesDocumentedLineFieldsWithoutCreatingAPackage()
    {
        using var json = JsonDocument.Parse("""
        {
          "id": "line-19",
          "orderId": "hb-order-19",
          "orderNumber": "HB-2026-19",
          "orderDate": "2026-09-29T09:15:00Z",
          "lastStatusUpdateDate": "2026-09-29T09:16:00Z",
          "dueDate": "2026-10-01T12:00:00Z",
          "status": "Open",
          "sku": "HB-SKU-19",
          "merchantSku": "SELLER-19",
          "name": "Test product",
          "quantity": 2,
          "unitPrice": { "currency": "TRY", "amount": 45.5 },
          "totalPrice": { "currency": "TRY", "amount": 91.0 },
          "vatRate": 20,
          "imageUrl": "https://productimages.hepsiburada.net/test/hb-19.jpg",
          "cargoCompanyModel": { "name": "HepsiJet", "shortName": "HEPSIJET" },
          "hasInvoice": false,
          "customerName": "Ayşe Test",
          "shippingAddress": { "city": "İstanbul", "town": "Kadıköy" },
          "invoice": { "identityNo": "10987654321", "address": { "city": "İstanbul", "town": "Üsküdar" } }
        }
        """);

        var order = HepsiburadaJsonMapper.PaidOrderLine(json.RootElement);

        Assert.Equal("HB-2026-19", order.ExternalOrderId);
        Assert.Equal("TRY", order.Currency);
        Assert.Equal(91m, order.GrossAmount);
        Assert.Equal(91m, order.NetAmount);
        Assert.Equal("line-19", Assert.Single(order.Lines).ExternalLineId);
        Assert.Equal("SELLER-19", order.Lines[0].Sku);
        Assert.Equal(45.5m, order.Lines[0].UnitPrice);
        Assert.Empty(order.Packages);
        Assert.Equal(new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero), order.ShipmentDueAt);
        using var customer = JsonDocument.Parse(order.CustomerSnapshotJson);
        Assert.Equal("Ayşe Test", customer.RootElement.GetProperty("name").GetString());
        Assert.Equal("NOT_INVOICED", customer.RootElement.GetProperty("marketplaceInvoiceStatus").GetString());
        Assert.Equal("HepsiJet", customer.RootElement.GetProperty("marketplaceCargoProviderName").GetString());
        using var invoiceAddress = JsonDocument.Parse(order.InvoiceAddressSnapshotJson);
        Assert.Equal("10987654321", invoiceAddress.RootElement.GetProperty("identityNo").GetString());
        Assert.Equal("Üsküdar", invoiceAddress.RootElement.GetProperty("town").GetString());
        using var source = JsonDocument.Parse(order.Lines[0].SourceSnapshotJson);
        Assert.Equal("https://productimages.hepsiburada.net/test/hb-19.jpg", source.RootElement.GetProperty("imageUrl").GetString());
        Assert.Contains("Kadıköy", order.ShipmentAddressSnapshotJson, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\"imageUrl\":\"https://cdn.example.test/direct.jpg\"")]
    [InlineData("\"productImageUrl\":\"https://cdn.example.test/product.jpg\"")]
    [InlineData("\"images\":[{\"url\":\"https://cdn.example.test/array.jpg\"}]")]
    public void PaidOrderListMapperNormalizesImageUrlAliases(string imageField)
    {
        using var json = JsonDocument.Parse($$"""
        {
          "id": "line-20",
          "orderNumber": "HB-2026-20",
          "orderDate": "2026-09-29T09:15:00Z",
          "merchantSku": "SELLER-20",
          "name": "Test product",
          "quantity": 1,
          "unitPrice": { "currency": "TRY", "amount": 10.0 },
          {{imageField}}
        }
        """);

        var line = Assert.Single(HepsiburadaJsonMapper.PaidOrderLine(json.RootElement).Lines);
        using var snapshot = JsonDocument.Parse(line.SourceSnapshotJson);

        Assert.StartsWith("https://cdn.example.test/", snapshot.RootElement.GetProperty("imageUrl").GetString());
    }

    [Fact]
    public void SparseHepsiburadaRefreshPreservesPreviouslyReadImageAndInvoiceEvidence()
    {
        const string firstRead = """{"imageUrl":"https://cdn.example.test/item.jpg","marketplaceInvoiceStatus":"NOT_INVOICED"}""";
        const string sparseRefresh = """{"name":"Test product","quantity":1}""";

        var merged = ShopifyOrderCsvSnapshotPolicy.MergeRemoteSnapshot(sparseRefresh, firstRead);
        using var snapshot = JsonDocument.Parse(merged);

        Assert.Equal("https://cdn.example.test/item.jpg", snapshot.RootElement.GetProperty("imageUrl").GetString());
        Assert.Equal("NOT_INVOICED", snapshot.RootElement.GetProperty("marketplaceInvoiceStatus").GetString());
        Assert.Equal("Test product", snapshot.RootElement.GetProperty("name").GetString());
    }

    [Fact]
    public void PackageMapper_RequiresExplicitOrderLinkAndPreservesLineAllocations()
    {
        using var json = JsonDocument.Parse("""
        {
          "items": [{
            "orderNumber": "HB-2026-18",
            "packageNumber": "5000031611",
            "status": "Open",
            "orderDate": "2026-09-28T12:15:00Z",
            "cargoCompany": "HepsiJet",
            "barcode": "cargo-18",
            "lineItems": [{ "lineItemId": "line-18", "merchantSku": "SKU-18", "name": "Test product", "quantity": 2, "price": { "currency": "TRY", "amount": 12.5 } }]
          }],
          "totalCount": 1
        }
        """);

        var page = HepsiburadaJsonMapper.PackagePage(json.RootElement);
        var item = HepsiburadaJsonMapper.OrderPackage(page.Items.Single());

        Assert.Equal(1, page.TotalCount);
        Assert.Equal("HB-2026-18", item.ExternalOrderId);
        Assert.Equal("5000031611", item.Package.ExternalPackageId);
        Assert.Equal("HepsiJet", item.Package.CargoProviderExternalId);
        Assert.Null(item.Package.CargoTrackingNumber);
        Assert.Equal("line-18", item.Package.Allocations.Single().ExternalLineId);
        Assert.Equal(2m, item.Package.Allocations.Single().AllocatedQuantity);
        Assert.NotNull(item.OrderSnapshot);
        Assert.Equal("HB-2026-18", item.OrderSnapshot!.ExternalOrderId);
        Assert.Equal("line-18", Assert.Single(item.OrderSnapshot.Lines).ExternalLineId);
        Assert.Equal("5000031611", Assert.Single(item.OrderSnapshot.Packages).ExternalPackageId);
    }

    [Fact]
    public void PackagePageAcceptsPackageSpecificEnvelopeAndExplicitEmptyResponse()
    {
        using var packageList = JsonDocument.Parse("""{"data":{"packages":[{"packageNumber":"PKG-1"}],"totalCount":1}}""");
        using var emptyResponse = JsonDocument.Parse("""{"data":{"totalCount":0}}""");
        using var incompleteResponse = JsonDocument.Parse("""{"data":{"totalCount":1}}""");

        var packages = HepsiburadaJsonMapper.PackagePage(packageList.RootElement);
        var empty = HepsiburadaJsonMapper.PackagePage(emptyResponse.RootElement);

        Assert.Equal(1, packages.TotalCount);
        Assert.Equal("PKG-1", HepsiburadaJsonMapper.PackageIdentity(Assert.Single(packages.Items)));
        Assert.Equal(0, empty.TotalCount);
        Assert.Empty(empty.Items);
        Assert.Throws<JsonException>(() => HepsiburadaJsonMapper.PackagePage(incompleteResponse.RootElement));
    }

    [Fact]
    public void PackageStatusMapperReadsOfficialShipmentFeedsWithoutInventingLineOrTrackingData()
    {
        using var shippedJson = JsonDocument.Parse("""{"orderNumber":"HB-SHIPPED","packageNumber":"PKG-SHIPPED","Barcode":"barcode-shipped","ShippedDate":"2026-09-30T10:00:00Z"}""");
        using var deliveredJson = JsonDocument.Parse("""{"orderNumber":"HB-DELIVERED","packageNumber":"PKG-DELIVERED","Barcode":"barcode-delivered","DeliveredDate":"2026-09-30T11:00:00Z","hasInvoice":true}""");
        using var undeliveredJson = JsonDocument.Parse("""{"orderNumber":"HB-UNDELIVERED","packageNumber":"PKG-UNDELIVERED","Barcode":"barcode-undelivered","UndeliveredDate":"2026-09-30T12:00:00Z"}""");

        var shipped = HepsiburadaJsonMapper.OrderStatusPackage(shippedJson.RootElement, "shipped");
        var delivered = HepsiburadaJsonMapper.OrderStatusPackage(deliveredJson.RootElement, "delivered");
        var undelivered = HepsiburadaJsonMapper.OrderStatusPackage(undeliveredJson.RootElement, "undelivered");

        Assert.Equal("Shipped", shipped.Package.RawStatus);
        Assert.Equal("Delivered", delivered.Package.RawStatus);
        Assert.Equal("Undelivered", undelivered.Package.RawStatus);
        Assert.Empty(shipped.Package.Allocations);
        Assert.True(shipped.Package.IsStatusObservation);
        Assert.Equal("HEPSIBURADA_STATUS_FEED", shipped.Package.CreatedBy);
        Assert.Null(shipped.Package.CargoTrackingNumber);
        Assert.Equal("INVOICED", delivered.Package.Invoice!.RawStatus);
        Assert.Null(undelivered.Package.Invoice);
    }

    [Fact]
    public void PackageTrackingInfoMapperUsesTrackingCodeAndMatchesRequestedPackage()
    {
        using var json = JsonDocument.Parse("""
        {
          "data": [{
            "packageNumber": "5000031611",
            "barcode": "cargo-barcode-18",
            "status": "InTransit",
            "cargoCompany": "HepsiJet",
            "trackingInfoCode": "tracking-18",
            "orderNumber": "HB-2026-18"
          }]
        }
        """);

        var tracking = HepsiburadaJsonMapper.PackageTrackingInfo(json.RootElement, "5000031611");

        Assert.Equal("InTransit", tracking.Status);
        Assert.Equal("HepsiJet", tracking.CargoCompany);
        Assert.Equal("tracking-18", tracking.TrackingInfoCode);
        Assert.Equal("HB-2026-18", tracking.OrderNumber);
        Assert.Equal("cargo-barcode-18", tracking.Barcode);
        Assert.Throws<JsonException>(() => HepsiburadaJsonMapper.PackageTrackingInfo(json.RootElement, "another-package"));
    }

    // Live 4890000001 / 5540000001 (14 Nov 2026): an Open hepsiJET package has its cargo barcode but no tracking number
    // yet. The barcode is kept on its own; the tracking number stays empty until Hepsiburada gives trackingInfoCode.
    [Fact]
    public async Task OpenPackageKeepsItsCargoBarcodeWithoutInventingATrackingNumber()
    {
        using var packageJson = JsonDocument.Parse("""
        {
          "orderNumber": "4890000001",
          "packageNumber": "5540000001",
          "status": "Open",
          "cargoCompany": "hepsiJET",
          "orderDate": "2026-11-14T12:04:00",
          "barcode": "62700000000002",
          "lineItems": [{ "lineItemId": "line-open", "merchantSku": "SELLER-OPEN", "productBarcode": "0000RYP003T13", "name": "Test product", "quantity": 1, "price": 10 }]
        }
        """);
        var mappedPackage = HepsiburadaJsonMapper.OrderPackage(packageJson.RootElement);
        Assert.Equal("62700000000002", mappedPackage.Package.CargoBarcode);
        Assert.Null(mappedPackage.Package.CargoTrackingNumber);

        var handler = new CapturingHttpHandler("""[{"packageNumber":"5540000001","barcode":"62700000000002","status":"Open","cargoCompany":"hepsiJET","orderNumber":"4890000001"}]""");
        var client = CreateReadOnlyHepsiburadaClient(handler);
        var account = new HepsiburadaRequestContext(
            new MarketplaceHub.Domain.PlatformConnection { PlatformCode = "HEPSIBURADA", Environment = "PRODUCTION", DisplayName = "fixture", ExternalStoreId = "merchant-open", Status = "ACTIVE", ApiVersion = "V1.0" },
            new Uri("https://oms.example/"), new Uri("https://listing.example/"), "integrator", "fixture-key")
        { IntegratorName = "ravencia_tests/1.0" };

        var read = await client.ReadPackageTrackingInfoAsync(account, mappedPackage, CancellationToken.None);
        var direct = await client.GetPackageTrackingInfoAsync(account, "5540000001", CancellationToken.None);

        Assert.Equal("62700000000002", read.Package.Package.CargoBarcode);
        Assert.Null(read.Package.Package.CargoTrackingNumber);
        Assert.Equal("62700000000002", direct.Value!.Barcode);
        Assert.Null(direct.Value.TrackingInfoCode);
    }

    // The order detail's lines carry their package's cargo barcode ("barcode") beside the product's ("productBarcode").
    [Fact]
    public void OrderDetailPackageTakesTheCargoBarcodeItsLinesAgreeOn()
    {
        using var json = JsonDocument.Parse("""
        {
          "orderNumber": "HB-BARCODE-1",
          "orderDate": "2026-11-14T12:04:00",
          "items": [
            { "id": "line-a", "merchantSku": "SKU-A", "packageNumber": "pkg-a", "barcode": "62700000000002", "productBarcode": "00SKUA", "quantity": 1, "price": 10.0, "status": "Packaged" },
            { "id": "line-b", "merchantSku": "SKU-B", "packageNumber": "pkg-b", "barcode": "8690000000300", "quantity": 1, "price": 10.0, "status": "Packaged" }
          ],
          "packages": [
            { "packageNumber": "pkg-a", "status": "Open", "items": [{ "orderLineId": "line-a", "quantity": 1 }] },
            { "packageNumber": "pkg-b", "status": "Open", "items": [{ "orderLineId": "line-b", "quantity": 1 }] }
          ]
        }
        """);

        var order = HepsiburadaJsonMapper.Order(json.RootElement, "HB-BARCODE-1");

        Assert.Equal("62700000000002", order.Packages.Single(x => x.ExternalPackageId == "pkg-a").CargoBarcode);
        // No product barcode beside it: "barcode" may be the product's own, so the cargo barcode stays unknown.
        Assert.Null(order.Packages.Single(x => x.ExternalPackageId == "pkg-b").CargoBarcode);
        Assert.All(order.Packages, package => Assert.Null(package.CargoTrackingNumber));
    }

    [Fact]
    public void OlderPackageReadFillsAMissingCargoBarcodeAndNeverTheTrackingNumber()
    {
        var package = new ShipmentPackage { ExternalPackageId = "5540000001", RawStatus = "Open", CargoBarcode = null };
        var remote = new RemotePackage("5540000001", null, "Open", DateTimeOffset.UtcNow, "hepsiJET", null, [], CargoBarcode: " 62700000000002 ");

        Assert.True(PackageIngestionSafety.FillMissingCargoMetadata(package, remote));
        Assert.Equal("62700000000002", package.CargoBarcode);
        Assert.Null(package.CargoTrackingNumber);

        package.CargoBarcode = "kept";
        Assert.False(PackageIngestionSafety.FillMissingCargoMetadata(package, remote));
        Assert.Equal("kept", package.CargoBarcode);
    }

    [Fact]
    public async Task DirectPackageTrackingStatusLookupUsesReadOnlyEndpoint()
    {
        var handler = new CapturingHttpHandler("""[{"packageNumber":"5000031618","status":"Delivered","cargoCompany":"Aras","trackingInfoCode":"tracking-18","orderNumber":"HB-2026-18"}]""");
        var client = CreateReadOnlyHepsiburadaClient(handler);
        var account = new HepsiburadaRequestContext(
            new MarketplaceHub.Domain.PlatformConnection
            {
                PlatformCode = "HEPSIBURADA",
                Environment = "PRODUCTION",
                DisplayName = "fixture",
                ExternalStoreId = "merchant-18",
                Status = "ACTIVE",
                ApiVersion = "V1.0"
            },
            new Uri("https://oms.example/"), new Uri("https://listing.example/"), "integrator", "fixture-key")
        {
            IntegratorName = "ravencia_tests/1.0"
        };

        var result = await client.GetPackageTrackingInfoAsync(account, "5000031618", CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("5000031618", result.Value!.PackageNumber);
        Assert.Equal("Delivered", result.Value.Status);
        Assert.Equal("Aras", result.Value.CargoCompany);
        Assert.Equal("tracking-18", result.Value.TrackingInfoCode);
        Assert.Equal("HB-2026-18", result.Value.OrderNumber);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("GET", request.Method);
        Assert.Equal("https://oms.example/packages/merchantid/merchant-18/packagenumber/5000031618", request.Uri.AbsoluteUri);
        Assert.Equal("Basic", request.AuthorizationScheme);
    }

    [Fact]
    public async Task PackageTrackingReadUsesReadOnlyEndpointAndEnrichesOrderSnapshot()
    {
        using var packageJson = JsonDocument.Parse("""
        {
          "orderNumber": "HB-2026-19",
          "packageNumber": "5000031612",
          "status": "Open",
          "orderDate": "2026-09-28T12:15:00Z",
          "barcode": "cargo-barcode-19",
          "lineItems": [{ "lineItemId": "line-19", "merchantSku": "SELLER-19", "name": "Test product", "quantity": 1 }]
        }
        """);
        var mappedPackage = HepsiburadaJsonMapper.OrderPackage(packageJson.RootElement);
        var handler = new CapturingHttpHandler("""
        [{
          "packageNumber": "5000031612",
          "barcode": "cargo-barcode-19",
          "status": "InTransit",
          "cargoCompany": "HepsiJet",
          "trackingInfoCode": "tracking-19"
        }]
        """);
        var client = CreateReadOnlyHepsiburadaClient(handler);
        var account = new HepsiburadaRequestContext(
            new MarketplaceHub.Domain.PlatformConnection
            {
                PlatformCode = "HEPSIBURADA",
                Environment = "STAGE",
                DisplayName = "fixture",
                ExternalStoreId = "merchant-19",
                Status = "ACTIVE",
                ApiVersion = "V1.0"
            },
            new Uri("https://oms.example/"), new Uri("https://listing.example/"), "integrator", "fixture-key")
        {
            IntegratorName = "ravencia_tests/1.0"
        };

        var result = await client.ReadPackageTrackingInfoAsync(account, mappedPackage, CancellationToken.None);

        Assert.Null(result.Issue);
        Assert.Equal("InTransit", result.Package.Package.RawStatus);
        Assert.Equal("HepsiJet", result.Package.Package.CargoProviderExternalId);
        Assert.Equal("tracking-19", result.Package.Package.CargoTrackingNumber);
        Assert.Equal("tracking-19", Assert.Single(result.Package.OrderSnapshot!.Packages).CargoTrackingNumber);
        Assert.Equal("cargo-barcode-19", result.Package.Package.CargoBarcode);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("GET", request.Method);
        Assert.Equal("https://oms.example/packages/merchantid/merchant-19/packagenumber/5000031612", request.Uri.AbsoluteUri);
        Assert.Equal("Basic", request.AuthorizationScheme);
        // The open package's date is its order date; the move to in transit is dated when it was seen.
        Assert.True(result.Package.Package.OccurredAt > mappedPackage.Package.OccurredAt);
    }

    [Fact]
    public async Task PackageTrackingReadKeepsTheListedDateWhenTheStatusDoesNotMove()
    {
        using var statusJson = JsonDocument.Parse("""{"orderNumber":"HB-2026-23","packageNumber":"5000031623","ShippedDate":"2026-09-30T12:15:00Z"}""");
        var package = HepsiburadaJsonMapper.OrderStatusPackage(statusJson.RootElement, "shipped");
        var handler = new CapturingHttpHandler("""[{"packageNumber":"5000031623","status":"InTransit","cargoCompany":"HepsiJet","trackingInfoCode":"tracking-23"}]""");
        var client = CreateReadOnlyHepsiburadaClient(handler);
        var account = new HepsiburadaRequestContext(
            new MarketplaceHub.Domain.PlatformConnection
            {
                PlatformCode = "HEPSIBURADA",
                Environment = "STAGE",
                DisplayName = "fixture",
                ExternalStoreId = "merchant-23",
                Status = "ACTIVE",
                ApiVersion = "V1.0"
            },
            new Uri("https://oms.example/"), new Uri("https://listing.example/"), "integrator", "fixture-key")
        {
            IntegratorName = "ravencia_tests/1.0"
        };

        var result = await client.ReadPackageTrackingInfoAsync(account, package, CancellationToken.None);

        Assert.Equal("InTransit", result.Package.Package.RawStatus);
        Assert.Equal(new DateTimeOffset(2026, 9, 30, 12, 15, 0, TimeSpan.Zero), result.Package.Package.OccurredAt);
    }

    [Fact]
    public async Task PackageTrackingReadDoesNotRegressDeliveredShipmentToStaleInTransit()
    {
        using var statusJson = JsonDocument.Parse("""{"orderNumber":"HB-2026-21","packageNumber":"5000031621","DeliveredDate":"2026-09-30T12:15:00Z","hasInvoice":true}""");
        var package = HepsiburadaJsonMapper.OrderStatusPackage(statusJson.RootElement, "delivered");
        var handler = new CapturingHttpHandler("""[{"packageNumber":"5000031621","status":"InTransit","cargoCompany":"HepsiJet","trackingInfoCode":"tracking-21"}]""");
        var client = CreateReadOnlyHepsiburadaClient(handler);
        var account = new HepsiburadaRequestContext(
            new MarketplaceHub.Domain.PlatformConnection
            {
                PlatformCode = "HEPSIBURADA",
                Environment = "STAGE",
                DisplayName = "fixture",
                ExternalStoreId = "merchant-21",
                Status = "ACTIVE",
                ApiVersion = "V1.0"
            },
            new Uri("https://oms.example/"), new Uri("https://listing.example/"), "integrator", "fixture-key")
        {
            IntegratorName = "ravencia_tests/1.0"
        };

        var result = await client.ReadPackageTrackingInfoAsync(account, package, CancellationToken.None);

        Assert.Equal("Delivered", result.Package.Package.RawStatus);
        Assert.Equal("tracking-21", result.Package.Package.CargoTrackingNumber);
        Assert.Equal("GET", Assert.Single(handler.Requests).Method);
    }

    [Fact]
    public async Task PackageTrackingReadProjectsUndeliveredStatusFromPackageLookup()
    {
        using var statusJson = JsonDocument.Parse("""{"orderNumber":"HB-2026-22","packageNumber":"5000031622","DeliveredDate":"2026-09-30T12:15:00Z"}""");
        var package = HepsiburadaJsonMapper.OrderStatusPackage(statusJson.RootElement, "shipped");
        var handler = new CapturingHttpHandler("""[{"packageNumber":"5000031622","status":"Undelivered","cargoCompany":"Aras","trackingInfoCode":"tracking-22"}]""");
        var client = CreateReadOnlyHepsiburadaClient(handler);
        var account = new HepsiburadaRequestContext(
            new MarketplaceHub.Domain.PlatformConnection
            {
                PlatformCode = "HEPSIBURADA",
                Environment = "STAGE",
                DisplayName = "fixture",
                ExternalStoreId = "merchant-22",
                Status = "ACTIVE",
                ApiVersion = "V1.0"
            },
            new Uri("https://oms.example/"), new Uri("https://listing.example/"), "integrator", "fixture-key")
        {
            IntegratorName = "ravencia_tests/1.0"
        };

        var result = await client.ReadPackageTrackingInfoAsync(account, package, CancellationToken.None);

        Assert.Equal("Undelivered", result.Package.Package.RawStatus);
        Assert.Equal("Aras", result.Package.Package.CargoProviderExternalId);
        Assert.Equal("tracking-22", result.Package.Package.CargoTrackingNumber);
    }

    [Fact]
    public async Task TheMinuteReadLeavesTheStatusListsOutWhenAsked()
    {
        var handler = new CapturingHttpHandler("""{"items":[],"totalCount":0}""");
        var client = CreateReadOnlyHepsiburadaClient(handler);
        var account = new HepsiburadaRequestContext(
            new MarketplaceHub.Domain.PlatformConnection
            {
                PlatformCode = "HEPSIBURADA",
                Environment = "PRODUCTION",
                DisplayName = "fixture",
                ExternalStoreId = "merchant-24",
                Status = "ACTIVE",
                ApiVersion = "V1.0"
            },
            new Uri("https://oms.example/"), new Uri("https://listing.example/"), "integrator", "fixture-key")
        {
            IntegratorName = "ravencia_tests/1.0"
        };
        var now = new DateTimeOffset(2026, 10, 19, 19, 0, 0, TimeSpan.Zero);

        var minute = await client.PollPackagesAsync(account, new PackagePollWindow(now.AddHours(-1), now, IncludeStatusLists: false), new("0", 10), CancellationToken.None);
        var requestsWithoutLists = handler.Requests.Count;
        var fiveMinute = await client.PollPackagesAsync(account, new PackagePollWindow(now.AddHours(-1), now), new("0", 10), CancellationToken.None);

        Assert.True(minute.IsSuccess, minute.Error?.SafeMessage);
        Assert.True(fiveMinute.IsSuccess, fiveMinute.Error?.SafeMessage);
        Assert.Equal(1, requestsWithoutLists);
        Assert.Equal(5, handler.Requests.Count);
        Assert.Contains(handler.Requests.Skip(1), request => request.Uri.AbsolutePath.EndsWith("/shipped", StringComparison.Ordinal));
    }

    [Fact]
    public void PackageMapperDoesNotGuessOrderFromInternalId()
    {
        using var json = JsonDocument.Parse("""
        { "id": "internal-order-id", "packageNumber": "5000031611", "status": "Open", "orderDate": "2026-09-28T12:15:00Z" }
        """);

        Assert.Throws<JsonException>(() => HepsiburadaJsonMapper.OrderPackage(json.RootElement));
    }

    [Fact]
    public void ClaimMapper_UsesClaimNumberOrderNumberAndLineItemId()
    {
        using var json = JsonDocument.Parse("""
        {
          "data": {
            "claims": [{
              "number": "HB-CLAIM-17",
              "status": "AwaitingAction",
              "claimType": "Return",
              "claimDate": "2026-09-28T12:15:00Z",
              "orderNumber": "HB-2026-17",
              "quantity": 2,
              "explanation": "İade talebi",
              "line": { "lineItemId": "line-17" },
              "delivery": { "code": "return-tracking-17" }
            }],
            "totalCount": 1
          }
        }
        """);

        var page = HepsiburadaJsonMapper.ClaimPage(json.RootElement);
        var claim = HepsiburadaJsonMapper.ReturnClaim(page.Items.Single());

        Assert.Equal(1, page.TotalCount);
        Assert.Equal("HB-CLAIM-17", claim.ExternalClaimId);
        Assert.Equal("HB-2026-17", claim.ExternalOrderId);
        Assert.Equal("AwaitingAction", claim.RawStatus);
        Assert.Equal("Return", claim.ReasonCode);
        Assert.Equal("İade talebi", claim.ReasonText);
        Assert.Equal("line-17", claim.Lines.Single().ExternalOrderLineId);
        Assert.Equal(2m, claim.Lines.Single().Quantity);
        Assert.Equal("return-tracking-17", claim.CargoTrackingNumber);
    }

    [Fact]
    public void ClaimMapper_SelectsCustomerReturnDeliveryFromDeliveryList()
    {
        using var json = JsonDocument.Parse("""
        {
          "number": "HB-CLAIM-DELIVERY-LIST",
          "status": "AwaitingAction",
          "claimType": "Return",
          "claimDate": "2026-09-28T12:15:00Z",
          "orderNumber": "HB-2026-DELIVERY-LIST",
          "quantity": 1,
          "line": { "lineItemId": "line-delivery-list" },
          "delivery": [
            { "code": "outbound-must-not-be-used", "direction": "MerchantToCustomer" },
            { "code": "customer-return-17", "direction": "CustomerToMerchant" }
          ]
        }
        """);

        var claim = HepsiburadaJsonMapper.ReturnClaim(json.RootElement);

        Assert.Equal("customer-return-17", claim.CargoTrackingNumber);
    }

    // Claim list RefundAmount ("İade edilen tutarın bilgisidir"): a positive lira amount is the refund; the 0 Hepsiburada
    // writes before it pays, another currency or a missing field stay unknown.
    [Theory]
    [InlineData("\"refundAmount\": 865.72, \"refundCurrency\": \"TRY\",", "865.72")]
    [InlineData("\"RefundAmount\": \"865.72\",", "865.72")]
    [InlineData("\"refundAmount\": { \"amount\": 865.72, \"currency\": \"TRY\" },", "865.72")]
    [InlineData("\"refundAmount\": 0, \"refundCurrency\": \"\",", null)]
    [InlineData("\"refundAmount\": 865.72, \"refundCurrency\": \"EUR\",", null)]
    [InlineData("", null)]
    [InlineData("\"refundAmount\": 865.72, \"refundDate\": \"2026-11-12T10:00:00\",", "865.72")]
    // Docs sample of a rejected claim: refundAmount 0 and an empty refundDate; an empty refundDate is no refund.
    [InlineData("\"refundAmount\": 865.72, \"refundDate\": \"\",", null)]
    // Not refunded (any other status): no amount, whatever the field says.
    [InlineData("\"refundAmount\": 865.72,", null, "Rejected")]
    [InlineData("\"refundAmount\": 865.72,", null, "AwaitingAction")]
    public void ClaimMapper_ReadsTheRefundAmountOnlyWhenHepsiburadaReportsOne(string refundFields, string? expected, string status = "Refunded")
    {
        using var json = JsonDocument.Parse($$"""
        {
          "claimNumber": "714000001",
          "status": "{{status}}",
          "claimType": "Return",
          "claimDate": "2026-11-10T12:15:00Z",
          "orderNumber": "HB-2026-REFUND",
          "quantity": 1,
          {{refundFields}}
          "line": { "lineItemId": "line-refund" }
        }
        """);

        var claim = HepsiburadaJsonMapper.ReturnClaim(json.RootElement);

        Assert.Equal(expected is null ? null : decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), claim.RefundAmount);
    }

    [Fact]
    public void ClaimMapper_MapsTheFlatFieldsDocumentedByHepsiburada()
    {
        using var json = JsonDocument.Parse("""
        {
          "data": {
            "claims": [{
              "Number": "032985701",
              "Status": "AwaitingAction",
              "ClaimType": "Return",
              "Reason": "ProductIsBroken",
              "ClaimDate": "2026-09-28T12:15:00Z",
              "OrderNumber": "HB-2026-17",
              "Quantity": 2,
              "Explanation": "Ürün arızalı geldi",
              "lineItemId": "line-17",
              "AwaitingActionExpireDate": "2026-10-01T12:15:00Z",
              "MerchantSku": "merchant-17",
              "finalizedWith": "Refund",
              "cargoCompany": "Aras Kargo",
              "cargoTrackingNumber": "return-tracking-17"
            }],
            "totalCount": 1
          }
        }
        """);

        var page = HepsiburadaJsonMapper.ClaimPage(json.RootElement);
        var claim = HepsiburadaJsonMapper.ReturnClaim(page.Items.Single());

        Assert.Equal("032985701", claim.ExternalClaimId);
        Assert.Equal("HB-2026-17", claim.ExternalOrderId);
        Assert.Equal("ProductIsBroken", claim.ReasonCode);
        Assert.Equal("Ürün arızalı geldi", claim.ReasonText);
        Assert.Equal("line-17", claim.Lines.Single().ExternalOrderLineId);
        Assert.Equal(2m, claim.Lines.Single().Quantity);
        Assert.Equal(DateTimeOffset.Parse("2026-10-01T12:15:00Z"), claim.ActionDueAt);
        Assert.Equal("Aras Kargo", claim.CargoProviderName);
        Assert.Equal("return-tracking-17", claim.CargoTrackingNumber);
    }

    [Fact]
    public void ClaimMapper_PrefersClaimOrderLineIdWhenNestedLineHasDifferentId()
    {
        using var json = JsonDocument.Parse("""
        {
          "number": "HB-CLAIM-LINE-ID",
          "status": "AwaitingAction",
          "claimType": "Return",
          "claimDate": "2026-09-28T12:15:00Z",
          "orderDate": "2026-09-20T10:00:00Z",
          "orderNumber": "4140000002",
          "lineItemId": "6ab9ff5b-0b73-8d07-cc9a-d15f06060606",
          "quantity": 1,
          "line": {
            "id": "claim-line-identity",
            "merchantSku": "MZ040RCY15",
            "productName": "Ravencia test product",
            "quantity": 1,
            "price": { "amount": 56.0, "currency": "TRY" }
          }
        }
        """);

        var claim = HepsiburadaJsonMapper.ReturnClaim(json.RootElement);
        var line = Assert.Single(claim.Lines);

        Assert.Equal("6ab9ff5b-0b73-8d07-cc9a-d15f06060606", line.ExternalLineId);
        Assert.Equal("6ab9ff5b-0b73-8d07-cc9a-d15f06060606", line.ExternalOrderLineId);
        Assert.Contains("claim-line-identity", line.AlternateExternalOrderLineIds!);

        var order = HepsiburadaJsonMapper.OrderFromReturnClaim(claim.RawJson);
        Assert.NotNull(order);
        Assert.Equal(line.ExternalOrderLineId, Assert.Single(order.Lines).ExternalLineId);
    }

    [Fact]
    public void ClaimMapperUsesHepsiburadaStatusChangeDateForIncrementalReconciliation()
    {
        using var json = JsonDocument.Parse("""
        {
          "number": "HB-CLAIM-STATUS-DATE",
          "status": "AwaitingPreApproval",
          "claimDate": "2026-09-28T12:15:00Z",
          "orderDate": "2026-09-20T10:00:00Z",
          "markedAwaitingPreApprovalDate": "2026-09-29T08:30:00Z",
          "orderNumber": "HB-ORDER-STATUS-DATE",
          "lineItemId": "line-status-date",
          "quantity": 1
        }
        """);

        var claim = HepsiburadaJsonMapper.ReturnClaim(json.RootElement);

        Assert.Equal(DateTimeOffset.Parse("2026-09-29T08:30:00Z"), claim.LastModifiedAt);
        Assert.Equal(DateTimeOffset.Parse("2026-09-20T10:00:00Z"), claim.OrderCreatedAt);
    }

    [Fact]
    public void ClaimOrderMapper_ReconstructsOnlyTheHepsiburadaClaimLines()
    {
        const string payload = """
        {
          "claimNumber": "032985701",
          "status": "AwaitingAction",
          "claimType": "RenewProduct",
          "claimDate": "2026-09-28T12:15:00Z",
          "orderDate": "2026-09-20T10:00:00Z",
          "orderNumber": "0414141341",
          "customerId": "customer-17",
          "customerName": "Test Customer",
          "lineItemId": "line-17",
          "merchantSku": "merchant-sku-17",
          "hbSku": "HB-SKU-17",
          "productName": "Test Product",
          "quantity": 2,
          "price": { "amount": 25.50, "currency": "TRY" },
          "totalPrice": { "amount": 51.00, "currency": "TRY" }
        }
        """;

        var order = HepsiburadaJsonMapper.OrderFromReturnClaim(payload);

        Assert.NotNull(order);
        Assert.Equal("0414141341", order.OrderNumber);
        Assert.Equal(DateTimeOffset.Parse("2026-09-20T10:00:00Z"), order.OrderedAt);
        Assert.Equal("TRY", order.Currency);
        var line = Assert.Single(order.Lines);
        Assert.Equal("line-17", line.ExternalLineId);
        Assert.Equal("merchant-sku-17", line.Sku);
        Assert.Equal("Test Product", line.Title);
        Assert.Equal(2m, line.Quantity);
        Assert.Equal(25.50m, line.UnitPrice);
        Assert.Equal("ClaimCreated", line.RawStatus);
        Assert.Empty(order.Packages);
    }

    // ADAPTOR-TY-HB-1: the order built from a claim is the oldest possible observation, so the later order read (whose
    // lastStatusUpdateDate is older than the claim) still replaces its amounts, date and lines.
    [Fact]
    public void ClaimOrderMapper_LeavesTheChangeTimeOldestSoTheOrderReadWins()
    {
        var order = HepsiburadaJsonMapper.OrderFromReturnClaim(ClaimOrderPayload("""
          "lastModifiedAt": "2026-09-29T08:30:00Z", "price": { "amount": 25.50, "currency": "TRY" },
        """));

        Assert.NotNull(order);
        Assert.Equal(DateTimeOffset.UnixEpoch, order.LastModifiedAt);
        Assert.Equal(DateTimeOffset.Parse("2026-09-20T10:00:00Z"), order.OrderedAt);
    }

    // J5 (15 Nov 2026): a claim-only order carries the return-claim mark, as on Trendyol, so the reports count it
    // claim-built and the next real read replaces it; the mark comes off a merged snapshot and nothing else changes.
    [Fact]
    public void ClaimOrderMapper_MarksTheOrderAsBuiltFromAClaim_AndTheMarkCanBeDropped()
    {
        var order = HepsiburadaJsonMapper.OrderFromReturnClaim(ClaimOrderPayload("""  "price": { "amount": 25.50, "currency": "TRY" },"""));

        Assert.NotNull(order);
        Assert.True(MarketplaceHub.Infrastructure.Adapters.Trendyol.Mapping.TrendyolJsonMapper.IsReturnClaimReadModelSnapshot(order.CustomerSnapshotJson));
        var cleared = HepsiburadaJsonMapper.WithoutReturnClaimReadModelMark("""{"name":"x","_ravenciaReadModelSource":"RETURN_CLAIM"}""");
        Assert.False(MarketplaceHub.Infrastructure.Adapters.Trendyol.Mapping.TrendyolJsonMapper.IsReturnClaimReadModelSnapshot(cleared));
        Assert.Equal("""{"name":"x"}""", cleared);
        Assert.Equal("""{"name":"x"}""", HepsiburadaJsonMapper.WithoutReturnClaimReadModelMark("""{"name":"x"}"""));
        Assert.Equal("not json _ravenciaReadModelSource", HepsiburadaJsonMapper.WithoutReturnClaimReadModelMark("not json _ravenciaReadModelSource"));
    }

    [Fact]
    public void ClaimOrderMapper_DoesNotPriceUnreadableLineAsZero()
    {
        Assert.Null(HepsiburadaJsonMapper.OrderFromReturnClaim(ClaimOrderPayload("")));
        var priced = HepsiburadaJsonMapper.OrderFromReturnClaim(ClaimOrderPayload("""  "totalPrice": { "amount": 51.00, "currency": "TRY" },"""));
        Assert.Equal(25.50m, Assert.Single(priced!.Lines).UnitPrice);
    }

    [Theory]
    [InlineData("\"price\": { \"amount\": 25.50, \"currency\": \"EURO\" },", null)]
    [InlineData("\"price\": { \"amount\": 25.50, \"currency\": \"TL\" },", "TRY")]
    [InlineData("\"price\": { \"amount\": 25.50, \"currency\": \"USD\" },", "USD")]
    [InlineData("\"price\": 25.50,", "TRY")]
    public void ClaimOrderMapper_DoesNotGuessCurrency(string price, string? expected)
    {
        var order = HepsiburadaJsonMapper.OrderFromReturnClaim(ClaimOrderPayload(price));
        Assert.Equal(expected, order?.Currency);
    }

    [Fact]
    public void ClaimOrderMapper_DoesNotDateTheOrderByTheClaim()
    {
        var payload = ClaimOrderPayload("""  "price": { "amount": 25.50, "currency": "TRY" },""").Replace("\"orderDate\": \"2026-09-20T10:00:00Z\",", "", StringComparison.Ordinal);
        Assert.DoesNotContain("orderDate", payload, StringComparison.Ordinal);
        Assert.Null(HepsiburadaJsonMapper.OrderFromReturnClaim(payload));
    }

    private static string ClaimOrderPayload(string extra) => $$"""
        {
          "claimNumber": "032985703", "status": "AwaitingAction", "claimDate": "2026-09-28T12:15:00Z",
          "orderDate": "2026-09-20T10:00:00Z", "orderNumber": "0414141342", "lineItemId": "line-18",
          {{extra}}
          "merchantSku": "merchant-sku-18", "quantity": 2
        }
        """;

    [Fact]
    public void ClaimOrderMapper_DoesNotReconstructWithoutOrderLineIdentity()
    {
        const string payload = """
        {
          "claimNumber": "032985702",
          "claimDate": "2026-09-28T12:15:00Z",
          "orderNumber": "0414141341",
          "quantity": 1,
          "merchantSku": "merchant-sku-17"
        }
        """;

        Assert.Null(HepsiburadaJsonMapper.OrderFromReturnClaim(payload));
    }

    [Fact]
    public void ClaimWebhookIdentity_IsStableAcrossJsonPropertyOrdering()
    {
        var first = System.Text.Encoding.UTF8.GetBytes("""
        { "claimNumber":"claim-17", "status":"AwaitingAction", "claimDate":"2026-09-28T12:15:00Z", "orderNumber":"order-17", "lineItemId":"line-17", "quantity":1 }
        """);
        var reordered = System.Text.Encoding.UTF8.GetBytes("""
        {
          "quantity": 1,
          "lineItemId": "line-17",
          "orderNumber": "order-17",
          "claimDate": "2026-09-28T12:15:00Z",
          "status": "AwaitingAction",
          "claimNumber": "claim-17"
        }
        """);

        var firstIdentity = HepsiburadaWebhookIdentity.Create(first);
        var reorderedIdentity = HepsiburadaWebhookIdentity.Create(reordered);

        Assert.NotNull(firstIdentity);
        Assert.NotNull(reorderedIdentity);
        Assert.Equal(firstIdentity.ExternalMessageId, reorderedIdentity.ExternalMessageId);
        Assert.NotEqual(firstIdentity.PayloadHash, reorderedIdentity.PayloadHash);
        Assert.Equal(MarketplaceJobTypes.HepsiburadaWebhookIngest, MarketplaceJobTypes.ForPlatform("HEPSIBURADA", MarketplaceJobTypes.WebhookIngest));
        Assert.Equal(MarketplaceJobTypes.HepsiburadaOrderStatusSync, MarketplaceJobTypes.ForPlatform("HEPSIBURADA", MarketplaceJobTypes.OrderStatusSync));
    }

    [Fact]
    public void ClaimWebhookIdentity_RejectsPayloadWithoutLineIdentity()
    {
        var raw = System.Text.Encoding.UTF8.GetBytes("""
        { "claimNumber":"claim-18", "status":"AwaitingAction", "claimDate":"2026-09-28T12:15:00Z", "orderNumber":"order-17" }
        """);

        Assert.Null(HepsiburadaWebhookIdentity.Create(raw));
    }

    [Fact]
    public void ClaimPackageMapper_ProjectsReplacementPackageAndClaimToItsOrder()
    {
        using var json = JsonDocument.Parse("""
        {
          "packageNumber": "HB-REPL-500",
          "status": "Intransit",
          "customerId": "customer-17",
          "barcode": "CARGO-500",
          "cargoCompany": "Aras",
          "recipientName": "Test Customer",
          "shippingAddressDetail": "Test Street 1",
          "shippingCountryCode": "TR",
          "shippingDistrict": "Kadikoy",
          "shippingTown": "Istanbul",
          "shippingCity": "Istanbul",
          "claims": [{
            "id": "claim-id-17",
            "number": "032985701",
            "status": "Accepted",
            "claimType": "RenewProduct",
            "claimDate": "2026-09-28T12:15:00Z",
            "quantity": 1,
            "orderNumber": "0414141341",
            "orderDate": "2026-09-20T10:00:00Z",
            "customerName": "Test Customer",
            "line": {
              "lineItemId": "line-17",
              "merchantSku": "merchant-sku-17",
              "hbSku": "HB-SKU-17",
              "productName": "Replacement Product",
              "quantity": 1,
              "price": 51.00
            }
          }],
          "direction": "MerchantToCustomer",
          "slot": "REPLACEMENT"
        }
        """);

        var order = HepsiburadaJsonMapper.ClaimPackageOrder(json.RootElement);
        var package = Assert.Single(order.Packages);

        Assert.Equal("0414141341", order.OrderNumber);
        Assert.Equal("HB-REPL-500", package.ExternalPackageId);
        Assert.Equal("Intransit", package.RawStatus);
        Assert.Equal("Aras", package.CargoProviderExternalId);
        // The notification names only the cargo barcode; the tracking number stays unknown until Hepsiburada gives it.
        Assert.Equal("CARGO-500", package.CargoBarcode);
        Assert.Null(package.CargoTrackingNumber);
        Assert.Equal("REPLACEMENT", package.CreatedBy);
        Assert.Equal("line-17", Assert.Single(package.Allocations).ExternalLineId);
        Assert.Equal(1m, package.Allocations.Single().AllocatedQuantity);
        Assert.Equal("merchant-sku-17", Assert.Single(order.Lines).Sku);
        Assert.Equal("Replacement Product", order.Lines.Single().Title);
        Assert.True(HepsiburadaJsonMapper.IsClaimPackageNotification(json.RootElement));
    }

    [Fact]
    public void ClaimPackageWebhookIdentityUsesPackageNumberAndResourceType()
    {
        var raw = System.Text.Encoding.UTF8.GetBytes("""
        {
          "packageNumber": "HB-REPL-501",
          "status": "Open",
          "claims": [{
            "number": "claim-19",
            "status": "Accepted",
            "claimType": "RenewProduct",
            "claimDate": "2026-09-28T12:15:00Z",
            "orderNumber": "order-19",
            "orderDate": "2026-09-20T10:00:00Z",
            "line": { "lineItemId": "line-19", "quantity": 1, "merchantSku": "sku-19", "price": 9.99 }
          }]
        }
        """);

        var identity = HepsiburadaWebhookIdentity.Create(raw);

        Assert.NotNull(identity);
        Assert.Equal("CLAIM_PACKAGE", identity.ResourceType);
        Assert.StartsWith("claim_package:HB-REPL-501:", identity.ExternalMessageId);
    }

    [Fact]
    public void HepsiburadaWebhookAuth_RequiresConfiguredBasicOrApiKeyHeader()
    {
        var basic = "Basic " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("hb-user:hb-secret"));

        Assert.True(HepsiburadaWebhookVerifier.IsAuthenticated(
            "BASIC_AUTHENTICATION", "hb-user", "hb-secret", null,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["authorization"] = basic }));
        Assert.False(HepsiburadaWebhookVerifier.IsAuthenticated(
            "BASIC_AUTHENTICATION", "hb-user", "different-secret", null,
            new Dictionary<string, string> { ["Authorization"] = basic }));
        Assert.True(HepsiburadaWebhookVerifier.IsAuthenticated(
            "API_KEY", null, null, "webhook-secret",
            new Dictionary<string, string> { ["X-API-Key"] = "webhook-secret" }));
        Assert.False(HepsiburadaWebhookVerifier.IsAuthenticated(
            "API_KEY", null, null, "webhook-secret",
            new Dictionary<string, string> { ["X-API-Key"] = "wrong-secret" }));
    }

    [Fact]
    public void HepsiburadaBasicAuthUsesIntegratorUsernameAndServiceKeyAsPassword()
    {
        var credentials = HepsiburadaAuthenticationHandler.ResolveBasicCredentials(" ravencia_dev ", " example-service-key\r\n");

        Assert.Equal("ravencia_dev", credentials.Username);
        Assert.Equal("example-service-key", credentials.Password);
    }

    [Fact]
    public void HepsiburadaBasicAuthCanRetryWithMerchantIdAndAvoidDuplicateFallback()
    {
        const string merchantId = "62201bf1-2e64-4d18-9aac-fc38d1ea040c";

        Assert.Equal(merchantId, HepsiburadaAuthenticationHandler.MerchantIdUsernameFallback("kodanka_dev", merchantId));
        Assert.Null(HepsiburadaAuthenticationHandler.MerchantIdUsernameFallback(merchantId, merchantId));
        Assert.Null(HepsiburadaAuthenticationHandler.MerchantIdUsernameFallback("kodanka_dev", " "));
    }

    [Fact]
    public void HepsiburadaAuthenticationErrorsDistinguishRejectedCredentialsFromForbiddenAccess()
    {
        var credentialsRejected = HepsiburadaHttpClient.Error(System.Net.HttpStatusCode.Unauthorized, null, null);
        var accessForbidden = HepsiburadaHttpClient.Error(System.Net.HttpStatusCode.Forbidden, null, null);

        Assert.Equal("HEPSIBURADA_CREDENTIALS_REJECTED", credentialsRejected.Code);
        Assert.Equal(401, credentialsRejected.HttpStatus);
        Assert.Equal("HEPSIBURADA_ACCESS_FORBIDDEN", accessForbidden.Code);
        Assert.Equal(403, accessForbidden.HttpStatus);
    }

    [Theory]
    [InlineData("kodanka_dev")]
    [InlineData("merchant-17")]
    public void HepsiburadaRequestUsesRegisteredIntegratorUserAgentWithEitherBasicUsername(string basicUsername)
    {
        var connection = new MarketplaceHub.Domain.PlatformConnection
        {
            PlatformCode = "HEPSIBURADA",
            Environment = "PRODUCTION",
            DisplayName = "test",
            ExternalStoreId = "merchant-17",
            Status = "DRAFT",
            ApiVersion = "V1.0"
        };
        var context = new HepsiburadaRequestContext(connection, new Uri("https://oms.example/"), new Uri("https://listing.example/"), basicUsername, "example-key")
        { IntegratorName = "kodanka_dev" };
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://oms.example/orders");

        Assert.True(HepsiburadaHttpClient.ApplyAuthentication(request, context));
        Assert.Equal("kodanka_dev", request.Headers.UserAgent.ToString());
        Assert.Equal("Basic", request.Headers.Authorization!.Scheme);
        Assert.Equal($"{basicUsername}:example-key", System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization.Parameter!)));
        Assert.False(HepsiburadaHttpClient.ApplyAuthentication(new HttpRequestMessage(), context with { IntegratorName = "invalid\r\nX-Header: value" }));
    }

    [Fact]
    public void ClaimMapper_RejectsClaimsWithoutOrderOrLineIdentity()
    {
        using var json = JsonDocument.Parse("""
        { "number": "HB-CLAIM-18", "status": "NewRequest", "claimDate": "2026-09-28T12:15:00Z", "line": { "quantity": 1 } }
        """);

        Assert.Throws<JsonException>(() => HepsiburadaJsonMapper.ReturnClaim(json.RootElement));
    }

    [Fact]
    public void HepsiburadaReturnJobIsPlatformRoutedAndClaimPathIsEscaped()
    {
        var context = new HepsiburadaRequestContext(
            new MarketplaceHub.Domain.PlatformConnection
            {
                PlatformCode = "HEPSIBURADA",
                Environment = "STAGE",
                DisplayName = "test",
                ExternalStoreId = "merchant/17",
                Status = "ACTIVE",
                ApiVersion = "V1.0"
            },
            new Uri("https://oms.example/"),
            new Uri("https://listing.example/"),
            "user",
            "secret");

        Assert.Equal(MarketplaceJobTypes.HepsiburadaReturnSync, MarketplaceJobTypes.ForPlatform("HEPSIBURADA", MarketplaceJobTypes.ReturnSync));
        Assert.Equal("claims/merchantId/merchant%2F17/status/awaitingpreapproval?offset=0&limit=10", HepsiburadaHttpClient.Claims(context, "awaitingpreapproval", "offset=0&limit=10"));
        Assert.Equal("claims/number/claim%2F17/preapprovalconfirm", HepsiburadaHttpClient.ConfirmClaimPreApproval(context, "claim/17"));
        // Hepsiburada reads query dates as Turkey time: 12:15 UTC is sent as 15:15.
        Assert.Equal("offset=20&limit=100&beginDate=2026-09-28%2015%3A15&endDate=2026-09-29%2015%3A15", HepsiburadaHttpClient.ClaimQuery(20, 101, DateTimeOffset.Parse("2026-09-28T12:15:00Z"), DateTimeOffset.Parse("2026-09-29T12:15:00Z")));
        Assert.Equal("offset=0&limit=100&statusBeginDate=2026-09-28%2015%3A15&statusEndDate=2026-09-29%2015%3A15", HepsiburadaHttpClient.ClaimQuery(0, 100, null, null, DateTimeOffset.Parse("2026-09-28T12:15:00Z"), DateTimeOffset.Parse("2026-09-29T12:15:00Z")));
        Assert.Equal("api/categories/get-all-categories?leaf=true&status=ACTIVE&available=true&version=1&page=3&size=1000", HepsiburadaHttpClient.Categories(3, 1000));
        Assert.Equal("api/categories/category%2F11/attributes?version=2", HepsiburadaHttpClient.CategoryAttributes("category/11"));
        Assert.Equal("api/categories/11/attribute/color/values?version=5&page=2&size=1000", HepsiburadaHttpClient.AttributeValues("11", "color", 2, 1000));
    }

    [Fact]
    public void HepsiburadaReferenceReadIsRegisteredAndCatalogBootstrapUsesTheDocumentedProductionHostByDefault()
    {
        Assert.Contains(MarketplaceCapabilities.ReferenceRead, MarketplaceConnectionService.HepsiburadaCapabilityCodes);
        Assert.Contains(InvoicingCapabilities.InvoiceDeliver, MarketplaceConnectionService.HepsiburadaCapabilityCodes);
        Assert.True(MarketplaceConnectionService.ShouldBootstrapHepsiburadaCatalogReferences("STAGE", null));
        Assert.True(MarketplaceConnectionService.ShouldBootstrapHepsiburadaCatalogReferences("PRODUCTION", null));
        Assert.False(MarketplaceConnectionService.ShouldBootstrapHepsiburadaCatalogReferences("PRODUCTION", "http://catalog.example/product/"));
        Assert.True(MarketplaceConnectionService.ShouldBootstrapHepsiburadaCatalogReferences("PRODUCTION", "https://catalog.example/product/"));
        Assert.Equal("https://mpop.hepsiburada.com/product/", new HepsiburadaOptions().ProductionCatalogBaseAddress?.AbsoluteUri);
        Assert.Equal(MarketplaceJobTypes.HepsiburadaReferenceSync, MarketplaceJobTypes.ForPlatform("HEPSIBURADA", MarketplaceJobTypes.ReferenceSync));
        Assert.True(MarketplaceJobTypes.IsMarketplaceProcessorJob(MarketplaceJobTypes.HepsiburadaReferenceSync));
    }

    [Fact]
    public void HepsiburadaActivationQueuesAFullReturnImport()
    {
        var connectionId = Guid.NewGuid();
        var bootstrap = MarketplaceConnectionService.CreateReturnActivationBootstrap("hepsiburada", connectionId);

        Assert.NotNull(bootstrap);
        Assert.Equal(MarketplaceJobTypes.HepsiburadaReturnSync, bootstrap.Value.JobType);
        using var payload = JsonDocument.Parse(bootstrap.Value.PayloadJson);
        Assert.Equal(connectionId, payload.RootElement.GetProperty("connectionId").GetGuid());
        Assert.True(payload.RootElement.GetProperty("forceFull").GetBoolean());
        Assert.Null(MarketplaceConnectionService.CreateReturnActivationBootstrap("TRENDYOL_EFATURAM", connectionId));
        Assert.Equal(MarketplaceJobTypes.ReturnSync, MarketplaceConnectionService.CreateReturnActivationBootstrap("n11", connectionId)?.JobType);
        Assert.Equal(MarketplaceJobTypes.ReturnSync, MarketplaceConnectionService.CreateReturnActivationBootstrap("PAZARAMA", connectionId)?.JobType);
    }

    [Fact]
    public void ManualInitialDataSyncUsesEachPlatformsReadOnlyActivationPlan()
    {
        var connectionId = Guid.NewGuid();

        Assert.Equal(-1, MarketplaceConnectionService.InitialDataSyncPriority);

        var trendyol = MarketplaceConnectionService.CreateInitialDataSyncPlan("TRENDYOL", connectionId, includeHepsiburadaCatalog: true);
        Assert.Equal(
            [MarketplaceJobTypes.OrderRecoverySync, MarketplaceJobTypes.ReturnSync, MarketplaceJobTypes.ReferenceSync, MarketplaceJobTypes.ReferenceSync],
            trendyol.Select(item => item.JobType));
        using (var trendyolOrders = JsonDocument.Parse(trendyol.Single(item => item.KeySuffix == "orders").PayloadJson))
            Assert.True(trendyolOrders.RootElement.GetProperty("full").GetBoolean());
        using (var trendyolReturns = JsonDocument.Parse(trendyol.Single(item => item.KeySuffix == "returns").PayloadJson))
            Assert.True(trendyolReturns.RootElement.GetProperty("forceFull").GetBoolean());

        var shopify = MarketplaceConnectionService.CreateInitialDataSyncPlan("SHOPIFY", connectionId, includeHepsiburadaCatalog: true);
        Assert.Equal([MarketplaceJobTypes.ShopifyOrderRecoverySync, MarketplaceJobTypes.ReturnSync, MarketplaceJobTypes.ReferenceSync], shopify.Select(item => item.JobType));
        using (var shopifyReturns = JsonDocument.Parse(shopify.Single(item => item.KeySuffix == "returns").PayloadJson))
            Assert.True(shopifyReturns.RootElement.GetProperty("forceFull").GetBoolean());
        using (var shopifyCategories = JsonDocument.Parse(shopify.Single(item => item.KeySuffix == "categories").PayloadJson))
            Assert.Equal("CATEGORIES", shopifyCategories.RootElement.GetProperty("resourceType").GetString());
        using (var shopifyOrders = JsonDocument.Parse(shopify.Single(item => item.KeySuffix == "orders").PayloadJson))
            Assert.True(shopifyOrders.RootElement.GetProperty("full").GetBoolean());

        var hepsiburada = MarketplaceConnectionService.CreateInitialDataSyncPlan("HEPSIBURADA", connectionId, includeHepsiburadaCatalog: true);
        // No product import: products come in from the product import page only.
        Assert.Equal(
            [MarketplaceJobTypes.HepsiburadaOrderRecoverySync, MarketplaceJobTypes.HepsiburadaReturnSync, MarketplaceJobTypes.HepsiburadaReferenceSync],
            hepsiburada.Select(item => item.JobType));
        using (var hepsiburadaOrders = JsonDocument.Parse(hepsiburada.Single(item => item.KeySuffix == "orders").PayloadJson))
            Assert.True(hepsiburadaOrders.RootElement.GetProperty("full").GetBoolean());
        using (var hepsiburadaReturns = JsonDocument.Parse(hepsiburada.Single(item => item.KeySuffix == "returns").PayloadJson))
            Assert.True(hepsiburadaReturns.RootElement.GetProperty("forceFull").GetBoolean());

        var catalogDisabled = MarketplaceConnectionService.CreateInitialDataSyncPlan("HEPSIBURADA", connectionId, includeHepsiburadaCatalog: false);
        Assert.DoesNotContain(catalogDisabled, item => item.JobType == MarketplaceJobTypes.HepsiburadaReferenceSync);
        Assert.Empty(MarketplaceConnectionService.CreateInitialDataSyncPlan("TRENDYOL_EFATURAM", connectionId, includeHepsiburadaCatalog: true));
    }

    [Fact]
    public void RateLimitHeadersRetainLimitRemainingResetAndRetryAfter()
    {
        var adapter = new HepsiburadaHttpClient(
            null!,
            null!,
            Options.Create(new HepsiburadaOptions()),
            TimeProvider.System,
            new ConfigurationBuilder().Build(),
            NullLogger<HepsiburadaHttpClient>.Instance);
        using var response = new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests);
        response.Headers.TryAddWithoutValidation("X-RateLimit-Limit", "1000");
        response.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", "0");
        response.Headers.TryAddWithoutValidation("X-RateLimit-Reset", "12");
        response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(8));

        var rate = adapter.RateLimit(response);

        Assert.NotNull(rate);
        Assert.Equal(1000, rate.Limit);
        Assert.Equal(0, rate.Remaining);
        Assert.Equal(TimeSpan.FromSeconds(8), rate.RetryAfter);
        Assert.NotNull(rate.ResetAt);

        using var resetOnlyResponse = new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests);
        resetOnlyResponse.Headers.TryAddWithoutValidation("X-RateLimit-Reset", "12");
        var resetOnlyRate = adapter.RateLimit(resetOnlyResponse);
        var rateLimited = HepsiburadaHttpClient.Error(resetOnlyResponse.StatusCode, resetOnlyRate?.RetryAfter, null);

        Assert.Equal(TimeSpan.FromSeconds(12), rateLimited.RetryAfter);
    }

    [Fact]
    public async Task ProductAndInventoryWritesRemainDisabled()
    {
        var options = new HepsiburadaOptions();
        var adapter = new HepsiburadaHttpClient(
            null!,
            null!,
            Options.Create(options),
            TimeProvider.System,
            new ConfigurationBuilder().Build(),
            NullLogger<HepsiburadaHttpClient>.Instance);

        var writes = new[]
        {
            await adapter.CreateAsync(null!, null!, CancellationToken.None),
            await adapter.UpdateUnapprovedAsync(null!, null!, CancellationToken.None),
            await adapter.UpdateApprovedContentAsync(null!, null!, CancellationToken.None),
            await adapter.UpdateApprovedVariantsAsync(null!, null!, CancellationToken.None),
            await adapter.UpdateApprovedDeliveryAsync(null!, null!, CancellationToken.None),
            await adapter.PushPriceAndInventoryAsync(null!, "{}", CancellationToken.None)
        };

        Assert.All(writes, result => Assert.Equal(AdapterErrorClass.NotSupported, result.Error!.Class));
        Assert.Equal("UNVERIFIED", options.AuthenticationMode);
        // Opening and closing a listing for sale (18 Dec 2026) reads its request first; an unreadable one sends nothing.
        Assert.Equal(HepsiburadaSaleStatus.PayloadInvalidCode, (await adapter.ArchiveAsync(null!, "{}", CancellationToken.None)).Error!.Code);
    }

    [Fact]
    public async Task HepsiburadaProductUpdateWriteRemainsAuthGated()
    {
        var adapter = new HepsiburadaHttpClient(
            null!,
            null!,
            Options.Create(new HepsiburadaOptions()),
            TimeProvider.System,
            new ConfigurationBuilder().Build(),
            NullLogger<HepsiburadaHttpClient>.Instance);
        var publication = new ProductUpdatePublication(Guid.NewGuid(), "APPROVED", "hash", "{}", "{}", "{}", "{}");

        var result = await adapter.UpdateApprovedContentAsync(null!, publication, CancellationToken.None);

        Assert.Equal(AdapterErrorClass.NotSupported, result.Error!.Class);
    }

    [Fact]
    public async Task HepsiburadaInvoiceDeliveryIsRoutedButRemainsDisabled()
    {
        var adapter = new HepsiburadaHttpClient(
            null!,
            null!,
            Options.Create(new HepsiburadaOptions()),
            TimeProvider.System,
            new ConfigurationBuilder().Build(),
            NullLogger<HepsiburadaHttpClient>.Instance);

        var delivery = await adapter.DeliverAsync(null!, new InvoiceDeliveryCommand("package-1", "LINK", "{}", "hash"), CancellationToken.None);
        var readback = await adapter.QueryDeliveryAsync(null!, new ExternalInvoiceDeliveryReference("package-1"), CancellationToken.None);
        var label = await adapter.CreateCommonLabelAsync(null!, null!, CancellationToken.None);
        var packageAction = await adapter.ExecutePackageActionAsync(null!, null!, CancellationToken.None);
        var testOrder = await adapter.CreateStageTestOrderAsync(null!, "barcode", CancellationToken.None);

        Assert.Equal(AdapterErrorClass.NotSupported, delivery.Error!.Class);
        Assert.Equal(AdapterErrorClass.NotSupported, readback.Error!.Class);
        Assert.Equal(AdapterErrorClass.NotSupported, label.Error!.Class);
        Assert.Equal(AdapterErrorClass.NotSupported, packageAction.Error!.Class);
        Assert.Equal(AdapterErrorClass.NotSupported, testOrder.Error!.Class);
    }

    [Fact]
    public void InvoiceDeliveryPolicy_RequiresMatchingPackageHttpsLinkDateAndSupportedContentType()
    {
        var command = new InvoiceDeliveryCommand("package-1", "LINK", """
        {
          "shipmentPackageId": "package-1",
          "orderNumber": "order-1",
          "invoiceNumber": "DAP2026000000008",
          "invoiceLink": "https://files.example/invoice.pdf",
          "arrangementDate": "2026-09-29T12:00:00+03:00",
          "contentType": "Application/PDF"
        }
        """, "hash");

        Assert.True(HepsiburadaInvoiceDeliveryPolicy.TryCreate(command, out var request, out var error));
        Assert.Empty(error);
        Assert.NotNull(request);
        Assert.Equal("package-1", request.PackageNumber);
        Assert.Equal("order-1", request.OrderNumber);
        Assert.Equal("DAP2026000000008", request.InvoiceNumber);
        Assert.Equal("application/pdf", request.ContentType);
        Assert.Equal("https", request.InvoiceLink.Scheme);

        // The live-proven body: MIME contentType, no serialNumber/rowNumber.
        using (var body = JsonDocument.Parse(HepsiburadaInvoiceDeliveryPolicy.Body(request)))
        {
            var line = body.RootElement.GetProperty("invoices")[0];
            Assert.Equal("application/pdf", line.GetProperty("contentType").GetString());
            Assert.Equal("order-1", line.GetProperty("orderNumber").GetString());
            Assert.False(line.TryGetProperty("serialNumber", out _));
            Assert.False(line.TryGetProperty("rowNumber", out _));
            Assert.Equal("2026-09-29T12:00:00.000+03:00", line.GetProperty("arrangementDate").GetString());
            Assert.Equal("2026-09-29T12:00:00.000+03:00", body.RootElement.GetProperty("arrangementDate").GetString());
        }
        // The job sends the stored issue moment in UTC ("O"); Hepsiburada gets the same moment in Istanbul time.
        var utcIssued = command with { PayloadJson = command.PayloadJson.Replace("2026-09-29T12:00:00+03:00", "2026-10-29T14:32:35.8007570+00:00", StringComparison.Ordinal) };
        Assert.True(HepsiburadaInvoiceDeliveryPolicy.TryCreate(utcIssued, out var utcRequest, out _));
        Assert.Equal("2026-10-29T17:32:35.800+03:00", utcRequest!.ArrangementDate);
        Assert.Equal(DateTimeOffset.Parse("2026-10-29T14:32:35.800Z", System.Globalization.CultureInfo.InvariantCulture), DateTimeOffset.Parse(utcRequest.ArrangementDate, System.Globalization.CultureInfo.InvariantCulture));
        var bareType = command with { PayloadJson = command.PayloadJson.Replace("Application/PDF", "pdf", StringComparison.Ordinal) };
        Assert.True(HepsiburadaInvoiceDeliveryPolicy.TryCreate(bareType, out var bareRequest, out _));
        Assert.Equal("application/pdf", bareRequest!.ContentType);

        var mismatchedPackage = command with { PayloadJson = command.PayloadJson.Replace("package-1", "package-2", StringComparison.Ordinal) };
        Assert.False(HepsiburadaInvoiceDeliveryPolicy.TryCreate(mismatchedPackage, out _, out _));
        var httpLink = command with { PayloadJson = command.PayloadJson.Replace("https://", "http://", StringComparison.Ordinal) };
        Assert.False(HepsiburadaInvoiceDeliveryPolicy.TryCreate(httpLink, out _, out _));
        var unsupportedContentType = command with { PayloadJson = command.PayloadJson.Replace("Application/PDF", "image/png", StringComparison.Ordinal) };
        Assert.False(HepsiburadaInvoiceDeliveryPolicy.TryCreate(unsupportedContentType, out _, out _));
        var missingInvoiceNumber = command with { PayloadJson = command.PayloadJson.Replace("\"invoiceNumber\": \"DAP2026000000008\",", string.Empty, StringComparison.Ordinal) };
        Assert.False(HepsiburadaInvoiceDeliveryPolicy.TryCreate(missingInvoiceNumber, out _, out _));
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void InvoiceStatusMapper_ReadsHasInvoice(string rawValue, bool expected)
    {
        using var json = JsonDocument.Parse($"{{\"hasInvoice\":{rawValue}}}");

        Assert.Equal(expected, HepsiburadaJsonMapper.InvoiceUploaded(json.RootElement));
    }

    [Fact]
    public void InvoiceFailureDetailsKeepUsefulFieldsAndRedactPersonalData()
    {
        var details = HepsiburadaHttpClient.SafeInvoiceErrorDetails("""
            {"errorCode":"HB-500","message":"Cannot attach invoice for 12345678901, customer test@example.com; see https://example.test/private"}
            """);

        Assert.Equal("errorCode=HB-500 | message=Cannot attach invoice for [id], customer [email]; see [url]", details);
        Assert.Null(HepsiburadaHttpClient.SafeInvoiceErrorDetails("<html>internal error</html>"));
    }

    [Fact]
    public void InvoiceStatusMapper_ReadsInvoiceFlagFromLineItemsWhenOrderLevelFieldIsAbsent()
    {
        using var json = JsonDocument.Parse("""
            {"lineItems":[{"id":"line-1","hasInvoice":true},{"id":"line-2","hasInvoice":true}]}
            """);

        Assert.True(HepsiburadaJsonMapper.InvoiceUploaded(json.RootElement));
    }

    [Fact]
    public void InvoiceStatusMapperReadsPerPackageInvoiceStatusAndPreservesMixedPackageStates()
    {
        using var json = JsonDocument.Parse("""
            {"packages":[
              {"packageNumber":"pkg-1","invoiceStatus":"INVOICED"},
              {"packageNumber":"pkg-2","hasInvoice":false}
            ]}
            """);

        Assert.Null(HepsiburadaJsonMapper.InvoiceStatus(json.RootElement));
        Assert.Equal("INVOICED", HepsiburadaJsonMapper.PackageInvoiceStatuses(json.RootElement)["pkg-1"]);
        Assert.Equal("NOT_INVOICED", HepsiburadaJsonMapper.PackageInvoiceStatuses(json.RootElement)["pkg-2"]);
        Assert.Throws<JsonException>(() => HepsiburadaJsonMapper.InvoiceUploaded(json.RootElement));
    }

    [Fact]
    public void LabelContentAcceptsTheFileItselfOrTheJsonEnvelope()
    {
        var raw = System.Text.Encoding.UTF8.GetBytes("^XA^FDraw^FS^XZ");
        Assert.Same(raw, HepsiburadaHttpClient.LabelContent(raw, "ZPL"));

        var zplJson = System.Text.Encoding.UTF8.GetBytes("""{"format":"ZPL","data":["^XA^FD1^FS^XZ","^XA^FD2^FS^XZ"]}""");
        Assert.Equal("^XA^FD1^FS^XZ\n^XA^FD2^FS^XZ", System.Text.Encoding.UTF8.GetString(HepsiburadaHttpClient.LabelContent(zplJson, "ZPL")!));

        var encodedZpl = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("^XA^FD3^FS^XZ"));
        Assert.Equal("^XA^FD3^FS^XZ", System.Text.Encoding.UTF8.GetString(HepsiburadaHttpClient.LabelContent(System.Text.Encoding.UTF8.GetBytes($$"""{"data":["{{encodedZpl}}"]}"""), "ZPL")!));

        var pdf = new byte[] { 0x25, 0x50, 0x44, 0x46, 0x2D };
        Assert.Equal(pdf, HepsiburadaHttpClient.LabelContent(System.Text.Encoding.UTF8.GetBytes($$"""{"format":"PDF","data":["{{Convert.ToBase64String(pdf)}}"]}"""), "PDF"));

        Assert.Null(HepsiburadaHttpClient.LabelContent(System.Text.Encoding.UTF8.GetBytes("""{"data":[]}"""), "PDF"));
        Assert.Null(HepsiburadaHttpClient.LabelContent(System.Text.Encoding.UTF8.GetBytes("""{"data":["not base64!"]}"""), "PDF"));
    }

    // Deep audit 2026-10-20 S23: a multi-parcel PDF/PNG/JPG answer is never cut to its first parcel.
    [Fact]
    public void MultiParcelBinaryLabelIsNotCutToTheFirstParcel()
    {
        var pdf = Convert.ToBase64String(new byte[] { 0x25, 0x50, 0x44, 0x46, 0x2D });
        var twoParcels = System.Text.Encoding.UTF8.GetBytes($$"""{"format":"PDF","data":["{{pdf}}","{{pdf}}"]}""");

        Assert.Equal(2, HepsiburadaHttpClient.LabelParcelCount(twoParcels));
        Assert.Null(HepsiburadaHttpClient.LabelContent(twoParcels, "PDF"));
        Assert.Equal(1, HepsiburadaHttpClient.LabelParcelCount(System.Text.Encoding.UTF8.GetBytes("^XA^XZ")));
        var zpl = System.Text.Encoding.UTF8.GetBytes("""{"data":["^XA^FD1^FS^XZ","^XA^FD2^FS^XZ"]}""");
        Assert.Contains("^FD2", System.Text.Encoding.UTF8.GetString(HepsiburadaHttpClient.LabelContent(zpl, "ZPL")!));
    }

    // Scan 1 Jan 2027: two base64 parcels put end to end were no base64 where the first ended in padding; the label could not be opened.
    [Fact]
    public void MultiParcelBase64LabelStaysReadable()
    {
        static string Encoded(string text) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(text));
        var answer = System.Text.Encoding.UTF8.GetBytes($$"""{"data":["{{Encoded("^XA^FD1^FS^XZ")}}","{{Encoded("^XA^FD22^FS^XZ")}}"]}""");

        var label = System.Text.Encoding.ASCII.GetString(HepsiburadaHttpClient.LabelContent(answer, "BASE64ZPL")!);
        Assert.Equal("^XA^FD1^FS^XZ\n^XA^FD22^FS^XZ", System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(label)));
    }

    [Fact]
    public void OrderDetailInvoiceStatusIsReadPerPackageFromTheLineItems()
    {
        using var json = JsonDocument.Parse("""
            {"orderNumber":"4001","items":[
              {"id":"l-1","packageNumber":"pkg-1","hasInvoice":true},
              {"id":"l-2","packageNumber":"pkg-1","hasInvoice":true},
              {"id":"l-3","packageNumber":"pkg-2","hasInvoice":false}
            ]}
            """);

        var statuses = HepsiburadaJsonMapper.PackageInvoiceStatuses(json.RootElement);
        Assert.Equal("INVOICED", statuses["pkg-1"]);
        Assert.Equal("NOT_INVOICED", statuses["pkg-2"]);
        Assert.Equal("INVOICED", HepsiburadaJsonMapper.InvoiceObservationForPackage(json.RootElement, "pkg-1")!.RawStatus);
        Assert.Equal("NOT_INVOICED", HepsiburadaJsonMapper.InvoiceObservationForPackage(json.RootElement, "pkg-2")!.RawStatus);
        Assert.Null(HepsiburadaJsonMapper.InvoiceObservationForPackage(json.RootElement, "pkg-9"));
        Assert.Null(HepsiburadaJsonMapper.InvoiceStatus(json.RootElement));
    }

    [Fact]
    public void MissingInvoiceMapperReadsOrderPackageAndCurrentStatus()
    {
        using var json = JsonDocument.Parse("""
            {"data":{"items":[{"orderNumber":"HB-100","packageNumber":"PKG-9","status":"Delivered"}],"totalCount":1}}
            """);

        var result = HepsiburadaJsonMapper.MissingInvoicePackages(json.RootElement);

        Assert.Equal(1, result.TotalCount);
        Assert.Equal(new RemoteMissingInvoicePackage("HB-100", "PKG-9", "Delivered"), Assert.Single(result.Items));
    }

    [Fact]
    public void MissingInvoiceMapperReadsPluralOrderNumbers()
    {
        using var json = JsonDocument.Parse("""
            {"data":{"items":[{"orderNumbers":["HB-100","HB-101"],"packageNumber":"PKG-9","status":"Delivered"}],"totalCount":1}}
            """);

        var result = HepsiburadaJsonMapper.MissingInvoicePackages(json.RootElement);

        Assert.Equal(
            [new RemoteMissingInvoicePackage("HB-100", "PKG-9", "Delivered"), new RemoteMissingInvoicePackage("HB-101", "PKG-9", "Delivered")],
            result.Items);
    }

    [Fact]
    public async Task HepsiburadaReturnWriteRemainsAuthGatedAndReasonsAreAvailable()
    {
        var adapter = new HepsiburadaHttpClient(
            null!,
            null!,
            Options.Create(new HepsiburadaOptions()),
            TimeProvider.System,
            new ConfigurationBuilder().Build(),
            NullLogger<HepsiburadaHttpClient>.Instance);

        var returnAction = await adapter.ExecuteAsync(null!, new ReturnActionCommand("claim-1", [], "APPROVE", null, null, []), CancellationToken.None);
        var preApprovalAction = await adapter.ExecuteAsync(null!, new ReturnActionCommand("claim-1", [], "PREAPPROVAL_CONFIRM", null, null, []), CancellationToken.None);
        var reasons = await adapter.IssueReasonsAsync(null!, CancellationToken.None);
        var packageAction = await adapter.ExecutePackageActionAsync(null!, new PackageActionCommand("package-1", "SHIP", "{}"), CancellationToken.None);
        var label = await adapter.GetCommonLabelAsync(null!, "tracking", CancellationToken.None);

        Assert.Equal(AdapterErrorClass.NotSupported, returnAction.Error!.Class);
        Assert.Equal(AdapterErrorClass.NotSupported, preApprovalAction.Error!.Class);
        Assert.True(reasons.IsSuccess);
        Assert.Contains(reasons.Value!, reason => reason.Id == "ProductNotDefective");
        Assert.Equal(AdapterErrorClass.NotSupported, packageAction.Error!.Class);
        Assert.Equal(AdapterErrorClass.NotSupported, label.Error!.Class);
    }

    private static HepsiburadaHttpClient CreateReadOnlyHepsiburadaClient(HttpMessageHandler handler) => new(
        new CapturingHttpClientFactory(handler),
        null!,
        Options.Create(new HepsiburadaOptions { AuthenticationMode = "BASIC" }),
        TimeProvider.System,
        new ConfigurationBuilder().Build(),
        NullLogger<HepsiburadaHttpClient>.Instance);

    private sealed class CapturingHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class CapturingHttpHandler(string responseBody) : HttpMessageHandler
    {
        public List<(string Method, Uri Uri, string? AuthorizationScheme)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method.Method, request.RequestUri!, request.Headers.Authorization?.Scheme));
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(responseBody, System.Text.Encoding.UTF8, "application/json")
            });
        }
    }

    [Theory]
    [InlineData("""{"items":[{"merchantId":"62201BF1-2E64"},{"merchantId":"62201bf1-2e64"}]}""", null)]
    [InlineData("""{"items":[{"merchantId":"62201bf1-2e64"},{"merchantId":"dc6cb4f6-931c"}]}""", "dc6cb4f6-931c")]
    [InlineData("""{"claimNumber":"1","MerchantId":"dc6cb4f6-931c"}""", "dc6cb4f6-931c")]
    [InlineData("""{"orderNumber":"1"}""", null)]
    [InlineData("not json", null)]
    public void AWebhookOfAnotherMerchantIsToldApart(string body, string? expected) =>
        Assert.Equal(expected, MarketplaceHub.Infrastructure.Persistence.MarketplaceWebhookService.ForeignMerchant(body, "62201bf1-2e64"));
}
