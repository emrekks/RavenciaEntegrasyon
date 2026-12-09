using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-007 F2 (9 Dec 2026): POST /orders/{id}/instant-process ("İşleme Al" on an order with no package yet) reads the order from
// the marketplace inside the request, stores it, and goes on with the picking action. Through the real API pipeline on PostgreSQL
// against a scripted marketplace. F0 pinned today's answers (status, body, what the read leaves in the panel's tables, no job row);
// F2 keeps every answer and adds the job row of the read. External writes are off in this host: the picking itself is refused
// after the read, so no marketplace write is ever attempted here. Invented order numbers only.
[Collection("postgres-integration")]
public sealed class InstantOrderRefreshEndpointPostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    public enum Outcome { Found, Timeout, Refused }

    private sealed class Calls
    {
        public int Gets;
    }

    private WebApplicationFactory<SessionAuthMiddleware> Host(Outcome outcome, Calls calls, RemoteOrder? order) => fixture.Host!.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
    {
        services.RemoveAll<IOrderPort>();
        services.AddScoped<IOrderPort>(_ => new ScriptedOrderPort(outcome, calls, order));
    }));

    private async Task<(HttpClient Client, string Csrf)> SignInAsync(WebApplicationFactory<SessionAuthMiddleware> host, MembershipRole role)
    {
        var client = host.CreateClient();
        var csrf = await fixture.Host!.CsrfAsync(client);
        using var signIn = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/login", csrf, new { email = fixture.Email(role), password = ApiEndToEndFixture.Password }));
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
        return (client, csrf);
    }

    private static HttpRequestMessage InstantRequest(Guid orderId, string csrf, bool key = true)
    {
        var request = ApiTestHost.Json(HttpMethod.Post, $"/api/v1/orders/{orderId:D}/instant-process", csrf);
        if (key) request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return request;
    }

    private static AppDbContext NewContext() => new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")).Options);

    private sealed record Seed(Guid ConnectionId, Guid OrderId, string OrderNumber);

    // A Pazarama store (instant picking exists for Trendyol, N11 and Pazarama) and an order of it that holds no package yet.
    private async Task<Seed> SeedAsync(bool withPackage = false)
    {
        var now = DateTimeOffset.UtcNow;
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = fixture.TenantId,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = "PAZARAMA",
            Environment = "PRODUCTION",
            DisplayName = "Pazarama anında işleme testi",
            ExternalStoreId = $"io{Guid.NewGuid():N}"[..16],
            Status = "ACTIVE",
            ApiVersion = "V1",
            SettingsJson = "{}",
            Version = 1
        };
        var number = $"IO-{Guid.NewGuid():N}"[..14];
        var order = new Order
        {
            Id = Guid.CreateVersion7(),
            TenantId = fixture.TenantId,
            ConnectionId = connection.Id,
            ExternalOrderId = number,
            OrderNumber = number,
            Currency = "TRY",
            OrderedAt = now.AddMinutes(-30),
            LastRemoteModifiedAt = now.AddMinutes(-30),
            CustomerSnapshotJson = "{}",
            ShipmentAddressSnapshotJson = "{}",
            InvoiceAddressSnapshotJson = "{}",
            DerivedStatus = "NEW",
            CreatedAt = now.AddMinutes(-30),
            UpdatedAt = now.AddMinutes(-30),
            Version = 1
        };
        await using var db = NewContext();
        db.PlatformConnections.Add(connection);
        db.Orders.Add(order);
        if (withPackage)
            db.ShipmentPackages.Add(new ShipmentPackage { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, ConnectionId = connection.Id, OrderId = order.Id, ExternalPackageId = $"pkg-{number}", RawStatus = "Created", Status = ShipmentPackageStatus.New, Version = 1 });
        await db.SaveChangesAsync();
        return new(connection.Id, order.Id, number);
    }

    // An invented one-line, one-package order as Pazarama's mapper stores it.
    private static RemoteOrder Remote(string number)
    {
        var now = DateTimeOffset.UtcNow;
        var lineId = Guid.NewGuid().ToString();
        return new RemoteOrder(number, number, now.AddMinutes(-30), now.AddMinutes(-1), "TRY", 100m, 0m, 100m, "{}", "{}", "{}",
            [new RemoteOrderLine(lineId, "SKU-INSTANT", null, "Deneme Ürünü", 1m, 100m, 20m, "Created")],
            [new RemotePackage($"pkg-{number}", null, "Created", now.AddMinutes(-1), null, null, [new RemotePackageAllocation(lineId, 1m, 0m, 0m, 0m, 0m)], 100m, 0m, 100m)],
            "{}");
    }

    private async Task CleanupAsync(Seed seed)
    {
        await using var db = NewContext();
        var orderIds = await db.Orders.Where(x => x.ConnectionId == seed.ConnectionId).Select(x => x.Id).ToListAsync();
        await db.JobAttempts.Where(x => db.IntegrationJobs.Any(job => job.Id == x.JobId && job.ConnectionId == seed.ConnectionId)).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(x => x.TenantId == fixture.TenantId && db.IntegrationJobs.Any(job => job.ConnectionId == seed.ConnectionId && x.AggregateId == job.Id)).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(x => x.ConnectionId == seed.ConnectionId).ExecuteDeleteAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.connection_backoffs WHERE \"ConnectionId\" = {seed.ConnectionId}");
        await db.OrderStatusHistory.Where(x => orderIds.Contains(x.OrderId)).ExecuteDeleteAsync();
        await db.PackageLineAllocations.Where(x => db.ShipmentPackages.Any(package => package.Id == x.PackageId && package.ConnectionId == seed.ConnectionId)).ExecuteDeleteAsync();
        await db.ShipmentPackages.Where(x => x.ConnectionId == seed.ConnectionId).ExecuteDeleteAsync();
        await db.OrderFinancialAllocations.Where(x => orderIds.Contains(x.OrderId)).ExecuteDeleteAsync();
        await db.OrderLines.Where(x => orderIds.Contains(x.OrderId)).ExecuteDeleteAsync();
        await db.Orders.Where(x => x.ConnectionId == seed.ConnectionId).ExecuteDeleteAsync();
        await db.SyncCursors.Where(x => x.ConnectionId == seed.ConnectionId).ExecuteDeleteAsync();
        await db.OperationalIssues.Where(x => x.ConnectionId == seed.ConnectionId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(x => x.Id == seed.ConnectionId).ExecuteDeleteAsync();
    }

    // What a read leaves in the panel's own tables for one store (the tenant-wide counts are read as before and after).
    internal sealed record Footprint(int Orders, int Lines, int Packages, int Allocations, int History, int Jobs, int Attempts, string Cursors, string? ConnectionError);

    internal static async Task<Footprint> FootprintAsync(Guid connectionId)
    {
        await using var db = NewContext();
        var orderIds = await db.Orders.AsNoTracking().Where(x => x.ConnectionId == connectionId).Select(x => x.Id).ToListAsync();
        var cursors = await db.SyncCursors.AsNoTracking().Where(x => x.ConnectionId == connectionId).OrderBy(x => x.ResourceType).Select(x => x.ResourceType).ToListAsync();
        return new(orderIds.Count,
            await db.OrderLines.CountAsync(x => orderIds.Contains(x.OrderId)),
            await db.ShipmentPackages.CountAsync(x => x.ConnectionId == connectionId),
            await db.PackageLineAllocations.CountAsync(x => db.ShipmentPackages.Any(package => package.Id == x.PackageId && package.ConnectionId == connectionId)),
            await db.OrderStatusHistory.CountAsync(x => orderIds.Contains(x.OrderId)),
            await db.IntegrationJobs.CountAsync(x => x.ConnectionId == connectionId),
            await db.JobAttempts.CountAsync(x => db.IntegrationJobs.Any(job => job.Id == x.JobId && job.ConnectionId == connectionId)),
            string.Join(',', cursors),
            await db.PlatformConnections.AsNoTracking().Where(x => x.Id == connectionId).Select(x => x.LastErrorCode).SingleAsync());
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(WebApplicationFactory<SessionAuthMiddleware> host, Guid orderId, MembershipRole role = MembershipRole.Administrator)
    {
        var (client, csrf) = await SignInAsync(host, role);
        using (client)
        {
            using var response = await client.SendAsync(InstantRequest(orderId, csrf));
            return (response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>());
        }
    }

    // The read stored the order's package and line; the picking then stopped at the closed write switch, so nothing was sent.
    [PostgreSqlFact]
    public async Task An_order_without_a_package_is_read_in_the_request_then_the_picking_is_refused_while_writes_are_off()
    {
        var seed = await SeedAsync();
        var calls = new Calls();
        try
        {
            using var host = Host(Outcome.Found, calls, Remote(seed.OrderNumber));
            var (status, body) = await PostAsync(host, seed.OrderId);

            Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
            Assert.Equal("EXTERNAL_WRITES_DISABLED", body.GetProperty("code").GetString());
            Assert.Equal(1, calls.Gets);
            var footprint = await FootprintAsync(seed.ConnectionId);
            Assert.Equal((1, 1, 1), (footprint.Orders, footprint.Lines, footprint.Packages));
            AssertJobs(footprint, 0, seed);
            // The read keeps the order-read cursor (and the line re-match one) as every order read does.
            Assert.Equal(("ORDERS_HOT,ORDER_LINE_REMATCH", null), (footprint.Cursors, footprint.ConnectionError));
        }
        finally { await CleanupAsync(seed); }
    }

    [PostgreSqlFact]
    public async Task An_order_that_already_has_a_new_package_is_not_read_again()
    {
        var seed = await SeedAsync(withPackage: true);
        var calls = new Calls();
        try
        {
            using var host = Host(Outcome.Found, calls, Remote(seed.OrderNumber));
            var (status, body) = await PostAsync(host, seed.OrderId);

            Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
            Assert.Equal("PICKING_LINES_REQUIRED", body.GetProperty("code").GetString());
            Assert.Equal(0, calls.Gets);
            Assert.Equal(0, (await FootprintAsync(seed.ConnectionId)).Jobs);
        }
        finally { await CleanupAsync(seed); }
    }

    [PostgreSqlTheory]
    [InlineData(Outcome.Timeout, HttpStatusCode.ServiceUnavailable, "PAZARAMA_TIMEOUT")]
    [InlineData(Outcome.Refused, HttpStatusCode.UnprocessableEntity, "PAZARAMA_CREDENTIALS_REJECTED")]
    public async Task A_refused_or_timed_out_marketplace_read_answers_with_its_code_and_stores_nothing(Outcome outcome, HttpStatusCode expected, string code)
    {
        var seed = await SeedAsync();
        var calls = new Calls();
        try
        {
            using var host = Host(outcome, calls, null);
            var (status, body) = await PostAsync(host, seed.OrderId);

            Assert.Equal(expected, status);
            Assert.Equal(code, body.GetProperty("code").GetString());
            Assert.Equal(1, calls.Gets);
            var footprint = await FootprintAsync(seed.ConnectionId);
            Assert.Equal((1, 0, 0), (footprint.Orders, footprint.Lines, footprint.Packages));
            AssertJobs(footprint, 0, seed);
            // A refused or failed read is counted on the order-read cursor, and refused keys show on the connection, as for any order read.
            Assert.Equal(("ORDERS_HOT", outcome == Outcome.Refused ? code : null), (footprint.Cursors, footprint.ConnectionError));
        }
        finally { await CleanupAsync(seed); }
    }

    // The orders lock is taken by another job of the store (a scheduled read, a webhook): the targeted read is answered busy
    // (503) without a marketplace call, as it always was.
    [PostgreSqlFact]
    public async Task A_busy_orders_lock_answers_the_targeted_read_busy_and_asks_the_marketplace_nothing()
    {
        var seed = await SeedAsync();
        var calls = new Calls();
        try
        {
            await using var holder = NewContext();
            await using var held = await MarketplaceSyncExecutionLock.TryAcquireAsync(holder, seed.ConnectionId, MarketplaceJobTypes.ForPlatform("PAZARAMA", MarketplaceJobTypes.OrderSync), CancellationToken.None);
            Assert.NotNull(held);
            using var host = Host(Outcome.Found, calls, Remote(seed.OrderNumber));
            var (status, body) = await PostAsync(host, seed.OrderId);

            Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
            Assert.Equal("TARGETED_ORDER_SYNC_BUSY", body.GetProperty("code").GetString());
            Assert.Equal(0, calls.Gets);
            var footprint = await FootprintAsync(seed.ConnectionId);
            Assert.Equal((1, 0, 0), (footprint.Orders, footprint.Lines, footprint.Packages));
            AssertBusyJobs(footprint);
        }
        finally { await CleanupAsync(seed); }
    }

    [PostgreSqlFact]
    public async Task An_unknown_order_is_a_404_and_the_request_needs_its_idempotency_key_and_an_operations_role()
    {
        var calls = new Calls();
        using var host = Host(Outcome.Found, calls, null);
        var (client, csrf) = await SignInAsync(host, MembershipRole.Administrator);
        using (client)
        {
            using var missing = await client.SendAsync(InstantRequest(Guid.NewGuid(), csrf));
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            using var keyless = await client.SendAsync(InstantRequest(Guid.NewGuid(), csrf, key: false));
            Assert.Equal("IDEMPOTENCY_KEY_REQUIRED", (await ApiTestHost.ProblemAsync(keyless)).GetProperty("code").GetString());
        }
        var (readOnly, readOnlyCsrf) = await SignInAsync(host, MembershipRole.ReadOnly);
        using (readOnly)
        {
            using var refused = await readOnly.SendAsync(InstantRequest(Guid.NewGuid(), readOnlyCsrf));
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal("PERMISSION_DENIED", (await ApiTestHost.ProblemAsync(refused)).GetProperty("code").GetString());
        }
        Assert.Equal(0, calls.Gets);
    }

    // The read is safe to run twice (a worker taking it over after the server died, a scheduled read of the same order): the
    // second run adds no order, line, package, allocation, history row, notification, stock movement or reservation and no
    // "created" event; the only thing it touches is the order's and package's UpdatedAt/Version (a refresh event for the panel).
    [PostgreSqlFact]
    public async Task Reading_the_same_order_twice_leaves_the_same_rows_notices_stock_and_created_events()
    {
        var seed = await SeedAsync();
        Guid productId = Guid.Empty, variantId = Guid.Empty, itemId = Guid.Empty;
        try
        {
            // A catalogue variant with the line's SKU and stock on hand, so the read has stock to move.
            await using (var setup = NewContext())
            {
                var now = DateTimeOffset.UtcNow;
                var product = new Product { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, Title = "Anında işleme ürünü", Description = "Test", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
                var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, ProductId = product.Id, Sku = "SKU-INSTANT", SkuNormalized = "SKU-INSTANT", ModelCode = $"IO-{seed.OrderNumber}", OptionSignature = $"IO-{seed.OrderNumber}", CreatedAt = now, UpdatedAt = now };
                var item = new InventoryItem { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 5m, Available = 5m };
                setup.Products.Add(product);
                setup.ProductVariants.Add(variant);
                setup.InventoryItems.Add(item);
                await setup.SaveChangesAsync();
                (productId, variantId, itemId) = (product.Id, variant.Id, item.Id);
            }

            var remote = Remote(seed.OrderNumber);
            var jobType = MarketplaceJobTypes.ForPlatform("PAZARAMA", MarketplaceJobTypes.OrderSync);
            var payload = JsonSerializer.Serialize(new { connectionId = seed.ConnectionId, externalOrderId = seed.OrderNumber, full = false });
            async Task RunOnceAsync()
            {
                await using var db = NewContext();
                var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, new ScriptedOrderPort(Outcome.Found, new Calls(), remote), null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), TimeProvider.System);
                var result = await processor.ProcessAsync(fixture.TenantId, seed.ConnectionId, jobType, payload, "replay", CancellationToken.None);
                Assert.True(result.Succeeded, result.ErrorSummary);
            }

            await RunOnceAsync();
            var first = await FootprintAsync(seed.ConnectionId);
            var firstTenant = await TenantCountsAsync(itemId);
            await RunOnceAsync();
            var second = await FootprintAsync(seed.ConnectionId);
            var secondTenant = await TenantCountsAsync(itemId);

            Assert.Equal((1, 1, 1), (first.Orders, first.Lines, first.Packages));
            // The first read moved stock for the matched line (one unit); the second must not move it again.
            Assert.Equal((2, 4m), (firstTenant.Ledger, firstTenant.OnHand));
            Assert.Equal(first, second);
            Assert.Equal(firstTenant with { UpdatedEvents = 0 }, secondTenant with { UpdatedEvents = 0 });
            // Only the order and its package are refreshed (an "updated" event each at most); nothing else is announced again.
            Assert.InRange(secondTenant.UpdatedEvents - firstTenant.UpdatedEvents, 0, 2);
        }
        finally
        {
            await CleanupAsync(seed);
            await using var db = NewContext();
            await db.StockLedgerEntries.Where(x => x.InventoryItemId == itemId).ExecuteDeleteAsync();
            await db.StockReservations.Where(x => x.InventoryItemId == itemId).ExecuteDeleteAsync();
            await db.InventoryItems.Where(x => x.Id == itemId).ExecuteDeleteAsync();
            await db.ProductVariants.Where(x => x.Id == variantId).ExecuteDeleteAsync();
            await db.Products.Where(x => x.Id == productId).ExecuteDeleteAsync();
        }
    }

    // Notices and events of the whole tenant (this class runs one test at a time on its tenant); the stock rows are those of one
    // inventory item.
    internal sealed record TenantCounts(int Notices, int CreatedEvents, int UpdatedEvents, int Ledger, int Reservations, decimal OnHand);

    private async Task<TenantCounts> TenantCountsAsync(Guid itemId)
    {
        await using var db = NewContext();
        return new(await db.PanelNotifications.CountAsync(x => x.TenantId == fixture.TenantId),
            await db.IntegrationOutboxEvents.CountAsync(x => x.TenantId == fixture.TenantId && x.ResourceType != "jobs" && x.OperationType == "created"),
            await db.IntegrationOutboxEvents.CountAsync(x => x.TenantId == fixture.TenantId && x.ResourceType != "jobs" && x.OperationType == "updated"),
            await db.StockLedgerEntries.CountAsync(x => x.InventoryItemId == itemId),
            await db.StockReservations.CountAsync(x => x.InventoryItemId == itemId),
            await db.InventoryItems.Where(x => x.Id == itemId).Select(x => x.OnHand).SingleAsync());
    }

    // What the read leaves in the queue. F0: nothing (the API ran the processor without a job row). F2 replaces these.
    private static void AssertJobs(Footprint footprint, int tries, Seed seed) => Assert.Equal((0, 0), (footprint.Jobs, footprint.Attempts));

    private static void AssertBusyJobs(Footprint footprint) => Assert.Equal((0, 0), (footprint.Jobs, footprint.Attempts));

    private sealed class ScriptedOrderPort(Outcome outcome, Calls calls, RemoteOrder? order) : IOrderPort
    {
        public Task<AdapterResult<AdapterPageResult<RemoteOrder>>> PollAsync(AdapterContext context, OrderPollWindow window, AdapterPageRequest page, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<AdapterResult<RemoteOrder>> GetAsync(AdapterContext context, string externalOrderId, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls.Gets);
            return Task.FromResult(outcome switch
            {
                Outcome.Timeout => AdapterResult<RemoteOrder>.Failure(new(AdapterErrorClass.TransientNetwork, "PAZARAMA_TIMEOUT", "Pazaryeri zamanında yanıt vermedi.", null, null, null)),
                Outcome.Refused => AdapterResult<RemoteOrder>.Failure(new(AdapterErrorClass.Authentication, "PAZARAMA_CREDENTIALS_REJECTED", "API anahtarı hatalı.", 401, null, null)),
                _ => AdapterResult<RemoteOrder>.Success(order!, null)
            });
        }

        public Task<AdapterResult<PackageActionResult>> ExecutePackageActionAsync(AdapterContext context, PackageActionCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<IReadOnlyList<RemoteCargoCompany>>> GetChangeableCargoCompaniesAsync(AdapterContext context, string externalPackageId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<IReadOnlyList<RemotePackageableLine>>> GetPackageableLineItemsAsync(AdapterContext context, string externalLineItemId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<CreateOrderPackageResult>> CreateOrderPackageAsync(AdapterContext context, CreateOrderPackageCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<bool>> CreateCommonLabelAsync(AdapterContext context, CommonLabelRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<CommonLabelDocument>> GetCommonLabelAsync(AdapterContext context, string cargoTrackingNumber, CancellationToken cancellationToken, string format = "ZPL") => throw new NotSupportedException();
        public Task<AdapterResult<StageTestOrderResult>> CreateStageTestOrderAsync(AdapterContext context, string barcode, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
