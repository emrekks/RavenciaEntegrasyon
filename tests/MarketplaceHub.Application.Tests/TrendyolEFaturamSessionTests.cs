using System.Net;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters;
using MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam;
using MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam.Contracts;
using MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam.ErrorMapping;
using MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam.Mapping;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class TrendyolEFaturamSessionTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-20T09:00:00Z");

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.Conflict)]
    public async Task Sign_in_server_failure_gets_a_retryable_pre_request_code(HttpStatusCode status)
    {
        var handler = new SessionHandler(_ => new HttpResponseMessage(status));
        var (client, _) = Client(handler);

        var access = await client.AcquireAccess(Context(), CancellationToken.None);

        Assert.False(access.IsSuccess);
        Assert.Equal(InvoiceSubmissionOutcomePolicy.SignInUnavailableCode, access.Error!.Code);
        Assert.Equal(AdapterErrorClass.TransientNetwork, access.Error.Class);
        // The processor must not park this submission as "outcome unknown": no fiscal request was sent.
        Assert.False(InvoiceSubmissionOutcomePolicy.IsOutcomeUnknown(access.Error));
        Assert.Equal(JobCompletionKind.Retry, JobExecutionResult.FromAdapterError(access.Error).Kind);
    }

    // L30-2: through the client's own redirect handler. The request goes out once, as a POST, and neither the token nor the password
    // reaches the other address; what the answer means depends on what was asked.
    [Theory]
    [InlineData(HttpStatusCode.Redirect)]
    [InlineData(HttpStatusCode.SeeOther)]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    public async Task A_redirected_invoice_request_goes_nowhere_else_and_is_an_unknown_outcome(HttpStatusCode status)
    {
        var seen = new List<string>();
        var signInRedirects = false;
        var handler = new SessionHandler(request =>
        {
            seen.Add($"{request.Method} {request.RequestUri!.Host}{request.RequestUri.AbsolutePath}");
            if (!signInRedirects && request.RequestUri.AbsolutePath.EndsWith("/signin", StringComparison.Ordinal)) return SignInResponse(Start.AddMinutes(30));
            var answer = new HttpResponseMessage(status);
            answer.Headers.Location = new Uri("https://other.example.test/x");
            return answer;
        });
        var (client, _) = Client(new MarketplaceRedirectHandler(handler));
        var context = Context();
        var access = await client.AcquireAccess(context, CancellationToken.None);

        using var body = new StringContent("{}");
        var creation = await client.SendAuthorized(context, access.Value!.AccessToken, HttpMethod.Post, TrendyolEFaturamEndpoints.CreateEArchive, body, CancellationToken.None);
        var submission = TrendyolEFaturamErrorMapper.ForSubmission(creation.Error!);
        Assert.Equal("EFATURAM_REDIRECTED", submission.Code);
        Assert.True(InvoiceSubmissionOutcomePolicy.IsOutcomeUnknown(submission));
        Assert.Equal(InvoiceStatus.CancellationPending, InvoiceCancellationOutcomePolicy.StatusAfterFailure(creation.Error!.Class));

        signInRedirects = true;
        var signIn = await client.AcquireAccess(Context(), CancellationToken.None);
        Assert.Equal(InvoiceSubmissionOutcomePolicy.SignInUnavailableCode, signIn.Error!.Code);
        Assert.False(InvoiceSubmissionOutcomePolicy.IsOutcomeUnknown(signIn.Error));
        Assert.Equal(["POST stage-apigateway.example.test/api/auth/signin", "POST stage-apigateway.example.test/api/invoice/documents/earchive",
            "POST stage-apigateway.example.test/api/auth/signin"], seen);
    }

    [Fact]
    public async Task Sign_in_network_failure_gets_the_same_pre_request_code()
    {
        var handler = new SessionHandler(_ => throw new HttpRequestException("connection refused"));
        var (client, _) = Client(handler);

        var access = await client.AcquireAccess(Context(), CancellationToken.None);

        Assert.Equal(InvoiceSubmissionOutcomePolicy.SignInUnavailableCode, access.Error!.Code);
        Assert.False(InvoiceSubmissionOutcomePolicy.IsOutcomeUnknown(access.Error));
    }

    [Fact]
    public async Task Refused_credentials_keep_their_authentication_code()
    {
        var handler = new SessionHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var (client, _) = Client(handler);

        var access = await client.AcquireAccess(Context(), CancellationToken.None);

        Assert.Equal("EFATURAM_AUTHENTICATION_FAILED", access.Error!.Code);
    }

    [Fact]
    public void Fiscal_request_transport_failure_is_still_an_unknown_outcome()
    {
        Assert.True(InvoiceSubmissionOutcomePolicy.IsOutcomeUnknown(new(AdapterErrorClass.Remote5xx, "EFATURAM_SERVER_ERROR", "x", 503, null, null)));
        Assert.True(InvoiceSubmissionOutcomePolicy.IsOutcomeUnknown(new(AdapterErrorClass.TransientNetwork, "EFATURAM_TIMEOUT", "x", null, null, null)));
        Assert.False(InvoiceSubmissionOutcomePolicy.IsOutcomeUnknown(new(AdapterErrorClass.Authentication, "EFATURAM_OPERATION_FORBIDDEN", "x", 403, null, null)));
    }

    // G-5 (29 Oct 2026): a 2xx answer to the creation request that cannot be read is an unknown outcome, never a failure,
    // and the UUID it carries is kept.
    [Fact]
    public void Unreadable_creation_answer_is_an_unknown_outcome_that_keeps_the_uuid()
    {
        const string uuid = "4f1e2d3c-1111-4222-8333-944455566677";
        Assert.True(InvoiceSubmissionOutcomePolicy.IsOutcomeUnknown(TrendyolEFaturamErrorMapper.UnreadableSubmissionAnswer("req-1")));

        var missingNumber = TrendyolEFaturamJsonMapper.PartialOutgoingInvoice($$"""{"invoiceUuid":"{{uuid}}","invoiceId":null,"status":"10"}""", "req-1");
        Assert.Equal(uuid, missingNumber!.ExternalReference);
        Assert.Equal(uuid, missingNumber.EttnUuid);
        Assert.Null(missingNumber.InvoiceNumber);

        var notJson = TrendyolEFaturamJsonMapper.PartialOutgoingInvoice($$"""{"invoiceUuid":"{{uuid}}","invoiceId":"GIB2026""", null);
        Assert.Equal(uuid, notJson!.ExternalReference);

        Assert.Null(TrendyolEFaturamJsonMapper.PartialOutgoingInvoice("<html>ok</html>", null));
        Assert.Null(TrendyolEFaturamJsonMapper.PartialOutgoingInvoice("""{"invoiceUuid":"not-a-uuid"}""", null));
    }

    [Fact]
    public async Task Access_token_is_reused_per_credential_until_shortly_before_it_expires()
    {
        var handler = new SessionHandler(_ => SignInResponse(Start.AddMinutes(30)));
        var (client, clock) = Client(handler);
        var credential = Guid.NewGuid();

        Assert.True((await client.AcquireAccess(Context(credential), CancellationToken.None)).IsSuccess);
        Assert.True((await client.AcquireAccess(Context(credential), CancellationToken.None)).IsSuccess);
        Assert.Equal(1, handler.SignInCount);

        // Another credential (e.g. a rotated password) never shares the token.
        await client.AcquireAccess(Context(Guid.NewGuid()), CancellationToken.None);
        Assert.Equal(2, handler.SignInCount);

        // Within the renewal margin before exp the token is replaced.
        clock.Now = Start.AddMinutes(30) - TrendyolEFaturamTokenCache.RenewBefore;
        await client.AcquireAccess(Context(credential), CancellationToken.None);
        Assert.Equal(3, handler.SignInCount);
    }

    [Fact]
    public async Task Connection_test_always_signs_in_again()
    {
        var handler = new SessionHandler(_ => SignInResponse(Start.AddMinutes(30)));
        var (client, _) = Client(handler);
        var credential = Guid.NewGuid();

        await client.AcquireAccess(Context(credential), CancellationToken.None);
        await client.AcquireAccess(Context(credential), CancellationToken.None, reuseCachedToken: false);

        Assert.Equal(2, handler.SignInCount);
    }

    [Fact]
    public async Task Rejected_access_token_is_forgotten()
    {
        var handler = new SessionHandler(request => request.RequestUri!.AbsolutePath.EndsWith("/signin", StringComparison.Ordinal)
            ? SignInResponse(Start.AddMinutes(30))
            : new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var (client, _) = Client(handler);
        var context = Context(Guid.NewGuid());

        var access = await client.AcquireAccess(context, CancellationToken.None);
        var rejected = await client.SendAuthorized(context, access.Value!.AccessToken, HttpMethod.Get, "api/invoice/documents/earchive/status/x", null, CancellationToken.None);
        await client.AcquireAccess(context, CancellationToken.None);

        Assert.Equal("EFATURAM_ACCESS_TOKEN_REJECTED", rejected.Error!.Code);
        Assert.Equal(2, handler.SignInCount);
    }

    [Fact]
    public async Task An_answer_over_the_response_limit_is_not_read_into_memory()
    {
        var handler = new SessionHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/signin", StringComparison.Ordinal)) return SignInResponse(Start.AddMinutes(30));
            var content = new StringContent("{}");
            if (request.RequestUri.AbsolutePath.EndsWith("/large", StringComparison.Ordinal))
                content.Headers.ContentLength = MarketplaceResponseLimits.MaxResponseBytes + 1;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });
        var (client, _) = Client(handler);
        var context = Context(Guid.NewGuid());
        var access = await client.AcquireAccess(context, CancellationToken.None);

        var small = await client.SendAuthorized(context, access.Value!.AccessToken, HttpMethod.Get, "api/invoice/documents/earchive/status/small", null, CancellationToken.None);
        var large = await client.SendAuthorized(context, access.Value.AccessToken, HttpMethod.Get, "api/invoice/documents/earchive/status/large", null, CancellationToken.None);

        Assert.Equal("{}", small.Value!.Body);
        Assert.Equal("EFATURAM_NETWORK_ERROR", large.Error!.Code);
    }

    // Y4: the gateway sends an x-request-id with its problem answers; the problem type is still read, so a
    // tax-payer-not-found or earchive-not-found keeps its meaning instead of becoming a bare 404.
    [Theory]
    [InlineData("tax-payer-not-found", TrendyolEFaturamProblemDetails.TaxPayerNotFoundReference)]
    [InlineData("earchive-not-found", TrendyolEFaturamProblemDetails.EArchiveNotFoundReference)]
    public async Task A_problem_type_is_read_even_when_a_request_id_header_is_present(string problem, string expected)
    {
        var handler = new SessionHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/signin", StringComparison.Ordinal)) return SignInResponse(Start.AddMinutes(30));
            var response = new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent($$"""{"type":"https://api.trendyol.com/etransformation/gateway/{{problem}}","title":"Not Found","status":404}""", Encoding.UTF8, "application/problem+json")
            };
            response.Headers.TryAddWithoutValidation("x-request-id", "req-123");
            return response;
        });
        var (client, _) = Client(handler);
        var context = Context(Guid.NewGuid());
        var access = await client.AcquireAccess(context, CancellationToken.None);

        var answer = await client.SendAuthorized(context, access.Value!.AccessToken, HttpMethod.Get, "api/x", null, CancellationToken.None);

        Assert.Equal(expected, answer.Error!.RemoteRequestId);
        Assert.Equal(404, answer.Error.HttpStatus);
    }

    [Fact]
    public async Task The_request_id_stays_when_the_problem_body_names_nothing()
    {
        var handler = new SessionHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/signin", StringComparison.Ordinal)) return SignInResponse(Start.AddMinutes(30));
            var response = new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("not json") };
            response.Headers.TryAddWithoutValidation("x-request-id", "req-123");
            return response;
        });
        var (client, _) = Client(handler);
        var context = Context(Guid.NewGuid());
        var access = await client.AcquireAccess(context, CancellationToken.None);

        var answer = await client.SendAuthorized(context, access.Value!.AccessToken, HttpMethod.Get, "api/x", null, CancellationToken.None);

        Assert.Equal("req-123", answer.Error!.RemoteRequestId);
    }

    [Fact]
    public async Task Token_without_exp_is_not_cached()
    {
        var handler = new SessionHandler(_ => SignInResponse(null));
        var (client, _) = Client(handler);
        var context = Context(Guid.NewGuid());

        await client.AcquireAccess(context, CancellationToken.None);
        await client.AcquireAccess(context, CancellationToken.None);

        Assert.Equal(2, handler.SignInCount);
    }

    [Fact]
    public async Task Taxpayer_lookup_reads_the_invoice_aliases_of_the_asked_identity()
    {
        const string body = """
            [
              {"taxId":"7330638410","alias":"urn:mail:defaultpk@ornek.com.tr","title":"ÖRNEK A.Ş.","gibUserType":"OZEL","postBoxType":"PK","aliasType":"INVOICE"},
              {"taxId":"7330638410","alias":"urn:mail:irsaliyepk@ornek.com.tr","title":"ÖRNEK A.Ş.","gibUserType":"OZEL","postBoxType":"PK","aliasType":"DESPATCH_ADVICE"},
              {"taxId":"7330638410","alias":"urn:mail:defaultgb@ornek.com.tr","title":"ÖRNEK A.Ş.","gibUserType":"OZEL","postBoxType":"GB","aliasType":"INVOICE"},
              {"taxId":"7330638410","alias":"urn:mail:eskipk@ornek.com.tr","title":"ÖRNEK A.Ş.","gibUserType":"OZEL","postBoxType":"PK","aliasType":"INVOICE","deletedAt":"2025-01-01T00:00:00Z"}
            ]
            """;
        var (client, _) = Client(TaxpayerHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) }));

        var lookup = await client.LookupTaxpayer(Context(), "7330638410", CancellationToken.None);

        Assert.Equal(EInvoiceTaxpayerState.Registered, lookup.State);
        Assert.Equal("ÖRNEK A.Ş.", lookup.Title);
        Assert.Equal("urn:mail:defaultpk@ornek.com.tr", Assert.Single(lookup.InvoiceAliases).Alias);
    }

    [Fact]
    public async Task Only_the_documented_tax_payer_not_found_problem_means_not_registered()
    {
        static HttpResponseMessage Problem(string type) => new(HttpStatusCode.NotFound)
        {
            Content = new StringContent($$"""{"type":"{{type}}","title":"Tax payer not found","status":404,"taxId":"7330638410"}""", Encoding.UTF8, "application/problem+json")
        };
        var (notFound, _) = Client(TaxpayerHandler(_ => Problem("https://api.trendyol.com/etransformation/gateway/tax-payer-not-found")));
        var (otherProblem, _) = Client(TaxpayerHandler(_ => Problem("https://api.trendyol.com/etransformation/gateway/corporate-not-found")));
        var (bare404, _) = Client(TaxpayerHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
        var (serverError, _) = Client(TaxpayerHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway)));

        Assert.Equal(EInvoiceTaxpayerState.NotRegistered, (await notFound.LookupTaxpayer(Context(), "7330638410", CancellationToken.None)).State);
        Assert.Equal(EInvoiceTaxpayerState.Unknown, (await otherProblem.LookupTaxpayer(Context(), "7330638410", CancellationToken.None)).State);
        Assert.Equal(EInvoiceTaxpayerState.Unknown, (await bare404.LookupTaxpayer(Context(), "7330638410", CancellationToken.None)).State);
        Assert.Equal(EInvoiceTaxpayerState.Unknown, (await serverError.LookupTaxpayer(Context(), "7330638410", CancellationToken.None)).State);
    }

    [Theory]
    // Rows of another identity (a deleted one too), or a live row that is only a despatch or a sender alias, say nothing certain.
    [InlineData("""[{"taxId":"1234567890","alias":"urn:mail:defaultpk@baska.com","title":"B","postBoxType":"PK","aliasType":"INVOICE","deletedAt":"2025-01-01T00:00:00Z"}]""")]
    [InlineData("""[{"taxId":"7330638410","alias":"urn:mail:defaultgb@ornek.com","title":"A","postBoxType":"GB","aliasType":"INVOICE"}]""")]
    [InlineData("""[{"taxId":"7330638410","alias":"urn:mail:defaultpk@ornek.com","title":"A","postBoxType":"PK","aliasType":"INVOICE","deletedAt":"belirsiz"}]""")]
    // A placeholder date, or one still to come (the test clock stands at 20 Oct 2026), does not say the row is gone.
    [InlineData("""[{"taxId":"7330638410","alias":"urn:mail:defaultpk@ornek.com","title":"A","postBoxType":"PK","aliasType":"INVOICE","deletedAt":"0001-01-01T00:00:00Z"}]""")]
    [InlineData("""[{"taxId":"7330638410","alias":"urn:mail:defaultpk@ornek.com","title":"A","postBoxType":"PK","aliasType":"INVOICE","deletedAt":"0001-01-01T00:00:00+03:00"}]""")]
    [InlineData("""[{"taxId":"7330638410","alias":"urn:mail:defaultpk@ornek.com","title":"A","postBoxType":"PK","aliasType":"INVOICE","deletedAt":"1999-12-31T00:00:00Z"}]""")]
    [InlineData("""[{"taxId":"7330638410","alias":"urn:mail:defaultpk@ornek.com","title":"A","postBoxType":"PK","aliasType":"INVOICE","deletedAt":"2026-10-21T00:00:00Z"}]""")]
    [InlineData("""[{"taxId":"1234567890","alias":"urn:mail:defaultpk@baska.com","title":"B","postBoxType":"PK","aliasType":"INVOICE"}]""")]
    [InlineData("""[{"taxId":"7330638410","alias":"urn:mail:irsaliyepk@ornek.com","title":"A","postBoxType":"PK","aliasType":"DESPATCH_ADVICE"}]""")]
    [InlineData("{}")]
    [InlineData("not json")]
    public async Task An_uncertain_taxpayer_answer_is_unknown(string body)
    {
        var (client, _) = Client(TaxpayerHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) }));

        Assert.Equal(EInvoiceTaxpayerState.Unknown, (await client.LookupTaxpayer(Context(), "7330638410", CancellationToken.None)).State);
    }

    // Owner, 25 Dec 2026: an answered list without a live row for the identity is "not a taxpayer", as the 404. The log tells which
    // it was in numbers only; the answer is certain, so the preview keeps it, and the worker's fresh question reads the same.
    [Theory]
    [InlineData("[]", "Rows=0 DeletedRows=0 InvoiceRows=0 DespatchRows=0 SenderRows=0")]
    [InlineData("""[{"taxId":"7330638410","alias":"urn:mail:eskipk@ornek.com","title":"ESKİ","postBoxType":"PK","aliasType":"INVOICE","deletedAt":"2025-01-01T00:00:00Z"}]""",
        "Rows=1 DeletedRows=1 InvoiceRows=0 DespatchRows=0 SenderRows=0")]
    public async Task An_answered_list_without_a_live_row_means_not_registered(string body, string counts)
    {
        var log = new LineLogger();
        var (client, clock) = Client(TaxpayerHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) }), log);

        foreach (var _ in new[] { "preview", "worker" })
            Assert.Equal(EInvoiceTaxpayerLookup.NotRegistered().State, (await client.LookupTaxpayer(Context(), "7330638410", CancellationToken.None)).State);

        Assert.All(log.Lines, line => Assert.Contains(counts, line, StringComparison.Ordinal));
        Assert.Equal(2, log.Lines.Count);
        Assert.DoesNotContain(log.Lines, line => line.Contains("7330638410", StringComparison.Ordinal) || line.Contains("ESKİ", StringComparison.Ordinal) || line.Contains("urn:mail", StringComparison.Ordinal));
        var cache = new TrendyolEFaturamTaxpayerCache(clock);
        var connection = Guid.NewGuid();
        cache.Set(connection, "7330638410", TrendyolEFaturamJsonMapper.TaxPayers(body, "7330638410"));
        Assert.True(cache.TryGet(connection, "7330638410", out _));
    }

    private sealed class LineLogger : Microsoft.Extensions.Logging.ILogger<TrendyolEFaturamHttpClient>
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception) is var line && line.StartsWith("E-Faturam taxpayer lookup.", StringComparison.Ordinal)) Lines.Add(line);
        }
    }

    [Fact]
    public void Taxpayer_cache_keeps_certain_answers_for_a_day_only()
    {
        var clock = new MutableClock { Now = Start };
        var cache = new TrendyolEFaturamTaxpayerCache(clock);
        var connection = Guid.NewGuid();

        cache.Set(connection, "7330638410", EInvoiceTaxpayerLookup.NotRegistered());
        cache.Set(connection, "1234567890", EInvoiceTaxpayerLookup.Unknown("EFATURAM_TIMEOUT"));

        Assert.True(cache.TryGet(connection, "7330638410", out _));
        Assert.False(cache.TryGet(connection, "1234567890", out _));
        Assert.False(cache.TryGet(Guid.NewGuid(), "7330638410", out _));
        clock.Now = Start + TrendyolEFaturamTaxpayerCache.Lifetime;
        Assert.False(cache.TryGet(connection, "7330638410", out _));
    }

    private static SessionHandler TaxpayerHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => new(request =>
    {
        if (request.RequestUri!.AbsolutePath.EndsWith("/signin", StringComparison.Ordinal)) return SignInResponse(Start.AddMinutes(30));
        Assert.Equal("/api/invoice/taxpayers/7330638410", request.RequestUri.AbsolutePath);
        Assert.Equal("?showDeleted=false", request.RequestUri.Query);
        return respond(request);
    });

    private static (TrendyolEFaturamHttpClient Client, MutableClock Clock) Client(HttpMessageHandler handler, Microsoft.Extensions.Logging.ILogger<TrendyolEFaturamHttpClient>? logger = null)
    {
        var clock = new MutableClock { Now = Start };
        var client = new TrendyolEFaturamHttpClient(
            new FixedHttpClientFactory(handler),
            null!,
            new ConfigurationBuilder().Build(),
            Options.Create(new TrendyolEFaturamOptions()),
            null!,
            clock,
            logger ?? NullLogger<TrendyolEFaturamHttpClient>.Instance,
            new TrendyolEFaturamTokenCache(clock),
            new TrendyolEFaturamTaxpayerCache(clock));
        return (client, clock);
    }

    private static TrendyolEFaturamRequestContext Context(Guid? credentialId = null) => new(
        new PlatformConnection { PlatformCode = "TRENDYOL_EFATURAM", Environment = "STAGE", DisplayName = "E-Faturam", ExternalStoreId = "store", Status = "ACTIVE", ApiVersion = "1.0.0" },
        new Uri("https://stage-apigateway.example.test/"),
        new TrendyolEFaturamCredentialPayload("fatura@example.test", "test-only"),
        new TrendyolEFaturamConnectionSettings(false),
        credentialId ?? Guid.NewGuid());

    private static HttpResponseMessage SignInResponse(DateTimeOffset? expiresAt)
    {
        var claims = new Dictionary<string, object> { ["companyId"] = 41, ["userId"] = 7 };
        if (expiresAt is { } exp) claims["exp"] = exp.ToUnixTimeSeconds();
        static string Segment(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var token = $"{Segment("{\"alg\":\"none\"}")}.{Segment(JsonSerializer.Serialize(claims))}.signature";
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        response.Headers.TryAddWithoutValidation("x-access-token", token);
        return response;
    }

    private sealed class MutableClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FixedHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class SessionHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int SignInCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/signin", StringComparison.Ordinal)) SignInCount++;
            return Task.FromResult(respond(request));
        }
    }
}
