using System.Data;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed partial class InvoicingBillingService
{
    // The status filter's value of a row, in the order the web list shows it (invoice-workspace-status.ts, scan F-11,
    // 13 Nov 2026): an invoice that needs correcting, then a failure that cannot simply be issued again, come before
    // the marketplace's own "invoiced", so such a row is not filed under "Faturası Mevcut".
    internal const string SelfRetriedSubmissionLabel = "FATURA_YENIDEN_DENENECEK";

    internal static bool IsAcceptedInTransit(string label, InvoiceStatus? status, string? lastErrorCode) =>
        label == "FATURA_PLATFORMA_AKTARILMADI" && status == InvoiceStatus.Accepted && string.IsNullOrWhiteSpace(lastErrorCode);

    internal const string ReviewRequiredDisplayLabel = "FATURA_INCELEME_GEREKIYOR";

    // What a refused/review label shows for a problem state that is not a refusal (display only; actions read the label).
    internal static string? ProblemDisplayLabel(InvoiceProblemNoticePolicy.State? problem) => problem switch
    {
        InvoiceProblemNoticePolicy.State.ResultUnknown => "FATURA_BELIRSIZ",
        InvoiceProblemNoticePolicy.State.ReviewRequired => ReviewRequiredDisplayLabel,
        InvoiceProblemNoticePolicy.State.DeliveryFailed or InvoiceProblemNoticePolicy.State.RetriesStopped => "FATURA_PLATFORMA_AKTARILMADI",
        _ => null
    };

    private static string WorkspaceInvoiceDisplayStatus(WorkspaceCandidate candidate)
    {
        if (candidate.InvoiceStatus == AdjustmentRequiredLabel) return candidate.InvoiceStatus;
        // Display only (review 29 Nov 2026): an accepted invoice with no error is on its way, not "İletilemedi"; its label
        // (and so every action the row offers) stays as it was.
        if (IsAcceptedInTransit(candidate.InvoiceStatus, candidate.Invoice?.Status, candidate.Invoice?.LastErrorCode)) return "FATURA_ISLENIYOR";
        // Display only, as the web row (invoice-workspace-status.ts): a "refused" row whose outcome is unknown reads as its
        // notice does, and a submission a job retries by itself (sign-in, rate limit) is not "Oluşturulamadı".
        // Review 29 Nov 2026: a refused/review label never contradicts the problem state (an issued invoice in review is not
        // "Oluşturulamadı"; invoice-workspace-status.ts problemDisplayStatus is the same table).
        if (candidate.InvoiceStatus is "FATURA_REDDEDILDI" or "MANUAL_REVIEW" or "REJECTED" or "VALIDATION_FAILED" && candidate.Invoice is { } refused)
        {
            var problem = WorkspaceProblem(candidate);
            if (ProblemDisplayLabel(problem) is { } shown) return shown;
            if (candidate.InvoiceStatus == "FATURA_REDDEDILDI" && refused.Status == InvoiceStatus.Submitting && problem is null) return SelfRetriedSubmissionLabel;
        }
        if (!candidate.CanCreateInvoice && candidate.InvoiceStatus is "FATURA_REDDEDILDI" or "FATURA_PLATFORMA_AKTARILMADI" or "REJECTED" or "VALIDATION_FAILED" or "MANUAL_REVIEW" or "MARKETPLACE_FAILED")
            return candidate.InvoiceStatus;
        if (HasMarketplaceInvoiceObservation(candidate)) return "FATURA_KONTROLDE";
        if (candidate.InvoiceStatus == InvoiceLabelPolicy.ShopifyUnconfirmedInvoiceLabel) return candidate.InvoiceStatus;
        if (candidate.CanCreateInvoice || candidate.InvoiceStatus == "FATURA_BEKLIYOR") return "FATURA_BEKLIYOR";
        if (candidate.InvoiceStatus is "FATURA_REDDEDILDI" or "FATURA_BELIRSIZ" or "REJECTED" or "VALIDATION_FAILED" or "MANUAL_REVIEW" or "MARKETPLACE_FAILED") return candidate.InvoiceStatus;
        if (candidate.InvoiceStatus is "FATURA_YUKLENDI" or "FATURA_KESILDI" or "COMPLETED") return "FATURA_KONTROLDE";
        if (candidate.InvoiceStatus == "FATURA_PLATFORMA_BEKLIYOR") return "FATURA_ISLENIYOR";
        return string.IsNullOrWhiteSpace(candidate.InvoiceStatus) ? "FATURA_BILINMIYOR" : candidate.InvoiceStatus;
    }

    private static string WorkspaceInvoiceStatus(
        WorkspacePackageProjection package,
        WorkspaceOrderProjection order,
        WorkspaceInvoiceProjection? invoice,
        WorkspaceConnectionProjection connection)
    {
        // An order that needs no sale invoice (every unit cancelled or returned, nothing issued) takes its own label before
        // this one is read (InvoiceNoInvoiceDuePolicy.Label, WorkspaceNoInvoiceDue).
        if (InvoiceLabelPolicy.ManualInvoiceLabel(package.ManualInvoiceStatus) is { } manual) return manual;

        if (invoice is null)
        {
            switch (package.MarketplaceInvoiceStatus)
            {
                case MarketplaceInvoiceStatus.Invoiced: return "FATURA_KONTROLDE";
                case MarketplaceInvoiceStatus.Received: return "FATURA_KONTROLDE";
                case MarketplaceInvoiceStatus.Rejected: return "FATURA_REDDEDILDI";
                case MarketplaceInvoiceStatus.NotInvoiced:
                    return string.Equals(connection.PlatformCode, PlatformCodes.Shopify, StringComparison.OrdinalIgnoreCase)
                        ? InvoiceLabelPolicy.ShopifyUnconfirmedInvoiceLabel
                        : "FATURA_BEKLIYOR";
            }
            return InvoiceLabelPolicy.InvoiceLabelForPlatform(
                null,
                null,
                package.MarketplaceInvoiceStatus,
                order.CustomerSnapshotJson,
                [package.RawStatus],
                connection.PlatformCode,
                invoice?.HasConfirmedMarketplaceDelivery == true);
        }

        if (invoice.Status is InvoiceStatus.Accepted or InvoiceStatus.MarketplacePending or InvoiceStatus.MarketplaceFailed or InvoiceStatus.Submitted
            || invoice.Status == InvoiceStatus.ManualReview && !string.IsNullOrWhiteSpace(invoice.InvoiceNumber))
        {
            if (invoice.HasConfirmedMarketplaceDelivery) return "FATURA_KONTROLDE";
            // The invoice exists at the provider. It is a delivery problem once the platform leg failed, needs review, or
            // stopped with an error while waiting; until then it is simply on its way.
            var deliveryProblem = invoice.Status is InvoiceStatus.MarketplaceFailed or InvoiceStatus.ManualReview
                || invoice.Status == InvoiceStatus.MarketplacePending && !string.IsNullOrWhiteSpace(invoice.LastErrorCode)
                || InvoiceMarketplaceRetryPolicy.IsDeliveryReview(invoice.Status, invoice.LastErrorCode)
                || InvoiceMarketplaceRetryPolicy.CanRetryDelivery(invoice.Status, invoice.LastErrorCode);
            return deliveryProblem ? "FATURA_PLATFORMA_AKTARILMADI" : "FATURA_ISLENIYOR";
        }
        if (SharedFiscalLabel(invoice.Status, invoice.LastErrorCode, invoice.ExternalReference) is { } shared)
            return shared;
        if (invoice.Status == InvoiceStatus.Completed)
            return "FATURA_KONTROLDE";

        return InvoiceLabelPolicy.InvoiceLabelForPlatform(
            invoice?.Status,
            invoice?.InvoiceNumber,
            package.MarketplaceInvoiceStatus,
            order.CustomerSnapshotJson,
            [package.RawStatus],
            connection.PlatformCode,
            invoice?.HasConfirmedMarketplaceDelivery == true);
    }

    internal const string AdjustmentRequiredLabel = "FATURA_DUZELTME_GEREKLI";

    // The fiscal states the orders page and the invoice workspace label alike (MarketplaceSalesService uses this too):
    // a submission refused before the provider created anything, a lost answer, a submission in flight, and an issued
    // invoice whose order was cancelled or returned (AdjustmentRequired: e-Archive cancellation or a return invoice is
    // due). Null for every other state; each page adds its own view of the marketplace delivery.
    internal static string? SharedFiscalLabel(InvoiceStatus status, string? lastErrorCode, string? externalReference) => status switch
    {
        InvoiceStatus.Submitting or InvoiceStatus.UnknownResult => FiscalSubmissionLabel(status, lastErrorCode, externalReference),
        InvoiceStatus.AdjustmentRequired => AdjustmentRequiredLabel,
        _ => null
    };

    // A submission the provider refused before creating anything is an error the operator can retry, not
    // work in progress; a submission whose answer was lost is uncertain, not rejected.
    internal static string FiscalSubmissionLabel(InvoiceStatus status, string? lastErrorCode, string? externalReference) => status switch
    {
        InvoiceStatus.UnknownResult => "FATURA_BELIRSIZ",
        InvoiceStatus.Submitting when IsStoppedBeforeProvider(status, lastErrorCode, externalReference) => "FATURA_REDDEDILDI",
        _ => "FATURA_ISLENIYOR"
    };

    private static bool WorkspaceMatchesInvoiceAction(WorkspaceCandidate candidate, string? filter, bool providerHasCredential)
    {
        if (string.IsNullOrWhiteSpace(filter) || filter.Equals("ALL", StringComparison.OrdinalIgnoreCase)) return true;
        var retryable = candidate.InvoiceStatus is "FATURA_REDDEDILDI" or "FATURA_PLATFORMA_AKTARILMADI" or "REJECTED" or "VALIDATION_FAILED" or "MANUAL_REVIEW" or "MARKETPLACE_FAILED";
        var available = candidate.InvoiceCreationEnabled
            && (candidate.Connection.PlatformCode == PlatformCodes.Shopify
                ? candidate.CanCreateInvoice
                : providerHasCredential && (candidate.Invoice is null ? candidate.CanCreateInvoice : retryable));
        return filter.Equals("CREATABLE", StringComparison.OrdinalIgnoreCase) ? available
            : filter.Equals("NOT_CREATABLE", StringComparison.OrdinalIgnoreCase) && !available;
    }

    private sealed record WorkspacePackageProjection(
        Guid Id, string ExternalPackageId, Guid OrderId, Guid ConnectionId, string? CargoProviderExternalId, string? CargoTrackingNumber,
        ShipmentPackageStatus Status, string RawStatus, DateTimeOffset StatusOccurredAt,
        MarketplaceInvoiceStatus MarketplaceInvoiceStatus, string? MarketplaceInvoiceNumber, string? MarketplaceInvoiceUrl,
        DateTimeOffset? MarketplaceInvoiceObservedAt, string? ManualInvoiceStatus);

    private sealed record WorkspaceOrderProjection(
        Guid Id, string OrderNumber, string? DerivedStatus, DateTimeOffset OrderedAt,
        string CustomerSnapshotJson, string ShipmentAddressSnapshotJson, string InvoiceAddressSnapshotJson);

    private sealed record WorkspaceConnectionProjection(Guid Id, string PlatformCode, string DisplayName, bool InvoiceCreationEnabled, string Environment);

    private sealed record WorkspaceInvoiceProjection(Guid Id, Guid OrderId, Guid? PackageId, InvoiceStatus Status, string? InvoiceNumber, string? LastErrorCode, string? ExternalReference, DateTimeOffset CreatedAt, string? CurrentDeliveryStateStatus, bool HasConfirmedHistoricalAttempt, int DeliveryRetryAttempts = 0, DateTimeOffset? DeliveryRetryNextAt = null, string? InvoiceType = null)
    {
        public bool HasConfirmedMarketplaceDelivery => MarketplaceInvoiceDeliveryEvidencePolicy.HasConfirmedDelivery(CurrentDeliveryStateStatus, HasConfirmedHistoricalAttempt);
    }

    private sealed record WorkspaceCandidateSource(WorkspacePackageProjection Package, WorkspaceOrderProjection Order);

    private sealed record WorkspaceScanCursor(DateTimeOffset StatusOccurredAt, Guid PackageId);

    private sealed record WorkspaceCandidate(
        WorkspacePackageProjection Package, WorkspaceOrderProjection Order, WorkspaceConnectionProjection Connection,
        WorkspaceInvoiceProjection? Invoice, string InvoiceStatus, bool CanCreateInvoice, bool IsDueSoon, DateTimeOffset? DeliveredAt,
        DateTimeOffset? InvoiceDueAt, decimal Amount, string CustomerName, bool InvoiceCreationEnabled, InvoiceSaleReturnState? ReturnState = null,
        InvoiceReviewMark? Mark = null, ReturnDocumentNote? ReturnDocument = null,
        WorkspaceOrderClass? Class = null, bool CancelledRow = false)
    {
        public string? InvoiceNumber => ResolveInvoiceNumber(Invoice?.InvoiceNumber, Package.MarketplaceInvoiceNumber);
        public WorkspaceOrderClass OrderClass => Class ?? WorkspaceOrderClass.None;
        public NoInvoiceDueKind NoInvoiceDue => OrderClass.NoInvoiceDue;
        // Every unit cancelled or returned and nothing issued (InvoiceNoInvoiceDuePolicy): never in İncelenecekler.
        public bool NeedsNoInvoice => NoInvoiceDue != NoInvoiceDueKind.None;
        // A cancelled package or order the İptaller scan read: kept (for İptaller only) when its whole order is cancelled.
        public bool OutsideLists => CancelledRow && !OrderClass.OrderCancelled;
    }

    // The order line's photo, found as on the order screens (OrderLineCatalog): the panel's own photo first, it does not
    // expire; else the address the marketplace sent with the line.
    private static string? WorkspaceLineImage(OrderLineCatalog catalog, OrderLine line) =>
        catalog.CatalogImageUrl(catalog.Variant(line)) ?? OrderSnapshotReader.SourceLineImageUrl(line.SourceSnapshotJson);

    internal static string? ResolveInvoiceNumber(string? invoiceNumber, string? marketplaceInvoiceNumber) =>
        !string.IsNullOrWhiteSpace(marketplaceInvoiceNumber) ? marketplaceInvoiceNumber : !string.IsNullOrWhiteSpace(invoiceNumber) ? invoiceNumber : null;

    // The invoice detail is about the fiscal document itself: its own number comes first, so a different
    // number seen on the marketplace is not hidden behind it (the workspace lists the marketplace's).
    internal static string? DetailInvoiceNumber(string? invoiceNumber, string? marketplaceInvoiceNumber) =>
        !string.IsNullOrWhiteSpace(invoiceNumber) ? invoiceNumber : !string.IsNullOrWhiteSpace(marketplaceInvoiceNumber) ? marketplaceInvoiceNumber : null;

    // The issuing deadline of an order-level sale invoice: InvoiceDueDays after the first delivered package
    // (the stricter one); none before anything is delivered.
    internal static DateTimeOffset? InvoiceIssueDueAt(IEnumerable<(ShipmentPackageStatus Status, DateTimeOffset StatusOccurredAt)> activePackages)
    {
        var delivered = activePackages.Where(item => item.Status == ShipmentPackageStatus.Delivered).Select(item => item.StatusOccurredAt).ToArray();
        return delivered.Length == 0 ? null : delivered.Min().AddDays(DashboardMetricPolicy.InvoiceDueDays);
    }

    internal static string InvoiceWorkspaceCustomerName(string customerJson, string invoiceAddressJson, string shipmentAddressJson = "{}")
    {
        static string? Find(JsonElement element, params string[] names)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in element.EnumerateObject())
                {
                    if (names.Contains(property.Name, StringComparer.OrdinalIgnoreCase) && property.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined or JsonValueKind.Array or JsonValueKind.Object))
                    {
                        var text = property.Value.ToString(); if (!string.IsNullOrWhiteSpace(text)) return text;
                    }
                    var nested = Find(property.Value, names); if (!string.IsNullOrWhiteSpace(nested)) return nested;
                }
            }
            else if (element.ValueKind == JsonValueKind.Array) foreach (var item in element.EnumerateArray()) { var nested = Find(item, names); if (!string.IsNullOrWhiteSpace(nested)) return nested; }
            return null;
        }
        static JsonDocument ParseOrEmpty(string json)
        {
            try { return JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json); }
            catch (JsonException) { return JsonDocument.Parse("{}"); }
        }
        static string? AddressName(JsonElement address)
        {
            var first = Find(address, "recipientFirstName", "customerFirstName", "firstName");
            var last = Find(address, "recipientLastName", "customerLastName", "lastName");
            var full = string.Join(' ', new[] { first, last }.Where(x => !string.IsNullOrWhiteSpace(x)));
            return !string.IsNullOrWhiteSpace(full)
                ? full
                : Find(address, "fullName", "recipientName", "customerName", "buyerName", "name", "company", "companyName");
        }
        using var customer = ParseOrEmpty(customerJson);
        var first = Find(customer.RootElement, "customerFirstName", "firstName");
        var last = Find(customer.RootElement, "customerLastName", "lastName");
        var full = string.Join(' ', new[] { first, last }.Where(x => !string.IsNullOrWhiteSpace(x)));
        if (!string.IsNullOrWhiteSpace(full)) return full;
        var customerName = Find(customer.RootElement, "fullName", "name", "customerName", "recipientName", "buyerName");
        if (!string.IsNullOrWhiteSpace(customerName)) return customerName;
        using var invoiceAddress = ParseOrEmpty(invoiceAddressJson);
        var invoiceName = AddressName(invoiceAddress.RootElement);
        if (!string.IsNullOrWhiteSpace(invoiceName)) return invoiceName;
        using var shipmentAddress = ParseOrEmpty(shipmentAddressJson);
        return AddressName(shipmentAddress.RootElement) ?? "—";
    }

    private const string SaleInvoiceStatusBlockedMessage = "Teslim edilememiş veya ödemesi beklenen sipariş/paket için satış faturası oluşturulmaz. Sipariş durumunu pazaryerinde kontrol edin.";
}
