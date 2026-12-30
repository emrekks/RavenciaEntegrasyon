namespace MarketplaceHub.Application;

// Which of the two bells a notice belongs to. The Admin Paneli's: what the installation says of its workspaces, of the server and of its
// backup. Everything else, a store's own refusal by a marketplace included, is the own panel's. The rows of both lie in the installation's own
// workspace, so a session in any other workspace has no Admin Paneli notice to see.
// A person who works in that workspace without managing the installation has no Admin Paneli: the server's and the backup's notices stay in
// the own bell for them, and those about other workspaces ("platform:") are not shown to them at all. The same holds for the administrator
// whose authenticator is off, since the Admin Paneli does not open without it.
public static class AdminNoticePolicy
{
    public const string Firm = "FIRM";
    public const string Server = "SERVER";

    // The attention notices of the Google Drive copy (AttentionNoticePolicy.OffsiteBackupKey and those named after it).
    public const string BackupAttentionPrefix = PanelNotificationPolicy.AttentionKeyPrefix + AttentionNoticePolicy.OffsiteBackupKey;
    public const string BackupPrefix = "offsite-backup:";
    // A marketplace that refuses the server's address, not one store (PlatformBlockPolicy.ClientKey).
    public const string SharedBlockSuffix = ":all";

    /// <summary>A week's rows: at most one a day of each kind, and one for each firm that has something to say.</summary>
    public const int ListLimit = 200;
    public const string Href = "/admin";
    public const string PanelName = "Admin Paneli";

    /// <summary>Every key of the Admin Paneli starts with one of these; one of the marketplace blocks must also end with SharedBlockSuffix.</summary>
    public static readonly IReadOnlyList<string> KeyPrefixes = [InstallationRoomPolicy.KeyPrefix, BackupAttentionPrefix, BackupPrefix, PlatformBlockPolicy.KeyPrefix];

    public static bool IsAdmin(string clientKey) => KeyPrefixes.Any(prefix => clientKey.StartsWith(prefix, StringComparison.Ordinal))
        && (!clientKey.StartsWith(PlatformBlockPolicy.KeyPrefix, StringComparison.Ordinal) || IsSharedBlock(clientKey));

    public static bool IsSharedBlock(string clientKey) =>
        clientKey.StartsWith(PlatformBlockPolicy.KeyPrefix, StringComparison.Ordinal) && clientKey.EndsWith(SharedBlockSuffix, StringComparison.Ordinal);

    public static string GroupOf(string clientKey) => InstallationRoomPolicy.IsFirmKey(clientKey) ? Firm : Server;

    private const string StalledWords = "Bir Firmanın Siparişleri Okunmuyor";

    // What a locked phone shows: fixed words, no firm's name.
    public static string PhoneWords(string clientKey) =>
        IsSharedBlock(clientKey) ? PlatformBlockPolicy.Title
        : clientKey.StartsWith(BackupAttentionPrefix, StringComparison.Ordinal) ? "Google Drive Yedeğinde Sorun Var"
        : clientKey.StartsWith(InstallationRoomPolicy.StalledPrefix, StringComparison.Ordinal) ? StalledWords
        : "Yeni Uyarı";

    /// <summary>One push for several notices of the same words: an outage stops many firms at once.</summary>
    public static string PhoneWords(string words, int notices) => words == StalledWords ? $"{notices} Firmanın Siparişleri Okunmuyor" : words;
}

// One notice of the Admin Paneli's bell. Group: Firm or Server. FirmId: the workspace it is about, while its window can still be opened.
// Over: its cause is gone (the backup runs again); the week's list keeps it, the bell does not.
public sealed record AdminNoticeView(string Key, string Group, string Severity, string Title, string Message, string? Href, string? ActionLabel, string? PlatformCode, Guid? FirmId, string? FirmName,
    DateTimeOffset CreatedAt, DateTimeOffset? ReadAt, bool InBell, bool Over);

public enum AdminNoticeMark { Read, Unread, Dismiss }
