namespace MarketplaceHub.Domain;

// A piece of work the owner started that runs in the background and ends with one notice (owner, 17 Dec 2026: "arka planda
// yapsın, yarıda kesilme olmaz; bildirimlere sadece başladı ve bitti verilsin"). The bell's Çalışanlar tab lists the running
// ones. Kind says what it is (BackgroundRunKinds); a bulk return decision is the first. Operational data: a reset removes it.
public sealed class BackgroundRun : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ActorUserId { get; set; }
    public required string Kind { get; set; }
    public required string Title { get; set; }
    // RUNNING until its last item closes, then COMPLETED (BackgroundRunStatuses).
    public required string Status { get; set; }
    public int Total { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    // The finished run's counts and item outcomes, as its notice told them.
    public string? ResultJson { get; set; }
    public long Version { get; set; } = 1;
}

// One subject of a run (a return claim) and the job that works on it. CommandJson is what the owner approved (the same body
// the instant decision takes); SnapshotJson what the claim looked like then, so the job sends nothing once it changed.
// Attempt counts the sends whose request provably never left (a quota wait, the panel's own circuit): each has its own key.
public sealed class BackgroundRunItem : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid RunId { get; set; }
    public required string SubjectType { get; set; }
    public Guid SubjectId { get; set; }
    public required string Label { get; set; }
    public string? PlatformCode { get; set; }
    public required string CommandJson { get; set; }
    public required string SnapshotJson { get; set; }
    public int Attempt { get; set; }
    // No foreign key: the job retention removes old jobs on its own schedule.
    public Guid? JobId { get; set; }
    // QUEUED, RUNNING, SUCCEEDED, FAILED or UNKNOWN (BackgroundRunItemStatuses).
    public required string Status { get; set; }
    public string? ErrorCode { get; set; }
    public string? Message { get; set; }
    public decimal? StockAdded { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    // When the sweep last read an UNKNOWN item's decisions again; the next read waits longer the older the item is (BackgroundRunSweep).
    public DateTimeOffset? CheckedAt { get; set; }
    public long Version { get; set; } = 1;
}
