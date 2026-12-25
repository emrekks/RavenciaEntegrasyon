using System.Text.Json;
using MarketplaceHub.Api.Invoicing;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Invoicing findings of the 20 Oct 2026 deep audit that need a real database (G1, G18, G19, G36).
[Collection("postgres-integration")]
public sealed partial class PostgreSqlInvoicingDeepAuditTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly Dictionary<string, string?> OpenWrites = new()
    {
        ["FeatureFlags:ExternalWrites"] = "true",
        ["FeatureFlags:InvoiceMarketplaceDeliveryWrites"] = "true"
    };

    [PostgreSqlFact]
    public async Task G1_DeliveryJobOfAnInvoiceBeingCancelledIsBlockedAndSendsNothing()
    {
        var seed = NewSeed("g1-cancel", InvoiceStatus.CancellationPending);
        await SeedAsync(seed);
        try
        {
            var marketplace = new RecordingMarketplace();
            await using (var db = fixture.CreateContext())
            {
                var result = await NewProcessor(db, marketplace).ProcessAsync(seed.Tenant.Id, seed.Marketplace.Id, InvoicingJobTypes.MarketplaceDelivery,
                    DeliveryPayload(seed), "g1-cancel", CancellationToken.None);
                Assert.Equal(JobCompletionKind.Blocked, result.Kind);
                Assert.Equal(InvoiceDeliveryGuardPolicy.InvoiceNotDeliverableCode, result.ErrorCode);
            }

            Assert.Equal(0, marketplace.Calls);
            await using var verification = fixture.CreateContext();
            Assert.Equal(InvoiceStatus.CancellationPending, (await verification.Invoices.SingleAsync(item => item.Id == seed.Invoice.Id)).Status);
            Assert.False(await verification.MarketplaceDeliveryStates.AnyAsync(state => state.InvoiceId == seed.Invoice.Id));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task G1_APackageWhoseLinkIsInRemovalIsNeverSentAgain()
    {
        var seed = NewSeed("g1-revoke", InvoiceStatus.MarketplacePending);
        var state = NewDeliveryState(seed, MarketplaceInvoiceLinkRevocationPolicy.Removed);
        await SeedAsync(seed, db => db.MarketplaceDeliveryStates.Add(state));
        try
        {
            var marketplace = new RecordingMarketplace();
            await using (var db = fixture.CreateContext())
            {
                var result = await NewProcessor(db, marketplace).ProcessAsync(seed.Tenant.Id, seed.Marketplace.Id, InvoicingJobTypes.MarketplaceDelivery,
                    DeliveryPayload(seed), "g1-revoke", CancellationToken.None);
                Assert.Equal(InvoiceDeliveryGuardPolicy.LinkRevocationOpenCode, result.ErrorCode);
            }

            Assert.Equal(0, marketplace.Calls);
            await using var verification = fixture.CreateContext();
            Assert.Equal(MarketplaceInvoiceLinkRevocationPolicy.Removed, (await verification.MarketplaceDeliveryStates.SingleAsync(item => item.Id == state.Id)).Status);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task G1_CancellingAnInvoiceCancelsItsQueuedDeliveriesOnly()
    {
        var seed = NewSeed("g1-queue", InvoiceStatus.Accepted);
        seed.Provider.SettingsJson = JsonSerializer.Serialize(new { ExternalWritesEnabled = true });
        var other = NewInvoice(seed, InvoiceStatus.Accepted);
        var otherOrder = NewOrder(seed.Tenant.Id, seed.Marketplace.Id, "g1-queue-other");
        other.OrderId = otherOrder.Id;
        var pending = NewDeliveryJob(seed, seed.Invoice.Id, "k1", JobStatus.Pending, 1);
        var retrying = NewDeliveryJob(seed, seed.Invoice.Id, "k2", JobStatus.RetryScheduled, 2);
        var leased = NewDeliveryJob(seed, seed.Invoice.Id, "k3", JobStatus.Leased, 3);
        var otherInvoiceJob = NewDeliveryJob(seed, other.Id, "k4", JobStatus.Pending, 4);
        await SeedAsync(seed, db =>
        {
            db.Orders.Add(otherOrder);
            db.Invoices.Add(other);
            db.IntegrationJobs.AddRange(pending, retrying, leased, otherInvoiceJob);
        });
        try
        {
            await using (var db = fixture.CreateContext())
            {
                var queued = await NewBillingService(db, OpenWrites).EnqueueCancellationAsync(seed.Tenant.Id, seed.Invoice.Id, seed.Invoice.Version, "g1-cancel-key", "g1-queue", CancellationToken.None);
                Assert.True(queued.Succeeded, queued.Error?.Message);
            }

            await using var verification = fixture.CreateContext();
            var statuses = await verification.IntegrationJobs.Where(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.MarketplaceDelivery)
                .ToDictionaryAsync(job => job.Id, job => job.Status);
            Assert.Equal(JobStatus.Cancelled, statuses[pending.Id]);
            Assert.Equal(JobStatus.Cancelled, statuses[retrying.Id]);
            // A leased job is the worker's; the delivery itself refuses the invoice once it is being cancelled.
            Assert.Equal(JobStatus.Leased, statuses[leased.Id]);
            Assert.Equal(JobStatus.Pending, statuses[otherInvoiceJob.Id]);
            Assert.Equal(InvoiceStatus.CancellationPending, (await verification.Invoices.SingleAsync(item => item.Id == seed.Invoice.Id)).Status);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task CancellingAnInvoiceToleratesADeliveryJobLeasedWhileItWasBeingCancelled()
    {
        var seed = NewSeed("cancel-leased-meanwhile", InvoiceStatus.Accepted);
        seed.Provider.SettingsJson = JsonSerializer.Serialize(new { ExternalWritesEnabled = true });
        var takenMeanwhile = NewDeliveryJob(seed, seed.Invoice.Id, "k1", JobStatus.Pending, 1);
        var waiting = NewDeliveryJob(seed, seed.Invoice.Id, "k2", JobStatus.RetryScheduled, 2);
        await SeedAsync(seed, db => db.IntegrationJobs.AddRange(takenMeanwhile, waiting));
        try
        {
            var connectionString = Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")!;
            var leaseMeanwhile = new LeaseJobBeforeCancellationSave(fixture, takenMeanwhile.Id);
            await using (var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).AddInterceptors(leaseMeanwhile).Options))
            {
                var queued = await NewBillingService(db, OpenWrites).EnqueueCancellationAsync(seed.Tenant.Id, seed.Invoice.Id, seed.Invoice.Version, "cancel-leased-key", "cancel-leased", CancellationToken.None);
                Assert.True(queued.Succeeded, queued.Error?.Message);
            }

            Assert.True(leaseMeanwhile.Fired);
            await using var verification = fixture.CreateContext();
            Assert.Equal(JobStatus.Leased, (await verification.IntegrationJobs.SingleAsync(job => job.Id == takenMeanwhile.Id)).Status);
            Assert.Equal(JobStatus.Cancelled, (await verification.IntegrationJobs.SingleAsync(job => job.Id == waiting.Id)).Status);
            Assert.Equal(InvoiceStatus.CancellationPending, (await verification.Invoices.SingleAsync(item => item.Id == seed.Invoice.Id)).Status);
            Assert.True(await verification.IntegrationJobs.AnyAsync(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.InvoiceCancellation));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // G-3 (29 Oct 2026): a retried cancellation reads the provider first; an invoice already cancelled there is closed
    // without a second request, and its links are marked for removal.
    [PostgreSqlFact]
    public async Task CancellationReadsTheProviderFirstAndClosesAnInvoiceAlreadyCancelledThere()
    {
        var seed = NewSeed("g3-read-first", InvoiceStatus.CancellationPending);
        var delivered = NewDeliveryState(seed, "CONFIRMED");
        await SeedAsync(seed, db => db.MarketplaceDeliveryStates.Add(delivered));
        try
        {
            var provider = new ScriptedProvider { RemoteStatus = "CANCELLED" };
            await using (var db = fixture.CreateContext())
                Assert.True((await NewProcessor(db, null, provider: provider).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceCancellation, InvoicePayload(seed), "g3-read-first", CancellationToken.None)).Succeeded);

            Assert.Equal(0, provider.CancelCalls);
            await using var verification = fixture.CreateContext();
            Assert.Equal(InvoiceStatus.Cancelled, (await verification.Invoices.SingleAsync(item => item.Id == seed.Invoice.Id)).Status);
            Assert.Equal(InvoiceAdjustmentTracking.RevocationRequiredStatus, (await verification.MarketplaceDeliveryStates.SingleAsync(item => item.Id == delivered.Id)).Status);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // G-3: a refused session, missing access, "not found" or a conflict says nothing about the invoice; the cancellation
    // stays pending and the job is tried again instead of the invoice landing in a final "cancellation refused".
    [PostgreSqlFact]
    public async Task CancellationKeepsWaitingAndRetriesAfterAnAnswerThatIsNotARefusal()
    {
        (AdapterErrorClass Class, string Code, int Status)[] answers =
        [
            (AdapterErrorClass.Authentication, "EFATURAM_ACCESS_TOKEN_REJECTED", 401),
            (AdapterErrorClass.Authentication, "EFATURAM_OPERATION_FORBIDDEN", 403),
            (AdapterErrorClass.NotFound, "EFATURAM_RESOURCE_NOT_FOUND", 404),
            (AdapterErrorClass.BusinessConflict, "EFATURAM_CONFLICT", 409)
        ];
        foreach (var answer in answers)
        {
            var seed = NewSeed($"g3-retry-{answer.Status}", InvoiceStatus.CancellationPending);
            await SeedAsync(seed);
            try
            {
                var provider = new ScriptedProvider { RemoteStatus = "ACCEPTED", CancelError = new(answer.Class, answer.Code, "E-Faturam isteği tamamlanmadı.", answer.Status, null, null) };
                JobExecutionResult result;
                await using (var db = fixture.CreateContext())
                    result = await NewProcessor(db, null, provider: provider).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceCancellation, InvoicePayload(seed), "g3-retry", CancellationToken.None);

                Assert.Equal(JobCompletionKind.Retry, result.Kind);
                Assert.Equal(1, provider.CancelCalls);
                await using var verification = fixture.CreateContext();
                var invoice = await verification.Invoices.SingleAsync(item => item.Id == seed.Invoice.Id);
                Assert.Equal(InvoiceStatus.CancellationPending, invoice.Status);
                Assert.Equal(answer.Code, invoice.LastErrorCode);
            }
            finally
            {
                await DeleteTenantAsync(seed.Tenant.Id);
            }
        }
    }

    // G-3: the provider's own refusal stays a refusal, and the panel can ask for the cancellation again; a pending one
    // only once its job has ended.
    [PostgreSqlFact]
    public async Task ARefusedCancellationCanBeRequestedAgainFromThePanel()
    {
        var seed = NewSeed("g3-request-again", InvoiceStatus.CancellationPending);
        seed.Provider.SettingsJson = JsonSerializer.Serialize(new { ExternalWritesEnabled = true });
        await SeedAsync(seed);
        try
        {
            var provider = new ScriptedProvider { RemoteStatus = "ACCEPTED", CancelError = new(AdapterErrorClass.Validation, "EFATURAM_REQUEST_REJECTED", "E-Faturam isteği reddetti.", 400, null, null) };
            await using (var db = fixture.CreateContext())
                Assert.Equal(JobCompletionKind.Blocked, (await NewProcessor(db, null, provider: provider).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceCancellation, InvoicePayload(seed), "g3-refused", CancellationToken.None)).Kind);

            long version;
            await using (var db = fixture.CreateContext())
            {
                var refused = await db.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id);
                Assert.Equal(InvoiceStatus.CancellationRejected, refused.Status);
                var service = NewBillingService(db, OpenWrites);
                Assert.Contains("CANCEL", (await service.GetAsync(seed.Tenant.Id, seed.Invoice.Id, CancellationToken.None)).Value!.AllowedActions);
                var queued = await service.EnqueueCancellationAsync(seed.Tenant.Id, seed.Invoice.Id, refused.Version, "g3-again", "g3-again", CancellationToken.None);
                Assert.True(queued.Succeeded, queued.Error?.Message);
                version = (await db.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id)).Version;
            }

            await using (var db = fixture.CreateContext())
            {
                Assert.Equal(InvoiceStatus.CancellationPending, (await db.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id)).Status);
                // The new request's job has not run yet: a third request waits for it.
                var whileRunning = await NewBillingService(db, OpenWrites).EnqueueCancellationAsync(seed.Tenant.Id, seed.Invoice.Id, version, "g3-third", "g3-third", CancellationToken.None);
                Assert.Equal("INVOICE_STATE_INVALID", whileRunning.Error?.Code);
                await db.IntegrationJobs.Where(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.InvoiceCancellation)
                    .ExecuteUpdateAsync(setter => setter.SetProperty(job => job.Status, JobStatus.Dead));
                var afterJobEnded = await NewBillingService(db, OpenWrites).EnqueueCancellationAsync(seed.Tenant.Id, seed.Invoice.Id, version, "g3-fourth", "g3-fourth", CancellationToken.None);
                Assert.True(afterJobEnded.Succeeded, afterJobEnded.Error?.Message);
            }
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // G-5 (29 Oct 2026): E-Faturam answers the creation request with 2xx but the answer cannot be read. The invoice may
    // exist: the result is unknown (never "failed"), the UUID the answer carried is kept and the invoice is read by it,
    // and the operator cannot confirm it absent to send it again.
    [PostgreSqlFact]
    public async Task AnUnreadableCreationAnswerKeepsTheUuidAndQueuesAReadInsteadOfFailing()
    {
        const string uuid = "4f1e2d3c-1111-4222-8333-944455566677";
        var seed = NewUnsentSeed("g5-uuid");
        await SeedAsync(seed);
        try
        {
            var provider = new ScriptedProvider
            {
                SubmitResult = new(false, new(uuid, null, uuid, "UNKNOWN", "req-g5"), new(AdapterErrorClass.ContractViolation, InvoiceSubmissionOutcomePolicy.UnreadableAnswerCode, "Yanıt okunamadı.", null, null, "req-g5"), null)
            };
            await using (var db = fixture.CreateContext())
            {
                var result = await NewProcessor(db, UnverifiedRead(), provider: provider).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceSubmit, InvoicePayload(seed), "g5-uuid", CancellationToken.None);
                Assert.Equal("INVOICE_SUBMISSION_OUTCOME_UNKNOWN", result.ErrorCode);
            }

            await using (var verification = fixture.CreateContext())
            {
                var invoice = await verification.Invoices.SingleAsync(item => item.Id == seed.Invoice.Id);
                Assert.Equal(InvoiceStatus.UnknownResult, invoice.Status);
                Assert.Equal(InvoiceSubmissionOutcomePolicy.UnreadableAnswerCode, invoice.LastErrorCode);
                Assert.Equal((uuid, uuid), (invoice.ExternalReference, invoice.EttnUuid));
                var attempt = await verification.InvoiceSubmissionAttempts.SingleAsync(item => item.InvoiceId == seed.Invoice.Id);
                Assert.Equal(("UNKNOWN", uuid), (attempt.Outcome, attempt.ExternalReference));
                Assert.True(await verification.IntegrationJobs.AnyAsync(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.InvoiceReconcile));
            }

            await AgeInvoiceAsync(seed);
            await using var refusal = fixture.CreateContext();
            Assert.False((await NewBillingService(refusal, OpenWrites).ConfirmNoRemoteInvoiceAsync(seed.Tenant.Id, seed.Order.Id, "g5-confirm", CancellationToken.None)).Succeeded);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // VERITABANI-DAGITIM-11: the provider issued the invoice but answered with an ETTN another invoice of the workspace
    // holds. The save is refused by the unique index; the job stops for review at once (no retry), the invoice keeps the
    // provider's reference so it counts as issued, and a second run sends nothing.
    [PostgreSqlFact]
    public async Task AProviderAnswerWithAnEttnAnotherInvoiceHolds_GoesToReviewAndIsNeverSentAgain()
    {
        const string takenEttn = "7a1e2d3c-1111-4222-8333-944455566688";
        var seed = NewUnsentSeed("vd11-ettn");
        var holder = NewInvoice(seed, InvoiceStatus.Cancelled);
        holder.EttnUuid = takenEttn;
        await SeedAsync(seed, db => db.Invoices.Add(holder));
        try
        {
            var provider = new ScriptedProvider { SubmitResult = AdapterResult<InvoiceSubmissionResult>.Success(new("ref-vd11", NextInvoiceNumber(), takenEttn, "ACCEPTED", "req-vd11")) };
            await using (var db = fixture.CreateContext())
            {
                var result = await NewProcessor(db, UnverifiedRead(), provider: provider).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceSubmit, InvoicePayload(seed), "vd11-first", CancellationToken.None);
                Assert.Equal(JobCompletionKind.ManualReview, result.Kind);
                Assert.Equal(InvoiceProviderIdentityConflict.Code, result.ErrorCode);
            }
            await using (var db = fixture.CreateContext())
            {
                var again = await NewProcessor(db, UnverifiedRead(), provider: provider).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceSubmit, InvoicePayload(seed), "vd11-again", CancellationToken.None);
                Assert.False(again.Succeeded);
            }
            Assert.Equal(1, provider.SubmitCalls);

            await using var verification = fixture.CreateContext();
            var invoice = await verification.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id);
            Assert.Equal(InvoiceStatus.ManualReview, invoice.Status);
            Assert.Equal(InvoiceProviderIdentityConflict.Code, invoice.LastErrorCode);
            Assert.Equal("ref-vd11", invoice.ExternalReference);
            Assert.Null(invoice.EttnUuid);
            Assert.Null(invoice.InvoiceNumber);
            var attempt = await verification.InvoiceSubmissionAttempts.AsNoTracking().SingleAsync(item => item.InvoiceId == seed.Invoice.Id);
            Assert.Equal(("SUCCEEDED", "ref-vd11"), (attempt.Outcome, attempt.ExternalReference));
            Assert.False(await verification.IntegrationJobs.AnyAsync(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.InvoiceReconcile));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // G-5: without a UUID nothing can be read yet, and the "no invoice at the provider, send again" confirmation stays shut.
    [PostgreSqlFact]
    public async Task AnUnreadableCreationAnswerWithoutAUuidCannotBeConfirmedAbsent()
    {
        var seed = NewUnsentSeed("g5-no-uuid");
        await SeedAsync(seed);
        try
        {
            var provider = new ScriptedProvider
            {
                SubmitResult = AdapterResult<InvoiceSubmissionResult>.Failure(new(AdapterErrorClass.ContractViolation, InvoiceSubmissionOutcomePolicy.UnreadableAnswerCode, "Yanıt okunamadı.", null, null, null))
            };
            await using (var db = fixture.CreateContext())
                await NewProcessor(db, UnverifiedRead(), provider: provider).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceSubmit, InvoicePayload(seed), "g5-no-uuid", CancellationToken.None);

            await AgeInvoiceAsync(seed);
            await using var db2 = fixture.CreateContext();
            var invoice = await db2.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id);
            Assert.Equal(InvoiceStatus.UnknownResult, invoice.Status);
            Assert.Null(invoice.ExternalReference);
            var confirmed = await NewBillingService(db2, OpenWrites).ConfirmNoRemoteInvoiceAsync(seed.Tenant.Id, seed.Order.Id, "g5-confirm", CancellationToken.None);
            Assert.Equal("INVOICE_PROVIDER_ANSWER_AWAITED", confirmed.Error?.Code);
            Assert.Equal(1, provider.SubmitCalls);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // B14A-04 (audit 6 Dec 2026): E-Faturam's documented 409 insufficient-credit refuses the creation request, so no
    // invoice exists from it. The invoice is a definite refusal with its own reason (not "result unknown"), nothing is
    // retried or read by itself, and the owner's resend carries the same UUID: a provider that did hold an invoice under
    // it would refuse a second one.
    [PostgreSqlFact]
    public async Task B14A04_AnInsufficientCreditRefusalIsDefiniteAndTheOwnersResendKeepsTheUuid()
    {
        var seed = NewUnsentSeed("b14a04-credit");
        seed.Provider.SettingsJson = JsonSerializer.Serialize(new { ExternalWritesEnabled = true });
        await SeedAsync(seed);
        try
        {
            var uuid = InvoiceProviderIdentityPolicy.UuidFor(seed.Invoice.Id).ToString("D");
            var refused = new ScriptedProvider
            {
                SubmitResult = AdapterResult<InvoiceSubmissionResult>.Failure(new(AdapterErrorClass.Validation, InvoiceSubmissionOutcomePolicy.InsufficientCreditCode,
                    "E-Faturam kontör bakiyesi yetersiz.", 409, null, "problem:/etransformation/gateway/insufficient-credit"))
            };
            await using (var db = fixture.CreateContext())
            {
                var result = await NewProcessor(db, UnverifiedRead(), provider: refused).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceSubmit, InvoicePayload(seed), "b14a04", CancellationToken.None);
                Assert.Equal((JobCompletionKind.Blocked, InvoiceSubmissionOutcomePolicy.InsufficientCreditCode), (result.Kind, result.ErrorCode));
            }

            long version;
            await using (var db = fixture.CreateContext())
            {
                var invoice = await db.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id);
                Assert.Equal((InvoiceStatus.Rejected, InvoiceSubmissionOutcomePolicy.InsufficientCreditCode), (invoice.Status, invoice.LastErrorCode));
                Assert.Null(invoice.ExternalReference);
                Assert.Null(invoice.InvoiceNumber);
                var attempt = await db.InvoiceSubmissionAttempts.AsNoTracking().SingleAsync(item => item.InvoiceId == seed.Invoice.Id);
                Assert.Equal(("FAILED", InvoiceSubmissionOutcomePolicy.InsufficientCreditCode, uuid), (attempt.Outcome, attempt.ErrorCode, attempt.ExternalReference));
                // Nothing runs by itself: no status read of an uncertain result, no automatic resend.
                Assert.False(await db.IntegrationJobs.AnyAsync(job => job.TenantId == seed.Tenant.Id));
                Assert.True(InvoiceDeliveryPolicies.CanRetryPreProviderFailure(invoice.Status, invoice.LastErrorCode, invoice.ExternalReference));
                version = invoice.Version;
            }

            await using (var db = fixture.CreateContext())
            {
                var queued = await NewBillingService(db, OpenWrites).EnqueueSubmitAsync(seed.Tenant.Id, seed.Invoice.Id, version, "b14a04-retry", "b14a04-retry", CancellationToken.None);
                Assert.True(queued.Succeeded, queued.Error?.Message);
            }
            var accepted = new ScriptedProvider { SubmitResult = AdapterResult<InvoiceSubmissionResult>.Success(new(uuid, NextInvoiceNumber(), uuid, "10", "req-b14a04")) };
            await using (var db = fixture.CreateContext())
                Assert.True((await NewProcessor(db, UnverifiedRead(), provider: accepted).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceSubmit, InvoicePayload(seed), "b14a04-again", CancellationToken.None)).Succeeded);

            using var sent = JsonDocument.Parse(accepted.LastPayload!);
            Assert.Equal(uuid, sent.RootElement.GetProperty("InvoiceUuid").GetString());
            await using var verification = fixture.CreateContext();
            var attempts = await verification.InvoiceSubmissionAttempts.AsNoTracking().Where(item => item.InvoiceId == seed.Invoice.Id).OrderBy(item => item.AttemptNumber).ToListAsync();
            Assert.Equal([("FAILED", uuid), ("SUCCEEDED", uuid)], attempts.Select(item => (item.Outcome, item.ExternalReference)).ToArray());
            Assert.Equal(InvoiceStatus.Submitted, (await verification.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id)).Status);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // B14A-06 (audit 6 Dec 2026, after review): an earlier attempt that may have created the invoice under the same UUID
    // (result unknown, owner-confirmed absent, or an insufficient-credit refusal) dated it with its own stamp.
    // - Same Istanbul day: the resend keeps that stamp (document and marketplace date agree whichever attempt created it).
    // - An older day: nothing is sent, neither backdated nor with a second date; the invoice waits for the owner with the
    //   reason. His "Sağlayıcıda Fatura Yok" clears the old stamp, and the resend he then starts is dated today: no
    //   backdated invoice, and no loop that keeps sending an old date.
    // After a definite refusal nothing exists and the resend is dated when it is sent, as before.
    [PostgreSqlTheory]
    [InlineData("UNKNOWN", "INVOICE_SUBMISSION_TRANSPORT_UNKNOWN", true, "keep")]
    [InlineData("UNKNOWN", "INVOICE_SUBMISSION_TRANSPORT_UNKNOWN", false, "review")]
    [InlineData("FAILED", "OPERATOR_CONFIRMED_NO_REMOTE_INVOICE", false, "review")]
    [InlineData("FAILED", "EFATURAM_INSUFFICIENT_CREDIT", false, "review")]
    [InlineData("FAILED", "EFATURAM_REQUEST_REJECTED", false, "restamp")]
    public async Task B14A06_AResendUnderAPossiblyUsedUuidIsNeverBackdatedNorDatedTwice(string outcome, string errorCode, bool sameDay, string expected)
    {
        var seed = NewUnsentSeed($"b14a06-{expected}-{errorCode.ToLowerInvariant()[..12]}");
        seed.Provider.SettingsJson = JsonSerializer.Serialize(new { ExternalWritesEnabled = true });
        var now = DateTimeOffset.UtcNow;
        // As a UTC instant: in the first minute of an Istanbul day it is the stamp itself, and Npgsql stores offset 0 only.
        var istanbulMidnight = new DateTimeOffset(now.ToOffset(TimeSpan.FromHours(3)).Date, TimeSpan.FromHours(3)).ToUniversalTime();
        var firstStamp = sameDay ? (now.AddMinutes(-1) > istanbulMidnight ? now.AddMinutes(-1) : istanbulMidnight) : now.AddDays(-2);
        seed.Invoice.IssuedAt = firstStamp;
        var uuid = InvoiceProviderIdentityPolicy.UuidFor(seed.Invoice.Id).ToString("D");
        await SeedAsync(seed, db => db.InvoiceSubmissionAttempts.Add(new InvoiceSubmissionAttempt
        {
            Id = Guid.CreateVersion7(),
            TenantId = seed.Tenant.Id,
            InvoiceId = seed.Invoice.Id,
            AttemptNumber = 1,
            RequestHash = "b14a06-hash",
            Outcome = outcome,
            ErrorCode = errorCode,
            ExternalReference = uuid,
            StartedAt = firstStamp,
            CompletedAt = firstStamp
        }));
        try
        {
            var accepted = new ScriptedProvider { SubmitResult = AdapterResult<InvoiceSubmissionResult>.Success(new(uuid, NextInvoiceNumber(), uuid, "10", "req-b14a06")) };
            JobExecutionResult result;
            await using (var db = fixture.CreateContext())
                result = await NewProcessor(db, UnverifiedRead(), provider: accepted).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceSubmit, InvoicePayload(seed), "b14a06", CancellationToken.None);

            if (expected == "review")
            {
                Assert.Equal((JobCompletionKind.Blocked, InvoiceIssueDatePolicy.ReviewCode(errorCode == InvoiceSubmissionOutcomePolicy.InsufficientCreditCode)), (result.Kind, result.ErrorCode));
                Assert.Equal(0, accepted.SubmitCalls);
                long version;
                await using (var db = fixture.CreateContext())
                {
                    var stopped = await db.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id);
                    Assert.Equal((InvoiceStatus.ManualReview, InvoiceIssueDatePolicy.ReviewCode(errorCode == InvoiceSubmissionOutcomePolicy.InsufficientCreditCode)), (stopped.Status, stopped.LastErrorCode));
                    Assert.True(Math.Abs((stopped.IssuedAt!.Value - firstStamp).TotalMilliseconds) < 1);
                    // Not resendable without the owner's statement.
                    Assert.False(InvoiceDeliveryPolicies.CanRetryPreProviderFailure(stopped.Status, stopped.LastErrorCode, stopped.ExternalReference));
                }
                await AgeInvoiceAsync(seed);
                await using (var db = fixture.CreateContext())
                {
                    var confirmed = await NewBillingService(db, OpenWrites).ConfirmNoRemoteInvoiceAsync(seed.Tenant.Id, seed.Order.Id, "b14a06-confirm", CancellationToken.None);
                    Assert.True(confirmed.Succeeded, confirmed.Error?.Message);
                }
                await using (var db = fixture.CreateContext())
                {
                    var cleared = await db.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id);
                    Assert.Null(cleared.IssuedAt);
                    version = cleared.Version;
                }
                await using (var db = fixture.CreateContext())
                {
                    var queued = await NewBillingService(db, OpenWrites).EnqueueSubmitAsync(seed.Tenant.Id, seed.Invoice.Id, version, "b14a06-resend", "b14a06-resend", CancellationToken.None);
                    Assert.True(queued.Succeeded, queued.Error?.Message);
                }
                await using (var db = fixture.CreateContext())
                    Assert.True((await NewProcessor(db, UnverifiedRead(), provider: accepted).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceSubmit, InvoicePayload(seed), "b14a06-again", CancellationToken.None)).Succeeded);
            }
            else
                Assert.True(result.Succeeded, result.ErrorCode);

            Assert.Equal(1, accepted.SubmitCalls);
            await using var verification = fixture.CreateContext();
            var issuedAt = (await verification.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id)).IssuedAt!.Value;
            using var sent = JsonDocument.Parse(accepted.LastPayload!);
            var sentIssuedAt = DateTimeOffset.Parse(sent.RootElement.GetProperty("IssuedAt").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
            Assert.True(Math.Abs((sentIssuedAt - issuedAt).TotalMilliseconds) < 1, $"sent {sentIssuedAt:O}, stored {issuedAt:O}");
            if (expected == "keep") Assert.True(Math.Abs((issuedAt - firstStamp).TotalMilliseconds) < 1, $"issuedAt {issuedAt:O}");
            // Never the old day: what goes out is dated today.
            else Assert.True(issuedAt >= now.AddSeconds(-1), $"issuedAt {issuedAt:O}");
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // B14A-06 (second review): the owner confirms "Sağlayıcıda Fatura Yok" while the result is still being read (not yet in
    // the older-day review): the stamp of the earlier day goes at once, so the resend is dated today without a second
    // review. If the owner was wrong (the earlier attempt did issue it), the resend meets the taken UUID (409, unknown),
    // the read finds the invoice, and as no read carries its issue date the invoice goes to the owner with the date
    // unverified: nothing is fetched or delivered with a possibly wrong date.
    [PostgreSqlFact]
    public async Task B14A06_AConfirmationClearsAnOldStampAndAnInvoiceFoundAfterTheResendWaitsForItsDate()
    {
        var seed = NewUnsentSeed("b14a06-found-after-resend");
        seed.Provider.SettingsJson = JsonSerializer.Serialize(new { ExternalWritesEnabled = true });
        var firstStamp = DateTimeOffset.UtcNow.AddDays(-2);
        seed.Invoice.Status = InvoiceStatus.UnknownResult;
        seed.Invoice.LastErrorCode = InvoiceProviderIdentityPolicy.NotFoundAtProviderCode;
        seed.Invoice.IssuedAt = firstStamp;
        var uuid = InvoiceProviderIdentityPolicy.UuidFor(seed.Invoice.Id).ToString("D");
        await SeedAsync(seed, db => db.InvoiceSubmissionAttempts.Add(new InvoiceSubmissionAttempt
        {
            Id = Guid.CreateVersion7(),
            TenantId = seed.Tenant.Id,
            InvoiceId = seed.Invoice.Id,
            AttemptNumber = 1,
            RequestHash = "b14a06-found",
            Outcome = "UNKNOWN",
            ErrorCode = "INVOICE_SUBMISSION_TRANSPORT_UNKNOWN",
            ExternalReference = uuid,
            StartedAt = firstStamp,
            CompletedAt = firstStamp
        }));
        try
        {
            await AgeInvoiceAsync(seed);
            long version;
            await using (var db = fixture.CreateContext())
                Assert.True((await NewBillingService(db, OpenWrites).ConfirmNoRemoteInvoiceAsync(seed.Tenant.Id, seed.Order.Id, "b14a06-found", CancellationToken.None)).Succeeded);
            await using (var db = fixture.CreateContext())
            {
                var confirmed = await db.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id);
                Assert.Null(confirmed.IssuedAt);
                version = confirmed.Version;
            }
            await using (var db = fixture.CreateContext())
                Assert.True((await NewBillingService(db, OpenWrites).EnqueueSubmitAsync(seed.Tenant.Id, seed.Invoice.Id, version, "b14a06-found", "b14a06-found", CancellationToken.None)).Succeeded);

            // The resend goes today (no second review) and meets the UUID the first attempt took: unknown.
            var provider = new ScriptedProvider
            {
                SubmitResult = AdapterResult<InvoiceSubmissionResult>.Failure(new(AdapterErrorClass.BusinessConflict, "EFATURAM_CONFLICT", "E-Faturam aynı işleme ilişkin çakışma bildirdi.", 409, null, "problem:/etransformation/gateway/invoice-id-already-exists"))
            };
            await using (var db = fixture.CreateContext())
                Assert.Equal("INVOICE_SUBMISSION_OUTCOME_UNKNOWN", (await NewProcessor(db, UnverifiedRead(), provider: provider).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceSubmit, InvoicePayload(seed), "b14a06-resend", CancellationToken.None)).ErrorCode);
            Assert.Equal(1, provider.SubmitCalls);
            using (var sent = JsonDocument.Parse(provider.LastPayload!))
                Assert.True(DateTimeOffset.Parse(sent.RootElement.GetProperty("IssuedAt").GetString()!, System.Globalization.CultureInfo.InvariantCulture) > DateTimeOffset.UtcNow.AddMinutes(-5));

            // The queued read finds the invoice under the UUID.
            await using (var db = fixture.CreateContext())
            {
                var read = await db.IntegrationJobs.AsNoTracking().OrderByDescending(job => job.CreatedAt)
                    .FirstAsync(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.InvoiceReconcile && job.Status == JobStatus.Pending);
                var result = await NewProcessor(db, null, OpenWrites, provider).ProcessAsync(read.TenantId, read.ConnectionId, read.JobType, read.PayloadJson, read.CorrelationId, CancellationToken.None);
                Assert.Equal((JobCompletionKind.ManualReview, InvoiceIssueDatePolicy.IssueDateUnverifiedCode), (result.Kind, result.ErrorCode));
            }

            await using var verification = fixture.CreateContext();
            var found = await verification.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id);
            Assert.Equal((InvoiceStatus.ManualReview, InvoiceIssueDatePolicy.IssueDateUnverifiedCode, uuid), (found.Status, found.LastErrorCode, found.ExternalReference));
            // The owner is told at once (the bell's review notice; the reason says the marketplace upload time keeps running).
            Assert.True(await verification.PanelNotifications.AnyAsync(item => item.TenantId == seed.Tenant.Id
                && item.ClientKey.StartsWith(InvoiceProblemNoticePolicy.KeyStem(seed.Invoice.Id, InvoiceProblemNoticePolicy.State.ReviewRequired))));
            Assert.Contains("yükleme süresi", InvoiceProblemNoticePolicy.Reason(InvoiceIssueDatePolicy.IssueDateUnverifiedCode), StringComparison.Ordinal);
            Assert.False(await verification.IntegrationJobs.AnyAsync(job => job.TenantId == seed.Tenant.Id
                && (job.JobType == InvoicingJobTypes.InvoiceDocumentFetch || job.JobType == InvoicingJobTypes.MarketplaceDelivery)));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // An invoice in Submitting on a Pazarama order that the provider has not seen yet.
    private Seed NewUnsentSeed(string code)
    {
        var seed = NewSeed(code, InvoiceStatus.Submitting, "PAZARAMA");
        seed.Invoice.ExternalReference = null;
        seed.Invoice.InvoiceNumber = null;
        // An e-Archive names the package's carrier and shipping date.
        seed.Invoice.PackageId = seed.Package.Id;
        return seed;
    }

    // Pazarama answers every read before a write with UNVERIFIED.
    private static RecordingMarketplace UnverifiedRead() => new()
    {
        Status = AdapterResult<InvoiceDeliveryStatus>.Success(new("read", MarketplaceInvoiceStatePolicy.Unverified, IsTerminal: true))
    };

    // The confirmation waits two minutes after the last change; the test moves the change back instead of waiting.
    private async Task AgeInvoiceAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        await db.Invoices.Where(item => item.Id == seed.Invoice.Id).ExecuteUpdateAsync(setter => setter.SetProperty(item => item.UpdatedAt, fixture.Now.AddMinutes(-10)));
        await db.IntegrationJobs.Where(job => job.TenantId == seed.Tenant.Id).ExecuteUpdateAsync(setter => setter.SetProperty(job => job.Status, JobStatus.Succeeded));
    }

    // A worker leases the job between the cancellation's read of the waiting deliveries and its save.
    private sealed class LeaseJobBeforeCancellationSave(PostgreSqlTenantIsolationFixture fixture, Guid jobId) : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public bool Fired { get; private set; }

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Fired && eventData.Context!.ChangeTracker.Entries<IntegrationJob>().Any(entry => entry.Entity.Id == jobId && entry.Entity.Status == JobStatus.Cancelled))
            {
                Fired = true;
                await using var worker = fixture.CreateContext();
                await worker.IntegrationJobs.Where(job => job.Id == jobId).ExecuteUpdateAsync(setters => setters
                    .SetProperty(job => job.Status, JobStatus.Leased)
                    .SetProperty(job => job.Version, job => job.Version + 1), cancellationToken);
            }
            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    [PostgreSqlFact]
    public async Task G1_ACancellationReadFromTheProviderCancelsQueuedDeliveries()
    {
        var seed = NewSeed("g1-recon", InvoiceStatus.CancellationPending);
        var state = NewDeliveryState(seed, "CONFIRMED");
        var pending = NewDeliveryJob(seed, seed.Invoice.Id, "k1", JobStatus.Pending, 1);
        await SeedAsync(seed, db => { db.MarketplaceDeliveryStates.Add(state); db.IntegrationJobs.Add(pending); });
        try
        {
            await using (var db = fixture.CreateContext())
                Assert.Equal(JobCompletionKind.Succeeded, (await NewProcessor(db, null, provider: new CancelledProvider()).ProcessAsync(seed.Tenant.Id, seed.Provider.Id,
                    InvoicingJobTypes.InvoiceReconcile, $"{{\"invoiceId\":\"{seed.Invoice.Id}\"}}", "g1-recon", CancellationToken.None)).Kind);

            await using var verification = fixture.CreateContext();
            Assert.Equal(MarketplaceInvoiceLinkRevocationPolicy.Required, (await verification.MarketplaceDeliveryStates.SingleAsync(item => item.Id == state.Id)).Status);
            Assert.Equal(JobStatus.Cancelled, (await verification.IntegrationJobs.SingleAsync(job => job.Id == pending.Id)).Status);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task G19_DueScanSetsTheIssuingDeadlineOfADraftMadeBeforeDelivery()
    {
        var seed = NewSeed("g19-due", InvoiceStatus.Ready);
        seed.Invoice.ExternalReference = null;
        seed.Invoice.InvoiceNumber = null;
        seed.Invoice.DueAt = null;
        seed.Package.StatusOccurredAt = fixture.Now.AddDays(-(DashboardMetricPolicy.InvoiceDueDays + 1));
        await SeedAsync(seed);
        try
        {
            await using (var db = fixture.CreateContext())
                Assert.Equal(JobCompletionKind.Succeeded, (await NewProcessor(db, null).ProcessAsync(seed.Tenant.Id, null, InvoicingJobTypes.InvoiceDueScan, "{}", "g19-due", CancellationToken.None)).Kind);

            await using var verification = fixture.CreateContext();
            var invoice = await verification.Invoices.SingleAsync(item => item.Id == seed.Invoice.Id);
            Assert.NotNull(invoice.DueAt);
            // The database keeps microseconds; the seed's clock has finer ticks.
            Assert.True(Math.Abs((seed.Package.StatusOccurredAt.AddDays(DashboardMetricPolicy.InvoiceDueDays) - invoice.DueAt.Value).TotalMilliseconds) < 1);
            // DueAt is derived: the operator's If-Match stays valid.
            Assert.Equal(seed.Invoice.Version, invoice.Version);
            Assert.True(await verification.OperationalIssues.AnyAsync(issue => issue.TenantId == seed.Tenant.Id && issue.DedupeKey == $"invoice-due:{seed.Invoice.Id:N}"));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task G36_TwoHepsiburadaChecksAtOnceAnswerConflictInsteadOfServerError()
    {
        var seed = NewSeed("g36-race", InvoiceStatus.Cancelled, "HEPSIBURADA");
        seed.Invoice.SequencePurpose = "REPLACED";
        var state = NewDeliveryState(seed, "CONFIRMED");
        await SeedAsync(seed, db => db.MarketplaceDeliveryStates.Add(state));
        try
        {
            await using (var db = fixture.CreateContext())
            {
                var tracked = await db.Invoices.SingleAsync(item => item.Id == seed.Invoice.Id);
                await InvoiceAdjustmentTracking.MarkLinkRevocationRequiredAsync(db, tracked, fixture.Now, CancellationToken.None);
                await db.SaveChangesAsync();
            }

            var marketplace = new RecordingMarketplace { Status = AdapterResult<InvoiceDeliveryStatus>.Success(new(seed.Package.ExternalPackageId, "NOT_INVOICED", true)) };
            ServiceResult<MarketplaceLinkRevocationView>? concurrent = null;
            // While the first check reads the package, a second check (another tab) finishes the same removal.
            marketplace.OnFirstQuery = async () =>
            {
                await using var other = fixture.CreateContext();
                concurrent = await NewBillingService(other, new Dictionary<string, string?>(), marketplace).RevokeMarketplaceLinkAsync(seed.Tenant.Id, seed.Invoice.Id, state.Id, "tab-2", "g36-race", CancellationToken.None);
            };
            await using (var db = fixture.CreateContext())
            {
                var first = await NewBillingService(db, new Dictionary<string, string?>(), marketplace).RevokeMarketplaceLinkAsync(seed.Tenant.Id, seed.Invoice.Id, state.Id, "tab-1", "g36-race", CancellationToken.None);
                Assert.Equal("INVOICE_LINK_REVOCATION_RUNNING", first.Error?.Code);
                Assert.Equal(409, first.Error?.Status);
            }

            Assert.True(concurrent?.Succeeded, concurrent?.Error?.Message);
            await using var verification = fixture.CreateContext();
            Assert.Equal(MarketplaceInvoiceLinkRevocationPolicy.Removed, (await verification.MarketplaceDeliveryStates.SingleAsync(item => item.Id == state.Id)).Status);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // Item 20: a submission whose answer was lost is settled by reading the UUID its attempt sent, never by sending again.
    [PostgreSqlTheory]
    [InlineData(10, "NOT_FOUND")]
    [InlineData(1, "NOT_FOUND")]
    [InlineData(10, "ACCEPTED")]
    public async Task Uuid_UncertainSubmissionIsOnlyReadByItsUuidAndNeverSentAgain(int minutesSinceSend, string providerAnswer)
    {
        var seed = NewSeed($"uuid-{providerAnswer.ToLowerInvariant()}-{minutesSinceSend}", InvoiceStatus.UnknownResult);
        seed.Invoice.ExternalReference = null;
        seed.Invoice.InvoiceNumber = null;
        seed.Invoice.LastErrorCode = "INVOICE_SUBMISSION_TRANSPORT_UNKNOWN";
        var uuid = InvoiceProviderIdentityPolicy.UuidFor(seed.Invoice.Id).ToString("D");
        var attempt = new InvoiceSubmissionAttempt
        {
            Id = Guid.CreateVersion7(),
            TenantId = seed.Tenant.Id,
            InvoiceId = seed.Invoice.Id,
            AttemptNumber = 1,
            RequestHash = "uuid-hash",
            Outcome = "UNKNOWN",
            ErrorCode = "INVOICE_SUBMISSION_TRANSPORT_UNKNOWN",
            ExternalReference = uuid,
            StartedAt = fixture.Now.AddMinutes(-minutesSinceSend),
            CompletedAt = fixture.Now.AddMinutes(-minutesSinceSend)
        };
        await SeedAsync(seed, db => db.InvoiceSubmissionAttempts.Add(attempt));
        try
        {
            var provider = new UuidReadingProvider { Found = providerAnswer == "ACCEPTED" };
            await using (var db = fixture.CreateContext())
            {
                var result = await NewProcessor(db, null, OpenWrites, provider).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceReconcile,
                    InvoicePayload(seed), $"uuid-{minutesSinceSend}", CancellationToken.None);
                // A "not found" right after the send is read again later; one after the settle delay closes the read.
                Assert.Equal(providerAnswer == "NOT_FOUND" && minutesSinceSend < 5 ? JobCompletionKind.Retry : JobCompletionKind.Succeeded, result.Kind);
            }

            // Only GETs by the attempt's UUID; no POST.
            Assert.Equal(0, provider.SubmitCalls);
            Assert.NotEmpty(provider.ReadUuids);
            Assert.All(provider.ReadUuids, read => Assert.Equal(uuid, read));
            await using var verification = fixture.CreateContext();
            var stored = await verification.Invoices.SingleAsync(item => item.Id == seed.Invoice.Id);
            Assert.False(await verification.IntegrationJobs.AnyAsync(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.InvoiceSubmit));
            if (providerAnswer == "ACCEPTED")
            {
                Assert.Equal(uuid, stored.ExternalReference);
                Assert.Equal(InvoiceStatus.Accepted, stored.Status);
            }
            else
            {
                // Not issued, but a new submission still waits for the operator: the invoice stays uncertain.
                Assert.Equal(InvoiceStatus.UnknownResult, stored.Status);
                Assert.Null(stored.ExternalReference);
                Assert.Equal(minutesSinceSend < 5 ? "INVOICE_SUBMISSION_TRANSPORT_UNKNOWN" : InvoiceProviderIdentityPolicy.NotFoundAtProviderCode, stored.LastErrorCode);
            }
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // Scan D-2 (13 Nov 2026): on a provider connection that was seen to keep its own reference instead of our UUID,
    // "not found by UUID" is no sign the invoice was not issued: it stays uncertain under a code that says so.
    [PostgreSqlFact]
    public async Task Uuid_NotFoundOnAConnectionThatKeepsItsOwnReference_IsNotReadAsNotIssued()
    {
        var seed = NewSeed("uuid-not-honoured", InvoiceStatus.UnknownResult);
        seed.Invoice.ExternalReference = null;
        seed.Invoice.InvoiceNumber = null;
        seed.Invoice.LastErrorCode = "INVOICE_SUBMISSION_TRANSPORT_UNKNOWN";
        var uuid = InvoiceProviderIdentityPolicy.UuidFor(seed.Invoice.Id).ToString("D");
        await SeedAsync(seed, db =>
        {
            db.InvoiceSubmissionAttempts.Add(new InvoiceSubmissionAttempt { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, InvoiceId = seed.Invoice.Id, AttemptNumber = 1, RequestHash = "uuid-hash", Outcome = "UNKNOWN", ErrorCode = "INVOICE_SUBMISSION_TRANSPORT_UNKNOWN", ExternalReference = uuid, StartedAt = fixture.Now.AddMinutes(-10), CompletedAt = fixture.Now.AddMinutes(-10) });
            db.OperationalIssues.Add(new OperationalIssue { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, DedupeKey = InvoiceProviderIdentityPolicy.UuidMismatchIssueKey(seed.Provider.Id), Code = InvoiceProviderIdentityPolicy.UuidMismatchIssueCode, Summary = "uyuşmazlık", Status = IssueStatus.Open, FirstSeenAt = fixture.Now, LastSeenAt = fixture.Now, OccurrenceCount = 1 });
        });
        try
        {
            var provider = new UuidReadingProvider { Found = false };
            await using (var db = fixture.CreateContext())
                await NewProcessor(db, null, OpenWrites, provider).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceReconcile, InvoicePayload(seed), "uuid-not-honoured", CancellationToken.None);

            Assert.Equal(0, provider.SubmitCalls);
            await using var verification = fixture.CreateContext();
            var stored = await verification.Invoices.SingleAsync(item => item.Id == seed.Invoice.Id);
            Assert.Equal(InvoiceStatus.UnknownResult, stored.Status);
            Assert.Equal(InvoiceProviderIdentityPolicy.UuidNotHonouredCode, stored.LastErrorCode);

            // The resend opens only on the statement that the portal was searched by the order number.
            await AgeInvoiceAsync(seed);
            await using (var refusal = fixture.CreateContext())
            {
                var withoutSearch = await NewBillingService(refusal, OpenWrites).ConfirmNoRemoteInvoiceAsync(seed.Tenant.Id, seed.Order.Id, "d2-confirm", CancellationToken.None);
                Assert.Equal((InvoiceProviderIdentityPolicy.OrderNumberSearchRequiredCode, 409), (withoutSearch.Error?.Code, withoutSearch.Error?.Status));
            }
            await using (var confirm = fixture.CreateContext())
            {
                var searched = await NewBillingService(confirm, OpenWrites).ConfirmNoRemoteInvoiceAsync(seed.Tenant.Id, seed.Order.Id, "d2-confirm-2", CancellationToken.None, searchedByOrderNumber: true);
                Assert.True(searched.Succeeded, searched.Error?.Message);
            }
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // O8 (2 Nov 2026): after a refused cancellation, a second request the provider answers "pending" gets its own
    // reconcile; the first request's reconcile no longer blocks it.
    [PostgreSqlFact]
    public async Task ASecondCancellationRequestAnsweredPendingIsReconciledAgain()
    {
        var seed = NewSeed("o8-cancel-again", InvoiceStatus.CancellationPending);
        await SeedAsync(seed);
        try
        {
            var provider = new ScriptedProvider { RemoteStatus = "ACCEPTED" };
            await using (var db = fixture.CreateContext())
                Assert.True((await NewProcessor(db, null, provider: provider).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceCancellation, InvoicePayload(seed), "o8-first-request", CancellationToken.None)).Succeeded);
            await using (var db = fixture.CreateContext())
            {
                // The first reconcile ran and the provider refused that cancellation; the panel asks again.
                await db.IntegrationJobs.Where(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.InvoiceReconcile)
                    .ExecuteUpdateAsync(setter => setter.SetProperty(job => job.Status, JobStatus.Succeeded));
                await db.Invoices.Where(item => item.Id == seed.Invoice.Id).ExecuteUpdateAsync(setter => setter.SetProperty(item => item.Status, InvoiceStatus.CancellationPending));
            }
            await using (var db = fixture.CreateContext())
                Assert.True((await NewProcessor(db, null, provider: provider).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceCancellation, InvoicePayload(seed), "o8-second-request", CancellationToken.None)).Succeeded);
            // A retry of the second request's job adds nothing.
            await using (var db = fixture.CreateContext())
                Assert.True((await NewProcessor(db, null, provider: provider).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceCancellation, InvoicePayload(seed), "o8-second-request", CancellationToken.None)).Succeeded);

            await using var verification = fixture.CreateContext();
            var reconciles = await verification.IntegrationJobs.Where(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.InvoiceReconcile).ToListAsync();
            Assert.Equal(2, reconciles.Count);
            Assert.Single(reconciles, job => job.Status == JobStatus.Pending);
            Assert.Equal(InvoiceStatus.CancellationPending, (await verification.Invoices.SingleAsync(item => item.Id == seed.Invoice.Id)).Status);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // Y4 (2 Nov 2026): an issued invoice whose document fetch ended in review (DAP2026000000006's case: MarketplaceFailed,
    // no document, a read-only REVOKED state, the after-acceptance fetch in MANUAL_REVIEW) is fetched again by the scan
    // under a new key, counted, and offered for a manual retry once the attempts are used up. Nothing is issued.
    [PostgreSqlFact]
    public async Task AnIssuedInvoiceWithoutItsDocumentIsFetchedAgainThenOfferedForAManualRetry()
    {
        var seed = NewSeed("y4-retry", InvoiceStatus.MarketplaceFailed, "HEPSIBURADA");
        seed.Invoice.LastErrorCode = InvoiceDeliveryRecoveryPolicy.DocumentMissingNotDeliveredErrorCode;
        var observation = NewDeliveryState(seed, "REVOKED");
        observation.ExternalIdempotencyKey = $"{InvoiceDeliveryRecoveryPolicy.ObservationOnlyStateKeyPrefix}{seed.Invoice.Id:N}";
        var oldFetchPayload = JsonSerializer.Serialize(new { invoiceId = seed.Invoice.Id });
        var oldFetch = new IntegrationJob
        {
            Id = Guid.CreateVersion7(),
            TenantId = seed.Tenant.Id,
            ConnectionId = seed.Provider.Id,
            JobType = InvoicingJobTypes.InvoiceDocumentFetch,
            PayloadJson = oldFetchPayload,
            PayloadVersion = 1,
            PayloadHash = "y4-old",
            JobDedupKey = $"{InvoicingJobTypes.InvoiceDocumentFetch}:{seed.Invoice.Id}:after-acceptance",
            EffectIdempotencyKey = $"{InvoicingJobTypes.InvoiceDocumentFetch}:{seed.Invoice.Id}:after-acceptance",
            Status = JobStatus.ManualReview,
            AvailableAt = fixture.Now.AddDays(-1),
            CorrelationId = "y4-old",
            CreatedAt = fixture.Now.AddDays(-1),
            Version = 1
        }.Stamped();
        await SeedAsync(seed, db => { db.MarketplaceDeliveryStates.Add(observation); db.IntegrationJobs.Add(oldFetch); });
        try
        {
            await using (var db = fixture.CreateContext())
            {
                var view = (await NewBillingService(db, OpenWrites).GetAsync(seed.Tenant.Id, seed.Invoice.Id, CancellationToken.None)).Value!;
                Assert.Equal(InvoiceDeliveryAutoRetryPolicy.Scheduled, view.DeliveryRetry?.State);
                Assert.Equal("FETCH_DOCUMENT", view.DeliveryRetry?.Need);
                Assert.Contains(InvoiceJobCommands.RetryDeliveryAction, view.AllowedActions);
            }

            await using (var db = fixture.CreateContext())
                Assert.True((await NewProcessor(db, null).ProcessAsync(seed.Tenant.Id, null, InvoicingJobTypes.InvoiceDueScan, "{}", "y4-scan", CancellationToken.None)).Succeeded);
            // The fetch it queued is waiting: the next scan adds nothing.
            await using (var db = fixture.CreateContext())
                Assert.True((await NewProcessor(db, null).ProcessAsync(seed.Tenant.Id, null, InvoicingJobTypes.InvoiceDueScan, "{}", "y4-scan-again", CancellationToken.None)).Succeeded);

            await using (var db = fixture.CreateContext())
            {
                var fetches = await db.IntegrationJobs.AsNoTracking().Where(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.InvoiceDocumentFetch && job.Id != oldFetch.Id).ToListAsync();
                var fetch = Assert.Single(fetches);
                Assert.StartsWith($"{InvoicingJobTypes.InvoiceDocumentFetch}:{seed.Invoice.Id}:delivery-retry:1:", fetch.JobDedupKey, StringComparison.Ordinal);
                Assert.Equal(seed.Provider.Id, fetch.ConnectionId);
                Assert.StartsWith("delivery-retry:1:", InvoiceDeliveryRetryReader.ReadRetryKey(fetch.PayloadJson), StringComparison.Ordinal);
                var invoice = await db.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id);
                Assert.Equal(1, invoice.DeliveryRetryAttempts);
                // Owner rule 4 (5 Nov 2026): the next attempt waits 15 minutes after the first.
                Assert.InRange(invoice.DeliveryRetryNextAt!.Value, DateTimeOffset.UtcNow.AddMinutes(10), DateTimeOffset.UtcNow.AddMinutes(16));
                Assert.Equal(InvoiceStatus.MarketplaceFailed, invoice.Status);
                Assert.False(await db.IntegrationJobs.AnyAsync(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.InvoiceSubmit));
                Assert.DoesNotContain(InvoiceJobCommands.RetryDeliveryAction, (await NewBillingService(db, OpenWrites).GetAsync(seed.Tenant.Id, seed.Invoice.Id, CancellationToken.None)).Value!.AllowedActions);

                // That fetch failed too and the attempts are used up.
                await db.IntegrationJobs.Where(job => job.Id == fetch.Id).ExecuteUpdateAsync(setter => setter.SetProperty(job => job.Status, JobStatus.ManualReview));
                await db.Invoices.Where(item => item.Id == seed.Invoice.Id).ExecuteUpdateAsync(setter => setter
                    .SetProperty(item => item.DeliveryRetryAttempts, InvoiceDeliveryAutoRetryPolicy.MaxAttempts)
                    .SetProperty(item => item.DeliveryRetryNextAt, (DateTimeOffset?)null));
            }

            await using (var db = fixture.CreateContext())
            {
                var service = NewBillingService(db, OpenWrites);
                var view = (await service.GetAsync(seed.Tenant.Id, seed.Invoice.Id, CancellationToken.None)).Value!;
                Assert.Equal(InvoiceDeliveryAutoRetryPolicy.Exhausted, view.DeliveryRetry?.State);
                Assert.Contains(InvoiceJobCommands.RetryDeliveryAction, view.AllowedActions);
                var manual = await service.RetryDeliveryAsync(seed.Tenant.Id, seed.Invoice.Id, "y4-manual", "y4-manual", CancellationToken.None);
                Assert.True(manual.Succeeded, manual.Error?.Message);
                // The same request again answers the same job.
                Assert.Equal(manual.Value, (await service.RetryDeliveryAsync(seed.Tenant.Id, seed.Invoice.Id, "y4-manual", "y4-manual", CancellationToken.None)).Value);
                Assert.Equal(InvoiceDeliveryAutoRetryPolicy.AlreadyRunningCode, (await service.RetryDeliveryAsync(seed.Tenant.Id, seed.Invoice.Id, "y4-manual-2", "y4-manual-2", CancellationToken.None)).Error?.Code);
            }

            await using var verification = fixture.CreateContext();
            var manualJob = await verification.IntegrationJobs.SingleAsync(job => job.TenantId == seed.Tenant.Id && job.JobDedupKey == $"{InvoicingJobTypes.InvoiceDocumentFetch}:{seed.Invoice.Id}:delivery-retry:manual:y4-manual");
            Assert.Equal("user", manualJob.TriggerType);
            var reset = await verification.Invoices.SingleAsync(item => item.Id == seed.Invoice.Id);
            Assert.Equal(0, reset.DeliveryRetryAttempts);
            Assert.InRange(reset.DeliveryRetryNextAt!.Value, DateTimeOffset.UtcNow.AddMinutes(10), DateTimeOffset.UtcNow.AddMinutes(16));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // Two "Tekrar Gönder" requests at the same moment queue one job: the second waits for the first and gets 409.
    [PostgreSqlFact]
    public async Task TwoConcurrentOwnerRetriesQueueOneJob()
    {
        var seed = NewSeed("retry-race", InvoiceStatus.MarketplaceFailed, "HEPSIBURADA");
        seed.Invoice.LastErrorCode = InvoiceDeliveryRecoveryPolicy.DocumentMissingNotDeliveredErrorCode;
        seed.Invoice.DeliveryRetryAttempts = InvoiceDeliveryAutoRetryPolicy.MaxAttempts;
        var observation = NewDeliveryState(seed, "REVOKED");
        observation.ExternalIdempotencyKey = $"{InvoiceDeliveryRecoveryPolicy.ObservationOnlyStateKeyPrefix}{seed.Invoice.Id:N}";
        await SeedAsync(seed, db => db.MarketplaceDeliveryStates.Add(observation));
        try
        {
            // A third session holds the invoice row while both requests start, so they read and write at the same time.
            await using var holder = fixture.CreateContext();
            await using var hold = await holder.Database.BeginTransactionAsync();
            await holder.Database.ExecuteSqlInterpolatedAsync($"""SELECT 1 FROM billing.invoices WHERE "Id" = {seed.Invoice.Id} FOR UPDATE""");
            await using var first = fixture.CreateContext();
            await using var second = fixture.CreateContext();
            var backends = new[] { await BackendOfAsync(first), await BackendOfAsync(second) };
            var requests = new[]
            {
                Task.Run(() => NewBillingService(first, OpenWrites).RetryDeliveryAsync(seed.Tenant.Id, seed.Invoice.Id, "race-a", "race-a", CancellationToken.None)),
                Task.Run(() => NewBillingService(second, OpenWrites).RetryDeliveryAsync(seed.Tenant.Id, seed.Invoice.Id, "race-b", "race-b", CancellationToken.None))
            };
            await UntilBothWaitForALockAsync(backends, requests);
            await hold.RollbackAsync();
            var results = await Task.WhenAll(requests);

            Assert.Single(results, result => result.Succeeded);
            var refused = Assert.Single(results, result => !result.Succeeded);
            Assert.Equal(InvoiceDeliveryAutoRetryPolicy.AlreadyRunningCode, refused.Error?.Code);
            Assert.Equal(409, refused.Error?.Status);
            await using var verification = fixture.CreateContext();
            Assert.Equal(1, await verification.IntegrationJobs.CountAsync(job => job.TenantId == seed.Tenant.Id
                && (job.JobType == InvoicingJobTypes.InvoiceDocumentFetch || job.JobType == InvoicingJobTypes.MarketplaceDelivery)));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // The server process of a context; the opened connection stays the context's own until it is disposed.
    private static async Task<int> BackendOfAsync(AppDbContext db)
    {
        await db.Database.OpenConnectionAsync();
        return await db.Database.SqlQuery<int>($"""SELECT pg_backend_pid() AS "Value" """).SingleAsync();
    }

    // Until both requests wait for a lock (the held invoice row): only then do they really meet. One that ended or never
    // got there fails the test instead of letting it pass without a race.
    private async Task UntilBothWaitForALockAsync(int[] backends, Task[] requests)
    {
        await using var watcher = fixture.CreateContext();
        for (var until = DateTime.UtcNow.AddSeconds(30); DateTime.UtcNow < until; await Task.Delay(25))
        {
            Assert.DoesNotContain(requests, request => request.IsCompleted);
            if (await watcher.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM pg_stat_activity WHERE pid = ANY({backends}) AND wait_event_type = 'Lock'""").SingleAsync() == backends.Length) return;
        }
        Assert.Fail("The two requests did not both wait for the held invoice row.");
    }

    // A delivery that may have reached the marketplace is never retried from here.
    [PostgreSqlFact]
    public async Task ADeliveryThatStartedIsNotRetriedByTheScan()
    {
        var seed = NewSeed("y4-started", InvoiceStatus.MarketplaceFailed);
        await SeedAsync(seed, db => db.MarketplaceDeliveryStates.Add(NewDeliveryState(seed, "STARTED")));
        try
        {
            await using (var db = fixture.CreateContext())
                Assert.True((await NewProcessor(db, null).ProcessAsync(seed.Tenant.Id, null, InvoicingJobTypes.InvoiceDueScan, "{}", "y4-started-scan", CancellationToken.None)).Succeeded);
            await using var verification = fixture.CreateContext();
            Assert.False(await verification.IntegrationJobs.AnyAsync(job => job.TenantId == seed.Tenant.Id && (job.JobType == InvoicingJobTypes.InvoiceDocumentFetch || job.JobType == InvoicingJobTypes.MarketplaceDelivery)));
            Assert.Equal(0, (await verification.Invoices.SingleAsync(item => item.Id == seed.Invoice.Id)).DeliveryRetryAttempts);
            Assert.Equal(InvoiceDeliveryAutoRetryPolicy.NotApplicableCode,
                (await NewBillingService(verification, OpenWrites).RetryDeliveryAsync(seed.Tenant.Id, seed.Invoice.Id, "y4-started-manual", "y4-started-manual", CancellationToken.None)).Error?.Code);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    private InvoicingBillingService NewBillingService(AppDbContext db, IDictionary<string, string?> configuration, IInvoiceMarketplacePort? marketplace = null)
    {
        var dataProtection = new EphemeralDataProtectionProvider();
        return InvoicingBillingServiceGraph.Create(db, new CursorCodec(dataProtection, fixture.TimeProvider), dataProtection, null!,
            new ConfigurationBuilder().AddInMemoryCollection(configuration).Build(), fixture.TimeProvider, null!, marketplace);
    }

    // T2-D25 (5 Nov 2026): a delivery job never takes an invoice out of ManualReview; only the owner does.
    [PostgreSqlFact]
    public async Task T2D25_ADeliveryJobLeavesAnInvoiceInReviewToTheOwner()
    {
        var seed = NewSeed("d25-review", InvoiceStatus.ManualReview);
        seed.Invoice.LastErrorCode = "PLATFORM_INVOICE_ALREADY_PRESENT";
        var state = NewDeliveryState(seed, "CONFIRMATION_RETRYABLE");
        await SeedAsync(seed, db => db.MarketplaceDeliveryStates.Add(state));
        try
        {
            var marketplace = new RecordingMarketplace();
            await using (var db = fixture.CreateContext())
            {
                var result = await NewProcessor(db, marketplace).ProcessAsync(seed.Tenant.Id, seed.Marketplace.Id, InvoicingJobTypes.MarketplaceDelivery,
                    DeliveryPayload(seed), "d25-review", CancellationToken.None);
                Assert.Equal(JobCompletionKind.Blocked, result.Kind);
                Assert.Equal(InvoiceDeliveryGuardPolicy.ManualReviewOwnerOnlyCode, result.ErrorCode);
            }

            Assert.Equal(0, marketplace.Calls);
            await using var verification = fixture.CreateContext();
            var invoice = await verification.Invoices.SingleAsync(item => item.Id == seed.Invoice.Id);
            Assert.Equal(InvoiceStatus.ManualReview, invoice.Status);
            Assert.Equal("PLATFORM_INVOICE_ALREADY_PRESENT", invoice.LastErrorCode);
            Assert.Equal(1, invoice.Version);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // T2-D24: a reconcile never sends an invoice already on its way to the marketplace back to Accepted, nor touches review.
    [PostgreSqlTheory]
    [InlineData(InvoiceStatus.MarketplacePending)]
    [InlineData(InvoiceStatus.MarketplaceFailed)]
    [InlineData(InvoiceStatus.ManualReview)]
    public async Task T2D24_AReconcileNeverRegressesTheInvoice(InvoiceStatus status)
    {
        var seed = NewSeed($"d24-{status}", status);
        seed.Invoice.LastErrorCode = status == InvoiceStatus.ManualReview ? "PLATFORM_INVOICE_ALREADY_PRESENT" : null;
        await SeedAsync(seed);
        try
        {
            await using (var db = fixture.CreateContext())
            {
                var result = await NewProcessor(db, new RecordingMarketplace(), provider: new ScriptedProvider { RemoteStatus = "ACCEPTED" })
                    .ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceReconcile, InvoicePayload(seed), $"d24-{status}", CancellationToken.None);
                Assert.Equal(JobCompletionKind.Succeeded, result.Kind);
            }

            await using var verification = fixture.CreateContext();
            var invoice = await verification.Invoices.SingleAsync(item => item.Id == seed.Invoice.Id);
            Assert.Equal(status, invoice.Status);
            Assert.Equal(seed.Invoice.LastErrorCode, invoice.LastErrorCode);
            Assert.False(await verification.IntegrationJobs.AnyAsync(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.InvoiceDocumentFetch));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // T2-Y3 (5 Nov 2026): a partial return keeps the invoice delivering and adds "İade Belgesi Gerekli"; a full return
    // still moves it to AdjustmentRequired.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task T2Y3_APartialReturnAddsANoteAndAFullReturnAdjustsTheInvoice(bool returnEverything)
    {
        var seed = NewSeed($"y3-{returnEverything}", InvoiceStatus.MarketplacePending);
        var lineA = NewOrderLine(seed, "A", 60m);
        var lineB = NewOrderLine(seed, "B", 60m);
        var claim = new ReturnClaim { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ConnectionId = seed.Marketplace.Id, OrderId = seed.Order.Id, ExternalClaimId = $"claim-{Guid.NewGuid():N}", Status = ReturnClaimStatus.Approved, RawStatus = "Accepted", LastRemoteModifiedAt = fixture.Now, CreatedAt = fixture.Now, UpdatedAt = fixture.Now };
        await SeedAsync(seed, db =>
        {
            db.OrderLines.AddRange(lineA, lineB);
            db.InvoiceLines.AddRange(NewInvoiceLine(seed, lineA, 1), NewInvoiceLine(seed, lineB, 2));
            db.ReturnClaims.Add(claim);
            db.ReturnLines.Add(new ReturnLine { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ClaimId = claim.Id, OrderLineId = lineA.Id, ExternalLineId = "A", Quantity = 1, RawStatus = "Accepted" });
            db.ReturnLines.Add(new ReturnLine { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ClaimId = claim.Id, OrderLineId = lineB.Id, ExternalLineId = "B", Quantity = lineB.OrderedQuantity, RawStatus = returnEverything ? "Accepted" : "Rejected" });
        });
        try
        {
            await using (var db = fixture.CreateContext())
            {
                await InvoiceAdjustmentTracking.FlagAdjustmentsAsync(db, seed.Tenant.Id, fixture.Now, CancellationToken.None);
                await db.SaveChangesAsync();
            }

            await using var verification = fixture.CreateContext();
            var invoice = await verification.Invoices.SingleAsync(item => item.Id == seed.Invoice.Id);
            var notes = await InvoiceAdjustmentTracking.ReturnDocumentNotesAsync(verification, seed.Tenant.Id, [invoice.Id], CancellationToken.None);
            if (returnEverything)
            {
                Assert.Equal(InvoiceStatus.AdjustmentRequired, invoice.Status);
                Assert.Empty(notes);
            }
            else
            {
                Assert.Equal(InvoiceStatus.MarketplacePending, invoice.Status);
                Assert.False(InvoiceDeliveryGuardPolicy.InvoiceBlocksDelivery(invoice.Status));
                Assert.Contains("iade belgesi", notes[invoice.Id], StringComparison.Ordinal);
                Assert.Contains("line-A", notes[invoice.Id], StringComparison.Ordinal);
            }
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // Scan A-2: a cancelled order's issued invoice whose delivery failed moves to AdjustmentRequired (delivery blocked);
    // one in review keeps the owner's status and gets the adjustment notice.
    [PostgreSqlTheory]
    [InlineData(InvoiceStatus.MarketplaceFailed)]
    [InlineData(InvoiceStatus.ManualReview)]
    public async Task A2_ACancelledOrdersIssuedInvoiceIsFlaggedForAdjustment(InvoiceStatus status)
    {
        var seed = NewSeed($"a2-{status}", status);
        seed.Order.DerivedStatus = "CANCELLED";
        await SeedAsync(seed);
        try
        {
            await using (var db = fixture.CreateContext())
            {
                Assert.Equal(1, await InvoiceAdjustmentTracking.FlagAdjustmentsAsync(db, seed.Tenant.Id, fixture.Now, CancellationToken.None));
                await db.SaveChangesAsync();
            }

            await using var verification = fixture.CreateContext();
            var invoice = await verification.Invoices.SingleAsync(item => item.Id == seed.Invoice.Id);
            var issue = await verification.OperationalIssues.SingleAsync(item => item.TenantId == seed.Tenant.Id && item.DedupeKey == InvoiceAdjustmentTracking.AdjustmentIssueKey(seed.Invoice.Id));
            Assert.Equal(IssueStatus.Open, issue.Status);
            if (status == InvoiceStatus.MarketplaceFailed)
            {
                Assert.Equal(InvoiceStatus.AdjustmentRequired, invoice.Status);
                Assert.True(InvoiceDeliveryGuardPolicy.InvoiceBlocksDelivery(invoice.Status));
            }
            else
            {
                Assert.Equal(InvoiceStatus.ManualReview, invoice.Status);
                Assert.Contains("incelemede", issue.Summary, StringComparison.Ordinal);
            }
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // Scan A-2: an issued e-Archive in the owner's review is offered Fatura İptal Et only when its order was cancelled or
    // its adjustment notice is open; the owner's request moves it to CancellationPending and queues the cancellation job.
    // A review invoice of an order that stands, without the notice, is offered nothing and refused, and so is one whose
    // reference came from an unclear submission (no success answer, no provider document).
    [PostgreSqlTheory]
    [InlineData("CANCELLED", false, true, true)]
    [InlineData("CANCELLED", true, false, false)]
    [InlineData("DELIVERED", true, true, true)]
    [InlineData("DELIVERED", false, true, false)]
    public async Task A2_AnIssuedInvoiceInReviewIsCancelledOnlyByTheOwnerForACancelledOrder(string orderStatus, bool noticeOpen, bool issued, bool offered)
    {
        var seed = NewSeed($"a2-review-{orderStatus}-{noticeOpen}-{issued}", InvoiceStatus.ManualReview);
        seed.Order.DerivedStatus = orderStatus;
        seed.Provider.SettingsJson = JsonSerializer.Serialize(new { ExternalWritesEnabled = true });
        await SeedAsync(seed, db =>
        {
            db.InvoiceSubmissionAttempts.Add(new InvoiceSubmissionAttempt { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, InvoiceId = seed.Invoice.Id, AttemptNumber = 1, RequestHash = "a2-review", Outcome = issued ? "SUCCEEDED" : "UNKNOWN", ExternalReference = seed.Invoice.ExternalReference, StartedAt = fixture.Now.AddDays(-1) });
            if (noticeOpen)
                db.OperationalIssues.Add(new OperationalIssue
                {
                    TenantId = seed.Tenant.Id,
                    Code = InvoiceAdjustmentTracking.AdjustmentRequiredCode,
                    Status = IssueStatus.Open,
                    DedupeKey = InvoiceAdjustmentTracking.AdjustmentIssueKey(seed.Invoice.Id),
                    Summary = "Fatura incelemede; e-Arşiv iptali gerekli.",
                    OccurrenceCount = 1,
                    FirstSeenAt = fixture.Now,
                    LastSeenAt = fixture.Now
                });
        });
        try
        {
            await using (var db = fixture.CreateContext())
            {
                var service = NewBillingService(db, OpenWrites);
                var actions = (await service.GetAsync(seed.Tenant.Id, seed.Invoice.Id, CancellationToken.None)).Value!.AllowedActions;
                Assert.Equal(offered, actions.Contains("CANCEL"));
                var queued = await service.EnqueueCancellationAsync(seed.Tenant.Id, seed.Invoice.Id, seed.Invoice.Version, $"a2-review-{orderStatus}", "a2-review", CancellationToken.None);
                Assert.Equal(offered, queued.Succeeded);
                if (!offered) Assert.Equal("INVOICE_STATE_INVALID", queued.Error!.Code);
            }

            await using var verification = fixture.CreateContext();
            Assert.Equal(offered ? InvoiceStatus.CancellationPending : InvoiceStatus.ManualReview, (await verification.Invoices.SingleAsync(item => item.Id == seed.Invoice.Id)).Status);
            Assert.Equal(offered, await verification.IntegrationJobs.AnyAsync(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.InvoiceCancellation));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // One rule for every marketplace (5 Nov 2026): a package holding a product line that could not be read is kept for
    // shipping, but the last check before issuing stops the invoice with Okunamayan Ürün Satırı until a read fills it in.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL")]
    [InlineData("PAZARAMA")]
    public async Task UnreadableLine_TheLastCheckStopsTheInvoiceUntilTheLineIsRead(string platformCode)
    {
        var seed = NewSeed($"unread-{platformCode}", InvoiceStatus.Ready, platformCode);
        seed.Package.UnreadableLineCount = 1;
        await SeedAsync(seed);
        try
        {
            await using (var db = fixture.CreateContext())
            {
                var invoice = await db.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id);
                var refusal = await InvoicePreIssueCheck.CheckAsync(db, invoice, CancellationToken.None);
                Assert.Equal(InvoiceIssuePolicy.OrderLineUnreadableCode, refusal?.Code);
                Assert.Contains("Okunamayan Ürün Satırı", refusal!.Message, StringComparison.Ordinal);
                Assert.True(await InvoicePreIssueCheck.HasUnreadableLinesAsync(db, seed.Tenant.Id, seed.Order.Id, CancellationToken.None));
            }

            await using (var db = fixture.CreateContext())
            {
                var package = await db.ShipmentPackages.SingleAsync(item => item.Id == seed.Package.Id);
                package.UnreadableLineCount = 0;
                await db.SaveChangesAsync();
            }

            await using var verification = fixture.CreateContext();
            var reread = await verification.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id);
            Assert.NotEqual(InvoiceIssuePolicy.OrderLineUnreadableCode, (await InvoicePreIssueCheck.CheckAsync(verification, reread, CancellationToken.None))?.Code);
            Assert.False(await InvoicePreIssueCheck.HasUnreadableLinesAsync(verification, seed.Tenant.Id, seed.Order.Id, CancellationToken.None));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    private OrderLine NewOrderLine(Seed seed, string externalLineId, decimal unitPrice) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = seed.Tenant.Id,
        OrderId = seed.Order.Id,
        ExternalLineId = externalLineId,
        Sku = $"SKU-{externalLineId}",
        TitleSnapshot = $"line-{externalLineId}",
        SourceSnapshotJson = """{"vatRate":20}""",
        OrderedQuantity = externalLineId == "B" ? 2 : 1,
        UnitPrice = unitPrice,
        VatRate = 20m,
        RawStatus = "Delivered"
    };

    private static InvoiceLine NewInvoiceLine(Seed seed, OrderLine line, int sequence) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = seed.Tenant.Id,
        InvoiceId = seed.Invoice.Id,
        OrderLineId = line.Id,
        LineSequence = sequence,
        DescriptionSnapshot = line.TitleSnapshot,
        SkuSnapshot = line.Sku,
        UnitSnapshot = "ADET",
        Quantity = line.OrderedQuantity,
        UnitPrice = line.UnitPrice,
        VatRate = 20m,
        VatAmount = 10m,
        LineTotal = line.UnitPrice * line.OrderedQuantity
    };

    private InvoicingJobProcessor NewProcessor(AppDbContext db, IInvoiceMarketplacePort? marketplace, IDictionary<string, string?>? configuration = null, IInvoiceProviderPort? provider = null) =>
        InvoicingJobProcessorGraph.Create(db, provider!, marketplace!, null!, fixture.TimeProvider,
            new ConfigurationBuilder().AddInMemoryCollection(configuration ?? new Dictionary<string, string?>()).Build(), new EphemeralDataProtectionProvider());

    private static string DeliveryPayload(Seed seed) => JsonSerializer.Serialize(new { invoiceId = seed.Invoice.Id, packageId = seed.Package.Id });

    private sealed record Seed(Tenant Tenant, PlatformConnection Marketplace, PlatformConnection Provider, Order Order, ShipmentPackage Package, LegalEntityProfile Profile, InvoicePolicy Policy, Invoice Invoice);

    private Seed NewSeed(string code, InvoiceStatus status, string platformCode = "TRENDYOL")
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}"[..40], DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };
        var marketplace = NewConnection(tenant.Id, platformCode, $"{code}-store");
        var provider = NewConnection(tenant.Id, "TRENDYOL_EFATURAM", $"{code}-efaturam");
        var order = NewOrder(tenant.Id, marketplace.Id, $"{code}-order");
        var package = new ShipmentPackage
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = marketplace.Id,
            OrderId = order.Id,
            ExternalPackageId = $"{code}-package",
            GrossAmount = 120m,
            NetAmount = 120m,
            CargoProviderExternalId = "YKMP",
            Status = ShipmentPackageStatus.Delivered,
            RawStatus = "Delivered",
            StatusOccurredAt = fixture.Now.AddDays(-1),
            MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.NotInvoiced,
            CreatedAt = fixture.Now,
            UpdatedAt = fixture.Now,
            Version = 1
        };
        var profile = new LegalEntityProfile { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "profile", ProtectedTaxId = "protected", MaskedTaxId = "E-Faturam", AddressSnapshotJson = "{}", ContactSnapshotJson = "{}", Status = "ACTIVE", CreatedAt = fixture.Now, UpdatedAt = fixture.Now };
        var policy = new InvoicePolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProviderConnectionId = provider.Id, TriggerState = "MANUAL_CONFIRMED", PackageScope = "SHIPMENT_PACKAGE", DueRule = "IMMEDIATE", RoundingRule = "LINE_HALF_AWAY_FROM_ZERO", AdjustmentRule = "REJECT_OVER_ONE_KURUS", CreatedAt = fixture.Now, UpdatedAt = fixture.Now };
        var seed = new Seed(tenant, marketplace, provider, order, package, profile, policy, null!);
        return seed with { Invoice = NewInvoice(seed, status) };
    }

    private static PlatformConnection NewConnection(Guid tenantId, string platformCode, string storeId) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = platformCode,
        Environment = "PRODUCTION",
        DisplayName = $"{platformCode} test",
        ExternalStoreId = storeId,
        Status = "ACTIVE",
        ApiVersion = platformCode == "TRENDYOL_EFATURAM" ? "1.0.0" : "V1"
    };

    private Order NewOrder(Guid tenantId, Guid connectionId, string externalId) => new Order
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        ConnectionId = connectionId,
        ExternalOrderId = externalId,
        OrderNumber = externalId,
        Currency = "TRY",
        GrossAmount = 120m,
        NetAmount = 120m,
        OrderedAt = fixture.Now.AddDays(-3),
        LastRemoteModifiedAt = fixture.Now.AddDays(-3),
        CustomerSnapshotJson = "{}",
        ShipmentAddressSnapshotJson = "{}",
        InvoiceAddressSnapshotJson = "{}",
        DerivedStatus = "DELIVERED",
        CreatedAt = fixture.Now,
        UpdatedAt = fixture.Now,
        Version = 1
    }.Derived();

    // Each issued invoice gets its own number: one issuer's numbers are unique (UX_invoices_TenantId_LegalEntityProfileId_InvoiceNumber).
    private static long invoiceNumberSeed = 100_000_000;

    private static string NextInvoiceNumber() => $"GIB2026{Interlocked.Increment(ref invoiceNumberSeed):D9}";

    private Invoice NewInvoice(Seed seed, InvoiceStatus status) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = seed.Tenant.Id,
        OrderId = seed.Order.Id,
        OrderFiscalGuarded = status is not (InvoiceStatus.Cancelled or InvoiceStatus.CancelledLocal),
        ProviderConnectionId = seed.Provider.Id,
        LegalEntityProfileId = seed.Profile.Id,
        InvoicePolicyId = seed.Policy.Id,
        InvoiceType = "EARSIVFATURA",
        SequencePurpose = "SALE",
        Status = status,
        Currency = "TRY",
        TaxExclusiveTotal = 100m,
        TaxTotal = 20m,
        PayableTotal = 120m,
        Note = InvoiceAmounts.TurkishInvoiceNote(120m),
        IdempotencyKey = $"deep-audit:{Guid.NewGuid():N}",
        ExternalReference = $"remote-{Guid.NewGuid():N}",
        InvoiceNumber = NextInvoiceNumber(),
        IssuedAt = fixture.Now.AddDays(-1),
        CreatedAt = fixture.Now.AddDays(-1),
        UpdatedAt = fixture.Now.AddDays(-1),
        Version = 1
    };

    private MarketplaceDeliveryState NewDeliveryState(Seed seed, string status) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = seed.Tenant.Id,
        InvoiceId = seed.Invoice.Id,
        ConnectionId = seed.Marketplace.Id,
        PackageId = seed.Package.Id,
        AttemptNumber = 1,
        ExternalIdempotencyKey = $"delivery:{seed.Invoice.Id:N}:{seed.Package.Id:N}",
        RequestHash = "deep-audit-hash",
        DeliveryType = "LINK",
        Status = status,
        ExternalReference = seed.Package.ExternalPackageId,
        CreatedAt = fixture.Now.AddDays(-1),
        UpdatedAt = fixture.Now.AddDays(-1),
        CompletedAt = fixture.Now.AddDays(-1),
        Version = 1
    };

    // Ids one millisecond apart keep the jobs' order stable.
    private IntegrationJob NewDeliveryJob(Seed seed, Guid invoiceId, string key, JobStatus status, int order)
    {
        var payload = JsonSerializer.Serialize(new { invoiceId });
        return new IntegrationJob
        {
            Id = Guid.CreateVersion7(fixture.Now.AddMilliseconds(order)),
            TenantId = seed.Tenant.Id,
            ConnectionId = seed.Marketplace.Id,
            JobType = InvoicingJobTypes.MarketplaceDelivery,
            PayloadJson = payload,
            PayloadVersion = 1,
            PayloadHash = $"hash-{key}",
            JobDedupKey = $"{InvoicingJobTypes.MarketplaceDelivery}:{invoiceId}:{key}",
            EffectIdempotencyKey = $"{InvoicingJobTypes.MarketplaceDelivery}:{invoiceId}:{key}",
            Status = status,
            // Far in the future, so a lease test sharing the database never takes these jobs.
            AvailableAt = fixture.Now.AddYears(5),
            LeaseExpiresAt = status == JobStatus.Leased ? fixture.Now.AddYears(5) : null,
            CorrelationId = $"deep-audit-{key}",
            CreatedAt = fixture.Now,
            Version = 1
        }.Stamped();
    }

    private async Task SeedAsync(Seed seed, Action<AppDbContext>? extra = null)
    {
        await using var db = fixture.CreateContext();
        db.Tenants.Add(seed.Tenant);
        db.PlatformConnections.AddRange(seed.Marketplace, seed.Provider);
        db.Orders.Add(seed.Order);
        db.ShipmentPackages.Add(seed.Package);
        db.LegalEntityProfiles.Add(seed.Profile);
        db.InvoicePolicies.Add(seed.Policy);
        db.Invoices.Add(seed.Invoice);
        extra?.Invoke(db);
        await db.SaveChangesAsync();
    }

    private async Task DeleteTenantAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        var jobIds = await db.IntegrationJobs.Where(row => row.TenantId == tenantId).Select(row => row.Id).ToListAsync();
        await db.JobAttempts.Where(row => row.TenantId == tenantId || jobIds.Contains(row.JobId)).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.AuditLogs.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OperationalIssues.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.MarketplaceInvoiceReferenceHistories.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.MarketplaceDeliveries.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.MarketplaceDeliveryStates.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.InvoiceDocuments.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.FileAssets.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.InvoiceSubmissionAttempts.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.InvoicePartySnapshots.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.InvoiceLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Invoices.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.InvoicePolicies.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.LegalEntityProfiles.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnClaims.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ShipmentPackages.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OrderLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Orders.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        // The invoice problem notices its invoices raised (InvoiceProblemNotices) hold the tenant row.
        await db.PanelNotifications.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(row => row.Id == tenantId).ExecuteDeleteAsync();
    }

    private sealed class RecordingMarketplace : IInvoiceMarketplacePort
    {
        private bool fired;
        public AdapterResult<InvoiceDeliveryStatus>? Status { get; set; }
        public Func<Task>? OnFirstQuery { get; set; }
        public int Calls { get; private set; }

        public Task<AdapterResult<InvoiceDeliveryResult>> DeliverAsync(AdapterContext context, InvoiceDeliveryCommand command, CancellationToken cancellationToken)
        {
            Calls++;
            throw new InvalidOperationException("A delivery must not be sent.");
        }

        public async Task<AdapterResult<InvoiceDeliveryStatus>> QueryDeliveryAsync(AdapterContext context, ExternalInvoiceDeliveryReference reference, CancellationToken cancellationToken)
        {
            Calls++;
            if (!fired && OnFirstQuery is not null)
            {
                fired = true;
                await OnFirstQuery();
            }
            return Status ?? throw new InvalidOperationException("No status scripted.");
        }
    }

    private static string InvoicePayload(Seed seed) => JsonSerializer.Serialize(new { invoiceId = seed.Invoice.Id });

    // The provider's status read answers RemoteStatus; a cancellation answers CancelError, or a pending acceptance.
    private sealed class ScriptedProvider : IInvoiceProviderPort
    {
        public string RemoteStatus { get; init; } = "ACCEPTED";
        public AdapterError? CancelError { get; init; }
        public AdapterResult<InvoiceSubmissionResult>? SubmitResult { get; init; }
        public int CancelCalls { get; private set; }
        public int SubmitCalls { get; private set; }
        // The canonical request of the last submission (InvoiceUuid, IssuedAt...).
        public string? LastPayload { get; private set; }

        public Task<AdapterResult<InvoiceSubmissionResult>> SubmitAsync(AdapterContext context, InvoiceSubmission submission, CancellationToken cancellationToken)
        {
            SubmitCalls++;
            LastPayload = submission.PayloadJson;
            return Task.FromResult(SubmitResult ?? throw new InvalidOperationException("No submission answer scripted."));
        }

        public Task<AdapterResult<InvoiceRemoteStatus>> QueryStatusAsync(AdapterContext context, ExternalInvoiceReference reference, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<InvoiceRemoteStatus>.Success(new(reference.ExternalReference, RemoteStatus, RemoteStatus, null, null, RemoteStatus != "PENDING")));
        public Task<AdapterResult<InvoiceCancellationResult>> CancelAsync(AdapterContext context, InvoiceCancellation command, CancellationToken cancellationToken)
        {
            CancelCalls++;
            return Task.FromResult(CancelError is { } error
                ? AdapterResult<InvoiceCancellationResult>.Failure(error)
                : AdapterResult<InvoiceCancellationResult>.Success(new(command.ExternalReference, "CANCELLATION_SUBMITTED", "PENDING", false)));
        }
        public AdapterError? TestError { get; init; }
        public Task<AdapterResult<ConnectionIdentity>> TestConnectionAsync(AdapterContext context, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<ConnectionIdentity>.Failure(TestError ?? throw new NotSupportedException()));
        public Task<AdapterResult<RemoteInvoiceDocument>> GetDocumentAsync(AdapterContext context, ExternalInvoiceReference reference, string documentKind, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    // Answers a status read by UUID with the invoice (accepted) or E-Faturam's documented "not found"; any POST fails the test.
    private sealed class UuidReadingProvider : IInvoiceProviderPort
    {
        public bool Found { get; init; }
        public int SubmitCalls { get; private set; }
        public List<string> ReadUuids { get; } = [];

        public Task<AdapterResult<InvoiceSubmissionResult>> SubmitAsync(AdapterContext context, InvoiceSubmission submission, CancellationToken cancellationToken)
        {
            SubmitCalls++;
            throw new InvalidOperationException("An uncertain invoice must not be sent again.");
        }

        public Task<AdapterResult<InvoiceRemoteStatus>> QueryStatusAsync(AdapterContext context, ExternalInvoiceReference reference, CancellationToken cancellationToken)
        {
            ReadUuids.Add(reference.EttnUuid ?? reference.ExternalReference);
            return Task.FromResult(Found
                ? AdapterResult<InvoiceRemoteStatus>.Success(new(reference.ExternalReference, "300", "ACCEPTED", "DAP2026000000999", reference.ExternalReference, true))
                : AdapterResult<InvoiceRemoteStatus>.Failure(new(AdapterErrorClass.NotFound, InvoiceProviderIdentityPolicy.NotFoundAtProviderCode, "not found", 404, null, null)));
        }

        public Task<AdapterResult<ConnectionIdentity>> TestConnectionAsync(AdapterContext context, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteInvoiceDocument>> GetDocumentAsync(AdapterContext context, ExternalInvoiceReference reference, string documentKind, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<InvoiceCancellationResult>> CancelAsync(AdapterContext context, InvoiceCancellation command, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class CancelledProvider : IInvoiceProviderPort
    {
        public Task<AdapterResult<InvoiceRemoteStatus>> QueryStatusAsync(AdapterContext context, ExternalInvoiceReference reference, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<InvoiceRemoteStatus>.Success(new(reference.ExternalReference, "305", "CANCELLED", null, null, true)));
        public Task<AdapterResult<ConnectionIdentity>> TestConnectionAsync(AdapterContext context, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<InvoiceSubmissionResult>> SubmitAsync(AdapterContext context, InvoiceSubmission submission, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteInvoiceDocument>> GetDocumentAsync(AdapterContext context, ExternalInvoiceReference reference, string documentKind, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<InvoiceCancellationResult>> CancelAsync(AdapterContext context, InvoiceCancellation command, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
