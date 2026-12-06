using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Security;

namespace MarketplaceHub.Infrastructure.Files;

// The archive's rules, free of I/O so they are tested on their own: what is asked for, which answer is which failure, when a
// failed picture is tried again, when the source counts as gone, and what happens when the source serves other bytes.
public static class ProductMediaArchivePolicy
{
    // The original, not a conversion: Trendyol's CDN answers WebP (a re-encoded, ~10x smaller copy) to an Accept that
    // allows it and a JPEG to this one (checked 6 Dec 2026: same ETag, WebP 44,596 bytes; the JPEG answer is the original
    // only when its MD5 is the ETag, see IsOriginal).
    public const string Accept = "image/jpeg,image/png";
    // Far above any marketplace picture (40 Trendyol originals sampled 6 Dec 2026: 73 KB to 2.1 MB, 515 KB on average); a bigger answer is not a product picture.
    public const long MaxBytes = 20L * 1024 * 1024;
    // One picture's read (headers and body) may take this long; a source that trickles its body is a network fault.
    public static readonly TimeSpan PictureTimeout = TimeSpan.FromSeconds(60);
    // "Not found" (404/410) this many times in a row, spaced by the backoff, and a never-archived picture counts as gone.
    public const int SourceGoneAfterAttempts = 3;
    // A picture gone at its source is still asked once a week: if the address answers again, it is archived after all.
    public static readonly TimeSpan SourceGoneRecheck = TimeSpan.FromDays(7);
    // Transient failures (429, 5xx, network) in a row that stop a run: the source is struggling, the next run goes on.
    public const int ConsecutiveTransientStop = 3;
    // 403 answers in a row that stop a run without recording them: the CDN or a firewall is refusing us, not the pictures.
    public const int ConsecutiveForbiddenStop = 5;

    // Failure reasons (FileAssetArchive.FailureReason).
    public const string SourceNotFound = "SOURCE_NOT_FOUND";
    // 403: Trendyol's CDN gives it for an object that does not exist (S3 AccessDenied), but a firewall blocking our address
    // or a hotlink-protected host gives it as well, so it is never taken as "gone" by itself.
    public const string SourceForbidden = "SOURCE_FORBIDDEN";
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
        _ => fetch.HttpStatus switch
        {
            404 or 410 => SourceNotFound,
            403 => SourceForbidden,
            429 => RateLimited,
            >= 500 => SourceError,
            408 => Network,
            _ => UnexpectedAnswer
        }
    };

    // A request that threw: an address on a non-public network is refused for good; a connection, DNS, timeout or stream
    // fault is the network; anything else is an unexpected answer (recorded and retried, never a crashed job).
    public static string ReasonFor(Exception exception) => exception switch
    {
        _ when PublicNetwork.IsRefusedAddress(exception) => RefusedAddress,
        HttpRequestException or IOException or System.Net.Sockets.SocketException or OperationCanceledException or TimeoutException => Network,
        _ => UnexpectedAnswer
    };

    // The CDN's edge sometimes answers with a transformed copy of the picture (measured 6 Dec 2026 on cdn.dsmcdn.com: the
    // same address gave 440,936 bytes one hour and 1,092,870 the next, both under ETag 6abe3f11...; only the larger one's MD5
    // is the ETag). Trendyol's objects sit in S3, whose ETag is the MD5 of the object as uploaded, so when the ETag is a
    // plain 32-hex MD5 a body is the original only if its MD5 is that ETag. Any other body is not archived (EDGE_VARIANT,
    // tried again later). The rule is applied only on the hosts where it was checked (S3 without SSE-KMS/SSE-C behind the
    // CDN); any other host's answer is taken as it is (its ETag means something else).
    public const string EdgeVariant = "EDGE_VARIANT";
    public static readonly IReadOnlySet<string> Md5ETagHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "cdn.dsmcdn.com" };
    // EDGE_VARIANT this many times in a row (15 min, 1 h, 4 h, 12 h, 24 h apart: about two days) and the body is kept anyway,
    // as NOT_VERIFIED_ORIGINAL (FileAssetArchive.OriginalVerified = false): counted, never taken for the original, and
    // replaced by the verified original when one arrives (the verification asks again).
    public const int EdgeVariantKeepAfter = 6;

    // Whether the answer can be checked against its ETag (the host is one where ETag = MD5 of the object).
    public static bool ChecksOriginal(Uri source) => Md5ETagHosts.Contains(source.Host);

    public static bool IsOriginal(Uri source, string? etag, ReadOnlySpan<byte> bytes) => !ChecksOriginal(source) || IsOriginal(etag, bytes);

    public static bool IsOriginal(string? etag, ReadOnlySpan<byte> bytes)
    {
        if (etag is null) return true;
        var opaque = etag.Trim();
        if (opaque.StartsWith("W/", StringComparison.Ordinal)) opaque = opaque[2..];
        opaque = opaque.Trim('"');
        if (opaque.Length != 32 || !opaque.All(Uri.IsHexDigit)) return true;
        return string.Equals(Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(bytes)), opaque, StringComparison.OrdinalIgnoreCase);
    }

    // Transient answers count toward the run's brake. An edge variant does not: the source is serving, only not the original.
    public static bool IsTransient(string reason) => reason is RateLimited or SourceError or Network;

    // 403 this many times in a row (15 min, 1 h, 4 h, 12 h, then daily: about a week) is SOURCE_FORBIDDEN_PERSISTENT: still
    // FAILED and asked again weekly, but counted on its own, so a picture Trendyol really deleted is visible, never "gone".
    public const string SourceForbiddenPersistent = "SOURCE_FORBIDDEN_PERSISTENT";
    public const int ForbiddenPersistentAfter = 10;

    // An address that can never be read: no retry until the asset's address changes (a new asset).
    public static bool IsTerminal(string reason) => reason is InvalidAddress or RefusedAddress;

    public sealed record Failure(string Status, string Reason, int AttemptCount, DateTimeOffset? NextAttemptAt);

    // A failed read of a picture that has no archived copy yet. AttemptCount counts the failures in a row with the same
    // reason (another reason starts again at 1). Transient and doubtful answers, 403 included, are tried again after 15 min,
    // 1 h, 4 h, 12 h and then once a day, never given up silently. Only "not found" (404/410) three times in a row (1 h and
    // 6 h apart) is SOURCE_GONE, and that is asked again once a week.
    public static Failure OnFailure(int previousAttempts, string? previousReason, string reason, DateTimeOffset now)
    {
        // A persistent 403 continues the 403 count.
        if (previousReason == SourceForbiddenPersistent) previousReason = SourceForbidden;
        var attempts = previousReason == reason ? previousAttempts + 1 : 1;
        if (IsTerminal(reason)) return new(FileAssetArchiveStatus.Failed, reason, attempts, null);
        if (reason == SourceForbidden && attempts >= ForbiddenPersistentAfter)
            return new(FileAssetArchiveStatus.Failed, SourceForbiddenPersistent, attempts, now + SourceGoneRecheck);
        if (reason == SourceNotFound)
            return attempts >= SourceGoneAfterAttempts
                ? new(FileAssetArchiveStatus.SourceGone, reason, attempts, now + SourceGoneRecheck)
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
        NewVersion,
        // Other bytes under the same ETag version 1 was read with: the origin object did not change, an edge re-encoded it
        // (checked 6 Dec 2026: repeated reads of the same address gave the same SHA-256, so this should not happen). Nothing
        // is stored; it is logged and counted, so versions cannot pile up from edge noise.
        SameOriginDifferentBytes
    }

    // Never overwrite: version 1 keeps the first original it archived. Bytes that differ are a later version and the change
    // is flagged (SourceChangedAt); which one a marketplace gets is not decided here (phase 1 changes nothing outside).
    public static StoreDecision Decide(FileAssetArchive? head, string sha256, string? etag = null)
    {
        if (head?.Sha256 is not { } archived) return StoreDecision.NewOriginal;
        if (string.Equals(archived, sha256, StringComparison.OrdinalIgnoreCase))
            return head.Status == FileAssetArchiveStatus.Damaged ? StoreDecision.RepairDamaged : StoreDecision.SameBytes;
        if (etag is { Length: > 0 } && string.Equals(head.SourceETag, etag, StringComparison.Ordinal)) return StoreDecision.SameOriginDifferentBytes;
        return StoreDecision.NewVersion;
    }

    // Due for the archive pass: no record, a failed read whose retry time came, a damaged copy waiting for repair, or a
    // picture gone at its source whose weekly re-check came.
    public static bool IsDue(FileAssetArchive? head, DateTimeOffset now) =>
        head is null
        || head.Status is FileAssetArchiveStatus.Failed or FileAssetArchiveStatus.Damaged or FileAssetArchiveStatus.SourceGone
            && head.NextAttemptAt is { } next && next <= now;
}
