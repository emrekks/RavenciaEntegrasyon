using System.Text.Json.Serialization;

namespace MarketplaceHub.Application;

public enum JobCompletionKind
{
    Succeeded,
    Retry,
    Blocked,
    Dead,
    ManualReview
}

public sealed record JobExecutionResult(
    JobCompletionKind Kind,
    string? ErrorCode = null,
    string? ErrorSummary = null,
    TimeSpan? RetryAfter = null,
    string? RemoteRequestId = null,
    bool RefundAttempt = false,
    // The marketplace rejected the call for quota: other jobs of the same connection and lock group
    // are not leased until RetryAfter has passed.
    bool BackOffConnection = false)
{
    public bool Succeeded => Kind == JobCompletionKind.Succeeded;

    public static JobExecutionResult Success() => new(JobCompletionKind.Succeeded);
    /// <summary>The job is done without anything to do (e.g. the marketplace already holds it); the code and summary say why.</summary>
    public static JobExecutionResult SuccessWithNote(string code, string summary) => new(JobCompletionKind.Succeeded, code, Safe(summary));
    /// <summary>The job could not start yet (e.g. its connection lock is busy); retry later without consuming an attempt.</summary>
    public static JobExecutionResult Deferred(string code, string? summary = null, TimeSpan? retryAfter = null) =>
        new(JobCompletionKind.Retry, code, Safe(summary), retryAfter, null, RefundAttempt: true);
    public const string ContinueCode = "SLICE_CONTINUES";
    /// <summary>A long job finished one bounded slice and saved its position; it runs again shortly without consuming an attempt.</summary>
    public static JobExecutionResult Continue(string summary, TimeSpan? retryAfter = null) =>
        new(JobCompletionKind.Retry, ContinueCode, Safe(summary), retryAfter ?? TimeSpan.FromSeconds(2), null, RefundAttempt: true);
    public bool Continues => Kind == JobCompletionKind.Retry && ErrorCode == ContinueCode;
    public static JobExecutionResult Retry(string code, string? summary = null, TimeSpan? retryAfter = null, string? remoteRequestId = null) =>
        new(JobCompletionKind.Retry, code, Safe(summary), retryAfter, remoteRequestId);
    public static JobExecutionResult Blocked(string code, string? summary = null, string? remoteRequestId = null) =>
        new(JobCompletionKind.Blocked, code, Safe(summary), null, remoteRequestId);
    public static JobExecutionResult Dead(string code, string? summary = null, string? remoteRequestId = null) =>
        new(JobCompletionKind.Dead, code, Safe(summary), null, remoteRequestId);
    public static JobExecutionResult ManualReview(string code, string? summary = null, string? remoteRequestId = null) =>
        new(JobCompletionKind.ManualReview, code, Safe(summary), null, remoteRequestId);
    /// <summary>The processor's generic refusal (MarketplaceJobProcessor.GenericRefusal): Blocked like any other refusal, and
    /// marked, so the run counts no failure of its own for it. Only this factory sets the mark; a result equal in every
    /// written field is not one.</summary>
    public static JobExecutionResult GenericRefusal(string code, string summary) => Blocked(code, summary) with { IsGenericRefusal = true };
    /// <summary>Set by GenericRefusal only. Not written anywhere: left out of JSON, and no stored field holds it.</summary>
    [JsonIgnore] public bool IsGenericRefusal { get; private init; }

    public static JobExecutionResult FromAdapterError(AdapterError error) => error.Class switch
    {
        // The panel's own open circuit refused the request before it was sent (LocalCircuitOpen): the job keeps its
        // attempt and runs again when the break is over; the connection's other families are not held back.
        AdapterErrorClass.RateLimit when LocalCircuitOpen.IsCode(error.Code) =>
            Deferred(error.Code, error.SafeMessage, BoundedRemoteWait(error.RetryAfter) ?? TimeSpan.FromSeconds(30)),
        // A quota rejection is not the job's fault: it keeps its attempt and the connection backs off.
        AdapterErrorClass.RateLimit =>
            new(JobCompletionKind.Retry, error.Code, Safe(error.SafeMessage), BoundedRemoteWait(error.RetryAfter) ?? TimeSpan.FromSeconds(30), error.RemoteRequestId, RefundAttempt: true, BackOffConnection: true),
        AdapterErrorClass.TransientNetwork or AdapterErrorClass.Remote5xx =>
            Retry(error.Code, error.SafeMessage, BoundedRemoteWait(error.RetryAfter), error.RemoteRequestId),
        AdapterErrorClass.InternalBug or AdapterErrorClass.ContractViolation => ManualReview(error.Code, error.SafeMessage, error.RemoteRequestId),
        // Refused credentials or access do not change from one minute to the next: the connection's other jobs of
        // the same group wait (five minutes unless the marketplace said how long) instead of each hitting the same wall.
        AdapterErrorClass.Authentication =>
            new(JobCompletionKind.Blocked, error.Code, Safe(error.SafeMessage), BoundedRemoteWait(error.RetryAfter) ?? TimeSpan.FromMinutes(5), error.RemoteRequestId, BackOffConnection: true),
        _ => Blocked(error.Code, error.SafeMessage, error.RemoteRequestId)
    };

    // A wait a marketplace asked for is never trusted beyond a quarter hour: a misread header (an epoch taken
    // as seconds, a far-future date) must not park the job and its connection for years.
    public static readonly TimeSpan MaximumRemoteWait = TimeSpan.FromMinutes(15);

    private static TimeSpan? BoundedRemoteWait(TimeSpan? wait) => wait is { } value && value > TimeSpan.Zero
        ? value > MaximumRemoteWait ? MaximumRemoteWait : value
        : null;

    private static string? Safe(string? value) => string.IsNullOrWhiteSpace(value)
        ? null
        : value.Trim()[..Math.Min(value.Trim().Length, 512)];
}

public sealed record JobAttemptDetailView(
    int AttemptNumber,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    bool Succeeded,
    string? ErrorCode,
    string? ErrorSummary,
    // SUCCEEDED, FAILED, WAITING (the marketplace was still processing; JobWaitingPolicy) or RUNNING.
    string Outcome = "FAILED");

public sealed record JobSummaryView(
    Guid Id,
    Guid? ConnectionId,
    string JobType,
    string Status,
    int AttemptCount,
    int MaxAttempts,
    DateTimeOffset AvailableAt,
    string? LastErrorCode,
    string? LastErrorSummary,
    string CorrelationId,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    string Marketplace = "Trendyol",
    string? ExternalId = null,
    DateTimeOffset? FirstFailedAt = null,
    DateTimeOffset? LastFailedAt = null,
    DateTimeOffset? NextRetryAt = null,
    int BatchCount = 1,
    int ProgressCurrent = 0,
    int? ProgressTotal = null,
    int? ProgressPercent = null,
    string? ProgressLabel = null,
    int ProgressReceived = 0,
    int ProgressProcessed = 0,
    int ProgressSkipped = 0,
    int ProgressFailed = 0,
    DateTimeOffset? LastAttemptStartedAt = null,
    DateTimeOffset? HeartbeatAt = null,
    // Attempts that were waiting checks (JobWaitingPolicy), the job's own attempt budget without the attempts those
    // checks gave back, and whether the job now only waits for the marketplace to finish.
    int WaitingChecks = 0,
    int AttemptBudget = 0,
    bool Waiting = false,
    // The payload's resourceType (CATEGORIES, BRANDS ...): which list a reference sync reads.
    string? Resource = null,
    // The grouped list (JobListQuery.GroupByModel) only: the model's colour cards one send queued to the connection
    // together, this row being the newest of them. Null for a job shown on its own.
    JobModelGroupView? ModelGroup = null,
    // A failed job the owner marked as seen ("Görüldü Olarak İşaretle"): when and by whom; null when not marked.
    DateTimeOffset? AcknowledgedAt = null,
    string? AcknowledgedBy = null);

// One model (brand + model code, ProductFamilyKeyPolicy) on one connection, one job type and one send (the correlation
// id the requests of one user action share): the jobs of its colour cards. CardCount: the distinct cards. VariantCount:
// the variants the jobs' payloads carried, null when a job's payload does not say (never guessed).
public sealed record JobModelGroupView(string Key, string? ModelCode, string? Title, int CardCount, int? VariantCount, IReadOnlyList<JobModelGroupCardView> Cards);

// A colour card's job in the group, oldest first (the order the send queued them). OptionSignature: the card's first
// variant's options, from which the panel reads the colour as everywhere else. VariantCount: the card's variants the
// job's payload carried; null when it does not say.
public sealed record JobModelGroupCardView(JobSummaryView Job, Guid ProductId, string? Title, string? OptionSignature, int? VariantCount);

public sealed record JobOrderContextView(
    Guid OrderId,
    string OrderNumber,
    string ExternalOrderId,
    string Status,
    string Currency,
    decimal NetAmount,
    DateTimeOffset OrderedAt,
    string? ExternalPackageId = null,
    string? CargoProvider = null,
    string? CargoTrackingNumber = null,
    string? CustomerName = null,
    int LineCount = 0);

public sealed record JobInvoiceContextView(
    Guid InvoiceId,
    string OrderNumber,
    string Status,
    string InvoiceType,
    string Currency,
    decimal PayableTotal,
    string? InvoiceNumber,
    string? ExternalPackageId);

public sealed record JobChangeView(string Label, string Value, string? Detail = null);

public sealed record JobScanView(
    string Mode,
    string Label,
    string Detail,
    string? Window = null,
    int? PlannedIntervalSeconds = null,
    string? PlannedIntervalLabel = null,
    string? PreviousScheduledAt = null,
    string? ActualIntervalLabel = null);

public sealed record JobFailureReasonView(
    string Key,
    string Title,
    string Description,
    string TechnicalDetail,
    int AffectedRecords,
    IReadOnlyList<string> SampleProductIds);

public sealed record JobDetailView(
    JobSummaryView Job,
    IReadOnlyList<JobAttemptDetailView> Attempts,
    JobOrderContextView? Order = null,
    JobChangeView? Change = null,
    IReadOnlyList<JobOrderContextView>? RelatedOrders = null,
    JobScanView? Scan = null,
    IReadOnlyList<JobFailureReasonView>? FailureReasons = null,
    JobInvoiceContextView? Invoice = null,
    Guid? ProductId = null,
    JobVariantResultsView? VariantResults = null,
    JobWriteSummaryView? Write = null,
    JobReadSummaryView? Read = null);

// A publication job's per-variant answer. Source: RECORDED (the job stored it), CARD_STATE (an older job whose card
// still holds this publication's state) or NONE (nothing is known). A variant of the product the job did not carry is
// NOT_SENT; its Reason is null when the reason is not known.
public sealed record JobVariantResultsView(string Source, IReadOnlyList<JobVariantResultView> Items);

// At: when the marketplace gave this answer (the recorded result's time); null when it is read from the card state, which keeps no time.
public sealed record JobVariantResultView(string? Barcode, string? StockCode, string? Options, string Status, string? Reason, DateTimeOffset? At = null);

// The job list returns at most Limit of the newest matching jobs (default 200, max 1,000)
// instead of the whole history. After is the NextCursor of the previous page (paged list only):
// the next page continues the same CreatedAt desc, Id desc order with the same filters.
// Ids: only these jobs (at most MaximumIds), so a screen can follow the jobs it started with one read.
// Search: the jobs one identifier names, whatever their age: the job id, the correlation id or a marketplace id in the
// payload (externalOrderId and the like), each matched whole (JobOperationsService.MatchingSearch).
// GroupByModel (paged list only): a model's product jobs of one send come as one row (JobSummaryView.ModelGroup,
// JobModelGroupPolicy); Limit then counts rows, a group being one, and a group is never split across pages.
// HideSeen: İşlem Takibi's "Görülenleri Gizle" (owner, 21 Dec 2026): failed jobs carrying a holding "Görüldü" mark
// (SeenMarks) are left out; every other job stays. A model row still lists all its cards.
public sealed record JobListQuery(string? Status = null, DateTimeOffset? Since = null, IReadOnlyList<string>? JobTypes = null, int? Limit = null,
    string? After = null, IReadOnlyList<string>? Platforms = null, IReadOnlyList<Guid>? Ids = null, string? Search = null, bool GroupByModel = false,
    bool HideSeen = false)
{
    public const int MaximumSearchLength = 200;
    // Shorter terms would match too many payload values; the job id and correlation id still match at any length.
    public const int MinimumPayloadSearchLength = 4;
    public const int DefaultLimit = 200;
    public const int MaximumLimit = 1_000;
    public const int MaximumIds = 200;
    public int EffectiveLimit => Math.Clamp(Limit ?? DefaultLimit, 1, MaximumLimit);
}

// Keyset position of the last job on a page: its CreatedAt (UTC ticks) and Id. The cursor carries no tenant
// data; the list query is always tenant-scoped, so a cursor from another tenant only moves the position.
public static class JobListCursor
{
    public static string Encode(DateTimeOffset createdAt, Guid id) =>
        Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes($"J1|{createdAt.UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture)}|{id:D}"))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static bool TryDecode(string? cursor, out DateTimeOffset createdAt, out Guid id)
    {
        createdAt = default;
        id = Guid.Empty;
        if (string.IsNullOrWhiteSpace(cursor) || cursor.Length > 128) return false;
        var base64 = cursor.Trim().Replace('-', '+').Replace('_', '/');
        base64 = base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '=');
        Span<byte> bytes = stackalloc byte[96];
        if (!Convert.TryFromBase64String(base64, bytes, out var written)) return false;
        var parts = System.Text.Encoding.ASCII.GetString(bytes[..written]).Split('|');
        if (parts.Length != 3 || parts[0] != "J1"
            || !long.TryParse(parts[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var ticks)
            || ticks < DateTimeOffset.MinValue.UtcTicks || ticks > DateTimeOffset.MaxValue.UtcTicks
            || !Guid.TryParseExact(parts[2], "D", out id))
            return false;
        createdAt = new DateTimeOffset(ticks, TimeSpan.Zero);
        return true;
    }
}

// Per job type, over the requested window: wait = first attempt start minus the time the job
// became runnable (jobs that were never retried), duration = attempt run time.
public sealed record JobTypeMetricView(
    string JobType,
    int Attempts,
    int Failed,
    double? AverageWaitSeconds,
    double? P95WaitSeconds,
    double? AverageDurationSeconds,
    double? P95DurationSeconds,
    int Queued,
    int Running,
    IReadOnlyList<JobTypeLaneView>? Lanes = null);

// Queue phase 1A, item 5: which worker lane ran a job type's attempts in the window (job_attempts.Lane, recorded since queue
// phase 0, 27 Nov 2026) by the lane table's code (HOT, BACKGROUND, PAZARAMA_ORDERS ...), most attempts first; Borrowed counts the attempts that lane ran on a slot borrowed from the pool.
// Attempts from before phase 0 have no lane and are not listed. A job type can run in more than one lane: a scheduled
// Hepsiburada, Pazarama or PttAVM recovery read runs in Arka Plan, the same read started by hand in its platform's lane.
public sealed record JobTypeLaneView(string Lane, int Attempts, int Borrowed);

// The Hata cell of Admin Paneli › Sunucu › Kuyruk ve Kota behind its number: the failed attempts of one job type that
// JobTypeMetricView.Failed counts (same window, waiting checks left out). TotalCount equals that number.
// Groups: one row per error code and the sentence a job screen shows for it, most frequent first (at most
// MaximumGroups; GroupCount is how many there are). Transient: the code is one that comes and goes
// (ConnectionRetestPolicy.IsTransient), so the job retries on its own. Items: the attempts, newest first, one page.
// JobStatus is the job's stored status now (SUCCEEDED: it succeeded later; DEAD / MANUAL_REVIEW: still failing;
// PENDING / RETRY_SCHEDULED / LEASED: it will be or is being retried). FirmName: whose it is, when every firm's are read; JobId is
// then null for a firm other than the asking one, whose job is not opened from here.
public sealed record JobTypeFailureGroupView(string? ErrorCode, string? Reason, int Count, DateTimeOffset FirstSeen, DateTimeOffset LastSeen, bool Transient);
public sealed record JobTypeFailureView(Guid? JobId, Guid AttemptId, DateTimeOffset AttemptedAt, int AttemptNumber, string? StoreName, string? PlatformCode, string? ErrorCode, string? Reason, string JobStatus, bool Transient,
    string? FirmName = null);
public sealed record JobTypeFailuresView(string JobType, int TotalCount, int GroupCount, IReadOnlyList<JobTypeFailureGroupView> Groups, IReadOnlyList<JobTypeFailureView> Items, int Page, int PageSize)
{
    public const int MaximumGroups = 50;
}

// Job counts by status and type over the requested window. The job list returns only the newest jobs, so the tab and
// status counts come from here to show real totals.
// Acknowledged: failed jobs the owner marked as seen, counted apart (the Hata count shows the others).
public sealed record JobCountView(string Status, string JobType, int Count, bool Acknowledged = false);

// İşlem Takibi › "Görüldü Olarak İşaretle" / "Geri Al": the failed jobs (dead, blocked, awaiting review) to mark, at
// most MaximumJobs. Marked: newly marked; Unchanged: already marked; Skipped: not a failed job of the tenant.
public sealed record JobAcknowledgeCommand(IReadOnlyList<Guid>? JobIds)
{
    public const int MaximumJobs = 500;
}
public sealed record JobAcknowledgeResult(int Marked, int Unchanged, int Skipped);
public sealed record JobAcknowledgeClearResult(int Cleared);

// İşlem Takibi › "Tümü Görüldü" (owner, 21 Dec 2026): every unseen failed job the list's filters hold (status,
// period, job types, platforms), marked in batches of JobAcknowledgeCommand.MaximumJobs, at most MaximumMatching per
// request. Marked: newly marked; More: unseen failures were left at the cap (pressing again marks the next ones).
public sealed record JobAcknowledgeMatchingResult(int Marked, bool More)
{
    public const int MaximumMatching = 5_000;
}

// Lane is USER (actions a user started), INITIAL (first imports), HOT (new data) or BACKGROUND.
// Slots: how many jobs the lane runs at once (the worker's Worker:LaneSlots:<lane>, else the lane's default).
// Worker lanes step 1 (19 Nov 2026), the lane against its wait target (LaneWaitTargets, LaneTargets:<lane>; bulk user work stays out of the user lane's figures):
//   TargetSeconds         the longest a job of the lane should wait in the queue (p95);
//   RecentP95WaitSeconds  p95 wait of the jobs the lane leased in the last five minutes (null: none leased);
//   OldestWaitSeconds     how long the oldest job a slot could take now has been waiting (null: none waiting);
//   WaitStatus            OK, OVER_TARGET (missed at this look) or ALERT (missed for ten minutes on end: an open operational
//                         issue QUEUE_WAIT_TARGET_EXCEEDED, which closes itself after ten minutes within target);
//   AlertSince            when the open alert was raised (null without one).
// Worker lanes step 3 (19 Nov 2026): Borrowed, how many jobs the lane runs now beyond its own slots, on idle slots of other
// lanes (Worker:LaneModel=flexible, the default, read by the api too; null with Worker:LaneModel=legacy). Counted over every tenant, like Slots:
// "3 / 2 (+1 ödünç)".
// Queue phase 0 (27 Nov 2026): WaitCauses, why the lane's jobs waited in the window, from the attempts that recorded it (null
// while none did): the wait per known cause and what is left without one.
// Queue phase 2 (27 Nov 2026): Model, the lane model the worker runs (legacy, flexible or dispatcher; the lanes listed are that
// model's). Under the dispatcher (the work-type lanes KULLANICI, ACIL, SIPARIS_OKUMA, DURUM_TARAMASI, IADE, KATALOG, ARKA_PLAN,
// ILK_CEKIM): Reserved, the slots only the lane uses (a reservation for KULLANICI and ACIL, a minimum for SIPARIS_OKUMA and
// DURUM_TARAMASI), and Share, its share of the shared slots (null with the other models); Slots is the two together and
// Borrowed the lane's running jobs outside them. Platforms: the lane's queued and running jobs per marketplace (the tenant's;
// PlatformCode "" for jobs without a connection), every model.
// Asked for every firm (Admin Paneli), all figures count every firm's jobs, but the wait against the target is that of the firm that
// waits longest in the lane: WaitFirmName, whenever WaitStatus is not OK.
public sealed record LaneMetricView(string Lane, int Attempts, double? AverageWaitSeconds, double? P95WaitSeconds, int Queued, int Running, int Slots = 0,
    double? TargetSeconds = null, double? RecentP95WaitSeconds = null, double? OldestWaitSeconds = null, string WaitStatus = LaneWaitStatus.Ok, DateTimeOffset? AlertSince = null,
    int? Borrowed = null, LaneWaitCausesView? WaitCauses = null, int? Reserved = null, int? Share = null, IReadOnlyList<LanePlatformView>? Platforms = null, string? Model = null,
    string? WaitFirmName = null);

public sealed record LanePlatformView(string PlatformCode, int Queued, int Running);

// Seconds summed over Attempts (the lane's first attempts in the window whose causes were recorded: the same attempts its
// average and p95 wait measure): their whole wait, and the part held by the connection's lock group, a quota backoff, a quota
// hold, no free slot (null: no attempt knows that reason, e.g. the slot with legacy lanes), and with no known cause.
public sealed record LaneWaitCausesView(int Attempts, double WaitSeconds, double? LockSeconds, double? BackoffSeconds, double? QuotaHoldSeconds, double? SlotSeconds, double UnknownSeconds);

public static class LaneWaitStatus
{
    public const string Ok = "OK";
    public const string OverTarget = "OVER_TARGET";
    public const string Alert = "ALERT";
}

// Queue phase 0: one quota bucket a connection of the tenant took tokens from in the last 30 days, with its last hour.
//   Bucket          the bucket's code (PLATFORM:NAME, e.g. TRENDYOL:ORDERS_FG, HEPSIBURADA:LISTING);
//   Label           its name in the panel;
//   LimitPerMinute  the code's limit for it per minute; null when the code keeps none for it (usage only, no bar);
//   Shared          true for a bucket every account shares (Hepsiburada's catalogue quota is per server IP);
//   PeakMinuteRequests, AveragePerMinute: the busiest minute of the last hour and the hour's requests over 60 minutes.
// BaseLimit: LimitPerMinute is the limit the code starts from, not necessarily the one in force: the worker learns Trendyol's
// order tier (30/40/50/100 a minute) from its answers in its own memory, which the api cannot read (queue phase 1A, item 6).
// FirmName: whose bucket it is, when every firm's are read (none for a shared one).
public sealed record QuotaUsageView(string PlatformCode, string StoreName, string Bucket, string Label, double? LimitPerMinute, int LastHourRequests, int PeakMinuteRequests, double AveragePerMinute, bool Shared = false, bool BaseLimit = false,
    string? FirmName = null);

// Queue phase 0: how long the orders first stored in the last 24 hours took from the marketplace's order time to the panel,
// per marketplace. Source ALL (every order), WEBHOOK (stored by a webhook delivery's job) or POLLING (stored by a read); the
// split is known only for orders stored by a worker job of this release. For WEBHOOK, NoticeP50/P95 is order time to the
// delivery reaching us (the marketplace's delay) and ProcessingP50/P95 delivery to panel (ours). TargetSeconds and Status
// (OK, WARN within twice the target, BAD) only on WEBHOOK (processing p95 against 5 s) and POLLING (total p95 against 180 s, more
// where a store's package reads its new orders less often than every two minutes).
// Orders 0: no data ("Veri Yok"), every figure null.
public sealed record OrderLatencyView(string PlatformCode, string Source, int Orders, double? P50Seconds, double? P95Seconds,
    double? NoticeP50Seconds = null, double? NoticeP95Seconds = null, double? ProcessingP50Seconds = null, double? ProcessingP95Seconds = null,
    double? TargetSeconds = null, string? Status = null);

public interface IQueueHealthService
{
    // No tenant: every firm's (Admin Paneli).
    Task<IReadOnlyList<LaneMetricView>> LanesAsync(Guid? tenantId, TimeSpan window, CancellationToken cancellationToken);
    Task<IReadOnlyList<QuotaUsageView>> QuotaAsync(Guid? tenantId, CancellationToken cancellationToken);
    Task<IReadOnlyList<OrderLatencyView>> OrderLatencyAsync(Guid? tenantId, CancellationToken cancellationToken);
}

public interface IJobOperationsService
{
    // Platforms (connection PlatformCode values) limits the counts to jobs of those connections; jobs without a connection count only without it.
    // No tenant, here and in MetricsAsync: every firm's jobs (Admin Paneli), whatever their platform.
    Task<IReadOnlyList<JobCountView>> CountAsync(Guid? tenantId, DateTimeOffset? since, IReadOnlyList<string>? platforms, CancellationToken cancellationToken);
    Task<IReadOnlyList<JobTypeMetricView>> MetricsAsync(Guid? tenantId, TimeSpan window, CancellationToken cancellationToken);
    // The failed attempts behind one job type's Failed metric (same window), grouped and one page of them. everyFirm: every firm's, those of
    // another than tenantId without their job and their stored sentence.
    Task<JobTypeFailuresView> FailuresAsync(Guid tenantId, string jobType, TimeSpan window, int page, int pageSize, CancellationToken cancellationToken, bool everyFirm = false);
    Task<IReadOnlyList<JobSummaryView>> ListAsync(Guid tenantId, JobListQuery query, CancellationToken cancellationToken);
    // Cursor-paged list: Items holds at most EffectiveLimit jobs; NextCursor continues after the last one.
    Task<ServiceResult<PageResult<JobSummaryView>>> PageAsync(Guid tenantId, JobListQuery query, CancellationToken cancellationToken);
    Task<ServiceResult<JobDetailView>> GetAsync(Guid tenantId, Guid jobId, CancellationToken cancellationToken);
    Task<ServiceResult<JobDetailView>> RetryAsync(Guid tenantId, Guid jobId, CancellationToken cancellationToken);
    Task<ServiceResult<JobDetailView>> CancelAsync(Guid tenantId, Guid jobId, CancellationToken cancellationToken);
}

public interface IScheduledJobProducer
{
    Task<int> EnqueueDueAsync(CancellationToken cancellationToken);

    // A user starts a data sync flow now instead of waiting for its next scheduled run.
    Task<ServiceResult<Guid>> RunNowAsync(Guid tenantId, Guid connectionId, string resourceType, string correlationId, CancellationToken cancellationToken);
}
