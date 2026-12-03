namespace MarketplaceHub.Domain;

// Sipariş karantinası (owner, 3 Dec 2026): one row per marketplace order the panel could not take in (its mapper or its
// integrity check refused it) while the order is not stored. It holds the order's marketplace id only, never a customer's
// name, address or phone, and the refusal's code (its Turkish text comes from OrderQuarantinePolicy). The row stays when the
// order lands, as RESOLVED; a later refusal of the same order opens it again.
public sealed class OrderQuarantineEntry
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public required string PlatformCode { get; set; }
    public required string ExternalOrderId { get; set; }
    public required string ReasonCode { get; set; }
    // OrderQuarantinePolicy.Statuses: WAITING, REREAD_REQUESTED, EXHAUSTED, RESOLVED.
    public required string Status { get; set; }
    // Reads of the order by its number that still found it refused (automatic re-reads and the owner's "Yeniden Oku").
    public int AttemptCount { get; set; }
    public DateTimeOffset FirstSeenAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public DateTimeOffset? LastAttemptAt { get; set; }
    public DateTimeOffset? RereadRequestedAt { get; set; }
    // The owner's "Görüldü": the open row no longer counts as a problem until it is opened again.
    public DateTimeOffset? SeenAt { get; set; }
    public Guid? SeenByUserId { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
}
