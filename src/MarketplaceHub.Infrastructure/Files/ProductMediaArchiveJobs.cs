using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace MarketplaceHub.Infrastructure.Files;

// Runs a PRODUCT_MEDIA_ARCHIVE or PRODUCT_MEDIA_ARCHIVE_VERIFY job for the worker. The job always ends as succeeded with a
// note that counts where the archive stands (İşlem Takibi shows it): a picture that cannot be read is a counted state of its
// record (FAILED by reason, SOURCE_GONE, DAMAGED), retried by the record's own schedule, not a failed job that the queue
// would retry as a whole. A database fault still throws and is retried by the queue as for any job.
// One archive job of a tenant runs at a time, whatever the queue holds: each takes a PostgreSQL advisory lock for the
// tenant (released with its connection); a second one is deferred without spending an attempt.
public sealed class ProductMediaArchiveJobRunner(AppDbContext db, ProductMediaArchiveService archive, ProductMediaArchiveOptions options, ILogger<ProductMediaArchiveJobRunner>? logger = null)
{
    public const string DisabledCode = "PRODUCT_MEDIA_ARCHIVE_OFF";
    public const string RunCode = "PRODUCT_MEDIA_ARCHIVE_RUN";
    public const string VerifyCode = "PRODUCT_MEDIA_ARCHIVE_VERIFIED";
    public const string DiskLowCode = "PRODUCT_MEDIA_ARCHIVE_DISK_LOW";
    public const string BusyCode = "PRODUCT_MEDIA_ARCHIVE_BUSY";
    // pg_try_advisory_lock(classid, objid): "MARC" and the tenant.
    private const int LockClass = 0x4D415243;
    private readonly ILogger _log = (ILogger?)logger ?? NullLogger.Instance;

    public static int LockKey(Guid tenantId) => BitConverter.ToInt32(tenantId.ToByteArray(), 0) ^ BitConverter.ToInt32(tenantId.ToByteArray(), 12);

    public async Task<JobExecutionResult> RunAsync(Guid tenantId, Guid jobId, string jobType, CancellationToken cancellationToken)
    {
        if (!options.Enabled) return JobExecutionResult.SuccessWithNote(DisabledCode, "Görsel arşivi kapalı (ProductMediaArchive:Enabled); hiçbir görsel okunmadı.");
        if (jobType == ProductMediaJobTypes.Archive && archive.DiskLow(out var free))
        {
            _log.LogWarning("Picture archive refused to run for tenant {TenantId}: {Free} bytes free on the files disk, below the floor of {Floor}", tenantId, free, options.MinFreeBytes);
            return JobExecutionResult.SuccessWithNote(DiskLowCode, $"Görsel arşivi çalışmadı: dosya diskinde {(free ?? 0) / 1024 / 1024 / 1024} GB boş yer var, en az {options.MinFreeBytes / 1024 / 1024 / 1024} GB gerekiyor.");
        }
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using (var command = new NpgsqlCommand("SELECT pg_try_advisory_lock(@class, @key)", connection))
        {
            command.Parameters.AddWithValue("class", LockClass);
            command.Parameters.AddWithValue("key", LockKey(tenantId));
            if (await command.ExecuteScalarAsync(cancellationToken) is not true)
                return JobExecutionResult.Deferred(BusyCode, "Kiracının başka bir görsel arşivi işi çalışıyor; bu iş kısa süre sonra yeniden denenecek.", TimeSpan.FromMinutes(2));
        }
        // The lock lives as long as its connection: the run asks every few pictures whether the connection still answers
        // and stops (LOCK_LOST) when not, so a dropped connection never lets a second run work beside it for long.
        archive.LockAlive = async token =>
        {
            try
            {
                await using var check = new NpgsqlCommand("SELECT 1", connection);
                return await check.ExecuteScalarAsync(token) is 1;
            }
            catch (Exception exception) when (exception is NpgsqlException or InvalidOperationException or IOException or TimeoutException) { return false; }
        };
        string runNote;
        string code;
        if (jobType == ProductMediaJobTypes.Verify)
        {
            var run = await archive.VerifyAsync(tenantId, jobId, cancellationToken);
            code = VerifyCode;
            runNote = $"Denetim: {run.FilesChecked} arşiv dosyası okundu ({run.FilesDamaged} bozuk), {run.SourcesChecked} kaynak soruldu ({run.SourcesGone} yeni kaybolan, {run.SourcesChanged} değişen, {run.SourceFailures} okunamayan), {run.Orphans} sahipsiz kayıt ve {run.Leftovers} artık dosya silindi"
                + (run.Stopped ? $" (erken durdu: {run.StopReason})." : ".");
        }
        else
        {
            var run = await archive.ArchiveAsync(tenantId, jobId, cancellationToken);
            code = run.StopReason == ProductMediaArchiveService.StopDiskLow ? DiskLowCode : RunCode;
            runNote = $"Bu çalışma: {run.Checked} görsel okundu, {run.Archived} arşivlendi, {run.Repaired} onarıldı ({run.RepairedFromBackup} yedekten), {run.NewVersions} yeni sürüm, {run.Failed} okunamadı, {run.SourceGone} kaynakta yok"
                + (run.KeptUnverified > 0 ? $", {run.KeptUnverified} görsel doğrulanmış asıl gelmediği için uç sunucu kopyasından saklandı" : "")
                + (run.HostBlocked ? ", kaynak sunucu bu sunucuya 403 veriyor" : "")
                + (run.Stopped ? $" (erken durdu: {run.StopReason})." : ".");
        }
        var summary = await archive.SummaryAsync(tenantId, cancellationToken);
        _log.LogInformation("Picture archive state for tenant {TenantId}: {Total} linked, {Archived} archived, {Pending} pending, {Failed} failed {FailedByReason}, {SourceGone} gone at the source, {ArchivedSourceGone} only in the archive, {SourceChanged} changed at the source, {Damaged} damaged, {Bytes} bytes",
            tenantId, summary.Total, summary.Archived, summary.Pending, summary.Failed, summary.FailedByReason, summary.SourceGone, summary.ArchivedSourceGone, summary.SourceChanged, summary.Damaged, summary.Bytes);
        return JobExecutionResult.SuccessWithNote(code, $"{runNote} {ProductMediaArchiveService.Describe(summary)}");
    }
}
