using System.Net;
using System.Text.Json;
using MarketplaceHub.Infrastructure.Adapters.Pazarama;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A hint speaks about a product, its price or its stock: a word that only holds a rule's letters, or a refused order or
// return request, gets none.
public sealed class PazaramaErrorAdviceContextTests
{
    [Theory]
    [InlineData("Bu siparişin iadesi daha önce sonuçlandırılmış")]
    [InlineData("Ürünün iadesine izin verilmiyor")]
    public void A_rule_inside_another_word_does_not_match(string message) => Assert.Equal(message, PazaramaErrorAdvice.WithAdvice(message));

    [Theory]
    [InlineData("Ürünün desisi geçersiz")]
    [InlineData("Desi alanı zorunludur")]
    [InlineData("Ürün iadesi için desi alanı zorunludur")]
    public void A_word_that_starts_with_the_rule_matches(string message) =>
        Assert.Equal($"{message}. Öneri: Desi değeri en az 1 olan bir tam sayı olmalı.", PazaramaErrorAdvice.WithAdvice(message));

    [Theory]
    [InlineData("product/create", true)]
    [InlineData("product/updateStock-v2", true)]
    [InlineData(PazaramaHttpClient.UpdateRefund, false)]
    [InlineData(PazaramaHttpClient.CancelDecision, false)]
    [InlineData(PazaramaHttpClient.QuestionAnswer, false)]
    public void Only_a_product_request_is_advised(string path, bool advised)
    {
        const string body = """{"success":false,"userMessage":"Açıklama alanı zorunludur"}""";
        var product = PazaramaErrorAdvice.IsProductRequest(path);
        using var document = JsonDocument.Parse(body);

        Assert.Equal(advised, PazaramaHttpClient.EnvelopeError(document.RootElement, product)!.SafeMessage.Contains("Öneri:", StringComparison.Ordinal));
        Assert.Equal(advised, PazaramaHttpClient.Error(HttpStatusCode.BadRequest, body, null, product).SafeMessage.Contains("Öneri:", StringComparison.Ordinal));
    }
}
