using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The change stamp of the order summary and facets caches (OrderQueryService): an answer is reused while the stamp stays.
internal sealed class OrderSummaryStamp(AppDbContext db, TimeProvider timeProvider)
{
    // Changes of the tenant's orders (a label print too: it sets LabelPrintedAt without touching UpdatedAt), packages,
    // return claims, invoices and their deliveries, or connections: any of them can move a counter (SIPARIS-STOK-4).
    // Read in one round trip. It was eight reads, one after the other, on every summary and facets request (live 16 Dec
    // 2026: the stamp is all a cached summary costs, 34 ms median for the request; 3 293 stamps in five days). The same
    // tables, columns and aggregates as ReadByTableAsync, which the tests hold it against.
    internal async Task<string> ReadAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var read = await db.Database.SqlQuery<string>($"""
            SELECT concat_ws('|',
                (SELECT count(*) || ':' || coalesce(extract(epoch FROM max("UpdatedAt"))::text, '') || ':' || coalesce(extract(epoch FROM max("LabelPrintedAt"))::text, '') FROM sales.orders WHERE "TenantId" = {tenantId}),
                (SELECT count(*) || ':' || coalesce(extract(epoch FROM max("UpdatedAt"))::text, '') FROM sales.shipment_packages WHERE "TenantId" = {tenantId}),
                (SELECT coalesce(extract(epoch FROM max("UpdatedAt"))::text, '') FROM sales.return_claims WHERE "TenantId" = {tenantId}),
                (SELECT count(*) || ':' || coalesce(extract(epoch FROM max("UpdatedAt"))::text, '') || ':' || coalesce(sum("Version"), 0) FROM billing.invoices WHERE "TenantId" = {tenantId}),
                (SELECT count(*) || ':' || coalesce(extract(epoch FROM max("UpdatedAt"))::text, '') FROM billing.marketplace_delivery_states WHERE "TenantId" = {tenantId}),
                (SELECT count(*) || ':' || coalesce(extract(epoch FROM max("CompletedAt"))::text, '') FROM billing.marketplace_deliveries WHERE "TenantId" = {tenantId}),
                (SELECT coalesce(sum("Version"), 0)::text FROM integration.platform_connections WHERE "TenantId" = {tenantId}),
                (SELECT count(*) || ':' || coalesce(extract(epoch FROM max("UpdatedAt"))::text, '') || ':' || coalesce(sum("Version"), 0) FROM sales.manual_resends WHERE "TenantId" = {tenantId})) AS "Value"
            """).ToListAsync(cancellationToken);
        return $"{read.Single()}|{timeProvider.GetUtcNow():yyyyMMddHH}";
    }

    // The stamp read table by table, as it was: never a request's path, the reference ReadAsync is tested against
    // (each changes exactly when the other does).
    internal async Task<string> ReadByTableAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var orders = await db.Orders.AsNoTracking().Where(x => x.TenantId == tenantId).GroupBy(_ => 1)
            .Select(group => new { Count = group.Count(), Changed = group.Max(x => (DateTimeOffset?)x.UpdatedAt), LabelPrinted = group.Max(x => x.LabelPrintedAt) }).SingleOrDefaultAsync(cancellationToken);
        var packages = await db.ShipmentPackages.AsNoTracking().Where(x => x.TenantId == tenantId).GroupBy(_ => 1)
            .Select(group => new { Count = group.Count(), Changed = group.Max(x => (DateTimeOffset?)x.UpdatedAt) }).SingleOrDefaultAsync(cancellationToken);
        var claims = await db.ReturnClaims.AsNoTracking().Where(x => x.TenantId == tenantId).MaxAsync(x => (DateTimeOffset?)x.UpdatedAt, cancellationToken);
        var invoices = await db.Invoices.AsNoTracking().Where(x => x.TenantId == tenantId).GroupBy(_ => 1)
            .Select(group => new { Count = group.Count(), Changed = group.Max(x => (DateTimeOffset?)x.UpdatedAt), Versions = group.Sum(x => x.Version) }).SingleOrDefaultAsync(cancellationToken);
        var deliveryStates = await db.MarketplaceDeliveryStates.AsNoTracking().Where(x => x.TenantId == tenantId).GroupBy(_ => 1)
            .Select(group => new { Count = group.Count(), Changed = group.Max(x => (DateTimeOffset?)x.UpdatedAt) }).SingleOrDefaultAsync(cancellationToken);
        var deliveries = await db.MarketplaceDeliveries.AsNoTracking().Where(x => x.TenantId == tenantId).GroupBy(_ => 1)
            .Select(group => new { Count = group.Count(), Completed = group.Max(x => x.CompletedAt) }).SingleOrDefaultAsync(cancellationToken);
        var connections = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId).SumAsync(x => (long)x.Version, cancellationToken);
        return $"{orders?.Count}|{orders?.Changed:O}|{orders?.LabelPrinted:O}|{packages?.Count}|{packages?.Changed:O}|{claims:O}"
            + $"|{invoices?.Count}|{invoices?.Changed:O}|{invoices?.Versions}|{deliveryStates?.Count}|{deliveryStates?.Changed:O}|{deliveries?.Count}|{deliveries?.Completed:O}"
            + $"|{connections}|{timeProvider.GetUtcNow():yyyyMMddHH}"
            + await ManualResendStampAsync(tenantId, cancellationToken);
    }

    // The hand-added re-shipments move the Yeniden Gönderimler counter (added, removed, marked shipped).
    private async Task<string> ManualResendStampAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var manual = await db.ManualResends.AsNoTracking().Where(x => x.TenantId == tenantId).GroupBy(_ => 1)
            .Select(group => new { Count = group.Count(), Changed = group.Max(x => (DateTimeOffset?)x.UpdatedAt), Versions = group.Sum(x => x.Version) }).SingleOrDefaultAsync(cancellationToken);
        return $"|{manual?.Count}|{manual?.Changed:O}|{manual?.Versions}";
    }
}
