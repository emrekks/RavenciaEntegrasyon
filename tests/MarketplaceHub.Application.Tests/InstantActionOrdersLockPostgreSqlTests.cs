using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Audit 2026-10-19 S6: the API's instant actions project an accepted marketplace write under the
// same per-connection "orders" lock the order jobs take, and never hold it around the remote call.
[Collection("postgres-integration")]
public sealed class InstantActionOrdersLockPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task InstantPicking_ProjectsOnlyAfterTheOrderJobReleasesTheOrdersLock()
    {
        var seed = await SeedAsync("instant-lock-released");
        try
        {
            await using var holder = fixture.CreateContext();
            var key = MarketplaceSyncExecutionLock.LockKey(seed.ConnectionId, MarketplaceSyncExecutionLock.OrdersGroup);
            await holder.Database.OpenConnectionAsync();
            await AdvisoryAsync(holder, "pg_advisory_lock", key);
            var port = new TimedActionPort();

            await using var db = fixture.CreateContext();
            // 28 Nov 2026 (no timing assertion outside the Load lane): the order of events is asserted, not the time it took.
            // The clock stands still, so the projection's lock wait cannot run out however slow the machine is.
            var clock = new StandingClock(DateTimeOffset.UtcNow, () => port.Called.Task.IsCompleted);
            var service = NewService(db, port, clock);
            var call = service.ProcessShipmentInstantAsync(seed.TenantId, seed.PackageId, 1, "instant-lock:released", "instant-lock", CancellationToken.None);
            // The marketplace call is made while the order job still holds the lock (it is not blocked by it)...
            await port.Called.Task.WaitAsync(TimeSpan.FromSeconds(30));
            // ...and the projection then found the lock taken and is polling for it (review of 28 Nov 2026: a signal, not a
            // race against a projection that has not run yet). On a clock that stands still that wait cannot end before the
            // release, so the package is not projected while the order job writes it.
            await clock.Polling.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await holder.ShipmentPackages.Where(x => x.Id == seed.PackageId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.CargoTrackingNumber, "from-order-job").SetProperty(x => x.Version, x => x.Version + 1));
            Assert.False(call.IsCompleted);
            Assert.Equal(ShipmentPackageStatus.New, (await holder.ShipmentPackages.AsNoTracking().SingleAsync(x => x.Id == seed.PackageId)).Status);
            await AdvisoryAsync(holder, "pg_advisory_unlock", key);
            var result = await call.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Null(result.Error);
            await using var verify = fixture.CreateContext();
            var package = await verify.ShipmentPackages.AsNoTracking().SingleAsync(x => x.Id == seed.PackageId);
            // Neither write is lost: the order job's field and the projected status are both kept.
            Assert.Equal(ShipmentPackageStatus.Processing, package.Status);
            Assert.Equal("from-order-job", package.CargoTrackingNumber);
            Assert.Equal(3, package.Version);
            Assert.True(await verify.ExternalEffectRecords.AnyAsync(x => x.TenantId == seed.TenantId && x.CompletedAt != null && x.Outcome == "APPLIED"));
            Assert.Equal("PROCESSING", (await verify.Orders.AsNoTracking().SingleAsync(x => x.Id == seed.OrderId)).DerivedStatus);
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    [PostgreSqlFact]
    public async Task InstantPicking_ProjectsWithoutTheLockWhenTheOrderJobKeepsItPastTheWait()
    {
        var seed = await SeedAsync("instant-lock-busy");
        await using var holder = fixture.CreateContext();
        var key = MarketplaceSyncExecutionLock.LockKey(seed.ConnectionId, MarketplaceSyncExecutionLock.OrdersGroup);
        try
        {
            await holder.Database.OpenConnectionAsync();
            await AdvisoryAsync(holder, "pg_advisory_lock", key);

            await using var db = fixture.CreateContext();
            // 28 Nov 2026 (no timing assertion outside the Load lane): every timer of this clock moves it by its due time and
            // fires at once, so the lock wait is counted on the clock instead of measured.
            var clock = new SteppingClock(DateTimeOffset.UtcNow);
            var service = NewService(db, new TimedActionPort(), clock);
            var result = await service.ProcessShipmentInstantAsync(seed.TenantId, seed.PackageId, 1, "instant-lock:busy", "instant-lock", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));

            Assert.Null(result.Error);
            // It waited the whole lock wait for the order job, then projected without the lock.
            Assert.True(clock.Advanced >= ShipmentService.InstantProjectionLockWait, clock.Advanced.ToString());
            await using var verify = fixture.CreateContext();
            Assert.Equal(ShipmentPackageStatus.Processing, (await verify.ShipmentPackages.AsNoTracking().SingleAsync(x => x.Id == seed.PackageId)).Status);
            Assert.True(await verify.ExternalEffectRecords.AnyAsync(x => x.TenantId == seed.TenantId && x.CompletedAt != null));
        }
        finally
        {
            if (holder.Database.GetDbConnection().State == System.Data.ConnectionState.Open)
                await AdvisoryAsync(holder, "pg_advisory_unlock", key);
            await CleanupAsync(seed.TenantId);
        }
    }

    [PostgreSqlFact]
    public async Task InstantPicking_QueuesATargetedOrderReadWhenTheProjectionConflictsTwice()
    {
        var seed = await SeedAsync("instant-lock-conflict");
        try
        {
            var connectionString = Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")!;
            await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql(connectionString)
                .AddInterceptors(new ConcurrentPackageWriter(fixture, seed.PackageId))
                .Options);
            var service = NewService(db, new TimedActionPort());

            var result = await service.ProcessShipmentInstantAsync(seed.TenantId, seed.PackageId, 1, "instant-lock:conflict", "instant-lock", CancellationToken.None);

            Assert.Null(result.Error);
            await using var verify = fixture.CreateContext();
            Assert.True(await verify.ExternalEffectRecords.AnyAsync(x => x.TenantId == seed.TenantId && x.CompletedAt != null && x.Outcome == "APPLIED"));
            var orderSync = MarketplaceJobTypes.ForPlatform("TRENDYOL", MarketplaceJobTypes.OrderSync);
            var job = await verify.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.JobType == orderSync);
            Assert.Contains("instant-lock-order", job.PayloadJson);
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    private static MarketplaceSalesService NewService(AppDbContext db, IOrderPort port, TimeProvider? clock = null) =>
        new(db, null!, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build(), null!, port, null!, null!, clock ?? TimeProvider.System);

    // A clock that stands still; its timers fire after a few real milliseconds, so a wait polls without ever running out.
    // Polling: set when a timer is made once armed() holds, i.e. when a polling wait after that point (the projection's lock
    // wait after the marketplace call) found the lock taken.
    private sealed class StandingClock(DateTimeOffset now, Func<bool>? armed = null) : TimeProvider
    {
        public TaskCompletionSource Polling { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override DateTimeOffset GetUtcNow() => now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (armed?.Invoke() != false) Polling.TrySetResult();
            return TimeProvider.System.CreateTimer(callback, state, dueTime > TimeSpan.FromMilliseconds(20) ? TimeSpan.FromMilliseconds(20) : dueTime, Timeout.InfiniteTimeSpan);
        }
    }

    // A clock that moves by each timer's due time and fires it at once: a wait runs out without waiting.
    private sealed class SteppingClock(DateTimeOffset start) : TimeProvider
    {
        private long advancedTicks;

        public TimeSpan Advanced => TimeSpan.FromTicks(Interlocked.Read(ref advancedTicks));

        public override DateTimeOffset GetUtcNow() => start + Advanced;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime > TimeSpan.Zero) Interlocked.Add(ref advancedTicks, dueTime.Ticks);
            ThreadPool.QueueUserWorkItem(_ => callback(state));
            return new FiredTimer();
        }

        private sealed class FiredTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => false;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private static async Task AdvisoryAsync(AppDbContext db, string function, long key)
    {
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {function}(@key)";
        command.Parameters.AddWithValue("key", key);
        await command.ExecuteScalarAsync();
    }

    private sealed record Seed(Guid TenantId, Guid ConnectionId, Guid OrderId, Guid PackageId);

    private async Task<Seed> SeedAsync(string code)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}", DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "STAGE", DisplayName = "Anlık işlem kilidi", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{\"ExternalWritesEnabled\":true}" };
        var order = new Order
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            ExternalOrderId = "instant-lock-order",
            OrderNumber = "instant-lock-order",
            Currency = "TRY",
            GrossAmount = 100m,
            NetAmount = 100m,
            OrderedAt = now.AddHours(-2),
            LastRemoteModifiedAt = now.AddHours(-2),
            CustomerSnapshotJson = "{}",
            ShipmentAddressSnapshotJson = "{}",
            InvoiceAddressSnapshotJson = "{}",
            DerivedStatus = "NEW",
            CreatedAt = now,
            UpdatedAt = now,
            Version = 1
        }.Derived();
        var package = new ShipmentPackage
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            OrderId = order.Id,
            ExternalPackageId = "instant-lock-package",
            GrossAmount = 100m,
            NetAmount = 100m,
            Status = ShipmentPackageStatus.New,
            RawStatus = "Created",
            StatusOccurredAt = now.AddHours(-2),
            MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Unknown,
            CreatedAt = now,
            UpdatedAt = now,
            Version = 1
        };
        var line = new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = order.Id, ExternalLineId = "4242", Sku = "LOCK-1", TitleSnapshot = "Kilit testi", OrderedQuantity = 1, UnitPrice = 100m, VatRate = 20m, RawStatus = "Created" };
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = MarketplaceExternalWritePolicies.Shipment, IntervalSeconds = 0, Enabled = true, Version = 1 });
        db.Orders.Add(order);
        db.OrderLines.Add(line);
        db.ShipmentPackages.Add(package);
        db.PackageLineAllocations.Add(new PackageLineAllocation { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PackageId = package.Id, OrderLineId = line.Id, AllocatedQuantity = 1, SourceEventId = "seed" });
        await db.SaveChangesAsync();
        return new(tenant.Id, connection.Id, order.Id, package.Id);
    }

    // Every row and job these tests create is removed: the lease tests in the same database take any pending job.
    private async Task CleanupAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.JobAttempts.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ExternalEffectRecords.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ConnectionSyncPolicies.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OperationalIssues.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OrderStatusHistory.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PackageLineAllocations.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OrderLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ShipmentPackages.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Orders.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(row => row.Id == tenantId).ExecuteDeleteAsync();
    }

    private sealed class TimedActionPort : IOrderPort
    {
        public TaskCompletionSource Called { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<AdapterResult<PackageActionResult>> ExecutePackageActionAsync(AdapterContext context, PackageActionCommand command, CancellationToken cancellationToken)
        {
            Called.TrySetResult();
            return Task.FromResult(AdapterResult<PackageActionResult>.Success(new(command.ExternalPackageId, "Processing", null)));
        }
        public Task<AdapterResult<AdapterPageResult<RemoteOrder>>> PollAsync(AdapterContext context, OrderPollWindow window, AdapterPageRequest page, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOrder>> GetAsync(AdapterContext context, string externalOrderId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<IReadOnlyList<RemoteCargoCompany>>> GetChangeableCargoCompaniesAsync(AdapterContext context, string externalPackageId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<IReadOnlyList<RemotePackageableLine>>> GetPackageableLineItemsAsync(AdapterContext context, string externalLineItemId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<CreateOrderPackageResult>> CreateOrderPackageAsync(AdapterContext context, CreateOrderPackageCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<bool>> CreateCommonLabelAsync(AdapterContext context, CommonLabelRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<CommonLabelDocument>> GetCommonLabelAsync(AdapterContext context, string cargoTrackingNumber, CancellationToken cancellationToken, string format = "ZPL") => throw new NotSupportedException();
        public Task<AdapterResult<StageTestOrderResult>> CreateStageTestOrderAsync(AdapterContext context, string barcode, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    // Stands in for a writer the lock does not cover: every save that projects the package finds
    // the package changed underneath it.
    private sealed class ConcurrentPackageWriter(PostgreSqlTenantIsolationFixture fixture, Guid packageId) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context?.ChangeTracker.Entries<ShipmentPackage>().Any(entry => entry.State == EntityState.Modified && entry.Entity.Id == packageId) == true)
            {
                await using var other = fixture.CreateContext();
                await other.ShipmentPackages.Where(x => x.Id == packageId)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Version, x => x.Version + 1), cancellationToken);
            }
            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }
}
