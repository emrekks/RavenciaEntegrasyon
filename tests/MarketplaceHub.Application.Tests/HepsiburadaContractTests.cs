using System.Net;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Infrastructure.Adapters;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Deep audit 20 Oct 2026, Hepsiburada contract items (C4, C17, C19-C21, C31-C33, C42).
public sealed class HepsiburadaContractTests
{
    [Theory]
    [InlineData("Ready", "IN_PROGRESS")]
    [InlineData("InProgress", "IN_PROGRESS")]
    [InlineData("Done", "COMPLETED")]
    public async Task TheListingUploadStatusesAreRead(string remoteStatus, string expected)
    {
        var handler = new Script(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = Json($$"""{"id":"71","status":"{{remoteStatus}}","total":2,"errors":[{"elementNo":1,"merchantSku":"SKU-2","hepsiburadaSku":"HB-2","errors":["OutOfPriceRange"]}]}""")
        });

        var result = await Client(handler).GetOperationAsync(Account(), "LISTING_INVENTORY:71", CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.Code);
        Assert.Equal(expected, result.Value!.Status);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://listing.example/listings/merchantid/m-1/inventory-uploads/id/71", request.Uri.AbsoluteUri);
        if (expected == "COMPLETED")
        {
            var line = Assert.Single(result.Value.Lines);
            Assert.Equal("SKU-2", line.ExternalKey);
            Assert.Equal("OutOfPriceRange", line.ErrorCode);
        }
    }

    // Live 1 Dec 2026: every RYP003T update job ended in manual review, the ticket-api result read with the product import
    // parser ("satır alanları: merchantId,items"). The documented shape (PageResponseIntegratorImportStatusDto): data[]
    // groups {merchantId, items[] {hbSku, productStatus COMPLETED|UNCOMPLETED, updateResults[]}}. Synthetic values.
    [Fact]
    public async Task AProductUpdateResultIsReadByItsGroupedShape_PerHbSku()
    {
        var handler = new Script(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = Json("""
            { "success": true, "code": 0, "totalElements": 1, "totalPages": 1, "number": 0, "numberOfElements": 1, "first": true, "last": true,
              "data": [ { "merchantId": "m-1", "items": [
                { "hbSku": "HBV00000000A1", "message": "", "productStatus": "COMPLETED", "updateResults": [ { "fieldName": "NAME", "fieldResult": "APPROVED" }, { "fieldName": "DESCRIPTION", "fieldResult": "PARTIAL_APPROVED" } ] },
                { "hbSku": "HBV00000000A2", "productStatus": "UNCOMPLETED", "updateResults": [ { "fieldName": "NAME", "fieldResult": "IN_PROGRESS" } ] },
                { "hbSku": "HBV00000000A3", "productStatus": "COMPLETED", "updateResults": [ { "fieldName": "NAME", "fieldResult": "APPROVED" },
                    { "fieldName": "ATTRIBUTE", "fieldResult": "REJECTED", "rejectReason": "Özellik değeri uygun değil", "attributes": [ { "attributeId": "renk", "displayName": "Renk", "fieldResult": "REJECTED", "rejectReason": "Renk listede yok" } ] } ] }
              ] } ] }
            """)
        });

        var result = await Client(handler).GetOperationAsync(Account() with { CatalogBaseAddress = new Uri("https://mpop.example/product/") }, "PRODUCT_UPDATE:track-2", CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.SafeMessage);
        Assert.Equal("COMPLETED", result.Value!.Status);
        Assert.Equal(["HBV00000000A1", "HBV00000000A2", "HBV00000000A3"], result.Value.Lines.Select(line => line.ExternalKey));
        Assert.Equal(("UPDATE_PARTIALLY_APPROVED", true), (result.Value.Lines[0].Status, result.Value.Lines[0].Succeeded));
        Assert.Equal(["NAME"], result.Value.Lines[0].ApprovedFields);
        Assert.Equal(("UPDATE_IN_REVIEW", true), (result.Value.Lines[1].Status, result.Value.Lines[1].Succeeded));
        var refused = result.Value.Lines[2];
        Assert.Equal(("UPDATE_REJECTED", false, false), (refused.Status, refused.Succeeded, refused.Retryable));
        Assert.Equal("ATTRIBUTE: Özellik değeri uygun değil", refused.ErrorCode);
        Assert.Contains("Renk: Renk listede yok", refused.Reasons!);
    }

    // Live 1 Dec 2026 (Lacivert, Taş Rengi): every value met documented, yet "tanınmayan alan sonucu": an ATTRIBUTE entry
    // carried no fieldResult of its own, only its attributes[] did. Each attribute is read as a field result of its own.
    [Fact]
    public async Task AnUpdateResultEntryWithoutItsOwnResultIsReadByItsAttributes()
    {
        var handler = new Script(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = Json("""
            { "success": true, "data": [ { "merchantId": "m-1", "items": [
              { "hbSku": "HBV00000000B1", "message": "", "productStatus": "COMPLETED", "updateResults": [
                { "fieldName": "NAME", "fieldResult": "APPROVED" },
                { "fieldName": "ATTRIBUTE", "fieldResult": null, "attributes": [
                  { "attributeId": "renk", "displayName": "Renk", "attributeType": "VARIANT_TYPE", "fieldResult": "APPROVED" },
                  { "attributeId": "malzeme", "displayName": "Malzeme", "attributeType": "OPTIONAL", "fieldResult": "REJECTED", "rejectReason": "Değer listede yok" } ] } ] },
              { "hbSku": "HBV00000000B2", "productStatus": "COMPLETED", "updateResults": [
                { "fieldName": "DESCRIPTION", "fieldResult": "PARTIAL_APPROVED" },
                { "fieldName": "ATTRIBUTE", "attributes": [ { "attributeId": "renk", "displayName": "Renk", "fieldResult": "APPROVED" } ] } ] }
            ] } ] }
            """)
        });

        var result = await Client(handler).GetOperationAsync(Account() with { CatalogBaseAddress = new Uri("https://mpop.example/product/") }, "PRODUCT_UPDATE:track-4", CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.SafeMessage);
        var refused = result.Value!.Lines[0];
        Assert.Equal(("UPDATE_REJECTED", false), (refused.Status, refused.Succeeded));
        Assert.Equal("ATTRIBUTE Malzeme: Değer listede yok", refused.ErrorCode);
        Assert.Equal(["NAME"], refused.ApprovedFields);
        Assert.Equal(("UPDATE_PARTIALLY_APPROVED", true), (result.Value.Lines[1].Status, result.Value.Lines[1].Succeeded));
    }

    // Live 1 Dec 2026, 19:09 UTC (Lacivert, Taş Rengi): one updateResults entry was an empty object beside real APPROVED
    // and REJECTED ones. An empty entry (or a null) carries nothing: it is set aside and the row is read from the rest, with
    // each refused field's own reason; a row left with nothing readable stays unknown and the error counts the empty ones.
    [Fact]
    public async Task AnEmptyUpdateResultEntryIsSetAside_AndRefusedFieldsKeepTheirReason()
    {
        var handler = new Script(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = Json("""
            { "success": true, "data": [ { "merchantId": "m-1", "items": [
              { "hbSku": "HBV00000000C1", "productStatus": "COMPLETED", "updateResults": [ { "fieldName": "NAME", "fieldResult": "APPROVED" }, {}, null,
                  { "fieldName": "DESCRIPTION", "fieldResult": "REJECTED", "message": "Açıklamada iletişim bilgisi var" } ] },
              { "hbSku": "HBV00000000C2", "productStatus": "COMPLETED", "updateResults": [ {}, { "fieldName": "MEDIA", "fieldResult": "REJECTED" } ] },
              { "hbSku": "HBV00000000C3", "productStatus": "COMPLETED", "updateResults": [ { "fieldName": "NAME", "fieldResult": "APPROVED" }, {} ] }
            ] } ] }
            """)
        });

        var result = await Client(handler).GetOperationAsync(Account() with { CatalogBaseAddress = new Uri("https://mpop.example/product/") }, "PRODUCT_UPDATE:track-6", CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.SafeMessage);
        Assert.Equal(("UPDATE_REJECTED", "DESCRIPTION: Açıklamada iletişim bilgisi var"), (result.Value!.Lines[0].Status, result.Value.Lines[0].ErrorCode));
        Assert.Equal(["NAME"], result.Value.Lines[0].ApprovedFields);
        Assert.Equal("MEDIA: Hepsiburada reddetti, gerekçe yazmadı", result.Value.Lines[1].ErrorCode);
        Assert.Equal("UPDATE_APPROVED", result.Value.Lines[2].Status);
    }

    [Fact]
    public async Task ARowWithOnlyEmptyUpdateEntriesStaysUnknown_AndTheSummaryCountsThem()
    {
        var handler = new Script(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = Json("""{ "success": true, "data": [ { "merchantId": "m-1", "items": [ { "hbSku": "HBV1", "productStatus": "COMPLETED", "updateResults": [ {}, {} ] } ] } ] }""")
        });

        var result = await Client(handler).GetOperationAsync(Account() with { CatalogBaseAddress = new Uri("https://mpop.example/product/") }, "PRODUCT_UPDATE:track-7", CancellationToken.None);

        Assert.Equal("HEPSIBURADA_PRODUCT_STATUS_CONTRACT_INVALID", result.Error?.Code);
        Assert.Contains("boş kayıt: 2", result.Error!.SafeMessage, StringComparison.Ordinal);
    }

    // An entry with neither its own result nor attribute results stays unknown, and the error names its keys and raw values.
    [Fact]
    public async Task AnUpdateResultEntryWithNoResultAtAllIsUnknownAndNamed()
    {
        var handler = new Script(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = Json("""{ "success": true, "data": [ { "merchantId": "m-1", "items": [ { "hbSku": "HBV1", "productStatus": "COMPLETED", "updateResults": [ { "fieldName": "MEDIA", "fieldResult": "", "attributes": [] } ] } ] } ] }""")
        });

        var result = await Client(handler).GetOperationAsync(Account() with { CatalogBaseAddress = new Uri("https://mpop.example/product/") }, "PRODUCT_UPDATE:track-5", CancellationToken.None);

        Assert.Equal("HEPSIBURADA_PRODUCT_STATUS_CONTRACT_INVALID", result.Error?.Code);
        Assert.Contains("alan kayıt anahtarları: fieldName,fieldResult(boş),attributes; fieldName=MEDIA; fieldResult=yok", result.Error!.SafeMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{ "success": true, "data": [] }""", "IN_PROGRESS", null)]
    [InlineData("""{ "success": true, "data": [ { "merchantId": "m-1", "items": [ { "hbSku": "HBV1", "productStatus": "NEW_STATE" } ] } ] }""", null, "satır alanları: hbSku,productStatus")]
    [InlineData("""{ "success": true, "data": [ { "merchantId": "m-1", "items": [ { "hbSku": "HBV1", "productStatus": "COMPLETED" } ] } ] }""", null, "grup alanları: merchantId,items")]
    [InlineData("""{ "success": true, "data": [ { "merchantId": "m-1", "items": [ { "productStatus": "COMPLETED", "updateResults": [] } ] } ] }""", null, "ürün satırı: 1")]
    public async Task AProductUpdateResultWithoutAnAnswerWaits_AndAnUndocumentedOneIsAContractError(string body, string? status, string? shapePart)
    {
        var handler = new Script(new HttpResponseMessage(HttpStatusCode.OK) { Content = Json(body) });

        var result = await Client(handler).GetOperationAsync(Account() with { CatalogBaseAddress = new Uri("https://mpop.example/product/") }, "PRODUCT_UPDATE:track-3", CancellationToken.None);

        if (status is not null) Assert.Equal(status, result.Value?.Status);
        else
        {
            Assert.Equal("HEPSIBURADA_PRODUCT_STATUS_CONTRACT_INVALID", result.Error?.Code);
            Assert.Contains(shapePart!, result.Error!.SafeMessage, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AProductUpdate401IsToldApartFromAWrongServiceKey()
    {
        var handler = new Script(new HttpResponseMessage(HttpStatusCode.Unauthorized));

        var result = await Client(handler).GetOperationAsync(Account() with { CatalogBaseAddress = new Uri("https://mpop.example/product/") }, "PRODUCT_UPDATE:track-1", CancellationToken.None);

        Assert.Equal("HEPSIBURADA_PRODUCT_UPDATE_AUTH_REJECTED", result.Error?.Code);
        Assert.Equal(AdapterErrorClass.Authentication, result.Error!.Class);
        Assert.Equal("/ticket-api/api/integrator/status/track-1", Assert.Single(handler.Requests).Uri.AbsolutePath);
        Assert.Equal("HEPSIBURADA_CREDENTIALS_REJECTED", HepsiburadaHttpClient.Error(HttpStatusCode.Unauthorized, null, null).Code);
    }

    [Fact]
    public async Task TheCommonLabelAsksForJsonAndExplainsAMissingCommonBarcode()
    {
        var handler = new Script(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = Json("""{"message":"common barcode not found"}""") });
        var factory = new Factory(handler);

        var result = await Client(factory).GetCommonLabelAsync(Account(), "PKG-1", "ZPL", CancellationToken.None);

        Assert.Equal("HEPSIBURADA_COMMON_LABEL_UNAVAILABLE", result.Error?.Code);
        Assert.Contains("ortak barkod", result.Error!.SafeMessage, StringComparison.Ordinal);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://oms.example/packages/merchantid/m-1/packagenumber/PKG-1/labels?format=zpl", request.Uri.AbsoluteUri);
        Assert.Contains("application/json", request.Accept);
        Assert.Contains("application/pdf", request.Accept);
        Assert.Equal(MarketplaceResponseLimits.MaxResponseBytes, Assert.Single(factory.Created).MaxResponseContentBufferSize);
    }

    [Theory]
    [InlineData("""{"message":"Package status is not suitable for label"}""", "Package status is not suitable for label")]
    [InlineData("Invalid format parameter", "Invalid format parameter")]
    [InlineData("", "neden bildirmedi")]
    public async Task AnyOtherLabel400ShowsHepsiburadasOwnReason(string body, string expected)
    {
        var handler = new Script(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent(body, Encoding.UTF8, "text/plain") });

        var result = await Client(new Factory(handler)).GetCommonLabelAsync(Account(), "PKG-1", "ZPL", CancellationToken.None);

        Assert.Equal("HEPSIBURADA_LABEL_REJECTED", result.Error?.Code);
        Assert.Contains(expected, result.Error!.SafeMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("ortak barkod", result.Error.SafeMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void ATurkishCommonBarcodeRefusalIsRecognised()
    {
        Assert.Equal("HEPSIBURADA_COMMON_LABEL_UNAVAILABLE", HepsiburadaHttpClient.LabelRejected("""{"message":"Bu paket için ortak barkod bulunamadı"}""", null).Code);
        Assert.Equal("HEPSIBURADA_LABEL_REJECTED", HepsiburadaHttpClient.LabelRejected("""{"message":"Paket bulunamadı"}""", null).Code);
    }

    [Theory]
    [InlineData("Ravencia Entegrasyon", true)]
    [InlineData("ravencia_tests/1.0", true)]
    [InlineData("Ravencİa", false)]
    [InlineData("invalid\r\nX-Header: value", false)]
    public void TheIntegratorNameIsSentAsWrittenWhenItIsPrintableAscii(string name, bool sent)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://oms.example/orders");

        Assert.Equal(sent, HepsiburadaHttpClient.ApplyAuthentication(request, Account() with { IntegratorName = name }));
        if (sent)
        {
            Assert.True(request.Headers.NonValidated.TryGetValues("User-Agent", out var values));
            Assert.Equal(name, values.ToString());
        }
    }

    [Theory]
    [InlineData("newrequest", "NewRequest")]
    [InlineData("AWAITING_PRE_APPROVAL", "AwaitingPreApproval")]
    [InlineData("Refunded", "Refunded")]
    public void ClaimStatusesGoInThePathInTheirDocumentedCasing(string requested, string sent)
    {
        Assert.True(HepsiburadaHttpClient.TryClaimStatus(requested, out var status));
        Assert.Equal(sent, status);
        Assert.EndsWith($"/status/{sent}?offset=0&limit=10", HepsiburadaHttpClient.Claims(Account(), status, "offset=0&limit=10"), StringComparison.Ordinal);
    }

    [Fact]
    public void TheInventoryUploadCarriesAtMostOneThousandItems()
    {
        var items = string.Join(',', Enumerable.Range(1, 1001).Select(index => $$"""{"hepsiburadaSku":"HB-{{index}}","merchantSku":"SKU-{{index}}","price":10,"availableStock":1}"""));
        Assert.Equal(1000, HepsiburadaHttpClient.MaxInventoryUploadItems);
        Assert.False(HepsiburadaHttpClient.ValidPriceInventoryPayload($$"""{"merchantId":"m-1","items":[{{items}}]}""", "m-1"));
    }

    [Fact]
    public void TheQuestionListReadsTotalItemCountStatusSevenAndStockCode()
    {
        using var document = JsonDocument.Parse("""{"data":[{"issueNumber":"HB-7","status":7,"createdAt":"2026-10-02T10:00:00Z","product":{"sku":"HBCV0001","stockCode":"SKU-9","name":"Elbise"}}],"currentPage":1,"totalPageCount":3,"totalItemCount":61}""");

        var page = HepsiburadaQuestionMapper.Page(document, new("PRODUCT", null, null, null, 1, 25));

        var question = Assert.Single(page.Items);
        Assert.Equal("ANSWERED", question.Status);
        Assert.Equal("SKU-9", question.ProductSku);
        Assert.Equal(61, page.TotalElements);
        Assert.Equal(3, page.TotalPages);
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    // Live 2 Dec 2026: a 500-line full reconciliation batch was answered 2xx without an inventory upload id; every attempt
    // read "outcome unknown" and resent the same lines blindly. The outcome is now asked for by a listing read of the sent
    // hbSkus: every line at the sent value is complete (no resend, nothing to poll); otherwise it stays unknown. Synthetic.
    private const string TwoLines = """{"merchantId":"m-1","items":[{"merchantSku":"SKU-1","hepsiburadaSku":"HBCV0000001","availableStock":4},{"merchantSku":"SKU-2","hepsiburadaSku":"HBCV0000002","availableStock":0}]}""";

    [Fact]
    public async Task AnInventoryUploadAnsweredWithoutAnIdIsConfirmedByAListingRead()
    {
        var handler = new Script(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = Json("""{"success":true,"message":"Accepted"}""") },
            new HttpResponseMessage(HttpStatusCode.OK) { Content = Json("""{"totalCount":2,"limit":50,"offset":0,"listings":[{"hepsiburadaSku":"HBCV0000001","merchantSku":"SKU-1","availableStock":4,"price":100},{"hepsiburadaSku":"HBCV0000002","merchantSku":"SKU-2","availableStock":0,"price":100}]}""") });
        var client = Client(handler);

        var result = await client.UploadInventoryAsync(Account(), TwoLines, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.SafeMessage);
        Assert.StartsWith(HepsiburadaHttpClient.InventoryVerifiedPrefix, result.Value!.ExternalOperationId, StringComparison.Ordinal);
        Assert.Contains("hbSkuList=HBCV0000001,HBCV0000002", handler.Requests[1].Uri.ToString(), StringComparison.Ordinal);
        var settled = await client.GetOperationAsync(Account(), result.Value.ExternalOperationId, CancellationToken.None);
        Assert.Equal(("COMPLETED", 0), (settled.Value!.Status, settled.Value.Lines.Count));
    }

    [Fact]
    public async Task AnInventoryUploadWhoseLinesTheListingReadDoesNotShowStaysUnknown()
    {
        var handler = new Script(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = Json("""{"success":true}""") },
            new HttpResponseMessage(HttpStatusCode.OK) { Content = Json("""{"totalCount":1,"listings":[{"hepsiburadaSku":"HBCV0000001","merchantSku":"SKU-1","availableStock":9}]}""") });

        var result = await Client(handler).UploadInventoryAsync(Account(), TwoLines, CancellationToken.None);

        Assert.Equal(("HEPSIBURADA_INVENTORY_UPLOAD_CONTRACT_INVALID", AdapterErrorClass.ContractViolation), (result.Error?.Code, result.Error!.Class));
        Assert.Contains("alanlar: success", result.Error.SafeMessage, StringComparison.Ordinal);
        Assert.Contains("2 satır gönderilen değerde değil", result.Error.SafeMessage, StringComparison.Ordinal);
    }

    // Live 2 Dec 2026 (worker log "alanlar: errors"): the 500-line batch was answered 2xx with an errors list and no upload
    // id. That is a refusal with Hepsiburada's own words, not an unclear answer to resend blindly. Synthetic values.
    [Fact]
    public async Task AnInventoryUploadAnsweredWithAnErrorsListIsARefusalWithHepsiburadasWords()
    {
        var handler = new Script(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = Json("""{"errors":[{"merchantSku":"SKU-1","code":"E101","message":"Listing bulunamadı"},"Günlük toplu güncelleme limitinizin sınırını aştınız",{"message":"Listing bulunamadı","merchantSku":"SKU-2"}]}""")
        });

        var result = await Client(handler).UploadInventoryAsync(Account(), TwoLines, CancellationToken.None);

        Assert.Equal(("HEPSIBURADA_INVENTORY_UPLOAD_REFUSED", AdapterErrorClass.Validation), (result.Error?.Code, result.Error!.Class));
        Assert.Contains("3 hata: SKU-1 E101 Listing bulunamadı; Günlük toplu güncelleme limitinizin sınırını aştınız; SKU-2 Listing bulunamadı", result.Error.SafeMessage, StringComparison.Ordinal);
        // No listing read follows a refusal.
        Assert.Single(handler.Requests);
    }

    // Live 2 Dec 2026 09:12 UTC: the stock-only full reconciliation batch went to inventory-uploads without Price and was
    // refused whole ("The element 'listing' has incomplete content ... expected: 'Price'"). A request without prices goes to
    // the documented stock-uploads (JSON: hepsiburadaSku, merchantSku, availableStock) and is read back by its id; no price
    // is sent. Synthetic values.
    [Fact]
    public async Task AStockOnlyRequestGoesToTheStockUpload_WithoutAnyPrice()
    {
        var handler = new Script(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = Json("""{"id":"0f8fad5b-d9cb-469f-a165-70867728950e"}""") },
            new HttpResponseMessage(HttpStatusCode.OK) { Content = Json("""{"id":"0f8fad5b-d9cb-469f-a165-70867728950e","status":"Done","total":2,"errors":[]}""") });
        var client = Client(handler);

        var sent = await client.UploadInventoryAsync(Account(), TwoLines, CancellationToken.None);

        Assert.True(sent.IsSuccess, sent.Error?.SafeMessage);
        Assert.Equal("LISTING_STOCK:0f8fad5b-d9cb-469f-a165-70867728950e", sent.Value!.ExternalOperationId);
        var post = handler.Requests[0];
        Assert.Equal("https://listing.example/listings/merchantid/m-1/stock-uploads", post.Uri.AbsoluteUri);
        Assert.Equal("application/json", post.ContentType);
        Assert.Equal("""[{"hepsiburadaSku":"HBCV0000001","merchantSku":"SKU-1","availableStock":4},{"hepsiburadaSku":"HBCV0000002","merchantSku":"SKU-2","availableStock":0}]""", post.Body);
        Assert.DoesNotContain("rice", post.Body!, StringComparison.Ordinal);

        var settled = await client.GetOperationAsync(Account(), sent.Value.ExternalOperationId, CancellationToken.None);
        Assert.Equal("https://listing.example/listings/merchantid/m-1/stock-uploads/id/0f8fad5b-d9cb-469f-a165-70867728950e", handler.Requests[1].Uri.AbsoluteUri);
        Assert.Equal(("COMPLETED", 0), (settled.Value!.Status, settled.Value.Lines.Count));
    }

    // A request with prices keeps the listing upload, and every listing line carries its Price.
    [Fact]
    public async Task APricedRequestKeepsTheListingUploadWithAPriceOnEveryLine()
    {
        const string priced = """{"merchantId":"m-1","items":[{"merchantSku":"SKU-1","hepsiburadaSku":"HBCV0000001","availableStock":4,"price":129.9},{"merchantSku":"SKU-2","hepsiburadaSku":"HBCV0000002","price":99.5}]}""";
        var handler = new Script(new HttpResponseMessage(HttpStatusCode.OK) { Content = Json("""{"id":"8c5b0d6e-2f1a-4b7e-9d3c-1a2b3c4d5e6f"}""") });

        var sent = await Client(handler).UploadInventoryAsync(Account(), priced, CancellationToken.None);

        Assert.Equal("LISTING_INVENTORY:8c5b0d6e-2f1a-4b7e-9d3c-1a2b3c4d5e6f", sent.Value!.ExternalOperationId);
        var body = System.Xml.Linq.XDocument.Parse(handler.Requests[0].Body!);
        Assert.All(body.Root!.Elements("listing"), listing => Assert.NotNull(listing.Element("Price")));
        Assert.EndsWith("/inventory-uploads", handler.Requests[0].Uri.AbsolutePath, StringComparison.Ordinal);
    }

    // A request mixing lines with and without a price is split: the priced lines go to the listing upload (XML, Price on
    // every line), the others to the stock upload (JSON, no price). Both ids are kept; each line is read from its own
    // upload, and the request is finished only when both are. Synthetic values.
    private const string Mixed = """{"merchantId":"m-1","items":[{"merchantSku":"SKU-1","hepsiburadaSku":"HBCV0000001","availableStock":4,"price":129.9},{"merchantSku":"SKU-2","hepsiburadaSku":"HBCV0000002","availableStock":1}]}""";
    private const string ListingId = "8c5b0d6e-2f1a-4b7e-9d3c-1a2b3c4d5e6f";
    private const string StockId = "0f8fad5b-d9cb-469f-a165-70867728950e";

    [Fact]
    public async Task AMixedRequestIsSplitIntoTheListingAndTheStockUpload_AndEachLineIsReadFromItsOwnUpload()
    {
        var handler = new Script(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = Json($$"""{"id":"{{ListingId}}"}""") },
            new HttpResponseMessage(HttpStatusCode.OK) { Content = Json($$"""{"id":"{{StockId}}"}""") },
            // First poll: the listing upload is done (SKU-1 refused), the stock upload still running.
            new HttpResponseMessage(HttpStatusCode.OK) { Content = Json($$"""{"id":"{{ListingId}}","status":"Done","errors":[{"merchantSku":"SKU-1","errors":["Fiyat aralık dışında"]}]}""") },
            new HttpResponseMessage(HttpStatusCode.OK) { Content = Json($$"""{"id":"{{StockId}}","status":"InProgress","errors":[]}""") },
            // Second poll: both done.
            new HttpResponseMessage(HttpStatusCode.OK) { Content = Json($$"""{"id":"{{ListingId}}","status":"Done","errors":[{"merchantSku":"SKU-1","errors":["Fiyat aralık dışında"]}]}""") },
            new HttpResponseMessage(HttpStatusCode.OK) { Content = Json($$"""{"id":"{{StockId}}","status":"Done","errors":[]}""") });
        var client = Client(handler);

        var sent = await client.UploadInventoryAsync(Account(), Mixed, CancellationToken.None);

        Assert.True(sent.IsSuccess, sent.Error?.SafeMessage);
        Assert.Equal($"LISTING_SPLIT:LISTING_INVENTORY:{ListingId}|LISTING_STOCK:{StockId}", sent.Value!.ExternalOperationId);
        var listing = handler.Requests[0];
        Assert.EndsWith("/inventory-uploads", listing.Uri.AbsolutePath, StringComparison.Ordinal);
        var listings = System.Xml.Linq.XDocument.Parse(listing.Body!).Root!.Elements("listing").ToList();
        Assert.Single(listings);
        Assert.NotNull(listings[0].Element("Price"));
        Assert.Contains("SKU-1", listing.Body!, StringComparison.Ordinal);
        Assert.DoesNotContain("SKU-2", listing.Body!, StringComparison.Ordinal);
        var stock = handler.Requests[1];
        Assert.Equal("https://listing.example/listings/merchantid/m-1/stock-uploads", stock.Uri.AbsoluteUri);
        Assert.Equal("""[{"hepsiburadaSku":"HBCV0000002","merchantSku":"SKU-2","availableStock":1}]""", stock.Body);

        var waiting = await client.GetOperationAsync(Account(), sent.Value.ExternalOperationId, CancellationToken.None);
        Assert.Equal("IN_PROGRESS", waiting.Value!.Status);
        Assert.EndsWith($"/inventory-uploads/id/{ListingId}", handler.Requests[2].Uri.AbsolutePath, StringComparison.Ordinal);
        Assert.EndsWith($"/stock-uploads/id/{StockId}", handler.Requests[3].Uri.AbsolutePath, StringComparison.Ordinal);

        var settled = await client.GetOperationAsync(Account(), sent.Value.ExternalOperationId, CancellationToken.None);
        Assert.Equal(("COMPLETED", false, (string?)null), (settled.Value!.Status, settled.Value.UnlistedLinesUnconfirmed, settled.Value.UnconfirmedPart));
        Assert.Equal(sent.Value.ExternalOperationId, settled.Value.ExternalOperationId);
        Assert.Equal("SKU-1", Assert.Single(settled.Value.Lines).ExternalKey);
    }

    // One half refused whole does not lose the other half's result: its refused line is kept and only the failed half's
    // lines stay unconfirmed. Both halves refused whole: the request is refused.
    [Fact]
    public async Task AHalfRefusedWholeKeepsTheOtherHalfsResult()
    {
        var operationId = $"LISTING_SPLIT:LISTING_INVENTORY:{ListingId}|LISTING_STOCK:{StockId}";
        var handler = new Script(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = Json($$"""{"id":"{{ListingId}}","status":"Done","errors":[{"merchantSku":"SKU-1","errors":["Fiyat aralık dışında"]}]}""") },
            new HttpResponseMessage(HttpStatusCode.OK) { Content = Json($$"""{"id":"{{StockId}}","status":"Failed","errors":[]}""") },
            new HttpResponseMessage(HttpStatusCode.OK) { Content = Json($$"""{"id":"{{ListingId}}","status":"Failed","errors":[]}""") },
            new HttpResponseMessage(HttpStatusCode.OK) { Content = Json($$"""{"id":"{{StockId}}","status":"Failed","errors":[]}""") });
        var client = Client(handler);

        var oneHalf = await client.GetOperationAsync(Account(), operationId, CancellationToken.None);

        Assert.Equal(("COMPLETED", false, RemoteOperationParts.StockOnly), (oneHalf.Value!.Status, oneHalf.Value.UnlistedLinesUnconfirmed, oneHalf.Value.UnconfirmedPart));
        Assert.Equal("SKU-1", Assert.Single(oneHalf.Value.Lines).ExternalKey);

        var both = await client.GetOperationAsync(Account(), operationId, CancellationToken.None);
        Assert.Equal("REJECTED", both.Value!.Status);
    }

    // FS-3 (scan of 2 Dec 2026): the stock half refused for good after the listing half was taken. The request keeps the
    // listing upload (its lines are read and recorded as usual) and its stock half reads as failed: only those lines stay
    // unsent. Before, the refusal of the stock half was the whole request's, and the taken listing lines were logged failed.
    [Fact]
    public async Task AStockHalfRefusedAfterTheListingHalfWasTaken_KeepsTheListingUpload()
    {
        var handler = new Script(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = Json($$"""{"id":"{{ListingId}}"}""") },
            new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = Json("""{"message":"Geçersiz istek"}""") },
            new HttpResponseMessage(HttpStatusCode.OK) { Content = Json($$"""{"id":"{{ListingId}}","status":"Done","errors":[]}""") });
        var client = Client(handler);

        var sent = await client.UploadInventoryAsync(Account(), Mixed, CancellationToken.None);

        Assert.True(sent.IsSuccess, sent.Error?.SafeMessage);
        Assert.StartsWith($"LISTING_SPLIT:LISTING_INVENTORY:{ListingId}|{HepsiburadaHttpClient.FailedHalfPrefix}", sent.Value!.ExternalOperationId, StringComparison.Ordinal);
        var read = await client.GetOperationAsync(Account(), sent.Value.ExternalOperationId, CancellationToken.None);
        Assert.Equal(("COMPLETED", false, RemoteOperationParts.StockOnly), (read.Value!.Status, read.Value.UnlistedLinesUnconfirmed, read.Value.UnconfirmedPart));
        Assert.Empty(read.Value.Lines);
        // The failed half has no upload to read: only the listing upload is asked.
        Assert.Equal(3, handler.Requests.Count);
        Assert.EndsWith($"/inventory-uploads/id/{ListingId}", handler.Requests[2].Uri.AbsolutePath, StringComparison.Ordinal);
    }

    // Review of FS-3: only a refusal that will not change on a retry (validation, conflict, not found, unsupported) keeps
    // the listing half. A quota answer (429), the panel's own open circuit, refused credentials or an unclear answer fail
    // the request as before, so both halves go again together.
    [Theory]
    [InlineData(AdapterErrorClass.Validation, "HEPSIBURADA_VALIDATION", true)]
    [InlineData(AdapterErrorClass.BusinessConflict, "HEPSIBURADA_CONFLICT", true)]
    [InlineData(AdapterErrorClass.NotFound, "HEPSIBURADA_NOT_FOUND", true)]
    [InlineData(AdapterErrorClass.NotSupported, "HEPSIBURADA_NOT_SUPPORTED", true)]
    [InlineData(AdapterErrorClass.RateLimit, "HEPSIBURADA_RATE_LIMITED", false)]
    [InlineData(AdapterErrorClass.RateLimit, "HEPSIBURADA_LOCAL_CIRCUIT_OPEN", false)]
    [InlineData(AdapterErrorClass.Authentication, "HEPSIBURADA_CREDENTIAL_INVALID", false)]
    [InlineData(AdapterErrorClass.Remote5xx, "HEPSIBURADA_SERVER_ERROR", false)]
    [InlineData(AdapterErrorClass.TransientNetwork, "HEPSIBURADA_NETWORK_ERROR", false)]
    [InlineData(AdapterErrorClass.ContractViolation, "HEPSIBURADA_INVENTORY_UPLOAD_CONTRACT_INVALID", false)]
    public void OnlyAFinalRefusalOfTheStockHalfKeepsTheListingHalf(AdapterErrorClass errorClass, string code, bool keeps) =>
        Assert.Equal(keeps, HepsiburadaHttpClient.StockHalfRefusedForGood(new AdapterError(errorClass, code, "x", null, null, null)));

    [Fact]
    public async Task AStockHalfAnsweredWithAQuotaRefusal_FailsTheRequest()
    {
        var handler = new Script(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = Json($$"""{"id":"{{ListingId}}"}""") },
            new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = Json("""{"message":"Too many requests"}""") });

        var sent = await Client(handler).UploadInventoryAsync(Account(), Mixed, CancellationToken.None);

        Assert.False(sent.IsSuccess);
        Assert.Equal((AdapterErrorClass.RateLimit, "HEPSIBURADA_RATE_LIMITED"), (sent.Error!.Class, sent.Error.Code));
    }

    // The catalog host counts per IP, so its refusal is every workspace's and says so (PlatformBlocks); the listing host's above is the account's.
    [Fact]
    public async Task AQuotaRefusalOfTheCatalogHostIsNamedForTheAddress()
    {
        var refused = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = Json("""{"message":"Too many requests"}""") };
        refused.Headers.RetryAfter = new(TimeSpan.FromSeconds(40));

        var result = await Client(new Script(refused)).GetOperationAsync(Account() with { CatalogBaseAddress = new Uri("https://mpop.example/product/") }, "PRODUCT_UPDATE:track-2", CancellationToken.None);

        Assert.Equal((AdapterErrorClass.RateLimit, "HEPSIBURADA_IP_RATE_LIMITED", TimeSpan.FromSeconds(40)), (result.Error!.Class, result.Error.Code, result.Error.RetryAfter));
    }

    // A half whose send ends unclear after the other half was taken: the request reads as that failure, and the retry sends
    // both halves again with the same absolute values (the priced half the same price), so the taken half is not changed twice.
    [Fact]
    public async Task AFailedHalfFailsTheRequest_AndTheRetrySendsTheSameValuesAgain()
    {
        var handler = new Script(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = Json($$"""{"id":"{{ListingId}}"}""") },
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = Json("""{"message":"Geçici hata"}""") },
            new HttpResponseMessage(HttpStatusCode.OK) { Content = Json("""{"id":"11111111-2222-4333-8444-555555555555"}""") },
            new HttpResponseMessage(HttpStatusCode.OK) { Content = Json($$"""{"id":"{{StockId}}"}""") });
        var client = Client(handler);

        var failed = await client.UploadInventoryAsync(Account(), Mixed, CancellationToken.None);

        Assert.False(failed.IsSuccess);
        Assert.Equal(2, handler.Requests.Count);
        Assert.EndsWith("/stock-uploads", handler.Requests[1].Uri.AbsolutePath, StringComparison.Ordinal);

        var retried = await client.UploadInventoryAsync(Account(), Mixed, CancellationToken.None);

        Assert.True(retried.IsSuccess, retried.Error?.SafeMessage);
        Assert.Equal($"LISTING_SPLIT:LISTING_INVENTORY:11111111-2222-4333-8444-555555555555|LISTING_STOCK:{StockId}", retried.Value!.ExternalOperationId);
        Assert.Equal(handler.Requests[0].Body, handler.Requests[2].Body);
        Assert.Equal(handler.Requests[1].Body, handler.Requests[3].Body);
    }

    // Jobs sent before the split keep their single id and are read as before.
    [Fact]
    public async Task ASingleIdJobFromBeforeTheSplitIsReadAsBefore()
    {
        var handler = new Script(new HttpResponseMessage(HttpStatusCode.OK) { Content = Json($$"""{"id":"{{ListingId}}","status":"Done","errors":[]}""") });

        var settled = await Client(handler).GetOperationAsync(Account(), $"LISTING_INVENTORY:{ListingId}", CancellationToken.None);

        Assert.Equal(("COMPLETED", $"LISTING_INVENTORY:{ListingId}"), (settled.Value!.Status, settled.Value.ExternalOperationId));
        Assert.Single(handler.Requests);
    }

    private static HepsiburadaHttpClient Client(Script handler) => Client(new Factory(handler));

    private static HepsiburadaHttpClient Client(Factory factory) => new(
        factory, null!, Options.Create(new HepsiburadaOptions { AuthenticationMode = "BASIC" }), TimeProvider.System, new ConfigurationBuilder().Build(), NullLogger<HepsiburadaHttpClient>.Instance);

    private static HepsiburadaRequestContext Account() => new(
        new MarketplaceHub.Domain.PlatformConnection { PlatformCode = "HEPSIBURADA", Environment = "PRODUCTION", DisplayName = "fixture", ExternalStoreId = "m-1", Status = "ACTIVE", ApiVersion = "V1.0" },
        new Uri("https://oms.example/"), new Uri("https://listing.example/"), "integrator", "fixture-key")
    { IntegratorName = "ravencia_tests/1.0" };

    private sealed record Recorded(HttpMethod Method, Uri Uri, string[] Accept, string? Body = null, string? ContentType = null);

    private sealed class Script(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private int next;
        public List<Recorded> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new(request.Method, request.RequestUri!, request.Headers.Accept.Select(value => value.MediaType ?? "").ToArray(), request.Content?.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult(), request.Content?.Headers.ContentType?.MediaType));
            if (next >= responses.Length) throw new InvalidOperationException($"Unexpected request {request.Method} {request.RequestUri}");
            return Task.FromResult(responses[next++]);
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public List<HttpClient> Created { get; } = [];

        public HttpClient CreateClient(string name)
        {
            var client = new HttpClient(handler, disposeHandler: false);
            Created.Add(client);
            return client;
        }
    }
}
