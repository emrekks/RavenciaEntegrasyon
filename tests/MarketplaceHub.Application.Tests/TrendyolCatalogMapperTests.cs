using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Adapters.Trendyol.Mapping;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class TrendyolCatalogMapperTests
{
    [Fact]
    public void ShipmentPackageLookup_MapsCargoForTheRequestedPackageOnly()
    {
        const string json = """
        {
          "content": [
            {
              "shipmentPackageId": 4050000001,
              "orderNumber": "11400000002", "orderDate": 1782998302000, "currencyCode": "TRY",
              "customerFirstName": "Leyla",
              "status": "Delivered",
              "lastModifiedDate": 1786454029672,
              "cargoTrackingNumber": 62700000000001,
              "cargoProviderName": "hepsiJET",
              "shipmentAddress": { "firstName": "Leyla", "city": "Istanbul" },
              "lines": []
            },
            {
              "shipmentPackageId": 4050000002,
              "orderNumber": "11400000003", "orderDate": 1782998302000, "currencyCode": "TRY",
              "status": "Delivered",
              "lastModifiedDate": 1786454029672,
              "cargoTrackingNumber": 7340000000000001,
              "cargoProviderName": "PTT",
              "lines": []
            }
          ],
          "page": 0,
          "totalPages": 1
        }
        """;

        var package = TrendyolJsonMapper.ShipmentPackage(json, "4050000001");

        Assert.NotNull(package);
        Assert.Equal("11400000002", package.ExternalOrderId);
        Assert.Equal("4050000001", package.Package.ExternalPackageId);
        Assert.Equal("hepsiJET", package.Package.CargoProviderExternalId);
        Assert.Equal("62700000000001", package.Package.CargoTrackingNumber);
        Assert.NotNull(package.OrderSnapshot);
        Assert.Contains("Leyla", package.OrderSnapshot.CustomerSnapshotJson);
        Assert.Contains("Istanbul", package.OrderSnapshot.ShipmentAddressSnapshotJson);
        Assert.Null(TrendyolJsonMapper.ShipmentPackage(json, "not-a-package"));
    }

    [Fact]
    public void ShipmentPackageSelection_PrefersCargoFromFallbackReadWhenPreferredReadOmitsIt()
    {
        static RemoteOrderPackage Package(string? provider, string? trackingNumber) => new(
            "order-1",
            new RemotePackage("package-1", null, "Delivered", DateTimeOffset.UnixEpoch, provider, trackingNumber, []));

        var orderV2 = Package(null, null);
        var fallback = Package("hepsiJET", "62700000000001");
        var orderV2WithCargo = Package("PTT", "7340000000000001");

        Assert.Same(fallback, TrendyolJsonMapper.PreferShipmentPackageWithCargo(orderV2, fallback));
        Assert.Same(orderV2WithCargo, TrendyolJsonMapper.PreferShipmentPackageWithCargo(orderV2WithCargo, fallback));
    }

    [Fact]
    public void ShipmentPackageSelection_MergesInvoiceObservationFromTheOtherRead()
    {
        static RemoteOrderPackage Package(string? provider, string? trackingNumber, RemotePackageInvoiceObservation? invoice) => new(
            "order-1",
            new RemotePackage("package-1", null, "Delivered", DateTimeOffset.UnixEpoch, provider, trackingNumber, [], Invoice: invoice));

        var v2 = Package(null, null, new("Invoiced", "INV-42", null, DateTimeOffset.UnixEpoch.AddHours(2)));
        var fallback = Package("hepsiJET", "62700000000001", new("NotInvoiced", null, null, DateTimeOffset.UnixEpoch.AddHours(1)));

        var merged = TrendyolJsonMapper.PreferShipmentPackageWithCargo(v2, fallback);

        Assert.NotNull(merged);
        Assert.Equal("hepsiJET", merged.Package.CargoProviderExternalId);
        Assert.Equal("62700000000001", merged.Package.CargoTrackingNumber);
        Assert.Equal("Invoiced", merged.Package.Invoice?.RawStatus);
        Assert.Equal("INV-42", merged.Package.Invoice?.InvoiceNumber);
    }

    [Fact]
    public void ReturnClaimProjection_IsMarkedAsNonAuthoritativeUntilOrderReadback()
    {
        const string payload = """
        {
          "orderNumber": "11300000001", "currencyCode": "TRY",
          "claimId": "claim-1",
          "orderDate": 1782998302000,
          "claimDate": 1783069920000,
          "orderOutboundPackageId": "3960000001"
        }
        """;

        var projection = TrendyolJsonMapper.OrderFromReturnClaim(payload);

        Assert.NotNull(projection);
        Assert.Equal(DateTimeOffset.UnixEpoch, projection.LastModifiedAt);
        Assert.True(TrendyolJsonMapper.IsReturnClaimReadModelSnapshot(projection.CustomerSnapshotJson));
        Assert.True(TrendyolJsonMapper.IsReturnClaimReadModelSnapshot("""{"claimId":"claim-1","claimDate":"2026-07-03T09:12:00Z","orderOutboundPackageId":"3960000001"}"""));
        Assert.False(TrendyolJsonMapper.IsReturnClaimReadModelSnapshot("""{"customerFirstName":"Ada","customerLastName":"Yılmaz"}"""));
        // The claim names no storefront: unknown, not TR.
        Assert.Null(projection.StoreFrontCode);
    }

    // getClaims is read without a storefront header; a storefront the claim names itself builds the order in it.
    [Theory]
    [InlineData("\"orderCountryCode\": \"sa\",", "SA")]
    [InlineData("\"storeFrontCode\": \"AZ\",", "AZ")]
    [InlineData("\"orderCountryCode\": \"TR\",", "TR")]
    [InlineData("\"orderCountryCode\": \"XX\",", null)]
    [InlineData("", null)]
    public void ReturnClaimProjection_TakesTheStorefrontTheClaimNames(string field, string? expected)
    {
        var payload = $$"""
        {
          {{field}}
          "orderNumber": "11300000001", "currencyCode": "TRY",
          "claimId": "claim-1",
          "orderDate": 1782998302000,
          "claimDate": 1783069920000,
          "orderOutboundPackageId": "3960000001"
        }
        """;

        var projection = TrendyolJsonMapper.OrderFromReturnClaim(payload);

        Assert.NotNull(projection);
        Assert.Equal(expected, projection.StoreFrontCode);
    }

    // ADAPTOR-TY-HB-1: a line without a readable price is not priced 0 and an unknown currency is not taken as lira; the
    // claim builds no order. getClaims sends no currency at all: lira.
    [Theory]
    [InlineData("\"price\": 499,", "", true, "TRY")]
    [InlineData("", "", false, null)]
    [InlineData("\"price\": \"499,50\",", "", false, null)]
    [InlineData("\"price\": 499,", "\"currencyCode\": \"XX1\",", false, null)]
    [InlineData("\"price\": 499,", "\"currencyCode\": \"TL\",", true, "TRY")]
    public void ReturnClaimProjection_GuessesNeitherPriceNorCurrency(string price, string currency, bool built, string? expectedCurrency)
    {
        var payload = $$"""
        {
          {{currency}}
          "orderNumber": "11600000003", "claimId": "claim-2",
          "orderDate": 1782998302000, "claimDate": 1783069920000,
          "items": [{
            "orderLine": { "id": 502, {{price}} "merchantSku": "SKU-2", "productName": "Kazak" },
            "claimItems": [{ "id": "ci-2", "orderLineItemId": 902 }]
          }]
        }
        """;

        var projection = TrendyolJsonMapper.OrderFromReturnClaim(payload);

        Assert.Equal(built, projection is not null);
        Assert.Equal(expectedCurrency, projection?.Currency);
        if (projection is not null) Assert.Equal(499m, Assert.Single(projection.Lines).UnitPrice);
    }

    [Fact]
    public void ReturnClaimMark_IsAddedToAReadCustomerSnapshot()
    {
        var marked = TrendyolJsonMapper.WithReturnClaimReadModelMark("""{"customerFirstName":"Ada"}""");

        Assert.True(TrendyolJsonMapper.IsReturnClaimReadModelSnapshot(marked));
        Assert.Contains("Ada", marked, StringComparison.Ordinal);
        Assert.Equal(marked, TrendyolJsonMapper.WithReturnClaimReadModelMark(marked));
    }

    [Theory]
    [InlineData("UNDELIVERED", "UnDelivered", 0)]
    [InlineData("NOT_FIT", "Delivered", 1)]
    public void ReturnClaimProjection_KeepsAnUndeliveredPackageOutOfDelivered(string reasonCode, string expectedStatus, int expectedDelivered)
    {
        var payload = $$"""
        {
          "orderNumber": "11600000002", "currencyCode": "TRY",
          "claimId": "claim-1",
          "orderDate": 1782998302000,
          "claimDate": 1783069920000,
          "lastModifiedDate": 1783069920000,
          "orderOutboundPackageId": "3960000001",
          "items": [{
            "orderLine": { "id": 501, "barcode": "869000000701", "merchantSku": "SKU-1", "productName": "Kazak", "price": 499, "vatRate": 10 },
            "claimItems": [{ "id": "ci-1", "orderLineItemId": 901, "customerClaimItemReason": { "code": "{{reasonCode}}", "name": "Neden" } }]
          }]
        }
        """;

        var projection = TrendyolJsonMapper.OrderFromReturnClaim(payload);

        Assert.NotNull(projection);
        var package = Assert.Single(projection.Packages);
        Assert.Equal(expectedStatus, package.RawStatus);
        Assert.All(projection.Lines, line => Assert.Equal(expectedStatus, line.RawStatus));
        var allocation = Assert.Single(package.Allocations);
        Assert.Equal(expectedDelivered, allocation.DeliveredQuantity);
    }

    [Fact]
    public void PendingApprovalProductResponse_MapsFlatVariantAsPendingCatalogRow()
    {
        const string json = """
        {
          "content": [
            {
              "productMainId": "MODEL-PENDING-1",
              "status": "pendingApproval",
              "title": "Onay bekleyen ürün",
              "description": "Açıklama",
              "brand": { "id": 17, "name": "Ravencia" },
              "category": { "id": 28, "name": "Triko" },
              "barcode": "869000000701",
              "stockCode": "MODEL-PENDING-1-M",
              "quantity": 4,
              "listPrice": 599,
              "salePrice": 499,
              "media": [{ "url": "https://cdn.example.test/pending.jpg" }],
              "attributes": [
                { "attributeName": "Renk", "attributeValue": "Bordo" },
                { "attributeName": "Beden", "attributeValue": "M" }
              ]
            }
          ],
          "page": 0,
          "size": 100,
          "totalPages": 1,
          "totalElements": 1
        }
        """;

        var result = TrendyolJsonMapper.PendingApprovalCatalogProducts(json);

        var product = Assert.Single(result.Items);
        Assert.True(product.IsPendingApproval);
        Assert.Equal("MODEL-PENDING-1", product.ExternalProductId);
        Assert.Equal("MODEL-PENDING-1", product.ProductMainId);
        var variant = Assert.Single(product.Variants);
        Assert.Equal("869000000701", variant.ExternalVariantId);
        Assert.Equal("MODEL-PENDING-1-M", variant.Sku);
        Assert.Equal("Bordo", variant.Options["Renk"]);
        Assert.Equal("M", variant.Options["Beden"]);
        Assert.Equal(4m, variant.StockQuantity);
        Assert.Equal(499m, variant.SalePrice);
    }

    [Fact]
    // Owner, 14 Nov 2026: rejected products are imported too (live: the unapproved list held "rejected=6" only), with
    // the state and reasons Trendyol gave; a row without a known state or without reasons gets none made up.
    public void UnapprovedList_KeepsEveryRow_WithItsApprovalStateAndRejectionReasons()
    {
        const string json = """
        {
          "content": [
            { "productMainId": "M-1", "status": "pendingApproval", "title": "A", "barcode": "B1", "stockCode": "S1" },
            { "productMainId": "M-2", "status": "rejected", "title": "B", "barcode": "B2", "stockCode": "S2",
              "rejectReasonDetails": [
                { "rejectReason": "Hatalı Marka Bilgisi", "rejectReasonDetail": "Uzun açıklama" },
                { "rejectReason": "", "rejectReasonDetail": "Zorunlu özellik değeri eksik." },
                { "rejectReason": "Hatalı Marka Bilgisi" }
              ] },
            { "productMainId": "M-3", "title": "C", "barcode": "B3", "stockCode": "S3" },
            { "productMainId": "M-4", "status": "rejected", "title": "D", "barcode": "B4", "stockCode": "S4", "rejectReasonDetails": [] }
          ],
          "page": 0, "size": 100, "totalPages": 1, "totalElements": 4
        }
        """;

        var result = TrendyolJsonMapper.PendingApprovalCatalogProducts(json);

        Assert.Equal(["M-1", "M-2", "M-3", "M-4"], result.Items.Select(item => item.ExternalProductId).ToArray());
        Assert.All(result.Items, item => Assert.True(item.IsPendingApproval));
        Assert.Equal(new string?[] { "PENDING_APPROVAL", "REJECTED", null, "REJECTED" }, result.Items.Select(item => item.ApprovalStatus).ToArray());
        Assert.Equal(new string?[] { null, "Hatalı Marka Bilgisi · Zorunlu özellik değeri eksik.", null, null }, result.Items.Select(item => item.RejectionReason).ToArray());
        Assert.False(result.HasMore);
        Assert.Equal("(none)=1, pendingApproval=1, rejected=2", TrendyolJsonMapper.UnapprovedStatusCounts(json));
        // The approved list carries no approval state.
        Assert.Null(TrendyolJsonMapper.CatalogProducts("""{ "content": [ { "contentId": 1, "productMainId": "M-9", "title": "E", "status": "rejected", "variants": [ { "variantId": 2, "barcode": "B9", "stockCode": "S9" } ] } ], "totalPages": 1 }""").Items.Single().ApprovalStatus);
        Assert.Equal("none", TrendyolJsonMapper.UnapprovedStatusCounts("""{ "content": [], "totalElements": 0 }"""));
    }

    [Fact]
    public void RepeatedVariants_NamesEveryCopyOfAVariantIdReadTwiceOnOnePage()
    {
        const string json = """
        { "content": [
          { "contentId": 817180140, "lastModifiedDate": 100, "variants": [
            { "variantId": 1090743888, "barcode": "0066K01016", "archived": false, "onSale": false, "stock": { "quantity": 0 }, "sellerModifiedDate": 10 },
            { "variantId": 1090743889, "barcode": "B-L", "stock": { "quantity": 0 } } ] },
          { "contentId": 817180141, "lastModifiedDate": 90, "variants": [
            { "variantId": 1090743888, "barcode": "OTHER", "archived": true, "onSale": false, "stock": { "quantity": 1 }, "sellerModifiedDate": 9 } ] }
        ], "totalPages": 1 }
        """;
        Assert.Equal("1 variantIds, 1 extra copies: 1090743888/817180140/0066K01016/False/False/0/100/10 | 1090743888/817180141/OTHER/True/False/1/90/9",
            TrendyolJsonMapper.RepeatedVariants(json));
        Assert.Null(TrendyolJsonMapper.RepeatedVariants("""{ "content": [ { "contentId": 1, "variants": [ { "variantId": 2, "barcode": "B" }, { "variantId": 3, "barcode": "C" } ] } ] }"""));
    }

    [Theory]
    [InlineData("REJECTED", "UNKNOWN", "REJECTED")]
    [InlineData("REJECTED,REJECTED", "UNKNOWN", "REJECTED")]
    [InlineData("APPROVAL_PENDING", "UNKNOWN", "APPROVAL_PENDING")]
    [InlineData("APPROVAL_PENDING,UNKNOWN", "UNKNOWN", "APPROVAL_PARTIAL_PENDING")]
    [InlineData("REJECTED,UNKNOWN", "UNKNOWN", "PARTIAL_REJECTED")]
    [InlineData("REJECTED,APPROVAL_PENDING", "UNKNOWN", "APPROVAL_PARTIAL_PENDING")]
    [InlineData("UNKNOWN", "REJECTED", "UNKNOWN")]
    [InlineData("UNKNOWN", "LIVE", "LIVE")]
    public void ImportedApprovalState_ProfileFollowsItsListings(string listings, string current, string expected) =>
        Assert.Equal(expected, MarketplaceHub.Infrastructure.Persistence.ImportedApprovalStates.ProfileStatus(listings.Split(','), current));

    [Fact]
    public void ReturnClaim_ReadsScalarCargoProvider()
    {
        const string json = """
        {
          "content": [
            {
              "claimId": "claim-ptt-1",
              "orderNumber": "11500000004", "orderDate": 1782998302000, "currencyCode": "TRY",
              "claimItemStatus": { "name": "WaitingInAction" },
              "cargoProvider": "PTT",
              "cargoSenderNumber": "PTT-123456789",
              "lastModifiedDate": 1789890000000,
              "items": []
            }
          ],
          "page": 0,
          "totalPages": 1
        }
        """;

        var claim = Assert.Single(TrendyolJsonMapper.Returns(json).Items);

        Assert.Equal("PTT", claim.CargoProviderName);
        Assert.Equal("PTT-123456789", claim.CargoTrackingNumber);
    }

    [Fact]
    public void WaitingInActionReturn_UsesDocumentedFortyEightHourAutoAcceptanceWindow()
    {
        const string json = """
        {
          "content": [{
            "claimId": "claim-waiting-action-1",
            "orderNumber": "11500000004", "orderDate": 1782998302000, "currencyCode": "TRY",
            "claimItemStatus": { "name": "WaitingInAction" },
            "lastModifiedDate": 1789890000000,
            "items": []
          }],
          "page": 0,
          "totalPages": 1
        }
        """;

        var claim = Assert.Single(TrendyolJsonMapper.Returns(json).Items);

        Assert.Equal(claim.LastModifiedAt!.Value.AddHours(48), claim.ActionDueAt);
        Assert.True(claim.ActionDueAtEstimated);
    }

    [Fact]
    public void WaitingInActionReturn_PrefersProviderAutoAcceptanceDate()
    {
        const string json = """
        {
          "content": [{
            "claimId": "claim-waiting-action-due-1",
            "orderNumber": "11500000004", "orderDate": 1782998302000, "currencyCode": "TRY",
            "claimItemStatus": { "name": "WaitingInAction" },
            "lastModifiedDate": 1789890000000,
            "autoApproveDate": 1789980000000,
            "items": []
          }],
          "page": 0,
          "totalPages": 1
        }
        """;

        var claim = Assert.Single(TrendyolJsonMapper.Returns(json).Items);

        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1789980000000), claim.ActionDueAt);
        Assert.False(claim.ActionDueAtEstimated);
    }

    [Fact]
    public void ReturnClaim_UsesSevenDayClaimDateDeadlineWhenPlatformOmitsAutoApproveDate()
    {
        const string json = """
        {
          "content": [{
            "claimId": "claim-rejected-with-deadline-1",
            "orderNumber": "11500000004", "orderDate": 1782998302000, "currencyCode": "TRY",
            "claimItemStatus": { "name": "Rejected" },
            "claimDate": 1789980000000,
            "lastModifiedDate": 1790152800000,
            "items": []
          }],
          "page": 0,
          "totalPages": 1
        }
        """;

        var claim = Assert.Single(TrendyolJsonMapper.Returns(json).Items);

        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1789980000000).AddDays(7), claim.ActionDueAt);
        Assert.True(claim.ActionDueAtEstimated);
    }

    [Fact]
    public void ReturnClaim_ReadsRejectedReturnPackageCargo()
    {
        const string json = """
        {
          "content": [
            {
              "claimId": "claim-rejected-package-1",
              "orderNumber": "11500000005", "orderDate": 1782998302000, "currencyCode": "TRY",
              "claimItemStatus": { "name": "Accepted" },
              "rejectedPackageInfo": {
                "cargoProviderName": "PTT Kargo Marketplace",
                "cargoTrackingNumber": 7340000000000001,
                "cargoTrackingLink": "https://tracking.example.test/7340000000000001"
              },
              "lastModifiedDate": 1789890000000,
              "items": []
            }
          ],
          "page": 0,
          "totalPages": 1
        }
        """;

        var claim = Assert.Single(TrendyolJsonMapper.Returns(json).Items);

        Assert.Equal("PTT Kargo Marketplace", claim.CargoProviderName);
        Assert.Equal("7340000000000001", claim.CargoTrackingNumber);
        Assert.Equal("https://tracking.example.test/7340000000000001", claim.CargoTrackingLink);
    }

    [Fact]
    public void RejectedReturnClaim_PrefersRejectedPackageCargoOverRootAndExchangeCargo()
    {
        const string json = """
        {
          "content": [
            {
              "claimId": "claim-rejected-reship-1",
              "orderNumber": "11600000004", "orderDate": 1782998302000, "currencyCode": "TRY",
              "claimItemStatus": { "name": "Rejected" },
              "cargoProviderName": "PTT Kargo",
              "cargoTrackingNumber": "7340000000000002",
              "rejectedPackageInfo": {
                "cargoProviderName": "Trendyol Express",
                "cargoTrackingNumber": "7330000000000011",
                "cargoTrackingLink": "https://tracking.example.test/7330000000000011"
              },
              "replacementOutboundpackageinfo": {
                "cargoProviderName": "Yurtiçi Kargo",
                "cargoTrackingNumber": "YURTICI-EXCHANGE-1",
                "cargoTrackingLink": "https://tracking.example.test/exchange"
              },
              "items": []
            }
          ],
          "page": 0,
          "totalPages": 1
        }
        """;

        var claim = Assert.Single(TrendyolJsonMapper.Returns(json).Items);

        Assert.Equal("Trendyol Express", claim.CargoProviderName);
        Assert.Equal("7330000000000011", claim.CargoTrackingNumber);
        Assert.Equal("https://tracking.example.test/7330000000000011", claim.CargoTrackingLink);
    }

    // Owner, 18 Nov 2026 (1000000001): the exchange request comes from the claim's explicit data only, the reason code
    // WRONGCHANGEREQUEST only (review, 18 Nov 2026: a replacement package may cover one item, so it makes no whole claim an
    // exchange); any other reason, an unknown code or a replacement block is no known request (null), never a refund.
    [Theory]
    [InlineData("WRONGCHANGEREQUEST", null, "CHANGE")]
    [InlineData("wrongChangeRequest", null, "CHANGE")]
    [InlineData("BIGSIZE", null, null)]
    [InlineData("WRONGITEM", null, null)]
    [InlineData("SOMETHINGNEW", null, null)]
    [InlineData(null, null, null)]
    [InlineData("BIGSIZE", """{ "packageid": 28717254, "items": [] }""", null)]
    [InlineData("BIGSIZE", """{ "items": ["b71461e3-d1a0-4c1d-9a6d-18ecbcb5432d"] }""", null)]
    [InlineData("BIGSIZE", "{}", null)]
    [InlineData("BIGSIZE", """{ "packageid": null, "items": [] }""", null)]
    [InlineData("BIGSIZE", """{ "packageid": 0 }""", null)]
    [InlineData("BIGSIZE", "null", null)]
    public void ReturnClaim_ReadsTheExchangeRequestFromItsCodeOrReplacementPackageOnly(string? reasonCode, string? replacement, string? expected)
    {
        var reason = reasonCode is null ? "" : ", \"customerClaimItemReason\": { \"id\": \"1\", \"name\": \"Sebep\", \"code\": \"" + reasonCode + "\" }";
        var replacementField = replacement is null ? "" : "\"replacementOutboundpackageinfo\": " + replacement + ",";
        var json = $$"""
        {
          "content": [
            {
              "claimId": "claim-exchange-1", "orderNumber": "1000000001", "orderDate": 1782998302000, {{replacementField}}
              "items": [ { "orderLine": { "id": 1, "price": 10 }, "claimItems": [ { "id": "ci-1", "claimItemStatus": { "name": "WaitingInAction" }{{reason}}, "customerNote": "Trendyol Oto Not: değişim" } ] } ]
            }
          ],
          "page": 0, "totalPages": 1
        }
        """;

        var claim = Assert.Single(TrendyolJsonMapper.Returns(json).Items);

        Assert.Equal(expected, claim.CustomerRequest);
        // The claim names no outcome: Trendyol's ResolvedWith comes only from the owner's mark.
        Assert.Null(claim.ResolvedWith);
    }

    // Review, 18 Nov 2026: no "exchange made" is inferred from a claim: a replacement package, Trendyol reason 1851 (from the
    // seller's issue list) or 2006 (Trendyol's analysis) leaves ResolvedWith unknown; only the owner's mark sets it.
    // (The request stays CHANGE from its reason code.)
    [Theory]
    [InlineData("1851", null, null)]
    [InlineData("2006", null, null)]
    [InlineData("451", null, null)]
    [InlineData(null, null, null)]
    [InlineData("451", """{ "packageid": 28717254 }""", null)]
    [InlineData("451", "{}", null)]
    public void ReturnClaim_NeverInfersAMadeExchange(string? trendyolReasonId, string? replacement, string? expected)
    {
        var reason = trendyolReasonId is null ? "" : ", \"trendyolClaimItemReason\": { \"id\": \"" + trendyolReasonId + "\", \"name\": \"Sebep\", \"code\": \"X\" }";
        var replacementField = replacement is null ? "" : "\"replacementOutboundpackageinfo\": " + replacement + ",";
        var json = $$"""
        {
          "content": [
            {
              "claimId": "claim-made-1", "orderNumber": "1000000001", "orderDate": 1782998302000, {{replacementField}}
              "items": [ { "orderLine": { "id": 1, "price": 10 }, "claimItems": [ { "id": "ci-1", "claimItemStatus": { "name": "Rejected" }, "customerClaimItemReason": { "id": "1", "name": "Sebep", "code": "WRONGCHANGEREQUEST" }{{reason}} } ] } ]
            }
          ],
          "page": 0, "totalPages": 1
        }
        """;

        var claim = Assert.Single(TrendyolJsonMapper.Returns(json).Items);

        Assert.Equal(expected, claim.ResolvedWith);
        Assert.Equal("CHANGE", claim.CustomerRequest);
    }

    // Owner, 18 Nov 2026: the exchange package getClaims names (replacementOutboundpackageinfo) is read with its package id
    // and carrier; a block without a package id, an empty one or none is no known package. Whether the claim carried the
    // block at all is reported for the read log.
    [Theory]
    [InlineData("""{ "packageid": 28717254, "cargoProviderName": "Aras Kargo Marketplace", "cargoTrackingNumber": 7260242, "cargoTrackingLink": "https://tracking.example.test/x", "items": ["ci-1"] }""", "28717254", true)]
    [InlineData("""{ "packageid": 0 }""", null, true)]
    [InlineData("""{ "items": ["ci-1"] }""", null, true)]
    [InlineData("{}", null, true)]
    [InlineData("null", null, true)]
    [InlineData(null, null, false)]
    public void ReturnClaim_ReadsTheExchangePackageItNames(string? replacement, string? packageId, bool present)
    {
        var replacementField = replacement is null ? "" : "\"replacementOutboundpackageinfo\": " + replacement + ",";
        var json = $$"""
        {
          "content": [
            {
              "claimId": "claim-pkg-1", "orderNumber": "1000000001", "orderDate": 1782998302000, {{replacementField}}
              "items": [ { "orderLine": { "id": 1, "price": 10 }, "claimItems": [ { "id": "ci-1", "claimItemStatus": { "name": "Rejected" }, "customerClaimItemReason": { "id": "1", "name": "Sebep", "code": "WRONGCHANGEREQUEST" } } ] } ]
            }
          ],
          "page": 0, "totalPages": 1
        }
        """;

        var claim = Assert.Single(TrendyolJsonMapper.Returns(json).Items);

        Assert.Equal(packageId, claim.ReplacementPackage?.PackageId);
        Assert.Equal(present, claim.ReplacementInfoPresent);
        if (packageId is not null)
            Assert.Equal(("Aras Kargo Marketplace", "7260242", "https://tracking.example.test/x"), (claim.ReplacementPackage!.CargoProviderName, claim.ReplacementPackage.CargoTrackingNumber, claim.ReplacementPackage.CargoTrackingLink));
        // The request still comes from the reason code alone; no outcome is inferred.
        Assert.Equal(("CHANGE", (string?)null), (claim.CustomerRequest, claim.ResolvedWith));
    }

    [Fact]
    public void ReturnClaim_ReadsNestedReturnPackageCargoProviderObject()
    {
        const string json = """
        {
          "content": [
            {
              "claimId": "claim-return-package-1",
              "orderNumber": "11500000005", "orderDate": 1782998302000, "currencyCode": "TRY",
              "claimItemStatus": { "name": "Accepted" },
              "returnPackageInfo": {
                "cargoProvider": { "name": "PTT Kargo" },
                "cargoTrackingNumber": "7340000000000001"
              },
              "lastModifiedDate": 1789890000000,
              "items": []
            }
          ],
          "page": 0,
          "totalPages": 1
        }
        """;

        var claim = Assert.Single(TrendyolJsonMapper.Returns(json).Items);

        Assert.Equal("PTT Kargo", claim.CargoProviderName);
        Assert.Equal("7340000000000001", claim.CargoTrackingNumber);
    }

    [Fact]
    public void CatalogImportOrdering_KeysVariantsOfOneModelTogether()
    {
        static RemoteCatalogProduct Product(string externalId, string modelId, string sku) => new(
            externalId,
            modelId,
            modelId,
            "",
            null,
            null,
            null,
            null,
            [],
            [new RemoteCatalogVariant(sku, sku, null, modelId, new Dictionary<string, string>(), false, null, null, null, null, null, "{}")],
            "{}");

        Assert.Equal("model-a", CatalogImportOrdering.ModelKey(Product("content-2", "model-a", "model-a-red")));
        Assert.Equal("model-a", CatalogImportOrdering.ModelKey(Product("content-3", "model-a", "model-a-blue")));
        Assert.Equal("model-b", CatalogImportOrdering.ModelKey(Product("content-9", "model-b", "model-b-small")));
    }

    // 26 Oct 2026: a new panel product takes the date Trendyol created it, so the catalog lists the last added first.
    [Fact]
    public void CatalogImportOrdering_ReadsTheMarketplaceCreationDate()
    {
        static RemoteCatalogProduct Product(string raw) => new("content-1", "model-a", "model-a", "", null, null, null, null, [], [], raw);
        var now = new DateTimeOffset(2026, 10, 26, 12, 0, 0, TimeSpan.Zero);

        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1752750576851), CatalogImportOrdering.RemoteCreatedAt(Product("""{"contentId":957673249,"creationDate":1752750576851}"""), now));
        Assert.Null(CatalogImportOrdering.RemoteCreatedAt(Product("""{"contentId":957673249}"""), now));
        Assert.Null(CatalogImportOrdering.RemoteCreatedAt(Product("""{"creationDate":"dün"}"""), now));
        Assert.Null(CatalogImportOrdering.RemoteCreatedAt(Product("""{"creationDate":4102444800000}"""), now));
        Assert.Null(CatalogImportOrdering.RemoteCreatedAt(Product("not json"), now));
    }

    [Fact]
    public void ApprovedProductResponse_PreservesParentVariantsPricesStockAndOptions()
    {
        const string json = """
        {
          "totalPages": 1,
          "page": 0,
          "size": 100,
          "nextPageToken": null,
          "content": [
            {
              "contentId": 800001,
              "productMainId": "PRODUCT-001",
              "title": "Test tişört",
              "description": "Açıklama",
              "brand": { "id": 42, "name": "Ravencia" },
              "category": { "id": 99, "name": "Giyim" },
              "images": [
                { "url": "https://cdn.example.test/products/test-front.jpg" },
                { "url": "https://cdn.example.test/products/test-back.jpg" }
              ],
              "attributes": [
                { "attributeName": "Cinsiyet", "attributeValue": "Unisex" }
              ],
              "variants": [
                {
                  "variantId": 810001,
                  "barcode": "869000000001",
                  "stockCode": "SKU-001-S",
                  "attributes": [
                    { "attributeName": "Beden", "attributeValue": "S" },
                    { "attributeName": "Renk", "attributeValue": "Siyah" }
                  ],
                  "stock": { "quantity": 7 },
                  "price": { "currency": "TRY", "salePrice": 149.90, "listPrice": 199.90 },
                  "vatRate": 20,
                  "archived": false
                },
                {
                  "variantId": 810002,
                  "barcode": "869000000002",
                  "stockCode": "SKU-001-M",
                  "attributes": [
                    { "attributeName": "Beden", "attributeValue": "M" },
                    { "attributeName": "Renk", "attributeValue": "Siyah" }
                  ],
                  "stock": { "quantity": 3 },
                  "price": { "currency": "TRY", "salePrice": 159.90, "listPrice": 209.90 },
                  "vatRate": 20,
                  "archived": false
                }
              ]
            }
          ]
        }
        """;

        var result = TrendyolJsonMapper.CatalogProducts(json);

        var product = Assert.Single(result.Items);
        Assert.Equal("800001", product.ExternalProductId);
        Assert.Equal("PRODUCT-001", product.ProductMainId);
        Assert.Equal(2, product.Variants.Count);
        Assert.Equal(new[] { "https://cdn.example.test/products/test-front.jpg", "https://cdn.example.test/products/test-back.jpg" }, product.ImageUrls);
        Assert.Equal("Ravencia", product.BrandName);
        Assert.Equal("Giyim", product.CategoryName);

        var small = Assert.Single(product.Variants, variant => variant.Sku == "SKU-001-S");
        Assert.Equal("869000000001", small.Barcode);
        Assert.Equal("S", small.Options["Beden"]);
        Assert.Equal("Siyah", small.Options["Renk"]);
        Assert.Equal("Unisex", small.Options["Cinsiyet"]);
        Assert.Equal(7m, small.StockQuantity);
        Assert.Equal(149.90m, small.SalePrice);
        Assert.Equal(199.90m, small.ListPrice);
        Assert.Equal("TRY", small.Currency);
    }

    [Fact]
    public void CatalogProductResponse_MapsVariantImagesAndPreservesOrderedUniqueUrls()
    {
        const string json = """
        {
          "content": [
            {
              "contentId": 800002,
              "productMainId": "PRODUCT-002",
              "title": "Görselli ürün",
              "images": [
                { "url": "https://cdn.example.test/shared.jpg" },
                { "url": "https://cdn.example.test/product.jpg" },
                { "url": "https://cdn.example.test/shared.jpg" }
              ],
              "variants": [
                {
                  "variantId": 820001,
                  "stockCode": "SKU-002-S",
                  "images": [
                    "https://cdn.example.test/shared.jpg",
                    { "url": "https://cdn.example.test/variant-s-front.jpg" },
                    { "imageUrl": "https://cdn.example.test/variant-s-back.jpg" }
                  ]
                },
                {
                  "variantId": 820002,
                  "stockCode": "SKU-002-M",
                  "imageUrl": "https://cdn.example.test/variant-m-front.jpg"
                }
              ]
            }
          ]
        }
        """;

        var result = TrendyolJsonMapper.CatalogProducts(json);
        var product = Assert.Single(result.Items);
        var small = Assert.Single(product.Variants, variant => variant.Sku == "SKU-002-S");
        var medium = Assert.Single(product.Variants, variant => variant.Sku == "SKU-002-M");

        Assert.Equal(
            new[]
            {
                "https://cdn.example.test/shared.jpg",
                "https://cdn.example.test/product.jpg",
                "https://cdn.example.test/variant-s-front.jpg",
                "https://cdn.example.test/variant-s-back.jpg",
                "https://cdn.example.test/variant-m-front.jpg"
            },
            product.ImageUrls);
        Assert.Equal(
            new[]
            {
                "https://cdn.example.test/shared.jpg",
                "https://cdn.example.test/variant-s-front.jpg",
                "https://cdn.example.test/variant-s-back.jpg"
            },
            small.ImageUrls);
        Assert.Equal(new[] { "https://cdn.example.test/variant-m-front.jpg" }, medium.ImageUrls);
    }

    [Fact]
    public void ApprovedProductResponse_UsesOneRepresentativeImagePerColorAcrossSizeVariants()
    {
        const string json = """
        {
          "content": [{
            "contentId": 800004,
            "productMainId": "PRODUCT-004",
            "title": "Haki kazak",
            "images": [
              { "url": "https://cdn.example.test/haki-front.jpg" },
              { "url": "https://cdn.example.test/haki-back.jpg" }
            ],
            "attributes": [
              { "attributeName": "Renk", "attributeValue": "Haki" }
            ],
            "variants": [
              {
                "variantId": 840001,
                "barcode": "869000000041",
                "stockCode": "SKU-004-S",
                "attributes": [{ "attributeName": "Beden", "attributeValue": "S" }]
              },
              {
                "variantId": 840002,
                "barcode": "869000000042",
                "stockCode": "SKU-004-M",
                "attributes": [{ "attributeName": "Beden", "attributeValue": "M" }]
              }
            ]
          }]
        }
        """;

        var product = Assert.Single(TrendyolJsonMapper.CatalogProducts(json).Items);
        var small = Assert.Single(product.Variants, variant => variant.Sku == "SKU-004-S");
        var medium = Assert.Single(product.Variants, variant => variant.Sku == "SKU-004-M");
        Assert.Equal("Haki", small.Options["Renk"]);
        Assert.Equal(new[] { "https://cdn.example.test/haki-front.jpg", "https://cdn.example.test/haki-back.jpg" }, small.ImageUrls);
        Assert.Empty(medium.ImageUrls!);
        Assert.Equal(new[] { "https://cdn.example.test/haki-front.jpg", "https://cdn.example.test/haki-back.jpg" }, product.ImageUrls);
    }

    // Live 20 Oct 2026: Trendyol carries the desi as each variant's dimensionalWeight and answers 0 when the
    // seller never entered one.
    [Fact]
    public void CatalogProductResponse_ReadsTheVariantDesiAndTreatsZeroAsMissing()
    {
        const string json = """
        {
          "content": [{
            "contentId": 800006,
            "title": "Desili ürün",
            "variants": [
              { "variantId": 860001, "stockCode": "SKU-006-S", "dimensionalWeight": 3.5 },
              { "variantId": 860002, "stockCode": "SKU-006-M", "dimensionalWeight": 0 },
              { "variantId": 860003, "stockCode": "SKU-006-L" }
            ]
          }]
        }
        """;

        var product = Assert.Single(TrendyolJsonMapper.CatalogProducts(json).Items);

        Assert.Equal(3.5m, Assert.Single(product.Variants, x => x.Sku == "SKU-006-S").Desi);
        Assert.Null(Assert.Single(product.Variants, x => x.Sku == "SKU-006-M").Desi);
        Assert.Null(Assert.Single(product.Variants, x => x.Sku == "SKU-006-L").Desi);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("0", null)]
    [InlineData("-2", null)]
    [InlineData("10001", null)]
    [InlineData("2.345", "2.35")]
    [InlineData("1", "1")]
    public void ImportedDesi_KeepsOnlyARealMeasurement(string? value, string? expected) =>
        Assert.Equal(expected is null ? null : decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture),
            ImportedDesi.From(value is null ? null : decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture)));

    [Fact]
    public void CatalogProductResponse_AssociatesTopLevelColorImagesWithMatchingVariants()
    {
        const string json = """
        {
          "content": [{
            "contentId": 800003,
            "title": "Renkli ürün",
            "images": [
              { "variantId": 830001, "link": "https://cdn.example.test/red.jpg" },
              { "variantId": 830002, "url": "https://cdn.example.test/blue.jpg" }
            ],
            "variants": [
              { "variantId": 830001, "stockCode": "SKU-003-RED" },
              { "variantId": 830002, "stockCode": "SKU-003-BLUE" }
            ]
          }]
        }
        """;

        var product = Assert.Single(TrendyolJsonMapper.CatalogProducts(json).Items);

        Assert.Equal(new[] { "https://cdn.example.test/red.jpg" }, Assert.Single(product.Variants, x => x.Sku == "SKU-003-RED").ImageUrls);
        Assert.Equal(new[] { "https://cdn.example.test/blue.jpg" }, Assert.Single(product.Variants, x => x.Sku == "SKU-003-BLUE").ImageUrls);
    }

    [Fact]
    public void CatalogProductResponse_SkipsAdditionalSizesForTheSameColorAndKeepsNextColor()
    {
        const string json = """
        {
          "content": [{
            "contentId": 800005,
            "productMainId": "PRODUCT-005",
            "title": "Renk ve bedenli ürün",
            "variants": [
              {
                "variantId": 850001,
                "stockCode": "SKU-005-BLACK-S",
                "attributes": [{ "attributeName": "Renk", "attributeValue": "Siyah" }, { "attributeName": "Beden", "attributeValue": "S" }],
                "images": ["https://cdn.example.test/black-front.jpg", "https://cdn.example.test/black-back.jpg"]
              },
              {
                "variantId": 850002,
                "stockCode": "SKU-005-BLACK-M",
                "attributes": [{ "attributeName": "Renk", "attributeValue": "Siyah" }, { "attributeName": "Beden", "attributeValue": "M" }],
                "images": ["https://cdn.example.test/black-front-m.jpg"]
              },
              {
                "variantId": 850003,
                "stockCode": "SKU-005-BLUE-S",
                "attributes": [{ "attributeName": "Renk", "attributeValue": "Mavi" }, { "attributeName": "Beden", "attributeValue": "S" }],
                "images": ["https://cdn.example.test/blue-front.jpg"]
              }
            ]
          }]
        }
        """;

        var product = Assert.Single(TrendyolJsonMapper.CatalogProducts(json).Items);

        Assert.Equal(new[] { "https://cdn.example.test/black-front.jpg", "https://cdn.example.test/black-back.jpg", "https://cdn.example.test/blue-front.jpg" }, product.ImageUrls);
        Assert.Equal(new[] { "https://cdn.example.test/black-front.jpg", "https://cdn.example.test/black-back.jpg" }, Assert.Single(product.Variants, x => x.Sku == "SKU-005-BLACK-S").ImageUrls);
        Assert.Empty(Assert.Single(product.Variants, x => x.Sku == "SKU-005-BLACK-M").ImageUrls!);
        Assert.Equal(new[] { "https://cdn.example.test/blue-front.jpg" }, Assert.Single(product.Variants, x => x.Sku == "SKU-005-BLUE-S").ImageUrls);
    }

    [Fact]
    public void CatalogProductResponse_ReadsCatalogOptionAliasesAndKeepsTheirOrder()
    {
        const string json = """
        {
          "content": [{
            "contentId": 800006,
            "productMainId": "PRODUCT-006",
            "title": "Takım",
            "variants": [{
              "variantId": 860001,
              "stockCode": "SKU-006",
              "variantAttributes": [
                { "name": "Renk", "value": "Siyah" },
                { "optionName": "Beden", "optionValue": "M" }
              ]
            }]
          }]
        }
        """;

        var variant = Assert.Single(Assert.Single(TrendyolJsonMapper.CatalogProducts(json).Items).Variants);

        Assert.Equal("Siyah", variant.Options["Renk"]);
        Assert.Equal("M", variant.Options["Beden"]);
        Assert.Equal("Renk: Siyah | Beden: M", string.Join(" | ", variant.Options.Select(x => $"{x.Key}: {x.Value}")));
    }

    [Fact]
    public void CatalogProductResponse_PrefersLocalColorOverWebColorWhenGroupingVariantImages()
    {
        const string json = """
        {
          "content": [{
            "contentId": 800007,
            "productMainId": "PRODUCT-007",
            "title": "Çok renkli takım",
            "variants": [
              {
                "variantId": 870001,
                "stockCode": "SKU-007-RABBIT",
                "attributes": [
                  { "attributeName": "Web Color", "attributeValue": "Çok Renkli" },
                  { "attributeName": "Renk", "attributeValue": "Tavşanlı Çok Renkli" },
                  { "attributeName": "Beden", "attributeValue": "S" }
                ],
                "images": ["https://cdn.example.test/rabbit.jpg"]
              },
              {
                "variantId": 870002,
                "stockCode": "SKU-007-FLOWER",
                "attributes": [
                  { "attributeName": "Web Color", "attributeValue": "Çok Renkli" },
                  { "attributeName": "Renk", "attributeValue": "Çiçekli Çok Renkli" },
                  { "attributeName": "Beden", "attributeValue": "S" }
                ],
                "images": ["https://cdn.example.test/flower.jpg"]
              }
            ]
          }]
        }
        """;

        var product = Assert.Single(TrendyolJsonMapper.CatalogProducts(json).Items);
        var rabbit = Assert.Single(product.Variants, variant => variant.Sku == "SKU-007-RABBIT");
        var flower = Assert.Single(product.Variants, variant => variant.Sku == "SKU-007-FLOWER");

        Assert.Equal("Tavşanlı Çok Renkli", rabbit.Options["Renk"]);
        Assert.Equal("Çok Renkli", rabbit.Options["Web Color"]);
        Assert.Equal(new[] { "https://cdn.example.test/rabbit.jpg" }, rabbit.ImageUrls);
        Assert.Equal(new[] { "https://cdn.example.test/flower.jpg" }, flower.ImageUrls);
        Assert.Equal(new[] { "https://cdn.example.test/rabbit.jpg", "https://cdn.example.test/flower.jpg" }, product.ImageUrls);
    }

    [Fact]
    public void CatalogProductResponse_PrefersVariantColorOverDuplicateCategoryColor()
    {
        const string json = """
        {
          "content": [{
            "contentId": 800008,
            "productMainId": "MZ005",
            "title": "Kadın İndigo Şerit Desen Bluz",
            "attributes": [
              { "attributeId": 47, "attributeName": "Renk", "attributeValue": "İndigo" },
              { "attributeId": 348, "attributeName": "Renk", "attributeValueId": 7003, "attributeValue": "Lacivert" }
            ],
            "variants": [{
              "variantId": 8000081,
              "stockCode": "MZ005S26",
              "attributes": [{ "attributeName": "Beden", "attributeValue": "XL" }]
            }]
          }]
        }
        """;

        var variant = Assert.Single(Assert.Single(TrendyolJsonMapper.CatalogProducts(json).Items).Variants);

        Assert.Equal("İndigo", variant.Options["Renk"]);
        Assert.Equal("XL", variant.Options["Beden"]);
    }
}
