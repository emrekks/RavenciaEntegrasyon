using System.Security.Cryptography;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed partial class ManualOrderInvoiceDocumentService
{
    // The deliveries queued for the document, one job per package. No job ids means every package already confirmed it.
    public sealed record QueuedDeliveries(Guid DocumentId, IReadOnlyList<Guid> JobIds, int InspectionOnlyCount);

    public async Task<ServiceResult<QueuedDeliveries>> QueueDeliveryAsync(Guid tenantId, Guid userId, Guid id, string idempotencyKeyHeader, string correlationId, CancellationToken cancellationToken)
    {
        var document = await db.ManualOrderInvoiceDocuments.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken);
        if (document is null) return ServiceResult<QueuedDeliveries>.Fail("RESOURCE_NOT_FOUND", "Manuel fatura belgesi bulunamadı.", 404);
        if (document.Status != "ACTIVE") return ServiceResult<QueuedDeliveries>.Fail("MANUAL_INVOICE_DOCUMENT_NOT_CURRENT", "Yalnız siparişin güncel manuel fatura belgesi iletilebilir.", 409);
        // As an issued invoice's delivery (DeliveryTargetPackages): a package another one replaced takes no link.
        var packages = await MarketplaceSalesService.CurrentShipmentPackages(db)
            .Where(x => x.TenantId == tenantId && x.OrderId == document.OrderId && x.Status != ShipmentPackageStatus.Cancelled)
            .OrderBy(x => x.Id).ToListAsync(cancellationToken);
        if (packages.Count == 0) return ServiceResult<QueuedDeliveries>.Fail("INVOICE_PACKAGE_REQUIRED", "Siparişte etkin bir paket bulunamadı.", 422);
        // A cancelled order's invoice link is not sent to the marketplace (as EnqueueDeliveryAsync, scan A-2). Only the
        // read-back of a delivery whose earlier result is uncertain still runs: it reads, it never sends.
        if (await InvoiceWorkspaceWriteService.OrderCancelledAsync(db, tenantId, document.OrderId, cancellationToken))
        {
            var packageIds = packages.Select(package => package.Id).ToList();
            var uncertain = (await db.ManualOrderInvoiceDeliveryStates.AsNoTracking()
                    .Where(x => x.TenantId == tenantId && x.DocumentId == document.Id && packageIds.Contains(x.PackageId))
                    .Select(x => new { x.PackageId, x.Status }).ToListAsync(cancellationToken))
                .Where(x => ManualInvoiceDeliveryPolicy.RequiresReadOnlyInspection(x.Status)).Select(x => x.PackageId).ToHashSet();
            packages = packages.Where(package => uncertain.Contains(package.Id)).ToList();
            if (packages.Count == 0) return new(default, InvoiceWorkspaceWriteService.OrderCancelledError);
        }
        if (document.IssuedAt is null) return ServiceResult<QueuedDeliveries>.Fail("INVOICE_DATE_REQUIRED", "Platforma iletim için faturanın tarihi gereklidir.", 422);
        var platformCode = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == document.ConnectionId).Select(x => x.PlatformCode).SingleOrDefaultAsync(cancellationToken);
        if (platformCode is PlatformCodes.Shopify or PlatformCodes.N11 && string.IsNullOrWhiteSpace(document.InvoiceNumber))
            return ServiceResult<QueuedDeliveries>.Fail("INVOICE_NUMBER_REQUIRED", $"{(platformCode == PlatformCodes.N11 ? PlatformCodes.N11 : "Shopify")} siparişine iletim için fatura numarası gereklidir.", 422);
        if (packages.Any(package => package.ConnectionId != document.ConnectionId))
            return ServiceResult<QueuedDeliveries>.Fail("INVOICE_PACKAGE_CONNECTION_MISMATCH", "Sipariş paketleri farklı pazaryeri bağlantılarına bağlı. Belgenin hangi hedeflere gönderileceği güvenle belirlenemedi.", 409);
        var jobs = new List<Guid>();
        var now = timeProvider.GetUtcNow();
        var hash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{document.DocumentUrl}\n{document.InvoiceNumber}\n{document.IssuedAt:O}")));
        var inspectionOnlyCount = 0;
        foreach (var package in packages)
        {
            var state = await db.ManualOrderInvoiceDeliveryStates.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.DocumentId == document.Id && x.PackageId == package.Id, cancellationToken);
            if (state?.Status == "CONFIRMED") continue;
            var inspectionOnly = ManualInvoiceDeliveryPolicy.RequiresReadOnlyInspection(state?.Status);
            if (inspectionOnly) inspectionOnlyCount++;
            var idempotencyDigest = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(idempotencyKeyHeader)));
            var packageKey = $"manual-invoice-delivery:{document.Id:N}:{package.Id:N}";
            var dedup = $"{InvoicingJobTypes.ManualOrderInvoiceDelivery}:{id:N}:{package.Id:N}:{idempotencyDigest}";
            // The same key reaches its own job only while that job is still waiting or running. A finished (failed) job
            // is never answered as "queued": the retry gets a new job, its dedup key told apart by the state version.
            var existing = await db.IntegrationJobs.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.JobType == InvoicingJobTypes.ManualOrderInvoiceDelivery && x.JobDedupKey == dedup, cancellationToken);
            if (existing is { Status: JobStatus.Pending or JobStatus.Leased or JobStatus.RetryScheduled }) { jobs.Add(existing.Id); continue; }
            if (state is not null)
            {
                var activeJob = await db.IntegrationJobs.AsNoTracking()
                    .Where(x => x.TenantId == tenantId && x.JobType == InvoicingJobTypes.ManualOrderInvoiceDelivery
                        && x.EffectIdempotencyKey == state.IdempotencyKey
                        && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled))
                    .OrderByDescending(x => x.CreatedAt).Select(x => (Guid?)x.Id).FirstOrDefaultAsync(cancellationToken);
                if (activeJob is { } activeId) { jobs.Add(activeId); continue; }
                // A cancelled job, or one stopped by a closed store or switch, sent nothing and will not run again, and one the retention removed
                // is long over: its queued state does not hold the document back (a send writes STARTED first). A run that was already
                // under way saves the state with the version it read, and fails on the bump below before it sends.
                if (state.Status == "QUEUED" && !await ReleaseLastDeliveryJobAsync(tenantId, state.IdempotencyKey, now, cancellationToken))
                    return ServiceResult<QueuedDeliveries>.Fail("MANUAL_INVOICE_DELIVERY_ALREADY_RUNNING", "İletim işi başladı ancak durumu kesinleşmedi; yeni bir iletim oluşturulmadı.", 409);
            }
            if (state is null)
            {
                state = new ManualOrderInvoiceDeliveryState
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenantId,
                    DocumentId = document.Id,
                    ConnectionId = package.ConnectionId,
                    PackageId = package.Id,
                    IdempotencyKey = packageKey,
                    RequestHash = hash,
                    Status = "QUEUED",
                    CreatedAt = now,
                    UpdatedAt = now,
                    Version = 1
                };
                db.ManualOrderInvoiceDeliveryStates.Add(state);
            }
            else
            {
                if (!string.Equals(state.RequestHash, hash, StringComparison.Ordinal)) return ServiceResult<QueuedDeliveries>.Fail("MANUAL_INVOICE_DELIVERY_DOCUMENT_CHANGED",
                    "Belirsiz önceki teslimat başka bir belge sürümüne aittir; otomatik tekrar durduruldu.", 409);
                state.ConnectionId = package.ConnectionId;
                state.IdempotencyKey = packageKey;
                if (!inspectionOnly)
                {
                    state.Status = "QUEUED";
                    state.ErrorCode = null;
                }
                state.UpdatedAt = now;
                state.BumpVersion();
            }
            var payload = JsonSerializer.Serialize(new { manualOrderInvoiceDocumentId = document.Id, packageId = package.Id, inspectionOnly });
            var job = IntegrationJobFactory.New(new IntegrationJobRequest(tenantId, package.ConnectionId,
                InvoicingJobTypes.ManualOrderInvoiceDelivery, payload, existing is null ? dedup : $"{dedup}:r{state.Version}", correlationId,
                now)
            {
                EffectIdempotencyKey = packageKey,
                Priority = JobPriorityPolicy.ForUser(InvoicingJobTypes.ManualOrderInvoiceDelivery),
                MaxAttempts = 4,
                CreatedAt = now
            });
            db.IntegrationJobs.Add(job);
            jobs.Add(job.Id);
        }
        if (jobs.Count == 0) return ServiceResult<QueuedDeliveries>.Ok(new(document.Id, [], 0));
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = tenantId,
            ActorUserId = userId,
            Action = "MANUAL_ORDER_INVOICE_DELIVERY_QUEUED",
            TargetType = "Order",
            TargetId = document.OrderId.ToString("D"),
            Reason = $"{jobs.Count} paket",
            CorrelationId = correlationId,
            CreatedAt = now
        });
        try { await db.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            var operationKeys = packages.Select(package => $"manual-invoice-delivery:{document.Id:N}:{package.Id:N}").ToArray();
            var concurrentJobs = await db.IntegrationJobs.AsNoTracking()
                .Where(job => job.TenantId == tenantId && job.JobType == InvoicingJobTypes.ManualOrderInvoiceDelivery
                    && operationKeys.Contains(job.EffectIdempotencyKey)
                    && (job.Status == JobStatus.Pending || job.Status == JobStatus.Leased || job.Status == JobStatus.RetryScheduled))
                .OrderBy(job => job.CreatedAt).Select(job => job.Id).ToArrayAsync(cancellationToken);
            if (concurrentJobs.Length == 0)
                return ServiceResult<QueuedDeliveries>.Fail("MANUAL_INVOICE_DELIVERY_CONFLICT", "İletim durumu eşzamanlı değişti. Sayfayı yenileyip pazaryeri durumunu yeniden kontrol edin.", 409);
            return ServiceResult<QueuedDeliveries>.Ok(new(document.Id, concurrentJobs, inspectionOnlyCount));
        }
        return ServiceResult<QueuedDeliveries>.Ok(new(document.Id, jobs, inspectionOnlyCount));
    }

    // Whether the document's last job sent nothing and never will. A stopped one is cancelled with this write: "Tekrar Gönder" on it in İşlem
    // Takibi would otherwise send the document beside the new job.
    private async Task<bool> ReleaseLastDeliveryJobAsync(Guid tenantId, string effectKey, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var last = await db.IntegrationJobs
            .Where(x => x.TenantId == tenantId && x.JobType == InvoicingJobTypes.ManualOrderInvoiceDelivery && x.EffectIdempotencyKey == effectKey)
            .OrderByDescending(x => x.CreatedAt).FirstOrDefaultAsync(cancellationToken);
        if (last is null || last.Status == JobStatus.Cancelled) return true;
        if (last.Status != JobStatus.Blocked || !OpenJobFailures.SettingBlockCodes.Contains(last.LastErrorCode)) return false;
        JobStateMachine.Cancel(db, last, now, null, "Fatura belgesi yeniden iletime alındı; bu işlemin yerini yenisi aldı.", JobEvent.Publish);
        return true;
    }
}
