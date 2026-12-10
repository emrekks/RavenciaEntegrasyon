using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The small lookups of the marketplace endpoints (ARC-004): which marketplace a connection is, what an order's finance read
// needs, which file a shipment document points at, and which stores a question sync covers. Read only; every query is
// filtered by the tenant id it is given, so another tenant's connection, order or document is "not found".
public sealed class MarketplaceLookupQueryService(AppDbContext db)
{
    public sealed record ConnectionState(string PlatformCode, string Status);

    public sealed record OrderFinanceTarget(Guid ConnectionId, string OrderNumber, DateTimeOffset OrderedAt);

    // The platform code of the tenant's connection; null when there is none.
    public Task<string?> ConnectionPlatformAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId).Select(x => x.PlatformCode).SingleOrDefaultAsync(cancellationToken);

    public Task<ConnectionState?> ConnectionStateAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId).Select(x => new ConnectionState(x.PlatformCode, x.Status)).SingleOrDefaultAsync(cancellationToken);

    public Task<OrderFinanceTarget?> FindOrderFinanceTargetAsync(Guid tenantId, Guid orderId, CancellationToken cancellationToken) =>
        db.Orders.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == orderId).Select(x => new OrderFinanceTarget(x.ConnectionId, x.OrderNumber, x.OrderedAt)).SingleOrDefaultAsync(cancellationToken);

    // The stored file of a document of the tenant's package (an active file only).
    public Task<FileAsset?> FindShipmentDocumentFileAsync(Guid tenantId, Guid packageId, Guid documentId, CancellationToken cancellationToken) =>
        (from document in db.ShipmentDocuments.AsNoTracking()
         join file in db.FileAssets.AsNoTracking() on new { document.TenantId, FileAssetId = document.FileAssetId } equals new { file.TenantId, FileAssetId = file.Id }
         where document.TenantId == tenantId && document.PackageId == packageId && document.Id == documentId && file.Status == "ACTIVE"
         select file).SingleOrDefaultAsync(cancellationToken);

    // The tenant's stores a question sync covers: of the given platforms (and of one when asked for), active or verified.
    public Task<List<Guid>> QuestionSyncConnectionIdsAsync(Guid tenantId, string[] platforms, string? platformCode, CancellationToken cancellationToken) =>
        db.PlatformConnections.AsNoTracking().Where(row => row.TenantId == tenantId
            && platforms.Contains(row.PlatformCode)
            && (platformCode == null || row.PlatformCode == platformCode)
            && (row.Status == ConnectionStatus.Active || row.Status == ConnectionStatus.Verified))
            .Select(row => row.Id).ToListAsync(cancellationToken);
}
