namespace MarketplaceHub.Domain;

// One phone (an app installation) that receives push notifications, registered by the panel session open in the app. The token
// names the phone, so (DeviceToken, Environment) is unique: another user or tenant registering the same phone replaces the row
// (PushDeviceStore), and the previous owner's waiting deliveries go with it. The device lives apart from the session: signing
// out on the phone, a password change and a disabled membership remove it, an expired session does not. DeviceToken is a secret
// column: never logged, never returned, hidden from the read-only database role.
public sealed class PushDevice
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid UserId { get; set; }
    // Lowercase hex.
    public required string DeviceToken { get; set; }
    // PushEnvironments: a token of one APNs environment is unknown to the other.
    public required string Environment { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public string? LastErrorCode { get; set; }
    public DateTimeOffset? LastErrorAt { get; set; }
}

public static class PushEnvironments
{
    public const string Production = "PRODUCTION";
    public const string Sandbox = "SANDBOX";
    public static readonly IReadOnlyList<string> All = [Production, Sandbox];
}

// A user's own switch of one push kind (PushKinds) in one tenant. No row: the kind's default.
public sealed class PushKindPreference
{
    public Guid TenantId { get; set; }
    public Guid UserId { get; set; }
    public required string Kind { get; set; }
    public bool Enabled { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

// A notice the push sender has looked at, sent or not: one row per notice, so a refreshed notice (same id) is never pushed
// again. Goes with its notice.
public sealed class PushClaim
{
    public Guid NotificationId { get; set; }
    public Guid TenantId { get; set; }
    public DateTimeOffset ClaimedAt { get; set; }
}

// One push to one phone. Goes with its notice and with its device.
public sealed class PushDelivery
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid NotificationId { get; set; }
    public Guid DeviceId { get; set; }
    public required string Kind { get; set; }
    public required string Body { get; set; }
    public required string Href { get; set; }
    // PushDeliveryStates.
    public required string State { get; set; }
    public int AttemptCount { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public string? LastErrorCode { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public static class PushDeliveryStates
{
    public const string Pending = "PENDING";
    // Handed to APNs. A row left here by a crash is never sent again: a lost push is better than a double one.
    public const string Sending = "SENDING";
    public const string Sent = "SENT";
    public const string Dropped = "DROPPED";
}

// The tenant's APNs signing key, entered by the owner in the panel (PushApnsStore). ProtectedPrivateKey is the .p8 key encrypted
// with Data Protection and bound to the tenant (BoundSecret); it is never returned, logged or readable by the read-only role.
public sealed class PushApnsCredential
{
    public Guid TenantId { get; set; }
    public required string KeyId { get; set; }
    public required string TeamId { get; set; }
    public required string ProtectedPrivateKey { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
