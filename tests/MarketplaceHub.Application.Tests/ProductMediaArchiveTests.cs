using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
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
    [InlineData(404, ProductMediaArchivePolicy.SourceNotFound)]
    [InlineData(410, ProductMediaArchivePolicy.SourceNotFound)]
    [InlineData(403, ProductMediaArchivePolicy.SourceForbidden)]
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
        // The refusal is recognised by its type (wrapped as the HTTP stack wraps a connect failure), not by its text.
        Assert.Equal(ProductMediaArchivePolicy.RefusedAddress, ProductMediaArchivePolicy.ReasonFor(new HttpRequestException("x", new PublicNetworkRefusedException("cdn.example.com"))));
        Assert.Equal(ProductMediaArchivePolicy.Network, ProductMediaArchivePolicy.ReasonFor(new HttpRequestException("genel internette olmayan, but only a message")));
        Assert.Equal(ProductMediaArchivePolicy.Network, ProductMediaArchivePolicy.ReasonFor(new TaskCanceledException("timeout")));
        Assert.Equal(ProductMediaArchivePolicy.UnexpectedAnswer, ProductMediaArchivePolicy.ReasonFor(new UriFormatException("bad Location")));
    }

    [Fact]
    public void TransientFailures_AreRetried_15m_1h_4h_12h_ThenDaily_AndNeverGivenUp()
    {
        TimeSpan[] expected = [TimeSpan.FromMinutes(15), TimeSpan.FromHours(1), TimeSpan.FromHours(4), TimeSpan.FromHours(12), TimeSpan.FromHours(24), TimeSpan.FromHours(24)];
        for (var previous = 0; previous < expected.Length; previous++)
        {
            var failure = ProductMediaArchivePolicy.OnFailure(previous, previous == 0 ? null : ProductMediaArchivePolicy.SourceError, ProductMediaArchivePolicy.SourceError, Now);
            Assert.Equal(FileAssetArchiveStatus.Failed, failure.Status);
            Assert.Equal(previous + 1, failure.AttemptCount);
            Assert.Equal(Now + expected[previous], failure.NextAttemptAt);
        }
        // Forty failures later it is still tried once a day.
        Assert.Equal(Now + TimeSpan.FromHours(24), ProductMediaArchivePolicy.OnFailure(40, ProductMediaArchivePolicy.Network, ProductMediaArchivePolicy.Network, Now).NextAttemptAt);
        // Another reason starts the count again.
        Assert.Equal(1, ProductMediaArchivePolicy.OnFailure(7, ProductMediaArchivePolicy.Network, ProductMediaArchivePolicy.SourceError, Now).AttemptCount);
    }

    [Fact]
    public void NotFound_ThreeTimesInARow_IsSourceGone_AskedAgainWeekly()
    {
        var first = ProductMediaArchivePolicy.OnFailure(0, null, ProductMediaArchivePolicy.SourceNotFound, Now);
        Assert.Equal((FileAssetArchiveStatus.Failed, Now + TimeSpan.FromHours(1)), (first.Status, first.NextAttemptAt));
        var second = ProductMediaArchivePolicy.OnFailure(1, ProductMediaArchivePolicy.SourceNotFound, ProductMediaArchivePolicy.SourceNotFound, Now);
        Assert.Equal((FileAssetArchiveStatus.Failed, Now + TimeSpan.FromHours(6)), (second.Status, second.NextAttemptAt));
        var third = ProductMediaArchivePolicy.OnFailure(2, ProductMediaArchivePolicy.SourceNotFound, ProductMediaArchivePolicy.SourceNotFound, Now);
        Assert.Equal((FileAssetArchiveStatus.SourceGone, (DateTimeOffset?)(Now + TimeSpan.FromDays(7)), 3), (third.Status, third.NextAttemptAt, third.AttemptCount));
        // Not in a row: a network failure in between starts the count again.
        var interrupted = ProductMediaArchivePolicy.OnFailure(1, ProductMediaArchivePolicy.Network, ProductMediaArchivePolicy.SourceNotFound, Now);
        Assert.Equal((FileAssetArchiveStatus.Failed, 1), (interrupted.Status, interrupted.AttemptCount));
    }

    [Fact]
    public void Forbidden_NeverMakesAPictureGone()
    {
        var failure = ProductMediaArchivePolicy.OnFailure(0, null, ProductMediaArchivePolicy.SourceForbidden, Now);
        for (var attempt = 1; attempt < 30; attempt++)
            failure = ProductMediaArchivePolicy.OnFailure(failure.AttemptCount, failure.Reason, ProductMediaArchivePolicy.SourceForbidden, Now);
        Assert.Equal((FileAssetArchiveStatus.Failed, ProductMediaArchivePolicy.SourceForbiddenPersistent, (DateTimeOffset?)(Now + TimeSpan.FromDays(7))), (failure.Status, failure.Reason, failure.NextAttemptAt));
        Assert.False(ProductMediaArchivePolicy.IsTransient(ProductMediaArchivePolicy.SourceForbidden));
    }

    [Fact]
    public void AWeekOf403s_IsSourceForbiddenPersistent_CountedOnItsOwn_AndAskedWeekly()
    {
        var failure = ProductMediaArchivePolicy.OnFailure(0, null, ProductMediaArchivePolicy.SourceForbidden, Now);
        for (var attempt = 2; attempt < ProductMediaArchivePolicy.ForbiddenPersistentAfter; attempt++)
            failure = ProductMediaArchivePolicy.OnFailure(failure.AttemptCount, failure.Reason, ProductMediaArchivePolicy.SourceForbidden, Now);
        Assert.Equal(ProductMediaArchivePolicy.SourceForbidden, failure.Reason);
        failure = ProductMediaArchivePolicy.OnFailure(failure.AttemptCount, failure.Reason, ProductMediaArchivePolicy.SourceForbidden, Now);
        Assert.Equal((FileAssetArchiveStatus.Failed, ProductMediaArchivePolicy.SourceForbiddenPersistent, (DateTimeOffset?)(Now + TimeSpan.FromDays(7))), (failure.Status, failure.Reason, failure.NextAttemptAt));
        // Still 403 a week later: it stays persistent (the count goes on), never "gone".
        var later = ProductMediaArchivePolicy.OnFailure(failure.AttemptCount, failure.Reason, ProductMediaArchivePolicy.SourceForbidden, Now);
        Assert.Equal((ProductMediaArchivePolicy.SourceForbiddenPersistent, ProductMediaArchivePolicy.ForbiddenPersistentAfter + 1), (later.Reason, later.AttemptCount));
    }

    [Theory]
    [InlineData(ProductMediaArchivePolicy.InvalidAddress)]
    [InlineData(ProductMediaArchivePolicy.RefusedAddress)]
    public void AnAddressThatCanNeverBeRead_StaysFailed_WithoutRetry(string reason)
    {
        var failure = ProductMediaArchivePolicy.OnFailure(0, null, reason, Now);
        Assert.Equal((FileAssetArchiveStatus.Failed, reason, (DateTimeOffset?)null), (failure.Status, failure.Reason, failure.NextAttemptAt));
    }

    [Fact]
    public void AnArchivedOriginal_IsNeverOverwrittenWithOtherBytes()
    {
        var head = new FileAssetArchive { Status = FileAssetArchiveStatus.Archived, SourceUrl = "https://cdn.example.com/a.jpg", Sha256 = "aa", SourceETag = "\"e1\"" };
        Assert.Equal(ProductMediaArchivePolicy.StoreDecision.NewOriginal, ProductMediaArchivePolicy.Decide(null, "aa"));
        Assert.Equal(ProductMediaArchivePolicy.StoreDecision.NewOriginal, ProductMediaArchivePolicy.Decide(new FileAssetArchive { Status = FileAssetArchiveStatus.Failed, SourceUrl = "x" }, "aa"));
        Assert.Equal(ProductMediaArchivePolicy.StoreDecision.SameBytes, ProductMediaArchivePolicy.Decide(head, "AA"));
        Assert.Equal(ProductMediaArchivePolicy.StoreDecision.NewVersion, ProductMediaArchivePolicy.Decide(head, "bb"));
        Assert.Equal(ProductMediaArchivePolicy.StoreDecision.NewVersion, ProductMediaArchivePolicy.Decide(head, "bb", "\"e2\""));
        // Other bytes under the very ETag version 1 was read with: an edge re-encode, never a new version.
        Assert.Equal(ProductMediaArchivePolicy.StoreDecision.SameOriginDifferentBytes, ProductMediaArchivePolicy.Decide(head, "bb", "\"e1\""));
        head.Status = FileAssetArchiveStatus.Damaged;
        Assert.Equal(ProductMediaArchivePolicy.StoreDecision.RepairDamaged, ProductMediaArchivePolicy.Decide(head, "aa"));
        Assert.Equal(ProductMediaArchivePolicy.StoreDecision.NewVersion, ProductMediaArchivePolicy.Decide(head, "bb"));
    }

    [Fact]
    public void WhatIsDue_NoRecord_ADueRetry_ADamagedCopy_TheWeeklyRecheck()
    {
        Assert.True(ProductMediaArchivePolicy.IsDue(null, Now));
        Assert.True(ProductMediaArchivePolicy.IsDue(new FileAssetArchive { Status = FileAssetArchiveStatus.Failed, SourceUrl = "x", NextAttemptAt = Now }, Now));
        Assert.False(ProductMediaArchivePolicy.IsDue(new FileAssetArchive { Status = FileAssetArchiveStatus.Failed, SourceUrl = "x", NextAttemptAt = Now.AddMinutes(1) }, Now));
        Assert.False(ProductMediaArchivePolicy.IsDue(new FileAssetArchive { Status = FileAssetArchiveStatus.Failed, SourceUrl = "x", NextAttemptAt = null }, Now));
        Assert.True(ProductMediaArchivePolicy.IsDue(new FileAssetArchive { Status = FileAssetArchiveStatus.Damaged, SourceUrl = "x", NextAttemptAt = Now.AddMinutes(-1) }, Now));
        Assert.False(ProductMediaArchivePolicy.IsDue(new FileAssetArchive { Status = FileAssetArchiveStatus.Archived, SourceUrl = "x" }, Now));
        Assert.False(ProductMediaArchivePolicy.IsDue(new FileAssetArchive { Status = FileAssetArchiveStatus.SourceGone, SourceUrl = "x", NextAttemptAt = Now.AddDays(1) }, Now));
        Assert.True(ProductMediaArchivePolicy.IsDue(new FileAssetArchive { Status = FileAssetArchiveStatus.SourceGone, SourceUrl = "x", NextAttemptAt = Now }, Now));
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
            await Assert.ThrowsAsync<PrivateFileBoundaryException>(() => store.CheckAsync(Guid.NewGuid(), path, bytes.Length, sha, CancellationToken.None));
            Assert.Throws<PrivateFileBoundaryException>(() => store.Delete(tenant, $"{tenant:N}/media-archive/../../{Guid.NewGuid():N}/x.jpg"));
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

    [Fact]
    public async Task TheRead_RefusesABodyOverTheCap_WithoutContentLength_AndABrokenLocation()
    {
        // A chunked answer (no Content-Length) is cut off at the cap while it is read.
        var big = new byte[64 * 1024];
        Jpeg(4, 4).CopyTo(big, 0);
        using var chunked = new HttpClient(new Answers(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new UnknownLengthStream(big)) }));
        var tooLarge = await PublicNetwork.FetchImageAsync(chunked, new Uri("https://cdn.example.com/a.jpg"), 1024, ProductMediaArchivePolicy.Accept, null, null, CancellationToken.None);
        Assert.Equal(ImageFetchStatus.TooLarge, tooLarge.Status);
        // A relative Location that does not make an address is a broken answer, not an exception.
        using var broken = new HttpClient(new Answers(_ =>
        {
            var answer = new HttpResponseMessage(HttpStatusCode.Found);
            answer.Headers.TryAddWithoutValidation("Location", "//");
            return answer;
        }));
        var result = await PublicNetwork.FetchImageAsync(broken, new Uri("https://cdn.example.com/a.jpg"), 1024, ProductMediaArchivePolicy.Accept, null, null, CancellationToken.None);
        Assert.NotEqual(ImageFetchStatus.Ok, result.Status);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    // A name is judged by the address it resolves to (the hosts file: no DNS server is asked).
    [InlineData("localhost")]
    public async Task AnAddressOnAPrivateNetwork_IsRefusedByTheHandler_WithItsOwnException(string host)
    {
        // Something listens at the address, so only the handler's own check keeps the read from connecting.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var client = new HttpClient(PublicNetwork.Handler()) { Timeout = TimeSpan.FromSeconds(30) };
        // A regression would connect and wait for a TLS answer: the listener hangs up, so the test fails at once.
        var accepted = listener.AcceptTcpClientAsync();
        var hangUp = accepted.ContinueWith(task => task.Result.Dispose(), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);

        var fault = await Assert.ThrowsAnyAsync<Exception>(() => PublicNetwork.FetchImageAsync(client, new Uri($"https://{host}:{port}/a.jpg"), 1024, ProductMediaArchivePolicy.Accept, null, null, CancellationToken.None));

        // What it throws is recognised by type wherever the HTTP stack wraps it, and no connection was opened.
        Assert.True(PublicNetwork.IsRefusedAddress(fault), fault.ToString());
        Assert.Equal(ProductMediaArchivePolicy.RefusedAddress, ProductMediaArchivePolicy.ReasonFor(fault));
        Assert.False(accepted.IsCompleted);
        Assert.Contains("genel internette olmayan", new PublicNetworkRefusedException(host).Message, StringComparison.Ordinal);
        Assert.False(PublicNetwork.IsPublic(IPAddress.Parse("10.0.0.5")));
        Assert.False(PublicNetwork.IsPublic(IPAddress.Parse("169.254.169.254")));
    }

    [Fact]
    public async Task AStorageFaultDuringAWrite_LeavesNoTemporaryFile()
    {
        var root = Path.Combine(Path.GetTempPath(), "media-archive-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ProductMediaArchiveStore(root);
            var tenant = Guid.NewGuid();
            var bytes = Jpeg(10, 10);
            var path = ProductMediaArchiveStore.RelativePath(tenant, Guid.NewGuid(), ProductMediaArchiveStore.Sha256Of(bytes), "image/jpeg");
            // A directory where the file should go: the move fails.
            Directory.CreateDirectory(Path.Combine(root, path));
            var fault = await Assert.ThrowsAnyAsync<Exception>(() => store.WriteAsync(tenant, path, bytes, CancellationToken.None));
            // What the archive run treats as a storage fault (IOException on Linux, access denied on Windows).
            Assert.True(fault is IOException or UnauthorizedAccessException, fault.GetType().Name);
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(Path.Combine(root, path))!, "*.tmp"));
            Assert.True(store.AvailableBytes() > 0);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task TheStore_SweepsLeftovers_AndReadsABackupCopyOnlyWhenItMatches()
    {
        var root = Path.Combine(Path.GetTempPath(), "media-archive-" + Guid.NewGuid().ToString("N"));
        var backup = Path.Combine(Path.GetTempPath(), "media-backup-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ProductMediaArchiveStore(root, backup);
            var tenant = Guid.NewGuid();
            var bytes = Jpeg(10, 10);
            var sha = ProductMediaArchiveStore.Sha256Of(bytes);
            var recorded = ProductMediaArchiveStore.RelativePath(tenant, Guid.NewGuid(), sha, "image/jpeg");
            var unrecorded = ProductMediaArchiveStore.RelativePath(tenant, Guid.NewGuid(), sha, "image/jpeg");
            await store.WriteAsync(tenant, recorded, bytes, CancellationToken.None);
            await store.WriteAsync(tenant, unrecorded, bytes, CancellationToken.None);
            var temporary = Path.Combine(root, recorded) + ".0123.tmp";
            await File.WriteAllBytesAsync(temporary, [1, 2]);
            var later = DateTimeOffset.UtcNow.AddHours(2);
            // Young files are left alone (a run may be between the write and the record).
            Assert.Equal(0, store.SweepLeftovers(tenant, new HashSet<string> { recorded }, TimeSpan.FromHours(1), DateTimeOffset.UtcNow));
            Assert.Equal(2, store.SweepLeftovers(tenant, new HashSet<string> { recorded }, TimeSpan.FromHours(1), later));
            Assert.True(File.Exists(Path.Combine(root, recorded)));
            Assert.False(File.Exists(Path.Combine(root, unrecorded)));
            Assert.False(File.Exists(temporary));

            Assert.Null(await store.TryReadBackupCopyAsync(tenant, recorded, bytes.Length, sha, CancellationToken.None));
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(backup, "media-archive", recorded))!);
            await File.WriteAllBytesAsync(Path.Combine(backup, "media-archive", recorded), bytes);
            Assert.Equal(bytes, await store.TryReadBackupCopyAsync(tenant, recorded, bytes.Length, sha, CancellationToken.None));
            await File.WriteAllBytesAsync(Path.Combine(backup, "media-archive", recorded), Jpeg(10, 10, seed: 9));
            Assert.Null(await store.TryReadBackupCopyAsync(tenant, recorded, bytes.Length, sha, CancellationToken.None));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            if (Directory.Exists(backup)) Directory.Delete(backup, recursive: true);
        }
    }

    [Fact]
    public void TheOffSiteCopy_ReadsOnlySafeManifestLines_NamesObjectsBothWays_AndKnowsAWholeEncryption()
    {
        var sha = new string('a', 64);
        var tenant = new string('1', 32);
        var asset = new string('2', 32);
        var good = $"{sha}  440936  {tenant}/media-archive/{asset}-{sha}.jpg";
        var entries = MarketplaceHub.Infrastructure.Backups.OffsiteMediaArchive.ParseManifest(
            [good, $"{sha}  1  ../../etc/passwd", $"{sha}  1  {tenant}/media-archive/{asset}-{new string('b', 64)}.jpg", "", "garbage"]);
        var entry = Assert.Single(entries);
        Assert.Equal((sha, 440936L, $"{tenant}/media-archive/{asset}-{sha}.jpg"), (entry.Sha256, entry.Size, entry.Path));
        var name = MarketplaceHub.Infrastructure.Backups.OffsiteMediaArchive.ObjectName(entry.Path);
        Assert.Equal($"media-archive__{tenant}__{asset}-{sha}.jpg.age", name);
        Assert.True(MarketplaceHub.Infrastructure.Backups.OffsiteMediaArchive.TryParseObjectName(name, out var path));
        Assert.Equal(entry.Path, path);
        Assert.False(MarketplaceHub.Infrastructure.Backups.OffsiteMediaArchive.TryParseObjectName("20261206T085900Z.tar.age", out _));
        Assert.False(MarketplaceApplicationNames.IsSetCopy(name));
        // Sizes measured with the real age binary (6 Dec 2026): 440,936 plain bytes became 441,232.
        Assert.True(MarketplaceHub.Infrastructure.Backups.OffsiteMediaArchive.IsWholeEncryption(441_232, 440_936));
        Assert.True(MarketplaceHub.Infrastructure.Backups.OffsiteMediaArchive.IsWholeEncryption(200, 0));
        Assert.False(MarketplaceHub.Infrastructure.Backups.OffsiteMediaArchive.IsWholeEncryption(65_536, 440_936));
        Assert.False(MarketplaceHub.Infrastructure.Backups.OffsiteMediaArchive.IsWholeEncryption(440_936, 440_936));
    }

    [Fact]
    public void OnlyTheOriginal_IsArchived_WhenTheETagIsTheObjectsMd5()
    {
        var original = Jpeg(1200, 1800, 1);
        var md5 = Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(original));
        // The CDN's two answers for one address (6 Dec 2026): the object itself (MD5 = ETag), and an edge copy under the same ETag.
        Assert.True(ProductMediaArchivePolicy.IsOriginal($"W/\"{md5}\"", original));
        Assert.True(ProductMediaArchivePolicy.IsOriginal($"\"{md5.ToUpperInvariant()}\"", original));
        Assert.False(ProductMediaArchivePolicy.IsOriginal($"\"{md5}\"", Jpeg(1200, 1800, 2)));
        // Another host's ETag (not an MD5, or none) cannot be checked: the answer is taken as it is.
        Assert.True(ProductMediaArchivePolicy.IsOriginal("\"abc-12\"", original));
        Assert.True(ProductMediaArchivePolicy.IsOriginal(null, original));
        // Only on the CDN where ETag = MD5 was checked; another host's MD5-looking ETag is not taken for one.
        Assert.False(ProductMediaArchivePolicy.IsOriginal(new Uri("https://cdn.dsmcdn.com/a.jpg"), $"\"{md5}\"", Jpeg(1200, 1800, 2)));
        Assert.True(ProductMediaArchivePolicy.IsOriginal(new Uri("https://images.example.com/a.jpg"), $"\"{md5}\"", Jpeg(1200, 1800, 2)));
        // An edge copy does not count toward the run's brake: the source is serving.
        Assert.False(ProductMediaArchivePolicy.IsTransient(ProductMediaArchivePolicy.EdgeVariant));
    }

    [Fact]
    public void TheOffSiteTombstones_KeepTheirFirstTime_AndAllowDeletionOnlyAfterEverySetThatCouldListThemIsGone()
    {
        var first = new DateTimeOffset(2026, 12, 6, 8, 59, 0, TimeSpan.Zero);
        var tombstones = MarketplaceHub.Infrastructure.Backups.OffsiteMediaArchive.Tombstones(null, ["a", "b", "c"], new HashSet<string> { "a" }, first);
        Assert.Equal(new Dictionary<string, DateTimeOffset> { ["b"] = first, ["c"] = first }, tombstones);
        // Half a day later "c" is listed again (its tombstone goes), "b" keeps the time it was first missing.
        var later = MarketplaceHub.Infrastructure.Backups.OffsiteMediaArchive.Tombstones(tombstones, ["a", "b", "c"], new HashSet<string> { "a", "c" }, first.AddHours(12));
        Assert.Equal(new Dictionary<string, DateTimeOffset> { ["b"] = first }, later);
        Assert.Empty(MarketplaceHub.Infrastructure.Backups.OffsiteMediaArchive.Deletable(later, first));
        Assert.Empty(MarketplaceHub.Infrastructure.Backups.OffsiteMediaArchive.Deletable(later, null));
        Assert.Equal(["b"], MarketplaceHub.Infrastructure.Backups.OffsiteMediaArchive.Deletable(later, first.AddMinutes(1)));
    }

    private static class MarketplaceApplicationNames
    {
        public static bool IsSetCopy(string name) => MarketplaceHub.Application.OffsiteBackupRules.TryParseObjectName(name, out _, out _);
    }

    private sealed class UnknownLengthStream(byte[] content) : MemoryStream(content)
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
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
