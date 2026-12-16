using System.Data.Common;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// 16 Dec 2026 (second independent review of "Fatura Kes" in the request, InvoiceInlineRunner): a stop or a database fault at each place of
// the run. What is stored is what happened, the provider is asked once, and the answer never says "not created" of a request that may have left.
public sealed partial class PostgreSqlInvoicingDeepAuditTests
{
    // The request's hard stop falls on the save of the STARTED attempt: the request never left, so nothing may say it did. The attempt was
    // stored with the job's release, and the worker's next run told a never sent invoice as "Sonuç Belirsiz".
    [PostgreSqlFact]
    public async Task AStopWhileTheAttemptIsStored_LeavesNoTraceOfARequestNeverSent_AndTheWorkerSendsTheInvoiceOnce()
    {
        var (seed, jobId) = await SeedSubmitAsync("stop-before");
        try
        {
            var (uuid, number) = (InvoiceProviderIdentityPolicy.UuidFor(seed.Invoice.Id).ToString("D"), NextInvoiceNumber());
            var provider = IssuingProvider(uuid, number);
            using var stop = new CancellationTokenSource();
            var hook = new CommandHook
            {
                Before = command =>
                {
                    if (stop.IsCancellationRequested || !InsertsAttempt(command)) return;
                    stop.Cancel();
                    stop.Token.ThrowIfCancellationRequested();
                }
            };
            await RequestRunAsync(seed, jobId, provider, hook, stop.Token);

            Assert.True(stop.IsCancellationRequested);
            Assert.Equal(0, provider.SubmitCalls);
            await AssertUnsentAsync(seed, jobId, JobStatus.RetryScheduled);

            await WorkerRunAsync(seed, jobId, provider, null);
            Assert.Equal(1, provider.SubmitCalls);
            await AssertStoredAsync(seed, jobId, JobStatus.Succeeded, InvoiceStatus.Submitted, uuid, number, "SUCCEEDED", "after-submit");
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // The counterpart: the request did leave, the stop falls on it and the save that should say so fails. Its STARTED attempt was stored
    // before it left and stays, so the worker reads the invoice by its UUID and sends nothing.
    [PostgreSqlFact]
    public async Task AStopWhileTheRequestIsOnItsWay_KeepsItsStartedAttempt_AndNothingIsSentAgain()
    {
        var (seed, jobId) = await SeedSubmitAsync("stop-during");
        try
        {
            using var stop = new CancellationTokenSource();
            string? whenItLeft = null;
            var provider = new StepProvider
            {
                OnSubmit = async token =>
                {
                    await using var other = fixture.CreateContext();
                    whenItLeft = (await other.InvoiceSubmissionAttempts.AsNoTracking().SingleAsync(item => item.InvoiceId == seed.Invoice.Id, CancellationToken.None)).Outcome;
                    await stop.CancelAsync();
                    token.ThrowIfCancellationRequested();
                    throw new InvalidOperationException("The stop did not reach the request.");
                }
            };
            var away = true;
            var hook = new CommandHook
            {
                Before = command =>
                {
                    if (provider.SubmitCalls == 0 || !away) return;
                    away = !ClosesTheJob(command);
                    if (away) throw ConnectionLost();
                }
            };
            await RequestRunAsync(seed, jobId, provider, hook, stop.Token);

            Assert.Equal(("STARTED", 1), (whenItLeft, provider.SubmitCalls));
            await AssertStoredAsync(seed, jobId, JobStatus.RetryScheduled, InvoiceStatus.Submitting, null, null, "STARTED");

            await WorkerRunAsync(seed, jobId, provider, null);
            Assert.Equal(1, provider.SubmitCalls);
            await AssertStoredAsync(seed, jobId, JobStatus.ManualReview, InvoiceStatus.UnknownResult, null, null, "UNKNOWN", "after-uncertain:1");
            await SettledByItsReadAsync(seed, InvoiceProviderIdentityPolicy.UuidFor(seed.Invoice.Id).ToString("D"));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // The provider refused the invoice and the stop falls on the save of that answer: the refusal is recorded like every other answer of
    // the provider, whatever happens to the request; it must not read "Sonuç Belirsiz" afterwards.
    [PostgreSqlFact]
    public async Task AStopWhileARefusalIsStored_StillRecordsTheRefusal()
    {
        var (seed, jobId) = await SeedSubmitAsync("stop-refusal");
        try
        {
            using var stop = new CancellationTokenSource();
            var provider = new StepProvider
            {
                OnSubmit = async _ =>
                {
                    await stop.CancelAsync();
                    return AdapterResult<InvoiceSubmissionResult>.Failure(new(AdapterErrorClass.Validation, "EFATURAM_REQUEST_REJECTED", "refused", 400, null, null));
                }
            };
            await RequestRunAsync(seed, jobId, provider, new CommandHook(), stop.Token);

            await using var db = fixture.CreateContext();
            var attempt = await db.InvoiceSubmissionAttempts.AsNoTracking().SingleAsync(item => item.InvoiceId == seed.Invoice.Id);
            Assert.Equal(("FAILED", "EFATURAM_REQUEST_REJECTED"), (attempt.Outcome, attempt.ErrorCode));
            var invoice = await db.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id);
            Assert.Equal((InvoiceStatus.Rejected, "EFATURAM_REQUEST_REJECTED"), (invoice.Status, invoice.LastErrorCode));
            var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(item => item.Id == jobId);
            Assert.Equal((JobStatus.Blocked, "EFATURAM_REQUEST_REJECTED"), (job.Status, job.LastErrorCode));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // "Fatura Kes" reads the status again while E-Faturam still works on the invoice. One of those reads finds it accepted and its document
    // fetch cannot be queued: the half of it that was not saved was stored with the job's end, an accepted invoice nothing fetched the
    // document of and nothing delivered. Now the invoice stays as it was and the worker's next read does both.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFaultInALaterStatusRead_StoresNoAcceptanceWithoutItsDocumentFetch(bool stopped)
    {
        var seed = NewSeed($"poll-{(stopped ? "stop" : "fault")}", InvoiceStatus.Submitted);
        var jobId = Guid.Empty;
        await SeedAsync(seed, db =>
        {
            seed.Invoice.IssuedAt = fixture.TimeProvider.GetUtcNow();
            jobId = JobEnqueuer.Add(db, new IntegrationJobRequest(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceReconcile, InvoicePayload(seed), $"poll:{seed.Invoice.Id}", "poll", fixture.Now.AddMinutes(-1))).Id;
        });
        try
        {
            using var stop = new CancellationTokenSource();
            var provider = new StepProvider { OnStatus = read => read == 1 ? "PENDING" : "ACCEPTED" };
            var faults = 0;
            var hook = new CommandHook
            {
                Before = command =>
                {
                    if (provider.StatusReads < 2 || faults > 0 || !command.CommandText.StartsWith("SELECT EXISTS", StringComparison.Ordinal) || !command.CommandText.Contains("\"JobDedupKey\"", StringComparison.Ordinal)) return;
                    faults++;
                    if (!stopped) throw ConnectionLost();
                    stop.Cancel();
                    stop.Token.ThrowIfCancellationRequested();
                }
            };
            await RequestRunAsync(seed, jobId, provider, hook, stop.Token, fixture.TimeProvider.GetUtcNow().AddSeconds(30));

            Assert.Equal((1, 2), (faults, provider.StatusReads));
            await using (var db = fixture.CreateContext())
            {
                Assert.Equal(JobStatus.RetryScheduled, (await db.IntegrationJobs.AsNoTracking().SingleAsync(job => job.Id == jobId)).Status);
                Assert.Equal(InvoiceStatus.Submitted, (await db.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id)).Status);
                Assert.False(await db.IntegrationJobs.AnyAsync(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.InvoiceDocumentFetch));
            }

            await WorkerRunAsync(seed, jobId, provider, null);
            await using var after = fixture.CreateContext();
            Assert.Equal(InvoiceStatus.Accepted, (await after.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id)).Status);
            Assert.True(await after.IntegrationJobs.AnyAsync(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.InvoiceDocumentFetch));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // The save of the issued invoice was committed but its confirmation was lost. Everything is stored, so the next try must find that and
    // end: it tried to write the save's outbox event a second time, all five tries failed on its key (some fifteen seconds) and the owner
    // read a temporary error. Lost before the commit: the next try stores everything. Either way one event tells of the change.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASaveOfTheIssuedInvoiceWhoseConfirmationIsLost_EndsAtTheNextTry_WithOneEvent(bool committed)
    {
        var (seed, jobId) = await SeedSubmitAsync($"lost-{(committed ? "after" : "before")}");
        try
        {
            var (uuid, number) = (InvoiceProviderIdentityPolicy.UuidFor(seed.Invoice.Id).ToString("D"), NextInvoiceNumber());
            var provider = IssuingProvider(uuid, number);
            var saves = 0;
            void LoseTheFirst(string sql)
            {
                if (provider.SubmitCalls > 0 && sql.Contains("UPDATE billing.invoice_submission_attempts", StringComparison.Ordinal) && ++saves == 1) throw ConnectionLost();
            }
            var outcome = await RequestRunAsync(seed, jobId, provider, committed ? new CommandHook { AfterCommit = LoseTheFirst } : new CommandHook { Before = command => LoseTheFirst(command.CommandText) }, CancellationToken.None);

            Assert.Equal((true, 1), (saves > 0, provider.SubmitCalls));
            Assert.Null(outcome!.ErrorCode);
            Assert.Contains(number, outcome.Message, StringComparison.Ordinal);
            await AssertStoredAsync(seed, jobId, JobStatus.Succeeded, InvoiceStatus.Submitted, uuid, number, "SUCCEEDED", "after-submit");
            await using var db = fixture.CreateContext();
            var version = (await db.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id)).Version;
            Assert.Single(await db.IntegrationOutboxEvents.AsNoTracking().Where(item => item.AggregateType == "Invoice" && item.AggregateId == seed.Invoice.Id && item.AggregateVersion == version).ToListAsync());
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // The job's summary says what happened and its readers say what follows (the dialog, the job's line in the panel with the time, the
    // bell of a job that stopped): "yeniden denenecek" came two and three times, and a stopped job's bell still promised a try.
    [PostgreSqlFact]
    public async Task AFaultOfTheRun_IsSummedUpWithoutWhatFollows_AndTheAnswerSaysOnceThatItIsTriedAgain()
    {
        var (seed, jobId) = await SeedSubmitAsync("fault-text");
        try
        {
            var provider = IssuingProvider("never-sent", "never-sent");
            var outcome = await InlineRunAsync(seed, jobId, provider, new FaultAfterSubmit(provider, "before", 1));

            Assert.Equal(("IN_PROGRESS", 0), (outcome.Status, provider.SubmitCalls));
            Assert.StartsWith("Geçici bir sunucu hatası oluştu. ", outcome.Message, StringComparison.Ordinal);
            Assert.Equal(2, outcome.Message.Split("eniden denenecek").Length);
            await using var db = fixture.CreateContext();
            var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(item => item.Id == jobId);
            Assert.Equal((InlineJobRunner.FaultCode, "Geçici bir sunucu hatası oluştu."), (job.LastErrorCode, job.LastErrorSummary));
            Assert.Equal("Fatura Kesimi işi denemeleri bittiği için durdu. Neden: Geçici bir sunucu hatası oluştu.",
                JobFailureAlertPolicy.Message(JobFailureAlertPolicy.Kind.Dead, job.JobType, JobFailureAlertPolicy.Reason(job.LastErrorCode, job.LastErrorSummary)));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // A refusal whose own text already says it (E-Faturam's sign-in could not be opened) is not told twice either.
    [PostgreSqlFact]
    public async Task ARefusalThatSaysItIsTriedAgain_IsNotToldTwice()
    {
        var (seed, jobId) = await SeedSubmitAsync("refused-text");
        try
        {
            var refusal = TrendyolEFaturamHttpClient.SignInFailure(new(AdapterErrorClass.Remote5xx, "EFATURAM_REMOTE_5XX", "down", 503, null, null));
            var provider = new StepProvider { OnSubmit = _ => Task.FromResult(AdapterResult<InvoiceSubmissionResult>.Failure(refusal)) };
            var outcome = await RequestRunAsync(seed, jobId, provider, new CommandHook(), CancellationToken.None);

            Assert.Equal(("IN_PROGRESS", InvoiceSubmissionOutcomePolicy.SignInUnavailableCode, refusal.SafeMessage), (outcome!.Status, outcome.ErrorCode, outcome.Message));
            Assert.Equal(2, outcome.Message.Split("eniden denenecek").Length);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    private static bool InsertsAttempt(DbCommand command) => command.CommandText.Contains("INSERT INTO billing.invoice_submission_attempts", StringComparison.Ordinal);

    // The first command of the job's end: the lease service reads the job by its id (the lookups of other jobs never read the lease).
    private static bool ClosesTheJob(DbCommand command) => command.CommandText.StartsWith("SELECT", StringComparison.Ordinal)
        && command.CommandText.Contains("integration.jobs", StringComparison.Ordinal) && command.CommandText.Contains("\"LeaseTokenHash\"", StringComparison.Ordinal);

    private static NpgsqlException ConnectionLost() => new("Exception while reading from stream", new IOException("the connection broke"));

    // The submission is not stored anywhere: no attempt, no status read, the invoice still waits to be sent.
    private async Task AssertUnsentAsync(Seed seed, Guid jobId, JobStatus jobStatus)
    {
        await using var db = fixture.CreateContext();
        Assert.Equal(jobStatus, (await db.IntegrationJobs.AsNoTracking().SingleAsync(job => job.Id == jobId)).Status);
        Assert.Equal(InvoiceStatus.Submitting, (await db.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id)).Status);
        Assert.Equal(0, await db.InvoiceSubmissionAttempts.CountAsync(item => item.InvoiceId == seed.Invoice.Id));
        Assert.Equal(0, await db.IntegrationJobs.CountAsync(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.InvoiceReconcile));
    }

    // One "Fatura Kes" of the API: one context for the job and the lease service, and the request's own stop. Null: the run was stopped and
    // gave no answer of its own (the invoice is answered as it was queued).
    private async Task<InlineInvoiceOutcome?> RequestRunAsync(Seed seed, Guid jobId, IInvoiceProviderPort provider, IInterceptor hook, CancellationToken stop, DateTimeOffset? deadline = null)
    {
        await using var db = fixture.CreateContextWith(hook);
        try
        {
            return await new InvoiceInlineRunner(db, JobLeases.For(db, fixture.TokenHasher, fixture.TimeProvider), NewProcessor(db, UnverifiedRead(), provider: provider), fixture.TimeProvider)
                .RunAsync(seed.Tenant.Id, seed.Invoice.Id, jobId, deadline ?? fixture.Now, stop);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return null;
        }
    }

    // A look at every command of the context before it runs, and at the last one of a transaction once that has committed (what fails
    // then is only the confirmation: everything is stored).
    private sealed class CommandHook : DbCommandInterceptor, IDbTransactionInterceptor
    {
        private string? last;
        public Action<DbCommand>? Before { get; init; }
        public Action<string>? AfterCommit { get; init; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Before?.Invoke(command);
            last = command.CommandText;
            return new(result);
        }

        public Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (last is not null) AfterCommit?.Invoke(last);
            return Task.CompletedTask;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Before?.Invoke(command);
            return new(result);
        }
    }

    // The provider, one call at a time.
    private sealed class StepProvider : IInvoiceProviderPort
    {
        public Func<CancellationToken, Task<AdapterResult<InvoiceSubmissionResult>>>? OnSubmit { get; init; }
        // The status of the n-th read (1, 2...).
        public Func<int, string>? OnStatus { get; init; }
        public int SubmitCalls { get; private set; }
        public int StatusReads { get; private set; }

        public Task<AdapterResult<InvoiceSubmissionResult>> SubmitAsync(AdapterContext context, InvoiceSubmission submission, CancellationToken cancellationToken)
        {
            SubmitCalls++;
            return OnSubmit?.Invoke(cancellationToken) ?? throw new InvalidOperationException("No submission answer scripted.");
        }

        public Task<AdapterResult<InvoiceRemoteStatus>> QueryStatusAsync(AdapterContext context, ExternalInvoiceReference reference, CancellationToken cancellationToken)
        {
            var status = OnStatus?.Invoke(++StatusReads) ?? throw new InvalidOperationException("No status answer scripted.");
            return Task.FromResult(AdapterResult<InvoiceRemoteStatus>.Success(new(reference.ExternalReference, status, status, null, null, status != "PENDING")));
        }

        public Task<AdapterResult<InvoiceCancellationResult>> CancelAsync(AdapterContext context, InvoiceCancellation command, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<ConnectionIdentity>> TestConnectionAsync(AdapterContext context, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteInvoiceDocument>> GetDocumentAsync(AdapterContext context, ExternalInvoiceReference reference, string documentKind, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
