using System.Text.RegularExpressions;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Adapter texts promise "yeniden denenecek", which is true of a job only. Someone who waits for the answer of an inline call is told
// what is true there.
public sealed class InlineAdapterMessagesTests
{
    [Theory]
    [InlineData("Trendyol istek kotası dolu olduğu için istek gönderilmedi; yeniden denenecek.", "Trendyol istek kotası dolu olduğu için istek gönderilmedi. Şimdi tamamlanamadı; birazdan yeniden deneyin.")]
    [InlineData("N11 istek sınırına ulaşıldı; işlem biraz sonra yeniden denenecek.", "N11 istek sınırına ulaşıldı. Şimdi tamamlanamadı; birazdan yeniden deneyin.")]
    [InlineData("Pazarama oturum servisi boş yanıt verdi (token yok); geçici bir Pazarama arızası sayılır, işlem yeniden denenecek.", "Pazarama oturum servisi boş yanıt verdi (token yok); geçici bir Pazarama arızası sayılır. Şimdi tamamlanamadı; birazdan yeniden deneyin.")]
    [InlineData("N11 isteği gönderilmedi: bu servis kısa süre durduruldu. Süre dolunca yeniden denenecek.", "N11 isteği gönderilmedi: bu servis kısa süre durduruldu. Şimdi tamamlanamadı; süre dolunca yeniden deneyin.")]
    [InlineData("PttAVM aynı isteği beş dakika dolmadan yeniden almıyor; istek işlenmedi ve 6 dakika sonra yeniden denenecek.", "PttAVM aynı isteği beş dakika dolmadan yeniden almıyor; istek işlenmedi. Şimdi tamamlanamadı; 6 dakika sonra yeniden deneyin.")]
    [InlineData("Geçidi isteği engelledi. Geçici olabilir; 15 dakika sonra yeniden denenir. Sürerse destekten isteyin.", "Geçidi isteği engelledi. Geçici olabilir. Şimdi tamamlanamadı; 15 dakika sonra yeniden deneyin. Sürerse destekten isteyin.")]
    // No promise, or one about the panel's own reads: true as it is.
    [InlineData("Trendyol paketi reddetti: adet hatalı.", "Trendyol paketi reddetti: adet hatalı.")]
    [InlineData("Erişimi Pazarama destek açar. Okumalar 15 dakika sonra yeniden denenir.", "Erişimi Pazarama destek açar. Okumalar 15 dakika sonra yeniden denenir.")]
    public void ThePromiseOfAnotherTry_BecomesWhatTheCallerCanDo(string message, string expected) =>
        Assert.Equal(expected, Error(message).InlineMessage());

    [Fact]
    public void ALongWaitTheMarketplaceAskedFor_IsSaid_AndAWriteOfUnknownOutcomeIsNotSentAgainBlindly()
    {
        const string message = "Shopify kendi tarafında bir hata bildirdi; istek yeniden denenecek.";
        Assert.EndsWith("Şimdi tamamlanamadı; 5 dakika sonra yeniden deneyin.", (Error(message) with { RetryAfter = TimeSpan.FromSeconds(270) }).InlineMessage(), StringComparison.Ordinal);
        Assert.EndsWith("Şimdi tamamlanamadı; birazdan yeniden deneyin.", (Error(message) with { RetryAfter = TimeSpan.FromSeconds(30) }).InlineMessage(), StringComparison.Ordinal);
        Assert.Equal($"Shopify kendi tarafında bir hata bildirdi. {InlineAdapterMessages.OutcomeUnknown}", Error(message).InlineMessage(outcomeUnknown: true));
        Assert.Equal("Shopify kendi tarafında bir hata bildirdi.", Error(message).WithoutRetryPromise());
    }

    // The connection window says itself "save again": the answer's own "try again" is not said a second time.
    [Fact]
    public void ACredentialCheckThatCouldNotFinish_AsksToTryAgainOnce()
    {
        var reason = Error("Trendyol istek kotası dolu olduğu için istek gönderilmedi; yeniden denenecek.").InlineMessage();
        var message = ConnectionCredentialSave.Message("TRENDYOL", refused: false, saved: false, reason);
        Assert.EndsWith("Biraz sonra yeniden kaydedin. Pazaryerinin yanıtı: Trendyol istek kotası dolu olduğu için istek gönderilmedi.", message, StringComparison.Ordinal);
        Assert.DoesNotContain("yeniden deneyin", message, StringComparison.Ordinal);
        // Saved but unverified: the answer's advice is the only one, so it stays.
        Assert.Contains("yeniden deneyin", ConnectionCredentialSave.Message("TRENDYOL", refused: false, saved: true, reason), StringComparison.Ordinal);
    }

    // Every such text the adapters hold is one the translation knows: a new wording fails here.
    [Fact]
    public void EveryRetryPromiseInTheAdapters_IsTranslated()
    {
        var root = Path.Combine(TestRepository.Root(), "src", "MarketplaceHub.Infrastructure", "Adapters");
        var texts = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .SelectMany(File.ReadAllLines).SelectMany(line => Regex.Matches(line, "\"([^\"]*yeniden denen[^\"]*)\"").Select(match => match.Groups[1].Value))
            // The publish step's own sentence, written for its job only.
            .Where(text => !text.Contains("yayın adımı", StringComparison.Ordinal)).ToList();
        Assert.True(texts.Count > 20);
        Assert.All(texts, text => Assert.True(!Error(text).InlineMessage().Contains("yeniden denen", StringComparison.Ordinal) || text.Contains("kumalar 15 dakika sonra", StringComparison.Ordinal), text));
    }

    // The services that answer a request take the inline text. The numbers are the lines that stay raw on purpose: notes the panel's
    // hourly pass really retries, a question read that only a job runs, a marketplace's own webhook call.
    [Theory]
    [InlineData("Infrastructure/Persistence/InstantNotificationService.cs", 6)]
    [InlineData("Infrastructure/Persistence/InvoiceLinkRevocationService.cs", 0)]
    [InlineData("Infrastructure/Persistence/MarketplaceQuestionService.cs", 2)]
    [InlineData("Infrastructure/Persistence/MarketplaceWebhookService.cs", 2)]
    [InlineData("Infrastructure/Persistence/OrderQueryService.OrderDetail.cs", 0)]
    [InlineData("Infrastructure/Persistence/QuestionReportSender.cs", 0)]
    [InlineData("Infrastructure/Persistence/ReturnAuditReader.cs", 0)]
    [InlineData("Infrastructure/Persistence/ReturnDecisionService.Decisions.cs", 0)]
    [InlineData("Infrastructure/Persistence/ReturnQueryService.ReturnDetail.cs", 0)]
    [InlineData("Infrastructure/Persistence/ShipmentService.ShipmentActions.cs", 0)]
    [InlineData("Infrastructure/Persistence/ShipmentService.Shipments.cs", 0)]
    [InlineData("Api/Marketplace/MarketplaceErrorStatus.cs", 0)]
    public void InlineCallers_NeverPassTheQueuesTextOn(string file, int raw) =>
        Assert.Equal(raw, File.ReadAllLines(Path.Combine(TestRepository.Root(), "src", $"MarketplaceHub.{file}")).Count(line => line.Contains(".SafeMessage", StringComparison.Ordinal)));

    private static AdapterError Error(string message) => new(AdapterErrorClass.TransientNetwork, "X", message, null, null, null);
}
