using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The e-Archive cancellation with two workers (12 Dec 2026), as TwoWorkers.cs does for the submission: an INVOICE_CANCELLATION job
// whose lease ran out while worker A still runs it is leased again by worker B. Whatever the order, E-Faturam gets one
// cancellation request. Interleavings are forced by the fake provider (it stops and waits for a signal), never by delays.
public sealed partial class PostgreSqlInvoicingDeepAuditTests
{
    // A froze in its first status read; B runs the job to the end (one request, answered "pending"). A wakes and must not send.
    [PostgreSqlFact]
    public async Task TwoWorkers_ACancellationTakenOverWhileTheFirstWorkerFroze_IsRequestedOnce()
    {
        var run = await StartCancellationAsync("mw-cancel-after");
        try
        {
            var (resultB, _) = await run.RunBAsync(gateSend: false);
            Assert.True(resultB!.Succeeded, resultB.ErrorCode);
            Assert.Equal(1, run.Calls.Cancels);

            run.WakeA.SetResult();
            var resultA = await run.RunA.WaitAsync(TwoWorkerWait);
            Assert.Equal((JobCompletionKind.Retry, "INVOICE_CANCELLATION_REMOTE_PENDING"), (resultA.Kind, resultA.ErrorCode));
            Assert.Equal(1, run.Calls.Cancels);
            await AssertOneCancellationRequestAsync(run);
        }
        finally
        {
            await DeleteTenantAsync(run.Seed.Tenant.Id);
        }
    }

    // B's request is at the provider when A wakes from its frozen status read: A must not send.
    [PostgreSqlFact]
    public async Task TwoWorkers_AFirstWorkerWakingWhileTheSecondWorkersCancellationIsInFlight_SendsNothing()
    {
        var run = await StartCancellationAsync("mw-cancel-inflight");
        try
        {
            var (_, runB) = await run.RunBAsync(gateSend: true);
            run.WakeA.SetResult();
            var resultA = await run.RunA.WaitAsync(TwoWorkerWait);
            Assert.Equal((JobCompletionKind.Retry, "INVOICE_CANCELLATION_REMOTE_PENDING"), (resultA.Kind, resultA.ErrorCode));
            Assert.Equal(1, run.Calls.Cancels);

            run.Calls.ReleaseSend.SetResult();
            Assert.True((await runB!.WaitAsync(TwoWorkerWait)).Succeeded);
            Assert.Equal(1, run.Calls.Cancels);
            await AssertOneCancellationRequestAsync(run);
        }
        finally
        {
            await DeleteTenantAsync(run.Seed.Tenant.Id);
        }
    }

    // A's request is in flight when its lease runs out and B takes the job: B reads the provider, finds A's request without an
    // outcome and waits as a pending cancellation, sending nothing.
    [PostgreSqlFact]
    public async Task TwoWorkers_ASecondWorkerTakingOverWhileTheFirstWorkersCancellationIsInFlight_SendsNothing()
    {
        var seed = NewSeed("mw-cancel-first-inflight", InvoiceStatus.CancellationPending);
        var clock = new TwoWorkerClock(DateTimeOffset.UtcNow);
        var jobId = Guid.CreateVersion7();
        await SeedAsync(seed, db => JobEnqueuer.Add(db, CancellationJob(seed, jobId, clock)));
        try
        {
            var calls = new CancelCalls();
            await TwoWorkerLeaseAsync("a", clock, jobId);
            await using var processA = TwoWorkerContext("a", fixture.TimeProvider);
            var runA = Task.Run(() => NewProcessor(processA, null, OpenWrites, new CancelProvider(calls) { GateSend = true }).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceCancellation, InvoicePayload(seed), "mw-a", CancellationToken.None));
            await calls.InFlight.Task.WaitAsync(TwoWorkerWait);

            await ReleaseToSecondWorkerAsync(clock, jobId);
            JobExecutionResult resultB;
            await using (var processB = TwoWorkerContext("b", fixture.TimeProvider))
                resultB = await NewProcessor(processB, null, OpenWrites, new CancelProvider(calls)).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceCancellation, InvoicePayload(seed), "mw-b", CancellationToken.None);
            Assert.Equal((JobCompletionKind.Retry, "INVOICE_CANCELLATION_REMOTE_PENDING"), (resultB.Kind, resultB.ErrorCode));
            Assert.Equal(1, calls.Cancels);

            calls.ReleaseSend.SetResult();
            Assert.True((await runA.WaitAsync(TwoWorkerWait)).Succeeded);
            Assert.Equal(1, calls.Cancels);
            await using var verification = fixture.CreateContext();
            Assert.Equal(InvoiceStatus.CancellationPending, (await verification.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id)).Status);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // Without a race the request goes out as before, once per run: a run after an answered refusal sends again, whether the
    // refusal kept the cancellation pending (409 conflict, retried) or refused it (400/422, CancellationRejected, requested again).
    [PostgreSqlTheory]
    [InlineData(AdapterErrorClass.BusinessConflict, 409, InvoiceStatus.CancellationPending)]
    [InlineData(AdapterErrorClass.Validation, 400, InvoiceStatus.CancellationRejected)]
    [InlineData(AdapterErrorClass.Validation, 422, InvoiceStatus.CancellationRejected)]
    public async Task ACancellationRunAfterAnAnsweredRefusal_IsRequestedAgain(AdapterErrorClass errorClass, int httpStatus, InvoiceStatus afterRefusal)
    {
        var seed = NewSeed($"mw-cancel-retry-{httpStatus}", InvoiceStatus.CancellationPending);
        await SeedAsync(seed);
        try
        {
            var calls = new CancelCalls();
            var refusing = new CancelProvider(calls) { Answer = AdapterResult<InvoiceCancellationResult>.Failure(new(errorClass, "EFATURAM_REFUSED", "Reddedildi.", httpStatus, null, null)) };
            await using (var db = fixture.CreateContext())
                Assert.False((await NewProcessor(db, null, OpenWrites, refusing).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceCancellation, InvoicePayload(seed), "mw-retry", CancellationToken.None)).Succeeded);
            await using (var db = fixture.CreateContext())
                Assert.Equal(afterRefusal, (await db.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id)).Status);
            await using (var db = fixture.CreateContext())
                Assert.True((await NewProcessor(db, null, OpenWrites, new CancelProvider(calls)).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceCancellation, InvoicePayload(seed), "mw-retry", CancellationToken.None)).Succeeded);
            Assert.Equal(2, calls.Cancels);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    private TimeProvider FixtureClock => fixture.TimeProvider;

    private async Task AssertOneCancellationRequestAsync(CancellationRun run)
    {
        await using var verification = fixture.CreateContext();
        Assert.Equal(InvoiceStatus.CancellationPending, (await verification.Invoices.AsNoTracking().SingleAsync(item => item.Id == run.Seed.Invoice.Id)).Status);
        Assert.Equal(1, await verification.AuditLogs.CountAsync(item => item.TenantId == run.Seed.Tenant.Id && item.Action == InvoicingJobProcessor.CancellationRequestSentAction));
    }

    // A leases the cancellation and freezes in its first status read; B can then take the job over (RunBAsync).
    private async Task<CancellationRun> StartCancellationAsync(string code)
    {
        var seed = NewSeed(code, InvoiceStatus.CancellationPending);
        var clock = new TwoWorkerClock(DateTimeOffset.UtcNow);
        var jobId = Guid.CreateVersion7();
        await SeedAsync(seed, db => JobEnqueuer.Add(db, CancellationJob(seed, jobId, clock)));
        var calls = new CancelCalls();
        var frozen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await TwoWorkerLeaseAsync("a", clock, jobId);
        var processA = TwoWorkerContext("a", fixture.TimeProvider);
        var runA = Task.Run(async () =>
        {
            await using (processA)
                return await NewProcessor(processA, null, OpenWrites, new CancelProvider(calls) { FrozenAtRead = frozen, WakeAtRead = wake })
                    .ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceCancellation, InvoicePayload(seed), "mw-a", CancellationToken.None);
        });
        await frozen.Task.WaitAsync(TwoWorkerWait);
        return new CancellationRun(this, seed, clock, jobId, calls, runA, wake);
    }

    private static IntegrationJobRequest CancellationJob(Seed seed, Guid jobId, TimeProvider clock) =>
        new(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceCancellation, JsonSerializer.Serialize(new { invoiceId = seed.Invoice.Id }), $"mw-cancel:{jobId:N}", "mw-cancel", clock.GetUtcNow().AddMinutes(-5)) { Id = jobId };

    private sealed record CancellationRun(PostgreSqlInvoicingDeepAuditTests Tests, Seed Seed, TwoWorkerClock Clock, Guid JobId, CancelCalls Calls, Task<JobExecutionResult> RunA, TaskCompletionSource WakeA)
    {
        // B takes the job over and runs it: to the end, or (gateSend) until its request is at the provider.
        public async Task<(JobExecutionResult? Result, Task<JobExecutionResult>? Running)> RunBAsync(bool gateSend)
        {
            await Tests.ReleaseToSecondWorkerAsync(Clock, JobId);
            var running = Task.Run(async () =>
            {
                await using var processB = TwoWorkerContext("b", Tests.FixtureClock);
                return await Tests.NewProcessor(processB, null, OpenWrites, new CancelProvider(Calls) { GateSend = gateSend })
                    .ProcessAsync(Seed.Tenant.Id, Seed.Provider.Id, InvoicingJobTypes.InvoiceCancellation, InvoicePayload(Seed), "mw-b", CancellationToken.None);
            });
            if (!gateSend) return (await running.WaitAsync(TwoWorkerWait), null);
            await Calls.InFlight.Task.WaitAsync(TwoWorkerWait);
            return (null, running);
        }
    }

    // Counts the cancellation requests of every worker; a request waits for ReleaseSend when its run gates it.
    private sealed class CancelCalls
    {
        private int cancels;
        public int Cancels => Volatile.Read(ref cancels);
        public TaskCompletionSource InFlight { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseSend { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Count() => Interlocked.Increment(ref cancels);
    }

    // The provider reads the invoice as accepted (not cancelled) and answers a cancellation "pending".
    private sealed class CancelProvider(CancelCalls calls) : IInvoiceProviderPort
    {
        public TaskCompletionSource? FrozenAtRead { get; init; }
        public TaskCompletionSource? WakeAtRead { get; init; }
        public bool GateSend { get; init; }
        public AdapterResult<InvoiceCancellationResult>? Answer { get; init; }

        public async Task<AdapterResult<InvoiceRemoteStatus>> QueryStatusAsync(AdapterContext context, ExternalInvoiceReference reference, CancellationToken cancellationToken)
        {
            if (FrozenAtRead is not null && WakeAtRead is not null)
            {
                FrozenAtRead.TrySetResult();
                await WakeAtRead.Task;
            }
            return AdapterResult<InvoiceRemoteStatus>.Success(new(reference.ExternalReference, "ACCEPTED", "ACCEPTED", null, null, true));
        }

        public async Task<AdapterResult<InvoiceCancellationResult>> CancelAsync(AdapterContext context, InvoiceCancellation command, CancellationToken cancellationToken)
        {
            calls.Count();
            if (GateSend)
            {
                calls.InFlight.TrySetResult();
                await calls.ReleaseSend.Task;
            }
            return Answer ?? AdapterResult<InvoiceCancellationResult>.Success(new(command.ExternalReference, "CANCELLATION_SUBMITTED", "PENDING", false));
        }

        public Task<AdapterResult<InvoiceSubmissionResult>> SubmitAsync(AdapterContext context, InvoiceSubmission submission, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<ConnectionIdentity>> TestConnectionAsync(AdapterContext context, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteInvoiceDocument>> GetDocumentAsync(AdapterContext context, ExternalInvoiceReference reference, string documentKind, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
