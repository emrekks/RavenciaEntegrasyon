using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MarketplaceHub.Api.Operations;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The installation's workspaces for the platform administrator (tenant plan 2.3): what the list and the detail say, and closing and reopening
// one with the password asked again. His own workspace cannot be closed by any way.
[Collection("postgres-integration")]
public sealed class PlatformTenantsPostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    private const string Tenants = "/api/v1/platform/tenants";

    [PostgreSqlFact]
    public async Task TheAdministratorSeesEveryWorkspace_AndClosesAndReopensAnotherOne()
    {
        var other = await SeedOtherAsync();
        var (client, csrf, codes) = await AdministratorAsync(fixture);
        using (client)
        {
            var list = await client.GetFromJsonAsync<JsonElement>(Tenants);
            var rows = list.GetProperty("items").EnumerateArray().ToList();
            var (mine, theirs) = (Row(rows, fixture.TenantId), Row(rows, other.Tenant));
            Assert.Equal((true, "ACTIVE", 0), (mine.GetProperty("own").GetBoolean(), mine.GetProperty("state").GetString(), mine.GetProperty("stores").GetInt32()));
            Assert.Equal((false, "ACTIVE", 1, 3, 1), (theirs.GetProperty("own").GetBoolean(), theirs.GetProperty("state").GetString(), theirs.GetProperty("stores").GetInt32(), theirs.GetProperty("problems").GetInt32(), theirs.GetProperty("waitingJobs").GetInt32()));
            Assert.Equal((list.GetProperty("total").GetInt32(), rows.Count), (list.GetProperty("open").GetInt32() + list.GetProperty("closed").GetInt32(), list.GetProperty("total").GetInt32()));

            // Codes and counts, never a failure's text: it may hold an order number or a buyer's name.
            var body = await client.GetStringAsync($"{Tenants}/{other.Tenant}");
            Assert.DoesNotContain("SECRET-BUYER", body, StringComparison.Ordinal);
            var detail = JsonDocument.Parse(body).RootElement;
            // The work that died (one that awaits review is its own people's), the store whose last test failed, and nobody who owns it.
            Assert.Equal([("STORE_TEST_FAILED", 1, "OTHER"), ("OWNER_MISSING", 1, null), ("WORK_FAILED", 2, "RATE_LIMITED")],
                detail.GetProperty("problems").EnumerateArray().Select(line => (line.GetProperty("kind").GetString()!, line.GetProperty("count").GetInt32(), line.GetProperty("code").GetString())));
            Assert.Equal(0, detail.GetProperty("history").GetArrayLength());
            Assert.Equal(("TRENDYOL", "WORKING"), (detail.GetProperty("stores")[0].GetProperty("platformCode").GetString(), detail.GetProperty("stores")[0].GetProperty("state").GetString()));

            Assert.Equal((HttpStatusCode.BadRequest, "INVALID_REQUEST"), await PostAsync(client, csrf, other.Tenant, "close", new { reason = " ", password = ApiEndToEndFixture.Password, recoveryCode = codes[0] }));
            Assert.Equal("open", await StateAsync(other.Tenant));
            // The password alone is not enough: the account has an authenticator.
            Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(client, csrf, other.Tenant, "close", new { reason = "deneme", password = ApiEndToEndFixture.Password })).Status);
            Assert.Equal("open", await StateAsync(other.Tenant));

            Assert.Equal((HttpStatusCode.Conflict, "PLATFORM_TENANT_IS_OWN"), await PostAsync(client, csrf, fixture.TenantId, "close", new { reason = "deneme", password = ApiEndToEndFixture.Password, recoveryCode = codes[1] }));
            Assert.Equal("open", await StateAsync(fixture.TenantId));

            Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(client, csrf, other.Tenant, "close", new { reason = "Ödeme bekleniyor", password = ApiEndToEndFixture.Password, recoveryCode = codes[2] })).Status);
            Assert.Equal("closed", await StateAsync(other.Tenant));
            detail = await client.GetFromJsonAsync<JsonElement>($"{Tenants}/{other.Tenant}");
            Assert.Equal("CLOSED", detail.GetProperty("tenant").GetProperty("state").GetString());
            var closing = detail.GetProperty("history")[0];
            Assert.Equal((TenantLifecycleService.ClosedAction, "Ödeme bekleniyor", "E2E Owner"), (closing.GetProperty("action").GetString(), closing.GetProperty("reason").GetString(), closing.GetProperty("actorName").GetString()));

            Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(client, csrf, other.Tenant, "reopen", new { reason = "Ödendi", password = ApiEndToEndFixture.Password, recoveryCode = codes[3] })).Status);
            Assert.Equal("READING_ORDERS", Row((await client.GetFromJsonAsync<JsonElement>(Tenants)).GetProperty("items").EnumerateArray().ToList(), other.Tenant).GetProperty("state").GetString());

            Assert.Equal((HttpStatusCode.NotFound, "PLATFORM_TENANT_NOT_FOUND"), await PostAsync(client, csrf, Guid.CreateVersion7(), "close", new { reason = "yok", password = ApiEndToEndFixture.Password, recoveryCode = codes[4] }));
            using var missing = await client.GetAsync($"{Tenants}/{Guid.CreateVersion7()}");
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }
    }

    // Invited for help, he counts as working there; that workspace may let him go, and is closable then. His last one may not.
    [PostgreSqlFact]
    public async Task AWorkspaceThatInvitedTheAdministratorLetsHimGo()
    {
        var home = await SeedOtherAsync();
        Guid administrator, membership;
        await using (var scope = fixture.Host!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var email = fixture.Email(MembershipRole.Operations);
            administrator = await db.Users.Where(user => user.Email == email).Select(user => user.Id).SingleAsync();
            db.PlatformAdministrators.Add(new PlatformAdministrator { UserId = administrator, CreatedAt = DateTimeOffset.UtcNow });
            // Another test may have left the owner, who signs in with the password alone here, an authenticator.
            await db.UserSecurities.Where(row => db.Users.Any(user => user.Id == row.UserId && user.Email == fixture.Email(MembershipRole.Owner)))
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.TotpState, TotpState.Disabled).SetProperty(row => row.ProtectedTotpSecret, (string?)null));
            membership = Guid.CreateVersion7();
            db.TenantMemberships.Add(new TenantMembership { Id = membership, TenantId = home.Tenant, UserId = administrator, Role = MembershipRole.Owner, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        var (owner, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Owner, ownNetwork: true);
        using (owner)
        using (signIn)
        {
            async Task<string?> SetAsync(bool active)
            {
                using var response = await owner.SendAsync(ApiTestHost.Json(HttpMethod.Put, $"/api/v1/settings/users/{administrator}/status", csrf, new { active, password = ApiEndToEndFixture.Password }));
                return response.IsSuccessStatusCode ? null : (await ApiTestHost.ProblemAsync(response)).GetProperty("code").GetString();
            }
            Assert.Null(await SetAsync(false));
            // He works in another workspace too, so Etkinleştir only invites him (owner, 1 Jan 2027); here he has accepted.
            Assert.Null(await SetAsync(true));
            await using (var scope = fixture.Host!.Services.CreateAsyncScope())
            {
                var back = scope.ServiceProvider.GetRequiredService<AppDbContext>().TenantMemberships.Where(row => row.TenantId == fixture.TenantId && row.UserId == administrator);
                Assert.Equal(RecordStatus.Disabled, await back.Select(row => row.Status).SingleAsync());
                await back.ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, RecordStatus.Active));
            }
            await using (var scope = fixture.Host!.Services.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<AppDbContext>().Tenants.Where(tenant => tenant.Id == home.Tenant).ExecuteUpdateAsync(set => set.SetProperty(tenant => tenant.Status, RecordStatus.Disabled));
            Assert.Equal("USER_IS_PLATFORM_ADMINISTRATOR", await SetAsync(false));
        }
    }

    // Bekleyen İş tells a retry apart as İşlem Takibi does: one that goes on in slices runs, one the marketplace still works on waits.
    [PostgreSqlFact]
    public async Task TheWaitingJobsLeaveOutOneInSlices_AndCountOneTheMarketplaceWorksOn()
    {
        var other = await SeedOtherAsync();
        var now = DateTimeOffset.UtcNow;
        await using (var scope = fixture.Host!.Services.GetRequiredService<IServiceScopeFactory>().CreateTenantScope(other.Tenant))
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var store = await db.PlatformConnections.Where(row => row.TenantId == other.Tenant).Select(row => row.Id).SingleAsync();
            foreach (var (index, status, code) in new (int, JobStatus, string?)[]
                     {
                         (1, JobStatus.Leased, null), (2, JobStatus.RetryScheduled, JobExecutionResult.ContinueCode), (3, JobStatus.RetryScheduled, JobExecutionResult.ContinueCode),
                         (4, JobStatus.RetryScheduled, "PRODUCT_BATCH_PENDING"), (5, JobStatus.RetryScheduled, JobWaitingPolicy.ApprovalPendingCode),
                         (6, JobStatus.RetryScheduled, "REMOTE_TIMEOUT"), (7, JobStatus.RetryScheduled, null),
                         // The code of an earlier run says nothing about a job that is no retry.
                         (8, JobStatus.Blocked, JobExecutionResult.ContinueCode)
                     })
            {
                var job = IntegrationJobFactory.New(new(other.Tenant, store, "PLATFORM_TENANTS_TEST", "{}", $"pt-queue-{index}:{other.Tenant:N}", "platform-tenants-test", now.AddHours(1)) { CreatedAt = now });
                (job.Status, job.LastErrorCode) = (status, code);
                db.IntegrationJobs.Add(job);
            }
            await db.SaveChangesAsync();
        }
        await using var read = fixture.Host!.Services.CreateAsyncScope();
        var detail = await read.ServiceProvider.GetRequiredService<PlatformTenantService>().DetailAsync(other.Tenant, default);
        // One queued of SeedOtherAsync, the two the marketplace works on, and the two that are tried again.
        Assert.Equal(1 + 2 + 2, detail!.Tenant.WaitingJobs);
    }

    // The name alone: the short name, and with it the commands and file names, stays; the workspace's own people read the new one at once.
    [PostgreSqlFact]
    public async Task ANameIsCorrected_UnderTheRulesOfAChange_AndTheShortNameStays()
    {
        var other = await SeedOtherAsync();
        var (client, csrf, codes) = await AdministratorAsync(fixture);
        using (client)
        {
            object Body(string? displayName, int code) => new { displayName, reason = "Yazım hatası", password = ApiEndToEndFixture.Password, recoveryCode = codes[code] };
            Task<(HttpStatusCode Status, string? Code)> RenameAsync(Guid tenant, object body, long version) => SendAsync(client, csrf, HttpMethod.Put, tenant, "name", body, version);
            var before = await TenantAsync(other.Tenant);

            foreach (var refused in new[] { " ", new string('a', PlatformTenantOwnerService.NameLength + 1) })
                Assert.Equal((HttpStatusCode.BadRequest, "INVALID_REQUEST"), await RenameAsync(other.Tenant, Body(refused, 0), before.Version));
            Assert.Equal(HttpStatusCode.Unauthorized, (await RenameAsync(other.Tenant, new { displayName = "Başka", reason = "x", password = ApiEndToEndFixture.Password }, before.Version)).Status);
            Assert.Equal((HttpStatusCode.NotFound, "PLATFORM_TENANT_NOT_FOUND"), await RenameAsync(Guid.CreateVersion7(), Body("Başka", 1), 1));
            Assert.Equal((before.DisplayName, before.Version), ((await TenantAsync(other.Tenant)).DisplayName, (await TenantAsync(other.Tenant)).Version));

            Assert.Equal(HttpStatusCode.NoContent, (await RenameAsync(other.Tenant, Body("  Öteki Tekstil ", 2), before.Version)).Status);
            // The same name again writes nothing.
            Assert.Equal(HttpStatusCode.NoContent, (await RenameAsync(other.Tenant, Body("Öteki Tekstil", 3), before.Version + 1)).Status);
            var after = await TenantAsync(other.Tenant);
            Assert.Equal(("Öteki Tekstil", before.Code, before.Version + 1), (after.DisplayName, after.Code, after.Version));
            var history = (await client.GetFromJsonAsync<JsonElement>($"{Tenants}/{other.Tenant}")).GetProperty("history");
            Assert.Equal((1, TenantLifecycleService.RenamedAction, "Eski adı: Öteki Firma, yeni adı: Öteki Tekstil. Yazım hatası", "E2E Owner"),
                (history.GetArrayLength(), history[0].GetProperty("action").GetString(), history[0].GetProperty("reason").GetString(), history[0].GetProperty("actorName").GetString()));

            // His own workspace too, and his open panel reads the new name with its next question.
            var own = await TenantAsync(fixture.TenantId);
            Assert.Equal(HttpStatusCode.NoContent, (await RenameAsync(fixture.TenantId, Body("Yeni Ad", 4), own.Version)).Status);
            Assert.Equal("Yeni Ad", (await client.GetFromJsonAsync<JsonElement>("/api/v1/auth/me")).GetProperty("workspaceName").GetString());
            await ChangeTenantAsync(fixture.TenantId, tenant => tenant.DisplayName = own.DisplayName);

            await ChangeTenantAsync(other.Tenant, tenant => { tenant.Status = RecordStatus.Disabled; tenant.DeletionRequestedAt = DateTimeOffset.UtcNow; });
            Assert.Equal((HttpStatusCode.Conflict, "PLATFORM_TENANT_BEING_DELETED"), await RenameAsync(other.Tenant, Body("Başka", 5), after.Version));
        }
    }

    // Two people with the window open: the second one's name does not replace the first one's unseen.
    [PostgreSqlFact]
    public async Task ANameIsWrittenOverTheVersionRead_AndNotOverAnOlderOne()
    {
        var other = await SeedOtherAsync();
        var (client, csrf, codes) = await AdministratorAsync(fixture);
        using (client)
        {
            async Task<long> ReadAsync() => (await client.GetFromJsonAsync<JsonElement>($"{Tenants}/{other.Tenant}")).GetProperty("tenant").GetProperty("version").GetInt64();
            Task<(HttpStatusCode Status, string? Code)> RenameAsync(string displayName, int code, long? version) =>
                SendAsync(client, csrf, HttpMethod.Put, other.Tenant, "name", new { displayName, reason = "Yazım hatası", password = ApiEndToEndFixture.Password, recoveryCode = codes[code] }, version);
            var read = await ReadAsync();
            Assert.Equal((HttpStatusCode.PreconditionRequired, "PRECONDITION_REQUIRED"), await RenameAsync("Birinci Ad", 0, null));
            Assert.Equal(HttpStatusCode.NoContent, (await RenameAsync("Birinci Ad", 1, read)).Status);
            Assert.Equal((HttpStatusCode.PreconditionFailed, "PLATFORM_TENANT_STALE"), await RenameAsync("İkinci Ad", 2, read));
            Assert.Equal("Birinci Ad", (await TenantAsync(other.Tenant)).DisplayName);
            Assert.Equal(HttpStatusCode.NoContent, (await RenameAsync("İkinci Ad", 3, await ReadAsync())).Status);
            Assert.Equal("İkinci Ad", (await TenantAsync(other.Tenant)).DisplayName);
        }
    }

    [PostgreSqlFact]
    public async Task TheOwnerOfAWorkspaceReachesNoneOfIt()
    {
        var other = await SeedOtherAsync();
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Administrator, ownNetwork: true);
        using (client)
        using (signIn)
        {
            foreach (var path in new[] { Tenants, $"{Tenants}/{fixture.TenantId}" })
                using (var read = await client.GetAsync(path)) Assert.Equal(HttpStatusCode.Forbidden, read.StatusCode);
            foreach (var change in new[] { "close", "reopen" })
                Assert.Equal((HttpStatusCode.Forbidden, "PERMISSION_DENIED"), await PostAsync(client, csrf, other.Tenant, change, new { reason = "deneme", password = ApiEndToEndFixture.Password }));
            foreach (var tenant in new[] { other.Tenant, fixture.TenantId })
                Assert.Equal((HttpStatusCode.Forbidden, "PERMISSION_DENIED"), await SendAsync(client, csrf, HttpMethod.Put, tenant, "name", new { displayName = "Başka", reason = "deneme", password = ApiEndToEndFixture.Password }));
            Assert.Equal("open", await StateAsync(other.Tenant));
        }
    }

    // The server's own console does the same work through the same service, and not without the operator's authorization.
    [PostgreSqlFact]
    public async Task TheServersCommandsCloseAndReopen_AndRefuseTheAdministratorsOwnWorkspace()
    {
        const string authorization = "MARKETPLACEHUB_BREAK_GLASS_AUTHORIZED";
        var other = await SeedOtherAsync();
        (await AdministratorAsync(fixture)).Client.Dispose();
        var services = fixture.Host!.Services;
        var output = new StringWriter();
        Task<bool> Run(params string[] args) => PlatformTenantCommands.RunAsync(args, services, output, CancellationToken.None);

        Assert.False(await Run("migrate"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Run("tenant", "disable", other.Code, "deneme"));
        Assert.Equal("open", await StateAsync(other.Tenant));
        Environment.SetEnvironmentVariable(authorization, "true");
        try
        {
            await Assert.ThrowsAsync<ArgumentException>(() => Run("tenant", "disable", other.Code));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Run("tenant", "disable", "no-such-tenant", "deneme"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Run("tenant", "disable", $"e2e-{fixture.Run}", "deneme"));
            Assert.Equal("open", await StateAsync(fixture.TenantId));
            // Nor the installation's own one, whoever works in it.
            await using (var scope = services.CreateAsyncScope()) await HostMarker.SetAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), other.Tenant);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Run("tenant", "disable", other.Code, "deneme"));
            Assert.Equal("open", await StateAsync(other.Tenant));
            await using (var scope = services.CreateAsyncScope()) await HostMarker.ForgetAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), other.Tenant);

            Assert.True(await Run("tenant", "disable", other.Code, "deneme"));
            Assert.Equal("closed", await StateAsync(other.Tenant));
            Assert.True(await Run("tenant", "list"));
            Assert.Contains($"{other.Code}\tCLOSED\t", output.ToString(), StringComparison.Ordinal);
            Assert.True(await Run("tenant", "enable", other.Code, "deneme bitti"));
            Assert.Equal("open", await StateAsync(other.Tenant));
        }
        finally { Environment.SetEnvironmentVariable(authorization, null); }
    }

    // Kalıcı Olarak Sil from the panel: only a closed workspace, only with its name typed and the password asked again, and it can be taken back;
    // what the workspace takes with it is one archive with its invoices' PDFs in it. The deletion itself: TenantDeletionPostgreSqlTests.
    [PostgreSqlFact]
    public async Task AClosedWorkspaceIsAskedToBeDeleted_AndItsArchiveIsTaken()
    {
        var other = await SeedOtherAsync();
        var (client, csrf, codes) = await AdministratorAsync(fixture);
        using (client)
        {
            object Body(int code, string name = "Öteki Firma") => new { name, reason = "Ayrıldı", password = ApiEndToEndFixture.Password, recoveryCode = codes[code] };
            // Off until the installation says otherwise.
            Assert.False((await client.GetFromJsonAsync<JsonElement>(Tenants)).GetProperty("deletionEnabled").GetBoolean());
            Assert.Equal((HttpStatusCode.Conflict, "PLATFORM_TENANT_DELETION_OFF"), await PostAsync(client, csrf, other.Tenant, "deletion", Body(6)));
            var configuration = fixture.Host!.Services.GetRequiredService<IConfiguration>();
            configuration[TenantDeletionService.EnabledKey] = "true";
            Assert.True((await client.GetFromJsonAsync<JsonElement>(Tenants)).GetProperty("deletionEnabled").GetBoolean());
            Assert.Equal((HttpStatusCode.Conflict, "PLATFORM_TENANT_NOT_CLOSED"), await PostAsync(client, csrf, other.Tenant, "deletion", Body(0)));
            using (var open = await client.GetAsync($"{Tenants}/{other.Tenant}/export")) Assert.Equal(HttpStatusCode.Conflict, open.StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(client, csrf, other.Tenant, "close", Body(1))).Status);
            Assert.Equal((HttpStatusCode.BadRequest, "PLATFORM_TENANT_NAME_MISMATCH"), await PostAsync(client, csrf, other.Tenant, "deletion", Body(2, "Öteki")));
            Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(client, csrf, other.Tenant, "deletion", new { name = "Öteki Firma", reason = "Ayrıldı", password = ApiEndToEndFixture.Password })).Status);
            Assert.Equal("CLOSED", await StateOfAsync(client, other.Tenant));
            Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(client, csrf, other.Tenant, "deletion", Body(3))).Status);
            Assert.Equal("DELETION_WAITS", await StateOfAsync(client, other.Tenant));
            Assert.Equal((HttpStatusCode.Conflict, "PLATFORM_TENANT_BEING_DELETED"), await PostAsync(client, csrf, other.Tenant, "reopen", Body(4)));

            using (var export = await client.GetAsync($"{Tenants}/{other.Tenant}/export"))
            {
                Assert.Equal((HttpStatusCode.OK, "application/zip"), (export.StatusCode, export.Content.Headers.ContentType?.MediaType));
                Assert.StartsWith(other.Code, export.Content.Headers.ContentDisposition?.FileNameStar, StringComparison.Ordinal);
                using var archive = new ZipArchive(await export.Content.ReadAsStreamAsync());
                Assert.Equal(["Faturalar.xlsx", "Siparişler.xlsx"], archive.Entries.Select(entry => entry.FullName).Where(name => name != "Ürünler.xlsx").Order(StringComparer.Ordinal));
            }

            Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(client, csrf, other.Tenant, "deletion/cancel", Body(5))).Status);
            Assert.Equal("CLOSED", await StateOfAsync(client, other.Tenant));
            var history = (await client.GetFromJsonAsync<JsonElement>($"{Tenants}/{other.Tenant}")).GetProperty("history").EnumerateArray().Select(entry => entry.GetProperty("action").GetString()!).ToList();
            configuration[TenantDeletionService.EnabledKey] = null;
            Assert.Equal([TenantLifecycleService.DeletionCancelledAction, TenantLifecycleService.ExportedAction, TenantLifecycleService.DeletionRequestedAction, TenantLifecycleService.ClosedAction], history);
        }
    }

    private static async Task<string?> StateOfAsync(HttpClient client, Guid tenant) =>
        (await client.GetFromJsonAsync<JsonElement>($"{Tenants}/{tenant}")).GetProperty("tenant").GetProperty("state").GetString();

    private static JsonElement Row(List<JsonElement> rows, Guid tenant) => rows.Single(row => row.GetProperty("id").GetGuid() == tenant);

    private async Task<string> StateAsync(Guid tenant)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Tenants.AnyAsync(row => row.Id == tenant && row.Status == RecordStatus.Disabled) ? "closed" : "open";
    }

    private async Task<Tenant> TenantAsync(Guid id)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Tenants.AsNoTracking().SingleAsync(row => row.Id == id);
    }

    private async Task ChangeTenantAsync(Guid id, Action<Tenant> change)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        change(await db.Tenants.SingleAsync(row => row.Id == id));
        await db.SaveChangesAsync();
    }

    private static Task<(HttpStatusCode Status, string? Code)> PostAsync(HttpClient client, string csrf, Guid tenant, string change, object body) => SendAsync(client, csrf, HttpMethod.Post, tenant, change, body);

    private static async Task<(HttpStatusCode Status, string? Code)> SendAsync(HttpClient client, string csrf, HttpMethod method, Guid tenant, string change, object body, long? version = null)
    {
        using var request = ApiTestHost.Json(method, $"{Tenants}/{tenant}/{change}", csrf, body);
        if (version is not null) request.Headers.TryAddWithoutValidation("If-Match", $"\"v{version}\"");
        using var response = await client.SendAsync(request);
        return (response.StatusCode, response.IsSuccessStatusCode ? null : (await ApiTestHost.ProblemAsync(response)).GetProperty("code").GetString());
    }

    // The fixture's owner, made the administrator, with the authenticator on; one recovery code a password check.
    internal static async Task<(HttpClient Client, string Csrf, string[] Codes)> AdministratorAsync(ApiEndToEndFixture fixture)
    {
        await using (var scope = fixture.Host!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var email = fixture.Email(MembershipRole.Owner);
            var userId = await db.Users.Where(user => user.Email == email).Select(user => user.Id).SingleAsync();
            if (!await db.PlatformAdministrators.AnyAsync(row => row.UserId == userId)) db.PlatformAdministrators.Add(new PlatformAdministrator { UserId = userId, CreatedAt = DateTimeOffset.UtcNow });
            // Each test enrols it anew.
            await db.UserSecurities.Where(row => row.UserId == userId).ExecuteUpdateAsync(set => set.SetProperty(row => row.TotpState, TotpState.Disabled).SetProperty(row => row.ProtectedTotpSecret, (string?)null));
            await db.SaveChangesAsync();
        }
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Owner, ownNetwork: true);
        signIn.Dispose();
        var secret = await ApiSecurityEndToEndTests.StartSetupAsync(client, csrf, new { password = ApiEndToEndFixture.Password });
        return (client, csrf, await ApiSecurityEndToEndTests.ConfirmAsync(client, csrf, secret));
    }

    private async Task<(Guid Tenant, string Code)> SeedOtherAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"other-{Guid.NewGuid():N}"[..20], DisplayName = "Öteki Firma", CreatedAt = now, UpdatedAt = now };
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var store = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = "Mağaza", ExternalStoreId = $"pt-{tenant.Id:N}", Status = ConnectionStatus.Active, ApiVersion = "V1", LastErrorCode = "AUTH_FAILED" };
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(store);
        db.IntegrationJobs.Add(IntegrationJobFactory.New(new(tenant.Id, store.Id, "PLATFORM_TENANTS_TEST", "{}", $"pt:{tenant.Id:N}", "platform-tenants-test", now.AddHours(1)) { CreatedAt = now }));
        var failed = IntegrationJobFactory.New(new(tenant.Id, store.Id, "PLATFORM_TENANTS_TEST", "{}", $"pt-failed:{tenant.Id:N}", "platform-tenants-test", now) { CreatedAt = now });
        (failed.Status, failed.LastErrorCode, failed.LastErrorSummary, failed.StartedAt, failed.CompletedAt) = (JobStatus.Dead, "REMOTE_RATE_LIMITED", "SECRET-BUYER 5551112233", now.AddDays(-9), now.AddMinutes(-5));
        db.IntegrationJobs.Add(failed);
        // No failure: a read folded into a running one, and one that failed before the window. A text kept where the code belongs is not repeated.
        foreach (var (key, status, code, ended) in new[]
                 {
                     ("folded", JobStatus.Succeeded, "SYNC_COALESCED", now), ("old", JobStatus.Dead, "REMOTE_TIMEOUT", now.AddDays(-8)),
                     ("text", JobStatus.ManualReview, "SECRET-BUYER ürününüz reddedildi", now.AddMinutes(-1)), ("text2", JobStatus.ManualReview, "SECRET-BUYER başka", now.AddMinutes(-2))
                 })
        {
            var job = IntegrationJobFactory.New(new(tenant.Id, store.Id, "PLATFORM_TENANTS_TEST", "{}", $"pt-{key}:{tenant.Id:N}", "platform-tenants-test", now) { CreatedAt = now });
            (job.Status, job.LastErrorCode, job.StartedAt, job.CompletedAt) = (status, code, now, ended);
            db.IntegrationJobs.Add(job);
        }
        // Another record about the workspace is not its closing.
        db.AuditLogs.Add(new AuditLog { TenantId = tenant.Id, Action = "PANEL_FACTORY_RESET", TargetType = nameof(Tenant), TargetId = tenant.Id.ToString(), Reason = "SECRET-BUYER removed=5", CorrelationId = "test", CreatedAt = now });
        await db.SaveChangesAsync();
        return (tenant.Id, tenant.Code);
    }
}
