using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The one-time Hepsiburada delivery the owner authorized for a fixed order: what the job's payload says of it, and whether the
// invoice, the package, the failed delivery job it answers and the delivery record allow it. Reads only. Moved out of
// InvoicingJobProcessor unchanged (slice I-f); DI builds it (AddInvoicingJobClasses) on the scope's context.
internal sealed class OneTimeInvoiceDeliveryAuthority(AppDbContext db)
{
    internal async Task<bool> IsValidOneTimeInvoiceDeliveryAsync(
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

    internal static bool TryReadOneTimeInvoiceDeliveryAuthorization(string payloadJson, out OneTimeInvoiceDeliveryAuthorization? authorization)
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
}

// What a one-time delivery job carries: the authorized order number and the failed delivery job it answers.
internal sealed record OneTimeInvoiceDeliveryAuthorization(string OrderNumber, Guid SourceJobId);
