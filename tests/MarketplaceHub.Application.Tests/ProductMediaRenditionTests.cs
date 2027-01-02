using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Files;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NetVips;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class ProductMediaRenditionTests
{
    // A random colour, so every seeded picture has its own hash (one active upload per hash and tenant).
    internal static byte[] Png(int width, int height)
    {
        using var image = (Image.Black(width, height, bands: 3) + new double[] { Random.Shared.Next(256), Random.Shared.Next(256), Random.Shared.Next(256) }).Cast(Enums.BandFormat.Uchar);
        return image.PngsaveBuffer();
    }

    // A PNG that says its size and colour depth but carries no picture rows: what is read from the header alone.
    internal static byte[] PngHeader(int width, int height, int bits = 8)
    {
        static byte[] Chunk(string type, byte[] data)
        {
            byte[] body = [.. System.Text.Encoding.ASCII.GetBytes(type), .. data];
            var crc = uint.MaxValue;
            foreach (var value in body)
            {
                crc ^= value;
                for (var bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1;
            }
            return [.. BigEndian((uint)data.Length), .. body, .. BigEndian(~crc)];
        }
        static byte[] BigEndian(uint value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];
        using var rows = new MemoryStream();
        using (var packed = new System.IO.Compression.ZLibStream(rows, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true)) packed.Write(new byte[64]);
        return [137, 80, 78, 71, 13, 10, 26, 10, .. Chunk("IHDR", [.. BigEndian((uint)width), .. BigEndian((uint)height), (byte)bits, 2, 0, 0, 0]), .. Chunk("IDAT", rows.ToArray()), .. Chunk("IEND", [])];
    }

    // The directives, sorted: the client reorders the header when it parses it.
    internal static string[] CacheControl(HttpResponseMessage response) =>
        [.. Header(response, "Cache-Control").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal)];

    internal static string Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? string.Join(", ", values) : "";

    internal static (int Width, int Height, string Loader) Measure(byte[] bytes)
    {
        using var image = Image.NewFromBuffer(bytes);
        return (image.Width, image.Height, (string)image.Get("vips-loader"));
    }

    internal static (int Width, int Height) Size(byte[] bytes) { var measured = Measure(bytes); return (measured.Width, measured.Height); }

    [Theory]
    [InlineData("168", 168)]
    [InlineData("480", 480)]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("200", null)]
    [InlineData("-168", null)]
    [InlineData("168abc", null)]
    public void Only_the_two_thumbnail_widths_are_served_anything_else_is_the_original(string? query, int? expected) =>
        Assert.Equal(expected, ProductMediaRenditions.RequestedWidth(query));

    [Theory]
    [InlineData(10000, 5000, 8, false)]
    [InlineData(10000, 5001, 8, true)]
    [InlineData(8064, 6048, 8, false)]
    [InlineData(5000, 5000, 16, false)]
    [InlineData(5000, 5001, 16, true)]
    public void A_picture_has_at_most_50_million_pixels_and_16_bit_colour_counts_double(int width, int height, int bits, bool over) =>
        Assert.Equal(over ? (width, height) : ((int, int)?)null, ProductMediaRenditions.OversizeOf(PngHeader(width, height, bits)));

    [Fact]
    public void No_copy_is_made_of_a_picture_over_the_limit_and_an_unreadable_one_is_not_called_too_large()
    {
        var large = PngHeader(10000, 6000);
        Assert.Contains("10000x6000", Assert.Throws<VipsException>(() => ProductMediaRenditions.Render(large, 168)).Message, StringComparison.Ordinal);
        Assert.Contains("10000x6000", Assert.Throws<VipsException>(() => ProductMediaRenditions.RenderMarketplaceJpeg(large)).Message, StringComparison.Ordinal);
        Assert.Null(ProductMediaRenditions.OversizeOf([0xFF, 0xD8, 0xFF, 1, 2, 3]));
    }

    [Fact]
    public void A_copy_fits_its_2_by_3_box_keeps_the_aspect_and_never_grows()
    {
        Assert.Equal((168, 252, "webpload_buffer"), Measure(ProductMediaRenditions.Render(Png(1024, 1536), 168)));
        Assert.Equal((480, 720, "webpload_buffer"), Measure(ProductMediaRenditions.Render(Png(1024, 1536), 480)));
        // A wide picture is bounded by its width, a small one keeps its size.
        Assert.Equal((168, 84), Size(ProductMediaRenditions.Render(Png(400, 200), 168)));
        Assert.Equal((100, 150), Size(ProductMediaRenditions.Render(Png(100, 150), 480)));
    }

    [Fact]
    public async Task Ensure_writes_both_copies_once_and_a_broken_picture_is_reported_not_thrown()
    {
        var root = Path.Combine(Path.GetTempPath(), "marketplacehub-renditions", Guid.NewGuid().ToString("N"));
        try
        {
            var renditions = new ProductMediaRenditions(root);
            var tenant = Guid.NewGuid();
            var asset = Guid.NewGuid();
            var reads = 0;
            Task<byte[]> Read(CancellationToken _) { reads++; return Task.FromResult(Png(600, 900)); }
            Assert.True(await renditions.TryEnsureAsync(tenant, asset, Read, CancellationToken.None));
            Assert.True(await renditions.TryEnsureAsync(tenant, asset, Read, CancellationToken.None));
            Assert.Equal(1, reads);
            Assert.True(renditions.HasAll(tenant, asset));

            var broken = Guid.NewGuid();
            Assert.False(await renditions.TryEnsureAsync(tenant, broken, _ => Task.FromResult(new byte[] { 0x89, 0x50, 0x4e, 0x47, 1, 2, 3 }), CancellationToken.None));
            Assert.Null(renditions.TryOpen(tenant, broken, 168));

            renditions.Delete(tenant, asset);
            Assert.False(renditions.Exists(tenant, asset, 168));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    // The live picture Hepsiburada refused on 13 Dec 2026: a 2400x3600 baseline JPEG with an ICC profile (APP2) and EXIF.
    // One colour; the EXIF artist differs on every call, so every seeded picture has its own hash (see Png).
    internal static byte[] IccJpeg(int width, int height)
    {
        using var colour = (Image.Black(width, height, bands: 3) + new double[] { 200, 120, 40 }).Cast(Enums.BandFormat.Uchar);
        using var tagged = colour.Mutate(image => image.Set(GValue.RefStrType, "exif-ifd0-Artist", $"Ravencia test {Guid.NewGuid():N}"));
        return tagged.JpegsaveBuffer(q: 90, profile: "p3", keep: Enums.ForeignKeep.All);
    }

    // The APPn and SOFn markers before the scan, in order.
    internal static List<byte> JpegMarkers(byte[] jpeg)
    {
        Assert.True(jpeg is [0xFF, 0xD8, ..], "not a JPEG");
        var markers = new List<byte>();
        for (var at = 2; at + 3 < jpeg.Length && jpeg[at] == 0xFF;)
        {
            var marker = jpeg[at + 1];
            markers.Add(marker);
            if (marker == 0xDA) break;
            at += 2 + (jpeg[at + 2] << 8 | jpeg[at + 3]);
        }
        return markers;
    }

    [Fact]
    public void The_marketplace_copy_of_a_large_ICC_JPEG_is_a_plain_baseline_JPEG_of_at_most_1800_px()
    {
        var source = IccJpeg(2400, 3600);
        Assert.Contains((byte)0xE2, JpegMarkers(source));
        Assert.Contains((byte)0xE1, JpegMarkers(source));

        var copy = ProductMediaRenditions.RenderMarketplaceJpeg(source);
        Assert.Equal((1200, 1800, "jpegload_buffer"), Measure(copy));
        var markers = JpegMarkers(copy);
        Assert.DoesNotContain((byte)0xE1, markers);
        Assert.DoesNotContain((byte)0xE2, markers);
        Assert.Contains((byte)0xC0, markers);
        using var image = Image.NewFromBuffer(copy);
        Assert.Equal(3, image.Bands);
        Assert.Equal(Enums.Interpretation.Srgb, image.Interpretation);
        Assert.DoesNotContain("icc-profile-data", image.GetFields());
        Assert.DoesNotContain("exif-data", image.GetFields());
    }

    [Fact]
    public void The_marketplace_copy_keeps_the_aspect_never_grows_and_puts_a_transparent_PNG_on_white()
    {
        // A wide picture is bounded by its width; a small one keeps its size.
        Assert.Equal((1800, 900, "jpegload_buffer"), Measure(ProductMediaRenditions.RenderMarketplaceJpeg(IccJpeg(3000, 1500))));
        Assert.Equal((800, 1200, "jpegload_buffer"), Measure(ProductMediaRenditions.RenderMarketplaceJpeg(IccJpeg(800, 1200))));
        Assert.Equal((1200, 1800, "jpegload_buffer"), Measure(ProductMediaRenditions.RenderMarketplaceJpeg(Png(1200, 1800))));

        using var transparent = Image.Black(40, 60, bands: 4);
        var copy = ProductMediaRenditions.RenderMarketplaceJpeg(transparent.PngsaveBuffer());
        using var flat = Image.NewFromBuffer(copy);
        Assert.Equal((40, 60, 3), (flat.Width, flat.Height, flat.Bands));
        Assert.True(flat.Avg() > 250, "transparency goes onto white");
    }

    [Fact]
    public async Task The_marketplace_copy_is_written_once_and_deleted_with_the_thumbnails_and_a_broken_picture_is_reported()
    {
        var root = Path.Combine(Path.GetTempPath(), "marketplacehub-renditions", Guid.NewGuid().ToString("N"));
        try
        {
            var renditions = new ProductMediaRenditions(root);
            var (tenant, asset) = (Guid.NewGuid(), Guid.NewGuid());
            var reads = 0;
            Task<byte[]> Read(CancellationToken _) { reads++; return Task.FromResult(IccJpeg(2400, 3600)); }
            Assert.Null(renditions.TryOpenMarketplace(tenant, asset));
            Assert.True(await renditions.TryEnsureMarketplaceAsync(tenant, asset, Read, CancellationToken.None));
            Assert.True(await renditions.TryEnsureMarketplaceAsync(tenant, asset, Read, CancellationToken.None));
            Assert.Equal(1, reads);
            using (var stored = renditions.TryOpenMarketplace(tenant, asset))
            using (var buffer = new MemoryStream())
            {
                Assert.NotNull(stored);
                await stored.CopyToAsync(buffer);
                Assert.Equal((1200, 1800), Size(buffer.ToArray()));
            }
            // The file carries the render version.
            Assert.True(File.Exists(Path.Combine(root, tenant.ToString("N"), "renditions", $"{asset:N}-m1800v1.jpg")));
            Assert.Equal("m1800v1", ProductMediaRenditions.MarketplaceCopyName);

            renditions.Delete(tenant, asset);
            Assert.Null(renditions.TryOpenMarketplace(tenant, asset));

            var broken = Guid.NewGuid();
            Assert.False(await renditions.TryEnsureMarketplaceAsync(tenant, broken, _ => Task.FromResult(new byte[] { 0xFF, 0xD8, 0xFF, 1, 2, 3 }), CancellationToken.None));
            Assert.Null(renditions.TryOpenMarketplace(tenant, broken));
            // A missing original is reported too, not thrown.
            Assert.False(await renditions.TryEnsureMarketplaceAsync(tenant, broken, _ => throw new FileNotFoundException(), CancellationToken.None));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    // The copy of 13 Dec 2026 before the render version ({asset}-m1800.jpg) is never served again: the versioned copy is
    // written beside it, the old file goes then, and Delete removes it too.
    [Fact]
    public async Task An_unversioned_marketplace_copy_is_not_served_and_goes_on_the_next_render_and_on_delete()
    {
        var root = Path.Combine(Path.GetTempPath(), "marketplacehub-renditions", Guid.NewGuid().ToString("N"));
        try
        {
            var renditions = new ProductMediaRenditions(root);
            var (tenant, asset, other) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            var folder = Path.Combine(root, tenant.ToString("N"), "renditions");
            Directory.CreateDirectory(folder);
            string Legacy(Guid id) => Path.Combine(folder, $"{id:N}-m1800.jpg");
            await File.WriteAllBytesAsync(Legacy(asset), [1, 2, 3]);
            await File.WriteAllBytesAsync(Legacy(other), [1, 2, 3]);

            Assert.False(renditions.HasMarketplace(tenant, asset));
            Assert.Null(renditions.TryOpenMarketplace(tenant, asset));
            Assert.True(await renditions.TryEnsureMarketplaceAsync(tenant, asset, _ => Task.FromResult(Png(600, 900)), CancellationToken.None));
            Assert.False(File.Exists(Legacy(asset)));
            Assert.True(renditions.HasMarketplace(tenant, asset));

            renditions.Delete(tenant, other);
            Assert.False(File.Exists(Legacy(other)));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    // Upload and the worker's fill: the thumbnails and the marketplace copy from one read of the original; a second call
    // reads nothing. Without marketplace (a type Hepsiburada does not get the copy of) only the thumbnails are made.
    [Fact]
    public async Task Every_copy_is_made_from_one_read_and_the_marketplace_copy_only_when_asked()
    {
        var root = Path.Combine(Path.GetTempPath(), "marketplacehub-renditions", Guid.NewGuid().ToString("N"));
        try
        {
            var renditions = new ProductMediaRenditions(root);
            var (tenant, asset, thumbnailsOnly) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            var reads = 0;
            Task<byte[]> Read(CancellationToken _) { reads++; return Task.FromResult(IccJpeg(2400, 3600)); }
            Assert.True(await renditions.TryEnsureEveryAsync(tenant, asset, Read, marketplace: true, CancellationToken.None));
            Assert.True(await renditions.TryEnsureEveryAsync(tenant, asset, Read, marketplace: true, CancellationToken.None));
            Assert.Equal(1, reads);
            Assert.True(renditions.HasAll(tenant, asset));
            Assert.True(renditions.HasMarketplace(tenant, asset));

            // The thumbnails exist: a later marketplace ask renders the copy alone, and a thumbnail ask reads nothing.
            Assert.True(await renditions.TryEnsureEveryAsync(tenant, thumbnailsOnly, Read, marketplace: false, CancellationToken.None));
            Assert.True(renditions.HasAll(tenant, thumbnailsOnly));
            Assert.False(renditions.HasMarketplace(tenant, thumbnailsOnly));
            Assert.True(await renditions.TryEnsureAsync(tenant, thumbnailsOnly, Read, CancellationToken.None));
            Assert.Equal(2, reads);
            Assert.True(await renditions.TryEnsureMarketplaceAsync(tenant, thumbnailsOnly, Read, CancellationToken.None));
            Assert.Equal(3, reads);
            Assert.True(renditions.HasMarketplace(tenant, thumbnailsOnly));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    // Hepsiburada's first fetches of a new picture come together (HEAD and GET, several items): one renders, the others
    // wait for it and serve its file. A slow read holds the first inside the render while the rest arrive.
    [Fact]
    public async Task Concurrent_first_requests_for_one_picture_render_it_once()
    {
        var root = Path.Combine(Path.GetTempPath(), "marketplacehub-renditions", Guid.NewGuid().ToString("N"));
        try
        {
            var renditions = new ProductMediaRenditions(root);
            var (tenant, asset) = (Guid.NewGuid(), Guid.NewGuid());
            var source = IccJpeg(1200, 1800);
            var reads = 0;
            var release = new TaskCompletionSource();
            async Task<byte[]> Read(CancellationToken token) { Interlocked.Increment(ref reads); await release.Task.WaitAsync(token); return source; }
            var calls = Enumerable.Range(0, 6).Select(_ => Task.Run(() => renditions.TryEnsureMarketplaceAsync(tenant, asset, Read, CancellationToken.None))).ToArray();
            await Task.Delay(200);
            release.SetResult();
            Assert.All(await Task.WhenAll(calls), Assert.True);
            Assert.Equal(1, reads);
            Assert.True(renditions.HasMarketplace(tenant, asset));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }
}

[Collection("postgres-integration")]
public sealed class ProductMediaContentEndToEndTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    private async Task<(Guid AssetId, string Sha256)> SeedAsync(bool live, bool jpeg = false, byte[]? jpegBytes = null, byte[]? pngBytes = null)
    {
        var bytes = jpegBytes ?? pngBytes ?? ProductMediaRenditionTests.Png(1024, 1536);
        jpeg |= jpegBytes is not null;
        if (jpeg && jpegBytes is null)
        {
            using var picture = NetVips.Image.NewFromBuffer(bytes);
            bytes = picture.JpegsaveBuffer();
        }
        var (extension, mime) = jpeg ? ("jpg", "image/jpeg") : ("png", "image/png");
        var sha = Convert.ToHexString(SHA256.HashData(bytes));
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var storage = scope.ServiceProvider.GetRequiredService<IPrivateFileStorage>();
        var assetId = Guid.CreateVersion7();
        using var content = new MemoryStream(bytes);
        var stored = await storage.SaveAsync(fixture.TenantId, $"{assetId:N}.{extension}", mime, content, bytes.Length, CancellationToken.None);
        var now = DateTimeOffset.UtcNow;
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, Title = $"Görsel {assetId:N}", Description = "", VatRate = 10m, VatInclusion = "INCLUDED", DefaultListPrice = 0m, DefaultSalePrice = 0m, CreatedAt = now, UpdatedAt = now, Version = 1 };
        db.Products.Add(product);
        db.FileAssets.Add(new FileAsset { Id = assetId, TenantId = fixture.TenantId, Classification = "PRODUCT_MEDIA", RelativePath = stored, OriginalNameSafe = $"kapak.{extension}", MimeType = mime, SizeBytes = bytes.Length, Sha256 = sha, Status = "ACTIVE", CreatedAt = now });
        db.ProductMedia.Add(new ProductMedia { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, ProductId = product.Id, FileAssetId = assetId, MediaRole = "GALLERY", SortOrder = 0, Status = "ACTIVE" });
        if (live)
        {
            var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "STAGE", DisplayName = "Görsel", ExternalStoreId = $"s-{Guid.NewGuid():N}"[..12], Status = "ACTIVE", ApiVersion = "V1" };
            db.PlatformConnections.Add(connection);
            db.ChannelListingProfiles.Add(new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, ConnectionId = connection.Id, ProductId = product.Id, Enabled = true, DesiredStatus = "LIVE", ActualStatus = "LIVE" });
        }
        await db.SaveChangesAsync();
        return (assetId, sha);
    }

    private static HttpRequestMessage Get(string path, string? ifNoneMatch = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (ifNoneMatch is not null) request.Headers.IfNoneMatch.Add(new EntityTagHeaderValue(ifNoneMatch));
        return request;
    }

    [PostgreSqlFact]
    public async Task The_panel_gets_an_immutable_tagged_original_a_304_on_revalidation_and_webp_thumbnails_on_request()
    {
        var (assetId, sha) = await SeedAsync(live: false);
        var path = $"/api/v1/files/product-media/{assetId:D}/content";
        var (client, _, signIn) = await fixture.SignInAsync(MembershipRole.ReadOnly);
        using (client)
        using (signIn)
        {
            using (var original = await client.SendAsync(Get(path)))
            {
                Assert.Equal(HttpStatusCode.OK, original.StatusCode);
                Assert.Equal("image/png", original.Content.Headers.ContentType?.MediaType);
                Assert.Equal($"\"{sha}\"", original.Headers.ETag?.Tag);
                Assert.Equal(["immutable", "max-age=31536000", "private"], ProductMediaRenditionTests.CacheControl(original));
                Assert.Contains("sandbox", string.Join(";", original.Headers.GetValues("Content-Security-Policy")));
                Assert.Equal((1024, 1536), ProductMediaRenditionTests.Size(await original.Content.ReadAsByteArrayAsync()));
            }
            using (var revalidated = await client.SendAsync(Get(path, $"\"{sha}\"")))
            {
                Assert.Equal(HttpStatusCode.NotModified, revalidated.StatusCode);
                Assert.Equal($"\"{sha}\"", revalidated.Headers.ETag?.Tag);
                Assert.Empty(await revalidated.Content.ReadAsByteArrayAsync());
            }
            // Another picture's tag is not this one's.
            using (var stale = await client.SendAsync(Get(path, "\"0000\"")))
                Assert.Equal(HttpStatusCode.OK, stale.StatusCode);

            foreach (var (width, height) in new[] { (168, 252), (480, 720) })
            {
                using var thumbnail = await client.SendAsync(Get($"{path}?w={width}"));
                Assert.Equal(HttpStatusCode.OK, thumbnail.StatusCode);
                Assert.Equal("image/webp", thumbnail.Content.Headers.ContentType?.MediaType);
                Assert.Equal($"\"{sha}-w{width}\"", thumbnail.Headers.ETag?.Tag);
                Assert.Equal(["immutable", "max-age=31536000", "private"], ProductMediaRenditionTests.CacheControl(thumbnail));
                Assert.Equal((width, height, "webpload_buffer"), ProductMediaRenditionTests.Measure(await thumbnail.Content.ReadAsByteArrayAsync()));
                using var again = await client.SendAsync(Get($"{path}?w={width}", $"\"{sha}-w{width}\""));
                Assert.Equal(HttpStatusCode.NotModified, again.StatusCode);
            }
            // An unknown width is the original.
            using (var other = await client.SendAsync(Get($"{path}?w=999")))
            {
                Assert.Equal("image/png", other.Content.Headers.ContentType?.MediaType);
                Assert.Equal($"\"{sha}\"", other.Headers.ETag?.Tag);
            }
        }

        // Signed out, neither the picture nor a revalidation answers.
        using var anonymous = fixture.Host!.CreateClient();
        using (var refused = await anonymous.SendAsync(Get($"{path}?w=168", $"\"{sha}-w168\"")))
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
    }

    [PostgreSqlFact]
    public async Task Marketplaces_keep_getting_the_public_original_with_a_public_immutable_tag()
    {
        var (assetId, sha) = await SeedAsync(live: true);
        using var anonymous = fixture.Host!.CreateClient();
        var path = $"/api/v1/public/product-media/{assetId:D}/content";
        using (var original = await anonymous.SendAsync(Get($"{path}?w=168")))
        {
            Assert.Equal(HttpStatusCode.OK, original.StatusCode);
            Assert.Equal("image/png", original.Content.Headers.ContentType?.MediaType);
            Assert.Equal(["immutable", "max-age=31536000", "public"], ProductMediaRenditionTests.CacheControl(original));
            Assert.Equal($"\"{sha}\"", original.Headers.ETag?.Tag);
            Assert.Equal((1024, 1536), ProductMediaRenditionTests.Size(await original.Content.ReadAsByteArrayAsync()));
        }
        using (var revalidated = await anonymous.SendAsync(Get(path, $"\"{sha}\"")))
            Assert.Equal(HttpStatusCode.NotModified, revalidated.StatusCode);

        // A draft never sent is still not served, tag or not.
        var (draftId, draftSha) = await SeedAsync(live: false);
        using var hidden = await anonymous.SendAsync(Get($"/api/v1/public/product-media/{draftId:D}/content", $"\"{draftSha}\""));
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
    }

    // Live 13 Dec 2026: Hepsiburada refused the extensionless public address ("3. görsel için verilen linkte geçerli bir
    // görsel yer almalıdır") that answered HEAD with 405. The same picture answers HEAD like GET (no body) and is also
    // served under its file type (.../content.png here), with the same checks: a draft is refused on every address, and
    // the wrong type is not served.
    [PostgreSqlFact]
    public async Task The_public_picture_answers_HEAD_and_its_typed_address_with_the_same_bytes_and_checks()
    {
        var (assetId, sha) = await SeedAsync(live: true);
        using var anonymous = fixture.Host!.CreateClient();
        var bare = $"/api/v1/public/product-media/{assetId:D}/content";
        using var got = await anonymous.SendAsync(Get(bare));
        Assert.Equal(HttpStatusCode.OK, got.StatusCode);
        var bytes = await got.Content.ReadAsByteArrayAsync();

        foreach (var path in new[] { bare, bare + ".png" })
        {
            using (var head = await anonymous.SendAsync(new HttpRequestMessage(HttpMethod.Head, path)))
            {
                Assert.Equal(HttpStatusCode.OK, head.StatusCode);
                Assert.Equal("image/png", head.Content.Headers.ContentType?.MediaType);
                Assert.Equal(bytes.Length, head.Content.Headers.ContentLength);
                Assert.Equal($"\"{sha}\"", head.Headers.ETag?.Tag);
                Assert.Equal(["immutable", "max-age=31536000", "public"], ProductMediaRenditionTests.CacheControl(head));
                Assert.Equal("nosniff", ProductMediaRenditionTests.Header(head, "X-Content-Type-Options"));
                Assert.Empty(await head.Content.ReadAsByteArrayAsync());
            }
            using var typed = await anonymous.SendAsync(Get(path));
            Assert.Equal(HttpStatusCode.OK, typed.StatusCode);
            Assert.Equal("image/png", typed.Content.Headers.ContentType?.MediaType);
            Assert.Equal("nosniff", ProductMediaRenditionTests.Header(typed, "X-Content-Type-Options"));
            Assert.Equal(bytes, await typed.Content.ReadAsByteArrayAsync());
            using var revalidated = await anonymous.SendAsync(Get(path, $"\"{sha}\""));
            Assert.Equal(HttpStatusCode.NotModified, revalidated.StatusCode);
        }
        // A PNG is not served as a JPEG, nor under a type the endpoint does not know.
        foreach (var wrong in new[] { ".jpg", ".jpeg", ".gif", ".PNG.jpg", ".png/x" })
        {
            using var refused = await anonymous.SendAsync(Get(bare + wrong));
            Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        }

        // A draft never sent is refused on every address and method alike.
        var (draftId, _) = await SeedAsync(live: false);
        foreach (var path in new[] { $"/api/v1/public/product-media/{draftId:D}/content", $"/api/v1/public/product-media/{draftId:D}/content.png" })
            foreach (var method in new[] { HttpMethod.Get, HttpMethod.Head })
            {
                using var hidden = await anonymous.SendAsync(new HttpRequestMessage(method, path));
                Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
            }
        // A JPEG answers under .jpg (and HEAD), not under .png.
        var (jpegId, _) = await SeedAsync(live: true, jpeg: true);
        var jpegPath = $"/api/v1/public/product-media/{jpegId:D}/content";
        using (var bareJpeg = await anonymous.SendAsync(Get(jpegPath)))
        using (var typedJpeg = await anonymous.SendAsync(Get(jpegPath + ".jpg")))
        using (var headJpeg = await anonymous.SendAsync(new HttpRequestMessage(HttpMethod.Head, jpegPath + ".jpg")))
        using (var asPng = await anonymous.SendAsync(Get(jpegPath + ".png")))
        {
            Assert.Equal(HttpStatusCode.OK, typedJpeg.StatusCode);
            Assert.Equal("image/jpeg", typedJpeg.Content.Headers.ContentType?.MediaType);
            Assert.Equal(await bareJpeg.Content.ReadAsByteArrayAsync(), await typedJpeg.Content.ReadAsByteArrayAsync());
            Assert.Equal(HttpStatusCode.OK, headJpeg.StatusCode);
            Assert.Equal("image/jpeg", headJpeg.Content.Headers.ContentType?.MediaType);
            Assert.Equal(HttpStatusCode.NotFound, asPng.StatusCode);
        }
        // An unknown id too.
        using var unknown = await anonymous.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"/api/v1/public/product-media/{Guid.CreateVersion7():D}/content.jpg"));
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    // Live 13 Dec 2026: Hepsiburada fetched a 2400x3600 ICC JPEG whole under .../content.jpg and still refused it.
    // .../content-1800.jpg serves the plain JPEG copy (GET and HEAD, its own public immutable tag, 304), with the bare
    // address's check; the original addresses keep serving the original bytes.
    [PostgreSqlFact]
    public async Task Hepsiburadas_address_serves_the_plain_1800_px_JPEG_copy_and_the_old_addresses_stay_the_original()
    {
        var original = ProductMediaRenditionTests.IccJpeg(2400, 3600);
        var (assetId, sha) = await SeedAsync(live: true, jpegBytes: original);
        using var anonymous = fixture.Host!.CreateClient();
        var bare = $"/api/v1/public/product-media/{assetId:D}/content";
        var copyPath = $"/api/v1/public/product-media/{assetId:D}/content-1800.jpg";
        // The tag carries the render version, so a later render is a new tag.
        var tag = $"\"{sha}-m1800v1\"";

        using (var head = await anonymous.SendAsync(new HttpRequestMessage(HttpMethod.Head, copyPath)))
        {
            Assert.Equal(HttpStatusCode.OK, head.StatusCode);
            Assert.Equal("image/jpeg", head.Content.Headers.ContentType?.MediaType);
            Assert.Equal(tag, head.Headers.ETag?.Tag);
            Assert.Empty(await head.Content.ReadAsByteArrayAsync());
        }
        byte[] copy;
        using (var got = await anonymous.SendAsync(Get(copyPath)))
        {
            Assert.Equal(HttpStatusCode.OK, got.StatusCode);
            Assert.Equal("image/jpeg", got.Content.Headers.ContentType?.MediaType);
            Assert.Equal(tag, got.Headers.ETag?.Tag);
            Assert.Equal(["immutable", "max-age=31536000", "public"], ProductMediaRenditionTests.CacheControl(got));
            Assert.Equal("nosniff", ProductMediaRenditionTests.Header(got, "X-Content-Type-Options"));
            copy = await got.Content.ReadAsByteArrayAsync();
        }
        Assert.Equal((1200, 1800, "jpegload_buffer"), ProductMediaRenditionTests.Measure(copy));
        Assert.DoesNotContain((byte)0xE2, ProductMediaRenditionTests.JpegMarkers(copy));
        Assert.DoesNotContain((byte)0xE1, ProductMediaRenditionTests.JpegMarkers(copy));
        using (var headAgain = await anonymous.SendAsync(new HttpRequestMessage(HttpMethod.Head, copyPath)))
            Assert.Equal(copy.Length, headAgain.Content.Headers.ContentLength);
        using (var revalidated = await anonymous.SendAsync(Get(copyPath, tag)))
            Assert.Equal(HttpStatusCode.NotModified, revalidated.StatusCode);
        // The original's tag is not the copy's.
        using (var stale = await anonymous.SendAsync(Get(copyPath, $"\"{sha}\"")))
            Assert.Equal(HttpStatusCode.OK, stale.StatusCode);
        // Nor is the tag of the render before the version.
        using (var unversioned = await anonymous.SendAsync(Get(copyPath, $"\"{sha}-m1800\"")))
            Assert.Equal(HttpStatusCode.OK, unversioned.StatusCode);

        foreach (var path in new[] { bare, bare + ".jpg" })
        {
            using var unchanged = await anonymous.SendAsync(Get(path));
            Assert.Equal(HttpStatusCode.OK, unchanged.StatusCode);
            Assert.Equal($"\"{sha}\"", unchanged.Headers.ETag?.Tag);
            Assert.Equal(original, await unchanged.Content.ReadAsByteArrayAsync());
        }

        // A PNG gets a JPEG copy too; a draft never sent and an unknown id are refused.
        var (pngId, _) = await SeedAsync(live: true);
        using (var png = await anonymous.SendAsync(Get($"/api/v1/public/product-media/{pngId:D}/content-1800.jpg")))
        {
            Assert.Equal(HttpStatusCode.OK, png.StatusCode);
            Assert.Equal((1024, 1536, "jpegload_buffer"), ProductMediaRenditionTests.Measure(await png.Content.ReadAsByteArrayAsync()));
        }
        var (draftId, _) = await SeedAsync(live: false, jpegBytes: ProductMediaRenditionTests.IccJpeg(400, 600));
        foreach (var id in new[] { draftId, Guid.CreateVersion7() })
            foreach (var method in new[] { HttpMethod.Get, HttpMethod.Head })
            {
                using var hidden = await anonymous.SendAsync(new HttpRequestMessage(method, $"/api/v1/public/product-media/{id:D}/content-1800.jpg"));
                Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
            }
    }

    [PostgreSqlFact]
    public async Task An_upload_stores_its_thumbnails_with_the_original()
    {
        var productId = Guid.CreateVersion7();
        await using (var scope = fixture.Host!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = DateTimeOffset.UtcNow;
            db.Products.Add(new Product { Id = productId, TenantId = fixture.TenantId, Title = $"Yükleme {productId:N}", Description = "", VatRate = 10m, VatInclusion = "INCLUDED", DefaultListPrice = 0m, DefaultSalePrice = 0m, CreatedAt = now, UpdatedAt = now, Version = 1 });
            await db.SaveChangesAsync();
        }
        var (admin, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Administrator);
        using (admin)
        using (signIn)
        {
            using var form = new MultipartFormDataContent();
            var file = new ByteArrayContent(ProductMediaRenditionTests.Png(1200, 1800));
            file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            form.Add(file, "file", "kapak.png");
            form.Add(new StringContent(productId.ToString("D")), "productId");
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/files/product-media") { Content = form };
            request.Headers.Add("X-CSRF-TOKEN", csrf);
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
            using var uploaded = await admin.SendAsync(request);
            Assert.Equal(HttpStatusCode.Created, uploaded.StatusCode);
            var assetId = (await uploaded.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("fileAssetId").GetGuid();
            var renditions = fixture.Host.Services.GetRequiredService<ProductMediaRenditions>();
            Assert.True(renditions.HasAll(fixture.TenantId, assetId));
            // Hepsiburada's copy is made with them, so its first fetch does not wait for a render.
            Assert.True(renditions.HasMarketplace(fixture.TenantId, assetId));
        }
    }

    [PostgreSqlFact]
    public async Task The_backfill_gives_stored_photos_their_thumbnails_once()
    {
        var (assetId, _) = await SeedAsync(live: false);
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var storage = scope.ServiceProvider.GetRequiredService<IPrivateFileStorage>();
        var renditions = scope.ServiceProvider.GetRequiredService<ProductMediaRenditions>();
        renditions.Delete(fixture.TenantId, assetId);

        var first = await ProductMediaRenditionBackfill.RunAsync(db, storage, renditions, TimeSpan.Zero, TimeProvider.System, CancellationToken.None);
        Assert.True(first.Generated >= 1);
        Assert.True(renditions.HasAll(fixture.TenantId, assetId));
        await using var copy = renditions.TryOpen(fixture.TenantId, assetId, 168)!;
        var written = File.GetLastWriteTimeUtc(((FileStream)copy).Name);

        Assert.True(renditions.HasMarketplace(fixture.TenantId, assetId));

        var second = await ProductMediaRenditionBackfill.RunAsync(db, storage, renditions, TimeSpan.Zero, TimeProvider.System, CancellationToken.None);
        Assert.Equal(0, second.Generated);
        Assert.Equal(first.Checked, second.Checked);
        Assert.Equal(written, File.GetLastWriteTimeUtc(((FileStream)copy).Name));
    }

    [PostgreSqlFact]
    public async Task The_backfill_goes_on_after_a_picture_over_the_pixel_limit()
    {
        var (older, _) = await SeedAsync(live: false);
        var (large, _) = await SeedAsync(live: false, pngBytes: ProductMediaRenditionTests.PngHeader(10000, 6000));
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var renditions = scope.ServiceProvider.GetRequiredService<ProductMediaRenditions>();

        var outcome = await ProductMediaRenditionBackfill.RunAsync(db, scope.ServiceProvider.GetRequiredService<IPrivateFileStorage>(), renditions, TimeSpan.Zero, TimeProvider.System, CancellationToken.None);

        Assert.True(outcome.Failed >= 1);
        Assert.False(renditions.HasMarketplace(fixture.TenantId, large));
        Assert.True(renditions.HasAll(fixture.TenantId, older));
        Assert.True(renditions.HasMarketplace(fixture.TenantId, older));
    }

    // A picture stored before the marketplace copy existed has its thumbnails only: the fill gives it the copy and leaves
    // the thumbnails as they were.
    [PostgreSqlFact]
    public async Task The_backfill_gives_a_photo_with_thumbnails_its_marketplace_copy()
    {
        var (assetId, _) = await SeedAsync(live: false, jpegBytes: ProductMediaRenditionTests.IccJpeg(2400, 3600));
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var storage = scope.ServiceProvider.GetRequiredService<IPrivateFileStorage>();
        var renditions = scope.ServiceProvider.GetRequiredService<ProductMediaRenditions>();
        renditions.Delete(fixture.TenantId, assetId);
        Assert.True(await renditions.TryEnsureAsync(fixture.TenantId, assetId, _ => Task.FromResult(ProductMediaRenditionTests.IccJpeg(2400, 3600)), CancellationToken.None));
        Assert.False(renditions.HasMarketplace(fixture.TenantId, assetId));
        DateTime ThumbnailWritten() { using var thumbnail = (FileStream)renditions.TryOpen(fixture.TenantId, assetId, 168)!; return File.GetLastWriteTimeUtc(thumbnail.Name); }
        var written = ThumbnailWritten();

        var outcome = await ProductMediaRenditionBackfill.RunAsync(db, storage, renditions, TimeSpan.Zero, TimeProvider.System, CancellationToken.None);
        Assert.True(outcome.Generated >= 1);
        Assert.True(renditions.HasMarketplace(fixture.TenantId, assetId));
        Assert.Equal(written, ThumbnailWritten());
        using var copy = renditions.TryOpenMarketplace(fixture.TenantId, assetId)!;
        using var buffer = new MemoryStream();
        await copy.CopyToAsync(buffer);
        Assert.Equal((1200, 1800), ProductMediaRenditionTests.Size(buffer.ToArray()));
    }
}
