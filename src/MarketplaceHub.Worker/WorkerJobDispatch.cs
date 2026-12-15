using System.Text.Json;
using MarketplaceHub.Application;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MarketplaceHub.Worker;

// How the worker hands a leased job to its runner and reads a runner's exception as a job result, moved out of Worker unchanged
// (class split W2). LeasedJobRunner.ExecuteLeasedJobAsync calls it directly.
internal static class WorkerJobDispatch
{
    private static readonly string[] ConnectionFaultMessages =
        ["connection is not open", "connection was closed", "connection is broken", "connection has been closed", "transient failure", "while reading from stream", "exception while connecting"];

    // Which runner takes a job type (one place, tested over every known type in WorkerJobRouteTests); null: none.
    internal enum JobRoute { Import, FactoryReset, ProductMedia, Marketplace, Invoicing }

    internal static JobRoute? RouteOf(string jobType) => jobType switch
    {
        "IMPORT_PREVIEW" or "IMPORT_APPLY" => JobRoute.Import,
        PanelJobTypes.FactoryReset => JobRoute.FactoryReset,
        _ when ProductMediaJobTypes.IsProductMediaJob(jobType) => JobRoute.ProductMedia,
        _ when MarketplaceJobTypes.IsMarketplaceProcessorJob(jobType) => JobRoute.Marketplace,
        _ when InvoicingJobTypes.IsInvoicingJob(jobType) => JobRoute.Invoicing,
        _ => null
    };

    internal static async Task<JobExecutionResult> DispatchAsync(IServiceProvider services, LeasedJob job, CancellationToken cancellationToken)
    {
        switch (RouteOf(job.JobType))
        {
            case JobRoute.Import:
                {
                    var payload = JsonSerializer.Deserialize<ImportJobPayload>(job.PayloadJson);
                    if (payload is null) return JobExecutionResult.Blocked("INVALID_IMPORT_PAYLOAD", "Import job payload could not be parsed.");
                    var processor = services.GetRequiredService<IImportJobProcessor>();
                    var succeeded = await processor.ProcessAsync(job.TenantId, payload.SessionId, payload.Operation, cancellationToken);
                    return succeeded ? JobExecutionResult.Success() : JobExecutionResult.Blocked("IMPORT_JOB_REJECTED", "Import operation was rejected by its current state or validation rules.");
                }
            // Paneli Tamamen Sıfırla: the tenant's own job, not tied to a connection.
            case JobRoute.FactoryReset:
                return await services.GetRequiredService<IPanelFactoryResetService>().RunAsync(job.TenantId, job.Id, job.PayloadJson, cancellationToken);
            // The picture archive: the tenant's own background jobs, not tied to a connection.
            case JobRoute.ProductMedia:
                return await services.GetRequiredService<MarketplaceHub.Infrastructure.Files.ProductMediaArchiveJobRunner>().RunAsync(job.TenantId, job.Id, job.JobType, cancellationToken);
            case JobRoute.Marketplace:
                return await services.GetRequiredService<IMarketplaceJobProcessor>().ProcessAsync(job.TenantId, job.ConnectionId, job.JobType, job.PayloadJson, job.CorrelationId, cancellationToken, job.Id);
            case JobRoute.Invoicing:
                return await services.GetRequiredService<IInvoicingJobProcessor>().ProcessAsync(job.TenantId, job.ConnectionId, job.JobType, job.PayloadJson, job.CorrelationId, cancellationToken);
            default:
                return JobExecutionResult.Dead("UNSUPPORTED_JOB_TYPE", $"Unsupported job type: {job.JobType}");
        }
    }

    internal static JobExecutionResult ExceptionResult(Exception exception) => exception switch
    {
        // Another job of the connection changed the same rows meanwhile. Nothing is wrong with this job: it
        // runs again shortly on fresh data without losing an attempt. The lease service counts consecutive
        // conflicts and lets only the first few go without an attempt (JobConflictPolicy).
        DbUpdateConcurrencyException =>
            JobExecutionResult.Deferred(MarketplaceHub.Infrastructure.Jobs.JobConflictPolicy.ConcurrentUpdate, "Aynı kayıtlar başka bir işlem tarafından güncellendi; işlem kısa süre içinde yeniden çalışacak.", TimeSpan.FromSeconds(Random.Shared.Next(10, 31))),
        // An invoice number or ETTN the provider gave that another invoice already holds (VERITABANI-DAGITIM-11) is no
        // race: a retry meets the same row, so the job goes to review at once and nothing is sent again.
        _ when MarketplaceHub.Infrastructure.Persistence.InvoiceProviderIdentityConflict.Matches(exception) =>
            JobExecutionResult.ManualReview(MarketplaceHub.Infrastructure.Persistence.InvoiceProviderIdentityConflict.Code, MarketplaceHub.Infrastructure.Persistence.InvoiceProviderIdentityConflict.Message),
        // A duplicate insert usually lost a race with another job (a webhook and a poll inserting the same
        // row): the next run finds that row. It is retried a couple of times before it goes to review.
        _ when DataConstraintViolation(exception) is { SqlState: PostgresErrorCodes.UniqueViolation } duplicate =>
            JobExecutionResult.Retry(MarketplaceHub.Infrastructure.Jobs.JobConflictPolicy.DuplicateInsert, $"Aynı kayıt başka bir işlem tarafından eklendi; işlem kısa süre içinde yeniden denenecek. ({duplicate.ConstraintName})", TimeSpan.FromSeconds(Random.Shared.Next(5, 16))),
        // A violated check, foreign key or NOT NULL rule, a value too long or out of range is a data fault that six
        // retries cannot fix.
        _ when DataConstraintViolation(exception) is { } violation =>
            JobExecutionResult.ManualReview("DATABASE_CONSTRAINT_VIOLATION", $"Kayıt bir veritabanı kuralına takıldı ve incelenmeli. ({violation.SqlState} {violation.ConstraintName}: {violation.MessageText.ReplaceLineEndings(" ")})"),
        // Any other error the database reported that is not transient (a serialization failure, deadlock, cancelled
        // query, connection or resource fault is) is still retried, but not under the "transient" code.
        _ when NonTransientDatabaseError(exception) is { } error =>
            JobExecutionResult.Retry("UNHANDLED_EXECUTION_FAILURE", $"Veritabanı beklenmeyen bir hata bildirdi; işlem otomatik deneme sınırı içinde yeniden denenecek. ({error.SqlState}: {error.MessageText.ReplaceLineEndings(" ")})"),
        TimeoutException or HttpRequestException or IOException or System.Data.Common.DbException or DbUpdateException =>
            JobExecutionResult.Retry("TRANSIENT_EXECUTION_FAILURE", $"Geçici altyapı hatası nedeniyle işlem yeniden denenecek. ({Describe(exception)})"),
        // A broken or closed database connection, a disposed service during shutdown or EF's transient-failure
        // wrapper also arrive as InvalidOperationException; they pass, so they are retried.
        InvalidOperationException invalid when IsInfrastructureFault(invalid) =>
            JobExecutionResult.Retry("TRANSIENT_EXECUTION_FAILURE", $"Geçici altyapı hatası nedeniyle işlem yeniden denenecek. ({Describe(exception)})"),
        // Any other InvalidOperationException is surfaced for manual review instead of being silently blocked.
        InvalidOperationException =>
            JobExecutionResult.ManualReview("UNEXPECTED_JOB_STATE", $"İşlem beklenmeyen bir durumla karşılaştı ve incelenmeli. ({Describe(exception)})"),
        JsonException or ArgumentException =>
            JobExecutionResult.Blocked("INVALID_JOB_STATE", $"İşlem verisi veya mevcut durum doğrulaması başarısız oldu. ({Describe(exception)})"),
        _ => JobExecutionResult.Retry("UNHANDLED_EXECUTION_FAILURE", $"Beklenmeyen işlem hatası otomatik deneme sınırı içinde yeniden denenecek. ({Describe(exception)})")
    };

    private static string Describe(Exception exception) => $"{exception.GetType().Name}: {exception.Message.ReplaceLineEndings(" ")}";

    // An InvalidOperationException caused by the database connection or by shutdown, not by the job's data.
    internal static bool IsInfrastructureFault(InvalidOperationException exception)
    {
        if (exception is ObjectDisposedException || string.Equals(exception.Source, "Npgsql", StringComparison.Ordinal)) return true;
        for (Exception? inner = exception.InnerException; inner is not null; inner = inner.InnerException)
            if (inner is NpgsqlException or IOException or System.Net.Sockets.SocketException or TimeoutException or ObjectDisposedException) return true;
        return ConnectionFaultMessages.Any(text => exception.Message.Contains(text, StringComparison.OrdinalIgnoreCase));
    }

    private static PostgresException? DataConstraintViolation(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
            if (current is PostgresException
                {
                    SqlState: PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.CheckViolation or PostgresErrorCodes.StringDataRightTruncation
                        or PostgresErrorCodes.ForeignKeyViolation or PostgresErrorCodes.RestrictViolation or PostgresErrorCodes.NotNullViolation or PostgresErrorCodes.NumericValueOutOfRange
                        or PostgresErrorCodes.InvalidTextRepresentation or PostgresErrorCodes.DatetimeFieldOverflow
                } postgres)
                return postgres;
        return null;
    }

    // A database error that a retry may well not get past. Npgsql marks the transient ones (serialization failure,
    // deadlock, connection and resource faults); a query cancelled by a statement timeout counts as transient too.
    private static PostgresException? NonTransientDatabaseError(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
            if (current is PostgresException postgres)
                return postgres.IsTransient || postgres.SqlState == PostgresErrorCodes.QueryCanceled ? null : postgres;
        return null;
    }

    private sealed record ImportJobPayload(Guid SessionId, string Operation);
}
