using System.Data.Common;
using System.Net;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The owner's "PttAVM REST okuma denemesi" (6 Dec 2026): one get-by-barcodes read per documented header shape, stopping at
// the first answer past authentication, each outcome class named, no write endpoint, no credential in the result or the log.
public sealed class PttAvmRestReadProbeTests
{
    private const string Username = "ravencia-api-user";
    private const string Password = "S3cr3t&<pass>";
    private const string Model = "MDL-1";
    private const string Variant = "MDL-1-S";

    // The documented answer (offline pttavm-api-son.md, "Barkod Kontrol Bulk"), shortened to the fields the probe reads.
    private const string WithVariants = """
        [{"urunId":1523,"shopId":1,"barkod":"MDL-1","urunAdi":"Gömlek","miktar":14,"kdVsiz":208.25,"kdVli":249.9,"kdvOran":20,"aktif":true,"mevcut":true,"resim1Url":null,
          "variantListesi":[{"durum":"Mevcut","anaUrunKodu":"MDL-1","variantBarkod":"MDL-1-S","variant1Deger":"S","miktar":4,"fiyat":0,"fiyatFarkiMi":true},
                            {"durum":"Mevcut","anaUrunKodu":"MDL-1","variantBarkod":"MDL-1-M","variant1Deger":"M","miktar":10,"fiyat":15.5,"fiyatFarkiMi":true}]}]
        """;

    private const string WithoutVariants = """[{"urunId":1523,"barkod":"MDL-1","miktar":14,"kdVli":249.9,"aktif":true,"variantListesi":[]}]""";

    // A price written as text with a comma is unknown (RemoteJson's rule), not a hundred times itself.
    [Fact]
    public async Task APriceWrittenAsTextWithACommaIsUnknown()
    {
        var handler = new FakeHandler(_ => Json(HttpStatusCode.OK, """[{"barkod":"MDL-1","miktar":"14","kdVli":"249,90","kdVsiz":"208.25","aktif":true,"variantListesi":[]}]"""));
        var model = (await Probe(handler).RunAsync(Account(), Model, Variant, CancellationToken.None)).Samples.Single(x => x.Kind == "MODEL");

        Assert.Equal((14m, null, 208.25m), (model.Quantity, model.PriceWithVat, model.PriceWithoutVat));
    }

    [Fact]
    public async Task AnAnswerWithVariantCodesAndStockIsOkWithVariantsAfterOneDocumentedRead()
    {
        var handler = new FakeHandler(_ => Json(HttpStatusCode.OK, WithVariants));
        var result = await Probe(handler).RunAsync(Account(), Model, Variant, CancellationToken.None);

        Assert.Equal(PttAvmRestReadProbe.OkWithVariants, result.Verdict);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal("https://integration-api.pttavm.com/api/v1/products/get-by-barcodes", request.Uri);
        Assert.Equal(Username, request.Headers["Api-Key"]);
        Assert.Equal(Password, request.Headers["access-token"]);
        Assert.True(Guid.TryParse(request.Headers["X-Correlation-Id"], out _));
        Assert.False(request.Headers.ContainsKey("Authorization"));
        Assert.Equal(["MDL-1", "MDL-1-S"], JsonDocument.Parse(request.Body!).RootElement.GetProperty("barcodes").EnumerateArray().Select(x => x.GetString()));

        var attempt = Assert.Single(result.Attempts);
        Assert.Equal(("A1", 200, "/api/v1/products/get-by-barcodes"), (attempt.Label, attempt.HttpStatus!.Value, attempt.Path));
        Assert.True(attempt.ResponseBytes > 0);
        Assert.Contains("variantListesi[].variantBarkod", attempt.Fields);
        Assert.Contains("kdVli", attempt.Fields);
        Assert.DoesNotContain("resim1Url", attempt.Fields);
        var model = result.Samples.Single(x => x.Kind == "MODEL");
        Assert.Equal((true, "PRODUCT", 14m, 249.9m, (bool?)true, 2, 2, 2), (model.Found, model.MatchedAs, model.Quantity!.Value, model.PriceWithVat!.Value, model.Active, model.VariantCount, model.VariantsWithCodeAndStock, model.VariantsWithPrice));
        var variant = result.Samples.Single(x => x.Kind == "VARIANT");
        Assert.Equal((true, "VARIANT", 4m, 0m), (variant.Found, variant.MatchedAs, variant.VariantQuantity!.Value, variant.VariantPrice!.Value));
        Assert.Contains("çalıştı", result.Summary);
        Assert.StartsWith("OK_WITH_VARIANTS | model MDL-1 varyant MDL-1-S | A1 integration-api.pttavm.com/api/v1/products/get-by-barcodes 200 OK_WITH_VARIANTS", result.AuditReason());
    }

    [Fact]
    public async Task ProductRowsWithoutVariantCodesAreOkWithoutVariants()
    {
        var result = await Probe(new FakeHandler(_ => Json(HttpStatusCode.OK, WithoutVariants))).RunAsync(Account(), Model, Variant, CancellationToken.None);

        Assert.Equal(PttAvmRestReadProbe.OkWithoutVariants, result.Verdict);
        Assert.Single(result.Attempts);
        Assert.False(result.Samples.Single(x => x.Kind == "VARIANT").Found);
        Assert.True(result.Samples.Single(x => x.Kind == "MODEL").Found);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "[]")]
    [InlineData(HttpStatusCode.NotFound, """{"message":"Ürün bulunamadı"}""")]
    public async Task AnEmptyListOr404IsNotFoundAndEndsTheProbe(HttpStatusCode status, string body)
    {
        var handler = new FakeHandler(_ => Json(status, body));
        var result = await Probe(handler).RunAsync(Account(), Model, Variant, CancellationToken.None);

        Assert.Equal(PttAvmRestReadProbe.NotFound, result.Verdict);
        Assert.Single(handler.Requests);
        Assert.Empty(result.Samples);
    }

    [Fact]
    public async Task RefusedCredentialsTryTheThreeShapesOnceEachAndNeverLeakThem()
    {
        var handler = new FakeHandler(_ => Json(HttpStatusCode.Unauthorized, $$"""{"message":"Api key {{Username}} / {{Password}} geçersiz"}"""));
        var result = await Probe(handler).RunAsync(Account(), Model, Variant, CancellationToken.None);

        Assert.Equal(PttAvmRestReadProbe.AuthRefused, result.Verdict);
        Assert.Equal(3, handler.Requests.Count);
        Assert.All(handler.Requests, x => Assert.Equal("POST", x.Method));
        Assert.All(handler.Requests, x => Assert.EndsWith("/api/v1/products/get-by-barcodes", x.Uri, StringComparison.Ordinal));
        Assert.Equal(Username, handler.Requests[0].Headers["Api-Key"]);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Username}:{Password}")), handler.Requests[1].Headers["Authorization"]);
        Assert.False(handler.Requests[1].Headers.ContainsKey("Api-Key"));
        Assert.StartsWith("https://integrator-core-api.prod.pttavm.com/", handler.Requests[2].Uri, StringComparison.Ordinal);
        Assert.Equal(["A1", "A2", "A3"], result.Attempts.Select(x => x.Label));
        Assert.All(result.Attempts, x => Assert.Equal((401, PttAvmRestReadProbe.AuthRefused), (x.HttpStatus!.Value, x.Outcome)));
        Assert.Equal("Api key *** / *** geçersiz", result.Attempts[0].Note);

        var answer = JsonSerializer.Serialize(result) + result.AuditReason();
        Assert.DoesNotContain(Password, answer, StringComparison.Ordinal);
        Assert.DoesNotContain(Username, answer, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("reddetti", result.Summary);
    }

    [Fact]
    public async Task AnAnswerThatNeverComesIsTimeout()
    {
        var handler = new FakeHandler(async (_, token) => { await Task.Delay(Timeout.InfiniteTimeSpan, token); return Json(HttpStatusCode.OK, "[]"); });
        var probe = new PttAvmRestReadProbe(new ProbeClientFactory(handler), null!, null!, TimeProvider.System, NullLogger<PttAvmRestReadProbe>.Instance)
        {
            RequestTimeout = TimeSpan.FromMilliseconds(150),
            ProbeBudget = TimeSpan.FromSeconds(10)
        };
        var result = await probe.RunAsync(Account(), Model, Variant, CancellationToken.None);

        Assert.Equal(PttAvmRestReadProbe.TimedOut, result.Verdict);
        Assert.All(result.Attempts, x => Assert.Equal((null, PttAvmRestReadProbe.TimedOut), (x.HttpStatus, x.Outcome)));
        Assert.Equal(3, result.Attempts.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, """{"title":"Sunucu hatası"}""", "application/json")]
    [InlineData(HttpStatusCode.OK, "<!DOCTYPE html><html>giriş</html>", "text/html")]
    [InlineData(HttpStatusCode.OK, """{"isSuccess":false}""", "application/json")]
    [InlineData(HttpStatusCode.BadRequest, """{"errors":{"barcodes":["required"]}}""", "application/json")]
    public async Task AnyOtherAnswerIsOther(HttpStatusCode status, string body, string contentType)
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, contentType) });
        var result = await Probe(handler).RunAsync(Account(), Model, Variant, CancellationToken.None);

        Assert.Equal(PttAvmRestReadProbe.Other, result.Verdict);
        Assert.Equal(3, result.Attempts.Count);
        Assert.All(result.Attempts, x => Assert.Equal(PttAvmRestReadProbe.Other, x.Outcome));
    }

    [Fact]
    public async Task TheProbeReadsInThePttAvmReadBucket()
    {
        Assert.Equal("reads", PttAvmRateLimitHandler.BucketFor(PttAvmRestReadProbe.Operation));
        var handler = new FakeHandler(_ => Json(HttpStatusCode.OK, WithVariants));
        await Probe(handler).RunAsync(Account(), Model, Variant, CancellationToken.None);
        Assert.Equal(PttAvmRateLimitHandler.AccountKey(Username), handler.Requests.Single().AccountKey);
    }

    internal static PttAvmRestReadProbe Probe(HttpMessageHandler handler, ILogger<PttAvmRestReadProbe>? logger = null, AppDbContext? db = null, PttAvmAuthenticationHandler? authentication = null) =>
        new(new ProbeClientFactory(handler), authentication!, db!, TimeProvider.System, logger ?? NullLogger<PttAvmRestReadProbe>.Instance);

    internal static PttAvmRequestContext Account() => new(
        new PlatformConnection { Id = Guid.NewGuid(), PlatformCode = "PTTAVM", Environment = "PRODUCTION", Status = "ACTIVE", DisplayName = "PttAVM", ExternalStoreId = "123456", ApiVersion = "V1", SettingsJson = "{}" },
        Username, Password);

    internal static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    internal sealed record CapturedRequest(string Method, string Uri, Dictionary<string, string> Headers, string? Body, string? AccountKey);

    internal sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : this((request, _) => Task.FromResult(respond(request))) { }

        public List<CapturedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = request.Headers.ToDictionary(x => x.Key, x => string.Join(",", x.Value), StringComparer.OrdinalIgnoreCase);
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new(request.Method.Method, request.RequestUri!.ToString(), headers, body,
                request.Options.TryGetValue(PttAvmRateLimitHandler.AccountKeyOption, out var account) ? account : null));
            return await respond(request, cancellationToken);
        }
    }

    // The probe's client as registered: the PTT AVM rate-limit handler (here without the shared bucket) in front of the wire.
    internal sealed class ProbeClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal("PttAvmRestProbe", name);
            return new HttpClient(new PttAvmRateLimitHandler(Options.Create(new PttAvmOptions()), TimeProvider.System) { InnerHandler = handler }, disposeHandler: false);
        }
    }

    internal sealed class CapturingLogger : ILogger<PttAvmRestReadProbe>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }
}

// The whole probe against PostgreSQL: the stored credential is read, the samples are chosen from the panel's links, and the
// only statements it runs are reads; the connection, its status and errors, the catalogue and offers keep every value.
[Collection("postgres-integration")]
public sealed class PttAvmRestReadProbePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task TheProbeOnlyReadsThePanelAndCallsNoWriteEndpoint()
    {
        var now = DateTimeOffset.UtcNow;
        var protection = new EphemeralDataProtectionProvider();
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"ptt-rest-{Guid.NewGuid():N}"[..30], DisplayName = "rest", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "PTTAVM", Environment = "PRODUCTION", DisplayName = "PTT AVM", ExternalStoreId = "123456", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}", Version = 1, LastErrorCode = "PREVIOUS", LastErrorClass = "Authentication" };
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(connection);
            seed.PlatformCredentials.Add(new PlatformCredential
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                ConnectionId = connection.Id,
                CredentialType = "USERNAME_PASSWORD",
                MaskedHint = "***",
                CreatedAt = now,
                Version = 1,
                ProtectedPayload = BoundSecret.ProtectForConnection(protection.CreateProtector("MarketplaceHub.PlatformCredential.v1"), tenant.Id, connection.Id, """{"Username":"ravencia-api-user","Password":"S3cr3t&<pass>"}""")
            });
            // Model "MDL-B" has two linked variants, "MDL-A" one: the probe picks MDL-B and its first barcode in order.
            foreach (var (code, sizes) in new[] { ("MDL-A", new[] { "S" }), ("MDL-B", new[] { "M", "L" }) })
            {
                var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = code, Description = "rest", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
                seed.Products.Add(product);
                seed.MarketplaceProductLinks.Add(new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ProductId = product.Id, ExternalId = $"id-{code}", ExternalCode = code });
                foreach (var size in sizes)
                {
                    var sku = $"{code}-{size}";
                    var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = sku, SkuNormalized = sku, Barcode = sku, BarcodeNormalized = sku, ModelCode = code, OptionSignature = $"Beden={size}", CreatedAt = now, UpdatedAt = now };
                    seed.ProductVariants.Add(variant);
                    seed.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = variant.Id, ExternalId = $"{code}/{size}", ExternalBarcode = $"BC-{sku}", ExternalSku = sku, Version = 1 });
                }
            }
            await seed.SaveChangesAsync();
        }

        var statements = new StatementRecorder();
        await using var db = fixture.CreateContextWith(statements);
        var handler = new PttAvmRestReadProbeTests.FakeHandler(_ => PttAvmRestReadProbeTests.Json(HttpStatusCode.Unauthorized, "{}"));
        var logger = new PttAvmRestReadProbeTests.CapturingLogger();
        var probe = PttAvmRestReadProbeTests.Probe(handler, logger, db, new PttAvmAuthenticationHandler(db, protection, NullLogger<PttAvmAuthenticationHandler>.Instance));

        var result = await probe.RunAsync(tenant.Id, connection.Id, CancellationToken.None);

        Assert.Equal((PttAvmRestReadProbe.AuthRefused, "MDL-B", "BC-MDL-B-L"), (result.Verdict, result.ModelBarcode, result.VariantBarcode));
        Assert.Equal(3, handler.Requests.Count);
        Assert.All(handler.Requests, x => Assert.Equal(("POST", true), (x.Method, x.Uri.EndsWith("/api/v1/products/get-by-barcodes", StringComparison.Ordinal))));
        Assert.NotEmpty(statements.Commands);
        Assert.All(statements.Commands, sql => Assert.StartsWith("SELECT", sql.TrimStart(), StringComparison.OrdinalIgnoreCase));
        Assert.False(db.ChangeTracker.HasChanges());

        await using var check = fixture.CreateContext();
        var stored = await check.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == connection.Id);
        Assert.Equal(("ACTIVE", "PREVIOUS", "Authentication", 1L, (DateTimeOffset?)null), (stored.Status, stored.LastErrorCode, stored.LastErrorClass, stored.Version, stored.LastTestedAt));
        var line = Assert.Single(logger.Messages);
        Assert.StartsWith("PTTAVM_REST_PROBE", line, StringComparison.Ordinal);
        Assert.DoesNotContain("S3cr3t", line, StringComparison.Ordinal);
        Assert.DoesNotContain("ravencia-api-user", line, StringComparison.Ordinal);
    }

    [PostgreSqlFact]
    public async Task WithoutAModelOfTwoLinkedVariantsNothingIsSent()
    {
        var now = DateTimeOffset.UtcNow;
        var protection = new EphemeralDataProtectionProvider();
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"ptt-rest-{Guid.NewGuid():N}"[..30], DisplayName = "rest", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "PTTAVM", Environment = "PRODUCTION", DisplayName = "PTT AVM", ExternalStoreId = "123456", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}", Version = 1 };
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(connection);
            seed.PlatformCredentials.Add(new PlatformCredential
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                ConnectionId = connection.Id,
                CredentialType = "USERNAME_PASSWORD",
                MaskedHint = "***",
                CreatedAt = now,
                Version = 1,
                ProtectedPayload = BoundSecret.ProtectForConnection(protection.CreateProtector("MarketplaceHub.PlatformCredential.v1"), tenant.Id, connection.Id, """{"Username":"u","Password":"p"}""")
            });
            await seed.SaveChangesAsync();
        }
        await using var db = fixture.CreateContext();
        var handler = new PttAvmRestReadProbeTests.FakeHandler(_ => PttAvmRestReadProbeTests.Json(HttpStatusCode.OK, "[]"));
        var result = await PttAvmRestReadProbeTests.Probe(handler, null, db, new PttAvmAuthenticationHandler(db, protection, NullLogger<PttAvmAuthenticationHandler>.Instance)).RunAsync(tenant.Id, connection.Id, CancellationToken.None);

        Assert.Equal(PttAvmRestReadProbe.NotRun, result.Verdict);
        Assert.Empty(handler.Requests);
        Assert.Empty(result.Attempts);
    }

    private sealed class StatementRecorder : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
