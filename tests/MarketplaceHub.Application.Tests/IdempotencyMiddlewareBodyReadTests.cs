using System.Text.Json;
using MarketplaceHub.Api.Catalog;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A body that cannot be read is answered before anything is stored: "too large" only when it is too large.
public sealed class IdempotencyMiddlewareBodyReadTests
{
    [Fact]
    public async Task ABodyOverTheLimit_IsAnsweredAsTooLarge() =>
        Assert.Equal((413, "UPLOAD_TOO_LARGE", "İstek gövdesi 10 MiB üst sınırını aşıyor."), await AnswerAsync(new NetworkBody(new byte[10 * 1024 * 1024 + 1])));

    [Fact]
    public async Task ABodyOverTheServersLimit_IsAnsweredAsTooLarge() =>
        Assert.Equal((413, "UPLOAD_TOO_LARGE", "İstek gövdesi 10 MiB üst sınırını aşıyor."),
            await AnswerAsync(new FailingBody(new BadHttpRequestException("Request body too large.", StatusCodes.Status413PayloadTooLarge))));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABodyThatCannotBeRead_IsNotCalledTooLarge(bool tooSlow)
    {
        var failure = tooSlow ? new BadHttpRequestException("Reading the request body timed out.", StatusCodes.Status408RequestTimeout) : new IOException("The connection was reset.");

        Assert.Equal((400, "INVALID_REQUEST_BODY", "İstek gövdesi okunamadı; yeniden deneyin."), await AnswerAsync(new FailingBody(failure)));
    }

    private static async Task<(int Status, string? Code, string? Title)> AnswerAsync(Stream body)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/api/v1/files/product-media";
        context.Request.Headers["Idempotency-Key"] = "body-read";
        context.Request.Body = body;
        using var answer = new MemoryStream();
        context.Response.Body = answer;
        var middleware = new IdempotencyMiddleware(_ => throw new InvalidOperationException("The endpoint must not run."));

        // No database: a body that cannot be read is answered before any query.
        await middleware.InvokeAsync(context, null!, new Tenants(), TimeProvider.System, new TokenHasher(new byte[32]), IdempotencyAnswerMask.None);

        var problem = JsonDocument.Parse(answer.ToArray()).RootElement;
        return (context.Response.StatusCode, problem.GetProperty("code").GetString(), problem.GetProperty("title").GetString());
    }

    private sealed class Tenants : ITenantContextAccessor
    {
        public TenantContext? Current { get; } = new(Guid.CreateVersion7(), Guid.CreateVersion7(), "OWNER");
    }

    // As a server's request body: not seekable, so EnableBuffering puts its limited buffer in front of it.
    private sealed class NetworkBody(byte[] content) : MemoryStream(content)
    {
        public override bool CanSeek => false;
    }

    private sealed class FailingBody(IOException failure) : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.FromException<int>(failure);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => Task.FromException<int>(failure);
    }
}
