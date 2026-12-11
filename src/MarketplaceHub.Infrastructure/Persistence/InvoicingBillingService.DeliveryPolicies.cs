using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed partial class InvoicingBillingService
{
    internal static bool AllowsStageCapabilityProbe(InvoiceStatus status, string? lastErrorCode, string? externalReference, string invoiceType, PlatformConnection? connection) =>
        InvoiceDeliveryPolicies.AllowsStageCapabilityProbe(status, lastErrorCode, externalReference, invoiceType, connection);

    private static bool IsSafeStageReplay(InvoiceStatus status, string? lastErrorCode, string? externalReference) => InvoiceDeliveryPolicies.IsSafeStageReplay(status, lastErrorCode, externalReference);

    internal static bool CanRetryLocalPayloadFailure(InvoiceStatus status, string? lastErrorCode, string? externalReference) => InvoiceDeliveryPolicies.CanRetryLocalPayloadFailure(status, lastErrorCode, externalReference);

    internal static Task<DateTimeOffset> FiscalSentAtAsync(AppDbContext db, Guid tenantId, Guid packageId, DateTimeOffset statusOccurredAt, CancellationToken cancellationToken) =>
        InvoiceDeliveryPolicies.FiscalSentAtAsync(db, tenantId, packageId, statusOccurredAt, cancellationToken);

    internal static Task<(DateTimeOffset At, bool Shipped)> FiscalSentAtWithSourceAsync(AppDbContext db, Guid tenantId, Guid packageId, DateTimeOffset statusOccurredAt, CancellationToken cancellationToken) =>
        InvoiceDeliveryPolicies.FiscalSentAtWithSourceAsync(db, tenantId, packageId, statusOccurredAt, cancellationToken);

    internal static string FiscalSentAtNote(ShipmentPackageStatus status, DateTimeOffset at) => InvoiceDeliveryPolicies.FiscalSentAtNote(status, at);

    internal const string DeliveryPackageSnapshotInvalidCode = InvoiceDeliveryPolicies.DeliveryPackageSnapshotInvalidCode;

    internal static bool IsValidFiscalDeliveryPackage(InvoiceFiscalDeliveryPackageSnapshot? package) => InvoiceDeliveryPolicies.IsValidFiscalDeliveryPackage(package);

    internal static InvoiceIssueRefusal? RecipientIdentityRefusal(string invoiceType, string customerSnapshotJson, string invoiceAddressSnapshotJson) =>
        InvoiceDeliveryPolicies.RecipientIdentityRefusal(invoiceType, customerSnapshotJson, invoiceAddressSnapshotJson);

    internal static bool RecipientTaxIdentityIsValid(string invoiceType, string customerSnapshotJson, string invoiceAddressSnapshotJson) =>
        InvoiceDeliveryPolicies.RecipientTaxIdentityIsValid(invoiceType, customerSnapshotJson, invoiceAddressSnapshotJson);

    private static string SnapshotString(JsonElement root, string property) => InvoiceDeliveryPolicies.SnapshotString(root, property);

    internal static InvoiceFiscalDeliveryPackageSnapshot? ReadFiscalDeliveryPackage(JsonElement root) => InvoiceDeliveryPolicies.ReadFiscalDeliveryPackage(root);

    internal static bool CanRetryPreProviderFailure(InvoiceStatus status, string? lastErrorCode, string? externalReference) => InvoiceDeliveryPolicies.CanRetryPreProviderFailure(status, lastErrorCode, externalReference);

    internal static bool IsStoppedBeforeProvider(InvoiceStatus status, string? lastErrorCode, string? externalReference) => InvoiceDeliveryPolicies.IsStoppedBeforeProvider(status, lastErrorCode, externalReference);

    internal static bool CanReconcileWithProvider(InvoiceStatus status, string? externalReference) => InvoiceDeliveryPolicies.CanReconcileWithProvider(status, externalReference);

    internal const string OperatorConfirmedNoRemoteInvoiceCode = InvoiceDeliveryPolicies.OperatorConfirmedNoRemoteInvoiceCode;
}
