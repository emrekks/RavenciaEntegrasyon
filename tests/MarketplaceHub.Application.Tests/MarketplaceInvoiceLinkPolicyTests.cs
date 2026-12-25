using System.Text.Json;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using MarketplaceHub.Infrastructure.Adapters.N11;
using MarketplaceHub.Infrastructure.Adapters.Pazarama;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner decision 17 Nov 2026: the marketplaces get E-Faturam's permanent document URL as the invoice link. The shape is
// the one seen on live (efaturam.md); each adapter is fed the delivery payload the invoicing job builds.
public sealed class MarketplaceInvoiceLinkPolicyTests
{
    private const string ProviderUrl = "https://apigateway.trendyolecozum.com/api/invoice/documents/download/1000001";
    private const string PanelLink = "https://panel.ravencia.com/api/v1/public/invoice-documents/tok-EN_1/content";
    private const string InvoiceNumber = "DAP2026000000777";
    private static readonly long IssuedAt = new DateTimeOffset(2026, 11, 17, 9, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

    [Theory]
    [InlineData("TRENDYOL", null, true)]
    [InlineData("HEPSIBURADA", "Provider", true)]
    [InlineData("PTTAVM", "", false)]
    [InlineData("SHOPIFY", "provider", true)]
    [InlineData("TRENDYOL", "something-else", true)]
    [InlineData("N11", null, false)]
    [InlineData("PAZARAMA", "Provider", false)]
    [InlineData("TRENDYOL", "Panel", false)]
    [InlineData("HEPSIBURADA", " panel ", false)]
    [InlineData(null, null, false)]
    public void TheProviderLinkIsTheDefaultExceptNElevenPazaramaPttAvmAndThePanelSetting(string? platformCode, string? setting, bool provider) =>
        Assert.Equal(provider, MarketplaceInvoiceLinkPolicy.UsesProviderLink(platformCode, setting));

    [Theory]
    [InlineData(null, MarketplaceInvoiceLinkPolicy.ProviderLinkMissingCode)]
    [InlineData(" ", MarketplaceInvoiceLinkPolicy.ProviderLinkMissingCode)]
    [InlineData("http://apigateway.trendyolecozum.com/api/invoice/documents/download/1", MarketplaceInvoiceLinkPolicy.ProviderLinkInvalidCode)]
    [InlineData("https://user:secret@apigateway.trendyolecozum.com/x", MarketplaceInvoiceLinkPolicy.ProviderLinkInvalidCode)]
    [InlineData("https://apigateway.trendyolecozum.com:8443/x", MarketplaceInvoiceLinkPolicy.ProviderLinkInvalidCode)]
    [InlineData("https://apigateway.trendyolecozum.com/x#frag", MarketplaceInvoiceLinkPolicy.ProviderLinkInvalidCode)]
    [InlineData("/api/invoice/documents/download/1", MarketplaceInvoiceLinkPolicy.ProviderLinkInvalidCode)]
    public void AMissingOrUnsafeProviderUrlIsRefusedWithACodeAndNoUrlInTheReason(string? url, string code)
    {
        var rejection = MarketplaceInvoiceLinkPolicy.ProviderLinkRejection("TRENDYOL", url);
        Assert.NotNull(rejection);
        Assert.Equal(code, rejection.Value.Code);
        Assert.Contains("Trendyol", rejection.Value.Message);
        if (!string.IsNullOrWhiteSpace(url)) Assert.DoesNotContain(url, rejection.Value.Message);
    }

    [Fact]
    public void AnOverlongProviderUrlAndAnExtensionOnlyMarketplaceAreRefused()
    {
        Assert.Equal(MarketplaceInvoiceLinkPolicy.ProviderLinkInvalidCode,
            MarketplaceInvoiceLinkPolicy.ProviderLinkRejection("HEPSIBURADA", "https://apigateway.trendyolecozum.com/" + new string('a', 2100))?.Code);
        Assert.Equal(MarketplaceInvoiceLinkPolicy.ProviderLinkInvalidCode, MarketplaceInvoiceLinkPolicy.ProviderLinkRejection("N11", ProviderUrl)?.Code);
        Assert.Equal(MarketplaceInvoiceLinkPolicy.ProviderLinkInvalidCode, MarketplaceInvoiceLinkPolicy.ProviderLinkRejection("PTTAVM", ProviderUrl)?.Code);
        Assert.Null(MarketplaceInvoiceLinkPolicy.ProviderLinkRejection("HEPSIBURADA", ProviderUrl));
    }

    // The limit is the link's own length: a link of exactly 2048 characters still goes, one more is refused, and the
    // reason tells the owner the limit and the marketplace.
    [Fact]
    public void AProviderUrlAtTheLengthLimitGoes_OneCharacterLongerIsRefusedWithTheLimitInTheReason()
    {
        const string prefix = "https://apigateway.trendyolecozum.com/";
        var atLimit = prefix + new string('a', MarketplaceInvoiceLinkPolicy.MaximumLinkLength - prefix.Length);
        Assert.Equal(MarketplaceInvoiceLinkPolicy.MaximumLinkLength, new Uri(atLimit).AbsoluteUri.Length);
        Assert.Null(MarketplaceInvoiceLinkPolicy.ProviderLinkRejection("HEPSIBURADA", atLimit));

        var rejection = MarketplaceInvoiceLinkPolicy.ProviderLinkRejection("HEPSIBURADA", atLimit + "a");
        Assert.NotNull(rejection);
        Assert.Equal(MarketplaceInvoiceLinkPolicy.ProviderLinkInvalidCode, rejection.Value.Code);
        Assert.Contains("2048 karakterden uzun", rejection.Value.Message, StringComparison.Ordinal);
        Assert.Contains("Hepsiburada", rejection.Value.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(prefix, rejection.Value.Message, StringComparison.Ordinal);
    }

    // Every refusal names the marketplace the link was not sent to: n11 as the marketplace writes itself, a listed one by
    // its shared name, an unlisted code as it is stored and a missing code as "pazaryeri".
    [Theory]
    [InlineData("N11", "n11 pazaryerine gönderilmedi")]
    [InlineData("n11", "n11 pazaryerine gönderilmedi")]
    [InlineData("PAZARAMA", "Pazarama pazaryerine gönderilmedi")]
    [InlineData("AMAZON", "AMAZON pazaryerine gönderilmedi")]
    [InlineData(null, "pazaryeri pazaryerine gönderilmedi")]
    public void ARefusalNamesTheMarketplace(string? platformCode, string expected)
    {
        var rejection = MarketplaceInvoiceLinkPolicy.ProviderLinkRejection(platformCode, null);
        Assert.NotNull(rejection);
        Assert.Equal(MarketplaceInvoiceLinkPolicy.ProviderLinkMissingCode, rejection.Value.Code);
        Assert.Contains(expected, rejection.Value.Message, StringComparison.Ordinal);
    }

    // n11, Pazarama and PTT AVM want a link that ends in a document extension: the reason says so and names the marketplace.
    [Theory]
    [InlineData("N11", "n11 yalnız belge uzantısıyla")]
    [InlineData("PAZARAMA", "Pazarama yalnız belge uzantısıyla")]
    [InlineData("PTTAVM", "PttAVM yalnız belge uzantısıyla")]
    public void AnExtensionOnlyMarketplaceIsToldWhyTheProviderUrlDoesNotGo(string platformCode, string expected)
    {
        var rejection = MarketplaceInvoiceLinkPolicy.ProviderLinkRejection(platformCode, ProviderUrl);
        Assert.NotNull(rejection);
        Assert.Equal(MarketplaceInvoiceLinkPolicy.ProviderLinkInvalidCode, rejection.Value.Code);
        Assert.Contains(expected, rejection.Value.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(ProviderUrl, rejection.Value.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TrendyolSendsTheProviderUrlAsTheInvoiceLink()
    {
        using var payload = JsonDocument.Parse(Payload());
        var body = TrendyolHttpClient.InvoiceLinkBody(payload.RootElement);
        Assert.NotNull(body);
        Assert.Equal(ProviderUrl, body["invoiceLink"]);
    }

    [Fact]
    public void HepsiburadaSendsTheProviderUrlAsTheInvoiceLink()
    {
        var command = new InvoiceDeliveryCommand("123456", "LINK", Payload(new Dictionary<string, object?>
        {
            ["arrangementDate"] = "2026-11-17T12:00:00+03:00",
            ["contentType"] = "application/pdf",
            ["orderNumber"] = "order-1"
        }), "hash");
        Assert.True(HepsiburadaInvoiceDeliveryPolicy.TryCreate(command, out var request, out var error), error);
        using var body = JsonDocument.Parse(HepsiburadaInvoiceDeliveryPolicy.Body(request!));
        Assert.Contains(ProviderUrl, body.RootElement.GetRawText().Replace("\\u0026", "&"));
        Assert.Equal(ProviderUrl, request!.InvoiceLink.AbsoluteUri);
    }

    // PTT AVM keeps the panel link (its documentation asks for a ".pdf, html, htm" url; an extensionless one is untried),
    // which its adapter sends as the .pdf alias.
    [Fact]
    public void PttAvmKeepsThePanelLinkSentAsPdf()
    {
        Assert.False(MarketplaceInvoiceLinkPolicy.UsesProviderLink("PTTAVM", MarketplaceInvoiceLinkPolicy.ProviderSource));
        var request = PttAvmInvoiceMapper.Request(Payload(new Dictionary<string, object?> { ["orderNumber"] = "PTT-1", ["lineItemIds"] = new[] { 101L, 102L } }, PanelLink));
        Assert.Null(request.Error);
        Assert.Equal(InvoiceDocumentLink.PdfAlias(PanelLink), request.Link);
        Assert.Equal(PanelLink, request.StoredLink);
    }

    // Why n11 and Pazarama keep the panel link: their adapters take only links whose path ends in a document extension,
    // which E-Faturam's URL lacks; the panel link is sent as its .pdf alias.
    [Fact]
    public void NElevenAndPazaramaRefuseTheProviderUrlAndTakeThePanelLinkAsPdf()
    {
        var n11Provider = N11HttpClient.InvoiceLinkRequest(Payload(new Dictionary<string, object?> { ["orderNumber"] = "205412345678" }));
        Assert.NotNull(n11Provider.Error);
        var n11Panel = N11HttpClient.InvoiceLinkRequest(Payload(new Dictionary<string, object?> { ["orderNumber"] = "205412345678" }, PanelLink));
        Assert.Null(n11Panel.Error);
        Assert.Equal(InvoiceDocumentLink.PdfAlias(PanelLink), n11Panel.Link);

        var pazarama = new Dictionary<string, object?> { ["pazaramaOrderId"] = "0d145804-5d05-4e4a-a4a0-921e45c8a5e3", ["orderNumber"] = "PZ-1" };
        Assert.NotNull(PazaramaInvoiceMapper.Request(Payload(pazarama)).Error);
        var pazaramaPanel = PazaramaInvoiceMapper.Request(Payload(pazarama, PanelLink));
        Assert.Null(pazaramaPanel.Error);
        Assert.Equal(InvoiceDocumentLink.PdfAlias(PanelLink), pazaramaPanel.Link);
    }

    // Reconciliation: either of the invoice's own links (E-Faturam's URL for new deliveries, the panel link and its .pdf
    // alias for older ones) proves the delivery; another link does not, and a missing link is never "not invoiced".
    [Theory]
    [InlineData(ProviderUrl, true)]
    [InlineData(PanelLink, true)]
    [InlineData("https://panel.ravencia.com/api/v1/public/invoice-documents/tok-EN_1/invoice.pdf", true)]
    [InlineData("https://apigateway.trendyolecozum.com/api/invoice/documents/download/1", false)]
    public void EitherOwnLinkProvesTheDelivery(string shownLink, bool proven)
    {
        var own = InvoiceDeliveredLinks.Expand([ProviderUrl, PanelLink]);
        var shown = new InvoiceDeliveryStatus("pkg-1", "Invoiced", true, InvoiceNumber, shownLink, ReferencesAreAuthoritative: true);
        Assert.Equal(proven, InvoiceDeliveryProofPolicy.HasExactProof(shown, InvoiceNumber, own));
    }

    [Fact]
    public void NoOwnLinkFallsBackToTheNumberRuleAndProvesNothingByLink()
    {
        var numberOnly = new InvoiceDeliveryStatus("pkg-1", "Invoiced", true, InvoiceNumber, null);
        Assert.True(InvoiceDeliveryProofPolicy.HasExactProof(numberOnly, InvoiceNumber, Array.Empty<string>()));
        var authoritative = numberOnly with { VerifiedInvoiceLink = ProviderUrl, ReferencesAreAuthoritative = true };
        Assert.False(InvoiceDeliveryProofPolicy.HasExactProof(authoritative, InvoiceNumber, Array.Empty<string>()));
    }

    private static string Payload(Dictionary<string, object?>? extra = null, string link = ProviderUrl)
    {
        var values = new Dictionary<string, object?>
        {
            ["shipmentPackageId"] = "123456",
            ["invoiceLink"] = link,
            ["invoiceDateTime"] = IssuedAt,
            ["invoiceNumber"] = InvoiceNumber,
            ["micro"] = false
        };
        foreach (var (key, value) in extra ?? []) values[key] = value;
        return JsonSerializer.Serialize(values);
    }
}
