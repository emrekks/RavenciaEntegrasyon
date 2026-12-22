namespace MarketplaceHub.Application;

/// <summary>A kind of push notification a user switches on or off. ElevatedOnly: offered to the owner and administrators only.</summary>
public sealed record PushKind(string Code, string Label, bool DefaultOn, bool ElevatedOnly);

// Which of the server's notices reach a phone. An allow-list of server key prefixes (PanelNotificationPolicy.ServerKeyPrefixes): a key
// that is not named here, a browser's own notification included, is never pushed.
public static class PushKinds
{
    public const string NewOrders = "NEW_ORDERS";
    public const string CancelledOrders = "CANCELLED_ORDERS";
    public const string JobErrors = "JOB_ERRORS";
    public const string InvoiceErrors = "INVOICE_ERRORS";
    public const string OrderQuarantine = "ORDER_QUARANTINE";

    public static IReadOnlyList<PushKind> All { get; } =
    [
        new(NewOrders, "Yeni Siparişler", DefaultOn: true, ElevatedOnly: false),
        new(CancelledOrders, "İptal Edilen Siparişler", DefaultOn: true, ElevatedOnly: false),
        new(JobErrors, "İşlem Hataları", DefaultOn: true, ElevatedOnly: false),
        new(InvoiceErrors, "Fatura Hataları", DefaultOn: true, ElevatedOnly: false),
        // The bell shows the quarantine notices to the owner and administrators only (PanelNotificationService).
        new(OrderQuarantine, "Okunamayan Siparişler", DefaultOn: false, ElevatedOnly: true),
    ];

    /// <summary>The kind of a server key, or null when it is never pushed.</summary>
    public static string? Of(string clientKey)
    {
        bool Starts(string prefix) => clientKey.StartsWith(prefix, StringComparison.Ordinal);
        if (Starts(NewOrderNoticePolicy.KeyPrefix)) return NewOrders;
        if (Starts(CancelledOrderNoticePolicy.KeyPrefix)) return CancelledOrders;
        if (Starts(InvoiceProblemNoticePolicy.KeyPrefix) || JobFailureAlertPolicy.IsInvoiceKey(clientKey)) return InvoiceErrors;
        if (Starts(JobFailureAlertPolicy.KeyPrefix)) return JobErrors;
        return Starts(OrderQuarantinePolicy.KeyPrefix) ? OrderQuarantine : null;
    }

    /// <summary>JOB_ERRORS and INVOICE_ERRORS need ERROR; the others take any severity.</summary>
    public static bool Qualifies(string kind, string severity) => kind switch
    {
        JobErrors or InvoiceErrors => severity == PanelNotificationSeverities.Error,
        NewOrders or CancelledOrders or OrderQuarantine => true,
        _ => false
    };
}

public static class PushDeviceTokens
{
    /// <summary>The token as it is stored (lowercase hex), or null when it is not 64 to 200 hex characters.</summary>
    public static string? Normalize(string? token) =>
        token is { Length: >= 64 and <= 200 } && token.All(char.IsAsciiHexDigit) ? token.ToLowerInvariant() : null;
}

/// <summary>Configured: the tenant's APNs credentials are stored. ApnsKeyId: their Key ID, for the owner only (null for everyone else).</summary>
public sealed record PushSettingsView(bool Configured, int DeviceCount, IReadOnlyList<PushKindView> Kinds, string? ApnsKeyId);
public sealed record PushKindView(string Kind, string Label, bool Enabled);
// The number on the app's icon: the notices the person has neither read nor removed from the bell.
public sealed record PushBadgeView(int Count);
public sealed record PushKindsRequest(IReadOnlyDictionary<string, bool> Kinds);
public sealed record PushDeviceRequest(string Token, string Environment)
{
    // Never the secret: a request can end up in a log line.
    public override string ToString() => $"PushDeviceRequest {{ Environment = {Environment} }}";
}
/// <summary>PrivateKey: the text of Apple's .p8 file (a PKCS#8 P-256 key in PEM).</summary>
public sealed record PushApnsRequest(string KeyId, string TeamId, string PrivateKey)
{
    // Never the secret: a request can end up in a log line.
    public override string ToString() => $"PushApnsRequest {{ KeyId = {KeyId} }}";
}
/// <summary>DeviceToken: the phone that signs out; its push registration goes with the session.</summary>
public sealed record LogoutRequest(string? DeviceToken)
{
    // Never the secret: a request can end up in a log line.
    public override string ToString() => $"LogoutRequest {{ HasDeviceToken = {DeviceToken is not null} }}";
}
