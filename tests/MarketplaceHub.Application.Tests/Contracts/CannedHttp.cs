using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace MarketplaceHub.Application.Tests.Contracts;

// One canned marketplace answer (status, headers, body) for driving an adapter's whole request path without a network:
// the error classification is then pinned through the adapter's own send code, whichever helper it delegates to.
public sealed class CannedHttp(HttpStatusCode status, string body, string mediaType = "application/json", Action<HttpResponseMessage>? configure = null)
    : HttpMessageHandler, IHttpClientFactory
{
    public int Requests { get; private set; }
    public List<string> Paths { get; } = [];

    // Requests a test answers before the canned one (a sign-in or token call); they are not counted.
    public Func<HttpRequestMessage, HttpResponseMessage?>? Prelude { get; set; }

    public HttpClient CreateClient(string name) => new(this, disposeHandler: false) { BaseAddress = new Uri("https://marketplace.example.test/") };

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Prelude?.Invoke(request) is { } answered) return Task.FromResult(answered);
        Requests++;
        Paths.Add(request.RequestUri?.PathAndQuery ?? "");
        var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, mediaType), RequestMessage = request };
        configure?.Invoke(response);
        return Task.FromResult(response);
    }

    // The documented error answers every marketplace classifier distinguishes.
    public static CannedHttp RateLimited(int retryAfterSeconds, string body = """{"errors":[{"message":"too.many.requests"}]}""") =>
        new(HttpStatusCode.TooManyRequests, body, configure: response => response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(retryAfterSeconds)));

    public static CannedHttp Unauthorized(string body = """{"message":"Unauthorized"}""") => new(HttpStatusCode.Unauthorized, body);

    public static CannedHttp GatewayBlocked() => new(HttpStatusCode.Forbidden, ContractFixture.Read("Common/gateway-403.html"), "text/html");

    // A page in an older Turkish page set, which .NET does not know by itself (L30-4).
    public static HttpContent OldTurkishPage(string text)
    {
        var content = new ByteArrayContent(CodePagesEncodingProvider.Instance.GetEncoding(1254)!.GetBytes(text));
        content.Headers.TryAddWithoutValidation("Content-Type", "text/html; charset=windows-1254");
        return content;
    }

    public static CannedHttp Fixture(HttpStatusCode status, string fixturePath) => new(status, ContractFixture.Read(fixturePath));

    public static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}
