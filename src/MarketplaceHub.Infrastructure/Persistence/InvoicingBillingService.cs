using System.Data;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// The facade of invoicing: the list, drafts and the Faturalar workspace live here; job commands and write gates
// (InvoiceJobCommands), line resolution (InvoiceLineResolver), the preview and confirmation (InvoiceWorkspaceWorkflow), the
// owner's statements (InvoiceOwnerStatements), link revocation, review marks and return moves are their own classes, built
// once here over the same DbContext, clock and ports.
public sealed partial class InvoicingBillingService : IInvoicingBillingService
{
    private const int WorkspaceCandidateScanBatchSize = 100_000;

    private readonly AppDbContext db;
    private readonly CursorCodec cursors;
    private readonly TimeProvider timeProvider;
    private readonly IInvoiceProviderPort invoiceProvider;
    private readonly IDataProtector _partyProtector;
    private readonly InvoiceLineResolver _lineResolver;
    private readonly InvoiceJobCommands _jobCommands;
    private readonly InvoiceLinkRevocationService _linkRevocation;
    private readonly InvoiceReviewMarkService _reviewMarks;
    private readonly InvoiceReturnMoveService _returnMoves;
    private readonly InvoiceWorkspaceWorkflow _workflow;
    private readonly InvoiceOwnerStatements _ownerStatements;

    public InvoicingBillingService(
        AppDbContext db,
        CursorCodec cursors,
        IDataProtectionProvider dataProtection,
        IPrivateFileStorage files,
        IConfiguration configuration,
        TimeProvider timeProvider,
        IInvoiceProviderPort invoiceProvider,
        IInvoiceMarketplacePort? marketplace = null)
    {
        this.db = db;
        this.cursors = cursors;
        this.timeProvider = timeProvider;
        this.invoiceProvider = invoiceProvider;
        _lineResolver = new(db, timeProvider, invoiceProvider, dataProtection.CreateProtector("MarketplaceHub.InvoiceTaxIdentity.v1"));
        _partyProtector = dataProtection.CreateProtector("MarketplaceHub.InvoicePartySnapshot.v1");
        _jobCommands = new(db, files, configuration, timeProvider, _lineResolver);
        _linkRevocation = new(db, timeProvider, marketplace, _jobCommands);
        _reviewMarks = new(db, timeProvider, ReviewCandidatesAsync);
        _returnMoves = new(db, timeProvider);
        _workflow = new(db, timeProvider, invoiceProvider, _partyProtector, _jobCommands, this);
        _ownerStatements = new(db, timeProvider, invoiceProvider, _jobCommands);
    }

    public Task<ServiceResult<IReadOnlyList<InvoiceWorkspacePreviewItem>>> PreviewWorkspaceInvoicesAsync(Guid tenantId, InvoiceWorkspacePreviewRequest request, CancellationToken cancellationToken) =>
        _workflow.PreviewWorkspaceInvoicesAsync(tenantId, request, cancellationToken);

    public Task<ServiceResult<InvoiceWorkspaceConfirmResult>> ConfirmWorkspaceInvoicesAsync(Guid tenantId, InvoiceWorkspacePreviewConfirmRequest request, string idempotencyKey, string correlationId, CancellationToken cancellationToken) =>
        _workflow.ConfirmWorkspaceInvoicesAsync(tenantId, request, idempotencyKey, correlationId, cancellationToken);

    public Task<ServiceResult<bool>> ConfirmMarketplaceDeliveredAsync(Guid tenantId, Guid orderId, string correlationId, CancellationToken cancellationToken) =>
        _ownerStatements.ConfirmMarketplaceDeliveredAsync(tenantId, orderId, correlationId, cancellationToken);

    public Task<ServiceResult<bool>> ReplaceCancelledInvoiceAsync(Guid tenantId, Guid orderId, string correlationId, CancellationToken cancellationToken) =>
        _ownerStatements.ReplaceCancelledInvoiceAsync(tenantId, orderId, correlationId, cancellationToken);

    public Task<ServiceResult<bool>> ConfirmNoRemoteInvoiceAsync(Guid tenantId, Guid orderId, string correlationId, CancellationToken cancellationToken, bool searchedByOrderNumber = false) =>
        _ownerStatements.ConfirmNoRemoteInvoiceAsync(tenantId, orderId, correlationId, cancellationToken, searchedByOrderNumber);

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

    // The menu counters of Faturalar (every open panel page asks, ~3,150 times a day on live in Nov 2026). The full scan
    // reads every candidate package with its order, invoice, delivery and return state, so its result is kept per tenant
    // while nothing it reads changed (WorkspaceSummaryStampAsync), at most WorkspaceSummaryCacheLifetime. What is kept
    // does not depend on the clock: the uninvoiced count and the delivery times of the packages still waiting for an
    // invoice, from which the due-soon count is taken at each request, so it moves with time exactly as before.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, WorkspaceSummaryCacheEntry> WorkspaceSummaryCache = new();

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, SemaphoreSlim> WorkspaceSummaryGates = new();

    internal static readonly TimeSpan WorkspaceSummaryCacheLifetime = TimeSpan.FromMinutes(5);

    public async Task<PageResult<InvoiceListView>> ListAsync(Guid tenantId, int limit, string? after, string? status, CancellationToken cancellationToken)
    {
        var afterId = Decode(after); var query = db.Invoices.AsNoTracking().Where(x => x.TenantId == tenantId
            && db.Orders.Any(order => order.TenantId == tenantId && order.Id == x.OrderId
                && db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == order.ConnectionId && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")))
            && db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == x.ProviderConnectionId && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")));
        if (afterId != Guid.Empty) query = query.Where(x => x.Id.CompareTo(afterId) > 0);
        if (!string.IsNullOrWhiteSpace(status) && Enum.TryParse<InvoiceStatus>(status, true, out var parsed)) query = query.Where(x => x.Status == parsed);
        var rows = await query.OrderBy(x => x.Id).Take(limit + 1).ToListAsync(cancellationToken); var orderIds = rows.Select(x => x.OrderId).Distinct().ToList();
        var numbers = await db.Orders.AsNoTracking().Where(x => x.TenantId == tenantId && orderIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.OrderNumber, cancellationToken);
        var packageIds = rows.Where(x => x.PackageId.HasValue).Select(x => x.PackageId!.Value).Distinct().ToArray();
        var marketplaceNumbers = packageIds.Length == 0
            ? new Dictionary<Guid, string?>()
            : await db.ShipmentPackages.AsNoTracking()
                .Where(x => x.TenantId == tenantId && packageIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.MarketplaceInvoiceNumber, cancellationToken);
        var hasMore = rows.Count > limit; var items = rows.Take(limit).Select(x => new InvoiceListView(x.Id, numbers.GetValueOrDefault(x.OrderId, "—"), x.InvoiceType, Status(x.Status), x.Currency, x.PayableTotal, InvoiceWorkspaceLabels.ResolveInvoiceNumber(x.InvoiceNumber, x.PackageId is { } packageId ? marketplaceNumbers.GetValueOrDefault(packageId) : null), x.DueAt, x.CreatedAt, x.Version)).ToList();
        return new(items, hasMore ? cursors.Encode(rows[limit - 1].Id) : null, hasMore);
    }

    private InvoicePartySnapshot Snapshot(Invoice invoice, string role, string content, DateTimeOffset now) => new() { Id = Guid.CreateVersion7(), TenantId = invoice.TenantId, InvoiceId = invoice.Id, Role = role, ProtectedContent = _partyProtector.Protect(content), ContentHash = InvoiceBillingRules.Hash(content), CreatedAt = now };

    private Guid Decode(string? cursor) => cursors.TryDecode(cursor, out var id) ? id : throw new ArgumentException("Cursor geçersiz veya süresi dolmuş.", nameof(cursor));

    private static string Status(InvoiceStatus value) => value.ToString().ToUpperInvariant();
}

internal sealed record InvoiceFiscalDeliveryPackageSnapshot(string? ExternalPackageId, string? CargoProviderExternalId, DateTimeOffset? StatusOccurredAt);
