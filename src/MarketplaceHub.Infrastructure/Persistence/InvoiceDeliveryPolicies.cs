using System.Globalization;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam.Contracts;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

internal static class InvoiceDeliveryPolicies
{
    internal static bool AllowsStageCapabilityProbe(InvoiceStatus status, string? lastErrorCode, string? externalReference, string invoiceType, PlatformConnection? connection)
    {
        return (status == InvoiceStatus.Ready || IsSafeStageReplay(status, lastErrorCode, externalReference))
            && string.Equals(invoiceType, "EARSIVFATURA", StringComparison.Ordinal)
            && string.IsNullOrWhiteSpace(externalReference)
            && connection is not null
            && string.Equals(connection.PlatformCode, "TRENDYOL_EFATURAM", StringComparison.Ordinal)
            && string.Equals(connection.Environment, "STAGE", StringComparison.OrdinalIgnoreCase)
            && string.Equals(connection.ExternalStoreId, "Ravencia - Ravencia", StringComparison.Ordinal);
    }

    internal static bool IsSafeStageReplay(InvoiceStatus status, string? lastErrorCode, string? externalReference) =>
        string.IsNullOrWhiteSpace(externalReference)
        && ((status == InvoiceStatus.ManualReview && string.Equals(lastErrorCode, "EFATURAM_TOKEN_SCOPE_MISSING", StringComparison.Ordinal))
            || (status == InvoiceStatus.Submitting && lastErrorCode is "EFATURAM_AUTHENTICATION_FAILED" or "EFATURAM_ACCESS_TOKEN_REJECTED" or "EFATURAM_INVOICE_CREATE_PRIVILEGE_MISSING"));

    internal static bool CanRetryLocalPayloadFailure(InvoiceStatus status, string? lastErrorCode, string? externalReference) =>
        status == InvoiceStatus.Rejected
        && lastErrorCode is "EFATURAM_FISCAL_PAYLOAD_INVALID" or InvoiceIssuePolicy.RecipientCountryUnknownCode or "EFATURAM_REQUEST_REJECTED" or "EFATURAM_APPLICATION_NOT_ACTIVE"
            // B14A-04: the provider refused the request for lack of credit; resent only by the owner, under the same UUID.
            or InvoiceSubmissionOutcomePolicy.InsufficientCreditCode
        && string.IsNullOrWhiteSpace(externalReference);

    // The e-Archive's sent date (deliveryInfo.sentAt): when the package was handed to the carrier, its first "shipped"
    // status as the reports read it (scan C-11). Without a recorded shipped status it stays the time of the package's
    // latest status, as before; no shipped time is guessed.
    internal static async Task<DateTimeOffset> FiscalSentAtAsync(AppDbContext db, Guid tenantId, Guid packageId, DateTimeOffset statusOccurredAt, CancellationToken cancellationToken) =>
        (await FiscalSentAtWithSourceAsync(db, tenantId, packageId, statusOccurredAt, cancellationToken)).At;

    // The same date, and whether it is a recorded "shipped" status (false: the latest status time stands in for it).
    internal static async Task<(DateTimeOffset At, bool Shipped)> FiscalSentAtWithSourceAsync(AppDbContext db, Guid tenantId, Guid packageId, DateTimeOffset statusOccurredAt, CancellationToken cancellationToken) =>
        await db.OrderStatusHistory.AsNoTracking()
            .Where(history => history.TenantId == tenantId && history.PackageId == packageId && history.CanonicalStatus == "SHIPPED")
            .MinAsync(history => (DateTimeOffset?)history.OccurredAt, cancellationToken) is { } shipped
            ? (shipped, true)
            : (statusOccurredAt, false);

    // B14A-09 (audit 6 Dec 2026): what the preview says when the sent date is not a recorded "shipped" status, so the
    // owner sees which time the e-Archive will carry. Invoicing before shipment stays allowed (owner's call).
    internal static string FiscalSentAtNote(ShipmentPackageStatus status, DateTimeOffset at)
    {
        var day = EfaturamTurkeyTime.Day(at).ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
        return status is ShipmentPackageStatus.New or ShipmentPackageStatus.Processing or ShipmentPackageStatus.OnHold
                or ShipmentPackageStatus.ReadyToShip or ShipmentPackageStatus.PaymentPending
            ? $"Paket henüz kargoya verilmedi; gönderim tarihi olarak paketin son durum tarihi ({day}) kullanılacak."
            : $"Paketin kargoya veriliş kaydı yok; gönderim tarihi olarak paketin son durum tarihi ({day}) kullanılacak.";
    }

    // B14A-09: a frozen e-Archive package whose sent date cannot be read.
    internal const string DeliveryPackageSnapshotInvalidCode = "INVOICE_DELIVERY_PACKAGE_SNAPSHOT_INVALID";

    internal static bool IsValidFiscalDeliveryPackage(InvoiceFiscalDeliveryPackageSnapshot? package) =>
        package is not null
        && package.StatusOccurredAt is { } sentAt
        && sentAt != default
        && TrendyolCarrierCatalog.TryResolve(package.CargoProviderExternalId, out _);

    // A consumer e-Archive carries the fixed 11111111111 identifier; every other recipient must hold a
    // TCKN or VKN whose check digits are right, otherwise the provider or the tax authority rejects it later.
    // 16 Nov 2026: a buyer of unknown kind (Hepsiburada), or a company's VKN on the snapshot while the invoice would carry
    // 11111111111 (any marketplace), stops the invoice with its own code before the identifier check.
    internal static InvoiceIssueRefusal? RecipientIdentityRefusal(string invoiceType, string customerSnapshotJson, string invoiceAddressSnapshotJson) =>
        TrendyolEFaturamCanonicalPayload.IsRecipientKindAmbiguous(customerSnapshotJson, invoiceAddressSnapshotJson) ? InvoiceIssuePolicy.RecipientKindUnknown
        : TrendyolEFaturamCanonicalPayload.SendsPlaceholderToCorporateTaxNumber(customerSnapshotJson, invoiceAddressSnapshotJson, invoiceType) ? InvoiceIssuePolicy.RecipientPlaceholderForCorporate
        : TrendyolEFaturamRecipientReader.NamesAnUnknownCountry(invoiceAddressSnapshotJson) ? InvoiceIssuePolicy.RecipientCountryUnknown
        : null;

    internal static bool RecipientTaxIdentityIsValid(string invoiceType, string customerSnapshotJson, string invoiceAddressSnapshotJson)
    {
        var (taxId, isCorporate) = TrendyolEFaturamCanonicalPayload.ResolveRecipientTaxIdentity(customerSnapshotJson, invoiceAddressSnapshotJson, invoiceType);
        if (invoiceType == "EARSIVFATURA" && !isCorporate) return true;
        return TurkishTaxIdentity.IsValid(taxId);
    }

    internal static string SnapshotString(JsonElement root, string property) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "{}"
            : "{}";

    internal static InvoiceFiscalDeliveryPackageSnapshot? ReadFiscalDeliveryPackage(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("FiscalDeliveryPackage", out var package)
            || package.ValueKind != JsonValueKind.Object)
            return null;

        var externalPackageId = package.TryGetProperty("ExternalPackageId", out var externalId) && externalId.ValueKind == JsonValueKind.String
            ? externalId.GetString()
            : null;
        var cargoProviderExternalId = package.TryGetProperty("CargoProviderExternalId", out var cargoProvider) && cargoProvider.ValueKind == JsonValueKind.String
            ? cargoProvider.GetString()
            : null;
        DateTimeOffset? statusOccurredAt = package.TryGetProperty("StatusOccurredAt", out var statusDate)
            && statusDate.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(statusDate.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : null;
        return new(externalPackageId, cargoProviderExternalId, statusOccurredAt);
    }

    // The order's invoice record may go out, or be drafted again, on a new approval: the provider never created it. A draft whose own check
    // failed (ValidationFailed) never left the panel, and checking it again reads the same frozen data, so it is always drafted again.
    internal static bool TakesNewApproval(InvoiceStatus status, string? lastErrorCode, string? externalReference) =>
        status == InvoiceStatus.ValidationFailed && string.IsNullOrWhiteSpace(externalReference) || CanRetryPreProviderFailure(status, lastErrorCode, externalReference);

    internal static bool CanRetryPreProviderFailure(InvoiceStatus status, string? lastErrorCode, string? externalReference) =>
        string.IsNullOrWhiteSpace(externalReference)
        && (CanRetryLocalPayloadFailure(status, lastErrorCode, externalReference)
            || IsStoppedBeforeProvider(status, lastErrorCode, externalReference)
            || (status == InvoiceStatus.ManualReview && lastErrorCode is "MARKETPLACE_INVOICE_PRECHECK_FAILED" or "PLATFORM_INVOICE_STATUS_NOT_CLEAR" or OperatorConfirmedNoRemoteInvoiceCode
                // The taxpayer lookup right before the request stopped it: nothing reached the provider.
                or InvoiceIssuePolicy.EInvoiceRecipientReviewCode or InvoiceIssuePolicy.EInvoiceTaxpayerChangedCode or InvoiceIssuePolicy.RecipientCountryUnknownCode
                // The last check before issuing found the order changed (or a line's VAT rate unknown or conflicting): nothing reached
                // the provider and the invoice waits for the owner's new approval.
                or InvoiceIssuePolicy.PreIssueChangedCode or InvoiceIssuePolicy.PreIssueReceiverUncertainCode or InvoiceIssuePolicy.LineVatRateUnknownCode or InvoiceIssuePolicy.LineVatRateConflictCode or InvoiceIssuePolicy.OrderLineUnreadableCode
                or InvoiceIssuePolicy.EInvoiceTargetAliasUnresolvedCode or InvoiceIssuePolicy.EInvoiceTaxpayerConflictCode
                // The same last check found every unit returned or cancelled (InvoiceNoInvoiceDuePolicy): nothing was sent.
                or InvoiceNoInvoiceDuePolicy.ReturnedCode or InvoiceNoInvoiceDuePolicy.CancelledCode
                // The order's set-aside draft was found at the provider, or could not be read there (InvoiceReplacedDraftRead), or an earlier
                // send can only be ruled out by the owner's own search: nothing was sent now, and every retry checks it again first.
                or InvoiceReplacedDraftPolicy.FoundCode or InvoiceReplacedDraftPolicy.UnreadCode or InvoiceReplacedDraftPolicy.SearchRequiredCode
                // Or found an amount it could not verify without a guess (a discount no line explains).
                or InvoiceSaleReturnPolicy.DiscountNotAllocatableCode));

    // Submit leaves an invoice in Submitting with an error code only when the provider definitely did not
    // create it: a refusal before or at the fiscal request (authorization, capability, sign-in, quota, gate).
    // Outcome-unknown answers move to UnknownResult instead, and the code is cleared while a request is in flight.
    // Only the codes below prove that: any other code (a new adapter code, a code left by a job that stopped mid-request)
    // keeps the invoice "in progress" until it is reconciled, so a possibly created invoice is never sent twice.
    internal static bool IsStoppedBeforeProvider(InvoiceStatus status, string? lastErrorCode, string? externalReference) =>
        status == InvoiceStatus.Submitting
        && string.IsNullOrWhiteSpace(externalReference)
        && lastErrorCode is not null
        && InvoiceBillingRules.PreProviderRefusalCodes.Contains(lastErrorCode);

    internal static bool CanReconcileWithProvider(InvoiceStatus status, string? externalReference) =>
        !string.IsNullOrWhiteSpace(externalReference)
        && status is InvoiceStatus.UnknownResult or InvoiceStatus.Submitted or InvoiceStatus.MarketplacePending or InvoiceStatus.MarketplaceFailed or InvoiceStatus.CancellationPending;

    internal const string OperatorConfirmedNoRemoteInvoiceCode = "OPERATOR_CONFIRMED_NO_REMOTE_INVOICE";
}
