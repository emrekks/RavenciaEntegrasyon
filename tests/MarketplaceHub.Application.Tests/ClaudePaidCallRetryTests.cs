using System.Net;
using System.Text;
using MarketplaceHub.Infrastructure.Ai;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// How often one paid skill run may reach the Claude API: a server fault is asked again once and no more; a refusal, an
// answered (billed) run and a run whose answer never came (it may have been billed) never. Every request goes to a fake handler; nothing reaches the real API.
public sealed class ClaudePaidCallRetryTests
{
    private const string Answered = """
        {"id":"msg_1","type":"message","role":"assistant","model":"claude-sonnet-5-5","content":[{"type":"text","text":"OK"}],
         "stop_reason":"end_turn","stop_sequence":null,
         "usage":{"input_tokens":1500,"output_tokens":400,"cache_creation_input_tokens":0,"cache_read_input_tokens":0}}
        """;

    private sealed class Answers(params HttpStatusCode[] statuses) : HttpMessageHandler, IHttpClientFactory
    {
        public int Requests { get; private set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var status = statuses[Math.Min(Requests++, statuses.Length - 1)];
            var body = status == HttpStatusCode.OK ? Answered : """{"type":"error","error":{"type":"api_error","message":"no"}}""";
            var answer = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            // The SDK waits as long as the answer says before it asks again.
            answer.Headers.TryAddWithoutValidation("retry-after-ms", "1");
            return Task.FromResult(answer);
        }
    }

    // Each request is lost: the connection breaks, or (null) no answer comes in time.
    private sealed class Lost(HttpRequestException? broken) : HttpMessageHandler, IHttpClientFactory
    {
        public int Requests { get; private set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            if (broken is not null) throw broken;
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }
    }

    private static Task<ClaudeSkillResult> RunAsync(IHttpClientFactory api, TimeSpan? timeout = null) => new ClaudeClient(api).RunSkillAsync(
        new ClaudeSkillRequest("sk-ant-api03-test-key", "claude-sonnet-5-5", "skill_1", "v1", "system", "prompt", "low", 8000, timeout ?? TimeSpan.FromSeconds(30)), CancellationToken.None);

    [Fact]
    public async Task A_run_that_timed_out_is_not_sent_again()
    {
        var api = new Lost(null);

        var failure = await Assert.ThrowsAsync<ClaudeException>(() => RunAsync(api, TimeSpan.FromMilliseconds(200)));

        Assert.Equal(("AI_TIMEOUT", 1), (failure.Code, api.Requests));
        Assert.Equal("Claude zamanında yanıt vermedi. Bu istek ücretlenmiş olabilir; yeniden denerseniz ikinci kez ücretlenebilir.", failure.Message);
    }

    [Fact]
    public async Task A_run_whose_connection_broke_is_not_sent_again()
    {
        var api = new Lost(new HttpRequestException("reset"));

        var failure = await Assert.ThrowsAsync<ClaudeException>(() => RunAsync(api));

        Assert.Equal(("AI_CONNECTION_FAILED", 1), (failure.Code, api.Requests));
        Assert.Equal("Claude API bağlantısı kurulamadı ya da koptu. Bu istek ücretlenmiş olabilir; yeniden denerseniz ikinci kez ücretlenebilir.", failure.Message);
    }

    // The key test and the file calls are not a paid run: their message says nothing about a charge.
    [Fact]
    public async Task A_call_that_is_not_a_paid_run_does_not_speak_of_a_charge()
    {
        var failure = await Assert.ThrowsAsync<ClaudeException>(() => new ClaudeClient(new Lost(new HttpRequestException("reset"))).TestAsync("sk-ant-api03-test-key", "claude-sonnet-5-5", CancellationToken.None));

        Assert.Equal(("AI_CONNECTION_FAILED", "Claude API'ye bağlanılamadı."), (failure.Code, failure.Message));
    }

    [Fact]
    public async Task An_answered_run_is_sent_once()
    {
        var api = new Answers(HttpStatusCode.OK);

        Assert.Equal(400, (await RunAsync(api)).Usage.OutputTokens);

        Assert.Equal(1, api.Requests);
    }

    [Fact]
    public async Task A_run_that_met_a_server_fault_is_sent_once_more_and_its_answer_is_used()
    {
        var api = new Answers(HttpStatusCode.InternalServerError, HttpStatusCode.OK);

        Assert.Equal("OK", (await RunAsync(api)).Text);

        Assert.Equal(2, api.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "AI_UNAVAILABLE", 2)]
    [InlineData(HttpStatusCode.TooManyRequests, "AI_RATE_LIMITED", 2)]
    [InlineData(HttpStatusCode.BadRequest, "AI_BAD_REQUEST", 1)]
    [InlineData(HttpStatusCode.Forbidden, "AI_KEY_FORBIDDEN", 1)]
    public async Task A_failing_run_is_never_sent_more_than_twice_and_a_refused_one_only_once(HttpStatusCode status, string code, int requests)
    {
        var api = new Answers(status);

        var failure = await Assert.ThrowsAsync<ClaudeException>(() => RunAsync(api));

        Assert.Equal((code, requests), (failure.Code, api.Requests));
    }
}
