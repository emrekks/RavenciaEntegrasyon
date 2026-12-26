using System.Security.Cryptography;

namespace MarketplaceHub.Infrastructure.Files;

// Where the picture archive keeps its files: beside the tenant's other private files (Storage:Root, the app_files volume, so
// they survive deploys and travel in every backup set) as {tenant}/media-archive/{asset}-{sha256}.{ext}. The name carries the
// hash of the bytes, so a name is written once with one content: a later different picture of the asset gets another name
// and the first file is never overwritten with other bytes. The one case a file is replaced is a damaged copy (its bytes no
// longer match the hash in its name) being restored with the same bytes. No dedupe across assets: an asset's files go with
// it, and identical pictures under two addresses are rare (Trendyol gives each picture its own address).
public sealed class ProductMediaArchiveStore(string root, string? backupRoot = null)
{
    public const string Folder = "media-archive";
    private readonly string _root = Path.GetFullPath(root);
    // The backup store backup.sh keeps beside its sets (<backup root>/media-archive/<same relative path>), mounted read-only
    // in the worker: a damaged copy here can be restored from it without asking the source.
    private readonly string? _backupStore = string.IsNullOrWhiteSpace(backupRoot) ? null : Path.Combine(Path.GetFullPath(backupRoot), Folder);

    // Free space on the disk that holds the store; null when it cannot be read.
    public long? AvailableBytes()
    {
        try
        {
            Directory.CreateDirectory(_root);
            return new DriveInfo(_root).AvailableFreeSpace;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    // The backup store's copy of a file when it exists and holds exactly these bytes (size and hash); null otherwise.
    public async Task<byte[]?> TryReadBackupCopyAsync(Guid tenantId, string relativePath, long sizeBytes, string sha256, CancellationToken cancellationToken)
    {
        if (_backupStore is null) return null;
        Resolve(tenantId, relativePath);
        var path = Path.GetFullPath(Path.Combine(_backupStore, relativePath));
        if (!path.StartsWith(_backupStore + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length != sizeBytes) return null;
            var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
            return string.Equals(Sha256Of(bytes), sha256, StringComparison.OrdinalIgnoreCase) ? bytes : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    // Leftovers in the tenant's archive folder older than minimumAge: temporary files of a write that died, and files no
    // record points at (written, but the record was never saved). Returns how many were removed.
    public int SweepLeftovers(Guid tenantId, ISet<string> recordedPaths, TimeSpan minimumAge, DateTimeOffset now)
    {
        var folder = Path.Combine(_root, tenantId.ToString("N"), Folder);
        if (!Directory.Exists(folder)) return 0;
        var removed = 0;
        foreach (var file in Directory.EnumerateFiles(folder))
        {
            var info = new FileInfo(file);
            if (now.UtcDateTime - info.LastWriteTimeUtc < minimumAge) continue;
            var relative = $"{tenantId:N}/{Folder}/{info.Name}";
            if (!info.Name.EndsWith(".tmp", StringComparison.Ordinal) && recordedPaths.Contains(relative)) continue;
            try
            {
                info.Delete();
                removed++;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        return removed;
    }

    public enum Check { Ok, Missing, SizeMismatch, HashMismatch }

    public static string RelativePath(Guid tenantId, Guid assetId, string sha256, string mimeType) =>
        $"{tenantId:N}/{Folder}/{assetId:N}-{sha256}.{Extension(mimeType)}";

    public static string Extension(string mimeType) => mimeType switch
    {
        "image/jpeg" => "jpg",
        "image/png" => "png",
        "image/gif" => "gif",
        "image/webp" => "webp",
        _ => throw new ArgumentOutOfRangeException(nameof(mimeType), mimeType, "Only sniffed picture types are archived.")
    };

    public static string Sha256Of(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    // Writes the bytes under their name unless a file with exactly these bytes is already there (a run that wrote the file
    // but died before its record was saved). A file under the name with other bytes is a damaged copy and is replaced.
    public async Task WriteAsync(Guid tenantId, string relativePath, byte[] bytes, CancellationToken cancellationToken)
    {
        var target = Resolve(tenantId, relativePath);
        var sha = Sha256Of(bytes);
        if (!Path.GetFileNameWithoutExtension(target).EndsWith("-" + sha, StringComparison.Ordinal))
            throw new InvalidOperationException("An archive file name must carry the hash of its bytes.");
        if (await CheckAsync(tenantId, relativePath, bytes.LongLength, sha, cancellationToken) == Check.Ok) return;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        // Written beside the target and moved in place, so a reader never sees half a file.
        var temporary = $"{target}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                await output.WriteAsync(bytes, cancellationToken);
                await output.FlushAsync(cancellationToken);
                output.Flush(flushToDisk: true);
            }
            File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
        // Read back: the record says "verified" only for a file that is on the disk with these bytes.
        var check = await CheckAsync(tenantId, relativePath, bytes.LongLength, sha, cancellationToken);
        if (check != Check.Ok) throw new IOException($"The archive file {relativePath} did not read back ({check}).");
    }

    // Reads the file back: present, of the recorded size and with the recorded hash.
    public async Task<Check> CheckAsync(Guid tenantId, string relativePath, long sizeBytes, string sha256, CancellationToken cancellationToken)
    {
        var path = Resolve(tenantId, relativePath);
        var info = new FileInfo(path);
        if (!info.Exists) return Check.Missing;
        if (info.Length != sizeBytes) return Check.SizeMismatch;
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, FileOptions.Asynchronous);
        var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
        return string.Equals(hash, sha256, StringComparison.OrdinalIgnoreCase) ? Check.Ok : Check.HashMismatch;
    }

    // Returns once the file is gone. File.Exists also says "not there" for a file this process may not see, so it only gives the
    // answer; a refusal, or an archive folder that is not there, throws IOException (a path outside the folder: Resolve's).
    public bool Delete(Guid tenantId, string relativePath)
    {
        var path = Resolve(tenantId, relativePath);
        var seen = File.Exists(path);
        try { File.Delete(path); }
        catch (UnauthorizedAccessException refused) { throw new IOException(refused.Message, refused); }
        return seen;
    }

    // Only inside the tenant's own archive folder, checked on the normalised path.
    private string Resolve(Guid tenantId, string relativePath)
    {
        var folder = Path.Combine(_root, tenantId.ToString("N"), Folder) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(_root, relativePath));
        if (!full.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) throw new PrivateFileBoundaryException("Archive path outside the tenant's archive folder.");
        return full;
    }
}
