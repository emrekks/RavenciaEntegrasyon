using MarketplaceHub.Domain;
using Xunit;
using Problem = MarketplaceHub.Application.InvoiceProblemNoticePolicy.State;

namespace MarketplaceHub.Application.Tests;

// The invoice runs of Çalışanlar (owner, 27 Dec 2026): where an invoice stands, when it has ended and what the bell says then.
public sealed class InvoiceRunPolicyTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 27, 13, 23, 0, TimeSpan.Zero);

    private static InvoiceRunState Read(InvoiceStatus? status, Problem? problem = null, bool openJob = false, TimeSpan? after = null, TimeSpan? movedAfter = null, string? code = null) =>
        InvoiceRunPolicy.Read(status, code, problem, openJob, Start, Start + (movedAfter ?? TimeSpan.Zero), Start + (after ?? TimeSpan.FromMinutes(1)));

    [Theory]
    [InlineData(InvoiceStatus.Draft, "ISSUING")]
    [InlineData(InvoiceStatus.Ready, "ISSUING")]
    [InlineData(InvoiceStatus.Submitting, "ISSUING")]
    [InlineData(InvoiceStatus.Submitted, "AWAITING_PROVIDER")]
    [InlineData(InvoiceStatus.UnknownResult, "AWAITING_PROVIDER")]
    [InlineData(InvoiceStatus.Accepted, "DELIVERING")]
    [InlineData(InvoiceStatus.MarketplacePending, "DELIVERING")]
    public void A_running_invoice_says_its_step(InvoiceStatus status, string step)
    {
        var state = Read(status, openJob: true);
        Assert.False(InvoiceRunPolicy.HasEnded(state));
        Assert.Equal(step, InvoiceRunPolicy.StepCode(state));
    }

    [Theory]
    [InlineData(InvoiceStatus.Completed, null, null, InvoiceRunState.Delivered)]
    [InlineData(InvoiceStatus.MarketplaceFailed, Problem.DeliveryFailed, null, InvoiceRunState.IssuedNotDelivered)]
    [InlineData(InvoiceStatus.Accepted, Problem.DeliveryFailed, InvoiceMarketplaceAutoDeliveryPolicy.WritesOffCode, InvoiceRunState.IssuedNotDelivered)]
    [InlineData(InvoiceStatus.ManualReview, Problem.RetriesStopped, null, InvoiceRunState.IssuedNotDelivered)]
    [InlineData(InvoiceStatus.ManualReview, Problem.ResultUnknown, null, InvoiceRunState.ResultUnknown)]
    [InlineData(InvoiceStatus.Rejected, Problem.CreationRefused, "REMOTE_STATUS_40", InvoiceRunState.NotIssued)]
    [InlineData(InvoiceStatus.Rejected, Problem.CreationRefused, InvoiceProblemNoticePolicy.BuyerRejectedCode, InvoiceRunState.IssuedNotDelivered)]
    [InlineData(InvoiceStatus.CancelledLocal, null, null, InvoiceRunState.Withdrawn)]
    [InlineData(InvoiceStatus.Cancelled, null, null, InvoiceRunState.IssuedNotDelivered)]
    [InlineData(null, null, null, InvoiceRunState.ResultUnknown)]
    public void An_ended_invoice_is_told_as_what_is_stored(InvoiceStatus? status, Problem? problem, string? code, InvoiceRunState expected) =>
        Assert.Equal(expected, Read(status, problem, code: code));

    // A resend starts from a problem state: while its job waits the old problem is not its end.
    [Fact]
    public void An_old_problem_does_not_end_a_resend_whose_job_waits()
    {
        Assert.Equal(InvoiceRunState.Delivering, Read(InvoiceStatus.MarketplaceFailed, Problem.DeliveryFailed, openJob: true));
        Assert.Equal(InvoiceRunState.IssuedNotDelivered, Read(InvoiceStatus.MarketplaceFailed, Problem.DeliveryFailed));
    }

    [Fact]
    public void A_run_never_stays_open_for_ever()
    {
        // A delivery that is tried again for hours goes on, with or without a waiting job, until the run's limit.
        Assert.Equal(InvoiceRunState.Delivering, Read(InvoiceStatus.Accepted, after: TimeSpan.FromHours(56)));
        Assert.Equal(InvoiceRunState.IssuedUnsettled, Read(InvoiceStatus.Accepted, openJob: true, after: InvoiceRunPolicy.MaximumAge));
        // Not issued yet, every job stopped, nothing moved for two hours.
        Assert.Equal(InvoiceRunState.AwaitingProvider, Read(InvoiceStatus.Submitted, after: TimeSpan.FromHours(3), movedAfter: TimeSpan.FromHours(2)));
        Assert.Equal(InvoiceRunState.Unsettled, Read(InvoiceStatus.Submitted, after: TimeSpan.FromHours(4), movedAfter: TimeSpan.FromHours(2)));
        Assert.Equal(InvoiceRunState.AwaitingProvider, Read(InvoiceStatus.Submitted, openJob: true, after: TimeSpan.FromHours(4)));
        Assert.Equal(InvoiceRunState.Unsettled, Read(InvoiceStatus.Submitting, openJob: true, after: InvoiceRunPolicy.MaximumAge));
    }

    [Fact]
    public void One_invoice_ends_with_one_sentence()
    {
        InvoiceRunNoticeText.Notice? One(InvoiceRunState state, bool deliveryOnly = false, bool told = false, bool answered = false) =>
            InvoiceRunNoticeText.ForOne(new("TEST-1", "Hepsiburada", state, deliveryOnly), told, answered: answered);
        Assert.Equal(new("SUCCESS", "Fatura Kesildi", "Fatura kesildi ve Hepsiburada'ya iletildi."), One(InvoiceRunState.Delivered));
        Assert.Equal(new("SUCCESS", "Fatura İletildi", "Fatura Hepsiburada'ya iletildi."), One(InvoiceRunState.Delivered, deliveryOnly: true));
        // The problem notice (raised, or closed as solved) said it already, or the answer of the request he waits for named the refusal.
        Assert.Null(One(InvoiceRunState.Delivered, deliveryOnly: true, told: true));
        Assert.Null(One(InvoiceRunState.IssuedNotDelivered, told: true));
        Assert.Null(One(InvoiceRunState.NotIssued, answered: true));
        Assert.Null(One(InvoiceRunState.Withdrawn));
        Assert.Equal(("ERROR", "Fatura Kesilemedi"), (One(InvoiceRunState.NotIssued)!.Severity, One(InvoiceRunState.NotIssued)!.Title));
        Assert.Equal("Fatura Kesildi", One(InvoiceRunState.Delivered, answered: true)!.Title);
        // An unknown result is never called issued.
        foreach (var state in new[] { InvoiceRunState.ResultUnknown, InvoiceRunState.Unsettled })
            Assert.Equal(("WARNING", "Fatura Sonucu Bilinmiyor"), (One(state)!.Severity, One(state)!.Title));
        Assert.Contains("iletildiği doğrulanamadı", One(InvoiceRunState.IssuedUnsettled)!.Message, StringComparison.Ordinal);
    }

    // "Arka Plan İşi Durdu" of the same invoice was told: an end that knows no more is not a second notice, one that does is.
    [Theory]
    [InlineData(InvoiceRunState.Unsettled, false)]
    [InlineData(InvoiceRunState.ResultUnknown, false)]
    [InlineData(InvoiceRunState.IssuedUnsettled, false)]
    [InlineData(InvoiceRunState.IssuedNotDelivered, false)]
    [InlineData(InvoiceRunState.Delivered, true)]
    [InlineData(InvoiceRunState.NotIssued, true)]
    public void A_stopped_job_already_told_is_not_told_again(InvoiceRunState state, bool told) =>
        Assert.Equal(told, InvoiceRunNoticeText.ForOne(new("TEST-1", "N11", state), problemTold: false, stopTold: true) is not null);

    [Fact]
    public void An_alert_link_names_its_job()
    {
        var job = Guid.NewGuid();
        Assert.Equal(job, JobFailureAlertPolicy.JobOf(JobFailureAlertPolicy.Href(job)));
        Assert.Null(JobFailureAlertPolicy.JobOf(JobFailureAlertPolicy.SummaryHref));
        Assert.Null(JobFailureAlertPolicy.JobOf("/invoices?ara=1"));
    }

    [Fact]
    public void A_bulk_ends_with_its_counts()
    {
        InvoiceRunNoticeText.Item[] Items(params InvoiceRunState[] states) => [.. states.Select((state, index) => new InvoiceRunNoticeText.Item($"TEST-{index}", index == 1 ? "N11" : "Hepsiburada", state))];
        Assert.Equal(new("SUCCESS", "3 Fatura Kesildi", "3 fatura kesildi ve pazaryerlerine iletildi."),
            InvoiceRunNoticeText.ForMany(Items(InvoiceRunState.Delivered, InvoiceRunState.Delivered, InvoiceRunState.Delivered)));
        Assert.Equal(new("WARNING", "Faturaların Bir Kısmı Kesildi",
                "1 fatura kesildi ve Hepsiburada'ya iletildi, 1 fatura kesildi ama iletilemedi, 1 fatura kesilmedi, 1 fatura için sonuç bilinmiyor; nedenleri ayrıntısında."),
            InvoiceRunNoticeText.ForMany(Items(InvoiceRunState.Delivered, InvoiceRunState.IssuedNotDelivered, InvoiceRunState.NotIssued, InvoiceRunState.Unsettled)));
        Assert.Equal(("WARNING", "Toplu Fatura Kesimi Tamamlanamadı"), (InvoiceRunNoticeText.ForMany(Items(InvoiceRunState.NotIssued, InvoiceRunState.NotIssued)) is var none ? (none.Severity, none.Title) : default));
    }

    // Issued before the press and only delivered by it: never counted as issued (review, 27 Dec 2026).
    [Fact]
    public void A_bulk_counts_the_delivered_ones_apart_from_the_issued_ones()
    {
        static InvoiceRunNoticeText.Item Item(InvoiceRunState state, bool before = false, string platform = "Hepsiburada") => new("TEST", platform, state, before);
        Assert.Equal(new("SUCCESS", "2 Fatura Kesildi, 1 Fatura İletildi", "2 fatura kesildi ve Hepsiburada'ya iletildi, 1 önceden kesilmiş fatura N11'e iletildi."),
            InvoiceRunNoticeText.ForMany([Item(InvoiceRunState.Delivered), Item(InvoiceRunState.Delivered), Item(InvoiceRunState.Delivered, true, "N11")]));
        Assert.Equal(new("SUCCESS", "2 Fatura İletildi", "2 fatura Hepsiburada'ya iletildi."), InvoiceRunNoticeText.ForMany([Item(InvoiceRunState.Delivered, true), Item(InvoiceRunState.Delivered, true)]));
        Assert.Equal(new("WARNING", "Faturaların Bir Kısmı Tamamlandı", "1 fatura kesildi ve Hepsiburada'ya iletildi, 1 önceden kesilmiş fatura iletilemedi; nedenleri ayrıntısında."),
            InvoiceRunNoticeText.ForMany([Item(InvoiceRunState.Delivered), Item(InvoiceRunState.IssuedNotDelivered, true)]));
        Assert.Equal(new("WARNING", "Toplu Fatura İşlemi Tamamlanamadı", "1 önceden kesilmiş fatura için iletim doğrulanamadı, 1 fatura kesilmedi; nedenleri ayrıntısında."),
            InvoiceRunNoticeText.ForMany([Item(InvoiceRunState.NotIssued), Item(InvoiceRunState.IssuedUnsettled, true)]));
    }

    [Theory]
    [InlineData(1, 0, "Fatura Kesiliyor")]
    [InlineData(4, 0, "4 Fatura Kesiliyor")]
    [InlineData(1, 1, "Fatura İletiliyor")]
    [InlineData(3, 1, "3 Fatura İşleniyor")]
    public void The_row_is_named_by_what_runs(int count, int deliveryOnly, string title) => Assert.Equal(title, InvoiceRunPolicy.Title(count, deliveryOnly));

    // The opened run: a cancelled or rejected invoice had arrived, so it is never told as one that was not delivered; what is unknown stays unknown.
    [Theory]
    [InlineData(InvoiceRunState.Delivered, InvoiceStatus.Completed, null, InvoiceRunOutcomes.Delivered)]
    [InlineData(InvoiceRunState.IssuedNotDelivered, InvoiceStatus.Cancelled, null, InvoiceRunOutcomes.Cancelled)]
    [InlineData(InvoiceRunState.IssuedNotDelivered, InvoiceStatus.CancellationPending, null, InvoiceRunOutcomes.Cancelling)]
    [InlineData(InvoiceRunState.IssuedNotDelivered, InvoiceStatus.CancellationRejected, null, InvoiceRunOutcomes.CancellationRejected)]
    [InlineData(InvoiceRunState.IssuedNotDelivered, InvoiceStatus.AdjustmentRequired, null, InvoiceRunOutcomes.AdjustmentRequired)]
    [InlineData(InvoiceRunState.IssuedNotDelivered, InvoiceStatus.MarketplaceFailed, "TEST_REFUSED", InvoiceRunOutcomes.IssuedNotDelivered)]
    [InlineData(InvoiceRunState.NotIssued, InvoiceStatus.Rejected, "EFATURAM_REQUEST_REJECTED", InvoiceRunOutcomes.NotIssued)]
    [InlineData(InvoiceRunState.IssuedUnsettled, InvoiceStatus.Accepted, null, InvoiceRunOutcomes.DeliveryUnconfirmed)]
    [InlineData(InvoiceRunState.ResultUnknown, InvoiceStatus.ManualReview, null, InvoiceRunOutcomes.Unknown)]
    [InlineData(InvoiceRunState.Unsettled, null, null, InvoiceRunOutcomes.Unknown)]
    public void The_opened_run_names_what_became_of_the_invoice(InvoiceRunState state, InvoiceStatus? status, string? code, string outcome) =>
        Assert.Equal(outcome, InvoiceRunOutcomes.Of(state, status, code));

    // An invoice issued since: the first try's reason stays, its "yeniden gönderebilirsiniz" does not.
    [Theory]
    [InlineData("INVOICE_SUBMISSION_OUTCOME_UNKNOWN", "Sağlayıcıya gönderim sonucu alınamadı.")]
    [InlineData("EFATURAM_REQUEST_REJECTED", "E-Faturam isteği reddetti.")]
    [InlineData("EFATURAM_RECIPIENT_TAX_ID_INVALID", "Alıcının vergi numarası veya T.C. kimlik numarası geçersiz (kontrol hanesi tutmuyor).")]
    public void The_first_try_of_an_invoice_settled_since_says_only_why_it_stopped(string code, string told) =>
        Assert.Equal(told, InvoiceRunOutcomes.FirstTry(InvoiceProblemNoticePolicy.Reasons[code]));
}
