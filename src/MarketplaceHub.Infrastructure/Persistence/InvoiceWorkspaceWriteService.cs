using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The invoice workspace's hand-set statuses and its hidden packages (ARC-004): Shopify's invoice status, the workspace's
// manual status for Shopify, n11, PTT AVM and Pazarama packages, and the list of hidden packages. It runs on the request's
// own context (the idempotency record of the same request is saved with the rows) and keeps what the endpoints did, in the
// same order: the checks and their queries first, the rows after them, one save at the end. Every query and write is
// filtered by the tenant id it is given. The endpoints keep the authorization, the idempotency key and the request's own
// validation, and the answer.
public sealed class InvoiceWorkspaceWriteService(AppDbContext db, TimeProvider timeProvider)
{
    public sealed record ShopifyStatusChange(Guid PackageId, long Version);

    public sealed record ManualStatusChange(int UpdatedCount, int ReopenedCount);

    // A fully cancelled order (its own status CANCELLED) takes no hand-uploaded invoice, no delivery of one and no
    // hand-set invoice status; a partly cancelled order is not cancelled and keeps all three. An invoice already issued
    // is cancelled through Fatura İptal Et, which these checks do not touch.
    public static readonly ServiceError OrderCancelledError = new("ORDER_CANCELLED_INVOICE_LOCKED",
        "Sipariş iptal edildi; bu siparişe fatura yüklenmez, pazaryerine iletilmez ve fatura durumu elle değiştirilmez. Kesilmiş fatura Fatura İptal Et ile iptal edilir.", 409);

    private static readonly HashSet<string> ManualInvoiceStatusPlatforms =
        new([PlatformCodes.Shopify, PlatformCodes.N11, PlatformCodes.PttAvm, PlatformCodes.Pazarama], StringComparer.OrdinalIgnoreCase);

    internal static async Task<bool> OrderCancelledAsync(AppDbContext db, Guid tenantId, Guid orderId, CancellationToken cancellationToken) =>
        !DashboardMetricPolicy.IsInvoiceEligibleOrder(await db.Orders.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Id == orderId).Select(x => x.DerivedStatus).SingleOrDefaultAsync(cancellationToken));

    // Status is PENDING or UPLOADED, checked and upper-cased by the endpoint.
    public async Task<ServiceResult<ShopifyStatusChange>> SetShopifyStatusAsync(Guid tenantId, Guid userId, Guid invoiceId, string status, string correlationId, CancellationToken cancellationToken)
    {
        var invoice = await db.Invoices.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == invoiceId, cancellationToken);
        if (invoice is null) return ServiceResult<ShopifyStatusChange>.Fail("RESOURCE_NOT_FOUND", "Fatura kaydı bulunamadı.", 404);
        var providerPlatform = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == invoice.ProviderConnectionId).Select(x => x.PlatformCode).SingleOrDefaultAsync(cancellationToken);
        if (providerPlatform != PlatformCodes.Shopify) return ServiceResult<ShopifyStatusChange>.Fail("SHOPIFY_INVOICE_ONLY", "Bu manuel durum akışı yalnız Shopify faturaları için kullanılabilir.", 422);
        var orderUsesShopifyConnection = await db.Orders.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.Id == invoice.OrderId && x.ConnectionId == invoice.ProviderConnectionId, cancellationToken);
        if (!orderUsesShopifyConnection) return ServiceResult<ShopifyStatusChange>.Fail("SHOPIFY_INVOICE_ONLY", "Fatura kaydı aynı Shopify bağlantısına ait bir siparişle eşleşmiyor.", 422);
        if (invoice.PackageId is not { } packageId) return ServiceResult<ShopifyStatusChange>.Fail("SHOPIFY_INVOICE_PACKAGE_REQUIRED", "Manuel Shopify fatura durumu bir sipariş paketine bağlı olmalıdır.", 422);
        var package = await db.ShipmentPackages.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == packageId && x.OrderId == invoice.OrderId, cancellationToken);
        if (package is null) return ServiceResult<ShopifyStatusChange>.Fail("SHOPIFY_INVOICE_PACKAGE_REQUIRED", "Shopify sipariş paketi bulunamadı.", 422);
        if (await OrderCancelledAsync(db, tenantId, invoice.OrderId, cancellationToken)) return new(default, OrderCancelledError);
        var now = timeProvider.GetUtcNow();
        package.ManualInvoiceStatus = status;
        package.UpdatedAt = now;
        package.BumpVersion();
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = tenantId,
            ActorUserId = userId,
            Action = "SHOPIFY_INVOICE_STATUS_MANUAL",
            TargetType = "ShipmentPackage",
            TargetId = package.Id.ToString("D"),
            Reason = status,
            CorrelationId = correlationId,
            CreatedAt = now
        });
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<ShopifyStatusChange>.Ok(new(package.Id, package.Version));
    }

    // Status is PENDING or UPLOADED and the ids are one to 200 distinct package ids, checked by the endpoint.
    public async Task<ServiceResult<ManualStatusChange>> SetManualStatusAsync(Guid tenantId, Guid userId, Guid[] packageIds, string status, string correlationId, CancellationToken cancellationToken)
    {
        var packagePlatforms = await (from package in db.ShipmentPackages.AsNoTracking()
                                      join connection in db.PlatformConnections.AsNoTracking() on new { package.TenantId, package.ConnectionId } equals new { connection.TenantId, ConnectionId = connection.Id }
                                      where package.TenantId == tenantId && packageIds.Contains(package.Id)
                                      select new { package.Id, connection.PlatformCode }).ToListAsync(cancellationToken);
        if (packagePlatforms.Count != packageIds.Length) return ServiceResult<ManualStatusChange>.Fail("RESOURCE_NOT_FOUND", "Seçilen fatura siparişlerinin bir kısmı bulunamadı.", 404);
        // Only where the marketplace cannot tell the panel about an invoice uploaded in its own seller panel: Shopify has
        // no invoice of its own, n11, PTT AVM and Pazarama report only invoices sent through the API.
        if (packagePlatforms.Any(x => !ManualInvoiceStatusPlatforms.Contains(x.PlatformCode))) return ServiceResult<ManualStatusChange>.Fail("MANUAL_INVOICE_STATUS_PLATFORM_UNSUPPORTED",
            "Elle fatura durumu yalnızca Shopify, N11, PttAVM ve Pazarama siparişlerinde kullanılabilir; Trendyol ve Hepsiburada faturayı kendileri bildirir. Hiçbir sipariş güncellenmedi.",
            422);
        var packages = await db.ShipmentPackages.Where(x => x.TenantId == tenantId && packageIds.Contains(x.Id)).ToListAsync(cancellationToken);
        // A package of a fully cancelled order refuses the whole request, as a package of another marketplace does.
        var orderIds = packages.Select(package => package.OrderId).Distinct().ToList();
        var cancelled = await db.Orders.AsNoTracking()
            .Where(x => x.TenantId == tenantId && orderIds.Contains(x.Id) && DashboardMetricPolicy.InvoiceExcludedOrderStatuses.Contains(x.DerivedStatus))
            .CountAsync(cancellationToken);
        if (cancelled > 0) return new(default, OrderCancelledError with { Message = $"{cancelled} seçili sipariş iptal edildi; iptal edilen siparişin fatura durumu elle değiştirilmez. Hiçbir sipariş güncellenmedi." });
        var now = timeProvider.GetUtcNow();
        foreach (var package in packages)
        {
            package.ManualInvoiceStatus = status;
            package.UpdatedAt = now;
            package.BumpVersion();
            db.AuditLogs.Add(new AuditLog
            {
                TenantId = tenantId,
                ActorUserId = userId,
                Action = "INVOICE_WORKSPACE_STATUS_MANUAL",
                TargetType = "ShipmentPackage",
                TargetId = package.Id.ToString("D"),
                Reason = status,
                CorrelationId = correlationId,
                CreatedAt = now
            });
        }
        // "Fatura Bekliyor" on an n11, Pazarama or PTT AVM package whose invoice was cancelled reopens it for a new
        // invoice: these marketplaces cannot report that the cancelled invoice's link no longer counts.
        var reopenedCount = status == "PENDING"
            ? await MarketplaceInvoiceReopen.ReopenAsync(db, tenantId,
                packages.Select(package => (package, packagePlatforms.Single(item => item.Id == package.Id).PlatformCode)).ToList(),
                userId, correlationId, now, cancellationToken)
            : 0;
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<ManualStatusChange>.Ok(new(packages.Count, reopenedCount));
    }

    // The ids are one to 200 distinct package ids, checked by the endpoint. Returns how many packages are hidden afterwards.
    public async Task<ServiceResult<int>> SetHiddenAsync(Guid tenantId, Guid userId, Guid[] packageIds, bool hidden, string correlationId, CancellationToken cancellationToken)
    {
        var ownedIds = await db.ShipmentPackages.AsNoTracking().Where(package => package.TenantId == tenantId && packageIds.Contains(package.Id)).Select(package => package.Id).ToListAsync(cancellationToken);
        if (ownedIds.Count != packageIds.Length) return ServiceResult<int>.Fail("RESOURCE_NOT_FOUND", "Seçilen fatura siparişlerinin bir kısmı bulunamadı.", 404);

        var setting = await db.TenantSettings.SingleOrDefaultAsync(item => item.TenantId == tenantId && item.Key == "invoice-workspace-hidden-packages", cancellationToken);
        var hiddenIds = setting is null ? new HashSet<Guid>() : JsonSerializer.Deserialize<HashSet<Guid>>(setting.ValueJson) ?? [];
        // Ids of packages deleted since they were hidden (a reset or a resync) are dropped while the setting is written.
        var storedIds = hiddenIds.ToArray();
        var existingIds = await db.ShipmentPackages.AsNoTracking().Where(package => package.TenantId == tenantId && storedIds.Contains(package.Id)).Select(package => package.Id).ToListAsync(cancellationToken);
        hiddenIds.IntersectWith(existingIds);
        foreach (var packageId in packageIds)
        {
            if (hidden) hiddenIds.Add(packageId);
            else hiddenIds.Remove(packageId);
            db.AuditLogs.Add(new AuditLog
            {
                TenantId = tenantId,
                ActorUserId = userId,
                Action = hidden
                ? "INVOICE_WORKSPACE_PACKAGE_HIDDEN" : "INVOICE_WORKSPACE_PACKAGE_UNHIDDEN",
                TargetType = "ShipmentPackage",
                TargetId = packageId.ToString("D"),
                Reason = hidden ? "HIDDEN" : "VISIBLE",
                CorrelationId = correlationId,
                CreatedAt = timeProvider.GetUtcNow()
            });
        }
        var now = timeProvider.GetUtcNow();
        var json = JsonSerializer.Serialize(hiddenIds);
        if (setting is null) db.TenantSettings.Add(new TenantSetting { TenantId = tenantId, Key = "invoice-workspace-hidden-packages", ValueJson = json, UpdatedAt = now, Version = 1 });
        else { setting.ValueJson = json; setting.UpdatedAt = now; setting.BumpVersion(); }
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<int>.Ok(hiddenIds.Count);
    }
}
