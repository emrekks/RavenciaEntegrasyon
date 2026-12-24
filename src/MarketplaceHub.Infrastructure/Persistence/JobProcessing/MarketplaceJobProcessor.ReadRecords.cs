using MarketplaceHub.Application;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// What an order or return read pulled, record by record (the job detail's "Çekilen Kayıtlar"): each order or claim the
// run upserted, with its number, status and what the read did with it. Compared before and after the upsert on the
// values the owner reads (the order's status, its packages' statuses and tracking, the claim's version); nothing about
// the customer is kept. Recorded only while a read job that records its progress runs.
public sealed partial class MarketplaceJobProcessor
{

    // The reads that keep their records, by the kind of record they pull; null for a job that keeps none.
    internal static string? ReadRecordKind(string jobType) => jobType switch
    {
        MarketplaceJobTypes.ReturnSync or MarketplaceJobTypes.HepsiburadaReturnSync or MarketplaceJobTypes.ReturnStatusSync or MarketplaceJobTypes.ReturnReconciliation => "RETURN",
        MarketplaceJobTypes.OrderInvoiceReconciliation or MarketplaceJobTypes.ShopifyOrderInvoiceReconciliation or MarketplaceJobTypes.HepsiburadaOrderInvoiceReconciliation => "INVOICE",
        MarketplaceJobTypes.ProductSync or MarketplaceJobTypes.ShopifyProductSync or MarketplaceJobTypes.HepsiburadaProductSync => "PRODUCT",
        MarketplaceJobTypes.QuestionSync => "QUESTION",
        MarketplaceJobTypes.TrendyolFinanceSync or MarketplaceJobTypes.PazaramaFinanceSync or MarketplaceJobTypes.N11SettlementSync or MarketplaceJobTypes.HepsiburadaFinanceSync => "FINANCE",
        MarketplaceJobTypes.OrderReconciliation or MarketplaceJobTypes.ShopifyOrderReconciliation or MarketplaceJobTypes.TrendyolOrderCargoInfoReconciliation => "ORDER",
        _ => RecordsReadProgress(jobType) ? "ORDER" : null
    };

    // RecordInvoiceRead (a package the invoice check read) moved with the check into InvoiceReconciliationService, and
    // RecordProductRead (a product the catalog read pulled) with the import into CatalogImportService.


    // Stores what this run pulled on the job's summary row, joined to earlier slices of the same job, and returns the job's
    // counts so far. Display only: a
    // failed write never fails the read it describes.
    private async Task<JobReadCounts?> FlushReadRecordsAsync(Guid tenantId, Guid? jobId, CancellationToken cancellationToken, bool final = false)
    {
        if (jobId is not { } id || !run.ReadRecordingEnabled) return null;
        try
        {
            var row = await db.JobReadSummaries.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.JobId == id, cancellationToken);
            // A finished read that pulled nothing still says so ("0 kayıt"), instead of looking like an old job.
            if (run.ReadRecorder.IsEmpty && (row is not null || !final)) return row is null ? null : new JobReadCounts(row.Received, row.Inserted, row.Updated, row.Unchanged, row.Skipped, row.Failed);
            var previous = row is null ? JobReadCounts.Zero : new JobReadCounts(row.Received, row.Inserted, row.Updated, row.Unchanged, row.Skipped, row.Failed);
            var kind = row?.Kind ?? run.ReadRecorder.Kind ?? run.ReadRecordingKind;
            // A slice hands its attempt back (JobLeaseService.CompleteAsync), so a second attempt means an earlier one failed.
            var retry = row is not null && await db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.Id == id && x.AttemptCount > 1, cancellationToken);
            var (counts, kept, omitted) = run.ReadRecorder.MergeWith(previous, row is null ? [] : JobReadRecorder.Deserialize(row.RecordsJson), row?.Omitted ?? 0, JobReadRecorder.Cap(kind), retry);
            var json = JobReadRecorder.Serialize(kept);
            var now = timeProvider.GetUtcNow().ToUniversalTime();
            // Written past the change tracker: after a failed run it may still hold that run's half-applied entities,
            // which must not be saved along with the summary.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO integration.job_read_summaries ("Id", "TenantId", "JobId", "Kind", "Received", "Inserted", "Updated", "Unchanged", "Skipped", "Failed", "Omitted", "RecordsJson", "UpdatedAt")
                VALUES ({Guid.CreateVersion7()}, {tenantId}, {id}, {kind}, {counts.Received}, {counts.Inserted}, {counts.Updated}, {counts.Unchanged}, {counts.Skipped}, {counts.Failed}, {omitted}, {json}, {now})
                ON CONFLICT ("JobId") DO UPDATE SET "Received" = EXCLUDED."Received", "Inserted" = EXCLUDED."Inserted", "Updated" = EXCLUDED."Updated",
                    "Unchanged" = EXCLUDED."Unchanged", "Skipped" = EXCLUDED."Skipped", "Failed" = EXCLUDED."Failed", "Omitted" = EXCLUDED."Omitted",
                    "RecordsJson" = EXCLUDED."RecordsJson", "UpdatedAt" = EXCLUDED."UpdatedAt"
                """, cancellationToken);
            run.ReadRecorder.Reset();
            return counts;
        }
        catch (Exception exception) when (DatabaseFaults.IsStoreFault(exception) || exception is System.Text.Json.JsonException)
        {
            run.ReadRecorder.Reset();
            return null;
        }
    }
}

