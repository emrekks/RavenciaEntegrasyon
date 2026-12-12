using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The owner's three statements about an invoice: he saw it on the marketplace (ConfirmMarketplaceDeliveredAsync), he
// cancelled it in the provider portal (ReplaceCancelledInvoiceAsync), the portal shows no invoice for a lost answer
// (ConfirmNoRemoteInvoiceAsync).
public sealed partial class InvoicingWorkspaceWorkflowCharacterizationPostgreSqlTests
{
    private async Task<ServiceResult<bool>> MarketplaceDeliveredAsync(World world, IInvoiceProviderPort? provider = null)
    {
        await using var db = fixture.CreateContext();
        return await Service(db, world, provider).ConfirmMarketplaceDeliveredAsync(world.Tenant.Id, world.Order.Id, "corr-seen", CancellationToken.None);
    }

    private async Task<ServiceResult<bool>> ReplaceCancelledAsync(World world, IInvoiceProviderPort? provider = null)
    {
        await using var db = fixture.CreateContext();
        return await Service(db, world, provider).ReplaceCancelledInvoiceAsync(world.Tenant.Id, world.Order.Id, "corr-replace", CancellationToken.None);
    }

    private async Task<ServiceResult<bool>> NoRemoteAsync(World world, bool searchedByOrderNumber = false)
    {
        await using var db = fixture.CreateContext();
        return await Service(db, world).ConfirmNoRemoteInvoiceAsync(world.Tenant.Id, world.Order.Id, "corr-no-remote", CancellationToken.None, searchedByOrderNumber);
    }

    private async Task SetInvoiceAsync(Guid invoiceId, Action<Microsoft.EntityFrameworkCore.Query.UpdateSettersBuilder<Invoice>> update)
    {
        await using var db = fixture.CreateContext();
        await db.Invoices.Where(x => x.Id == invoiceId).ExecuteUpdateAsync(update);
    }

    private static void AssertRefused(ServiceResult<bool> result, string code, int status, string? message = null)
    {
        Assert.False(result.Succeeded);
        Assert.Equal((code, status), (result.Error!.Code, result.Error.Status));
        if (message is not null) Assert.Equal(message, result.Error.Message);
    }

    // --- "Pazaryerinde gördüm" ---

    [PostgreSqlFact]
    public async Task MarketplaceDelivered_RefusesWithoutAnIssuedNumberedInvoiceOrWhileAJobRuns()
    {
        var world = NewWorld("wf-seen-refusals");
        var invoice = NewInvoice(world, InvoiceStatus.Submitted);
        await WithWorldAsync(world, async () =>
        {
            AssertRefused(await MarketplaceDeliveredAsync(world), "INVOICE_STATE_INVALID", 409, "Bu fatura için platform teslimi doğrulanamaz; fatura sağlayıcıda kabul edilmiş ve numaralı olmalıdır.");
            await SetInvoiceAsync(invoice.Id, x => x.SetProperty(i => i.Status, InvoiceStatus.Accepted).SetProperty(i => i.InvoiceNumber, (string?)null));
            AssertRefused(await MarketplaceDeliveredAsync(world), "INVOICE_STATE_INVALID", 409);
            await SetInvoiceAsync(invoice.Id, x => x.SetProperty(i => i.InvoiceNumber, NextInvoiceNumber()));

            // A running delivery job holds the statement back; a waiting reconcile job does too.
            await using (var db = fixture.CreateContext())
            {
                db.IntegrationJobs.Add(NewJob(world, InvoicingJobTypes.MarketplaceDelivery, invoice.Id, JobStatus.Leased, $"{InvoiceDeliveryJobHygiene.KeyPrefix(invoice.Id)}running"));
                await db.SaveChangesAsync();
            }
            AssertRefused(await MarketplaceDeliveredAsync(world), "INVOICE_JOB_STILL_RUNNING", 409, "Bu fatura için işlem hâlâ sürüyor. Birkaç dakika bekleyip tekrar deneyin.");
            await using (var db = fixture.CreateContext())
            {
                await db.IntegrationJobs.Where(x => x.TenantId == world.Tenant.Id).ExecuteDeleteAsync();
                db.IntegrationJobs.Add(NewJob(world, InvoicingJobTypes.InvoiceReconcile, invoice.Id, JobStatus.Pending));
                await db.SaveChangesAsync();
            }
            AssertRefused(await MarketplaceDeliveredAsync(world), "INVOICE_JOB_STILL_RUNNING", 409);
        }, db => db.Invoices.Add(invoice));

        var none = NewWorld("wf-seen-none");
        await WithWorldAsync(none, async () => AssertRefused(await MarketplaceDeliveredAsync(none), "RESOURCE_NOT_FOUND", 404));
    }

    [PostgreSqlFact]
    public async Task MarketplaceDelivered_RefusesAnInvoiceWithoutAnActivePackage()
    {
        var world = NewWorld("wf-seen-nopackage");
        world.Package.Status = ShipmentPackageStatus.Cancelled;
        var invoice = NewInvoice(world, InvoiceStatus.MarketplaceFailed);
        await WithWorldAsync(world, async () =>
            AssertRefused(await MarketplaceDeliveredAsync(world), "INVOICE_PACKAGE_NOT_ELIGIBLE", 409, "Faturaya bağlı etkin paket bulunamadı."), db => db.Invoices.Add(invoice));
    }

    // The owner's word completes the invoice: a CONFIRMED delivery per package (a new state, or the next attempt of an
    // existing one), a waiting delivery job closed, a hand-set "Fatura Bekliyor" answered, and the statement audited.
    [PostgreSqlFact]
    public async Task MarketplaceDelivered_CompletesTheInvoiceAndRecordsTheOwnersWord()
    {
        var world = NewWorld("wf-seen-happy");
        world.Package.ManualInvoiceStatus = "PENDING";
        var second = NewPackage(world.Tenant.Id, world.Marketplace.Id, world.Order.Id, "wf-seen-second", 0m);
        var invoice = NewInvoice(world, InvoiceStatus.MarketplacePending);
        var existingState = new MarketplaceDeliveryState
        {
            Id = Guid.CreateVersion7(),
            TenantId = world.Tenant.Id,
            InvoiceId = invoice.Id,
            ConnectionId = world.Marketplace.Id,
            PackageId = second.Id,
            AttemptNumber = 2,
            ExternalIdempotencyKey = $"delivery:{invoice.Id:N}:{second.Id:N}",
            RequestHash = "h",
            DeliveryType = "LINK",
            Status = "FAILED",
            ErrorCode = "REMOTE_REFUSED",
            CreatedAt = fixture.Now.AddDays(-1),
            UpdatedAt = fixture.Now.AddDays(-1)
        };
        var waiting = NewJob(world, InvoicingJobTypes.MarketplaceDelivery, invoice.Id, JobStatus.Pending, $"{InvoiceDeliveryJobHygiene.KeyPrefix(invoice.Id)}waiting");
        await WithWorldAsync(world, async () =>
        {
            Assert.True((await MarketplaceDeliveredAsync(world)).Value);
            await using var db = fixture.CreateContext();
            var stored = await db.Invoices.AsNoTracking().SingleAsync(x => x.Id == invoice.Id);
            Assert.Equal((InvoiceStatus.Completed, (string?)null), (stored.Status, stored.LastErrorCode));
            var states = await db.MarketplaceDeliveryStates.AsNoTracking().Where(x => x.InvoiceId == invoice.Id).ToListAsync();
            Assert.Equal(2, states.Count);
            Assert.All(states, state => Assert.Equal(("CONFIRMED", (string?)null), (state.Status, state.ErrorCode)));
            var created = states.Single(x => x.PackageId == world.Package.Id);
            Assert.Equal(($"operator-confirmed:{invoice.Id:N}:{world.Package.Id:N}", 1, world.Package.ExternalPackageId), (created.ExternalIdempotencyKey, created.AttemptNumber, created.ExternalReference));
            Assert.Equal(3, states.Single(x => x.PackageId == second.Id).AttemptNumber);
            var deliveries = await db.MarketplaceDeliveries.AsNoTracking().Where(x => x.InvoiceId == invoice.Id).ToListAsync();
            Assert.Equal(2, deliveries.Count);
            Assert.All(deliveries, delivery => Assert.Equal("CONFIRMED", delivery.Status));
            Assert.Contains(deliveries, delivery => delivery.IdempotencyKey == $"delivery-operator-confirmed:{existingState.Id:N}:3");
            Assert.Null(await db.ShipmentPackages.Where(x => x.Id == world.Package.Id).Select(x => x.ManualInvoiceStatus).SingleAsync());
            var audit = await db.AuditLogs.AsNoTracking().SingleAsync(x => x.TenantId == world.Tenant.Id && x.Action == "INVOICE_MARKETPLACE_DELIVERY_OPERATOR_CONFIRMED");
            Assert.Equal(($"operator-saw-invoice-on-platform:{invoice.InvoiceNumber}", "corr-seen", invoice.Id.ToString("D")), (audit.Reason, audit.CorrelationId, audit.TargetId));
            Assert.NotEqual(JobStatus.Pending, await db.IntegrationJobs.Where(x => x.Id == waiting.Id).Select(x => x.Status).SingleAsync());
        }, db => { db.ShipmentPackages.Add(second); db.Invoices.Add(invoice); db.MarketplaceDeliveryStates.Add(existingState); db.IntegrationJobs.Add(waiting); });
    }

    // --- "Portalda İptal Ettim, Yeni Fatura Kes" ---

    [PostgreSqlFact]
    public async Task ReplaceCancelled_RefusesWhatIsNotAnIssuedSettledInvoice()
    {
        var world = NewWorld("wf-replace-refusals");
        var invoice = NewInvoice(world, InvoiceStatus.Submitting);
        await WithWorldAsync(world, async () =>
        {
            AssertRefused(await ReplaceCancelledAsync(world), "INVOICE_STATE_INVALID", 409, "Bu faturanın gönderimi tamamlanmadı; önce sonucunu netleştirin.");
            // E-Faturam 105: the buyer rejected a commercial invoice; it is never read as cancelled.
            await SetInvoiceAsync(invoice.Id, x => x.SetProperty(i => i.Status, InvoiceStatus.Rejected).SetProperty(i => i.LastErrorCode, InvoiceProblemNoticePolicy.BuyerRejectedCode));
            AssertRefused(await ReplaceCancelledAsync(world), InvoiceProblemNoticePolicy.BuyerRejectedRefusalCode, 409, InvoiceProblemNoticePolicy.BuyerRejectedRefusalMessage);
            await SetInvoiceAsync(invoice.Id, x => x.SetProperty(i => i.Status, InvoiceStatus.Accepted).SetProperty(i => i.LastErrorCode, (string?)null)
                .SetProperty(i => i.ExternalReference, (string?)null).SetProperty(i => i.InvoiceNumber, (string?)null));
            AssertRefused(await ReplaceCancelledAsync(world), "INVOICE_NOT_ISSUED", 409, "Bu fatura sağlayıcıda oluşturulmamış; yeniden gönderim işlemini kullanın.");
            await SetInvoiceAsync(invoice.Id, x => x.SetProperty(i => i.InvoiceNumber, NextInvoiceNumber()));
            await using (var db = fixture.CreateContext())
            {
                db.IntegrationJobs.Add(NewJob(world, InvoicingJobTypes.InvoiceReconcile, invoice.Id, JobStatus.RetryScheduled));
                await db.SaveChangesAsync();
            }
            AssertRefused(await ReplaceCancelledAsync(world), "INVOICE_JOB_STILL_RUNNING", 409);
        }, db => db.Invoices.Add(invoice));

        var none = NewWorld("wf-replace-none");
        await WithWorldAsync(none, async () => AssertRefused(await ReplaceCancelledAsync(none), "RESOURCE_NOT_FOUND", 404));
    }

    // When the provider can be asked, it must report the cancellation: a read that fails, a provider that cannot be read,
    // or an invoice it does not show cancelled keeps the record.
    [PostgreSqlFact]
    public async Task ReplaceCancelled_NeedsTheProvidersOwnCancellation()
    {
        var world = NewWorld("wf-replace-verify");
        var invoice = NewInvoice(world, InvoiceStatus.Accepted);
        await WithWorldAsync(world, async () =>
        {
            AssertRefused(await ReplaceCancelledAsync(world, FakeProvider.Status("ACCEPTED", "205")), "INVOICE_NOT_CANCELLED_AT_PROVIDER", 409,
                "E-Faturam bu faturayı iptal edilmiş göstermiyor. Portalda iptal tamamlanmadan yeni fatura kesilemez.");
            var unreadable = await ReplaceCancelledAsync(world, FakeProvider.UnreadableStatus());
            AssertRefused(unreadable, "INVOICE_PROVIDER_STATUS_UNAVAILABLE", 409);
            Assert.Contains("(EFATURAM_SERVER_ERROR)", unreadable.Error!.Message);
            await using (var db = fixture.CreateContext())
                await db.PlatformConnections.Where(x => x.Id == world.Provider.Id).ExecuteUpdateAsync(x => x.SetProperty(c => c.Status, "DISABLED"));
            var closed = new FakeProvider();
            AssertRefused(await ReplaceCancelledAsync(world, closed), "INVOICE_PROVIDER_STATUS_UNAVAILABLE", 409,
                "Fatura sağlayıcısı bağlantısı durum sorgusuna uygun değil; iptal doğrulanamadığı için kayıt değiştirilmedi.");
            Assert.Equal(0, closed.Reads);
            var kept = await ReadAsync(db => db.Invoices.AsNoTracking().SingleAsync(x => x.Id == invoice.Id));
            Assert.Equal(("SALE", InvoiceStatus.Accepted), (kept.SequencePurpose, kept.Status));
        }, db => db.Invoices.Add(invoice));
    }

    // A cancellation the provider reports frees the order's fiscal slot: the record is kept, Cancelled and REPLACED, its
    // marketplace link must be revoked, and the statement is audited.
    [PostgreSqlFact]
    public async Task ReplaceCancelled_FreesTheSlotOnTheProvidersCancellation()
    {
        var world = NewWorld("wf-replace-happy");
        var invoice = NewInvoice(world, InvoiceStatus.Completed);
        await WithWorldAsync(world, async () =>
        {
            var provider = FakeProvider.Status("CANCELLED", "305");
            Assert.True((await ReplaceCancelledAsync(world, provider)).Value);
            Assert.Equal(1, provider.Reads);
            var stored = await ReadAsync(db => db.Invoices.AsNoTracking().SingleAsync(x => x.Id == invoice.Id));
            Assert.Equal((InvoiceStatus.Cancelled, "REPLACED", $"replaced:{invoice.Id:N}", false, "OPERATOR_CONFIRMED_CANCELLED_AT_PROVIDER"),
                (stored.Status, stored.SequencePurpose, stored.IdempotencyKey, stored.OrderFiscalGuarded, stored.LastErrorCode));
            var audit = await ReadAsync(db => db.AuditLogs.AsNoTracking().SingleAsync(x => x.TenantId == world.Tenant.Id && x.Action == "INVOICE_REPLACED_AFTER_PROVIDER_CANCELLATION"));
            Assert.Equal($"operator-cancelled-in-provider-portal:{invoice.InvoiceNumber}", audit.Reason);
            // The order may now be invoiced anew.
            Assert.Null((await RowAsync(world)).ExistingInvoiceId);
        }, db => db.Invoices.Add(invoice));
    }

    // Already cancelled locally, or without any provider identifier: the operator's statement is all there is, no read.
    [PostgreSqlFact]
    public async Task ReplaceCancelled_TakesTheOwnersWordWhenThereIsNothingToRead()
    {
        var world = NewWorld("wf-replace-noread");
        var invoice = NewInvoice(world, InvoiceStatus.Cancelled);
        await WithWorldAsync(world, async () =>
        {
            var provider = new FakeProvider();
            Assert.True((await ReplaceCancelledAsync(world, provider)).Value);
            Assert.Equal(0, provider.Reads);
            Assert.Equal("REPLACED", await ReadAsync(db => db.Invoices.Where(x => x.Id == invoice.Id).Select(x => x.SequencePurpose).SingleAsync()));
        }, db => db.Invoices.Add(invoice));

        var unidentified = NewWorld("wf-replace-noid");
        var numbered = NewInvoice(unidentified, InvoiceStatus.Accepted);
        numbered.ExternalReference = null;
        await WithWorldAsync(unidentified, async () =>
        {
            var provider = new FakeProvider();
            Assert.True((await ReplaceCancelledAsync(unidentified, provider)).Value);
            Assert.Equal(0, provider.Reads);
            Assert.Equal(InvoiceStatus.Cancelled, await ReadAsync(db => db.Invoices.Where(x => x.Id == numbered.Id).Select(x => x.Status).SingleAsync()));
        }, db => db.Invoices.Add(numbered));
    }

    // B14A-05: a refused invoice is replaced only on a fresh read of 29 / 405 (an e-Invoice; an e-Archive's GİB state is never
    // enough), kept refused with its code; a read that says accepted queues a status read and refuses; anything else refuses.
    [PostgreSqlFact]
    public async Task ReplaceCancelled_OfAProviderRefusedInvoiceFollowsTheFreshRead()
    {
        var world = NewWorld("wf-replace-rejected");
        var invoice = NewInvoice(world, InvoiceStatus.Rejected, "REMOTE_STATUS_29", invoiceType: "TEMELFATURA");
        await WithWorldAsync(world, async () =>
        {
            var accepted = await ReplaceCancelledAsync(world, FakeProvider.Status("ACCEPTED", "205"));
            AssertRefused(accepted, InvoiceProviderRejectionPolicy.RejectedNowAcceptedCode, 409, InvoiceProviderRejectionPolicy.NowAcceptedRefusal);
            var reconcile = await ReadAsync(db => db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == world.Tenant.Id));
            Assert.Equal(InvoicingJobTypes.InvoiceReconcile, reconcile.JobType);
            Assert.StartsWith($"{InvoicingJobTypes.InvoiceReconcile}:{invoice.Id}:rejected-read-accepted:", reconcile.JobDedupKey);
            await using (var db = fixture.CreateContext())
                await db.IntegrationJobs.Where(x => x.TenantId == world.Tenant.Id).ExecuteDeleteAsync();

            AssertRefused(await ReplaceCancelledAsync(world, FakeProvider.Status("REVIEW", "300")), InvoiceProviderRejectionPolicy.NotReissuableCode, 409,
                InvoiceProviderRejectionPolicy.NotReissuableMessage("300", null, "TEMELFATURA"));

            Assert.True((await ReplaceCancelledAsync(world, FakeProvider.Status("REJECTED", "29"))).Value);
            var stored = await ReadAsync(db => db.Invoices.AsNoTracking().SingleAsync(x => x.Id == invoice.Id));
            Assert.Equal((InvoiceStatus.Rejected, "REPLACED", "REMOTE_STATUS_29"), (stored.Status, stored.SequencePurpose, stored.LastErrorCode));
            var audit = await ReadAsync(db => db.AuditLogs.AsNoTracking().SingleAsync(x => x.TenantId == world.Tenant.Id && x.Action == InvoiceProviderRejectionPolicy.ReplacedAuditAction));
            Assert.Equal($"provider-rejected:REMOTE_STATUS_29:{invoice.InvoiceNumber}", audit.Reason);
        }, db => db.Invoices.Add(invoice));

        // An e-Archive refused with 29: its GİB state cannot be proven unreported, so it is never replaced on the read.
        var archive = NewWorld("wf-replace-rejected-archive");
        var refusedArchive = NewInvoice(archive, InvoiceStatus.Rejected, "REMOTE_STATUS_29");
        await WithWorldAsync(archive, async () =>
            AssertRefused(await ReplaceCancelledAsync(archive, FakeProvider.Status("REJECTED", "29", "REPORTED")), InvoiceProviderRejectionPolicy.NotReissuableCode, 409),
            db => db.Invoices.Add(refusedArchive));

        // A refused invoice without any provider identifier cannot be checked: never replaced.
        var anonymous = NewWorld("wf-replace-rejected-noid");
        var refusedAnonymous = NewInvoice(anonymous, InvoiceStatus.Rejected, "REMOTE_STATUS_29");
        refusedAnonymous.ExternalReference = null;
        await WithWorldAsync(anonymous, async () =>
            AssertRefused(await ReplaceCancelledAsync(anonymous, new FakeProvider()), "INVOICE_PROVIDER_STATUS_UNAVAILABLE", 409,
                "Faturanın sağlayıcı kimliği yok; reddedildiği E-Faturam'dan doğrulanamadığı için kayıt değiştirilmedi."),
            db => db.Invoices.Add(refusedAnonymous));
    }

    // --- "Sağlayıcıda Fatura Yok" ---

    [PostgreSqlFact]
    public async Task NoRemote_RefusesASettledOrIdentifiedOrStillRunningSubmission()
    {
        var world = NewWorld("wf-noremote-refusals");
        var invoice = NewInvoice(world, InvoiceStatus.Accepted);
        await WithWorldAsync(world, async () =>
        {
            AssertRefused(await NoRemoteAsync(world), "INVOICE_STATE_INVALID", 409, "Bu faturanın gönderim sonucu belirsiz değil; yeniden gönderim açılamaz.");
            await SetInvoiceAsync(invoice.Id, x => x.SetProperty(i => i.Status, InvoiceStatus.Rejected).SetProperty(i => i.LastErrorCode, InvoiceProblemNoticePolicy.BuyerRejectedCode));
            AssertRefused(await NoRemoteAsync(world), InvoiceProblemNoticePolicy.BuyerRejectedRefusalCode, 409);
            await SetInvoiceAsync(invoice.Id, x => x.SetProperty(i => i.Status, InvoiceStatus.UnknownResult).SetProperty(i => i.LastErrorCode, (string?)null));
            AssertRefused(await NoRemoteAsync(world), "INVOICE_REMOTE_REFERENCE_EXISTS", 409, "Faturanın sağlayıcıda kaydı var; yeniden gönderilemez. Durumu uzlaştırın.");
            await SetInvoiceAsync(invoice.Id, x => x.SetProperty(i => i.ExternalReference, (string?)null).SetProperty(i => i.InvoiceNumber, (string?)null));

            await using (var db = fixture.CreateContext())
            {
                db.InvoiceSubmissionAttempts.Add(new InvoiceSubmissionAttempt { Id = Guid.CreateVersion7(), TenantId = world.Tenant.Id, InvoiceId = invoice.Id, AttemptNumber = 1, RequestHash = "h", Outcome = "SUCCEEDED", StartedAt = fixture.Now.AddDays(-1) });
                await db.SaveChangesAsync();
            }
            AssertRefused(await NoRemoteAsync(world), "INVOICE_REMOTE_REFERENCE_EXISTS", 409, "Bu fatura için başarılı bir gönderim kaydı var; yeniden gönderilemez.");
            await using (var db = fixture.CreateContext())
                await db.InvoiceSubmissionAttempts.Where(x => x.InvoiceId == invoice.Id).ExecuteUpdateAsync(x => x.SetProperty(a => a.Outcome, "FAILED").SetProperty(a => a.ErrorCode, InvoiceSubmissionOutcomePolicy.UnreadableAnswerCode));
            AssertRefused(await NoRemoteAsync(world), "INVOICE_PROVIDER_ANSWER_AWAITED", 409);

            await using (var db = fixture.CreateContext())
            {
                await db.InvoiceSubmissionAttempts.Where(x => x.InvoiceId == invoice.Id).ExecuteDeleteAsync();
                db.IntegrationJobs.Add(NewJob(world, InvoicingJobTypes.InvoiceSubmit, invoice.Id, JobStatus.Leased));
                await db.SaveChangesAsync();
            }
            AssertRefused(await NoRemoteAsync(world), "INVOICE_SUBMISSION_STILL_RUNNING", 409, "Bu fatura için işlem hâlâ sürüyor olabilir. Birkaç dakika bekleyip tekrar deneyin.");
            // Touched within the last two minutes: still possibly running.
            await using (var db = fixture.CreateContext())
                await db.IntegrationJobs.Where(x => x.TenantId == world.Tenant.Id).ExecuteDeleteAsync();
            await SetInvoiceAsync(invoice.Id, x => x.SetProperty(i => i.UpdatedAt, DateTimeOffset.UtcNow));
            AssertRefused(await NoRemoteAsync(world), "INVOICE_SUBMISSION_STILL_RUNNING", 409);
        }, db => db.Invoices.Add(invoice));

        var none = NewWorld("wf-noremote-none");
        await WithWorldAsync(none, async () => AssertRefused(await NoRemoteAsync(none), "RESOURCE_NOT_FOUND", 404));
    }

    // D-2: where E-Faturam keeps its own reference, the owner must have searched the portal by the order number.
    [PostgreSqlFact]
    public async Task NoRemote_AsksForTheOrderNumberSearchWhereTheProviderIgnoresOurUuid()
    {
        var world = NewWorld("wf-noremote-uuid");
        var invoice = NewInvoice(world, InvoiceStatus.ManualReview, InvoiceProviderIdentityPolicy.UuidNotHonouredCode, issued: false);
        await WithWorldAsync(world, async () =>
        {
            AssertRefused(await NoRemoteAsync(world), InvoiceProviderIdentityPolicy.OrderNumberSearchRequiredCode, 409,
                InvoiceProviderIdentityPolicy.OrderNumberSearchRequiredMessage(world.Order.OrderNumber));
            Assert.True((await NoRemoteAsync(world, searchedByOrderNumber: true)).Value);
            var audit = await ReadAsync(db => db.AuditLogs.AsNoTracking().SingleAsync(x => x.TenantId == world.Tenant.Id && x.Action == "EFATURAM_NO_REMOTE_INVOICE_CONFIRMED"));
            Assert.Equal("operator-searched-provider-portal-by-order-number", audit.Reason);
        }, db => db.Invoices.Add(invoice));
    }

    // The statement opens the resend: the unfinished attempts are closed as the owner's, a stamp of an earlier day goes
    // (B14A-06), and the invoice waits in review with the owner's code for "Yeniden Gönder".
    [PostgreSqlFact]
    public async Task NoRemote_ClosesTheOpenAttemptsAndOpensTheResend()
    {
        var world = NewWorld("wf-noremote-happy");
        var invoice = NewInvoice(world, InvoiceStatus.UnknownResult, issued: false);
        invoice.IssuedAt = fixture.Now.AddDays(-3);
        var started = new InvoiceSubmissionAttempt { Id = Guid.CreateVersion7(), TenantId = world.Tenant.Id, InvoiceId = invoice.Id, AttemptNumber = 1, RequestHash = "h", Outcome = "STARTED", StartedAt = fixture.Now.AddDays(-3) };
        await WithWorldAsync(world, async () =>
        {
            Assert.True((await NoRemoteAsync(world)).Value);
            var stored = await ReadAsync(db => db.Invoices.AsNoTracking().SingleAsync(x => x.Id == invoice.Id));
            Assert.Equal((InvoiceStatus.ManualReview, InvoiceDeliveryPolicies.OperatorConfirmedNoRemoteInvoiceCode, (DateTimeOffset?)null), (stored.Status, stored.LastErrorCode, stored.IssuedAt));
            var attempt = await ReadAsync(db => db.InvoiceSubmissionAttempts.AsNoTracking().SingleAsync(x => x.Id == started.Id));
            Assert.Equal(("FAILED", InvoiceDeliveryPolicies.OperatorConfirmedNoRemoteInvoiceCode), (attempt.Outcome, attempt.ErrorCode));
            Assert.NotNull(attempt.CompletedAt);
            var audit = await ReadAsync(db => db.AuditLogs.AsNoTracking().SingleAsync(x => x.TenantId == world.Tenant.Id && x.Action == "EFATURAM_NO_REMOTE_INVOICE_CONFIRMED"));
            Assert.Equal(("operator-checked-provider-portal", "corr-no-remote"), (audit.Reason, audit.CorrelationId));
            // Now the preview offers the resend of the same draft.
            Assert.Equal("SUBMIT_RETRY", (await RowAsync(world)).NextAction);
        }, db => { db.Invoices.Add(invoice); db.InvoiceSubmissionAttempts.Add(started); });
    }
}

// The two static helpers of the workflow, without a database.
public sealed class InvoicingWorkspaceWorkflowRulesTests
{
    [Theory]
    [InlineData(InvoiceStatus.Accepted, null, null, "DELIVERY_ONLY")]
    [InlineData(InvoiceStatus.MarketplaceFailed, null, "ref", "DELIVERY_ONLY")]
    [InlineData(InvoiceStatus.Completed, null, "ref", "NONE")]
    [InlineData(InvoiceStatus.Rejected, "EFATURAM_FISCAL_PAYLOAD_INVALID", null, "SUBMIT_RETRY")]
    [InlineData(InvoiceStatus.Submitting, "EFATURAM_RATE_LIMITED", null, "SUBMIT_RETRY")]
    [InlineData(InvoiceStatus.Submitting, null, null, "WAIT")]
    [InlineData(InvoiceStatus.UnknownResult, null, null, "WAIT")]
    [InlineData(InvoiceStatus.Submitted, null, "ref", "WAIT")]
    [InlineData(InvoiceStatus.MarketplacePending, null, "ref", "WAIT")]
    [InlineData(InvoiceStatus.Rejected, "EFATURAM_FISCAL_PAYLOAD_INVALID", "ref", "REVIEW")]
    [InlineData(InvoiceStatus.ManualReview, "SOMETHING_ELSE", null, "REVIEW")]
    [InlineData(InvoiceStatus.Cancelled, null, "ref", "REVIEW")]
    public void An_existing_invoices_next_action_follows_its_state(InvoiceStatus status, string? code, string? reference, string expected) =>
        Assert.Equal(expected, InvoiceWorkspaceWorkflow.ExistingInvoiceNextAction(status, code, reference));

    [Theory]
    [InlineData("{}", "{}", "—")]
    [InlineData("{}", """{"taxNumber":"9876543217"}""", "9876543217")]
    public void The_previewed_tax_identity_is_the_one_the_invoice_carries(string customer, string address, string expected) =>
        Assert.Equal(expected, InvoiceWorkspaceWorkflow.ReadTaxIdentity(customer, address));
}
