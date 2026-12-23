using System.Net;
using System.Text;
using System.Xml.Linq;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using PanelVariant = MarketplaceHub.Infrastructure.Adapters.PttAvm.PttAvmProductUpdateRules.PanelVariant;

namespace MarketplaceHub.Application.Tests;

// "Platformlarda Güncelle" on PTT AVM through the real client (its stored credential, its SOAP requests) against a scripted
// marketplace. UpdateProductsV3 opens a product under an unknown barcode and deletes the variants a request leaves out, so
// each of UpdateUnapprovedAsync's checks must keep the request in the panel, and the one that goes carries every variant.
[Collection("postgres-integration")]
public sealed class PttAvmProductUpdateSendPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Model = "FK4530";
    private static readonly PanelVariant[] Family = [new("FK453001", "Bordo", "S"), new("FK453002", "Bordo", "M")];
    private static readonly string BothVariants = Variant("FK453001", "Bordo", "S", 3) + Variant("FK453002", "Bordo", "M", 6);

    [PostgreSqlFact]
    public async Task TheUpdateCarriesEveryVariantPttAvmHoldsAsItHoldsIt()
    {
        var (result, shop) = await UpdateAsync(Family, [Model, "RVNC015"], VariantList((Model, BothVariants)));

        Assert.True(result.IsSuccess, result.Error?.SafeMessage);
        Assert.Equal("PRODUCT_UPSERT", result.Value!.Kind);
        Assert.EndsWith("trk-1", result.Value.ExternalOperationId, StringComparison.Ordinal);
        var product = XDocument.Parse(Assert.Single(shop.Upserts)).Descendants(Request("ProductV3Request")).Single();
        Assert.Equal((Model, "Yeni Ad"), (product.Element(Request("Barcode"))?.Value, product.Element(Request("Name"))?.Value));
        Assert.Equal(
            [("FK453001", "3"), ("FK453002", "6")],
            product.Descendants(Request("VariantV3")).Select(x => (x.Element(Request("VariantBarcode"))!.Value, x.Element(Request("Quantity"))!.Value)));
        // Neither the product's price, stock, state nor category goes with an update of its name.
        Assert.Equal(["Barcode", "Name", "Variants"], product.Elements().Select(x => x.Name.LocalName));
    }

    [PostgreSqlFact]
    public async Task ABarcodePttAvmDoesNotListIsNotSentBecauseItWouldOpenANewProduct()
    {
        var (result, shop) = await UpdateAsync(null, ["RVNC015"], VariantList());
        AssertRefused(result, shop, PttAvmProductUpdateRules.ProductNotFoundCode);
    }

    [PostgreSqlFact]
    public async Task AProductThePanelHoldsWithoutVariantsIsNotSentWhilePttAvmListsItAmongVariants()
    {
        // PTT AVM's product and one of its variants share the barcode; the panel knows of no variants.
        var (result, shop) = await UpdateAsync(null, [Model], VariantList((Model, Variant(Model, "Bordo", "S", 3) + Variant("FK453002", "Bordo", "M", 6))));
        AssertRefused(result, shop, "PTTAVM_VARIANT_DELETION_RISK");
    }

    [PostgreSqlFact]
    public async Task AVariantThatCannotBeMatchedStopsTheWholeUpdate()
    {
        const string nameless = "<a:Variant><a:Quantity>2</a:Quantity><a:VariantName>L</a:VariantName></a:Variant>";
        var (result, shop) = await UpdateAsync(Family, [Model], VariantList((Model, BothVariants + nameless)));
        AssertRefused(result, shop, PttAvmProductPayloadRules.RemoteVariantUnreadableCode);
    }

    [PostgreSqlFact]
    public async Task AVariantWithItsOwnPriceStopsTheWholeUpdate()
    {
        var ownPrice = Variant("FK453002", "Bordo", "M", 6, "<a:Fiyat>450</a:Fiyat><a:FiyatFarkiMi>false</a:FiyatFarkiMi>");
        var (result, shop) = await UpdateAsync(Family, [Model], VariantList((Model, Variant("FK453001", "Bordo", "S", 3) + ownPrice)));
        AssertRefused(result, shop, PttAvmProductPayloadRules.RemoteVariantNotCarriableCode);
    }

    [PostgreSqlFact]
    public async Task AFamilyPttAvmAnswersWithoutVariantsIsNotSentWithoutThem()
    {
        var (result, shop) = await UpdateAsync(Family, [Model], VariantList());
        AssertRefused(result, shop, PttAvmProductUpdateRules.FamilyVariantsNotReadCode);
    }

    [PostgreSqlFact]
    public async Task TwoVariantsUnderOneColourAndSizeAreNotSent()
    {
        var (result, shop) = await UpdateAsync(Family, [Model], VariantList((Model, Variant("FK453001", "Bordo", "S", 3) + Variant("FK453099", "BORDO", "s", 1))));
        AssertRefused(result, shop, "PTTAVM_VARIANT_OPTION_CONFLICT");
    }

    // A list too long to be read whole may leave this product's variants out: unknown is not "has none".
    [PostgreSqlFact]
    public async Task AVariantListThatCannotBeReadWholeStopsTheUpdate()
    {
        var (result, shop) = await UpdateAsync(null, [Model], VariantList(PttAvmHttpClient.MaxVariantPages + 1));
        AssertRefused(result, shop, PttAvmProductPayloadRules.RemoteVariantUnreadableCode);
    }

    [PostgreSqlFact]
    public async Task WithTheConnectionsWritesOffNothingIsAskedOrSent()
    {
        var (result, shop) = await UpdateAsync(Family, [Model], VariantList((Model, BothVariants)), writes: false);
        AssertRefused(result, shop, "PTTAVM_EXTERNAL_WRITES_DISABLED");
        Assert.Empty(shop.Operations);
    }

    private static void AssertRefused(AdapterResult<RemoteOperationRef> result, Shop shop, string code)
    {
        Assert.Equal(code, result.Error?.Code);
        Assert.Empty(shop.Upserts);
    }

    private async Task<(AdapterResult<RemoteOperationRef> Result, Shop Shop)> UpdateAsync(PanelVariant[]? variants, string[] listed, string variantList, bool writes = true)
    {
        var now = fixture.Now;
        var protection = new EphemeralDataProtectionProvider();
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"ptt-upd-{Guid.NewGuid():N}"[..30], DisplayName = "upd", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "PTTAVM", Environment = "PRODUCTION", DisplayName = "PTT AVM", ExternalStoreId = "123456", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = writes ? """{"ExternalWritesEnabled":true}""" : """{"ExternalWritesEnabled":false}""" };
        try
        {
            await using (var seed = fixture.CreateContext())
            {
                seed.Tenants.Add(tenant);
                seed.PlatformConnections.Add(connection);
                seed.PlatformCredentials.Add(new PlatformCredential
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenant.Id,
                    ConnectionId = connection.Id,
                    CredentialType = "USERNAME_PASSWORD",
                    MaskedHint = "***",
                    CreatedAt = now,
                    Version = 1,
                    ProtectedPayload = BoundSecret.ProtectForConnection(protection.CreateProtector(BoundSecret.CredentialPurpose), tenant.Id, connection.Id, """{"Username":"u","Password":"p"}""")
                });
                await seed.SaveChangesAsync();
            }
            await using var db = fixture.CreateContext();
            using var shop = new Shop(ProductList(listed), variantList);
            var client = new PttAvmHttpClient(new SingleClientFactory(shop), new PttAvmAuthenticationHandler(db, protection, NullLogger<PttAvmAuthenticationHandler>.Instance),
                Options.Create(new PttAvmOptions()), fixture.TimeProvider, NullLogger<PttAvmHttpClient>.Instance,
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build());
            var payload = PttAvmProductUpdateRules.Payload(new(Model, [ProductUpdateFields.Title], Name: "Yeni Ad", Variants: variants));
            var result = await client.UpdateUnapprovedAsync(new AdapterContext(tenant.Id, connection.Id, "ptt-update", "ptt-update", now.AddMinutes(5)),
                new ProductUpdatePublication(Guid.CreateVersion7(), PttAvmProductUpdateRules.Mode, "hash", payload, "{}", "{}", "{}"), CancellationToken.None);
            return (result, shop);
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.IntegrationOutboxEvents.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.PlatformCredentials.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.PlatformConnections.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.Tenants.Where(x => x.Id == tenant.Id).ExecuteDeleteAsync();
        }
    }

    private static XName Request(string name) => XName.Get(name, PttAvmHttpClient.RequestsNamespace);

    private static string Variant(string barcode, string color, string size, int stock, string price = "<a:Fiyat>0</a:Fiyat>") =>
        $"<a:Variant>{price}<a:Miktar>{stock}</a:Miktar><a:Variant1Deger>{color}</a:Variant1Deger><a:Variant2Deger>{size}</a:Variant2Deger><a:VariantBarkod>{barcode}</a:VariantBarkod></a:Variant>";

    private static string VariantList(params (string Barcode, string Variants)[] products) => VariantList(1, products);

    private static string VariantList(int totalPages, params (string Barcode, string Variants)[] products) => Envelope("GetProductsWithVariants", "http://schemas.datacontract.org/2004/07/ePttAVMService.New",
        $"<a:ProductsWithVariants>{string.Concat(products.Select(x => $"<a:ProductWithVariants><a:ProductBarcode>{x.Barcode}</a:ProductBarcode><a:Variants>{x.Variants}</a:Variants></a:ProductWithVariants>"))}</a:ProductsWithVariants><a:TotalPage>{totalPages}</a:TotalPage>");

    private static string ProductList(string[] barcodes) => Envelope("StokKontrolListesi", "http://schemas.datacontract.org/2004/07/ePttAVMService",
        string.Concat(barcodes.Select((barcode, index) => $"""
            <a:StokKontrolDetay><a:Aktif>true</a:Aktif><a:Barkod>{barcode}</a:Barkod><a:KDVOran>10</a:KDVOran><a:KDVli>500</a:KDVli><a:Miktar>9</a:Miktar>
            <a:RowCount>1</a:RowCount><a:UrunAdi>Etek</a:UrunAdi><a:UrunId>{900001 + index}</a:UrunId><a:VariantListesi i:nil="true"/></a:StokKontrolDetay>
            """)));

    private static string Envelope(string operation, string contract, string content) =>
        $"""<s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body><{operation}Response xmlns="http://tempuri.org/"><{operation}Result xmlns:a="{contract}" xmlns:i="http://www.w3.org/2001/XMLSchema-instance">{content}</{operation}Result></{operation}Response></s:Body></s:Envelope>""";

    // PTT AVM's three operations the update uses; anything else is a request the update must not make.
    private sealed class Shop(string productList, string variantList) : HttpMessageHandler
    {
        public List<string> Operations { get; } = [];
        public List<string> Upserts { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var operation = request.Headers.GetValues("SOAPAction").Single().Trim('"')[PttAvmHttpClient.SoapActionPrefix.Length..];
            Operations.Add(operation);
            if (operation == PttAvmHttpClient.ProductUpsert) Upserts.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            var answer = operation switch
            {
                "StokKontrolListesi" => productList,
                "GetProductsWithVariants" => variantList,
                PttAvmHttpClient.ProductUpsert => Envelope("UpdateProductsV3", "http://schemas.datacontract.org/2004/07/ePttAVMService", """<a:Message i:nil="true"/><a:Success>true</a:Success><a:TrackingId>trk-1</a:TrackingId>"""),
                _ => throw new InvalidOperationException($"Unexpected PTT AVM operation {operation}.")
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer, Encoding.UTF8, "text/xml") };
        }
    }

    private sealed class SingleClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
