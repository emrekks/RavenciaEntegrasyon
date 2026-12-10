using System.Net;
using System.Text.Json;
using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner decision, 10 Dec 2026: with external writes off no call goes to a marketplace or an invoice provider, a test
// environment included. The REAL Trendyol and E-Faturam adapters run against a database connection in the STAGE environment
// and a recording HTTP handler: with either switch (the server's flag, the connection's own) off a write returns its refusal
// and the handler sees no request at all; with both on the request goes out as before. The marketplace and the provider are
// never reached: the handler answers every request itself.
[Collection("postgres-integration")]
public sealed class StageWriteSwitchAdapterPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Start = JobGolden.Start;

    private sealed class CountingHandler : HttpMessageHandler
    {
        public int Requests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{}") });
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static string Switch(bool on) => on ? "true" : "false";

    private async Task<GoldenRun> SeedAsync(string platform, string store, string settingsJson, string apiVersion, string credentialType, string credentialJson, IDataProtectionProvider protection, bool global)
    {
        var run = new GoldenRun(fixture, platform) { Environment = "STAGE", ExternalStoreId = store, ConnectionSettingsJson = settingsJson };
        run.Settings["FeatureFlags:ExternalWrites"] = Switch(global);
        await run.SeedAsync(db =>
        {
            run.Connection.ApiVersion = apiVersion;
            db.PlatformCredentials.Add(new PlatformCredential
            {
                Id = run.NewId(),
                TenantId = run.Tenant.Id,
                ConnectionId = run.Connection.Id,
                CredentialType = credentialType,
                ProtectedPayload = BoundSecret.ProtectForConnection(protection.CreateProtector(BoundSecret.CredentialPurpose), run.Tenant.Id, run.Connection.Id, credentialJson),
                MaskedHint = "test",
                CreatedAt = Start,
                Version = 1
            });
        });
        return run;
    }

    private async Task RetireAsync(GoldenRun run)
    {
        await using var db = fixture.CreateContext();
        await db.PlatformConnections.Where(x => x.Id == run.Connection.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, "DELETED"));
    }

    [PostgreSqlTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task TheTrendyolTestStoreSendsNothingWithAWriteSwitchOff(bool global, bool connectionSwitch)
    {
        var protection = new EphemeralDataProtectionProvider();
        var settings = $$"""{"UserAgentIdentity":"2738 - RavenciaTest","ExternalWritesEnabled":{{Switch(connectionSwitch)}}}""";
        var run = await SeedAsync("TRENDYOL", "2738", settings, "V2", "TRENDYOL_API_KEY", JsonSerializer.Serialize(new { ApiKey = "test-key", ApiSecret = "test-secret" }), protection, global);
        try
        {
            await using var db = fixture.CreateContext();
            var handler = new CountingHandler();
            var options = Options.Create(new TrendyolOptions());
            var client = new TrendyolHttpClient(new Factory(handler), new TrendyolAuthenticationHandler(db, protection, options, NullLogger<TrendyolAuthenticationHandler>.Instance),
                new ConfigurationBuilder().AddInMemoryCollection(run.Settings).Build(), options, new FrozenClock(Start), NullLogger<TrendyolHttpClient>.Instance);
            var context = new AdapterContext(run.Tenant.Id, run.Connection.Id, "stage-switches", "stage-switches", Start.AddMinutes(1));

            var testOrder = await client.CreateStageTestOrderAsync(context with { IsStageCapabilityProbe = true }, "8690000000001", CancellationToken.None);
            var answer = await client.AnswerQuestionAsync(context, "1", "PRODUCT", "Bu bir deneme cevabıdır, gönderilmemelidir.", CancellationToken.None);

            if (global && connectionSwitch) Assert.True(handler.Requests >= 2, $"both switches on: the two writes must reach the marketplace, saw {handler.Requests} request(s)");
            else
            {
                Assert.Equal(0, handler.Requests);
                Assert.False(testOrder.IsSuccess);
                Assert.False(answer.IsSuccess);
                Assert.Equal("EXTERNAL_WRITES_DISABLED", answer.Error!.Code);
            }
        }
        finally { await RetireAsync(run); }
    }

    [PostgreSqlTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task TheEFaturamTestAccountSendsNothingWithAWriteSwitchOff(bool global, bool connectionSwitch)
    {
        var protection = new EphemeralDataProtectionProvider();
        var settings = $$"""{"ExternalWritesEnabled":{{Switch(connectionSwitch)}}}""";
        var run = await SeedAsync("TRENDYOL_EFATURAM", "Ravencia - Ravencia", settings, "1.0.0", "EMAIL_PASSWORD", JsonSerializer.Serialize(new { Email = "fatura@example.test", Password = "test-only" }), protection, global);
        try
        {
            await using var db = fixture.CreateContext();
            var handler = new CountingHandler();
            var options = Options.Create(new TrendyolEFaturamOptions());
            var clock = new FrozenClock(Start);
            var client = new TrendyolEFaturamHttpClient(new Factory(handler), new TrendyolEFaturamAuthenticationHandler(db, protection, options),
                new ConfigurationBuilder().AddInMemoryCollection(run.Settings).Build(), options, null!, clock, NullLogger<TrendyolEFaturamHttpClient>.Instance,
                new TrendyolEFaturamTokenCache(clock), new TrendyolEFaturamTaxpayerCache(clock));
            var context = new AdapterContext(run.Tenant.Id, run.Connection.Id, "stage-switches", "stage-switches", Start.AddMinutes(1));

            // The provider answers every sign-in with a refusal, so a write that passes the gate ends at the sign-in; the
            // submission itself is never built.
            var submit = await client.SubmitAsync(context, new InvoiceSubmission(Guid.NewGuid(), "local-1", "EARSIVFATURA", "TRY", "{}", "hash"), CancellationToken.None);

            Assert.False(submit.IsSuccess);
            if (global && connectionSwitch) Assert.True(handler.Requests >= 1, "both switches on: the write must reach the provider's sign-in");
            else
            {
                Assert.Equal(0, handler.Requests);
                Assert.Contains("izinleri kapalı", submit.Error!.SafeMessage, StringComparison.Ordinal);
            }
        }
        finally { await RetireAsync(run); }
    }
}
