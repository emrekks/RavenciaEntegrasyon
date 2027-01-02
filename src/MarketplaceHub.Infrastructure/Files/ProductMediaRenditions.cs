using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NetVips;

namespace MarketplaceHub.Infrastructure.Files;

// Small WebP copies of an uploaded product photo for the panel's frames: 168x252 for the list, order, return and
// editor thumbnails (54-92 px wide, sharp up to 3x density) and 480x720 for the preview. A copy lives beside its tenant's
// files as {tenant}/renditions/{asset}-w{width}.webp; a file asset never changes (a new upload is a new id), so the copy
// is written once and served as immutable. Copies are made at upload, by the worker's background fill at start and,
// when one is still missing, on the first request that asks for it.
// The marketplace copy ({asset}-m1800v{version}.jpg) is the picture Hepsiburada gets (PublicProductMediaAddress.MarketplaceJpegName);
// every other marketplace gets the original. It is a plain sRGB JPEG, long edge at most 1800 px, no ICC/EXIF. Live 13 Dec
// 2026 Hepsiburada fetched a 2400x3600 JPEG with an ICC profile (200, all bytes) and refused it as "geçerli bir görsel"
// while 1200x1800 pictures passed; it then refused this copy too, as the picture (a size chart) breaks its content
// rules, so size and ICC were not the cause (marketplace-docs hepsiburada.md). It is made with the thumbnails (upload, worker fill); the first request or the
// Hepsiburada composer makes a missing one. MarketplaceRenderVersion names the render in the file and its tag: a change
// to RenderMarketplaceJpeg raises it, so no immutable copy of the old render is served again.
// Ready: the copies exist. Transient: an IOException other than a missing file (trying again can help). Failed: the picture is gone or cannot be decoded.
public enum RenditionOutcome { Ready, Transient, Failed }

public sealed class ProductMediaRenditions
{
    public static readonly IReadOnlyList<int> Widths = [168, 480];
    public const int MarketplaceLongEdge = 1800;
    public const int MarketplaceRenderVersion = 1;
    // "m1800v1": the marketplace copy's file and tag suffix.
    public static readonly string MarketplaceCopyName = $"m{MarketplaceLongEdge}v{MarketplaceRenderVersion}";
    // A product picture may have at most 50 million pixels (about 8600x5800); one with 16-bit colour counts double. The
    // upload refuses a larger one and no copy is made of it (OversizeOf).
    public const long MaxPixels = 50_000_000;
    // A 4-core host: at most two pictures are decoded at once in the process (every instance shares the gate), each on
    // one libvips thread.
    private static readonly SemaphoreSlim Gate = new(2, 2);
    // One picture is rendered by one caller at a time: a second request for the same asset waits here and then finds the
    // copy written (striped by asset id, so the set never grows).
    private static readonly SemaphoreSlim[] AssetLocks = [.. Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1))];
    private readonly string _root;
    private readonly ILogger _logger;
    private static readonly Lazy<bool> Configured = new(Configure);

    public ProductMediaRenditions(string root, ILogger<ProductMediaRenditions>? logger = null)
    {
        _root = Path.GetFullPath(root);
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    // ?w=168 or ?w=480; anything else (absent, another number, text) asks for the original.
    public static int? RequestedWidth(string? value) =>
        int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var width) && Widths.Contains(width) ? width : null;

    public bool Exists(Guid tenantId, Guid assetId, int width) => File.Exists(FullPath(tenantId, assetId, width));

    public bool HasAll(Guid tenantId, Guid assetId) => Widths.All(width => Exists(tenantId, assetId, width));

    public bool HasMarketplace(Guid tenantId, Guid assetId) => File.Exists(MarketplacePath(tenantId, assetId));

    public Stream? TryOpen(Guid tenantId, Guid assetId, int width) => Open(FullPath(tenantId, assetId, width));

    public Stream? TryOpenMarketplace(Guid tenantId, Guid assetId) => Open(MarketplacePath(tenantId, assetId));

    private static FileStream? Open(string path)
    {
        try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 16384, FileOptions.Asynchronous); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    // The panel's thumbnails, from the original's bytes. False (logged) when the picture cannot be read or rendered; the
    // caller then serves the original. Cancellation still throws.
    public Task<bool> TryEnsureAsync(Guid tenantId, Guid assetId, Func<CancellationToken, Task<byte[]>> readOriginal, CancellationToken cancellationToken) =>
        EnsureAsync(tenantId, assetId, readOriginal, thumbnails: true, marketplace: false, cancellationToken);

    // The marketplace copy alone: false (logged) when the picture cannot be read or rendered; the public endpoint then
    // answers 404 and the Hepsiburada composer stops (the original is what the marketplace refused). Cancellation throws.
    public async Task<bool> TryEnsureMarketplaceAsync(Guid tenantId, Guid assetId, Func<CancellationToken, Task<byte[]>> readOriginal, CancellationToken cancellationToken) =>
        await EnsureMarketplaceOutcomeAsync(tenantId, assetId, readOriginal, cancellationToken) == RenditionOutcome.Ready;

    // The same, saying why it failed: a read or write that could not finish (a transient IOException: busy file, disk full) is
    // told from a picture that is gone or cannot be decoded, so the caller can say "try again" only when trying again can help.
    public Task<RenditionOutcome> EnsureMarketplaceOutcomeAsync(Guid tenantId, Guid assetId, Func<CancellationToken, Task<byte[]>> readOriginal, CancellationToken cancellationToken) =>
        EnsureCoreAsync(tenantId, assetId, readOriginal, thumbnails: false, marketplace: true, cancellationToken);

    // Upload and the worker's fill: the thumbnails and, for a JPEG or PNG (marketplace), the marketplace copy, from one
    // read of the original, so Hepsiburada's first fetch does not wait for a render. False (logged) when a copy failed.
    public Task<bool> TryEnsureEveryAsync(Guid tenantId, Guid assetId, Func<CancellationToken, Task<byte[]>> readOriginal, bool marketplace, CancellationToken cancellationToken) =>
        EnsureAsync(tenantId, assetId, readOriginal, thumbnails: true, marketplace, cancellationToken);

    private async Task<bool> EnsureAsync(Guid tenantId, Guid assetId, Func<CancellationToken, Task<byte[]>> readOriginal, bool thumbnails, bool marketplace, CancellationToken cancellationToken) =>
        await EnsureCoreAsync(tenantId, assetId, readOriginal, thumbnails, marketplace, cancellationToken) == RenditionOutcome.Ready;

    private async Task<RenditionOutcome> EnsureCoreAsync(Guid tenantId, Guid assetId, Func<CancellationToken, Task<byte[]>> readOriginal, bool thumbnails, bool marketplace, CancellationToken cancellationToken)
    {
        bool Complete() => (!thumbnails || HasAll(tenantId, assetId)) && (!marketplace || HasMarketplace(tenantId, assetId));
        if (Complete()) return RenditionOutcome.Ready;
        var assetLock = AssetLocks[(int)((uint)assetId.GetHashCode() % (uint)AssetLocks.Length)];
        await assetLock.WaitAsync(cancellationToken);
        try
        {
            // A caller that waited for the same picture finds the copies the first one wrote.
            if (Complete()) return RenditionOutcome.Ready;
            await Gate.WaitAsync(cancellationToken);
            try
            {
                var source = await readOriginal(cancellationToken);
                if (thumbnails)
                    foreach (var width in Widths.Where(width => !Exists(tenantId, assetId, width)))
                        await WriteAsync(FullPath(tenantId, assetId, width), Render(source, width), cancellationToken);
                if (marketplace && !HasMarketplace(tenantId, assetId))
                {
                    await WriteAsync(MarketplacePath(tenantId, assetId), RenderMarketplaceJpeg(source), cancellationToken);
                    DeleteFiles(OldMarketplacePaths(tenantId, assetId));
                }
                return RenditionOutcome.Ready;
            }
            finally { Gate.Release(); }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A missing file is the picture being gone (not transient); any other IOException is a read or write that may succeed again.
            var transient = exception is IOException and not (FileNotFoundException or DirectoryNotFoundException);
            _logger.LogWarning(exception, "Product media rendition failed for asset {AssetId} of tenant {TenantId} ({ExceptionType}, {Kind})",
                assetId, tenantId, exception.GetType().Name, transient ? "transient read or write error" : "missing or undecodable picture");
            return transient ? RenditionOutcome.Transient : RenditionOutcome.Failed;
        }
        finally { assetLock.Release(); }
    }

    // Every copy of the picture, the older renders of the marketplace copy included.
    public void Delete(Guid tenantId, Guid assetId) =>
        DeleteFiles(Widths.Select(width => FullPath(tenantId, assetId, width)).Append(MarketplacePath(tenantId, assetId)).Concat(OldMarketplacePaths(tenantId, assetId)));

    private static void DeleteFiles(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            try { File.Delete(path); }
            catch (DirectoryNotFoundException) { }
        }
    }

    // Fits the picture inside width x 1.5*width keeping its aspect; a smaller picture keeps its own size.
    public static byte[] Render(byte[] source, int width)
    {
        RefuseUntrusted(source);
        using var image = Image.ThumbnailBuffer(source, width, height: width * 3 / 2, size: Enums.Size.Down, failOn: Enums.FailOn.Error);
        return image.WebpsaveBuffer(q: 80, effort: 4, keep: Enums.ForeignKeep.None);
    }

    // Fits the picture inside 1800x1800 keeping its aspect (never upscaled), turns it into 8-bit sRGB (an embedded
    // profile is applied, transparency goes onto white) and writes a baseline JPEG without any metadata (no ICC, EXIF,
    // XMP). The thumbnail loader shrinks while it decodes, as for the panel's copies. A change to the output raises
    // MarketplaceRenderVersion.
    public static byte[] RenderMarketplaceJpeg(byte[] source)
    {
        RefuseUntrusted(source);
        using var thumbnail = Image.ThumbnailBuffer(source, MarketplaceLongEdge, height: MarketplaceLongEdge, size: Enums.Size.Down, outputProfile: "srgb", failOn: Enums.FailOn.Error);
        using var srgb = thumbnail.Interpretation == Enums.Interpretation.Srgb && thumbnail.Format == Enums.BandFormat.Uchar ? thumbnail.Copy() : thumbnail.Colourspace(Enums.Interpretation.Srgb);
        using var flat = srgb.HasAlpha() ? srgb.Flatten(background: [255, 255, 255]) : srgb.Copy();
        return flat.JpegsaveBuffer(q: 90, optimizeCoding: true, interlace: false, keep: Enums.ForeignKeep.None);
    }

    // The size of a picture over the pixel limit, read from its header by the library that would decode it; null for a
    // picture within the limit and for one whose header cannot be read (the render then says why it fails).
    public static (int Width, int Height)? OversizeOf(byte[] source)
    {
        _ = Configured.Value;
        try
        {
            using var header = Image.NewFromBuffer(source);
            var pixels = (long)header.Width * header.Height * (header.Format == Enums.BandFormat.Uchar ? 1 : 2);
            return pixels > MaxPixels ? (header.Width, header.Height) : null;
        }
        catch (VipsException) { return null; }
    }

    // The libvips settings below are process-wide and applied once, by whoever comes first. The size chart calls this before
    // it opens the SVG loader again, so a later first rendition can never block that loader between the chart's unblock and
    // its load (a chart then failed as AI_IMAGE_INVALID, and the test of a refused size flaked when both started together).
    internal static void EnsureLibraryConfigured() => _ = Configured.Value;

    // Only photos within the pixel limit: the size chart opens libvips' SVG loader for its own drawing, never for an
    // uploaded file.
    private static void RefuseUntrusted(byte[] source)
    {
        _ = Configured.Value;
        var loader = Image.FindLoadBuffer(source);
        if (loader is null || loader.Contains("Svg", StringComparison.OrdinalIgnoreCase)) throw new VipsException($"Product media rendition refuses this source ({loader ?? "unknown"}).");
        if (OversizeOf(source) is { } size) throw new VipsException($"Product media rendition refuses a picture of {size.Width}x{size.Height}: over {MaxPixels} pixels.");
    }

    private static bool Configure()
    {
        // No operation cache (every picture is different), one worker thread per picture, and only the
        // loaders libvips counts as safe for untrusted input.
        Cache.Max = 0;
        global::NetVips.NetVips.Concurrency = 1;
        global::NetVips.NetVips.BlockUntrusted = true;
        return true;
    }

    private static async Task WriteAsync(string target, byte[] content, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        // Written beside the target and moved in place, so a reader never sees half a file.
        var temporary = $"{target}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, content, cancellationToken);
            File.Move(temporary, target, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private string FullPath(Guid tenantId, Guid assetId, int width)
    {
        if (!Widths.Contains(width)) throw new ArgumentOutOfRangeException(nameof(width));
        return Path.Combine(_root, tenantId.ToString("N"), "renditions", $"{assetId:N}-w{width}.webp");
    }

    private string MarketplacePath(Guid tenantId, Guid assetId) =>
        Path.Combine(_root, tenantId.ToString("N"), "renditions", $"{assetId:N}-{MarketplaceCopyName}.jpg");

    // The renders before MarketplaceRenderVersion: {asset}-m1800.jpg (13 Dec 2026, before the version) and v1 to v(n-1).
    private IEnumerable<string> OldMarketplacePaths(Guid tenantId, Guid assetId) =>
        Enumerable.Range(1, MarketplaceRenderVersion - 1).Select(version => $"v{version}").Prepend("")
            .Select(suffix => Path.Combine(_root, tenantId.ToString("N"), "renditions", $"{assetId:N}-m{MarketplaceLongEdge}{suffix}.jpg"));
}
