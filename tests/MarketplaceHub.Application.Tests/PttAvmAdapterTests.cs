using System.Net;
using System.Text;
using System.Xml.Linq;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure;
using MarketplaceHub.Infrastructure.Adapters;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class PttAvmAdapterTests
{
    private const string Username = "ravencia-api-user";
    private const string Password = "S3cr3t&<pass>";
    private const string StoreId = "123456";
    private static readonly DateTimeOffset Now = new(2026, 10, 21, 22, 30, 0, TimeSpan.Zero);

    // Answers as published on developers.pttavm.com (Supplier Information, Order Control V2 SOAP samples),
    // shortened: the order sample keeps one order with one line.
    private const string SupplierAnswer = """
        <s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/" xmlns:u="http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd">
           <s:Header>
              <ActivityId CorrelationId="218e076b-b502-4487-9815-ef775a4d4eca" xmlns="http://schemas.microsoft.com/2004/09/ServiceModel/Diagnostics">00000000-0000-0000-0000-000000000000</ActivityId>
              <o:Security s:mustUnderstand="1" xmlns:o="http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd">
                 <u:Timestamp u:Id="_0"><u:Created>2025-04-29T11:58:47.277Z</u:Created><u:Expires>2025-04-29T12:03:47.277Z</u:Expires></u:Timestamp>
              </o:Security>
           </s:Header>
           <s:Body>
              <KullaniciTedarikciBilgisiGetirResponse xmlns="http://tempuri.org/">
                 <KullaniciTedarikciBilgisiGetirResult xmlns:a="http://schemas.datacontract.org/2004/07/ePttAVMService" xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
                    <a:TedarikciAdi>abcdef</a:TedarikciAdi>
                    <a:TedarikciId>123456</a:TedarikciId>
                 </KullaniciTedarikciBilgisiGetirResult>
              </KullaniciTedarikciBilgisiGetirResponse>
           </s:Body>
        </s:Envelope>
        """;

    private const string OrdersAnswer = """
        <s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/">
           <s:Body>
              <SiparisKontrolListesiV2Response xmlns="http://tempuri.org/">
                 <SiparisKontrolListesiV2Result xmlns:a="http://schemas.datacontract.org/2004/07/ePttAVMService" xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
                    <a:TedarikciSiparisKontrolV2>
                       <a:Barcodes xmlns:b="http://schemas.datacontract.org/2004/07/ePttAVMService.Model"/>
                       <a:FirmaUnvani/>
                       <a:IslemTarihi>2024-10-21T14:48:46</a:IslemTarihi>
                       <a:KargoBarkod/>
                       <a:KargoTutari>222.3</a:KargoTutari>
                       <a:SiparisNo>PTT-LTEST0001-211024</a:SiparisNo>
                       <a:SiparisUrunler>
                          <a:SiparisUrun>
                             <a:KdvDahilToplamTutar>49.66</a:KdvDahilToplamTutar>
                             <a:LineItemId>232000001</a:LineItemId>
                             <a:SiparisDurumu>iptal</a:SiparisDurumu>
                             <a:UrunBarkod>10102024-85224</a:UrunBarkod>
                          </a:SiparisUrun>
                       </a:SiparisUrunler>
                       <a:VergiNo/>
                    </a:TedarikciSiparisKontrolV2>
                 </SiparisKontrolListesiV2Result>
              </SiparisKontrolListesiV2Response>
           </s:Body>
        </s:Envelope>
        """;

    // Minimal answers built from the WSDL types (categoryMainResponse, ArrayOfStokKontrolDetay); not copied from PTT AVM.
    private const string CategoriesAnswer = """
        <s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body><GetMainCategoriesResponse xmlns="http://tempuri.org/"><GetMainCategoriesResult xmlns:a="http://schemas.datacontract.org/2004/07/ePttAVMService" xmlns:i="http://www.w3.org/2001/XMLSchema-instance"><a:error i:nil="true"/><a:main_category><a:category><a:id>1</a:id><a:name>Elektronik</a:name><a:updated_at>2023-06-13T15:24:53</a:updated_at></a:category></a:main_category><a:success>true</a:success></GetMainCategoriesResult></GetMainCategoriesResponse></s:Body></s:Envelope>
        """;

    private const string StockAnswer = """
        <s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body><StokKontrolListesiResponse xmlns="http://tempuri.org/"><StokKontrolListesiResult xmlns:a="http://schemas.datacontract.org/2004/07/ePttAVMService" xmlns:i="http://www.w3.org/2001/XMLSchema-instance"/></StokKontrolListesiResponse></s:Body></s:Envelope>
        """;

    // The fault WCF gives for a wrong user name or password (and for a malformed request).
    private const string SecurityFault = """
        <s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body><s:Fault><faultcode xmlns:a="http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd">a:InvalidSecurity</faultcode><faultstring xml:lang="en-US">An error occurred when verifying security for the message.</faultstring></s:Fault></s:Body></s:Envelope>
        """;

    [Fact]
    public void PttAvmIsAMarketplaceWithItsOwnConnectionTest()
    {
        Assert.True(ActiveIntegrationScope.Contains("PTTAVM"));
        Assert.True(ActiveIntegrationScope.IsMarketplace("PTTAVM"));
        Assert.Equal(MarketplaceJobTypes.PttAvmConnectionTest, MarketplaceJobTypes.ForPlatform("PTTAVM", MarketplaceJobTypes.ConnectionTest));
        Assert.Equal("PTTAVM_CONNECTION_TEST", MarketplaceJobTypes.PttAvmConnectionTest);
        Assert.Contains(MarketplaceJobTypes.PttAvmConnectionTest, MarketplaceJobTypes.ProcessorJobTypes);
        Assert.Equal("developers.pttavm.com", CapabilityEvidencePolicy.OfficialDocumentationHost("PTTAVM"));
        Assert.Equal("PttAVM", JobOperationsService.Marketplace("PTTAVM_CONNECTION_TEST"));
        Assert.Equal("PttAVM", JobOperationsService.Marketplace("PRICE_INVENTORY_SYNC", "PTTAVM"));
        Assert.Contains("ORDERS", ConnectionDataResetPolicy.ScopesFor("PTTAVM"));
        // Invoice creation starts off on a new connection.
        Assert.False(MarketplaceInvoiceCreationPolicy.IsEnabled("PTTAVM", """{"ExternalWritesEnabled":false,"InvoiceCreationEnabled":false}"""));
    }

    [Fact]
    public void PttAvmConnectionsCarryTheirReadAndPriceStockCapabilities() =>
        Assert.Equal(
            [MarketplaceCapabilities.ConnectionTest, MarketplaceCapabilities.OrderRead, MarketplaceCapabilities.ProductRead, MarketplaceCapabilities.ReferenceRead, MarketplaceCapabilities.PriceWrite, MarketplaceCapabilities.InventoryWrite, MarketplaceCapabilities.ProductWrite, MarketplaceCapabilities.PublicationRead, MarketplaceCapabilities.PublicationWrite],
            MarketplaceConnectionService.PttAvmCapabilityCodes);

    [Fact]
    public void PttAvmConnectionsRouteToThePttAvmAdapter()
    {
        object trendyol = new(), shopify = new(), pttAvm = new();

        Assert.Same(pttAvm, MarketplacePortRouter.SelectPort("pttavm", trendyol, shopify, pttAvm: pttAvm));
        Assert.Throws<InvalidOperationException>(() => MarketplacePortRouter.SelectPort("PTTAVM", trendyol, shopify));
    }

    [Fact]
    public async Task TheConnectionTestSignsASupplierInfoCallWithAUsernameTokenAndATimestamp()
    {
        var handler = new CapturingHandler(_ => Respond(HttpStatusCode.OK, SupplierAnswer));

        var result = await Client(handler).TestAsync(Account(), CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.SafeMessage);
        Assert.Equal("PTTAVM", result.Value!.PlatformCode);
        Assert.Equal(StoreId, result.Value.ScopeFingerprint);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://ws.pttavm.com:93/service.svc", request.Uri);
        Assert.Equal("\"http://tempuri.org/IService/KullaniciTedarikciBilgisiGetir\"", request.Headers["SOAPAction"]);
        Assert.StartsWith("text/xml", request.ContentType);

        var envelope = XDocument.Parse(request.Body!);
        XNamespace soap = PttAvmHttpClient.EnvelopeNamespace, tem = PttAvmHttpClient.ServiceNamespace, wsse = PttAvmHttpClient.SecurityNamespace, wsu = PttAvmHttpClient.UtilityNamespace;
        Assert.Equal("soapenv", envelope.Root!.GetPrefixOfNamespace(soap));
        Assert.Equal("tem", envelope.Root.GetPrefixOfNamespace(tem));
        var security = envelope.Root.Element(soap + "Header")!.Element(wsse + "Security")!;
        Assert.Equal("1", security.Attribute(soap + "mustUnderstand")!.Value);
        var timestamp = security.Element(wsu + "Timestamp")!;
        Assert.Equal("2026-10-21T22:30:00.000Z", timestamp.Element(wsu + "Created")!.Value);
        Assert.Equal("2026-10-21T22:35:00.000Z", timestamp.Element(wsu + "Expires")!.Value);
        var token = security.Element(wsse + "UsernameToken")!;
        Assert.Equal(Username, token.Element(wsse + "Username")!.Value);
        var password = token.Element(wsse + "Password")!;
        // The password is escaped in the XML and arrives as typed.
        Assert.Equal(Password, password.Value);
        Assert.EndsWith("#PasswordText", password.Attribute("Type")!.Value);
        Assert.NotNull(envelope.Root.Element(soap + "Body")!.Element(tem + "KullaniciTedarikciBilgisiGetir"));
    }

    [Fact]
    public async Task AnApiUserOfAnotherStoreIsNotAcceptedForThisStore()
    {
        var client = Client(new CapturingHandler(_ => Respond(HttpStatusCode.OK, SupplierAnswer)));

        var result = await client.TestAsync(Account(storeId: "654321"), CancellationToken.None);

        Assert.Equal("PTTAVM_STORE_MISMATCH", result.Error!.Code);
        Assert.Contains("123456", result.Error.SafeMessage);
        Assert.Contains("654321", result.Error.SafeMessage);
    }

    [Fact]
    public async Task AStoreNameTypedAsTheStoreIdGivesWayToTheApiUsersStore()
    {
        var handler = new CapturingHandler(_ => Respond(HttpStatusCode.OK, SupplierAnswer));

        var result = await Client(handler).TestAsync(Account(storeId: "Ravencia"), CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.SafeMessage);
        Assert.Equal(StoreId, result.Value!.ExternalStoreId);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ASecurityFaultIsReportedAsRejectedCredentialsWithoutLeakingThem()
    {
        var logger = new CapturingLogger();
        var client = Client(new CapturingHandler(_ => Respond(HttpStatusCode.InternalServerError, SecurityFault)), logger: logger);

        var result = await client.TestAsync(Account(), CancellationToken.None);

        Assert.Equal("PTTAVM_CREDENTIALS_REJECTED", result.Error!.Code);
        Assert.Equal(AdapterErrorClass.Authentication, result.Error.Class);
        Assert.Contains("Hesap Yönetimi › Entegrasyon Bilgileri", result.Error.SafeMessage);
        Assert.Contains("API Kullanıcı Adı", result.Error.SafeMessage);
        Assert.NotEmpty(logger.Messages);
        Assert.All(logger.Messages, message =>
        {
            Assert.DoesNotContain(Username, message);
            Assert.DoesNotContain(Password, message);
        });
    }

    [Fact]
    public void AnOrdinaryFaultIsARejectionWithPttAvmsSentence()
    {
        var (result, error) = PttAvmHttpClient.SoapResponse(HttpStatusCode.InternalServerError,
            """<s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body><s:Fault><faultcode>s:Client</faultcode><faultstring>Bitiş tarihi başlangıç tarihinden önce olamaz.</faultstring></s:Fault></s:Body></s:Envelope>""",
            PttAvmHttpClient.Orders);

        Assert.Null(result);
        Assert.Equal("PTTAVM_REQUEST_REJECTED", error!.Code);
        Assert.Contains("Bitiş tarihi", error.SafeMessage);
        Assert.Contains("40 gün", error.SafeMessage);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public void AGatewayPageIsATransientBlockNotACredentialsRefusal(HttpStatusCode status)
    {
        var (_, error) = PttAvmHttpClient.SoapResponse(status, "<!DOCTYPE html><html><head><title>Just a moment...</title></head><body>cloudflare</body></html>", PttAvmHttpClient.SupplierInfo);

        Assert.Equal("PTTAVM_GATEWAY_BLOCKED", error!.Code);
        Assert.Equal(AdapterErrorClass.RateLimit, error.Class);
        Assert.Equal(TimeSpan.FromMinutes(15), error.RetryAfter);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "PTTAVM_REMOTE_ERROR", AdapterErrorClass.Remote5xx)]
    [InlineData(HttpStatusCode.BadGateway, "PTTAVM_REMOTE_ERROR", AdapterErrorClass.Remote5xx)]
    [InlineData(HttpStatusCode.TooManyRequests, "PTTAVM_RATE_LIMITED", AdapterErrorClass.RateLimit)]
    [InlineData(HttpStatusCode.RequestTimeout, "PTTAVM_REMOTE_TIMEOUT", AdapterErrorClass.TransientNetwork)]
    public void OtherFailuresAreTransient(HttpStatusCode status, string code, AdapterErrorClass @class)
    {
        var (_, error) = PttAvmHttpClient.SoapResponse(status, "", PttAvmHttpClient.SupplierInfo);

        Assert.Equal(code, error!.Code);
        Assert.Equal(@class, error.Class);
    }

    [Fact]
    public void NullParametersAreSentAsNilNeverAsEmptyOrMissingElements()
    {
        var envelope = PttAvmHttpClient.SoapEnvelope("BarkodKontrol", Account(), Now, [new("Barkod", null), new("SearchUrunAdi", "")]);

        Assert.Contains("""<tem:Barkod i:nil="true"/>""", envelope);
        Assert.Contains("<tem:SearchUrunAdi></tem:SearchUrunAdi>", envelope);
        Assert.Contains($"""xmlns:i="{PttAvmHttpClient.InstanceNamespace}" """.TrimEnd(), envelope);
        var nil = XDocument.Parse(envelope).Descendants(XName.Get("Barkod", PttAvmHttpClient.ServiceNamespace)).Single();
        Assert.True(PttAvmHttpClient.IsNil(nil));
    }

    [Fact]
    public void AnOperationWithoutParametersHasAnEmptyElement() =>
        Assert.Contains("<soapenv:Body><tem:GetMainCategories/></soapenv:Body>", PttAvmHttpClient.SoapEnvelope("GetMainCategories", Account(), Now, []));

    [Fact]
    public void TheDocumentedSupplierAndOrderAnswersAreRead()
    {
        var (supplierResult, supplierError) = PttAvmHttpClient.SoapResponse(HttpStatusCode.OK, SupplierAnswer, PttAvmHttpClient.SupplierInfo);
        var (ordersResult, ordersError) = PttAvmHttpClient.SoapResponse(HttpStatusCode.OK, OrdersAnswer, PttAvmHttpClient.Orders);

        Assert.Null(supplierError);
        Assert.Equal(("123456", "abcdef"), PttAvmHttpClient.Supplier(supplierResult!));
        Assert.Null(ordersError);
        var order = Assert.Single(PttAvmHttpClient.ContractItems(ordersResult!, "TedarikciSiparisKontrolV2"));
        Assert.Equal("PTT-LTEST0001-211024", PttAvmHttpClient.ContractValue(order, "SiparisNo"));
        Assert.Null(PttAvmHttpClient.ContractValue(order, "VergiNo"));
        var line = order.Elements().Single(x => x.Name.LocalName == "SiparisUrunler").Elements().Single();
        Assert.Equal("232000001", PttAvmHttpClient.ContractValue(line, "LineItemId"));
    }

    [Fact]
    public void ANilOrMissingSupplierIsAContractProblem()
    {
        var nil = XElement.Parse("""<KullaniciTedarikciBilgisiGetirResult xmlns="http://tempuri.org/" xmlns:i="http://www.w3.org/2001/XMLSchema-instance" i:nil="true"/>""");
        var (_, wrongOperation) = PttAvmHttpClient.SoapResponse(HttpStatusCode.OK, OrdersAnswer, PttAvmHttpClient.SupplierInfo);

        Assert.Null(PttAvmHttpClient.Supplier(nil));
        Assert.Equal("PTTAVM_SOAP_CONTRACT_INVALID", wrongOperation!.Code);
        Assert.DoesNotContain("PTT-LTEST0001", wrongOperation.SafeMessage);
    }

    [Fact]
    public async Task TheProbeProvesReadsOnlyWithTheDocumentedAnswers()
    {
        var handler = new CapturingHandler(request => Operation(request) switch
        {
            "KullaniciTedarikciBilgisiGetir" => Respond(HttpStatusCode.OK, SupplierAnswer),
            "GetMainCategories" => Respond(HttpStatusCode.OK, CategoriesAnswer),
            "SiparisKontrolListesiV2" => Respond(HttpStatusCode.OK, OrdersAnswer),
            _ => Respond(HttpStatusCode.InternalServerError, """<s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body><s:Fault><faultcode>s:Client</faultcode><faultstring>Ürün bulunamadı</faultstring></s:Fault></s:Body></s:Envelope>""")
        });

        var result = await Client(handler).DiscoverCapabilitiesAsync(Account(), CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.SafeMessage);
        var evidence = result.Value!.ToDictionary(x => x.Code, x => x.SupportLevel);
        Assert.Equal("SUPPORTED", evidence[MarketplaceCapabilities.ConnectionTest]);
        Assert.Equal("SUPPORTED", evidence[MarketplaceCapabilities.ReferenceRead]);
        Assert.Equal("SUPPORTED", evidence[MarketplaceCapabilities.OrderRead]);
        Assert.Equal("UNKNOWN", evidence[MarketplaceCapabilities.ProductRead]);
        Assert.All(result.Value!, item => Assert.StartsWith("https://developers.pttavm.com/", item.SourceUrl));
        Assert.All(result.Value!, item => Assert.Equal("soap", item.SourceVersion));
        // 22:30 UTC is already the 22nd in Turkey.
        var orders = XDocument.Parse(handler.Requests.Single(x => x.Headers["SOAPAction"].Contains("SiparisKontrolListesiV2", StringComparison.Ordinal)).Body!);
        XNamespace tem = PttAvmHttpClient.ServiceNamespace;
        Assert.Equal("2026-10-21", orders.Descendants(tem + "BaslangicTarihi").Single().Value);
        Assert.Equal("2026-10-22", orders.Descendants(tem + "BitisTarihi").Single().Value);
        Assert.Equal("0", orders.Descendants(tem + "AktifSiparisler").Single().Value);
        var stock = XDocument.Parse(handler.Requests.Single(x => x.Headers["SOAPAction"].Contains("StokKontrolListesi", StringComparison.Ordinal)).Body!);
        Assert.Equal(StoreId, stock.Descendants(tem + "ShopId").Single().Value);
        Assert.Equal("0", stock.Descendants(tem + "SearchPage").Single().Value);
    }

    [Fact]
    public async Task AnEmptyStockListStillProvesProductRead()
    {
        var handler = new CapturingHandler(request => Operation(request) switch
        {
            "KullaniciTedarikciBilgisiGetir" => Respond(HttpStatusCode.OK, SupplierAnswer),
            "GetMainCategories" => Respond(HttpStatusCode.OK, CategoriesAnswer),
            "SiparisKontrolListesiV2" => Respond(HttpStatusCode.OK, OrdersAnswer),
            _ => Respond(HttpStatusCode.OK, StockAnswer)
        });

        var result = await Client(handler).DiscoverCapabilitiesAsync(Account(), CancellationToken.None);

        Assert.All(result.Value!, item => Assert.Equal("SUPPORTED", item.SupportLevel));
    }

    [Fact]
    public void ACategoryAnswerWithSuccessFalseLeavesReferenceReadUnknown()
    {
        var refused = XElement.Parse("""<GetMainCategoriesResult xmlns="http://tempuri.org/" xmlns:a="http://schemas.datacontract.org/2004/07/ePttAVMService"><a:error><a:error_code>E1</a:error_code><a:error_message>Kategori bulunamadı</a:error_message></a:error><a:success>false</a:success></GetMainCategoriesResult>""");

        Assert.Contains("Kategori bulunamadı", PttAvmHttpClient.MainCategoryError(refused));
    }

    [Theory]
    [InlineData("SiparisKontrolListesiV2", "orders")]
    [InlineData("SiparisDetay", "orders")]
    [InlineData("KargoBilgiListesi", "orders")]
    [InlineData("StokFiyatGuncelle3", "product-write")]
    [InlineData("StokGuncelleV2Bulk", "product-write")]
    [InlineData("UpdateProductsV3", "product-write")]
    [InlineData("AktifYap", "product-write")]
    [InlineData("StokKontrolListesi", "reads")]
    [InlineData("KullaniciTedarikciBilgisiGetir", "reads")]
    [InlineData(null, "reads")]
    public void RequestsAreCountedInTheirPttAvmBucket(string? operation, string bucket) =>
        Assert.Equal(bucket, PttAvmRateLimitHandler.BucketFor(operation));

    [Fact]
    public void ProductWritesAreSpacedFifteenSecondsApart()
    {
        var options = new PttAvmOptions();

        Assert.Equal(1d / 15, PttAvmRateLimitHandler.BucketShape(options, "product-write").TokensPerSecond, 6);
        Assert.Equal(1d, PttAvmRateLimitHandler.BucketShape(options, "product-write").Capacity);
        Assert.Equal(new Uri("https://ws.pttavm.com:93/service.svc"), options.SoapBaseAddress);
    }

    [Theory]
    [InlineData("PRODUCTION", "ACTIVE")]
    public void WritesPassOnlyWhenEverySwitchIsOn(string environment, string status) =>
        Assert.Null(Client(new CapturingHandler(_ => throw new InvalidOperationException()), globalWrites: true).WriteBlocked<bool>(Account(environment, status, true), "test"));

    [Theory]
    [InlineData(false, "PRODUCTION", "VERIFIED", true)]
    [InlineData(true, "PRODUCTION", "VERIFIED", false)]
    [InlineData(true, "PRODUCTION", "VERIFIED", true)]
    [InlineData(true, "STAGE", "VERIFIED", true)]
    [InlineData(true, "PRODUCTION", "DRAFT", true)]
    public void AnyClosedSwitchBlocksTheWrite(bool global, string environment, string status, bool connectionWrites)
    {
        var blocked = Client(new CapturingHandler(_ => throw new InvalidOperationException()), globalWrites: global).WriteBlocked<bool>(Account(environment, status, connectionWrites), "fiyat-stok");

        Assert.Equal("PTTAVM_EXTERNAL_WRITES_DISABLED", blocked!.Error!.Code);
        Assert.Contains("fiyat-stok gönderilmedi", blocked.Error.SafeMessage);
    }

    [Fact]
    public void LoggedRequestContextDoesNotPrintTheUserNameOrThePassword()
    {
        var context = Account();
        var request = PttAvmHttpClient.BuildSoapRequest(context, new PttAvmOptions().SoapBaseAddress, PttAvmHttpClient.SupplierInfo, Now, []);

        Assert.DoesNotContain(Username, context.ToString());
        Assert.DoesNotContain(Password, context.ToString());
        Assert.True(request.Options.TryGetValue(PttAvmRateLimitHandler.AccountKeyOption, out var bucket));
        Assert.Equal(PttAvmRateLimitHandler.AccountKey(Username), bucket);
        Assert.DoesNotContain(Username, bucket);
        Assert.DoesNotContain(Password, string.Join(",", request.Headers.Select(x => x.Key + "=" + string.Join(",", x.Value))));
    }

    [Fact]
    public void AStoredUsernameAndPasswordAreRead()
    {
        var load = PttAvmAuthenticationHandler.Read(Account().Connection, """{"Username":" ravencia-api-user ","Password":"S3cr3t&<pass>"}""");

        Assert.False(load.LegacyApiKeyPayload);
        Assert.Equal(Username, load.Account!.Username);
        Assert.Equal(Password, load.Account.Password);
    }

    [Fact]
    public void AnOldApiKeyPayloadIsReportedAsRejectedCredentialsAskingForTheNewValues()
    {
        var load = PttAvmAuthenticationHandler.Read(Account().Connection, """{"ApiKey":"old-key","AccessToken":"old-token"}""");

        Assert.Null(load.Account);
        Assert.True(load.LegacyApiKeyPayload);
        Assert.False(PttAvmAuthenticationHandler.Read(Account().Connection, "{}").LegacyApiKeyPayload);
        Assert.Equal("PTTAVM_CREDENTIAL_INVALID", PttAvmHttpClient.CredentialFailure<bool>(PttAvmCredentialLoad.Missing).Error!.Code);

        var result = PttAvmHttpClient.CredentialFailure<ConnectionIdentity>(load);
        Assert.Equal("PTTAVM_CREDENTIALS_REJECTED", result.Error!.Code);
        Assert.Equal(AdapterErrorClass.Authentication, result.Error.Class);
        Assert.Contains("Mağaza ID, API Kullanıcı Adı ve API Şifresi", result.Error.SafeMessage);
    }

    [Theory]
    [InlineData("123456", "123456")]
    [InlineData(" 123456 ", "123456")]
    [InlineData("Ravencia", null)]
    [InlineData("12 34", null)]
    [InlineData("0", null)]
    [InlineData("", null)]
    public void TheStoreIdIsTheNumericMağazaId(string value, string? expected) =>
        Assert.Equal(expected, PttAvmHttpClient.StoreId(value));

    [Theory]
    [InlineData(" pass word ", "pass word")]
    [InlineData("​şifre123", "şifre123")]
    [InlineData("pa\u0001ss", null)]
    [InlineData("   ", null)]
    public void ThePasswordIsKeptAsTypedApartFromInvisibleCharacters(string value, string? expected) =>
        Assert.Equal(expected, MarketplaceConnectionService.PttAvmPasswordValue(value));

    // Order Control V2 as published (two orders of the sample, the first cut to two of its lines), plus an open
    // order with one line waiting for cargo and one already sent.
    internal const string OrderListAnswer = """
        <s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/">
           <s:Body>
              <SiparisKontrolListesiV2Response xmlns="http://tempuri.org/">
                 <SiparisKontrolListesiV2Result xmlns:a="http://schemas.datacontract.org/2004/07/ePttAVMService" xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
                    <a:TedarikciSiparisKontrolV2>
                       <a:Barcodes xmlns:b="http://schemas.datacontract.org/2004/07/ePttAVMService.Model">
                          <b:Barkod><b:barcode>2710000000001</b:barcode><b:type>KARGO</b:type></b:Barkod>
                       </a:Barcodes>
                       <a:Eposta>Deneme@gmail.com</a:Eposta>
                       <a:FaturaAdresi>Fatura Sokak 1</a:FaturaAdresi>
                       <a:FaturaIlce>Çankaya</a:FaturaIlce>
                       <a:FaturaIli>Ankara</a:FaturaIli>
                       <a:FaturaMusteriAdi>Ayşe</a:FaturaMusteriAdi>
                       <a:FaturaMusteriSoyadi>Yılmaz</a:FaturaMusteriSoyadi>
                       <a:FaturaTip>Bireysel</a:FaturaTip>
                       <a:FirmaUnvani/>
                       <a:IslemTarihi>2024-10-07T17:38:29</a:IslemTarihi>
                       <a:KargoBarkod>2710000000001</a:KargoBarkod>
                       <a:KargoTutari>1330</a:KargoTutari>
                       <a:MusteriAdi>Ayşe</a:MusteriAdi>
                       <a:MusteriId>902933</a:MusteriId>
                       <a:MusteriSoyadi>Yılmaz</a:MusteriSoyadi>
                       <a:SiparisAdresi>Teslimat Sokak 2</a:SiparisAdresi>
                       <a:SiparisIlce>Keçiören</a:SiparisIlce>
                       <a:SiparisIli>Ankara</a:SiparisIli>
                       <a:SiparisNo>PTT-ATEST0001-071024</a:SiparisNo>
                       <a:SiparisUrunler>
                          <a:SiparisUrun>
                             <a:IndirimPttavm>2.71</a:IndirimPttavm>
                             <a:IndirimTedarikci>0</a:IndirimTedarikci>
                             <a:IndirimToplam>2.71</a:IndirimToplam>
                             <a:KdvDahilToplamTutar>33.92</a:KdvDahilToplamTutar>
                             <a:KdvOrani>10</a:KdvOrani>
                             <a:LineItemId>229000001</a:LineItemId>
                             <a:SiparisDurumu>iade</a:SiparisDurumu>
                             <a:ToplamIslemAdedi>1</a:ToplamIslemAdedi>
                             <a:Urun>parça yönetimi 6</a:Urun>
                             <a:UrunBarkod>0000000066266mainbrkd</a:UrunBarkod>
                             <a:UrunId>944333635</a:UrunId>
                          </a:SiparisUrun>
                          <a:SiparisUrun>
                             <a:IndirimToplam>0</a:IndirimToplam>
                             <a:KdvDahilToplamTutar>41.25</a:KdvDahilToplamTutar>
                             <a:KdvOrani>10</a:KdvOrani>
                             <a:LineItemId>229000002</a:LineItemId>
                             <a:SiparisDurumu>iptal</a:SiparisDurumu>
                             <a:ToplamIslemAdedi>1</a:ToplamIslemAdedi>
                             <a:Urun>parça yönetimi 4</a:Urun>
                             <a:UrunBarkod>abs123456</a:UrunBarkod>
                          </a:SiparisUrun>
                       </a:SiparisUrunler>
                       <a:TCKN>67351072674</a:TCKN>
                       <a:TelefonNo>123123123</a:TelefonNo>
                       <a:VergiDaire/>
                       <a:VergiNo/>
                    </a:TedarikciSiparisKontrolV2>
                    <a:TedarikciSiparisKontrolV2>
                       <a:Barcodes xmlns:b="http://schemas.datacontract.org/2004/07/ePttAVMService.Model"/>
                       <a:IslemTarihi>2024-10-21T14:48:46</a:IslemTarihi>
                       <a:KargoBarkod/>
                       <a:MusteriAdi>test</a:MusteriAdi>
                       <a:MusteriSoyadi>test</a:MusteriSoyadi>
                       <a:SiparisNo>PTT-LTEST0001-211024</a:SiparisNo>
                       <a:SiparisUrunler>
                          <a:SiparisUrun>
                             <a:IndirimToplam>3.72</a:IndirimToplam>
                             <a:KdvDahilToplamTutar>49.66</a:KdvDahilToplamTutar>
                             <a:KdvOrani>1</a:KdvOrani>
                             <a:LineItemId>232000001</a:LineItemId>
                             <a:SiparisDurumu>iptal</a:SiparisDurumu>
                             <a:ToplamIslemAdedi>1</a:ToplamIslemAdedi>
                             <a:Urun>Test ürünü Fırın</a:Urun>
                             <a:UrunBarkod>10102024-85224</a:UrunBarkod>
                          </a:SiparisUrun>
                       </a:SiparisUrunler>
                    </a:TedarikciSiparisKontrolV2>
                    <a:TedarikciSiparisKontrolV2>
                       <a:IslemTarihi>2026-10-21T09:15:00</a:IslemTarihi>
                       <a:KargoBarkod/>
                       <a:SiparisNo>PTT-OPEN12345-211026</a:SiparisNo>
                       <a:SiparisUrunler>
                          <a:SiparisUrun>
                             <a:IndirimToplam>10</a:IndirimToplam>
                             <a:KdvDahilToplamTutar>190</a:KdvDahilToplamTutar>
                             <a:KdvOrani>20</a:KdvOrani>
                             <a:LineItemId>300000001</a:LineItemId>
                             <a:SiparisDurumu>kargo_yapilmasi_bekleniyor</a:SiparisDurumu>
                             <a:ToplamIslemAdedi>2</a:ToplamIslemAdedi>
                             <a:Urun>Gömlek</a:Urun>
                             <a:UrunBarkod>8690000000017</a:UrunBarkod>
                          </a:SiparisUrun>
                          <a:SiparisUrun>
                             <a:IndirimToplam>0</a:IndirimToplam>
                             <a:KdvDahilToplamTutar>50</a:KdvDahilToplamTutar>
                             <a:KdvOrani>20</a:KdvOrani>
                             <a:LineItemId>300000002</a:LineItemId>
                             <a:SiparisDurumu>gönderilmiş</a:SiparisDurumu>
                             <a:ToplamIslemAdedi>1</a:ToplamIslemAdedi>
                             <a:Urun>Kemer</a:Urun>
                             <a:UrunBarkod>8690000000024</a:UrunBarkod>
                          </a:SiparisUrun>
                       </a:SiparisUrunler>
                    </a:TedarikciSiparisKontrolV2>
                 </SiparisKontrolListesiV2Result>
              </SiparisKontrolListesiV2Response>
           </s:Body>
        </s:Envelope>
        """;

    [Fact]
    public async Task AnOrderWindowIsReadInOneRequestWithEveryStatus()
    {
        var handler = new CapturingHandler(_ => Respond(HttpStatusCode.OK, OrderListAnswer));

        var result = await Client(handler).ReadOrdersAsync(Account(), new DateTime(2026, 9, 1), new DateTime(2026, 10, 6), CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.SafeMessage);
        Assert.False(result.Value!.HasMore);
        Assert.Equal(["PTT-ATEST0001-071024", "PTT-LTEST0001-211024", "PTT-OPEN12345-211026"], result.Value.Items.Select(x => x.ExternalOrderId));
        var request = Assert.Single(handler.Requests);
        Assert.Equal("\"http://tempuri.org/IService/SiparisKontrolListesiV2\"", request.Headers["SOAPAction"]);
        XNamespace tem = PttAvmHttpClient.ServiceNamespace;
        var body = XDocument.Parse(request.Body!).Descendants(tem + "SiparisKontrolListesiV2").Single();
        Assert.Equal("2026-09-01", body.Element(tem + "BaslangicTarihi")!.Value);
        Assert.Equal("2026-10-06", body.Element(tem + "BitisTarihi")!.Value);
        Assert.Equal("0", body.Element(tem + "AktifSiparisler")!.Value);
    }

    [Fact]
    public void AnOrderKeepsItsLinesCustomerAddressesAndCargoBarcode()
    {
        var order = OrderFromList("PTT-ATEST0001-071024");

        // IslemTarihi carries no offset: Turkey time.
        Assert.Equal(new DateTimeOffset(2024, 10, 7, 14, 38, 29, TimeSpan.Zero), order.OrderedAt);
        Assert.Equal(["229000001", "229000002"], order.Lines.Select(x => x.ExternalLineId));
        var returned = order.Lines[0];
        Assert.Equal("Returned", returned.RawStatus);
        Assert.Equal("0000000066266mainbrkd", returned.Barcode);
        Assert.Equal("0000000066266mainbrkd", returned.Sku);
        Assert.Equal(36.63m, returned.UnitPrice);
        Assert.Equal(10m, returned.VatRate);
        Assert.Equal("Cancelled", order.Lines[1].RawStatus);
        Assert.Equal(1m, order.Lines[1].CancelledQuantity);
        // The cancelled line is no part of the value while the returned line is live.
        Assert.Equal(36.63m, order.GrossAmount);
        Assert.Equal(2.71m, order.DiscountAmount);
        Assert.Equal(33.92m, order.NetAmount);
        var package = Assert.Single(order.Packages);
        Assert.Equal("order:PTT-ATEST0001-071024", package.ExternalPackageId);
        Assert.Equal("Returned", package.RawStatus);
        Assert.Equal("PTT Kargo", package.CargoProviderExternalId);
        Assert.Equal("2710000000001", package.CargoTrackingNumber);
        // PTT AVM sends no status time: the event time is made up from the order time and only names the event (audit S4).
        Assert.True(package.StatusTimeUnknown);
        Assert.Equal(PttAvmOrderMapper.StatusObservedAt(order.OrderedAt, "Returned"), package.OccurredAt);
        var customer = System.Text.Json.Nodes.JsonNode.Parse(order.CustomerSnapshotJson)!;
        Assert.Equal("Ayşe Yılmaz", (string?)customer["customerName"]);
        Assert.Equal("67351072674", (string?)customer["tcIdentityNumber"]);
        Assert.Equal(1330m, (decimal?)customer["shipmentAmount"]);
        var delivery = System.Text.Json.Nodes.JsonNode.Parse(order.ShipmentAddressSnapshotJson)!;
        Assert.Equal("Ankara", (string?)delivery["city"]);
        Assert.Equal("Keçiören", (string?)delivery["district"]);
        Assert.Equal("Ayşe Yılmaz", (string?)delivery["fullName"]);
        Assert.Equal("Fatura Sokak 1", (string?)System.Text.Json.Nodes.JsonNode.Parse(order.InvoiceAddressSnapshotJson)!["address1"]);
        Assert.DoesNotContain("SiparisUrunler", order.RawJson);
    }

    [Fact]
    public void AnOrderLineWithoutKdvOraniLeavesTheRateUnknown()
    {
        // The first line of the order loses KdvOrani; the second keeps its 10.
        var withoutRate = System.Text.RegularExpressions.Regex.Replace(OrderListAnswer, @"<a:KdvOrani>10</a:KdvOrani>(\s*<a:LineItemId>229000001</a:LineItemId>)", "$1");
        Assert.NotEqual(OrderListAnswer, withoutRate);
        var (result, _) = PttAvmHttpClient.SoapResponse(HttpStatusCode.OK, withoutRate, PttAvmHttpClient.Orders);

        var lines = PttAvmOrderMapper.Page(result!).Items.Single(x => x.ExternalOrderId == "PTT-ATEST0001-071024").Lines;

        Assert.Null(lines[0].VatRate);
        Assert.Equal(10m, lines[1].VatRate);
        Assert.True(InvoiceIssuePolicy.IsLineVatRateUnknown("PTTAVM", lines[0].SourceSnapshotJson));
        Assert.False(InvoiceIssuePolicy.IsLineVatRateUnknown("PTTAVM", lines[1].SourceSnapshotJson));
    }

    [Fact]
    public void AnOrderLineOfAVariantCarriesTheVariantBarcode()
    {
        // As the live store answers: UrunBarkod is the model code, VariantBarkod the variant sold.
        var live = OrderListAnswer.Replace("<a:UrunBarkod>8690000000017</a:UrunBarkod>", "<a:UrunBarkod>RYP001</a:UrunBarkod><a:VariantBarkod>RYP00105</a:VariantBarkod>", StringComparison.Ordinal)
            .Replace("<a:UrunBarkod>8690000000024</a:UrunBarkod>", "<a:UrunBarkod>RYP002</a:UrunBarkod><a:VariantBarkod>2737667, 2737668</a:VariantBarkod>", StringComparison.Ordinal);
        var (result, _) = PttAvmHttpClient.SoapResponse(HttpStatusCode.OK, live, PttAvmHttpClient.Orders);

        var lines = PttAvmOrderMapper.Page(result!).Items.Single(x => x.ExternalOrderId == "PTT-OPEN12345-211026").Lines;

        Assert.Equal(["RYP00105", "RYP002"], lines.Select(x => x.Barcode));
        Assert.Equal("RYP00105", lines[0].Sku);
    }

    [Fact]
    public void AnOpenOrderWaitsWhereItsLeastAdvancedLineIs()
    {
        var order = OrderFromList("PTT-OPEN12345-211026");

        Assert.Equal(["Created", "Shipped"], order.Lines.Select(x => x.RawStatus));
        var package = Assert.Single(order.Packages);
        Assert.Equal("Created", package.RawStatus);
        Assert.Null(package.CargoTrackingNumber);
        Assert.Equal([0m, 1m], package.Allocations.Select(x => x.ShippedQuantity));
        Assert.Equal(100m, order.Lines[0].UnitPrice);
        Assert.Equal(250m, order.GrossAmount);
        Assert.Equal(240m, order.NetAmount);
        Assert.Equal(ShipmentPackageStatus.New, TrendyolShipmentPackageStatusPolicy.FromRemote(package.RawStatus));
    }

    [Fact]
    public void AFullyCancelledOrderKeepsTheValueItWasPlacedWith()
    {
        var order = OrderFromList("PTT-LTEST0001-211024");

        Assert.Equal("Cancelled", Assert.Single(order.Packages).RawStatus);
        Assert.Equal(53.38m, order.GrossAmount);
        Assert.Equal(49.66m, order.NetAmount);
    }

    [Theory]
    [InlineData("kargo_yapilmasi_bekleniyor", "Created", ShipmentPackageStatus.New)]
    [InlineData("havale_onayi_bekleniyor", "Awaiting", ShipmentPackageStatus.PaymentPending)]
    [InlineData("onay_surecinde", "Awaiting", ShipmentPackageStatus.PaymentPending)]
    [InlineData("gonderilmiş", "Shipped", ShipmentPackageStatus.Shipped)]
    [InlineData("Gönderilmiş", "Shipped", ShipmentPackageStatus.Shipped)]
    // Back with the seller, as Trendyol's UnDeliveredAndReturned: the same panel state (Returned).
    [InlineData("gondericisine_teslim_edildi", "UndeliveredAndReturned", ShipmentPackageStatus.Returned)]
    [InlineData("tamamlandi", "Delivered", ShipmentPackageStatus.Delivered)]
    [InlineData("iptal", "Cancelled", ShipmentPackageStatus.Cancelled)]
    [InlineData("odeme_gecersiz", "Cancelled", ShipmentPackageStatus.Cancelled)]
    [InlineData("iade", "Returned", ShipmentPackageStatus.Returned)]
    public void LineStatusesReadAsPanelPackageStatuses(string value, string raw, ShipmentPackageStatus status)
    {
        Assert.Equal(raw, PttAvmOrderMapper.LineStatus(value));
        Assert.Equal(status, TrendyolShipmentPackageStatusPolicy.FromRemote(raw));
    }

    [Fact]
    public void AnUnknownLineStatusIsKeptForReview() =>
        Assert.Equal("Unknown:yeni_durum", PttAvmOrderMapper.LineStatus("yeni_durum"));

    // Item 6: a line of unknown status is not hidden behind a known, less advanced one; the package is reviewed.
    [Fact]
    public void AnUnknownLineStatusPutsThePackageUnderReview()
    {
        var status = PttAvmOrderMapper.PackageStatus(["Created", "Unknown:yeni_durum", "Shipped"]);

        Assert.Equal("Unknown:yeni_durum", status);
        Assert.Equal(ShipmentPackageStatus.ManualReview, TrendyolShipmentPackageStatusPolicy.FromRemote(status));
        Assert.Equal("Created", PttAvmOrderMapper.PackageStatus(["Shipped", "Created", "Cancelled"]));
        Assert.Equal("Cancelled", PttAvmOrderMapper.PackageStatus(["Cancelled"]));
    }

    [Fact]
    public void AParcelBackWithTheSenderIsReturnedLikeTrendyols()
    {
        var ptt = TrendyolShipmentPackageStatusPolicy.FromRemote(PttAvmOrderMapper.PackageStatus([PttAvmOrderMapper.LineStatus("gondericisine_teslim_edildi")]));

        Assert.Equal(TrendyolShipmentPackageStatusPolicy.FromRemote("UnDeliveredAndReturned"), ptt);
        Assert.Equal(ShipmentPackageStatus.Returned, ptt);
        // Its only package back with the sender returned every unit: no sale invoice (InvoiceSaleReturnPolicy, 6 Nov 2026).
        Assert.Equal(InvoiceSaleReturnScope.Full, InvoiceSaleReturnPolicy.Classify(
            [new InvoiceLineUnits(Guid.NewGuid(), 100m, 1m, OrderLineReturnPolicy.ReturnedUnits(1m, orderReturned: ptt == ShipmentPackageStatus.Returned))]));
        var ordered = new DateTimeOffset(2026, 10, 21, 9, 0, 0, TimeSpan.Zero);
        Assert.True(PttAvmOrderMapper.StatusObservedAt(ordered, "UndeliveredAndReturned") > PttAvmOrderMapper.StatusObservedAt(ordered, "Undelivered"));
    }

    [Fact]
    public void EachPackageStatusIsItsOwnLaterEvent()
    {
        var ordered = new DateTimeOffset(2026, 10, 21, 9, 0, 0, TimeSpan.Zero);
        string[] path = ["Awaiting", "Created", "Shipped", "Delivered", "Returned"];

        var times = path.Select(status => PttAvmOrderMapper.StatusObservedAt(ordered, status)).ToArray();

        Assert.Equal(times.OrderBy(x => x), times);
        Assert.Equal(times.Length, times.Distinct().Count());
        Assert.True(PttAvmOrderMapper.StatusObservedAt(ordered, "Cancelled") > PttAvmOrderMapper.StatusObservedAt(ordered, "Shipped"));
    }

    [Theory]
    [InlineData("PTT-ATEST0001-071024", 2024, 10, 7)]
    [InlineData("PTT-LTEST0001-211024", 2024, 10, 21)]
    public void TheOrderNumberNamesTheOrderDay(string orderNumber, int year, int month, int day) =>
        Assert.Equal(new DateTime(year, month, day), PttAvmOrderMapper.OrderDay(orderNumber));

    [Theory]
    [InlineData("PTT-ATEST0001")]
    [InlineData("PTT-ATEST0001-991324")]
    [InlineData("")]
    public void AnOrderNumberWithoutADayNamesNone(string orderNumber) => Assert.Null(PttAvmOrderMapper.OrderDay(orderNumber));

    [Fact]
    public async Task AnAnswerOfAnotherShapeIsAContractViolation()
    {
        var handler = new CapturingHandler(_ => Respond(HttpStatusCode.OK, OrdersAnswer.Replace("TedarikciSiparisKontrolV2", "BaskaBirSey", StringComparison.Ordinal)));

        var result = await Client(handler).ReadOrdersAsync(Account(), new DateTime(2026, 10, 20), new DateTime(2026, 10, 21), CancellationToken.None);

        Assert.Equal("PTTAVM_ORDER_CONTRACT_INVALID", result.Error!.Code);
    }

    [Fact]
    public void HistoryWindowsStayWithinPttAvmsFortyDays()
    {
        var now = new DateTimeOffset(2026, 10, 21, 20, 0, 0, TimeSpan.Zero);
        var start = PttAvmOrderHistoryPolicy.StartDay(true, null, now);

        var windows = PttAvmOrderHistoryPolicy.Windows(start, now);

        Assert.Equal(new DateTime(2026, 7, 21), start);
        Assert.Equal(start, windows[0].Start);
        Assert.Equal(new DateTime(2026, 10, 22), windows[^1].End);
        Assert.All(windows, window => Assert.True(window.End - window.Start <= PttAvmHttpClient.MaxOrderWindow));
        Assert.All(windows.Zip(windows.Skip(1)), pair => Assert.Equal(pair.First.End, pair.Second.Start));
        // An incremental run re-reads the last two days.
        Assert.Equal(new DateTime(2026, 10, 19), PttAvmOrderHistoryPolicy.StartDay(false, now.AddMinutes(-2), now));
    }

    [Fact]
    public void TheOpenOrderScanStartsAtTheOldestRecentOpenOrder()
    {
        var now = new DateTimeOffset(2026, 10, 21, 20, 0, 0, TimeSpan.Zero);

        Assert.Null(PttAvmOrderHistoryPolicy.OpenOrderStartDay([], now));
        Assert.Null(PttAvmOrderHistoryPolicy.OpenOrderStartDay([now.AddMonths(-5)], now));
        Assert.Equal(new DateTime(2026, 9, 2), PttAvmOrderHistoryPolicy.OpenOrderStartDay([now.AddDays(-3), now.AddDays(-49), now.AddMonths(-5)], now));
    }

    [Fact]
    public void PttAvmOrderReadsHaveTheirOwnJobTypesLaneAndSchedule()
    {
        Assert.Equal(MarketplaceJobTypes.PttAvmOrderSync, MarketplaceJobTypes.ForPlatform("PTTAVM", MarketplaceJobTypes.OrderSync));
        Assert.Equal(MarketplaceJobTypes.PttAvmOrderRecoverySync, MarketplaceJobTypes.ForPlatform("PTTAVM", MarketplaceJobTypes.OrderRecoverySync));
        Assert.Equal(MarketplaceJobTypes.PttAvmOrderStatusSync, MarketplaceJobTypes.ForPlatform("PTTAVM", MarketplaceJobTypes.OrderStatusSync));
        foreach (var type in new[] { MarketplaceJobTypes.PttAvmOrderSync, MarketplaceJobTypes.PttAvmOrderRecoverySync, MarketplaceJobTypes.PttAvmOrderStatusSync })
        {
            Assert.True(MarketplaceJobTypes.IsMarketplaceProcessorJob(type));
            Assert.Equal("orders", MarketplaceSyncExecutionLock.GroupFor(type));
            Assert.Equal("pttavm-orders", WorkerLanes.LaneFor(type, JobPriorityPolicy.Realtime));
        }
        Assert.True(ScheduledJobProducer.SupportsPttAvmScheduledPolicy("ORDERS"));
        Assert.True(ScheduledJobProducer.SupportsPttAvmScheduledPolicy("ORDER_LIFECYCLE"));
        Assert.False(ScheduledJobProducer.SupportsPttAvmScheduledPolicy("QUESTIONS"));
        Assert.False(ScheduledJobProducer.DefaultPolicyEnabled("PTTAVM", MarketplaceExternalWritePolicies.Stock));
        Assert.Equal((120, 30), ScheduledOrderPollingCadencePolicy.ForPlatform("PTTAVM", "ORDERS", 60, 30));
        Assert.Equal((900, 30), ScheduledOrderPollingCadencePolicy.ForPlatform("PTTAVM", "ORDER_LIFECYCLE", 120, 60));
        var plan = MarketplaceConnectionService.CreateInitialDataSyncPlan("PTTAVM", Guid.NewGuid(), false);
        Assert.Equal([MarketplaceJobTypes.PttAvmReferenceSync, MarketplaceJobTypes.PttAvmOrderRecoverySync, MarketplaceJobTypes.ReturnSync], plan.Select(x => x.JobType));
        Assert.Contains("\"resourceType\":\"CATEGORIES\"", plan[0].PayloadJson);
    }

    // GetCategoryTree as published (one branch), with a second root and a repeated id.
    private const string CategoryTreeAnswer = """
        <s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/">
           <s:Body>
              <GetCategoryTreeResponse xmlns="http://tempuri.org/">
                 <GetCategoryTreeResult xmlns:a="http://schemas.datacontract.org/2004/07/ePttAVMService" xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
                    <a:success>true</a:success>
                    <a:category_tree>
                       <a:Category>
                          <a:id>4</a:id><a:name>Kozmetik &amp; Kişisel Bakım</a:name><a:parent_id>0</a:parent_id><a:updated_at>10/14/2022 1:42:14 AM</a:updated_at>
                          <a:children>
                             <a:Category>
                                <a:id>868</a:id><a:name>Kozmetik</a:name><a:parent_id>4</a:parent_id>
                                <a:children>
                                   <a:Category>
                                      <a:id>869</a:id><a:name>Parfüm</a:name><a:parent_id>868</a:parent_id>
                                      <a:children>
                                         <a:Category><a:id>870</a:id><a:name>Erkek Parfüm</a:name><a:parent_id>869</a:parent_id><a:children i:nil="true"/></a:Category>
                                      </a:children>
                                   </a:Category>
                                </a:children>
                             </a:Category>
                          </a:children>
                       </a:Category>
                       <a:Category>
                          <a:id>20</a:id><a:name>Elektronik</a:name><a:parent_id>0</a:parent_id><a:children/>
                       </a:Category>
                       <a:Category>
                          <a:id>868</a:id><a:name>Kozmetik (tekrar)</a:name><a:parent_id>0</a:parent_id>
                       </a:Category>
                    </a:category_tree>
                    <a:error i:nil="true"/>
                 </GetCategoryTreeResult>
              </GetCategoryTreeResponse>
           </s:Body>
        </s:Envelope>
        """;

    [Fact]
    public async Task TheCategoryTreeIsReadInOneRequestWithPathsAndLeaves()
    {
        var handler = new CapturingHandler(_ => Respond(HttpStatusCode.OK, CategoryTreeAnswer));

        var result = await Client(handler).ReadCategoriesAsync(Account(), CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.SafeMessage);
        var items = result.Value!.Items;
        // Parents first (by depth, then path); the repeated 868 keeps its first place.
        Assert.Equal(["20", "4", "868", "869", "870"], items.Select(x => x.ExternalId));
        var leaf = items.Single(x => x.ExternalId == "870");
        Assert.Equal("869", leaf.ParentExternalId);
        Assert.Equal("Kozmetik & Kişisel Bakım / Kozmetik / Parfüm / Erkek Parfüm", leaf.Path);
        Assert.Equal(3, leaf.Depth);
        Assert.True(leaf.IsLeaf);
        Assert.False(items.Single(x => x.ExternalId == "869").IsLeaf);
        Assert.True(items.Single(x => x.ExternalId == "20").IsLeaf);
        Assert.Null(items.Single(x => x.ExternalId == "4").ParentExternalId);
        Assert.Equal("Kozmetik", items.Single(x => x.ExternalId == "868").Name);
        XNamespace tem = PttAvmHttpClient.ServiceNamespace;
        var body = XDocument.Parse(Assert.Single(handler.Requests).Body!).Descendants(tem + "GetCategoryTree").Single();
        Assert.Equal("0", body.Element(tem + "parent_id")!.Value);
    }

    [Fact]
    public async Task AnUnsuccessfulCategoryAnswerIsAContractViolation()
    {
        var failed = CategoryTreeAnswer.Replace("<a:success>true</a:success>", "<a:success>false</a:success>", StringComparison.Ordinal);

        var result = await Client(new CapturingHandler(_ => Respond(HttpStatusCode.OK, failed))).ReadCategoriesAsync(Account(), CancellationToken.None);

        Assert.Equal("PTTAVM_REFERENCE_CONTRACT_INVALID", result.Error!.Code);
    }

    // StokKontrolListesi as published, with a second product carrying variants in the write-side shape.
    private const string ProductListAnswer = """
        <s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/">
           <s:Body>
              <StokKontrolListesiResponse xmlns="http://tempuri.org/">
                 <StokKontrolListesiResult xmlns:a="http://schemas.datacontract.org/2004/07/ePttAVMService" xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
                    <a:StokKontrolDetay>
                       <a:Aciklama>Kısa açıklama</a:Aciklama>
                       <a:Aktif>true</a:Aktif>
                       <a:Barkod>markaekleme1</a:Barkod>
                       <a:Desi>1</a:Desi>
                       <a:KDVOran>20</a:KDVOran>
                       <a:KDVli>0</a:KDVli>
                       <a:KDVsiz>7499.167</a:KDVsiz>
                       <a:Miktar>1</a:Miktar>
                       <a:Resim1Stream i:nil="true"/>
                       <a:Resim1Url>https://cdn.example.com/a.jpg</a:Resim1Url>
                       <a:Resim2Url/>
                       <a:RowCount>4755</a:RowCount>
                       <a:UrunAdi>marka ekleme Soap UI</a:UrunAdi>
                       <a:UrunId>1234811128</a:UrunId>
                       <a:UrunKodu>MARKA_EKLEME_1</a:UrunKodu>
                       <a:UzunAciklama>uzun açıklama</a:UzunAciklama>
                       <a:VariantListesi i:nil="true"/>
                       <a:YeniKategoriId>1632</a:YeniKategoriId>
                    </a:StokKontrolDetay>
                    <a:StokKontrolDetay>
                       <a:Aktif>false</a:Aktif>
                       <a:Barkod>tshirt-1072</a:Barkod>
                       <a:KDVOran>10</a:KDVOran>
                       <a:KDVli>110</a:KDVli>
                       <a:Miktar>21</a:Miktar>
                       <a:RowCount>4755</a:RowCount>
                       <a:UrunAdi>Tişört</a:UrunAdi>
                       <a:UrunId>744445043</a:UrunId>
                       <a:VariantListesi>
                          <a:Variant>
                             <a:Attributes>
                                <a:Attribute><a:Definition>Renk</a:Definition><a:Value>Kırmızı</a:Value></a:Attribute>
                                <a:Attribute><a:Definition>Beden</a:Definition><a:Value>XL</a:Value></a:Attribute>
                             </a:Attributes>
                             <a:Price>10</a:Price>
                             <a:Quantity>16</a:Quantity>
                             <a:VariantBarcode>tshirt-kirmizi-xl</a:VariantBarcode>
                          </a:Variant>
                          <a:Variant>
                             <a:Attributes>
                                <a:Attribute><a:Definition>Renk</a:Definition><a:Value>Mavi</a:Value></a:Attribute>
                             </a:Attributes>
                             <a:Quantity>5</a:Quantity>
                          </a:Variant>
                       </a:VariantListesi>
                       <a:YeniKategoriId>0</a:YeniKategoriId>
                    </a:StokKontrolDetay>
                 </StokKontrolListesiResult>
              </StokKontrolListesiResponse>
           </s:Body>
        </s:Envelope>
        """;

    [Fact]
    public void AVatExclusivePriceIsNoSalePriceWhenTheVatRateIsUnknown()
    {
        static XElement Row(string fields) => XElement.Parse($"<StokKontrolDetay>{fields}</StokKontrolDetay>");
        Assert.Equal(120m, PttAvmProductMapper.SalePrice(Row("<KDVli>0</KDVli><KDVsiz>100</KDVsiz>"), 20m));
        // Half a kuruş is rounded up, as on the price that goes out (110,385).
        Assert.Equal(110.39m, PttAvmProductMapper.SalePrice(Row("<KDVli>0</KDVli><KDVsiz>100.35</KDVsiz>"), 10m));
        Assert.Null(PttAvmProductMapper.SalePrice(Row("<KDVli>0</KDVli><KDVsiz>100</KDVsiz>"), null));
        Assert.Equal(110m, PttAvmProductMapper.SalePrice(Row("<KDVli>110</KDVli><KDVsiz>100</KDVsiz>"), null));
    }

    [Fact]
    public async Task AProductPageMapsBarcodesPricesStockAndVariants()
    {
        var handler = new CapturingHandler(_ => Respond(HttpStatusCode.OK, ProductListAnswer));

        var result = await Client(handler).ReadProductPageAsync(Account(), null, null, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.SafeMessage);
        var page = result.Value!;
        Assert.Equal(4755, page.TotalCount);
        Assert.True(page.HasMore);
        Assert.Equal("1:markaekleme1", page.NextCursor);
        var simple = page.Items[0];
        Assert.Equal("1234811128", simple.ExternalProductId);
        Assert.Equal("1632", simple.CategoryExternalId);
        Assert.Equal("uzun açıklama", simple.Description);
        Assert.Equal(["https://cdn.example.com/a.jpg"], simple.ImageUrls);
        var only = Assert.Single(simple.Variants);
        Assert.Equal("markaekleme1", only.Barcode);
        // The stock code is UrunKodu; the barcode stays the barcode.
        Assert.Equal("MARKA_EKLEME_1", only.Sku);
        Assert.Null(only.ModelCode);
        // KDVli is 0 in the sample: the price is worked out from KDVsiz and the VAT rate.
        Assert.Equal(8999.00m, only.SalePrice);
        Assert.Equal(20m, only.VatRate);
        Assert.Equal(1m, only.StockQuantity);
        Assert.False(only.Archived);
        var withVariants = page.Items[1];
        Assert.Null(withVariants.CategoryExternalId);
        var variant = Assert.Single(withVariants.Variants);
        Assert.Equal("tshirt-kirmizi-xl", variant.Barcode);
        Assert.Equal(120m, variant.SalePrice);
        Assert.Equal(16m, variant.StockQuantity);
        Assert.True(variant.Archived);
        Assert.Equal("Kırmızı", variant.Options["Renk"]);
        Assert.Equal("XL", variant.Options["Beden"]);
        // The variant without a barcode is reported, not imported.
        Assert.Contains(page.Issues!, issue => issue.Code == "PRODUCT_VARIANT_INVALID");
        XNamespace tem = PttAvmHttpClient.ServiceNamespace;
        var body = XDocument.Parse(handler.Requests.Single(x => x.Headers["SOAPAction"].Contains("StokKontrolListesi", StringComparison.Ordinal)).Body!).Descendants(tem + "StokKontrolListesi").Single();
        Assert.Equal(StoreId, body.Element(tem + "ShopId")!.Value);
        Assert.Equal("0", body.Element(tem + "SearchAktifPasif")!.Value);
        Assert.Equal("0", body.Element(tem + "SearchPage")!.Value);
    }

    [Fact]
    public async Task APageThatRepeatsTheFirstOneEndsTheScan()
    {
        var handler = new CapturingHandler(_ => Respond(HttpStatusCode.OK, ProductListAnswer));

        var result = await Client(handler).ReadProductPageAsync(Account(), "3:markaekleme1", null, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Empty(result.Value!.Items);
        Assert.False(result.Value.HasMore);
        Assert.Contains(result.Value.Issues!, issue => issue.Code == "PTTAVM_PRODUCT_PAGE_REPEATED");
        XNamespace tem = PttAvmHttpClient.ServiceNamespace;
        Assert.Equal("3", XDocument.Parse(handler.Requests[0].Body!).Descendants(tem + "SearchPage").Single().Value);
    }

    [Fact]
    public async Task ABarcodeLookupReadsOnePageOnly()
    {
        var handler = new CapturingHandler(_ => Respond(HttpStatusCode.OK, ProductListAnswer));

        var result = await Client(handler).ReadProductPageAsync(Account(), null, "tshirt-1072", CancellationToken.None);

        Assert.False(result.Value!.HasMore);
        XNamespace tem = PttAvmHttpClient.ServiceNamespace;
        Assert.Equal("tshirt-1072", XDocument.Parse(handler.Requests[0].Body!).Descendants(tem + "SearchBarkod").Single().Value);
    }

    [Theory]
    [InlineData(0, 100, 4755, true)]
    [InlineData(47, 100, 4755, false)]
    [InlineData(0, 100, null, true)]
    [InlineData(0, 3, 3, false)]
    public void TheScanStopsOncePagesCoverTheRowCount(int page, int items, int? total, bool expected) =>
        Assert.Equal(expected, PttAvmHttpClient.MorePages(page, items, total));

    [Fact]
    public void PttAvmCategoriesHaveTheirOwnReferenceJobAndDailySchedule()
    {
        Assert.Equal(MarketplaceJobTypes.PttAvmReferenceSync, MarketplaceJobTypes.ForPlatform("PTTAVM", MarketplaceJobTypes.ReferenceSync));
        Assert.True(MarketplaceJobTypes.IsMarketplaceProcessorJob(MarketplaceJobTypes.PttAvmReferenceSync));
        Assert.Equal(MarketplaceJobTypes.ProductSync, MarketplaceJobTypes.ForPlatform("PTTAVM", MarketplaceJobTypes.ProductSync));
        Assert.True(ScheduledJobProducer.SupportsPttAvmScheduledPolicy("REFERENCE_DATA"));
        Assert.True(CatalogProductQueryService.TryProductPlatformFilter("PTTAVM:ACTIVE", out var code, out _));
        Assert.Equal("PTTAVM", code);
    }

    [Fact]
    public void ReturnedOrderLinesBecomeOneCompletedReturn()
    {
        var claim = PttAvmHttpClient.ReturnClaim(OrderFromList("PTT-ATEST0001-071024"))!;

        Assert.Equal("iade:PTT-ATEST0001-071024", claim.ExternalClaimId);
        Assert.Equal("PTT-ATEST0001-071024", claim.ExternalOrderId);
        Assert.Equal(ReturnClaimStatus.Completed, MarketplaceReturnStatus.Canonicalize(claim.RawStatus, null));
        // Only the returned line, not the cancelled one.
        var line = Assert.Single(claim.Lines);
        Assert.Equal("229000001", line.ExternalOrderLineId);
        Assert.Equal(1m, line.Quantity);
        Assert.Equal("2710000000001", claim.CargoTrackingNumber);
        Assert.Equal(new DateTimeOffset(2024, 10, 7, 14, 38, 29, TimeSpan.Zero), claim.OrderCreatedAt);
    }

    [Fact]
    public void AnOrderWithoutReturnedLinesHasNoReturn()
    {
        Assert.Null(PttAvmHttpClient.ReturnClaim(OrderFromList("PTT-OPEN12345-211026")));
        Assert.Null(PttAvmHttpClient.ReturnClaim(OrderFromList("PTT-LTEST0001-211024")));
    }

    [Fact]
    public async Task ReturnDecisionsAreNeverSentToPttAvm()
    {
        var handler = new CapturingHandler(_ => throw new InvalidOperationException());
        IReturnPort port = Client(handler);

        var result = await port.ExecuteAsync(new AdapterContext(Guid.NewGuid(), Guid.NewGuid(), "c", "k", Now), new("iade:PTT-1", ["1"], "APPROVE", null, null, []), CancellationToken.None);

        Assert.Equal("PTTAVM_RETURN_ACTION_UNSUPPORTED", result.Error!.Code);
        Assert.Empty(handler.Requests);
        Assert.True(ScheduledJobProducer.SupportsPttAvmScheduledPolicy("RETURNS"));
    }

    private const string InvoicePayload = """{"invoiceLink":"https://panel.ravencia.com/api/v1/public/invoices/abc/document","invoiceNumber":"RVC2026000001","orderNumber":"PTT-ATEST0001-071024","lineItemIds":["229000001","229000001","x"]}""";

    [Fact]
    public void AnInvoiceRequestCarriesThePdfLinkTheOrderAndItsLines()
    {
        var request = PttAvmInvoiceMapper.Request(InvoicePayload);

        Assert.Null(request.Error);
        Assert.Equal([229000001L], request.LineItemIds);
        var envelope = PttAvmHttpClient.SoapEnvelope(PttAvmHttpClient.SaveInvoice, Account(), Now, PttAvmInvoiceMapper.Parameters(request));
        XNamespace tem = PttAvmHttpClient.ServiceNamespace, arr = PttAvmHttpClient.ArrayNamespace;
        var body = XDocument.Parse(envelope).Descendants(tem + "SaveInvoince").Single();
        Assert.Equal(["lineItemId", "orderId", "content", "url"], body.Elements().Select(x => x.Name.LocalName));
        Assert.Equal("229000001", body.Element(tem + "lineItemId")!.Element(arr + "int")!.Value);
        Assert.Equal("PTT-ATEST0001-071024", body.Element(tem + "orderId")!.Value);
        Assert.Equal(request.Link, body.Element(tem + "url")!.Value);
    }

    [Fact]
    public void AnInvoiceRequestWithoutLinesOrHttpsIsRefused()
    {
        Assert.NotNull(PttAvmInvoiceMapper.Request("""{"invoiceLink":"https://x.test/a.pdf","orderNumber":"PTT-1-010125","lineItemIds":[]}""").Error);
        Assert.NotNull(PttAvmInvoiceMapper.Request("""{"invoiceLink":"http://x.test/a.pdf","orderNumber":"PTT-1-010125","lineItemIds":["1"]}""").Error);
    }

    [Fact]
    public async Task NoInvoiceIsSentWhileExternalWritesAreOff()
    {
        var handler = new CapturingHandler(_ => throw new InvalidOperationException());
        var client = Client(handler, globalWrites: false);

        var blocked = client.WriteBlocked<InvoiceDeliveryResult>(Account(status: "ACTIVE", connectionWrites: true), "fatura linki");

        Assert.Equal("PTTAVM_EXTERNAL_WRITES_DISABLED", blocked!.Error!.Code);
        Assert.Null(Client(handler, globalWrites: true).WriteBlocked<InvoiceDeliveryResult>(Account(status: "ACTIVE", connectionWrites: true), "fatura linki"));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("<a:Error_Message i:nil=\"true\"/><a:Success>true</a:Success>", PttAvmInvoiceMapper.SaveOutcome.Saved)]
    [InlineData("<a:Error_Message>işlem gerçekleştirilmiştir.</a:Error_Message><a:Success>false</a:Success>", PttAvmInvoiceMapper.SaveOutcome.Unclear)]
    [InlineData("<a:Error_Message>Sipariş bulunamadı.</a:Error_Message><a:Success>false</a:Success>", PttAvmInvoiceMapper.SaveOutcome.Rejected)]
    public void TheInvoiceAnswerIsReadWithoutGuessing(string fields, PttAvmInvoiceMapper.SaveOutcome expected)
    {
        var result = XElement.Parse($"""<SaveInvoinceResult xmlns:a="{PttAvmHttpClient.ContractNamespace}" xmlns:i="{PttAvmHttpClient.InstanceNamespace}">{fields}</SaveInvoinceResult>""");

        Assert.Equal(expected, PttAvmInvoiceMapper.Outcome(result));
    }

    [Fact]
    public void TheOrderLinesTellWhetherAnInvoiceIsHeld()
    {
        // Lines without the flag answer nothing; the cancelled line never counts.
        Assert.Null(PttAvmInvoiceMapper.Invoiced(OrderFromList("PTT-ATEST0001-071024")));
        Assert.False(PttAvmInvoiceMapper.Invoiced(WithLiveLineInvoiceFlag("false")));
        Assert.True(PttAvmInvoiceMapper.Invoiced(WithLiveLineInvoiceFlag("true")));

        // The order sync carries only a yes: a false flag proves nothing (an invoice uploaded in PTT AVM's panel leaves it).
        Assert.Null(OrderFromList("PTT-ATEST0001-071024").Packages.Single().Invoice);
        Assert.Null(WithLiveLineInvoiceFlag("false").Packages.Single().Invoice);
        Assert.Equal("INVOICED", WithLiveLineInvoiceFlag("true").Packages.Single().Invoice?.RawStatus);
    }

    // O5 + one rule for every marketplace (5 Nov 2026, replacing O12's refusal): a line total written with a decimal comma
    // ("41,25", once read as 4125) cannot be read. The order is kept for shipping without that line, its package counts
    // it, the line is never guessed, and the known lines alone conclude no invoice; the other orders come in as before.
    [Fact]
    public void AnOrderWithAnUnreadableLineIsKeptWithTheLineCounted()
    {
        var answer = OrderListAnswer.Replace("<a:KdvDahilToplamTutar>41.25</a:KdvDahilToplamTutar>", "<a:KdvDahilToplamTutar>41,25</a:KdvDahilToplamTutar>", StringComparison.Ordinal);
        Assert.NotEqual(OrderListAnswer, answer);
        var (result, _) = PttAvmHttpClient.SoapResponse(HttpStatusCode.OK, answer, PttAvmHttpClient.Orders);

        var page = PttAvmOrderMapper.Page(result!);

        var order = Assert.Single(page.Items, order => order.ExternalOrderId == "PTT-ATEST0001-071024");
        Assert.DoesNotContain(order.Lines, line => line.ExternalLineId == "229000002");
        var package = Assert.Single(order.Packages);
        Assert.Equal(1, package.UnreadableLineCount);
        Assert.DoesNotContain(package.Allocations, allocation => allocation.ExternalLineId == "229000002");
        Assert.Null(package.Invoice);
        Assert.Contains(page.Items, order => order.ExternalOrderId == "PTT-LTEST0001-211024");
        Assert.Equal(
            new[] { ("ORDER_PACKAGE_LINE_INVALID", "order:PTT-ATEST0001-071024:229000002"), ("ORDER_AMOUNT_MAY_BE_INCOMPLETE", "order:PTT-ATEST0001-071024") },
            page.Issues!.Select(issue => (issue.Code, issue.Identity)).ToArray());
    }

    [Fact]
    public void ALineWithoutABarcodeTakesTheDocumentedStockCodeNeverTheProductOrLineId()
    {
        // UrunKodu "Ürün stok kod bilgisi" (pttavm-api-son.md:1619); UrunId and LineItemId are no stock code.
        var withCode = OrderListAnswer.Replace("<a:UrunBarkod>", "<a:UrunKodu>STK-9</a:UrunKodu><a:UrunBarkodX>", StringComparison.Ordinal)
            .Replace("</a:UrunBarkod>", "</a:UrunBarkodX>", StringComparison.Ordinal)
            .Replace("<a:VariantBarkod>", "<a:VariantBarkodX>", StringComparison.Ordinal)
            .Replace("</a:VariantBarkod>", "</a:VariantBarkodX>", StringComparison.Ordinal);
        Assert.NotEqual(OrderListAnswer, withCode);
        var (result, _) = PttAvmHttpClient.SoapResponse(HttpStatusCode.OK, withCode, PttAvmHttpClient.Orders);

        var lines = PttAvmOrderMapper.Page(result!).Items.SelectMany(order => order.Lines).ToList();

        Assert.NotEmpty(lines);
        Assert.All(lines, line => Assert.Equal("STK-9", line.Sku));
        Assert.All(lines, line => Assert.Null(line.Barcode));
    }

    private static RemoteOrder WithLiveLineInvoiceFlag(string flag)
    {
        var answer = OrderListAnswer.Replace("<a:IndirimPttavm>2.71</a:IndirimPttavm>", $"<a:IndirimPttavm>2.71</a:IndirimPttavm><a:IsInvoice>{flag}</a:IsInvoice>", StringComparison.Ordinal);
        var (result, _) = PttAvmHttpClient.SoapResponse(HttpStatusCode.OK, answer, PttAvmHttpClient.Orders);
        return PttAvmOrderMapper.Page(result!).Items.Single(x => x.ExternalOrderId == "PTT-ATEST0001-071024");
    }

    [Fact]
    public void APriceStockPayloadCarriesBarcodeVatPriceAndClampedStock()
    {
        var line = new PriceInventoryPushLine(Guid.NewGuid(), Guid.NewGuid(), "tshirt-1072", 12000m, 149.999m, 149.999m, "TRY", 3, 2, "hash");
        var payload = PttAvmPriceInventoryRules.Payload([(line, 20m), (line with { Barcode = "tshirt-1075", Quantity = -4 }, 18m)]);

        var items = PttAvmPriceInventoryRules.Items(payload)!;

        Assert.Equal(2, items.Count);
        Assert.Equal(new PttAvmPriceInventoryRules.Item("tshirt-1072", 150.00m, 20m, 9999), items[0]);
        // 18 % is not a PTT AVM rate: the VAT rate is left out and PTT AVM keeps its own.
        Assert.Equal(new PttAvmPriceInventoryRules.Item("tshirt-1075", 150.00m, null, 0), items[1]);
        var envelope = PttAvmHttpClient.SoapEnvelope(PttAvmHttpClient.StockPriceUpdate, Account(), Now, [new("items", PttAvmPriceInventoryRules.ItemsXml(items), Raw: true)]);
        XNamespace tem = PttAvmHttpClient.ServiceNamespace, ept = PttAvmHttpClient.RequestsNamespace;
        var requests = XDocument.Parse(envelope).Descendants(ept + "ProductStockPriceRequest").ToList();
        Assert.Equal(2, requests.Count);
        Assert.Equal(["Barcode", "PriceWithVAT", "Quantity", "VATRate"], requests[0].Elements().Select(x => x.Name.LocalName));
        Assert.Equal("150.00", requests[0].Element(ept + "PriceWithVAT")!.Value);
        Assert.Equal("20", requests[0].Element(ept + "VATRate")!.Value);
        Assert.Null(requests[1].Element(ept + "VATRate"));
        Assert.Single(XDocument.Parse(envelope).Descendants(tem + "items"));
    }

    [Theory]
    [InlineData("""{"items":[]}""")]
    [InlineData("""{"items":[{"barcode":"a","priceWithVat":1,"quantity":1}]}""")]
    [InlineData("""{"items":[{"barcode":"a","priceWithVat":10,"quantity":10000}]}""")]
    [InlineData("""{"items":[{"barcode":"a","priceWithVat":10,"quantity":1},{"barcode":"A","priceWithVat":10,"quantity":1}]}""")]
    [InlineData("""{"items":[{"barcode":"a","priceWithVat":10,"quantity":1,"vatRate":18}]}""")]
    [InlineData("""{"items":[{"barcode":"a","priceWithVat":10,"quantity":1,"variants":[{"attributes":[{"definition":"Renk","value":"Mavi"}],"quantity":1,"price":0}]}]}""")]
    [InlineData("""{"items":[{"barcode":"a","priceWithVat":10,"variants":[]}]}""")]
    [InlineData("""{"items":[{"barcode":"a","priceWithVat":10,"variants":[{"attributes":[],"quantity":1,"price":0}]}]}""")]
    [InlineData("""{"items":[{"barcode":"a","priceWithVat":10,"variants":[{"attributes":[{"definition":"Renk","value":"Mavi"}],"quantity":1,"price":0},{"attributes":[{"definition":"Renk","value":"mavi"}],"quantity":1,"price":0}]}]}""")]
    [InlineData("""{"items":[{"barcode":"a","priceWithVat":10,"variants":[{"attributes":[{"definition":"Renk","value":"Mavi"}],"quantity":1,"price":-9}]}]}""")]
    public void AnUnacceptablePriceStockPayloadIsRefused(string payload) => Assert.Null(PttAvmPriceInventoryRules.Items(payload));

    // A product with variants goes by its barcode without stock of its own; each variant is named by its attributes and
    // carries its stock and price difference, in the service schema's element order.
    [Fact]
    public void AProductWithVariantsIsSentByItsBarcodeWithEachVariantsAttributes()
    {
        var item = new PttAvmPriceInventoryRules.Item("MZDT002ECD", 699m, 10m, null,
            [new([new("Renk", "Lacivert"), new("Beden", "2XL")], 2, 0m), new([new("Renk", "Siyah"), new("Beden", "XL")], 3, 50m)]);

        var items = PttAvmPriceInventoryRules.Items(PttAvmPriceInventoryRules.Payload([item]))!;

        Assert.Equal(item, Assert.Single(items));
        var request = XElement.Parse($"<root>{PttAvmPriceInventoryRules.ItemsXml(items)}</root>").Elements().Single();
        Assert.Equal(["Barcode", "PriceWithVAT", "VATRate", "Variants"], request.Elements().Select(x => x.Name.LocalName));
        var variant = request.Descendants().First(x => x.Name.LocalName == "Variant");
        Assert.Equal(["Attributes", "Price", "Quantity"], variant.Elements().Select(x => x.Name.LocalName));
        Assert.Equal(["Renk", "Lacivert", "Beden", "2XL"], variant.Descendants().Where(x => x.Name.LocalName is "Definition" or "Value").Select(x => x.Value));
        Assert.Equal("50.00", request.Descendants().Where(x => x.Name.LocalName == "Price").Last().Value);
    }

    // GetProductsTrackingResult as published (three of its five barcodes).
    private const string TrackingAnswer = """
        <GetProductsTrackingResultResult xmlns:a="http://schemas.datacontract.org/2004/07/ePttAVMService.Model.Responses" xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
           <a:CreatedAt>2024-10-24T09:46:41.595Z</a:CreatedAt>
           <a:Progress>100</a:Progress>
           <a:Status>COMPLETED</a:Status>
           <a:TrackingId>671a178183f9c51388bbb169</a:TrackingId>
           <a:ProductsSubTrackingResult>
              <a:ProductBasedInfos>
                 <a:ProductBasedInfo>
                    <a:FailureReasons xmlns:b="http://schemas.microsoft.com/2003/10/Serialization/Arrays"><b:string>Ürünün KDV tanımı 0, 1, 10, 20 değerleri olabilir.</b:string></a:FailureReasons>
                    <a:Message>Ürün güncellemesi başarısız.</a:Message><a:Status>CANCELLED</a:Status><a:Barcode>tshirt-1071</a:Barcode><a:ProductId>744445042</a:ProductId>
                 </a:ProductBasedInfo>
                 <a:ProductBasedInfo>
                    <a:FailureReasons xmlns:b="http://schemas.microsoft.com/2003/10/Serialization/Arrays"/>
                    <a:Message>Ürün bilgilerinde herhangi bir değişiklik tespit edilemedi.</a:Message><a:Status>CANCELLED</a:Status><a:Barcode>tshirt-1073</a:Barcode><a:ProductId>744445044</a:ProductId>
                 </a:ProductBasedInfo>
                 <a:ProductBasedInfo>
                    <a:FailureReasons xmlns:b="http://schemas.microsoft.com/2003/10/Serialization/Arrays"><b:string>Fiyat kilidinden dolayı ürünün fiyatı güncellenemedi.</b:string></a:FailureReasons>
                    <a:Message>Ürün güncellendi.</a:Message><a:Status>COMPLETED</a:Status><a:Barcode>tshirt-1075</a:Barcode>
                 </a:ProductBasedInfo>
                 <a:ProductBasedInfo>
                    <a:FailureReasons xmlns:b="http://schemas.microsoft.com/2003/10/Serialization/Arrays"/>
                    <a:Message>Ürün güncellendi.</a:Message><a:Status>COMPLETED</a:Status><a:Barcode>tshirt-1076</a:Barcode>
                 </a:ProductBasedInfo>
              </a:ProductBasedInfos>
           </a:ProductsSubTrackingResult>
        </GetProductsTrackingResultResult>
        """;

    [Fact]
    public void TrackingResultsSayWhichBarcodesTookTheirPriceAndStock()
    {
        var status = PttAvmPriceInventoryRules.Tracking("t:671a", XElement.Parse(TrackingAnswer))!;

        Assert.Equal("COMPLETED", status.Status);
        var lines = status.Lines.ToDictionary(x => x.ExternalKey);
        Assert.False(lines["tshirt-1071"].Succeeded);
        Assert.Equal("PTTAVM_PRODUCT_UPDATE_CANCELLED", lines["tshirt-1071"].ErrorCode);
        Assert.Contains("KDV tanımı", lines["tshirt-1071"].Status);
        // Nothing to change counts as done.
        Assert.True(lines["tshirt-1073"].Succeeded);
        // Completed with a lock reason did not take everything.
        Assert.Equal("PTTAVM_PRODUCT_UPDATE_PARTIAL", lines["tshirt-1075"].ErrorCode);
        Assert.True(lines["tshirt-1076"].Succeeded);
        Assert.Equal("744445042", lines["tshirt-1071"].ExternalId);
    }

    [Fact]
    public void ATrackingStillWaitingIsInProgress()
    {
        var waiting = TrackingAnswer.Replace("<a:Status>COMPLETED</a:Status>\n           <a:TrackingId>", "<a:Status>InProgress</a:Status>\n           <a:TrackingId>", StringComparison.Ordinal)
            .Replace("<a:Status>COMPLETED</a:Status><a:Barcode>tshirt-1076</a:Barcode>", "<a:Status>Waiting</a:Status><a:Barcode>tshirt-1076</a:Barcode>", StringComparison.Ordinal);

        Assert.Equal("IN_PROGRESS", PttAvmPriceInventoryRules.Tracking("t:671a", XElement.Parse(waiting))!.Status);
    }

    [Fact]
    public void NoPriceOrStockIsSentWhileExternalWritesAreOff() =>
        Assert.Equal("PTTAVM_EXTERNAL_WRITES_DISABLED", Client(new CapturingHandler(_ => throw new InvalidOperationException())).WriteBlocked<RemoteOperationRef>(Account(status: "VERIFIED", connectionWrites: false), "fiyat-stok")!.Error!.Code);

    private static PttAvmProductPayloadRules.ProductDraft ProductDraft() =>
        new("8690000000017", "Gömlek", "Pamuklu gömlek", "1632", "GML-1", 250m, 20m, 12, 1m, ["https://cdn.example.com/a.jpg"]);

    [Fact]
    public void AProductSendCarriesTheDocumentedFieldsAndNoVariants()
    {
        var draft = PttAvmProductPayloadRules.Read(PttAvmProductPayloadRules.Payload(ProductDraft()), out var error);

        Assert.Null(error);
        Assert.Equal(ProductDraft() with { Images = draft!.Images }, draft);
        var envelope = PttAvmHttpClient.SoapEnvelope(PttAvmHttpClient.ProductUpsert, Account(), Now, [new("items", PttAvmProductPayloadRules.ItemsXml(draft), Raw: true)]);
        XNamespace ept = PttAvmHttpClient.RequestsNamespace;
        var request = XDocument.Parse(envelope).Descendants(ept + "ProductV3Request").Single();
        Assert.Equal(["Active", "Barcode", "CategoryId", "Desi", "Images", "LongDescription", "Name", "NoShippingProduct", "PriceWithVat", "ProductCode", "Quantity", "VATRate"], request.Elements().Select(x => x.Name.LocalName));
        Assert.Null(request.Element(ept + "Variants"));
        Assert.Equal("https://cdn.example.com/a.jpg", request.Element(ept + "Images")!.Element(ept + "ProductImageV3")!.Element(ept + "Url")!.Value);
        Assert.Equal("250.00", request.Element(ept + "PriceWithVat")!.Value);
    }

    [Theory]
    [InlineData("name", "")]
    [InlineData("priceWithVat", "1")]
    [InlineData("vatRate", "18")]
    [InlineData("desi", "0")]
    [InlineData("categoryId", "abc")]
    public void AProductBreakingPttAvmRulesIsNotSent(string field, string value)
    {
        var payload = System.Text.Json.Nodes.JsonNode.Parse(PttAvmProductPayloadRules.Payload(ProductDraft()))!.AsObject();
        payload[field] = field is "name" or "categoryId" ? value : decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture);

        Assert.Null(PttAvmProductPayloadRules.Read(payload.ToJsonString(), out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public void AProductLinkedToOtherBarcodesIsNotSentWithoutItsVariants()
    {
        Assert.Null(PttAvmProductPayloadRules.VariantDeletionRisk("8690000000017", []));
        Assert.Null(PttAvmProductPayloadRules.VariantDeletionRisk("8690000000017", ["8690000000017"]));
        Assert.Contains("8690000000024", PttAvmProductPayloadRules.VariantDeletionRisk("8690000000017", ["8690000000017", "8690000000024"]));
    }

    [Fact]
    public async Task ABarcodePttAvmListsWithVariantsIsNotSentWithoutThem()
    {
        var page = (await Client(new CapturingHandler(_ => Respond(HttpStatusCode.OK, ProductListAnswer))).ReadProductPageAsync(Account(), null, null, CancellationToken.None)).Value!;

        // tshirt-kirmizi-xl is a variant of tshirt-1072 on PTT AVM; markaekleme1 is a product without variants.
        Assert.NotNull(PttAvmProductPayloadRules.RemoteVariantRisk("tshirt-kirmizi-xl", page.Items));
        Assert.Null(PttAvmProductPayloadRules.RemoteVariantRisk("markaekleme1", page.Items));
        Assert.Null(PttAvmProductPayloadRules.RemoteVariantRisk("yeni-barkod", page.Items));
        Assert.Equal("APPROVED", PttAvmProductPayloadRules.PublicationStatus("markaekleme1", page.Items).Status);
        Assert.Equal("1234811128", PttAvmProductPayloadRules.PublicationStatus("markaekleme1", page.Items).ExternalProductId);
        Assert.Equal("NOT_FOUND", PttAvmProductPayloadRules.PublicationStatus("yeni-barkod", page.Items).Status);
    }

    // A product sent without variants deletes the variants PTT AVM holds under it: with the variant list unread, whether
    // it has any is unknown, and no write may leave the panel.
    [Fact]
    public async Task AProductWithoutVariantsIsNotSentWhileTheVariantListCannotBeRead()
    {
        var handler = new CapturingHandler(request => Operation(request) switch
        {
            "StokKontrolListesi" => Respond(HttpStatusCode.OK, ModelProductAnswer),
            "UpdateProductsV3" => throw new InvalidOperationException("No write may leave the panel."),
            _ => Respond(HttpStatusCode.InternalServerError, SecurityFault)
        });

        var result = await Client(handler, globalWrites: true).CreateSingleProductAsync(Account(status: "ACTIVE", connectionWrites: true), ProductDraft() with { Barcode = "FK4530", ProductCode = "FK4530" }, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.DoesNotContain(handler.Requests, request => request.Headers.TryGetValue("SOAPAction", out var action) && action.Contains("UpdateProductsV3", StringComparison.Ordinal));
    }

    // Scan A-1: the variant list behind the guard is read fresh, never from the scan's 15-minute cache. The cache holds a
    // list without this model; PTT AVM now lists FK453001 as a variant of FK4530, so a send without variants is refused.
    [Fact]
    public async Task AProductWithoutVariantsIsCheckedAgainstAFreshVariantListNotTheScansCache()
    {
        var variantReads = 0;
        var handler = new CapturingHandler(request => Operation(request) switch
        {
            "StokKontrolListesi" => Respond(HttpStatusCode.OK, ModelProductAnswer),
            "GetProductsWithVariants" => Respond(HttpStatusCode.OK, variantReads++ == 0 ? EmptyVariantsAnswer : VariantsAnswer),
            _ => throw new InvalidOperationException("No write may leave the panel.")
        });
        var client = Client(handler, globalWrites: true);
        var account = Account(status: "ACTIVE", connectionWrites: true);
        // A scan's first page fills the cache with a list that has no variants of FK4530.
        Assert.True((await client.ReadProductPageAsync(account, null, null, CancellationToken.None)).IsSuccess);

        var result = await client.CreateSingleProductAsync(account, ProductDraft() with { Barcode = "FK453001", ProductCode = "FK453001" }, CancellationToken.None);

        Assert.Equal(AdapterErrorClass.BusinessConflict, result.Error!.Class);
        Assert.Equal("PTTAVM_VARIANT_DELETION_RISK", result.Error.Code);
        Assert.Equal(2, variantReads);
        Assert.DoesNotContain(handler.Requests, request => request.Headers["SOAPAction"].Contains(PttAvmHttpClient.ProductUpsert, StringComparison.Ordinal));
    }

    // The one check the three variant-safe writes share (A-1): a failed list for the page or an unreadable entry of this
    // barcode (case-insensitive) is incomplete; another barcode's unreadable entry is not.
    [Fact]
    public void AProductPageIsIncompleteWhileTheVariantListOrOneOfItsOwnEntriesWasNotRead()
    {
        Assert.False(PttAvmProductPayloadRules.VariantReadIncomplete("FK4530", null));
        Assert.True(PttAvmProductPayloadRules.VariantReadIncomplete("FK4530", [new("PTTAVM_VARIANT_LIST_UNAVAILABLE", "0", "okunamadı")]));
        Assert.True(PttAvmProductPayloadRules.VariantReadIncomplete("FK4530", [new("PRODUCT_VARIANT_INVALID", "fk4530:Variant[Tanim]", "okunamadı")]));
        Assert.False(PttAvmProductPayloadRules.VariantReadIncomplete("FK4530", [new("PRODUCT_VARIANT_INVALID", "RVNC015:Variant[Tanim]", "okunamadı")]));
    }

    [Fact]
    public void NoProductIsSentWhileExternalWritesAreOff() =>
        Assert.Equal("PTTAVM_EXTERNAL_WRITES_DISABLED", Client(new CapturingHandler(_ => throw new InvalidOperationException())).WriteBlocked<RemoteOperationRef>(Account(status: "ACTIVE", connectionWrites: false), "ürün")!.Error!.Code);

    // A model family of two colours in three sizes, as the composer builds it.
    private static PttAvmProductPayloadRules.ProductDraft FamilyDraft() =>
        ProductDraft() with
        {
            Barcode = "MZDB003",
            ProductCode = "MZDB003",
            Quantity = 21,
            Variants =
            [
                new("mzdb003lacvertkahves", "Lacivert-Kahve", "S", 1), new("mzdb003lacvertkahvem", "Lacivert-Kahve", "M", 2), new("mzdb003lacvertkahvel", "Lacivert-Kahve", "L", 3),
                new("mzdb003yesls", "Yeşil", "S", 4), new("mzdb003yeslm", "Yeşil", "M", 5), new("mzdb003yesll", "Yeşil", "L", 6)
            ]
        };

    [Fact]
    public void AModelFamilyIsSentWithEveryVariantByBarcodeColourAndSize()
    {
        var draft = PttAvmProductPayloadRules.Read(PttAvmProductPayloadRules.Payload(FamilyDraft()), out var error);

        Assert.Null(error);
        Assert.Equal(FamilyDraft().Variants, draft!.Variants);
        Assert.True(PttAvmProductPayloadRules.IsVariantPayload(PttAvmProductPayloadRules.Payload(FamilyDraft())));
        Assert.False(PttAvmProductPayloadRules.IsVariantPayload(PttAvmProductPayloadRules.Payload(ProductDraft())));
        var envelope = PttAvmHttpClient.SoapEnvelope(PttAvmHttpClient.ProductUpsert, Account(), Now, [new("items", PttAvmProductPayloadRules.ItemsXml(draft), Raw: true)]);
        XNamespace ept = PttAvmHttpClient.RequestsNamespace;
        var request = XDocument.Parse(envelope).Descendants(ept + "ProductV3Request").Single();
        // Variants follows VATRate in ordinal (data-contract) order; the product is keyed by the model code.
        Assert.Equal(["Active", "Barcode", "CategoryId", "Desi", "Images", "LongDescription", "Name", "NoShippingProduct", "PriceWithVat", "ProductCode", "Quantity", "VATRate", "Variants"], request.Elements().Select(x => x.Name.LocalName));
        Assert.Equal("MZDB003", request.Element(ept + "Barcode")!.Value);
        Assert.Equal("21", request.Element(ept + "Quantity")!.Value);
        // The service WSDL: Variants is ArrayOfVariantV3 {VariantV3 {Attributes {VariantAttrV3 {Definition, Value}},
        // CatalogBarcode, Price, Quantity, VariantBarcode}}, every element in the Requests namespace, members in
        // alphabetical (data-contract) order. CatalogBarcode and Price are not sent.
        var variantList = request.Element(ept + "Variants")!;
        Assert.All(variantList.Elements(), element => Assert.Equal(ept + "VariantV3", element.Name));
        var variants = variantList.Elements(ept + "VariantV3").ToList();
        Assert.Equal(6, variants.Count);
        Assert.All(variants, variant => Assert.Equal([ept + "Attributes", ept + "Quantity", ept + "VariantBarcode"], variant.Elements().Select(x => x.Name)));
        Assert.Equal(["mzdb003lacvertkahves", "mzdb003lacvertkahvem", "mzdb003lacvertkahvel", "mzdb003yesls", "mzdb003yeslm", "mzdb003yesll"], variants.Select(x => x.Element(ept + "VariantBarcode")!.Value));
        Assert.Equal(["1", "2", "3", "4", "5", "6"], variants.Select(x => x.Element(ept + "Quantity")!.Value));
        Assert.All(variants, variant => Assert.All(variant.Element(ept + "Attributes")!.Elements(), element => Assert.Equal(ept + "VariantAttrV3", element.Name)));
        var attributes = variants[3].Element(ept + "Attributes")!.Elements(ept + "VariantAttrV3").ToList();
        Assert.Equal([("Renk", "Yeşil"), ("Beden", "S")], attributes.Select(x => (x.Element(ept + "Definition")!.Value, x.Element(ept + "Value")!.Value)));
        Assert.All(attributes, attribute => Assert.Equal([ept + "Definition", ept + "Value"], attribute.Elements().Select(x => x.Name)));
        // The exact XML of one variant as it goes.
        Assert.Contains("""<ept:VariantV3><ept:Attributes><ept:VariantAttrV3><ept:Definition>Renk</ept:Definition><ept:Value>Yeşil</ept:Value></ept:VariantAttrV3><ept:VariantAttrV3><ept:Definition>Beden</ept:Definition><ept:Value>S</ept:Value></ept:VariantAttrV3></ept:Attributes><ept:Quantity>4</ept:Quantity><ept:VariantBarcode>mzdb003yesls</ept:VariantBarcode></ept:VariantV3>""",
            PttAvmProductPayloadRules.ItemsXml(draft), StringComparison.Ordinal);
        // The ePttAVMService namespace's Variant names of the first send (skipped by PTT AVM) are gone.
        Assert.DoesNotContain(request.Descendants(), element => element.Name.LocalName is "Variant" or "VariantAttr" or "Miktar" or "VariantBarkod" or "Tanim" or "Deger");
    }

    [Fact]
    public void AFamilySendAnsweredUnderTheParentBarcodeAnswersForEveryCardVariant()
    {
        var parent = new RemoteOperationLine("MZ059YNC", true, "9001", null, false, "Completed");
        var refused = new RemoteOperationLine("mz059ync-02", false, "9001", "PTTAVM_PRODUCT_UPDATE_PARTIAL", false, "Beden geçersiz");
        var sibling = refused with { ExternalKey = "MZ059YNC-09" };
        var lines = new Dictionary<string, RemoteOperationLine>(StringComparer.OrdinalIgnoreCase) { ["MZ059YNC"] = parent, ["mz059ync-02"] = refused, ["MZ059YNC-09"] = sibling };

        var mapped = PttAvmProductPayloadRules.FamilyResultLines("mz059ync", lines, ["MZ059YNC-01", "MZ059YNC-02", "MZ059YNC-03"]);

        // A card variant's own row wins (case-insensitive), the others take the parent row; a sibling card's row is not this card's.
        Assert.Equal(["MZ059YNC-01", "MZ059YNC-02", "MZ059YNC-03"], mapped.Keys.Order(StringComparer.Ordinal));
        Assert.Same(parent, mapped["MZ059YNC-01"]);
        Assert.Same(refused, mapped["MZ059YNC-02"]);
        Assert.Same(parent, mapped["MZ059YNC-03"]);
        // Without a parent row a variant without its own row stays unanswered (the job goes to manual review).
        Assert.Equal(["MZ059YNC-02"], PttAvmProductPayloadRules.FamilyResultLines("MZ059YNC", new Dictionary<string, RemoteOperationLine> { ["MZ059YNC-02"] = refused }, ["MZ059YNC-01", "MZ059YNC-02"]).Keys);
        Assert.Equal("MZ059YNC", PttAvmProductPayloadRules.VariantParentBarcode(PttAvmProductPayloadRules.Payload(FamilyDraft() with { Barcode = "MZ059YNC" })));
        Assert.Null(PttAvmProductPayloadRules.VariantParentBarcode(PttAvmProductPayloadRules.Payload(ProductDraft())));
    }

    [Theory]
    [InlineData("""[{"barcode":"a1","color":"Mavi","size":"S","quantity":1},{"barcode":"A1","color":"Mavi","size":"M","quantity":1}]""")]
    [InlineData("""[{"barcode":"a1","color":"Mavi","size":"S","quantity":1},{"barcode":"a2","color":"mavi","size":"s","quantity":1}]""")]
    [InlineData("""[{"barcode":"a1","color":"","size":"S","quantity":1}]""")]
    [InlineData("""[{"barcode":"a1","color":"Mavi","size":"S","quantity":10000}]""")]
    [InlineData("""[{"barcode":"8690000000017","color":"Mavi","size":"S","quantity":1}]""")]
    public void AVariantListBreakingPttAvmRulesIsNotSent(string variants)
    {
        var payload = System.Text.Json.Nodes.JsonNode.Parse(PttAvmProductPayloadRules.Payload(ProductDraft()))!.AsObject();
        payload["variants"] = System.Text.Json.Nodes.JsonNode.Parse(variants);

        Assert.Null(PttAvmProductPayloadRules.Read(payload.ToJsonString(), out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public void TheMergeCarriesEveryPttAvmVariantAsItIsAndAddsThePanelVariantsItLacks()
    {
        var draft = FamilyDraft().Variants!;
        PttAvmProductPayloadRules.RemoteVariant[] remote =
        [
            new("MZDB003LACVERTKAHVES", "Lacivert-Kahve", "S", null, 7),
            new("mzdb003yesl2xl", "Yeşil", "2XL", null, 2)
        ];

        var merge = PttAvmProductPayloadRules.MergeVariants(draft, remote);

        // PTT AVM's own records first, with its barcode case and its stock; the panel's copy of a held variant is not sent.
        Assert.Empty(merge.Unreadable);
        Assert.Equal([new("MZDB003LACVERTKAHVES", "Lacivert-Kahve", "S", 7), new("mzdb003yesl2xl", "Yeşil", "2XL", 2)], merge.Variants.Take(2));
        Assert.Equal(draft.Skip(1), merge.Added);
        Assert.Equal(draft.Skip(1), merge.Variants.Skip(2));
        Assert.Equal(7, merge.Variants.Count);
        Assert.Null(PttAvmProductPayloadRules.MergeRefusal(merge.Variants));
        // Nothing on PTT AVM: the panel's family as it is.
        Assert.Equal(draft, PttAvmProductPayloadRules.MergeVariants(draft, []).Variants);
    }

    [Fact]
    public void AFamilyPttAvmHoldsWholeHasNothingToAdd()
    {
        var draft = FamilyDraft().Variants!;
        var remote = draft.Select(x => new PttAvmProductPayloadRules.RemoteVariant(x.Barcode.ToUpperInvariant(), x.Color, x.Size, null, 0)).ToList();

        var merge = PttAvmProductPayloadRules.MergeVariants(draft, remote);

        Assert.Empty(merge.Added);
        Assert.Empty(merge.Unreadable);
    }

    [Fact]
    public void APttAvmVariantThatCannotBeCarriedUnchangedIsListed()
    {
        PttAvmProductPayloadRules.RemoteVariant[] remote =
        [
            new(null, null, null, "Lacivert / L", 1),
            new("mzdb003siyahs", "Siyah", null, null, 1),
            new("mzdb003siyahm", "Siyah", "M", null, null),
            new("mzdb003siyahl", "Siyah", "L", null, 1.5m),
            new("mzdb003kirmizis", "Kırmızı", "S", null, 1),
            new("MZDB003KIRMIZIS", "Kırmızı", "S", null, 1)
        ];

        var merge = PttAvmProductPayloadRules.MergeVariants(FamilyDraft().Variants!, remote);

        // No barcode, no size, no stock, a fractional stock and a repeated barcode: none can be carried as it is.
        Assert.Equal([remote[0], remote[1], remote[2], remote[3], remote[5]], merge.Unreadable);
        var message = PttAvmProductPayloadRules.RemoteVariantUnreadableMessage(merge.Unreadable);
        Assert.StartsWith("PttAVM'deki bazı varyantların barkodu, renk/beden değeri veya stoğu okunamadı: Lacivert / L, mzdb003siyahs, mzdb003siyahm (Siyah / M)", message);
        var many = Enumerable.Range(1, 30).Select(index => new PttAvmProductPayloadRules.RemoteVariant($"mzdb003x{index}", null, null, null)).ToList();
        var longMessage = PttAvmProductPayloadRules.RemoteVariantUnreadableMessage(many);
        Assert.Contains("ve 22 varyant daha", longMessage);
        Assert.True(longMessage.Length <= 512);
    }

    [Fact]
    public void AMergedFamilyBreakingPttAvmLimitsIsRefused()
    {
        var panel = FamilyDraft().Variants!;
        var remote = Enumerable.Range(1, 95).Select(index => new PttAvmProductPayloadRules.RemoteVariant($"mzdb003r{index}", "Gri", $"B{index}", null, 1)).ToList();

        var over = PttAvmProductPayloadRules.MergeVariants(panel, remote);

        Assert.Equal(101, over.Variants.Count);
        Assert.Equal("PTTAVM_VARIANT_LIMIT_EXCEEDED", PttAvmProductPayloadRules.MergeRefusal(over.Variants)!.Value.Code);
        Assert.Null(PttAvmProductPayloadRules.MergeRefusal(PttAvmProductPayloadRules.MergeVariants(panel, remote.Take(94).ToList()).Variants));
        // A panel variant under a colour and size PTT AVM holds with another barcode would make two of one variant.
        var clash = PttAvmProductPayloadRules.MergeVariants(panel, [new("mzdb003eski", "yeşil", "s", null, 1)]);
        Assert.Equal("PTTAVM_VARIANT_OPTION_CONFLICT", PttAvmProductPayloadRules.MergeRefusal(clash.Variants)!.Value.Code);
        var stock = PttAvmProductPayloadRules.MergeVariants(panel, [new("mzdb003eski", "Gri", "S", null, 9990)]);
        Assert.Equal("PTTAVM_STOCK_TOTAL_TOO_HIGH", PttAvmProductPayloadRules.MergeRefusal(stock.Variants)!.Value.Code);
    }

    [Fact]
    public void TheVariantsPttAvmHoldsAreReadUnderTheParentBarcodeOnly()
    {
        RemoteCatalogVariant Variant(string? barcode, Dictionary<string, string> options) => new(barcode ?? "MZDB003/7101", "sku", barcode, "MZDB003", options, false, null, null, null, null, "TRY", "{}");
        RemoteCatalogProduct Product(string barcode, params RemoteCatalogVariant[] variants) => new("1", barcode, "Ürün", "", null, null, null, null, [], variants, "{}");
        RemoteCatalogProduct[] listed =
        [
            Product("MZDB003", Variant("mzdb003yesl2xl", new() { ["Varyant 1"] = "Yeşil", ["Varyant 2"] = "2XL" }), Variant(null, new() { [PttAvmVariantMapper.VariantNameOption] = "Lacivert / L" })),
            Product("MZDB0031", Variant("mzdb0031s", new() { ["Renk"] = "Mavi", ["Beden"] = "S" }))
        ];

        var remote = PttAvmProductPayloadRules.RemoteVariants("mzdb003", listed);

        Assert.Equal([new PttAvmProductPayloadRules.RemoteVariant("mzdb003yesl2xl", "Yeşil", "2XL", null), new PttAvmProductPayloadRules.RemoteVariant(null, null, null, "Lacivert / L")], remote);
        // The parent sold as a product without variants holds none.
        Assert.Empty(PttAvmProductPayloadRules.RemoteVariants("MZDB003", [Product("MZDB003", Variant("MZDB003", []))]));
    }

    [Fact]
    public async Task AModelFamilyIsSentWithPttAvmsVariantsAsTheyAreAndThePanelsNewOnes()
    {
        var logger = new CapturingLogger();
        var handler = new CapturingHandler(request => Operation(request) switch
        {
            "StokKontrolListesi" => Respond(HttpStatusCode.OK, ModelProductAnswer),
            // Without FK453001's price difference; FK453002 says no Aktif at all, which is no reason to stop.
            "GetProductsWithVariants" => Respond(HttpStatusCode.OK, VariantsAnswer.Replace("<a:Fiyat>25</a:Fiyat>", "<a:Fiyat>0</a:Fiyat>", StringComparison.Ordinal)),
            PttAvmHttpClient.ProductUpsert => Respond(HttpStatusCode.OK, ProductUpsertAnswer),
            _ => throw new InvalidOperationException("Unexpected operation.")
        });
        // fk453001 is on PTT AVM (as FK453001, stock 3); FK453002 is only there; FK453003 is only in the panel.
        var draft = ProductDraft() with { Barcode = "FK4530", ProductCode = "FK4530", Quantity = 103, Variants = [new("fk453001", "Bordo", "S", 99), new("FK453003", "Bordo", "L", 4)] };

        var result = await Client(handler, globalWrites: true, logger).CreateVariantProductAsync(Account(status: "ACTIVE", connectionWrites: true), draft, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("t:trk-fk4530", result.Value!.ExternalOperationId);
        var sent = Assert.Single(handler.Requests, request => request.Headers["SOAPAction"].Contains(PttAvmHttpClient.ProductUpsert, StringComparison.Ordinal));
        XNamespace ept = PttAvmHttpClient.RequestsNamespace;
        var request = XDocument.Parse(sent.Body!).Descendants(ept + "ProductV3Request").Single();
        var variants = request.Element(ept + "Variants")!.Elements(ept + "VariantV3").ToList();
        Assert.Equal(["FK453001", "FK453002", "FK453003"], variants.Select(x => x.Element(ept + "VariantBarcode")!.Value));
        Assert.Equal(["3", "6", "4"], variants.Select(x => x.Element(ept + "Quantity")!.Value));
        Assert.Equal([("Renk", "Bordo"), ("Beden", "M")], variants[1].Element(ept + "Attributes")!.Elements(ept + "VariantAttrV3").Select(x => (x.Element(ept + "Definition")!.Value, x.Element(ept + "Value")!.Value)));
        Assert.Equal("13", request.Element(ept + "Quantity")!.Value);
        Assert.Contains(logger.Messages, message => message.Contains("variant product request", StringComparison.Ordinal) && message.Contains("<ept:VariantBarcode>FK453002</ept:VariantBarcode>", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AModelFamilyPttAvmAlreadyHoldsWholeIsNotSent()
    {
        var handler = new CapturingHandler(request => Operation(request) switch
        {
            "StokKontrolListesi" => Respond(HttpStatusCode.OK, ModelProductAnswer),
            "GetProductsWithVariants" => Respond(HttpStatusCode.OK, VariantsAnswer),
            _ => throw new InvalidOperationException("No write may leave the panel.")
        });
        // The barcodes match PTT AVM's without regard to case.
        var draft = ProductDraft() with { Barcode = "FK4530", ProductCode = "FK4530", Variants = [new("fk453001", "Bordo", "S", 3), new("fk453002", "Bordo", "M", 6)] };

        var result = await Client(handler, globalWrites: true).CreateVariantProductAsync(Account(status: "ACTIVE", connectionWrites: true), draft, CancellationToken.None);

        Assert.Equal(PttAvmProductPayloadRules.VariantsAlreadyPresentCode, result.Error!.Code);
        Assert.Equal("PttAVM'de bu modelin bütün varyantları zaten var; gönderim yapılmadı.", result.Error.SafeMessage);
        Assert.DoesNotContain(handler.Requests, request => request.Headers["SOAPAction"].Contains(PttAvmHttpClient.ProductUpsert, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AModelFamilyWhosePttAvmVariantHasAPriceDifferenceKeepsIt()
    {
        var handler = new CapturingHandler(request => Operation(request) switch
        {
            "StokKontrolListesi" => Respond(HttpStatusCode.OK, ModelProductAnswer),
            "GetProductsWithVariants" => Respond(HttpStatusCode.OK, VariantsAnswer),
            PttAvmHttpClient.ProductUpsert => Respond(HttpStatusCode.OK, ProductUpsertAnswer),
            _ => throw new InvalidOperationException("Unexpected operation.")
        });
        var draft = ProductDraft() with { Barcode = "FK4530", ProductCode = "FK4530", Variants = [new("FK453003", "Bordo", "L", 4, 10m)] };

        var result = await Client(handler, globalWrites: true).CreateVariantProductAsync(Account(status: "ACTIVE", connectionWrites: true), draft, CancellationToken.None);

        // Owner decision of 18 Nov 2026: the difference PTT AVM holds for a variant not in the panel is written back as it
        // is, the panel's new variant carries its own; nothing is lost, so the send goes.
        Assert.True(result.IsSuccess);
        var sent = Assert.Single(handler.Requests, request => request.Headers["SOAPAction"].Contains(PttAvmHttpClient.ProductUpsert, StringComparison.Ordinal));
        XNamespace ept = PttAvmHttpClient.RequestsNamespace;
        var variants = XDocument.Parse(sent.Body!).Descendants(ept + "VariantV3").ToDictionary(x => x.Element(ept + "VariantBarcode")!.Value, x => x.Element(ept + "Price")?.Value);
        Assert.Equal(("25.00", null, "10.00"), (variants["FK453001"], variants["FK453002"], variants["FK453003"]));
    }

    [Fact]
    public void APttAvmVariantWithItsOwnPriceOrPassiveCannotBeCarriedButADifferenceAndUnknownFieldsPass()
    {
        PttAvmProductPayloadRules.RemoteVariant[] remote =
        [
            new("mzdb003a", "Gri", "S", null, 1, Price: 25m, PriceIsDifference: true),
            new("mzdb003b", "Gri", "M", null, 1, Price: 300m, PriceIsDifference: false),
            new("mzdb003c", "Gri", "L", null, 1, Active: false),
            new("mzdb003d", "Gri", "XL", null, 1, Price: -10m, Active: false),
            new("mzdb003e", "Gri", "2XL", null, 1),
            new("mzdb003f", "Gri", "3XL", null, 1, Price: 0m, PriceIsDifference: true, Active: true)
        ];

        var merge = PttAvmProductPayloadRules.MergeVariants(FamilyDraft().Variants!, remote);

        Assert.Empty(merge.Unreadable);
        // A price difference is carried (owner decision of 18 Nov 2026); a price of its own or a passive variant is not.
        Assert.Equal(["mzdb003b: kendi fiyatı 300,00 TL", "mzdb003c: pasif", "mzdb003d: pasif"], merge.NotCarriable.Select(x => $"{x.Variant.Barcode}: {x.Reason}"));
        Assert.Contains("mzdb003b: kendi fiyatı 300,00 TL; mzdb003c", PttAvmProductPayloadRules.RemoteVariantNotCarriableMessage(merge.NotCarriable));
    }

    [Fact]
    public void TheVariantsPriceAndActiveFlagAreReadFromPttAvm()
    {
        RemoteCatalogVariant Variant(string barcode, string rawJson) => new(barcode, "sku", barcode, "FK4530", new Dictionary<string, string> { ["Varyant 1"] = "Bordo", ["Varyant 2"] = "S" }, false, null, null, null, 3, "TRY", rawJson);
        RemoteCatalogProduct[] listed = [new("1", "FK4530", "Ürün", "", null, null, null, null, [], [
            Variant("FK453001", """{"Fiyat":"25","FiyatFarkiMi":"true","Aktif":"false"}"""),
            Variant("FK453002", "{}")], "{}")];

        var remote = PttAvmProductPayloadRules.RemoteVariants("FK4530", listed);

        Assert.Equal(new PttAvmProductPayloadRules.RemoteVariant("FK453001", "Bordo", "S", null, 3, 25m, true, false), remote[0]);
        Assert.Equal(new PttAvmProductPayloadRules.RemoteVariant("FK453002", "Bordo", "S", null, 3), remote[1]);
    }

    [Fact]
    public void TheVariantSendGoesForReal() => Assert.False(PttAvmProductPayloadRules.VariantSendDryRun);

    // PTT AVM's answer to a request repeated within five minutes (live 2026-10-28, the family's second colour card).
    private const string RepeatRequestSentence = "Aynı isteği ancak 5 dakika sonra tekrardan gönderebilirsiniz.";

    [Fact]
    public async Task ARepeatedFamilyRequestWaitsInsteadOfBeingRejected()
    {
        var handler = new CapturingHandler(request => Operation(request) switch
        {
            "StokKontrolListesi" => Respond(HttpStatusCode.OK, ModelProductAnswer),
            "GetProductsWithVariants" => Respond(HttpStatusCode.OK, VariantsAnswer.Replace("<a:Fiyat>25</a:Fiyat>", "<a:Fiyat>0</a:Fiyat>", StringComparison.Ordinal)),
            PttAvmHttpClient.ProductUpsert => Respond(HttpStatusCode.OK, ProductUpsertAnswer
                .Replace("""<a:Message i:nil="true"/>""", $"<a:Message>{RepeatRequestSentence}</a:Message>", StringComparison.Ordinal)
                .Replace("<a:Success>true</a:Success><a:TrackingId>trk-fk4530</a:TrackingId>", """<a:Success>false</a:Success><a:TrackingId i:nil="true"/>""", StringComparison.Ordinal)),
            _ => throw new InvalidOperationException("Unexpected operation.")
        });
        var draft = ProductDraft() with { Barcode = "FK4530", ProductCode = "FK4530", Quantity = 4, Variants = [new("FK453003", "Bordo", "L", 4)] };

        var result = await Client(handler, globalWrites: true).CreateVariantProductAsync(Account(status: "ACTIVE", connectionWrites: true), draft, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(AdapterErrorClass.RateLimit, result.Error!.Class);
        Assert.Equal(PttAvmProductPayloadRules.RepeatRequestWaitCode, result.Error.Code);
        Assert.Equal(TimeSpan.FromMinutes(6), result.Error.RetryAfter);
        // The job waits and keeps its attempt; it is never blocked as a refused product.
        var job = JobExecutionResult.FromAdapterError(result.Error);
        Assert.Equal(JobCompletionKind.Retry, job.Kind);
        Assert.True(job.RefundAttempt);
        Assert.Equal(TimeSpan.FromMinutes(6), job.RetryAfter);
    }

    [Fact]
    public void ARepeatedRequestAnsweredWithAFaultWaitsToo()
    {
        var (result, error) = PttAvmHttpClient.SoapResponse(HttpStatusCode.InternalServerError,
            $"""<s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body><s:Fault><faultcode>s:Client</faultcode><faultstring>{RepeatRequestSentence}</faultstring></s:Fault></s:Body></s:Envelope>""",
            PttAvmHttpClient.ProductUpsert);

        Assert.Null(result);
        Assert.Equal(AdapterErrorClass.RateLimit, error!.Class);
        Assert.Equal(PttAvmProductPayloadRules.RepeatRequestWaitCode, error.Code);
        Assert.Equal(TimeSpan.FromMinutes(6), error.RetryAfter);
    }

    [Theory]
    [InlineData(RepeatRequestSentence, true)]
    [InlineData("AYNI İSTEĞİ ANCAK 5 DAKİKA SONRA TEKRARDAN GÖNDEREBİLİRSİNİZ", true)]
    [InlineData("Ayni istegi ancak 5 dakika sonra tekrardan gonderebilirsiniz", true)]
    [InlineData("Kategori bulunamadı.", false)]
    [InlineData("Aynı barkod başka bir üründe kullanılıyor.", false)]
    [InlineData(null, false)]
    public void OnlyTheRepeatSentenceIsAWait(string? message, bool expected) =>
        Assert.Equal(expected, PttAvmProductPayloadRules.IsRepeatRequestRefusal(message));

    private const string ProductUpsertAnswer = """
        <s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body><UpdateProductsV3Response xmlns="http://tempuri.org/">
           <UpdateProductsV3Result xmlns:a="http://schemas.datacontract.org/2004/07/ePttAVMService" xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <a:Message i:nil="true"/><a:Success>true</a:Success><a:TrackingId>trk-fk4530</a:TrackingId>
           </UpdateProductsV3Result></UpdateProductsV3Response></s:Body></s:Envelope>
        """;

    [Fact]
    public async Task AModelFamilyWhoseVariantsCannotAllBeReadIsNotSent()
    {
        var handler = new CapturingHandler(request => Operation(request) switch
        {
            "StokKontrolListesi" => Respond(HttpStatusCode.OK, ModelProductAnswer),
            "GetProductsWithVariants" => Respond(HttpStatusCode.OK, VariantsAnswer),
            _ => throw new InvalidOperationException("No write may leave the panel.")
        });
        // RVNC015 carries an entry nothing can be read from.
        var draft = ProductDraft() with { Barcode = "RVNC015", ProductCode = "RVNC015", Variants = [new("RVNC01501", "Beyaz", "S", 2), new("RVNC01502", "Beyaz", "M", 0)] };

        var result = await Client(handler, globalWrites: true).CreateVariantProductAsync(Account(status: "ACTIVE", connectionWrites: true), draft, CancellationToken.None);

        Assert.Equal("PTTAVM_REMOTE_VARIANT_UNREADABLE", result.Error!.Code);
    }

    // L04-1: PTT AVM lists the product, its variant list came back empty: unknown is not "no variants", nothing is sent.
    [Fact]
    public async Task AModelFamilyListedWithoutAnyVariantReadIsNotSent()
    {
        var handler = new CapturingHandler(request => Operation(request) switch
        {
            "StokKontrolListesi" => Respond(HttpStatusCode.OK, ModelProductAnswer),
            "GetProductsWithVariants" => Respond(HttpStatusCode.OK, EmptyVariantsAnswer),
            _ => throw new InvalidOperationException("No write may leave the panel.")
        });
        var draft = ProductDraft() with { Barcode = "FK4530", ProductCode = "FK4530", Variants = [new("FK453001", "Beyaz", "S", 2), new("FK453002", "Beyaz", "M", 0)] };

        var result = await Client(handler, globalWrites: true).CreateVariantProductAsync(Account(status: "ACTIVE", connectionWrites: true), draft, CancellationToken.None);

        Assert.Equal((AdapterErrorClass.BusinessConflict, PttAvmProductUpdateRules.FamilyVariantsNotReadCode), (result.Error!.Class, result.Error.Code));
    }

    // A variant barcode is not a product of its own on PTT AVM: it is resolved through the parent product, without
    // regard to case (PTT AVM keeps variant barcodes lower-cased).
    [Fact]
    public async Task AFamilyVariantIsLiveWhenItsParentProductListsItWhateverTheCase()
    {
        var handler = new CapturingHandler(request => Operation(request) switch
        {
            "StokKontrolListesi" => Respond(HttpStatusCode.OK, ModelProductAnswer),
            "GetProductsWithVariants" => Respond(HttpStatusCode.OK, VariantsAnswer),
            _ => throw new InvalidOperationException("Unexpected operation.")
        });
        var page = (await Client(handler).ReadProductPageAsync(Account(), null, "FK4530", CancellationToken.None)).Value!;

        var product = PttAvmProductPayloadRules.FamilyProduct("fk4530", page.Items)!;
        var status = PttAvmProductPayloadRules.ListedVariantStatus("fk453001", product)!;
        Assert.Equal(("fk453001", "APPROVED", "900001", "FK453001"), (status.Barcode, status.Status, status.ExternalProductId, status.ExternalVariantId));
        Assert.Null(PttAvmProductPayloadRules.ListedVariantStatus("FK453009", product));
        Assert.Null(PttAvmProductPayloadRules.FamilyProduct("FK45", page.Items));
        Assert.True(PttAvmProductPayloadRules.ProductActive(product));
    }

    // The live shape: GetProductsWithVariants lists MZ059YNC's variants without barcodes, so BarkodKontrol names the owner.
    [Fact]
    public void AFamilyVariantPttAvmNamesUnderTheParentIsLiveWhileTheProductIsActive()
    {
        RemoteCatalogProduct Parent(string active) => new("900777", "MZ059YNC", "Bluz", "", null, null, "385", null, [],
            [new("MZ059YNC/7101", "MZ059YNC-S", null, "MZ059YNC", new Dictionary<string, string>(), false, 100m, null, 10m, 3m, "TRY", "{}")],
            $$"""{"Aktif":"{{active}}","Barkod":"MZ059YNC","UrunId":"900777"}""");
        var ownedById = new RemoteProduct("900777", "mz059ync-01", "MZ059YNC", null, "{}");
        var ownedByBarcode = new RemoteProduct("1", "mz059ync-01", "mz059ync", null, "{}");

        var live = PttAvmProductPayloadRules.CodeCheckStatus("MZ059YNC-01", Parent("true"), "mz059ync-01", ownedById);
        Assert.Equal(("MZ059YNC-01", "APPROVED", "900777", "mz059ync-01"), (live.Barcode, live.Status, live.ExternalProductId, live.ExternalVariantId));
        Assert.Equal("APPROVED", PttAvmProductPayloadRules.CodeCheckStatus("MZ059YNC-01", Parent("true"), "mz059ync-01", ownedByBarcode).Status);
        // A passive product is closed (ARCHIVED); one listed without Aktif is unknown, never live.
        Assert.Equal("ARCHIVED", PttAvmProductPayloadRules.CodeCheckStatus("MZ059YNC-01", Parent("false"), "mz059ync-01", ownedById).Status);
        Assert.Equal("UNKNOWN", PttAvmProductPayloadRules.CodeCheckStatus("MZ059YNC-01", Parent("true") with { RawJson = "{}" }, "mz059ync-01", ownedById).Status);
        // Not named by PTT AVM yet, or no parent product: still waiting; named under another product: for the operator.
        Assert.Equal("NOT_FOUND", PttAvmProductPayloadRules.CodeCheckStatus("MZ059YNC-01", Parent("true"), null, null).Status);
        Assert.Equal("NOT_FOUND", PttAvmProductPayloadRules.CodeCheckStatus("MZ059YNC-01", null, "MZ059YNC-01", ownedById).Status);
        Assert.Equal("OWNED_BY_OTHER_PRODUCT", PttAvmProductPayloadRules.CodeCheckStatus("MZ059YNC-01", Parent("true"), "MZ059YNC-01", new RemoteProduct("5", "MZ059YNC-01", "OTHER", null, "{}")).Status);
        Assert.Null(PttAvmProductPayloadRules.ProductActive(Parent("true") with { RawJson = "{}" }));
        Assert.Equal(["MZ059YNC-01", "mz059ync-01"], PttAvmProductPayloadRules.CodeSpellings(" MZ059YNC-01 "));
        Assert.Equal(["mz059ync-01"], PttAvmProductPayloadRules.CodeSpellings("mz059ync-01"));
    }

    [Fact]
    public void APublicationsParentBarcodeIsReadFromItsProductJob()
    {
        var productId = Guid.NewGuid();
        var family = PttAvmProductPayloadRules.Payload(ProductDraft() with { Barcode = "MZ059YNC", ProductCode = "MZ059YNC", Variants = [new("MZ059YNC-01", "Siyah", "S", 1)] });
        string Job(Guid product, string hash, string payloadJson) => System.Text.Json.JsonSerializer.Serialize(new ProductPublicationJobPayload(Guid.NewGuid(), product, Guid.NewGuid(), "POLL", hash, payloadJson, "t:1", Now));

        Assert.Equal("MZ059YNC", PttAvmProductPayloadRules.PublicationFamily([Job(Guid.NewGuid(), "H1", family)], productId, "H1")?.Barcode);
        Assert.Null(PttAvmProductPayloadRules.PublicationFamily([Job(productId, "H2", family)], productId, "H1"));
        Assert.Null(PttAvmProductPayloadRules.PublicationFamily([Job(productId, "H1", PttAvmProductPayloadRules.Payload(ProductDraft())), "not json"], productId, "H1"));
    }

    [Fact]
    public void AFamilySendsUpToEightImagesPerColour()
    {
        IReadOnlyList<string> Urls(string colour, int count) => [.. Enumerable.Range(1, count).Select(i => $"https://cdn.example.com/{colour}/{i}.jpg")];
        var images = PttAvmProductPayloadRules.FamilyImages([Urls("siyah", 10), Urls("beyaz", 2), ["https://cdn.example.com/siyah/1.jpg"]], 24);

        Assert.Equal(10, images.Count);
        Assert.Equal(["https://cdn.example.com/siyah/1.jpg", "https://cdn.example.com/beyaz/1.jpg", "https://cdn.example.com/siyah/2.jpg"], images.Take(3));
        Assert.DoesNotContain("https://cdn.example.com/siyah/9.jpg", images);
        Assert.Equal(8, PttAvmProductPayloadRules.ImageLimit(null));
        Assert.Equal(16, PttAvmProductPayloadRules.ImageLimit([new("A1", "Siyah", "S", 1), new("A2", "siyah", "M", 1), new("A3", "Beyaz", "S", 1)]));

        var nine = Urls("x", 9);
        Assert.Null(PttAvmProductPayloadRules.Read(PttAvmProductPayloadRules.Payload(ProductDraft() with { Images = nine }), out _));
        var family = ProductDraft() with { Barcode = "MZ059YNC", Images = nine, Variants = [new("MZ059YNC-01", "Siyah", "S", 1), new("MZ059YNC-02", "Beyaz", "S", 1)] };
        Assert.NotNull(PttAvmProductPayloadRules.Read(PttAvmProductPayloadRules.Payload(family), out var error));
        Assert.Null(error);
    }

    [Fact]
    public void TheBrandGoesInItsOptionalFieldInSchemaOrder()
    {
        var draft = PttAvmProductPayloadRules.Read(PttAvmProductPayloadRules.Payload(ProductDraft() with { Brand = " Ravencia " }), out var error)!;

        Assert.Null(error);
        Assert.Equal("Ravencia", draft.Brand);
        XNamespace ept = PttAvmHttpClient.RequestsNamespace;
        var request = XElement.Parse($"<root>{PttAvmProductPayloadRules.ItemsXml(draft)}</root>").Elements().Single();
        Assert.Equal(["Active", "Barcode", "Brand", "CategoryId"], request.Elements().Select(x => x.Name.LocalName).Take(4));
        Assert.Equal("Ravencia", request.Element(ept + "Brand")!.Value);
        Assert.Null(PttAvmProductPayloadRules.Read(PttAvmProductPayloadRules.Payload(ProductDraft()), out _)!.Brand);
    }

    // Live 28 Oct 2026: MZ059YNC is active on PTT AVM with its 24 variants, but no read gives their barcodes;
    // GetProductsWithVariants names each one ("Gri / L"), so the variant is found by the colour and size it was sent with.
    [Fact]
    public void AFamilyVariantListedOnlyByNameIsLiveByItsColourAndSize()
    {
        XNamespace a = "http://schemas.datacontract.org/2004/07/ePttAVMService";
        XNamespace n = "http://schemas.datacontract.org/2004/07/ePttAVMService.New";
        XElement Row(string active) => new(a + "StokKontrolDetay", new XElement(a + "Aktif", active), new XElement(a + "Barkod", "MZ059YNC"), new XElement(a + "KDVli", "500"),
            new XElement(a + "UrunAdi", "Taş İşlemeli Bluz"), new XElement(a + "UrunId", "2000251687"), new XElement(a + "VariantListesi", new XAttribute(XNamespace.Get("http://www.w3.org/2001/XMLSchema-instance") + "nil", "true")));
        XElement Entry(string id, string name) => new(n + "Variant", new XElement(n + "Limit", "0"), new XElement(n + "PriceDifference", "0"), new XElement(n + "Quantity", "5"), new XElement(n + "VariantId", id), new XElement(n + "VariantName", name));
        var entries = new Dictionary<string, IReadOnlyList<XElement>>(StringComparer.OrdinalIgnoreCase)
        {
            ["MZ059YNC"] = [Entry("8101", "Gri / L"), Entry("8102", "İndigo /  XL "), Entry("8103", "Gri / M"), Entry("8104", "S")]
        };
        var product = PttAvmProductMapper.Product(Row("true"), [], entries)!;

        var gray = PttAvmProductPayloadRules.NamedVariantStatus(new("MZ059YNC-01", "gri", " L "), product)!;
        Assert.Equal(("MZ059YNC-01", "APPROVED", "2000251687", "MZ059YNC/8101"), (gray.Barcode, gray.Status, gray.ExternalProductId, gray.ExternalVariantId));
        // Turkish case rules: "indigo" is the lower case of "İndigo"; extra spaces do not matter.
        Assert.Equal("MZ059YNC/8102", PttAvmProductPayloadRules.NamedVariantStatus(new("MZ059YNC-02", "indigo", "xl"), product)!.ExternalVariantId);
        // No colour and size, a combination PTT AVM does not list, or a one-part name: no match (NOT_FOUND stays).
        Assert.Null(PttAvmProductPayloadRules.NamedVariantStatus(new("MZ059YNC-03", null, null), product));
        Assert.Null(PttAvmProductPayloadRules.NamedVariantStatus(new("MZ059YNC-04", "Gri", "XS"), product));
        Assert.Null(PttAvmProductPayloadRules.NamedVariantStatus(new("MZ059YNC-05", "Siyah", "S"), product));
        // The same colour and size listed twice is not proof of either.
        var twice = PttAvmProductMapper.Product(Row("true"), [], new Dictionary<string, IReadOnlyList<XElement>> { ["MZ059YNC"] = [Entry("1", "Gri / L"), Entry("2", "gri / l")] })!;
        Assert.Null(PttAvmProductPayloadRules.NamedVariantStatus(new("MZ059YNC-01", "Gri", "L"), twice));
        // A passive product closes its variants (ARCHIVED, for review); it does not keep them waiting.
        Assert.Equal("ARCHIVED", PttAvmProductPayloadRules.NamedVariantStatus(new("MZ059YNC-01", "Gri", "L"), PttAvmProductMapper.Product(Row("false"), [], entries)!)!.Status);
    }

    [Fact]
    public void AFamilyStatusReadsTheVariantListAgainAtMostOnceInFiveMinutes()
    {
        var refreshes = new System.Collections.Concurrent.ConcurrentDictionary<Guid, DateTimeOffset>();
        var connection = Guid.NewGuid();

        Assert.True(PttAvmProductPayloadRules.TakeFamilyRefresh(refreshes, connection, Now));
        Assert.False(PttAvmProductPayloadRules.TakeFamilyRefresh(refreshes, connection, Now.AddMinutes(4)));
        Assert.True(PttAvmProductPayloadRules.TakeFamilyRefresh(refreshes, Guid.NewGuid(), Now.AddMinutes(4)));
        Assert.True(PttAvmProductPayloadRules.TakeFamilyRefresh(refreshes, connection, Now.AddMinutes(5)));
    }

    [Fact]
    public void APublicationsFamilyCarriesEachVariantsColourAndSize()
    {
        var family = PttAvmProductPayloadRules.Payload(ProductDraft() with { Barcode = "MZ059YNC", ProductCode = "MZ059YNC", Variants = [new("MZ059YNC-01", "Gri", "L", 1)] });
        var job = System.Text.Json.JsonSerializer.Serialize(new ProductPublicationJobPayload(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "POLL", "H1", family, "t:1", Now));

        var sent = PttAvmProductPayloadRules.PublicationFamily([job], Guid.NewGuid(), "H1")!;
        Assert.Equal(("MZ059YNC", "Gri", "L"), (sent.Barcode, sent.Variants![0].Color, sent.Variants[0].Size));
    }

    // Live 28 Oct 2026, MZ059YNC: GetProductsWithVariants lists the family as one entry per option value, in this order.
    private static readonly string[] Mz059yncListedValues = ["Lacivert", "Siyah", "Mürdüm", "L", "2XL", "XL", "Gri", "Kahverengi", "Haki", "Bordo", "Açık Kahverengi"];

    private static RemoteCatalogProduct ValueListedProduct(string active, IEnumerable<string> values)
    {
        XNamespace a = "http://schemas.datacontract.org/2004/07/ePttAVMService";
        XNamespace n = "http://schemas.datacontract.org/2004/07/ePttAVMService.New";
        var row = new XElement(a + "StokKontrolDetay", new XElement(a + "Aktif", active), new XElement(a + "Barkod", "MZ059YNC"), new XElement(a + "KDVli", "500"),
            new XElement(a + "UrunAdi", "Taş İşlemeli Bluz"), new XElement(a + "UrunId", "2000251687"));
        var entries = values.Select((value, index) => new XElement(n + "Variant", new XElement(n + "Limit", "0"), new XElement(n + "PriceDifference", "0"),
            new XElement(n + "Quantity", "5"), new XElement(n + "VariantId", (9000 + index).ToString(System.Globalization.CultureInfo.InvariantCulture)), new XElement(n + "VariantName", value))).ToList();
        return PttAvmProductMapper.Product(row, [], new Dictionary<string, IReadOnlyList<XElement>> { ["MZ059YNC"] = entries })!;
    }

    [Fact]
    public void EveryMz059yncVariantIsLiveWhenItsColourAndSizeAreAmongTheListedValues()
    {
        var product = ValueListedProduct("true", Mz059yncListedValues);
        string[] colours = ["Açık Kahverengi", "Bordo", "Gri", "Haki", "Kahverengi", "Lacivert", "Mürdüm", "Siyah"];
        string[] sizes = ["L", "XL", "2XL"];
        var sent = colours.SelectMany(colour => sizes.Select(size => (colour, size))).Select((x, index) => new FamilyVariantQuery($"MZ059YNC-{index + 1:00}", x.colour, x.size, SendAccepted: true)).ToList();

        Assert.Equal(24, sent.Count);
        foreach (var variant in sent)
        {
            // A combination name rule does not apply to single values; the value rule does.
            Assert.Null(PttAvmProductPayloadRules.NamedVariantStatus(variant, product));
            var status = PttAvmProductPayloadRules.ValueVariantStatus(variant, product)!;
            Assert.Equal((variant.Barcode, "APPROVED", "2000251687", variant.Barcode), (status.Barcode, status.Status, status.ExternalProductId, status.ExternalVariantId));
        }
        // Turkish case rules and spaces: "açık  kahverengi" is "Açık Kahverengi", "2xl" is "2XL".
        Assert.NotNull(PttAvmProductPayloadRules.ValueVariantStatus(new("MZ059YNC-03", "açık  kahverengi", "2xl", true), product));
    }

    [Fact]
    public void AValueListedVariantStaysNotFoundWithoutBothValuesAnAcceptedSendOrAnActiveProduct()
    {
        var product = ValueListedProduct("true", Mz059yncListedValues);

        Assert.Null(PttAvmProductPayloadRules.ValueVariantStatus(new("MZ059YNC-25", "Beyaz", "L", true), product));
        Assert.Null(PttAvmProductPayloadRules.ValueVariantStatus(new("MZ059YNC-26", "Siyah", "3XL", true), product));
        Assert.Null(PttAvmProductPayloadRules.ValueVariantStatus(new("MZ059YNC-22", "Siyah", "L", false), product));
        Assert.Null(PttAvmProductPayloadRules.ValueVariantStatus(new("MZ059YNC-22", null, "L", true), product));
        Assert.Null(PttAvmProductPayloadRules.ValueVariantStatus(new("MZ059YNC-22", "Siyah", "L", true), ValueListedProduct("false", Mz059yncListedValues)));
        // A list that names combinations is read by the combination rule only.
        Assert.Null(PttAvmProductPayloadRules.ValueVariantStatus(new("MZ059YNC-22", "Siyah", "L", true), ValueListedProduct("true", ["Siyah", "L", "Gri / XL"])));
    }

    [Fact]
    public void AFamilyVariantCountsAsAcceptedWhenAnySucceededJobOfThePublicationSentIt()
    {
        var family = PttAvmProductPayloadRules.Payload(ProductDraft() with { Barcode = "MZ059YNC", ProductCode = "MZ059YNC", Variants = [new("MZ059YNC-16", "Lacivert", "L", 1), new("MZ059YNC-22", "Siyah", "L", 1)] });
        string Job(string hash) => System.Text.Json.JsonSerializer.Serialize(new ProductPublicationJobPayload(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "POLL", hash, family, "t:1", Now));

        var accepted = PttAvmProductPayloadRules.AcceptedFamilyBarcodes([Job("H1"), "not json"], "H1");
        Assert.Contains("mz059ync-16", accepted);
        Assert.Contains("MZ059YNC-22", accepted);
        Assert.Empty(PttAvmProductPayloadRules.AcceptedFamilyBarcodes([Job("H2")], "H1"));
    }

    // A model product (barcode = model code) answered without VariantListesi, and its variants from
    // GetProductsWithVariants: one entry in the StokKontrolListesi variant shape, one carrying combinations.
    private const string ModelProductAnswer = """
        <s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body><StokKontrolListesiResponse xmlns="http://tempuri.org/">
           <StokKontrolListesiResult xmlns:a="http://schemas.datacontract.org/2004/07/ePttAVMService" xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <a:StokKontrolDetay>
                 <a:Aktif>true</a:Aktif><a:Barkod>FK4530</a:Barkod><a:KDVOran>10</a:KDVOran><a:KDVli>500</a:KDVli><a:Miktar>9</a:Miktar>
                 <a:RowCount>1</a:RowCount><a:UrunAdi>Bordo Kaşe Mini Etek</a:UrunAdi><a:UrunId>900001</a:UrunId><a:VariantListesi i:nil="true"/>
              </a:StokKontrolDetay>
              <a:StokKontrolDetay>
                 <a:Aktif>true</a:Aktif><a:Barkod>RVNC015</a:Barkod><a:KDVOran>10</a:KDVOran><a:KDVli>300</a:KDVli><a:Miktar>4</a:Miktar>
                 <a:RowCount>1</a:RowCount><a:UrunAdi>Bluz</a:UrunAdi><a:UrunId>900002</a:UrunId><a:VariantListesi i:nil="true"/>
              </a:StokKontrolDetay>
           </StokKontrolListesiResult></StokKontrolListesiResponse></s:Body></s:Envelope>
        """;

    private const string VariantsAnswer = """
        <s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body><GetProductsWithVariantsResponse xmlns="http://tempuri.org/">
           <GetProductsWithVariantsResult xmlns:a="http://schemas.datacontract.org/2004/07/ePttAVMService.New" xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
              <a:ProductsWithVariants>
                 <a:ProductWithVariants><a:ProductBarcode>FK4530</a:ProductBarcode><a:Variants>
                    <a:Variant><a:Fiyat>25</a:Fiyat><a:FiyatFarkiMi>true</a:FiyatFarkiMi><a:Miktar>3</a:Miktar><a:Variant1Deger>Bordo</a:Variant1Deger><a:Variant2Deger>S</a:Variant2Deger><a:VariantBarkod>FK453001</a:VariantBarkod></a:Variant>
                    <a:Variant><a:Fiyat>0</a:Fiyat><a:Miktar>6</a:Miktar><a:Variant1Deger>Bordo</a:Variant1Deger><a:Variant2Deger>M</a:Variant2Deger><a:VariantBarkod>FK453002</a:VariantBarkod></a:Variant>
                 </a:Variants></a:ProductWithVariants>
                 <a:ProductWithVariants><a:ProductBarcode>RVNC015</a:ProductBarcode><a:Variants>
                    <a:Variant><a:Combination><a:VariantCombination><a:Aktif>true</a:Aktif><a:Barkod>RVNC01501</a:Barkod><a:Degerler>Beyaz,S</a:Degerler><a:Stok>2</a:Stok></a:VariantCombination><a:VariantCombination><a:Aktif>false</a:Aktif><a:Barkod>RVNC01502</a:Barkod><a:Degerler>Beyaz,M</a:Degerler><a:Stok>0</a:Stok></a:VariantCombination></a:Combination></a:Variant>
                    <a:Variant><a:Tanim>Renk</a:Tanim></a:Variant>
                 </a:Variants></a:ProductWithVariants>
              </a:ProductsWithVariants><a:TotalPage>1</a:TotalPage>
           </GetProductsWithVariantsResult></GetProductsWithVariantsResponse></s:Body></s:Envelope>
        """;

    private const string EmptyVariantsAnswer = """
        <s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body><GetProductsWithVariantsResponse xmlns="http://tempuri.org/">
           <GetProductsWithVariantsResult xmlns:a="http://schemas.datacontract.org/2004/07/ePttAVMService.New"><a:ProductsWithVariants/><a:TotalPage>1</a:TotalPage></GetProductsWithVariantsResult>
        </GetProductsWithVariantsResponse></s:Body></s:Envelope>
        """;

    [Fact]
    public void AModelProductPttAvmHoldsWithoutVariantsGetsTheWholeFamilyAdded()
    {
        // Live 2026-10-28: MZ059YNC went out with a variant XML PTT AVM ignored, and PTT AVM opened the model with no
        // variants and the parent's stock (12). The resend reads that product, finds nothing to carry and adds every
        // panel variant; the parent's own stock is not a variant and does not stop the send.
        XNamespace a = "http://schemas.datacontract.org/2004/07/ePttAVMService";
        var row = new XElement(a + "StokKontrolDetay", new XElement(a + "Aktif", "true"), new XElement(a + "Barkod", "MZDB003"), new XElement(a + "KDVli", "1099"),
            new XElement(a + "Miktar", "12"), new XElement(a + "UrunAdi", "Kazak"), new XElement(a + "UrunId", "900002"));
        var issues = new List<AdapterPageIssue>();
        var product = PttAvmProductMapper.Product(row, issues, new Dictionary<string, IReadOnlyList<XElement>>())!;

        var remote = PttAvmProductPayloadRules.RemoteVariants("MZDB003", [product]);
        var merge = PttAvmProductPayloadRules.MergeVariants(FamilyDraft().Variants!, remote);

        Assert.Empty(issues);
        Assert.Empty(remote);
        Assert.Empty(merge.Unreadable);
        Assert.Empty(merge.NotCarriable);
        Assert.Equal(FamilyDraft().Variants, merge.Added);
        Assert.Equal(FamilyDraft().Variants, merge.Variants);
        Assert.Null(PttAvmProductPayloadRules.MergeRefusal(merge.Variants));
    }

    [Fact]
    public void ModelVariantsKnownByIdAndNameAreReadUnderTheModel()
    {
        // The live GetProductsWithVariants shape: Variant[Limit, PriceDifference, Quantity, VariantId, VariantName], no barcode.
        XNamespace a = "http://schemas.datacontract.org/2004/07/ePttAVMService";
        var row = new XElement(a + "StokKontrolDetay", new XElement(a + "Aktif", "true"), new XElement(a + "Barkod", "FK4530"), new XElement(a + "KDVli", "500"),
            new XElement(a + "UrunAdi", "Bordo Kaşe Mini Etek"), new XElement(a + "UrunId", "900001"));
        XNamespace n = "http://schemas.datacontract.org/2004/07/ePttAVMService.New";
        var entries = new[]
        {
            new XElement(n + "Variant", new XElement(n + "Limit", "0"), new XElement(n + "PriceDifference", "25"), new XElement(n + "Quantity", "3"), new XElement(n + "VariantId", "7101"), new XElement(n + "VariantName", "S")),
            new XElement(n + "Variant", new XElement(n + "Quantity", "2"), new XElement(n + "VariantName", "M"))
        };
        var issues = new List<AdapterPageIssue>();

        var product = PttAvmProductMapper.Product(row, issues, new Dictionary<string, IReadOnlyList<XElement>> { ["FK4530"] = entries })!;

        var small = Assert.Single(product.Variants);
        Assert.Equal("FK4530/7101", small.ExternalVariantId);
        Assert.True(PttAvmVariantMapper.IsModelVariantId(small.ExternalVariantId));
        Assert.False(PttAvmVariantMapper.IsModelVariantId("RYP00105"));
        Assert.False(PttAvmVariantMapper.IsModelVariantId("AB/CD"));
        Assert.False(PttAvmVariantMapper.IsModelVariantId("FK4530/"));
        Assert.Equal("FK4530-S", small.Sku);
        Assert.Null(small.Barcode);
        Assert.Equal("FK4530", small.ModelCode);
        Assert.Equal("S", small.Options[PttAvmVariantMapper.VariantNameOption]);
        Assert.Equal(3m, small.StockQuantity);
        Assert.Equal(525m, small.SalePrice);
        // The entry without an id cannot be linked and is reported.
        Assert.Contains(issues, issue => issue.Code == "PRODUCT_VARIANT_INVALID");
    }

    [Fact]
    public async Task ModelProductsTakeTheirVariantsFromTheVariantList()
    {
        var variantPages = 0;
        var handler = new CapturingHandler(request => Operation(request) switch
        {
            "StokKontrolListesi" => Respond(HttpStatusCode.OK, ModelProductAnswer),
            "GetProductsWithVariants" => Respond(HttpStatusCode.OK, variantPages++ == 0 ? VariantsAnswer : EmptyVariantsAnswer),
            _ => throw new InvalidOperationException()
        });

        var page = (await Client(handler).ReadProductPageAsync(Account(), null, null, CancellationToken.None)).Value!;

        var skirt = page.Items.Single(x => x.ProductMainId == "FK4530");
        Assert.Equal(["FK453001", "FK453002"], skirt.Variants.Select(x => x.Barcode));
        // FiyatFarkiMi=true: the variant price is the product price plus the difference; 0 is no difference.
        Assert.Equal([525m, 500m], skirt.Variants.Select(x => x.SalePrice));
        Assert.Equal([3m, 6m], skirt.Variants.Select(x => x.StockQuantity));
        Assert.Equal("S", skirt.Variants[0].Options["Varyant 2"]);
        var blouse = page.Items.Single(x => x.ProductMainId == "RVNC015");
        Assert.Equal(["RVNC01501", "RVNC01502"], blouse.Variants.Select(x => x.Barcode));
        Assert.False(blouse.Variants[0].Archived);
        Assert.True(blouse.Variants[1].Archived);
        Assert.Equal("Beyaz", blouse.Variants[0].Options["Varyant 1"]);
        Assert.Equal(300m, blouse.Variants[0].SalePrice);
        // The entry without any barcode is reported by its element names.
        Assert.Contains(page.Issues!, issue => issue.Code == "PRODUCT_VARIANT_INVALID" && issue.Message.Contains("Variant[Tanim]", StringComparison.Ordinal));
        // Variant pages start at 1 (PTT AVM refuses page 0) and are read up to TotalPage (1 here).
        Assert.Equal(1, variantPages);
        Assert.Equal(["1"], VariantPagesAsked(handler));
    }

    // Without TotalPage the pages are read until one brings no new product.
    [Fact]
    public async Task AVariantListWithoutTotalPageIsReadUntilAPageBringsNothingNew()
    {
        var variantPages = 0;
        var handler = new CapturingHandler(request => Operation(request) switch
        {
            "StokKontrolListesi" => Respond(HttpStatusCode.OK, ModelProductAnswer),
            "GetProductsWithVariants" => Respond(HttpStatusCode.OK, (variantPages++ == 0 ? VariantsAnswer : EmptyVariantsAnswer).Replace("<a:TotalPage>1</a:TotalPage>", "", StringComparison.Ordinal)),
            _ => throw new InvalidOperationException()
        });

        var page = (await Client(handler).ReadProductPageAsync(Account(), null, null, CancellationToken.None)).Value!;

        Assert.Equal(["FK453001", "FK453002"], page.Items.Single(x => x.ProductMainId == "FK4530").Variants.Select(x => x.Barcode));
        Assert.Equal(["1", "2"], VariantPagesAsked(handler));
        Assert.DoesNotContain(page.Issues!, issue => issue.Code == "PTTAVM_VARIANT_LIST_UNAVAILABLE");
    }

    // Audit 29 Oct 2026, M-1: a page that brings nothing new (products without variants) is not the end while TotalPage
    // says more follow. Stopping there left FK4530 (on page 3) out of the list, so it read as a model without variants and
    // the family request would have gone without FK453001/FK453002, which PTT AVM then deletes.
    [Fact]
    public async Task AModelFamilyOnALaterVariantPageIsSentWithItsPttAvmVariants()
    {
        var variantPages = 0;
        var handler = new CapturingHandler(request => Operation(request) switch
        {
            "StokKontrolListesi" => Respond(HttpStatusCode.OK, ModelProductAnswer),
            "GetProductsWithVariants" => Respond(HttpStatusCode.OK, (++variantPages switch
            {
                1 => VariantsAnswer.Replace("FK4530<", "AB1000<", StringComparison.Ordinal).Replace("FK45300", "AB10000", StringComparison.Ordinal),
                2 => EmptyVariantsAnswer,
                _ => VariantsAnswer.Replace("<a:Fiyat>25</a:Fiyat>", "<a:Fiyat>0</a:Fiyat>", StringComparison.Ordinal)
            }).Replace("<a:TotalPage>1</a:TotalPage>", "<a:TotalPage>3</a:TotalPage>", StringComparison.Ordinal)),
            PttAvmHttpClient.ProductUpsert => Respond(HttpStatusCode.OK, ProductUpsertAnswer),
            _ => throw new InvalidOperationException("Unexpected operation.")
        });
        var draft = ProductDraft() with { Barcode = "FK4530", ProductCode = "FK4530", Quantity = 4, Variants = [new("FK453003", "Bordo", "L", 4)] };

        var result = await Client(handler, globalWrites: true).CreateVariantProductAsync(Account(status: "ACTIVE", connectionWrites: true), draft, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.Code);
        Assert.Equal(["1", "2", "3"], VariantPagesAsked(handler));
        var sent = Assert.Single(handler.Requests, request => request.Headers["SOAPAction"].Contains(PttAvmHttpClient.ProductUpsert, StringComparison.Ordinal));
        XNamespace ept = PttAvmHttpClient.RequestsNamespace;
        Assert.Equal(["FK453001", "FK453002", "FK453003"], XDocument.Parse(sent.Body!).Descendants(ept + "VariantV3").Select(x => x.Element(ept + "VariantBarcode")!.Value));
    }

    // A variant list longer than the pages that can be read is a failure, not a shorter list: the family is not sent.
    [Fact]
    public async Task AVariantListLongerThanThePageLimitStopsTheFamilySend()
    {
        var handler = new CapturingHandler(request => Operation(request) switch
        {
            "StokKontrolListesi" => Respond(HttpStatusCode.OK, ModelProductAnswer),
            "GetProductsWithVariants" => Respond(HttpStatusCode.OK, VariantsAnswer.Replace("<a:TotalPage>1</a:TotalPage>", $"<a:TotalPage>{PttAvmHttpClient.MaxVariantPages + 1}</a:TotalPage>", StringComparison.Ordinal)),
            _ => throw new InvalidOperationException("No write may leave the panel.")
        });
        var draft = ProductDraft() with { Barcode = "FK4530", ProductCode = "FK4530", Variants = [new("FK453003", "Bordo", "L", 4)] };

        var result = await Client(handler, globalWrites: true).CreateVariantProductAsync(Account(status: "ACTIVE", connectionWrites: true), draft, CancellationToken.None);

        Assert.Equal(PttAvmProductPayloadRules.RemoteVariantUnreadableCode, result.Error!.Code);
        Assert.Equal(["1"], VariantPagesAsked(handler));
        Assert.DoesNotContain(handler.Requests, request => request.Headers["SOAPAction"].Contains(PttAvmHttpClient.ProductUpsert, StringComparison.Ordinal));
    }

    // Without TotalPage, a list still bringing new products at the page limit is cut short: the family is not sent, and
    // a scan reads its products without variants and says so (the cut list is not cached as the whole list).
    [Fact]
    public async Task AVariantListStillGoingAtThePageLimitStopsTheFamilySend()
    {
        var variantPages = 0;
        var handler = new CapturingHandler(request => Operation(request) switch
        {
            "StokKontrolListesi" => Respond(HttpStatusCode.OK, ModelProductAnswer),
            "GetProductsWithVariants" => Respond(HttpStatusCode.OK, VariantsAnswer.Replace("<a:TotalPage>1</a:TotalPage>", "", StringComparison.Ordinal)
                .Replace("RVNC015<", $"PAGE{++variantPages}<", StringComparison.Ordinal)),
            _ => throw new InvalidOperationException("No write may leave the panel.")
        });
        var draft = ProductDraft() with { Barcode = "FK4530", ProductCode = "FK4530", Variants = [new("FK453003", "Bordo", "L", 4)] };
        var account = Account(status: "ACTIVE", connectionWrites: true);

        var result = await Client(handler, globalWrites: true).CreateVariantProductAsync(account, draft, CancellationToken.None);

        Assert.Equal(PttAvmProductPayloadRules.RemoteVariantUnreadableCode, result.Error!.Code);
        Assert.Equal(PttAvmHttpClient.MaxVariantPages, variantPages);
        Assert.DoesNotContain(handler.Requests, request => request.Headers["SOAPAction"].Contains(PttAvmHttpClient.ProductUpsert, StringComparison.Ordinal));
        var page = (await Client(handler).ReadProductPageAsync(account, null, "FK4530", CancellationToken.None)).Value!;
        Assert.Contains(page.Issues!, issue => issue.Code == "PTTAVM_VARIANT_LIST_UNAVAILABLE" && issue.Message.Contains(PttAvmHttpClient.VariantListIncompleteCode, StringComparison.Ordinal));
        Assert.Equal(2 * PttAvmHttpClient.MaxVariantPages, variantPages);
    }

    private static IReadOnlyList<string> VariantPagesAsked(CapturingHandler handler)
    {
        XNamespace tem = PttAvmHttpClient.ServiceNamespace;
        return handler.Requests.Where(x => x.Headers["SOAPAction"].Contains(PttAvmHttpClient.ProductsWithVariants, StringComparison.Ordinal))
            .Select(x => XDocument.Parse(x.Body!).Descendants(tem + "page").Single().Value).ToList();
    }

    [Fact]
    public async Task AFailingVariantListLeavesProductsWithoutVariantsAndSaysSo()
    {
        var handler = new CapturingHandler(request => Operation(request) == "StokKontrolListesi" ? Respond(HttpStatusCode.OK, ModelProductAnswer) : Respond(HttpStatusCode.InternalServerError, SecurityFault));

        var page = (await Client(handler).ReadProductPageAsync(Account(), null, null, CancellationToken.None)).Value!;

        Assert.Equal(["FK4530", "RVNC015"], page.Items.Select(x => Assert.Single(x.Variants).Barcode));
        Assert.Contains(page.Issues!, issue => issue.Code == "PTTAVM_VARIANT_LIST_UNAVAILABLE");
    }

    // BarkodKontrol answers the product a code belongs to: its fields under the result, or under a StokKontrolDetay;
    // nil, a missing product id or id 0 mean PTT AVM does not know the code.
    [Fact]
    public void TheCodeCheckReadsTheProductTheCodeBelongsTo()
    {
        XNamespace tem = PttAvmHttpClient.ServiceNamespace;
        XNamespace a = "http://schemas.datacontract.org/2004/07/ePttAVMService";
        XNamespace i = PttAvmHttpClient.InstanceNamespace;
        var direct = new XElement(tem + "BarkodKontrolResult", new XElement(a + "Barkod", "FK4530"), new XElement(a + "UrunId", "900001"), new XElement(a + "UrunKodu", "FK4530"));
        var nested = new XElement(tem + "BarkodKontrolResult", new XElement(a + "StokKontrolDetay", new XElement(a + "Barkod", "FK4530"), new XElement(a + "UrunId", "900001")));

        var found = PttAvmProductMapper.CodeCheckProduct("8690000000012", direct)!;
        Assert.Equal("900001", found.ExternalProductId);
        Assert.Equal("8690000000012", found.ExternalVariantId);
        Assert.Equal("FK4530", found.Barcode);
        Assert.Equal("900001", PttAvmProductMapper.CodeCheckProduct("FK4530-S", nested)!.ExternalProductId);
        Assert.Null(PttAvmProductMapper.CodeCheckProduct("X", new XElement(tem + "BarkodKontrolResult", new XAttribute(i + "nil", "true"))));
        Assert.Null(PttAvmProductMapper.CodeCheckProduct("X", new XElement(tem + "BarkodKontrolResult", new XElement(a + "UrunId", "0"))));
    }

    // The check of a PTT AVM partial variant send (PttAvmPartialVariantPolicy) reads per product its stock (Miktar) and price
    // (KDVli) from StokKontrolListesi, and its records from GetProductsWithVariants (read once), each with its PriceDifference
    // and Quantity, keyed as the variant links name them. A product the list does not return carries PTTAVM_PRODUCT_NOT_LISTED.
    [Fact]
    public async Task ThePartialSendCheckReadsStockPriceAndEveryRecordsDifference()
    {
        const string listed = """
            <s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body><StokKontrolListesiResponse xmlns="http://tempuri.org/">
            <StokKontrolListesiResult xmlns:a="http://schemas.datacontract.org/2004/07/ePttAVMService" xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
            <a:StokKontrolDetay><a:Aktif>true</a:Aktif><a:Barkod>MDL-1</a:Barkod><a:KDVli>249.90</a:KDVli><a:Miktar>14</a:Miktar><a:RowCount>1</a:RowCount><a:UrunId>77</a:UrunId></a:StokKontrolDetay>
            </StokKontrolListesiResult></StokKontrolListesiResponse></s:Body></s:Envelope>
            """;
        const string empty = """
            <s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body><StokKontrolListesiResponse xmlns="http://tempuri.org/">
            <StokKontrolListesiResult xmlns:a="http://schemas.datacontract.org/2004/07/ePttAVMService" xmlns:i="http://www.w3.org/2001/XMLSchema-instance"/></StokKontrolListesiResponse></s:Body></s:Envelope>
            """;
        const string records = """
            <s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body><GetProductsWithVariantsResponse xmlns="http://tempuri.org/">
            <GetProductsWithVariantsResult xmlns:a="http://schemas.datacontract.org/2004/07/ePttAVMService.New" xmlns:i="http://www.w3.org/2001/XMLSchema-instance"><a:ProductsWithVariants>
            <a:ProductWithVariants><a:ProductBarcode>MDL-1</a:ProductBarcode><a:Variants>
            <a:Variant><a:Limit>0</a:Limit><a:PriceDifference>0</a:PriceDifference><a:Quantity>0</a:Quantity><a:VariantId>11</a:VariantId><a:VariantName>Mavi / S</a:VariantName></a:Variant>
            <a:Variant><a:Limit>0</a:Limit><a:PriceDifference>15.5</a:PriceDifference><a:Quantity>3</a:Quantity><a:VariantId>12</a:VariantId><a:VariantName>Mavi / XL</a:VariantName></a:Variant>
            <a:Variant><a:Limit>0</a:Limit><a:PriceDifference i:nil="true"/><a:Quantity>0</a:Quantity><a:VariantId>13</a:VariantId><a:VariantName>Mavi / XXL</a:VariantName></a:Variant>
            </a:Variants></a:ProductWithVariants></a:ProductsWithVariants><a:TotalPage>1</a:TotalPage></GetProductsWithVariantsResult></GetProductsWithVariantsResponse></s:Body></s:Envelope>
            """;
        var handler = new CapturingHandler(request => Operation(request) switch
        {
            "StokKontrolListesi" => Respond(HttpStatusCode.OK, request.Content!.ReadAsStringAsync().GetAwaiter().GetResult().Contains(">MDL-1<", StringComparison.Ordinal) ? listed : empty),
            "GetProductsWithVariants" => Respond(HttpStatusCode.OK, records),
            _ => Respond(HttpStatusCode.InternalServerError, "")
        });

        var result = await Client(handler).ReadProductStocksAsync(Account(), ["MDL-1", "MDL-2"], CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.SafeMessage);
        var read = result.Value!.Single(x => x.ProductCode == "MDL-1").Read!;
        Assert.Equal((14m, 249.90m), (read.Quantity!.Value, read.PriceWithVat!.Value));
        Assert.Equal([("MDL-1/11", (decimal?)0m, (decimal?)0m), ("MDL-1/12", 15.5m, 3m), ("MDL-1/13", null, 0m)], read.Variants.Select(x => (x.Key, x.PriceDifference, x.Quantity)));
        // A record without its difference leaves the read incomplete: the product would go whole.
        Assert.False(PttAvmPartialVariantPolicy.Complete(read));
        Assert.True(PttAvmPartialVariantPolicy.Complete(read with { Variants = read.Variants.Take(2).ToList() }));
        Assert.Equal(PttAvmPartialVariantPolicy.NotListedCode, result.Value!.Single(x => x.ProductCode == "MDL-2").ErrorCode);
        Assert.Equal(1, handler.Requests.Count(x => x.Headers["SOAPAction"].Contains(PttAvmHttpClient.ProductsWithVariants, StringComparison.Ordinal)));
    }

    private static RemoteOrder OrderFromList(string orderNumber)
    {
        var (result, error) = PttAvmHttpClient.SoapResponse(HttpStatusCode.OK, OrderListAnswer, PttAvmHttpClient.Orders);
        Assert.Null(error);
        var page = PttAvmOrderMapper.Page(result!);
        Assert.Empty(page.Issues ?? []);
        return page.Items.Single(x => x.ExternalOrderId == orderNumber);
    }

    private static string Operation(HttpRequestMessage request) =>
        request.Headers.GetValues("SOAPAction").Single().Trim('"')[PttAvmHttpClient.SoapActionPrefix.Length..];

    private static PttAvmHttpClient Client(CapturingHandler handler, bool globalWrites = false, ILogger<PttAvmHttpClient>? logger = null) => new(
        new SingleClientFactory(handler), null!, Options.Create(new PttAvmOptions()), new FixedClock(Now), logger ?? new CapturingLogger(),
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = globalWrites ? "true" : "false" }).Build());

    private static PttAvmRequestContext Account(string environment = "PRODUCTION", string status = "DRAFT", bool connectionWrites = false, string storeId = StoreId) => new(
        new PlatformConnection
        {
            Id = Guid.NewGuid(),
            PlatformCode = "PTTAVM",
            Environment = environment,
            Status = status,
            DisplayName = "PttAVM",
            ExternalStoreId = storeId,
            ApiVersion = "V1",
            SettingsJson = connectionWrites ? """{"ExternalWritesEnabled":true}""" : """{"ExternalWritesEnabled":false}"""
        },
        Username, Password);

    private static HttpResponseMessage Respond(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, body.TrimStart().StartsWith("<!DOCTYPE", StringComparison.Ordinal) ? "text/html" : "text/xml") };

    private sealed record CapturedRequest(HttpMethod Method, string Uri, Dictionary<string, string> Headers, string? ContentType, string? Body);

    private sealed class CapturingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<CapturedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = request.Headers.ToDictionary(x => x.Key, x => string.Join(",", x.Value), StringComparer.OrdinalIgnoreCase);
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new(request.Method, request.RequestUri!.ToString(), headers, request.Content?.Headers.ContentType?.ToString(), body));
            return respond(request);
        }
    }

    private sealed class SingleClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal("PttAvm", name);
            return new HttpClient(handler, disposeHandler: false);
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class CapturingLogger : ILogger<PttAvmHttpClient>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception) + " " + state);
    }
}
