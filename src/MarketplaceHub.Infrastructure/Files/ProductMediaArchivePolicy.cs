using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Security;

namespace MarketplaceHub.Infrastructure.Files;

// The archive's rules, free of I/O so they are tested on their own: what is asked for, which answer is which failure, when a
// failed picture is tried again, when the source counts as gone, and what happens when the source serves other bytes.
public static class ProductMediaArchivePolicy
{
    // The original, not a conversion: Trendyol's CDN answers WebP (a re-encoded, ~10x smaller copy) to an Accept that
    // allows it and the stored JPEG to this one (checked 6 Dec 2026: same ETag, JPEG 440,936 bytes vs WebP 44,596 bytes).
    public const string Accept = "image/jpeg,image/png";
    // Far above any marketplace picture (Trendyol's originals are ~0.3-0.5 MB); a bigger answer is not a product picture.
    public const long MaxBytes = 20L * 1024 * 1024;
    // "Not found" this many times, spaced by the backoff, and a never-archived picture counts as gone at the source.
    public const int SourceGoneAfterAttempts = 3;
    // Transient failures (429, 5xx, network) in a row that stop a run: the source is struggling, the next run goes on.
    public const int ConsecutiveTransientStop = 3;

    // Failure reasons (FileAssetArchive.FailureReason).
    public const string SourceNotFound = "SOURCE_NOT_FOUND";
    public const string RateLimited = "RATE_LIMITED";
    public const string SourceError = "SOURCE_ERROR";
    public const string Network = "NETWORK";
    public const string NotAnImage = "NOT_AN_IMAGE";
    public const string TooLarge = "TOO_LARGE";
    public const string InvalidAddress = "INVALID_ADDRESS";
    public const string RefusedAddress = "REFUSED_ADDRESS";
    public const string TooManyRedirects = "TOO_MANY_REDIRECTS";
    public const string UnexpectedAnswer = "UNEXPECTED_ANSWER";
    // Damage the verification found on our own copy.
    public const string ArchiveMissing = "ARCHIVE_MISSING";
    public const string ArchiveSizeMismatch = "ARCHIVE_SIZE_MISMATCH";
    public const string ArchiveHashMismatch = "ARCHIVE_HASH_MISMATCH";
    // A damaged copy the source can no longer restore: it now serves other bytes (kept as a later version).
    public const string DamagedSourceChanged = "DAMAGED_SOURCE_CHANGED";

    private static readonly TimeSpan[] Backoff = [TimeSpan.FromMinutes(15), TimeSpan.FromHours(1), TimeSpan.FromHours(4), TimeSpan.FromHours(12)];
    private static readonly TimeSpan[] NotFoundBackoff = [TimeSpan.FromHours(1), TimeSpan.FromHours(6)];
    public static readonly TimeSpan RetryCeiling = TimeSpan.FromHours(24);

    // Why a read did not give a picture; null when it did (Ok) or the source said "unchanged" (NotModified).
    public static string? FailureReason(ImageFetch fetch) => fetch.Status switch
    {
        ImageFetchStatus.Ok or ImageFetchStatus.NotModified => null,
        ImageFetchStatus.NotAnImage => NotAnImage,
        ImageFetchStatus.TooLarge => TooLarge,
        ImageFetchStatus.InvalidAddress => InvalidAddress,
        ImageFetchStatus.TooManyRedirects => TooManyRedirects,
        // Trendyol's CDN answers 403 (S3 AccessDenied) for an object that does not exist, not 404 (checked 6 Dec 2026).
        _ => fetch.HttpStatus switch
        {
            403 or 404 or 410 => SourceNotFound,
            429 => RateLimited,
            >= 500 => SourceError,
            408 => Network,
            _ => UnexpectedAnswer
        }
    };

    // A request that threw: an address on a non-public network is refused for good; anything else (DNS, connect, timeout,
    // a dropped connection) is the network.
    public static string ReasonFor(Exception exception) => PublicNetwork.IsRefusedAddress(exception) ? RefusedAddress : Network;

    public static bool IsTransient(string reason) => reason is RateLimited or SourceError or Network;

    // An address that can never be read: no retry until the asset's address changes (a new asset).
    public static bool IsTerminal(string reason) => reason is InvalidAddress or RefusedAddress;

    public sealed record Failure(string Status, string Reason, int AttemptCount, DateTimeOffset? NextAttemptAt);

    // A failed read of a picture that has no archived copy yet. Transient and doubtful answers are tried again after 15 min,
    // 1 h, 4 h, 12 h and then once a day, never given up silently: the record stays FAILED with its reason and count until
    // a read works. "Not found" goes to SOURCE_GONE after SourceGoneAfterAttempts answers (1 h and 6 h apart).
    public static Failure OnFailure(int previousAttempts, string reason, DateTimeOffset now)
    {
        var attempts = previousAttempts + 1;
        if (IsTerminal(reason)) return new(FileAssetArchiveStatus.Failed, reason, attempts, null);
        if (reason == SourceNotFound)
            return attempts >= SourceGoneAfterAttempts
                ? new(FileAssetArchiveStatus.SourceGone, reason, attempts, null)
                : new(FileAssetArchiveStatus.Failed, reason, attempts, now + NotFoundBackoff[Math.Min(attempts, NotFoundBackoff.Length) - 1]);
        return new(FileAssetArchiveStatus.Failed, reason, attempts, now + RetryDelay(attempts));
    }

    public static TimeSpan RetryDelay(int attempts) => attempts >= 1 && attempts <= Backoff.Length ? Backoff[attempts - 1] : RetryCeiling;

    public enum StoreDecision
    {
        // No copy yet: these bytes become version 1.
        NewOriginal,
        // The copy holds these bytes already.
        SameBytes,
        // Our copy was damaged and the source still serves the same bytes: the file is written again.
        RepairDamaged,
        // The source serves other bytes than version 1: they are kept as a new version, version 1 stays as it is.
        NewVersion
    }

    // Never overwrite: version 1 keeps the first original it archived. Bytes that differ are a later version and the change
    // is flagged (SourceChangedAt); which one a marketplace gets is not decided here (phase 1 changes nothing outside).
    public static StoreDecision Decide(FileAssetArchive? head, string sha256)
    {
        if (head?.Sha256 is not { } archived) return StoreDecision.NewOriginal;
        if (string.Equals(archived, sha256, StringComparison.OrdinalIgnoreCase))
            return head.Status == FileAssetArchiveStatus.Damaged ? StoreDecision.RepairDamaged : StoreDecision.SameBytes;
        return StoreDecision.NewVersion;
    }

    // Due for the archive pass: no record, a failed read whose retry time came, or a damaged copy waiting for repair.
    public static bool IsDue(FileAssetArchive? head, DateTimeOffset now) =>
        head is null
        || head.Status is FileAssetArchiveStatus.Failed or FileAssetArchiveStatus.Damaged && head.NextAttemptAt is { } next && next <= now;
}
