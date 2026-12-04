namespace MarketplaceHub.Domain;

// İade karantinası (scan 4 Dec 2026, B8; the order quarantine's counterpart): one row per marketplace return claim the
// return read could not take in (its mapper or the claim's storing refused it). The read goes on with the other claims and
// its cursor moves; the claim is read again with the next read and its row resolves once a read takes it. Like the order
// quarantine it holds the claim's marketplace id and the refusal's code only, never the raw claim (a customer's name,
// address or note may be in it). The row stays as RESOLVED; a later refusal of the same claim opens it again.
public sealed class ReturnQuarantineEntry
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public required string PlatformCode { get; set; }
    public required string ExternalClaimId { get; set; }
    public required string ReasonCode { get; set; }
    // ReturnQuarantinePolicy.Statuses: WAITING, RESOLVED.
    public required string Status { get; set; }
    // Reads that found the claim unreadable since the row was (re)opened.
    public int AttemptCount { get; set; }
    public DateTimeOffset FirstSeenAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    // The owner's "Görüldü": the open row no longer counts as a problem until it is opened again.
    public DateTimeOffset? SeenAt { get; set; }
    public Guid? SeenByUserId { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
}
