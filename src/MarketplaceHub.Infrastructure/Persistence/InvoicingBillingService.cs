using System.Data;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The facade of invoicing: the list lives here; drafts, the detail read and validation (InvoiceDraftService), job commands
// and write gates (InvoiceJobCommands), line resolution (InvoiceLineResolver), the preview and confirmation
// (InvoiceWorkspaceWorkflow), the owner's statements (InvoiceOwnerStatements), link revocation, review marks and return moves
// are their own classes, scoped in DI like this facade (DependencyInjection.AddInvoicingBillingClasses): one of each a scope.
internal sealed partial class InvoicingBillingService : IInvoicingBillingService
{
    // The keys (and purposes) of the keyed scoped protectors: tax identity (line resolver), party snapshot (drafts, workflow).
    internal const string TaxIdentityProtectorPurpose = "MarketplaceHub.InvoiceTaxIdentity.v1";
    internal const string PartySnapshotProtectorPurpose = "MarketplaceHub.InvoicePartySnapshot.v1";

    private readonly AppDbContext db;
    private readonly CursorCodec cursors;
    private readonly InvoiceJobCommands _jobCommands;
    private readonly InvoiceLinkRevocationService _linkRevocation;
    private readonly InvoiceReviewMarkService _reviewMarks;
    private readonly InvoiceReturnMoveService _returnMoves;
    private readonly InvoiceWorkspaceWorkflow _workflow;
    private readonly InvoiceOwnerStatements _ownerStatements;
    private readonly InvoiceOldInvoiceAdoption _oldInvoice;
    private readonly InvoiceWorkspaceReader _workspaceReader;
    private readonly InvoiceDraftService _drafts;

    public InvoicingBillingService(
        AppDbContext db,
        CursorCodec cursors,
        InvoiceJobCommands jobCommands,
        InvoiceLinkRevocationService linkRevocation,
        InvoiceWorkspaceReader workspaceReader,
        InvoiceReviewMarkService reviewMarks,
        InvoiceReturnMoveService returnMoves,
        InvoiceDraftService drafts,
        InvoiceWorkspaceWorkflow workflow,
        InvoiceOwnerStatements ownerStatements,
        InvoiceOldInvoiceAdoption oldInvoice)
    {
        this.db = db;
        this.cursors = cursors;
        _jobCommands = jobCommands;
        _linkRevocation = linkRevocation;
        _workspaceReader = workspaceReader;
        _reviewMarks = reviewMarks;
        _returnMoves = returnMoves;
        _drafts = drafts;
        _workflow = workflow;
        _ownerStatements = ownerStatements;
        _oldInvoice = oldInvoice;
    }

    public Task<ServiceResult<InvoiceDetailView>> CreateDraftAsync(Guid tenantId, CreateInvoiceCommand command, string idempotencyKey, CancellationToken cancellationToken) =>
        _drafts.CreateDraftAsync(tenantId, command, idempotencyKey, cancellationToken);

    public Task<ServiceResult<InvoiceDetailView>> GetAsync(Guid tenantId, Guid id, CancellationToken cancellationToken) =>
        _drafts.GetForPageAsync(tenantId, id, cancellationToken);

    public Task<ServiceResult<InvoiceDetailView>> ValidateAsync(Guid tenantId, Guid id, long expectedVersion, CancellationToken cancellationToken) =>
        _drafts.ValidateAsync(tenantId, id, expectedVersion, cancellationToken);

    public Task<InvoiceWorkspacePageView> WorkspacePageAsync(Guid tenantId, InvoiceWorkspacePageQuery request, CancellationToken cancellationToken) =>
        _workspaceReader.WorkspacePageAsync(tenantId, request, cancellationToken);

    public Task<IReadOnlyList<InvoiceWorkspaceItemView>> WorkspaceAsync(Guid tenantId, CancellationToken cancellationToken) =>
        _workspaceReader.WorkspaceAsync(tenantId, cancellationToken);

    public Task<InvoiceWorkspaceSummaryView> WorkspaceSummaryAsync(Guid tenantId, CancellationToken cancellationToken) =>
        _workspaceReader.WorkspaceSummaryAsync(tenantId, cancellationToken);

    public Task<ServiceResult<IReadOnlyList<InvoiceWorkspacePreviewItem>>> PreviewWorkspaceInvoicesAsync(Guid tenantId, InvoiceWorkspacePreviewRequest request, CancellationToken cancellationToken) =>
        _workflow.PreviewWorkspaceInvoicesAsync(tenantId, request, cancellationToken);

    public Task<ServiceResult<InvoiceWorkspaceConfirmResult>> ConfirmWorkspaceInvoicesAsync(Guid tenantId, InvoiceWorkspacePreviewConfirmRequest request, string idempotencyKey, string correlationId, CancellationToken cancellationToken) =>
        _workflow.ConfirmWorkspaceInvoicesAsync(tenantId, request, idempotencyKey, correlationId, cancellationToken);

    public Task<ServiceResult<bool>> ConfirmMarketplaceDeliveredAsync(Guid tenantId, Guid orderId, string correlationId, CancellationToken cancellationToken) =>
        _ownerStatements.ConfirmMarketplaceDeliveredAsync(tenantId, orderId, correlationId, cancellationToken);

    public Task<ServiceResult<bool>> ReplaceCancelledInvoiceAsync(Guid tenantId, Guid orderId, string correlationId, CancellationToken cancellationToken) =>
        _ownerStatements.ReplaceCancelledInvoiceAsync(tenantId, orderId, correlationId, cancellationToken);

    public Task<ServiceResult<bool>> ConfirmNoRemoteInvoiceAsync(Guid tenantId, Guid orderId, string correlationId, CancellationToken cancellationToken, bool searchedByOrderNumber = false, Guid? actorUserId = null) =>
        _ownerStatements.ConfirmNoRemoteInvoiceAsync(tenantId, orderId, correlationId, cancellationToken, searchedByOrderNumber, actorUserId);

    public Task<ServiceResult<OldInvoiceComparisonView>> CompareOldInvoiceAsync(Guid tenantId, Guid orderId, CancellationToken cancellationToken) =>
        _oldInvoice.CompareAsync(tenantId, orderId, cancellationToken);

    public Task<ServiceResult<OldInvoiceUsedView>> UseOldInvoiceAsync(Guid tenantId, Guid actorUserId, Guid orderId, Guid oldInvoiceId, Guid newInvoiceId, string? oldInvoiceNumber, string correlationId, CancellationToken cancellationToken) =>
        _oldInvoice.UseAsync(tenantId, actorUserId, orderId, oldInvoiceId, newInvoiceId, oldInvoiceNumber, correlationId, cancellationToken);

    public Task<ServiceResult<Guid>> EnqueueSubmitAsync(Guid tenantId, Guid id, long expectedVersion, string idempotencyKey, string correlationId, CancellationToken cancellationToken) =>
        _jobCommands.EnqueueSubmitAsync(tenantId, id, expectedVersion, idempotencyKey, correlationId, cancellationToken);

    public Task<ServiceResult<Guid>> EnqueueStageCapabilityProbeAsync(Guid tenantId, Guid id, long expectedVersion, string idempotencyKey, string correlationId, CancellationToken cancellationToken) =>
        _jobCommands.EnqueueStageCapabilityProbeAsync(tenantId, id, expectedVersion, idempotencyKey, correlationId, cancellationToken);

    public Task<ServiceResult<Guid>> EnqueueCancellationAsync(Guid tenantId, Guid id, long expectedVersion, string idempotencyKey, string correlationId, CancellationToken cancellationToken) =>
        _jobCommands.EnqueueCancellationAsync(tenantId, id, expectedVersion, idempotencyKey, correlationId, cancellationToken);

    public Task<ServiceResult<Guid>> EnqueueReconcileAsync(Guid tenantId, Guid id, string idempotencyKey, string correlationId, CancellationToken cancellationToken) =>
        _jobCommands.EnqueueReconcileAsync(tenantId, id, idempotencyKey, correlationId, cancellationToken);

    public Task<ServiceResult<Guid>> EnqueueDeliveryAsync(Guid tenantId, Guid id, string idempotencyKey, string correlationId, CancellationToken cancellationToken) =>
        _jobCommands.EnqueueDeliveryAsync(tenantId, id, idempotencyKey, correlationId, cancellationToken);

    public Task<ServiceResult<Guid>> RetryDeliveryAsync(Guid tenantId, Guid id, string idempotencyKey, string correlationId, CancellationToken cancellationToken) =>
        _jobCommands.RetryDeliveryAsync(tenantId, id, idempotencyKey, correlationId, cancellationToken);

    public Task<ServiceResult<(Stream Content, string MimeType, string FileName)>> OpenDocumentAsync(Guid tenantId, Guid invoiceId, Guid documentId, CancellationToken cancellationToken) =>
        _jobCommands.OpenDocumentAsync(tenantId, invoiceId, documentId, cancellationToken);

    public Task<ServiceResult<Guid>> EnqueueOrderInvoiceReconciliationAsync(Guid tenantId, Guid orderId, string idempotencyKey, string correlationId, CancellationToken cancellationToken) =>
        _jobCommands.EnqueueOrderInvoiceReconciliationAsync(tenantId, orderId, idempotencyKey, correlationId, cancellationToken);

    public Task<ServiceResult<MarketplaceLinkRevocationView>> RevokeMarketplaceLinkAsync(Guid tenantId, Guid invoiceId, Guid deliveryStateId, string idempotencyKey, string correlationId, CancellationToken cancellationToken) =>
        _linkRevocation.RevokeMarketplaceLinkAsync(tenantId, invoiceId, deliveryStateId, idempotencyKey, correlationId, cancellationToken);

    public Task<ServiceResult<InvoiceReviewMarkResult>> MarkReviewedAsync(Guid tenantId, Guid userId, InvoiceReviewMarkCommand command, string correlationId, CancellationToken cancellationToken) =>
        _reviewMarks.MarkReviewedAsync(tenantId, userId, command, correlationId, cancellationToken);

    public Task<ServiceResult<InvoiceReviewClearResult>> ClearReviewMarksAsync(Guid tenantId, Guid userId, InvoiceReviewClearCommand command, string correlationId, CancellationToken cancellationToken) =>
        _reviewMarks.ClearReviewMarksAsync(tenantId, userId, command, correlationId, cancellationToken);

    public Task<ServiceResult<InvoiceReturnMoveResult>> MoveToReturnsAsync(Guid tenantId, Guid userId, InvoiceReturnMoveCommand command, bool undo, string correlationId, CancellationToken cancellationToken) =>
        _returnMoves.MoveToReturnsAsync(tenantId, userId, command, undo, correlationId, cancellationToken);

    public async Task<PageResult<InvoiceListView>> ListAsync(Guid tenantId, int limit, string? after, string? status, CancellationToken cancellationToken)
    {
        var afterId = Decode(after); var query = db.Invoices.AsNoTracking().Where(x => x.TenantId == tenantId
            && db.Orders.Any(order => order.TenantId == tenantId && order.Id == x.OrderId
                && db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == order.ConnectionId && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")))
            && db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == x.ProviderConnectionId && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")));
        if (afterId != Guid.Empty) query = query.Where(x => x.Id.CompareTo(afterId) > 0);
        // The status by its name, with or without underscores; a word it does not know is refused, never answered with every invoice.
        if (!string.IsNullOrWhiteSpace(status))
        {
            if (!EnumNames.TryParse<InvoiceStatus>(status.Replace("_", "", StringComparison.Ordinal), out var parsed))
                throw new ArgumentException("Fatura durumu tanınmadı.", nameof(status));
            query = query.Where(x => x.Status == parsed);
        }
        var rows = await query.OrderBy(x => x.Id).Take(limit + 1).ToListAsync(cancellationToken); var orderIds = rows.Select(x => x.OrderId).Distinct().ToList();
        var numbers = await db.Orders.AsNoTracking().Where(x => x.TenantId == tenantId && orderIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.OrderNumber, cancellationToken);
        var packageIds = rows.Where(x => x.PackageId.HasValue).Select(x => x.PackageId!.Value).Distinct().ToArray();
        var marketplaceNumbers = packageIds.Length == 0
            ? new Dictionary<Guid, string?>()
            : await db.ShipmentPackages.AsNoTracking()
                .Where(x => x.TenantId == tenantId && packageIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.MarketplaceInvoiceNumber, cancellationToken);
        var hasMore = rows.Count > limit; var items = rows.Take(limit).Select(x => new InvoiceListView(x.Id, numbers.GetValueOrDefault(x.OrderId, "—"), x.InvoiceType, InvoiceDraftService.Status(x.Status), x.Currency, x.PayableTotal, InvoiceWorkspaceLabels.ResolveInvoiceNumber(x.InvoiceNumber, x.PackageId is { } packageId ? marketplaceNumbers.GetValueOrDefault(packageId) : null), x.DueAt, x.CreatedAt, x.Version)).ToList();
        return new(items, hasMore ? cursors.Encode(rows[limit - 1].Id) : null, hasMore);
    }

    private Guid Decode(string? cursor) => cursors.TryDecode(cursor, out var id) ? id : throw new ArgumentException("Cursor geçersiz veya süresi dolmuş.", nameof(cursor));
}

internal sealed record InvoiceFiscalDeliveryPackageSnapshot(string? ExternalPackageId, string? CargoProviderExternalId, DateTimeOffset? StatusOccurredAt);
