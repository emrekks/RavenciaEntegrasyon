using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Worker;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A new firm from nothing to running (owner, 31 Dec 2026: a tenant's panel works like his, and no new store may bring up what the first real firm
// did). Through the real API and the worker's own job dispatch, against a scripted marketplace: an empty firm connects a store, reads its orders,
// pulls its products, connects a second store, which is matched by itself, sends it the panel's stock and price, and an order of the first store
// lowers the second's. Whatever a step leaves undone fails here, not in the next firm. Invented stores only.
[Collection("postgres-integration")]
public sealed class NewFirmJourneyPostgreSqlTests
{
    // Barcode, price, stock: the first store's, which become the panel's, and the second's own.
    private static readonly (string Code, decimal Price, decimal Stock, decimal PriceThere, decimal StockThere)[] Listed =
    [
        ("8690000000011", 500m, 5m, 450m, 9m),
        ("8690000000028", 500m, 3m, 500m, 3m),
        ("8690000000035", 750m, 4m, 700m, 1m)
    ];

    [PostgreSqlTheory]
    [InlineData("N11", "PAZARAMA")]
    [InlineData("TRENDYOL", "HEPSIBURADA")]
    [InlineData("PAZARAMA", "TRENDYOL")]
    public async Task A_new_firm_runs_by_itself_from_its_first_store_to_an_order(string first, string second)
    {
        var fixture = new ApiEndToEndFixture();
        await fixture.InitializeAsync();
        try
        {
            var market = new Marketplace();
            using var host = Host(fixture, market);
            var firm = new Firm(fixture, host, await SignInAsync(fixture, host));

            // The first store: its orders are read at once, those of products the panel has not read yet are no problem to tell.
            var one = await firm.ConnectAsync(first);
            market.List(one, first, Listed.Select(x => (x.Code, x.Price, x.Stock)));
            market.Order(one, "ESKI-1", Listed[0].Code, 1m, DateTimeOffset.UtcNow.AddDays(-2));
            await firm.RunAsync();
            Assert.Equal(FirstSendStates.Products, (await firm.StoreAsync(one)).FirstSendState);
            Assert.Empty(await firm.UnmatchedSalesAsync());

            // Ürünleri Çek: the cards open with the store's own stock and prices, and the first send has nothing to change there.
            await firm.PostAsync($"/connections/{one:D}/product-sync-jobs?full=true");
            await firm.RunAsync();
            Assert.Equal(Listed.Select(x => (x.Code, x.Price, x.Stock)), await firm.PanelAsync());
            Assert.Null((await firm.StoreAsync(one)).FirstSendState);
            Assert.True(await firm.SendsAsync(one));
            Assert.Empty(market.Sent(one));

            // The second store: the panel matches it, tells its owner what the first send changes, and sends the panel's numbers.
            var two = await firm.ConnectAsync(second);
            market.List(two, second, Listed.Select(x => (x.Code, x.PriceThere, x.StockThere)));
            await firm.RunAsync();
            Assert.Equal(FirstSendStates.Scheduled, (await firm.StoreAsync(two)).FirstSendState);
            Assert.Empty(market.Sent(two));
            await firm.PostAsync($"/connections/{two:D}/first-send");
            await firm.RunAsync();
            Assert.Null((await firm.StoreAsync(two)).FirstSendState);
            Assert.Equal(Listed.Select(x => (x.Code, x.Price, x.Stock)), market.Now(two));
            Assert.Equal(await firm.PanelAsync(), Listed.Select(x => (x.Code, x.Price, x.Stock)));

            // An order of the first store: the panel's stock goes down and the second store gets the new number.
            market.Order(one, "YENI-1", Listed[0].Code, 2m, DateTimeOffset.UtcNow);
            await firm.PostAsync($"/connections/{one:D}/sync-policies/ORDERS/runs");
            await firm.RunAsync();
            Assert.Equal(3m, (await firm.PanelAsync()).First().Stock);
            Assert.Equal(3m, market.Now(two).First().Stock);

            // Nothing is left undone and nothing is told: no failed job, no open problem, no step the Admin's bell would name a day later.
            Assert.Empty(await firm.OpenProblemsAsync());
            Assert.Empty(await firm.StallsAsync(TimeSpan.FromHours(25)));
        }
        finally
        {
            await LeaveAsync(fixture);
            await fixture.DisposeAsync();
        }
    }

    // The firm as its owner and the worker drive it.
    private sealed class Firm(ApiEndToEndFixture fixture, WebApplicationFactory<SessionAuthMiddleware> host, (HttpClient Client, string Csrf) panel)
    {
        private Guid Tenant => fixture.TenantId;

        public Task<JsonElement> PostAsync(string path, object? body = null) => SendAsync(HttpMethod.Post, path, body);

        private async Task<JsonElement> SendAsync(HttpMethod method, string path, object? body, long? version = null)
        {
            var request = ApiTestHost.Json(method, $"/api/v1{path}", panel.Csrf, body ?? new { });
            if (version is { } v) request.Headers.TryAddWithoutValidation("If-Match", $"\"v{v}\"");
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            using var response = await panel.Client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, $"{path}: {(int)response.StatusCode} {text}");
            return JsonDocument.Parse(text).RootElement.Clone();
        }

        public async Task<Guid> ConnectAsync(string platform)
        {
            var id = $"yf{Guid.NewGuid():N}"[..14];
            object store = platform switch
            {
                "N11" => new { displayName = platform, environment = "PRODUCTION", externalStoreId = id, apiVersion = "V1", platformCode = platform, n11AppKey = "deneme-anahtar-1", n11AppSecret = "deneme-sifre-1" },
                "PAZARAMA" => new { displayName = platform, environment = "PRODUCTION", externalStoreId = id, apiVersion = "V1", platformCode = platform, pazaramaClientId = "deneme-anahtar-1", pazaramaClientSecret = "deneme-sifre-1" },
                "HEPSIBURADA" => new { displayName = platform, environment = "PRODUCTION", externalStoreId = Guid.NewGuid().ToString("D"), apiVersion = "V1.0", platformCode = platform, hepsiburadaServiceKey = "deneme-anahtar-1" },
                _ => new { displayName = platform, environment = "PRODUCTION", externalStoreId = Random.Shared.Next(100_000, 999_999).ToString(System.Globalization.CultureInfo.InvariantCulture), apiVersion = "V2", platformCode = platform }
            };
            var body = await PostAsync("/connections", store);
            // Trendyol's keys are typed as the second half of the same form.
            if (platform == "TRENDYOL")
                body = await SendAsync(HttpMethod.Put, $"/connections/{body.GetProperty("id").GetGuid():D}/credential", new { apiKey = "deneme-anahtar-1", apiSecret = "deneme-sifre-1" }, body.GetProperty("version").GetInt64());
            Assert.Equal("ACTIVE", body.GetProperty("status").GetString());
            return body.GetProperty("id").GetGuid();
        }

        // What the worker does until nothing is left: it leads new stores on and runs every job of the firm. A job that waits for its time gets it.
        public async Task RunAsync()
        {
            var runs = 0;
            for (var quiet = false; !quiet;)
            {
                await using (var db = NewContext())
                    foreach (var store in await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == Tenant && x.FirstSendState != null).Select(x => x.Id).ToListAsync())
                    {
                        await using var scope = Scope();
                        await scope.ServiceProvider.GetRequiredService<ConnectionOpeningService>().AdvanceAsync(Tenant, store, CancellationToken.None);
                    }
                List<Guid> jobs;
                await using (var db = NewContext())
                {
                    var waiting = db.IntegrationJobs.Where(x => x.TenantId == Tenant && (x.Status == JobStatus.Pending || x.Status == JobStatus.RetryScheduled));
                    await waiting.ExecuteUpdateAsync(set => set.SetProperty(x => x.AvailableAt, DateTimeOffset.UtcNow.AddSeconds(-1)));
                    jobs = await waiting.OrderBy(x => x.Priority).ThenBy(x => x.CreatedAt).Select(x => x.Id).ToListAsync();
                }
                quiet = jobs.Count == 0;
                foreach (var id in jobs)
                {
                    await RunJobAsync(id);
                    Assert.True(++runs < 500, "The firm's jobs do not come to an end");
                }
            }
        }

        private async Task RunJobAsync(Guid id)
        {
            await using var scope = Scope();
            var leases = scope.ServiceProvider.GetRequiredService<IJobLeaseService>();
            if (await leases.TryLeaseAsync(TimeSpan.FromMinutes(5), null, null, CancellationToken.None, onlyJobId: id) is not { } job) return;
            await using var run = Scope();
            JobExecutionResult result;
            try { result = await WorkerJobDispatch.DispatchAsync(run.ServiceProvider, job, CancellationToken.None); }
            catch (Exception exception) when (exception is not Xunit.Sdk.XunitException) { throw new InvalidOperationException($"{job.JobType}: {exception.Message}", exception); }
            Assert.True(result.Kind is JobCompletionKind.Succeeded or JobCompletionKind.Retry, $"{job.JobType}: {result.Kind} {result.ErrorCode} {result.ErrorSummary} {job.PayloadJson}");
            await leases.CompleteAsync(job.Id, job.LeaseToken, result, CancellationToken.None);
        }

        private AsyncServiceScope Scope() => host.Services.GetRequiredService<IServiceScopeFactory>().CreateTenantScope(Tenant);

        public async Task<PlatformConnection> StoreAsync(Guid id)
        {
            await using var db = NewContext();
            return await db.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == id);
        }

        public async Task<bool> SendsAsync(Guid id)
        {
            await using var db = NewContext();
            return await db.ConnectionSyncPolicies.CountAsync(x => x.ConnectionId == id && x.Enabled && (x.ResourceType == MarketplaceExternalWritePolicies.Price || x.ResourceType == MarketplaceExternalWritePolicies.Stock)) == 2;
        }

        public async Task<IReadOnlyList<(string Code, decimal Price, decimal Stock)>> PanelAsync()
        {
            await using var db = NewContext();
            var rows = await (from variant in db.ProductVariants.AsNoTracking()
                              join stock in db.InventoryItems.AsNoTracking() on variant.Id equals stock.VariantId
                              where variant.TenantId == Tenant
                              orderby variant.Barcode
                              select new { variant.Barcode, variant.DefaultSalePrice, stock.OnHand }).ToListAsync();
            return [.. rows.Select(row => (row.Barcode!, row.DefaultSalePrice ?? 0m, row.OnHand))];
        }

        public async Task<IReadOnlyList<string>> UnmatchedSalesAsync()
        {
            await using var db = NewContext();
            return await db.OperationalIssues.Where(x => x.TenantId == Tenant && x.Code == OrderIngestionService.UnmatchedOrderLineIssueCode).Select(x => x.Summary).ToListAsync();
        }

        public async Task<IReadOnlyList<string>> OpenProblemsAsync()
        {
            await using var db = NewContext();
            JobStatus[] failed = [JobStatus.Dead, JobStatus.Blocked, JobStatus.ManualReview];
            return [.. await db.OperationalIssues.Where(x => x.TenantId == Tenant && x.Status != IssueStatus.Resolved).Select(x => $"{x.Code} {x.Summary}").ToListAsync(),
                .. await db.IntegrationJobs.Where(x => x.TenantId == Tenant && failed.Contains(x.Status)).Select(x => $"{x.JobType} {x.LastErrorCode}").ToListAsync()];
        }

        public async Task<IReadOnlyList<string>> StallsAsync(TimeSpan later)
        {
            await using var scope = Scope();
            return [.. (await NewStoreStalls.FindAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), Tenant, DateTimeOffset.UtcNow + later, CancellationToken.None)).Select(stall => $"{stall.Store.PlatformCode} {stall.Step}")];
        }
    }

    private static AppDbContext NewContext() => TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")).Options);

    private static WebApplicationFactory<SessionAuthMiddleware> Host(ApiEndToEndFixture fixture, Marketplace market) => fixture.Host!.WithWebHostBuilder(builder =>
    {
        builder.UseSetting("FeatureFlags:ExternalWrites", "true");
        builder.UseSetting("Marketplace:PublicBaseUrl", "https://panel.example.test");
        builder.ConfigureTestServices(services =>
        {
            foreach (var port in services.Select(service => service.ServiceType).Where(type => type.IsInterface && type.Name.EndsWith("Port", StringComparison.Ordinal)).Distinct().ToArray())
            {
                services.RemoveAll(port);
                services.AddSingleton(port, ScriptedPort.For(port, market));
            }
        });
    });

    private static async Task<(HttpClient, string)> SignInAsync(ApiEndToEndFixture fixture, WebApplicationFactory<SessionAuthMiddleware> host)
    {
        var client = host.CreateClient();
        var csrf = await fixture.Host!.CsrfAsync(client);
        using var signIn = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/login", csrf, new { email = fixture.Email(MembershipRole.Administrator), password = ApiEndToEndFixture.Password }));
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
        return (client, csrf);
    }

    // The firm stays in the test database as one that is over: other tests count open stores and waiting jobs.
    private static async Task LeaveAsync(ApiEndToEndFixture fixture)
    {
        if (fixture.Host is null) return;
        await using var db = NewContext();
        await db.IntegrationJobs.Where(x => x.TenantId == fixture.TenantId && x.CompletedAt == null).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, JobStatus.Cancelled));
        await db.PlatformConnections.Where(x => x.TenantId == fixture.TenantId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, ConnectionStatus.Disabled).SetProperty(x => x.FirstSendState, (string?)null));
    }

    // What every store lists and sold, and the price and stock the panel sent it.
    internal sealed class Marketplace
    {
        private sealed record Listing(string Code, decimal Price, decimal Stock);

        private readonly ConcurrentDictionary<Guid, (string Platform, List<Listing> Listings, List<RemoteOrder> Orders, List<string> Sent, List<RemoteWebhook> Webhooks)> stores = new();

        private (string Platform, List<Listing> Listings, List<RemoteOrder> Orders, List<string> Sent, List<RemoteWebhook> Webhooks) Store(Guid id) => stores.GetOrAdd(id, _ => ("", [], [], [], []));

        public void List(Guid id, string platform, IEnumerable<(string Code, decimal Price, decimal Stock)> listings) =>
            stores[id] = (platform, [.. listings.Select(x => new Listing(x.Code, x.Price, x.Stock))], [], [], []);

        public void Order(Guid id, string number, string code, decimal quantity, DateTimeOffset at)
        {
            var status = Store(id).Platform switch { "HEPSIBURADA" => "Open", "PAZARAMA" => "3", _ => "Created" };
            Store(id).Orders.Add(new RemoteOrder(number, number, at, at, "TRY", 100m, 0m, 100m, "{}", "{}", "{}",
                [new RemoteOrderLine($"{number}-1", code, code, "Deneme Ürünü", quantity, 100m, 20m, status)],
                [new RemotePackage($"pkg-{number}", null, status, at, null, null, [new RemotePackageAllocation($"{number}-1", quantity, 0m, 0m, 0m, 0m)], 100m, 0m, 100m)], "{}"));
        }

        public IReadOnlyList<string> Sent(Guid id) => Store(id).Sent;
        public IReadOnlyList<(string Code, decimal Price, decimal Stock)> Now(Guid id) => [.. Store(id).Listings.OrderBy(x => x.Code, StringComparer.Ordinal).Select(x => (x.Code, x.Price, x.Stock))];

        // The answer to one port call; null: nothing special, an empty page or "not supported".
        public object? Answer(string method, object?[] arguments)
        {
            if (arguments.OfType<AdapterContext>().FirstOrDefault() is not { } context) return null;
            var store = Store(context.ConnectionId);
            switch (method)
            {
                case nameof(IConnectionPort.TestAsync):
                    var tested = Connection(context.ConnectionId);
                    return AdapterResult<ConnectionIdentity>.Success(new(tested.PlatformCode, tested.Environment, tested.ExternalStoreId, tested.ApiVersion, "scope"));
                case nameof(IConnectionPort.DiscoverCapabilitiesAsync):
                    var known = Connection(context.ConnectionId);
                    return AdapterResult<IReadOnlyList<CapabilityEvidence>>.Success([.. new[] { MarketplaceCapabilities.ConnectionTest, MarketplaceCapabilities.ProductRead, MarketplaceCapabilities.OrderRead }
                        .Concat(PlatformProfile.TryOf(known.PlatformCode)!.WriteEvidence)
                        .Select(code => new CapabilityEvidence(code, "SUPPORTED", known.ApiVersion, known.Environment, known.ExternalStoreId,
                            $"https://{CapabilityEvidencePolicy.OfficialDocumentationHost(known.PlatformCode)}", "test", null, null, "Sahte pazaryeri kanıtı.", null, DateTimeOffset.UtcNow))]);
                case nameof(IWebhookRegistrationPort.CreateWebhookAsync):
                    store.Webhooks.Add(new($"bildirim-{store.Webhooks.Count + 1}", (string)arguments[1]!, "ACTIVE", (string)arguments[2]!, null));
                    return AdapterResult<string>.Success(store.Webhooks[^1].Id);
                case nameof(IWebhookRegistrationPort.ListWebhooksAsync): return AdapterResult<IReadOnlyList<RemoteWebhook>>.Success([.. store.Webhooks]);
                case nameof(IWebhookRegistrationPort.ActivateWebhookAsync): return AdapterResult<bool>.Success(true);
                case nameof(IReferenceDataPort.ReadAsync) when arguments[1] is ReferenceResource resource:
                    return AdapterResult<AdapterPageResult<RemoteReferenceItem>>.Success(new([new(resource.ResourceType, "1", resource.ParentExternalId, "Deneme", "Deneme", 0, true, true, "{}")], null, false, 1));
                case nameof(IProductPort.ListCatalogAsync):
                    var products = store.Listings.Select(x => new RemoteCatalogProduct($"p-{x.Code}", $"M-{x.Code}", $"Deneme Ürünü {x.Code}", "Deneme ürünü açıklaması", "1", "Deneme", "1", "Tişört", [],
                        [new RemoteCatalogVariant(store.Platform == "HEPSIBURADA" ? $"HBV0{x.Code}" : x.Code, x.Code, x.Code, $"M-{x.Code}", new Dictionary<string, string>(), false, x.Price, x.Price, 20m, x.Stock, "TRY", "{}")], "{}")).ToList();
                    return AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Success(new(products, null, false, products.Count));
                case nameof(IOrderPort.PollAsync) when arguments.OfType<OrderPollWindow>().Any():
                    return AdapterResult<AdapterPageResult<RemoteOrder>>.Success(new([.. store.Orders], null, false, store.Orders.Count));
                case nameof(IOrderPort.GetAsync) when arguments[1] is string number && store.Orders.FirstOrDefault(x => x.OrderNumber == number) is { } order:
                    return AdapterResult<RemoteOrder>.Success(order);
                case nameof(IInventoryPricePort.PushPriceAndInventoryAsync):
                    Take(store.Listings, (string)arguments[1]!);
                    store.Sent.Add((string)arguments[1]!);
                    return AdapterResult<RemoteOperationRef>.Success(new(OperationId(store.Platform, store.Sent), "PRICE_INVENTORY", DateTimeOffset.UtcNow));
                case nameof(IProductPort.GetOperationAsync):
                    var operation = (string)arguments[1]!;
                    var sent = store.Sent[int.Parse(operation.Split(':')[1], System.Globalization.CultureInfo.InvariantCulture) - 1];
                    return AdapterResult<RemoteOperationStatus>.Success(new(operation, "COMPLETED", [.. store.Listings.Where(x => sent.Contains($"\"{x.Code}\"", StringComparison.Ordinal))
                        .Select(x => new RemoteOperationLine(x.Code, true, null, null, false))]));
                default: return null;
            }
        }

        private static PlatformConnection Connection(Guid id)
        {
            using var db = NewContext();
            return db.PlatformConnections.AsNoTracking().Single(x => x.Id == id);
        }

        // The price and the stock wherever the marketplace's own request keeps them.
        // Pazarama takes price and stock in two requests, and its operation id names both with their line counts.
        private static string OperationId(string platform, List<string> sent)
        {
            if (platform != "PAZARAMA") return $"op:{sent.Count}";
            using var payload = JsonDocument.Parse(sent[^1]);
            return string.Join('|', new[] { "price", "stock" }.Select(part => (Part: part, Lines: payload.RootElement.GetProperty(part).GetArrayLength()))
                .Where(x => x.Lines > 0).Select(x => $"{x.Part[0]}:{sent.Count}:{x.Lines}"));
        }

        private static void Take(List<Listing> listings, string payload)
        {
            using var document = JsonDocument.Parse(payload);
            foreach (var line in Objects(document.RootElement))
                for (var index = 0; index < listings.Count; index++)
                    if (line.EnumerateObject().Any(field => field.Value.ValueKind == JsonValueKind.String && field.Value.GetString() == listings[index].Code))
                        listings[index] = listings[index] with
                        {
                            Price = Number(line, "salePrice", "price", "Price") ?? listings[index].Price,
                            Stock = Number(line, "quantity", "stockCount", "availableStock", "AvailableStock", "stock") ?? listings[index].Stock
                        };
        }

        private static IEnumerable<JsonElement> Objects(JsonElement element) => element.ValueKind switch
        {
            JsonValueKind.Object => [element, .. element.EnumerateObject().SelectMany(field => Objects(field.Value))],
            JsonValueKind.Array => element.EnumerateArray().SelectMany(Objects),
            _ => []
        };

        private static decimal? Number(JsonElement line, params string[] names) =>
            names.Select(name => line.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDecimal() : (decimal?)null).FirstOrDefault(value => value is not null);
    }

    // Every port of the marketplaces: what the script does not know is an empty list, or not supported.
    internal class ScriptedPort : DispatchProxy
    {
        private Marketplace market = null!;

        internal static object For(Type port, Marketplace market)
        {
            var proxy = Create(port, typeof(ScriptedPort));
            ((ScriptedPort)proxy).market = market;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? arguments)
        {
            var type = method!.ReturnType;
            if (!type.IsGenericType || type.GetGenericTypeDefinition() != typeof(Task<>)) throw new NotSupportedException(method.Name);
            var result = type.GetGenericArguments()[0];
            return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(result).Invoke(null, [market.Answer(method.Name, arguments ?? []) ?? Default(result, method.Name)]);
        }

        private static object? Default(Type result, string method)
        {
            if (!result.IsGenericType || result.GetGenericTypeDefinition() != typeof(AdapterResult<>)) throw new NotSupportedException(method);
            var value = result.GetGenericArguments()[0];
            // An answer that holds a list is an empty one.
            if (List(value) is { } list) return result.GetMethod("Success")!.Invoke(null, [list, null]);
            if (value.IsClass && value.GetConstructors().MaxBy(made => made.GetParameters().Length)?.GetParameters() is { } fields && fields.Any(field => List(field.ParameterType) is not null))
                return result.GetMethod("Success")!.Invoke(null, [Activator.CreateInstance(value,
                    [.. fields.Select(field => List(field.ParameterType) ?? (field.ParameterType.IsValueType ? Activator.CreateInstance(field.ParameterType) : null))]), null]);
            return result.GetMethod("Failure")!.Invoke(null, [new AdapterError(AdapterErrorClass.NotSupported, "NOT_SCRIPTED", $"{method} denemede yok.", null, null, null), null]);
        }

        private static Array? List(Type type) =>
            type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IReadOnlyList<>) ? Array.CreateInstance(type.GetGenericArguments()[0], 0) : null;
    }
}
