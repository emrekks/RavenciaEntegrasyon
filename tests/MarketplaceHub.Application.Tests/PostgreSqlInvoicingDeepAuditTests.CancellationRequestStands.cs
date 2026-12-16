using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// 16 Dec 2026: an INVOICE_CANCELLATION job cancels only while the owner's request still stands. An old job run again (İşlem Takibi's
// "Manuel Yeniden Dene", an automatic retry, an expired lease) used to cancel a fiscal invoice whatever had become of it since. The jobs here
// are leased, run and completed as the worker does it, so the attempts they leave are the real ones.
public sealed partial class PostgreSqlInvoicingDeepAuditTests
{
    private const string NotRequestedCode = "INVOICE_CANCELLATION_NOT_REQUESTED";

    private static readonly AdapterError UnreadableAnswer = new(AdapterErrorClass.ContractViolation, "EFATURAM_CONTRACT_INVALID", "E-Faturam yanıtı doğrulanmış sözleşmeyle eşleşmedi.", null, null, null);

    // The whole story: the owner asks for the cancellation, the answer cannot be read (the invoice goes to review, the job stops),
    // the owner confirms the delivery and the invoice is completed; days later the old job's "Manuel Yeniden Dene" must not cancel it.
    [PostgreSqlFact]
    public async Task AnOldCancellationJobOfAnInvoiceTheOwnerCompletedSince_CancelsNothing()
    {
        var seed = NewSeed("cancel-stands-story", InvoiceStatus.Accepted);
        seed.Provider.SettingsJson = JsonSerializer.Serialize(new { ExternalWritesEnabled = true });
        await SeedAsync(seed);
        try
        {
            Guid jobId;
            await using (var db = fixture.CreateContext())
            {
                var queued = await NewBillingService(db, OpenWrites).EnqueueCancellationAsync(seed.Tenant.Id, seed.Invoice.Id, seed.Invoice.Version, "stands-story", "stands-story", CancellationToken.None);
                Assert.True(queued.Succeeded, queued.Error?.Message);
                jobId = queued.Value;
            }
            var unreadable = new ScriptedProvider { CancelError = UnreadableAnswer };
            Assert.Equal((JobCompletionKind.ManualReview, UnreadableAnswer.Code), Outcome(await RunLikeTheWorkerAsync(seed, jobId, unreadable)));
            Assert.Equal(1, unreadable.CancelCalls);
            Assert.Equal((InvoiceStatus.ManualReview, UnreadableAnswer.Code), await InvoiceStateAsync(seed));
            await using (var db = fixture.CreateContext())
            {
                var confirmed = await NewBillingService(db, OpenWrites).ConfirmMarketplaceDeliveredAsync(seed.Tenant.Id, seed.Order.Id, "stands-story-confirm", CancellationToken.None);
                Assert.True(confirmed.Succeeded, confirmed.Error?.Message);
            }
            Assert.Equal((InvoiceStatus.Completed, null), await InvoiceStateAsync(seed));

            await AssertRetryIsRefusedAsync(seed, jobId, JobStatus.ManualReview, "Tamamlandı");

            // Queued all the same (a retry that raced the owner's confirmation, an automatic one): the job itself stops.
            await QueueAgainAsync(jobId);
            var provider = new ScriptedProvider();
            var result = await RunLikeTheWorkerAsync(seed, jobId, provider);
            Assert.Equal((JobCompletionKind.Blocked, NotRequestedCode), Outcome(result));
            Assert.Contains("Tamamlandı", result.ErrorSummary, StringComparison.Ordinal);
            Assert.Equal(0, provider.CancelCalls);
            Assert.Equal((InvoiceStatus.Completed, null), await InvoiceStateAsync(seed));
            // The one request is the first run's.
            Assert.Equal(1, await RequestTracesAsync(seed));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // Every state without a standing request, an invoice in review for another reason among them: refused before the job is queued,
    // and blocked when the job runs all the same. Nothing is sent and the invoice is not touched.
    [PostgreSqlTheory]
    [InlineData(InvoiceStatus.Submitted)]
    [InlineData(InvoiceStatus.UnknownResult)]
    [InlineData(InvoiceStatus.Accepted)]
    [InlineData(InvoiceStatus.Rejected)]
    [InlineData(InvoiceStatus.MarketplacePending)]
    [InlineData(InvoiceStatus.MarketplaceFailed)]
    [InlineData(InvoiceStatus.Completed)]
    [InlineData(InvoiceStatus.AdjustmentRequired)]
    [InlineData(InvoiceStatus.Cancelled)]
    [InlineData(InvoiceStatus.ManualReview)]
    public async Task ACancellationJobOfAnInvoiceWithoutAStandingRequest_IsRefusedAndSendsNothing(InvoiceStatus status)
    {
        var seed = NewSeed($"cancel-stands-no-{(int)status}", status);
        seed.Invoice.LastErrorCode = status == InvoiceStatus.ManualReview ? "PLATFORM_INVOICE_ALREADY_PRESENT" : null;
        var job = StoppedCancellation(seed, "stands-no");
        await SeedAsync(seed, db => db.IntegrationJobs.Add(job));
        try
        {
            await AssertRetryIsRefusedAsync(seed, job.Id, JobStatus.Dead);

            await QueueAgainAsync(job.Id);
            var provider = new ScriptedProvider();
            Assert.Equal((JobCompletionKind.Blocked, NotRequestedCode), Outcome(await RunLikeTheWorkerAsync(seed, job.Id, provider)));
            Assert.Equal(0, provider.CancelCalls);
            Assert.Equal(0, await RequestTracesAsync(seed));
            await using var verification = fixture.CreateContext();
            var invoice = await verification.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id);
            Assert.Equal((status, seed.Invoice.LastErrorCode, 1L), (invoice.Status, invoice.LastErrorCode, invoice.Version));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // A pending cancellation whose job ran out of attempts, and a refused one, are retried as before: one request per run.
    [PostgreSqlTheory]
    [InlineData(InvoiceStatus.CancellationPending)]
    [InlineData(InvoiceStatus.CancellationRejected)]
    public async Task ACancellationThatStillStands_IsRetriedAndRequestedOnce(InvoiceStatus status)
    {
        var seed = NewSeed($"cancel-stands-yes-{(int)status}", status);
        var job = StoppedCancellation(seed, "stands-yes");
        await SeedAsync(seed, db => db.IntegrationJobs.Add(job));
        try
        {
            await AssertRetriedAsync(seed, job.Id);
            var provider = new ScriptedProvider();
            Assert.True((await RunLikeTheWorkerAsync(seed, job.Id, provider)).Succeeded);
            Assert.Equal(1, provider.CancelCalls);
            Assert.Equal((InvoiceStatus.CancellationPending, null), await InvoiceStateAsync(seed));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // The review this very cancellation caused: the request still stands, its job is retried, and again after a second unreadable answer.
    [PostgreSqlFact]
    public async Task AReviewThisCancellationCaused_IsRetriedFromItsJob()
    {
        var seed = NewSeed("cancel-stands-review", InvoiceStatus.CancellationPending);
        var job = StoppedCancellation(seed, "stands-review");
        await SeedAsync(seed, db => db.IntegrationJobs.Add(job));
        try
        {
            for (var round = 0; round < 2; round++)
            {
                await AssertRetriedAsync(seed, job.Id);
                var unreadable = new ScriptedProvider { CancelError = UnreadableAnswer };
                Assert.Equal((JobCompletionKind.ManualReview, UnreadableAnswer.Code), Outcome(await RunLikeTheWorkerAsync(seed, job.Id, unreadable)));
                Assert.Equal(1, unreadable.CancelCalls);
                Assert.Equal((InvoiceStatus.ManualReview, UnreadableAnswer.Code), await InvoiceStateAsync(seed));
            }
            await AssertRetriedAsync(seed, job.Id);
            var provider = new ScriptedProvider();
            Assert.True((await RunLikeTheWorkerAsync(seed, job.Id, provider)).Succeeded);
            Assert.Equal(1, provider.CancelCalls);
            Assert.Equal((InvoiceStatus.CancellationPending, null), await InvoiceStateAsync(seed));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // A review that cannot be told to come from this cancellation is the owner's: another reason, a later change of the invoice under
    // the same code, a run whose end was never recorded (its lease ran out).
    [PostgreSqlTheory]
    [InlineData("another-reason")]
    [InlineData("changed-since")]
    [InlineData("run-not-recorded")]
    public async Task AReviewThatMayNotComeFromThisCancellation_IsNotCancelledByItsJob(string what)
    {
        var seed = NewSeed($"cancel-stands-{what}", InvoiceStatus.CancellationPending);
        var job = StoppedCancellation(seed, "stands-unsure");
        await SeedAsync(seed, db => db.IntegrationJobs.Add(job));
        try
        {
            await AssertRetriedAsync(seed, job.Id);
            Assert.Equal(JobCompletionKind.ManualReview, (await RunLikeTheWorkerAsync(seed, job.Id, new ScriptedProvider { CancelError = UnreadableAnswer })).Kind);
            await using (var db = fixture.CreateContext())
            {
                var invoices = db.Invoices.Where(item => item.Id == seed.Invoice.Id);
                Assert.Equal(1, what switch
                {
                    "another-reason" => await invoices.ExecuteUpdateAsync(set => set.SetProperty(item => item.LastErrorCode, "DELIVERY_PROOF_MISSING")),
                    "changed-since" => await invoices.ExecuteUpdateAsync(set => set.SetProperty(item => item.UpdatedAt, item => item.UpdatedAt.AddMinutes(1))),
                    _ => await db.JobAttempts.Where(item => item.JobId == job.Id).ExecuteUpdateAsync(set => set.SetProperty(item => item.ErrorCode, "LEASE_EXPIRED"))
                });
            }
            await AssertRetryIsRefusedAsync(seed, job.Id, JobStatus.ManualReview, "İnceleme Bekliyor");
            await QueueAgainAsync(job.Id);
            var provider = new ScriptedProvider();
            Assert.Equal((JobCompletionKind.Blocked, NotRequestedCode), Outcome(await RunLikeTheWorkerAsync(seed, job.Id, provider)));
            Assert.Equal(0, provider.CancelCalls);
            Assert.Equal(InvoiceStatus.ManualReview, (await InvoiceStateAsync(seed)).Status);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // Two cancellations of one invoice: the review the later one caused is retried from the later job, never from the earlier one.
    [PostgreSqlFact]
    public async Task AReviewALaterCancellationCaused_IsNotRetriedFromTheEarlierJob()
    {
        var seed = NewSeed("cancel-stands-two", InvoiceStatus.CancellationPending);
        var (earlier, later) = (StoppedCancellation(seed, "stands-earlier"), StoppedCancellation(seed, "stands-later"));
        await SeedAsync(seed, db => db.IntegrationJobs.AddRange(earlier, later));
        try
        {
            await AssertRetriedAsync(seed, earlier.Id);
            Assert.Equal(JobCompletionKind.ManualReview, (await RunLikeTheWorkerAsync(seed, earlier.Id, new ScriptedProvider { CancelError = UnreadableAnswer })).Kind);
            // Fatura İptal Et again: the invoice waits for the later request, whose answer cannot be read either.
            await using (var db = fixture.CreateContext())
                await db.Invoices.Where(item => item.Id == seed.Invoice.Id).ExecuteUpdateAsync(set => set.SetProperty(item => item.Status, InvoiceStatus.CancellationPending));
            await AssertRetriedAsync(seed, later.Id);
            Assert.Equal(JobCompletionKind.ManualReview, (await RunLikeTheWorkerAsync(seed, later.Id, new ScriptedProvider { CancelError = UnreadableAnswer })).Kind);

            await AssertRetryIsRefusedAsync(seed, earlier.Id, JobStatus.ManualReview, "İnceleme Bekliyor");
            await AssertRetriedAsync(seed, later.Id);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // The provider is still read first, whatever the invoice's state: one it reports cancelled (the unreadable answer had worked, the
    // owner cancelled in the portal) is closed in the panel, its link comes off the marketplace, and nothing is sent.
    [PostgreSqlTheory]
    [InlineData(InvoiceStatus.Completed)]
    [InlineData(InvoiceStatus.ManualReview)]
    [InlineData(InvoiceStatus.Cancelled)]
    public async Task AnInvoiceTheProviderReportsCancelled_IsClosedWithoutAStandingRequest(InvoiceStatus status)
    {
        var seed = NewSeed($"cancel-stands-there-{(int)status}", status);
        var job = StoppedCancellation(seed, "stands-there");
        var delivered = NewDeliveryState(seed, "CONFIRMED");
        await SeedAsync(seed, db =>
        {
            db.IntegrationJobs.Add(job);
            db.MarketplaceDeliveryStates.Add(delivered);
        });
        try
        {
            await QueueAgainAsync(job.Id);
            var provider = new ScriptedProvider { RemoteStatus = "CANCELLED" };
            Assert.True((await RunLikeTheWorkerAsync(seed, job.Id, provider)).Succeeded);
            Assert.Equal(0, provider.CancelCalls);
            Assert.Equal(0, await RequestTracesAsync(seed));
            Assert.Equal((InvoiceStatus.Cancelled, null), await InvoiceStateAsync(seed));
            await using var verification = fixture.CreateContext();
            Assert.Equal(InvoiceAdjustmentTracking.RevocationRequiredStatus, (await verification.MarketplaceDeliveryStates.AsNoTracking().SingleAsync(item => item.Id == delivered.Id)).Status);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // A job whose invoice cannot be found is left to its own refusal, as before.
    [PostgreSqlFact]
    public async Task ACancellationJobWithoutItsInvoice_IsRetriedAndNamesItsOwnRefusal()
    {
        var seed = NewSeed("cancel-stands-missing", InvoiceStatus.Completed);
        var job = StoppedCancellation(seed, "stands-missing");
        job.PayloadJson = JsonSerializer.Serialize(new { invoiceId = Guid.CreateVersion7() });
        await SeedAsync(seed, db => db.IntegrationJobs.Add(job));
        try
        {
            await AssertRetriedAsync(seed, job.Id);
            var provider = new ScriptedProvider();
            Assert.Equal((JobCompletionKind.Blocked, "INVOICE_NOT_CANCELLABLE"), Outcome(await RunLikeTheWorkerAsync(seed, job.Id, provider)));
            Assert.Equal(0, provider.CancelCalls);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    private static (JobCompletionKind Kind, string? Code) Outcome(JobExecutionResult result) => (result.Kind, result.ErrorCode);

    // A cancellation job that stopped earlier, in the shape InvoiceJobCommands.AddJob gives it.
    private IntegrationJob StoppedCancellation(Seed seed, string correlationId)
    {
        var job = NewDeliveryJob(seed, seed.Invoice.Id, correlationId, JobStatus.Dead, 0);
        job.Id = Guid.CreateVersion7();
        job.ConnectionId = seed.Provider.Id;
        job.JobType = InvoicingJobTypes.InvoiceCancellation;
        job.JobDedupKey = $"{InvoicingJobTypes.InvoiceCancellation}:{seed.Invoice.Id}:{correlationId}";
        job.EffectIdempotencyKey = job.JobDedupKey;
        job.CorrelationId = correlationId;
        job.LastErrorCode = "EFATURAM_SERVER_ERROR";
        job.CompletedAt = fixture.Now;
        return job.Stamped();
    }

    private async Task<JobExecutionResult> RunLikeTheWorkerAsync(Seed seed, Guid jobId, ScriptedProvider provider)
    {
        LeasedJob leased;
        await using (var db = fixture.CreateContext())
            leased = await JobLeases.For(db, fixture.TokenHasher, fixture.TimeProvider).TryLeaseAsync(JobRetryPolicy.DefaultLeaseDuration, null, null, CancellationToken.None, onlyJobId: jobId)
                ?? throw new InvalidOperationException("The cancellation job was not leased.");
        JobExecutionResult result;
        await using (var db = fixture.CreateContext())
            result = await NewProcessor(db, null, OpenWrites, provider).ProcessAsync(seed.Tenant.Id, leased.ConnectionId, leased.JobType, leased.PayloadJson, leased.CorrelationId, CancellationToken.None);
        await using (var db = fixture.CreateContext())
            Assert.True(await JobLeases.For(db, fixture.TokenHasher, fixture.TimeProvider).CompleteAsync(jobId, leased.LeaseToken, result, CancellationToken.None));
        return result;
    }

    // Queued without asking RetryAsync: as an automatic retry, or a retry that raced the invoice's change.
    private async Task QueueAgainAsync(Guid jobId)
    {
        await using var db = fixture.CreateContext();
        JobStateMachine.Retry(db, await db.IntegrationJobs.SingleAsync(job => job.Id == jobId), fixture.TimeProvider.GetUtcNow(), JobEvent.None);
        await db.SaveChangesAsync();
    }

    private async Task AssertRetriedAsync(Seed seed, Guid jobId)
    {
        await using var db = fixture.CreateContext();
        var retried = await new JobOperationsService(db, fixture.TimeProvider).RetryAsync(seed.Tenant.Id, jobId, CancellationToken.None);
        Assert.True(retried.Succeeded, retried.Error?.Message);
        Assert.Equal(JobStatus.RetryScheduled, (await db.IntegrationJobs.AsNoTracking().SingleAsync(job => job.Id == jobId)).Status);
    }

    private async Task AssertRetryIsRefusedAsync(Seed seed, Guid jobId, JobStatus stays, string? names = null)
    {
        await using (var db = fixture.CreateContext())
        {
            var refused = await new JobOperationsService(db, fixture.TimeProvider).RetryAsync(seed.Tenant.Id, jobId, CancellationToken.None);
            Assert.Equal((NotRequestedCode, 409), (refused.Error?.Code, refused.Error?.Status));
            if (names is not null) Assert.Contains(names, refused.Error!.Message, StringComparison.Ordinal);
        }
        await using var verification = fixture.CreateContext();
        var job = await verification.IntegrationJobs.AsNoTracking().SingleAsync(item => item.Id == jobId);
        Assert.Equal((stays, true), (job.Status, job.LastErrorCode is not null));
    }

    private async Task<(InvoiceStatus Status, string? Code)> InvoiceStateAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        var invoice = await db.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id);
        return (invoice.Status, invoice.LastErrorCode);
    }

    private async Task<int> RequestTracesAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        return await db.AuditLogs.CountAsync(item => item.TenantId == seed.Tenant.Id && item.Action == InvoiceRunFences.CancellationRequestSentAction);
    }
}
