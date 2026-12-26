using System.Text;
using System.Text.Json;
using MarketplaceHub.Api.Catalog;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Application.Tests;

// The rows and the pipeline step the tests of "a key belongs to what it was issued for" share (B01, B02, B23, B25, B28 of the
// review of 22 Dec 2026): product cards and returns on the real schema, and a request through the real IdempotencyMiddleware.
internal static class IdempotencyTargetKit
{
    public static readonly Guid UserId = Guid.Parse("0e7d0000-0000-7000-8000-0000000000cc");
    private static readonly TokenHasher Hasher = new([.. Enumerable.Repeat((byte)5, 32)]);

    public static AppDbContext Db(params IInterceptor[] interceptors) =>
        TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(PostgreSqlTenantIsolationFixture.ConnectionString()).AddInterceptors(interceptors).Options);

    public static Tenant Tenant(string code)
    {
        var now = DateTimeOffset.UtcNow;
        return new() { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}", DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
    }

    public static PlatformConnection Connection(Guid tenantId, string platform, string status = "ACTIVE") => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = platform,
        Environment = "PRODUCTION",
        DisplayName = "anahtar",
        ExternalStoreId = $"s-{Guid.NewGuid():N}",
        Status = status,
        ApiVersion = "V1",
        SettingsJson = "{\"ExternalWritesEnabled\":true}",
        Version = 1
    };

    public static (Product Product, ProductVariant Variant, InventoryItem Item) Card(Guid tenantId, decimal onHand)
    {
        var now = DateTimeOffset.UtcNow;
        var sku = $"IK-{Guid.NewGuid():N}"[..14].ToUpperInvariant();
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenantId, Title = $"Anahtar {sku}", Description = "Anahtar", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now, Version = 1 };
        var variant = new ProductVariant
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ProductId = product.Id,
            SortOrder = 0,
            Sku = sku,
            SkuNormalized = sku,
            OptionSignature = "Beden=1",
            CreatedAt = now,
            UpdatedAt = now,
            Version = 1
        };
        return (product, variant, new InventoryItem { Id = Guid.CreateVersion7(), TenantId = tenantId, VariantId = variant.Id, LocationCode = "MAIN", OnHand = onHand, Available = onHand });
    }

    public sealed record ReturnRows(Guid ClaimId, Guid LineId, Guid ItemId, Guid VariantId);

    // One approved return of `quantity` pieces, of its own product (stock 0) and order.
    public static ReturnRows AddReturn(AppDbContext db, Guid tenantId, Guid connectionId, string code, decimal quantity)
    {
        var now = DateTimeOffset.UtcNow;
        var (product, variant, item) = Card(tenantId, 0m);
        var number = $"{code}-{Guid.NewGuid():N}"[..20];
        var order = new Order
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = connectionId,
            ExternalOrderId = number,
            OrderNumber = number,
            Currency = "TRY",
            GrossAmount = 100m,
            NetAmount = 100m,
            OrderedAt = now.AddDays(-5),
            LastRemoteModifiedAt = now.AddDays(-5),
            CustomerSnapshotJson = "{}",
            ShipmentAddressSnapshotJson = "{}",
            InvoiceAddressSnapshotJson = "{}",
            DerivedStatus = "DELIVERED",
            CreatedAt = now,
            UpdatedAt = now,
            Version = 1
        }.Derived();
        var line = new OrderLine
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            OrderId = order.Id,
            VariantId = variant.Id,
            ExternalLineId = "OL-1",
            Sku = variant.Sku,
            TitleSnapshot = "Elbise",
            OrderedQuantity = quantity,
            UnitPrice = 50m,
            VatRate = 20m,
            RawStatus = "Delivered"
        };
        var claim = new ReturnClaim
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = connectionId,
            OrderId = order.Id,
            ExternalClaimId = number,
            Status = ReturnClaimStatus.Approved,
            RawStatus = "Accepted",
            LastRemoteModifiedAt = now,
            CreatedAt = now,
            UpdatedAt = now,
            Version = 1
        };
        var claimLine = new ReturnLine { Id = Guid.CreateVersion7(), TenantId = tenantId, ClaimId = claim.Id, OrderLineId = line.Id, ExternalLineId = "CI-1", Quantity = quantity, RawStatus = "Accepted" };
        db.AddRange(product, variant, item, order, line, claim, claimLine);
        return new(claim.Id, claimLine.Id, item.Id, variant.Id);
    }

    public sealed record Answer(int Status, string? Code, string Body, string? Thrown);

    // A POST through the middleware over the given context, as the API pipeline runs it (one scoped context per request).
    public static async Task<Answer> SendAsync(AppDbContext db, Guid tenantId, string path, string key, RequestDelegate next, string body = "{}", Stream? response = null, CancellationToken aborted = default, ILogger<IdempotencyMiddleware>? logger = null,
        IHostApplicationLifetime? lifetime = null, TimeProvider? time = null)
    {
        var accessor = new Accessor(new TenantContext(UserId, tenantId, "ADMIN"));
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IHostApplicationLifetime>(new Lifetime()).AddSingleton(TimeProvider.System).AddSingleton<ITenantContextAccessor>(accessor)
            .BuildServiceProvider();
        var http = new DefaultHttpContext { TraceIdentifier = "anahtar", RequestServices = services, RequestAborted = aborted };
        http.Request.Method = "POST";
        http.Request.Path = path;
        http.Request.ContentType = "application/json";
        http.Request.Headers["Idempotency-Key"] = key;
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        http.Response.Body = response ?? new MemoryStream();
        string? thrown = null;
        try { await new IdempotencyMiddleware(next, logger, lifetime).InvokeAsync(http, db, accessor, time ?? TimeProvider.System, Hasher, IdempotencyAnswerMask.None); }
        catch (Exception exception) { thrown = exception.GetType().Name; }
        var text = http.Response.Body is MemoryStream memory ? Encoding.UTF8.GetString(memory.ToArray()) : "";
        string? code = null;
        if (http.Response.StatusCode >= 400 && text.StartsWith('{')) code = JsonDocument.Parse(text).RootElement.TryGetProperty("code", out var value) ? value.GetString() : null;
        return new(http.Response.StatusCode, code, text, thrown);
    }

    public static async Task<(string State, int? Status, bool HasBody)> RecordAsync(Guid tenantId, string path)
    {
        await using var db = Db();
        var record = await db.ApiIdempotencyRecords.AsNoTracking().Where(x => x.TenantId == tenantId && x.RouteTemplate == path.ToLowerInvariant()).OrderByDescending(x => x.CreatedAt).FirstAsync();
        return (record.State, record.ResponseStatus, !string.IsNullOrEmpty(record.ResponseBody));
    }

    private sealed class Accessor(TenantContext current) : ITenantContextAccessor { public TenantContext? Current { get; } = current; }

    public sealed class Lifetime(CancellationToken stopping = default) : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => stopping;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    // Two flows meet right before their first matching save; later saves pass.
    public sealed class SaveBarrier(Func<DbContext, bool> when) : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int arrived;

        public bool Met => all.Task.IsCompleted;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!when(eventData.Context!)) return result;
            if (Interlocked.Increment(ref arrived) == 2) all.TrySetResult();
            await Task.WhenAny(all.Task, Task.Delay(TimeSpan.FromSeconds(10), cancellationToken));
            return result;
        }
    }
}
