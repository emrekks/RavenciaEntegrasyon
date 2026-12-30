using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// How whoever runs the installation is reached: written by the platform administrator alone, read by anybody, and nothing but the text.
[Collection("postgres-integration")]
public sealed class PlatformContactPostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    private const string Path = "/api/v1/platform/contact", Public = "/api/v1/auth/contact";

    [PostgreSqlFact]
    public async Task TheAdministratorWritesIt_AndAnybodyReadsTheTextAlone()
    {
        await fixture.AsHostAsync();
        await ForgetAsync();
        using var anybody = fixture.Host!.ClientFromOwnNetwork();
        Assert.Equal("""{"text":null}""", await anybody.GetStringAsync(Public));
        using (var closed = await anybody.GetAsync(Path)) Assert.Equal(HttpStatusCode.Unauthorized, closed.StatusCode);

        var (client, csrf, _) = await PlatformTenantsPostgreSqlTests.AdministratorAsync(fixture);
        using (client)
        {
            Assert.Equal((null, 0), await ReadAsync(client));
            // One line without what nobody sees, and markup is a text like any other.
            Assert.Equal(HttpStatusCode.NoContent, await SaveAsync(client, csrf, " <b>destek</b>@example.invalid\n0500 000 00 00\u200f ", null));
            Assert.Equal(("<b>destek</b>@example.invalid 0500 000 00 00", 1), await ReadAsync(client));
            using (var shown = JsonDocument.Parse(await anybody.GetStringAsync(Public)))
                Assert.Equal(("text", "<b>destek</b>@example.invalid 0500 000 00 00"), (Assert.Single(shown.RootElement.EnumerateObject()).Name, shown.RootElement.GetProperty("text").GetString()));

            // Over the version that was read, and within the length.
            Assert.Equal(HttpStatusCode.PreconditionFailed, await SaveAsync(client, csrf, "başkası", null));
            Assert.Equal(HttpStatusCode.BadRequest, await SaveAsync(client, csrf, new string('a', PlatformContact.MaxLength + 1), 1));
            Assert.Equal(1, (await ReadAsync(client)).Version);
            Assert.Equal(HttpStatusCode.NoContent, await SaveAsync(client, csrf, new string('a', PlatformContact.MaxLength), 1));
            Assert.Equal(HttpStatusCode.NoContent, await SaveAsync(client, csrf, "  ", 2));
            Assert.Equal((null, 3), await ReadAsync(client));
            Assert.Equal("""{"text":null}""", await anybody.GetStringAsync(Public));
            // The same text again is no change.
            Assert.Equal(HttpStatusCode.NoContent, await SaveAsync(client, csrf, "", 3));

            await using var scope = fixture.Host.Services.CreateAsyncScope();
            var records = await scope.ServiceProvider.GetRequiredService<AppDbContext>().AuditLogs.Where(row => row.TenantId == fixture.TenantId && row.Action == TenantLifecycleService.ContactChangedAction)
                .OrderBy(row => row.CreatedAt).Select(row => new { row.Reason, row.ActorUserId }).ToListAsync();
            Assert.Equal(3, records.Count);
            Assert.Equal("(boş) -> <b>destek</b>@example.invalid 0500 000 00 00", records[0].Reason);
            Assert.All(records, record => Assert.NotNull(record.ActorUserId));
        }
    }

    // The owner's role is not enough, and without the marker there is no place to keep it.
    [PostgreSqlFact]
    public async Task NobodyElseWritesIt_AndWithoutTheInstallationsWorkspaceThereIsNone()
    {
        await fixture.AsHostAsync();
        var (other, otherCsrf, signIn) = await fixture.SignInAsync(MembershipRole.Administrator, ownNetwork: true);
        using (other)
        using (signIn)
        {
            using (var read = await other.GetAsync(Path)) Assert.Equal(HttpStatusCode.Forbidden, read.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, await SaveAsync(other, otherCsrf, "x", null));
            using var open = await other.GetAsync(Public);
            Assert.Equal(HttpStatusCode.OK, open.StatusCode);
        }
        var (client, csrf, _) = await PlatformTenantsPostgreSqlTests.AdministratorAsync(fixture);
        using (client)
        {
            await using var scope = fixture.Host!.Services.CreateAsyncScope();
            await HostMarker.ForgetAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), fixture.TenantId);
            Assert.Equal(HttpStatusCode.Conflict, await SaveAsync(client, csrf, "x", null));
            Assert.Equal((null, 0), await ReadAsync(client));
        }
    }

    [Fact]
    public void ATextNamesTheContactOnlyWhenThereIsOne()
    {
        Assert.Equal("Görüşün.", PlatformContact.After("Görüşün.", null));
        Assert.Equal("Görüşün. İletişim: 0500 000 00 00", PlatformContact.After("Görüşün.", "0500 000 00 00"));
    }

    private async Task ForgetAsync()
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().TenantSettings.Where(row => row.Key == PlatformContact.SettingKey).ExecuteDeleteAsync();
    }

    private static async Task<(string? Text, long Version)> ReadAsync(HttpClient client)
    {
        var body = await client.GetFromJsonAsync<JsonElement>(Path);
        return (body.GetProperty("text").GetString(), body.GetProperty("version").GetInt64());
    }

    private static async Task<HttpStatusCode> SaveAsync(HttpClient client, string csrf, string text, long? version)
    {
        using var request = ApiTestHost.Json(HttpMethod.Put, Path, csrf, new { text });
        if (version is not null) request.Headers.TryAddWithoutValidation("If-Match", $"\"v{version}\"");
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }
}
