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
            InvoiceRunNoticeText.ForOne(new("TEST-1", "Hepsiburada", state), deliveryOnly, told, answered);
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

    [Fact]
    public void A_bulk_ends_with_its_counts()
    {
        InvoiceRunNoticeText.Item[] Items(params InvoiceRunState[] states) => [.. states.Select((state, index) => new InvoiceRunNoticeText.Item($"TEST-{index}", index == 1 ? "N11" : "Hepsiburada", state))];
        Assert.Equal(new("SUCCESS", "3 Fatura Kesildi", "3 fatura kesildi ve pazaryerlerine iletildi."),
            InvoiceRunNoticeText.ForMany(Items(InvoiceRunState.Delivered, InvoiceRunState.Delivered, InvoiceRunState.Delivered), false));
        Assert.Equal(new("WARNING", "Faturaların Bir Kısmı Kesildi",
                "1 fatura kesildi ve Hepsiburada'ya iletildi, 1 fatura kesildi ama iletilemedi, 1 fatura kesilmedi, 1 fatura için sonuç bilinmiyor; nedenleri Faturalar sayfasında."),
            InvoiceRunNoticeText.ForMany(Items(InvoiceRunState.Delivered, InvoiceRunState.IssuedNotDelivered, InvoiceRunState.NotIssued, InvoiceRunState.Unsettled), false));
        Assert.Equal(("WARNING", "Toplu Fatura Kesimi Tamamlanamadı"), (InvoiceRunNoticeText.ForMany(Items(InvoiceRunState.NotIssued, InvoiceRunState.NotIssued), false) is var none ? (none.Severity, none.Title) : default));
    }

    [Theory]
    [InlineData(false, 1, "Fatura Kesiliyor")]
    [InlineData(false, 4, "4 Fatura Kesiliyor")]
    [InlineData(true, 1, "Fatura İletiliyor")]
    public void The_row_is_named_by_what_runs(bool deliveryOnly, int count, string title) => Assert.Equal(title, InvoiceRunPolicy.Title(deliveryOnly, count));
}
