using MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam.ErrorMapping;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class TrendyolEFaturamProblemDetailsTests
{
    [Fact]
    public void OperatorSummaryExplainsValidationFieldAndCode()
    {
        var summary = TrendyolEFaturamProblemDetails.ToOperatorSummary("validation:recipientInfo.name:required");

        Assert.Equal("E-Faturam doğrulaması: alan recipientInfo.name, kod required.", summary);
    }

    [Fact]
    public void OperatorSummaryMasksLongNumbersInProviderDetail()
    {
        var summary = TrendyolEFaturamProblemDetails.ToOperatorSummary("provider-detail:Recipient tax id 11111111111 rejected");

        Assert.Equal("E-Faturam ayrıntısı: Recipient tax id [sayı gizlendi] rejected", summary);
        Assert.DoesNotContain("11111111111", summary);
    }

    // L06-3: an answer that is no object threw out of the reader, and the refusal read as an unknown outcome.
    [Theory]
    [InlineData("""["recipientInfo.name is required"]""", null)]
    [InlineData("\"rejected\"", null)]
    [InlineData("""{"errors":["recipientInfo.name is required"],"code":"INVALID"}""", "provider:INVALID")]
    public async Task AnAnswerOfAnotherShapeIsReadWithoutAnException(string body, string? reference) =>
        Assert.Equal(reference, await TrendyolEFaturamProblemDetails.TryReadReferenceAsync(new StringContent(body), CancellationToken.None));

    [Theory]
    [InlineData("provider-detail:Contact test@example.com is invalid")]
    [InlineData("provider-detail:See https://example.invalid for details")]
    [InlineData("request-1234567890")]
    public void OperatorSummaryHidesUntrustedOrUnclassifiedReferences(string reference)
    {
        Assert.Null(TrendyolEFaturamProblemDetails.ToOperatorSummary(reference));
    }
}
