using System.Text.Json;
using MarketplaceHub.Api.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The bell's list (GET /notifications/new-orders, PRF-001) carries a version stamp: an unchanged list is answered 304
// without a body, and any change in what the caller would receive (a new notice, one read or dismissed) gives a new stamp,
// so the browser never keeps an old list.
public sealed class RevalidatedJsonTests
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    private sealed record Notice(string ClientKey, string Title, DateTimeOffset? ReadAt);

    [Fact]
    public async Task AFirstReadGetsTheBodyItsStampAndNoCache()
    {
        var context = NewContext();
        var list = new[] { new Notice("new-orders:a", "Yeni Sipariş", null) };

        await RevalidatedJson.Answer(context, list, Options).ExecuteAsync(context);

        Assert.Equal(200, context.Response.StatusCode);
        Assert.Equal("private, no-cache", context.Response.Headers.CacheControl.ToString());
        Assert.StartsWith("W/\"", context.Response.Headers.ETag.ToString());
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);
        Assert.Equal(JsonSerializer.Serialize(list, Options), await reader.ReadToEndAsync());
    }

    [Fact]
    public async Task TheSameListAskedWithItsStampIsAnswered304WithoutABody()
    {
        var list = new[] { new Notice("new-orders:a", "Yeni Sipariş", null) };
        var first = NewContext();
        await RevalidatedJson.Answer(first, list, Options).ExecuteAsync(first);
        var tag = first.Response.Headers.ETag.ToString();

        var again = NewContext();
        again.Request.Headers.IfNoneMatch = tag;
        await RevalidatedJson.Answer(again, list, Options).ExecuteAsync(again);

        Assert.Equal(304, again.Response.StatusCode);
        Assert.Equal(0, again.Response.Body.Length);
        Assert.Equal(tag, again.Response.Headers.ETag.ToString());
    }

    [Fact]
    public async Task AChangedListIsSentInFullUnderANewStamp()
    {
        var before = new[] { new Notice("new-orders:a", "Yeni Sipariş", null) };
        var first = NewContext();
        await RevalidatedJson.Answer(first, before, Options).ExecuteAsync(first);
        var tag = first.Response.Headers.ETag.ToString();

        // The same notice marked read: the badge must drop, so the list must come again.
        var read = new[] { new Notice("new-orders:a", "Yeni Sipariş", DateTimeOffset.Parse("2026-12-06T10:00:00Z")) };
        var again = NewContext();
        again.Request.Headers.IfNoneMatch = tag;
        await RevalidatedJson.Answer(again, read, Options).ExecuteAsync(again);

        Assert.Equal(200, again.Response.StatusCode);
        Assert.NotEqual(tag, again.Response.Headers.ETag.ToString());
        Assert.True(again.Response.Body.Length > 0);
    }

    [Fact]
    public void TheStampNamesTheContentOnly()
    {
        var body = "[{\"a\":1}]"u8.ToArray();
        Assert.Equal(RevalidatedJson.EntityTag(body), RevalidatedJson.EntityTag(body.ToArray()));
        Assert.NotEqual(RevalidatedJson.EntityTag(body), RevalidatedJson.EntityTag("[{\"a\":2}]"u8));
    }

    private static DefaultHttpContext NewContext()
    {
        var context = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        context.Response.Body = new MemoryStream();
        return context;
    }
}
