using MarketplaceHub.Domain;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// G-3 (29 Oct 2026): only the provider's refusal of a cancellation is final, and a refused one can be asked for again.
public sealed class InvoiceCancellationOutcomePolicyTests
{
    [Theory]
    [InlineData(AdapterErrorClass.Authentication)]
    [InlineData(AdapterErrorClass.NotFound)]
    [InlineData(AdapterErrorClass.BusinessConflict)]
    [InlineData(AdapterErrorClass.RateLimit)]
    [InlineData(AdapterErrorClass.TransientNetwork)]
    [InlineData(AdapterErrorClass.Remote5xx)]
    public void An_answer_that_is_not_a_refusal_keeps_the_cancellation_pending(AdapterErrorClass errorClass) =>
        Assert.Equal(InvoiceStatus.CancellationPending, InvoiceCancellationOutcomePolicy.StatusAfterFailure(errorClass));

    [Fact]
    public void Only_the_providers_refusal_is_a_refused_cancellation()
    {
        Assert.Equal(InvoiceStatus.CancellationRejected, InvoiceCancellationOutcomePolicy.StatusAfterFailure(AdapterErrorClass.Validation));
        Assert.Equal(InvoiceStatus.ManualReview, InvoiceCancellationOutcomePolicy.StatusAfterFailure(AdapterErrorClass.ContractViolation));
        Assert.True(InvoiceCancellationOutcomePolicy.RetriesLater(AdapterErrorClass.Authentication));
        Assert.False(InvoiceCancellationOutcomePolicy.RetriesLater(AdapterErrorClass.Validation));
    }

    [Fact]
    public void A_refused_or_stalled_cancellation_can_be_requested_again()
    {
        Assert.True(InvoiceStateMachine.CanTransition(InvoiceStatus.CancellationRejected, InvoiceStatus.CancellationPending));
        Assert.True(InvoiceCancellationOutcomePolicy.CanRequest(InvoiceStatus.CancellationRejected, jobRunning: false));
        Assert.True(InvoiceCancellationOutcomePolicy.CanRequest(InvoiceStatus.CancellationPending, jobRunning: false));
        Assert.False(InvoiceCancellationOutcomePolicy.CanRequest(InvoiceStatus.CancellationPending, jobRunning: true));
        Assert.False(InvoiceCancellationOutcomePolicy.CanRequest(InvoiceStatus.Cancelled, jobRunning: false));
    }

    // 16 Dec 2026: an old cancellation job sends nothing once the invoice moved on from the request. Every state is named, so a new
    // one has to be decided here.
    [Fact]
    public void Only_a_standing_request_is_sent_from_its_job()
    {
        InvoiceStatus[] standing = [InvoiceStatus.CancellationPending, InvoiceStatus.CancellationRejected];
        foreach (var status in Enum.GetValues<InvoiceStatus>())
        {
            Assert.Equal(standing.Contains(status), InvoiceCancellationOutcomePolicy.RequestStands(status, reviewFromThisRequest: false));
            // The proof that a review came from the request counts for a review alone: it never revives a completed invoice's job.
            Assert.Equal(standing.Contains(status) || status == InvoiceStatus.ManualReview, InvoiceCancellationOutcomePolicy.RequestStands(status, reviewFromThisRequest: true));
        }
    }

    // What the job's failures leave the invoice in is what its own retry may start from.
    [Fact]
    public void Every_failure_of_the_request_leaves_it_standing()
    {
        foreach (var errorClass in Enum.GetValues<AdapterErrorClass>())
            Assert.True(InvoiceCancellationOutcomePolicy.RequestStands(InvoiceCancellationOutcomePolicy.StatusAfterFailure(errorClass), reviewFromThisRequest: true), errorClass.ToString());
    }

    [Theory]
    [InlineData(InvoiceStatus.Completed, "(durumu: Tamamlandı); iptal isteği gönderilmedi. İptal etmek istiyorsanız siparişin fatura menüsündeki Fatura İptal Et'i kullanın.")]
    [InlineData(InvoiceStatus.Accepted, "(durumu: Kabul Edildi); iptal isteği gönderilmedi. İptal etmek istiyorsanız siparişin fatura menüsündeki Fatura İptal Et'i kullanın.")]
    [InlineData(InvoiceStatus.Cancelled, "(durumu: İptal Edildi); iptal isteği gönderilmedi.")]
    [InlineData(InvoiceStatus.MarketplacePending, "(durumu: Pazaryerine Aktarılıyor); iptal isteği gönderilmedi.")]
    [InlineData(InvoiceStatus.ManualReview, "(durumu: İnceleme Bekliyor); iptal isteği gönderilmedi. İncelemedeki fatura yalnız siparişi iptal edildiyse veya düzeltme uyarısı açıksa, siparişin fatura menüsündeki Fatura İptal Et ile iptal edilebilir.")]
    public void The_refusal_names_the_state_and_where_to_cancel_when_that_is_possible(InvoiceStatus status, string ending) =>
        Assert.Equal($"Bu faturanın bekleyen bir iptal isteği yok {ending}", InvoiceCancellationOutcomePolicy.RequestNotStandingMessage(status));
}
