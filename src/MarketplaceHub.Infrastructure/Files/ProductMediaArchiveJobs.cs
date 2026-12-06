using MarketplaceHub.Application;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MarketplaceHub.Infrastructure.Files;

// Runs a PRODUCT_MEDIA_ARCHIVE or PRODUCT_MEDIA_ARCHIVE_VERIFY job for the worker. The job always ends as succeeded with a
// note that counts where the archive stands (İşlem Takibi shows it): a picture that cannot be read is a counted state of its
// record (FAILED by reason, SOURCE_GONE, DAMAGED), retried by the record's own schedule, not a failed job that the queue
// would retry as a whole. A database or storage fault still throws and is retried by the queue as for any job.
public sealed class ProductMediaArchiveJobRunner(ProductMediaArchiveService archive, ProductMediaArchiveOptions options, ILogger<ProductMediaArchiveJobRunner>? logger = null)
{
    public const string DisabledCode = "PRODUCT_MEDIA_ARCHIVE_OFF";
    public const string RunCode = "PRODUCT_MEDIA_ARCHIVE_RUN";
    public const string VerifyCode = "PRODUCT_MEDIA_ARCHIVE_VERIFIED";
    private readonly ILogger _log = (ILogger?)logger ?? NullLogger.Instance;

    public async Task<JobExecutionResult> RunAsync(Guid tenantId, Guid jobId, string jobType, CancellationToken cancellationToken)
    {
        if (!options.Enabled) return JobExecutionResult.SuccessWithNote(DisabledCode, "Görsel arşivi kapalı (ProductMediaArchive:Enabled); hiçbir görsel okunmadı.");
        string runNote;
        string code;
        if (jobType == ProductMediaJobTypes.Verify)
        {
            var run = await archive.VerifyAsync(tenantId, jobId, cancellationToken);
            code = VerifyCode;
            runNote = $"Denetim: {run.FilesChecked} arşiv dosyası okundu ({run.FilesDamaged} bozuk), {run.SourcesChecked} kaynak soruldu ({run.SourcesGone} yeni kaybolan, {run.SourcesChanged} değişen, {run.SourceFailures} okunamayan), {run.Orphans} sahipsiz kayıt silindi.";
        }
        else
        {
            var run = await archive.ArchiveAsync(tenantId, jobId, cancellationToken);
            code = RunCode;
            runNote = $"Bu çalışma: {run.Checked} görsel okundu, {run.Archived} arşivlendi, {run.Repaired} onarıldı, {run.NewVersions} yeni sürüm, {run.Failed} okunamadı, {run.SourceGone} kaynakta yok"
                + (run.Stopped ? $" (erken durdu: {run.StopReason})." : ".");
        }
        var summary = await archive.SummaryAsync(tenantId, cancellationToken);
        _log.LogInformation("Picture archive state for tenant {TenantId}: {Total} linked, {Archived} archived, {Pending} pending, {Failed} failed {FailedByReason}, {SourceGone} gone at the source, {ArchivedSourceGone} only in the archive, {SourceChanged} changed at the source, {Damaged} damaged, {Bytes} bytes",
            tenantId, summary.Total, summary.Archived, summary.Pending, summary.Failed, summary.FailedByReason, summary.SourceGone, summary.ArchivedSourceGone, summary.SourceChanged, summary.Damaged, summary.Bytes);
        return JobExecutionResult.SuccessWithNote(code, $"{runNote} {ProductMediaArchiveService.Describe(summary)}");
    }
}
