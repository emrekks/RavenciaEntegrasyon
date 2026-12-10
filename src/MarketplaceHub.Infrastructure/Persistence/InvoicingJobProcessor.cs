using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed class InvoicingJobProcessor(AppDbContext db, IInvoiceProviderPort provider, IInvoiceMarketplacePort marketplace, IPrivateFileStorage files, TimeProvider timeProvider, IConfiguration configuration, IDataProtectionProvider dataProtection) : IInvoicingJobProcessor
{
    private readonly IDataProtector partyProtector = dataProtection.CreateProtector("MarketplaceHub.InvoicePartySnapshot.v1");

    // Why the run's method answered false (ARC-006); reset at the start of every ProcessAsync.
    private JobExecutionResult? rejection;

    private bool Rejected(string code, string summary)
    {
        rejection = JobExecutionResult.Blocked(code, summary);
        return false;
    }

    // A run that ends as a success with its own note (COD-006: returned, no longer thrown as a JobProcessingException): the
    // method answers true at once, nothing after it runs (no other package of the invoice is delivered) and the job ends
    // with this result. Reset at the start of every ProcessAsync.
    private JobExecutionResult? finished;

    private bool Finished(string code, string summary)
    {
        finished = JobExecutionResult.SuccessWithNote(code, summary);
        return true;
    }

    // A step whose answer its caller does not use (the stage probe's submit, reconcile and document reads): its refusal is
    // its own, so it is not left behind to name a later, unrelated refusal of the caller.
    private async Task Unchecked(Task<bool> step)
    {
        await step;
        rejection = null;
    }

    public async Task<JobExecutionResult> ProcessAsync(Guid tenantId, Guid? connectionId, string jobType, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        if (jobType != InvoicingJobTypes.InvoiceDueScan && connectionId is null)
            return JobExecutionResult.Blocked("CONNECTION_REQUIRED", "Job requires a provider connection.");
        if (connectionId is Guid connection
            && jobType is not InvoicingJobTypes.ConnectionTest and not InvoicingJobTypes.StageCapabilityProbe
            && !await db.PlatformConnections.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.Id == connection && (x.Status == "ACTIVE" || x.Status == "VERIFIED"), cancellationToken))
            return JobExecutionResult.Blocked("CONNECTION_INACTIVE", "Bağlantı pasif veya gizli olduğu için işlem çalıştırılmadı.");
        rejection = null;
        finished = null;
        try
        {
            var succeeded = jobType switch
            {
                InvoicingJobTypes.ConnectionTest => await TestConnection(tenantId, connectionId!.Value, correlationId, cancellationToken),
                InvoicingJobTypes.InvoiceSubmit => await Submit(tenantId, connectionId!.Value, payloadJson, correlationId, cancellationToken),
                InvoicingJobTypes.InvoiceReconcile => await Reconcile(tenantId, connectionId!.Value, payloadJson, correlationId, cancellationToken),
                InvoicingJobTypes.InvoiceDocumentFetch => await FetchDocument(tenantId, connectionId!.Value, payloadJson, correlationId, cancellationToken),
                InvoicingJobTypes.MarketplaceDelivery => await Deliver(tenantId, connectionId!.Value, payloadJson, correlationId, cancellationToken),
                InvoicingJobTypes.ManualOrderInvoiceDelivery => await DeliverManualOrderInvoiceDocument(tenantId, connectionId!.Value, payloadJson, correlationId, cancellationToken),
                InvoicingJobTypes.InvoiceCancellation => await Cancel(tenantId, connectionId!.Value, payloadJson, correlationId, cancellationToken),
                InvoicingJobTypes.InvoiceDueScan => await ScanDue(tenantId, cancellationToken),
                InvoicingJobTypes.StageCapabilityProbe => await StageCapabilityProbe(tenantId, connectionId!.Value, payloadJson, correlationId, cancellationToken),
                // ARC-006: a type this processor does not run dies as the worker's own router would, not as a refusal.
                _ => throw new JobProcessingException(JobExecutionResult.Dead("UNSUPPORTED_JOB_TYPE", $"Unsupported job type: {jobType}"))
            };
            // ARC-006: a refusal that named itself (Rejected) keeps its code; the rest stay F4, still Blocked as before. A run that
            // finished with its own note (Finished) ends with it.
            var result = succeeded
                ? finished ?? JobExecutionResult.Success()
                : rejection ?? JobExecutionResult.Blocked("F4_JOB_REJECTED", $"{jobType}: fatura işlemi, verisi ya da faturanın şu anki durumu nedeniyle yapılmadı.");
            await CloseSettledWaitingDeliveryJobs(tenantId, jobType, payloadJson);
            return result;
        }
        catch (JobProcessingException exception)
        {
            await CloseSettledWaitingDeliveryJobs(tenantId, jobType, payloadJson);
            return exception.Result;
        }
    }

    // After a job of an invoice ran, the invoice's other delivery jobs that still wait are closed at once when the invoice
    // went to review or was cancelled, or its delivery was confirmed (InvoiceDeliveryJobHygiene). Housekeeping only: it
    // reads what was saved, writes with guarded updates, and a failure here never changes the job's own result.
    private async Task CloseSettledWaitingDeliveryJobs(Guid tenantId, string jobType, string payloadJson)
    {
        if (jobType is not (InvoicingJobTypes.InvoiceSubmit or InvoicingJobTypes.InvoiceReconcile or InvoicingJobTypes.InvoiceDocumentFetch
                or InvoicingJobTypes.MarketplaceDelivery or InvoicingJobTypes.InvoiceCancellation)) return;
        if (DeliveryJobTarget(payloadJson) is not { } target) return;
        try
        {
            await InvoiceDeliveryJobHygiene.CloseWaitingJobsAsync(db, tenantId, target.InvoiceId, timeProvider.GetUtcNow(), CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OperationCanceledException) { }
    }

    internal static string? PazaramaOrderId(string? customerSnapshotJson)
    {
        if (string.IsNullOrWhiteSpace(customerSnapshotJson)) return null;
        try
        {
            using var document = JsonDocument.Parse(customerSnapshotJson);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("pazaramaOrderId", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() : null;
        }
        catch (JsonException) { return null; }
    }

    private async Task<bool> TestConnection(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken)
    {
        var connection = await db.PlatformConnections.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId && x.PlatformCode == "TRENDYOL_EFATURAM", cancellationToken);
        if (connection is null) return Rejected("INVOICE_PROVIDER_CONNECTION_NOT_FOUND", "E-Faturam bağlantısı bulunamadı; bağlantı testi yapılmadı.");
        var now = timeProvider.GetUtcNow();
        connection.LastTestedAt = now;
        var result = await provider.TestConnectionAsync(Context(tenantId, connectionId, correlationId, "connection-test"), cancellationToken);
        connection.LastErrorCode = result.Error?.Code;
        connection.LastErrorClass = result.Error?.Class.ToString();
        if (result.IsSuccess)
        {
            connection.LastSuccessAt = now;
            // A passing test makes the provider ready to use. Creating an invoice stays a separate, confirmed action gated by the write switch.
            if (connection.Status is "DRAFT" or "VERIFIED") connection.Status = "ACTIVE";
            var capability = await db.PlatformCapabilities.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Code == InvoicingCapabilities.ConnectionTest, cancellationToken);
            if (capability is not null)
            {
                capability.SupportLevel = CapabilitySupportLevel.Supported;
                capability.SourceUrl = "https://developers.trendyolefaturam.com/OpenApi/Auth/sign-in";
                capability.SourceVersion = "1.0.0";
                capability.EvidenceNote = "Resmî sign-in sözleşmesi ve yapılandırılmış test hesabıyla x-access-token kanıtı.";
                capability.VerifiedAt = now;
                capability.BumpVersion();
            }
        }
        else
        {
            connection.Status = "DRAFT";
            connection.LastSuccessAt = null;
        }
        connection.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        if (!result.IsSuccess) throw JobProcessingException.FromAdapter(result.Error!);
        return true;
    }

    private async Task<bool> Submit(Guid tenantId, Guid connectionId, string payloadJson, string correlationId, CancellationToken cancellationToken, bool isStageCapabilityProbe = false)
    {
        var invoice = await FindInvoice(tenantId, payloadJson, cancellationToken);
        if (invoice is null)
            throw new JobProcessingException(JobExecutionResult.Blocked("INVOICE_SUBMIT_INVOICE_NOT_FOUND", "Fatura gönderim isteği geçerli bir fatura kaydıyla eşleşmedi. Job payloadındaki fatura kimliğini kontrol edin."));
        if (invoice.ProviderConnectionId != connectionId)
            throw new JobProcessingException(JobExecutionResult.Blocked("INVOICE_SUBMIT_CONNECTION_MISMATCH", "Faturanın sağlayıcı bağlantısı job bağlantısıyla eşleşmiyor. Faturayı doğru e-Fatura bağlantısından yeniden kuyruğa alın."));
        if (invoice.Status != InvoiceStatus.Submitting)
            throw new JobProcessingException(JobExecutionResult.Blocked("INVOICE_SUBMIT_STATE_MISMATCH", $"Fatura gönderilemedi; beklenen durum Submitting, mevcut durum {invoice.Status}. Fatura durumunu kontrol edip güvenli yeniden deneme işlemini kullanın."));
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
            invoice.Status = InvoiceStatus.UnknownResult;
            invoice.LastErrorCode = staleAttempt.ErrorCode;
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
            invoice.LastErrorCode = MarketplaceInvoiceCreationPolicy.DisabledErrorCode;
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
            invoice.LastErrorCode = null;
            db.InvoiceSubmissionAttempts.Add(attempt);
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
                        invoice.ExternalReference = partial.ExternalReference;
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
                invoice.Status = error.Class switch
                {
                    AdapterErrorClass.Validation => InvoiceStatus.Rejected,
                    AdapterErrorClass.ContractViolation or AdapterErrorClass.InternalBug => InvoiceStatus.ManualReview,
                    _ => InvoiceStatus.Submitting
                };
                invoice.LastErrorCode = error.Code;
            }
            invoice.UpdatedAt = timeProvider.GetUtcNow(); invoice.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            if (!result.IsSuccess) throw JobProcessingException.FromAdapter(result.Error!);
            return true;
        }
    }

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
        invoice.ExternalReference = submitted.ExternalReference; invoice.InvoiceNumber = submitted.InvoiceNumber; invoice.EttnUuid = submitted.EttnUuid; invoice.IssuedAt ??= started; invoice.Status = InvoiceStatus.Submitted; invoice.LastErrorCode = null;
        invoice.UpdatedAt = timeProvider.GetUtcNow(); invoice.BumpVersion();
    }

    private static readonly TimeSpan[] SubmissionSuccessSaveDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8)];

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
        if (string.IsNullOrWhiteSpace(invoice.ExternalReference)) invoice.ExternalReference = submitted.ExternalReference;
        invoice.Status = InvoiceStatus.ManualReview;
        invoice.LastErrorCode = InvoiceProviderIdentityConflict.Code;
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
                invoice.LastErrorCode = notFoundCode;
                invoice.UpdatedAt = now;
                invoice.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
            }
            return true;
        }
        invoice.ExternalReference = uuid;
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
            invoice.Status = InvoiceStatus.ManualReview;
            invoice.LastErrorCode = InvoiceIssueDatePolicy.IssueDateUnverifiedCode;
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
        invoice.Status = InvoiceStatus.UnknownResult;
        invoice.LastErrorCode = errorCode;
        invoice.UpdatedAt = now;
        invoice.BumpVersion();
    }

    private async Task BlockFiscalSubmission(Invoice invoice, string errorCode, string message, CancellationToken cancellationToken)
    {
        invoice.Status = InvoiceStatus.ManualReview;
        invoice.LastErrorCode = errorCode;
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

    private async Task<bool> Reconcile(Guid tenantId, Guid connectionId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        var invoice = await FindInvoice(tenantId, payloadJson, cancellationToken);
        if (invoice is not null && invoice.ProviderConnectionId == connectionId && string.IsNullOrWhiteSpace(invoice.ExternalReference)
            && invoice.Status == InvoiceStatus.UnknownResult)
            return await SettleUncertainSubmission(tenantId, connectionId, invoice, payloadJson, correlationId, cancellationToken);
        if (invoice is null || invoice.ProviderConnectionId != connectionId || string.IsNullOrWhiteSpace(invoice.ExternalReference))
            return Rejected("INVOICE_NOT_AT_PROVIDER", "Fatura bulunamadı, başka bir e-Fatura bağlantısına ait ya da sağlayıcıda kaydı yok; durum okunmadı.");
        var cancellationPending = invoice.Status == InvoiceStatus.CancellationPending;
        var result = await provider.QueryStatusAsync(Context(tenantId, connectionId, correlationId, $"reconcile:{invoice.Id:N}"), new(invoice.ExternalReference, invoice.EttnUuid, invoice.InvoiceType), cancellationToken);
        if (!result.IsSuccess)
        {
            // An invoice whose creation answer could not be read keeps saying so (E-Faturam's answer is awaited) until
            // a read settles it; the failed read is on the job.
            // An invoice in the owner's review keeps the reason it waits for; so does a refused one (B14A-05 third review): a
            // failed read changes nothing that is known about it (its REMOTE_STATUS_* code, its re-issue action, its watch).
            if (!(invoice.Status == InvoiceStatus.UnknownResult && invoice.LastErrorCode == InvoiceSubmissionOutcomePolicy.UnreadableAnswerCode)
                && invoice.Status is not (InvoiceStatus.ManualReview or InvoiceStatus.Rejected))
                invoice.LastErrorCode = result.Error!.Code;
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            throw JobProcessingException.FromAdapter(result.Error!);
        }

        var remote = result.Value!;
        invoice.InvoiceNumber ??= remote.InvoiceNumber;
        invoice.EttnUuid ??= remote.EttnUuid;
        // ManualReview belongs to the owner: a reconcile records what the provider says (number, ETTN) and nothing else.
        if (invoice.Status == InvoiceStatus.ManualReview)
        {
            if (ReferencesFilled(invoice))
            {
                invoice.UpdatedAt = timeProvider.GetUtcNow();
                invoice.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
            }
            return true;
        }
        switch (remote.CanonicalStatus)
        {
            case "ACCEPTED" when cancellationPending:
                invoice.LastErrorCode = null;
                invoice.UpdatedAt = timeProvider.GetUtcNow();
                invoice.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
                throw new JobProcessingException(JobExecutionResult.Retry("INVOICE_CANCELLATION_REMOTE_PENDING", "E-Arşiv iptal isteği henüz nihai duruma ulaşmadı.", TimeSpan.FromMinutes(2)));
            case "ACCEPTED" when invoice.Status == InvoiceStatus.Rejected && invoice.SequencePurpose == "SALE":
                // B14A-05 (second review): the order's one invoice, refused earlier and never replaced, is now accepted:
                // it continues as an accepted invoice (document, then marketplace delivery). Third review: unless the order
                // got a manual invoice document or a hand-set "uploaded" meanwhile (as the draft refuses, CreateDraftAsync):
                // a delivery would replace that link on n11 / Pazarama, so it goes to the owner instead.
                if (await db.ManualOrderInvoiceDocuments.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.OrderId == invoice.OrderId && x.Status == "ACTIVE", cancellationToken)
                    || (await db.ShipmentPackages.AsNoTracking().Where(x => x.TenantId == tenantId && x.OrderId == invoice.OrderId).Select(x => x.ManualInvoiceStatus).ToListAsync(cancellationToken))
                        .Any(MarketplaceInvoiceStatePolicy.IsManuallyUploaded))
                {
                    invoice.Status = InvoiceStatus.ManualReview;
                    invoice.LastErrorCode = ManualDocumentPresentCode;
                    break;
                }
                invoice.Status = InvoiceStatus.Accepted;
                invoice.LastErrorCode = null;
                await EnqueueAutomaticJob(tenantId, connectionId, invoice.Id, InvoicingJobTypes.InvoiceDocumentFetch, "after-acceptance", correlationId, cancellationToken);
                break;
            case not ("REJECTED" or "CANCELLED") when invoice.Status == InvoiceStatus.Rejected && invoice.SequencePurpose != "SALE":
                // B14A-05: the provider now reads a refused invoice the owner replaced as anything but refused or cancelled
                // (accepted, or back in processing): two valid invoices may exist. Never silent: it goes to the owner's
                // review with a notice, though the record left the order's sale slot (the bell watches sale invoices only).
                invoice.Status = InvoiceStatus.ManualReview;
                invoice.LastErrorCode = InvoiceProviderRejectionPolicy.RejectedNowAcceptedCode;
                invoice.UpdatedAt = timeProvider.GetUtcNow();
                invoice.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
                await InvoiceProblemNotices.RecordAsync(db, [new InvoiceProblemNotices.Change(tenantId, invoice.Id, invoice.OrderId, InvoiceProblemNoticePolicy.State.ReviewRequired,
                    invoice.Status, invoice.LastErrorCode, invoice.ExternalReference, [], EnteredProblem: true)]);
                throw new JobProcessingException(JobExecutionResult.ManualReview(InvoiceProviderRejectionPolicy.RejectedNowAcceptedCode,
                    $"E-Faturam daha önce reddettiği ve yerine yenisi kesilen bu faturayı şimdi {remote.CanonicalStatus} ({remote.RawStatus}) gösteriyor; sipariş için iki geçerli fatura olabilir. Fatura incelemenize alındı."));
            case "ACCEPTED" when invoice.Status is not (InvoiceStatus.Submitted or InvoiceStatus.UnknownResult or InvoiceStatus.Accepted):
                // The provider still says accepted, but the invoice is already past acceptance (on its way to or on the
                // marketplace, or failed there): a reconcile never sends it back to Accepted. Only the number and ETTN
                // it may have lacked are kept.
                if (ReferencesFilled(invoice)) break;
                return true;
            case "ACCEPTED":
                invoice.Status = InvoiceStatus.Accepted;
                invoice.LastErrorCode = null;
                await EnqueueAutomaticJob(tenantId, connectionId, invoice.Id, InvoicingJobTypes.InvoiceDocumentFetch, "after-acceptance", correlationId, cancellationToken);
                break;
            case "REJECTED":
                invoice.Status = cancellationPending ? InvoiceStatus.CancellationRejected : InvoiceStatus.Rejected;
                invoice.LastErrorCode = $"REMOTE_STATUS_{remote.RawStatus}";
                break;
            case "CANCELLED":
                invoice.Status = InvoiceStatus.Cancelled;
                invoice.LastErrorCode = null;
                // The cancelled invoice's link stays on the marketplace until it is removed there.
                await InvoiceAdjustmentTracking.MarkLinkRevocationRequiredAsync(db, invoice, timeProvider.GetUtcNow(), cancellationToken);
                break;
            case "PENDING" when !remote.IsTerminal:
                invoice.Status = cancellationPending ? InvoiceStatus.CancellationPending : InvoiceStatus.Submitted;
                invoice.LastErrorCode = null;
                invoice.UpdatedAt = timeProvider.GetUtcNow();
                invoice.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
                // A just-submitted invoice is checked again after 10, 30 and 60 seconds without using
                // attempts; after five minutes the normal two-minute retry takes over.
                var pendingFor = timeProvider.GetUtcNow() - (invoice.IssuedAt ?? invoice.UpdatedAt);
                if (!cancellationPending && InvoicePendingPolicy.QuickRecheck(pendingFor) is { } quick)
                    throw new JobProcessingException(JobExecutionResult.Deferred("INVOICE_REMOTE_PENDING", "Fatura sağlayıcıda işleniyor; birkaç saniye içinde yeniden kontrol edilecek.", quick));
                throw new JobProcessingException(JobExecutionResult.Retry(cancellationPending ? "INVOICE_CANCELLATION_REMOTE_PENDING" : "INVOICE_REMOTE_PENDING", "Fatura sağlayıcıda işlenmeye devam ediyor.", TimeSpan.FromMinutes(2)));
            default:
                invoice.Status = InvoiceStatus.ManualReview;
                invoice.LastErrorCode = "REMOTE_STATUS_MAPPING_REQUIRED";
                invoice.UpdatedAt = timeProvider.GetUtcNow();
                invoice.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
                throw new JobProcessingException(JobExecutionResult.ManualReview("REMOTE_STATUS_MAPPING_REQUIRED", $"Eşlenmemiş uzak fatura durumu: {remote.RawStatus}."));
        }

        invoice.UpdatedAt = timeProvider.GetUtcNow();
        invoice.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        // Cancelled or refused at the provider: its delivery jobs stopped for review close at once.
        await InvoiceDeliveryJobHygiene.CloseStoppedJobsAfterCancellationAsync(db, tenantId, invoice.Id, invoice.Status, invoice.UpdatedAt, correlationId, cancellationToken);
        return true;
    }

    // Whether the read just filled the invoice number or ETTN the invoice lacked.
    private bool ReferencesFilled(Invoice invoice)
    {
        var entry = db.Entry(invoice);
        return entry.Property(x => x.InvoiceNumber).IsModified || entry.Property(x => x.EttnUuid).IsModified;
    }

    private async Task<bool> Deliver(Guid tenantId, Guid jobConnectionId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        if (ReadExchangeResendClaimId(payloadJson) is { } exchangeClaimId)
            return await ResendForExchange(tenantId, jobConnectionId, exchangeClaimId, payloadJson, correlationId, cancellationToken);
        if (!TryReadOneTimeInvoiceDeliveryAuthorization(payloadJson, out var oneTimeAuthorization))
            return Rejected("INVOICE_DELIVERY_PAYLOAD_INVALID", "Fatura bağlantısı gönderim isteği okunamadı; pazaryerine gönderilmedi.");
        var invoice = await FindInvoice(tenantId, payloadJson, cancellationToken);
        if (invoice is null) return Rejected("INVOICE_DELIVERY_INVOICE_NOT_FOUND", "Gönderilecek fatura bulunamadı; pazaryerine gönderilmedi.");
        var requestedPackageId = ReadPackageId(payloadJson);
        var packageIds = invoice.PackageId is { } legacyPackageId
            ? new[] { legacyPackageId }
            : requestedPackageId is { } selectedPackageId
                ? new[] { selectedPackageId }
                : await DeliveryTargetPackages(db, tenantId, invoice).Select(item => item.Id).ToArrayAsync(cancellationToken);
        if (packageIds.Length == 0 || oneTimeAuthorization is not null && packageIds.Length != 1)
            return Rejected("INVOICE_DELIVERY_NO_PACKAGE", "Faturanın gönderileceği paket bulunamadı; pazaryerine gönderilmedi.");

        foreach (var packageId in packageIds)
        {
            var succeeded = await DeliverSinglePackage(tenantId, jobConnectionId, packageId, payloadJson, correlationId, cancellationToken);
            // A package whose run finished with its own note (Finished) ends the job there, as a refusal does.
            if (!succeeded || finished is not null) return succeeded;
        }
        return true;
    }

    // The order's own status says it was cancelled as a whole (a partly cancelled order is not, and still delivers).
    private async Task<bool> OrderFullyCancelledAsync(Guid tenantId, Guid orderId, CancellationToken cancellationToken) =>
        !DashboardMetricPolicy.IsInvoiceEligibleOrder(await db.Orders.AsNoTracking()
            .Where(order => order.TenantId == tenantId && order.Id == orderId).Select(order => order.DerivedStatus).SingleOrDefaultAsync(cancellationToken)
            ?? string.Empty);

    private static Guid? ReadExchangeResendClaimId(string payloadJson)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("exchangeResendClaimId", out var value)
                && value.ValueKind == JsonValueKind.String
                && Guid.TryParse(value.GetString(), out var claimId)
                ? claimId
                : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// Owner decision (6 Nov 2026, ExchangeInvoiceResendPolicy): a Hepsiburada claim closed as an exchange sends the SAME
    /// invoice link again to the package it was delivered to. No new invoice, no cancellation, no E-Faturam call; the
    /// invoice and its delivery record stay as they are. Everything is checked again here, since the claim, the invoice or
    /// the switches may have changed after the job was queued; a stop or a failure leaves a note for the owner.
    /// </summary>
    private async Task<bool> ResendForExchange(Guid tenantId, Guid jobConnectionId, Guid claimId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        var invoice = await FindInvoice(tenantId, payloadJson, cancellationToken);
        var packageId = ReadPackageId(payloadJson);
        if (invoice is null || packageId is null) return false;
        var claim = await db.ReturnClaims.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == claimId, cancellationToken);
        var package = await db.ShipmentPackages.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == packageId && x.OrderId == invoice.OrderId, cancellationToken);
        if (claim is null || package is null || claim.OrderId != invoice.OrderId || package.ConnectionId != jobConnectionId || claim.ConnectionId != jobConnectionId) return false;
        var platformCode = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == package.ConnectionId).Select(x => x.PlatformCode).SingleOrDefaultAsync(cancellationToken);
        if (!string.Equals(platformCode, "HEPSIBURADA", StringComparison.OrdinalIgnoreCase)) return false;
        var order = await db.Orders.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == invoice.OrderId).Select(x => new { x.OrderNumber, x.StoreFrontCode }).SingleOrDefaultAsync(cancellationToken);
        var issueKey = ExchangeInvoiceResendPolicy.IssueKey(claim.Id);
        var facts = $"sipariş {order?.OrderNumber}, fatura {invoice.InvoiceNumber}, paket {package.ExternalPackageId}";

        var panelApprovedWith = claim.ResolvedWith is null
            ? await db.ReturnDecisions.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ClaimId == claim.Id && x.Action == "APPROVE" && x.Status == "SUCCEEDED")
                .OrderByDescending(x => x.CreatedAt).Select(x => x.ReasonCode).FirstOrDefaultAsync(cancellationToken)
            : null;
        if (!ExchangeInvoiceResendPolicy.ClosedAsExchange(claim.Status, claim.RawStatus, claim.ResolvedWith, panelApprovedWith))
            throw new JobProcessingException(JobExecutionResult.Blocked("HEPSIBURADA_EXCHANGE_NOT_CONFIRMED",
                $"Talep {claim.ExternalClaimId} artık değişimle kapanmış görünmüyor; fatura yeniden gönderilmedi ({facts})."));
        if (InvoiceDeliveryGuardPolicy.InvoiceBlocksDelivery(invoice.Status))
            throw new JobProcessingException(JobExecutionResult.Blocked(InvoiceDeliveryGuardPolicy.InvoiceNotDeliverableCode,
                $"Fatura iptal sürecinde, iptal edilmiş, reddedilmiş veya düzeltme bekliyor; Hepsiburada'ya yeniden gönderilmedi ({facts})."));
        if (await OrderFullyCancelledAsync(tenantId, invoice.OrderId, cancellationToken))
            throw new JobProcessingException(JobExecutionResult.Blocked(InvoiceDeliveryGuardPolicy.OrderCancelledCode,
                $"Sipariş iptal edildi; fatura Hepsiburada'ya yeniden gönderilmedi ({facts})."));
        var state = await db.MarketplaceDeliveryStates.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id && x.PackageId == package.Id, cancellationToken);
        var document = await LoadPermanentInvoiceDocumentAsync(tenantId, invoice.Id, cancellationToken);
        // The SAME link means the one this package's delivery carried (E-Faturam's URL or the panel link), never the one
        // the setting would choose today.
        var deliveredLink = state?.InvoiceLink ?? document?.PermanentUrl;
        if (state?.Status != "CONFIRMED" || string.IsNullOrWhiteSpace(invoice.InvoiceNumber) || document is null
            || !Uri.TryCreate(deliveredLink, UriKind.Absolute, out var link) || link.Scheme != Uri.UriSchemeHttps)
            throw new JobProcessingException(JobExecutionResult.Blocked("HEPSIBURADA_EXCHANGE_INVOICE_NOT_DELIVERED",
                $"Bu paketin faturası Hepsiburada'ya teslim edilmiş görünmüyor veya fatura bağlantısı yok; yeniden gönderilmedi ({facts})."));

        var now = timeProvider.GetUtcNow();
        if (!IntegrationRuntimePolicy.AllowsAutomaticInvoiceMarketplaceDeliveryQueue(
                configuration.GetValue<bool>("FeatureFlags:ExternalWrites"),
                configuration.GetValue<bool>("FeatureFlags:InvoiceMarketplaceDeliveryWrites")))
        {
            var message = $"Değişim onaylandı ancak pazaryerine fatura iletme kapalı; mevcut fatura Hepsiburada'ya yeniden gönderilmedi ({facts}).";
            await HepsiburadaExchangeInvoiceResend.NoteAsync(db, tenantId, issueKey, ExchangeInvoiceResendPolicy.DeliveryDisabledCode, message, now, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            throw new JobProcessingException(JobExecutionResult.Blocked(ExchangeInvoiceResendPolicy.DeliveryDisabledCode, message));
        }

        var payload = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["shipmentPackageId"] = package.ExternalPackageId,
            ["invoiceLink"] = link.AbsoluteUri,
            ["invoiceDateTime"] = invoice.IssuedAt?.ToUnixTimeMilliseconds(),
            ["invoiceNumber"] = invoice.InvoiceNumber,
            ["arrangementDate"] = invoice.IssuedAt?.ToString("O", CultureInfo.InvariantCulture),
            ["contentType"] = document!.MimeType,
            ["orderNumber"] = order?.OrderNumber,
            ["micro"] = false
        });
        var context = Context(tenantId, package.ConnectionId, correlationId, ExchangeInvoiceResendPolicy.JobKey(claim.Id), IntegrationOperation.Automatic) with
        {
            IsAutomaticInvoiceMarketplaceDelivery = true,
            IsExchangeInvoiceResend = true
        };
        AdapterResult<InvoiceDeliveryResult> result;
        try
        {
            result = await marketplace.DeliverAsync(context, new(package.ExternalPackageId, "LINK", payload, Hash($"exchange-resend:{claim.Id:N}:{invoice.Id:N}:{package.Id:N}"), order?.StoreFrontCode), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not JobProcessingException)
        {
            var message = $"Değişim için fatura Hepsiburada'ya yeniden gönderilirken sonuç alınamadı; otomatik tekrar gönderilmedi ({facts}).";
            await HepsiburadaExchangeInvoiceResend.NoteAsync(db, tenantId, issueKey, ExchangeInvoiceResendPolicy.FailedCode, message, timeProvider.GetUtcNow(), CancellationToken.None);
            await db.SaveChangesAsync(CancellationToken.None);
            throw new JobProcessingException(JobExecutionResult.ManualReview("DELIVERY_RESULT_UNKNOWN", message));
        }

        if (!result.IsSuccess)
        {
            var error = result.Error!;
            await HepsiburadaExchangeInvoiceResend.NoteAsync(db, tenantId, issueKey, ExchangeInvoiceResendPolicy.FailedCode,
                $"Değişim onaylandı ancak mevcut fatura Hepsiburada'ya yeniden gönderilemedi ({facts}): {error.SafeMessage}", timeProvider.GetUtcNow(), CancellationToken.None);
            await db.SaveChangesAsync(CancellationToken.None);
            throw JobProcessingException.FromAdapter(error);
        }

        var done = $"Değişim onaylandı; mevcut fatura Hepsiburada'ya yeniden gönderildi ({facts}).";
        var doneAt = timeProvider.GetUtcNow();
        await HepsiburadaExchangeInvoiceResend.NoteAsync(db, tenantId, issueKey, ExchangeInvoiceResendPolicy.ResentCode, done, doneAt, cancellationToken, resolved: true);
        db.AuditLogs.Add(new AuditLog { TenantId = tenantId, Action = ExchangeInvoiceResendPolicy.ResentCode, TargetType = "Invoice", TargetId = invoice.Id.ToString("D"), Reason = $"exchange-claim:{claim.ExternalClaimId}:package:{package.ExternalPackageId}", CorrelationId = correlationId, CreatedAt = doneAt });
        await db.SaveChangesAsync(cancellationToken);
        return Finished(ExchangeInvoiceResendPolicy.ResentCode, done);
    }

    private async Task<bool> DeliverManualOrderInvoiceDocument(Guid tenantId, Guid jobConnectionId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        Guid documentId;
        Guid packageId;
        var inspectionOnly = false;
        try
        {
            using var payloadDocument = JsonDocument.Parse(payloadJson);
            var root = payloadDocument.RootElement;
            if (!root.TryGetProperty("manualOrderInvoiceDocumentId", out var documentValue)
                || documentValue.ValueKind != JsonValueKind.String
                || !Guid.TryParse(documentValue.GetString(), out documentId)
                || !root.TryGetProperty("packageId", out var packageValue)
                || packageValue.ValueKind != JsonValueKind.String
                || !Guid.TryParse(packageValue.GetString(), out packageId)) return false;
            inspectionOnly = root.TryGetProperty("inspectionOnly", out var inspectionValue)
                && inspectionValue.ValueKind == JsonValueKind.True;
        }
        catch (JsonException) { return false; }

        var document = await db.ManualOrderInvoiceDocuments.SingleOrDefaultAsync(
            item => item.TenantId == tenantId && item.Id == documentId,
            cancellationToken);
        var package = await db.ShipmentPackages.AsNoTracking().SingleOrDefaultAsync(
            item => item.TenantId == tenantId && item.Id == packageId && item.Status != ShipmentPackageStatus.Cancelled,
            cancellationToken);
        var order = package is null ? null : await db.Orders.AsNoTracking().SingleOrDefaultAsync(
            item => item.TenantId == tenantId && item.Id == package.OrderId,
            cancellationToken);
        if (document is null || document.Status != "ACTIVE" || package is null || order is null
            || document.OrderId != order.Id || package.OrderId != order.Id
            || document.ConnectionId != package.ConnectionId || package.ConnectionId != jobConnectionId
            || string.IsNullOrWhiteSpace(document.DocumentUrl)
            || !ProductPublicationComposer.IsPublicHttpsUrl(document.DocumentUrl)) return false;

        var state = await db.ManualOrderInvoiceDeliveryStates.SingleOrDefaultAsync(
            item => item.TenantId == tenantId && item.DocumentId == document.Id && item.PackageId == package.Id,
            cancellationToken);
        inspectionOnly |= ManualInvoiceDeliveryPolicy.RequiresReadOnlyInspection(state?.Status);
        // A fully cancelled order's document is not sent (scan A-2, as the delivery endpoint): a job queued before the
        // cancellation stops here, and only the read-back of a delivery whose earlier result is uncertain still runs. Its
        // state leaves "sırada" for FAILED with the reason, so the owner does not see a delivery waiting for ever.
        if (!inspectionOnly && !DashboardMetricPolicy.IsInvoiceEligibleOrder(order.DerivedStatus))
            return await StopManualOrderInvoiceDelivery(state, "FAILED", InvoiceDeliveryGuardPolicy.OrderCancelledCode, null,
                "Sipariş iptal edildi; manuel fatura belgesi pazaryerine gönderilmedi.", cancellationToken);
        var documentHash = Hash($"{document.DocumentUrl}\n{document.InvoiceNumber}\n{document.IssuedAt:O}");
        if (state is not null && !string.Equals(state.RequestHash, documentHash, StringComparison.Ordinal))
        {
            return await StopManualOrderInvoiceDelivery(state, "MANUAL_REVIEW", "MANUAL_INVOICE_DELIVERY_DOCUMENT_CHANGED", null,
                "Belirsiz önceki teslim başka bir belge sürümüne ait; belge gönderilmedi.", cancellationToken);
        }

        if (document.IssuedAt is null)
        {
            return await StopManualOrderInvoiceDelivery(state, "FAILED", "MANUAL_INVOICE_ISSUED_AT_REQUIRED", null,
                "Platforma iletim için faturanın tarihi gereklidir; belge gönderilmedi.", cancellationToken);
        }

        var platformCode = await db.PlatformConnections.AsNoTracking()
            .Where(connection => connection.TenantId == tenantId && connection.Id == package.ConnectionId)
            .Select(connection => connection.PlatformCode)
            .SingleOrDefaultAsync(cancellationToken);
        if (!ManualInvoiceDeliveryPolicy.SupportsManualDocument(platformCode)
            || platformCode is "SHOPIFY" or "N11" && string.IsNullOrWhiteSpace(document.InvoiceNumber))
        {
            return await StopManualOrderInvoiceDelivery(state, "FAILED", "MANUAL_INVOICE_PLATFORM_FIELDS_REQUIRED", null,
                "Pazaryeri bu belgeyi gerekli alanlar (fatura numarası) olmadan almıyor; belge gönderilmedi.", cancellationToken);
        }
        // n11, Pazarama and PTT AVM cannot read an invoice back before the write (report item 11): their read answers
        // UNVERIFIED (PTT AVM: true once its lines hold an API invoice), and the owner's local state decides.
        var readsUnverified = ManualInvoiceDeliveryPolicy.ReadsUnverified(platformCode);
        var resendReplacesLink = InvoiceDeliveryAutoRetryPolicy.ResendReplacesLink(platformCode);

        var deliveryContext = Context(tenantId, package.ConnectionId, correlationId,
            state?.IdempotencyKey ?? $"manual-invoice-delivery:{document.Id:N}:{package.Id:N}");
        var reference = new ExternalInvoiceDeliveryReference(
            package.ExternalPackageId,
            order.OrderNumber,
            platformCode == "SHOPIFY" ? ShopifyOrderGid(order.ExternalOrderId) : null,
            readsUnverified ? null : document.InvoiceNumber,
            readsUnverified ? null : document.DocumentUrl,
            LookupFor(order.OrderedAt, order.LastRemoteModifiedAt, order.StoreFrontCode, package));
        var before = await marketplace.QueryDeliveryAsync(deliveryContext, reference, cancellationToken);
        if (!before.IsSuccess)
        {
            return await StopManualOrderInvoiceDelivery(state, "MANUAL_REVIEW", before.Error!.Code, null,
                "Pazaryerindeki fatura durumu okunamadı; belge gönderilmedi.", cancellationToken);
        }

        var beforeStatus = MarketplaceInvoiceStatePolicy.FromRemote(before.Value!.RawStatus,
            invoiceNumber: before.Value.VerifiedInvoiceNumber, invoiceUrl: before.Value.VerifiedInvoiceLink);
        if (readsUnverified && MarketplaceInvoiceStatePolicy.IsUnverified(before.Value.RawStatus))
        {
            // Nothing local may say the order already holds an invoice (an observed one, a hand-set "uploaded").
            if (MarketplaceInvoiceStatePolicy.UnverifiedReadShowsInvoice(package.MarketplaceInvoiceStatus, package.ManualInvoiceStatus))
                return await StopManualOrderInvoiceDelivery(state, "MANUAL_REVIEW", "PLATFORM_INVOICE_ALREADY_PRESENT", before.Value.ExternalReference,
                    "Siparişte pazaryeri faturası var veya fatura yüklendi olarak işaretlenmiş; belge gönderilmedi.", cancellationToken);
            // No invoice is visible: on n11 and Pazarama a new link replaces any earlier one, and PTT AVM's lines say no
            // API invoice is there (an earlier uncertain send did not land), so the document is sent.
            beforeStatus = MarketplaceInvoiceStatus.NotInvoiced;
            if (resendReplacesLink || platformCode == "PTTAVM") inspectionOnly = false;
        }
        // PTT AVM: an earlier uncertain send of this document that its lines now show (IsInvoice=true; the package was
        // read without an invoice right before it) is this delivery.
        if (platformCode == "PTTAVM" && beforeStatus == MarketplaceInvoiceStatus.Invoiced && state?.Status is "UNKNOWN" or "STARTED")
        {
            await ConfirmManualOrderInvoiceDelivery(tenantId, package, state, before.Value.ExternalReference, document.InvoiceNumber, document.DocumentUrl, cancellationToken);
            return true;
        }
        if (beforeStatus == MarketplaceInvoiceStatus.Invoiced)
        {
            if (!ManualInvoiceIdentityMatches(document, before.Value.VerifiedInvoiceNumber, before.Value.VerifiedInvoiceLink))
                return await StopManualOrderInvoiceDelivery(state, "MANUAL_REVIEW", "MARKETPLACE_HAS_DIFFERENT_OR_UNVERIFIABLE_INVOICE", before.Value.ExternalReference,
                    "Pazaryerinde farklı veya doğrulanamayan bir fatura var; üzerine yazılmadı.", cancellationToken);
            await ConfirmManualOrderInvoiceDelivery(tenantId, package, state, before.Value.ExternalReference, before.Value.VerifiedInvoiceNumber, before.Value.VerifiedInvoiceLink, cancellationToken);
            return true;
        }
        if (beforeStatus != MarketplaceInvoiceStatus.NotInvoiced)
        {
            return await StopManualOrderInvoiceDelivery(state, "MANUAL_REVIEW", "MARKETPLACE_INVOICE_PRECHECK_NOT_CLEAR", before.Value.ExternalReference,
                "Pazaryeri açık bir 'fatura yok' cevabı vermedi; belge gönderilmedi.", cancellationToken);
        }
        var resendSettlesUncertainty = readsUnverified && !inspectionOnly && beforeStatus == MarketplaceInvoiceStatus.NotInvoiced;
        if (inspectionOnly || !resendSettlesUncertainty && !ManualInvoiceDeliveryPolicy.CanSubmitAfterPrecheck(state?.Status, beforeStatus))
        {
            return await StopManualOrderInvoiceDelivery(state, "MANUAL_REVIEW", "MANUAL_INVOICE_DELIVERY_ABSENCE_REQUIRES_REVIEW", before.Value.ExternalReference,
                "Önceki iletimin sonucu belirsizdi ve pazaryerinde fatura görünmüyor; yeni gönderim yapılmadı, inceleme gerekiyor.", cancellationToken);
        }

        var deliveryPayload = new Dictionary<string, object?>
        {
            ["shipmentPackageId"] = package.ExternalPackageId,
            ["invoiceLink"] = document.DocumentUrl,
            ["invoiceDateTime"] = document.IssuedAt.Value.ToUnixTimeMilliseconds(),
            ["invoiceNumber"] = document.InvoiceNumber,
            ["micro"] = NeedsMicroExportInvoiceFields(platformCode, order.StoreFrontCode, order.CustomerSnapshotJson)
        };
        if (platformCode == "HEPSIBURADA")
        {
            deliveryPayload["arrangementDate"] = document.IssuedAt.Value.ToString("O", CultureInfo.InvariantCulture);
            deliveryPayload["contentType"] = "application/pdf";
            deliveryPayload["orderNumber"] = order.OrderNumber;
        }
        if (platformCode == "SHOPIFY") deliveryPayload["shopifyOrderId"] = ShopifyOrderGid(order.ExternalOrderId);
        // The same fields the automatic delivery sends to n11, Pazarama and PTT AVM; their adapters apply each
        // marketplace's rules (n11: https link to a pdf/png/jpeg, 16-character number; the .pdf form of an uploaded PDF).
        if (platformCode is "N11" or "PAZARAMA" or "PTTAVM") deliveryPayload["orderNumber"] = order.OrderNumber;
        if (platformCode == "PAZARAMA") deliveryPayload["pazaramaOrderId"] = PazaramaOrderId(order.CustomerSnapshotJson);
        if (platformCode == "PTTAVM")
            deliveryPayload["lineItemIds"] = await db.OrderLines.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.OrderId == package.OrderId && x.OrderedQuantity > x.CancelledQuantity)
                .OrderBy(x => x.ExternalLineId)
                .Select(x => x.ExternalLineId)
                .ToListAsync(cancellationToken);
        var payloadJsonValue = JsonSerializer.Serialize(deliveryPayload);
        var deliveryRequestHash = Hash(payloadJsonValue);
        if (state is null)
        {
            state = new ManualOrderInvoiceDeliveryState
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                DocumentId = document.Id,
                ConnectionId = package.ConnectionId,
                PackageId = package.Id,
                IdempotencyKey = $"manual-invoice-delivery:{document.Id:N}:{package.Id:N}",
                RequestHash = documentHash,
                Status = "STARTED",
                AttemptCount = 1,
                CreatedAt = timeProvider.GetUtcNow(),
                UpdatedAt = timeProvider.GetUtcNow(),
                Version = 1
            };
            db.ManualOrderInvoiceDeliveryStates.Add(state);
        }
        else
        {
            if (state.Status == "CONFIRMED") return true;
            state.Status = "STARTED";
            state.ErrorCode = null;
            state.AttemptCount++;
            state.UpdatedAt = timeProvider.GetUtcNow();
            state.CompletedAt = null;
            state.BumpVersion();
        }
        await db.SaveChangesAsync(cancellationToken);

        AdapterResult<InvoiceDeliveryResult> submitted;
        try
        {
            var explicitContext = Context(tenantId, package.ConnectionId, correlationId, state.IdempotencyKey, IntegrationOperation.Manual) with
            {
                IsExplicitManualInvoiceDelivery = true
            };
            submitted = await marketplace.DeliverAsync(explicitContext,
                new(package.ExternalPackageId, "LINK", payloadJsonValue, deliveryRequestHash, order.StoreFrontCode), cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return await StopManualOrderInvoiceDelivery(state, "UNKNOWN", "MANUAL_INVOICE_DELIVERY_TIMEOUT", null,
                "Fatura iletimi zaman aşımına uğradı; sonuç doğrulanmadan yeniden gönderilmedi.", CancellationToken.None);
        }
        catch (Exception)
        {
            return await StopManualOrderInvoiceDelivery(state, "UNKNOWN", "MANUAL_INVOICE_DELIVERY_RESULT_UNKNOWN", null,
                "Fatura iletiminin sonucu kesinleşmedi; yeniden gönderilmedi.", CancellationToken.None);
        }

        if (!submitted.IsSuccess)
        {
            var outcome = InvoiceDeliveryFailurePolicy.Classify(submitted.Error!.Class);
            var newState = outcome switch
            {
                InvoiceDeliveryFailureDisposition.Retry => "RETRYABLE_FAILURE",
                InvoiceDeliveryFailureDisposition.Unknown => "UNKNOWN",
                _ => "FAILED"
            };
            if (outcome == InvoiceDeliveryFailureDisposition.Retry)
            {
                SetManualInvoiceDeliveryState(state, newState, submitted.Error.Code, submitted.Value?.ExternalReference, timeProvider.GetUtcNow());
                await db.SaveChangesAsync(cancellationToken);
                throw new JobProcessingException(JobExecutionResult.Retry(submitted.Error.Code,
                    "Pazaryeri faturayı kesin olarak kabul etmedi; güvenli geçici hata yeniden denenecek.",
                    submitted.Error.RetryAfter ?? TimeSpan.FromSeconds(30), state.IdempotencyKey));
            }
            return await StopManualOrderInvoiceDelivery(state, newState, submitted.Error.Code, submitted.Value?.ExternalReference,
                newState == "FAILED"
                    ? "Pazaryeri fatura iletimini reddetti; yeniden gönderilmedi."
                    : "Pazaryerinin fatura iletimine cevabı kesinleşmedi; yeniden gönderilmedi.", cancellationToken);
        }

        if (submitted.Value!.SameAttemptVerified)
        {
            await ConfirmManualOrderInvoiceDelivery(tenantId, package, state,
                submitted.Value.ExternalReference,
                submitted.Value.VerifiedInvoiceNumber,
                submitted.Value.VerifiedInvoiceLink,
                cancellationToken);
            return true;
        }

        var after = await marketplace.QueryDeliveryAsync(deliveryContext, reference, cancellationToken);
        if (after.IsSuccess && MarketplaceInvoiceStatePolicy.FromRemote(after.Value!.RawStatus,
                invoiceNumber: after.Value.VerifiedInvoiceNumber, invoiceUrl: after.Value.VerifiedInvoiceLink) == MarketplaceInvoiceStatus.Invoiced
            && ManualInvoiceIdentityMatches(document, after.Value.VerifiedInvoiceNumber, after.Value.VerifiedInvoiceLink))
        {
            await ConfirmManualOrderInvoiceDelivery(tenantId, package, state, after.Value.ExternalReference,
                after.Value.VerifiedInvoiceNumber, after.Value.VerifiedInvoiceLink, cancellationToken);
            return true;
        }

        var readbackCode = !after.IsSuccess ? after.Error!.Code : "MANUAL_INVOICE_DELIVERY_READBACK_UNVERIFIED";
        return await StopManualOrderInvoiceDelivery(state, "UNKNOWN", readbackCode, submitted.Value.ExternalReference,
            "Pazaryeri iletimi kabul etti ancak fatura siparişte doğrulanamadı; yeniden gönderilmedi.", cancellationToken);
    }

    // A manual-order delivery that did not end in a verified invoice is not a success: the job ends in review, or blocked
    // when the marketplace refused it or the request cannot be sent, with the delivery state's own code. A job marked
    // SUCCEEDED for a timeout or a refusal hid the problem from the job list.
    private async Task<bool> StopManualOrderInvoiceDelivery(ManualOrderInvoiceDeliveryState? state, string status, string errorCode,
        string? externalReference, string message, CancellationToken cancellationToken)
    {
        if (state is not null) SetManualInvoiceDeliveryState(state, status, errorCode, externalReference, timeProvider.GetUtcNow());
        await db.SaveChangesAsync(cancellationToken);
        throw new JobProcessingException(status == "FAILED"
            ? JobExecutionResult.Blocked(errorCode, message)
            : JobExecutionResult.ManualReview(errorCode, message));
    }

    private async Task ConfirmManualOrderInvoiceDelivery(Guid tenantId, ShipmentPackage package,
        ManualOrderInvoiceDeliveryState? state, string? externalReference, string? verifiedInvoiceNumber, string? verifiedInvoiceLink,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        if (state is not null) SetManualInvoiceDeliveryState(state, "CONFIRMED", null, externalReference, now);
        var trackedPackage = await db.ShipmentPackages.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == package.Id, cancellationToken);
        if (trackedPackage is not null)
        {
            MarketplaceInvoiceReferenceHistoryRecorder.RecordPreviousReferences(
                db, trackedPackage, verifiedInvoiceNumber, verifiedInvoiceLink, now, "MANUAL_DELIVERY_READBACK");
            trackedPackage.MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Invoiced;
            trackedPackage.MarketplaceInvoiceNumber = verifiedInvoiceNumber;
            trackedPackage.MarketplaceInvoiceUrl = verifiedInvoiceLink;
            trackedPackage.MarketplaceInvoiceObservedAt = now;
            trackedPackage.UpdatedAt = now;
            trackedPackage.BumpVersion();
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    private static void SetManualInvoiceDeliveryState(ManualOrderInvoiceDeliveryState state, string status, string? errorCode, string? externalReference, DateTimeOffset now)
    {
        state.Status = status;
        state.ErrorCode = errorCode;
        state.ExternalReference = externalReference;
        state.UpdatedAt = now;
        state.CompletedAt = status is "CONFIRMED" or "FAILED" or "MANUAL_REVIEW" ? now : null;
        state.BumpVersion();
    }

    private static bool ManualInvoiceIdentityMatches(ManualOrderInvoiceDocument document, string? remoteNumber, string? remoteUrl)
    {
        if (!string.IsNullOrWhiteSpace(document.InvoiceNumber) && !string.IsNullOrWhiteSpace(remoteNumber)
            && !string.Equals(document.InvoiceNumber.Trim(), remoteNumber.Trim(), StringComparison.Ordinal)) return false;
        if (!string.IsNullOrWhiteSpace(remoteUrl)
            && !string.Equals(document.DocumentUrl.TrimEnd('/'), remoteUrl.Trim().TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) return false;
        var numberMatches = !string.IsNullOrWhiteSpace(document.InvoiceNumber)
            && string.Equals(document.InvoiceNumber.Trim(), remoteNumber?.Trim(), StringComparison.Ordinal);
        var urlMatches = !string.IsNullOrWhiteSpace(remoteUrl)
            && string.Equals(document.DocumentUrl.TrimEnd('/'), remoteUrl.Trim().TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
        return numberMatches || urlMatches;
    }

    private async Task<bool> DeliverSinglePackage(Guid tenantId, Guid jobConnectionId, Guid targetPackageId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        if (!TryReadOneTimeInvoiceDeliveryAuthorization(payloadJson, out var oneTimeAuthorization)) return false;
        var invoice = await FindInvoice(tenantId, payloadJson, cancellationToken);
        if (invoice is null) return false;
        if (InvoiceDeliveryGuardPolicy.InvoiceBlocksDelivery(invoice.Status))
            throw new JobProcessingException(JobExecutionResult.Blocked(InvoiceDeliveryGuardPolicy.InvoiceNotDeliverableCode,
                "Fatura iptal sürecinde, iptal edilmiş, reddedilmiş veya düzeltme bekliyor; pazaryerine fatura linki gönderilmedi."));
        // ManualReview belongs to the owner: no delivery job (automatic, recovery or retry) takes the invoice out of it.
        // The owner's own "Tekrar Gönder" moves it to MarketplacePending before its job runs (EnqueueDeliveryAsync); the
        // one-time delivery the owner authorized for a fixed order keeps its own checks.
        // A job queued before the order was cancelled (EnqueueDeliveryAsync refuses one after it) sends nothing either.
        if (await OrderFullyCancelledAsync(tenantId, invoice.OrderId, cancellationToken))
            throw new JobProcessingException(JobExecutionResult.Blocked(InvoiceDeliveryGuardPolicy.OrderCancelledCode,
                "Sipariş iptal edildi; fatura linki pazaryerine gönderilmedi. Kesilmiş faturanın e-Arşiv iptali gerekli."));
        if (invoice.Status == InvoiceStatus.ManualReview && oneTimeAuthorization is null)
            throw new JobProcessingException(JobExecutionResult.Blocked(InvoiceDeliveryGuardPolicy.ManualReviewOwnerOnlyCode,
                "Fatura incelemede; pazaryerine iletim yalnız sizin işleminizle (Tekrar Gönder) başlar. Otomatik iş faturanın durumunu değiştirmedi."));
        using var deliveryJobPayload = JsonDocument.Parse(payloadJson);
        var ownerRetry = deliveryJobPayload.RootElement.TryGetProperty("manualDeliveryRetry", out var retryValue)
            && retryValue.ValueKind == JsonValueKind.True;
        var manualDeliveryRetry = ownerRetry && invoice.LastErrorCode == InvoiceMarketplaceRetryPolicy.RepeatedRemoteFailure;
        // The owner sent again a delivery that stopped on another identity: this attempt takes the current one.
        var ownerRetryAfterIdentityChange = ownerRetry && invoice.LastErrorCode == InvoiceMarketplaceRetryPolicy.DeliveryIdentityChanged;
        // Tracked: the delivery reads write the marketplace's invoice state onto the package. Read without tracking,
        // those writes were dropped, so the stored references never caught up and every attempt added the same
        // reference-history row again.
        var package = await db.ShipmentPackages.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == targetPackageId && x.OrderId == invoice.OrderId, cancellationToken);
        var order = package is null
            ? null
            : await db.Orders.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == package.OrderId).Select(x => new { x.OrderNumber, x.ExternalOrderId, x.CustomerSnapshotJson, x.OrderedAt, x.LastRemoteModifiedAt, x.StoreFrontCode }).SingleOrDefaultAsync(cancellationToken);
        if (package is null || package.ConnectionId != jobConnectionId) return false;
        var platformCode = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == package.ConnectionId).Select(x => x.PlatformCode).SingleOrDefaultAsync(cancellationToken);
        var permanentDocument = await LoadPermanentInvoiceDocumentAsync(tenantId, invoice.Id, cancellationToken);

        var state = await LoadDeliveryState(tenantId, invoice.Id, package.Id, cancellationToken);
        // A delivery that already carried a link keeps it (resends, confirmation, recovery); one recorded before the link
        // was stored keeps the link it was chosen with then, the latest document's.
        var permanentUrl = state?.InvoiceLink ?? permanentDocument?.PermanentUrl;
        // A link in removal (or already removed) belongs to a cancelled invoice and is never sent again.
        if (InvoiceDeliveryGuardPolicy.StateBlocksDelivery(state?.Status))
            throw new JobProcessingException(JobExecutionResult.Blocked(InvoiceDeliveryGuardPolicy.LinkRevocationOpenCode,
                "Bu paketteki fatura linki kaldırma sürecinde veya kaldırıldı; pazaryerine yeniden gönderilmedi."));
        if (oneTimeAuthorization is not null
            && !await IsValidOneTimeInvoiceDeliveryAsync(tenantId, jobConnectionId, invoice, package, order?.OrderNumber, oneTimeAuthorization, state, cancellationToken))
            return false;
        // Report item 11: an uncertain delivery on n11, Pazarama or PTT AVM goes to the automatic retry schedule. It is
        // settled here, before the document-bound link is chosen below, so a resend carries the same link.
        if (oneTimeAuthorization is null && state?.Status is "UNKNOWN" or "STARTED" && InvoiceDeliveryAutoRetryPolicy.RetriesUncertainDelivery(platformCode)
            && await SettleUncertainDeliveryAsync(tenantId, invoice, package, state, platformCode!, order?.OrderNumber, order?.OrderedAt, order?.LastRemoteModifiedAt, order?.StoreFrontCode, correlationId, cancellationToken))
            return true;
        // The link of a delivery that carried none yet (MarketplaceInvoiceLinkPolicy, 17 Nov 2026): E-Faturam's permanent
        // URL, which the PDF was downloaded from and checked, unless the setting says Panel or the marketplace takes only
        // links ending in a document extension (n11, Pazarama, PTT AVM); those get the document-bound panel link, which the API
        // also serves as .../invoice.pdf. An invoice that already has a panel delivery link keeps it. A delivery in
        // flight, or one that recorded its link, is never given another one here.
        var choosesLink = state?.InvoiceLink is null
            && state?.Status is not ("STARTED" or "UNKNOWN" or "SUBMITTED" or "CONFIRMATION_RETRYABLE" or "CONFIRMED");
        var existingPanelLink = choosesLink
            ? await db.InvoiceDocuments.SingleOrDefaultAsync(x => x.TenantId == tenantId
                && x.InvoiceId == invoice.Id && x.DocumentType == InvoiceDeliveredLinks.MarketplaceDeliveryDocumentType, cancellationToken)
            : null;
        var panelLink = choosesLink
            && (existingPanelLink is not null
                || oneTimeAuthorization is not null && OneTimeInvoiceDeliveryPolicy.IsAuthorizedStageDocument(order?.OrderNumber, invoice.Id)
                || !MarketplaceInvoiceLinkPolicy.UsesProviderLink(platformCode, configuration[MarketplaceInvoiceLinkPolicy.SettingKey]));
        var providerLinkChosen = choosesLink && !panelLink;
        if (providerLinkChosen)
        {
            // Only the PDF row INVOICE_DOCUMENT_FETCH wrote after the download and the PDF checks passed holds a verified
            // E-Faturam URL; it is checked right before the send below.
            permanentUrl = await db.InvoiceDocuments.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id && x.DocumentType == "PDF" && x.PermanentUrl != null)
                .OrderByDescending(x => x.CreatedAt).Select(x => x.PermanentUrl).FirstOrDefaultAsync(cancellationToken);
        }
        if (panelLink)
        {
            // Publish only the already stored PDF, through a document-bound bearer link.
            var deliveryLinkDocument = existingPanelLink;
            if (deliveryLinkDocument is null)
            {
                var document = await db.InvoiceDocuments.Where(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id && x.DocumentType == "PDF")
                    .OrderByDescending(x => x.CreatedAt).FirstOrDefaultAsync(cancellationToken);
                if (document is null) return false;
                deliveryLinkDocument = new InvoiceDocument
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenantId,
                    InvoiceId = invoice.Id,
                    DocumentType = "MARKETPLACE_DELIVERY",
                    FileAssetId = document.FileAssetId,
                    Sha256 = document.Sha256,
                    CreatedAt = timeProvider.GetUtcNow()
                };
                deliveryLinkDocument.PermanentUrl = InvoiceDocumentLink.Create(dataProtection, configuration["Marketplace:PublicBaseUrl"] ?? "", tenantId, invoice.Id, deliveryLinkDocument.Id);
                db.InvoiceDocuments.Add(deliveryLinkDocument);
                await db.SaveChangesAsync(cancellationToken);
            }
            if (!Uri.TryCreate(deliveryLinkDocument.PermanentUrl, UriKind.Absolute, out var publicDocumentUri)
                || !publicDocumentUri.AbsolutePath.StartsWith("/api/v1/public/invoice-documents/", StringComparison.Ordinal)) return false;
            permanentUrl = deliveryLinkDocument.PermanentUrl;
        }
        if (state?.Status == "CONFIRMED") return true;
        if (oneTimeAuthorization is not null && state?.Status == "STARTED")
            throw new JobProcessingException(JobExecutionResult.ManualReview("ONE_TIME_INVOICE_DELIVERY_ALREADY_STARTED", "Tek seferlik fatura isteği daha önce başlatıldı; dış sonuç doğrulanmadan tekrar gönderilmedi."));
        if (invoice.Status == InvoiceStatus.Completed && state is null)
            throw new JobProcessingException(JobExecutionResult.ManualReview("INVOICE_DELIVERY_EVIDENCE_MISSING", "Mali faturanın tamamlanma kaydı var ancak aynı faturanın pazaryerine iletildiğine dair teslim kanıtı bulunamadı; yeniden gönderim yapılmadı."));
        if (invoice.Status == InvoiceStatus.Completed && state?.Status is not "CONFIRMED")
            throw new JobProcessingException(JobExecutionResult.ManualReview("INVOICE_DELIVERY_EVIDENCE_MISSING", "Mali fatura tamamlandı görünse de pazaryeri teslimi doğrulanmamış; kayıt incelemede bırakıldı."));
        if (state?.Status == "SUBMITTED")
        {
            if (string.IsNullOrWhiteSpace(state.ExternalReference))
                throw new JobProcessingException(JobExecutionResult.ManualReview("DELIVERY_REFERENCE_MISSING", "Gönderilmiş fatura bağlantısı için uzak referans bulunamadı; yeniden gönderim yapılmadı."));
            if (string.Equals(platformCode, "SHOPIFY", StringComparison.OrdinalIgnoreCase))
                return await ConfirmDelivery(tenantId, invoice, package, state, correlationId, cancellationToken);
            // A previous 201 only proves that Trendyol accepted the link
            // submission. Keep it pending until order stream/webhook data
            // reports invoiceStatus=Invoiced or Rejected.
            invoice.Status = InvoiceStatus.MarketplacePending;
            invoice.LastErrorCode = null;
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        if (state?.Status == "CONFIRMATION_RETRYABLE")
        {
            // The confirmation read is repeated under the state machine and the optimistic lock: a status the machine
            // does not allow to wait for the marketplace (ManualReview never reaches here) stays as it is.
            if (invoice.Status != InvoiceStatus.MarketplacePending)
            {
                if (!InvoiceDeliveryGuardPolicy.BackgroundMayMove(invoice.Status, InvoiceStatus.MarketplacePending))
                    throw new JobProcessingException(JobExecutionResult.Blocked(InvoiceDeliveryGuardPolicy.InvoiceNotDeliverableCode,
                        $"Fatura {invoice.Status} durumunda; pazaryeri teyidi bu durumdan yeniden başlatılmadı."));
                invoice.Status = InvoiceStatus.MarketplacePending;
                invoice.UpdatedAt = timeProvider.GetUtcNow();
                invoice.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
            }
            return await ConfirmDelivery(tenantId, invoice, package, state, correlationId, cancellationToken);
        }
        if (state?.Status == "FAILED" && oneTimeAuthorization is null)
            throw new JobProcessingException(JobExecutionResult.Blocked("DELIVERY_ALREADY_FAILED", "Önceki fatura bağlantısı teslimi kalıcı olarak reddedildi; yeni dış işlem başlatılmadı."));
        if (state?.Status == "FAILED" && oneTimeAuthorization is not null
            && !OneTimeInvoiceDeliveryPolicy.IsSafePriorFailure(state.Status, state.ErrorCode, state.ExternalReference))
            throw new JobProcessingException(JobExecutionResult.Blocked("ONE_TIME_INVOICE_PRIOR_ATTEMPT_UNSAFE", "Önceki teslim sonucu tek seferlik yeniden gönderim için güvenli değil."));
        if (state?.Status == "STARTED" && oneTimeAuthorization is null)
        {
            // A crash after persisting STARTED may have happened either before
            // or after the remote request. Treat it as uncertain and reconcile
            // by read only; never send a second write from this state.
            AppendDeliveryHistory(state, "UNKNOWN", state.ExternalReference, "DELIVERY_ATTEMPT_INTERRUPTED", timeProvider.GetUtcNow());
            await db.SaveChangesAsync(cancellationToken);
        }
        if (state?.Status is "UNKNOWN" or "STARTED")
        {
            if (string.Equals(platformCode, "SHOPIFY", StringComparison.OrdinalIgnoreCase))
            {
                var unknownPermanentUrl = await DeliveredLinkAsync(tenantId, invoice.Id, state, cancellationToken);
                var orderGid = ShopifyOrderGid(order?.ExternalOrderId);
                var liveReadback = await marketplace.QueryDeliveryAsync(
                    Context(tenantId, package.ConnectionId, correlationId, $"delivery-recovery-read:{invoice.Id:N}"),
                    new(state.ExternalReference ?? package.ExternalPackageId, order?.OrderNumber, orderGid, invoice.InvoiceNumber, unknownPermanentUrl, LookupFor(order?.OrderedAt, order?.LastRemoteModifiedAt, order?.StoreFrontCode, package)),
                    cancellationToken);
                if (!liveReadback.IsSuccess) throw JobProcessingException.FromAdapter(liveReadback.Error!);
                if (HasExactDeliveryProof(liveReadback.Value!, invoice.InvoiceNumber, await InvoiceDeliveredLinks.OwnAsync(db, tenantId, invoice.Id, cancellationToken)))
                {
                    AppendDeliveryHistory(state, "CONFIRMED", liveReadback.Value!.ExternalReference, null, timeProvider.GetUtcNow());
                    await SetInvoiceDeliveryOutcome(tenantId, invoice, cancellationToken);
                    await db.SaveChangesAsync(cancellationToken);
                    return true;
                }
                if (MarketplaceInvoiceStatePolicy.FromRemote(liveReadback.Value!.RawStatus) == MarketplaceInvoiceStatus.NotInvoiced)
                {
                    AppendDeliveryHistory(state, "RETRYABLE_FAILURE", state.ExternalReference, "REMOTE_NOT_INVOICED", timeProvider.GetUtcNow());
                    await db.SaveChangesAsync(cancellationToken);
                }
                else
                {
                    invoice.Status = InvoiceStatus.ManualReview;
                    invoice.LastErrorCode = "REMOTE_INVOICE_NUMBER_MISMATCH";
                    invoice.UpdatedAt = timeProvider.GetUtcNow();
                    invoice.BumpVersion();
                    AppendDeliveryHistory(state, "UNKNOWN", state.ExternalReference, invoice.LastErrorCode, timeProvider.GetUtcNow());
                    await db.SaveChangesAsync(cancellationToken);
                    throw new JobProcessingException(JobExecutionResult.ManualReview(invoice.LastErrorCode, "Shopify'da bu mali faturayla eşleşen iki metafield doğrulanamadı. Belirsiz yazma otomatik tekrarlanmadı."));
                }
            }
            if (string.Equals(platformCode, "HEPSIBURADA", StringComparison.OrdinalIgnoreCase))
            {
                var liveReadback = await marketplace.QueryDeliveryAsync(
                    Context(tenantId, package.ConnectionId, correlationId, $"delivery-recovery-read:{invoice.Id:N}"),
                    new(package.ExternalPackageId, order?.OrderNumber, Lookup: LookupFor(order?.OrderedAt, order?.LastRemoteModifiedAt, order?.StoreFrontCode, package)),
                    cancellationToken);
                if (!liveReadback.IsSuccess)
                    throw JobProcessingException.FromAdapter(liveReadback.Error!);

                // Hepsiburada exposes hasInvoice on order detail. Refresh the
                // decision from this live read instead of waiting for an order
                // stream that may not update MarketplaceInvoiceObservedAt.
                package.MarketplaceInvoiceStatus = MarketplaceInvoiceStatePolicy.FromRemote(liveReadback.Value!.RawStatus);
                package.MarketplaceInvoiceRawStatus = liveReadback.Value.RawStatus;
                var readAt = timeProvider.GetUtcNow();
                MarketplaceInvoiceReferenceHistoryRecorder.RecordPreviousReferences(
                    db, package, liveReadback.Value.VerifiedInvoiceNumber, liveReadback.Value.VerifiedInvoiceLink,
                    readAt, "DELIVERY_RECOVERY_READBACK");
                package.MarketplaceInvoiceNumber = liveReadback.Value.VerifiedInvoiceNumber;
                package.MarketplaceInvoiceUrl = liveReadback.Value.VerifiedInvoiceLink;
                package.MarketplaceInvoiceObservedAt = readAt;
                package.UpdatedAt = readAt;
                package.BumpVersion();

                // The package was read empty right before the link was sent and Hepsiburada accepted the request, so an
                // invoice it shows afterwards is this one; its read shows only that an invoice exists, never its number,
                // which made every such delivery a "different invoice number" for manual review.
                if (InvoiceDeliveryRecoveryPolicy.ConfirmsAcceptedHepsiburadaAttemptReadback(
                        state.Status,
                        state.ErrorCode,
                        package.MarketplaceInvoiceStatus,
                        package.MarketplaceInvoiceObservedAt,
                        state.UpdatedAt))
                {
                    var confirmedAt = timeProvider.GetUtcNow();
                    AppendDeliveryHistory(state, "CONFIRMED", liveReadback.Value.ExternalReference ?? package.ExternalPackageId, null, confirmedAt);
                    await SetInvoiceDeliveryOutcome(tenantId, invoice, cancellationToken, confirmedAt);
                    await db.SaveChangesAsync(cancellationToken);
                    return true;
                }
            }

            var recovery = InvoiceDeliveryRecoveryPolicy.Decide(
                package.MarketplaceInvoiceStatus,
                package.MarketplaceInvoiceNumber,
                invoice.InvoiceNumber,
                package.MarketplaceInvoiceObservedAt,
                state.UpdatedAt);
            switch (recovery)
            {
                case InvoiceDeliveryRecoveryAction.ConfirmDelivery:
                    AppendDeliveryHistory(state, "CONFIRMED", state.ExternalReference ?? package.ExternalPackageId, null, timeProvider.GetUtcNow());
                    await SetInvoiceDeliveryOutcome(tenantId, invoice, cancellationToken);
                    await db.SaveChangesAsync(cancellationToken);
                    return true;
                case InvoiceDeliveryRecoveryAction.RetryDelivery when oneTimeAuthorization is null:
                    if (!manualDeliveryRetry && InvoiceDeliveryRecoveryPolicy.ShouldStopAfterRemoteFailures(
                        platformCode,
                        await db.MarketplaceDeliveries.AsNoTracking().CountAsync(
                            attempt => attempt.TenantId == tenantId
                                && attempt.InvoiceId == invoice.Id
                                && attempt.PackageId == package.Id
                                && attempt.ErrorCode == "HEPSIBURADA_REMOTE_ERROR",
                            cancellationToken)))
                    {
                        const string errorCode = "HEPSIBURADA_INVOICE_DELIVERY_REPEATED_500";
                        AppendDeliveryHistory(state, "FAILED", state.ExternalReference, errorCode, timeProvider.GetUtcNow());
                        invoice.Status = InvoiceStatus.ManualReview;
                        invoice.LastErrorCode = errorCode;
                        invoice.UpdatedAt = timeProvider.GetUtcNow();
                        invoice.BumpVersion();
                        await db.SaveChangesAsync(cancellationToken);
                        throw new JobProcessingException(JobExecutionResult.ManualReview(
                            errorCode,
                            "Hepsiburada faturayı üç veya daha fazla kez HTTP 500 ile reddetti. Siparişte fatura görünmediği doğrudan doğrulandı; yeni otomatik gönderim durduruldu."));
                    }
                    AppendDeliveryHistory(state, "RETRYABLE_FAILURE", state.ExternalReference, "REMOTE_NOT_INVOICED", timeProvider.GetUtcNow());
                    invoice.Status = InvoiceStatus.MarketplacePending;
                    invoice.LastErrorCode = null;
                    invoice.UpdatedAt = timeProvider.GetUtcNow();
                    invoice.BumpVersion();
                    await db.SaveChangesAsync(cancellationToken);
                    break;
                case InvoiceDeliveryRecoveryAction.RetryDelivery:
                    throw new JobProcessingException(JobExecutionResult.ManualReview("ONE_TIME_INVOICE_DELIVERY_ALREADY_ATTEMPTED", "Tek seferlik gönderim belirsiz sonuçlandı; uzlaştırma yeni dış gönderim izni olmadan ikinci kez çalıştırılmadı."));
                case InvoiceDeliveryRecoveryAction.StopRejected:
                    AppendDeliveryHistory(state, "FAILED", state.ExternalReference, "REMOTE_INVOICE_REJECTED", timeProvider.GetUtcNow());
                    invoice.Status = InvoiceStatus.MarketplaceFailed;
                    invoice.LastErrorCode = "REMOTE_INVOICE_REJECTED";
                    invoice.UpdatedAt = timeProvider.GetUtcNow();
                    invoice.BumpVersion();
                    await db.SaveChangesAsync(cancellationToken);
                    throw new JobProcessingException(JobExecutionResult.Blocked("REMOTE_INVOICE_REJECTED", "Pazaryeri bu fatura bağlantısını reddetti; yeniden gönderim yapılmadı."));
                case InvoiceDeliveryRecoveryAction.ManualReview:
                    invoice.LastErrorCode = "REMOTE_INVOICE_NUMBER_MISMATCH";
                    invoice.UpdatedAt = timeProvider.GetUtcNow();
                    invoice.BumpVersion();
                    await db.SaveChangesAsync(cancellationToken);
                    throw new JobProcessingException(JobExecutionResult.ManualReview("REMOTE_INVOICE_NUMBER_MISMATCH", "Pazaryerinde başka bir fatura numarası görünüyor; kayıt tamamlanmadan önce incelenmeli."));
                default:
                    throw new JobProcessingException(JobExecutionResult.Retry("DELIVERY_RESULT_UNKNOWN", "Belirsiz fatura gönderiminden sonra siparişin güncel fatura durumu bekleniyor; yeni dış istek yapılmadı.", TimeSpan.FromMinutes(2), state.ExternalIdempotencyKey));
            }
        }

        // A package the seller marked as holding an uploaded invoice gets no link: on Pazarama a new link replaces the
        // seller's own upload, and no marketplace read can tell that the order already holds one.
        if (MarketplaceInvoiceStatePolicy.IsManuallyUploaded(package.ManualInvoiceStatus))
        {
            invoice.Status = InvoiceStatus.ManualReview;
            invoice.LastErrorCode = "PLATFORM_INVOICE_ALREADY_PRESENT";
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            throw new JobProcessingException(JobExecutionResult.ManualReview(invoice.LastErrorCode,
                "Sipariş fatura yüklendi olarak işaretlenmiş. Üzerine yazılmadı ve yeni belge gönderilmedi."));
        }

        // Each delivery is gated by a fresh read immediately before the write.
        // A previous precheck (including the one before fiscal submission) is
        // not sufficient because the marketplace may have changed meanwhile.
        var beforeDelivery = await marketplace.QueryDeliveryAsync(
            Context(tenantId, package.ConnectionId, correlationId, $"delivery-precheck:{invoice.Id:N}:{package.Id:N}", IntegrationOperation.Automatic),
            new(package.ExternalPackageId, order?.OrderNumber, ShopifyOrderGid(order?.ExternalOrderId), Lookup: LookupFor(order?.OrderedAt, order?.LastRemoteModifiedAt, order?.StoreFrontCode, package)),
            cancellationToken);
        if (!beforeDelivery.IsSuccess)
        {
            // Hepsiburada left the invoice information out on some lines of the order: whether the package already holds
            // an invoice is unknown, so no link is sent and the invoice waits for the owner with the reason.
            if (beforeDelivery.Error!.Code == HepsiburadaInvoiceInfoPolicy.LineInvoiceInfoMissingCode)
            {
                invoice.Status = InvoiceStatus.ManualReview;
                invoice.LastErrorCode = HepsiburadaInvoiceInfoPolicy.LineInvoiceInfoMissingCode;
                invoice.UpdatedAt = timeProvider.GetUtcNow();
                invoice.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
                throw new JobProcessingException(JobExecutionResult.ManualReview(HepsiburadaInvoiceInfoPolicy.LineInvoiceInfoMissingCode, HepsiburadaInvoiceInfoPolicy.Message));
            }
            invoice.Status = InvoiceStatus.MarketplacePending;
            invoice.LastErrorCode = "MARKETPLACE_INVOICE_PRECHECK_FAILED";
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            throw JobProcessingException.FromAdapter(beforeDelivery.Error!);
        }

        var latestMarketplaceInvoice = beforeDelivery.Value!;
        var observedAt = timeProvider.GetUtcNow();
        var unverified = MarketplaceInvoiceStatePolicy.IsUnverified(latestMarketplaceInvoice.RawStatus);
        // The seller reopened the package after a cancelled invoice (n11, Pazarama, PTT AVM): the invoice it shows is
        // that cancelled one's link, which this delivery replaces.
        var reopened = MarketplaceInvoiceReopen.Overrides(package, await MarketplaceInvoiceReopen.ReopenedPackageIdsAsync(db, tenantId, [package.Id], cancellationToken));
        if (unverified)
        {
            // n11 / PTT AVM cannot show a seller-panel invoice: the package keeps its state, and a link is sent only
            // while nothing local (an observed invoice or a hand-set "uploaded") says the order already holds one.
            if (MarketplaceInvoiceStatePolicy.UnverifiedReadShowsInvoice(package.MarketplaceInvoiceStatus, package.ManualInvoiceStatus) && !reopened)
            {
                invoice.Status = InvoiceStatus.ManualReview;
                invoice.LastErrorCode = "PLATFORM_INVOICE_ALREADY_PRESENT";
                invoice.UpdatedAt = observedAt;
                invoice.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
                throw new JobProcessingException(JobExecutionResult.ManualReview(invoice.LastErrorCode,
                    "Siparişte pazaryeri faturası var veya fatura yüklendi olarak işaretlenmiş. Üzerine yazılmadı ve yeni belge gönderilmedi."));
            }
        }
        else
        {
            var explicitlyNotInvoiced = MarketplaceInvoiceStatePolicy.FromRemote(
                latestMarketplaceInvoice.RawStatus,
                invoiceNumber: latestMarketplaceInvoice.VerifiedInvoiceNumber,
                invoiceUrl: latestMarketplaceInvoice.VerifiedInvoiceLink) == MarketplaceInvoiceStatus.NotInvoiced;
            package.MarketplaceInvoiceRawStatus = latestMarketplaceInvoice.RawStatus;
            package.MarketplaceInvoiceStatus = MarketplaceInvoiceStatePolicy.FromRemote(
                latestMarketplaceInvoice.RawStatus,
                invoiceNumber: latestMarketplaceInvoice.VerifiedInvoiceNumber,
                invoiceUrl: latestMarketplaceInvoice.VerifiedInvoiceLink);
            var latestReferences = explicitlyNotInvoiced
                ? (InvoiceNumber: (string?)null, InvoiceUrl: (string?)null)
                : MarketplaceInvoiceStatePolicy.MergeReferences(
                    package.MarketplaceInvoiceNumber,
                    package.MarketplaceInvoiceUrl,
                    latestMarketplaceInvoice.VerifiedInvoiceNumber,
                    latestMarketplaceInvoice.VerifiedInvoiceLink,
                    latestMarketplaceInvoice.ReferencesAreAuthoritative);
            MarketplaceInvoiceReferenceHistoryRecorder.RecordPreviousReferences(
                db, package, latestReferences.InvoiceNumber, latestReferences.InvoiceUrl, observedAt, "DELIVERY_PRECHECK");
            package.MarketplaceInvoiceNumber = latestReferences.InvoiceNumber;
            package.MarketplaceInvoiceUrl = latestReferences.InvoiceUrl;
            package.MarketplaceInvoiceObservedAt = observedAt;
            package.UpdatedAt = observedAt;
            package.BumpVersion();

            if (!explicitlyNotInvoiced)
            {
                // Any link the panel stored for this invoice is its own: E-Faturam's URL or the panel link, whichever
                // an earlier delivery (or the seller) put there.
                if (HasExactDeliveryProof(latestMarketplaceInvoice, invoice.InvoiceNumber, await InvoiceDeliveredLinks.OwnAsync(db, tenantId, invoice.Id, cancellationToken)))
                {
                    state ??= new MarketplaceDeliveryState
                    {
                        Id = Guid.CreateVersion7(),
                        TenantId = tenantId,
                        InvoiceId = invoice.Id,
                        ConnectionId = package.ConnectionId,
                        PackageId = package.Id,
                        AttemptNumber = 0,
                        ExternalIdempotencyKey = $"delivery:{invoice.Id:N}:{package.Id:N}",
                        RequestHash = Hash($"remote-proof:{invoice.Id:N}:{package.Id:N}:{invoice.InvoiceNumber}:{permanentUrl}"),
                        DeliveryType = "LINK",
                        Status = "UNKNOWN",
                        ExternalReference = package.ExternalPackageId,
                        CreatedAt = observedAt,
                        UpdatedAt = observedAt,
                        Version = 1
                    };
                    if (db.Entry(state).State == EntityState.Detached) db.MarketplaceDeliveryStates.Add(state);
                    AppendDeliveryHistory(state, "CONFIRMED", latestMarketplaceInvoice.ExternalReference, null, observedAt);
                    await SetInvoiceDeliveryOutcome(tenantId, invoice, cancellationToken, observedAt);
                    await db.SaveChangesAsync(cancellationToken);
                    return true;
                }

                var presentButDifferent = package.MarketplaceInvoiceStatus is MarketplaceInvoiceStatus.Invoiced or MarketplaceInvoiceStatus.Received;
                // The invoice shown is the cancelled one's link on a reopened package. PTT AVM's read (IsInvoice per line)
                // cannot tell a second link from the first and its answer to one is not documented, so the seller puts
                // the new link in place in the seller panel; nothing is sent.
                if (reopened && presentButDifferent && !MarketplaceInvoiceReopenPolicy.ApiReplacesLink(platformCode))
                {
                    invoice.Status = InvoiceStatus.ManualReview;
                    invoice.LastErrorCode = MarketplaceInvoiceReopenPolicy.PttAvmManualReplacementCode;
                    invoice.UpdatedAt = observedAt;
                    invoice.BumpVersion();
                    await db.SaveChangesAsync(cancellationToken);
                    throw new JobProcessingException(JobExecutionResult.ManualReview(invoice.LastErrorCode, MarketplaceInvoiceReopenPolicy.PttAvmManualReplacementMessage));
                }
                invoice.Status = InvoiceStatus.ManualReview;
                invoice.LastErrorCode = presentButDifferent ? "PLATFORM_INVOICE_ALREADY_PRESENT" : "PLATFORM_INVOICE_STATUS_NOT_CLEAR";
                invoice.UpdatedAt = observedAt;
                invoice.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
                throw new JobProcessingException(JobExecutionResult.ManualReview(invoice.LastErrorCode,
                    presentButDifferent
                        ? "Pazaryerinde mevcut fatura veya farklı bir belge bulundu. Üzerine yazılmadı ve yeni belge gönderilmedi."
                        : "Pazaryeri açık bir 'fatura yok' cevabı vermedi. Güvenli iletim için işlem durduruldu."));
            }
        }

        await db.SaveChangesAsync(cancellationToken);

        // E-Faturam's URL missing or unusable: nothing is sent and the panel link is not put in its place. The invoice
        // shows why and the owner's Tekrar Gönder (or the Panel setting) sends it again.
        if (providerLinkChosen && MarketplaceInvoiceLinkPolicy.ProviderLinkRejection(platformCode, permanentUrl) is { } rejection)
        {
            if (InvoiceDeliveryGuardPolicy.BackgroundMayMove(invoice.Status, InvoiceStatus.MarketplaceFailed)) invoice.Status = InvoiceStatus.MarketplaceFailed;
            invoice.LastErrorCode = rejection.Code;
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            throw new JobProcessingException(JobExecutionResult.Blocked(rejection.Code, rejection.Message));
        }
        if (string.IsNullOrWhiteSpace(permanentUrl) || !Uri.TryCreate(permanentUrl, UriKind.Absolute, out var link) || link.Scheme != Uri.UriSchemeHttps) return false;

        var deliveryPayload = new Dictionary<string, object?>
        {
            ["shipmentPackageId"] = package.ExternalPackageId,
            ["invoiceLink"] = link.AbsoluteUri,
            ["invoiceDateTime"] = invoice.IssuedAt?.ToUnixTimeMilliseconds(),
            ["invoiceNumber"] = invoice.InvoiceNumber,
            ["micro"] = order is not null && NeedsMicroExportInvoiceFields(platformCode, order.StoreFrontCode, order.CustomerSnapshotJson)
        };
        if (string.Equals(platformCode, "HEPSIBURADA", StringComparison.OrdinalIgnoreCase))
        {
            deliveryPayload["arrangementDate"] = invoice.IssuedAt?.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
            deliveryPayload["contentType"] = permanentDocument?.MimeType;
            deliveryPayload["orderNumber"] = order?.OrderNumber;
        }
        if (string.Equals(platformCode, "SHOPIFY", StringComparison.OrdinalIgnoreCase))
            deliveryPayload["shopifyOrderId"] = ShopifyOrderGid(order?.ExternalOrderId);
        if (string.Equals(platformCode, "N11", StringComparison.OrdinalIgnoreCase))
            deliveryPayload["orderNumber"] = order?.OrderNumber;
        // Pazarama attaches the link to the order by its GUID, which the order snapshot keeps.
        if (string.Equals(platformCode, "PAZARAMA", StringComparison.OrdinalIgnoreCase))
        {
            deliveryPayload["orderNumber"] = order?.OrderNumber;
            deliveryPayload["pazaramaOrderId"] = PazaramaOrderId(order?.CustomerSnapshotJson);
        }
        // PTT AVM attaches the invoice to order lines: the LineItemId of every line not cancelled.
        if (string.Equals(platformCode, "PTTAVM", StringComparison.OrdinalIgnoreCase))
        {
            deliveryPayload["orderNumber"] = order?.OrderNumber;
            deliveryPayload["lineItemIds"] = await db.OrderLines.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.OrderId == package.OrderId && x.OrderedQuantity > x.CancelledQuantity)
                .OrderBy(x => x.ExternalLineId)
                .Select(x => x.ExternalLineId)
                .ToListAsync(cancellationToken);
        }
        var payload = JsonSerializer.Serialize(deliveryPayload);
        // The delivery is keyed by its identity (invoice, package, invoice number), not by its payload: the latest document
        // link, the customer snapshot and the package's current lines change between attempts of the same delivery, and a
        // payload hash turned every such retry into DELIVERY_RETRY_PAYLOAD_CHANGED.
        var requestHash = Hash(InvoiceMarketplaceRetryPolicy.DeliveryIdentity(invoice.Id, package.ExternalPackageId, invoice.InvoiceNumber));
        if (state is not null && !string.Equals(state.RequestHash, requestHash, StringComparison.Ordinal))
        {
            // A state written before the identity key holds its payload's hash: the same payload is the same delivery.
            var legacySamePayload = string.Equals(state.RequestHash, Hash(payload), StringComparison.Ordinal);
            // REVOKED means a read-back proved the platform does not hold the invoice, so sending again cannot duplicate it.
            var adopt = legacySamePayload
                || state.Status == "REVOKED"
                || ownerRetryAfterIdentityChange
                || state.Status == "FAILED" && oneTimeAuthorization is not null
                    && OneTimeInvoiceDeliveryPolicy.IsAuthorizedStageDocument(order?.OrderNumber, invoice.Id);
            if (!adopt)
            {
                // Another invoice number or package is on record for this delivery. Nothing is sent; the invoice shows
                // the stop (it no longer waits silently) and only the owner's "Tekrar Dene" sends it under the new identity.
                invoice.Status = InvoiceStatus.ManualReview;
                invoice.LastErrorCode = InvoiceMarketplaceRetryPolicy.DeliveryIdentityChanged;
                invoice.UpdatedAt = timeProvider.GetUtcNow();
                invoice.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
                throw new JobProcessingException(JobExecutionResult.ManualReview(InvoiceMarketplaceRetryPolicy.DeliveryIdentityChanged,
                    "Bu paket için daha önce başka bir fatura numarası veya paketle teslim kaydı var; fatura bağlantısı gönderilmedi. Pazaryeri panelinde kontrol edip faturadan Tekrar Dene ile gönderebilirsiniz."));
            }
            state.RequestHash = requestHash;
            state.UpdatedAt = timeProvider.GetUtcNow();
            await db.SaveChangesAsync(cancellationToken);
        }

        var environments = await db.PlatformConnections.AsNoTracking()
            .Where(connection => connection.TenantId == tenantId && (connection.Id == invoice.ProviderConnectionId || connection.Id == package.ConnectionId))
            .Select(connection => new { connection.Id, connection.Environment })
            .ToDictionaryAsync(connection => connection.Id, connection => connection.Environment, cancellationToken);
        environments.TryGetValue(invoice.ProviderConnectionId, out var providerEnvironment);
        environments.TryGetValue(package.ConnectionId, out var marketplaceEnvironment);
        if (!InvoiceDeliveryEnvironmentPolicy.IsCompatible(providerEnvironment, marketplaceEnvironment)
            && !(oneTimeAuthorization is not null
                && providerEnvironment == "STAGE" && marketplaceEnvironment == "PRODUCTION"
                && OneTimeInvoiceDeliveryPolicy.IsAuthorizedStageDocument(order?.OrderNumber, invoice.Id)))
        {
            invoice.Status = InvoiceStatus.ManualReview;
            invoice.LastErrorCode = InvoiceDeliveryEnvironmentPolicy.MismatchErrorCode;
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            throw new JobProcessingException(JobExecutionResult.Blocked(
                InvoiceDeliveryEnvironmentPolicy.MismatchErrorCode,
                InvoiceDeliveryEnvironmentPolicy.DescribeMismatch(providerEnvironment, marketplaceEnvironment)));
        }

        var now = timeProvider.GetUtcNow();
        if (state is null)
        {
            state = new MarketplaceDeliveryState
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                InvoiceId = invoice.Id,
                ConnectionId = package.ConnectionId,
                PackageId = package.Id,
                ExternalIdempotencyKey = $"delivery:{invoice.Id:N}:{package.Id:N}",
                RequestHash = requestHash,
                DeliveryType = "LINK",
                Status = "STARTED",
                CreatedAt = now,
                UpdatedAt = now
            };
            db.MarketplaceDeliveryStates.Add(state);
        }

        // The link this delivery sends, kept with it: a resend, the confirmation and the Hepsiburada exchange re-send use
        // exactly this link whatever the setting says later.
        state.InvoiceLink = link.AbsoluteUri;
        var stateIsNew = db.Entry(state).State == EntityState.Added;
        var (statusBefore, errorBefore) = (state.Status, state.ErrorCode);
        AppendDeliveryHistory(state, "STARTED", null, null, now);
        await db.SaveChangesAsync(cancellationToken);

        // Scan 2 Dec 2026, SF-3: the invoice was checked from the row this job loaded at its start. The owner may have
        // asked to cancel it since; the cancellation marks the links to remove from the delivery records it finds. Read
        // after the STARTED record is saved, the invoice either still allows the delivery (and a cancellation from now
        // on finds STARTED and marks it) or no longer does, and nothing is sent: the record goes back to what it was.
        var currentStatus = await db.Invoices.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Id == invoice.Id)
            .Select(x => x.Status)
            .SingleAsync(cancellationToken);
        if (InvoiceDeliveryGuardPolicy.InvoiceBlocksDelivery(currentStatus))
        {
            if (stateIsNew) AppendDeliveryHistory(state, "FAILED", null, InvoiceDeliveryGuardPolicy.InvoiceNotDeliverableCode, timeProvider.GetUtcNow());
            else AppendDeliveryHistory(state, statusBefore, null, errorBefore, timeProvider.GetUtcNow());
            await db.SaveChangesAsync(CancellationToken.None);
            throw new JobProcessingException(JobExecutionResult.Blocked(InvoiceDeliveryGuardPolicy.InvoiceNotDeliverableCode,
                "Fatura bu iş çalışırken iptal sürecine girdi veya artık gönderilemez; pazaryerine fatura linki gönderilmedi."));
        }

        AdapterResult<InvoiceDeliveryResult> result;
        try
        {
            var context = Context(tenantId, package.ConnectionId, correlationId, state.ExternalIdempotencyKey,
                oneTimeAuthorization is null ? IntegrationOperation.Automatic : IntegrationOperation.Manual) with
            {
                IsAutomaticInvoiceMarketplaceDelivery = oneTimeAuthorization is null
            };
            if (oneTimeAuthorization is not null)
                context = context with
                {
                    IsOneTimeInvoiceDeliveryAuthorized = true,
                    OneTimeInvoiceDeliveryOrderNumber = oneTimeAuthorization.OrderNumber
                };
            result = await marketplace.DeliverAsync(context, new(package.ExternalPackageId, state.DeliveryType, payload, state.RequestHash, order?.StoreFrontCode), cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            AppendDeliveryHistory(state, "UNKNOWN", null, "DELIVERY_TIMEOUT", timeProvider.GetUtcNow());
            await db.SaveChangesAsync(CancellationToken.None);
            throw new JobProcessingException(JobExecutionResult.ManualReview("DELIVERY_TIMEOUT", "Fatura bağlantısı isteği zaman aşımına uğradı; aynı dış işlem anahtarıyla uzlaştırma yapılmadan yeniden gönderilmedi.", state.ExternalIdempotencyKey));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            AppendDeliveryHistory(state, "UNKNOWN", null, "DELIVERY_CANCELLED", timeProvider.GetUtcNow());
            await db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
        catch (Exception)
        {
            AppendDeliveryHistory(state, "UNKNOWN", null, "DELIVERY_RESULT_UNKNOWN", timeProvider.GetUtcNow());
            await db.SaveChangesAsync(CancellationToken.None);
            throw new JobProcessingException(JobExecutionResult.ManualReview("DELIVERY_RESULT_UNKNOWN", "Fatura bağlantısı sonucu kesinleşmedi; aynı dış işlem körlemesine tekrarlanmadı."));
        }

        // Review of 2 Dec 2026 (SF-3): the owner's cancellation may have begun, or even ended, while the link was on its
        // way; its link-removal pass may have looked at the delivery records before this one was saved. The send's outcome
        // is kept on this record alone (the invoice row is the cancellation's now) and, when the cancellation already
        // ended, this record is marked for link removal here, with its notice. A pending one marks it when it ends.
        var statusAfterSend = await db.Invoices.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Id == invoice.Id)
            .Select(x => x.Status)
            .SingleAsync(CancellationToken.None);
        if (InvoiceDeliveryGuardPolicy.InvoiceBlocksDelivery(statusAfterSend))
        {
            var refused = !result.IsSuccess && InvoiceDeliveryFailurePolicy.Classify(result.Error!.Class) != InvoiceDeliveryFailureDisposition.Unknown;
            AppendDeliveryHistory(state, result.IsSuccess ? "SUBMITTED" : refused ? "FAILED" : "UNKNOWN", result.Value?.ExternalReference, result.Error?.Code, timeProvider.GetUtcNow());
            await db.SaveChangesAsync(CancellationToken.None);
            if (statusAfterSend is InvoiceStatus.Cancelled or InvoiceStatus.CancelledLocal && !refused)
            {
                await InvoiceAdjustmentTracking.MarkLinkRevocationRequiredAsync(db, invoice, timeProvider.GetUtcNow(), CancellationToken.None);
                await db.SaveChangesAsync(CancellationToken.None);
            }
            throw new JobProcessingException(JobExecutionResult.Blocked(InvoiceDeliveryGuardPolicy.InvoiceNotDeliverableCode,
                "Fatura bağlantısı gönderilirken fatura iptal sürecine girdi; bağlantı pazaryerinde kaldıysa kaldırılması için işaretlendi."));
        }

        if (!result.IsSuccess)
        {
            var disposition = InvoiceDeliveryFailurePolicy.Classify(result.Error!.Class);
            if (disposition == InvoiceDeliveryFailureDisposition.Unknown)
            {
                AppendDeliveryHistory(state, "UNKNOWN", result.Value?.ExternalReference, result.Error.Code, timeProvider.GetUtcNow());
                invoice.Status = InvoiceStatus.MarketplacePending;
                invoice.LastErrorCode = result.Error.Code;
                invoice.UpdatedAt = timeProvider.GetUtcNow();
                invoice.BumpVersion();
                await db.SaveChangesAsync(CancellationToken.None);
                if (oneTimeAuthorization is not null)
                    throw new JobProcessingException(JobExecutionResult.ManualReview("DELIVERY_RESULT_UNKNOWN", "Tek seferlik fatura gönderiminin sonucu kesinleşmedi; aynı dış işlem körlemesine tekrarlanmadı.", result.Error.RemoteRequestId ?? state.ExternalIdempotencyKey));
                // n11, Pazarama, PTT AVM: the uncertain delivery goes to the automatic retry schedule (report item 11);
                // the five-minute recovery brings it back to SettleUncertainDeliveryAsync when it is due.
                // With its resends used up or the invoice past the 14-day window, no automatic try follows: the recovery
                // puts the invoice in review (scan 2 Dec 2026, SF-6), and the note says so.
                if (InvoiceDeliveryAutoRetryPolicy.RetriesUncertainDelivery(platformCode))
                    throw new JobProcessingException(InvoiceDeliveryAutoRetryPolicy.UncertainResendDue(invoice.DeliveryRetryAttempts, state.UpdatedAt, invoice.IssuedAt ?? invoice.CreatedAt, state.UpdatedAt) == InvoiceDeliveryAutoRetryPolicy.UncertainResend.Exhausted
                        ? JobExecutionResult.SuccessWithNote(InvoiceDeliveryAutoRetryPolicy.UncertainResendExhaustedCode,
                            "Fatura linkinin pazaryerine ulaşıp ulaşmadığı belirsiz; otomatik deneme hakkı veya süresi bittiği için yeniden gönderilmeyecek, fatura incelemeye alınacak. Pazaryeri panelini kontrol edip Tekrar Gönder ile gönderebilirsiniz.")
                        : JobExecutionResult.SuccessWithNote(InvoiceDeliveryAutoRetryPolicy.UncertainResendScheduledCode,
                            "Fatura linkinin pazaryerine ulaşıp ulaşmadığı belirsiz; otomatik tekrar deneme takvimine alındı."));
                throw new JobProcessingException(JobExecutionResult.Retry("DELIVERY_RESULT_UNKNOWN", "Pazaryerindeki fatura durumu okunana kadar yeniden denenecek; her denemeden önce sipariş durumu doğrulanır.", TimeSpan.FromMinutes(2), result.Error.RemoteRequestId ?? state.ExternalIdempotencyKey));
            }

            if (oneTimeAuthorization is not null && disposition == InvoiceDeliveryFailureDisposition.Retry)
            {
                AppendDeliveryHistory(state, "FAILED", result.Value?.ExternalReference, result.Error.Code, timeProvider.GetUtcNow());
                invoice.Status = InvoiceStatus.MarketplaceFailed;
                invoice.LastErrorCode = result.Error.Code;
                invoice.UpdatedAt = timeProvider.GetUtcNow();
                invoice.BumpVersion();
                await db.SaveChangesAsync(CancellationToken.None);
                throw new JobProcessingException(JobExecutionResult.Blocked("ONE_TIME_INVOICE_DELIVERY_FAILED", "Tek seferlik fatura iletimi reddedildi; ikinci bir dış istek otomatik olarak gönderilmedi."));
            }

            var status = disposition == InvoiceDeliveryFailureDisposition.Retry ? "RETRYABLE_FAILURE" : "FAILED";
            AppendDeliveryHistory(state, status, result.Value?.ExternalReference, result.Error.Code, timeProvider.GetUtcNow());
            invoice.Status = disposition == InvoiceDeliveryFailureDisposition.Retry ? InvoiceStatus.MarketplacePending : InvoiceStatus.MarketplaceFailed;
            invoice.LastErrorCode = result.Error.Code;
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            throw JobProcessingException.FromAdapter(result.Error!);
        }

        AppendDeliveryHistory(state, "SUBMITTED", result.Value?.ExternalReference, null, timeProvider.GetUtcNow());
        invoice.Status = InvoiceStatus.MarketplacePending;
        invoice.LastErrorCode = null;
        invoice.UpdatedAt = timeProvider.GetUtcNow();
        invoice.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        return await ConfirmDelivery(tenantId, invoice, package, state, correlationId, cancellationToken, result.Value);
    }

    private async Task<bool> IsValidOneTimeInvoiceDeliveryAsync(
        Guid tenantId,
        Guid jobConnectionId,
        Invoice invoice,
        ShipmentPackage package,
        string? orderNumber,
        OneTimeInvoiceDeliveryAuthorization authorization,
        MarketplaceDeliveryState? state,
        CancellationToken cancellationToken)
    {
        var reconcileAcceptedButDelayedReadback = OneTimeInvoiceDeliveryPolicy.IsAuthorizedStageDocument(orderNumber, invoice.Id)
            && invoice.Status is InvoiceStatus.MarketplacePending or InvoiceStatus.ManualReview
            && state?.Status == "UNKNOWN"
            && state.ErrorCode == InvoiceDeliveryRecoveryPolicy.HepsiburadaAcceptedButReadbackMissingErrorCode;
        if (!OneTimeInvoiceDeliveryPolicy.IsAuthorizedTarget(authorization.OrderNumber)
            || !string.Equals(authorization.OrderNumber, orderNumber, StringComparison.Ordinal)
            || !InvoiceMarketplaceRetryPolicy.CanRetryDelivery(invoice.Status, invoice.LastErrorCode) && !reconcileAcceptedButDelayedReadback
            || string.IsNullOrWhiteSpace(invoice.InvoiceNumber)
            || string.IsNullOrWhiteSpace(package.ExternalPackageId)
            || package.ConnectionId != jobConnectionId)
            return false;

        var destination = await db.PlatformConnections.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == package.ConnectionId, cancellationToken);
        if (destination is null
            || !string.Equals(destination.PlatformCode, "HEPSIBURADA", StringComparison.OrdinalIgnoreCase)
            || !IntegrationRuntimePolicy.IsProduction(destination)
            || !IntegrationRuntimePolicy.IsActive(destination))
            return false;

        var sourceJob = await db.IntegrationJobs.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == authorization.SourceJobId, cancellationToken);
        var hasPriorNoWriteAttempt = sourceJob is not null
            && (sourceJob.LastErrorCode == OneTimeInvoiceDeliveryPolicy.PriorNoWriteFailureCode
                || await db.JobAttempts.AsNoTracking().AnyAsync(x =>
                    x.TenantId == tenantId
                    && x.JobId == sourceJob.Id
                    && !x.Succeeded
                    && x.ErrorCode == OneTimeInvoiceDeliveryPolicy.PriorNoWriteFailureCode,
                    cancellationToken));
        if (sourceJob is null
            || sourceJob.JobType != InvoicingJobTypes.MarketplaceDelivery
            || sourceJob.ConnectionId != package.ConnectionId
            || sourceJob.Status is not (JobStatus.Blocked or JobStatus.ManualReview or JobStatus.Dead)
            || !OneTimeInvoiceDeliveryPolicy.IsEligibleSourceFailure(sourceJob.LastErrorCode, hasPriorNoWriteAttempt)
            || FindInvoiceId(sourceJob.PayloadJson) != invoice.Id)
            return false;

        if (state is not null)
            return OneTimeInvoiceDeliveryPolicy.IsSafePriorFailure(state.Status, state.ErrorCode, state.ExternalReference)
                || state.Status is "STARTED" or "UNKNOWN" or "SUBMITTED" or "CONFIRMATION_RETRYABLE" or "CONFIRMED";

        return !await db.MarketplaceDeliveries.AsNoTracking()
            .AnyAsync(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id && x.PackageId == package.Id, cancellationToken);
    }

    private static bool TryReadOneTimeInvoiceDeliveryAuthorization(string payloadJson, out OneTimeInvoiceDeliveryAuthorization? authorization)
    {
        authorization = null;
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            if (!document.RootElement.TryGetProperty("oneTimeInvoiceDelivery", out var value)) return true;
            if (value.ValueKind != JsonValueKind.Object
                || !value.TryGetProperty("orderNumber", out var orderNumber)
                || orderNumber.ValueKind != JsonValueKind.String
                || !value.TryGetProperty("sourceJobId", out var sourceJobId)
                || sourceJobId.ValueKind != JsonValueKind.String
                || !Guid.TryParse(sourceJobId.GetString(), out var parsedSourceJobId))
                return false;
            authorization = new OneTimeInvoiceDeliveryAuthorization(orderNumber.GetString()!, parsedSourceJobId);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static Guid? FindInvoiceId(string payloadJson)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return document.RootElement.TryGetProperty("invoiceId", out var value)
                && value.ValueKind == JsonValueKind.String
                && Guid.TryParse(value.GetString(), out var invoiceId)
                    ? invoiceId
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record OneTimeInvoiceDeliveryAuthorization(string OrderNumber, Guid SourceJobId);

    private async Task<MarketplaceDeliveryState?> LoadDeliveryState(Guid tenantId, Guid invoiceId, Guid packageId, CancellationToken cancellationToken)
    {
        var state = await db.MarketplaceDeliveryStates.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.InvoiceId == invoiceId && x.PackageId == packageId, cancellationToken);
        if (state is not null) return state;

        // Bootstrap existing append-only attempts without rewriting them. New
        // processing uses the separate mutable state row from this point on.
        var latest = await db.MarketplaceDeliveries.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.InvoiceId == invoiceId && x.PackageId == packageId)
            .OrderByDescending(x => x.AttemptNumber)
            .FirstOrDefaultAsync(cancellationToken);
        if (latest is null) return null;

        state = new MarketplaceDeliveryState
        {
            Id = Guid.CreateVersion7(),
            TenantId = latest.TenantId,
            InvoiceId = latest.InvoiceId,
            ConnectionId = latest.ConnectionId,
            PackageId = latest.PackageId,
            AttemptNumber = latest.AttemptNumber,
            ExternalIdempotencyKey = latest.ExternalIdempotencyKey ?? latest.IdempotencyKey,
            RequestHash = latest.RequestHash,
            DeliveryType = latest.DeliveryType,
            Status = latest.Status,
            ExternalReference = latest.ExternalReference,
            ErrorCode = latest.ErrorCode,
            CreatedAt = latest.CreatedAt,
            UpdatedAt = latest.CreatedAt,
            CompletedAt = latest.CompletedAt
        };
        db.MarketplaceDeliveryStates.Add(state);
        return state;
    }

    private static Guid? ReadPackageId(string payloadJson)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return document.RootElement.TryGetProperty("packageId", out var value)
                && value.ValueKind == JsonValueKind.String
                && Guid.TryParse(value.GetString(), out var packageId) ? packageId : null;
        }
        catch (JsonException) { return null; }
    }

    private async Task<PermanentInvoiceDocument?> LoadPermanentInvoiceDocumentAsync(Guid tenantId, Guid invoiceId, CancellationToken cancellationToken) =>
        await (from document in db.InvoiceDocuments.AsNoTracking()
               join asset in db.FileAssets.AsNoTracking() on new { document.TenantId, Id = document.FileAssetId } equals new { asset.TenantId, asset.Id }
               where document.TenantId == tenantId && document.InvoiceId == invoiceId && document.PermanentUrl != null
               orderby document.CreatedAt descending
               select new PermanentInvoiceDocument(document.PermanentUrl, asset.MimeType)).FirstOrDefaultAsync(cancellationToken);

    private async Task<string?> LoadPermanentInvoiceUrlAsync(Guid tenantId, Guid invoiceId, CancellationToken cancellationToken) =>
        (await LoadPermanentInvoiceDocumentAsync(tenantId, invoiceId, cancellationToken))?.PermanentUrl;

    // Report item 11. An uncertain delivery (UNKNOWN, or STARTED after a crash) on n11, Pazarama or PTT AVM. When it is
    // due (InvoiceDeliveryAutoRetryPolicy.UncertainResendDue; at once after the owner's "Tekrar Gönder"): PTT AVM reads
    // the order first and confirms the delivery when its lines say IsInvoice=true (the package was read without an
    // invoice right before the uncertain write); otherwise, and always on n11 and Pazarama, whose new link replaces the
    // earlier one, the state is reopened (RETRYABLE_FAILURE) and the job sends the stored link again under its usual
    // gates. Returns true when the read confirmed it; false when the job goes on to send. Before it is due, or once the
    // resends are used up, the job ends without writing (true, Finished with its note: the five-minute recovery looks
    // again; Tekrar Gönder stays).
    // Only the issued invoice's stored link is ever sent; no invoice is issued here.
    private async Task<bool> SettleUncertainDeliveryAsync(Guid tenantId, Invoice invoice, ShipmentPackage package, MarketplaceDeliveryState state, string platformCode,
        string? orderNumber, DateTimeOffset? orderedAt, DateTimeOffset? lastRemoteModifiedAt, string? storeFrontCode, string correlationId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var ownerAsked = string.Equals(state.ErrorCode, InvoiceDeliveryAutoRetryPolicy.OwnerRetryCode, StringComparison.Ordinal);
        if (!ownerAsked)
        {
            switch (InvoiceDeliveryAutoRetryPolicy.UncertainResendDue(invoice.DeliveryRetryAttempts, state.UpdatedAt, invoice.IssuedAt ?? invoice.CreatedAt, now))
            {
                case InvoiceDeliveryAutoRetryPolicy.UncertainResend.Wait:
                    return Finished(InvoiceDeliveryAutoRetryPolicy.UncertainResendScheduledCode,
                        "Fatura linkinin pazaryerine ulaşıp ulaşmadığı belirsiz; otomatik tekrar deneme takvimine alındı, zamanı gelince yeniden gönderilecek.");
                case InvoiceDeliveryAutoRetryPolicy.UncertainResend.Exhausted:
                    return Finished(InvoiceDeliveryAutoRetryPolicy.UncertainResendExhaustedCode,
                        "Belirsiz fatura iletimi için otomatik denemeler bitti; pazaryeri panelini kontrol edip faturadan Tekrar Gönder ile gönderebilirsiniz.");
            }
        }
        if (string.Equals(platformCode, "PTTAVM", StringComparison.OrdinalIgnoreCase))
        {
            var read = await marketplace.QueryDeliveryAsync(
                Context(tenantId, package.ConnectionId, correlationId, $"delivery-recovery-read:{invoice.Id:N}"),
                new(package.ExternalPackageId, orderNumber, Lookup: LookupFor(orderedAt, lastRemoteModifiedAt, storeFrontCode, package)),
                cancellationToken);
            if (!read.IsSuccess) throw JobProcessingException.FromAdapter(read.Error!);
            if (MarketplaceInvoiceStatePolicy.FromRemote(read.Value!.RawStatus) == MarketplaceInvoiceStatus.Invoiced)
            {
                AppendDeliveryHistory(state, "CONFIRMED", read.Value.ExternalReference ?? state.ExternalReference ?? package.ExternalPackageId, null, now);
                await SetInvoiceDeliveryOutcome(tenantId, invoice, cancellationToken, now);
                await db.SaveChangesAsync(cancellationToken);
                return true;
            }
        }
        if (!ownerAsked) InvoiceDeliveryRetryReader.RecordAutomaticAttempt(invoice, now);
        AppendDeliveryHistory(state, "RETRYABLE_FAILURE", state.ExternalReference, InvoiceDeliveryAutoRetryPolicy.UncertainResendCode, now);
        invoice.Status = InvoiceStatus.MarketplacePending;
        invoice.UpdatedAt = now;
        invoice.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        return false;
    }

    // The order's date, last change and storefront and the package's last status time, for the marketplace read.
    private static PackageLookup? LookupFor(DateTimeOffset? orderedAt, DateTimeOffset? lastModifiedAt, string? storeFrontCode, ShipmentPackage? package) =>
        orderedAt is null ? null : new PackageLookup(package?.StatusOccurredAt, new OrderLookupHint(orderedAt, lastModifiedAt, storeFrontCode), InvoiceOnly: true);

    private static ExternalInvoiceDeliveryReference WithLookup(ExternalInvoiceDeliveryReference reference, Order? order, ShipmentPackage? package) =>
        reference with { Lookup = LookupFor(order?.OrderedAt, order?.LastRemoteModifiedAt, order?.StoreFrontCode, package) };

    private static string? ShopifyOrderGid(string? externalOrderId)
    {
        if (string.IsNullOrWhiteSpace(externalOrderId)) return null;
        if (externalOrderId.StartsWith("gid://shopify/Order/", StringComparison.Ordinal)) return externalOrderId;
        return long.TryParse(externalOrderId, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _)
            ? $"gid://shopify/Order/{externalOrderId}"
            : null;
    }

    private static bool HasExactDeliveryProof(InvoiceDeliveryStatus status, string? invoiceNumber, string? invoiceLink) =>
        InvoiceDeliveryProofPolicy.HasExactProof(status, invoiceNumber, invoiceLink);

    private static bool HasExactDeliveryProof(InvoiceDeliveryStatus status, string? invoiceNumber, IReadOnlyCollection<string> ownInvoiceLinks) =>
        InvoiceDeliveryProofPolicy.HasExactProof(status, invoiceNumber, ownInvoiceLinks);

    // The link one delivery carried: the one it recorded, else (recorded before 17 Nov 2026) the latest document's.
    private async Task<string?> DeliveredLinkAsync(Guid tenantId, Guid invoiceId, MarketplaceDeliveryState? state, CancellationToken cancellationToken) =>
        state?.InvoiceLink ?? await LoadPermanentInvoiceUrlAsync(tenantId, invoiceId, cancellationToken);

    private sealed record PermanentInvoiceDocument(string? PermanentUrl, string? MimeType);

    private MarketplaceDelivery AppendDeliveryHistory(MarketplaceDeliveryState state, string status, string? externalReference, string? errorCode, DateTimeOffset now) =>
        InvoiceAdjustmentTracking.AppendDeliveryHistory(db, state, status, externalReference, errorCode, now);

    private async Task<bool> ConfirmDelivery(Guid tenantId, Invoice invoice, ShipmentPackage package, MarketplaceDeliveryState state, string correlationId, CancellationToken cancellationToken, InvoiceDeliveryResult? submittedResult = null)
    {
        if (string.IsNullOrWhiteSpace(state.ExternalReference))
            throw new JobProcessingException(JobExecutionResult.ManualReview("DELIVERY_REFERENCE_MISSING", "Gönderilmiş fatura bağlantısı için uzak referans bulunamadı."));

        var order = await db.Orders.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == package.OrderId).Select(x => new { x.OrderNumber, x.ExternalOrderId, x.OrderedAt, x.LastRemoteModifiedAt, x.StoreFrontCode }).SingleOrDefaultAsync(cancellationToken);
        var permanentUrl = await DeliveredLinkAsync(tenantId, invoice.Id, state, cancellationToken);
        if (submittedResult?.SameAttemptVerified == true
            && string.Equals(submittedResult.VerifiedInvoiceNumber, invoice.InvoiceNumber, StringComparison.Ordinal)
            && string.Equals(submittedResult.VerifiedInvoiceLink, permanentUrl, StringComparison.Ordinal))
        {
            RecordConfirmedDelivery(package, invoice.InvoiceNumber, permanentUrl, timeProvider.GetUtcNow());
            AppendDeliveryHistory(state, "CONFIRMED", submittedResult.ExternalReference, null, timeProvider.GetUtcNow());
            await SetInvoiceDeliveryOutcome(tenantId, invoice, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }

        var confirmation = await marketplace.QueryDeliveryAsync(
            Context(tenantId, package.ConnectionId, correlationId, $"delivery-confirm:{state.Id:N}"),
            new(state.ExternalReference, order?.OrderNumber, ShopifyOrderGid(order?.ExternalOrderId), invoice.InvoiceNumber, permanentUrl, LookupFor(order?.OrderedAt, order?.LastRemoteModifiedAt, order?.StoreFrontCode, package)),
            cancellationToken);
        if (!confirmation.IsSuccess)
        {
            if (confirmation.Error!.Class == AdapterErrorClass.NotSupported)
            {
                // Some marketplaces expose definitive invoice state through order
                // package invoiceStatus/webhook flow, not a delivery query.
                // Do not fail the job or mark the invoice complete here.
                AppendDeliveryHistory(state, "SUBMITTED", state.ExternalReference, null, timeProvider.GetUtcNow());
                invoice.Status = InvoiceStatus.MarketplacePending;
                invoice.LastErrorCode = null;
                invoice.UpdatedAt = timeProvider.GetUtcNow();
                invoice.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
                return true;
            }
            AppendDeliveryHistory(state, "CONFIRMATION_RETRYABLE", state.ExternalReference, confirmation.Error.Code, timeProvider.GetUtcNow());
            invoice.LastErrorCode = confirmation.Error.Code;
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            throw JobProcessingException.FromAdapter(confirmation.Error);
        }

        var deliveryStatus = NormalizeRemoteStatus(confirmation.Value!.RawStatus);
        if (deliveryStatus == "INVOICE_MISMATCH")
        {
            invoice.Status = InvoiceStatus.ManualReview;
            invoice.LastErrorCode = "REMOTE_INVOICE_NUMBER_MISMATCH";
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            AppendDeliveryHistory(state, "UNKNOWN", state.ExternalReference, invoice.LastErrorCode, timeProvider.GetUtcNow());
            await db.SaveChangesAsync(cancellationToken);
            throw new JobProcessingException(JobExecutionResult.ManualReview(invoice.LastErrorCode, "Pazaryerindeki fatura metafield'ları başka bir fatura gösteriyor; mevcut değerlerin üzerine yazılmadı."));
        }
        if (!confirmation.Value.IsTerminal || deliveryStatus is "NOT_INVOICED" or MarketplaceInvoiceStatePolicy.Unverified)
        {
            AppendDeliveryHistory(state, "CONFIRMATION_RETRYABLE", state.ExternalReference, null, timeProvider.GetUtcNow());
            invoice.LastErrorCode = null;
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            throw new JobProcessingException(JobExecutionResult.Retry("DELIVERY_REMOTE_PENDING", "Fatura bağlantısı pazaryerinde işlenmeye devam ediyor.", TimeSpan.FromMinutes(2), state.ExternalReference));
        }
        if (!AcceptedDeliveryStatuses.Contains(deliveryStatus))
        {
            var errorCode = $"REMOTE_{deliveryStatus}";
            AppendDeliveryHistory(state, "FAILED", state.ExternalReference, errorCode, timeProvider.GetUtcNow());
            invoice.Status = InvoiceStatus.MarketplaceFailed;
            invoice.LastErrorCode = errorCode;
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            throw new JobProcessingException(JobExecutionResult.Blocked(errorCode, "Pazaryeri fatura bağlantısı teslimini reddetti.", state.ExternalReference));
        }

        if (!HasExactDeliveryProof(confirmation.Value, invoice.InvoiceNumber, await InvoiceDeliveredLinks.OwnAsync(db, tenantId, invoice.Id, cancellationToken)))
        {
            invoice.Status = InvoiceStatus.ManualReview;
            invoice.LastErrorCode = "DELIVERY_PROOF_MISSING";
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            AppendDeliveryHistory(state, "UNKNOWN", state.ExternalReference, invoice.LastErrorCode, timeProvider.GetUtcNow());
            await db.SaveChangesAsync(cancellationToken);
            throw new JobProcessingException(JobExecutionResult.ManualReview(invoice.LastErrorCode, "Pazaryeri yalnızca genel bir 'faturalı' durumu döndürdü; bu mali faturayla eşleşen numara veya bağlantı doğrulanamadı."));
        }

        RecordConfirmedDelivery(package, invoice.InvoiceNumber, permanentUrl, timeProvider.GetUtcNow());
        AppendDeliveryHistory(state, "CONFIRMED", state.ExternalReference, null, timeProvider.GetUtcNow());
        await SetInvoiceDeliveryOutcome(tenantId, invoice, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    // A delivery proven for this exact invoice is itself the marketplace invoice state: the package shows it at once
    // instead of waiting for the next order read (n11 and PTT AVM read back only invoices sent through the API).
    private void RecordConfirmedDelivery(ShipmentPackage package, string? invoiceNumber, string? invoiceLink, DateTimeOffset at)
    {
        // A hand-set "Fatura Bekliyor" (a package reopened after a cancelled invoice) is answered by this invoice.
        if (string.Equals(package.ManualInvoiceStatus, "PENDING", StringComparison.OrdinalIgnoreCase))
        {
            package.ManualInvoiceStatus = null;
            package.UpdatedAt = at;
            package.BumpVersion();
        }
        if (package.MarketplaceInvoiceStatus == MarketplaceInvoiceStatus.Invoiced) return;
        MarketplaceInvoiceReferenceHistoryRecorder.RecordPreviousReferences(db, package, invoiceNumber, invoiceLink, at, "DELIVERY_CONFIRMED");
        package.MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Invoiced;
        package.MarketplaceInvoiceRawStatus = "INVOICED";
        package.MarketplaceInvoiceNumber = invoiceNumber;
        package.MarketplaceInvoiceUrl = invoiceLink;
        package.MarketplaceInvoiceObservedAt = at;
        package.UpdatedAt = at;
        package.BumpVersion();
    }

    private async Task SetInvoiceDeliveryOutcome(Guid tenantId, Invoice invoice, CancellationToken cancellationToken, DateTimeOffset? at = null)
    {
        var packageIds = invoice.PackageId is { } packageId
            ? new[] { packageId }
            // The packages the delivery targets: one a resend or a split replaced is not waited for.
            : await DeliveryTargetPackages(db, tenantId, invoice).Select(item => item.Id).ToArrayAsync(cancellationToken);
        var persistedStates = await db.MarketplaceDeliveryStates
            .Where(state => state.TenantId == tenantId && state.InvoiceId == invoice.Id && state.PackageId != null && packageIds.Contains(state.PackageId.Value))
            .ToListAsync(cancellationToken);
        var deliveryStates = persistedStates.Concat(db.ChangeTracker.Entries<MarketplaceDeliveryState>()
            .Where(entry => (entry.State == EntityState.Added || entry.State == EntityState.Modified) && entry.Entity.TenantId == tenantId
                && entry.Entity.InvoiceId == invoice.Id && entry.Entity.PackageId.HasValue && packageIds.Contains(entry.Entity.PackageId.Value))
            .Select(entry => entry.Entity)).DistinctBy(state => state.Id).ToArray();
        var confirmedPackageIds = deliveryStates.Where(state => state.Status == "CONFIRMED" && state.PackageId.HasValue)
            .Select(state => state.PackageId!.Value).ToHashSet();
        var completed = MarketplaceInvoiceDeliveryEvidencePolicy.AllTargetsConfirmed(packageIds, confirmedPackageIds);
        var next = InvoiceDeliveryGuardPolicy.OutcomeStatus(invoice.Status, completed, !string.IsNullOrWhiteSpace(invoice.ExternalReference));
        if (next is null)
        {
            // The invoice left delivery while this job ran (cancelled, being cancelled, refused or to be adjusted): its
            // status stays. A link just confirmed for a cancelled invoice is queued for removal like the earlier ones.
            if (invoice.Status == InvoiceStatus.Cancelled)
                await InvoiceAdjustmentTracking.MarkLinkRevocationRequiredAsync(db, invoice, at ?? timeProvider.GetUtcNow(), cancellationToken);
            return;
        }
        invoice.Status = next.Value;
        invoice.LastErrorCode = null;
        invoice.UpdatedAt = at ?? timeProvider.GetUtcNow();
        invoice.BumpVersion();
    }

    // The delivery's "micro" mark (Trendyol then requires a GİB-format number): a micro export by the one rule
    // (MicroExportRule), or an order whose kind is unknown; an order no longer found keeps the domestic form, as before.
    private static bool NeedsMicroExportInvoiceFields(string? platformCode, string? storeFrontCode, string? customerSnapshotJson) =>
        InvoiceIssuePolicy.NeedsMicroExportInvoiceFields(MicroExportRule.Classify(platformCode, storeFrontCode, customerSnapshotJson));

    private async Task<bool> FetchDocument(Guid tenantId, Guid connectionId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        var invoice = await FindInvoice(tenantId, payloadJson, cancellationToken);
        if (invoice is null || invoice.ProviderConnectionId != connectionId || string.IsNullOrWhiteSpace(invoice.ExternalReference))
            return Rejected("INVOICE_NOT_AT_PROVIDER", "Fatura bulunamadı, başka bir e-Fatura bağlantısına ait ya da sağlayıcıda kaydı yok; belge okunmadı.");
        // A fetch started by the delivery retry (InvoiceDeliveryAutoRetryPolicy) carries its attempt's key; the
        // delivery after the document is keyed by it, so an earlier "after-document" job does not block it.
        var retryKey = InvoiceDeliveryRetryReader.ReadRetryKey(payloadJson);
        var result = await provider.GetDocumentAsync(Context(tenantId, connectionId, correlationId, $"document:{invoice.Id:N}"), new(invoice.ExternalReference, invoice.EttnUuid, invoice.InvoiceType), "PDF", cancellationToken);
        // An invoice in the owner's review keeps the reason it waits for; the document is still stored.
        var inReview = invoice.Status == InvoiceStatus.ManualReview;
        if (!result.IsSuccess) { if (!inReview) invoice.LastErrorCode = result.Error!.Code; invoice.UpdatedAt = timeProvider.GetUtcNow(); invoice.BumpVersion(); await db.SaveChangesAsync(cancellationToken); throw JobProcessingException.FromAdapter(result.Error!); }
        var document = result.Value!; var hash = Convert.ToHexString(SHA256.HashData(document.Content));
        var existing = await db.InvoiceDocuments.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id && x.DocumentType == document.DocumentKind && x.Sha256 == hash, cancellationToken);
        if (existing is not null)
        {
            existing.PermanentUrl ??= document.PermanentUrl; if (!inReview) invoice.LastErrorCode = null; invoice.UpdatedAt = timeProvider.GetUtcNow(); invoice.BumpVersion();
            await QueueMarketplaceDeliveryAfterDocument(tenantId, invoice, existing.PermanentUrl, correlationId, cancellationToken, retryKey);
            await db.SaveChangesAsync(cancellationToken); return true;
        }
        await using var content = new MemoryStream(document.Content, writable: false); var assetId = Guid.CreateVersion7(); var stored = await files.SaveAsync(tenantId, $"{assetId:N}-{Path.GetFileName(document.FileName)}", document.MimeType, content, document.Content.LongLength, cancellationToken);
        db.FileAssets.Add(new FileAsset { Id = assetId, TenantId = tenantId, Classification = "INVOICE_DOCUMENT", RelativePath = stored, OriginalNameSafe = Path.GetFileName(document.FileName), MimeType = document.MimeType, SizeBytes = document.Content.LongLength, Sha256 = hash, Status = "ACTIVE", CreatedAt = timeProvider.GetUtcNow() });
        db.InvoiceDocuments.Add(new InvoiceDocument { Id = Guid.CreateVersion7(), TenantId = tenantId, InvoiceId = invoice.Id, DocumentType = document.DocumentKind, FileAssetId = assetId, Sha256 = hash, ExternalDocumentId = document.ExternalDocumentId, PermanentUrl = document.PermanentUrl, CreatedAt = timeProvider.GetUtcNow() });
        if (!inReview) invoice.LastErrorCode = null;
        invoice.UpdatedAt = timeProvider.GetUtcNow(); invoice.BumpVersion();
        await QueueMarketplaceDeliveryAfterDocument(tenantId, invoice, document.PermanentUrl, correlationId, cancellationToken, retryKey);
        await db.SaveChangesAsync(cancellationToken); return true;
    }

    private async Task QueueMarketplaceDeliveryAfterDocument(Guid tenantId, Invoice invoice, string? permanentUrl, string correlationId, CancellationToken cancellationToken, string retryKey = "")
    {
        // Only an accepted invoice is delivered; any other status (cancelled, in review...) has its own path. A retry
        // also delivers one whose earlier delivery failed (MarketplaceFailed) or sent nothing (MarketplacePending without
        // a delivery state, InvoiceDeliveryRetryReader), never one in review or being cancelled.
        var retrying = !string.IsNullOrEmpty(retryKey);
        if (!(invoice.Status == InvoiceStatus.Accepted || retrying && invoice.Status is InvoiceStatus.MarketplaceFailed or InvoiceStatus.MarketplacePending)) return;
        var packages = await DeliveryTargetPackages(db, tenantId, invoice).ToListAsync(cancellationToken);
        var marketplaceConnectionIds = packages.Select(item => item.ConnectionId).Distinct().ToArray();
        if (marketplaceConnectionIds.Length == 0)
        {
            RecordAutomaticDeliverySkip(invoice, InvoiceMarketplaceAutoDeliveryPolicy.PackageMissingCode);
            return;
        }
        if (marketplaceConnectionIds.Length > 1)
        {
            invoice.Status = InvoiceStatus.ManualReview;
            invoice.LastErrorCode = "INVOICE_PACKAGE_CONNECTION_MISMATCH";
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            return;
        }
        var marketplaceConnectionId = marketplaceConnectionIds[0];
        var environments = await db.PlatformConnections.AsNoTracking()
            .Where(connection => connection.TenantId == tenantId && (connection.Id == invoice.ProviderConnectionId || connection.Id == marketplaceConnectionId))
            .Select(connection => new { connection.Id, connection.Environment })
            .ToDictionaryAsync(connection => connection.Id, connection => connection.Environment, cancellationToken);
        environments.TryGetValue(invoice.ProviderConnectionId, out var providerEnvironment);
        environments.TryGetValue(marketplaceConnectionId, out var marketplaceEnvironment);
        if (!InvoiceDeliveryEnvironmentPolicy.IsCompatible(providerEnvironment, marketplaceEnvironment))
        {
            invoice.Status = InvoiceStatus.ManualReview;
            invoice.LastErrorCode = InvoiceDeliveryEnvironmentPolicy.MismatchErrorCode;
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            return;
        }
        // Every marketplace with a delivery adapter is gated the same way (InvoiceMarketplaceAutoDeliveryPolicy). The
        // hand-kept INVOICE_DELIVER capability record no longer gates it: a stale "Unknown" (n11 after a credential
        // rotation) silently kept issued invoices off the marketplace.
        var marketplaceConnection = await db.PlatformConnections.AsNoTracking()
            .SingleOrDefaultAsync(connection => connection.TenantId == tenantId && connection.Id == marketplaceConnectionId, cancellationToken);
        var skip = marketplaceConnection is null
            ? InvoiceMarketplaceAutoDeliveryPolicy.ConnectionNotLiveCode
            : InvoiceMarketplaceAutoDeliveryPolicy.SkipReason(
                marketplaceConnection.PlatformCode,
                marketplaceConnection.Status,
                marketplaceConnection.Environment,
                marketplaceConnection.SettingsJson,
                configuration.GetValue<bool>("FeatureFlags:ExternalWrites"),
                configuration.GetValue<bool>("FeatureFlags:InvoiceMarketplaceDeliveryWrites"),
                !string.IsNullOrWhiteSpace(permanentUrl),
                await ShopifyWriteScopeVerifiedAsync(tenantId, marketplaceConnection, cancellationToken));
        if ((skip = await WriteGateShadowHooks.InvoiceQueueAsync(db, configuration, tenantId, marketplaceConnection, skip, cancellationToken)) is not null)
        {
            RecordAutomaticDeliverySkip(invoice, skip);
            return;
        }
        await EnqueueAutomaticJob(tenantId, marketplaceConnectionId, invoice.Id, InvoicingJobTypes.MarketplaceDelivery, retrying ? $"after-document:{retryKey}" : "after-document", correlationId, cancellationToken);
    }

    // The invoice stays Accepted; the code tells the invoice screen (and the orders list, IssuedInvoiceNotOnPlatform)
    // that it was not sent to the marketplace and why. A later delivery clears it.
    private void RecordAutomaticDeliverySkip(Invoice invoice, string code)
    {
        invoice.LastErrorCode = code;
        invoice.UpdatedAt = timeProvider.GetUtcNow();
        invoice.BumpVersion();
    }

    // Shopify takes the invoice only with the write_orders scope its connection test recorded; the adapter checks the same.
    private async Task<bool> ShopifyWriteScopeVerifiedAsync(Guid tenantId, PlatformConnection? connection, CancellationToken cancellationToken)
    {
        if (connection is null || !string.Equals(connection.PlatformCode, "SHOPIFY", StringComparison.OrdinalIgnoreCase)) return false;
        var evidence = await db.PlatformCapabilities.AsNoTracking()
            .Where(item => item.TenantId == tenantId && item.ConnectionId == connection.Id && item.Code == InvoicingCapabilities.InvoiceDeliver)
            .ToListAsync(cancellationToken);
        return evidence.Count == 1 && CapabilityEvidencePolicy.IsVerifiedWriteCapability(evidence[0], connection, InvoicingCapabilities.InvoiceDeliver);
    }

    private async Task<bool> StageCapabilityProbe(Guid tenantId, Guid connectionId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        var invoice = await FindInvoice(tenantId, payloadJson, cancellationToken);
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId && x.PlatformCode == "TRENDYOL_EFATURAM", cancellationToken);
        if (invoice is null || connection is null || !string.Equals(connection.Environment, "STAGE", StringComparison.OrdinalIgnoreCase) || invoice.ProviderConnectionId != connectionId || invoice.InvoiceType != "EARSIVFATURA") return false;
        if (!string.Equals(connection.ExternalStoreId, "Ravencia - Ravencia", StringComparison.Ordinal))
            throw new JobProcessingException(JobExecutionResult.Blocked("STAGE_INVOICE_FIXTURE_REQUIRED", "Canary yalnız sabitlenmiş E-Faturam Stage test hesabında çalışır."));
        if (invoice.Status == InvoiceStatus.Submitting && string.IsNullOrWhiteSpace(invoice.ExternalReference)) await Unchecked(Submit(tenantId, connectionId, payloadJson, correlationId, cancellationToken, true));
        invoice = await FindInvoice(tenantId, payloadJson, cancellationToken);
        if (invoice is null) return false;
        if (invoice.Status == InvoiceStatus.Submitted) await Unchecked(Reconcile(tenantId, connectionId, payloadJson, correlationId, cancellationToken));
        invoice = await FindInvoice(tenantId, payloadJson, cancellationToken);
        if (invoice is null || invoice.Status != InvoiceStatus.Accepted) return false;
        if (!await db.InvoiceDocuments.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id && x.DocumentType == "PDF", cancellationToken)) await Unchecked(FetchDocument(tenantId, connectionId, payloadJson, correlationId, cancellationToken));
        var checksum = await db.InvoiceDocuments.AsNoTracking().Where(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id && x.DocumentType == "PDF").OrderByDescending(x => x.CreatedAt).Select(x => x.Sha256).FirstOrDefaultAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(checksum)) return false;
        var now = timeProvider.GetUtcNow();
        foreach (var code in new[] { InvoicingCapabilities.InvoiceSubmit, InvoicingCapabilities.InvoiceStatusRead, InvoicingCapabilities.InvoiceDocumentRead })
        {
            var capability = await db.PlatformCapabilities.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Code == code, cancellationToken);
            if (capability is null) continue;
            capability.SupportLevel = CapabilitySupportLevel.Supported;
            capability.SourceUrl = code == InvoicingCapabilities.InvoiceSubmit ? "https://developers.trendyolefaturam.com/OpenApi/eAr%C5%9Fiv/create-e-archive" : code == InvoicingCapabilities.InvoiceStatusRead ? "https://developers.trendyolefaturam.com/OpenApi/eAr%C5%9Fiv/get-e-archive-status" : "https://developers.trendyolefaturam.com/OpenApi/Di%C4%9Fer/get-permanent-document-download-url";
            capability.SourceVersion = "1.0.0"; capability.Environment = connection.Environment; capability.StoreScope = connection.ExternalStoreId;
            capability.EvidenceNote = $"Auditli Stage Test Order E-Arşiv canary submit/status/PDF zinciri başarıyla doğrulandı; private fixture SHA-256 kaydedildi.";
            capability.FixtureChecksum = checksum; capability.VerifiedAt = now; capability.BumpVersion();
            db.AuditLogs.Add(new AuditLog { TenantId = tenantId, Action = "EFATURAM_STAGE_CAPABILITY_PROBE_SUCCEEDED", TargetType = "PlatformCapability", TargetId = capability.Id.ToString("D"), Reason = $"{code}:invoice:{invoice.Id:D}", CorrelationId = correlationId, CreatedAt = now });
        }
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    private async Task<bool> ScanDue(Guid tenantId, CancellationToken cancellationToken)
    {
        // DueAt is the issuing deadline (delivery + InvoiceDueDays), so only sale invoices the provider does not hold yet are overdue.
        var now = timeProvider.GetUtcNow();
        await FillMissingIssueDeadlines(tenantId, cancellationToken);
        var due = await db.Invoices.AsNoTracking().Where(x => x.TenantId == tenantId && x.SequencePurpose == "SALE" && x.ExternalReference == null && x.DueAt != null && x.DueAt < now && x.Status != InvoiceStatus.Cancelled && x.Status != InvoiceStatus.CancelledLocal && x.Status != InvoiceStatus.Rejected).Select(x => x.Id).ToListAsync(cancellationToken);
        foreach (var invoiceId in due)
        {
            var key = $"invoice-due:{invoiceId:N}"; var issue = await db.OperationalIssues.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.DedupeKey == key, cancellationToken);
            if (issue is null) db.OperationalIssues.Add(new OperationalIssue { Id = Guid.CreateVersion7(), TenantId = tenantId, DedupeKey = key, Code = "INVOICE_DUE_REVIEW", Summary = "Vadesi geçen fatura manuel inceleme bekliyor.", Status = IssueStatus.Open, FirstSeenAt = now, LastSeenAt = now, OccurrenceCount = 1 });
            else { issue.LastSeenAt = now; issue.OccurrenceCount++; }
        }
        await InvoiceAdjustmentTracking.FlagAdjustmentsAsync(db, tenantId, now, cancellationToken);
        await QueuePendingMarketplaceDeliveryRecovery(tenantId, now, cancellationToken);
        await QueueDeliveryRetries(tenantId, now, cancellationToken);
        await QueueRejectedReplacementWatch(tenantId, now, cancellationToken);
        await CloseDeliveryJobsSettledElsewhere(tenantId, now, cancellationToken);
        // Catch-up for the cancel paths: stopped delivery jobs of an invoice cancelled for good close here too.
        await InvoiceDeliveryJobHygiene.CloseStoppedJobsOfCancelledInvoicesAsync(db, tenantId, null, now, "invoice-due-scan", cancellationToken);
        await db.SaveChangesAsync(cancellationToken); return true;
    }

    // B14A-05 (second review): a refused invoice (29 / 405) the owner replaced is read once a day (one INVOICE_RECONCILE
    // per Istanbul day, a status read only, never a write) for InvoiceProviderRejectionPolicy.RejectedReplacementWatch
    // after its replacement, then no more. A read that is neither refused nor cancelled raises the owner's alarm
    // (Reconcile, RejectedNowAcceptedCode) and ends the watch, as a cancelled read does.
    // Third review: the watch is chosen from the durable fact, the owner's replacement audit record within the window (in
    // the query), never from the record's error column. A day whose read failed is read again the next day (a failed
    // read does not change a refused record, Reconcile); a read still running is not doubled; and when the reads of
    // RejectedWatchUnreadableDays days in a row failed, the owner is told once (a notice, its operational issue the marker).
    private async Task QueueRejectedReplacementWatch(Guid tenantId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var since = now - InvoiceProviderRejectionPolicy.RejectedReplacementWatch;
        var replacedTargets = await db.AuditLogs.AsNoTracking()
            .Where(log => log.TenantId == tenantId && log.Action == InvoiceProviderRejectionPolicy.ReplacedAuditAction && log.CreatedAt >= since && log.TargetId != null)
            .Select(log => log.TargetId!)
            .Distinct()
            .ToListAsync(cancellationToken);
        var replacedIds = replacedTargets.Select(target => Guid.TryParse(target, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).ToList();
        if (replacedIds.Count == 0) return;
        var candidates = await db.Invoices.AsNoTracking()
            .Where(x => x.TenantId == tenantId && replacedIds.Contains(x.Id) && x.Status == InvoiceStatus.Rejected && x.SequencePurpose == "REPLACED" && x.ExternalReference != null)
            .Select(x => new { x.Id, x.OrderId, x.ProviderConnectionId, x.ExternalReference })
            .ToListAsync(cancellationToken);
        var day = now.ToOffset(TurkeyClock.Offset).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        foreach (var candidate in candidates)
        {
            var prefix = $"{InvoicingJobTypes.InvoiceReconcile}:{candidate.Id}:rejected-watch:";
            var recent = await db.IntegrationJobs.AsNoTracking()
                .Where(job => job.TenantId == tenantId && job.JobType == InvoicingJobTypes.InvoiceReconcile && job.JobDedupKey.StartsWith(prefix))
                .OrderByDescending(job => job.CreatedAt)
                .Select(job => job.Status)
                .Take(InvoiceProviderRejectionPolicy.RejectedWatchUnreadableDays)
                .ToListAsync(cancellationToken);
            if (recent.Count > 0 && recent[0] is JobStatus.Pending or JobStatus.Leased or JobStatus.RetryScheduled) continue;
            if (recent.Count == InvoiceProviderRejectionPolicy.RejectedWatchUnreadableDays && recent.All(status => status != JobStatus.Succeeded))
                await TellOwnerRejectedWatchUnreadable(tenantId, candidate.Id, candidate.OrderId, candidate.ExternalReference, now);
            var dedup = $"{prefix}{day}";
            if (await Jobs.JobEnqueuer.KeyTakenAsync(db, tenantId, InvoicingJobTypes.InvoiceReconcile, dedup, cancellationToken)) continue;
            Jobs.JobEnqueuer.Add(db, new IntegrationJobRequest(tenantId, candidate.ProviderConnectionId, InvoicingJobTypes.InvoiceReconcile,
                JsonSerializer.Serialize(new { invoiceId = candidate.Id }), dedup, $"rejected-watch:{candidate.Id:N}:{day}", now)
            { Priority = JobPriorityPolicy.For(InvoicingJobTypes.InvoiceReconcile, userInitiated: false) });
        }
    }

    // Once per record: its operational issue is the marker (and stays listed), the bell notice says it.
    private async Task TellOwnerRejectedWatchUnreadable(Guid tenantId, Guid invoiceId, Guid orderId, string? externalReference, DateTimeOffset now)
    {
        var key = $"invoice-rejected-watch-unreadable:{invoiceId:N}";
        if (await db.OperationalIssues.AsNoTracking().AnyAsync(issue => issue.TenantId == tenantId && issue.DedupeKey == key)) return;
        db.OperationalIssues.Add(new OperationalIssue
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            DedupeKey = key,
            Code = InvoiceProviderRejectionPolicy.RejectedWatchUnreadableCode,
            Summary = "Yerine yenisi kesilen, E-Faturam'ın reddettiği bir faturanın günlük durum okuması üst üste yapılamadı.",
            Status = IssueStatus.Open,
            FirstSeenAt = now,
            LastSeenAt = now,
            OccurrenceCount = 1
        });
        await db.SaveChangesAsync();
        await InvoiceProblemNotices.RecordAsync(db, [new InvoiceProblemNotices.Change(tenantId, invoiceId, orderId, InvoiceProblemNoticePolicy.State.ResultUnknown,
            InvoiceStatus.Rejected, InvoiceProviderRejectionPolicy.RejectedWatchUnreadableCode, externalReference, [])]);
    }

    public const string DeliverySettledElsewhereCode = "INVOICE_DELIVERY_CONFIRMED_BY_ANOTHER_JOB";
    // The draft's code for an order that holds a manual invoice document (CreateDraftAsync), reused when a refused invoice
    // reads as accepted after one was added (B14A-05 third review).
    public const string ManualDocumentPresentCode = "MANUAL_INVOICE_DOCUMENT_ALREADY_EXISTS";

    // A delivery job that stopped for review (or gave up) while another job of the same invoice confirmed the
    // delivery has nothing left to do: it is closed here instead of waiting for an operator. Only targets whose
    // delivery state is CONFIRMED count (the job's package, or every package of an invoice-level job). The stopped
    // jobs are read newest first, a page at a time, so a backlog of older unsettled ones cannot keep new ones open;
    // each closed job raises its "jobs" event so the job screens show it closed.
    private async Task CloseDeliveryJobsSettledElsewhere(Guid tenantId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        const int pageSize = 200;
        const int maximumPages = 10;
        var since = now.AddDays(-30);
        // Waiting jobs of an invoice that went to review, was cancelled or got its delivery confirmed by any path (a
        // marketplace read, another job) are closed too; the job run closes them at once, this catches the rest.
        var waitingInvoiceIds = (await db.IntegrationJobs.AsNoTracking()
                .Where(job => job.TenantId == tenantId && job.JobType == InvoicingJobTypes.MarketplaceDelivery
                    && (job.Status == JobStatus.Pending || job.Status == JobStatus.RetryScheduled))
                .OrderBy(job => job.CreatedAt)
                .Select(job => job.PayloadJson)
                .Take(500)
                .ToListAsync(cancellationToken))
            .Select(payload => DeliveryJobTarget(payload)?.InvoiceId)
            .OfType<Guid>()
            .Distinct()
            .ToList();
        foreach (var invoiceId in waitingInvoiceIds)
            await InvoiceDeliveryJobHygiene.CloseWaitingJobsAsync(db, tenantId, invoiceId, now, cancellationToken);
        (DateTimeOffset CreatedAt, Guid Id)? before = null;
        for (var page = 0; page < maximumPages; page++)
        {
            var query = db.IntegrationJobs
                .Where(job => job.TenantId == tenantId && job.JobType == InvoicingJobTypes.MarketplaceDelivery
                    && (job.Status == JobStatus.ManualReview || job.Status == JobStatus.Blocked || job.Status == JobStatus.Dead)
                    && job.CreatedAt >= since);
            if (before is { } position)
                query = query.Where(job => job.CreatedAt < position.CreatedAt || job.CreatedAt == position.CreatedAt && job.Id.CompareTo(position.Id) < 0);
            var stopped = await query.OrderByDescending(job => job.CreatedAt).ThenByDescending(job => job.Id).Take(pageSize).ToListAsync(cancellationToken);
            if (stopped.Count == 0) return;
            await CloseSettledDeliveryJobs(tenantId, stopped, now, cancellationToken);
            if (stopped.Count < pageSize) return;
            before = (stopped[^1].CreatedAt, stopped[^1].Id);
        }
    }

    private async Task CloseSettledDeliveryJobs(Guid tenantId, List<IntegrationJob> stopped, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var targets = stopped.Select(job => (Job: job, Target: DeliveryJobTarget(job.PayloadJson))).Where(x => x.Target is not null).ToList();
        var invoiceIds = targets.Select(x => x.Target!.Value.InvoiceId).Distinct().ToArray();
        var states = (await db.MarketplaceDeliveryStates.AsNoTracking()
                .Where(state => state.TenantId == tenantId && invoiceIds.Contains(state.InvoiceId))
                .Select(state => new { state.InvoiceId, state.PackageId, state.Status }).ToListAsync(cancellationToken))
            .ToLookup(state => state.InvoiceId);
        foreach (var (job, target) in targets)
        {
            var invoiceStates = states[target!.Value.InvoiceId].ToList();
            var settled = target.Value.PackageId is { } packageId
                ? invoiceStates.Any(state => state.PackageId == packageId && state.Status == "CONFIRMED")
                : invoiceStates.Count > 0 && invoiceStates.All(state => state.Status == "CONFIRMED");
            if (!settled) continue;
            Jobs.JobStateMachine.Cancel(db, job, now, DeliverySettledElsewhereCode, "Fatura pazaryerine başka bir işle iletildi ve doğrulandı; bu iş otomatik kapatıldı.", Jobs.JobEvent.Publish);
        }
    }

    internal static bool DeliveryJobCoversPackage(string payloadJson, Guid packageId) =>
        DeliveryJobTarget(payloadJson) is not { } target || target.PackageId is null || target.PackageId == packageId;

    internal static (Guid InvoiceId, Guid? PackageId)? DeliveryJobTarget(string payloadJson)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            var root = document.RootElement;
            if (!root.TryGetProperty("invoiceId", out var invoice) || !invoice.TryGetGuid(out var invoiceId)) return null;
            Guid? packageId = root.TryGetProperty("packageId", out var package) && package.ValueKind == JsonValueKind.String && package.TryGetGuid(out var parsed) ? parsed : null;
            return (invoiceId, packageId);
        }
        catch (JsonException) { return null; }
    }

    // A draft made before its packages were delivered has no issuing deadline; once a package is delivered the deadline
    // is set here (only DueAt: it is derived, so the invoice's version and the operator's If-Match stay as they are).
    private async Task FillMissingIssueDeadlines(Guid tenantId, CancellationToken cancellationToken)
    {
        var open = await db.Invoices.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.SequencePurpose == "SALE" && x.ExternalReference == null && x.DueAt == null
                && x.Status != InvoiceStatus.Cancelled && x.Status != InvoiceStatus.CancelledLocal && x.Status != InvoiceStatus.Rejected)
            .Select(x => new { x.Id, x.OrderId, x.PackageId }).ToListAsync(cancellationToken);
        if (open.Count == 0) return;
        var orderIds = open.Select(x => x.OrderId).Distinct().ToArray();
        var packages = (await db.ShipmentPackages.AsNoTracking()
                .Where(x => x.TenantId == tenantId && orderIds.Contains(x.OrderId) && x.Status != ShipmentPackageStatus.Cancelled)
                .Select(x => new { x.Id, x.OrderId, x.Status, x.StatusOccurredAt }).ToListAsync(cancellationToken))
            .ToLookup(x => x.OrderId);
        foreach (var invoice in open)
        {
            var dueAt = InvoicingBillingService.InvoiceIssueDueAt(packages[invoice.OrderId]
                .Where(x => invoice.PackageId == null || x.Id == invoice.PackageId)
                .Select(x => (x.Status, x.StatusOccurredAt)));
            if (dueAt is null) continue;
            await db.Invoices.Where(x => x.TenantId == tenantId && x.Id == invoice.Id && x.DueAt == null)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.DueAt, dueAt), cancellationToken);
        }
    }

    private async Task QueuePendingMarketplaceDeliveryRecovery(Guid tenantId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!IntegrationRuntimePolicy.AllowsAutomaticInvoiceMarketplaceDeliveryQueue(
                configuration.GetValue<bool>("FeatureFlags:ExternalWrites"),
                configuration.GetValue<bool>("FeatureFlags:InvoiceMarketplaceDeliveryWrites"))) return;

        var deliveryPlatforms = InvoiceMarketplaceAutoDeliveryPolicy.DeliveryPlatformCodes;
        var candidates = await (from state in db.MarketplaceDeliveryStates.AsNoTracking()
                                join invoice in db.Invoices.AsNoTracking()
                                    on new { state.TenantId, Id = state.InvoiceId } equals new { invoice.TenantId, invoice.Id }
                                join package in db.ShipmentPackages.AsNoTracking()
                                    on new { state.TenantId, Id = state.PackageId!.Value } equals new { package.TenantId, package.Id }
                                join connection in db.PlatformConnections.AsNoTracking()
                                    on new { package.TenantId, Id = package.ConnectionId } equals new { connection.TenantId, connection.Id }
                                where invoice.TenantId == tenantId
                                    && invoice.SequencePurpose == "SALE"
                                    && (invoice.Status == InvoiceStatus.MarketplacePending || invoice.Status == InvoiceStatus.MarketplaceFailed)
                                    && (state.Status == "REVOKED" || state.Status == "UNKNOWN" || state.Status == "CONFIRMATION_RETRYABLE" || state.Status == "RETRYABLE_FAILURE")
                                    && state.UpdatedAt <= now.AddMinutes(-2)
                                    && connection.Status == "ACTIVE"
                                    && connection.Environment == "PRODUCTION"
                                    && deliveryPlatforms.Contains(connection.PlatformCode)
                                    && db.InvoiceDocuments.Any(document => document.TenantId == invoice.TenantId && document.InvoiceId == invoice.Id && document.PermanentUrl != null)
                                select new
                                {
                                    invoice.Id,
                                    PackageId = package.Id,
                                    ConnectionId = package.ConnectionId,
                                    StateVersion = state.Version,
                                    StateStatus = state.Status,
                                    StateErrorCode = state.ErrorCode,
                                    StateUpdatedAt = state.UpdatedAt,
                                    connection.PlatformCode,
                                    invoice.DeliveryRetryAttempts,
                                    invoice.DeliveryRetryNextAt,
                                    IssuedAt = invoice.IssuedAt ?? invoice.CreatedAt
                                }).ToListAsync(cancellationToken);
        // An uncertain delivery on n11, Pazarama or PTT AVM is queued only when its resend is due (report item 11), so the
        // recovery does not add a job every five minutes that would only wait, nor any once the resends are used up.
        // Once those resends are used up (or the 14-day window has passed) the invoice goes to review like every other
        // exhausted recovery below; it used to wait silently with no try left and no bell (scan 2 Dec 2026, SF-6).
        var exhaustedRecoveries = new HashSet<Guid>();
        candidates = candidates.Where(candidate =>
        {
            if (candidate.StateStatus != "UNKNOWN"
                || !InvoiceDeliveryAutoRetryPolicy.RetriesUncertainDelivery(candidate.PlatformCode)
                || candidate.StateErrorCode == InvoiceDeliveryAutoRetryPolicy.OwnerRetryCode) return true;
            var due = InvoiceDeliveryAutoRetryPolicy.UncertainResendDue(candidate.DeliveryRetryAttempts, candidate.StateUpdatedAt, candidate.IssuedAt, now);
            if (due == InvoiceDeliveryAutoRetryPolicy.UncertainResend.Exhausted) exhaustedRecoveries.Add(candidate.Id);
            return due == InvoiceDeliveryAutoRetryPolicy.UncertainResend.Now;
        }).ToList();
        // Every other recovery is an automatic attempt, on every marketplace (scan 13 Nov 2026): Trendyol and Shopify used
        // to be queued every five minutes for as long as the delivery stayed open. Each waits for its backoff, and once the
        // attempts or the 14-day window are used up the invoice goes to review, where only the owner's "Tekrar Gönder"
        // sends it. The uncertain resend above keeps its own count in the delivery job.
        candidates = candidates.Where(candidate =>
        {
            if (UncertainResendRecovery(candidate.StateStatus, candidate.PlatformCode)) return true;
            var due = InvoiceDeliveryAutoRetryPolicy.RecoveryDue(candidate.DeliveryRetryAttempts, candidate.DeliveryRetryNextAt, candidate.IssuedAt, now);
            if (due == InvoiceDeliveryAutoRetryPolicy.AutomaticRecovery.Exhausted) exhaustedRecoveries.Add(candidate.Id);
            return due == InvoiceDeliveryAutoRetryPolicy.AutomaticRecovery.Now;
        }).ToList();
        // One exhausted package holds the whole invoice: it goes to review below.
        candidates = candidates.Where(candidate => !exhaustedRecoveries.Contains(candidate.Id)).ToList();

        var bucket = now.ToUnixTimeSeconds() / 300;
        // Sale invoices are order level (PackageId null): their targets are the order's non-cancelled packages,
        // resolved the same way EnqueueDeliveryAsync does, and they must all sit on one marketplace connection.
        // Only invoices issued within the recovery window (14 days), so an old invoice is never sent by surprise, and only
        // those that never had a delivery job: one that ran and stopped before a delivery state was written (a missing
        // package, a refused precondition) is left to the user instead of being queued again every five minutes.
        var issuedSince = now - InvoiceMarketplaceAutoDeliveryPolicy.NeverQueuedRecoveryWindow;
        var acceptedNeverDelivered = await db.Invoices.AsNoTracking()
            .Where(invoice => invoice.TenantId == tenantId
                && invoice.SequencePurpose == "SALE"
                && invoice.Status == InvoiceStatus.Accepted
                && invoice.UpdatedAt <= now.AddMinutes(-2)
                && (invoice.IssuedAt ?? invoice.CreatedAt) >= issuedSince
                && !db.MarketplaceDeliveryStates.Any(state => state.TenantId == invoice.TenantId && state.InvoiceId == invoice.Id)
                && !db.IntegrationJobs.Any(job => job.TenantId == invoice.TenantId && job.JobType == InvoicingJobTypes.MarketplaceDelivery
                    && job.PayloadJson.Contains(invoice.Id.ToString()))
                && db.InvoiceDocuments.Any(document => document.TenantId == invoice.TenantId && document.InvoiceId == invoice.Id && document.PermanentUrl != null))
            .Select(invoice => new { invoice.Id, invoice.OrderId, invoice.PackageId })
            .ToListAsync(cancellationToken);
        // The targets, the deliverable connections and the active and earlier delivery jobs are read in a few set
        // queries instead of several queries per invoice.
        var neverOrderIds = acceptedNeverDelivered.Select(invoice => invoice.OrderId).Distinct().ToArray();
        var neverPackageIds = acceptedNeverDelivered.Where(invoice => invoice.PackageId != null).Select(invoice => invoice.PackageId!.Value).Distinct().ToArray();
        // As DeliveryTargetPackages: an order-level invoice targets the order's current packages (one a resend or a
        // split replaced is left out), a package-level invoice its own package.
        var orderTargetPackages = neverOrderIds.Length == 0 ? [] : await MarketplaceSalesService.CurrentShipmentPackages(db)
            .Where(package => package.TenantId == tenantId && neverOrderIds.Contains(package.OrderId))
            .Select(package => new RecoveryTargetPackage(package.Id, package.OrderId, package.ConnectionId, package.Status)).ToListAsync(cancellationToken);
        var ownTargetPackages = neverPackageIds.Length == 0 ? [] : await db.ShipmentPackages.AsNoTracking()
            .Where(package => package.TenantId == tenantId && neverPackageIds.Contains(package.Id))
            .Select(package => new RecoveryTargetPackage(package.Id, package.OrderId, package.ConnectionId, package.Status)).ToListAsync(cancellationToken);
        // The same gate as the delivery after the document (InvoiceMarketplaceAutoDeliveryPolicy): the documents read
        // above all have their link, and the server switches were checked at the top.
        var liveConnections = await db.PlatformConnections.AsNoTracking()
            .Where(connection => connection.TenantId == tenantId
                && connection.Status == "ACTIVE"
                && connection.Environment == "PRODUCTION"
                && deliveryPlatforms.Contains(connection.PlatformCode))
            .ToListAsync(cancellationToken);
        var deliverableConnections = new HashSet<Guid>();
        foreach (var connection in liveConnections)
        {
            if (InvoiceMarketplaceAutoDeliveryPolicy.SkipReason(connection.PlatformCode, connection.Status, connection.Environment, connection.SettingsJson,
                    true, true, true, await ShopifyWriteScopeVerifiedAsync(tenantId, connection, cancellationToken)) is null)
                deliverableConnections.Add(connection.Id);
        }
        // A job stopped for the owner's review holds its package too (InvoiceDeliveryJobHygiene): the recovery does not
        // add a job every five minutes next to it, each stopping on the same cause (live 13 Oct 2026).
        var activeDeliveryJobs = await db.IntegrationJobs.AsNoTracking()
            .Where(job => job.TenantId == tenantId && job.JobType == InvoicingJobTypes.MarketplaceDelivery
                && (job.Status == JobStatus.Pending || job.Status == JobStatus.Leased || job.Status == JobStatus.RetryScheduled || job.Status == JobStatus.ManualReview))
            .Select(job => new { job.JobDedupKey, job.PayloadJson, job.Status }).ToListAsync(cancellationToken);
        var neverQueued = new List<(Guid InvoiceId, Guid ConnectionId)>();
        foreach (var invoice in acceptedNeverDelivered)
        {
            var targetConnections = (invoice.PackageId == null ? orderTargetPackages : ownTargetPackages)
                .Where(package => invoice.PackageId == null
                    ? package.OrderId == invoice.OrderId && package.Status != ShipmentPackageStatus.Cancelled
                    : package.Id == invoice.PackageId.Value)
                .Select(package => package.ConnectionId).Distinct().ToList();
            if (targetConnections.Count == 1 && deliverableConnections.Contains(targetConnections[0]))
                neverQueued.Add((invoice.Id, targetConnections[0]));
        }
        foreach (var undelivered in neverQueued)
        {
            // Every delivery job is keyed "{type}:{invoiceId}:...", so the key prefix finds it.
            var keyPrefix = $"{InvoicingJobTypes.MarketplaceDelivery}:{undelivered.InvoiceId}:";
            if (activeDeliveryJobs.Any(job => job.JobDedupKey.StartsWith(keyPrefix, StringComparison.Ordinal))) continue;
            await EnqueueAutomaticJob(tenantId, undelivered.ConnectionId, undelivered.InvoiceId, InvoicingJobTypes.MarketplaceDelivery, $"never-queued:{bucket}", "scheduler-delivery-recovery", cancellationToken);
        }

        // An exhausted recovery goes to review once no delivery job of the invoice runs or waits (its last attempt may
        // still settle it).
        foreach (var invoiceId in exhaustedRecoveries)
        {
            var keyPrefix = $"{InvoicingJobTypes.MarketplaceDelivery}:{invoiceId}:";
            if (activeDeliveryJobs.Any(job => job.JobDedupKey.StartsWith(keyPrefix, StringComparison.Ordinal))) continue;
            var exhausted = await db.Invoices.SingleOrDefaultAsync(invoice => invoice.TenantId == tenantId && invoice.Id == invoiceId, cancellationToken);
            if (exhausted is null || exhausted.Status is not (InvoiceStatus.MarketplacePending or InvoiceStatus.MarketplaceFailed)) continue;
            exhausted.Status = InvoiceStatus.ManualReview;
            exhausted.LastErrorCode = InvoiceMarketplaceRetryPolicy.AutomaticRecoveryExhausted;
            exhausted.DeliveryRetryNextAt = null;
            exhausted.UpdatedAt = now;
            exhausted.BumpVersion();
        }

        var recoveryKeys = candidates.Select(candidate => RecoveryDedupKey(candidate.Id, candidate.PackageId, candidate.StateVersion, bucket)).ToArray();
        var queuedRecoveryKeys = recoveryKeys.Length == 0 ? [] : (await db.IntegrationJobs.AsNoTracking()
            .Where(job => job.TenantId == tenantId && job.JobType == InvoicingJobTypes.MarketplaceDelivery && recoveryKeys.Contains(job.JobDedupKey))
            .Select(job => job.JobDedupKey).ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);
        var countedRecoveries = new HashSet<Guid>();
        foreach (var candidate in candidates)
        {
            var payload = JsonSerializer.Serialize(new { invoiceId = candidate.Id, packageId = candidate.PackageId });
            // A running or waiting delivery job that covers this package settles it itself: an invoice-level job
            // ({"invoiceId"} only, every package) or a job of this very package. A job of another package of the
            // same invoice does not, so it no longer holds this package's recovery back. A job whose payload
            // cannot be read is taken as covering the whole invoice.
            var keyPrefix = $"{InvoicingJobTypes.MarketplaceDelivery}:{candidate.Id}:";
            if (activeDeliveryJobs.Any(job => job.JobDedupKey.StartsWith(keyPrefix, StringComparison.Ordinal)
                && InvoiceDeliveryJobHygiene.Holds(job.Status, job.PayloadJson, candidate.PackageId, reviewHolds: true))) continue;

            var dedup = RecoveryDedupKey(candidate.Id, candidate.PackageId, candidate.StateVersion, bucket);
            if (!queuedRecoveryKeys.Add(dedup)) continue;

            Jobs.JobEnqueuer.Add(db, new IntegrationJobRequest(tenantId, candidate.ConnectionId, InvoicingJobTypes.MarketplaceDelivery, payload, dedup,
                $"invoice-delivery-recovery:{candidate.Id:N}:{candidate.PackageId:N}", now)
            {
                // A recovery nobody clicked: it yields to single user actions in the user lane.
                Priority = InvoicingBillingService.InvoiceJobPriority(InvoicingJobTypes.MarketplaceDelivery, bulk: true)
            });
            // One automatic attempt per invoice and pass; the uncertain resend counts its own in the delivery job.
            if (!UncertainResendRecovery(candidate.StateStatus, candidate.PlatformCode) && countedRecoveries.Add(candidate.Id)
                && await db.Invoices.SingleOrDefaultAsync(invoice => invoice.TenantId == tenantId && invoice.Id == candidate.Id, cancellationToken) is { } counted)
                InvoiceDeliveryRetryReader.RecordAutomaticAttempt(counted, now);
        }
    }

    // An uncertain delivery on n11, Pazarama or PTT AVM: its resend schedule (UncertainResendDue) and count are its own.
    private static bool UncertainResendRecovery(string stateStatus, string platformCode) =>
        stateStatus == "UNKNOWN" && InvoiceDeliveryAutoRetryPolicy.RetriesUncertainDelivery(platformCode);

    // Issued sale invoices whose document was never stored, or whose delivery job ended without delivering it, are
    // tried again with backoff (InvoiceDeliveryAutoRetryPolicy): a fetch of the stored invoice's document, then its
    // delivery, each under this attempt's own key. The delivery job's state machine still decides whether anything is
    // written, so a package already STARTED, SUBMITTED or CONFIRMED is never sent twice. No invoice is issued here.
    private async Task QueueDeliveryRetries(Guid tenantId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // At most this many retries are queued per scan. The candidates are read page by page in id order (a stable
        // keyset cursor) until that many are queued or none are left, so candidates that need nothing (a delivery
        // skipped on purpose, a stored document) never hold back the ones behind them.
        const int batchSize = 50;
        const int pageSize = 200;
        var issuedSince = now - InvoiceDeliveryAutoRetryPolicy.Window;
        var settledBefore = now - InvoiceDeliveryAutoRetryPolicy.SettleDelay;
        var deliveryAllowed = IntegrationRuntimePolicy.AllowsAutomaticInvoiceMarketplaceDeliveryQueue(
            configuration.GetValue<bool>("FeatureFlags:ExternalWrites"),
            configuration.GetValue<bool>("FeatureFlags:InvoiceMarketplaceDeliveryWrites"));
        var queued = 0;
        Guid? afterId = null;
        while (queued < batchSize)
        {
            var pageIds = await DeliveryRetryCandidates(tenantId, now, issuedSince, settledBefore, afterId)
                .OrderBy(invoice => invoice.Id)
                .Select(invoice => invoice.Id)
                .Take(pageSize)
                .ToListAsync(cancellationToken);
            if (pageIds.Count == 0) return;
            afterId = pageIds[^1];
            var entries = await InvoiceDeliveryRetryReader.LoadAsync(db, tenantId, pageIds, now, cancellationToken);
            foreach (var invoiceId in pageIds)
            {
                if (queued >= batchSize) return;
                if (!entries.TryGetValue(invoiceId, out var entry)) continue;
                if (entry.HasActiveJob || entry.Need == InvoiceDeliveryRetryNeed.None || entry.View.State != InvoiceDeliveryAutoRetryPolicy.Scheduled) continue;
                if (entry.Need == InvoiceDeliveryRetryNeed.Deliver && !deliveryAllowed) continue;
                await QueueDeliveryRetry(tenantId, entry, now, cancellationToken);
                queued++;
            }
            if (pageIds.Count < pageSize) return;
        }
    }

    private async Task QueueDeliveryRetry(Guid tenantId, InvoiceDeliveryRetryReader.Entry entry, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var invoice = await db.Invoices.SingleAsync(item => item.TenantId == tenantId && item.Id == entry.InvoiceId, cancellationToken);
        var (attemptsBefore, nextBefore) = (invoice.DeliveryRetryAttempts, invoice.DeliveryRetryNextAt);
        InvoiceDeliveryRetryReader.RecordAutomaticAttempt(invoice, now);
        var retryKey = $"delivery-retry:{invoice.DeliveryRetryAttempts}:{now.ToUnixTimeSeconds()}";
        var correlationId = $"invoice-delivery-retry:{invoice.Id:N}:{invoice.DeliveryRetryAttempts}";
        // A retry nobody clicked: it yields to single user actions in the user lane.
        var priority = InvoicingBillingService.InvoiceJobPriority(InvoicingJobTypes.MarketplaceDelivery, bulk: true);
        if (entry.Need == InvoiceDeliveryRetryNeed.FetchDocument)
            db.IntegrationJobs.Add(InvoiceDeliveryRetryReader.NewDocumentFetchJob(invoice, retryKey, priority, correlationId, now));
        else
        {
            var permanentUrl = await db.InvoiceDocuments.AsNoTracking()
                .Where(document => document.TenantId == tenantId && document.InvoiceId == invoice.Id && document.PermanentUrl != null)
                .OrderByDescending(document => document.CreatedAt).Select(document => document.PermanentUrl).FirstAsync(cancellationToken);
            await QueueMarketplaceDeliveryAfterDocument(tenantId, invoice, permanentUrl, correlationId, cancellationToken, retryKey);
            // A delivery not queued because the marketplace connection is passive (or not live) sent nothing: it does not use
            // one of the automatic attempts (owner, 29 Nov 2026). The skip itself stays as before (its code on the invoice,
            // no automatic attempt after it; the owner's "Tekrar Gönder" sends it).
            if (invoice.LastErrorCode == InvoiceMarketplaceAutoDeliveryPolicy.ConnectionNotLiveCode
                && !db.IntegrationJobs.Local.Any(job => job.TenantId == tenantId && job.JobType == InvoicingJobTypes.MarketplaceDelivery && job.PayloadJson.Contains(invoice.Id.ToString())))
                (invoice.DeliveryRetryAttempts, invoice.DeliveryRetryNextAt) = (attemptsBefore, nextBefore);
        }
    }

    // The issued sale invoices a delivery retry may be due for, after the keyset cursor (afterId) when one is given.
    private IQueryable<Invoice> DeliveryRetryCandidates(Guid tenantId, DateTimeOffset now, DateTimeOffset issuedSince, DateTimeOffset settledBefore, Guid? afterId)
    {
        var query = db.Invoices.AsNoTracking()
            .Where(invoice => invoice.TenantId == tenantId
                && invoice.SequencePurpose == "SALE" && invoice.OriginalInvoiceId == null
                && invoice.ExternalReference != null
                && (invoice.Status == InvoiceStatus.Accepted || invoice.Status == InvoiceStatus.MarketplaceFailed
                    // A pending invoice only when nothing was sent (no delivery state): one waiting for its confirmation
                    // is the delivery job's and must not take this batch's places.
                    || invoice.Status == InvoiceStatus.MarketplacePending
                        && !db.MarketplaceDeliveryStates.Any(state => state.TenantId == invoice.TenantId && state.InvoiceId == invoice.Id))
                && (invoice.IssuedAt ?? invoice.CreatedAt) >= issuedSince
                && invoice.UpdatedAt <= settledBefore
                && invoice.DeliveryRetryAttempts < InvoiceDeliveryAutoRetryPolicy.MaxAttempts
                && (invoice.DeliveryRetryNextAt == null || invoice.DeliveryRetryNextAt <= now));
        return afterId is { } after ? query.Where(invoice => invoice.Id.CompareTo(after) > 0) : query;
    }

    // The packages an invoice's marketplace delivery targets: a package-level invoice its own package; an order-level
    // one the order's current, non-cancelled packages (MarketplaceSalesService.CurrentShipmentPackages, the set the
    // issuing step checks), so a package a resend or a split replaced is never sent the link. The owner's manual
    // resend (InvoicingBillingService.EnqueueDeliveryAsync) uses the same set.
    internal static IQueryable<ShipmentPackage> DeliveryTargetPackages(AppDbContext db, Guid tenantId, Invoice invoice)
    {
        var packages = invoice.PackageId is { } packageId
            ? db.ShipmentPackages.AsNoTracking().Where(item => item.TenantId == tenantId && item.Id == packageId)
            : MarketplaceSalesService.CurrentShipmentPackages(db)
                .Where(item => item.TenantId == tenantId && item.OrderId == invoice.OrderId && item.Status != ShipmentPackageStatus.Cancelled);
        return packages.OrderBy(item => item.Id);
    }

    private sealed record RecoveryTargetPackage(Guid Id, Guid OrderId, Guid ConnectionId, ShipmentPackageStatus Status);

    private static string RecoveryDedupKey(Guid invoiceId, Guid packageId, long stateVersion, long bucket) =>
        $"{InvoicingJobTypes.MarketplaceDelivery}:{invoiceId}:{packageId}:recovery:{stateVersion}:{bucket}";

    private async Task<bool> Cancel(Guid tenantId, Guid connectionId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        var invoice = await FindInvoice(tenantId, payloadJson, cancellationToken);
        if (invoice is null || invoice.ProviderConnectionId != connectionId || invoice.InvoiceType != "EARSIVFATURA" || string.IsNullOrWhiteSpace(invoice.ExternalReference))
            return Rejected("INVOICE_NOT_CANCELLABLE", "Fatura bulunamadı, başka bir e-Fatura bağlantısına ait, e-Arşiv değil ya da sağlayıcıda kaydı yok; iptal isteği gönderilmedi.");
        // The provider is read first: after a lost answer, a retry or a cancellation made in the portal, an invoice it
        // already reports cancelled is closed here and no second cancellation request is sent. An unreadable status
        // changes nothing; the cancellation request then decides.
        var current = await provider.QueryStatusAsync(Context(tenantId, connectionId, correlationId, $"cancel-check:{invoice.Id:N}"), new(invoice.ExternalReference, invoice.EttnUuid, invoice.InvoiceType), cancellationToken);
        if (current.IsSuccess && current.Value!.CanonicalStatus == "CANCELLED")
        {
            invoice.Status = InvoiceStatus.Cancelled;
            invoice.LastErrorCode = null;
            await InvoiceAdjustmentTracking.MarkLinkRevocationRequiredAsync(db, invoice, timeProvider.GetUtcNow(), cancellationToken);
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            await InvoiceDeliveryJobHygiene.CloseStoppedJobsAfterCancellationAsync(db, tenantId, invoice.Id, invoice.Status, invoice.UpdatedAt, correlationId, cancellationToken);
            return true;
        }
        var result = await provider.CancelAsync(Context(tenantId, connectionId, correlationId, $"cancel:{invoice.Id:N}"), new(invoice.ExternalReference, invoice.EttnUuid, "OPERATOR_CONFIRMED"), cancellationToken);
        if (result.IsSuccess)
        {
            invoice.Status = result.Value!.CanonicalStatus == "CANCELLED" ? InvoiceStatus.Cancelled : InvoiceStatus.CancellationPending;
            invoice.LastErrorCode = null;
            // Cancelled at once: the links sent for it must come off the marketplace, as after a reconciled cancellation.
            if (invoice.Status == InvoiceStatus.Cancelled)
                await InvoiceAdjustmentTracking.MarkLinkRevocationRequiredAsync(db, invoice, timeProvider.GetUtcNow(), cancellationToken);
            if (invoice.Status == InvoiceStatus.CancellationPending)
                // Keyed per cancellation request: after a refused cancellation, a new request that the provider answers
                // "pending" must get its own reconcile, which the first request's key would otherwise block for good.
                await EnqueueAutomaticJob(tenantId, connectionId, invoice.Id, InvoicingJobTypes.InvoiceReconcile, CancellationReconcileSuffix(correlationId), correlationId, cancellationToken);
        }
        else
        {
            invoice.Status = InvoiceCancellationOutcomePolicy.StatusAfterFailure(result.Error!.Class);
            invoice.LastErrorCode = result.Error.Code;
        }
        invoice.UpdatedAt = timeProvider.GetUtcNow();
        invoice.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        await InvoiceDeliveryJobHygiene.CloseStoppedJobsAfterCancellationAsync(db, tenantId, invoice.Id, invoice.Status, invoice.UpdatedAt, correlationId, cancellationToken);
        if (!result.IsSuccess)
        {
            var error = result.Error!;
            if (InvoiceCancellationOutcomePolicy.RetriesLater(error.Class))
                throw new JobProcessingException(JobExecutionResult.Retry(error.Code, error.SafeMessage, error.RetryAfter ?? InvoiceCancellationOutcomePolicy.RetryDelay, error.RemoteRequestId));
            throw JobProcessingException.FromAdapter(error);
        }
        return true;
    }

    // One reconcile per cancellation request (its correlation id); a retry of the same cancellation job keeps the key.
    internal static string CancellationReconcileSuffix(string correlationId) => $"after-cancellation:{Hash(correlationId)[..16]}";

    private async Task EnqueueAutomaticJob(Guid tenantId, Guid connectionId, Guid invoiceId, string jobType, string suffix, string correlationId, CancellationToken cancellationToken)
    {
        var dedup = $"{jobType}:{invoiceId}:{suffix}";
        // The key first, then the delivery hold, then the priority lookup: a key already taken costs no further query.
        if (await Jobs.JobEnqueuer.KeyTakenAsync(db, tenantId, jobType, dedup, cancellationToken)) return;
        // At most one delivery job of an invoice waits, runs or sits in review at a time, whatever key started it: a
        // later trigger adds none next to it. The owner's own retry (its key carries "delivery-retry:manual:") is not held
        // by a job in review, only by one that still runs.
        if (jobType == InvoicingJobTypes.MarketplaceDelivery
            && await InvoiceDeliveryJobHygiene.AutomaticDeliveryHeldAsync(db, tenantId, invoiceId, null,
                reviewHolds: !suffix.Contains(":delivery-retry:manual:", StringComparison.Ordinal), cancellationToken)) return;
        var payload = JsonSerializer.Serialize(new { invoiceId });
        // Status check, document and marketplace delivery follow a submission the user waits for, so they run in
        // the user lane, at the pace of that submission: a single click's chain stays ahead of a bulk confirmation,
        // and a bulk (or scheduler-started) chain yields to single user actions.
        var needle = invoiceId.ToString();
        var submitPriority = await db.IntegrationJobs.AsNoTracking()
            .Where(job => job.TenantId == tenantId && job.JobType == InvoicingJobTypes.InvoiceSubmit && job.PayloadJson.Contains(needle))
            .OrderByDescending(job => job.CreatedAt)
            .Select(job => (int?)job.Priority)
            .FirstOrDefaultAsync(cancellationToken);
        Jobs.JobEnqueuer.Add(db, new IntegrationJobRequest(tenantId, connectionId, jobType, payload, dedup, correlationId, timeProvider.GetUtcNow()) { Priority = JobPriorityPolicy.ForFollowUp(submitPriority), TriggerType = "user" });
    }

    private static readonly HashSet<string> AcceptedDeliveryStatuses = new(StringComparer.Ordinal)
    {
        "DELIVERED", "CONFIRMED", "ACCEPTED", "SUCCESS", "SUCCEEDED", "COMPLETED", "INVOICED"
    };
    private static string NormalizeRemoteStatus(string? value) => string.IsNullOrWhiteSpace(value)
        ? "EMPTY"
        : value.Trim().Replace('-', '_').Replace(' ', '_').ToUpperInvariant();

    private async Task<Invoice?> FindInvoice(Guid tenantId, string payloadJson, CancellationToken cancellationToken)
    {
        try { using var document = JsonDocument.Parse(payloadJson); var id = document.RootElement.GetProperty("invoiceId").GetGuid(); return await db.Invoices.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken); }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or FormatException) { return null; }
    }
    private async Task<int> NextAttempt(Guid tenantId, Guid invoiceId, CancellationToken cancellationToken) => await db.InvoiceSubmissionAttempts.CountAsync(x => x.TenantId == tenantId && x.InvoiceId == invoiceId, cancellationToken) + 1;
    private AdapterContext Context(Guid tenantId, Guid connectionId, string correlationId, string idempotencyKey, IntegrationOperation operation = IntegrationOperation.Manual) => new(tenantId, connectionId, correlationId, idempotencyKey, timeProvider.GetUtcNow().AddMinutes(2), Operation: operation);
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
