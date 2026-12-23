using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Json;
using MarketplaceHub.Api.Realtime;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The live channel between two tenants: a browser joins its tenant's group when it connects (OperationsHub) and the outbox dispatcher
// sends each tenant's changes to that group only (OperationsRealtimeBroadcaster). The hub's groups are kept in memory here.
public sealed partial class PostgreSqlTenantIsolationTests
{
    [PostgreSqlFact]
    public async Task OperationsRealtime_SendsEachTenantsChangesOnlyToItsOwnConnections()
    {
        var tenant = NewTenant("realtime-group-a");
        var otherTenant = NewTenant("realtime-group-b");
        var createdAt = await FirstInTheOutboxAsync();
        var own = NewOutboxEvent(tenant.Id, createdAt, publishedAt: null);
        var foreign = NewOutboxEvent(otherTenant.Id, createdAt, publishedAt: null);
        var hub = new InMemoryOperationsHub();
        // Two tabs of the first tenant, one of the second, and a connection without a tenant, which joins nothing.
        Assert.False((await hub.ConnectAsync("own-1", tenant.Id)).Aborted);
        Assert.False((await hub.ConnectAsync("own-2", tenant.Id)).Aborted);
        Assert.False((await hub.ConnectAsync("foreign", otherTenant.Id)).Aborted);
        Assert.True((await hub.ConnectAsync("nobody", null)).Aborted);

        try
        {
            await using (var db = fixture.CreateContext())
            {
                db.Tenants.AddRange(tenant, otherTenant);
                db.IntegrationOutboxEvents.AddRange(own, foreign);
                await db.SaveChangesAsync();
            }

            await using (var services = CreateOutboxDispatcherServices())
            {
                using var dispatcher = CreateOutboxDispatcher(services, hub);
                await dispatcher.StartAsync(CancellationToken.None);
                var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
                int waiting;
                do
                {
                    await Task.Delay(20);
                    await using var db = fixture.CreateContext();
                    waiting = await db.IntegrationOutboxEvents.CountAsync(x => (x.Id == own.Id || x.Id == foreign.Id) && x.PublishedAt == null);
                } while (waiting > 0 && DateTimeOffset.UtcNow < deadline);
                await dispatcher.StopAsync(CancellationToken.None);
                Assert.Equal(0, waiting);
            }

            Assert.Equal([own.Id], hub.EventsOf("own-1"));
            Assert.Equal([own.Id], hub.EventsOf("own-2"));
            Assert.Equal([foreign.Id], hub.EventsOf("foreign"));
            Assert.Empty(hub.EventsOf("nobody"));
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
            await DeleteInvoiceTestTenantAsync(otherTenant.Id);
        }
    }

    // The hub context the dispatcher sends through and the groups OperationsHub joins: a message reaches the connections its address names.
    private sealed class InMemoryOperationsHub : IHubContext<OperationsHub>, IGroupManager
    {
        private readonly ConcurrentDictionary<string, ConcurrentQueue<Guid>> events = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<(string Group, string Connection), bool> members = new();

        public InMemoryOperationsHub() => Clients = new Addresses(this);

        public IHubClients Clients { get; }
        public IGroupManager Groups => this;

        public Guid[] EventsOf(string connection) => [.. events[connection]];

        public async Task<Caller> ConnectAsync(string connection, Guid? tenantId)
        {
            events[connection] = new();
            var caller = new Caller(connection, tenantId);
            using var hub = new OperationsHub(new OperationsHubConnections()) { Context = caller, Groups = this };
            await hub.OnConnectedAsync();
            return caller;
        }

        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        {
            members[(groupName, connectionId)] = true;
            return Task.CompletedTask;
        }

        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        {
            members.TryRemove((groupName, connectionId), out _);
            return Task.CompletedTask;
        }

        private sealed class Addresses(InMemoryOperationsHub hub) : IHubClients
        {
            private Address To(Func<string, bool> reaches) => new(hub, reaches);
            private bool InGroup(string group, string connection) => hub.members.ContainsKey((group, connection));

            public IClientProxy All => To(_ => true);
            public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => To(x => !excludedConnectionIds.Contains(x));
            public IClientProxy Client(string connectionId) => To(x => x == connectionId);
            public IClientProxy Clients(IReadOnlyList<string> connectionIds) => To(connectionIds.Contains);
            public IClientProxy Group(string groupName) => To(x => InGroup(groupName, x));
            public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => To(x => InGroup(groupName, x) && !excludedConnectionIds.Contains(x));
            public IClientProxy Groups(IReadOnlyList<string> groupNames) => To(x => groupNames.Any(group => InGroup(group, x)));
            public IClientProxy User(string userId) => throw new NotSupportedException();
            public IClientProxy Users(IReadOnlyList<string> userIds) => throw new NotSupportedException();
        }

        private sealed class Address(InMemoryOperationsHub hub, Func<string, bool> reaches) : IClientProxy
        {
            public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken)
            {
                Assert.Equal("operationsChanged", method);
                var ids = JsonSerializer.SerializeToElement(Assert.Single(args)).GetProperty("events").EnumerateArray().Select(x => x.GetProperty("eventId").GetGuid()).ToArray();
                foreach (var (connection, received) in hub.events)
                    if (reaches(connection)) foreach (var id in ids) received.Enqueue(id);
                return Task.CompletedTask;
            }
        }

        // A signed-in browser's connection: the claims SessionAuthMiddleware gives the request (none for no tenant).
        public sealed class Caller(string id, Guid? tenantId) : HubCallerContext
        {
            public bool Aborted { get; private set; }
            public override string ConnectionId => id;
            public override string? UserIdentifier => null;
            public override ClaimsPrincipal? User { get; } = new(new ClaimsIdentity(tenantId is { } tenant
                ? [new Claim("tenant_id", tenant.ToString()), new Claim("session_id", Guid.NewGuid().ToString())]
                : [new Claim("session_id", Guid.NewGuid().ToString())], "test"));
            public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
            public override IFeatureCollection Features { get; } = new FeatureCollection();
            public override CancellationToken ConnectionAborted => CancellationToken.None;
            public override void Abort() => Aborted = true;
        }
    }
}
