using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Ai;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.SizeCharts;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A hazır cevap at version 1-9 has an If-Match of four characters ("v1" in quotes); the template endpoints refused
// anything shorter than five, so a new template could be neither edited nor deleted from the panel (found 15 Nov 2026 by
// ApiResponseSchemaTests).
[Collection("postgres-integration")]
public sealed class QuestionTemplateIfMatchTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    [PostgreSqlFact]
    public async Task ANewTemplateIsEditedAndDeletedWithItsSingleDigitVersion()
    {
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Operations, ownNetwork: true);
        using (client)
        using (signIn)
        {
            using var created = await client.SendAsync(Request(HttpMethod.Post, "/api/v1/question-templates", csrf, new { title = "Kargo", text = "Yarın kargoda." }));
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var template = await created.Content.ReadFromJsonAsync<JsonElement>();
            var id = template.GetProperty("id").GetGuid();
            Assert.Equal(1, template.GetProperty("version").GetInt64());

            using var updated = await client.SendAsync(Request(HttpMethod.Put, $"/api/v1/question-templates/{id}", csrf, new { title = "Kargo", text = "Bugün kargoda." }, "\"v1\""));
            Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
            var version = (await updated.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("version").GetInt64();

            using var stale = await client.SendAsync(Request(HttpMethod.Delete, $"/api/v1/question-templates/{id}", csrf, null, "\"v1\""));
            Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
            using var deleted = await client.SendAsync(Request(HttpMethod.Delete, $"/api/v1/question-templates/{id}", csrf, null, $"\"v{version}\""));
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);

            using var malformed = await client.SendAsync(Request(HttpMethod.Delete, $"/api/v1/question-templates/{id}", csrf, null, "\"v\""));
            Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        }
    }

    // API-GUVENLIK-8 (owner decision 16 Nov 2026): creating a template and drawing a size chart take an Idempotency-Key; the
    // same request with the same key replays the first answer and creates (or draws, a paid call) nothing again.
    [PostgreSqlFact]
    public async Task ATemplateAndASizeChartAreKeyProtected_ARepeatReplaysTheFirstAnswer()
    {
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Operations, ownNetwork: true);
        using (client)
        using (signIn)
        {
            var title = $"Tekrar {fixture.Run}";
            using (var withoutKey = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/question-templates", csrf, new { title, text = "Bir kez." })))
            {
                Assert.Equal(HttpStatusCode.BadRequest, withoutKey.StatusCode);
                Assert.Equal("IDEMPOTENCY_KEY_REQUIRED", (await ApiTestHost.ProblemAsync(withoutKey)).GetProperty("code").GetString());
            }
            var key = $"template-{Guid.NewGuid():N}";
            Guid firstId;
            using (var first = await client.SendAsync(Keyed(HttpMethod.Post, "/api/v1/question-templates", csrf, new { title, text = "Bir kez." }, key)))
            {
                Assert.Equal(HttpStatusCode.Created, first.StatusCode);
                firstId = (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            }
            using (var repeat = await client.SendAsync(Keyed(HttpMethod.Post, "/api/v1/question-templates", csrf, new { title, text = "Bir kez." }, key)))
            {
                Assert.Equal(HttpStatusCode.Created, repeat.StatusCode);
                Assert.Equal("true", repeat.Headers.GetValues("Idempotency-Replayed").Single());
                Assert.Equal(firstId, (await repeat.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid());
            }
            using (var list = await client.GetAsync("/api/v1/question-templates"))
                Assert.Single((await list.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray(), item => item.GetProperty("title").GetString() == title);

        }

        // Drawn for the installation's own workspace alone (HostWorkspace).
        await using (var scope = fixture.Host!.Services.CreateAsyncScope())
            await HostMarker.SetAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), fixture.TenantId);
        // The chart is drawn for real here (a fake client stands in for Claude), so the repeat has a paid call to skip.
        var productId = await SeedSizedProductAsync();
        var claude = new CountingClaude();
        using var host = fixture.Host!.WithWebHostBuilder(builder => builder.ConfigureTestServices(services => services.AddSingleton<IClaudeClient>(claude)));
        using var operations = host.CreateClient();
        var chartCsrf = await fixture.Host.CsrfAsync(operations);
        using (var login = await operations.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/login", chartCsrf, new { email = fixture.Email(MembershipRole.Operations), password = ApiEndToEndFixture.Password })))
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        var chart = $"/api/v1/products/{productId}/size-chart/generate";
        var measurements = new { columns = CountingClaude.Columns, rows = new[] { new { size = "M", values = new decimal?[] { 50m } } } };
        using (var withoutKey = await operations.SendAsync(ApiTestHost.Json(HttpMethod.Post, chart, chartCsrf, measurements)))
        {
            Assert.Equal(HttpStatusCode.BadRequest, withoutKey.StatusCode);
            Assert.Equal("IDEMPOTENCY_KEY_REQUIRED", (await ApiTestHost.ProblemAsync(withoutKey)).GetProperty("code").GetString());
        }
        var chartKey = $"size-chart-{Guid.NewGuid():N}";
        string firstAnswer;
        using (var first = await operations.SendAsync(Keyed(HttpMethod.Post, chart, chartCsrf, measurements, chartKey)))
        {
            firstAnswer = await first.Content.ReadAsStringAsync();
            Assert.True(first.StatusCode == HttpStatusCode.OK, firstAnswer);
        }
        using (var repeat = await operations.SendAsync(Keyed(HttpMethod.Post, chart, chartCsrf, measurements, chartKey)))
        {
            Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
            Assert.Equal("true", repeat.Headers.GetValues("Idempotency-Replayed").Single());
            Assert.Equal(firstAnswer, await repeat.Content.ReadAsStringAsync());
        }
        Assert.Equal(1, claude.Runs);
    }

    // A product with one size (M) in the fixture's tenant, and that tenant's Claude key and size chart skill.
    private async Task<Guid> SeedSizedProductAsync()
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTimeOffset.UtcNow;
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, Title = $"Beden {fixture.Run}", Description = "", VatRate = 10m, VatInclusion = "INCLUDED", DefaultListPrice = 0m, DefaultSalePrice = 0m, CreatedAt = now, UpdatedAt = now, Version = 1 };
        var option = new ProductOption { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, ProductId = product.Id, Label = "Beden", NormalizedKey = "BEDEN", SortOrder = 0 };
        db.Products.Add(product);
        db.ProductOptions.Add(option);
        db.ProductOptionValues.Add(new ProductOptionValue { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, OptionId = option.Id, Label = "M", NormalizedKey = "M", SortOrder = 0 });
        await db.SaveChangesAsync();
        var settings = scope.ServiceProvider.GetRequiredService<AiSettingsService>();
        await settings.SaveAsync(fixture.TenantId, Guid.Empty, "test", "sk-ant-api03-e2e-size-chart-replay-0000", "claude-sonnet-5-5", null, CancellationToken.None);
        await settings.RecordSkillAsync(fixture.TenantId, Guid.Empty, "test", AiSkillCatalog.Find(AiSkillCatalog.SizeChartKey)!, new ClaudeSkillUpload("skill_e2e", "1"), CancellationToken.None);
        return product.Id;
    }

    // The bundled skill's answer for the chart above: a picture and the table it was drawn from. Counts the paid runs.
    private sealed class CountingClaude : IClaudeClient
    {
        public static readonly string[] Columns = ["Göğüs"];
        public int Runs { get; private set; }
        public Task<ClaudeUsage> TestAsync(string apiKey, string model, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ClaudeSkillUpload> UploadSkillAsync(string apiKey, string displayTitle, IReadOnlyList<ClaudeSkillFile> files, string? existingSkillId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ClaudeSkillResult> RunSkillAsync(ClaudeSkillRequest request, CancellationToken cancellationToken)
        {
            Runs++;
            return Task.FromResult(new ClaudeSkillResult("end_turn", "OK", [new("file_img", "beden-tablosu.jpg"), new("file_table", "beden-tablosu.json")], new ClaudeUsage(1500, 400, 0, 0), null));
        }

        public Task<byte[]> DownloadFileAsync(string apiKey, string fileId, long maxBytes, CancellationToken cancellationToken) => Task.FromResult(fileId == "file_img"
            ? SizeChartRulesTests.Jpeg(SizeChartService.Width, SizeChartService.Height)
            : JsonSerializer.SerializeToUtf8Bytes(new { unit = "cm", columns = Columns, rows = new[] { new { size = "M", values = new[] { "50" } } } }));
    }

    private static HttpRequestMessage Keyed(HttpMethod method, string path, string csrf, object body, string key)
    {
        var request = ApiTestHost.Json(method, path, csrf, body);
        request.Headers.Add("Idempotency-Key", key);
        return request;
    }

    private static HttpRequestMessage Request(HttpMethod method, string path, string csrf, object? body, string? ifMatch = null)
    {
        var request = ApiTestHost.Json(method, path, csrf, body);
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        if (ifMatch is not null) request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        return request;
    }
}
