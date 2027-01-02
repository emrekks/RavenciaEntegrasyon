using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The packages of the installation and what a workspace runs with (tenant plan 5.1): the platform administrator changes them, a workspace's own
// limits win over its package's, and the installation's own workspace has none.
[Collection("postgres-integration")]
public sealed class WorkspacePackagesPostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    private const string Packages = "/api/v1/platform/packages", Tenants = "/api/v1/platform/tenants";

    [PostgreSqlFact]
    public async Task AWorkspaceRunsWithItsPackage_AndItsOwnLimitsWin()
    {
        await fixture.AsHostAsync();
        var other = await SeedAsync();
        var (client, csrf, codes) = await PlatformTenantsPostgreSqlTests.AdministratorAsync(fixture);
        using (client)
        {
            var before = await ListAsync(client);
            Assert.True(before.Count >= 3);
            var (first, second) = (before[0], before[1]);

            // Without a package of its own it has the first one; the installation's own has none.
            var package = (await DetailAsync(client, other)).GetProperty("package");
            Assert.Equal((first.Id, first.Limits), (package.GetProperty("packageId").GetGuid(), Limits(package.GetProperty("limits"))));
            Assert.Equal((0, 1, 1, 700L), Used(package));
            Assert.Equal(JsonValueKind.Null, (await DetailAsync(client, fixture.TenantId)).GetProperty("package").ValueKind);
            var rows = (await client.GetFromJsonAsync<JsonElement>(Tenants)).GetProperty("items").EnumerateArray().ToDictionary(row => row.GetProperty("id").GetGuid(), row => row.GetProperty("packageName").GetString());
            Assert.Equal((null, first.Name), (rows[fixture.TenantId], rows[other]));

            object Give(Guid packageId, string code, object? own = null) => new { packageId, own, password = ApiEndToEndFixture.Password, recoveryCode = code };
            Assert.Equal((HttpStatusCode.Unauthorized, false), await GiveAsync(client, csrf, other, new { packageId = second.Id, password = ApiEndToEndFixture.Password }));
            Assert.Equal((HttpStatusCode.NoContent, true), await GiveAsync(client, csrf, other, Give(second.Id, codes[0], new { products = 8000 })));
            var detail = await DetailAsync(client, other);
            Assert.Equal(second.Limits with { Products = 8000 }, Limits(detail.GetProperty("package").GetProperty("limits")));
            Assert.Equal(new WorkspaceLimitOverrides(null, 8000, null, null, null, null, null, null), Own(detail.GetProperty("package").GetProperty("own")));
            Assert.Equal((TenantLifecycleService.PackageSetAction, $"{second.Name}, bu firmaya özel: Ürün 8000"), (detail.GetProperty("history")[0].GetProperty("action").GetString(), detail.GetProperty("history")[0].GetProperty("reason").GetString()));
            // A screen opened before that change does not write over it.
            Assert.Equal((HttpStatusCode.PreconditionFailed, false), await GiveAsync(client, csrf, other, Give(second.Id, codes[5], new { users = 5 }), package.GetProperty("version").GetInt64()));
            Assert.Equal(new WorkspaceLimitOverrides(null, 8000, null, null, null, null, null, null), Own((await DetailAsync(client, other)).GetProperty("package").GetProperty("own")));
            var after = await ListAsync(client);
            Assert.Equal((first.Tenants - 1, second.Tenants + 1), (after[0].Tenants, after[1].Tenants));

            // A changed package reaches the workspace, but not over its own number.
            Assert.Equal(HttpStatusCode.NoContent, await SaveAsync(client, csrf, second.Id, after[1].Version, second.Name, second.Limits with { Products = 6000, Users = 4 }));
            Assert.Equal(second.Limits with { Products = 8000, Users = 4 }, Limits((await DetailAsync(client, other)).GetProperty("package").GetProperty("limits")));

            // More than all the workspaces have together, an unknown package and the installation's own workspace.
            Assert.Equal((HttpStatusCode.BadRequest, false), await GiveAsync(client, csrf, other, Give(second.Id, codes[1], new { jobs = WorkspacePackageService.JobPool + 1 })));
            Assert.Equal((HttpStatusCode.NotFound, false), await GiveAsync(client, csrf, other, Give(Guid.CreateVersion7(), codes[2])));
            Assert.Equal((HttpStatusCode.Conflict, false), await GiveAsync(client, csrf, fixture.TenantId, Give(second.Id, codes[3])));

            Assert.Equal((HttpStatusCode.NoContent, true), await GiveAsync(client, csrf, other, Give(first.Id, codes[4])));
            Assert.Equal((first.Limits, WorkspaceLimitOverrides.None), (Limits((await DetailAsync(client, other)).GetProperty("package").GetProperty("limits")), Own((await DetailAsync(client, other)).GetProperty("package").GetProperty("own"))));
            await using var scope = fixture.Host!.Services.CreateAsyncScope();
            Assert.False(await scope.ServiceProvider.GetRequiredService<AppDbContext>().TenantQuotas.AnyAsync(row => row.TenantId == other));
            Assert.Equal(HttpStatusCode.NoContent, await SaveAsync(client, csrf, second.Id, after[1].Version + 1, second.Name, second.Limits));
        }
    }

    [PostgreSqlFact]
    public async Task APackageIsSavedOverTheVersionThatWasRead_WithinTheBounds_AndRecorded()
    {
        await fixture.AsHostAsync();
        var (client, csrf, _) = await PlatformTenantsPostgreSqlTests.AdministratorAsync(fixture);
        using (client)
        {
            var packages = await ListAsync(client);
            var last = packages[^1];
            var records = await RecordsAsync(last.Id);
            foreach (var limits in new[] { last.Limits with { Jobs = 1 }, last.Limits with { Jobs = 13 }, last.Limits with { CatalogRequests = 61 }, last.Limits with { Stores = 0 }, last.Limits with { QuerySeconds = 121 }, last.Limits with { PanelRequests = 3 } })
                Assert.Equal(HttpStatusCode.BadRequest, await SaveAsync(client, csrf, last.Id, last.Version, last.Name, limits));
            Assert.Equal(HttpStatusCode.BadRequest, await SaveAsync(client, csrf, last.Id, last.Version, " ", last.Limits));
            Assert.Equal(HttpStatusCode.Conflict, await SaveAsync(client, csrf, last.Id, last.Version, packages[0].Name, last.Limits));
            Assert.Equal(HttpStatusCode.NotFound, await SaveAsync(client, csrf, Guid.CreateVersion7(), 1, last.Name, last.Limits));
            Assert.Equal(HttpStatusCode.PreconditionFailed, await SaveAsync(client, csrf, last.Id, last.Version + 1, last.Name, last.Limits with { Stores = 9 }));
            var kept = (await ListAsync(client))[^1];
            Assert.Equal((last.Name, last.Limits, last.Version), (kept.Name, kept.Limits, kept.Version));

            Assert.Equal(HttpStatusCode.NoContent, await SaveAsync(client, csrf, last.Id, last.Version, last.Name, last.Limits with { Stores = last.Limits.Stores + 1 }));
            // The same save again was made over the older version.
            Assert.Equal(HttpStatusCode.PreconditionFailed, await SaveAsync(client, csrf, last.Id, last.Version, last.Name, last.Limits with { Stores = last.Limits.Stores + 1 }));
            Assert.Equal((last.Version + 1, last.Limits.Stores + 1), ((await ListAsync(client))[^1].Version, (await ListAsync(client))[^1].Limits.Stores));
            Assert.Equal(records + 1, await RecordsAsync(last.Id));
            Assert.Equal(HttpStatusCode.NoContent, await SaveAsync(client, csrf, last.Id, last.Version + 1, last.Name, last.Limits));
        }
    }

    // Tenant plan 5.4: the installation decides how often a workspace's marketplaces are read, its package by package; its own rows are never touched.
    [PostgreSqlFact]
    public async Task ThePackagesReadPaceReachesItsWorkspaces_AndStaysThroughTheDefaultsPass()
    {
        await fixture.AsHostAsync();
        var other = await SeedAsync();
        var (hostStore, hostPtt) = await SeedReadsAsync(fixture.TenantId);
        var (store, ptt) = await SeedReadsAsync(other);
        var hostRows = await RowsAsync(fixture.TenantId);
        var (client, csrf, codes) = await PlatformTenantsPostgreSqlTests.AdministratorAsync(fixture);
        using (client)
        {
            var list = (await client.GetFromJsonAsync<WorkspacePackageList>(Packages))!;
            var second = list.Items[1];
            // Every read a marketplace has is in every package: the smaller the package, the longer its interval; the application's where none is given.
            for (var package = 0; package < 3; package++)
                Assert.Equal(list.CadenceRules.Select(rule => new WorkspaceReadPace(rule.PlatformCode, rule.ResourceType, Approved(rule.PlatformCode, rule.ResourceType)[package])), list.Items[package].Cadences);
            Assert.DoesNotContain(list.Items.SelectMany(item => item.Cadences), pace => list.CadenceRules.Single(rule => (rule.PlatformCode, rule.ResourceType) == (pace.PlatformCode, pace.ResourceType)) is var rule && (pace.Seconds < rule.MinimumSeconds || pace.Seconds > rule.MaximumSeconds));
            Assert.DoesNotContain(list.CadenceRules, rule => rule.DefaultSeconds < rule.MinimumSeconds || rule.DefaultSeconds > rule.MaximumSeconds);
            Assert.DoesNotContain(list.CadenceRules, rule => (rule.PlatformCode, rule.ResourceType) is (PlatformCodes.PttAvm, "QUESTIONS") or (PlatformCodes.Shopify, "QUESTIONS") or (PlatformCodes.N11, "ORDER_LIFECYCLE") or (_, "LISTING_VERIFY"));
            Assert.Equal((FullStockReconcilePolicy.Daily, FullStockReconcilePolicy.Every4Hours, FullStockReconcilePolicy.Every2Hours), (list.Items[0].FullStockFrequency, second.FullStockFrequency, list.Items[2].FullStockFrequency));

            // The package given: what the workspace had saved gives way, the control it closed stays closed.
            Assert.Equal((HttpStatusCode.NoContent, true), await GiveAsync(client, csrf, other, new { packageId = second.Id, password = ApiEndToEndFixture.Password, recoveryCode = codes[0] }));
            var rows = await RowsAsync(other);
            Assert.Equal((300, 600, 5, true, (int?)null), rows.Orders[store]);
            Assert.Equal((FullStockReconcilePolicy.Off, null, FullStockReconcilePolicy.Every4Hours, FullStockReconcileModes.Diff), rows.Schedules[store]);
            Assert.Equal((FullStockReconcilePolicy.Daily, null, null, null), rows.Schedules[ptt]);
            Assert.Equal((1800, false), await StockWriteAsync(store));

            object[] Pace(int seconds) => [new { platformCode = PlatformCodes.Trendyol, resourceType = "ORDERS", seconds }];
            foreach (var refused in new[] { Pace(59), Pace(3601), [.. Pace(60), .. Pace(120)], [new { platformCode = PlatformCodes.PttAvm, resourceType = "QUESTIONS", seconds = 600 }], [null!] })
                Assert.Equal(HttpStatusCode.BadRequest, await SaveAsync(client, csrf, second.Id, second.Version, second.Name, second.Limits, refused, second.FullStockFrequency));
            Assert.Equal(HttpStatusCode.BadRequest, await SaveAsync(client, csrf, second.Id, second.Version, second.Name, second.Limits, Pace(600), FullStockReconcilePolicy.Off));
            Assert.Equal(HttpStatusCode.NoContent, await SaveAsync(client, csrf, second.Id, second.Version, second.Name, second.Limits, Pace(600), FullStockReconcilePolicy.Hourly));
            rows = await RowsAsync(other);
            Assert.Equal((600, 600, 5, true, (int?)null), rows.Orders[store]);
            Assert.Equal((FullStockReconcilePolicy.Off, null, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Diff), rows.Schedules[store]);
            Assert.Equal((FullStockReconcilePolicy.Daily, null, null, null), rows.Schedules[ptt]);
            Assert.Equal(600, (await ListAsync(client))[1].Cadences.Single(pace => (pace.PlatformCode, pace.ResourceType) == (PlatformCodes.Trendyol, "ORDERS")).Seconds);

            // The scheduler's defaults pass keeps it, and a row it makes starts at it; a second pass writes nothing.
            await using (var scope = fixture.Host!.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.ConnectionSyncPolicies.IgnoreQueryFilters().Where(row => row.ConnectionId == store && row.ResourceType == "ORDERS").ExecuteDeleteAsync();
            }
            await MaintainAsync();
            rows = await RowsAsync(other);
            Assert.Equal((600, 600, 5, true, (int?)null), rows.Orders[store]);
            await MaintainAsync();
            Assert.Equal(rows.Versions, (await RowsAsync(other)).Versions);
            // Every read of its stores runs at what its package says, and the installation's own stores at the application's.
            var paces = await PacesAsync(other);
            Assert.All(paces, row => Assert.Equal(row.Key == (PlatformCodes.Trendyol, "ORDERS") ? 600 : Approved(row.Key.Platform, row.Key.Read)[1], row.Value));
            Assert.Equal(list.CadenceRules.Where(rule => rule.PlatformCode is PlatformCodes.Trendyol or PlatformCodes.PttAvm).Select(rule => (rule.PlatformCode, rule.ResourceType)).Order(), paces.Keys.Order());
            Assert.All(await PacesAsync(fixture.TenantId), row => Assert.Equal(row.Key == (PlatformCodes.Trendyol, "ORDERS") ? 240 : list.CadenceRules.Single(rule => (rule.PlatformCode, rule.ResourceType) == row.Key).DefaultSeconds, row.Value));
            var hostNow = await RowsAsync(fixture.TenantId);
            Assert.Equal((hostRows.Orders[hostStore], hostRows.Schedules[hostStore], hostRows.Schedules[hostPtt]), (hostNow.Orders[hostStore], hostNow.Schedules[hostStore], hostNow.Schedules[hostPtt]));

            // Without the marker nobody can tell the installation's own workspace from the others: no workspace is paced. A pace that is also an
            // earlier default of the application goes to today's until the marker is back, as in the installation's own workspace.
            await using (var scope = fixture.Host!.Services.CreateAsyncScope()) await HostMarker.ForgetAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), fixture.TenantId);
            try
            {
                Assert.Equal(HttpStatusCode.NoContent, await SaveAsync(client, csrf, list.Items[0].Id, list.Items[0].Version, list.Items[0].Name, list.Items[0].Limits, Pace(900), FullStockReconcilePolicy.Weekly));
                await MaintainAsync();
                Assert.Equal(hostNow.Versions, (await RowsAsync(fixture.TenantId)).Versions);
                var unpaced = await RowsAsync(other);
                Assert.Equal((rows.Orders[store], rows.Schedules[store], rows.Schedules[ptt]), (unpaced.Orders[store], unpaced.Schedules[store], unpaced.Schedules[ptt]));
            }
            finally { await fixture.AsHostAsync(); }
            await MaintainAsync();
            Assert.Equal(paces, await PacesAsync(other));
            Assert.Equal(HttpStatusCode.NoContent, await SaveAsync(client, csrf, list.Items[0].Id, list.Items[0].Version + 1, list.Items[0].Name, list.Items[0].Limits, Pace(480), list.Items[0].FullStockFrequency));

            // Back at the application's interval nothing is stored for it.
            Assert.Equal(HttpStatusCode.NoContent, await SaveAsync(client, csrf, second.Id, second.Version + 1, second.Name, second.Limits, Pace(120), second.FullStockFrequency));
            Assert.Equal((120, 600, 5, true, (int?)null), (await RowsAsync(other)).Orders[store]);
            await using var last = fixture.Host!.Services.CreateAsyncScope();
            Assert.False(await last.ServiceProvider.GetRequiredService<AppDbContext>().WorkspacePackageCadences.AnyAsync(row => row.PackageId == second.Id && row.PlatformCode == PlatformCodes.Trendyol && row.ResourceType == "ORDERS"));
            Assert.Equal(HttpStatusCode.NoContent, await SaveAsync(client, csrf, second.Id, second.Version + 2, second.Name, second.Limits, Pace(300), second.FullStockFrequency));
        }
    }

    // The table the owner approved on 30 Dec 2026: Küçük, Orta, Büyük.
    private static int[] Approved(string platform, string read) => (platform, read) switch
    {
        (_, "ORDERS") => [480, 300, 180],
        (PlatformCodes.Hepsiburada or PlatformCodes.Pazarama, "ORDER_LIFECYCLE") => [900, 600, 300],
        (PlatformCodes.PttAvm, "ORDER_LIFECYCLE") => [1800, 1200, 1200],
        (_, "ORDER_LIFECYCLE" or "ORDER_RECOVERY" or "ORDER_CARGO_INFO" or "ORDER_RECONCILE_SHORT") => [3600, 3600, 3600],
        (PlatformCodes.Shopify, "ORDER_RECONCILE_DAILY") => [259_200, 259_200, 259_200],
        (_, "ORDER_RECONCILE_DAILY" or "RETURN_RECONCILE_DAILY") => [259_200, 172_800, 172_800],
        (_, "RETURNS") => [1500, 1200, 900],
        (_, "RETURN_LIFECYCLE" or "RETURN_RECONCILE_SHORT") => [7200, 5400, 3600],
        (_, "QUESTIONS") => [900, 600, 300],
        (PlatformCodes.Shopify, "ORDER_INVOICE_RECONCILIATION") => [21_600, 21_600, 21_600],
        (_, "ORDER_INVOICE_RECONCILIATION") => [3600, 2700, 1800],
        (_, "FINANCE") => [43_200, 43_200, 28_800],
        (_, "REFERENCE_DATA") => [259_200, 259_200, 259_200],
        _ => throw new ArgumentOutOfRangeException(nameof(read), $"{platform} {read}")
    };

    private async Task<(int, bool)> StockWriteAsync(Guid connection)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var row = await scope.ServiceProvider.GetRequiredService<AppDbContext>().ConnectionSyncPolicies.AsNoTracking().SingleAsync(policy => policy.ConnectionId == connection && policy.ResourceType == MarketplaceExternalWritePolicies.Stock);
        return (row.IntervalSeconds, row.Enabled);
    }

    // The interval of every read a package paces, by marketplace.
    private async Task<Dictionary<(string Platform, string Read), int>> PacesAsync(Guid tenant)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var reads = WorkspaceReadPaces.Rules(scope.ServiceProvider.GetRequiredService<IConfiguration>()).Select(rule => rule.ResourceType).Distinct().ToArray();
        return await (from policy in db.ConnectionSyncPolicies.AsNoTracking()
                      join connection in db.PlatformConnections.AsNoTracking() on policy.ConnectionId equals connection.Id
                      where policy.TenantId == tenant && connection.TenantId == tenant && reads.Contains(policy.ResourceType)
                      select new { connection.PlatformCode, policy.ResourceType, policy.IntervalSeconds })
            .ToDictionaryAsync(row => (row.PlatformCode, row.ResourceType), row => row.IntervalSeconds);
    }

    private async Task MaintainAsync()
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        await new ScheduledJobProducer(scope.ServiceProvider.GetRequiredService<AppDbContext>(), TimeProvider.System, scope.ServiceProvider.GetRequiredService<IConfiguration>()).MaintainPoliciesAsync(true, CancellationToken.None);
    }

    // A Trendyol store read every three minutes by the workspace's own choice, its control closed, and a PTT AVM store with the control on.
    private async Task<(Guid Trendyol, Guid Ptt)> SeedReadsAsync(Guid tenant)
    {
        var now = DateTimeOffset.UtcNow;
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        PlatformConnection Store(string platform) => new()
        {
            Id = Guid.CreateVersion7(),
            PublicId = Guid.CreateVersion7(),
            TenantId = tenant,
            PlatformCode = platform,
            DisplayName = platform,
            Status = ConnectionStatus.Active,
            Environment = "PRODUCTION",
            SettingsJson = "{}",
            ExternalStoreId = Guid.NewGuid().ToString("N")[..12],
            ApiVersion = "v1"
        };
        var (trendyol, ptt) = (Store(PlatformCodes.Trendyol), Store(PlatformCodes.PttAvm));
        db.PlatformConnections.AddRange(trendyol, ptt);
        db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            ConnectionId = trendyol.Id,
            ResourceType = "ORDERS",
            IntervalSeconds = 240,
            OverlapSeconds = 600,
            JitterSeconds = 5,
            Enabled = true,
            UserDefined = true,
            IdleBackoffEnabled = false,
            IdleIntervalSeconds = 900
        });
        // A send's own row, with a delay of its time: no package paces it.
        db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenant, ConnectionId = trendyol.Id, ResourceType = MarketplaceExternalWritePolicies.Stock, IntervalSeconds = 1800, Enabled = false, UserDefined = true });
        FullStockReconcileSchedule Control(Guid connection, string frequency) => new() { Id = Guid.CreateVersion7(), TenantId = tenant, ConnectionId = connection, Frequency = frequency, Hour = 4, Minute = 10, DayOfWeek = 1, UpdatedAt = now };
        db.FullStockReconcileSchedules.AddRange(Control(trendyol.Id, FullStockReconcilePolicy.Off), Control(ptt.Id, FullStockReconcilePolicy.Daily));
        await db.SaveChangesAsync();
        return (trendyol.Id, ptt.Id);
    }

    private async Task<(Dictionary<Guid, (int, int, int, bool, int?)> Orders, Dictionary<Guid, (string, string?, string?, string?)> Schedules, string Versions)> RowsAsync(Guid tenant)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var policies = await db.ConnectionSyncPolicies.AsNoTracking().Where(row => row.TenantId == tenant).OrderBy(row => row.Id).ToListAsync();
        var schedules = await db.FullStockReconcileSchedules.AsNoTracking().Where(row => row.TenantId == tenant).OrderBy(row => row.Id).ToListAsync();
        return (policies.Where(row => row.ResourceType == "ORDERS").ToDictionary(row => row.ConnectionId, row => (row.IntervalSeconds, row.OverlapSeconds, row.JitterSeconds, row.IdleBackoffEnabled, row.IdleIntervalSeconds)),
            schedules.ToDictionary(row => row.ConnectionId, row => (row.Frequency, row.CycleMode, row.ClosedFrequency, row.ClosedCycleMode)),
            string.Join(",", policies.Select(row => $"{row.Id}:{row.Version}").Concat(schedules.Select(row => $"{row.Id}:{row.Version}"))));
    }

    [PostgreSqlFact]
    public async Task NobodyElseReadsOrChangesThem()
    {
        var other = await SeedAsync();
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Administrator, ownNetwork: true);
        using (client)
        using (signIn)
        {
            using (var read = await client.GetAsync(Packages)) Assert.Equal(HttpStatusCode.Forbidden, read.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, await SaveAsync(client, csrf, Guid.CreateVersion7(), 1, "x", new(1, 1, 1, 1, 2, 1, 4, 5)));
            Assert.Equal((HttpStatusCode.Forbidden, false), await GiveAsync(client, csrf, other, new { packageId = Guid.CreateVersion7(), password = ApiEndToEndFixture.Password }));
        }
    }

    private async Task<int> RecordsAsync(Guid package)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().AuditLogs.CountAsync(row => row.Action == WorkspacePackageService.PackageChangedAction && row.TenantId == null && row.TargetId == package.ToString("D"));
    }

    private static async Task<List<WorkspacePackageView>> ListAsync(HttpClient client) => [.. (await client.GetFromJsonAsync<WorkspacePackageList>(Packages))!.Items];
    private static Task<JsonElement> DetailAsync(HttpClient client, Guid tenant) => client.GetFromJsonAsync<JsonElement>($"{Tenants}/{tenant}");
    private static WorkspaceLimits Limits(JsonElement limits) => limits.Deserialize<WorkspaceLimits>(JsonSerializerOptions.Web)!;
    private static WorkspaceLimitOverrides Own(JsonElement own) => own.Deserialize<WorkspaceLimitOverrides>(JsonSerializerOptions.Web)!;

    private static (int Stores, int Products, int Users, long StorageBytes) Used(JsonElement package)
    {
        var used = package.GetProperty("used").Deserialize<WorkspaceUse>(JsonSerializerOptions.Web)!;
        return (used.Stores, used.Products, used.Users, used.StorageBytes);
    }

    // The limit counts the invoice provider's connection and a hidden store: the list, the firm's window and its own Paketim say that number.
    [PostgreSqlFact]
    public async Task TheAdministratorSeesTheStoresAsTheLimitCountsThem()
    {
        await fixture.AsHostAsync();
        var other = await SeedAsync();
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        foreach (var (platform, status) in new[] { ("TRENDYOL", ConnectionStatus.Active), (PlatformCodes.TrendyolEFaturam, ConnectionStatus.Active), ("PTTAVM", ConnectionStatus.Hidden), ("N11", ConnectionStatus.Deleted) })
            db.PlatformConnections.Add(new PlatformConnection
            {
                Id = Guid.CreateVersion7(),
                PublicId = Guid.CreateVersion7(),
                TenantId = other,
                PlatformCode = platform,
                Environment = "PRODUCTION",
                DisplayName = platform,
                ExternalStoreId = $"count-{platform}-{other:N}",
                Status = status,
                SettingsJson = "{}",
                ApiVersion = "v1"
            });
        await db.SaveChangesAsync();
        var (client, _, _) = await PlatformTenantsPostgreSqlTests.AdministratorAsync(fixture);
        using (client)
        {
            var detail = await DetailAsync(client, other);
            var row = (await client.GetFromJsonAsync<JsonElement>(Tenants)).GetProperty("items").EnumerateArray().Single(item => item.GetProperty("id").GetGuid() == other);
            Assert.Equal((3, 3, 1), (row.GetProperty("stores").GetInt32(), Used(detail.GetProperty("package")).Stores, detail.GetProperty("stores").GetArrayLength()));
        }
    }

    // The package's own, so a save of something else leaves it; daily where the list cannot be read or does not hold it.
    private static async Task<string> FrequencyAsync(HttpClient client, Guid package)
    {
        using var read = await client.GetAsync(Packages);
        return read.IsSuccessStatusCode ? (await read.Content.ReadFromJsonAsync<WorkspacePackageList>())!.Items.SingleOrDefault(item => item.Id == package)?.FullStockFrequency ?? FullStockReconcilePolicy.Daily : FullStockReconcilePolicy.Daily;
    }

    private static async Task<HttpStatusCode> SaveAsync(HttpClient client, string csrf, Guid package, long version, string name, WorkspaceLimits limits, object? cadences = null, string? fullStockFrequency = null)
    {
        fullStockFrequency ??= await FrequencyAsync(client, package);
        using var request = ApiTestHost.Json(HttpMethod.Put, $"{Packages}/{package}", csrf, new { name, limits, cadences = cadences ?? Array.Empty<object>(), fullStockFrequency });
        request.Headers.TryAddWithoutValidation("If-Match", $"\"v{version}\"");
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    // Over the version the detail answers, unless another is given.
    private static async Task<(HttpStatusCode Status, bool Done)> GiveAsync(HttpClient client, string csrf, Guid tenant, object body, long? version = null)
    {
        if (version is null)
        {
            using var read = await client.GetAsync($"{Tenants}/{tenant}");
            version = read.IsSuccessStatusCode && (await read.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("package") is { ValueKind: JsonValueKind.Object } package ? package.GetProperty("version").GetInt64() : 1;
        }
        using var request = ApiTestHost.Json(HttpMethod.Put, $"{Tenants}/{tenant}/package", csrf, body);
        request.Headers.TryAddWithoutValidation("If-Match", $"\"v{version}\"");
        using var response = await client.SendAsync(request);
        return (response.StatusCode, response.IsSuccessStatusCode);
    }

    // One live card and one archived, one person who waits to join, a file on the disk and a linked picture that is not.
    private async Task<Guid> SeedAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"pack-{Guid.NewGuid():N}"[..20], DisplayName = "Paketli Firma", CreatedAt = now, UpdatedAt = now };
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var email = fixture.Email(MembershipRole.Operations);
        var user = await db.Users.Where(row => row.Email == email).Select(row => row.Id).SingleAsync();
        db.Tenants.Add(tenant);
        db.TenantInvitations.Add(new TenantInvitation { Id = Guid.CreateVersion7(), TenantId = tenant.Id, UserId = user, Email = email, DisplayName = "Davetli", Role = MembershipRole.Operations, CreatedAt = now, ExpiresAt = now.AddDays(1) });
        foreach (var status in new[] { ProductStatus.Active, ProductStatus.Archived })
            db.Products.Add(new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = $"Kart {status}", Status = status, CreatedAt = now, UpdatedAt = now });
        foreach (var (classification, size) in new[] { ("PRODUCT_MEDIA", 700L), ("PRODUCT_MEDIA_URL", 9_000L) })
            db.FileAssets.Add(new FileAsset { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Classification = classification, RelativePath = $"{tenant.Id:N}/{classification}", MimeType = "image/png", SizeBytes = size, Sha256 = new string('a', 64), Status = "ACTIVE", CreatedAt = now });
        await db.SaveChangesAsync();
        return tenant.Id;
    }
}
