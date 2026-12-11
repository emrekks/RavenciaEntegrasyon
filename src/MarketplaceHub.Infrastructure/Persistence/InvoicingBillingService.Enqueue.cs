using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed partial class InvoicingBillingService
{
    private InvoiceJobCommands? _jobCommands;

    private InvoiceJobCommands JobCommands => _jobCommands ??= new(db, files, configuration, timeProvider, LineResolver);

    public Task<ServiceResult<Guid>> EnqueueSubmitAsync(Guid tenantId, Guid id, long expectedVersion, string idempotencyKey, string correlationId, CancellationToken cancellationToken) =>
        JobCommands.EnqueueSubmitAsync(tenantId, id, expectedVersion, idempotencyKey, correlationId, cancellationToken);

    private Task<ServiceResult<Guid>> EnqueueSubmitAsync(Guid tenantId, Guid id, long expectedVersion, string idempotencyKey, string correlationId, bool bulk, CancellationToken cancellationToken) =>
        JobCommands.EnqueueSubmitAsync(tenantId, id, expectedVersion, idempotencyKey, correlationId, bulk, cancellationToken);

    public Task<ServiceResult<Guid>> EnqueueStageCapabilityProbeAsync(Guid tenantId, Guid id, long expectedVersion, string idempotencyKey, string correlationId, CancellationToken cancellationToken) =>
        JobCommands.EnqueueStageCapabilityProbeAsync(tenantId, id, expectedVersion, idempotencyKey, correlationId, cancellationToken);

    public Task<ServiceResult<Guid>> EnqueueCancellationAsync(Guid tenantId, Guid id, long expectedVersion, string idempotencyKey, string correlationId, CancellationToken cancellationToken) =>
        JobCommands.EnqueueCancellationAsync(tenantId, id, expectedVersion, idempotencyKey, correlationId, cancellationToken);

    public Task<ServiceResult<Guid>> EnqueueReconcileAsync(Guid tenantId, Guid id, string idempotencyKey, string correlationId, CancellationToken cancellationToken) =>
        JobCommands.EnqueueReconcileAsync(tenantId, id, idempotencyKey, correlationId, cancellationToken);

    public Task<ServiceResult<Guid>> EnqueueDeliveryAsync(Guid tenantId, Guid id, string idempotencyKey, string correlationId, CancellationToken cancellationToken) =>
        JobCommands.EnqueueDeliveryAsync(tenantId, id, idempotencyKey, correlationId, cancellationToken);

    private Task<ServiceResult<Guid>> EnqueueDeliveryAsync(Guid tenantId, Guid id, string idempotencyKey, string correlationId, bool bulk, CancellationToken cancellationToken, bool ownerRetry = false) =>
        JobCommands.EnqueueDeliveryAsync(tenantId, id, idempotencyKey, correlationId, bulk, cancellationToken, ownerRetry);

    internal const string RetryDeliveryAction = InvoiceJobCommands.RetryDeliveryAction;

    private Task<InvoiceDeliveryRetryView?> DeliveryRetryViewAsync(Invoice invoice, CancellationToken cancellationToken) => JobCommands.DeliveryRetryViewAsync(invoice, cancellationToken);

    public Task<ServiceResult<Guid>> RetryDeliveryAsync(Guid tenantId, Guid id, string idempotencyKey, string correlationId, CancellationToken cancellationToken) =>
        JobCommands.RetryDeliveryAsync(tenantId, id, idempotencyKey, correlationId, cancellationToken);

    public Task<ServiceResult<(Stream Content, string MimeType, string FileName)>> OpenDocumentAsync(Guid tenantId, Guid invoiceId, Guid documentId, CancellationToken cancellationToken) =>
        JobCommands.OpenDocumentAsync(tenantId, invoiceId, documentId, cancellationToken);

    private Task<ServiceResult<Guid>> AddJob(Invoice invoice, string jobType, string idempotencyKey, string correlationId, CancellationToken cancellationToken, Guid? connectionId = null, bool manualDeliveryRetry = false, bool bulk = false) =>
        JobCommands.AddJob(invoice, jobType, idempotencyKey, correlationId, cancellationToken, connectionId, manualDeliveryRetry, bulk);

    internal static int InvoiceJobPriority(string jobType, bool bulk = false) => InvoiceJobCommands.InvoiceJobPriority(jobType, bulk);

    private Task<IReadOnlyList<string>> AllowedActions(Invoice invoice, PlatformConnection? connection, CancellationToken cancellationToken) => JobCommands.AllowedActions(invoice, connection, cancellationToken);

    private Task<bool> IsShopifyManualInvoiceAsync(Guid tenantId, Invoice invoice, CancellationToken cancellationToken) => JobCommands.IsShopifyManualInvoiceAsync(tenantId, invoice, cancellationToken);

    private Task<bool> WriteGates(Guid tenantId, Guid connectionId, string capability, CancellationToken cancellationToken) => JobCommands.WriteGates(tenantId, connectionId, capability, cancellationToken);

    private Task<string> DeliveryBlockedReasonAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken) => JobCommands.DeliveryBlockedReasonAsync(tenantId, connectionId, cancellationToken);

    private Task<bool> ReadGate(Guid tenantId, Guid connectionId, string capability, CancellationToken cancellationToken) => JobCommands.ReadGate(tenantId, connectionId, capability, cancellationToken);
}
