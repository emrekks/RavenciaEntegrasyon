using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

internal sealed class InvoiceJobCommands(AppDbContext db, IPrivateFileStorage files, IConfiguration configuration, TimeProvider timeProvider, InvoiceLineResolver lineResolver)
{
    public Task<ServiceResult<Guid>> EnqueueSubmitAsync(Guid tenantId, Guid id, long expectedVersion, string idempotencyKey, string correlationId, CancellationToken cancellationToken) =>
        EnqueueSubmitAsync(tenantId, id, expectedVersion, idempotencyKey, correlationId, bulk: false, cancellationToken);

    // bulk: the submission is one of a bulk confirmation, so its job yields to single user actions in the user lane.
    internal async Task<ServiceResult<Guid>> EnqueueSubmitAsync(Guid tenantId, Guid id, long expectedVersion, string idempotencyKey, string correlationId, bool bulk, CancellationToken cancellationToken)
    {
        var invoice = await db.Invoices.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken);
        if (invoice is null) return NotFound<Guid>();
        if (invoice.Version != expectedVersion) return Precondition<Guid>(invoice.Version);
        // E-Faturam 105: the buyer rejected the commercial invoice E-Faturam holds; it is never sent again.
        if (InvoiceProblemNoticePolicy.IsBuyerRejected(invoice.Status, invoice.LastErrorCode)) return BuyerRejected<Guid>();
        if (await IsShopifyManualInvoiceAsync(tenantId, invoice, cancellationToken))
            return ServiceResult<Guid>.Fail("SHOPIFY_MANUAL_INVOICE_ONLY", "Shopify manuel belge kayıtları E-Faturam’a gönderilemez.", 422);
        if (await IsMarketplaceInvoiceCreationDisabledAsync(tenantId, invoice.OrderId, cancellationToken))
            return ServiceResult<Guid>.Fail(MarketplaceInvoiceCreationPolicy.DisabledErrorCode, MarketplaceInvoiceCreationPolicy.DisabledMessage, 422);
        // Drafts validated before these gates existed must not reach the provider either.
        if ((invoice.OriginalInvoiceId is not null ? InvoiceIssuePolicy.AdjustmentFlowUnavailable : await SaleIssueRefusalAsync(tenantId, invoice, cancellationToken)) is { } submitRefusal)
            return Refuse<Guid>(submitRefusal);
        var safePreProviderRetry = CanRetryPreProviderFailure(invoice.Status, invoice.LastErrorCode, invoice.ExternalReference);
        if (invoice.Status != InvoiceStatus.Ready && !safePreProviderRetry)
            return ServiceResult<Guid>.Fail("INVOICE_STATE_INVALID", "Fatura mevcut durumdan E-Faturam gönderimine geçemez.", 409);
        if (invoice.Status == InvoiceStatus.Submitting)
        {
            // A retryable refusal (sign-in, quota) leaves its own job scheduled; a second job would race it.
            var needle = invoice.Id.ToString();
            var activeSubmitJobId = await db.IntegrationJobs.AsNoTracking()
                .Where(job => job.TenantId == tenantId && (job.JobType == InvoicingJobTypes.InvoiceSubmit || job.JobType == InvoicingJobTypes.StageCapabilityProbe)
                    && job.PayloadJson.Contains(needle) && (job.Status == JobStatus.Pending || job.Status == JobStatus.Leased || job.Status == JobStatus.RetryScheduled))
                .Select(job => (Guid?)job.Id).FirstOrDefaultAsync(cancellationToken);
            if (activeSubmitJobId is { } activeJobId) return ServiceResult<Guid>.Ok(activeJobId);
        }
        if (!await WriteGates(tenantId, invoice.ProviderConnectionId, InvoicingCapabilities.InvoiceSubmit, cancellationToken)) return CapabilityUnknown<Guid>(InvoicingCapabilities.InvoiceSubmit);
        var now = timeProvider.GetUtcNow();
        var previousErrorCode = invoice.LastErrorCode;
        InvoiceStatusTransition.Move(invoice, InvoiceStatus.Submitting, null);
        invoice.IssuedAt ??= now;
        invoice.UpdatedAt = now;
        invoice.BumpVersion();
        if (safePreProviderRetry)
            db.AuditLogs.Add(new AuditLog
            {
                TenantId = tenantId,
                Action = "EFATURAM_PRE_PROVIDER_RETRY_ENQUEUED",
                TargetType = "Invoice",
                TargetId = invoice.Id.ToString("D"),
                Reason = $"no-external-reference:{previousErrorCode}",
                CorrelationId = correlationId,
                CreatedAt = now
            });
        return await AddJob(invoice, InvoicingJobTypes.InvoiceSubmit, idempotencyKey, correlationId, cancellationToken, bulk: bulk);
    }

    public async Task<ServiceResult<Guid>> EnqueueStageCapabilityProbeAsync(Guid tenantId, Guid id, long expectedVersion, string idempotencyKey, string correlationId, CancellationToken cancellationToken)
    {
        var invoice = await db.Invoices.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken);
        if (invoice is null) return NotFound<Guid>();
        if (invoice.Version != expectedVersion) return Precondition<Guid>(invoice.Version);
        if (await IsShopifyManualInvoiceAsync(tenantId, invoice, cancellationToken)) return ServiceResult<Guid>.Fail("SHOPIFY_MANUAL_INVOICE_ONLY", "Shopify manuel belge kayıtlarında provider testi yapılamaz.", 422);
        if (await IsMarketplaceInvoiceCreationDisabledAsync(tenantId, invoice.OrderId, cancellationToken))
            return ServiceResult<Guid>.Fail(MarketplaceInvoiceCreationPolicy.DisabledErrorCode, MarketplaceInvoiceCreationPolicy.DisabledMessage, 422);
        var safeReplay = IsSafeStageReplay(invoice.Status, invoice.LastErrorCode, invoice.ExternalReference);
        if (invoice.Status != InvoiceStatus.Ready && !safeReplay || invoice.InvoiceType != "EARSIVFATURA" || !string.IsNullOrWhiteSpace(invoice.ExternalReference))
            return ServiceResult<Guid>.Fail("STAGE_INVOICE_FIXTURE_INVALID", "Bu test işlemi yalnız gönderilmemiş, hazır bir test faturasında çalışır.", 409);
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == invoice.ProviderConnectionId && x.PlatformCode == "TRENDYOL_EFATURAM", cancellationToken);
        if (connection is null || !string.Equals(connection.Environment, "STAGE", StringComparison.OrdinalIgnoreCase) || !string.Equals(connection.ExternalStoreId, "Ravencia - Ravencia", StringComparison.Ordinal))
            return ServiceResult<Guid>.Fail("STAGE_INVOICE_FIXTURE_REQUIRED", "Bu test işlemi yalnız E-Faturam test hesabındaki faturada çalışır.", 422);
        // The probe submits a test invoice to the provider: both write switches apply to the test account too (owner decision, 10 Dec 2026).
        if (!configuration.GetValue<bool>("FeatureFlags:ExternalWrites") || !ConnectionWritesEnabled(connection.SettingsJson))
            return ServiceResult<Guid>.Fail("EXTERNAL_WRITES_DISABLED", "Global veya connection dış yazma anahtarı kapalı; test faturası gönderilmedi.", 422);
        InvoiceStatusTransition.SetStatus(invoice, InvoiceStatus.Submitting); invoice.IssuedAt ??= timeProvider.GetUtcNow(); invoice.UpdatedAt = timeProvider.GetUtcNow(); invoice.BumpVersion();
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = tenantId,
            Action = "EFATURAM_STAGE_CAPABILITY_PROBE_ENQUEUED",
            TargetType = "Invoice",
            TargetId = invoice.Id.ToString("D"),
            Reason = safeReplay ? "no-external-reference-authentication-replay" : "auditli-stage-test-order",
            CorrelationId = correlationId,
            CreatedAt = timeProvider.GetUtcNow()
        });
        return await AddJob(invoice, InvoicingJobTypes.StageCapabilityProbe, idempotencyKey, correlationId, cancellationToken);
    }

    public async Task<ServiceResult<Guid>> EnqueueCancellationAsync(Guid tenantId, Guid id, long expectedVersion, string idempotencyKey, string correlationId, CancellationToken cancellationToken)
    {
        var invoice = await db.Invoices.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken);
        if (invoice is null) return NotFound<Guid>();
        if (await IsShopifyManualInvoiceAsync(tenantId, invoice, cancellationToken)) return ServiceResult<Guid>.Fail("SHOPIFY_MANUAL_INVOICE_ONLY", "Shopify manuel belge kayıtlarında dış iptal işlemi yapılamaz.", 422);
        if (invoice.InvoiceType != "EARSIVFATURA")
            return ServiceResult<Guid>.Fail("EINVOICE_CANCELLATION_WORKFLOW_REQUIRED", "Bu otomatik iptal servisi yalnız E-Arşiv faturalar içindir; E-Fatura için mevzuata uygun itiraz/iptal süreci manuel yürütülmelidir.", 422);
        // The cancellation and the stop of the waiting deliveries are saved in one transaction.
        // A refused cancellation, or a pending one whose job ended, is requested again; a running one is waited for.
        // An issued invoice in the owner's review is cancelled only for a cancelled order or an open adjustment notice (A-2).
        var fromReview = invoice.Status == InvoiceStatus.ManualReview;
        if (fromReview ? !await CancellationFromReviewAllowedAsync(invoice, cancellationToken)
                : !InvoiceCancellationOutcomePolicy.CanRequest(invoice.Status, await HasActiveInvoiceJobAsync(tenantId, invoice.Id, cancellationToken)))
            return ServiceResult<Guid>.Fail("INVOICE_STATE_INVALID", invoice.Status == InvoiceStatus.CancellationPending
                ? "Bu faturanın iptal işlemi hâlâ sürüyor. Birkaç dakika bekleyip tekrar deneyin."
                : fromReview
                    ? "İncelemedeki fatura yalnız siparişi iptal edildiyse veya düzeltme uyarısı açıksa iptal edilebilir."
                    : "Fatura mevcut durumdan bu işleme geçemez.", 409);
        await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        InvoiceStatus[] cancellable = fromReview
            ? [InvoiceStatus.ManualReview]
            : [InvoiceStatus.Accepted, InvoiceStatus.Completed, InvoiceStatus.AdjustmentRequired, InvoiceStatus.CancellationRejected, InvoiceStatus.CancellationPending];
        var queued = await EnqueueWrite(tenantId, id, expectedVersion, idempotencyKey, correlationId, InvoicingJobTypes.InvoiceCancellation, InvoicingCapabilities.InvoiceCancel, cancellable, InvoiceStatus.CancellationPending, cancellationToken);
        if (!queued.Succeeded) return queued;
        // A delivery still waiting in the queue would send the link of an invoice that is being cancelled.
        if (await InvoiceAdjustmentTracking.CancelPendingDeliveryJobsAsync(db, tenantId, id, timeProvider.GetUtcNow(), cancellationToken) > 0)
            await SaveSkippingJobsTakenMeanwhileAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return queued;
    }

    // A waiting delivery job a worker leased (or an operator changed) between the read and this save keeps its new
    // state: the delivery itself refuses an invoice in cancellation (InvoiceDeliveryGuardPolicy). The other changes are saved.
    private async Task SaveSkippingJobsTakenMeanwhileAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return;
            }
            catch (DbUpdateConcurrencyException exception)
            {
                var jobs = exception.Entries.Where(entry => entry.Entity is IntegrationJob).ToList();
                if (jobs.Count == 0 || jobs.Count != exception.Entries.Count) throw;
                foreach (var entry in jobs) entry.State = EntityState.Detached;
            }
        }
    }

    public async Task<ServiceResult<Guid>> EnqueueReconcileAsync(Guid tenantId, Guid id, string idempotencyKey, string correlationId, CancellationToken cancellationToken)
    {
        var invoice = await db.Invoices.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken); if (invoice is null) return NotFound<Guid>();
        if (await IsShopifyManualInvoiceAsync(tenantId, invoice, cancellationToken)) return ServiceResult<Guid>.Fail("SHOPIFY_MANUAL_INVOICE_ONLY", "Shopify manuel belge kayıtları için dış provider eşitlemesi kullanılamaz.", 422);
        if (invoice.Status is not (InvoiceStatus.UnknownResult or InvoiceStatus.Submitted or InvoiceStatus.MarketplacePending or InvoiceStatus.MarketplaceFailed or InvoiceStatus.CancellationPending))
            return ServiceResult<Guid>.Fail("INVOICE_STATE_INVALID", "Bu durumda provider reconciliation çalıştırılamaz.", 409);
        // Without a provider reference the status query cannot run; the job would only be rejected.
        if (!CanReconcileWithProvider(invoice.Status, invoice.ExternalReference))
            return ServiceResult<Guid>.Fail("INVOICE_REMOTE_REFERENCE_MISSING",
                "Sağlayıcıdan fatura referansı alınmadığı için durum sorgulanamaz. E-Faturam portalında bu faturanın olmadığını doğruladıysanız 'Sağlayıcıda Fatura Yok, Yeniden Gönder' işlemini kullanın.", 409);
        if (!await ReadGate(tenantId, invoice.ProviderConnectionId, InvoicingCapabilities.InvoiceStatusRead, cancellationToken)) return CapabilityUnknown<Guid>(InvoicingCapabilities.InvoiceStatusRead);
        return await AddJob(invoice, InvoicingJobTypes.InvoiceReconcile, idempotencyKey, correlationId, cancellationToken);
    }

    public Task<ServiceResult<Guid>> EnqueueDeliveryAsync(Guid tenantId, Guid id, string idempotencyKey, string correlationId, CancellationToken cancellationToken) =>
        EnqueueDeliveryAsync(tenantId, id, idempotencyKey, correlationId, bulk: false, cancellationToken);

    // ownerRetry: the owner's "Tekrar Gönder" (RetryDeliveryAsync), checked by InvoiceDeliveryRetryReader. It also sends a
    // MarketplacePending invoice that sent nothing (no delivery state), and reopens a delivery the marketplace refused
    // (FAILED) so the job reads the package again before writing.
    internal async Task<ServiceResult<Guid>> EnqueueDeliveryAsync(Guid tenantId, Guid id, string idempotencyKey, string correlationId, bool bulk, CancellationToken cancellationToken, bool ownerRetry = false)
    {
        var invoice = await db.Invoices.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken); if (invoice is null) return NotFound<Guid>();
        if (await IsShopifyManualInvoiceAsync(tenantId, invoice, cancellationToken)) return ServiceResult<Guid>.Fail("SHOPIFY_MANUAL_INVOICE_ONLY", "Shopify manuel belge kayıtları pazaryeri fatura aktarımına gönderilemez.", 422);
        // At most one delivery job of an invoice waits or runs at a time, whatever key asked for it
        // (InvoiceDeliveryJobHygiene): a second request gets that job and changes nothing.
        if (await InvoiceDeliveryJobHygiene.OpenJobAsync(db, tenantId, invoice.Id, cancellationToken) is { } openJob) return ServiceResult<Guid>.Ok(openJob);
        // A cancelled order's issued invoice is not sent to the marketplace (scan A-2): it needs its e-Arşiv cancellation.
        if (await OrderCancelledAsync(tenantId, invoice.OrderId, cancellationToken))
            return ServiceResult<Guid>.Fail("INVOICE_STATE_INVALID", "Sipariş iptal edildi; fatura pazaryerine iletilmez. Faturanın e-Arşiv iptali gerekli.", 409);
        // A pending invoice, or one the automatic recovery put in review once it ran out (review 2 Dec 2026): an uncertain
        // delivery of it is sent at once as the owner's action, whatever the automatic window says.
        var reviewAfterRecovery = invoice.Status == InvoiceStatus.ManualReview && invoice.LastErrorCode == InvoiceMarketplaceRetryPolicy.AutomaticRecoveryExhausted;
        var ownStates = ownerRetry && (invoice.Status == InvoiceStatus.MarketplacePending || reviewAfterRecovery)
            ? await db.MarketplaceDeliveryStates.AsNoTracking().Where(state => state.TenantId == tenantId && state.InvoiceId == invoice.Id)
                .Select(state => new { state.Status, state.ConnectionId }).ToListAsync(cancellationToken)
            : [];
        var pendingWithoutState = ownerRetry && invoice.Status == InvoiceStatus.MarketplacePending && ownStates.Count == 0;
        // n11, Pazarama, PTT AVM: the owner sends again a delivery whose answer was lost (report item 11). Its state is
        // reopened below; the job reads the package (PTT AVM) or sends a link that replaces the earlier one (n11, Pazarama).
        var uncertainConnectionIds = ownStates.Select(state => state.ConnectionId).Distinct().ToArray();
        var pendingUncertain = ownStates.Any(state => state.Status == "UNKNOWN")
            && ownStates.All(state => InvoiceDeliveryAutoRetryPolicy.StateAllowsOwnerRetry(state.Status, uncertainRetried: true))
            && (await db.PlatformConnections.AsNoTracking().Where(connection => connection.TenantId == tenantId && uncertainConnectionIds.Contains(connection.Id))
                .Select(connection => connection.PlatformCode).ToListAsync(cancellationToken)).All(InvoiceDeliveryAutoRetryPolicy.RetriesUncertainDelivery);
        if (!InvoiceMarketplaceRetryPolicy.CanRetryDelivery(invoice.Status, invoice.LastErrorCode) && !pendingWithoutState && !pendingUncertain)
            return ServiceResult<Guid>.Fail("INVOICE_STATE_INVALID", "Fatura pazaryerine iletime hazır değil.", 409);
        if (!await db.InvoiceDocuments.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id && x.PermanentUrl != null, cancellationToken))
            return ServiceResult<Guid>.Fail("INVOICE_PERMANENT_LINK_REQUIRED", "Pazaryerine iletim için kalıcı HTTPS fatura bağlantısı henüz hazır değil.", 409);
        // The packages the delivery job targets: one a resend or a split replaced is left out.
        var packages = await InvoicingJobProcessor.DeliveryTargetPackages(db, tenantId, invoice).ToListAsync(cancellationToken);
        if (packages.Count == 0) return Invalid<Guid>("packageId", "Faturaya bağlı etkin pazaryeri paketi bulunamadı.");
        var marketplaceConnectionIds = packages.Select(item => item.ConnectionId).Distinct().ToArray();
        var environments = await db.PlatformConnections.AsNoTracking()
            .Where(connection => connection.TenantId == tenantId && (connection.Id == invoice.ProviderConnectionId || marketplaceConnectionIds.Contains(connection.Id)))
            .Select(connection => new { connection.Id, connection.Environment })
            .ToDictionaryAsync(connection => connection.Id, connection => connection.Environment, cancellationToken);
        environments.TryGetValue(invoice.ProviderConnectionId, out var providerEnvironment);
        foreach (var connectionId in marketplaceConnectionIds)
        {
            environments.TryGetValue(connectionId, out var marketplaceEnvironment);
            if (!InvoiceDeliveryEnvironmentPolicy.IsCompatible(providerEnvironment, marketplaceEnvironment))
                return ServiceResult<Guid>.Fail(InvoiceDeliveryEnvironmentPolicy.MismatchErrorCode,
                    InvoiceDeliveryEnvironmentPolicy.DescribeMismatch(providerEnvironment, marketplaceEnvironment), 409);
            if (!await WriteGates(tenantId, connectionId, InvoicingCapabilities.InvoiceDeliver, cancellationToken)) return CapabilityUnknown<Guid>(InvoicingCapabilities.InvoiceDeliver);
        }
        var manualDeliveryRetry = InvoiceMarketplaceRetryPolicy.IsOwnerApprovedRetry(invoice.LastErrorCode);
        var packageIds = packages.Select(item => item.Id).ToArray();
        var deliveryStates = await db.MarketplaceDeliveryStates
            .Where(item => item.TenantId == tenantId && item.InvoiceId == id && packageIds.Contains(item.PackageId!.Value))
            .ToListAsync(cancellationToken);
        if (invoice.LastErrorCode == InvoiceMarketplaceRetryPolicy.RepeatedRemoteFailure)
        {
            foreach (var state in deliveryStates.Where(state => state.Status == "FAILED" && state.ErrorCode == InvoiceMarketplaceRetryPolicy.RepeatedRemoteFailure))
            {
                state.Status = "UNKNOWN";
                state.UpdatedAt = timeProvider.GetUtcNow();
                state.BumpVersion();
            }
        }
        // The owner sends again a delivery the marketplace refused: the state is reopened as retryable (recorded in its
        // history), and the job reads the package before it writes, so an invoice that is there is not sent twice.
        // An uncertain one (n11, Pazarama, PTT AVM) stays UNKNOWN with the owner's code, so its job settles it at once
        // instead of waiting for the automatic schedule: PTT AVM by reading the order first, n11 and Pazarama by sending
        // the link again, which replaces the earlier one.
        if (ownerRetry && pendingUncertain)
            foreach (var state in deliveryStates.Where(state => state.Status == "UNKNOWN"))
                InvoiceAdjustmentTracking.AppendDeliveryHistory(db, state, "UNKNOWN", state.ExternalReference, InvoiceDeliveryAutoRetryPolicy.OwnerRetryCode, timeProvider.GetUtcNow());
        if (ownerRetry)
            foreach (var state in deliveryStates.Where(state => state.Status == "FAILED"))
                InvoiceAdjustmentTracking.AppendDeliveryHistory(db, state, "RETRYABLE_FAILURE", state.ExternalReference, InvoiceDeliveryAutoRetryPolicy.OwnerRetryCode, timeProvider.GetUtcNow());
        // The owner sends again a delivery whose automatic recovery ran out: its automatic count starts again.
        if (invoice.LastErrorCode == InvoiceMarketplaceRetryPolicy.AutomaticRecoveryExhausted)
        {
            InvoiceDeliveryRetryReader.RecordManualAttempt(invoice, timeProvider.GetUtcNow());
            InvoiceStatusTransition.ClearError(invoice);
        }
        InvoiceStatusTransition.SetStatus(invoice, InvoiceStatus.MarketplacePending); invoice.UpdatedAt = timeProvider.GetUtcNow(); invoice.BumpVersion();
        // The reason the automatic delivery was skipped no longer holds once the user sends it.
        if (InvoiceMarketplaceAutoDeliveryPolicy.IsSkipCode(invoice.LastErrorCode)) InvoiceStatusTransition.ClearError(invoice);
        return await AddJob(invoice, InvoicingJobTypes.MarketplaceDelivery, idempotencyKey, correlationId, cancellationToken, packages[0].ConnectionId, manualDeliveryRetry, bulk);
    }

    internal const string RetryDeliveryAction = "RETRY_DELIVERY";

    internal async Task<InvoiceDeliveryRetryView?> DeliveryRetryViewAsync(Invoice invoice, CancellationToken cancellationToken) =>
        (await InvoiceDeliveryRetryReader.LoadAsync(db, invoice.TenantId, [invoice.Id], timeProvider.GetUtcNow(), cancellationToken)).GetValueOrDefault(invoice.Id)?.View;

    // The manual "Tekrar Dene" runs the scheduler's retry at once and starts its count again: a missing document is
    // fetched from E-Faturam (the delivery follows it), a stored one is delivered under the usual gates. The delivery job's
    // state machine still refuses a second write to a package that was STARTED, SUBMITTED or CONFIRMED.
    // Two requests at once run one after the other: the invoice row stays locked from the "no job running" check until
    // the job is queued, so the second one sees the first one's job and gets 409 instead of queueing another.
    public async Task<ServiceResult<Guid>> RetryDeliveryAsync(Guid tenantId, Guid id, string idempotencyKey, string correlationId, CancellationToken cancellationToken)
    {
        await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        await db.Database.ExecuteSqlInterpolatedAsync($"""SELECT 1 FROM billing.invoices WHERE "TenantId" = {tenantId} AND "Id" = {id} FOR UPDATE""", cancellationToken);
        var result = await RetryDeliveryLockedAsync(tenantId, id, idempotencyKey, correlationId, cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private async Task<ServiceResult<Guid>> RetryDeliveryLockedAsync(Guid tenantId, Guid id, string idempotencyKey, string correlationId, CancellationToken cancellationToken)
    {
        var invoice = await db.Invoices.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken); if (invoice is null) return NotFound<Guid>();
        if (await IsShopifyManualInvoiceAsync(tenantId, invoice, cancellationToken)) return ServiceResult<Guid>.Fail("SHOPIFY_MANUAL_INVOICE_ONLY", "Shopify manuel belge kayıtları pazaryeri fatura aktarımına gönderilemez.", 422);
        // The request's key names this attempt; a long one is hashed so the job keys stay within their 256 characters.
        var retryKey = $"delivery-retry:manual:{(idempotencyKey.Length <= 96 ? idempotencyKey : Hash(idempotencyKey)[..32])}";
        var fetchKey = $"{InvoicingJobTypes.InvoiceDocumentFetch}:{invoice.Id}:{retryKey}";
        var deliveryKey = $"{InvoicingJobTypes.MarketplaceDelivery}:{invoice.Id}:{retryKey}";
        var replay = await db.IntegrationJobs.AsNoTracking()
            .Where(job => job.TenantId == tenantId && (job.JobDedupKey == fetchKey || job.JobDedupKey == deliveryKey))
            .Select(job => (Guid?)job.Id).FirstOrDefaultAsync(cancellationToken);
        if (replay is { } replayedJob) return ServiceResult<Guid>.Ok(replayedJob);
        var now = timeProvider.GetUtcNow();
        var entry = (await InvoiceDeliveryRetryReader.LoadAsync(db, tenantId, [invoice.Id], now, cancellationToken)).GetValueOrDefault(invoice.Id);
        if (entry is null) return ServiceResult<Guid>.Fail(InvoiceDeliveryAutoRetryPolicy.NotApplicableCode, "Bu faturada yeniden denenecek bir belge alma veya pazaryerine iletim yok.", 409);
        if (entry.HasActiveJob) return ServiceResult<Guid>.Fail(InvoiceDeliveryAutoRetryPolicy.AlreadyRunningCode, "Bu faturanın belge alma veya iletim işi zaten sürüyor; bitmesini bekleyin.", 409);
        if (entry.EffectiveOwnerNeed == InvoiceDeliveryRetryNeed.Deliver)
        {
            // Only the issued invoice's stored link is sent again; no invoice is issued here.
            var delivery = await EnqueueDeliveryAsync(tenantId, id, retryKey, correlationId, bulk: false, cancellationToken, ownerRetry: true);
            if (!delivery.Succeeded) return delivery;
            InvoiceDeliveryRetryReader.RecordManualAttempt(invoice, now);
            await db.SaveChangesAsync(cancellationToken);
            return delivery;
        }
        // A read of the invoice E-Faturam already holds, like the fetch after acceptance.
        InvoiceDeliveryRetryReader.RecordManualAttempt(invoice, now);
        var job = InvoiceDeliveryRetryReader.NewDocumentFetchJob(invoice, retryKey,
            InvoiceJobPriority(InvoicingJobTypes.MarketplaceDelivery), correlationId, now, "user");
        db.IntegrationJobs.Add(job);
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<Guid>.Ok(job.Id);
    }

    public async Task<ServiceResult<(Stream Content, string MimeType, string FileName)>> OpenDocumentAsync(Guid tenantId, Guid invoiceId, Guid documentId, CancellationToken cancellationToken)
    {
        var row = await (from document in db.InvoiceDocuments.AsNoTracking()
                         join asset in db.FileAssets.AsNoTracking() on new { document.TenantId, Id = document.FileAssetId } equals new { asset.TenantId, asset.Id }
                         where document.TenantId == tenantId && document.InvoiceId == invoiceId && document.Id == documentId
                            && db.Invoices.Any(invoice => invoice.TenantId == tenantId && invoice.Id == document.InvoiceId
                                && db.Orders.Any(order => order.TenantId == tenantId && order.Id == invoice.OrderId
                                    && db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == order.ConnectionId && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")))
                                && db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == invoice.ProviderConnectionId && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")))
                         select new { asset.RelativePath, asset.MimeType, asset.OriginalNameSafe }).SingleOrDefaultAsync(cancellationToken);
        return row is null ? NotFound<(Stream, string, string)>()
            : ServiceResult<(Stream, string, string)>.Ok((await files.OpenReadAsync(tenantId, row.RelativePath, cancellationToken), row.MimeType, row.OriginalNameSafe ?? $"invoice-{documentId:N}"));
    }

    private async Task<ServiceResult<Guid>> EnqueueWrite(Guid tenantId, Guid id, long expectedVersion, string idempotencyKey, string correlationId,
        string jobType, string capability, InvoiceStatus[] states, InvoiceStatus next, CancellationToken cancellationToken)
    {
        var invoice = await db.Invoices.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken); if (invoice is null) return NotFound<Guid>();
        if (invoice.Version != expectedVersion) return Precondition<Guid>(invoice.Version);
        if (await IsShopifyManualInvoiceAsync(tenantId, invoice, cancellationToken)) return ServiceResult<Guid>.Fail("SHOPIFY_MANUAL_INVOICE_ONLY", "Shopify manuel belge kayıtlarında dış fatura işlemi yapılamaz.", 422);
        if (!states.Contains(invoice.Status) || !InvoiceStateMachine.CanTransition(invoice.Status, next)) return ServiceResult<Guid>.Fail("INVOICE_STATE_INVALID", "Fatura mevcut durumdan bu işleme geçemez.", 409);
        if (!await WriteGates(tenantId, invoice.ProviderConnectionId, capability, cancellationToken)) return CapabilityUnknown<Guid>(capability);
        InvoiceStatusTransition.SetStatus(invoice, next); invoice.UpdatedAt = timeProvider.GetUtcNow();
        if (jobType == InvoicingJobTypes.InvoiceSubmit) invoice.IssuedAt ??= invoice.UpdatedAt; invoice.BumpVersion(); return await AddJob(invoice, jobType, idempotencyKey, correlationId, cancellationToken);
    }

    internal async Task<ServiceResult<Guid>> AddJob(Invoice invoice, string jobType, string idempotencyKey, string correlationId, CancellationToken cancellationToken, Guid? connectionId = null, bool manualDeliveryRetry = false, bool bulk = false)
    {
        var dedup = $"{jobType}:{invoice.Id}:{idempotencyKey}";
        var payload = JsonSerializer.Serialize(new { invoiceId = invoice.Id, manualDeliveryRetry });
        // J4 (KUYRUK-8): a job with this key in any state is the job.
        var enqueued = await Jobs.JobEnqueuer.EnqueueAsync(db, new IntegrationJobRequest(invoice.TenantId, connectionId ?? invoice.ProviderConnectionId, jobType, payload, dedup, correlationId, timeProvider.GetUtcNow())
        { EffectIdempotencyKey = $"{jobType}:{invoice.Id}:{idempotencyKey}", Priority = InvoiceJobPriority(jobType, bulk) }, JobDedupPolicy.ReuseAnyWithKey, cancellationToken);
        if (!enqueued.Created) return ServiceResult<Guid>.Ok(enqueued.JobId);
        await db.SaveChangesAsync(cancellationToken); return ServiceResult<Guid>.Ok(enqueued.JobId);
    }

    // Submission and delivery run in the user lane: a single request ahead of everything, a bulk or automatic one
    // after the single requests there, so a large batch cannot hold up the next click.
    internal static int InvoiceJobPriority(string jobType, bool bulk = false) =>
        jobType is InvoicingJobTypes.InvoiceSubmit or InvoicingJobTypes.MarketplaceDelivery ? JobPriorityPolicy.ForUserLane(bulk) : 0;

    // The order's own status says CANCELLED; any other status (or none) is not read as cancelled.
    private Task<bool> OrderCancelledAsync(Guid tenantId, Guid orderId, CancellationToken cancellationToken) =>
        db.Orders.AsNoTracking().AnyAsync(order => order.TenantId == tenantId && order.Id == orderId
            && (order.DerivedStatus == "CANCELLED" || order.DerivedStatus == "CANCELED"), cancellationToken);

    // Scan A-2: an issued e-Archive in review whose order was cancelled, or whose adjustment notice the invoice scan opened.
    private async Task<bool> CancellationFromReviewAllowedAsync(Invoice invoice, CancellationToken cancellationToken)
    {
        if (!InvoiceCancellationOutcomePolicy.CanRequestFromReview(invoice.Status, invoice.InvoiceType, invoice.ExternalReference, issuedAtProvider: true, orderCancelled: true, adjustmentNoticeOpen: true)) return false;
        // Issued for certain: the provider answered a submission with success, or its document was fetched.
        var issued = await db.InvoiceSubmissionAttempts.AsNoTracking().AnyAsync(attempt => attempt.TenantId == invoice.TenantId && attempt.InvoiceId == invoice.Id && attempt.Outcome == "SUCCEEDED", cancellationToken)
            || await db.InvoiceDocuments.AsNoTracking().AnyAsync(document => document.TenantId == invoice.TenantId && document.InvoiceId == invoice.Id, cancellationToken);
        if (!issued) return false;
        var orderCancelled = await OrderCancelledAsync(invoice.TenantId, invoice.OrderId, cancellationToken);
        var noticeKey = InvoiceAdjustmentTracking.AdjustmentIssueKey(invoice.Id);
        var noticeOpen = !orderCancelled && await db.OperationalIssues.AsNoTracking().AnyAsync(issue => issue.TenantId == invoice.TenantId && issue.DedupeKey == noticeKey
            && issue.Code == InvoiceAdjustmentTracking.AdjustmentRequiredCode && issue.Status == IssueStatus.Open, cancellationToken);
        return InvoiceCancellationOutcomePolicy.CanRequestFromReview(invoice.Status, invoice.InvoiceType, invoice.ExternalReference, issued, orderCancelled, noticeOpen);
    }

    internal async Task<IReadOnlyList<string>> AllowedActions(Invoice invoice, PlatformConnection? connection, CancellationToken cancellationToken)
    {
        if (ShopifyManualInvoicePolicy.IsManualOnly(connection?.PlatformCode, invoice.SequencePurpose)
            || await IsShopifyManualInvoiceAsync(invoice.TenantId, invoice, cancellationToken)) return [];
        var actions = new List<string>(); if (invoice.Status is InvoiceStatus.Draft or InvoiceStatus.ValidationFailed) actions.Add("VALIDATE");
        if ((invoice.Status == InvoiceStatus.Ready || CanRetryPreProviderFailure(invoice.Status, invoice.LastErrorCode, invoice.ExternalReference))
            && await WriteGates(invoice.TenantId, invoice.ProviderConnectionId, InvoicingCapabilities.InvoiceSubmit, cancellationToken)) actions.Add("SUBMIT");
        if (AllowsStageCapabilityProbe(invoice.Status, invoice.LastErrorCode, invoice.ExternalReference, invoice.InvoiceType, connection)) actions.Add("STAGE_CAPABILITY_PROBE");
        if (invoice.Status is (InvoiceStatus.UnknownResult or InvoiceStatus.Submitted) && CanReconcileWithProvider(invoice.Status, invoice.ExternalReference)
            && await ReadGate(invoice.TenantId, invoice.ProviderConnectionId, InvoicingCapabilities.InvoiceStatusRead, cancellationToken)) actions.Add("RECONCILE");
        // A delivery stopped for the owner's review (InvoiceMarketplaceRetryPolicy.IsDeliveryReview) is sent again only from here.
        // A cancelled order's invoice is offered no delivery (EnqueueDeliveryAsync refuses it, scan A-2).
        if ((invoice.Status is (InvoiceStatus.Accepted or InvoiceStatus.MarketplaceFailed) || InvoiceMarketplaceRetryPolicy.IsDeliveryReview(invoice.Status, invoice.LastErrorCode))
            && !await OrderCancelledAsync(invoice.TenantId, invoice.OrderId, cancellationToken))
        {
            var packageConnections = await db.ShipmentPackages.AsNoTracking()
                .Where(item => item.TenantId == invoice.TenantId && (invoice.PackageId == null
                    ? item.OrderId == invoice.OrderId && item.Status != ShipmentPackageStatus.Cancelled
                    : item.Id == invoice.PackageId.Value))
                .Select(item => item.ConnectionId).Distinct().ToListAsync(cancellationToken);
            var permanentLinkReady = await db.InvoiceDocuments.AsNoTracking().AnyAsync(x => x.TenantId == invoice.TenantId && x.InvoiceId == invoice.Id && x.PermanentUrl != null, cancellationToken);
            var providerEnvironment = await db.PlatformConnections.AsNoTracking().Where(item => item.TenantId == invoice.TenantId && item.Id == invoice.ProviderConnectionId).Select(item => item.Environment).SingleOrDefaultAsync(cancellationToken);
            var allConnectionsReady = packageConnections.Count > 0;
            foreach (var packageConnectionId in packageConnections)
            {
                var environment = await db.PlatformConnections.AsNoTracking().Where(item => item.TenantId == invoice.TenantId && item.Id == packageConnectionId).Select(item => item.Environment).SingleOrDefaultAsync(cancellationToken);
                allConnectionsReady &= InvoiceDeliveryEnvironmentPolicy.IsCompatible(providerEnvironment, environment)
                    && await WriteGates(invoice.TenantId, packageConnectionId, InvoicingCapabilities.InvoiceDeliver, cancellationToken);
            }
            // "Tekrar Dene" stands for the document fetch and the delivery while the invoice is in the retry; the plain
            // delivery would only repeat it next to it.
            var retry = (await InvoiceDeliveryRetryReader.LoadAsync(db, invoice.TenantId, [invoice.Id], timeProvider.GetUtcNow(), cancellationToken)).GetValueOrDefault(invoice.Id);
            if (retry is { HasActiveJob: false }) actions.Add(RetryDeliveryAction);
            else if (permanentLinkReady && allConnectionsReady) actions.Add("DELIVER");
        }
        // Issued, delivery started, nothing sent and its job ended: "Tekrar Gönder" sends the stored link again.
        else if (invoice.Status == InvoiceStatus.MarketplacePending
            && (await InvoiceDeliveryRetryReader.LoadAsync(db, invoice.TenantId, [invoice.Id], timeProvider.GetUtcNow(), cancellationToken)).GetValueOrDefault(invoice.Id) is { HasActiveJob: false })
            actions.Add(RetryDeliveryAction);
        if (invoice.InvoiceType == "EARSIVFATURA" && invoice.Status is (InvoiceStatus.Accepted or InvoiceStatus.Completed or InvoiceStatus.AdjustmentRequired or InvoiceStatus.CancellationRejected or InvoiceStatus.CancellationPending)
            && InvoiceCancellationOutcomePolicy.CanRequest(invoice.Status, invoice.Status == InvoiceStatus.CancellationPending && await HasActiveInvoiceJobAsync(invoice.TenantId, invoice.Id, cancellationToken))
            && await WriteGates(invoice.TenantId, invoice.ProviderConnectionId, InvoicingCapabilities.InvoiceCancel, cancellationToken)) actions.Add("CANCEL");
        else if (invoice.Status == InvoiceStatus.ManualReview && await CancellationFromReviewAllowedAsync(invoice, cancellationToken)
            && await WriteGates(invoice.TenantId, invoice.ProviderConnectionId, InvoicingCapabilities.InvoiceCancel, cancellationToken)) actions.Add("CANCEL");
        if (invoice.Status == InvoiceStatus.CancellationPending && await ReadGate(invoice.TenantId, invoice.ProviderConnectionId, InvoicingCapabilities.InvoiceStatusRead, cancellationToken)) actions.Add("RECONCILE");
        return actions;
    }

    internal async Task<bool> IsShopifyManualInvoiceAsync(Guid tenantId, Invoice invoice, CancellationToken cancellationToken)
    {
        if (string.Equals(invoice.SequencePurpose, ShopifyManualInvoicePolicy.TrackingSequencePurpose, StringComparison.OrdinalIgnoreCase)) return true;
        return await db.PlatformConnections.AsNoTracking().AnyAsync(connection => connection.TenantId == tenantId && connection.Id == invoice.ProviderConnectionId && connection.PlatformCode == PlatformCodes.Shopify, cancellationToken);
    }

    // A job of this invoice that has not ended: waiting, leased or scheduled for a retry.
    private Task<bool> HasActiveInvoiceJobAsync(Guid tenantId, Guid invoiceId, CancellationToken cancellationToken)
    {
        var needle = invoiceId.ToString();
        return db.IntegrationJobs.AsNoTracking().AnyAsync(job => job.TenantId == tenantId && job.PayloadJson.Contains(needle)
            && (job.Status == JobStatus.Pending || job.Status == JobStatus.Leased || job.Status == JobStatus.RetryScheduled), cancellationToken);
    }

    private async Task<bool> IsMarketplaceInvoiceCreationDisabledAsync(Guid tenantId, Guid orderId, CancellationToken cancellationToken)
    {
        var settings = await db.Orders.AsNoTracking()
            .Where(order => order.TenantId == tenantId && order.Id == orderId)
            .Join(db.PlatformConnections.AsNoTracking().Where(connection => connection.TenantId == tenantId), order => order.ConnectionId, connection => connection.Id,
                (_, connection) => new { connection.PlatformCode, connection.SettingsJson })
            .SingleOrDefaultAsync(cancellationToken);
        return settings is not null
            && ActiveIntegrationScope.IsMarketplace(settings.PlatformCode)
            && !MarketplaceInvoiceCreationPolicy.IsEnabled(settings.PlatformCode, settings.SettingsJson);
    }

    internal async Task<bool> WriteGates(Guid tenantId, Guid connectionId, string capability, CancellationToken cancellationToken)
    {
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId, cancellationToken);
        if (connection is null) return false;
        if (string.Equals(capability, InvoicingCapabilities.InvoiceDeliver, StringComparison.Ordinal))
        {
            if (!configuration.GetValue<bool>("FeatureFlags:InvoiceMarketplaceDeliveryWrites")) return false;
            if (string.Equals(connection.PlatformCode, PlatformCodes.Shopify, StringComparison.OrdinalIgnoreCase))
            {
                var evidence = await db.PlatformCapabilities.AsNoTracking()
                    .Where(item => item.TenantId == tenantId && item.ConnectionId == connectionId && item.Code == capability)
                    .ToListAsync(cancellationToken);
                if (evidence.Count != 1 || !CapabilityEvidencePolicy.IsVerifiedWriteCapability(evidence[0], connection, capability)) return false;
            }
        }
        // Hepsiburada invoice delivery is gated by the connection's external write switch like the other marketplaces; the adapter itself
        // reads the package before and after the write, so it needs no separate hand-entered capability evidence.
        if (string.Equals(connection.PlatformCode, PlatformCodes.Hepsiburada, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(capability, InvoicingCapabilities.InvoiceDeliver, StringComparison.Ordinal))
        {
            var evidence = await db.PlatformCapabilities.AsNoTracking().AnyAsync(x =>
                x.TenantId == tenantId
                && x.ConnectionId == connectionId
                && x.Code == capability
                && x.SupportLevel == CapabilitySupportLevel.Supported
                && x.Environment == connection.Environment
                && x.StoreScope == connection.ExternalStoreId
                && x.VerifiedAt != null
                && x.FixtureChecksum != null,
                cancellationToken);
            if (!evidence) return false;
        }
        var enabled = ConnectionWritesEnabled(connection.SettingsJson);
        var manual = new AdapterContext(tenantId, connectionId, "runtime-gate", "runtime-gate", timeProvider.GetUtcNow());
        return IntegrationRuntimePolicy.AllowsManualWrite(connection, manual, configuration.GetValue<bool>("FeatureFlags:ExternalWrites"), enabled);
    }

    internal async Task<string> DeliveryBlockedReasonAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId, cancellationToken);
        if (connection is null) return "Pazaryeri bağlantısı bulunamadı.";
        if (!configuration.GetValue<bool>("FeatureFlags:InvoiceMarketplaceDeliveryWrites")) return "Sunucuda pazaryerine fatura iletme anahtarı kapalı.";
        if (!configuration.GetValue<bool>("FeatureFlags:ExternalWrites")) return "Sunucudaki genel dış yazma anahtarı kapalı.";
        // A connection whose settings changed is tested again and comes back VERIFIED: it reads, but writes wait for it
        // to be activated, which the panel shows as connected; say what to do.
        if (string.Equals(connection.Status, "VERIFIED", StringComparison.OrdinalIgnoreCase))
            return $"{connection.DisplayName} bağlantısı test edildi ama etkinleştirilmedi. Entegrasyonlar sayfasında bağlantının menüsünden “Bağlantıyı Aktifleştir”i seçin.";
        if (!IntegrationRuntimePolicy.IsActive(connection)) return $"{connection.DisplayName} bağlantısı aktif değil.";
        if (!ConnectionWritesEnabled(connection.SettingsJson)) return $"{connection.DisplayName} bağlantısında dış yazma kapalı. Entegrasyonlar sayfasından dış yazma anahtarını açın.";
        return "Bu pazaryeri için fatura iletme izni doğrulanamadı.";
    }

    internal async Task<bool> ReadGate(Guid tenantId, Guid connectionId, string capability, CancellationToken cancellationToken)
    {
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId, cancellationToken);
        return connection is not null && IntegrationRuntimePolicy.AllowsManualRead(connection);
    }

    private static bool ConnectionWritesEnabled(string settings) => ConnectionSettings.ExternalWritesEnabled(settings);

    public async Task<ServiceResult<Guid>> EnqueueOrderInvoiceReconciliationAsync(
        Guid tenantId,
        Guid orderId,
        string idempotencyKey,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var order = await db.Orders.AsNoTracking()
            .SingleOrDefaultAsync(item => item.TenantId == tenantId && item.Id == orderId, cancellationToken);
        if (order is null) return NotFound<Guid>();

        var connection = await db.PlatformConnections.AsNoTracking()
            .SingleOrDefaultAsync(item => item.TenantId == tenantId && item.Id == order.ConnectionId, cancellationToken);
        if (connection is null || connection.PlatformCode is not (PlatformCodes.Trendyol or PlatformCodes.Hepsiburada or PlatformCodes.Shopify or PlatformCodes.N11 or PlatformCodes.PttAvm))
            return ServiceResult<Guid>.Fail("INVOICE_MARKETPLACE_UNSUPPORTED", "Bu sipariş için pazaryeri fatura kontrolü desteklenmiyor.", 422);
        if (connection.Status is not ("ACTIVE" or "VERIFIED") || !IntegrationRuntimePolicy.AllowsManualRead(connection))
            return ServiceResult<Guid>.Fail("INVOICE_MARKETPLACE_READ_UNAVAILABLE", "Pazaryeri bağlantısı şu anda salt okunur durum kontrolüne uygun değil.", 409);
        if (!await db.ShipmentPackages.AsNoTracking().AnyAsync(package => package.TenantId == tenantId
                && package.OrderId == orderId && package.Status != ShipmentPackageStatus.Cancelled,
                cancellationToken))
            return ServiceResult<Guid>.Fail("INVOICE_PACKAGE_REQUIRED", "Siparişte kontrol edilecek etkin paket bulunamadı.", 422);
        if (string.IsNullOrWhiteSpace(order.ExternalOrderId))
            return ServiceResult<Guid>.Fail("INVOICE_EXTERNAL_ORDER_ID_MISSING", "Pazaryerindeki sipariş kimliği bulunamadığı için durum kontrolü kuyruğa alınamadı.", 409);

        var normalizedKey = idempotencyKey.Trim();
        if (normalizedKey.Length is < 1 or > 200)
            return ServiceResult<Guid>.Fail("IDEMPOTENCY_KEY_INVALID", "İstek anahtarı geçersiz; sayfayı yenileyip yeniden deneyin.", 400);
        var jobType = MarketplaceJobTypes.ForPlatform(connection.PlatformCode, MarketplaceJobTypes.OrderInvoiceReconciliation);
        var dedup = $"workspace-invoice-check:{connection.Id:N}:{order.Id:N}:{Hash(normalizedKey)}";
        var now = timeProvider.GetUtcNow();
        var payload = JsonSerializer.Serialize(new { connectionId = connection.Id, targetOrderId = order.Id, batchSize = 1 });
        // J4 (KUYRUK-8): a check with this key in any state is the check.
        var enqueued = await Jobs.JobEnqueuer.EnqueueAsync(db, new IntegrationJobRequest(tenantId, connection.Id, jobType, payload, dedup, correlationId, now)
        {
            Priority = JobPriorityPolicy.UserAction,
            TriggerType = "user",
            CreatedAt = now
        }, JobDedupPolicy.ReuseAnyWithKey, cancellationToken);
        if (!enqueued.Created) return ServiceResult<Guid>.Ok(enqueued.JobId);
        var job = enqueued.Job!;
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return ServiceResult<Guid>.Ok(job.Id);
        }
        catch (DbUpdateException)
        {
            db.Entry(job).State = EntityState.Detached;
            var existing = await db.IntegrationJobs.AsNoTracking()
                .SingleOrDefaultAsync(candidate => candidate.TenantId == tenantId && candidate.JobType == jobType && candidate.JobDedupKey == dedup, cancellationToken);
            return existing is not null
                ? ServiceResult<Guid>.Ok(existing.Id)
                : ServiceResult<Guid>.Fail("INVOICE_RECONCILIATION_QUEUE_FAILED", "Fatura durum kontrolü kuyruğa alınamadı. Yenileyip tekrar deneyin.", 409);
        }
    }

    private Task<InvoiceIssueRefusal?> SaleIssueRefusalAsync(Guid tenantId, Invoice invoice, CancellationToken cancellationToken) => lineResolver.SaleIssueRefusalAsync(tenantId, invoice, cancellationToken);

    private static ServiceResult<T> Invalid<T>(string field, string message) => InvoicingResults.Invalid<T>(field, message);

    private static ServiceResult<T> Refuse<T>(InvoiceIssueRefusal refusal) => InvoicingResults.Refuse<T>(refusal);

    private static ServiceResult<T> NotFound<T>() => InvoicingResults.NotFound<T>();

    private static ServiceResult<T> BuyerRejected<T>() => InvoicingResults.BuyerRejected<T>();

    private static ServiceResult<T> Precondition<T>(long version) => InvoicingResults.Precondition<T>(version);

    private static ServiceResult<T> CapabilityUnknown<T>(string capability) => InvoicingResults.CapabilityUnknown<T>(capability);

    private static string Hash(string value) => InvoiceBillingRules.Hash(value);

    private static bool IsSafeStageReplay(InvoiceStatus status, string? lastErrorCode, string? externalReference) => InvoiceDeliveryPolicies.IsSafeStageReplay(status, lastErrorCode, externalReference);

    private static bool CanRetryPreProviderFailure(InvoiceStatus status, string? lastErrorCode, string? externalReference) => InvoiceDeliveryPolicies.CanRetryPreProviderFailure(status, lastErrorCode, externalReference);

    private static bool CanReconcileWithProvider(InvoiceStatus status, string? externalReference) => InvoiceDeliveryPolicies.CanReconcileWithProvider(status, externalReference);

    private static bool AllowsStageCapabilityProbe(InvoiceStatus status, string? lastErrorCode, string? externalReference, string invoiceType, PlatformConnection? connection) =>
        InvoiceDeliveryPolicies.AllowsStageCapabilityProbe(status, lastErrorCode, externalReference, invoiceType, connection);
}
