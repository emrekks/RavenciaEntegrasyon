namespace MarketplaceHub.Domain;

public enum JobStatus { Pending, Leased, RetryScheduled, Blocked, ManualReview, Succeeded, Dead, Cancelled }
public enum IssueStatus { Open, Acknowledged, Resolved }

public sealed class IntegrationJob : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid? ConnectionId { get; set; }
    public required string JobType { get; set; }
    public string ResourceType { get; set; } = "jobs";
    public string OperationType { get; set; } = "execute";
    public string TriggerType { get; set; } = "system";
    public required string PayloadJson { get; set; }
    public int PayloadVersion { get; set; }
    public required string PayloadHash { get; set; }
    public required string JobDedupKey { get; set; }
    public required string EffectIdempotencyKey { get; set; }
    public int Priority { get; set; }
    public JobStatus Status { get; set; } = JobStatus.Pending;
    public DateTimeOffset AvailableAt { get; set; }
    public string? LeaseTokenHash { get; set; }
    public DateTimeOffset? LeaseExpiresAt { get; set; }
    public DateTimeOffset? HeartbeatAt { get; set; }
    public int AttemptCount { get; set; }
    public int MaxAttempts { get; set; } = JobRetryPolicy.DefaultMaxAttempts;
    // Waiting checks (a marketplace still processing an accepted request) that did not use up an attempt: each one
    // raised MaxAttempts by one, so MaxAttempts - WaitingChecks is the job's own attempt budget.
    public int WaitingChecks { get; set; }
    public string? LastErrorCode { get; set; }
    public string? LastErrorSummary { get; set; }
    public required string CorrelationId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    // The last manual retry. The day a deferral keeps its attempt and the window a waiting check is free count from it
    // as from a new job: otherwise the single attempt a retry gives an older job went to the first busy lock or quota
    // wait, and the job died without running.
    public DateTimeOffset? RetriedAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public int ProgressCurrent { get; set; }
    public int? ProgressTotal { get; set; }
    public int? ProgressPercent { get; set; }
    public string? ProgressLabel { get; set; }
    public int ProgressReceived { get; set; }
    public int ProgressProcessed { get; set; }
    public int ProgressSkipped { get; set; }
    public int ProgressFailed { get; set; }
    // Consecutive write conflicts (a version conflict or a duplicate insert) of this job; any other outcome
    // resets it. The first few version conflicts are deferred without an attempt, later ones retry normally.
    public int ConflictCount { get; set; }
    // The connection execution-lock group the job runs under when it differs from its job type's group (a
    // return decision read-back serializes with the return reads). The lease query and the quota backoff use
    // the same group as the lock; null means the job type's group.
    public string? LockGroup { get; set; }
    public long Version { get; set; }
}

public sealed class JobAttempt
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid JobId { get; set; }
    public int AttemptNumber { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    // False for a waiting check too (a retry with a JobWaitingPolicy code: a batch still processing, an approval pending).
    // Every job screen and count reads such an attempt through JobWaitingPolicy as a check, not a failure (PRF-010, audit of
    // 6 Dec 2026): a raw count of Succeeded = false is not a failure count.
    public bool Succeeded { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorSummary { get; set; }
    // Queue phase 0 (27 Nov 2026), measurement only: written with the attempt row, never read by scheduling. Null on rows of
    // earlier releases and wherever the value is not known (never a guess).
    // When the job became runnable for this attempt (the later of its AvailableAt and CreatedAt at the lease). Unlike the
    // job's AvailableAt, which the next retry overwrites, it never changes, so StartedAt - EligibleAt is this attempt's wait.
    public DateTimeOffset? EligibleAt { get; set; }
    // The worker lane whose slot leased the job, and whether that slot was borrowed from another lane (flexible lanes).
    public string? Lane { get; set; }
    public bool? Borrowed { get; set; }
    // How long the job was not due before EligibleAt (since it was queued, or since its previous run ended), in ms.
    public int? NotDueMs { get; set; }
    // The part of the wait (EligibleAt to StartedAt) the worker knows a cause for, in ms, each counted once in this order:
    // its connection's lock group busy, its connection's quota backoff, a quota-aware lease hold, no free slot for its lanes.
    // What is left of the wait has no known cause (a poll's latency, a bulkhead cap, another process's work).
    public int? WaitLockMs { get; set; }
    public int? WaitBackoffMs { get; set; }
    public int? WaitQuotaHoldMs { get; set; }
    public int? WaitSlotMs { get; set; }
    // Inside the run: time spent waiting for marketplace rate-limit tokens and how many requests had to wait.
    public int? QuotaWaitMs { get; set; }
    public int? QuotaWaits { get; set; }
}

// A publication job's answer per variant (product create, update or approval check): which barcode it carried, what the
// marketplace said and why. The job's last run replaces its rows; they go with the job (cascade).
public sealed class JobVariantResult
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid JobId { get; set; }
    public Guid? VariantId { get; set; }
    public required string Barcode { get; set; }
    public string? StockCode { get; set; }
    public required string Status { get; set; }
    public string? Reason { get; set; }
    public DateTimeOffset RecordedAt { get; set; }
}

// What a read job pulled, one row per job: the outcome counts of every record it read (they always add up to Received)
// and up to JobReadRecorder.Cap(kind) of the records themselves as JSON (reference, order number, status, outcome,
// reason; never a customer's name or address): 100, a product read every product up to 20 000 (from 19 Nov 2026).
// Omitted counts the records beyond that cap.
public sealed class JobReadSummary
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid JobId { get; set; }
    public required string Kind { get; set; }
    public int Received { get; set; }
    public int Inserted { get; set; }
    public int Updated { get; set; }
    public int Unchanged { get; set; }
    public int Skipped { get; set; }
    public int Failed { get; set; }
    public int Omitted { get; set; }
    public required string RecordsJson { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class InboxMessage
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public required string Source { get; set; }
    public required string ExternalMessageId { get; set; }
    public required string PayloadHash { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
    public DateTimeOffset? ProcessedAt { get; set; }
    // Queue phase 0: when the marketplace says the event happened, where its delivery carries it (Trendyol: the packages'
    // lastModifiedDate; Shopify: X-Shopify-Triggered-At). Null where it does not (Hepsiburada) or cannot be read.
    public DateTimeOffset? EventAt { get; set; }
}

public sealed class ExternalEffectRecord
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public required string EffectType { get; set; }
    public required string IdempotencyKey { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    // KUYRUK-2: when the marketplace answered the request (it was sent by then). Null while the request has not gone out
    // (a quota wait) or when it was cut off; the sweep then measures the record's age from CreatedAt as before.
    public DateTimeOffset? SentAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    // What the effect changes, so an unclear outcome can be checked by reading the marketplace:
    // the connection, the local package, order or claim, the action and the value it should leave.
    public Guid? ConnectionId { get; set; }
    public Guid? TargetId { get; set; }
    public string? Action { get; set; }
    // A return decision, and a Hepsiburada package once it is made, keep a digest of the request here ("asked:…", RequestKeyMatches).
    public string? ExpectedValue { get; set; }
    // APPLIED, or UNRESOLVED when the marketplace could not confirm it in time; null while open.
    public string? Outcome { get; set; }
    // Verification bookkeeping: how many reads left the outcome unclear, the verification time actually spent
    // (a gap while the worker was stopped does not count) and when the last read ran.
    public int UnclearChecks { get; set; }
    public int VerificationSeconds { get; set; }
    public DateTimeOffset? LastCheckedAt { get; set; }
}

// Superseded on 1 Dec 2026 by IntegrationJobAcknowledgement (the owner marks jobs in İşlem Takibi, not dashboard flows):
// the table stays, unread and unwritten, until a later release drops it; the migration that added the per-job marks
// carried its rows over.
public sealed class IntegrationFailureAcknowledgement
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public required string Flow { get; set; }
    public DateTimeOffset AcknowledgedUpTo { get; set; }
    public Guid AcknowledgedByUserId { get; set; }
    public string? AcknowledgedByName { get; set; }
    public DateTimeOffset AcknowledgedAt { get; set; }
}

// İşlem Takibi › "Görüldü Olarak İşaretle" (owner, 1 Dec 2026): the owner's statement that he has seen one failed job
// (dead, blocked or awaiting review). The job itself is never changed and stays listed; Genel Bakış's Entegrasyon Durumu
// counts only the failures nobody marked. One row per job; it goes with its job.
public sealed class IntegrationJobAcknowledgement
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid JobId { get; set; }
    public Guid AcknowledgedByUserId { get; set; }
    public string? AcknowledgedByName { get; set; }
    public DateTimeOffset AcknowledgedAt { get; set; }
}

public sealed class AuditLog
{
    public long Id { get; set; }
    public Guid? TenantId { get; set; }
    public Guid? ActorUserId { get; set; }
    public required string Action { get; set; }
    public required string TargetType { get; set; }
    public string? TargetId { get; set; }
    public required string Reason { get; set; }
    public required string CorrelationId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class OperationalIssue
{
    public Guid Id { get; set; }
    public Guid? TenantId { get; set; }
    public required string DedupeKey { get; set; }
    public required string Code { get; set; }
    public required string Summary { get; set; }
    public IssueStatus Status { get; set; }
    public DateTimeOffset FirstSeenAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public int OccurrenceCount { get; set; }
    // When the issue was last resolved; retention deletes a resolved issue only some time after this.
    public DateTimeOffset? ResolvedAt { get; set; }
    // Sorun yaşam döngüsü (plan 2 Dec 2026, stage 3): the issue as the one problem record. All null on the rows written
    // before; the older writers leave them null (no backfill). Kind names the problem type (OperationalIssueKinds), with
    // the connection and the subject (a job type, a variant, a sync resource) it is about.
    public Guid? ConnectionId { get; set; }
    public string? Kind { get; set; }
    public string? Subject { get; set; }
    // How it was closed last: AUTO (the condition cleared), USER (the owner closed it) or STALE (not seen for a month).
    public string? ResolutionKind { get; set; }
    // "Görüldü": the owner has seen it. It never closes the issue, only takes it off the counters; a reopen clears it.
    public DateTimeOffset? AcknowledgedAt { get; set; }
    public Guid? AcknowledgedByUserId { get; set; }
    public string? AcknowledgedByName { get; set; }
    // The state the mark was made for: a missing listing's link HealthChangedAt at that moment. The mark holds while the link
    // has not changed since (the Infrastructure SeenMarks.ListingMarkHolds); null on a job or sync kind.
    public DateTimeOffset? AcknowledgedStateAt { get; set; }
    // A failing read's mark (owner, 4 Dec 2026): the error class it was made for (OperationalProblemText.ErrorClass of the
    // read's last error). With AcknowledgedStateAt as the mark's time, the mark holds while the same class keeps failing,
    // for a day; another class undoes it at once. Null on every other kind.
    public string? AcknowledgedStateCode { get; set; }
    // When a resolved issue opened again (a regression).
    public DateTimeOffset? ReopenedAt { get; set; }
    // The newest failed job the issue counts (job kinds only).
    public Guid? LastJobId { get; set; }
    // Stage 5 (plan 2 Dec 2026): how many times the issue opened (1 at its first open, one more at every reopen) and the
    // open the bell already announced (OperationalIssueAlerts). The bell rings once per issue and open: while
    // NotifiedOpenCount < OpenCount. Rows written before stage 5 start at 1 / 1 (announced by the old job alerts).
    public int OpenCount { get; set; } = 1;
    public int NotifiedOpenCount { get; set; }
}

// The problem types an issue record may carry (OperationalIssue.Kind) and how each closes. Null is an older issue whose
// writer predates the kinds.
public static class OperationalIssueKinds
{
    // A dead or blocked job still open by OpenJobFailures, per connection and job type: closes when the rule no longer
    // lists any (a later success covered it, it was cancelled or retried).
    public const string JobFailed = "JOB_FAILED";
    // A job awaiting review (MANUAL_REVIEW), per connection and job type: never closes by itself (OpenJobFailures), so the
    // owner may close it ("Çözüldü İşaretle").
    public const string JobPartial = "JOB_PARTIAL";
    // A variant link the marketplace no longer holds or refused (NOT_FOUND / REJECTED): closes when the link is healthy
    // again (a listing read or the nightly lookup saw the code) or the owner removed the link.
    public const string ListingMissing = "LISTING_MISSING";
    // A sync cursor failing three times in a row (the bell's "Senkronizasyon Art Arda Başarısız"): closes on success.
    public const string SyncFailing = "SYNC_FAILING";
    // An active connection whose new-order read has not completed within its threshold (OrderReadStallPolicy, audit OPS-010):
    // nothing fails, nothing runs. Closes on the next completed read.
    public const string ReadStalled = "READ_STALLED";

    // A connection's stock and price check that stands still (ReconcileStallPolicy): a run paused by itself or ended after
    // waiting for the owner, or no completed check within its schedule's threshold. Closes on the next completed check.
    public const string ReconcileStalled = "RECONCILE_STALLED";

    // A connection's hourly stock and price check that found more differences than its cap and sent nothing (ReconcileCaps):
    // closes on the first hourly cycle under the cap.
    public const string ReconcileCapped = "RECONCILE_CAPPED";

    // An offer the automatic price/stock send cannot take (the price-inventory offer issues, "stock-projection-offer-invalid:"
    // keys, written by their own writer): the issue sync only names the kind on the record; it closes by its own evidence or
    // the owner's "Sorun Yok" (which keeps its meaning: a marked offer rings and counts again only once its values change).
    public const string OfferUnsendable = "OFFER_UNSENDABLE";

    // The orders of a connection whose marketplace invoice state the order invoice check keeps failing to read (one record per
    // connection over the per-order read issues, which carry no kind; scan 4 Dec 2026). Written by the check alone, with its
    // kind, connection and subject from the start; it closes by itself once no order the check still reads is unreadable.
    // A read failure, not an invoice review: it counts.
    public const string InvoiceReadFailing = "INVOICE_READ_FAILING";

    // A connection whose last nightly SHADOW or DIFF run left lines not closed or not proven ("Stok ve Fiyat Kontrolü
    // (Gecelik)", plan of 2 Dec 2026, §6.3): one record per connection, written by the run at its end with its kind, connection
    // and subject (the run); its count is the lines (OccurrenceCount). It closes by itself on the next night that leaves none;
    // a night that cannot prove (its read fell back) leaves it as it is. Counts and rings (OperationalIssueAlerts).
    public const string ReconcileOpenDiff = "RECONCILE_OPEN_DIFF";

    // A Hepsiburada exchange whose delivered invoice link could not be sent again (ExchangeInvoiceResendPolicy; owner, 25 Dec 2026):
    // refused or without an answer, or the package not known for certain. The delivery switch off is the owner's setting: its note
    // carries no kind. One record per claim, with the claim's connection and the order number as subject. It counts, and rings through
    // the invoice notices (ExchangeInvoiceResendNotices), not through OperationalIssueAlerts. It closes when the link is sent again,
    // queued to be or no longer due, never for its age.
    public const string InvoiceResendFailed = "INVOICE_RESEND_FAILED";

    // A model whose stock could not give an order (owner, 25 Dec 2026): one record per model over the order lines' own notices
    // (STOCK_ORDER_CONSUMPTION_BLOCKED), of no connection, its subject the model code. Counts and rings; closes once none of the
    // model's notices is open: the owner set a stock of the model, or the order was cancelled or is gone.
    public const string StockShortfall = "STOCK_SHORTFALL";
    // A line's own notice a STOCK_SHORTFALL record stands for: neither listed nor counted beside it.
    public const string StockShortfallLine = "STOCK_SHORTFALL_LINE";

    // A sale whose code no panel variant answers (26 Dec 2026): its line takes nothing from the stock. One record per code of a
    // connection, its subject the code, written and closed by the order reads' rematch pass (UnmatchedOrderLineNotices): it closes
    // once the code matches or no line has it, never for its age. Counts and rings.
    public const string OrderLineUnmatched = "ORDER_LINE_UNMATCHED";

    // The kinds whose open/closed state the issue sync derives from live state; the stale pass leaves them alone.
    public static readonly string[] StateDerived = [JobFailed, JobPartial, ListingMissing, SyncFailing, ReadStalled, ReconcileStalled, ReconcileCapped, StockShortfall];

    public const string ResolvedAuto = "AUTO";
    public const string ResolvedUser = "USER";
    public const string ResolvedStale = "STALE";
}

public sealed class FileAsset
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public required string Classification { get; set; }
    public required string RelativePath { get; set; }
    public string? OriginalNameSafe { get; set; }
    public required string MimeType { get; set; }
    public long SizeBytes { get; set; }
    public required string Sha256 { get; set; }
    public required string Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }
}

// Our own copy of a linked picture's original (PRODUCT_MEDIA_URL), kept because the only other copy is on the marketplace's
// CDN (ProductMediaArchiveService). Version 1 is the asset's record: its Status says whether the original is archived, still
// failing, gone at the source before it could be archived, or damaged on our disk. A later version holds different bytes
// the source served afterwards; version 1 is never overwritten with them. No foreign key to file_assets (an archive must
// never keep a picture row alive); rows of an asset row that is gone are removed with their files by the verification.
public sealed class FileAssetArchive
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    // The ops.file_assets row (Id) this is a copy of. Deliberately not named *AssetId: that suffix marks a reference that keeps
    // a file alive (PanelFactoryResetService.FileReferences, FileAssetReferences), and an archive copy must not.
    public Guid AssetRef { get; set; }
    public int Version { get; set; }
    public required string Status { get; set; }
    // The address the bytes were read from (the asset's RelativePath at that time).
    public required string SourceUrl { get; set; }
    public string? ArchivePath { get; set; }
    public long? SizeBytes { get; set; }
    public string? Sha256 { get; set; }
    public string? MimeType { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    // Whether the bytes were checked to be the source's original (the ETag is the MD5 of the object): true checked, false
    // kept although only edge copies came (NOT_VERIFIED_ORIGINAL, replaced once the original arrives), null for a host where
    // it cannot be checked. While a record is FAILED with EDGE_VARIANT, Width and Height hold the largest picture seen.
    public bool? OriginalVerified { get; set; }
    public DateTimeOffset? FetchedAt { get; set; }
    public string? SourceETag { get; set; }
    public DateTimeOffset? SourceLastModified { get; set; }
    public string? FailureReason { get; set; }
    public int AttemptCount { get; set; }
    public DateTimeOffset? LastAttemptAt { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
    // The archive file was last read back and matched its size and hash.
    public DateTimeOffset? LastVerifiedAt { get; set; }
    // The source was last asked whether it still serves these bytes.
    public DateTimeOffset? LastSourceCheckAt { get; set; }
    // Since when the source answers "not found" for an archived original (our copy is then the only one); null while it serves.
    public DateTimeOffset? SourceGoneAt { get; set; }
    // When the source was first seen serving different bytes (stored as a later version).
    public DateTimeOffset? SourceChangedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public static class FileAssetArchiveStatus
{
    public const string Archived = "ARCHIVED";
    public const string Failed = "FAILED";
    public const string SourceGone = "SOURCE_GONE";
    public const string Damaged = "DAMAGED";
}

public sealed class ApiIdempotencyRecord
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public required string RouteTemplate { get; set; }
    public required string IdempotencyKey { get; set; }
    public required string RequestHash { get; set; }
    public required string State { get; set; }
    public int? ResponseStatus { get; set; }
    public string? ResponseBody { get; set; }
    // A replay answers with the same Content-Type, ETag and Location as the first response, so the
    // client keeps the version it needs for its next If-Match and the address of what was created.
    public string? ResponseContentType { get; set; }
    public string? ResponseETag { get; set; }
    public string? ResponseLocation { get; set; }
    public Guid? ResourceId { get; set; }
    public Guid? JobId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}
