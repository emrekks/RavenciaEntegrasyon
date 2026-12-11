using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// The workspace's display labels live in InvoiceWorkspaceLabels; these members keep the names the other partials, the
// policies and the tests call.
public sealed partial class InvoicingBillingService
{
    internal const string AdjustmentRequiredLabel = InvoiceWorkspaceLabels.AdjustmentRequiredLabel;

    private const string SaleInvoiceStatusBlockedMessage = InvoiceWorkspaceLabels.SaleInvoiceStatusBlockedMessage;

    internal static string? ProblemDisplayLabel(InvoiceProblemNoticePolicy.State? problem) =>
        InvoiceWorkspaceLabels.ProblemDisplayLabel(problem);

    private static string WorkspaceInvoiceDisplayStatus(WorkspaceCandidate candidate) =>
        InvoiceWorkspaceLabels.WorkspaceInvoiceDisplayStatus(candidate);

    private static string WorkspaceInvoiceStatus(
        WorkspacePackageProjection package,
        WorkspaceOrderProjection order,
        WorkspaceInvoiceProjection? invoice,
        WorkspaceConnectionProjection connection) =>
        InvoiceWorkspaceLabels.WorkspaceInvoiceStatus(package, order, invoice, connection);

    internal static string? SharedFiscalLabel(InvoiceStatus status, string? lastErrorCode, string? externalReference) =>
        InvoiceWorkspaceLabels.SharedFiscalLabel(status, lastErrorCode, externalReference);

    internal static string FiscalSubmissionLabel(InvoiceStatus status, string? lastErrorCode, string? externalReference) =>
        InvoiceWorkspaceLabels.FiscalSubmissionLabel(status, lastErrorCode, externalReference);

    private static bool WorkspaceMatchesInvoiceAction(WorkspaceCandidate candidate, string? filter, bool providerHasCredential) =>
        InvoiceWorkspaceLabels.WorkspaceMatchesInvoiceAction(candidate, filter, providerHasCredential);

    private static string? WorkspaceLineImage(OrderLineCatalog catalog, OrderLine line) =>
        InvoiceWorkspaceLabels.WorkspaceLineImage(catalog, line);

    internal static string? ResolveInvoiceNumber(string? invoiceNumber, string? marketplaceInvoiceNumber) =>
        InvoiceWorkspaceLabels.ResolveInvoiceNumber(invoiceNumber, marketplaceInvoiceNumber);

    internal static string? DetailInvoiceNumber(string? invoiceNumber, string? marketplaceInvoiceNumber) =>
        InvoiceWorkspaceLabels.DetailInvoiceNumber(invoiceNumber, marketplaceInvoiceNumber);

    internal static DateTimeOffset? InvoiceIssueDueAt(IEnumerable<(ShipmentPackageStatus Status, DateTimeOffset StatusOccurredAt)> activePackages) =>
        InvoiceWorkspaceLabels.InvoiceIssueDueAt(activePackages);

    internal static string InvoiceWorkspaceCustomerName(string customerJson, string invoiceAddressJson, string shipmentAddressJson = "{}") =>
        InvoiceWorkspaceLabels.InvoiceWorkspaceCustomerName(customerJson, invoiceAddressJson, shipmentAddressJson);
}
