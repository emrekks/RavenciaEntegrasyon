using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// 17 Dec 2026 (review of codex/fatura-mesaj): what "Fatura Kes" answers when the invoice has a past: a first request whose answer was lost,
// a refusal whose save was not confirmed, a record that changed meanwhile.
public sealed partial class PostgreSqlInvoicingDeepAuditTests
{
    // The first request's answer was lost, the owner looked and said "Sağlayıcıda Fatura Yok, Yeniden Gönder", and the resend is refused or
    // meets a database fault before it leaves. The first attempt keeps its UNKNOWN row for good, so reading "any open attempt" told the owner
    // "kesilmiş olabilir, kontrol ediliyor" of an invoice nobody was checking, and hid the reason.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AResendAfterTheOwnersStatement_AnswersForItself_NotForTheLostFirstRequest(bool refused)
    {
        var (seed, firstJob) = await SeedSubmitAsync($"resend-{(refused ? "refused" : "fault")}");
        try
        {
            AssertBeingChecked(await RequestRunAsync(seed, firstJob, new ScriptedProvider(), new CommandHook(), CancellationToken.None));
            var resend = await OwnerResendsAsync(seed);

            var provider = new StepProvider { OnSubmit = _ => Task.FromResult(AdapterResult<InvoiceSubmissionResult>.Failure(Forbidden)) };
            var faults = 0;
            var hook = new CommandHook { Before = command => { if (!refused && faults == 0 && command.CommandText.Contains("billing.invoice_lines", StringComparison.Ordinal)) { faults++; throw ConnectionLost(); } } };
            var outcome = await RequestRunAsync(seed, resend, provider, hook, CancellationToken.None);

            Assert.Equal(refused ? (1, 0) : (0, 1), (provider.SubmitCalls, faults));
            Assert.Equal(refused
                ? new InlineInvoiceOutcome("FAILED", Forbidden.SafeMessage, Forbidden.Code)
                : new InlineInvoiceOutcome("IN_PROGRESS", "Geçici bir sunucu hatası oluştu. Fatura henüz gönderilmedi; otomatik olarak yeniden denenecek.", InlineJobRunner.FaultCode), outcome);
            await using var db = fixture.CreateContext();
            Assert.Equal("UNKNOWN", (await db.InvoiceSubmissionAttempts.AsNoTracking().SingleAsync(item => item.InvoiceId == seed.Invoice.Id && item.AttemptNumber == 1)).Outcome);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // The counterpart: the last attempt is the open one. UNKNOWN: its answer was lost and stored so (the invoice reads UnknownResult), for the
    // run that lost it and for a later request that finds the job done. STARTED after an earlier refusal: the request left, nothing is stored yet.
    [PostgreSqlFact]
    public async Task ALastAttemptThatIsOpen_IsStillToldAsBeingChecked()
    {
        var (lost, lostJob) = await SeedSubmitAsync("last-unknown");
        var (started, startedJob) = await SeedSubmitAsync("last-started");
        try
        {
            AssertBeingChecked(await RequestRunAsync(lost, lostJob, new ScriptedProvider(), new CommandHook(), CancellationToken.None));
            AssertBeingChecked(await RequestRunAsync(lost, lostJob, new ScriptedProvider(), new CommandHook(), CancellationToken.None));
            await using (var db = fixture.CreateContext())
                Assert.Equal((InvoiceStatus.UnknownResult, "UNKNOWN"), ((await db.Invoices.AsNoTracking().SingleAsync(item => item.Id == lost.Invoice.Id)).Status,
                    (await db.InvoiceSubmissionAttempts.AsNoTracking().SingleAsync(item => item.InvoiceId == lost.Invoice.Id)).Outcome));

            var refusing = new StepProvider { OnSubmit = _ => Task.FromResult(AdapterResult<InvoiceSubmissionResult>.Failure(new(AdapterErrorClass.RateLimit, "EFATURAM_RATE_LIMITED", "Kota dolu.", 429, null, null))) };
            Assert.Equal("IN_PROGRESS", (await RequestRunAsync(started, startedJob, refusing, new CommandHook(), CancellationToken.None)).Status);
            await using (var ready = fixture.CreateContext())
                await ready.IntegrationJobs.Where(job => job.Id == startedJob).ExecuteUpdateAsync(setters => setters.SetProperty(job => job.AvailableAt, fixture.Now.AddMinutes(-1)));
            var provider = IssuingProvider("never-stored", "never-stored");
            AssertBeingChecked(await RequestRunAsync(started, startedJob, provider,
                new CommandHook { Before = command => { if (provider.SubmitCalls > 0 && command.CommandText.Contains("UPDATE billing.invoice", StringComparison.Ordinal)) throw ConnectionLost(); } }, CancellationToken.None));
            Assert.Equal(1, provider.SubmitCalls);
        }
        finally
        {
            await DeleteTenantAsync(lost.Tenant.Id);
            await DeleteTenantAsync(started.Tenant.Id);
        }
    }

    // The refusal was stored and its confirmation was lost: the run ends as a fault to be tried again, but the invoice is refused. The
    // answer said "henüz gönderilmedi; otomatik olarak yeniden denenecek" of it.
    [PostgreSqlFact]
    public async Task ARefusalWhoseSaveWasNotConfirmed_IsToldAsStored_NotAsTriedAgain()
    {
        var (seed, jobId) = await SeedSubmitAsync("refusal-lost");
        try
        {
            var provider = new StepProvider { OnSubmit = _ => Task.FromResult(AdapterResult<InvoiceSubmissionResult>.Failure(new(AdapterErrorClass.Validation, "EFATURAM_REQUEST_REJECTED", "refused", 400, null, null))) };
            var losses = 0;
            var hook = new CommandHook { AfterCommit = sql => { if (provider.SubmitCalls > 0 && sql.Contains("UPDATE billing.invoice_submission_attempts", StringComparison.Ordinal) && losses++ == 0) throw ConnectionLost(); } };
            var outcome = await RequestRunAsync(seed, jobId, provider, hook, CancellationToken.None);

            Assert.Equal((1, 1), (provider.SubmitCalls, losses));
            Assert.Equal(new InlineInvoiceOutcome("FAILED", "Fatura oluşturulamadı; hiçbir fatura kesilmedi.", "EFATURAM_REQUEST_REJECTED"), outcome);
            await using var db = fixture.CreateContext();
            Assert.Equal(InvoiceStatus.Rejected, (await db.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id)).Status);
            // The job's own record is what it was: it runs again and finds nothing to send.
            Assert.Equal((JobStatus.RetryScheduled, InlineJobRunner.FaultCode), await db.IntegrationJobs.AsNoTracking().Where(item => item.Id == jobId).Select(item => new ValueTuple<JobStatus, string?>(item.Status, item.LastErrorCode)).SingleAsync());
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // E-Faturam issued the invoice while another operation closed its record: the panel must not say that nothing was cut.
    [PostgreSqlFact]
    public async Task AnInvoiceWhoseRecordChangedDuringTheRequest_IsToldAsCut_ToBeLookedAt()
    {
        var (seed, jobId) = await SeedSubmitAsync("record-changed");
        try
        {
            var provider = new StepProvider
            {
                OnSubmit = async _ =>
                {
                    await using var other = fixture.CreateContext();
                    await other.Invoices.Where(item => item.Id == seed.Invoice.Id).ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, InvoiceStatus.CancelledLocal).SetProperty(item => item.Version, item => item.Version + 1), CancellationToken.None);
                    return AdapterResult<InvoiceSubmissionResult>.Success(new(InvoiceProviderIdentityPolicy.UuidFor(seed.Invoice.Id).ToString("D"), NextInvoiceNumber(), null, "ACCEPTED", "req-changed"));
                }
            };
            var outcome = await RequestRunAsync(seed, jobId, provider, new CommandHook(), CancellationToken.None);

            Assert.Equal(1, provider.SubmitCalls);
            Assert.Equal(new InlineInvoiceOutcome(InvoiceInlineRunner.DeliveryFailedStatus, "Fatura kesildi ama kaydı bu sırada başka bir işlemle değişti; Faturalar sayfasında inceleyin.", "INVOICE_SUBMISSION_STATE_CHANGED"), outcome);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // Stopped before the request and the database away to its end: this call still knows that nothing left, so no "kesilmiş olabilir".
    [PostgreSqlFact]
    public async Task AStopBeforeTheRequestWithTheDatabaseAway_DoesNotClaimThatTheInvoiceMayBeCut()
    {
        var (seed, jobId) = await SeedSubmitAsync("stop-away");
        try
        {
            var provider = IssuingProvider("never-sent", "never-sent");
            using var stop = new CancellationTokenSource();
            var hook = new CommandHook
            {
                Before = command =>
                {
                    if (stop.IsCancellationRequested) throw ConnectionLost();
                    if (!InsertsAttempt(command)) return;
                    stop.Cancel();
                    stop.Token.ThrowIfCancellationRequested();
                }
            };
            var outcome = await RequestRunAsync(seed, jobId, provider, hook, stop.Token);

            Assert.Equal((true, 0), (stop.IsCancellationRequested, provider.SubmitCalls));
            Assert.Equal(new InlineInvoiceOutcome("IN_PROGRESS", "Fatura işlemi sürüyor; sonuç birazdan güncellenecek."), outcome);
            await AssertUnsentAsync(seed, jobId, JobStatus.Leased);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // 17 Dec 2026 (review): a submission in review asks what became of its request. Once the invoice has its answer the question is gone, and
    // "İş İnceleme Bekliyor" was false of it. It still rings while nothing answered it, when the panel lost hold of an issued invoice, and
    // for a status read that stopped while the invoice still waits for what it would have read. The job's own record is not touched.
    [PostgreSqlTheory]
    [InlineData(InvoicingJobTypes.InvoiceSubmit, "INVOICE_SUBMISSION_OUTCOME_UNKNOWN", JobStatus.ManualReview, InvoiceStatus.Submitting, true)]
    [InlineData(InvoicingJobTypes.InvoiceSubmit, "INVOICE_SUBMISSION_OUTCOME_UNKNOWN", JobStatus.ManualReview, InvoiceStatus.UnknownResult, true)]
    [InlineData(InvoicingJobTypes.InvoiceSubmit, "INVOICE_SUBMISSION_OUTCOME_UNKNOWN", JobStatus.ManualReview, InvoiceStatus.Submitted, false)]
    [InlineData(InvoicingJobTypes.InvoiceSubmit, "INVOICE_SUBMISSION_OUTCOME_UNKNOWN", JobStatus.ManualReview, InvoiceStatus.Completed, false)]
    [InlineData(InvoicingJobTypes.InvoiceSubmit, "INVOICE_SUBMISSION_OUTCOME_UNKNOWN", JobStatus.ManualReview, InvoiceStatus.Rejected, false)]
    [InlineData(InvoicingJobTypes.InvoiceSubmit, "INVOICE_SUBMISSION_STATE_CHANGED", JobStatus.ManualReview, InvoiceStatus.CancelledLocal, true)]
    [InlineData(InvoicingJobTypes.InvoiceSubmit, "TRANSIENT_EXECUTION_FAILURE", JobStatus.Dead, InvoiceStatus.Submitted, true)]
    [InlineData(InvoicingJobTypes.InvoiceReconcile, "EFATURAM_RESPONSE_INVALID", JobStatus.ManualReview, InvoiceStatus.Submitted, true)]
    [InlineData(InvoicingJobTypes.InvoiceReconcile, "EFATURAM_RESPONSE_INVALID", JobStatus.ManualReview, InvoiceStatus.CancellationPending, true)]
    [InlineData(InvoicingJobTypes.InvoiceReconcile, "EFATURAM_RESPONSE_INVALID", JobStatus.ManualReview, InvoiceStatus.Accepted, false)]
    public async Task AnInvoiceJobInReview_RingsOnlyWhileItsQuestionStands(string jobType, string code, JobStatus jobStatus, InvoiceStatus invoiceStatus, bool rings)
    {
        var seed = NewSeed($"review-{invoiceStatus.ToString().ToLowerInvariant()[..8]}", invoiceStatus);
        var now = DateTimeOffset.UtcNow;
        var jobId = Guid.Empty;
        await SeedAsync(seed, db =>
        {
            var job = JobEnqueuer.Add(db, new IntegrationJobRequest(seed.Tenant.Id, seed.Provider.Id, jobType, InvoicePayload(seed), $"review:{seed.Invoice.Id}", "review", now.AddMinutes(-5)));
            (jobId, job.Status, job.LastErrorCode, job.LastErrorSummary, job.CompletedAt) = (job.Id, jobStatus, code, "Deneme özeti", now.AddMinutes(-1));
        });
        try
        {
            await using var db = fixture.CreateContext();
            await JobFailureAlerts.RaiseAsync(db, now, TimeSpan.FromHours(1), CancellationToken.None);
            Assert.Equal(rings, await db.PanelNotifications.AnyAsync(item => item.TenantId == seed.Tenant.Id && item.Href == JobFailureAlertPolicy.Href(jobId)));
            Assert.Equal((jobStatus, code), await db.IntegrationJobs.AsNoTracking().Where(item => item.Id == jobId).Select(item => new ValueTuple<JobStatus, string?>(item.Status, item.LastErrorCode)).SingleAsync());
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // 17 Dec 2026 (review): an interrupted request whose UUID is known is being read by the worker, and the panel said "kimliği bilinmiyor…
    // oluşmadıysa yeniden gönderebilirsiniz", the sentence closest to a second invoice. What tells the two apart is the attempt's
    // ExternalReference: the UUID kept before the request left (the same field the read itself goes by); an attempt from before that
    // carries none and keeps the old sentence.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnInterruptedSubmission_ReadsAsBeingChecked_OnlyWhenItsUuidIsKnown(bool known)
    {
        const string beingRead = "INVOICE_SUBMISSION_OUTCOME_BEING_READ", unknown = "INVOICE_SUBMISSION_OUTCOME_UNKNOWN";
        var (seed, jobId) = await SeedSubmitAsync($"shown-{(known ? "uuid" : "none")}", extra: (db, unsent) =>
        {
            StartedAttempt(db, unsent);
            if (!known) db.ChangeTracker.Entries<InvoiceSubmissionAttempt>().Single().Entity.ExternalReference = null;
        });
        try
        {
            await WorkerRunAsync(seed, jobId, IssuingProvider("never-sent", "never-sent"), null);
            await using var db = fixture.CreateContext();
            var stored = await db.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id);
            Assert.Equal((InvoiceStatus.UnknownResult, unknown), (stored.Status, stored.LastErrorCode));

            var billing = NewBillingService(db, OpenWrites);
            var row = Assert.Single((await billing.WorkspacePageAsync(seed.Tenant.Id, new InvoiceWorkspacePageQuery(PageNumber: 1, PageSize: 20, Tab: "ALL"), CancellationToken.None)).Items);
            var detail = (await billing.GetAsync(seed.Tenant.Id, seed.Invoice.Id, CancellationToken.None)).Value!;
            var expected = known ? beingRead : unknown;
            Assert.Equal((expected, expected, expected), (row.InvoiceErrorCode, detail.LastErrorCode, Assert.Single(detail.Attempts).ErrorCode));
            Assert.Equal(known, InvoiceProblemNoticePolicy.Reason(row.InvoiceErrorCode).Contains("kontrol bitmeden yeniden kesmeyin", StringComparison.Ordinal));
            Assert.Equal(!known, InvoiceProblemNoticePolicy.Reason(row.InvoiceErrorCode).Contains("yeniden gönderebilirsiniz", StringComparison.Ordinal));
            if (!known) return;

            // The read answered: the invoice tells its own state, and its first attempt no longer claims a check or an unknown identity.
            await SettledByItsReadAsync(seed, InvoiceProviderIdentityPolicy.UuidFor(seed.Invoice.Id).ToString("D"));
            detail = (await billing.GetAsync(seed.Tenant.Id, seed.Invoice.Id, CancellationToken.None)).Value!;
            Assert.Equal((null, "INVOICE_SUBMISSION_ANSWER_LOST"), (detail.LastErrorCode, Assert.Single(detail.Attempts).ErrorCode));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    private static AdapterError Forbidden => new(AdapterErrorClass.Authentication, "EFATURAM_OPERATION_FORBIDDEN", "E-Faturam hesabı bu işlem için yetkili değil.", 403, null, null);

    // "Sağlayıcıda Fatura Yok, Yeniden Gönder", then the resend it opens: the submission job of it.
    private async Task<Guid> OwnerResendsAsync(Seed seed)
    {
        await AgeInvoiceAsync(seed);
        await using (var db = fixture.CreateContext())
            Assert.True((await NewBillingService(db, OpenWrites).ConfirmNoRemoteInvoiceAsync(seed.Tenant.Id, seed.Order.Id, "resend", CancellationToken.None)).Succeeded);
        await using var resend = fixture.CreateContext();
        await resend.PlatformConnections.Where(item => item.Id == seed.Provider.Id).ExecuteUpdateAsync(setters => setters.SetProperty(item => item.SettingsJson, """{"ExternalWritesEnabled":true}"""));
        var version = (await resend.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id)).Version;
        var queued = await NewBillingService(resend, OpenWrites).EnqueueSubmitAsync(seed.Tenant.Id, seed.Invoice.Id, version, $"resend-{Guid.NewGuid():N}", "resend", CancellationToken.None);
        Assert.True(queued.Succeeded, queued.Error?.Message);
        return queued.Value;
    }
}
