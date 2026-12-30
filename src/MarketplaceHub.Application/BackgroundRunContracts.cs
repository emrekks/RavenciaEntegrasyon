namespace MarketplaceHub.Application;

// Background runs (BackgroundRun): work the owner started that goes on in the background, told by two notices only, the
// start (the browser, when the request is accepted) and the end (the server, "background-run:{id}"). The bell's Çalışanlar
// tab lists the running ones. The bulk return decision is the first kind (owner, 17 Dec 2026); the invoices the owner confirms
// are the others (InvoiceRunPolicy).
public static class BackgroundRunKinds
{
    public const string ReturnBulkApprove = "RETURN_BULK_APPROVE";
    public const string ReturnBulkReject = "RETURN_BULK_REJECT";
}

public static class BackgroundRunStatuses
{
    public const string Running = "RUNNING";
    public const string Completed = "COMPLETED";
}

public static class BackgroundRunItemStatuses
{
    public const string Queued = "QUEUED";
    public const string Running = "RUNNING";
    public const string Succeeded = "SUCCEEDED";
    public const string Failed = "FAILED";
    // Sent, but whether the marketplace applied it is not known yet (its effect check goes on and may still settle it).
    public const string Unknown = "UNKNOWN";
    public static readonly IReadOnlyList<string> Open = [Queued, Running];
    public static bool IsOpen(string status) => status is Queued or Running;
    // M2 (migration review): the one SQL text of "open" for the unique open-subject index and the endpoint's
    // ON CONFLICT … WHERE; PostgreSQL matches the two by text, so they cannot drift (42P10).
    public const string OpenSqlFilter = "\"Status\" IN ('" + Queued + "','" + Running + "')";
    public const string OpenSubjectIndex = "ux_background_run_items_open_subject";
}

public static class BackgroundRunPolicy
{
    // The end notice of a run (PanelNotificationPolicy.ServerKeyPrefixes): written by the server only, shared with the tenant.
    public const string NoticeKeyPrefix = "background-run:";
    public static string NoticeKey(Guid runId) => $"{NoticeKeyPrefix}{runId:N}";
    // The bell keeps the newest of them, like the other server notices.
    public const int NoticeListLimit = 20;
    // Finished runs are removed after this; a running one never.
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);
    // Orders named in the end notice before "ve N iade daha" (the message holds 2000 characters).
    public const int NoticeNamedItems = 50;
}

// Label and Step: the order number and the step code (InvoiceRunPolicy.StepCode) of a run of one invoice, null otherwise.
public sealed record BackgroundRunView(Guid Id, string Kind, string Title, string Status, int Total, int Succeeded, int Failed, int Unknown, int Running, int Queued,
    DateTimeOffset StartedAt, IReadOnlyList<string> PlatformCodes, DateTimeOffset? CompletedAt, string? Label = null, string? Step = null);

// SubjectId, Label and Status are the run's own; Invoice says where the invoice of an invoice run stands now, and JobId is then the job that
// tells it (İşlem Takibi), null once the retention removed it.
public sealed record BackgroundRunItemView(Guid Id, Guid SubjectId, string Label, string? PlatformCode, string Status, string? Message, Guid? JobId, DateTimeOffset? CompletedAt,
    BackgroundRunInvoiceView? Invoice = null);

public sealed record BackgroundRunDetailView(BackgroundRunView Run, IReadOnlyList<BackgroundRunItemView> Items);

public interface IBackgroundRunService
{
    // The tenant's running runs, newest first. A run leaves the list as it ends (owner, 20 Dec 2026: "sonuçlar bildirim
    // kutusunda olsun, buradan kalksın"): its result is its end notice in the bell.
    Task<IReadOnlyList<BackgroundRunView>> ActiveAsync(Guid tenantId, CancellationToken cancellationToken);
    // The subjects (return claims) of the tenant's open run items: the lists mark them "Sırada".
    Task<IReadOnlyList<Guid>> OpenSubjectsAsync(Guid tenantId, CancellationToken cancellationToken);
    Task<BackgroundRunDetailView?> DetailAsync(Guid tenantId, Guid runId, CancellationToken cancellationToken);
    // The marketplace sends a person started that have not ended (RunningSendPolicy), newest first, with the open send jobs
    // among startedJobIds (the jobs a browser was answered with) whoever queued them.
    Task<IReadOnlyList<RunningSendView>> RunningSendsAsync(Guid tenantId, IReadOnlyList<Guid> startedJobIds, CancellationToken cancellationToken);
}

// POST /returns/bulk-actions: one decision per return, the same body the instant decision (POST /returns/{id}/actions) takes,
// with the version the owner saw. Label is the order number the notices name.
public sealed record ReturnBulkActionCommand(string Action, IReadOnlyList<ReturnBulkActionItem> Items);
public sealed record ReturnBulkActionItem(Guid ClaimId, long ExpectedVersion, string Label, ReturnDecisionCommand Command);
public sealed record ReturnBulkQueued(Guid ClaimId, Guid ItemId, Guid JobId);
public sealed record ReturnBulkRefused(Guid ClaimId, string Label, string Code, string Message);
public sealed record ReturnBulkActionResult(Guid? RunId, IReadOnlyList<ReturnBulkQueued> Queued, IReadOnlyList<ReturnBulkRefused> Refused);

public interface IReturnBulkActionService
{
    Task<ServiceResult<ReturnBulkActionResult>> StartAsync(Guid tenantId, Guid userId, ReturnBulkActionCommand command, string correlationId, CancellationToken cancellationToken);
}

public static class ReturnBulkActionPolicy
{
    public const int MaximumItems = 50;
    public const string SubjectType = "RETURN_CLAIM";
    // The decision key of an item's attempt; every attempt of an item starts with ItemKeyPrefix.
    public static string ItemKeyPrefix(Guid itemId) => $"return-bulk:{itemId:N}:";
    public static string DecisionKey(Guid itemId, int attempt) => $"{ItemKeyPrefix(itemId)}a{attempt}";
    public static string JobDedupKey(Guid itemId) => $"return-bulk:{itemId:N}";
    // An attempt whose request provably never left is sent again under a new key, at most this many attempts in all.
    public const int MaximumAttempts = 5;
    // A decision whose outcome is still being checked is waited for this long; the item is then told as unknown.
    public static readonly TimeSpan VerifyingFor = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan VerifyingRecheck = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan NotSentRetryDelay = TimeSpan.FromSeconds(60);
    public const string ChangedSinceReviewCode = "RETURN_CHANGED_SINCE_REVIEW";
    public const string ChangedSinceReviewMessage = "İade onaydan sonra değişti; yeniden inceleyin.";
    public const string ReadbackConflictCode = "RETURN_ACTION_READBACK_CONFLICT";
    public const string UnresolvedCode = "EXTERNAL_EFFECT_UNRESOLVED";

    // Z2 (review of 17 Dec 2026): the only refusals sent again are the ones whose request provably never left the panel: the
    // panel's own circuit ({PREFIX}_LOCAL_CIRCUIT_OPEN), a local quota wait that ran out (LOCAL_QUOTA_WAIT, {PREFIX}_LOCAL_QUOTA_WAIT,
    // LOCAL_QUOTA_BUSY) and a marketplace's 429 ({PREFIX}_RATE_LIMITED, REMOTE_RATE_LIMITED). Never an effect check's verdict
    // (EXTERNAL_EFFECT_NOT_APPLIED is inferred from a read, EXTERNAL_EFFECT_UNRESOLVED is not known) and never a lasting refusal.
    public static bool IsProvablyNotSent(string? code) => code is not null
        && (LocalCircuitOpen.IsCode(code) || code is "LOCAL_QUOTA_WAIT" or "LOCAL_QUOTA_BUSY"
            || code.EndsWith("_LOCAL_QUOTA_WAIT", StringComparison.Ordinal) || ApiHealthSignalPolicy.IsRateLimited(code));

    // Z1: an item's state is read from the decision rows of all its attempt keys, never from an answer: a send may answer OK
    // while its decision waits for review, or answer 409 after the marketplace accepted it.
    public static ReturnBulkVerdict Decide(IReadOnlyList<ReturnBulkAttemptDecision> decisions, int currentAttempt, bool claimCancelled, DateTimeOffset now)
    {
        if (decisions.Any(decision => decision.Status is "SUCCEEDED" or "SUBMITTED")) return new(ReturnBulkStep.Succeeded);
        var open = decisions.Where(decision => decision.Status is "PENDING" or "MANUAL_REVIEW" or "RETRY_SCHEDULED").MaxBy(decision => decision.CreatedAt);
        if (open is not null)
        {
            if (open.ErrorCode == ReadbackConflictCode && claimCancelled)
                return new(ReturnBulkStep.Unknown, open.ErrorCode, "Karar pazaryerine gönderildi; pazaryerinde talep iptal görünüyor.");
            return now - open.CreatedAt >= VerifyingFor
                ? new(ReturnBulkStep.Unknown, open.ErrorCode ?? "RETURN_DECISION_IN_PROGRESS", "Karar pazaryerine gönderildi; sonucu doğrulanıyor.")
                : new(ReturnBulkStep.Verifying, open.ErrorCode);
        }
        if (decisions.FirstOrDefault(decision => decision.Status == "FAILED" && decision.ErrorCode == UnresolvedCode) is { } unresolved)
            return new(ReturnBulkStep.Unknown, unresolved.ErrorCode, "Karar pazaryerine gönderildi; sonucu kesinleşmedi. Pazaryeri panelinden kontrol edin.");
        var current = decisions.FirstOrDefault(decision => decision.Attempt == currentAttempt);
        if (current is null) return new(ReturnBulkStep.Send);
        if (IsProvablyNotSent(current.ErrorCode))
            return currentAttempt + 1 < MaximumAttempts
                ? new(ReturnBulkStep.RetryNewKey, current.ErrorCode)
                : new(ReturnBulkStep.Failed, current.ErrorCode, "Pazaryeri istek kotası dolu olduğu için karar gönderilemedi; iade için kararı daha sonra yeniden verin.");
        return new(ReturnBulkStep.Failed, current.ErrorCode, FailedMessage(current.ErrorCode));
    }

    public static string FailedMessage(string? code) => code switch
    {
        "EXTERNAL_EFFECT_NOT_APPLIED" => "Karar pazaryerine ulaşmamış görünüyor; iade için kararı yeniden verebilirsiniz.",
        "EXTERNAL_WRITES_DISABLED" or "EXTERNAL_WRITE_POLICY_DISABLED" => "Bu mağazada dış yazma kapalı; karar gönderilmedi.",
        _ => "Pazaryeri kararı kabul etmedi."
    };
}

public enum ReturnBulkStep { Send, RetryNewKey, Verifying, Succeeded, Failed, Unknown }

public sealed record ReturnBulkAttemptDecision(int Attempt, string Status, string? ErrorCode, DateTimeOffset CreatedAt);

public sealed record ReturnBulkVerdict(ReturnBulkStep Step, string? Code = null, string? Message = null);
