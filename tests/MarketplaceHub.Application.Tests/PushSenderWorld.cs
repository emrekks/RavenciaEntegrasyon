using System.Collections.Concurrent;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Push;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MarketplaceHub.Application.Tests;

// One story of the push sender: tenants, members, phones and notices in the database, a clock, and an APNs without a network. Its data
// protection is its own, so the keys other stories left in the database are unreadable here and their tenants are passed over.
internal sealed class PushSenderWorld : IDisposable
{
    private static readonly EphemeralKeyPem Key = new();
    private readonly PostgreSqlTenantIsolationFixture fixture;
    private readonly PushApnsStore store;
    private readonly List<ApnsClients> workers = [];

    public PushSenderWorld(PostgreSqlTenantIsolationFixture fixture)
    {
        this.fixture = fixture;
        var now = DateTimeOffset.UtcNow;
        Clock = new(now.AddTicks(-(now.Ticks % TimeSpan.TicksPerSecond)));
        store = new(new EphemeralDataProtectionProvider(), Clock);
        Worker = NewWorker();
    }

    public PushClock Clock { get; }
    public FakeApns Apns { get; } = new();
    public ListLogger Log { get; } = new();
    public ApnsClients Worker { get; }

    // What one worker process keeps between its passes.
    public ApnsClients NewWorker()
    {
        var worker = new ApnsClients(Options.Create(new ApnsOptions()), Clock, () => Apns);
        workers.Add(worker);
        return worker;
    }

    public AppDbContext Db() => fixture.CreateContext(Clock);

    public async Task<PushPassResult> PassAsync(ApnsClients? worker = null)
    {
        await using var db = Db();
        return await new PushSender(db, store, worker ?? Worker, Clock, Log).RunPassAsync(CancellationToken.None);
    }

    public async Task<Guid> TenantAsync(bool withKey = true)
    {
        await using var db = Db();
        var tenant = PushTestData.NewTenant();
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync();
        if (withKey) await SaveKeyAsync(tenant.Id);
        return tenant.Id;
    }

    public async Task SaveKeyAsync(Guid tenantId, string keyId = "ABC123DEFG")
    {
        await using var db = Db();
        if (await store.SaveAsync(db, tenantId, Guid.NewGuid(), "push-test", new(keyId, "DEF123GHIJ", Key.Pem), CancellationToken.None) is { } error) throw new InvalidOperationException(error);
    }

    public async Task RemoveKeyAsync(Guid tenantId)
    {
        await using var db = Db();
        await store.RemoveAsync(db, tenantId, Guid.NewGuid(), "push-test", CancellationToken.None);
    }

    public async Task<Guid> MemberAsync(Guid tenantId, MembershipRole role = MembershipRole.Owner, Guid? userId = null)
    {
        await using var db = Db();
        if (userId is null)
        {
            var user = PushTestData.NewUser();
            db.Users.Add(user);
            await db.SaveChangesAsync();
            userId = user.Id;
        }
        db.TenantMemberships.Add(new TenantMembership { Id = Guid.CreateVersion7(), TenantId = tenantId, UserId = userId.Value, Role = role, CreatedAt = Clock.Now, UpdatedAt = Clock.Now, Version = 1 });
        await db.SaveChangesAsync();
        return userId.Value;
    }

    // Registered an hour ago unless the story says otherwise.
    public async Task<PushDevice> DeviceAsync(Guid tenantId, Guid userId, DateTimeOffset? at = null, string environment = PushEnvironments.Production)
    {
        await using var db = Db();
        var created = at ?? Clock.Now.AddHours(-1);
        var device = new PushDevice { Id = Guid.CreateVersion7(), TenantId = tenantId, UserId = userId, DeviceToken = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)), Environment = environment, CreatedAt = created, LastSeenAt = created };
        db.PushDevices.Add(device);
        await db.SaveChangesAsync();
        return device;
    }

    public async Task<(Guid Tenant, Guid User, PushDevice Device)> OwnerWithPhoneAsync()
    {
        var tenant = await TenantAsync();
        var user = await MemberAsync(tenant);
        return (tenant, user, await DeviceAsync(tenant, user));
    }

    public async Task SwitchAsync(Guid tenantId, Guid userId, string kind, bool enabled)
    {
        await using var db = Db();
        await db.PushKindPreferences.Where(x => x.TenantId == tenantId && x.UserId == userId && x.Kind == kind).ExecuteDeleteAsync();
        db.PushKindPreferences.Add(new PushKindPreference { TenantId = tenantId, UserId = userId, Kind = kind, Enabled = enabled, UpdatedAt = Clock.Now });
        await db.SaveChangesAsync();
    }

    // A store's new-order notice as an order read writes it, raised now.
    public ServerNotices.Notice OrderNotice(Guid tenantId, string? store = "Ravencia", string? key = null, DateTimeOffset? at = null) =>
        new(tenantId, key ?? NewOrderNoticePolicy.ClientKey(Guid.NewGuid(), Guid.NewGuid()), PanelNotificationSeverities.Info, "ORDER", NewOrderNoticePolicy.Title, "Sipariş 99887 geldi.",
            NewOrderNoticePolicy.Href("99887"), NewOrderNoticePolicy.SingleActionLabel, "TRENDYOL", store, 1, """{"subject":{"kind":"order","id":"1","label":"99887","href":"/orders"}}""", at ?? Clock.Now);

    public async Task<Guid> WriteAsync(ServerNotices.Notice notice, ServerNotices.Repeat repeat = ServerNotices.Repeat.Refresh)
    {
        await using var db = Db();
        await ServerNotices.WriteAsync(db, notice, repeat, CancellationToken.None);
        return await db.PanelNotifications.Where(x => x.TenantId == notice.TenantId && x.ClientKey == notice.Key).Select(x => x.Id).SingleAsync();
    }

    public async Task<IReadOnlyList<PushDelivery>> DeliveriesAsync(Guid tenantId)
    {
        await using var db = Db();
        return await db.PushDeliveries.AsNoTracking().Where(x => x.TenantId == tenantId).OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToListAsync();
    }

    public async Task<bool> DeviceExistsAsync(Guid id)
    {
        await using var db = Db();
        return await db.PushDevices.AnyAsync(x => x.Id == id);
    }

    public void Dispose()
    {
        foreach (var worker in workers) worker.Dispose();
        Apns.Dispose();
    }

    private sealed class EphemeralKeyPem
    {
        public EphemeralKeyPem()
        {
            using var key = new ApnsTestKey();
            Pem = key.Pem;
        }

        public string Pem { get; }
    }

    internal sealed class ListLogger : ILogger<PushSender>
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message)> lines = new();
        public IReadOnlyList<(LogLevel Level, string Message)> Lines => [.. lines];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => lines.Enqueue((logLevel, $"{formatter(state, exception)} {exception}"));
    }
}
