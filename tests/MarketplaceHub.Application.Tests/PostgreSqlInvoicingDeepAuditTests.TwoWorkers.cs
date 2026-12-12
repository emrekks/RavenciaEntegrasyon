using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Scale plan A5 (11 Dec 2026), the invoice half of MultiWorkerWriteSafetyPostgreSqlTests: an INVOICE_SUBMIT job whose lease ran out
// while worker A still runs it is leased again by worker B. Each worker has its own pool, contexts and JobLeaseService; the
// interleaving is forced by the fake ports (they stop and wait for a signal), never by delays. The fiscal provider must be
// called once whatever B does.
public sealed partial class PostgreSqlInvoicingDeepAuditTests
{
    private static readonly TimeSpan TwoWorkerWait = TimeSpan.FromSeconds(30);

    // A's request is at the provider (its attempt saved STARTED before the call) when B runs the job: B finds the attempt open,
    // marks the result unknown and sends nothing; A's late answer still records the provider's reference, and A's own job outcome
    // is refused (stale lease token).
    [PostgreSqlFact]
    public async Task TwoWorkers_ASubmitLeasedAgainWhileTheFirstWorkersRequestIsInFlight_IsSentOnce()
    {
        var seed = NewUnsentSeed("mw-inflight");
        var clock = new TwoWorkerClock(DateTimeOffset.UtcNow);
        var jobId = Guid.CreateVersion7();
        await SeedAsync(seed, db => JobEnqueuer.Add(db, SubmitJob(seed, jobId, clock)));
        try
        {
            var uuid = InvoiceProviderIdentityPolicy.UuidFor(seed.Invoice.Id).ToString("D");
            var provider = new GatedProvider(AdapterResult<InvoiceSubmissionResult>.Success(new(uuid, NextInvoiceNumber(), uuid, "ACCEPTED", "req-mw-inflight")));
            var leasedByA = await TwoWorkerLeaseAsync("a", clock, jobId) ?? throw new InvalidOperationException("A did not lease the submit.");
            await using var processA = TwoWorkerContext("a", fixture.TimeProvider);
            var runA = Task.Run(() => NewProcessor(processA, UnverifiedRead(), provider: provider).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceSubmit, InvoicePayload(seed), "mw-a", CancellationToken.None));
            await provider.InFlight.Task.WaitAsync(TwoWorkerWait);

            var leasedByB = await ReleaseToSecondWorkerAsync(clock, jobId);
            JobExecutionResult resultB;
            await using (var processB = TwoWorkerContext("b", fixture.TimeProvider))
                resultB = await NewProcessor(processB, UnverifiedRead(), provider: provider).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceSubmit, InvoicePayload(seed), "mw-b", CancellationToken.None);
            Assert.Equal((JobCompletionKind.ManualReview, "INVOICE_SUBMISSION_OUTCOME_UNKNOWN"), (resultB.Kind, resultB.ErrorCode));
            Assert.Equal(1, provider.SubmitCalls);

            provider.Release.SetResult();
            var resultA = await runA.WaitAsync(TwoWorkerWait);
            Assert.False(await TwoWorkerLeasesAsync("a", clock, leases => leases.CompleteAsync(jobId, leasedByA.LeaseToken, resultA, CancellationToken.None)));
            Assert.True(await TwoWorkerLeasesAsync("b", clock, leases => leases.CompleteAsync(jobId, leasedByB.LeaseToken, resultB, CancellationToken.None)));

            Assert.Equal(1, provider.SubmitCalls);
            await using var verification = fixture.CreateContext();
            var invoice = await verification.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id);
            // A's answer was kept: the invoice holds the provider's reference, nothing waits to send it again.
            Assert.Equal(uuid, invoice.ExternalReference);
            Assert.Equal(1, await verification.InvoiceSubmissionAttempts.CountAsync(item => item.InvoiceId == seed.Invoice.Id));
            Assert.Equal(JobStatus.ManualReview, (await verification.IntegrationJobs.AsNoTracking().SingleAsync(job => job.Id == jobId)).Status);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // A froze earlier, in the marketplace precheck before its attempt is saved; B runs the job to the end and issues the invoice.
    // When A wakes up it must not send the invoice a second time.
    // - earlierDay: the invoice was stamped on an earlier Istanbul day. A, reading B's attempt, stops for the owner's date review;
    //   its stale invoice save fails on the version, nothing is sent.
    // - today: the stamp EnqueueSubmitAsync leaves (IssuedAt ??= now, error code cleared), the state of every queued submit. A keeps
    //   that stamp (B14A-06), clears no error and changes nothing else on its stale invoice. Before the fence of 11 Dec 2026 its new
    //   attempt row saved without a version check and A sent the same invoice (same UUID) again (2 provider calls); now the
    //   STARTED save checks the invoice's version (InvoicingJobProcessor.Submit) and fails before the request.
    [PostgreSqlTheory]
    [InlineData("earlierDay")]
    [InlineData("today")]
    public async Task TwoWorkers_AFirstWorkerFrozenBeforeItsAttemptWasSaved_DoesNotSendTheInvoiceAgainWhenItWakes(string stamp)
    {
        var seed = NewUnsentSeed($"mw-frozen-{stamp.ToLowerInvariant()}");
        if (stamp == "today") seed.Invoice.IssuedAt = DateTimeOffset.UtcNow;
        var clock = new TwoWorkerClock(DateTimeOffset.UtcNow);
        var jobId = Guid.CreateVersion7();
        await SeedAsync(seed, db => JobEnqueuer.Add(db, SubmitJob(seed, jobId, clock)));
        try
        {
            var uuid = InvoiceProviderIdentityPolicy.UuidFor(seed.Invoice.Id).ToString("D");
            var provider = new ScriptedProvider { SubmitResult = AdapterResult<InvoiceSubmissionResult>.Success(new(uuid, NextInvoiceNumber(), uuid, "ACCEPTED", "req-mw-frozen")) };
            var frozen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var frozenRead = new RecordingMarketplace
            {
                Status = UnverifiedRead().Status,
                OnFirstQuery = async () => { frozen.TrySetResult(); await wake.Task; }
            };
            var leasedByA = await TwoWorkerLeaseAsync("a", clock, jobId) ?? throw new InvalidOperationException("A did not lease the submit.");
            await using var processA = TwoWorkerContext("a", fixture.TimeProvider);
            var runA = Task.Run(() => NewProcessor(processA, frozenRead, provider: provider).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceSubmit, InvoicePayload(seed), "mw-a", CancellationToken.None));
            await frozen.Task.WaitAsync(TwoWorkerWait);

            var leasedByB = await ReleaseToSecondWorkerAsync(clock, jobId);
            JobExecutionResult resultB;
            await using (var processB = TwoWorkerContext("b", fixture.TimeProvider))
                resultB = await NewProcessor(processB, UnverifiedRead(), provider: provider).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceSubmit, InvoicePayload(seed), "mw-b", CancellationToken.None);
            Assert.True(resultB.Succeeded, resultB.ErrorCode);
            Assert.True(await TwoWorkerLeasesAsync("b", clock, leases => leases.CompleteAsync(jobId, leasedByB.LeaseToken, resultB, CancellationToken.None)));
            Assert.Equal(1, provider.SubmitCalls);

            wake.SetResult();
            var resultA = await Record.ExceptionAsync(() => runA.WaitAsync(TwoWorkerWait));
            Assert.Equal(1, provider.SubmitCalls);
            Assert.IsType<DbUpdateConcurrencyException>(resultA);
            Assert.False(await TwoWorkerLeasesAsync("a", clock, leases => leases.CompleteAsync(jobId, leasedByA.LeaseToken, JobExecutionResult.Success(), CancellationToken.None)));

            await using var verification = fixture.CreateContext();
            var invoice = await verification.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id);
            Assert.Equal((InvoiceStatus.Submitted, uuid), (invoice.Status, invoice.ExternalReference));
            var attempts = await verification.InvoiceSubmissionAttempts.AsNoTracking().Where(item => item.InvoiceId == seed.Invoice.Id).Select(item => item.Outcome).ToListAsync();
            Assert.Equal(["SUCCEEDED"], attempts);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // The other way round: A froze in the precheck, B leased the job and froze there too; A wakes first and issues the invoice
    // (its write is the first on the invoice row, so it passes). When B wakes, its STARTED save meets the version A's save moved
    // and fails before any request: one provider call. A later run of the job finds the invoice no longer Submitting.
    [PostgreSqlFact]
    public async Task TwoWorkers_ASecondWorkerFrozenBeforeItsAttemptWasSaved_DoesNotSendTheInvoiceTheFirstIssued()
    {
        var seed = NewUnsentSeed("mw-frozen-second");
        seed.Invoice.IssuedAt = DateTimeOffset.UtcNow;
        var clock = new TwoWorkerClock(DateTimeOffset.UtcNow);
        var jobId = Guid.CreateVersion7();
        await SeedAsync(seed, db => JobEnqueuer.Add(db, SubmitJob(seed, jobId, clock)));
        try
        {
            var uuid = InvoiceProviderIdentityPolicy.UuidFor(seed.Invoice.Id).ToString("D");
            var provider = new ScriptedProvider { SubmitResult = AdapterResult<InvoiceSubmissionResult>.Success(new(uuid, NextInvoiceNumber(), uuid, "ACCEPTED", "req-mw-frozen-second")) };
            TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
            var (frozenA, wakeA, frozenB, wakeB) = (Signal(), Signal(), Signal(), Signal());
            RecordingMarketplace FrozenRead(TaskCompletionSource frozen, TaskCompletionSource wake) => new()
            {
                Status = UnverifiedRead().Status,
                OnFirstQuery = async () => { frozen.TrySetResult(); await wake.Task; }
            };

            var leasedByA = await TwoWorkerLeaseAsync("a", clock, jobId) ?? throw new InvalidOperationException("A did not lease the submit.");
            await using var processA = TwoWorkerContext("a", fixture.TimeProvider);
            var runA = Task.Run(() => NewProcessor(processA, FrozenRead(frozenA, wakeA), provider: provider).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceSubmit, InvoicePayload(seed), "mw-a", CancellationToken.None));
            await frozenA.Task.WaitAsync(TwoWorkerWait);

            _ = await ReleaseToSecondWorkerAsync(clock, jobId);
            await using var processB = TwoWorkerContext("b", fixture.TimeProvider);
            var runB = Task.Run(() => NewProcessor(processB, FrozenRead(frozenB, wakeB), provider: provider).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceSubmit, InvoicePayload(seed), "mw-b", CancellationToken.None));
            await frozenB.Task.WaitAsync(TwoWorkerWait);

            wakeA.SetResult();
            var resultA = await runA.WaitAsync(TwoWorkerWait);
            Assert.True(resultA.Succeeded, resultA.ErrorCode);
            Assert.Equal(1, provider.SubmitCalls);
            // A's lease is gone: its outcome is not the job's.
            Assert.False(await TwoWorkerLeasesAsync("a", clock, leases => leases.CompleteAsync(jobId, leasedByA.LeaseToken, resultA, CancellationToken.None)));

            wakeB.SetResult();
            var resultB = await Record.ExceptionAsync(() => runB.WaitAsync(TwoWorkerWait));
            Assert.Equal(1, provider.SubmitCalls);
            Assert.IsType<DbUpdateConcurrencyException>(resultB);

            // The job's next run (B's conflict is retried) sends nothing either and ends as done (12 Dec 2026: it used to
            // stop as a refusal, "gönderilemedi", on an invoice A had issued).
            await using (var retry = TwoWorkerContext("b", fixture.TimeProvider))
            {
                var again = await NewProcessor(retry, UnverifiedRead(), provider: provider).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceSubmit, InvoicePayload(seed), "mw-b-retry", CancellationToken.None);
                Assert.Equal((JobCompletionKind.Succeeded, InvoicingJobProcessor.AlreadySubmittedCode, "Fatura başka bir işlemle gönderilmiş; yeniden gönderilmedi."),
                    (again.Kind, again.ErrorCode, again.ErrorSummary));
            }
            Assert.Equal(1, provider.SubmitCalls);

            await using var verification = fixture.CreateContext();
            var invoice = await verification.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id);
            Assert.Equal((InvoiceStatus.Submitted, uuid), (invoice.Status, invoice.ExternalReference));
            var attempts = await verification.InvoiceSubmissionAttempts.AsNoTracking().Where(item => item.InvoiceId == seed.Invoice.Id).Select(item => item.Outcome).ToListAsync();
            Assert.Equal(["SUCCEEDED"], attempts);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // A froze in the precheck; B took the job over and its request is at the provider (B's STARTED attempt saved) when A wakes.
    // A must fail before its own request (one provider call), whatever its stale invoice would make it do:
    // - today: A keeps the stamp and would save a second STARTED attempt and send;
    // - earlierDay: A reads B's open attempt as possibly issuing and would stop the invoice for the owner's date review
    //   (ManualReview), under B's request in flight; B's accepted answer must still reach the invoice row (its reference),
    //   never "issued at the provider, no reference on the invoice".
    // Both fail on the version B's STARTED save moved (InvoicingJobProcessor.Submit's fence).
    [PostgreSqlTheory]
    [InlineData("today")]
    [InlineData("earlierDay")]
    public async Task TwoWorkers_AFirstWorkerWakingWhileTheSecondWorkersRequestIsInFlight_SendsNothingAndLeavesTheInvoiceToIt(string stamp)
    {
        var seed = NewUnsentSeed($"mw-wake-inflight-{stamp.ToLowerInvariant()}");
        if (stamp == "today") seed.Invoice.IssuedAt = DateTimeOffset.UtcNow;
        var clock = new TwoWorkerClock(DateTimeOffset.UtcNow);
        var jobId = Guid.CreateVersion7();
        await SeedAsync(seed, db => JobEnqueuer.Add(db, SubmitJob(seed, jobId, clock)));
        try
        {
            var uuid = InvoiceProviderIdentityPolicy.UuidFor(seed.Invoice.Id).ToString("D");
            var provider = new GatedProvider(AdapterResult<InvoiceSubmissionResult>.Success(new(uuid, NextInvoiceNumber(), uuid, "ACCEPTED", "req-mw-wake-inflight")));
            var frozen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var frozenRead = new RecordingMarketplace
            {
                Status = UnverifiedRead().Status,
                OnFirstQuery = async () => { frozen.TrySetResult(); await wake.Task; }
            };
            var leasedByA = await TwoWorkerLeaseAsync("a", clock, jobId) ?? throw new InvalidOperationException("A did not lease the submit.");
            await using var processA = TwoWorkerContext("a", fixture.TimeProvider);
            var runA = Task.Run(() => NewProcessor(processA, frozenRead, provider: provider).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceSubmit, InvoicePayload(seed), "mw-a", CancellationToken.None));
            await frozen.Task.WaitAsync(TwoWorkerWait);

            var leasedByB = await ReleaseToSecondWorkerAsync(clock, jobId);
            await using var processB = TwoWorkerContext("b", fixture.TimeProvider);
            var runB = Task.Run(() => NewProcessor(processB, UnverifiedRead(), provider: provider).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceSubmit, InvoicePayload(seed), "mw-b", CancellationToken.None));
            await provider.InFlight.Task.WaitAsync(TwoWorkerWait);

            wake.SetResult();
            var failureA = await Record.ExceptionAsync(() => runA.WaitAsync(TwoWorkerWait));
            Assert.Equal(1, provider.SubmitCalls);
            Assert.IsType<DbUpdateConcurrencyException>(failureA);
            await using (var meanwhile = fixture.CreateContext())
                Assert.Equal(InvoiceStatus.Submitting, (await meanwhile.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id)).Status);

            provider.Release.SetResult();
            var resultB = await runB.WaitAsync(TwoWorkerWait);
            Assert.True(resultB.Succeeded, resultB.ErrorCode);
            Assert.True(await TwoWorkerLeasesAsync("b", clock, leases => leases.CompleteAsync(jobId, leasedByB.LeaseToken, resultB, CancellationToken.None)));
            Assert.False(await TwoWorkerLeasesAsync("a", clock, leases => leases.CompleteAsync(jobId, leasedByA.LeaseToken, JobExecutionResult.Success(), CancellationToken.None)));
            Assert.Equal(1, provider.SubmitCalls);

            await using var verification = fixture.CreateContext();
            var invoice = await verification.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id);
            Assert.Equal((InvoiceStatus.Submitted, uuid, (string?)null), (invoice.Status, invoice.ExternalReference, invoice.LastErrorCode));
            var attempts = await verification.InvoiceSubmissionAttempts.AsNoTracking().Where(item => item.InvoiceId == seed.Invoice.Id).Select(item => item.Outcome).ToListAsync();
            Assert.Equal(["SUCCEEDED"], attempts);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    private static IntegrationJobRequest SubmitJob(Seed seed, Guid jobId, TimeProvider clock) =>
        new(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceSubmit, InvoicePayload(seed), $"mw-submit:{jobId:N}", "mw-submit", clock.GetUtcNow().AddMinutes(-5)) { Id = jobId };

    // A's lease runs out, B's reaper requeues the job and, once its retry time has come, B leases it.
    private async Task<LeasedJob> ReleaseToSecondWorkerAsync(TwoWorkerClock clock, Guid jobId)
    {
        clock.Advance(JobRetryPolicy.DefaultLeaseDuration + TimeSpan.FromSeconds(1));
        Assert.True(await TwoWorkerLeasesAsync("b", clock, leases => leases.ReapExpiredAsync(CancellationToken.None)) >= 1);
        clock.Advance(TimeSpan.FromDays(1));
        return await TwoWorkerLeaseAsync("b", clock, jobId) ?? throw new InvalidOperationException("B did not lease the released submit.");
    }

    private Task<LeasedJob?> TwoWorkerLeaseAsync(string process, TwoWorkerClock clock, Guid jobId) =>
        TwoWorkerLeasesAsync(process, clock, leases => leases.TryLeaseAsync(JobRetryPolicy.DefaultLeaseDuration, null, null, CancellationToken.None, onlyJobId: jobId));

    private async Task<T> TwoWorkerLeasesAsync<T>(string process, TwoWorkerClock clock, Func<JobLeaseService, Task<T>> action)
    {
        await using var db = TwoWorkerContext(process, clock);
        return await action(JobLeases.For(db, fixture.TokenHasher, clock));
    }

    // One worker process: its own pool (Npgsql pools by connection string) and context.
    private static AppDbContext TwoWorkerContext(string process, TimeProvider clock) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION"))
        { ApplicationName = $"mw-invoice-worker-{process}" }.ConnectionString).Options, clock);

    // Signals when the request reaches it and answers only when released.
    private sealed class GatedProvider(AdapterResult<InvoiceSubmissionResult> answer) : IInvoiceProviderPort
    {
        private int submitCalls;
        public int SubmitCalls => Volatile.Read(ref submitCalls);
        public TaskCompletionSource InFlight { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<AdapterResult<InvoiceSubmissionResult>> SubmitAsync(AdapterContext context, InvoiceSubmission submission, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref submitCalls);
            InFlight.TrySetResult();
            await Release.Task;
            return answer;
        }

        public Task<AdapterResult<InvoiceRemoteStatus>> QueryStatusAsync(AdapterContext context, ExternalInvoiceReference reference, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<ConnectionIdentity>> TestConnectionAsync(AdapterContext context, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteInvoiceDocument>> GetDocumentAsync(AdapterContext context, ExternalInvoiceReference reference, string documentKind, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<InvoiceCancellationResult>> CancelAsync(AdapterContext context, InvoiceCancellation command, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class TwoWorkerClock(DateTimeOffset start) : TimeProvider
    {
        private long ticks = start.UtcTicks;
        public void Advance(TimeSpan delta) => Interlocked.Add(ref ticks, delta.Ticks);
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);
    }
}
