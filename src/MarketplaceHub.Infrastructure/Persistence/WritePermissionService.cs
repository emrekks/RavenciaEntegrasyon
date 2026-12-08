using MarketplaceHub.Application;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// The connection's "Yazma Durumu" (ARC-012): WritePermission.Evaluate for every line the Yönet window shows. Reads only.
public sealed class WritePermissionService(AppDbContext db, IConfiguration configuration, TimeProvider timeProvider) : IWritePermissionService
{
    internal const string Note = "Satırlar bağlantı düzeyindeki kapıları gösterir. Ürün ve sipariş bazındaki koşullar (etkin teklif, eşleşme, geçerli fiyat, hazır fatura belgesi, paketin durumu) gönderim anında ayrıca denetlenir.";

    // Price and stock go in one request on every marketplace, so their lines are one ("Fiyat ve Stok").
    internal static readonly IReadOnlyList<(string Key, string Label, WriteResource[] Resources, WriteTrigger Trigger)> Lines =
    [
        ("price-stock-change", "Fiyat ve Stok · Anlık Gönderim", [WriteResource.Price, WriteResource.Stock], WriteTrigger.ChangeDispatch),
        ("price-stock-catch-up", "Fiyat ve Stok · Bekleyen Gönderim Taraması", [WriteResource.Price, WriteResource.Stock], WriteTrigger.CatchUpScan),
        ("price-stock-hourly", "Fiyat ve Stok · Saatlik Kontrol", [WriteResource.Price, WriteResource.Stock], WriteTrigger.HourlyReconcile),
        ("price-stock-nightly", "Fiyat ve Stok · Gece Kontrolü", [WriteResource.Price, WriteResource.Stock], WriteTrigger.NightlyReconcile),
        ("price-stock-manual", "Fiyat ve Stok · Platformlarda Güncelle", [WriteResource.Price, WriteResource.Stock], WriteTrigger.ManualPanelSend),
        ("publication", "Ürün Yayını", [WriteResource.Publication], WriteTrigger.Publication),
        ("invoice-link", "Fatura Linki", [WriteResource.InvoiceLink], WriteTrigger.InvoiceLinkDelivery),
        ("shipment", "Kargo İşlemleri", [WriteResource.Shipment], WriteTrigger.OrderAction),
        ("return", "İade Kararları", [WriteResource.Return], WriteTrigger.OrderAction)
    ];

    public async Task<ServiceResult<WritePermissionView>> DiagnoseAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        // A marketplace connection only: the six codes come from the one table of marketplaces (MarketplaceDisplayNames).
        var platform = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId && x.Status != ConnectionStatus.Deleted)
            .Select(x => x.PlatformCode).FirstOrDefaultAsync(cancellationToken);
        var exists = MarketplaceDisplayNames.Of(platform) is not null;
        var snapshot = exists ? await WriteGateSnapshot.LoadAsync(db, configuration, tenantId, connectionId, cancellationToken) : null;
        if (snapshot is null) return ServiceResult<WritePermissionView>.Fail("RESOURCE_NOT_FOUND", "Bağlantı bulunamadı.", 404);
        return ServiceResult<WritePermissionView>.Ok(Diagnose(snapshot, timeProvider.GetUtcNow()));
    }

    internal static WritePermissionView Diagnose(WriteGateSnapshot snapshot, DateTimeOffset now) =>
        new(snapshot.Connection.Id, snapshot.Connection.PlatformCode, now, Lines.Select(line =>
        {
            var result = Combine(line.Resources.Select(resource => WritePermission.Evaluate(snapshot, resource, line.Trigger)).ToList());
            return new WritePermissionLineView(line.Key, line.Label, WritePermissionStates.Of(result.State), result.Reasons, result.SendTimeChecks, result.DelaySeconds);
        }).ToList(), Note);

    // Several resources written by one request: closed when any is, with every reason of each; checked at send when any is.
    internal static WritePermissionResult Combine(IReadOnlyList<WritePermissionResult> results)
    {
        var reasons = results.SelectMany(x => x.Reasons).DistinctBy(x => x.Code).ToList();
        var checks = results.SelectMany(x => x.SendTimeChecks).DistinctBy(x => x.Code).ToList();
        var state = reasons.Count > 0 ? WritePermissionState.Closed : checks.Count > 0 ? WritePermissionState.CheckedAtSend : WritePermissionState.Open;
        return new(state, reasons, checks, results.Count == 0 ? 0 : results.Max(x => x.DelaySeconds));
    }
}
