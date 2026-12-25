using MarketplaceHub.Api.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class RequestArgumentErrorTests
{
    [Fact]
    public void OwnRequestChecksAreShownAsTheyAre()
    {
        Assert.Equal(("INVALID_REQUEST", "limit 1-200 arasında olmalıdır."), RequestArgumentError.From(new RequestArgumentException("limit 1-200 arasında olmalıdır.")));
        Assert.Equal(("INVALID_CURSOR", "Cursor geçersiz veya süresi dolmuş."), RequestArgumentError.From(new ArgumentException("Cursor geçersiz veya süresi dolmuş.", "cursor")));
    }

    [Fact]
    public void ALostLinksRead_TakesAtMostTwoHundredCards()
    {
        static string Ids(int count) => string.Join(',', Enumerable.Range(0, count).Select(_ => Guid.NewGuid()));
        Assert.Equal(200, Api.Marketplace.MarketplaceEndpoints.LostLinkProducts(Ids(200))!.Length);
        Assert.Equal("productIds en çok 200 ürün alır.", Assert.Throws<RequestArgumentException>(() => Api.Marketplace.MarketplaceEndpoints.LostLinkProducts(Ids(201))).Message);
        Assert.Throws<RequestArgumentException>(() => Api.Marketplace.MarketplaceEndpoints.LostLinkProducts("p1"));
        Assert.Null(Api.Marketplace.MarketplaceEndpoints.LostLinkProducts(" "));
    }

    // L11-04: the framework throws ArgumentException without a parameter name as well.
    [Fact]
    public async Task TheFrameworksOwnMessage_IsReplacedAndLogged_ThePanelsCheckIsNot()
    {
        var repeated = Assert.Throws<ArgumentException>(() => new Dictionary<string, int> { ["8690000000001"] = 1 }.Add("8690000000001", 2));
        Assert.Null(repeated.ParamName);
        Assert.Equal(("INVALID_REQUEST", "İstek geçersiz; değerleri kontrol edip yeniden deneyin."), RequestArgumentError.From(repeated));

        var log = new CapturingLogger();
        var handler = new ApiExceptionHandler(log);
        var http = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        http.Response.Body = new MemoryStream();
        Assert.True(await handler.TryHandleAsync(http, new RequestArgumentException("page 1-100000 arasında olmalıdır."), CancellationToken.None));
        Assert.Empty(log.Errors);
        Assert.True(await handler.TryHandleAsync(http, repeated, CancellationToken.None));
        Assert.Same(repeated, Assert.Single(log.Errors));
        Assert.Equal(StatusCodes.Status400BadRequest, http.Response.StatusCode);
    }

    private sealed class CapturingLogger : ILogger<ApiExceptionHandler>
    {
        public List<Exception?> Errors { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error) Errors.Add(exception);
        }
    }

    [Theory]
    [InlineData("tags", "Etiket filtresi geçersiz.")]
    [InlineData("tagMatch", "Etiket eşleşmesi 'any' ya da 'all' olmalı.")]
    [InlineData("status", "Gönderi durumu filtresi tanınmıyor.")]
    [InlineData("codes", "En fazla 200 kod sorulabilir.")]
    [InlineData("ids", "En fazla 400 varyant hariç tutulabilir.")]
    public void NamedRequestChecksAreShownWithoutTheParameterSuffix(string parameter, string text) =>
        Assert.Equal(("INVALID_REQUEST", text), RequestArgumentError.From(new ArgumentException(text, parameter)));

    [Fact]
    public void MessagesFromDeeperCodeAreReplaced()
    {
        var (code, message) = RequestArgumentError.From(new ArgumentException("Invoice total equation is invalid.", "source"));
        Assert.Equal("INVALID_REQUEST", code);
        Assert.DoesNotContain("Invoice", message);
        Assert.DoesNotContain("value", RequestArgumentError.From(new ArgumentOutOfRangeException("value")).Message);
        // A subclass stays replaced even under a listed name: its text is the framework's.
        Assert.DoesNotContain("status", RequestArgumentError.From(new ArgumentOutOfRangeException("status")).Message);
    }
}
