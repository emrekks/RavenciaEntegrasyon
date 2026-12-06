using System.Net;
using System.Net.Http.Headers;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Files;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The picture archive, phase 1 (6 Dec 2026): what it asks the CDN for, how each answer is classified, when a picture is
// tried again, when its source counts as gone, that an archived original is never overwritten with other bytes, and where
// the jobs run. The database side is in ProductMediaArchivePostgreSqlTests.
public sealed class ProductMediaArchiveTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    internal static byte[] Jpeg(int width, int height, byte seed = 1) =>
    [
        0xFF, 0xD8,
        // APP0 (JFIF), 16 bytes long.
        0xFF, 0xE0, 0x00, 0x10, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0x00, 0x01, 0x01, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00,
        // SOF0: length 11, precision 8, height, width, 1 component.
        0xFF, 0xC0, 0x00, 0x0B, 0x08, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, 0x01, 0x01, 0x11, 0x00,
        0xFF, 0xDA, seed, seed, 0xFF, 0xD9
    ];

    [Fact]
    public void TheArchive_AsksForTheOriginal_NeverForAConvertedCopy()
    {
        // The CDN answers WebP to an Accept that allows it (a re-encoded copy); the archive must hold the JPEG/PNG original.
        Assert.Equal("image/jpeg,image/png", ProductMediaArchivePolicy.Accept);
        Assert.DoesNotContain("webp", ProductMediaArchivePolicy.Accept, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("avif", ProductMediaArchivePolicy.Accept, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("*", ProductMediaArchivePolicy.Accept, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(403, ProductMediaArchivePolicy.SourceNotFound)]
    [InlineData(404, ProductMediaArchivePolicy.SourceNotFound)]
    [InlineData(410, ProductMediaArchivePolicy.SourceNotFound)]
    [InlineData(429, ProductMediaArchivePolicy.RateLimited)]
    [InlineData(500, ProductMediaArchivePolicy.SourceError)]
    [InlineData(503, ProductMediaArchivePolicy.SourceError)]
    [InlineData(408, ProductMediaArchivePolicy.Network)]
    [InlineData(400, ProductMediaArchivePolicy.UnexpectedAnswer)]
    public void HttpAnswers_AreClassified(int status, string reason) =>
        Assert.Equal(reason, ProductMediaArchivePolicy.FailureReason(new ImageFetch(ImageFetchStatus.HttpError, status, null, null, null, null, null)));

    [Fact]
    public void ReadsThatGaveAPicture_AreNoFailure_AndTheOthersSayWhy()
    {
        Assert.Null(ProductMediaArchivePolicy.FailureReason(new ImageFetch(ImageFetchStatus.Ok, 200, [1], "image/jpeg", null, null, null)));
        Assert.Null(ProductMediaArchivePolicy.FailureReason(new ImageFetch(ImageFetchStatus.NotModified, 304, null, null, null, null, null)));
        Assert.Equal(ProductMediaArchivePolicy.NotAnImage, ProductMediaArchivePolicy.FailureReason(ImageFetch.Failed(ImageFetchStatus.NotAnImage, 200)));
        Assert.Equal(ProductMediaArchivePolicy.TooLarge, ProductMediaArchivePolicy.FailureReason(ImageFetch.Failed(ImageFetchStatus.TooLarge, 200)));
        Assert.Equal(ProductMediaArchivePolicy.InvalidAddress, ProductMediaArchivePolicy.FailureReason(ImageFetch.Failed(ImageFetchStatus.InvalidAddress)));
        Assert.Equal(ProductMediaArchivePolicy.TooManyRedirects, ProductMediaArchivePolicy.FailureReason(ImageFetch.Failed(ImageFetchStatus.TooManyRedirects)));
        Assert.Equal(ProductMediaArchivePolicy.RefusedAddress, ProductMediaArchivePolicy.ReasonFor(new HttpRequestException("x", new HttpRequestException("cdn.example.com genel internette olmayan bir adrese çözülüyor."))));
        Assert.Equal(ProductMediaArchivePolicy.Network, ProductMediaArchivePolicy.ReasonFor(new TaskCanceledException("timeout")));
    }

    [Fact]
    public void TransientFailures_AreRetried_15m_1h_4h_12h_ThenDaily_AndNeverGivenUp()
    {
        TimeSpan[] expected = [TimeSpan.FromMinutes(15), TimeSpan.FromHours(1), TimeSpan.FromHours(4), TimeSpan.FromHours(12), TimeSpan.FromHours(24), TimeSpan.FromHours(24)];
        for (var previous = 0; previous < expected.Length; previous++)
        {
            var failure = ProductMediaArchivePolicy.OnFailure(previous, ProductMediaArchivePolicy.SourceError, Now);
            Assert.Equal(FileAssetArchiveStatus.Failed, failure.Status);
            Assert.Equal(previous + 1, failure.AttemptCount);
            Assert.Equal(Now + expected[previous], failure.NextAttemptAt);
        }
        // Forty failures later it is still tried once a day.
        Assert.Equal(Now + TimeSpan.FromHours(24), ProductMediaArchivePolicy.OnFailure(40, ProductMediaArchivePolicy.Network, Now).NextAttemptAt);
    }

    [Fact]
    public void NotFound_ThreeTimes_IsSourceGone()
    {
        var first = ProductMediaArchivePolicy.OnFailure(0, ProductMediaArchivePolicy.SourceNotFound, Now);
        Assert.Equal((FileAssetArchiveStatus.Failed, Now + TimeSpan.FromHours(1)), (first.Status, first.NextAttemptAt));
        var second = ProductMediaArchivePolicy.OnFailure(1, ProductMediaArchivePolicy.SourceNotFound, Now);
        Assert.Equal((FileAssetArchiveStatus.Failed, Now + TimeSpan.FromHours(6)), (second.Status, second.NextAttemptAt));
        var third = ProductMediaArchivePolicy.OnFailure(2, ProductMediaArchivePolicy.SourceNotFound, Now);
        Assert.Equal((FileAssetArchiveStatus.SourceGone, (DateTimeOffset?)null, 3), (third.Status, third.NextAttemptAt, third.AttemptCount));
    }

    [Theory]
    [InlineData(ProductMediaArchivePolicy.InvalidAddress)]
    [InlineData(ProductMediaArchivePolicy.RefusedAddress)]
    public void AnAddressThatCanNeverBeRead_StaysFailed_WithoutRetry(string reason)
    {
        var failure = ProductMediaArchivePolicy.OnFailure(0, reason, Now);
        Assert.Equal((FileAssetArchiveStatus.Failed, reason, (DateTimeOffset?)null), (failure.Status, failure.Reason, failure.NextAttemptAt));
    }

    [Fact]
    public void AnArchivedOriginal_IsNeverOverwrittenWithOtherBytes()
    {
        var head = new FileAssetArchive { Status = FileAssetArchiveStatus.Archived, SourceUrl = "https://cdn.example.com/a.jpg", Sha256 = "aa" };
        Assert.Equal(ProductMediaArchivePolicy.StoreDecision.NewOriginal, ProductMediaArchivePolicy.Decide(null, "aa"));
        Assert.Equal(ProductMediaArchivePolicy.StoreDecision.NewOriginal, ProductMediaArchivePolicy.Decide(new FileAssetArchive { Status = FileAssetArchiveStatus.Failed, SourceUrl = "x" }, "aa"));
        Assert.Equal(ProductMediaArchivePolicy.StoreDecision.SameBytes, ProductMediaArchivePolicy.Decide(head, "AA"));
        Assert.Equal(ProductMediaArchivePolicy.StoreDecision.NewVersion, ProductMediaArchivePolicy.Decide(head, "bb"));
        head.Status = FileAssetArchiveStatus.Damaged;
        Assert.Equal(ProductMediaArchivePolicy.StoreDecision.RepairDamaged, ProductMediaArchivePolicy.Decide(head, "aa"));
        Assert.Equal(ProductMediaArchivePolicy.StoreDecision.NewVersion, ProductMediaArchivePolicy.Decide(head, "bb"));
    }

    [Fact]
    public void WhatIsDue_NoRecord_ADueRetry_ADamagedCopy()
    {
        Assert.True(ProductMediaArchivePolicy.IsDue(null, Now));
        Assert.True(ProductMediaArchivePolicy.IsDue(new FileAssetArchive { Status = FileAssetArchiveStatus.Failed, SourceUrl = "x", NextAttemptAt = Now }, Now));
        Assert.False(ProductMediaArchivePolicy.IsDue(new FileAssetArchive { Status = FileAssetArchiveStatus.Failed, SourceUrl = "x", NextAttemptAt = Now.AddMinutes(1) }, Now));
        Assert.False(ProductMediaArchivePolicy.IsDue(new FileAssetArchive { Status = FileAssetArchiveStatus.Failed, SourceUrl = "x", NextAttemptAt = null }, Now));
        Assert.True(ProductMediaArchivePolicy.IsDue(new FileAssetArchive { Status = FileAssetArchiveStatus.Damaged, SourceUrl = "x", NextAttemptAt = Now.AddMinutes(-1) }, Now));
        Assert.False(ProductMediaArchivePolicy.IsDue(new FileAssetArchive { Status = FileAssetArchiveStatus.Archived, SourceUrl = "x" }, Now));
        Assert.False(ProductMediaArchivePolicy.IsDue(new FileAssetArchive { Status = FileAssetArchiveStatus.SourceGone, SourceUrl = "x" }, Now));
    }

    [Fact]
    public void PixelSizes_AreReadFromTheHeader()
    {
        Assert.Equal((1200, 1800), ImageDimensions.TryRead(Jpeg(1200, 1800)));
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R', 0, 0, 0x03, 0x20, 0, 0, 0x04, 0xB0, 8, 6, 0, 0, 0];
        Assert.Equal((800, 1200), ImageDimensions.TryRead(png));
        Assert.Equal((10, 20), ImageDimensions.TryRead("GIF89a"u8.ToArray().Concat(new byte[] { 10, 0, 20, 0, 0, 0 }).ToArray()));
        var vp8x = new byte[30];
        "RIFF"u8.CopyTo(vp8x); "WEBP"u8.CopyTo(vp8x.AsSpan(8)); "VP8X"u8.CopyTo(vp8x.AsSpan(12));
        vp8x[24] = 0xFF; vp8x[25] = 0x01; vp8x[27] = 0x0F;
        Assert.Equal((512, 16), ImageDimensions.TryRead(vp8x));
        Assert.Null(ImageDimensions.TryRead("<html></html>"u8));
        Assert.Null(ImageDimensions.TryRead(Jpeg(1200, 1800).AsSpan(0, 24)));
    }

    [Fact]
    public async Task TheStore_WritesOnceUnderTheHashName_RepairsADamagedCopy_AndStaysInsideTheTenant()
    {
        var root = Path.Combine(Path.GetTempPath(), "media-archive-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ProductMediaArchiveStore(root);
            var tenant = Guid.NewGuid();
            var asset = Guid.NewGuid();
            var bytes = Jpeg(10, 10);
            var sha = ProductMediaArchiveStore.Sha256Of(bytes);
            var path = ProductMediaArchiveStore.RelativePath(tenant, asset, sha, "image/jpeg");
            Assert.Equal($"{tenant:N}/media-archive/{asset:N}-{sha}.jpg", path);

            Assert.Equal(ProductMediaArchiveStore.Check.Missing, await store.CheckAsync(tenant, path, bytes.Length, sha, CancellationToken.None));
            await store.WriteAsync(tenant, path, bytes, CancellationToken.None);
            Assert.Equal(ProductMediaArchiveStore.Check.Ok, await store.CheckAsync(tenant, path, bytes.Length, sha, CancellationToken.None));
            var written = File.GetLastWriteTimeUtc(Path.Combine(root, path));
            // The same bytes again: the file is left as it is.
            await store.WriteAsync(tenant, path, bytes, CancellationToken.None);
            Assert.Equal(written, File.GetLastWriteTimeUtc(Path.Combine(root, path)));
            // Other bytes can never be written under this name.
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.WriteAsync(tenant, path, Jpeg(10, 10, seed: 2), CancellationToken.None));
            Assert.Equal(ProductMediaArchiveStore.Check.Ok, await store.CheckAsync(tenant, path, bytes.Length, sha, CancellationToken.None));

            // A damaged copy (same size, other bytes) is found and restored with the original bytes.
            var damaged = (byte[])bytes.Clone();
            damaged[^3] ^= 0xFF;
            await File.WriteAllBytesAsync(Path.Combine(root, path), damaged);
            Assert.Equal(ProductMediaArchiveStore.Check.HashMismatch, await store.CheckAsync(tenant, path, bytes.Length, sha, CancellationToken.None));
            await File.WriteAllBytesAsync(Path.Combine(root, path), bytes[..5]);
            Assert.Equal(ProductMediaArchiveStore.Check.SizeMismatch, await store.CheckAsync(tenant, path, bytes.Length, sha, CancellationToken.None));
            await store.WriteAsync(tenant, path, bytes, CancellationToken.None);
            Assert.Equal(ProductMediaArchiveStore.Check.Ok, await store.CheckAsync(tenant, path, bytes.Length, sha, CancellationToken.None));
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(Path.Combine(root, path))!, "*.tmp"));

            // Another tenant's file or a path out of the archive folder is refused.
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.CheckAsync(Guid.NewGuid(), path, bytes.Length, sha, CancellationToken.None));
            Assert.Throws<UnauthorizedAccessException>(() => store.Delete(tenant, $"{tenant:N}/media-archive/../../{Guid.NewGuid():N}/x.jpg"));
            Assert.True(store.Delete(tenant, path));
            Assert.False(store.Delete(tenant, path));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task TheRead_SendsTheOriginalsAccept_AsStored_AndConditionally()
    {
        var jpeg = Jpeg(4, 6);
        var handler = new Answers(request =>
        {
            var answer = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(jpeg) };
            answer.Content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            answer.Headers.ETag = new EntityTagHeaderValue("\"6abe\"");
            answer.Content.Headers.LastModified = new DateTimeOffset(2026, 11, 26, 14, 50, 20, TimeSpan.Zero);
            return answer;
        });
        using var client = new HttpClient(handler);
        var fetch = await PublicNetwork.FetchImageAsync(client, new Uri("https://cdn.example.com/a.jpg"), 1024, ProductMediaArchivePolicy.Accept, null, null, CancellationToken.None);
        Assert.Equal(ImageFetchStatus.Ok, fetch.Status);
        Assert.Equal(jpeg, fetch.Bytes);
        Assert.Equal(("image/jpeg", "\"6abe\""), (fetch.MimeType, fetch.ETag));
        Assert.Equal(new DateTimeOffset(2026, 11, 26, 14, 50, 20, TimeSpan.Zero), fetch.LastModified);
        var sent = Assert.Single(handler.Requests);
        Assert.Equal("image/jpeg,image/png", string.Join(",", sent.Headers.GetValues("Accept")));
        Assert.Equal("identity", string.Join(",", sent.Headers.GetValues("Accept-Encoding")));
        Assert.False(sent.Headers.Contains("If-None-Match"));

        var notModified = new Answers(request => new HttpResponseMessage(HttpStatusCode.NotModified));
        using var conditional = new HttpClient(notModified);
        Assert.Equal(ImageFetchStatus.NotModified, (await PublicNetwork.FetchImageAsync(conditional, new Uri("https://cdn.example.com/a.jpg"), 1024, ProductMediaArchivePolicy.Accept, "\"6abe\"", null, CancellationToken.None)).Status);
        Assert.Equal("\"6abe\"", string.Join(",", Assert.Single(notModified.Requests).Headers.GetValues("If-None-Match")));
    }

    [Fact]
    public async Task TheRead_SaysWhyItFailed()
    {
        async Task<ImageFetch> Read(Func<HttpRequestMessage, HttpResponseMessage> answer, string address = "https://cdn.example.com/a.jpg", long max = 1024)
        {
            using var client = new HttpClient(new Answers(answer));
            return await PublicNetwork.FetchImageAsync(client, new Uri(address), max, ProductMediaArchivePolicy.Accept, null, null, CancellationToken.None);
        }
        // S3-style "no such object".
        var missing = await Read(_ => new HttpResponseMessage(HttpStatusCode.Forbidden));
        Assert.Equal((ImageFetchStatus.HttpError, 403), (missing.Status, missing.HttpStatus));
        var limited = await Read(_ => { var answer = new HttpResponseMessage((HttpStatusCode)429); answer.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(30)); return answer; });
        Assert.Equal((ImageFetchStatus.HttpError, (TimeSpan?)TimeSpan.FromSeconds(30)), (limited.Status, limited.RetryAfter));
        Assert.Equal(ImageFetchStatus.NotAnImage, (await Read(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>error</html>") })).Status);
        Assert.Equal(ImageFetchStatus.TooLarge, (await Read(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Jpeg(4, 4)) }, max: 8)).Status);
        Assert.Equal(ImageFetchStatus.InvalidAddress, (await Read(_ => throw new InvalidOperationException("never sent"), address: "http://cdn.example.com/a.jpg")).Status);
        // A redirect to plain http is refused; an endless redirect stops.
        Assert.Equal(ImageFetchStatus.InvalidAddress, (await Read(_ => { var answer = new HttpResponseMessage(HttpStatusCode.Found); answer.Headers.Location = new Uri("http://cdn.example.com/b.jpg"); return answer; })).Status);
        Assert.Equal(ImageFetchStatus.TooManyRedirects, (await Read(_ => { var answer = new HttpResponseMessage(HttpStatusCode.Found); answer.Headers.Location = new Uri("https://cdn.example.com/b.jpg"); return answer; })).Status);
    }

    [Fact]
    public void TheJobs_RunInTheCatalogLane_NeverBesideOrderReads()
    {
        foreach (var jobType in JobTypeRegistry.ProductMediaArchiveJobTypes)
        {
            var priority = MarketplaceHub.Application.JobPriorityPolicy.For(jobType, userInitiated: false);
            Assert.Equal(MarketplaceHub.Application.JobPriorityPolicy.Recovery, priority);
            Assert.Equal(DispatcherLanes.Catalog, DispatcherLanes.LaneFor(jobType, priority));
            Assert.Equal("product-catalog", WorkerLanes.LaneFor(jobType, priority));
            Assert.False(JobTypeRegistry.IsShutdownProtected(jobType));
        }
        Assert.Equal("Görsel Arşivi", MarketplaceHub.Application.JobFailureAlertPolicy.JobName(MarketplaceHub.Application.ProductMediaJobTypes.Archive));
        Assert.Equal("Görsel Arşivi Denetimi", MarketplaceHub.Application.JobFailureAlertPolicy.JobName(MarketplaceHub.Application.ProductMediaJobTypes.Verify));
    }

    [Fact]
    public void TheArchive_IsOff_UntilSwitchedOn()
    {
        Assert.False(ProductMediaArchiveOptions.From(new ConfigurationBuilder().Build()).Enabled);
        var on = ProductMediaArchiveOptions.From(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ProductMediaArchive:Enabled"] = "true", ["ProductMediaArchive:PaceMilliseconds"] = "10" }).Build());
        Assert.True(on.Enabled);
        // Never faster than four reads a second, whatever the setting says.
        Assert.Equal(TimeSpan.FromMilliseconds(250), on.Pace);
    }

    private sealed class Answers(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(answer(request));
        }
    }
}
