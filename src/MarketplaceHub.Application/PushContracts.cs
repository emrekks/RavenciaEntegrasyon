namespace MarketplaceHub.Application;

/// <summary>A kind of push notification a user switches on or off. ElevatedOnly: offered to the owner and administrators only. AdminOnly:
/// offered only to the person who manages the installation, whatever the role in the workspace.</summary>
public sealed record PushKind(string Code, string Label, bool DefaultOn, bool ElevatedOnly, bool AdminOnly = false)
{
    public bool IsFor(bool elevated, bool platformAdministrator) => (elevated || !ElevatedOnly) && (platformAdministrator || !AdminOnly);
}

// Which of the server's notices reach a phone. An allow-list of server key prefixes (PanelNotificationPolicy.ServerKeyPrefixes): a key
// that is not named here, a browser's own notification included, is never pushed.
public static class PushKinds
{
    public const string NewOrders = "NEW_ORDERS";
    public const string CancelledOrders = "CANCELLED_ORDERS";
    public const string JobErrors = "JOB_ERRORS";
    public const string InvoiceErrors = "INVOICE_ERRORS";
    public const string OrderQuarantine = "ORDER_QUARANTINE";
    public const string StockCheckDigest = "STOCK_CHECK_DIGEST";
    public const string PlatformAlerts = "PLATFORM_ALERTS";

    public static IReadOnlyList<PushKind> All { get; } =
    [
        new(NewOrders, "Yeni Siparişler", DefaultOn: true, ElevatedOnly: false),
        new(CancelledOrders, "İptal Edilen Siparişler", DefaultOn: true, ElevatedOnly: false),
        new(JobErrors, "İşlem Hataları", DefaultOn: true, ElevatedOnly: false),
        new(InvoiceErrors, "Fatura Hataları", DefaultOn: true, ElevatedOnly: false),
        new(StockCheckDigest, ReconcileDigestPolicy.Title, DefaultOn: true, ElevatedOnly: false),
        // The bell shows the quarantine notices to the owner and administrators only (PanelNotificationService).
        new(OrderQuarantine, "Okunamayan Siparişler", DefaultOn: false, ElevatedOnly: true),
        // The errors of the Admin Paneli's bell (AdminNoticePolicy), the ones the red shield counts.
        new(PlatformAlerts, "Firma ve Sunucu Uyarıları", DefaultOn: true, ElevatedOnly: false, AdminOnly: true),
    ];

    /// <summary>The kind of a server key, or null when it is never pushed.</summary>
    public static string? Of(string clientKey)
    {
        bool Starts(string prefix) => clientKey.StartsWith(prefix, StringComparison.Ordinal);
        // Before the job alerts: the block of the server's address has their prefix.
        if (AdminNoticePolicy.IsAdmin(clientKey)) return PlatformAlerts;
        if (Starts(NewOrderNoticePolicy.KeyPrefix)) return NewOrders;
        if (Starts(CancelledOrderNoticePolicy.KeyPrefix)) return CancelledOrders;
        if (Starts(InvoiceProblemNoticePolicy.KeyPrefix) || JobFailureAlertPolicy.IsInvoiceKey(clientKey)) return InvoiceErrors;
        if (Starts(JobFailureAlertPolicy.KeyPrefix)) return JobErrors;
        if (Starts(ReconcileDigestPolicy.KeyPrefix)) return StockCheckDigest;
        return Starts(OrderQuarantinePolicy.KeyPrefix) ? OrderQuarantine : null;
    }

    /// <summary>
    /// JOB_ERRORS, INVOICE_ERRORS and PLATFORM_ALERTS need ERROR; the others take any severity. "Fatura Sonucu Belirsiz" is a warning in the bell and
    /// goes to the phone all the same (owner's rule), while it is open: once settled it is no news for a phone.
    /// </summary>
    public static bool Qualifies(string kind, string severity, string clientKey) => kind switch
    {
        InvoiceErrors when InvoiceProblemNoticePolicy.IsResultUnknownKey(clientKey) => InvoiceProblemNoticePolicy.OpenSeverities.Contains(severity),
        JobErrors or InvoiceErrors or PlatformAlerts => severity == PanelNotificationSeverities.Error,
        NewOrders or CancelledOrders or OrderQuarantine or StockCheckDigest => true,
        _ => false
    };
}

public static class PushDeviceTokens
{
    /// <summary>The token as it is stored (lowercase hex), or null when it is not 64 to 200 hex characters.</summary>
    public static string? Normalize(string? token) =>
        token is { Length: >= 64 and <= 200 } && token.All(char.IsAsciiHexDigit) ? token.ToLowerInvariant() : null;
}

/// <summary>Configured: this installation has a usable APNs key, so notifications can be sent.</summary>
public sealed record PushSettingsView(bool Configured, int DeviceCount, IReadOnlyList<PushKindView> Kinds);
public sealed record PushKindView(string Kind, string Label, bool Enabled);
// The number on the app's icon: the notices the person has neither read nor removed from the bell.
public sealed record PushBadgeView(int Count);
public sealed record PushKindsRequest(IReadOnlyDictionary<string, bool> Kinds);
public sealed record PushDeviceRequest(string Token, string Environment)
{
    // Never the secret: a request can end up in a log line.
    public override string ToString() => $"PushDeviceRequest {{ Environment = {Environment} }}";
}
/// <summary>DeviceToken: the phone that signs out; its push registration goes with the session.</summary>
public sealed record LogoutRequest(string? DeviceToken)
{
    // Never the secret: a request can end up in a log line.
    public override string ToString() => $"LogoutRequest {{ HasDeviceToken = {DeviceToken is not null} }}";
}
