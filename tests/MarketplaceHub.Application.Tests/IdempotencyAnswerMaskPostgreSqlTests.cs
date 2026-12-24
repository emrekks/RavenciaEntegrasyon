using System.Text;
using System.Text.Json;
using MarketplaceHub.Api.Catalog;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// 72-2: the answer kept for a day under a request's key never holds a connection's keys, although a marketplace's refusal quotes
// them; the caller is answered with the text as it came. Invented keys only.
[Collection("postgres-integration")]
public sealed class IdempotencyAnswerMaskPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string SavedKey = "kayitli-anahtar&7Q+ğ";
    private const string TypedKey = "yazilan-anahtar-9ZX";

    [PostgreSqlTheory]
    // A route that names no connection (all the tenant's keys), one that names it, and a credential save with keys not saved yet.
    [InlineData("/api/v1/returns/1/decisions", false)]
    [InlineData("/api/v1/connections/{0}/test-jobs", false)]
    [InlineData("/api/v1/connections/{0}/credential", true)]
    public async Task ARefusalThatQuotesAKeyIsKeptMasked(string route, bool typed)
    {
        var (sent, kept) = await RunAsync(route, StatusCodes.Status422UnprocessableEntity, readable: true);

        Assert.Contains(SavedKey, Title(sent), StringComparison.Ordinal);
        Assert.Equal(typed ? "Ret: *** ve ***" : $"Ret: *** ve {TypedKey}", Title(kept!));
        Assert.Equal("PAZARYERI_RET", JsonDocument.Parse(kept!).RootElement.GetProperty("code").GetString());
    }

    [PostgreSqlFact]
    public async Task ASuccessIsKeptAsItIs_AndARefusalIsNotKeptWhenTheSavedKeyCannotBeRead()
    {
        var (sent, kept) = await RunAsync("/api/v1/connections/{0}/test-jobs", StatusCodes.Status200OK, readable: true);
        Assert.Equal(sent, kept);
        Assert.Null((await RunAsync("/api/v1/connections/{0}/test-jobs", StatusCodes.Status422UnprocessableEntity, readable: false)).Kept);
    }

    private static string Title(string body) => JsonDocument.Parse(body).RootElement.GetProperty("title").GetString()!;

    private async Task<(string Sent, string? Kept)> RunAsync(string route, int status, bool readable)
    {
        var now = DateTimeOffset.UtcNow;
        var protection = new EphemeralDataProtectionProvider();
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"iam-{Guid.NewGuid():N}", DisplayName = "iam", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = "N11",
            Environment = "PRODUCTION",
            DisplayName = "N11",
            ExternalStoreId = $"s{Guid.NewGuid():N}"[..16],
            Status = "ACTIVE",
            ApiVersion = "V1",
            SettingsJson = "{}",
            Version = 1
        };
        var payload = BoundSecret.ProtectForConnection((readable ? protection : new EphemeralDataProtectionProvider()).CreateProtector(BoundSecret.CredentialPurpose), tenant.Id, connection.Id,
            JsonSerializer.Serialize(new { AppKey = SavedKey, AppSecret = "kayitli-sir-5511" }));
        await using var db = fixture.CreateContext();
        try
        {
            db.Tenants.Add(tenant);
            db.PlatformConnections.Add(connection);
            db.PlatformCredentials.Add(new PlatformCredential { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, CredentialType = "APP_KEY_SECRET", ProtectedPayload = payload, MaskedHint = "k***", CreatedAt = now });
            await db.SaveChangesAsync();

            var context = new DefaultHttpContext();
            context.Request.Method = HttpMethods.Post;
            context.Request.Path = string.Format(System.Globalization.CultureInfo.InvariantCulture, route, connection.Id);
            context.Request.ContentType = "application/json";
            context.Request.Headers["Idempotency-Key"] = Guid.NewGuid().ToString();
            context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { apiKey = TypedKey, apiSecret = "yazilan-sir-6622" })));
            using var answer = new MemoryStream();
            context.Response.Body = answer;
            var middleware = new IdempotencyMiddleware(http =>
            {
                http.Response.StatusCode = status;
                return http.Response.WriteAsJsonAsync(new { code = "PAZARYERI_RET", title = $"Ret: {SavedKey} ve {TypedKey}" });
            });
            await middleware.InvokeAsync(context, db, new Accessor(tenant.Id), TimeProvider.System, new TokenHasher(new byte[32]), new JobErrorMask(protection, NullLogger<JobErrorMask>.Instance));

            await using var check = fixture.CreateContext();
            var record = await check.ApiIdempotencyRecords.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
            Assert.Equal(("COMPLETED", status), (record.State, record.ResponseStatus));
            return (Encoding.UTF8.GetString(answer.ToArray()), record.ResponseBody);
        }
        finally
        {
            await using var clean = fixture.CreateContext();
            await clean.IntegrationOutboxEvents.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await clean.ApiIdempotencyRecords.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await clean.PlatformCredentials.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await clean.PlatformConnections.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await clean.Tenants.Where(x => x.Id == tenant.Id).ExecuteDeleteAsync();
        }
    }

    private sealed class Accessor(Guid tenantId) : ITenantContextAccessor
    {
        public TenantContext? Current { get; } = new(Guid.CreateVersion7(), tenantId, "OWNER");
    }
}
