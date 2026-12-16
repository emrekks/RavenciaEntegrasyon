using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam.ErrorMapping;
using MarketplaceHub.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed partial class JobOperationsService(AppDbContext db, TimeProvider timeProvider) : IJobOperationsService
{
    public async Task<IReadOnlyList<JobCountView>> CountAsync(Guid tenantId, DateTimeOffset? since, IReadOnlyList<string>? platforms, CancellationToken cancellationToken)
    {
        var query = db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenantId);
        if (since is { } from) query = InWindow(query, from);
        query = OfPlatforms(query, tenantId, platforms);
        // A job that only continues in windows (RETRY_SCHEDULED with SLICE_CONTINUES) is counted apart: it is running, not retrying.
        // A failed job the owner marked as seen is counted apart too (JobCountView.Acknowledged).
        var groups = await query
            .GroupBy(x => new
            {
                x.Status,
                x.JobType,
                Continuing = x.Status == JobStatus.RetryScheduled && x.LastErrorCode == JobExecutionResult.ContinueCode,
                Acknowledged = db.IntegrationJobAcknowledgements.Any(mark => mark.JobId == x.Id && mark.AcknowledgedAt >= (x.CompletedAt ?? x.CreatedAt))
            })
            .Select(group => new { group.Key.Status, group.Key.JobType, group.Key.Continuing, group.Key.Acknowledged, Count = group.Count() })
            .ToListAsync(cancellationToken);
        return groups
            .GroupBy(group => (Status: group.Continuing ? ContinuingStatus : JobStatusText(group.Status), group.JobType, Acknowledged: group.Acknowledged && JobAcknowledgements.Acknowledgeable.Contains(group.Status)))
            .Select(group => new JobCountView(group.Key.Status, group.Key.JobType, group.Sum(item => item.Count), group.Key.Acknowledged))
            .ToList();
    }

    public async Task<IReadOnlyList<JobSummaryView>> ListAsync(Guid tenantId, JobListQuery listQuery, CancellationToken cancellationToken)
    {
        var query = FilteredJobs(tenantId, listQuery);
        if (query is null) return [];
        var jobs = await query.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Take(listQuery.EffectiveLimit).ToListAsync(cancellationToken);
        return await SummariesAsync(tenantId, jobs, cancellationToken);
    }

    public async Task<ServiceResult<PageResult<JobSummaryView>>> PageAsync(Guid tenantId, JobListQuery listQuery, CancellationToken cancellationToken)
    {
        var query = FilteredJobs(tenantId, listQuery);
        if (query is null) return ServiceResult<PageResult<JobSummaryView>>.Ok(new([], null, false));
        (DateTimeOffset CreatedAt, Guid Id)? cursor = null;
        if (!string.IsNullOrWhiteSpace(listQuery.After))
        {
            if (!JobListCursor.TryDecode(listQuery.After, out var afterCreatedAt, out var afterId))
                return ServiceResult<PageResult<JobSummaryView>>.Fail("JOB_CURSOR_INVALID", "Listenin devamı okunamadı. Listeyi yenileyip tekrar deneyin.", 400);
            cursor = (afterCreatedAt, afterId);
        }
        if (listQuery.GroupByModel) return ServiceResult<PageResult<JobSummaryView>>.Ok(await ModelGroupedPageAsync(tenantId, query, cursor, listQuery.EffectiveLimit, cancellationToken));
        if (cursor is { } after) query = AfterPosition(query, after.CreatedAt, after.Id);
        var limit = listQuery.EffectiveLimit;
        var rows = await query.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Take(limit + 1).ToListAsync(cancellationToken);
        var hasMore = rows.Count > limit;
        var jobs = hasMore ? rows.Take(limit).ToList() : rows;
        var nextCursor = hasMore ? JobListCursor.Encode(jobs[^1].CreatedAt, jobs[^1].Id) : null;
        return ServiceResult<PageResult<JobSummaryView>>.Ok(new(await SummariesAsync(tenantId, jobs, cancellationToken), nextCursor, hasMore));
    }

    // The jobs after a page's last one, in the page's order: newest first, Id breaking ties among jobs created in the
    // same instant (compared by PostgreSQL, so the order is the index's).
    private static IQueryable<IntegrationJob> AfterPosition(IQueryable<IntegrationJob> query, DateTimeOffset createdAt, Guid id) =>
        query.Where(x => x.CreatedAt < createdAt || (x.CreatedAt == createdAt && x.Id.CompareTo(id) < 0));

    // The jobs up to and including that position: what earlier pages held (the cursor is their last job).
    private static IQueryable<IntegrationJob> UpToPosition(IQueryable<IntegrationJob> query, DateTimeOffset createdAt, Guid id) =>
        query.Where(x => x.CreatedAt > createdAt || (x.CreatedAt == createdAt && x.Id.CompareTo(id) >= 0));

    // Null when a filter can never match (an unknown status), so the caller answers with an empty list.
    private IQueryable<IntegrationJob>? FilteredJobs(Guid tenantId, JobListQuery listQuery)
    {
        var query = db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenantId);
        if (!string.IsNullOrWhiteSpace(listQuery.Status))
        {
            // One status or several separated by commas (the list's state filters ask for all of their statuses at once).
            // CONTINUING stands for a job that continues in windows (RETRY_SCHEDULED with SLICE_CONTINUES); RETRY_SCHEDULED leaves it out.
            var statuses = new List<JobStatus>();
            var continuing = false;
            foreach (var part in listQuery.Status.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (string.Equals(part, ContinuingStatus, StringComparison.OrdinalIgnoreCase)) { continuing = true; continue; }
                if (!TryParseStatus(part, out var parsed)) return null;
                statuses.Add(parsed);
            }
            if (statuses.Count == 0 && !continuing) return null;
            const string continueCode = JobExecutionResult.ContinueCode;
            query = query.Where(x => (statuses.Contains(x.Status) && !(x.Status == JobStatus.RetryScheduled && x.LastErrorCode == continueCode))
                || (continuing && x.Status == JobStatus.RetryScheduled && x.LastErrorCode == continueCode));
        }
        if (listQuery.Since is { } since) query = InWindow(query, since);
        if (listQuery.JobTypes is { Count: > 0 } jobTypes)
        {
            var types = jobTypes.Select(type => type.Trim().ToUpperInvariant()).Where(type => type.Length > 0).Distinct().ToArray();
            query = query.Where(x => types.Contains(x.JobType));
        }
        if (listQuery.Ids is { } ids)
        {
            // Ids asked for but none readable: nothing matches (never the whole list).
            if (ids.Count == 0) return null;
            var wanted = ids.Distinct().Take(JobListQuery.MaximumIds).ToArray();
            query = query.Where(x => wanted.Contains(x.Id));
        }
        if (!string.IsNullOrWhiteSpace(listQuery.Search)) query = MatchingSearch(query, listQuery.Search);
        return OfPlatforms(query, tenantId, listQuery.Platforms);
    }

    // The jobs one identifier names, each matched whole: the job id (when the term is a GUID), the correlation id, or a
    // string value in the payload (externalOrderId, externalPackageId, ...), matched with its quotes so "123" does not
    // find "51234". No index serves it; the tenant's jobs are scanned once per search, which their size allows.
    internal static IQueryable<IntegrationJob> MatchingSearch(IQueryable<IntegrationJob> query, string search)
    {
        var term = search.Trim();
        if (term.Length > JobListQuery.MaximumSearchLength) term = term[..JobListQuery.MaximumSearchLength];
        Guid? id = Guid.TryParse(term, out var parsed) ? parsed : null;
        var payloadValue = term.Length >= JobListQuery.MinimumPayloadSearchLength && !term.Contains('"') && !term.Contains('\\')
            ? $"\"{term}\""
            : null;
        return query.Where(x => (id != null && x.Id == id) || x.CorrelationId == term || (payloadValue != null && x.PayloadJson.Contains(payloadValue)));
    }

    // The jobs a period ("Son 24 saat", "Son 7 gün") shows, the counts and the list alike: created in it, finished in it
    // (its last activity), or still open (waiting, running or to be retried). An approval check that has waited for days
    // is still shown in the last 24 hours (P7 of the 1 Nov 2026 review).
    internal static IQueryable<IntegrationJob> InWindow(IQueryable<IntegrationJob> query, DateTimeOffset since)
    {
        var from = since.ToUniversalTime();
        return query.Where(x => x.CreatedAt >= from || x.CompletedAt >= from
            || x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled);
    }

    // The same rule for one job, for the tests and any in-memory check.
    internal static bool IsInWindow(IntegrationJob job, DateTimeOffset since) =>
        InWindow(new[] { job }.AsQueryable(), since).Any();

    // Jobs whose connection belongs to one of the platforms (PlatformCode, e.g. TRENDYOL, TRENDYOL_EFATURAM). A job
    // without a connection has no platform, so it is left out whenever a platform is chosen.
    private IQueryable<IntegrationJob> OfPlatforms(IQueryable<IntegrationJob> query, Guid tenantId, IReadOnlyList<string>? platforms)
    {
        var codes = (platforms ?? []).Select(code => code.Trim().ToUpperInvariant()).Where(code => code.Length > 0).Distinct().ToArray();
        if (codes.Length == 0) return query;
        return query.Where(x => x.ConnectionId != null && db.PlatformConnections.Any(connection =>
            connection.TenantId == tenantId && connection.Id == x.ConnectionId && codes.Contains(connection.PlatformCode)));
    }

    private async Task<IReadOnlyList<JobSummaryView>> SummariesAsync(Guid tenantId, List<IntegrationJob> jobs, CancellationToken cancellationToken)
    {
        var failures = await FailureTimes(jobs, cancellationToken);
        var jobIds = jobs.Select(job => job.Id).ToArray();
        var lastAttemptStarts = jobIds.Length == 0
            ? new Dictionary<Guid, DateTimeOffset>()
            : await db.JobAttempts.AsNoTracking()
                .Where(attempt => attempt.TenantId == tenantId && jobIds.Contains(attempt.JobId))
                .GroupBy(attempt => attempt.JobId)
                .Select(group => new { JobId = group.Key, StartedAt = group.Max(attempt => attempt.StartedAt) })
                .ToDictionaryAsync(attempt => attempt.JobId, attempt => attempt.StartedAt, cancellationToken);
        var batchCounts = jobs.GroupBy(job => job.CorrelationId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var platforms = await ConnectionPlatformsAsync(tenantId, jobs, cancellationToken);
        var marks = jobIds.Length == 0
            ? []
            : await db.IntegrationJobAcknowledgements.AsNoTracking()
                .Where(mark => mark.TenantId == tenantId && jobIds.Contains(mark.JobId))
                .ToDictionaryAsync(mark => mark.JobId, cancellationToken);
        return jobs.Select(job =>
        {
            lastAttemptStarts.TryGetValue(job.Id, out var lastAttemptStartedAt);
            var summary = Summary(
                job,
                failures.GetValueOrDefault(job.Id),
                batchCounts.GetValueOrDefault(job.CorrelationId, 1),
                lastAttemptStarts.ContainsKey(job.Id) ? lastAttemptStartedAt : null,
                job.ConnectionId is Guid connectionId ? platforms.GetValueOrDefault(connectionId) : null);
            // A mark holds only while the job is still the failure that was seen (JobAcknowledgements.Holds).
            return marks.TryGetValue(job.Id, out var mark) && JobAcknowledgements.Holds(job, mark)
                ? summary with { AcknowledgedAt = mark.AcknowledgedAt, AcknowledgedBy = mark.AcknowledgedByName }
                : summary;
        }).ToList();
    }

    // platforms keeps the jobs of those connection platforms, like the list and the counts (none = every job).
    public async Task<IReadOnlyList<JobTypeMetricView>> MetricsAsync(Guid tenantId, TimeSpan window, IReadOnlyList<string>? platforms, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var since = now - window;
        var codes = (platforms ?? []).Select(code => code.Trim().ToUpperInvariant()).Where(code => code.Length > 0).Distinct().ToArray();
        var anyPlatform = codes.Length == 0;
        // A waiting check (the marketplace was still processing) is not a failed attempt.
        var waitingCodes = JobWaitingPolicy.Codes.ToArray();
        var attempts = await db.Database.SqlQuery<JobAttemptMetricRow>($"""
            SELECT job."JobType" AS "JobType",
                   count(*)::int AS "Attempts",
                   count(*) FILTER (WHERE attempt."CompletedAt" IS NOT NULL AND NOT attempt."Succeeded"
                       AND NOT coalesce(attempt."ErrorCode" = ANY({waitingCodes}), false))::int AS "Failed",
                   avg(wait.seconds) AS "AverageWaitSeconds",
                   percentile_cont(0.95) WITHIN GROUP (ORDER BY wait.seconds) AS "P95WaitSeconds",
                   avg(run.seconds) AS "AverageDurationSeconds",
                   percentile_cont(0.95) WITHIN GROUP (ORDER BY run.seconds) AS "P95DurationSeconds"
            FROM integration.job_attempts attempt
            JOIN integration.jobs job ON job."Id" = attempt."JobId"
            -- Only first attempts whose job still carries the original AvailableAt: a retry moves it
            -- past the attempt start, which would otherwise count as a zero wait.
            CROSS JOIN LATERAL (SELECT CASE WHEN attempt."AttemptNumber" = 1 AND job."AttemptCount" <= 1 AND job."AvailableAt" <= attempt."StartedAt"
                THEN EXTRACT(EPOCH FROM attempt."StartedAt" - job."AvailableAt")::double precision END AS seconds) wait
            CROSS JOIN LATERAL (SELECT EXTRACT(EPOCH FROM attempt."CompletedAt" - attempt."StartedAt")::double precision AS seconds) run
            WHERE attempt."TenantId" = {tenantId} AND attempt."StartedAt" >= {since}
              AND ({anyPlatform} OR EXISTS (SELECT 1 FROM integration.platform_connections connection
                  WHERE connection."TenantId" = {tenantId} AND connection."Id" = job."ConnectionId" AND connection."PlatformCode" = ANY({codes})))
            GROUP BY job."JobType"
            """).ToListAsync(cancellationToken);
        // Queue phase 1A: the lanes that ran each type's attempts (recorded since phase 0; older attempts have none).
        var laneRows = await db.Database.SqlQuery<JobLaneMetricRow>($"""
            SELECT job."JobType" AS "JobType", attempt."Lane" AS "Lane", count(*)::int AS "Attempts",
                   count(*) FILTER (WHERE attempt."Borrowed")::int AS "Borrowed"
            FROM integration.job_attempts attempt
            JOIN integration.jobs job ON job."Id" = attempt."JobId"
            WHERE attempt."TenantId" = {tenantId} AND attempt."StartedAt" >= {since} AND attempt."Lane" IS NOT NULL
              AND ({anyPlatform} OR EXISTS (SELECT 1 FROM integration.platform_connections connection
                  WHERE connection."TenantId" = {tenantId} AND connection."Id" = job."ConnectionId" AND connection."PlatformCode" = ANY({codes})))
            GROUP BY job."JobType", attempt."Lane"
            """).ToListAsync(cancellationToken);
        var lanesByType = laneRows.GroupBy(row => row.JobType, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<JobTypeLaneView>)[.. group.OrderByDescending(row => row.Attempts).ThenBy(row => row.Lane, StringComparer.Ordinal)
                .Select(row => new JobTypeLaneView(QueueHealthService.LaneCode(row.Lane), row.Attempts, row.Borrowed))], StringComparer.Ordinal);
        // Queued counts only jobs a slot could take now, as the lane metrics do: one waiting for its connection's
        // busy lock group or quota backoff is not counted.
        var platformConnections = anyPlatform
            ? null
            : (await db.PlatformConnections.AsNoTracking().Where(connection => connection.TenantId == tenantId && codes.Contains(connection.PlatformCode)).Select(connection => connection.Id).ToListAsync(cancellationToken)).ToHashSet();
        var queue = (await QueueHealthService.RunnableDepthAsync(db, tenantId, now, cancellationToken))
            .Where(row => platformConnections is null || row.ConnectionId is { } connectionId && platformConnections.Contains(connectionId))
            .GroupBy(row => row.JobType)
            .Select(group => new { JobType = group.Key, Queued = group.Where(row => !row.Running).Sum(row => row.Count), Running = group.Where(row => row.Running).Sum(row => row.Count) })
            .ToDictionary(row => row.JobType);
        var rows = attempts.ToDictionary(row => row.JobType);
        return rows.Keys.Union(queue.Keys)
            .Select(jobType =>
            {
                rows.TryGetValue(jobType, out var attempt);
                queue.TryGetValue(jobType, out var depth);
                return new JobTypeMetricView(
                    jobType,
                    attempt?.Attempts ?? 0,
                    attempt?.Failed ?? 0,
                    Round(attempt?.AverageWaitSeconds),
                    Round(attempt?.P95WaitSeconds),
                    Round(attempt?.AverageDurationSeconds),
                    Round(attempt?.P95DurationSeconds),
                    depth?.Queued ?? 0,
                    depth?.Running ?? 0,
                    lanesByType.GetValueOrDefault(jobType) ?? []);
            })
            .OrderByDescending(row => row.Queued + row.Running)
            .ThenByDescending(row => row.Attempts)
            .ToList();

        static double? Round(double? value) => value is { } number ? Math.Round(number, 1) : null;
    }

    private sealed record JobLaneMetricRow(string JobType, string Lane, int Attempts, int Borrowed);

    private sealed record JobAttemptMetricRow(string JobType, int Attempts, int Failed, double? AverageWaitSeconds, double? P95WaitSeconds, double? AverageDurationSeconds, double? P95DurationSeconds);

    public async Task<ServiceResult<JobDetailView>> GetAsync(Guid tenantId, Guid jobId, CancellationToken cancellationToken)
    {
        var job = await db.IntegrationJobs.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == jobId, cancellationToken);
        return job is null
            ? ServiceResult<JobDetailView>.Fail("JOB_NOT_FOUND", "İşlem kaydı bulunamadı; silinmiş ya da kapatılmış olabilir.", 404)
            : ServiceResult<JobDetailView>.Ok(await DetailAsync(job, cancellationToken));
    }

    public const string DestructiveRetryCode = "JOB_RETRY_NEEDS_CONFIRMATION";

    public async Task<ServiceResult<JobDetailView>> RetryAsync(Guid tenantId, Guid jobId, CancellationToken cancellationToken)
    {
        var job = await db.IntegrationJobs.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == jobId, cancellationToken);
        if (job is null) return ServiceResult<JobDetailView>.Fail("JOB_NOT_FOUND", "İşlem kaydı bulunamadı; silinmiş ya da kapatılmış olabilir.", 404);
        if (job.Status is JobStatus.Leased or JobStatus.Pending or JobStatus.RetryScheduled or JobStatus.Succeeded or JobStatus.Cancelled)
            return ServiceResult<JobDetailView>.Fail("JOB_NOT_RETRYABLE", "Bu işlem şu anki durumunda yeniden denenemez.", 409);
        // IND-004: a reset that deletes data runs only with a fresh confirmation, never from an old failed job.
        if (Jobs.JobTypeRegistry.IsDestructive(job.JobType))
            return ServiceResult<JobDetailView>.Fail(DestructiveRetryCode, job.JobType == PanelJobTypes.FactoryReset
                ? "Yarım kalan bir sıfırlama buradan yeniden çalıştırılamaz; Ayarlar › Veri'den yeni bir sıfırlama başlatın (onay ve parola yeniden istenir)."
                : "Yarım kalan bir bağlantı sıfırlaması buradan yeniden çalıştırılamaz; Entegrasyonlar'da bağlantının Verileri Sıfırla › Tam Sıfırlama menüsünden yeniden başlatın (onay ve parola yeniden istenir).", 409);

        // An old product write of a card is not run again while another send of the card runs: both would answer for the
        // same barcodes (review of 2 Dec 2026, item 6; CatalogService's rule for Yayınla).
        if (await AnotherProductWriteRunsAsync(job, cancellationToken))
            return ServiceResult<JobDetailView>.Fail(CatalogPublicationService.PublicationWriteInProgressCode, CatalogPublicationService.PublicationWriteInProgressMessage, 409);

        var now = timeProvider.GetUtcNow();
        if (job.JobType == InvoicingJobTypes.InvoiceSubmit)
        {
            var invoiceId = PayloadGuid(job.PayloadJson, "invoiceId");
            if (invoiceId is null) return ServiceResult<JobDetailView>.Fail("INVOICE_JOB_PAYLOAD_INVALID", "Bu gönderim işinde geçerli bir fatura bulunamadı; faturayı Faturalar ekranından yeniden gönderin.", 409);
            var invoice = await db.Invoices.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == invoiceId.Value, cancellationToken);
            if (invoice is null) return ServiceResult<JobDetailView>.Fail("INVOICE_NOT_FOUND", "Yeniden denenecek fatura kaydı bulunamadı.", 404);
            if (!PrepareInvoiceSubmitRetry(invoice, now))
                return ServiceResult<JobDetailView>.Fail("INVOICE_STATE_NOT_RETRYABLE", $"Fatura mevcut durumu ({invoice.Status}) ile güvenli biçimde yeniden gönderilemez. Önce fatura kaydındaki işlemi tamamlayın.", 409);
            job.Priority = Math.Min(job.Priority, InvoiceJobCommands.InvoiceJobPriority(job.JobType));
        }
        // A cancellation the owner's later steps overtook (the invoice was completed since) is not sent from its old job.
        if (await InvoiceCancellationRequests.RetryRefusalAsync(db, job, cancellationToken) is { } refusal) return new(null, refusal);

        // The retry's attempt is spent on running the job: a busy lock or quota wait right after it keeps the attempt.
        JobStateMachine.Retry(db, job, now, JobEvent.Publish);
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<JobDetailView>.Ok(await DetailAsync(job, cancellationToken));
    }

    // A product create, update or archive ("<kind>:<connection>:<product>:...") whose card has another one queued, running
    // or waiting to retry on the same connection.
    private async Task<bool> AnotherProductWriteRunsAsync(IntegrationJob job, CancellationToken cancellationToken)
    {
        if (job.JobType is not (MarketplaceJobTypes.ProductCreate or MarketplaceJobTypes.ProductUpdate or MarketplaceJobTypes.ProductArchive) || job.ConnectionId is null) return false;
        var parts = job.JobDedupKey.Split(':');
        if (parts.Length < 3) return false;
        var card = $"{parts[1]}:{parts[2]}:";
        return await db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == job.TenantId && x.ConnectionId == job.ConnectionId && x.Id != job.Id
            && (x.JobType == MarketplaceJobTypes.ProductCreate || x.JobType == MarketplaceJobTypes.ProductUpdate || x.JobType == MarketplaceJobTypes.ProductArchive)
            && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled)
            && (x.JobDedupKey.StartsWith("product-create:" + card) || x.JobDedupKey.StartsWith("product-update:" + card) || x.JobDedupKey.StartsWith("product-archive:" + card)), cancellationToken);
    }

    public async Task<ServiceResult<JobDetailView>> EnqueueOneTimeInvoiceDeliveryAsync(
        Guid tenantId,
        Guid jobId,
        string orderNumber,
        string idempotencyKey,
        string correlationId,
        CancellationToken cancellationToken)
    {
        if (!OneTimeInvoiceDeliveryPolicy.IsAuthorizedTarget(orderNumber))
            return ServiceResult<JobDetailView>.Fail("ONE_TIME_INVOICE_ORDER_NOT_AUTHORIZED", "Tek seferlik fatura iletimi yalnızca yetkilendirilmiş test siparişleri için yetkilendirildi.", 403);

        var sourceJob = await db.IntegrationJobs.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == jobId, cancellationToken);
        if (sourceJob is null) return ServiceResult<JobDetailView>.Fail("JOB_NOT_FOUND", "İşlem kaydı bulunamadı; silinmiş ya da kapatılmış olabilir.", 404);
        var hasPriorNoWriteAttempt = sourceJob.LastErrorCode == OneTimeInvoiceDeliveryPolicy.PriorNoWriteFailureCode
            || await db.JobAttempts.AsNoTracking().AnyAsync(x =>
                x.TenantId == tenantId
                && x.JobId == sourceJob.Id
                && !x.Succeeded
                && x.ErrorCode == OneTimeInvoiceDeliveryPolicy.PriorNoWriteFailureCode,
                cancellationToken);
        if (sourceJob.JobType != InvoicingJobTypes.MarketplaceDelivery
            || sourceJob.Status is not (JobStatus.Blocked or JobStatus.ManualReview or JobStatus.Dead)
            || !OneTimeInvoiceDeliveryPolicy.IsEligibleSourceFailure(sourceJob.LastErrorCode, hasPriorNoWriteAttempt))
            return ServiceResult<JobDetailView>.Fail("ONE_TIME_INVOICE_SOURCE_NOT_SAFE", "Bu sipariş için dış çağrı yapılmadan oluştuğu doğrulanmış bir fatura iletim engeli bulunamadı.", 409);

        var invoiceId = PayloadGuid(sourceJob.PayloadJson, "invoiceId");
        if (invoiceId is null) return ServiceResult<JobDetailView>.Fail("INVOICE_JOB_PAYLOAD_INVALID", "Bu iletim işinde geçerli bir fatura bulunamadı; faturayı Faturalar ekranından yeniden iletin.", 409);
        var invoice = await db.Invoices.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == invoiceId.Value, cancellationToken);
        if (invoice is null) return ServiceResult<JobDetailView>.Fail("INVOICE_NOT_FOUND", "İletilecek fatura kaydı bulunamadı.", 404);
        if (!InvoiceMarketplaceRetryPolicy.CanRetryDelivery(invoice.Status, invoice.LastErrorCode)
            || string.IsNullOrWhiteSpace(invoice.InvoiceNumber))
            return ServiceResult<JobDetailView>.Fail("ONE_TIME_INVOICE_NOT_READY", "Siparişin kesilmiş, numarası bulunan ve pazaryerine iletime hazır faturası yok.", 409);

        var requestedPackageId = PayloadGuid(sourceJob.PayloadJson, "packageId") ?? invoice.PackageId;
        var packageCandidates = await db.ShipmentPackages.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.OrderId == invoice.OrderId && x.Status != ShipmentPackageStatus.Cancelled
                && (requestedPackageId != null ? x.Id == requestedPackageId : x.ConnectionId == sourceJob.ConnectionId))
            .OrderBy(x => x.Id).ToListAsync(cancellationToken);
        var package = packageCandidates.Count == 1 ? packageCandidates[0] : null;
        if (package is null
            || sourceJob.ConnectionId != package.ConnectionId
            || string.IsNullOrWhiteSpace(package.ExternalPackageId))
            return ServiceResult<JobDetailView>.Fail("ONE_TIME_INVOICE_PACKAGE_MISMATCH", "Fatura ile başarısız Hepsiburada iletimi aynı sipariş paketine ait değil; yeniden gönderilmedi.", 409);

        var order = await db.Orders.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Id == invoice.OrderId)
            .Select(x => new { x.OrderNumber })
            .SingleOrDefaultAsync(cancellationToken);
        if (order is null || !string.Equals(order.OrderNumber, orderNumber, StringComparison.Ordinal)
            || !OneTimeInvoiceDeliveryPolicy.IsAuthorizedTarget(order.OrderNumber))
            return ServiceResult<JobDetailView>.Fail("ONE_TIME_INVOICE_ORDER_MISMATCH", "Fatura onaylanan siparişe ait değil.", 409);

        var connection = await db.PlatformConnections.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == package.ConnectionId, cancellationToken);
        if (connection is null
            || !string.Equals(connection.PlatformCode, PlatformCodes.Hepsiburada, StringComparison.OrdinalIgnoreCase)
            || !IntegrationRuntimePolicy.IsProduction(connection)
            || !IntegrationRuntimePolicy.IsActive(connection))
            return ServiceResult<JobDetailView>.Fail("ONE_TIME_INVOICE_DESTINATION_INVALID", "Tek seferlik işlem yalnızca etkin Hepsiburada Production siparişine gönderilebilir.", 409);

        var documentReady = await db.InvoiceDocuments.AsNoTracking().AnyAsync(x =>
            x.TenantId == tenantId && x.InvoiceId == invoice.Id && x.PermanentUrl != null,
            cancellationToken);
        if (!documentReady)
            return ServiceResult<JobDetailView>.Fail("INVOICE_PERMANENT_LINK_REQUIRED", "Pazaryerine gönderilebilecek kalıcı HTTPS fatura belgesi hazır değil.", 409);

        var state = await db.MarketplaceDeliveryStates.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id && x.PackageId == package.Id, cancellationToken);
        var latestHistory = state is null
            ? await db.MarketplaceDeliveries.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id && x.PackageId == package.Id)
                .OrderByDescending(x => x.AttemptNumber)
                .FirstOrDefaultAsync(cancellationToken)
            : null;
        if (state is not null && !OneTimeInvoiceDeliveryPolicy.IsSafePriorFailure(state.Status, state.ErrorCode, state.ExternalReference)
            || latestHistory is not null && !OneTimeInvoiceDeliveryPolicy.IsSafePriorFailure(latestHistory.Status, latestHistory.ErrorCode, latestHistory.ExternalReference))
            return ServiceResult<JobDetailView>.Fail("ONE_TIME_INVOICE_PRIOR_ATTEMPT_UNSAFE", "Önceki pazaryeri denemesinin dış etkisi kesin olarak dışlanamadığı için yeniden gönderim engellendi.", 409);

        var dedupKey = $"one-time-invoice-delivery:{invoice.Id:N}:{orderNumber}:stage-test-v2";
        var existing = await db.IntegrationJobs.SingleOrDefaultAsync(x =>
            x.TenantId == tenantId && x.JobType == InvoicingJobTypes.MarketplaceDelivery && x.JobDedupKey == dedupKey,
            cancellationToken);
        if (existing is not null) return ServiceResult<JobDetailView>.Ok(await DetailAsync(existing, cancellationToken));

        var now = timeProvider.GetUtcNow();
        var payload = JsonSerializer.Serialize(new
        {
            invoiceId = invoice.Id,
            packageId = package.Id,
            oneTimeInvoiceDelivery = new
            {
                orderNumber,
                sourceJobId = sourceJob.Id
            }
        });
        var job = JobEnqueuer.Add(db, new IntegrationJobRequest(tenantId, package.ConnectionId, InvoicingJobTypes.MarketplaceDelivery, payload, dedupKey, correlationId, now)
        {
            EffectIdempotencyKey = $"{InvoicingJobTypes.MarketplaceDelivery}:one-time:{invoice.Id:N}:{idempotencyKey}",
            Priority = JobPriorityPolicy.UserAction,
            MaxAttempts = 1,
            TriggerType = "manual",
            ResourceType = "invoices",
            OperationType = "marketplace-delivery-once",
            CreatedAt = now
        });
        AddOutboxEvent(job, now);
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<JobDetailView>.Ok(await DetailAsync(job, cancellationToken));
    }

    internal static bool PrepareInvoiceSubmitRetry(Invoice invoice, DateTimeOffset now)
    {
        if (invoice.LastErrorCode == MarketplaceInvoiceCreationPolicy.DisabledErrorCode) return false;
        if (invoice.Status == InvoiceStatus.Submitting && invoice.LastErrorCode is null) return true;
        if (!InvoiceDeliveryPolicies.CanRetryPreProviderFailure(invoice.Status, invoice.LastErrorCode, invoice.ExternalReference)) return false;

        InvoiceStatusTransition.Move(invoice, InvoiceStatus.Submitting, null);
        invoice.IssuedAt ??= now;
        invoice.UpdatedAt = now;
        invoice.BumpVersion();
        return true;
    }

    // The operator's stop as the job and its attempt list show it (K3: plain Turkish, no "job").
    internal const string RunningStoppedNote = "Çalışan iş kullanıcı tarafından durduruldu.";
    internal const string CancelledNote = "İş kullanıcı tarafından iptal edildi.";

    public async Task<ServiceResult<JobDetailView>> CancelAsync(Guid tenantId, Guid jobId, CancellationToken cancellationToken)
    {
        var job = await db.IntegrationJobs.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == jobId, cancellationToken);
        if (job is null) return ServiceResult<JobDetailView>.Fail("JOB_NOT_FOUND", "İşlem kaydı bulunamadı; silinmiş ya da kapatılmış olabilir.", 404);
        if (job.Status is JobStatus.Succeeded or JobStatus.Dead or JobStatus.Cancelled)
            return ServiceResult<JobDetailView>.Fail("JOB_TERMINAL", "Bitmiş bir işlem iptal edilemez.", 409);

        var now = timeProvider.GetUtcNow();
        var wasLeased = job.Status == JobStatus.Leased;
        await JobStateMachine.CloseRunningAttemptAsync(db, job, now, "CANCELLED_BY_OPERATOR", RunningStoppedNote, cancellationToken);
        JobStateMachine.Cancel(db, job, now, "CANCELLED_BY_OPERATOR", wasLeased ? RunningStoppedNote : CancelledNote, JobEvent.Publish, clearLease: true);
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<JobDetailView>.Ok(await DetailAsync(job, cancellationToken));
    }

    private async Task<JobDetailView> DetailAsync(IntegrationJob job, CancellationToken cancellationToken)
    {
        var attempts = await db.JobAttempts.AsNoTracking()
            .Where(x => x.TenantId == job.TenantId && x.JobId == job.Id)
            .OrderByDescending(x => x.AttemptNumber)
            .Select(x => new JobAttemptDetailView(x.AttemptNumber, x.StartedAt, x.CompletedAt, x.Succeeded, x.ErrorCode, x.ErrorSummary, "FAILED"))
            .ToListAsync(cancellationToken);
        attempts = attempts.Select(x => x with { Outcome = AttemptOutcome(job, x), ErrorSummary = JobErrorMessages.Display(x.ErrorCode, x.ErrorSummary) }).ToList();
        // A waiting check (the marketplace was still processing) and a run still in progress are not errors.
        var failure = attempts.Where(x => x.Outcome == "FAILED").ToList();
        var failureTimes = new FailureTime(
            failure.Count == 0 ? null : failure.Min(x => x.StartedAt),
            failure.Count == 0 ? null : failure.Max(x => x.CompletedAt ?? x.StartedAt),
            attempts.Count(x => x.Outcome == "WAITING"));
        var currentOrder = await OrderContext(job, cancellationToken);
        var invoice = await InvoiceContext(job, cancellationToken);
        var related = db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == job.TenantId && x.CorrelationId == job.CorrelationId);
        // A product job shares its correlation id with every card of its send (a bulk publish: up to a thousand) and has
        // no order: only their number is read, not the jobs and their payloads.
        var productJob = JobModelGroupPolicy.IsGrouped(job.JobType);
        var relatedJobs = productJob ? [] : await related.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).ToListAsync(cancellationToken);
        var relatedCount = productJob ? await related.CountAsync(cancellationToken) : relatedJobs.Count;
        var relatedOrders = new List<JobOrderContextView>();
        foreach (var relatedJob in relatedJobs)
        {
            var relatedOrder = await OrderContext(relatedJob, cancellationToken);
            if (relatedOrder is not null && relatedOrders.All(order => order.OrderId != relatedOrder.OrderId)) relatedOrders.Add(relatedOrder);
        }
        var scan = await ScanAsync(job, cancellationToken);
        var failureReasons = await ProductImportFailureReasonsAsync(job, cancellationToken);
        var summary = Summary(job, failureTimes, relatedCount, attempts.FirstOrDefault()?.StartedAt,
            (job.ConnectionId is Guid relatedConnectionId
                ? (await ConnectionPlatformsAsync(job.TenantId, [job], cancellationToken)).GetValueOrDefault(relatedConnectionId) : null));
        if (job.JobType == InvoicingJobTypes.InvoiceSubmit && job.LastErrorCode == "EFATURAM_REQUEST_REJECTED")
        {
            var invoiceId = PayloadGuid(job.PayloadJson, "invoiceId");
            if (invoiceId is not null)
            {
                var providerReference = await db.InvoiceSubmissionAttempts.AsNoTracking()
                    .Where(attempt => attempt.TenantId == job.TenantId && attempt.InvoiceId == invoiceId.Value)
                    .OrderByDescending(attempt => attempt.AttemptNumber)
                    .Select(attempt => attempt.RemoteRequestId)
                    .FirstOrDefaultAsync(cancellationToken);
                var providerDetail = TrendyolEFaturamProblemDetails.ToOperatorSummary(providerReference);
                if (providerDetail is not null)
                {
                    var previousSummary = summary.LastErrorSummary;
                    summary = summary with
                    {
                        LastErrorSummary = string.IsNullOrWhiteSpace(previousSummary)
                            ? providerDetail
                            : $"{previousSummary} {providerDetail}"
                    };
                }
            }
        }
        summary = await WithHepsiburadaStageReadBackAsync(job, summary, cancellationToken);
        // The product the job is about (product publications, updates and approval checks carry it), for a link.
        var productId = PayloadGuid(job.PayloadJson, "productId");
        if (productId is { } payloadProductId && !await EffectiveCatalog.Products(db).AnyAsync(x => x.TenantId == job.TenantId && x.Id == payloadProductId, cancellationToken))
            productId = null;
        var read = await ReadSummaryAsync(job, summary.Marketplace, cancellationToken);
        var change = Change(job);
        // A read that recorded what it pulled says it in one plain sentence instead of the type's generic line.
        if (read is not null) change = new JobChangeView("Yapılan İşlem", change?.Value ?? JobReadSentence.Title(read.Kind), read.Sentence);
        return new JobDetailView(summary, attempts, currentOrder, change, relatedOrders, scan, failureReasons, invoice, productId, await VariantResultsAsync(job, cancellationToken), await WriteSummaryAsync(job, productId, cancellationToken), read);
    }

    // What a read job pulled, record by record, as it stored it (MarketplaceJobProcessor.ReadRecords); null for a job
    // that ran before reads recorded it or for a type that does not record.
    private async Task<JobReadSummaryView?> ReadSummaryAsync(IntegrationJob job, string marketplace, CancellationToken cancellationToken)
    {
        var row = await db.JobReadSummaries.AsNoTracking().FirstOrDefaultAsync(x => x.TenantId == job.TenantId && x.JobId == job.Id, cancellationToken);
        if (row is null) return null;
        var counts = new JobReadCounts(row.Received, row.Inserted, row.Updated, row.Unchanged, row.Skipped, row.Failed);
        // A product read keeps every record (GET /jobs/{id}/read-records lists them); the detail carries the first 100
        // (problems first) and counts the rest as before.
        var records = JobReadRecorder.Deserialize(row.RecordsJson);
        var shown = records.Count > JobReadRecorder.MaxRecords ? records.Take(JobReadRecorder.MaxRecords).ToList() : records;
        return new JobReadSummaryView(row.Kind, counts, row.Omitted + (records.Count - shown.Count), shown, JobReadSentence.Describe(row.Kind, marketplace, counts));
    }

    // What a product write job sent, from its stored payload: the product's title and model codes from the card, and the
    // marketplace's names for the attribute ids it carried (the connection's reference data; null when not known).
    private async Task<JobWriteSummaryView?> WriteSummaryAsync(IntegrationJob job, Guid? productId, CancellationToken cancellationToken)
    {
        var summary = await WriteSummaryCoreAsync(job, productId, cancellationToken);
        return summary is null ? null : summary with { BarcodeModels = await BarcodeModelsAsync(job.TenantId, summary, cancellationToken) };
    }

    // Above this many barcodes the drawer groups them by model; fewer are shown as they are.
    private const int BarcodeGroupingThreshold = 12;

    private async Task<IReadOnlyList<JobBarcodeModelView>?> BarcodeModelsAsync(Guid tenantId, JobWriteSummaryView summary, CancellationToken cancellationToken)
    {
        var barcodes = summary.Parts.SelectMany(x => x.Barcodes).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).ToArray();
        if (barcodes.Length <= BarcodeGroupingThreshold) return null;
        var found = await (from variant in db.ProductVariants.AsNoTracking()
                           join card in EffectiveCatalog.Products(db) on new { variant.TenantId, Id = variant.ProductId } equals new { card.TenantId, card.Id }
                           where variant.TenantId == tenantId && variant.Barcode != null && barcodes.Contains(variant.Barcode)
                           select new { Barcode = variant.Barcode!, variant.ModelCode, card.Title, variant.OptionSignature })
            .ToListAsync(cancellationToken);
        return found.GroupBy(x => x.Barcode, StringComparer.Ordinal)
            .Select(group => group.First())
            .Select(x => new JobBarcodeModelView(x.Barcode, string.IsNullOrWhiteSpace(x.ModelCode) ? null : x.ModelCode, x.Title, x.OptionSignature))
            .ToList();
    }

    private async Task<JobWriteSummaryView?> WriteSummaryCoreAsync(IntegrationJob job, Guid? productId, CancellationToken cancellationToken)
    {
        if (JobSentPayloadReader.Read(job.JobType, job.PayloadJson) is { } sent) return await WithSentItemsAsync(job, sent, cancellationToken);
        if (JobWritePayloadReader.Read(job.JobType, job.PayloadJson) is not { } write) return null;
        if (productId is { } cardId)
        {
            var title = await EffectiveCatalog.Products(db).Where(x => x.TenantId == job.TenantId && x.Id == cardId).Select(x => x.Title).FirstOrDefaultAsync(cancellationToken);
            var modelCodes = await db.ProductVariants.AsNoTracking()
                .Where(x => x.TenantId == job.TenantId && x.ProductId == cardId && x.ModelCode != null && x.ModelCode != "")
                .Select(x => x.ModelCode!).Distinct().OrderBy(x => x).Take(10).ToListAsync(cancellationToken);
            write = write with { ProductTitle = title, ModelCodes = modelCodes };
        }
        var attributeIds = write.Parts.SelectMany(x => x.Attributes).Select(x => x.Id).Distinct(StringComparer.Ordinal).ToArray();
        if (attributeIds.Length > 0 && job.ConnectionId is Guid connectionId)
        {
            var names = (await db.ReferenceItems.AsNoTracking()
                    .Where(x => x.TenantId == job.TenantId && x.ConnectionId == connectionId && x.ResourceType == "CATEGORY_ATTRIBUTES" && attributeIds.Contains(x.ExternalId))
                    .Select(x => new { x.ExternalId, x.Name })
                    .ToListAsync(cancellationToken))
                .GroupBy(x => x.ExternalId, StringComparer.Ordinal)
                .ToDictionary(x => x.Key, x => x.First().Name, StringComparer.Ordinal);
            write = write with
            {
                Parts = write.Parts.Select(part => part with { Attributes = part.Attributes.Select(attribute => attribute with { Name = names.GetValueOrDefault(attribute.Id) }).ToList() }).ToList()
            };
        }
        return write;
    }

    // Each item's answer for the other write jobs, only from the records the job itself wrote: the price/stock send log
    // (one row per line), the package action's or label's external-effect record, the return decision, the invoice's
    // submission attempts within the job's run and its delivery states. A missing record adds nothing; values that name
    // a customer (decision texts, addresses, tracking numbers, provider problem bodies) are never read.
    private async Task<JobWriteSummaryView> WithSentItemsAsync(IntegrationJob job, JobWriteSummaryView sent, CancellationToken cancellationToken)
    {
        var tenantId = job.TenantId;
        List<JobSentItemView> items = [.. sent.Items ?? []]; // a sale-status job keeps each product's answer in itself
        var requests = sent.Requests.ToList();
        void AddRequest(string key, string? id)
        {
            if (JobSentRequestId.Displayable(id) is { } shown && requests.All(x => x.Id != shown)) requests.Add(new(key, shown));
        }
        switch (job.JobType)
        {
            case MarketplaceJobTypes.PriceInventorySync:
                var lines = await db.PriceStockSendLogs.AsNoTracking().Where(x => x.TenantId == tenantId && x.JobId == job.Id)
                    .OrderBy(x => x.Barcode).ThenBy(x => x.CreatedAt)
                    .Select(x => new { x.Barcode, x.NewQuantity, x.NewSalePrice, x.NewListPrice, x.Currency, x.Result, x.ErrorCode, x.ErrorMessage, x.CreatedAt, x.CompletedAt })
                    .ToListAsync(cancellationToken);
                items.AddRange(lines.Select(x => new JobSentItemView(x.Barcode, JobSentRequestId.PriceStockValues(x.NewQuantity, x.NewSalePrice, x.NewListPrice, x.Currency), x.Result,
                    x.ErrorMessage ?? x.ErrorCode, x.CompletedAt ?? x.CreatedAt)));
                break;
            case MarketplaceJobTypes.ShipmentAction or MarketplaceJobTypes.CommonLabel:
                var effect = await db.ExternalEffectRecords.AsNoTracking()
                    .Where(x => x.TenantId == tenantId && x.EffectType == job.JobType && x.IdempotencyKey == job.EffectIdempotencyKey)
                    .OrderByDescending(x => x.CreatedAt).Select(x => new { x.Outcome, x.CompletedAt, x.CreatedAt }).FirstOrDefaultAsync(cancellationToken);
                if (job.JobType == MarketplaceJobTypes.CommonLabel)
                {
                    var label = await db.ShipmentDocumentAttempts.AsNoTracking().Where(x => x.TenantId == tenantId && x.IdempotencyKey == job.EffectIdempotencyKey)
                        .OrderByDescending(x => x.CreatedAt).Select(x => new { x.Status, x.ErrorCode, x.ExternalOperationId, x.CreatedAt, x.CompletedAt }).FirstOrDefaultAsync(cancellationToken);
                    if (label is not null)
                    {
                        items.Add(new("Ortak Etiket", null, label.Status, label.ErrorCode, label.CompletedAt ?? label.CreatedAt));
                        AddRequest("COMMON_LABEL", label.ExternalOperationId);
                    }
                    else if (effect is not null) items.Add(new("Ortak Etiket", null, JobSentRequestId.EffectStatus(effect.Outcome, effect.CompletedAt), null, effect.CompletedAt ?? effect.CreatedAt));
                }
                else if (effect is not null) items.Add(new("Paket İşlemi", null, JobSentRequestId.EffectStatus(effect.Outcome, effect.CompletedAt), null, effect.CompletedAt ?? effect.CreatedAt));
                break;
            case MarketplaceJobTypes.ReturnAction:
                if (PayloadGuid(job.PayloadJson, "decisionId") is { } decisionId)
                {
                    var decision = await db.ReturnDecisions.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == decisionId)
                        .Select(x => new { x.Action, x.Status, x.ErrorCode, x.ExternalOperationId, x.CreatedAt, x.CompletedAt }).FirstOrDefaultAsync(cancellationToken);
                    if (decision is not null)
                    {
                        items.Add(new("İade Kararı", JobSentRequestId.DecisionLabel(decision.Action), decision.Status, decision.ErrorCode, decision.CompletedAt ?? decision.CreatedAt));
                        AddRequest("RETURN_DECISION", decision.ExternalOperationId);
                    }
                }
                break;
            case InvoicingJobTypes.InvoiceSubmit:
                if (PayloadGuid(job.PayloadJson, "invoiceId") is { } submitInvoiceId)
                {
                    var until = job.CompletedAt ?? DateTimeOffset.MaxValue;
                    var attempts = await db.InvoiceSubmissionAttempts.AsNoTracking()
                        .Where(x => x.TenantId == tenantId && x.InvoiceId == submitInvoiceId && x.StartedAt >= job.CreatedAt && x.StartedAt <= until)
                        .OrderBy(x => x.AttemptNumber).Select(x => new { x.AttemptNumber, x.Outcome, x.ErrorCode, x.RemoteRequestId, x.StartedAt, x.CompletedAt })
                        .ToListAsync(cancellationToken);
                    foreach (var attempt in attempts)
                    {
                        items.Add(new($"{attempt.AttemptNumber}. Deneme", null, attempt.Outcome, attempt.ErrorCode, attempt.CompletedAt ?? attempt.StartedAt));
                        AddRequest("INVOICE_SUBMIT", attempt.RemoteRequestId);
                    }
                }
                break;
            case InvoicingJobTypes.InvoiceCancellation:
                if (PayloadGuid(job.PayloadJson, "invoiceId") is { } cancelInvoiceId)
                {
                    var invoice = await db.Invoices.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == cancelInvoiceId)
                        .Select(x => new { x.Status, x.LastErrorCode }).FirstOrDefaultAsync(cancellationToken);
                    if (invoice is not null) items.Add(new("Fatura", "Faturanın güncel durumu", invoice.Status.ToString().ToUpperInvariant(), invoice.LastErrorCode));
                }
                break;
            case InvoicingJobTypes.MarketplaceDelivery:
                if (PayloadGuid(job.PayloadJson, "invoiceId") is { } deliveryInvoiceId)
                {
                    var packageId = PayloadGuid(job.PayloadJson, "packageId");
                    var states = await (from state in db.MarketplaceDeliveryStates.AsNoTracking()
                                        join package in db.ShipmentPackages.AsNoTracking() on state.PackageId equals package.Id into packages
                                        from package in packages.DefaultIfEmpty()
                                        where state.TenantId == tenantId && state.InvoiceId == deliveryInvoiceId && (packageId == null || state.PackageId == packageId)
                                        orderby state.CreatedAt
                                        select new { Package = package == null ? null : package.ExternalPackageId, state.Status, state.ErrorCode, state.ExternalReference, state.CreatedAt, state.CompletedAt, state.UpdatedAt })
                        .ToListAsync(cancellationToken);
                    foreach (var state in states)
                    {
                        items.Add(new(state.Package is { } external ? $"Paket {external}" : "Paket", null, state.Status, state.ErrorCode, state.CompletedAt ?? state.UpdatedAt));
                        AddRequest("INVOICE_DELIVERY", state.ExternalReference);
                    }
                }
                break;
            case InvoicingJobTypes.ManualOrderInvoiceDelivery:
                if (PayloadGuid(job.PayloadJson, "manualOrderInvoiceDocumentId") is { } documentId)
                {
                    var packageId = PayloadGuid(job.PayloadJson, "packageId");
                    var states = await (from state in db.ManualOrderInvoiceDeliveryStates.AsNoTracking()
                                        join package in db.ShipmentPackages.AsNoTracking() on state.PackageId equals package.Id into packages
                                        from package in packages.DefaultIfEmpty()
                                        where state.TenantId == tenantId && state.DocumentId == documentId && (packageId == null || state.PackageId == packageId)
                                        orderby state.CreatedAt
                                        select new { Package = package == null ? null : package.ExternalPackageId, state.Status, state.ErrorCode, state.ExternalReference, state.CompletedAt, state.UpdatedAt })
                        .ToListAsync(cancellationToken);
                    foreach (var state in states)
                    {
                        items.Add(new(state.Package is { } external ? $"Paket {external}" : "Paket", null, state.Status, state.ErrorCode, state.CompletedAt ?? state.UpdatedAt));
                        AddRequest("INVOICE_DELIVERY", state.ExternalReference);
                    }
                }
                break;
        }
        return sent with { Requests = requests, Items = items };
    }

    // A publication job's answer per variant: what it recorded, else (an older job) its card's state when the card still
    // holds this publication and no newer job of the same kind followed. Every variant of the product the job did not
    // carry is listed as not sent, with the reason only when it is known.
    private async Task<JobVariantResultsView?> VariantResultsAsync(IntegrationJob job, CancellationToken cancellationToken)
    {
        if (!JobVariantResultPolicy.AppliesTo(job.JobType) || job.ConnectionId is not Guid connectionId) return null;
        var productId = PayloadGuid(job.PayloadJson, "productId");
        if (productId is null) return null;
        var profileId = PayloadGuid(job.PayloadJson, "profileId");
        string? publicationHash = null;
        // The variants a Hepsiburada update left out because they are not on Hepsiburada yet (no HB code link).
        var notListed = new HashSet<Guid>();
        try
        {
            using var document = JsonDocument.Parse(job.PayloadJson);
            publicationHash = StringValue(document.RootElement, "payloadHash");
            if (Property(document.RootElement, "notSentVariantIds") is { ValueKind: JsonValueKind.Array } leftOut)
                foreach (var id in leftOut.EnumerateArray())
                    if (id.ValueKind == JsonValueKind.String && id.TryGetGuid(out var variantId)) notListed.Add(variantId);
        }
        catch (JsonException) { }

        var variants = await db.ProductVariants.AsNoTracking()
            .Where(x => x.TenantId == job.TenantId && x.ProductId == productId.Value)
            .OrderBy(x => x.SortOrder).ThenBy(x => x.Sku)
            .Select(x => new { x.Id, x.Sku, x.Barcode, x.SortOrder })
            .ToListAsync(cancellationToken);
        var variantIds = variants.Select(x => x.Id).ToArray();
        var optionRows = await (from assignment in db.VariantOptionValues.AsNoTracking()
                                join option in db.ProductOptions.AsNoTracking() on assignment.OptionId equals option.Id
                                join value in db.ProductOptionValues.AsNoTracking() on assignment.OptionValueId equals value.Id
                                where assignment.TenantId == job.TenantId && option.TenantId == job.TenantId && value.TenantId == job.TenantId && variantIds.Contains(assignment.VariantId)
                                select new { assignment.VariantId, option.SortOrder, option.Label, Value = value.Label })
            .ToListAsync(cancellationToken);
        var optionsByVariant = optionRows.GroupBy(x => x.VariantId)
            .ToDictionary(group => group.Key, group => JobVariantResultPolicy.OptionsText(group.Select(x => (x.SortOrder, x.Label, x.Value))));

        var listings = profileId is { } profile
            ? await db.ChannelListingVariants.AsNoTracking().Where(x => x.TenantId == job.TenantId && x.ProfileId == profile).ToListAsync(cancellationToken)
            : [];
        var listingVariantIds = listings.Select(x => x.VariantId).ToArray();
        var states = listingVariantIds.Length == 0
            ? new Dictionary<Guid, MarketplaceListingState>()
            : await db.MarketplaceListingStates.AsNoTracking()
                .Where(x => x.TenantId == job.TenantId && x.ConnectionId == connectionId && listingVariantIds.Contains(x.VariantId))
                .ToDictionaryAsync(x => x.VariantId, cancellationToken);

        var rows = await db.JobVariantResults.AsNoTracking()
            .Where(x => x.TenantId == job.TenantId && x.JobId == job.Id)
            .Select(x => new { x.VariantId, x.Barcode, x.StockCode, x.Status, x.Reason, At = (DateTimeOffset?)x.RecordedAt })
            .ToListAsync(cancellationToken);
        var source = rows.Count > 0 ? "RECORDED" : "NONE";
        if (rows.Count == 0 && profileId is { } cardId && !string.IsNullOrWhiteSpace(publicationHash))
        {
            var profileText = cardId.ToString("D");
            var newerJob = await db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == job.TenantId && x.ConnectionId == connectionId
                && x.JobType == job.JobType && x.CreatedAt > job.CreatedAt && x.PayloadJson.Contains(profileText), cancellationToken);
            var ofThisPublication = listings
                .Where(x => states.TryGetValue(x.VariantId, out var state) && string.Equals(state.PayloadHash, publicationHash, StringComparison.Ordinal))
                .ToList();
            if (!newerJob && ofThisPublication.Count > 0)
            {
                source = "CARD_STATE";
                rows = ofThisPublication.Select(x =>
                {
                    var status = JobVariantResultPolicy.StatusFromCardState(job.JobType, x.ActualStatus);
                    return new
                    {
                        VariantId = (Guid?)x.VariantId,
                        Barcode = x.ExternalBarcode ?? x.ExternalSku ?? "",
                        StockCode = x.ExternalSku,
                        Status = status,
                        Reason = status is JobVariantResultPolicy.Rejected or JobVariantResultPolicy.Pending ? x.RejectionCode : null,
                        At = (DateTimeOffset?)null
                    };
                }).ToList();
            }
        }
        if (source == "NONE") return new JobVariantResultsView(source, []);

        var sortOrder = variants.Select((x, index) => (x.Id, index)).ToDictionary(x => x.Id, x => x.index);
        var items = rows
            .Select(row => new
            {
                Order = row.VariantId is { } id && sortOrder.TryGetValue(id, out var order) ? order : int.MaxValue,
                View = new JobVariantResultView(row.Barcode, row.StockCode,
                    row.VariantId is { } variantId ? optionsByVariant.GetValueOrDefault(variantId) : null, row.Status, row.Reason, row.At)
            })
            .ToList();
        var carried = rows.Where(x => x.VariantId is not null).Select(x => x.VariantId!.Value).ToHashSet();
        var carriedBarcodes = rows.Select(x => x.Barcode).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Known: a variant already on the marketplace (live from another publication, or matched there by an import) is left
        // out when only the card's unsent variants go, by the same test the publication used (PublicationUnsentVariants).
        var (present, awaiting) = await PublicationUnsentVariants.PresenceAsync(db, job.TenantId, connectionId,
            [.. variants.Where(x => !carried.Contains(x.Id)).Select(x => x.Id)], cancellationToken);
        foreach (var variant in variants)
        {
            if (carried.Contains(variant.Id) || (variant.Barcode is { } code && carriedBarcodes.Contains(code))) continue;
            var reason = notListed.Contains(variant.Id) ? JobVariantResultPolicy.HepsiburadaNotListedReason
                : states.TryGetValue(variant.Id, out var state) && string.Equals(state.ActualStatus, "LIVE", StringComparison.Ordinal)
                && !string.Equals(state.PayloadHash, publicationHash, StringComparison.Ordinal)
                ? JobVariantResultPolicy.AlreadyLiveReason
                : awaiting.Contains(variant.Id) ? JobVariantResultPolicy.AwaitingApprovalReason
                : present.Contains(variant.Id) ? JobVariantResultPolicy.AlreadyOnMarketplaceReason : null;
            items.Add(new { Order = sortOrder[variant.Id], View = new JobVariantResultView(variant.Barcode, variant.Sku, optionsByVariant.GetValueOrDefault(variant.Id), JobVariantResultPolicy.NotSent, reason) });
        }
        return new JobVariantResultsView(source, items.OrderBy(x => x.Order).Select(x => x.View).ToList());
    }

    // Hepsiburada SIT certification read-back (STAGE Hepsiburada connections only): the job detail's external id
    // shows the product import trackingId, the listing inventoryUploadId, or the created test order number, so
    // they can be copied from İşlem Takibi. Only these remote identifiers are read; no payload or secret is exposed.
    private async Task<JobSummaryView> WithHepsiburadaStageReadBackAsync(IntegrationJob job, JobSummaryView summary, CancellationToken cancellationToken)
    {
        if (summary.ExternalId is not null || job.ConnectionId is not Guid connectionId
            || job.JobType is not (MarketplaceJobTypes.ProductCreate or MarketplaceJobTypes.PriceInventorySync or MarketplaceJobTypes.StageTestOrder)) return summary;
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == job.TenantId && x.Id == connectionId, cancellationToken);
        if (connection is null || !HepsiburadaStageCertificationPolicy.IsStageHepsiburada(connection)) return summary;
        var externalId = job.JobType == MarketplaceJobTypes.StageTestOrder
            ? await db.AuditLogs.AsNoTracking()
                .Where(x => x.TenantId == job.TenantId && x.Action == "STAGE_TEST_ORDER_CREATED" && x.CorrelationId == job.CorrelationId)
                .OrderByDescending(x => x.CreatedAt)
                .Select(x => x.TargetId)
                .FirstOrDefaultAsync(cancellationToken)
            : HepsiburadaStageCertificationPolicy.OperationIdForDisplay(job.PayloadJson);
        return string.IsNullOrWhiteSpace(externalId) ? summary : summary with { ExternalId = externalId };
    }

    private async Task<JobInvoiceContextView?> InvoiceContext(IntegrationJob job, CancellationToken cancellationToken)
    {
        var invoiceId = PayloadGuid(job.PayloadJson, "invoiceId");
        if (invoiceId is null) return null;
        var invoice = await db.Invoices.AsNoTracking()
            .Where(x => x.TenantId == job.TenantId && x.Id == invoiceId.Value)
            .Select(x => new { x.Id, x.OrderId, x.PackageId, x.Status, x.InvoiceType, x.Currency, x.PayableTotal, x.InvoiceNumber })
            .SingleOrDefaultAsync(cancellationToken);
        if (invoice is null) return null;
        var orderNumber = await db.Orders.AsNoTracking()
            .Where(x => x.TenantId == job.TenantId && x.Id == invoice.OrderId)
            .Select(x => x.OrderNumber)
            .SingleOrDefaultAsync(cancellationToken);
        if (orderNumber is null) return null;
        var externalPackageId = invoice.PackageId is { } packageId
            ? await db.ShipmentPackages.AsNoTracking()
                .Where(x => x.TenantId == job.TenantId && x.Id == packageId)
                .Select(x => x.ExternalPackageId)
                .SingleOrDefaultAsync(cancellationToken)
            : null;
        return new JobInvoiceContextView(invoice.Id, orderNumber, invoice.Status.ToString().ToUpperInvariant(), invoice.InvoiceType,
            invoice.Currency, invoice.PayableTotal, invoice.InvoiceNumber, externalPackageId);
    }

    private async Task<IReadOnlyList<JobFailureReasonView>> ProductImportFailureReasonsAsync(IntegrationJob job, CancellationToken cancellationToken)
    {
        var type = job.JobType.ToUpperInvariant();
        if (job.ConnectionId is not { } connectionId || !type.Contains("PRODUCT_SYNC", StringComparison.Ordinal)) return [];

        var prefix = $"product-sync-import:{connectionId}:";
        var attemptStartedAt = job.StartedAt ?? job.CreatedAt;
        var issues = await db.OperationalIssues.AsNoTracking()
            .Where(issue => issue.TenantId == job.TenantId
                && issue.Code == "PRODUCT_IMPORT_FAILED"
                && issue.DedupeKey.StartsWith(prefix)
                && issue.LastSeenAt >= attemptStartedAt)
            .OrderByDescending(issue => issue.LastSeenAt)
            .ToListAsync(cancellationToken);

        return ProductImportFailureReasonPolicy.Build(issues);
    }

    private async Task<JobScanView> ScanAsync(IntegrationJob job, CancellationToken cancellationToken)
    {
        var type = job.JobType.ToUpperInvariant();
        var mode = "OPERATION";
        var label = "Standart işlem";
        var detail = "Bu işlem belirli bir tarama kapsamı yerine tek bir operasyon yürütür.";
        string? window = null;
        string? externalOrderId = null;
        var full = false;
        int? lookbackDays = null;
        int? lookbackHours = null;

        try
        {
            using var document = JsonDocument.Parse(job.PayloadJson);
            var root = document.RootElement;
            externalOrderId = StringValue(root, "externalOrderId");
            full = BoolValue(root, "full");
            lookbackDays = IntValue(root, "lookbackDays");
            lookbackHours = IntValue(root, "lookbackHours");
        }
        catch (JsonException) { }

        if (type.Contains("ORDER_SYNC", StringComparison.Ordinal))
        {
            if (!string.IsNullOrWhiteSpace(externalOrderId))
            {
                mode = "SINGLE";
                label = "Tekil sipariş taraması";
                detail = $"Yalnızca {externalOrderId} numaralı sipariş yenilendi.";
            }
            else if (full)
            {
                mode = "FULL";
                label = "Tam sipariş taraması";
                detail = "Erişilebilen sipariş geçmişi baştan taranır ve yerel kayıtlarla uzlaştırılır.";
                window = "Trendyol Stream sınırı nedeniyle 14 günlük güvenli pencereler";
            }
            else
            {
                mode = "QUICK";
                label = "Hızlı sipariş taraması";
                detail = "Son başarılı watermark sonrasındaki değişiklikler alınır; güvenlik örtüşmesiyle kaçan kayıtlar tekrar kontrol edilir.";
                window = "Son watermark + güvenlik örtüşmesi";
            }
        }
        else if (type.Contains("ORDER_RECOVERY_SYNC", StringComparison.Ordinal))
        {
            mode = "FULL";
            label = "Tam sipariş taraması";
            detail = "Sipariş geçmişindeki erişilebilir pencereler sırayla taranarak eksik yerel kayıtlar tamamlanır.";
            window = "14 günlük güvenli pencereler";
        }
        else if (type.Contains("ORDER_INVOICE_RECONCILIATION", StringComparison.Ordinal))
        {
            mode = "INVOICE";
            label = "Fatura durumu takibi";
            detail = "Teslim edilmiş ve açık paketlerin pazaryeri fatura durumu ayrı kontrol edilir; sipariş gövdesinin eski olması bu kontrolü engellemez.";
            window = "Faturası kesinleşmemiş paketler";
        }
        else if (type.Contains("ORDER_RECONCILIATION", StringComparison.Ordinal))
        {
            mode = "COMPREHENSIVE";
            label = "Kapsamlı sipariş taraması";
            detail = "Yerel siparişler ile pazaryeri kayıtları karşılaştırılır; durum ve paket farklılıkları düzeltilir.";
            window = lookbackDays is > 0 ? $"Son {lookbackDays} gün" : "Kontrol kapsamı";
        }
        else if (type.Contains("ORDER_STATUS_SYNC", StringComparison.Ordinal))
        {
            mode = "STATUS";
            label = "Sipariş durum taraması";
            detail = "Açık siparişlerin paket ve taşıma durumları kontrol edilerek yerel durum güncellenir.";
            window = "Açık siparişler";
        }
        else if (type.Contains("RETURN_RECONCILIATION", StringComparison.Ordinal))
        {
            mode = "COMPREHENSIVE";
            label = "Kapsamlı iade taraması";
            detail = "Yerel iade kayıtları ile pazaryeri kayıtları karşılaştırılır ve farklar giderilir.";
            window = lookbackDays is > 0 ? $"Son {lookbackDays} gün" : "Kontrol kapsamı";
        }
        else if (type.Contains("RETURN_SYNC", StringComparison.Ordinal))
        {
            mode = "QUICK";
            label = "Hızlı iade taraması";
            detail = "Son değişen iade talepleri güvenlik örtüşmesiyle alınır.";
            window = "Son watermark + güvenlik örtüşmesi";
        }
        else if (type.Contains("RETURN_STATUS_SYNC", StringComparison.Ordinal))
        {
            mode = "STATUS";
            label = "İade durum taraması";
            detail = "Açık iadelerin güncel durumları kontrol edilir.";
            window = "Açık iadeler";
        }
        else if (type.Contains("STOCK_RECONCILIATION", StringComparison.Ordinal))
        {
            mode = "COMPREHENSIVE";
            label = "Kapsamlı stok taraması";
            detail = "Yerel stok projeksiyonları ile pazaryeri stokları karşılaştırılır.";
            window = lookbackHours is > 0 ? $"Son {lookbackHours} saat" : "Kontrol kapsamı";
        }
        else if (type.Contains("PRODUCT_SYNC", StringComparison.Ordinal))
        {
            mode = "FULL";
            label = "Tam ürün taraması";
            detail = "Pazaryerindeki erişilebilir katalog ürünleri ve varyantları baştan okunur.";
            window = "Erişilebilir tüm katalog";
        }
        else if (type.Contains("REFERENCE_SYNC", StringComparison.Ordinal))
        {
            mode = "FULL";
            label = "Tam referans taraması";
            detail = "Seçilen kategori, marka veya özellik referansları sayfa sayfa yenilenir.";
            window = "Erişilebilir tüm referans kayıtları";
        }

        var resourceType = ScheduledResourceType(job.JobDedupKey);
        var scheduledPrefix = ScheduledPrefix(job.JobDedupKey);
        var policy = resourceType is null || job.ConnectionId is null
            ? null
            : await db.ConnectionSyncPolicies.AsNoTracking()
                .Where(x => x.TenantId == job.TenantId && x.ConnectionId == job.ConnectionId.Value && x.ResourceType == resourceType)
                .Select(x => new { x.IntervalSeconds })
                .FirstOrDefaultAsync(cancellationToken);
        var previous = scheduledPrefix is null
            ? null
            : await db.IntegrationJobs.AsNoTracking()
                .Where(x => x.TenantId == job.TenantId && x.Id != job.Id && x.CreatedAt < job.CreatedAt && x.JobDedupKey.StartsWith(scheduledPrefix))
                .OrderByDescending(x => x.CreatedAt)
                .Select(x => (DateTimeOffset?)x.CreatedAt)
                .FirstOrDefaultAsync(cancellationToken);

        var actualInterval = previous is { } previousAt
            ? job.CreatedAt - previousAt
            : (TimeSpan?)null;
        return new JobScanView(
            mode,
            label,
            detail,
            window,
            policy?.IntervalSeconds,
            policy is null ? null : DurationLabel(TimeSpan.FromSeconds(policy.IntervalSeconds)),
            previous?.ToString("O"),
            actualInterval is { } gap && gap > TimeSpan.Zero ? DurationLabel(gap) : null);
    }

    private async Task<JobOrderContextView?> OrderContext(IntegrationJob job, CancellationToken cancellationToken)
    {
        Guid? orderId = null;
        Guid? packageId = null;
        Guid? invoiceId = null;
        Guid? claimId = null;
        string? externalOrderId = null;
        string? externalPackageId = null;

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(job.PayloadJson);
            var root = document.RootElement;
            orderId = GuidValue(root, "orderId");
            packageId = GuidValue(root, "packageId");
            invoiceId = GuidValue(root, "invoiceId");
            claimId = GuidValue(root, "claimId");
            externalOrderId = StringValue(root, "externalOrderId");
            externalPackageId = StringValue(root, "externalPackageId");
        }
        catch (System.Text.Json.JsonException) { }

        if (invoiceId is { } invoiceGuid && (orderId is null || packageId is null))
        {
            var invoice = await db.Invoices.AsNoTracking()
                .Where(x => x.TenantId == job.TenantId && x.Id == invoiceGuid)
                .Select(x => new { x.OrderId, x.PackageId })
                .SingleOrDefaultAsync(cancellationToken);
            if (invoice is not null)
            {
                orderId ??= invoice.OrderId;
                packageId ??= invoice.PackageId;
            }
        }

        string? cargoProvider = null;
        string? cargoTrackingNumber = null;
        if (packageId is { } packageGuid)
        {
            var package = await db.ShipmentPackages.AsNoTracking()
                .Where(x => x.TenantId == job.TenantId && x.Id == packageGuid)
                .Select(x => new { x.OrderId, x.ExternalPackageId, x.CargoProviderExternalId, x.CargoTrackingNumber })
                .SingleOrDefaultAsync(cancellationToken);
            if (package is not null)
            {
                orderId ??= package.OrderId;
                externalPackageId ??= package.ExternalPackageId;
                cargoProvider = package.CargoProviderExternalId;
                cargoTrackingNumber = package.CargoTrackingNumber;
            }
        }

        if (claimId is { } claimGuid)
        {
            var claimOrderId = await db.ReturnClaims.AsNoTracking()
                .Where(x => x.TenantId == job.TenantId && x.Id == claimGuid)
                .Select(x => x.OrderId)
                .SingleOrDefaultAsync(cancellationToken);
            if (claimOrderId != Guid.Empty) orderId ??= claimOrderId;
        }

        // Trendyol's "0" placeholder names no single package: several awaiting-payment orders hold it.
        if (orderId is null && !string.IsNullOrWhiteSpace(externalPackageId) && !ShipmentPackageSupersession.IsPlaceholder(externalPackageId))
        {
            var package = await db.ShipmentPackages.AsNoTracking()
                .Where(x => x.TenantId == job.TenantId && x.ExternalPackageId == externalPackageId)
                .Select(x => new { x.OrderId, x.CargoProviderExternalId, x.CargoTrackingNumber })
                .SingleOrDefaultAsync(cancellationToken);
            if (package is not null)
            {
                orderId = package.OrderId;
                cargoProvider ??= package.CargoProviderExternalId;
                cargoTrackingNumber ??= package.CargoTrackingNumber;
            }
        }

        var order = orderId is { } localOrderId
            ? await db.Orders.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == job.TenantId && x.Id == localOrderId, cancellationToken)
            : !string.IsNullOrWhiteSpace(externalOrderId)
                ? await db.Orders.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == job.TenantId && (job.ConnectionId == null || x.ConnectionId == job.ConnectionId) && x.ExternalOrderId == externalOrderId, cancellationToken)
                : null;
        if (order is null) return null;

        var lineCount = await db.OrderLines.AsNoTracking().CountAsync(x => x.TenantId == job.TenantId && x.OrderId == order.Id, cancellationToken);
        return new JobOrderContextView(order.Id, order.OrderNumber, order.ExternalOrderId, order.DerivedStatus, order.Currency, order.NetAmount,
            order.OrderedAt, externalPackageId, cargoProvider, cargoTrackingNumber, CustomerName(order.CustomerSnapshotJson), lineCount);
    }

    private static Guid? PayloadGuid(string payloadJson, string field)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(payloadJson);
            return GuidValue(document.RootElement, field);
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    private void AddOutboxEvent(IntegrationJob job, DateTimeOffset now)
    {
        var metadata = IntegrationJobMetadataPolicy.Apply(job);
        db.IntegrationOutboxEvents.Add(new IntegrationOutboxEvent
        {
            Id = Guid.CreateVersion7(),
            TenantId = job.TenantId,
            ResourceType = metadata.ResourceType,
            OperationType = metadata.OperationType,
            AggregateType = "IntegrationJob",
            AggregateId = job.Id,
            AggregateVersion = job.Version,
            PayloadJson = JsonSerializer.Serialize(new { jobId = job.Id, jobType = job.JobType, status = JobStatusText(job.Status), version = job.Version }),
            CreatedAt = now,
            NextAttemptAt = now
        });
    }

    internal const string ContinuingStatus = "CONTINUING";

    private static string JobStatusText(JobStatus status) => status == JobStatus.RetryScheduled ? "RETRY_SCHEDULED" : status == JobStatus.ManualReview ? "MANUAL_REVIEW" : status.ToString().ToUpperInvariant();

    private static Guid? GuidValue(System.Text.Json.JsonElement root, string name) =>
        Property(root, name) is { } value && value.ValueKind == System.Text.Json.JsonValueKind.String && Guid.TryParse(value.GetString(), out var result)
            ? result
            : null;

    private static string? StringValue(System.Text.Json.JsonElement root, string name) =>
        Property(root, name) is { } value && value.ValueKind == System.Text.Json.JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool BoolValue(System.Text.Json.JsonElement root, string name) =>
        Property(root, name) is { } value && value.ValueKind == System.Text.Json.JsonValueKind.True;

    private static int? IntValue(System.Text.Json.JsonElement root, string name) =>
        Property(root, name) is { } value && value.ValueKind == System.Text.Json.JsonValueKind.Number && value.TryGetInt32(out var result)
            ? result
            : null;

    private static string? ScheduledResourceType(string dedupKey)
    {
        if (!dedupKey.StartsWith("scheduled:", StringComparison.Ordinal)) return null;
        if (dedupKey.StartsWith("scheduled:orders:", StringComparison.Ordinal)) return "ORDERS";
        if (dedupKey.StartsWith("scheduled:order-recovery:", StringComparison.Ordinal)) return "ORDER_RECOVERY";
        if (dedupKey.StartsWith("scheduled:order-lifecycle:", StringComparison.Ordinal)) return "ORDER_LIFECYCLE";
        if (dedupKey.StartsWith("scheduled:order-reconcile-short:", StringComparison.Ordinal)) return "ORDER_RECONCILE_SHORT";
        if (dedupKey.StartsWith("scheduled:order-reconcile-medium:", StringComparison.Ordinal)) return "ORDER_RECONCILE_MEDIUM";
        if (dedupKey.StartsWith("scheduled:order-reconcile-daily:", StringComparison.Ordinal)) return "ORDER_RECONCILE_DAILY";
        if (dedupKey.StartsWith("scheduled:returns:", StringComparison.Ordinal)) return "RETURNS";
        if (dedupKey.StartsWith("scheduled:return-lifecycle:", StringComparison.Ordinal)) return "RETURN_LIFECYCLE";
        if (dedupKey.StartsWith("scheduled:return-reconcile-short:", StringComparison.Ordinal)) return "RETURN_RECONCILE_SHORT";
        if (dedupKey.StartsWith("scheduled:return-reconcile-medium:", StringComparison.Ordinal)) return "RETURN_RECONCILE_MEDIUM";
        if (dedupKey.StartsWith("scheduled:return-reconcile-daily:", StringComparison.Ordinal)) return "RETURN_RECONCILE_DAILY";
        if (dedupKey.StartsWith("scheduled:stock-reconcile-short:", StringComparison.Ordinal)) return "STOCK_RECONCILE_SHORT";
        if (dedupKey.StartsWith("scheduled:stock-reconcile-medium:", StringComparison.Ordinal)) return "STOCK_RECONCILE_MEDIUM";
        if (dedupKey.StartsWith("scheduled:stock-reconcile-daily:", StringComparison.Ordinal)) return "STOCK_RECONCILE_DAILY";
        if (dedupKey.StartsWith("scheduled:reference:", StringComparison.Ordinal)) return "REFERENCE_DATA";
        if (dedupKey.StartsWith("scheduled:finance:", StringComparison.Ordinal)) return "FINANCE";
        if (dedupKey.StartsWith("scheduled:listing-verify:", StringComparison.Ordinal)) return ListingVerificationPolicy.ResourceType;
        return null;
    }

    private static string? ScheduledPrefix(string dedupKey)
    {
        if (!dedupKey.StartsWith("scheduled:", StringComparison.Ordinal)) return null;
        var separator = dedupKey.LastIndexOf(':');
        return separator > 0 ? dedupKey[..separator] : dedupKey;
    }

    private static string DurationLabel(TimeSpan duration)
    {
        var seconds = Math.Max(0, (int)Math.Round(duration.TotalSeconds));
        if (seconds < 60) return $"{seconds} sn";
        var minutes = seconds / 60;
        return seconds % 60 == 0 ? $"{minutes} dk" : $"{minutes} dk {seconds % 60} sn";
    }

    private static System.Text.Json.JsonElement? Property(System.Text.Json.JsonElement root, string name)
    {
        foreach (var property in root.EnumerateObject())
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) return property.Value;
        return null;
    }

    private static string? CustomerName(string snapshot)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(snapshot);
            var first = TextValue(document.RootElement, "customerFirstName", "firstName");
            var last = TextValue(document.RootElement, "customerLastName", "lastName");
            if (!string.IsNullOrWhiteSpace(first) || !string.IsNullOrWhiteSpace(last)) return string.Join(' ', new[] { first, last }.Where(value => !string.IsNullOrWhiteSpace(value)));
            foreach (var name in new[] { "name", "fullName", "customerName", "firstName" })
                if (Property(document.RootElement, name) is { } value && value.ValueKind == System.Text.Json.JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()))
                    return value.GetString();
        }
        catch (System.Text.Json.JsonException) { }
        return null;
    }

    private static string? TextValue(System.Text.Json.JsonElement root, params string[] names)
    {
        foreach (var name in names)
            if (Property(root, name) is { } value && value.ValueKind == System.Text.Json.JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())) return value.GetString();
        return null;
    }

    private async Task<Dictionary<Guid, FailureTime>> FailureTimes(IReadOnlyCollection<IntegrationJob> jobs, CancellationToken cancellationToken)
    {
        if (jobs.Count == 0) return [];
        var jobIds = jobs.Select(x => x.Id).ToArray();
        var waitingCodes = JobWaitingPolicy.Codes.ToArray();
        // Only finished attempts count: a run in progress has not failed. A waiting check (the marketplace was still
        // processing) is counted apart and is not an error time.
        var rows = (await db.JobAttempts.AsNoTracking()
            .Where(x => x.TenantId == jobs.First().TenantId && jobIds.Contains(x.JobId) && !x.Succeeded && x.CompletedAt != null)
            .GroupBy(x => x.JobId)
            .Select(group => new
            {
                JobId = group.Key,
                FirstFailedAt = group.Min(x => x.ErrorCode != null && waitingCodes.Contains(x.ErrorCode) ? null : (DateTimeOffset?)x.StartedAt),
                LastFailedAt = group.Max(x => x.ErrorCode != null && waitingCodes.Contains(x.ErrorCode) ? null : x.CompletedAt),
                Waiting = group.Count(x => x.ErrorCode != null && waitingCodes.Contains(x.ErrorCode))
            })
            .ToListAsync(cancellationToken))
            .ToDictionary(x => x.JobId);
        var result = new Dictionary<Guid, FailureTime>();
        foreach (var job in jobs)
        {
            if (!rows.TryGetValue(job.Id, out var row)) continue;
            // A job that ran out of attempts on a waiting check ended there: that last check is its failure.
            result[job.Id] = job.Status == JobStatus.Dead && row.LastFailedAt is null && row.Waiting > 0 && JobWaitingPolicy.IsWaitingCode(job.LastErrorCode)
                ? new FailureTime(job.CompletedAt, job.CompletedAt, row.Waiting - 1)
                : new FailureTime(row.FirstFailedAt, row.LastFailedAt, row.Waiting);
        }
        return result;
    }

    // An attempt as the job screens show it: a waiting check is not a failure, unless it is the last attempt of a job
    // that ran out of attempts on it.
    private static string AttemptOutcome(IntegrationJob job, JobAttemptDetailView attempt) => JobWaitingPolicy.AttemptOutcome(
        attempt.CompletedAt is not null,
        attempt.Succeeded,
        attempt.ErrorCode,
        job.Status == JobStatus.Dead && attempt.AttemptNumber == job.AttemptCount);

    // Jobs of the shared Trendyol job types also run for n11 connections, so the marketplace shown to
    // the operator comes from the connection when the job type does not name one.
    private async Task<Dictionary<Guid, string>> ConnectionPlatformsAsync(Guid tenantId, IReadOnlyCollection<IntegrationJob> jobs, CancellationToken cancellationToken)
    {
        var connectionIds = jobs.Where(job => job.ConnectionId.HasValue).Select(job => job.ConnectionId!.Value).Distinct().ToArray();
        if (connectionIds.Length == 0) return [];
        return await db.PlatformConnections.AsNoTracking()
            .Where(connection => connection.TenantId == tenantId && connectionIds.Contains(connection.Id))
            .Select(connection => new { connection.Id, connection.PlatformCode })
            .ToDictionaryAsync(connection => connection.Id, connection => connection.PlatformCode, cancellationToken);
    }

    // A Shopify create stopped at its publication before the publish fix reads with the publish code ("Yayına alınamadı").
    private static JobSummaryView Summary(IntegrationJob x, FailureTime? failure = null, int batchCount = 1,
        DateTimeOffset? lastAttemptStartedAt = null, string? platformCode = null) =>
        Summary(x, PlainError(ShopifyPublishOnlyFailure.Display(x.JobType, x.LastErrorCode, x.LastErrorSummary)), failure, batchCount,
            lastAttemptStartedAt, platformCode);

    // The code stays; a developer-worded summary reads as its plain sentence (JobErrorMessages).
    private static (string? Code, string? Summary) PlainError((string? Code, string? Summary) error) => (error.Code, JobErrorMessages.Display(error.Code, error.Summary));

    private static JobSummaryView Summary(IntegrationJob x, (string? Code, string? Summary) error, FailureTime? failure, int batchCount, DateTimeOffset? lastAttemptStartedAt, string? platformCode) => new(
        x.Id, x.ConnectionId, x.JobType, Wire(x.Status), x.AttemptCount, x.MaxAttempts,
        x.AvailableAt, error.Code, error.Summary, x.CorrelationId,
        x.CreatedAt, x.StartedAt, x.CompletedAt, Marketplace(x.JobType, platformCode), ExternalId(x.PayloadJson),
        failure?.FirstFailedAt, failure?.LastFailedAt,
        x.Status is JobStatus.Pending or JobStatus.RetryScheduled ? x.AvailableAt : null,
        Math.Max(1, batchCount), x.ProgressCurrent, x.ProgressTotal, x.ProgressPercent, x.ProgressLabel,
        x.ProgressReceived, x.ProgressProcessed, x.ProgressSkipped, x.ProgressFailed,
        lastAttemptStartedAt, x.HeartbeatAt,
        failure?.WaitingChecks ?? 0,
        Math.Max(1, x.MaxAttempts - x.WaitingChecks),
        x.Status is JobStatus.Pending or JobStatus.RetryScheduled && JobWaitingPolicy.IsWaitingCode(x.LastErrorCode),
        JobResource(x));

    internal const string OwnerAcceptedCode = "OWNER_ACCEPTED";

    private static JobChangeView? Change(IntegrationJob job)
    {
        var type = job.JobType.ToUpperInvariant();
        if (type is MarketplaceJobTypes.OrderStatusSync or MarketplaceJobTypes.ShopifyOrderStatusSync or MarketplaceJobTypes.HepsiburadaOrderStatusSync or MarketplaceJobTypes.PazaramaOrderStatusSync or MarketplaceJobTypes.PttAvmOrderStatusSync) return new("Tarama türü",
            "Sipariş durum taraması", "Açık siparişlerin paket ve taşıma durumları kontrol edilerek yerel durum güncellendi.");
        if (type == MarketplaceJobTypes.TrendyolOrderCargoInfoReconciliation) return new("Tarama türü", "Trendyol kargo bilgi taraması", "Teslim edilen Trendyol paketlerinin kargo bilgileri salt okunur olarak yenilendi.");
        if (type == InvoicingJobTypes.InvoiceSubmit
            && (job.LastErrorCode == "EFATURAM_FISCAL_PAYLOAD_INVALID"
                || job.LastErrorCode == "EFATURAM_REQUEST_REJECTED"))
        {
            var detail = job.LastErrorSummary switch
            {
                "EFATURAM_RECIPIENT_TAX_ID_REQUIRED" => "Alıcı için gerekli vergi kimlik numarası bulunamadı. Bireysel e-Arşiv alıcılarında 11111111111 kullanılır; kurumsal alıcı için şirket VKN'si, e-Fatura alıcısı için gerçek TCKN gerekir. Eksik şirket veya alıcı bilgisi pazaryeri fatura adresine girilip sipariş eşitlendikten sonra yeniden deneyin. Bu fatura kesilmiş sayılmaz.",
                InvoiceIssuePolicy.RecipientKindUnknownCode => InvoiceIssuePolicy.RecipientKindUnknown.Message + " Fatura kesilmiş sayılmaz.",
                InvoiceIssuePolicy.RecipientPlaceholderForCorporateCode => InvoiceIssuePolicy.RecipientPlaceholderForCorporate.Message + " Fatura kesilmiş sayılmaz.",
                "EFATURAM_RECIPIENT_TAX_ID_PLACEHOLDER_NOT_ALLOWED" => "Bu eski denemede 11111111111 nedeniyle fatura gönderilmedi. Bireysel e-Arşiv alıcılarında bu değer kullanılır; kurumsal ve e-Fatura alıcılarında gerçek VKN/TCKN gerekir. Sipariş bilgilerini güncelleyip fatura denemesini yeniden kuyruğa alın. Fatura kesilmiş sayılmaz.",
                _ => "E-Faturam isteği kabul etmedi. Bu kayıt fatura olarak kesilmiş sayılmaz; hata ayrıntısındaki alıcı/fatura bilgileri düzeltilip güvenli yeniden deneme yapılmalıdır."
            };
            return new("İstek sonucu", "Fatura gönderilmedi", detail);
        }
        // A job the owner closed by decision (OwnerAcceptsInvoiceLeftovers): its note says what happened, not this job.
        if (job.LastErrorCode == OwnerAcceptedCode)
            return new("Sonuç", "Sahip kararıyla kapatıldı", job.LastErrorSummary ?? "Sahip kararıyla kabul sayıldı.");
        if (type is MarketplaceJobTypes.OrderReconciliation or MarketplaceJobTypes.ShopifyOrderReconciliation) return new("Tarama türü",
            "Kapsamlı sipariş taraması", "Yerel siparişler ile pazaryeri kayıtları karşılaştırıldı; durum ve paket farklılıkları düzeltildi.");
        if (type is MarketplaceJobTypes.OrderInvoiceReconciliation or MarketplaceJobTypes.ShopifyOrderInvoiceReconciliation or MarketplaceJobTypes.HepsiburadaOrderInvoiceReconciliation) return new("Tarama türü",
            "Fatura durumu takibi", "Teslim edilmiş ve açık paketlerin pazaryeri fatura durumu kontrol edildi.");
        if (type is MarketplaceJobTypes.OrderRecoverySync or MarketplaceJobTypes.ShopifyOrderRecoverySync or MarketplaceJobTypes.HepsiburadaOrderRecoverySync or MarketplaceJobTypes.N11OrderRecoverySync or MarketplaceJobTypes.PazaramaOrderRecoverySync or MarketplaceJobTypes.PttAvmOrderRecoverySync) return new("Tarama türü",
            "Tam sipariş taraması", "Erişilebilen sipariş pencereleri taranarak eksik yerel kayıtlar tamamlandı.");
        if (type is MarketplaceJobTypes.OrderSync or MarketplaceJobTypes.ShopifyOrderSync or MarketplaceJobTypes.HepsiburadaOrderSync or MarketplaceJobTypes.N11OrderSync or MarketplaceJobTypes.PazaramaOrderSync or MarketplaceJobTypes.PttAvmOrderSync) return new("Yapılan değişiklik",
            "Sipariş senkronizasyonu", "Sipariş bilgileri pazaryerinden eşitlendi.");
        if (type is MarketplaceJobTypes.ReferenceSync or MarketplaceJobTypes.HepsiburadaReferenceSync or MarketplaceJobTypes.N11ReferenceSync or MarketplaceJobTypes.PazaramaReferenceSync or MarketplaceJobTypes.PttAvmReferenceSync)
            return new("Yapılan işlem", type == MarketplaceJobTypes.HepsiburadaReferenceSync ? "Hepsiburada kategori ve eşleştirme verisi"
                : type == MarketplaceJobTypes.N11ReferenceSync ? "N11 kategori ve eşleştirme verisi"
                : type == MarketplaceJobTypes.PttAvmReferenceSync ? "PttAVM kategori verisi" : type == MarketplaceJobTypes.PazaramaReferenceSync
                ? "Pazarama kategori, özellik ve marka verisi" : "Trendyol kategori ve eşleştirme verisi",
                "Kategori, özellik ve eşleştirme referansları salt okunur yenilendi; dış platforma veri gönderilmedi.");
        if ((SaleStatusJobPayload.ChangeOf(type, job.PayloadJson) ?? ProductOrInvoiceChange(type)) is { } explicitChange) return explicitChange;

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(job.PayloadJson);
            var root = document.RootElement;
            if (type.Contains("SHIPMENT_ACTION", StringComparison.Ordinal))
            {
                var action = StringValue(root, "action")?.ToUpperInvariant();
                var payload = StringValue(root, "payloadJson");
                using var nested = string.IsNullOrWhiteSpace(payload) ? null : System.Text.Json.JsonDocument.Parse(payload);
                var provider = nested is null ? null : StringValue(nested.RootElement, "cargoProvider");
                if (action == "CHANGE_CARGO_PROVIDER") return new("Yapılan değişiklik", "Kargo firması değişikliği", provider is null ? "Yeni firma bilgisi gönderilmedi." : $"Yeni firma: {provider}");
                if (action == "PICKING") return new("Yapılan değişiklik", "Sipariş işleme alındı", "Paket Trendyol’a işleme alma isteğiyle gönderildi.");
                if (!string.IsNullOrWhiteSpace(action)) return new("Yapılan değişiklik", action.Replace('_', ' '), "Paket işlemi Trendyol’a gönderildi.");
            }
        }
        catch (System.Text.Json.JsonException) { }
        return null;
    }

    // Product and invoice jobs, each by its own type (P2/P3 of the 1 Nov 2026 review): a publication, update or archive
    // writes to the marketplace; a product read and an approval check only read; only the invoice deliveries send the
    // invoice to the marketplace; the due scan is the panel's own; E-Faturam reads come from E-Faturam.
    internal static JobChangeView? ProductOrInvoiceChange(string jobType) => jobType.ToUpperInvariant() switch
    {
        MarketplaceJobTypes.ProductCreate => new("Yapılan değişiklik", "Ürün yayını", "Ürün pazaryerine gönderildi."),
        MarketplaceJobTypes.ProductUpdate => new("Yapılan değişiklik", "Ürün güncellemesi", "Ürün değişiklikleri pazaryerine gönderildi."),
        MarketplaceJobTypes.ProductArchive => new("Yapılan değişiklik", "Ürün arşivleme", "Arşivleme isteği pazaryerine gönderildi."),
        MarketplaceJobTypes.ProductApprovalReconcile => new("Yapılan işlem", "Ürün onay kontrolü", "Gönderilen ürünün pazaryerindeki onay durumu okundu; pazaryerine veri gönderilmedi."),
        MarketplaceJobTypes.ProductSync or MarketplaceJobTypes.ShopifyProductSync or MarketplaceJobTypes.HepsiburadaProductSync
            => new("Yapılan işlem", "Ürün senkronizasyonu", "Ürün bilgileri pazaryerinden okundu; pazaryerine veri gönderilmedi."),
        MarketplaceJobTypes.CatalogStructureImport => new("Yapılan işlem", "Kategori ve özellik yapısı", "Pazaryeri ürünlerinden panel kategorileri, seçenekleri, özellikleri ve eşleşmeleri çıkarıldı; pazaryerine veri gönderilmedi."),
        InvoicingJobTypes.MarketplaceDelivery or InvoicingJobTypes.ManualOrderInvoiceDelivery
            => new("Yapılan değişiklik", "Fatura iletimi", "Fatura isteği pazaryerine gönderildi."),
        InvoicingJobTypes.InvoiceSubmit => new("Yapılan değişiklik", "Fatura kesimi", "Fatura E-Faturam'a gönderildi."),
        InvoicingJobTypes.InvoiceCancellation => new("Yapılan değişiklik", "Fatura iptali", "İptal isteği E-Faturam'a gönderildi."),
        InvoicingJobTypes.InvoiceReconcile => new("Yapılan işlem", "Fatura durumu", "Fatura durumu E-Faturam'dan okundu."),
        InvoicingJobTypes.InvoiceDocumentFetch => new("Yapılan işlem", "Fatura belgesi", "Fatura belgesi E-Faturam'dan okundu."),
        InvoicingJobTypes.InvoiceDueScan => new("Tarama türü", "Fatura vade taraması", "Panel içi tarama: kesilmesi gereken faturalar panelde kontrol edildi; dış servise istek gönderilmedi."),
        ProductMediaJobTypes.Archive => new("Yapılan işlem", "Görsel arşivi", "Ürün görsellerinin asılları kaynak adresten okunup panelin kendi deposuna kopyalandı; pazaryerine veri gönderilmedi, görsel adresleri değişmedi."),
        ProductMediaJobTypes.Verify => new("Yapılan işlem", "Görsel arşivi denetimi", "Arşivdeki görsel dosyaları ve kaynak adresleri denetlendi; pazaryerine veri gönderilmedi."),
        _ => null
    };

    // The platform a job talks to: the connection's platform when it has one (shared types such as ORDER_STATUS_SYNC
    // run for every marketplace), otherwise the platform its type names; invoicing jobs talk to E-Faturam. "Ravencia" is
    // the panel's own work, which calls no outside service.
    internal static string Marketplace(string jobType, string? platformCode = null)
    {
        if (jobType.Contains("EFATURAM", StringComparison.OrdinalIgnoreCase) || string.Equals(platformCode, "TRENDYOL_EFATURAM", StringComparison.OrdinalIgnoreCase)) return "E-Faturam";
        var code = platformCode?.ToUpperInvariant() ?? (jobType.IndexOf('_') is > 0 and var cut ? jobType[..cut].ToUpperInvariant() : "");
        return MarketplaceDisplayNames.Of(code, "Ravencia");
    }

    // What tells two jobs of one type apart: a round of "Stok ve Fiyat Kontrolü" from the stock retry pass (both
    // STOCK_RECONCILIATION, the key says which), else the payload's list.
    internal const string FullStockRoundResource = "FULL_STOCK_RECONCILE";

    private static string? JobResource(IntegrationJob job) =>
        job.JobType == MarketplaceJobTypes.StockReconciliation && job.JobDedupKey.StartsWith(FullStockReconcilePolicy.DedupPrefix, StringComparison.Ordinal)
            ? FullStockRoundResource
            : PayloadResource(job.PayloadJson);

    // The list the job works on (a reference sync reads CATEGORIES, BRANDS or CATEGORY_ATTRIBUTES), which tells two jobs of one type apart.
    private static string? PayloadResource(string payloadJson)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(payloadJson);
            return document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && document.RootElement.TryGetProperty("resourceType", out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String
                ? value.GetString() : null;
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    private static string? ExternalId(string payloadJson)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(payloadJson);
            foreach (var name in new[] { "externalOrderId", "externalClaimId", "externalPackageId", "externalProductId", "externalVariantId" })
                if (document.RootElement.TryGetProperty(name, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String)
                    return value.GetString();
        }
        catch (System.Text.Json.JsonException) { }
        // Product sends, updates and price/stock uploads carry the marketplace's batch or tracking id instead.
        return HepsiburadaStageCertificationPolicy.OperationIdForDisplay(payloadJson);
    }

    private sealed record FailureTime(DateTimeOffset? FirstFailedAt, DateTimeOffset? LastFailedAt, int WaitingChecks = 0);

    private static bool TryParseStatus(string value, out JobStatus status) => EnumNames.TryParse(value.Replace("_", string.Empty, StringComparison.Ordinal), out status);
    private static string Wire(JobStatus status) => status switch
    {
        JobStatus.RetryScheduled => "RETRY_SCHEDULED",
        JobStatus.ManualReview => "MANUAL_REVIEW",
        _ => status.ToString().ToUpperInvariant()
    };
}
