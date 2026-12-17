using System.Data.Common;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// 16 Dec 2026 (independent review): after the provider issued the invoice, the two lookups that queue its status read (is the key taken,
// which lane) came before the save of its reference, and their failure left the job. Now the read is queued without them: the reference,
// the number and the read are stored in one save, the provider is called once, and nothing waits for someone to ask for the status.
public sealed partial class PostgreSqlInvoicingDeepAuditTests
{
    private const int Always = int.MaxValue;

    // The worker, on the job's last attempt: with the failure it died with its attempt open, and nothing read the invoice any more.
    [PostgreSqlTheory]
    [InlineData("key", 1)]
    [InlineData("key", Always)]
    [InlineData("lane", 1)]
    [InlineData("lane", Always)]
    public async Task AnIssuedInvoiceWhoseStatusReadCannotBeLookedUp_IsStoredWithThatRead_OnTheLastAttemptToo(string lookup, int times)
    {
        var (seed, jobId) = await SeedSubmitAsync($"fault-worker-{lookup}-{(times == 1 ? "once" : "always")}", usedAttempts: JobRetryPolicy.DefaultMaxAttempts - 1);
        try
        {
            var (uuid, number) = (InvoiceProviderIdentityPolicy.UuidFor(seed.Invoice.Id).ToString("D"), NextInvoiceNumber());
            var provider = IssuingProvider(uuid, number);
            var fault = new FaultAfterSubmit(provider, lookup, times);
            await WorkerRunAsync(seed, jobId, provider, fault);

            Assert.True(fault.Faults > 0);
            Assert.Equal(1, provider.SubmitCalls);
            await AssertStoredAsync(seed, jobId, JobStatus.Succeeded, InvoiceStatus.Submitted, uuid, number, "SUCCEEDED", "after-submit");
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // "Fatura Kes": the request runs the job itself, over one context with the lease service. It answered BAŞARISIZ (INVALID_JOB_STATE).
    [PostgreSqlTheory]
    [InlineData("key", 1)]
    [InlineData("key", Always)]
    [InlineData("lane", 1)]
    [InlineData("lane", Always)]
    public async Task AnInvoiceIssuedInTheRequestWhoseStatusReadCannotBeLookedUp_IsNotAFailure(string lookup, int times)
    {
        var (seed, jobId) = await SeedSubmitAsync($"fault-inline-{lookup}-{(times == 1 ? "once" : "always")}");
        try
        {
            var (uuid, number) = (InvoiceProviderIdentityPolicy.UuidFor(seed.Invoice.Id).ToString("D"), NextInvoiceNumber());
            var provider = IssuingProvider(uuid, number);
            var fault = new FaultAfterSubmit(provider, lookup, times);
            var outcome = await InlineRunAsync(seed, jobId, provider, fault);

            Assert.True(fault.Faults > 0);
            Assert.Equal(1, provider.SubmitCalls);
            Assert.Equal((InvoiceInlineRunner.SubmittedStatus, (string?)null), (outcome.Status, outcome.ErrorCode));
            Assert.Contains(number, outcome.Message, StringComparison.Ordinal);
            await AssertStoredAsync(seed, jobId, JobStatus.Succeeded, InvoiceStatus.Submitted, uuid, number, "SUCCEEDED", "after-submit");
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // The database is away from the answer until the job is closed (all five tries of the save, some fifteen seconds): the request says
    // that the outcome is being checked, stores nothing half (an invoice Submitted without its status read would wait for someone to ask), and the worker's
    // next run settles the open attempt by a read of its UUID. Nothing is sent a second time.
    [PostgreSqlFact]
    public async Task ADatabaseAwayAfterTheRequestIssuedTheInvoice_IsTriedAgainByTheWorker_AndNeverSentAgain()
    {
        var (seed, jobId) = await SeedSubmitAsync("fault-inline-outage");
        try
        {
            var uuid = InvoiceProviderIdentityPolicy.UuidFor(seed.Invoice.Id).ToString("D");
            var provider = IssuingProvider(uuid, NextInvoiceNumber());
            var outcome = await InlineRunAsync(seed, jobId, provider, new FaultAfterSubmit(provider, "outage", Always));

            Assert.Equal(1, provider.SubmitCalls);
            AssertBeingChecked(outcome);
            await AssertStoredAsync(seed, jobId, JobStatus.RetryScheduled, InvoiceStatus.Submitting, null, null, "STARTED");

            await WorkerRunAsync(seed, jobId, provider, null);
            Assert.Equal(1, provider.SubmitCalls);
            await AssertStoredAsync(seed, jobId, JobStatus.ManualReview, InvoiceStatus.UnknownResult, null, null, "UNKNOWN", "after-uncertain:1");
            await SettledByItsReadAsync(seed, uuid);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // The same fault before the request: nothing was sent, so the worker's next run sends the invoice, once. It used to stop the job as a
    // wrong state (BAŞARISIZ) until someone tried it again.
    [PostgreSqlFact]
    public async Task ADatabaseFaultBeforeTheRequest_IsTriedAgainByTheWorker_AndTheInvoiceIsSentOnce()
    {
        var (seed, jobId) = await SeedSubmitAsync("fault-inline-before");
        try
        {
            var (uuid, number) = (InvoiceProviderIdentityPolicy.UuidFor(seed.Invoice.Id).ToString("D"), NextInvoiceNumber());
            var provider = IssuingProvider(uuid, number);
            var outcome = await InlineRunAsync(seed, jobId, provider, new FaultAfterSubmit(provider, "before", 1));

            Assert.Equal((0, "IN_PROGRESS"), (provider.SubmitCalls, outcome.Status));
            await using (var db = fixture.CreateContext())
            {
                Assert.Equal(JobStatus.RetryScheduled, (await db.IntegrationJobs.AsNoTracking().SingleAsync(job => job.Id == jobId)).Status);
                Assert.Equal(0, await db.InvoiceSubmissionAttempts.CountAsync(item => item.InvoiceId == seed.Invoice.Id));
            }
            await WorkerRunAsync(seed, jobId, provider, null);
            Assert.Equal(1, provider.SubmitCalls);
            await AssertStoredAsync(seed, jobId, JobStatus.Succeeded, InvoiceStatus.Submitted, uuid, number, "SUCCEEDED", "after-submit");
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // An answer that leaves the result open but names the invoice: what it named is kept with the read that settles it.
    [PostgreSqlTheory]
    [InlineData("key", 1)]
    [InlineData("key", Always)]
    [InlineData("lane", 1)]
    [InlineData("lane", Always)]
    public async Task AnOpenAnswerThatNamesTheInvoice_KeepsWhatItNamedWithItsRead_WhenTheReadCannotBeLookedUp(string lookup, int times)
    {
        var (seed, jobId) = await SeedSubmitAsync($"fault-named-{lookup}-{(times == 1 ? "once" : "always")}");
        try
        {
            var (reference, number) = ($"providers-own-{seed.Invoice.Id:N}", NextInvoiceNumber());
            var provider = new ScriptedProvider { SubmitResult = new(false, new(reference, number, null, "UNKNOWN", null), new(AdapterErrorClass.Remote5xx, "EFATURAM_TEST_OPEN", "open", 500, null, null), null) };
            var fault = new FaultAfterSubmit(provider, lookup, times);
            await WorkerRunAsync(seed, jobId, provider, fault);

            Assert.True(fault.Faults > 0);
            Assert.Equal(1, provider.SubmitCalls);
            await AssertStoredAsync(seed, jobId, JobStatus.ManualReview, InvoiceStatus.UnknownResult, reference, number, "UNKNOWN", "after-submit");
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // A lost answer names nothing: its UUID can only be read by this job (the panel asks for a status by the provider's reference), so
    // the read is queued with the uncertainty too. It was dropped when the lookups failed.
    [PostgreSqlTheory]
    [InlineData("key")]
    [InlineData("lane")]
    public async Task ALostAnswer_IsStillReadByItsUuid_WhenTheReadCannotBeLookedUp(string lookup)
    {
        var (seed, jobId) = await SeedSubmitAsync($"fault-lost-{lookup}");
        try
        {
            var provider = new ScriptedProvider();
            var fault = new FaultAfterSubmit(provider, lookup, Always);
            await WorkerRunAsync(seed, jobId, provider, fault);

            Assert.True(fault.Faults > 0);
            Assert.Equal(1, provider.SubmitCalls);
            await AssertStoredAsync(seed, jobId, JobStatus.ManualReview, InvoiceStatus.UnknownResult, null, null, "UNKNOWN", "after-uncertain:1");
            await SettledByItsReadAsync(seed, InvoiceProviderIdentityPolicy.UuidFor(seed.Invoice.Id).ToString("D"));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // While A's lookup fails another worker runs the same job: it finds the attempt open, marks the result unknown and sends nothing. A
    // still stores what the provider answered over that, with the status read of its own key.
    [PostgreSqlTheory]
    [InlineData("key")]
    [InlineData("lane")]
    public async Task TwoWorkers_ASecondRunWhileTheIssuedInvoicesReadCannotBeLookedUp_SendsNothingAndLosesNothing(string lookup)
    {
        var (seed, jobId) = await SeedSubmitAsync($"fault-two-{lookup}");
        try
        {
            var (uuid, number) = (InvoiceProviderIdentityPolicy.UuidFor(seed.Invoice.Id).ToString("D"), NextInvoiceNumber());
            var provider = IssuingProvider(uuid, number);
            JobExecutionResult? second = null;
            var fault = new FaultAfterSubmit(provider, lookup, 1)
            {
                WhileFailing = async () =>
                {
                    await using var other = fixture.CreateContext();
                    second = await NewProcessor(other, UnverifiedRead(), provider: provider).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceSubmit, InvoicePayload(seed), "fault-second", CancellationToken.None);
                }
            };
            await WorkerRunAsync(seed, jobId, provider, fault);

            Assert.Equal("INVOICE_SUBMISSION_OUTCOME_UNKNOWN", second?.ErrorCode);
            Assert.Equal(1, provider.SubmitCalls);
            await AssertStoredAsync(seed, jobId, JobStatus.Succeeded, InvoiceStatus.Submitted, uuid, number, "SUCCEEDED", "after-submit", "after-uncertain:1");

            // Any later run finds the invoice issued.
            await using var later = fixture.CreateContext();
            var again = await NewProcessor(later, UnverifiedRead(), provider: provider).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceSubmit, InvoicePayload(seed), "fault-later", CancellationToken.None);
            Assert.Equal((JobCompletionKind.Succeeded, InvoiceRunFences.AlreadySubmittedCode), (again.Kind, again.ErrorCode));
            Assert.Equal(1, provider.SubmitCalls);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // What is left when the job's last run dies with its request on its way (the process was killed): no scan collects the open attempt,
    // the owner is told by the bell, and "Yeniden Dene" on the job is safe: it settles the attempt by a read and sends nothing.
    [PostgreSqlFact]
    public async Task AJobThatDiedOnItsLastAttemptWithTheRequestOnItsWay_RingsTheBell_AndItsRetryReadsInsteadOfSending()
    {
        var (seed, jobId) = await SeedSubmitAsync("fault-dead-open", usedAttempts: JobRetryPolicy.DefaultMaxAttempts - 1, extra: (db, unsent) => db.InvoiceSubmissionAttempts.Add(new InvoiceSubmissionAttempt
        {
            Id = Guid.CreateVersion7(),
            TenantId = unsent.Tenant.Id,
            InvoiceId = unsent.Invoice.Id,
            AttemptNumber = 1,
            RequestHash = "fault-dead-open",
            Outcome = "STARTED",
            ExternalReference = InvoiceProviderIdentityPolicy.UuidFor(unsent.Invoice.Id).ToString("D"),
            StartedAt = fixture.Now.AddMinutes(-5)
        }));
        try
        {
            var provider = IssuingProvider("never-sent", "never-sent");
            await LeaseSubmitAsync(jobId);
            var afterLease = new TwoWorkerClock(DateTimeOffset.UtcNow + JobRetryPolicy.DefaultLeaseDuration + TimeSpan.FromSeconds(5));
            Assert.True(await TwoWorkerLeasesAsync("b", afterLease, leases => leases.ReapExpiredAsync(CancellationToken.None)) >= 1);
            await AssertStoredAsync(seed, jobId, JobStatus.Dead, InvoiceStatus.Submitting, null, null, "STARTED");

            await using (var bell = fixture.CreateContext())
            {
                await JobFailureAlerts.RaiseAsync(bell, afterLease.GetUtcNow().AddSeconds(1), TimeSpan.FromHours(1), CancellationToken.None);
                Assert.Contains(await bell.PanelNotifications.AsNoTracking().Where(item => item.TenantId == seed.Tenant.Id).Select(item => item.Href).ToListAsync(),
                    href => href is not null && href.Contains(jobId.ToString(), StringComparison.OrdinalIgnoreCase));
            }
            await using (var retry = fixture.CreateContext())
                Assert.True((await new JobOperationsService(retry, fixture.TimeProvider).RetryAsync(seed.Tenant.Id, jobId, CancellationToken.None)).Succeeded);

            await WorkerRunAsync(seed, jobId, provider, null);
            Assert.Equal(0, provider.SubmitCalls);
            await AssertStoredAsync(seed, jobId, JobStatus.ManualReview, InvoiceStatus.UnknownResult, null, null, "UNKNOWN", "after-uncertain:1");
            await SettledByItsReadAsync(seed, InvoiceProviderIdentityPolicy.UuidFor(seed.Invoice.Id).ToString("D"));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    private static ScriptedProvider IssuingProvider(string reference, string number) =>
        new() { SubmitResult = AdapterResult<InvoiceSubmissionResult>.Success(new(reference, number, reference, "ACCEPTED", "req-fault")) };

    // An unsent invoice with its submission job in the queue, which has used the given number of its attempts.
    private async Task<(Seed Seed, Guid JobId)> SeedSubmitAsync(string code, int usedAttempts = 0, Action<AppDbContext, Seed>? extra = null)
    {
        var seed = NewUnsentSeed(code);
        var jobId = Guid.CreateVersion7();
        await SeedAsync(seed, db =>
        {
            JobEnqueuer.Add(db, SubmitJob(seed, jobId, fixture.TimeProvider)).AttemptCount = usedAttempts;
            extra?.Invoke(db, seed);
        });
        return (seed, jobId);
    }

    private async Task<LeasedJob> LeaseSubmitAsync(Guid jobId)
    {
        await using var db = fixture.CreateContext();
        return await JobLeases.For(db, fixture.TokenHasher, fixture.TimeProvider).TryLeaseAsync(JobRetryPolicy.DefaultLeaseDuration, null, null, CancellationToken.None, onlyJobId: jobId)
            ?? throw new InvalidOperationException("The submission job was not leased.");
    }

    // One run as the worker makes it: the job over a context of its own, its exception read by the worker's rule, its end written over another.
    private async Task WorkerRunAsync(Seed seed, Guid jobId, IInvoiceProviderPort provider, FaultAfterSubmit? fault)
    {
        await using (var ready = fixture.CreateContext())
            await ready.IntegrationJobs.Where(job => job.Id == jobId).ExecuteUpdateAsync(setters => setters.SetProperty(job => job.AvailableAt, fixture.Now.AddMinutes(-1)));
        var leased = await LeaseSubmitAsync(jobId);
        JobExecutionResult result;
        await using (var db = fault is null ? fixture.CreateContext() : fixture.CreateContextWith(fault))
        {
            try { result = await NewProcessor(db, UnverifiedRead(), provider: provider).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, leased.JobType, leased.PayloadJson, leased.CorrelationId, CancellationToken.None); }
            catch (Exception exception) { result = WorkerJobDispatch.ExceptionResult(exception); }
        }
        await using var control = fixture.CreateContext();
        Assert.True(await JobLeases.For(control, fixture.TokenHasher, fixture.TimeProvider).CompleteAsync(jobId, leased.LeaseToken, result, CancellationToken.None));
    }

    // The request path's one step: the deadline has passed, so the follow-up jobs are left to the worker.
    private async Task<InlineInvoiceOutcome> InlineRunAsync(Seed seed, Guid jobId, IInvoiceProviderPort provider, FaultAfterSubmit fault)
    {
        await using var db = fixture.CreateContextWith(fault);
        return await new InvoiceInlineRunner(db, JobLeases.For(db, fixture.TokenHasher, fixture.TimeProvider), NewProcessor(db, UnverifiedRead(), provider: provider), fixture.TimeProvider)
            .RunAsync(seed.Tenant.Id, seed.Invoice.Id, jobId, fixture.Now, CancellationToken.None);
    }

    // What is stored: the job's end, the invoice with the provider's reference and number, its one attempt and the status reads that wait.
    private async Task AssertStoredAsync(Seed seed, Guid jobId, JobStatus jobStatus, InvoiceStatus status, string? reference, string? number, string attemptOutcome, params string[] reads)
    {
        await using var db = fixture.CreateContext();
        Assert.Equal(jobStatus, (await db.IntegrationJobs.AsNoTracking().SingleAsync(job => job.Id == jobId)).Status);
        var invoice = await db.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id);
        Assert.Equal((status, reference, number), (invoice.Status, invoice.ExternalReference, invoice.InvoiceNumber));
        Assert.Equal(attemptOutcome, (await db.InvoiceSubmissionAttempts.AsNoTracking().SingleAsync(item => item.InvoiceId == seed.Invoice.Id)).Outcome);
        var queued = await db.IntegrationJobs.AsNoTracking().Where(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.InvoiceReconcile).OrderBy(job => job.JobDedupKey).ToListAsync();
        Assert.Equal(reads.Select(suffix => $"{InvoicingJobTypes.InvoiceReconcile}:{seed.Invoice.Id}:{suffix}"), queued.Select(job => job.JobDedupKey));
        Assert.All(queued, job => Assert.Equal((JobStatus.Pending, (Guid?)seed.Provider.Id, InvoicePayload(seed)), (job.Status, job.ConnectionId, job.PayloadJson)));
    }

    // The queued read finds the invoice at the provider by the UUID that was sent.
    private async Task SettledByItsReadAsync(Seed seed, string uuid)
    {
        var provider = new UuidReadingProvider { Found = true };
        await using (var db = fixture.CreateContext())
            Assert.True((await NewProcessor(db, null, OpenWrites, provider).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceReconcile, InvoicePayload(seed), "fault-read", CancellationToken.None)).Succeeded);
        Assert.Equal(0, provider.SubmitCalls);
        await using var verification = fixture.CreateContext();
        var invoice = await verification.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id);
        Assert.Equal((InvoiceStatus.Accepted, uuid), (invoice.Status, invoice.ExternalReference));
    }

    // A database that fails once the fiscal request has left: the lookup named ("key": is the read's key taken, "lane": the submission's
    // priority) the given number of times, or ("outage") every command until the job's completion asks for the job. "before": the read of
    // the invoice's lines, before the request leaves. The fault is what a broken connection gives; EF hands it on as an
    // InvalidOperationException.
    private sealed class FaultAfterSubmit(ScriptedProvider provider, string lookup, int times) : DbCommandInterceptor
    {
        private bool restored;
        public int Faults { get; private set; }
        public Func<Task>? WhileFailing { get; init; }

        private async Task FailAsync(DbCommand command)
        {
            if (provider.SubmitCalls == 0 != (lookup == "before") || restored || Faults >= times) return;
            var ofJobs = command.CommandText.Contains("integration.jobs", StringComparison.Ordinal) && command.CommandText.StartsWith("SELECT", StringComparison.Ordinal);
            if (lookup == "outage") restored = ofJobs && command.CommandText.Contains("\"LeaseTokenHash\"", StringComparison.Ordinal);
            if (restored) return;
            var hit = lookup switch
            {
                "key" => ofJobs && command.CommandText.StartsWith("SELECT EXISTS", StringComparison.Ordinal) && command.CommandText.Contains("\"JobDedupKey\"", StringComparison.Ordinal),
                "lane" => ofJobs && command.CommandText.StartsWith("SELECT j.\"Priority\"", StringComparison.Ordinal),
                "before" => command.CommandText.Contains("billing.invoice_lines", StringComparison.Ordinal),
                _ => true
            };
            if (!hit) return;
            Faults++;
            if (WhileFailing is not null) await WhileFailing();
            throw new NpgsqlException("Exception while reading from stream", new IOException("the connection broke"));
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            await FailAsync(command);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await FailAsync(command);
            return result;
        }
    }
}
