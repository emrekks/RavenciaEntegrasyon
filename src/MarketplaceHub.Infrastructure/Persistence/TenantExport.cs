using System.IO.Compression;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MarketplaceHub.Infrastructure.Persistence;

// What a workspace takes with it before it is deleted for good (tenant plan 6.2): its products, orders and invoices as workbooks and the
// invoices' PDFs, in one archive written straight into the answer, so no second copy of the PDFs is ever on the disk.
public sealed class TenantExport(IServiceScopeFactory scopes, TimeProvider timeProvider)
{
    private static readonly string[] OrderHeader = ["Pazaryeri", "Mağaza", "Sipariş No", "Sipariş Tarihi", "Durum", "Müşteri", "Ürün", "Stok Kodu", "Barkod", "Adet", "İptal", "İade", "Birim Fiyat", "KDV %", "Sipariş Tutarı", "Para Birimi"];
    private static readonly double[] OrderWidths = [14, 22, 20, 19, 18, 26, 46, 20, 16, 8, 8, 8, 12, 8, 14, 11];
    private static readonly string[] InvoiceHeader = ["Fatura No", "ETTN", "Kesim Tarihi", "Durum", "Pazaryeri", "Sipariş No", "Matrah", "KDV", "Toplam", "Para Birimi"];
    private static readonly double[] InvoiceWidths = [22, 40, 19, 22, 14, 20, 14, 12, 14, 11];

    // A closed workspace of somebody else. The export is recorded: it holds the names of the workspace's customers.
    public async Task<(PlatformTenantChange Outcome, string FileName)> BeginAsync(Guid tenantId, Guid actorUserId, string correlationId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateTenantScope(tenantId);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // The deletion begins under the same lock and waits for an archive asked for a short while ago (TenantDeletionService.ExportTakes).
        if (await TenantReopening.Locked(db, tenantId).SingleOrDefaultAsync(cancellationToken) is not { } tenant) return (PlatformTenantChange.NotFound, "");
        if (tenant.Status != RecordStatus.Disabled) return (PlatformTenantChange.NotClosed, "");
        if (tenant.DeletionStartedAt is not null) return (PlatformTenantChange.BeingDeleted, "");
        var now = timeProvider.GetUtcNow();
        TenantLifecycleService.Audit(db, tenantId, actorUserId, TenantLifecycleService.ExportedAction, "Ürün, sipariş ve fatura listeleri ile fatura PDF'leri", correlationId, now);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (PlatformTenantChange.Done, $"{tenant.Code}-{now.ToOffset(TurkeyClock.Offset):yyyyMMdd}.zip");
    }

    public async Task WriteAsync(Guid tenantId, Stream output, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateTenantScope(tenantId);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var archive = await ZipArchive.CreateAsync(output, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: null, cancellationToken);
        await using (archive)
        {
            var products = await scope.ServiceProvider.GetRequiredService<IProductTransferService>().ExportAsync(tenantId, ProductTransferExportFilter.All, null, null, cancellationToken);
            // No product: no list of them.
            if (products.Succeeded) await AddAsync(archive, "Ürünler.xlsx", new MemoryStream(products.Value!), CompressionLevel.NoCompression, cancellationToken);
            await AddAsync(archive, "Siparişler.xlsx", await JobExportWorkbook.WriteAsync("Siparişler", OrderHeader, OrderWidths, Orders(db, tenantId), cancellationToken), CompressionLevel.NoCompression, cancellationToken);
            await AddAsync(archive, "Faturalar.xlsx", await JobExportWorkbook.WriteAsync("Faturalar", InvoiceHeader, InvoiceWidths, Invoices(db, tenantId), cancellationToken), CompressionLevel.NoCompression, cancellationToken);
            await AddPdfsAsync(archive, db, scope.ServiceProvider.GetRequiredService<IPrivateFileStorage>(), tenantId, cancellationToken);
        }
        // Written for so long that the deletion has begun: the archive may lack what is gone, so the download breaks off instead of ending as a whole one.
        if (await db.Tenants.AsNoTracking().AnyAsync(tenant => tenant.Id == tenantId && tenant.DeletionStartedAt != null, cancellationToken))
            throw new InvalidOperationException($"The archive of tenant {tenantId} was still being written when its deletion began.");
    }

    private static async Task AddPdfsAsync(ZipArchive archive, AppDbContext db, IPrivateFileStorage storage, Guid tenantId, CancellationToken cancellationToken)
    {
        var files = await (
                from document in db.InvoiceDocuments.AsNoTracking()
                join asset in db.FileAssets.AsNoTracking() on document.FileAssetId equals asset.Id
                join invoice in db.Invoices.AsNoTracking() on document.InvoiceId equals invoice.Id
                where document.TenantId == tenantId && asset.TenantId == tenantId && invoice.TenantId == tenantId && asset.MimeType == "application/pdf"
                orderby invoice.IssuedAt, document.CreatedAt, document.Id
                select new { invoice.InvoiceNumber, InvoiceId = invoice.Id, asset.RelativePath, asset.Sha256 }).ToListAsync(cancellationToken);
        var manual = await (
                from document in db.ManualOrderInvoiceDocuments.AsNoTracking()
                join asset in db.FileAssets.AsNoTracking() on document.FileAssetId equals (Guid?)asset.Id
                where document.TenantId == tenantId && asset.TenantId == tenantId && asset.MimeType == "application/pdf"
                orderby document.CreatedAt, document.Id
                select new { document.InvoiceNumber, InvoiceId = document.Id, asset.RelativePath, asset.Sha256 }).ToListAsync(cancellationToken);
        var (names, missing) = (new HashSet<string>(StringComparer.OrdinalIgnoreCase), new List<string>());
        foreach (var file in files.Concat(manual).DistinctBy(file => (file.InvoiceId, file.Sha256)))
        {
            var number = string.Concat((file.InvoiceNumber ?? file.InvoiceId.ToString("N")).Where(letter => char.IsAsciiLetterOrDigit(letter) || letter is '-' or '_'));
            var name = number;
            for (var next = 2; !names.Add(name); next++) name = $"{number}-{next}";
            Stream content;
            try { content = await storage.OpenReadAsync(tenantId, file.RelativePath, cancellationToken); }
            catch (IOException) { missing.Add(name); continue; }
            await AddAsync(archive, $"Fatura PDF/{name}.pdf", content, CompressionLevel.NoCompression, cancellationToken);
        }
        if (missing.Count > 0)
            await AddAsync(archive, "Dosyası Bulunamayan Faturalar.txt", new MemoryStream(System.Text.Encoding.UTF8.GetBytes(string.Join("\r\n", missing))), CompressionLevel.Optimal, cancellationToken);
    }

    private static async Task AddAsync(ZipArchive archive, string name, Stream content, CompressionLevel level, CancellationToken cancellationToken)
    {
        await using (content)
        {
            await using var entry = await archive.CreateEntry(name, level).OpenAsync(cancellationToken);
            await content.CopyToAsync(entry, cancellationToken);
        }
    }

    // A row per line of an order, newest order first.
    private static async IAsyncEnumerable<IReadOnlyList<object?>> Orders(AppDbContext db, Guid tenantId)
    {
        var rows =
            from line in db.OrderLines.AsNoTracking()
            join order in db.Orders.AsNoTracking() on line.OrderId equals order.Id
            join store in db.PlatformConnections.AsNoTracking() on order.ConnectionId equals store.Id
            where line.TenantId == tenantId && order.TenantId == tenantId && store.TenantId == tenantId
            orderby order.OrderedAt descending, order.Id, line.Id
            select new
            {
                store.PlatformCode,
                store.DisplayName,
                order.OrderNumber,
                order.OrderedAt,
                order.DerivedStatus,
                order.CustomerSnapshotJson,
                order.InvoiceAddressSnapshotJson,
                order.ShipmentAddressSnapshotJson,
                line.TitleSnapshot,
                line.Sku,
                line.Barcode,
                line.OrderedQuantity,
                line.CancelledQuantity,
                line.ReturnedQuantity,
                line.UnitPrice,
                line.VatRate,
                order.NetAmount,
                order.Currency
            };
        await foreach (var row in rows.AsAsyncEnumerable())
            yield return [MarketplaceDisplayNames.Of(row.PlatformCode, row.PlatformCode), row.DisplayName, row.OrderNumber, JobExportWorkbook.Time(row.OrderedAt),
                OrderStatus(row.DerivedStatus), OrderSnapshotReader.ResolveCustomerName(row.CustomerSnapshotJson, row.InvoiceAddressSnapshotJson, row.ShipmentAddressSnapshotJson),
                row.TitleSnapshot, row.Sku, row.Barcode,
                JobExportWorkbook.Quantity(row.OrderedQuantity), JobExportWorkbook.Quantity(row.CancelledQuantity), JobExportWorkbook.Quantity(row.ReturnedQuantity),
                row.UnitPrice, JobExportWorkbook.Quantity(row.VatRate), row.NetAmount, row.Currency];
    }

    private static async IAsyncEnumerable<IReadOnlyList<object?>> Invoices(AppDbContext db, Guid tenantId)
    {
        var rows =
            from invoice in db.Invoices.AsNoTracking()
            join order in db.Orders.AsNoTracking() on invoice.OrderId equals order.Id
            join store in db.PlatformConnections.AsNoTracking() on order.ConnectionId equals store.Id
            where invoice.TenantId == tenantId && order.TenantId == tenantId && store.TenantId == tenantId
            orderby invoice.IssuedAt descending, invoice.Id
            select new { invoice.InvoiceNumber, invoice.EttnUuid, invoice.IssuedAt, invoice.Status, store.PlatformCode, order.OrderNumber, invoice.TaxExclusiveTotal, invoice.TaxTotal, invoice.PayableTotal, invoice.Currency };
        await foreach (var row in rows.AsAsyncEnumerable())
            yield return [row.InvoiceNumber, row.EttnUuid, row.IssuedAt is { } issued ? JobExportWorkbook.Time(issued) : null, InvoiceCancellationOutcomePolicy.StatusText(row.Status),
                MarketplaceDisplayNames.Of(row.PlatformCode, row.PlatformCode), row.OrderNumber, row.TaxExclusiveTotal, row.TaxTotal, row.PayableTotal, row.Currency];
    }

    // The words of the order list (status-labels.ts); one without a word here is written as it is stored.
    private static string OrderStatus(string status) => status switch
    {
        "NEW" or "CREATED" => "Yeni",
        "PROCESSING" or "PICKING" => "İşleme Alındı",
        "READY_TO_SHIP" => "Kargoya Hazır",
        "SHIPPED" or "IN_TRANSIT" => "Taşımada",
        "DELIVERED" => "Teslim Edildi",
        "CANCELLED" => "İptal Edildi",
        "PARTIALLY_CANCELLED" => "Kısmi İptal",
        "RETURNED" => "İade Edildi",
        _ => status
    };
}
