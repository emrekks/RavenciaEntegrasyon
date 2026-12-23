using System.Net;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Adapters.N11;
using MarketplaceHub.Infrastructure.Adapters.Pazarama;
using MarketplaceHub.Infrastructure.Adapters.Shopify;
using MarketplaceHub.Infrastructure.Adapters.Trendyol.ErrorMapping;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// OpenOrderReadTally: rule A only; everything else goes on as before.
public sealed class OpenOrderReadTallyTests
{
    private static AdapterError Error(AdapterErrorClass @class, string code) => new(@class, code, code, null, null, null);

    private static OpenOrderReadTally Failing(params AdapterError[] errors)
    {
        var tally = new OpenOrderReadTally();
        foreach (var error in errors) tally.Failed(error);
        return tally;
    }

    // Rule A: no answer and every failure the connection's; one request is enough and the kinds may differ.
    [Theory]
    [InlineData(AdapterErrorClass.TransientNetwork, "SHOPIFY_NETWORK_ERROR")]
    [InlineData(AdapterErrorClass.RateLimit, "N11_RATE_LIMITED")]
    [InlineData(AdapterErrorClass.Authentication, "PAZARAMA_CREDENTIALS_REJECTED")]
    [InlineData(AdapterErrorClass.Remote5xx, "PAZARAMA_TOKEN_REMOTE_ERROR")]
    [InlineData(AdapterErrorClass.ContractViolation, "PAZARAMA_TOKEN_INVALID")]
    public void RuleA_AConnectionLevelFailureFailsTheJob(AdapterErrorClass @class, string code)
    {
        Assert.Equal(code, Failing(Error(@class, code)).ConnectionFailure()!.Code);
        Assert.Equal(code, Failing(Error(@class, code), Error(AdapterErrorClass.TransientNetwork, "PAZARAMA_NETWORK_ERROR")).ConnectionFailure()!.Code);
    }

    [Fact]
    public void RuleA_AnUnclearTokenAnswerOnEveryOrderIsAManualReview()
    {
        var token = Error(AdapterErrorClass.ContractViolation, "PAZARAMA_TOKEN_INVALID");

        Assert.Equal(JobCompletionKind.ManualReview, JobExecutionResult.FromAdapterError(Failing(token, token, token).ConnectionFailure()!).Kind);
    }

    // Everything else goes on: server errors however many, one answer, a mix with a non-connection error, an order's own
    // contract error, nothing asked.
    [Fact]
    public void AnythingElseGoesOn()
    {
        var serverError = Error(AdapterErrorClass.Remote5xx, "N11_REMOTE_ERROR");
        var answered = Failing(Error(AdapterErrorClass.TransientNetwork, "N11_NETWORK_ERROR"), Error(AdapterErrorClass.TransientNetwork, "N11_NETWORK_ERROR"));
        answered.Answered();
        var contract = Error(AdapterErrorClass.ContractViolation, "PAZARAMA_ORDER_CONTRACT_INVALID");

        Assert.Null(Failing(serverError).ConnectionFailure());
        Assert.Null(Failing(serverError, serverError, serverError).ConnectionFailure());
        Assert.Null(answered.ConnectionFailure());
        Assert.Equal(2, answered.Failures);
        Assert.Null(Failing(Error(AdapterErrorClass.TransientNetwork, "N11_NETWORK_ERROR"), serverError).ConnectionFailure());
        Assert.Null(Failing(contract, contract).ConnectionFailure());
        Assert.Null(new OpenOrderReadTally().ConnectionFailure());
    }

    // Every *CREDENTIAL* code the adapters raise is an Authentication error, so the class alone covers them.
    [Theory]
    [InlineData("PAZARAMA_CREDENTIAL_INVALID")]
    [InlineData("N11_CREDENTIAL_INVALID")]
    [InlineData("SHOPIFY_CREDENTIAL_INVALID")]
    [InlineData("HEPSIBURADA_QUESTION_CREDENTIALS")]
    public void CredentialCodesAreAuthenticationErrors(string code) =>
        Assert.True(OpenOrderReadTally.IsConnectionLevel(Error(AdapterErrorClass.Authentication, code)));

    // What the adapters themselves make of a refused sign-in, so a wrong class there fails here too.
    [Theory]
    [InlineData("TRENDYOL")]
    [InlineData("N11")]
    [InlineData("N11_SOAP")]
    [InlineData("PAZARAMA")]
    [InlineData("SHOPIFY")]
    public void ARefusedSignInFromTheAdapterIsAConnectionFailure(string adapter)
    {
        var error = adapter switch
        {
            "TRENDYOL" => TrendyolErrorMapper.FromStatus(HttpStatusCode.Unauthorized, null, "request-1"),
            "N11" => N11HttpClient.Error(HttpStatusCode.Unauthorized, "", null),
            "N11_SOAP" => N11HttpClient.SoapHttpError(HttpStatusCode.Unauthorized, "", "GetShipmentCompanies")!,
            "PAZARAMA" => PazaramaHttpClient.Error(HttpStatusCode.Unauthorized, "", null),
            _ => ShopifyHttpClient.MapHttpError(HttpStatusCode.Unauthorized, "")
        };

        Assert.Equal(AdapterErrorClass.Authentication, error.Class);
        Assert.True(OpenOrderReadTally.IsConnectionLevel(error));
    }

    [Fact]
    public void TheNoteIsOnlyOnOpenOrderScansAndHasNoCount()
    {
        Assert.Equal(", bazı siparişler okunamadı", MarketplaceJobProcessor.OpenOrderScanNote(MarketplaceJobTypes.PazaramaOrderStatusSync, true));
        Assert.Equal(", bazı siparişler okunamadı", MarketplaceJobProcessor.OpenOrderScanNote(MarketplaceJobTypes.OrderStatusSync, true));
        Assert.Equal("", MarketplaceJobProcessor.OpenOrderScanNote(MarketplaceJobTypes.PazaramaOrderStatusSync, false));
        Assert.Equal("", MarketplaceJobProcessor.OpenOrderScanNote(MarketplaceJobTypes.PazaramaOrderSync, true));
        Assert.Equal("", MarketplaceJobProcessor.OpenOrderScanNote(MarketplaceJobTypes.OrderRecoverySync, true));
        Assert.Equal("", MarketplaceJobProcessor.OpenOrderScanNote(MarketplaceJobTypes.ReturnSync, true));
    }

    // Only a read that failed with a passing or connection error writes the note; a "not found" is an answer and an
    // order's own contract error is not an unread order.
    [Fact]
    public void OnlyAReadErrorCountsForTheNote()
    {
        var notFound = new OpenOrderReadTally();
        notFound.Answered();

        Assert.False(notFound.HadReadFailure);
        Assert.False(Failing(Error(AdapterErrorClass.ContractViolation, "PAZARAMA_ORDER_CONTRACT_INVALID")).HadReadFailure);
        Assert.False(Failing(Error(AdapterErrorClass.Validation, "N11_REQUEST_REJECTED")).HadReadFailure);
        Assert.True(Failing(Error(AdapterErrorClass.Remote5xx, "N11_REMOTE_ERROR")).HadReadFailure);
        Assert.True(Failing(Error(AdapterErrorClass.TransientNetwork, "N11_NETWORK_ERROR")).HadReadFailure);
        Assert.True(Failing(Error(AdapterErrorClass.RateLimit, "N11_RATE_LIMITED")).HadReadFailure);
        Assert.True(Failing(Error(AdapterErrorClass.ContractViolation, "PAZARAMA_TOKEN_INVALID")).HadReadFailure);
    }
}
