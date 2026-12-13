using System.Globalization;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

internal sealed partial class InvoicingJobProcessor
{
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
        var documentHash = InvoiceJobReadRules.Hash($"{document.DocumentUrl}\n{document.InvoiceNumber}\n{document.IssuedAt:O}");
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
            || platformCode is PlatformCodes.Shopify or PlatformCodes.N11 && string.IsNullOrWhiteSpace(document.InvoiceNumber))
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
            platformCode == PlatformCodes.Shopify ? InvoiceJobReadRules.ShopifyOrderGid(order.ExternalOrderId) : null,
            readsUnverified ? null : document.InvoiceNumber,
            readsUnverified ? null : document.DocumentUrl,
            InvoiceJobReadRules.LookupFor(order.OrderedAt, order.LastRemoteModifiedAt, order.StoreFrontCode, package));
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
            if (resendReplacesLink || platformCode == PlatformCodes.PttAvm) inspectionOnly = false;
        }
        // PTT AVM: an earlier uncertain send of this document that its lines now show (IsInvoice=true; the package was
        // read without an invoice right before it) is this delivery.
        if (platformCode == PlatformCodes.PttAvm && beforeStatus == MarketplaceInvoiceStatus.Invoiced && state?.Status is "UNKNOWN" or "STARTED")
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
            ["micro"] = InvoiceJobReadRules.NeedsMicroExportInvoiceFields(platformCode, order.StoreFrontCode, order.CustomerSnapshotJson)
        };
        if (platformCode == PlatformCodes.Hepsiburada)
        {
            deliveryPayload["arrangementDate"] = document.IssuedAt.Value.ToString("O", CultureInfo.InvariantCulture);
            deliveryPayload["contentType"] = "application/pdf";
            deliveryPayload["orderNumber"] = order.OrderNumber;
        }
        if (platformCode == PlatformCodes.Shopify) deliveryPayload["shopifyOrderId"] = InvoiceJobReadRules.ShopifyOrderGid(order.ExternalOrderId);
        // The same fields the automatic delivery sends to n11, Pazarama and PTT AVM; their adapters apply each
        // marketplace's rules (n11: https link to a pdf/png/jpeg, 16-character number; the .pdf form of an uploaded PDF).
        if (platformCode is PlatformCodes.N11 or PlatformCodes.Pazarama or PlatformCodes.PttAvm) deliveryPayload["orderNumber"] = order.OrderNumber;
        if (platformCode == PlatformCodes.Pazarama) deliveryPayload["pazaramaOrderId"] = InvoiceJobReadRules.PazaramaOrderId(order.CustomerSnapshotJson);
        if (platformCode == PlatformCodes.PttAvm)
            deliveryPayload["lineItemIds"] = await db.OrderLines.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.OrderId == package.OrderId && x.OrderedQuantity > x.CancelledQuantity)
                .OrderBy(x => x.ExternalLineId)
                .Select(x => x.ExternalLineId)
                .ToListAsync(cancellationToken);
        var payloadJsonValue = JsonSerializer.Serialize(deliveryPayload);
        var deliveryRequestHash = InvoiceJobReadRules.Hash(payloadJsonValue);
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
            || !string.Equals(destination.PlatformCode, PlatformCodes.Hepsiburada, StringComparison.OrdinalIgnoreCase)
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
}
