using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace MarketplaceHub.Infrastructure.Backups;

// The picture archive's off-site copy (Google Drive): each archived picture travels once, as its own age-encrypted object
// "media-archive__<tenant>__<asset>-<sha256>.<ext>.age" in the backup folder, next to the "<set>.tar.age" copies. The set's
// tar carries media-archive.manifest, so a restore from Drive knows which objects belong to the set. Rules:
// - a picture already on Drive (its name, with a size an age encryption of its bytes can have) is never sent again;
// - a picture is sent only when its stored bytes match the hash in its name: a damaged store copy is reported, not copied;
// - a Drive object no longer in the newest set's manifest gets a tombstone with that set's time, and goes only once every
//   Drive set copy at or before that time is gone (retention): never while a kept set copy can still list it.
public static partial class OffsiteMediaArchive
{
    public const string ObjectPrefix = "media-archive__";
    private const string ObjectSuffix = ".age";
    // age's payload: 64 KiB chunks, each with a 16-byte tag, after a 16-byte nonce; the header for one X25519 recipient is
    // about 200 bytes. Sizes outside this range are not a whole encryption of the picture (a broken upload).
    private const long ChunkSize = 64 * 1024;
    private const long MinimumHeader = 100;
    private const long MaximumHeader = 4096;

    public sealed record Entry(string Sha256, long Size, string Path);

    [GeneratedRegex("^(?<sha>[0-9a-f]{64})  (?<size>[0-9]+)  (?<path>(?<tenant>[0-9a-f]{32})/media-archive/(?<file>[0-9a-f]{32}-[0-9a-f]{64}[.](jpg|png|gif|webp)))$", RegexOptions.CultureInvariant)]
    private static partial Regex ManifestLine();

    [GeneratedRegex("^media-archive__(?<tenant>[0-9a-f]{32})__(?<file>[0-9a-f]{32}-[0-9a-f]{64}[.](jpg|png|gif|webp))[.]age$", RegexOptions.CultureInvariant)]
    private static partial Regex Object();

    // The well-formed lines of a manifest; anything else is left out (and never names a path outside the archive layout).
    public static IReadOnlyList<Entry> ParseManifest(IEnumerable<string> lines) =>
        [.. lines.Select(line => ManifestLine().Match(line.TrimEnd('\r')))
            .Where(match => match.Success && match.Groups["file"].Value.Contains(match.Groups["sha"].Value, StringComparison.Ordinal))
            .Select(match => new Entry(match.Groups["sha"].Value, long.Parse(match.Groups["size"].Value, CultureInfo.InvariantCulture), match.Groups["path"].Value))];

    public static string ObjectName(string path)
    {
        var parts = path.Split('/');
        return $"{ObjectPrefix}{parts[0]}__{parts[2]}{ObjectSuffix}";
    }

    public static bool TryParseObjectName(string name, out string path)
    {
        var match = Object().Match(name);
        path = match.Success ? $"{match.Groups["tenant"].Value}/media-archive/{match.Groups["file"].Value}" : string.Empty;
        return match.Success;
    }

    public static bool IsWholeEncryption(long encryptedSize, long plainSize)
    {
        var chunks = Math.Max(1, (plainSize + ChunkSize - 1) / ChunkSize);
        var payload = plainSize + 16 * chunks + 16;
        return encryptedSize >= payload + MinimumHeader && encryptedSize <= payload + MaximumHeader;
    }

    // The tombstones after this run: Drive objects not in the manifest keep the earliest time they were first missing (or get
    // the newest set's time now); objects listed again lose theirs.
    public static Dictionary<string, DateTimeOffset> Tombstones(IReadOnlyDictionary<string, DateTimeOffset>? previous, IEnumerable<string> remoteNames, ISet<string> listedNames, DateTimeOffset setTime)
    {
        var next = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var name in remoteNames.Distinct(StringComparer.Ordinal))
        {
            if (listedNames.Contains(name)) continue;
            next[name] = previous is not null && previous.TryGetValue(name, out var since) ? since : setTime;
        }
        return next;
    }

    // Tombstoned objects every Drive set copy that could list them is gone for: their tombstone time is before the oldest set
    // copy still on Drive. With no set copy on Drive nothing goes (a copy that failed to list must not empty the folder).
    public static IReadOnlyList<string> Deletable(IReadOnlyDictionary<string, DateTimeOffset> tombstones, DateTimeOffset? oldestSetOnDrive) =>
        oldestSetOnDrive is not { } oldest ? [] : [.. tombstones.Where(pair => pair.Value < oldest).Select(pair => pair.Key)];

    public static async Task<bool> MatchesAsync(string file, long size, string sha256, CancellationToken cancellationToken)
    {
        var info = new FileInfo(file);
        if (!info.Exists || info.Length != size) return false;
        await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return string.Equals(Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken)), sha256, StringComparison.OrdinalIgnoreCase);
    }
}
