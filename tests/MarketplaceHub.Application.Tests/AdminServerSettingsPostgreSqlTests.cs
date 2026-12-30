using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Who reads what the Admin Paneli shows of the server (Emre, 30 Dec 2026): the backup's settings, the release notes, the queue of every firm and
// the alarm e-mail of the installation's own workspace. The administrator, with an authenticator, in that workspace, and nobody else.
[Collection("postgres-integration")]
public sealed class AdminServerSettingsPostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    private const string AlarmMail = "/api/v1/settings/alert-email";
    private static readonly string[] ServerOnly =
    [
        "/api/v1/settings/offsite-backup", "/api/v1/release-notes/owner", "/api/v1/platform/queue/lanes", "/api/v1/platform/queue/types", "/api/v1/platform/queue/types/failures?jobType=PTTAVM_ORDER_SYNC",
        "/api/v1/platform/queue/states", "/api/v1/platform/queue/quota", "/api/v1/platform/queue/order-latency"
    ];

    [PostgreSqlFact]
    public async Task OnlyTheAdministratorInTheInstallationsWorkspaceReadsTheServersSettings_AndAFirmKeepsItsOwnAlarmMail()
    {
        await fixture.AsHostAsync();
        await fixture.AsPlainOwnerAsync();
        var (owner, _, signIn) = await fixture.SignInAsync(MembershipRole.Owner, ownNetwork: true);
        using (owner)
        using (signIn)
        {
            // The owner of the installation's workspace without the administrator's right.
            foreach (var path in ServerOnly.Append(AlarmMail)) Assert.Equal((path, HttpStatusCode.Forbidden, "PERMISSION_DENIED"), await ReadAsync(owner, path));

            // With the right and no authenticator each asks to set one up.
            await InDb(async db =>
            {
                var email = fixture.Email(MembershipRole.Owner);
                db.PlatformAdministrators.Add(new PlatformAdministrator { UserId = await db.Users.Where(user => user.Email == email).Select(user => user.Id).SingleAsync(), CreatedAt = DateTimeOffset.UtcNow });
                await db.SaveChangesAsync();
            });
            foreach (var path in ServerOnly.Append(AlarmMail)) Assert.Equal((path, HttpStatusCode.Forbidden, "MFA_ENROLLMENT_REQUIRED"), await ReadAsync(owner, path));
        }

        var (administrator, csrf, _) = await PlatformTenantsPostgreSqlTests.AdministratorAsync(fixture);
        using (administrator)
        {
            foreach (var path in ServerOnly.Append(AlarmMail)) Assert.True((int)(await ReadAsync(administrator, path)).Status is 200 or 204, path);

            // The same person's session in a workspace that is not the installation's: nothing of the server, that firm's own alarm mail as before.
            await InDb(db => HostMarker.ForgetAsync(db, fixture.TenantId));
            foreach (var path in ServerOnly) Assert.Equal((path, HttpStatusCode.Forbidden, HostWorkspace.RefusedCode), await ReadAsync(administrator, path));
            Assert.Equal((AlarmMail, HttpStatusCode.OK, null), await ReadAsync(administrator, AlarmMail));
        }

        // Another firm's administrator manages its alarm mail, and reads nothing of the server.
        var (firm, firmCsrf, firmSignIn) = await fixture.SignInAsync(MembershipRole.Administrator, ownNetwork: true);
        using (firm)
        using (firmSignIn)
        {
            Assert.Equal((AlarmMail, HttpStatusCode.OK, null), await ReadAsync(firm, AlarmMail));
            foreach (var path in ServerOnly) Assert.Equal((path, HttpStatusCode.Forbidden, "PERMISSION_DENIED"), await ReadAsync(firm, path));
            // Once the workspace is the installation's, its writes are refused too.
            await fixture.AsHostAsync();
            foreach (var (method, path) in new[] { (HttpMethod.Put, AlarmMail), (HttpMethod.Post, $"{AlarmMail}/test") })
            {
                using var refused = await firm.SendAsync(ApiTestHost.Json(method, path, firmCsrf, new { senderAddress = "ornek.alarm@gmail.com", recipients = new[] { "owner@example.com" }, password = ApiEndToEndFixture.Password }));
                Assert.Equal((path, HttpStatusCode.Forbidden), (path, refused.StatusCode));
            }
        }
    }

    // The queue counts every firm and names the one a row belongs to; a failed job of another firm is neither opened nor quoted.
    [PostgreSqlFact]
    public async Task TheQueueCountsEveryFirm_AndTellsNothingOfAnotherFirmsJob()
    {
        await fixture.AsHostAsync();
        var type = $"QUEUE_TEST_{fixture.Run.ToUpperInvariant()}";
        var now = DateTimeOffset.UtcNow;
        var other = new Tenant { Id = Guid.CreateVersion7(), Code = $"queue-{fixture.Run}", DisplayName = $"Öteki {fixture.Run}", CreatedAt = now, UpdatedAt = now };
        var otherJob = Guid.Empty;
        await InDb(async db =>
        {
            db.Tenants.Add(other);
            await db.SaveChangesAsync();
        });
        foreach (var tenant in new[] { fixture.TenantId, other.Id })
        {
            await using var scope = fixture.Host!.Services.GetRequiredService<IServiceScopeFactory>().CreateTenantScope(tenant);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var job = IntegrationJobFactory.New(new(tenant, null, type, "{}", $"{type}:{tenant:N}", type, now) { CreatedAt = now });
            (job.Status, job.LastErrorCode, job.LastErrorSummary) = (JobStatus.Dead, "SOME_UNKNOWN_CODE", "SECRET-BUYER 5551112233");
            db.IntegrationJobs.Add(job);
            db.JobAttempts.Add(new JobAttempt
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant,
                JobId = job.Id,
                AttemptNumber = 1,
                StartedAt = now.AddMinutes(-5),
                CompletedAt = now.AddMinutes(-4),
                Succeeded = false,
                ErrorCode = tenant == other.Id ? "SECRET-BUYER in the code" : "SOME_UNKNOWN_CODE",
                ErrorSummary = tenant == other.Id ? "SECRET-BUYER 5551112233" : "Kendi cümlem"
            });
            await db.SaveChangesAsync();
            if (tenant == other.Id) otherJob = job.Id;
        }

        var (client, _, _) = await PlatformTenantsPostgreSqlTests.AdministratorAsync(fixture);
        using (client)
        {
            var row = (await client.GetFromJsonAsync<JsonElement>("/api/v1/platform/queue/types")).EnumerateArray().Single(item => item.GetProperty("jobType").GetString() == type);
            Assert.Equal(2, row.GetProperty("failed").GetInt32());

            var text = await client.GetStringAsync($"/api/v1/platform/queue/types/failures?jobType={type}");
            Assert.DoesNotContain("SECRET-BUYER", text, StringComparison.Ordinal);
            Assert.DoesNotContain(otherJob.ToString(), text, StringComparison.Ordinal);
            var failures = JsonDocument.Parse(text).RootElement;
            Assert.Equal(2, failures.GetProperty("totalCount").GetInt32());
            var items = failures.GetProperty("items").EnumerateArray().ToDictionary(item => item.GetProperty("firmName").GetString()!, StringComparer.Ordinal);
            Assert.Equal(JsonValueKind.Null, items[other.DisplayName].GetProperty("jobId").ValueKind);
            Assert.Equal(PlatformTenantService.OtherError, items[other.DisplayName].GetProperty("errorCode").GetString());
            Assert.Equal("Kendi cümlem", items[$"E2E {fixture.Run}"].GetProperty("reason").GetString());

            async Task<int> DeadAsync(string path) => (await client.GetFromJsonAsync<JsonElement>(path)).EnumerateArray()
                .Where(item => item.GetProperty("jobType").GetString() == type && item.GetProperty("status").GetString() == "DEAD").Sum(item => item.GetProperty("count").GetInt32());
            Assert.Equal((2, 1), (await DeadAsync("/api/v1/platform/queue/states"), await DeadAsync("/api/v1/jobs/counts")));
        }
    }

    private static async Task<(string Path, HttpStatusCode Status, string? Code)> ReadAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        return (path, response.StatusCode, response.IsSuccessStatusCode ? null : (await ApiTestHost.ProblemAsync(response)).GetProperty("code").GetString());
    }

    private async Task InDb(Func<AppDbContext, Task> work)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }
}
