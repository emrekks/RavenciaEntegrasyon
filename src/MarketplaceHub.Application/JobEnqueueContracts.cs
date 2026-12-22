using System.Security.Cryptography;
using System.Text;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Application;

// KUYRUK-8 (15 Nov 2026): one way to build a new job row. A request names what the caller decides (type, payload, keys,
// priority, trigger, attempts, times, lock group); the factory fills what every job shares (payload version and hash,
// the first version). A field left null keeps the entity's default, so a caller that never set it still does not:
// - Priority null is 0; TriggerType null is "system", and ResourceType null means "from the job type": the factory then sets
//   resource type, operation type and (unless "user" or "webhook") trigger type from IntegrationJobMetadataPolicy;
// - MaxAttempts null is JobRetryPolicy.DefaultMaxAttempts; CreatedAt null is the database clock;
// - EffectIdempotencyKey null is the dedup key; LockGroup null is the job type's group.
public sealed record IntegrationJobRequest(
    Guid TenantId,
    Guid? ConnectionId,
    string JobType,
    string PayloadJson,
    string DedupKey,
    string CorrelationId,
    DateTimeOffset AvailableAt)
{
    public Guid? Id { get; init; }
    public string? EffectIdempotencyKey { get; init; }
    public int? Priority { get; init; }
    public string? TriggerType { get; init; }
    public int? MaxAttempts { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public string? LockGroup { get; init; }
    public string? ResourceType { get; init; }
    public string? OperationType { get; init; }
}

// How an enqueue treats a job that already has the same (TenantId, JobType, JobDedupKey). The unique index on those
// three columns is the backstop either way.
public enum JobDedupPolicy
{
    // The caller has already decided that a new job is wanted (its own open-job, prefix, payload or replay check, or a key
    // that is unique by construction: a timestamp, a Guid, a version). The job is added as it is.
    CallerChecked,
    // A row with the same key in any status is the job: nothing is added and its id is returned.
    ReuseAnyWithKey,
    // A row with the same key that still holds it (queued, running, waiting for a retry, or succeeded:
    // PriceInventoryOutboxPolicy.HoldsDedupKey) is the job. A row that failed (blocked, dead, cancelled, manual review)
    // gives up its key ("{key}:retired:{id}") in the caller's save, beside the new job (the panel's price and stock
    // sends, Q-1/K-1). The automatic send retires by its own rule (AutomaticSendMayRetire) and does not use this.
    ReuseHeldElseRetire,
    // A row with the same key still queued, running or waiting for a retry is the job. A finished one, succeeded included, gives
    // up its key ("{key}:retired:{id}") in the caller's save, beside the new job: a read that must follow every send (the
    // approval check, ApprovalCheckQueue) is never answered by the one an earlier send had.
    ReuseOpenElseRetire
}

public static class IntegrationJobFactory
{
    public static IntegrationJob New(IntegrationJobRequest request)
    {
        var job = new IntegrationJob
        {
            Id = request.Id ?? Guid.CreateVersion7(),
            TenantId = request.TenantId,
            ConnectionId = request.ConnectionId,
            JobType = request.JobType,
            PayloadJson = request.PayloadJson,
            PayloadVersion = 1,
            PayloadHash = PayloadHash(request.PayloadJson),
            JobDedupKey = request.DedupKey,
            EffectIdempotencyKey = request.EffectIdempotencyKey ?? request.DedupKey,
            AvailableAt = request.AvailableAt,
            CorrelationId = request.CorrelationId,
            LockGroup = request.LockGroup,
            Version = 1
        };
        if (request.Priority is { } priority) job.Priority = priority;
        if (request.TriggerType is { } trigger) job.TriggerType = trigger;
        if (request.MaxAttempts is { } maxAttempts) job.MaxAttempts = maxAttempts;
        if (request.CreatedAt is { } createdAt) job.CreatedAt = createdAt;
        if (request.ResourceType is { } resourceType) job.ResourceType = resourceType;
        if (request.OperationType is { } operationType) job.OperationType = operationType;
        // A request that names no resource type gets the three fields from its job type (this was AppDbContext's SaveChanges hook
        // IntegrationJobMetadata; the context now throws for a job added without them). A request that names one keeps its own.
        if (request.ResourceType is null) IntegrationJobMetadataPolicy.Stamp(job);
        return job;
    }

    // The SHA-256 of the payload's UTF-8 bytes in upper-case hex, as every writer has stored it.
    public static string PayloadHash(string payloadJson) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payloadJson)));
}
