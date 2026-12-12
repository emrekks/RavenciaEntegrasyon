using System.Globalization;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed partial class InvoicingJobProcessor
{
    private async Task<bool> Submit(Guid tenantId, Guid connectionId, string payloadJson, string correlationId, CancellationToken cancellationToken, bool isStageCapabilityProbe = false)
    {
        var invoice = await FindInvoice(tenantId, payloadJson, cancellationToken);
        if (invoice is null)
            throw new JobProcessingException(JobExecutionResult.Blocked("INVOICE_SUBMIT_INVOICE_NOT_FOUND", "Fatura gönderim isteği geçerli bir fatura kaydıyla eşleşmedi. Job payloadındaki fatura kimliğini kontrol edin."));
        if (invoice.ProviderConnectionId != connectionId)
            throw new JobProcessingException(JobExecutionResult.Blocked("INVOICE_SUBMIT_CONNECTION_MISMATCH", "Faturanın sağlayıcı bağlantısı job bağlantısıyla eşleşmiyor. Faturayı doğru e-Fatura bağlantısından yeniden kuyruğa alın."));
        if (invoice.Status != InvoiceStatus.Submitting)
        {
            // Another run of this submission issued the invoice (it took the job over, or this run lost the version fence
            // below to it): the job's work is done, not refused. Anything else stays a refusal; an unknown result stays unknown.
            if (await IssuedByAnotherRunAsync(tenantId, invoice, cancellationToken))
                return Finished(AlreadySubmittedCode, "Fatura başka bir işlemle gönderilmiş; yeniden gönderilmedi.");
            throw new JobProcessingException(JobExecutionResult.Blocked("INVOICE_SUBMIT_STATE_MISMATCH", "Fatura gönderilmedi: fatura artık gönderilmeyi bekleyen durumda değil. Faturanın durumunu Faturalar sayfasından kontrol edin."));
        }
        var previousAttempt = await db.InvoiceSubmissionAttempts.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id)
            .OrderByDescending(x => x.AttemptNumber)
            .FirstOrDefaultAsync(cancellationToken);
        if (previousAttempt?.Outcome == "STARTED")
        {
            var uncertainNow = timeProvider.GetUtcNow();
            var staleAttempt = await db.InvoiceSubmissionAttempts.SingleAsync(x => x.TenantId == tenantId && x.Id == previousAttempt.Id, cancellationToken);
            staleAttempt.Outcome = "UNKNOWN";
            staleAttempt.ErrorCode = "INVOICE_SUBMISSION_OUTCOME_UNKNOWN";
            staleAttempt.CompletedAt = uncertainNow;
            InvoiceStatusTransition.Move(invoice, InvoiceStatus.UnknownResult, staleAttempt.ErrorCode);
            invoice.UpdatedAt = uncertainNow;
            invoice.BumpVersion();
            await QueueUncertainSubmissionRead(tenantId, connectionId, invoice.Id, staleAttempt, correlationId);
            await db.SaveChangesAsync(cancellationToken);
            throw new JobProcessingException(JobExecutionResult.ManualReview("INVOICE_SUBMISSION_OUTCOME_UNKNOWN", "Önceki mali gönderim yanıtı alınmadan kesildi. Sağlayıcıdan kesin yokluk doğrulanmadan yeni mali gönderim yapılmadı."));
        }
        var order = await db.Orders.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.Id == invoice.OrderId, cancellationToken);
        var orderConnection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == order.ConnectionId, cancellationToken);
        if (orderConnection is not null
            && ActiveIntegrationScope.IsMarketplace(orderConnection.PlatformCode)
            && !MarketplaceInvoiceCreationPolicy.IsEnabled(orderConnection.PlatformCode, orderConnection.SettingsJson))
        {
            InvoiceStatusTransition.SetErrorCode(invoice, MarketplaceInvoiceCreationPolicy.DisabledErrorCode);
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            throw new JobProcessingException(JobExecutionResult.Blocked(MarketplaceInvoiceCreationPolicy.DisabledErrorCode, "Bu pazaryeri için fatura oluşturma izni kapalı. Bağlantı ayarlarında izin verilmeden fatura gönderilmedi."));
        }
        var lines = await db.InvoiceLines.AsNoTracking().Where(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id).OrderBy(x => x.LineSequence).ToListAsync(cancellationToken);
        var package = invoice.PackageId is null ? null : await db.ShipmentPackages.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == invoice.PackageId, cancellationToken);
        var receiverSnapshot = await db.InvoicePartySnapshots.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id && x.Role == "RECEIVER", cancellationToken);
        JsonDocument? frozenReceiver = null;
        try
        {
            if (receiverSnapshot is not null)
                frozenReceiver = JsonDocument.Parse(partyProtector.Unprotect(receiverSnapshot.ProtectedContent));
        }
        catch (Exception exception) when (exception is System.Security.Cryptography.CryptographicException or JsonException)
        {
            throw new JobProcessingException(JobExecutionResult.ManualReview("INVOICE_PARTY_SNAPSHOT_INVALID", "Fatura alıcı snapshot'ı okunamadı. Güncel sipariş bilgileriyle otomatik gönderim yapılmadı."));
        }
        using (frozenReceiver)
        {
            var snapshotRoot = frozenReceiver?.RootElement ?? default;
            var orderNumber = SnapshotText(snapshotRoot, "OrderNumber", order.OrderNumber);
            var orderedAt = SnapshotDate(snapshotRoot, "OrderedAt", order.OrderedAt);
            var customerSnapshotJson = SnapshotText(snapshotRoot, "CustomerSnapshotJson", order.CustomerSnapshotJson);
            var invoiceAddressSnapshotJson = SnapshotText(snapshotRoot, "InvoiceAddressSnapshotJson", order.InvoiceAddressSnapshotJson);
            var shipmentAddressSnapshotJson = SnapshotText(snapshotRoot, "ShipmentAddressSnapshotJson", order.ShipmentAddressSnapshotJson);
            var fiscalDeliveryPackage = InvoicingBillingService.ReadFiscalDeliveryPackage(snapshotRoot)
                ?? (package is null ? null : new InvoiceFiscalDeliveryPackageSnapshot(package.ExternalPackageId, package.CargoProviderExternalId,
                    await InvoicingBillingService.FiscalSentAtAsync(db, tenantId, package.Id, package.StatusOccurredAt, cancellationToken)));
            if (invoice.InvoiceType == "EARSIVFATURA"
                && !InvoicingBillingService.IsValidFiscalDeliveryPackage(fiscalDeliveryPackage))
            {
                await BlockFiscalSubmission(invoice, "INVOICE_DELIVERY_PACKAGE_SNAPSHOT_INVALID",
                    "E-Arşiv için doğrulanmış kargo firması ve gönderim tarihi bulunamadı. Fatura sağlayıcıya gönderilmedi.", cancellationToken);
            }
            if (orderConnection is null)
                await BlockFiscalSubmission(invoice, "MARKETPLACE_INVOICE_PRECHECK_FAILED", "Siparişin pazaryeri bağlantısı okunamadı; mali kesim başlatılmadı.", cancellationToken);

            if (ActiveIntegrationScope.IsMarketplace(orderConnection!.PlatformCode))
            {
                // Tracked: the precheck records the marketplace invoice state on these rows.
                var packages = await MarketplaceSalesService.CurrentShipmentPackages(db, db.ShipmentPackages).Where(item => item.TenantId == tenantId
                    && item.OrderId == order.Id && item.Status != ShipmentPackageStatus.Cancelled)
                    .OrderBy(item => item.Id).ToListAsync(cancellationToken);
                if (packages.Count == 0)
                    await BlockFiscalSubmission(invoice, "MARKETPLACE_INVOICE_PRECHECK_FAILED", "Sipariş için kontrol edilebilir etkin paket bulunamadı; mali kesim başlatılmadı.", cancellationToken);
                // The seller marked the invoice as uploaded in the marketplace's own panel: whatever the marketplace read
                // says (Pazarama cannot read anything back), a second fiscal invoice is never issued for it.
                if (packages.Any(item => MarketplaceInvoiceStatePolicy.IsManuallyUploaded(item.ManualInvoiceStatus)))
                    await BlockFiscalSubmission(invoice, "PLATFORM_INVOICE_ALREADY_PRESENT",
                        "Sipariş fatura yüklendi olarak işaretlenmiş. Yeni mali kesim yapılmadı.", cancellationToken);
                // A package the seller reopened after a cancelled invoice (n11, Pazarama, PTT AVM): what the marketplace
                // still shows is that cancelled invoice's link, not an invoice the order holds.
                var reopenedPackageIds = await MarketplaceInvoiceReopen.ReopenedPackageIdsAsync(db, tenantId, packages.Select(item => item.Id).ToArray(), cancellationToken);

                foreach (var targetPackage in packages)
                {
                    var platformRead = await marketplace.QueryDeliveryAsync(
                        Context(tenantId, targetPackage.ConnectionId, correlationId, $"invoice-precheck:{invoice.Id:N}:{targetPackage.Id:N}", IntegrationOperation.Automatic),
                        WithLookup(new(targetPackage.ExternalPackageId, order.OrderNumber, ShopifyOrderGid(order.ExternalOrderId)), order, targetPackage),
                        cancellationToken);
                    // Before issuing, the same unknown is the precheck's own stop (retryable from the workspace once it reads clearly).
                    if (!platformRead.IsSuccess && platformRead.Error!.Code == HepsiburadaInvoiceInfoPolicy.LineInvoiceInfoMissingCode)
                        await BlockFiscalSubmission(invoice, "MARKETPLACE_INVOICE_PRECHECK_FAILED",
                            "Hepsiburada siparişinin en az bir kaleminde fatura bilgisi yok; siparişte fatura olup olmadığı bilinmediği için mali kesim başlatılmadı.", cancellationToken);
                    if (!platformRead.IsSuccess)
                        await BlockFiscalSubmission(invoice, "MARKETPLACE_INVOICE_PRECHECK_FAILED",
                            $"{orderConnection.PlatformCode} siparişindeki mevcut fatura güvenle okunamadı ({platformRead.Error!.Code}); mali kesim başlatılmadı.", cancellationToken);

                    var observation = platformRead.Value!;
                    if (MarketplaceInvoiceStatePolicy.IsUnverified(observation.RawStatus))
                    {
                        // n11 / PTT AVM: no API invoice says nothing about the seller panel, so the package keeps its state.
                        if (MarketplaceInvoiceStatePolicy.UnverifiedReadShowsInvoice(targetPackage.MarketplaceInvoiceStatus, targetPackage.ManualInvoiceStatus)
                            && !MarketplaceInvoiceReopen.Overrides(targetPackage, reopenedPackageIds))
                            await BlockFiscalSubmission(invoice, "PLATFORM_INVOICE_ALREADY_PRESENT",
                                "Siparişte pazaryeri faturası var veya fatura yüklendi olarak işaretlenmiş. Yeni mali kesim yapılmadı.", cancellationToken);
                        continue;
                    }
                    var observedAt = timeProvider.GetUtcNow();
                    targetPackage.MarketplaceInvoiceRawStatus = observation.RawStatus;
                    targetPackage.MarketplaceInvoiceStatus = MarketplaceInvoiceStatePolicy.FromRemote(
                        observation.RawStatus, invoiceNumber: observation.VerifiedInvoiceNumber, invoiceUrl: observation.VerifiedInvoiceLink);
                    var explicitlyNotInvoiced = MarketplaceInvoiceStatePolicy.FromRemote(observation.RawStatus,
                        invoiceNumber: observation.VerifiedInvoiceNumber, invoiceUrl: observation.VerifiedInvoiceLink) == MarketplaceInvoiceStatus.NotInvoiced;
                    var references = explicitlyNotInvoiced
                        ? (InvoiceNumber: (string?)null, InvoiceUrl: (string?)null)
                        : MarketplaceInvoiceStatePolicy.MergeReferences(
                            targetPackage.MarketplaceInvoiceNumber,
                            targetPackage.MarketplaceInvoiceUrl,
                            observation.VerifiedInvoiceNumber,
                            observation.VerifiedInvoiceLink,
                            observation.ReferencesAreAuthoritative);
                    MarketplaceInvoiceReferenceHistoryRecorder.RecordPreviousReferences(
                        db, targetPackage, references.InvoiceNumber, references.InvoiceUrl, observedAt, "FISCAL_PRECHECK");
                    targetPackage.MarketplaceInvoiceNumber = references.InvoiceNumber;
                    targetPackage.MarketplaceInvoiceUrl = references.InvoiceUrl;
                    targetPackage.MarketplaceInvoiceObservedAt = observedAt;
                    targetPackage.UpdatedAt = observedAt;
                    targetPackage.BumpVersion();

                    var reopenedPresent = targetPackage.MarketplaceInvoiceStatus is MarketplaceInvoiceStatus.Invoiced or MarketplaceInvoiceStatus.Received
                        && MarketplaceInvoiceReopen.Overrides(targetPackage, reopenedPackageIds);
                    if (!explicitlyNotInvoiced && !reopenedPresent)
                    {
                        await db.SaveChangesAsync(cancellationToken);
                        var present = targetPackage.MarketplaceInvoiceStatus is MarketplaceInvoiceStatus.Invoiced or MarketplaceInvoiceStatus.Received;
                        await BlockFiscalSubmission(invoice, present ? "PLATFORM_INVOICE_ALREADY_PRESENT" : "PLATFORM_INVOICE_STATUS_NOT_CLEAR",
                            present
                                ? "Pazaryerinde fatura bulundu veya platform faturanın var olduğunu bildiriyor. Yeni mali kesim yapılmadı."
                                : "Pazaryeri açık ve güvenilir bir 'fatura yok' durumu döndürmedi. Yeni mali kesim yapılmadı.", cancellationToken);
                    }
                }
                await db.SaveChangesAsync(cancellationToken);
            }
            // The taxpayer lookup is asked afresh right before the request: an invoice whose type no longer matches the
            // buyer's e-Invoice registration, or a buyer whose registration cannot be read now, is not sent.
            var recipient = await EInvoiceRecipientResolver.ResolveAsync(provider,
                Context(tenantId, connectionId, correlationId, $"invoice-taxpayer:{invoice.Id:N}"),
                orderConnection.PlatformCode, customerSnapshotJson, invoiceAddressSnapshotJson, fresh: true, cancellationToken);
            if (InvoiceIssuePolicy.Refusal(invoice.InvoiceType, invoice.Currency, MicroExportRule.Classify(orderConnection.PlatformCode, order.StoreFrontCode, customerSnapshotJson), recipient) is { } recipientRefusal)
                await BlockFiscalSubmission(invoice, recipientRefusal.Code, recipientRefusal.Message, cancellationToken);
            // The last check before issuing: the draft gates again on the order as it is now. Anything changed since the
            // owner's approval stops the issue and the invoice waits for a new approval; never a recomputed amount.
            if (await InvoicePreIssueCheck.CheckAsync(db, invoice, cancellationToken) is { } preIssueRefusal)
                await BlockFiscalSubmission(invoice, preIssueRefusal.Code, preIssueRefusal.Message, cancellationToken);
            // Stamped after the marketplace reads, right before the request: the provider prints this as the invoice date and time.
            // B14A-06: an earlier attempt that may have created the invoice under the same UUID (MayHaveIssued) dated it with
            // its own stamp. Same Istanbul day: that stamp is kept. Older: nothing is sent, neither backdated nor with a second
            // date; the owner checks the provider portal (InvoiceIssueDatePolicy).
            var possiblyIssuingCodes = await db.InvoiceSubmissionAttempts.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id)
                .Where(InvoicingBillingService.MayHaveIssued)
                .Select(x => x.ErrorCode)
                .ToListAsync(cancellationToken);
            var earlierAttemptMayHaveIssued = possiblyIssuingCodes.Count > 0;
            var issueNow = timeProvider.GetUtcNow();
            if (InvoiceIssueDatePolicy.NeedsOwnerReview(earlierAttemptMayHaveIssued, invoice.IssuedAt, issueNow))
            {
                // An insufficient-credit refusal is an answer, not a lost one: its own sentence (second review).
                var creditRefusalOnly = possiblyIssuingCodes.All(code => code == InvoiceSubmissionOutcomePolicy.InsufficientCreditCode);
                await BlockFiscalSubmission(invoice, InvoiceIssueDatePolicy.ReviewCode(creditRefusalOnly), InvoiceIssueDatePolicy.ReviewMessage(invoice.IssuedAt!.Value, creditRefusalOnly), cancellationToken);
            }
            StampIssueTime(invoice, issueNow, earlierAttemptMayHaveIssued);
            // The invoice UUID is chosen here, before the request, and kept on the attempt: a lost answer is settled by
            // reading this UUID at the provider, never by sending the invoice again.
            var providerUuid = InvoiceProviderIdentityPolicy.UuidFor(invoice.Id).ToString("D");
            var canonical = JsonSerializer.Serialize(new
            {
                invoice.Id,
                InvoiceUuid = providerUuid,
                invoice.InvoiceType,
                invoice.Currency,
                invoice.PayableTotal,
                invoice.Note,
                invoice.IncludeInternetSalesInfo,
                recipient.TargetAlias,
                IssuedAt = invoice.IssuedAt ?? invoice.UpdatedAt,
                MarketplacePlatformCode = orderConnection.PlatformCode,
                MarketplaceDisplayName = orderConnection.DisplayName,
                MarketplaceExternalStoreId = orderConnection.ExternalStoreId,
                MarketplaceEnvironment = orderConnection.Environment,
                Order = new { OrderNumber = orderNumber, OrderedAt = orderedAt, CustomerSnapshotJson = customerSnapshotJson, InvoiceAddressSnapshotJson = invoiceAddressSnapshotJson, ShipmentAddressSnapshotJson = shipmentAddressSnapshotJson },
                Package = fiscalDeliveryPackage,
                Lines = lines.Select(x => new { x.LineSequence, x.DescriptionSnapshot, x.SkuSnapshot, x.UnitSnapshot, x.Quantity, x.UnitPrice, x.DiscountAmount, x.VatRate, x.VatAmount, x.LineTotal })
            });
            var hash = Hash(canonical); var started = timeProvider.GetUtcNow();
            var attempt = new InvoiceSubmissionAttempt { Id = Guid.CreateVersion7(), TenantId = tenantId, InvoiceId = invoice.Id, AttemptNumber = await NextAttempt(tenantId, invoice.Id, cancellationToken), RequestHash = hash, Outcome = "STARTED", ExternalReference = providerUuid, StartedAt = started };
            // A Submitting invoice with an error code means "refused, nothing in flight" (retryable in the
            // workspace); an automatic retry that reaches this point is in flight again, so the code goes.
            InvoiceStatusTransition.ClearError(invoice);
            db.InvoiceSubmissionAttempts.Add(attempt);
            // The fence before the request (scale plan A5, 11 Dec 2026): the STARTED save moves the invoice's version on and checks
            // it. A run whose invoice changed since it was read (another run of the job started or issued it after this one's
            // lease ran out, or the owner acted on it) fails here with a concurrency conflict before anything is sent, and the
            // job's next run reads the invoice as it is now. Moving the version (not only checking it) is what stops a run that
            // wakes while the other run's request is still in flight: that run's own STARTED save has changed the version too.
            invoice.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            var context = Context(tenantId, connectionId, correlationId, invoice.IdempotencyKey) with { IsStageCapabilityProbe = isStageCapabilityProbe };

            AdapterResult<InvoiceSubmissionResult> result;
            try
            {
                result = await provider.SubmitAsync(context, new(invoice.Id, invoice.Id.ToString("N"), invoice.InvoiceType, invoice.Currency, canonical, hash), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                MarkSubmissionUnknown(invoice, attempt, "INVOICE_SUBMISSION_CANCELLED");
                await QueueUncertainSubmissionRead(tenantId, connectionId, invoice.Id, attempt, correlationId);
                await db.SaveChangesAsync(CancellationToken.None);
                throw new JobProcessingException(JobExecutionResult.ManualReview("INVOICE_SUBMISSION_OUTCOME_UNKNOWN", "Mali fatura isteği sırasında bağlantı kesildi. Dış sonuç doğrulanmadan yeniden gönderilmedi."));
            }
            catch (Exception)
            {
                MarkSubmissionUnknown(invoice, attempt, "INVOICE_SUBMISSION_TRANSPORT_UNKNOWN");
                await QueueUncertainSubmissionRead(tenantId, connectionId, invoice.Id, attempt, correlationId);
                await db.SaveChangesAsync(CancellationToken.None);
                throw new JobProcessingException(JobExecutionResult.ManualReview("INVOICE_SUBMISSION_OUTCOME_UNKNOWN", "Mali sağlayıcı isteğinin sonucu kesinleşmedi. Dış sonuç doğrulanmadan yeniden gönderilmedi."));
            }

            attempt.CompletedAt = timeProvider.GetUtcNow();
            if (result.IsSuccess)
            {
                attempt.Outcome = "SUCCEEDED"; attempt.ExternalReference = result.Value!.ExternalReference; attempt.RemoteRequestId = result.Value.RemoteRequestId;
                ApplySubmissionSuccess(invoice, result.Value, started);
                // From here on the provider holds the invoice: nothing may be cancelled before its reference is saved.
                await EnqueueAutomaticJob(tenantId, connectionId, invoice.Id, InvoicingJobTypes.InvoiceReconcile, "after-submit", correlationId, CancellationToken.None);
                var saved = await SaveSubmissionSuccess(tenantId, connectionId, invoice, result.Value, started, correlationId);
                await RecordUuidMismatchAsync(tenantId, connectionId, invoice.InvoiceNumber, providerUuid, result.Value.ExternalReference);
                if (!saved)
                    throw new JobProcessingException(JobExecutionResult.ManualReview("INVOICE_SUBMISSION_STATE_CHANGED", "Sağlayıcı faturayı oluşturdu ancak fatura kaydı bu sırada başka bir işlemle değişti. Sağlayıcı referansı gönderim denemesinde saklandı; fatura incelenmeli.", result.Value.RemoteRequestId));
                return true;
            }
            else
            {
                var error = result.Error!;
                if (InvoiceSubmissionOutcomePolicy.IsOutcomeUnknown(error))
                {
                    MarkSubmissionUnknown(invoice, attempt, error.Code);
                    attempt.ErrorClass = error.Class.ToString();
                    attempt.RemoteRequestId = error.RemoteRequestId;
                    // An unreadable 2xx answer may still name the invoice: its UUID is kept and the invoice is read by it,
                    // which settles the result (accepted, refused or still pending) without sending anything again.
                    if (result.Value is { } partial && !string.IsNullOrWhiteSpace(partial.ExternalReference))
                    {
                        await RecordUuidMismatchAsync(tenantId, connectionId, partial.InvoiceNumber, providerUuid, partial.ExternalReference, saveNow: false);
                        attempt.ExternalReference = partial.ExternalReference;
                        InvoiceStatusTransition.SetExternalReference(invoice, partial.ExternalReference);
                        invoice.EttnUuid ??= partial.EttnUuid;
                        invoice.InvoiceNumber ??= partial.InvoiceNumber;
                        await EnqueueAutomaticJob(tenantId, connectionId, invoice.Id, InvoicingJobTypes.InvoiceReconcile, "after-submit", correlationId, CancellationToken.None);
                    }
                    else
                        await QueueUncertainSubmissionRead(tenantId, connectionId, invoice.Id, attempt, correlationId);
                    await db.SaveChangesAsync(CancellationToken.None);
                    throw new JobProcessingException(JobExecutionResult.ManualReview("INVOICE_SUBMISSION_OUTCOME_UNKNOWN", "Sağlayıcı yanıtı mali faturanın oluşup oluşmadığını kesinleştirmedi. Aynı fatura yeniden gönderilmedi.", error.RemoteRequestId));
                }
                attempt.Outcome = "FAILED";
                attempt.ErrorClass = error.Class.ToString();
                attempt.ErrorCode = error.Code;
                attempt.RemoteRequestId = error.RemoteRequestId;
                InvoiceStatusTransition.Move(invoice, error.Class switch
                {
                    AdapterErrorClass.Validation => InvoiceStatus.Rejected,
                    AdapterErrorClass.ContractViolation or AdapterErrorClass.InternalBug => InvoiceStatus.ManualReview,
                    _ => InvoiceStatus.Submitting
                }, error.Code);
            }
            invoice.UpdatedAt = timeProvider.GetUtcNow(); invoice.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            if (!result.IsSuccess) throw JobProcessingException.FromAdapter(result.Error!);
            return true;
        }
    }

    // The note of a submission job whose invoice another run of it already issued.
    internal const string AlreadySubmittedCode = "INVOICE_ALREADY_SUBMITTED";

    // The states of an invoice the provider accepted for creation and that went on from there as it should: sent and
    // awaiting the provider's acceptance, accepted, on its way to or on the marketplace, or delivery refused there (an
    // issued invoice; the delivery has its own notice). Review, unknown results, refusals, cancellations and adjustments are
    // not "issued by another run" for a submission job.
    internal static bool IsIssuedState(InvoiceStatus status) =>
        status is InvoiceStatus.Submitted or InvoiceStatus.Accepted or InvoiceStatus.MarketplacePending or InvoiceStatus.MarketplaceFailed or InvoiceStatus.Completed;

    // Issued: one of those states, the provider's reference on the invoice, and a submission attempt the provider answered
    // with success (the proof of issuing InvoiceCancellationOutcomePolicy.CanRequestFromReview uses too).
    private async Task<bool> IssuedByAnotherRunAsync(Guid tenantId, Invoice invoice, CancellationToken cancellationToken) =>
        IsIssuedState(invoice.Status) && !string.IsNullOrWhiteSpace(invoice.ExternalReference)
        && await db.InvoiceSubmissionAttempts.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id && x.Outcome == "SUCCEEDED", cancellationToken);

    // The invoice date is the moment it is actually sent: nothing has reached the provider yet, so a date
    // left from the draft or an earlier refused try is replaced. Once the provider holds it, it never changes; nor while an
    // earlier attempt of the same Istanbul day may have created it (B14A-06; an older one is stopped before this).
    internal static void StampIssueTime(Invoice invoice, DateTimeOffset now, bool earlierAttemptMayHaveIssued = false)
    {
        if (!string.IsNullOrWhiteSpace(invoice.ExternalReference)) return;
        if (InvoiceIssueDatePolicy.KeepsEarlierStamp(earlierAttemptMayHaveIssued, invoice.IssuedAt, now)) return;
        invoice.IssuedAt = now;
        invoice.UpdatedAt = now;
    }

    private void ApplySubmissionSuccess(Invoice invoice, InvoiceSubmissionResult submitted, DateTimeOffset started)
    {
        InvoiceStatusTransition.SetExternalReference(invoice, submitted.ExternalReference); invoice.InvoiceNumber = submitted.InvoiceNumber; invoice.EttnUuid = submitted.EttnUuid; invoice.IssuedAt ??= started; InvoiceStatusTransition.Move(invoice, InvoiceStatus.Submitted, null);
        invoice.UpdatedAt = timeProvider.GetUtcNow(); invoice.BumpVersion();
    }

    // The provider has issued the invoice. If its reference, number and ETTN are not saved, the next run finds the
    // attempt STARTED and marks the invoice UnknownResult: the reference is lost and a resubmission could issue a
    // second fiscal invoice. So the save ignores cancellation and is retried on a database fault or a concurrent
    // change; each retry reloads the invoice and applies the result again only while the invoice still waits for it
    // (Submitting, or UnknownResult set meanwhile), never over another reference or a later state. False: the invoice
    // moved on, and only the attempt (which keeps the provider's reference) was saved.
    private async Task<bool> SaveSubmissionSuccess(Guid tenantId, Guid connectionId, Invoice invoice, InvoiceSubmissionResult submitted, DateTimeOffset started, string correlationId)
    {
        for (var retry = 0; ; retry++)
        {
            try
            {
                if (retry > 0)
                {
                    // A failed save keeps its changes, but the commit may still have happened: start again from the
                    // stored invoice and let the reconcile job's deduplication see whether it was already queued.
                    foreach (var queued in db.ChangeTracker.Entries<IntegrationJob>().Where(x => x.State == EntityState.Added).ToList())
                        queued.State = EntityState.Detached;
                    var entry = db.Entry(invoice);
                    await entry.ReloadAsync(CancellationToken.None);
                    if (entry.State == EntityState.Detached) return false;
                    var stored = string.Equals(invoice.ExternalReference, submitted.ExternalReference, StringComparison.Ordinal);
                    if (!stored && invoice.Status is (InvoiceStatus.Submitting or InvoiceStatus.UnknownResult) && string.IsNullOrWhiteSpace(invoice.ExternalReference))
                    {
                        ApplySubmissionSuccess(invoice, submitted, started);
                        stored = true;
                    }
                    if (stored)
                        await EnqueueAutomaticJob(tenantId, connectionId, invoice.Id, InvoicingJobTypes.InvoiceReconcile, "after-submit", correlationId, CancellationToken.None);
                }
                await db.SaveChangesAsync(CancellationToken.None);
                return string.Equals(invoice.ExternalReference, submitted.ExternalReference, StringComparison.Ordinal);
            }
            catch (DbUpdateException exception) when (InvoiceProviderIdentityConflict.Matches(exception))
            {
                await SaveProviderIdentityConflict(invoice, submitted);
                throw new JobProcessingException(JobExecutionResult.ManualReview(InvoiceProviderIdentityConflict.Code, InvoiceProviderIdentityConflict.Message, submitted.RemoteRequestId));
            }
            catch (Exception exception) when (retry < SubmissionSuccessSaveDelays.Length
                && exception is DbUpdateException or System.Data.Common.DbException or TimeoutException or InvalidOperationException)
            {
                await Task.Delay(SubmissionSuccessSaveDelays[retry], CancellationToken.None);
            }
        }
    }

    // The provider issued the invoice but answered with a number or ETTN another invoice holds (VERITABANI-DAGITIM-11).
    // The invoice keeps the provider's reference, so it counts as issued and is never sent again, and goes to the
    // owner's review without the number and ETTN that clash; the attempt keeps the answer. No status read is queued:
    // it would meet the same clash.
    private async Task SaveProviderIdentityConflict(Invoice invoice, InvoiceSubmissionResult submitted)
    {
        foreach (var queued in db.ChangeTracker.Entries<IntegrationJob>().Where(x => x.State == EntityState.Added).ToList())
            queued.State = EntityState.Detached;
        var entry = db.Entry(invoice);
        await entry.ReloadAsync(CancellationToken.None);
        if (entry.State == EntityState.Detached) return;
        if (string.IsNullOrWhiteSpace(invoice.ExternalReference)) InvoiceStatusTransition.SetExternalReference(invoice, submitted.ExternalReference);
        InvoiceStatusTransition.Move(invoice, InvoiceStatus.ManualReview, InvoiceProviderIdentityConflict.Code);
        invoice.UpdatedAt = timeProvider.GetUtcNow();
        invoice.BumpVersion();
        await db.SaveChangesAsync(CancellationToken.None);
    }

    // Queues the read of the UUID an uncertain attempt sent (InvoiceReconcile settles it by a status read, never by
    // sending again). Queueing it never stands in the way of recording the uncertainty itself.
    private async Task QueueUncertainSubmissionRead(Guid tenantId, Guid connectionId, Guid invoiceId, InvoiceSubmissionAttempt attempt, string correlationId)
    {
        if (InvoiceProviderIdentityPolicy.UuidToRead(attempt.ExternalReference) is null) return;
        try
        {
            await EnqueueAutomaticJob(tenantId, connectionId, invoiceId, InvoicingJobTypes.InvoiceReconcile, $"after-uncertain:{attempt.AttemptNumber}", correlationId, CancellationToken.None);
        }
        catch (Exception exception) when (exception is System.Data.Common.DbException or InvalidOperationException or TimeoutException)
        {
            // The invoice stays UnknownResult; the operator still sees it and nothing is sent.
        }
    }

    // A submission whose answer was lost, read by the UUID its attempt sent (GET getEArchiveStatus /
    // getOutgoingEInvoiceStatus only; nothing is ever posted from here):
    // - found: the provider issued it; its reference is recorded and the normal status read takes over;
    // - "not found" (the documented 404) at least NotFoundSettleDelay after the send: not issued. The invoice stays
    //   uncertain with that code; a new submission still needs the operator's confirmation;
    // - an attempt from before the UUID was sent: nothing to read, the operator checks the provider portal.
    private async Task<bool> SettleUncertainSubmission(Guid tenantId, Guid connectionId, Invoice invoice, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        var attempt = await db.InvoiceSubmissionAttempts
            .Where(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id)
            .OrderByDescending(x => x.AttemptNumber)
            .FirstOrDefaultAsync(cancellationToken);
        var uuid = attempt?.Outcome == "UNKNOWN" ? InvoiceProviderIdentityPolicy.UuidToRead(attempt.ExternalReference) : null;
        if (attempt is null || uuid is null) return false;
        var result = await provider.QueryStatusAsync(Context(tenantId, connectionId, correlationId, $"uncertain-read:{invoice.Id:N}"), new(uuid, uuid, invoice.InvoiceType), cancellationToken);
        var now = timeProvider.GetUtcNow();
        if (!result.IsSuccess)
        {
            if (result.Error!.Code != InvoiceProviderIdentityPolicy.NotFoundAtProviderCode) throw JobProcessingException.FromAdapter(result.Error);
            if (!InvoiceProviderIdentityPolicy.NotFoundIsSettled(attempt.StartedAt, now))
                throw new JobProcessingException(JobExecutionResult.Retry(InvoiceProviderIdentityPolicy.NotFoundAtProviderCode,
                    "E-Faturam faturayı henüz göstermiyor; birkaç dakika sonra yeniden okunacak.", InvoiceProviderIdentityPolicy.NotFoundSettleDelay));
            // On a connection where the provider was seen to keep its own reference instead of our UUID, "not found by
            // UUID" does not mean "not issued" (scan D-2): the invoice is left uncertain under a code that says so.
            var notFoundCode = await db.OperationalIssues.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.DedupeKey == InvoiceProviderIdentityPolicy.UuidMismatchIssueKey(connectionId), cancellationToken)
                ? InvoiceProviderIdentityPolicy.UuidNotHonouredCode
                : InvoiceProviderIdentityPolicy.NotFoundAtProviderCode;
            if (invoice.LastErrorCode != notFoundCode)
            {
                InvoiceStatusTransition.SetErrorCode(invoice, notFoundCode);
                invoice.UpdatedAt = now;
                invoice.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
            }
            return true;
        }
        InvoiceStatusTransition.SetExternalReference(invoice, uuid);
        invoice.EttnUuid ??= result.Value!.EttnUuid ?? uuid;
        invoice.InvoiceNumber ??= result.Value!.InvoiceNumber;
        invoice.UpdatedAt = now;
        invoice.BumpVersion();
        // B14A-06 (second review): an earlier attempt of another day may have been the one that created it (the owner's
        // "no invoice at the provider" was wrong), so the document may carry that day's date while the panel holds the
        // last stamp. No read answers the issue date (getEArchiveStatus / getOutgoingEInvoiceStatus: status, gibStatus,
        // invoiceUuid only), so the date stays unverified: the invoice goes to the owner, nothing goes to the marketplace.
        var earlierStarts = await db.InvoiceSubmissionAttempts.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id && x.Id != attempt.Id)
            .Where(InvoicingBillingService.MayHaveIssued)
            .Select(x => x.StartedAt)
            .ToListAsync(cancellationToken);
        if (invoice.IssuedAt is { } stamp && earlierStarts.Any(started => !InvoiceIssueDatePolicy.SameDay(started, stamp)))
        {
            InvoiceStatusTransition.Move(invoice, InvoiceStatus.ManualReview, InvoiceIssueDatePolicy.IssueDateUnverifiedCode);
            await db.SaveChangesAsync(cancellationToken);
            throw new JobProcessingException(JobExecutionResult.ManualReview(InvoiceIssueDatePolicy.IssueDateUnverifiedCode, InvoiceIssueDatePolicy.IssueDateUnverifiedMessage));
        }
        await db.SaveChangesAsync(cancellationToken);
        return await Reconcile(tenantId, connectionId, payloadJson, correlationId, cancellationToken);
    }

    // A provider reference other than the UUID sent: a lasting warning on the provider connection (scan D-2). After a
    // saved success it is saved on its own, so a failure here never stands in the way of the submission's record; on
    // the uncertain path (saveNow false) it goes with that path's own save.
    private async Task RecordUuidMismatchAsync(Guid tenantId, Guid connectionId, string? invoiceNumber, string sentUuid, string? answeredReference, bool saveNow = true)
    {
        if (InvoiceProviderIdentityPolicy.Matches(sentUuid, answeredReference)) return;
        try
        {
            var key = InvoiceProviderIdentityPolicy.UuidMismatchIssueKey(connectionId);
            var now = timeProvider.GetUtcNow();
            var summary = InvoiceProviderIdentityPolicy.UuidMismatchSummary(invoiceNumber, sentUuid, answeredReference!);
            var issue = await db.OperationalIssues.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.DedupeKey == key, CancellationToken.None);
            if (issue is null)
                db.OperationalIssues.Add(new OperationalIssue { Id = Guid.CreateVersion7(), TenantId = tenantId, DedupeKey = key, Code = InvoiceProviderIdentityPolicy.UuidMismatchIssueCode, Summary = summary, Status = IssueStatus.Open, FirstSeenAt = now, LastSeenAt = now, OccurrenceCount = 1 });
            else
            {
                issue.Summary = summary; issue.Status = IssueStatus.Open; issue.LastSeenAt = now; issue.OccurrenceCount++;
            }
            if (saveNow) await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception exception) when (exception is System.Data.Common.DbException or DbUpdateException or InvalidOperationException)
        {
            // The submission is recorded already; the warning is raised again by the next mismatching answer.
        }
    }

    private void MarkSubmissionUnknown(Invoice invoice, InvoiceSubmissionAttempt attempt, string errorCode)
    {
        var now = timeProvider.GetUtcNow();
        attempt.Outcome = "UNKNOWN";
        attempt.ErrorCode = errorCode;
        attempt.CompletedAt = now;
        InvoiceStatusTransition.Move(invoice, InvoiceStatus.UnknownResult, errorCode);
        invoice.UpdatedAt = now;
        invoice.BumpVersion();
    }

    private async Task BlockFiscalSubmission(Invoice invoice, string errorCode, string message, CancellationToken cancellationToken)
    {
        InvoiceStatusTransition.Move(invoice, InvoiceStatus.ManualReview, errorCode);
        invoice.UpdatedAt = timeProvider.GetUtcNow();
        invoice.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        throw new JobProcessingException(JobExecutionResult.Blocked(errorCode, message));
    }

    private static string SnapshotText(JsonElement root, string property, string fallback) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? fallback
            : fallback;

    private static DateTimeOffset SnapshotDate(JsonElement root, string property, DateTimeOffset fallback) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(property, out var value)
            && value.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : fallback;
}
