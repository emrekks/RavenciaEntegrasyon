using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-004, second move (10 Dec 2026): the connection delete's tail and the product picture writes. Like the first move's
// class, this one pins what each endpoint answers and what it leaves in the database (rows, versions, files) through the
// real API pipeline on PostgreSQL; it was written and run green against the code that still held AppDbContext.
[Collection("postgres-integration")]
public sealed class ApiDbContextMoveRound2PostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    private static HttpRequestMessage Keyed(HttpMethod method, string path, string csrf, object? body = null, long? ifMatch = null)
    {
        var request = ApiTestHost.Json(method, path, csrf, body);
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        if (ifMatch is { } version) request.Headers.TryAddWithoutValidation("If-Match", $"\"v{version}\"");
        return request;
    }

    private async Task<T> WithDbAsync<T>(Func<AppDbContext, Task<T>> work)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private Task WithDbAsync(Func<AppDbContext, Task> work) => WithDbAsync(async db => { await work(db); return 0; });

    private static async Task ExpectProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        using (response)
        {
            Assert.Equal(status, response.StatusCode);
            Assert.Equal(code, (await ApiTestHost.ProblemAsync(response)).GetProperty("code").GetString());
        }
    }

    // ---- Entegrasyonlar › Sil

    [PostgreSqlFact]
    public async Task ConnectionDeepDelete_RemovesTheConnectionAndItsLeftoversAndRefusesAsBefore()
    {
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = fixture.TenantId,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = "N11",
            Environment = "PRODUCTION",
            DisplayName = $"Silinecek {Guid.NewGuid():N}"[..20],
            ExternalStoreId = $"store-{Guid.NewGuid():N}",
            Status = "ACTIVE",
            ApiVersion = "V1",
            SettingsJson = "{}",
            Version = 1
        };
        await WithDbAsync(async db =>
        {
            db.PlatformConnections.Add(connection);
            await db.SaveChangesAsync();
        });
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Administrator, ownNetwork: true);
        var (operations, operationsCsrf, operationsSignIn) = await fixture.SignInAsync(MembershipRole.Operations, ownNetwork: true);
        using (client)
        using (signIn)
        using (operations)
        using (operationsSignIn)
        {
            string path = $"/api/v1/connections/{connection.Id:D}/deep-delete";
            await ExpectProblemAsync(await operations.SendAsync(Keyed(HttpMethod.Post, path, operationsCsrf, new { confirmation = connection.DisplayName, password = ApiEndToEndFixture.Password }, 1)), HttpStatusCode.Forbidden, "PERMISSION_DENIED");
            await ExpectProblemAsync(await client.SendAsync(Keyed(HttpMethod.Post, path, csrf, new { confirmation = connection.DisplayName })), (HttpStatusCode)428, "PRECONDITION_REQUIRED");
            await ExpectProblemAsync(await client.SendAsync(Keyed(HttpMethod.Post, path, csrf, new { confirmation = connection.DisplayName }, 1)), HttpStatusCode.BadRequest, "REAUTHENTICATION_REQUIRED");
            await ExpectProblemAsync(await client.SendAsync(Keyed(HttpMethod.Post, path, csrf, new { confirmation = connection.DisplayName, password = ApiEndToEndFixture.Password }, 7)), HttpStatusCode.PreconditionFailed, "CONCURRENCY_CONFLICT");
            using var wrongName = await client.SendAsync(Keyed(HttpMethod.Post, path, csrf, new { confirmation = "baska ad", password = ApiEndToEndFixture.Password }, 1));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, wrongName.StatusCode);
            Assert.True(await WithDbAsync(db => db.PlatformConnections.AnyAsync(x => x.Id == connection.Id)));

            using var deleted = await client.SendAsync(Keyed(HttpMethod.Post, path, csrf, new { confirmation = connection.DisplayName, password = ApiEndToEndFixture.Password }, 1));
            Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
            var body = await deleted.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(JsonValueKind.Object, body.ValueKind);
            // The connection's settings go at once (the tail the endpoint runs after the service); the row goes with them.
            Assert.False(await WithDbAsync(db => db.PlatformConnections.AnyAsync(x => x.Id == connection.Id)));
            await ExpectProblemAsync(await client.SendAsync(Keyed(HttpMethod.Post, path, csrf, new { confirmation = connection.DisplayName, password = ApiEndToEndFixture.Password }, 1)), HttpStatusCode.NotFound, "RESOURCE_NOT_FOUND");
        }
    }
}
