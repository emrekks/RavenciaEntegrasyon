using System.Net;
using System.Text;
using System.Xml.Linq;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// PTT AVM's AktifYap (opening and closing one product for sale): the request against the service WSDL's shape (?singleWsdl,
// read 16 Dec 2026) and what each answer means. No request leaves the process: every answer is made here.
public sealed class PttAvmSaleStatusTests
{
    private const string Contract = "http://schemas.datacontract.org/2004/07/ePttAVMService";
    private const string Service = "http://tempuri.org/";

    [Theory]
    [InlineData(true, "true")]
    [InlineData(false, "false")]
    public async Task TheRequestFollowsTheWsdl(bool active, string expected)
    {
        var handler = new Answers(_ => Answer("<a:ErrorCode i:nil=\"true\"/><a:ErrorMessage i:nil=\"true\"/><a:Success>true</a:Success>"));

        var result = await Sale(handler).SendAsync(Account(), new(2000755920, active), CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.SafeMessage);
        var (action, body) = Assert.Single(handler.Requests);
        Assert.Equal("\"http://tempuri.org/IService/AktifYap\"", action);
        var operation = XDocument.Parse(body).Descendants(XName.Get("AktifYap", Service)).Single();
        var request = Assert.Single(operation.Elements());
        Assert.Equal(XName.Get("req", Service), request.Name);
        // The data contract reads its members in alphabetical order and skips one out of order as if it were absent.
        Assert.Equal([(XName.Get("Aktif", Contract), expected), (XName.Get("UrunId", Contract), "2000755920")], request.Elements().Select(x => (x.Name, x.Value)));
    }

    [Fact]
    public async Task AnAcceptedCallCarriesItsOwnResult()
    {
        var handler = new Answers(_ => Answer("<a:Success>true</a:Success>"));
        var client = Client(handler);

        var accepted = await new PttAvmSaleStatus(client, null!, TimeProvider.System).SendAsync(Account(), new(77, true), CancellationToken.None);
        var operation = await client.GetOperationAsync(new(Guid.NewGuid(), Guid.NewGuid(), "c", "k", DateTimeOffset.UtcNow), accepted.Value!.ExternalOperationId, CancellationToken.None);

        Assert.Equal("aktif:77:1", accepted.Value.ExternalOperationId);
        Assert.Equal("COMPLETED", operation.Value!.Status);
        Assert.True(Assert.Single(operation.Value.Lines).Succeeded);
        Assert.Single(handler.Requests);
    }

    // Only PTT AVM's own "no" is a refusal; every other answer leaves the outcome unknown, so nothing sends it again by itself.
    [Theory]
    [InlineData("<a:ErrorCode>12</a:ErrorCode><a:ErrorMessage>Ürün onaylı değil</a:ErrorMessage><a:Success>false</a:Success>", "PTTAVM_SALE_STATUS_REJECTED", false, "Ürün onaylı değil")]
    [InlineData("<a:ErrorCode>12</a:ErrorCode><a:ErrorMessage i:nil=\"true\"/><a:Success>false</a:Success>", "PTTAVM_SALE_STATUS_REJECTED", false, "12")]
    [InlineData("<a:Success>false</a:Success>", "PTTAVM_SALE_STATUS_REJECTED", false, "gerekçe verilmedi")]
    [InlineData("<a:ErrorMessage>Bilinmeyen bir hata oluştu.</a:ErrorMessage><a:Success>false</a:Success>", "PTTAVM_SALE_STATUS_UNCLEAR", true, "Bilinmeyen")]
    [InlineData("<a:ErrorMessage>İşlem gerçekleştirilmiştir</a:ErrorMessage><a:Success>false</a:Success>", "PTTAVM_SALE_STATUS_UNCLEAR", true, "gerçekleştirilmiştir")]
    [InlineData("<a:ErrorMessage i:nil=\"true\"/>", "PTTAVM_SALE_STATUS_UNCLEAR", true, "boş cevap")]
    public async Task AnAnswerWithoutSuccessIsARefusalOrUnknown(string members, string code, bool uncertain, string said)
    {
        var result = await Sale(new Answers(_ => Answer(members))).SendAsync(Account(), new(77, true), CancellationToken.None);

        Assert.Equal(code, result.Error!.Code);
        Assert.Equal(uncertain, WriteOutcomePolicy.IsUncertain(result.Error));
        Assert.Contains(said, result.Error.SafeMessage);
    }

    [Fact]
    public async Task ARepeatedRequestIsAWaitNotARefusal()
    {
        var result = await Sale(new Answers(_ => Answer("<a:ErrorMessage>Aynı isteği ancak 5 dakika sonra tekrardan gönderebilirsiniz</a:ErrorMessage><a:Success>false</a:Success>")))
            .SendAsync(Account(), new(77, true), CancellationToken.None);

        Assert.Equal(PttAvmProductPayloadRules.RepeatRequestWaitCode, result.Error!.Code);
        Assert.Equal(AdapterErrorClass.RateLimit, result.Error.Class);
    }

    [Theory]
    [InlineData("Bilinmeyen bir hata oluştu.", "PTTAVM_REMOTE_FAULT", true)]
    [InlineData("Ürün bulunamadı", "PTTAVM_REQUEST_REJECTED", false)]
    public async Task ASoapFaultIsUncertainUnlessItNamesItsCause(string reason, string code, bool uncertain)
    {
        var fault = $"""<s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body><s:Fault><faultcode>s:Server</faultcode><faultstring>{reason}</faultstring></s:Fault></s:Body></s:Envelope>""";

        var result = await Sale(new Answers(_ => Response(HttpStatusCode.InternalServerError, fault))).SendAsync(Account(), new(77, false), CancellationToken.None);

        Assert.Equal(code, result.Error!.Code);
        Assert.Equal(uncertain, WriteOutcomePolicy.IsUncertain(result.Error));
    }

    [Fact]
    public async Task ATimeoutIsUncertain()
    {
        var handler = new Answers(_ => Answer("<a:Success>true</a:Success>"), delay: Timeout.InfiniteTimeSpan);

        var result = await Sale(handler, TimeSpan.FromMilliseconds(50)).SendAsync(Account(), new(77, false), CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Single(handler.Requests);
        Assert.True(WriteOutcomePolicy.IsUncertain(result.Error!), result.Error!.Code);
    }

    [Fact]
    public async Task NothingLeavesWhileTheConnectionsWritesAreOff()
    {
        var handler = new Answers(_ => Answer("<a:Success>true</a:Success>"));

        var result = await Sale(handler).SendAsync(Account(connectionWrites: false), new(77, true), CancellationToken.None);

        Assert.Equal("PTTAVM_EXTERNAL_WRITES_DISABLED", result.Error!.Code);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("2000755920", 2000755920)]
    [InlineData(" 77 ", 77)]
    [InlineData("2147483648", null)]
    [InlineData("-5", null)]
    [InlineData("0", null)]
    [InlineData("MZ036YNC", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void AProductNumberIsAPositiveInt(string? text, int? expected) => Assert.Equal(expected, PttAvmSaleStatusRules.ProductId(text));

    [Theory]
    [InlineData("{\"items\":[{\"productId\":\"MZ036YNC\",\"archived\":false}]}")]
    [InlineData("{\"items\":[{\"productId\":\"77\"}]}")]
    [InlineData("{\"items\":[]}")]
    [InlineData("{\"items\":[{\"productId\":\"1\",\"archived\":true},{\"productId\":\"2\",\"archived\":true}]}")]
    [InlineData("nope")]
    public async Task AnUnreadablePayloadIsRefusedBeforeAnything(string payload)
    {
        var handler = new Answers(_ => Answer("<a:Success>true</a:Success>"));

        var result = await Client(handler).ArchiveAsync(new(Guid.NewGuid(), Guid.NewGuid(), "c", "k", DateTimeOffset.UtcNow), payload, CancellationToken.None);

        Assert.Equal(PttAvmSaleStatusRules.PayloadInvalidCode, result.Error!.Code);
        Assert.False(WriteOutcomePolicy.IsUncertain(result.Error));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void ThePayloadReadsBack() => Assert.Equal(new PttAvmSaleStatusRules.Change(77, Active: false), PttAvmSaleStatusRules.Read(PttAvmSaleStatusRules.Payload("77", close: true)));

    private static HttpResponseMessage Answer(string members) => Response(HttpStatusCode.OK,
        $"""<s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body><AktifYapResponse xmlns="{Service}"><AktifYapResult xmlns:a="{Contract}" xmlns:i="http://www.w3.org/2001/XMLSchema-instance">{members}</AktifYapResult></AktifYapResponse></s:Body></s:Envelope>""");

    private static HttpResponseMessage Response(HttpStatusCode status, string body) => new(status) { Content = new StringContent(body, Encoding.UTF8, "text/xml") };

    private static PttAvmSaleStatus Sale(Answers handler, TimeSpan? timeout = null) => new(Client(handler, timeout), null!, TimeProvider.System);

    private static PttAvmHttpClient Client(Answers handler, TimeSpan? timeout = null) => new(new SingleClient(handler), null!, Options.Create(new PttAvmOptions { Timeout = timeout ?? TimeSpan.FromSeconds(30) }), TimeProvider.System, NullLogger<PttAvmHttpClient>.Instance,
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build());

    private static PttAvmRequestContext Account(bool connectionWrites = true) => new(
        new PlatformConnection
        {
            Id = Guid.NewGuid(),
            PlatformCode = "PTTAVM",
            Environment = "PRODUCTION",
            Status = "ACTIVE",
            DisplayName = "PttAVM",
            ExternalStoreId = "1",
            ApiVersion = "V1",
            SettingsJson = connectionWrites ? """{"ExternalWritesEnabled":true}""" : """{"ExternalWritesEnabled":false}"""
        },
        "user", "secret");

    private sealed class Answers(Func<HttpRequestMessage, HttpResponseMessage> respond, TimeSpan delay = default) : HttpMessageHandler
    {
        public List<(string Action, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Headers.GetValues("SOAPAction").Single(), await request.Content!.ReadAsStringAsync(cancellationToken)));
            // The request's timeout starts once its quota token is taken (PttAvmRateLimitHandler), which is not in this chain.
            if (request.Options.TryGetValue(PttAvmRateLimitHandler.QuotaAcquiredKey, out var quotaAcquired)) quotaAcquired();
            await Task.Delay(delay, cancellationToken);
            return respond(request);
        }
    }

    private sealed class SingleClient(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
