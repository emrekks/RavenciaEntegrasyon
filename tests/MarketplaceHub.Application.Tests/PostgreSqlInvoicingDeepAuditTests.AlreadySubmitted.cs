using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// 12 Dec 2026: a submission job whose invoice is no longer Submitting ends as done only when another run of it issued the
// invoice (an issued state, the provider's reference, a submission attempt the provider accepted); every other case stays the
// refusal it was, in plain Turkish. Nothing is sent either way.
public sealed partial class PostgreSqlInvoicingDeepAuditTests
{
    [PostgreSqlTheory]
    [InlineData(InvoiceStatus.Submitted, "SUCCEEDED", true)]
    [InlineData(InvoiceStatus.Accepted, "SUCCEEDED", true)]
    [InlineData(InvoiceStatus.MarketplacePending, "SUCCEEDED", true)]
    [InlineData(InvoiceStatus.MarketplaceFailed, "SUCCEEDED", true)]
    [InlineData(InvoiceStatus.Completed, "SUCCEEDED", true)]
    // No accepted attempt: not proven issued.
    [InlineData(InvoiceStatus.Submitted, null, false)]
    [InlineData(InvoiceStatus.Accepted, "UNKNOWN", false)]
    // Unknown stays unknown; review, refusal, cancellation and adjustment stay with their own handling.
    [InlineData(InvoiceStatus.UnknownResult, "SUCCEEDED", false)]
    [InlineData(InvoiceStatus.ManualReview, "SUCCEEDED", false)]
    [InlineData(InvoiceStatus.Rejected, "SUCCEEDED", false)]
    [InlineData(InvoiceStatus.Cancelled, "SUCCEEDED", false)]
    [InlineData(InvoiceStatus.CancellationPending, "SUCCEEDED", false)]
    [InlineData(InvoiceStatus.AdjustmentRequired, "SUCCEEDED", false)]
    public async Task ASubmissionJobOfAnInvoiceNoLongerSubmitting_EndsAsDoneOnlyWhenAnotherRunIssuedIt(InvoiceStatus status, string? attemptOutcome, bool done)
    {
        var seed = NewSeed($"already-{status.ToString().ToLowerInvariant()}-{attemptOutcome ?? "none"}", status);
        await SeedAsync(seed, db =>
        {
            if (attemptOutcome is not null)
                db.InvoiceSubmissionAttempts.Add(new InvoiceSubmissionAttempt
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = seed.Tenant.Id,
                    InvoiceId = seed.Invoice.Id,
                    AttemptNumber = 1,
                    RequestHash = "already-submitted",
                    Outcome = attemptOutcome,
                    ExternalReference = seed.Invoice.ExternalReference,
                    StartedAt = fixture.Now.AddDays(-1),
                    CompletedAt = fixture.Now.AddDays(-1)
                });
        });
        try
        {
            var provider = new ScriptedProvider();
            await using var db = fixture.CreateContext();
            var result = await NewProcessor(db, UnverifiedRead(), provider: provider).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceSubmit, InvoicePayload(seed), "already", CancellationToken.None);
            Assert.Equal(0, provider.SubmitCalls);
            if (done)
                Assert.Equal((JobCompletionKind.Succeeded, InvoicingJobProcessor.AlreadySubmittedCode, "Fatura başka bir işlemle gönderilmiş; yeniden gönderilmedi."),
                    (result.Kind, result.ErrorCode, result.ErrorSummary));
            else
            {
                Assert.Equal((JobCompletionKind.Blocked, "INVOICE_SUBMIT_STATE_MISMATCH"), (result.Kind, result.ErrorCode));
                Assert.Equal("Fatura gönderilmedi: fatura artık gönderilmeyi bekleyen durumda değil. Faturanın durumunu Faturalar sayfasından kontrol edin.", result.ErrorSummary);
                Assert.DoesNotContain(status.ToString(), result.ErrorSummary!, StringComparison.Ordinal);
            }
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }
}

public sealed class InvoiceAlreadySubmittedStateTests
{
    // The whole state list, so a new state is decided on purpose.
    [Fact]
    public void OnlyTheStatesOfAnInvoiceTheProviderIssuedCountAsIssuedByAnotherRun() =>
        Assert.Equal(
            [InvoiceStatus.Submitted, InvoiceStatus.Accepted, InvoiceStatus.MarketplacePending, InvoiceStatus.MarketplaceFailed, InvoiceStatus.Completed],
            Enum.GetValues<InvoiceStatus>().Where(InvoicingJobProcessor.IsIssuedState).ToArray());
}
