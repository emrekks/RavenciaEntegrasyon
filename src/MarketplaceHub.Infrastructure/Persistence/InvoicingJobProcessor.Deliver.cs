using System.Globalization;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

internal sealed partial class InvoicingJobProcessor
{
    private async Task<bool> Deliver(Guid tenantId, Guid jobConnectionId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        if (ReadExchangeResendClaimId(payloadJson) is { } exchangeClaimId)
            return await ResendForExchange(tenantId, jobConnectionId, exchangeClaimId, payloadJson, correlationId, cancellationToken);
        if (!TryReadOneTimeInvoiceDeliveryAuthorization(payloadJson, out var oneTimeAuthorization))
            return Rejected("INVOICE_DELIVERY_PAYLOAD_INVALID", "Fatura bağlantısı gönderim isteği okunamadı; pazaryerine gönderilmedi.");
        var invoice = await FindInvoice(tenantId, payloadJson, cancellationToken);
        if (invoice is null) return Rejected("INVOICE_DELIVERY_INVOICE_NOT_FOUND", "Gönderilecek fatura bulunamadı; pazaryerine gönderilmedi.");
        var requestedPackageId = InvoiceJobReadRules.ReadPackageId(payloadJson);
        var packageIds = invoice.PackageId is { } legacyPackageId
            ? new[] { legacyPackageId }
            : requestedPackageId is { } selectedPackageId
                ? new[] { selectedPackageId }
                : await InvoiceDeliveryRecoveryRules.DeliveryTargetPackages(db, tenantId, invoice).Select(item => item.Id).ToArrayAsync(cancellationToken);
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
        var packageId = InvoiceJobReadRules.ReadPackageId(payloadJson);
        if (invoice is null || packageId is null) return false;
        var claim = await db.ReturnClaims.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == claimId, cancellationToken);
        var package = await db.ShipmentPackages.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == packageId && x.OrderId == invoice.OrderId, cancellationToken);
        if (claim is null || package is null || claim.OrderId != invoice.OrderId || package.ConnectionId != jobConnectionId || claim.ConnectionId != jobConnectionId) return false;
        var platformCode = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == package.ConnectionId).Select(x => x.PlatformCode).SingleOrDefaultAsync(cancellationToken);
        if (!string.Equals(platformCode, PlatformCodes.Hepsiburada, StringComparison.OrdinalIgnoreCase)) return false;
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
            result = await marketplace.DeliverAsync(context, new(package.ExternalPackageId, "LINK", payload, InvoiceJobReadRules.Hash($"exchange-resend:{claim.Id:N}:{invoice.Id:N}:{package.Id:N}"), order?.StoreFrontCode), cancellationToken);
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
