using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Shopify;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Shopify's order webhook obeys the external write switches as Trendyol's does (review of 22 Dec 2026, B26): with the server's
// or the connection's switch off, neither the hourly upkeep nor a panel action creates or removes a subscription. The real
// ShopifyHttpClient runs here against a store kept in memory that lists, creates and deletes subscriptions; nothing leaves the
// test.
[Collection("postgres-integration")]
public sealed class ShopifyWebhookWriteGatePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    public static TheoryData<bool, bool> Switches => new() { { false, false }, { false, true }, { true, false }, { true, true } };

    // One topic dropped by Shopify, the others still listed.
    [PostgreSqlTheory]
    [MemberData(nameof(Switches))]
    public async Task HourlyUpkeep_MakesASingleMissingTopicOnlyWithBothSwitchesOn(bool server, bool store) =>
        await UpkeepAsync(server, store, shop => shop.Subscriptions.RemoveAll(x => x.Topic == "ORDERS_CANCELLED"), missing: 1, state: "PASSIVE");

    // Every subscription dropped (eight failed deliveries in a row).
    [PostgreSqlTheory]
    [MemberData(nameof(Switches))]
    public async Task HourlyUpkeep_OpensARemovedRegistrationOnlyWithBothSwitchesOn(bool server, bool store) =>
        await UpkeepAsync(server, store, shop => shop.Subscriptions.Clear(), missing: ShopifyHttpClient.WebhookTopics.Length, state: "MISSING");

    private async Task UpkeepAsync(bool server, bool store, Action<Shop> drop, int missing, string state)
    {
        var world = await OpenedAsync();
        try
        {
            drop(world.Shop);
            await world.SwitchAsync(server, store);
            var created = world.Shop.Created;
            await world.RunAsync(service => service.ReactivatePassiveAsync(CancellationToken.None));

            if (!(server && store))
            {
                Assert.Equal((created, 0), (world.Shop.Created, world.Shop.Deleted));
                // The panel's row stays open as it was, the reason is on the connection, and the card tells the same.
                Assert.Equal("ACTIVE", Assert.Single(await world.RowsAsync()).Status);
                var issue = await world.WritesOffNoteAsync();
                Assert.Equal((IssueStatus.Open, "EXTERNAL_WRITES_DISABLED"), (issue!.Status, issue.Code));
                Assert.Contains("dış yazma kapalı olduğu için panel yeniden açmıyor", issue.Summary);
                var view = await world.RunAsync(service => service.StatusAsync(world.TenantId, world.ConnectionId, "status", CancellationToken.None));
                Assert.Equal(state, view.Value!.State);
                Assert.Contains("dış yazma kapalı olduğu için panel yeniden açmıyor", view.Value.Message);
                Assert.DoesNotContain("Trendyol", view.Value.Message);

                await world.SwitchAsync(true, true);
                await world.RunAsync(service => service.ReactivatePassiveAsync(CancellationToken.None));
                Assert.Equal(IssueStatus.Resolved, (await world.WritesOffNoteAsync())!.Status);
            }

            // Both on: what was missing is made once, and the next pass makes nothing more.
            Assert.Equal(created + missing, world.Shop.Created);
            await world.RunAsync(service => service.ReactivatePassiveAsync(CancellationToken.None));
            Assert.Equal(created + missing, world.Shop.Created);
            Assert.Equal(ShopifyHttpClient.WebhookTopics.Order(), world.Shop.Subscriptions.Select(x => x.Topic).Order());
        }
        finally { await world.DeleteAsync(); }
    }

    // The switch is on again but Shopify refuses the missing topic: the note stays with Shopify's reason until a pass goes through.
    // One removed altogether is no longer open here: its resume note carries the reason and the other closes.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheWritesOffNote_TakesTheRealReasonWhenShopifyRefuses(bool all)
    {
        var world = await OpenedAsync();
        try
        {
            world.Shop.Subscriptions.RemoveAll(x => all || x.Topic == "ORDERS_CANCELLED");
            await world.SwitchAsync(true, false);
            await world.RunAsync(service => service.ReactivatePassiveAsync(CancellationToken.None));
            await world.SwitchAsync(true, true);
            world.Shop.RefusesCreation = true;
            await world.RunAsync(service => service.ReactivatePassiveAsync(CancellationToken.None));
            var open = Assert.Single(await world.OpenNotesAsync());
            Assert.Equal("WEBHOOK_RESUME_FAILED", open.Code);
            Assert.Contains("yeniden açılamadı. Neden: ", open.Summary);
            Assert.Contains("Access denied", open.Summary);
            Assert.DoesNotContain("dış yazma kapalı", open.Summary);
            Assert.Equal(all ? IssueStatus.Resolved : IssueStatus.Open, (await world.WritesOffNoteAsync())!.Status);
            world.Shop.RefusesCreation = false;
            await world.RunAsync(service => service.ReactivatePassiveAsync(CancellationToken.None));
            await world.RunAsync(service => service.RetryConnectionWebhooksAsync(CancellationToken.None));
            Assert.Empty(await world.OpenNotesAsync());
            Assert.Equal(IssueStatus.Resolved, (await world.WritesOffNoteAsync())!.Status);
        }
        finally { await world.DeleteAsync(); }
    }

    // The owner's "Görüldü" on a note is for the reason it named (SeenMarks): the same reason hour after hour keeps it, another
    // reason, or the note opening again after it closed, is to be seen again.
    [PostgreSqlFact]
    public async Task ASeenNote_IsToBeSeenAgainOnlyWithAnotherReasonOrAfterItClosed()
    {
        var world = await OpenedAsync();
        try
        {
            async Task<OperationalIssue> HourAsync()
            {
                await world.RunAsync(service => service.ReactivatePassiveAsync(CancellationToken.None));
                return (await world.WritesOffNoteAsync())!;
            }
            world.Shop.Subscriptions.RemoveAll(x => x.Topic == "ORDERS_CANCELLED");
            await world.SwitchAsync(true, false);
            await HourAsync();
            await world.MarkSeenAsync();
            Assert.NotNull((await HourAsync()).AcknowledgedAt);

            await world.SwitchAsync(true, true);
            world.Shop.RefusesCreation = true;
            var refused = await HourAsync();
            Assert.Equal(("WEBHOOK_RESUME_FAILED", (DateTimeOffset?)null, (string?)null, 2), (refused.Code, refused.AcknowledgedAt, refused.AcknowledgedByName, refused.OpenCount));
            await world.MarkSeenAsync();
            Assert.NotNull((await HourAsync()).AcknowledgedAt);
            world.Shop.Refusal = "Topic is not allowed";
            Assert.Null((await HourAsync()).AcknowledgedAt);

            await world.MarkSeenAsync();
            world.Shop.RefusesCreation = false;
            Assert.Equal(IssueStatus.Resolved, (await HourAsync()).Status);
            // Closed, and later there again: never carrying the old mark.
            world.Shop.Subscriptions.RemoveAll(x => x.Topic == "ORDERS_CANCELLED");
            await world.SwitchAsync(true, false);
            var again = await HourAsync();
            Assert.Equal((IssueStatus.Open, (DateTimeOffset?)null), (again.Status, again.AcknowledgedAt));
            Assert.NotNull(again.ReopenedAt);
        }
        finally { await world.DeleteAsync(); }
    }

    // The hourly retry of an opening writes its "in progress" note before it calls: over an open one it would take the reason,
    // and with it the owner's "Görüldü", away every hour.
    [PostgreSqlFact]
    public async Task ASeenResumeNote_StaysSeenWhileTheSameRefusalRepeats()
    {
        var world = await OpenedAsync();
        try
        {
            world.Shop.Subscriptions.Clear();
            world.Shop.RefusesCreation = true;
            await world.RunAsync(service => service.ReactivatePassiveAsync(CancellationToken.None));
            await world.MarkSeenAsync();
            for (var hour = 0; hour < 2; hour++) await world.RunAsync(service => service.RetryConnectionWebhooksAsync(CancellationToken.None));
            var note = Assert.Single(await world.OpenNotesAsync());
            Assert.Equal("WEBHOOK_RESUME_FAILED", note.Code);
            Assert.NotNull(note.AcknowledgedAt);
        }
        finally { await world.DeleteAsync(); }
    }

    // The hourly check itself breaks off (an error no adapter answer stands for): the note stops blaming the switch, and a
    // registration the check had closed to open it anew is opened by the next retry.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABrokenCheck_SaysSoOnTheNoteAndTheNextHourRepairs(bool all)
    {
        var world = await OpenedAsync();
        try
        {
            world.Shop.Subscriptions.RemoveAll(x => all || x.Topic == "ORDERS_CANCELLED");
            await world.SwitchAsync(true, false);
            await world.RunAsync(service => service.ReactivatePassiveAsync(CancellationToken.None));
            await world.SwitchAsync(true, true);
            world.Shop.BreaksOnCreation = true;
            await world.RunAsync(service => service.ReactivatePassiveAsync(CancellationToken.None));
            var note = Assert.Single(await world.OpenNotesAsync());
            Assert.Equal("WEBHOOK_RESUME_FAILED", note.Code);
            Assert.Contains("Neden: panelin denetimi beklenmeyen bir hatayla yarıda kaldı.", note.Summary);
            Assert.DoesNotContain("dış yazma", note.Summary);

            world.Shop.BreaksOnCreation = false;
            for (var hour = 0; hour < 2; hour++)
            {
                await world.AgeUnclearRegistrationAsync();
                await world.RunAsync(service => service.ReactivatePassiveAsync(CancellationToken.None));
                await world.RunAsync(service => service.RetryConnectionWebhooksAsync(CancellationToken.None));
            }
            Assert.Empty(await world.OpenNotesAsync());
            Assert.Equal(ShopifyHttpClient.WebhookTopics.Length, world.Shop.Subscriptions.Count);
        }
        finally { await world.DeleteAsync(); }
    }

    // Webhook'u Aç and Webhook'u Kapat are refused as on Trendyol; Bağlantıyı Sil still removes the subscriptions.
    [PostgreSqlTheory]
    [MemberData(nameof(Switches))]
    public async Task Buttons_CallShopifyOnlyWithBothSwitchesOn(bool server, bool store)
    {
        var open = server && store;
        var world = await SeedAsync();
        try
        {
            await world.SwitchAsync(server, store);
            var enabled = await world.RunAsync(service => service.EnableAsync(world.TenantId, world.ConnectionId, "enable", CancellationToken.None));
            Assert.Equal(open ? null : "EXTERNAL_WRITES_DISABLED", enabled.Error?.Code);
            Assert.Equal(open ? ShopifyHttpClient.WebhookTopics.Length : 0, world.Shop.Created);
            if (!open)
            {
                Assert.Equal(422, enabled.Error!.Status);
                // The server's switch cannot be turned on in Entegrasyonlar, so it is not sent there.
                Assert.StartsWith((server ? "Shopify bağlantısında" : "Sunucuda") + " dış yazma kapalı olduğu için webhook Shopify'da açılmadı", enabled.Error.Message);
                Assert.Equal(server, enabled.Error.Message.Contains("sayfasından dış yazma anahtarını açıp", StringComparison.Ordinal));
                Assert.Empty(await world.RowsAsync());
                await world.SwitchAsync(true, true);
                Assert.Null((await world.RunAsync(service => service.EnableAsync(world.TenantId, world.ConnectionId, "enable", CancellationToken.None))).Error);
                await world.SwitchAsync(server, store);
            }

            var disabled = await world.RunAsync(service => service.DisableAsync(world.TenantId, world.ConnectionId, "close", CancellationToken.None));
            Assert.Equal(open ? null : "EXTERNAL_WRITES_DISABLED", disabled.Error?.Code);
            Assert.Equal(open ? ShopifyHttpClient.WebhookTopics.Length : 0, world.Shop.Deleted);
            if (open) return;
            Assert.Contains("kapatılmadı", disabled.Error!.Message);
            Assert.Equal("ACTIVE", Assert.Single(await world.RowsAsync()).Status);

            Assert.Null((await world.RunAsync(service => service.RemoveForDeletedConnectionAsync(world.TenantId, world.ConnectionId, "delete", CancellationToken.None))).Error);
            Assert.Empty(world.Shop.Subscriptions);
        }
        finally { await world.DeleteAsync(); }
    }

    // Pasife Al sets the connection passive either way; with a switch off the subscriptions stay at Shopify, the owner is told,
    // and the hourly retry removes them once the switches are on.
    [PostgreSqlTheory]
    [MemberData(nameof(Switches))]
    public async Task PasifeAl_RemovesTheSubscriptionsOnlyWithBothSwitchesOn(bool server, bool store)
    {
        var open = server && store;
        var world = await OpenedAsync();
        try
        {
            await world.SwitchAsync(server, store);
            var notice = await world.SetActiveAsync(false);
            Assert.Equal(open ? ShopifyHttpClient.WebhookTopics.Length : 0, world.Shop.Deleted);
            if (open) { Assert.Null(notice); return; }

            Assert.Contains($"Shopify webhook'u kapatılmadı: {(server ? "bağlantıda" : "sunucuda")} dış yazma kapalı", notice);
            await world.RunAsync(service => service.RetryConnectionWebhooksAsync(CancellationToken.None));
            Assert.Equal(0, world.Shop.Deleted);
            await world.SwitchAsync(true, true);
            await world.RunAsync(service => service.RetryConnectionWebhooksAsync(CancellationToken.None));
            Assert.Empty(world.Shop.Subscriptions);
            Assert.Equal(InstantNotificationService.PausedStatus, Assert.Single(await world.RowsAsync()).Status);
        }
        finally { await world.DeleteAsync(); }
    }

    // Activation with the writes off: a closed webhook stays closed, one still open but dropped by Shopify is not made again;
    // both are said, and both open once the switches are on.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WritesOff_ActivationMakesNothingAndSaysSo(bool closedBefore)
    {
        var world = await OpenedAsync();
        try
        {
            if (!closedBefore) await world.SwitchAsync(true, false);
            await world.SetActiveAsync(false);
            await world.SwitchAsync(true, false);
            if (!closedBefore) world.Shop.Subscriptions.Clear();
            var created = world.Shop.Created;

            Assert.Contains("dış yazma kapalı", await world.SetActiveAsync(true));
            await world.RunAsync(service => service.ReactivatePassiveAsync(CancellationToken.None));
            await world.RunAsync(service => service.RetryConnectionWebhooksAsync(CancellationToken.None));
            Assert.Equal(created, world.Shop.Created);

            await world.SwitchAsync(true, true);
            await world.RunAsync(service => service.ReactivatePassiveAsync(CancellationToken.None));
            await world.RunAsync(service => service.RetryConnectionWebhooksAsync(CancellationToken.None));
            Assert.Equal(created + ShopifyHttpClient.WebhookTopics.Length, world.Shop.Created);
            Assert.Single(await world.RowsAsync(), x => x.Status == "ACTIVE");
            await using var db = fixture.CreateContext();
            Assert.False(await db.OperationalIssues.AnyAsync(x => x.TenantId == world.TenantId && x.DedupeKey.StartsWith("webhook-") && x.Status != IssueStatus.Resolved));
        }
        finally { await world.DeleteAsync(); }
    }

    // A complete registration is left alone with the writes off, and a subscription already at the address is adopted: reading
    // the list and noting its id are not writes.
    [PostgreSqlFact]
    public async Task WritesOff_UpkeepReadsTheListAndAdoptsWhatIsAlreadyThere()
    {
        var world = await OpenedAsync();
        try
        {
            await world.SwitchAsync(false, true);
            await world.RunAsync(service => service.ReactivatePassiveAsync(CancellationToken.None));
            Assert.Null(await world.WritesOffNoteAsync());
            var replaced = world.Shop.Subscriptions[2];
            world.Shop.Subscriptions[2] = replaced with { Id = "999" };
            var created = world.Shop.Created;

            await world.RunAsync(service => service.ReactivatePassiveAsync(CancellationToken.None));

            Assert.Equal((created, 0), (world.Shop.Created, world.Shop.Deleted));
            Assert.Null(await world.WritesOffNoteAsync());
            Assert.Contains("999", Assert.Single(await world.RowsAsync()).ExternalSubscriptionId!.Split(','));
        }
        finally { await world.DeleteAsync(); }
    }

    private async Task<World> OpenedAsync()
    {
        var world = await SeedAsync();
        Assert.Null((await world.RunAsync(service => service.EnableAsync(world.TenantId, world.ConnectionId, "enable", CancellationToken.None))).Error);
        Assert.Equal(ShopifyHttpClient.WebhookTopics.Length, world.Shop.Created);
        return world;
    }

    private async Task<World> SeedAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var world = new World(fixture);
        await using var db = fixture.CreateContext();
        db.Tenants.Add(new Tenant { Id = world.TenantId, Code = $"shop-gate-{Guid.NewGuid():N}", DisplayName = "gate", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 });
        db.PlatformConnections.Add(new PlatformConnection
        {
            Id = world.ConnectionId,
            TenantId = world.TenantId,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = PlatformCodes.Shopify,
            Environment = "PRODUCTION",
            DisplayName = "Webhook test mağazası",
            ExternalStoreId = "gate-store",
            Status = "ACTIVE",
            ApiVersion = "2026-10",
            SettingsJson = """{"ExternalWritesEnabled":true}""",
            LastSuccessAt = now.AddMinutes(-5),
            Version = 1
        });
        db.PlatformCapabilities.Add(new PlatformCapability { Id = Guid.CreateVersion7(), TenantId = world.TenantId, ConnectionId = world.ConnectionId, Code = MarketplaceCapabilities.ConnectionTest, SupportLevel = CapabilitySupportLevel.Supported, ApiVersion = "2026-10", Environment = "PRODUCTION", StoreScope = "gate-store", VerifiedAt = now, Version = 1 });
        db.PlatformCredentials.Add(new PlatformCredential
        {
            Id = Guid.CreateVersion7(),
            TenantId = world.TenantId,
            ConnectionId = world.ConnectionId,
            CredentialType = "SHOPIFY",
            ProtectedPayload = BoundSecret.ProtectForConnection(world.Protection.CreateProtector(BoundSecret.CredentialPurpose), world.TenantId, world.ConnectionId, """{"AccessToken":"fake-access-token"}"""),
            MaskedHint = "***",
            CreatedAt = now
        });
        await db.SaveChangesAsync();
        return world;
    }

    private sealed class World(PostgreSqlTenantIsolationFixture fixture)
    {
        private readonly TokenHasher hasher = new(new byte[32]);
        private readonly IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Marketplace:PublicBaseUrl"] = "https://panel.example.com", ["FeatureFlags:ExternalWrites"] = "true" }).Build();

        public Guid TenantId { get; } = Guid.CreateVersion7();
        public Guid ConnectionId { get; } = Guid.CreateVersion7();
        public Shop Shop { get; } = new();
        public EphemeralDataProtectionProvider Protection { get; } = new();

        public async Task SwitchAsync(bool server, bool store)
        {
            configuration["FeatureFlags:ExternalWrites"] = server ? "true" : "false";
            await using var db = fixture.CreateContext();
            await db.PlatformConnections.Where(x => x.Id == ConnectionId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SettingsJson, store ? """{"ExternalWritesEnabled":true}""" : """{"ExternalWritesEnabled":false}"""));
        }

        public async Task<T> RunAsync<T>(Func<InstantNotificationService, Task<T>> action)
        {
            await using var db = fixture.CreateContext();
            return await action(Notifications(db));
        }

        // Bağlantıyı Pasife Al / Aktifleştir; answers the webhook note shown with it.
        public async Task<string?> SetActiveAsync(bool active)
        {
            await using var db = fixture.CreateContext();
            // A connection set Pasif needs a new successful test before it can be activated.
            if (active)
                await db.PlatformConnections.Where(x => x.Id == ConnectionId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastSuccessAt, DateTimeOffset.UtcNow.AddSeconds(5)));
            var version = await db.PlatformConnections.AsNoTracking().Where(x => x.Id == ConnectionId).Select(x => x.Version).SingleAsync();
            var connections = new MarketplaceConnectionService(db, new CursorCodec(Protection, fixture.TimeProvider), Protection, hasher, fixture.TimeProvider, configuration, Notifications(db));
            var result = await connections.SetActiveAsync(TenantId, ConnectionId, version, active, CancellationToken.None);
            Assert.Null(result.Error);
            Assert.Equal(active ? "ACTIVE" : "DISABLED", result.Value!.Status);
            Assert.Equal(result.Value.WebhookNotice is null ? null : active ? WebhookNoticeCodes.NotOpened : WebhookNoticeCodes.NotClosed, result.Value.WebhookNoticeCode);
            return result.Value.WebhookNotice;
        }

        public async Task<List<WebhookSubscription>> RowsAsync()
        {
            await using var db = fixture.CreateContext();
            return await db.WebhookSubscriptions.AsNoTracking().Where(x => x.TenantId == TenantId).ToListAsync();
        }

        public async Task<List<OperationalIssue>> OpenNotesAsync()
        {
            await using var db = fixture.CreateContext();
            return await db.OperationalIssues.AsNoTracking().Where(x => x.TenantId == TenantId && x.DedupeKey.StartsWith("webhook-") && x.Status != IssueStatus.Resolved).ToListAsync();
        }

        // The owner's "Görüldü" on the open webhook notes, as Sorunlar writes it.
        public async Task MarkSeenAsync()
        {
            await using var db = fixture.CreateContext();
            var notes = await db.OperationalIssues.Where(x => x.TenantId == TenantId && x.DedupeKey.StartsWith("webhook-") && x.Status != IssueStatus.Resolved).ToListAsync();
            foreach (var note in notes) SeenMarks.Mark(note, DateTimeOffset.UtcNow, Guid.CreateVersion7(), "Sahip");
            Assert.Equal(1, await db.SaveChangesAsync());
        }

        // An opening that broke off keeps its row; its age is in its id (PreparedAt), and the upkeep settles it after the grace.
        public async Task AgeUnclearRegistrationAsync()
        {
            await using var db = fixture.CreateContext();
            await db.Database.ExecuteSqlAsync($"""UPDATE integration.webhook_subscriptions SET "Id" = {Guid.CreateVersion7(DateTimeOffset.UtcNow.AddHours(-1))} WHERE "TenantId" = {TenantId} AND "Status" = 'ACTIVE' AND "ExternalSubscriptionId" IS NULL""");
        }

        public async Task<OperationalIssue?> WritesOffNoteAsync()
        {
            await using var db = fixture.CreateContext();
            var key = InstantNotificationService.WritesOffPendingKey(ConnectionId);
            return await db.OperationalIssues.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == TenantId && x.DedupeKey == key);
        }

        public async Task DeleteAsync()
        {
            await using var db = fixture.CreateContext();
            await db.IntegrationOutboxEvents.Where(row => row.TenantId == TenantId).ExecuteDeleteAsync();
            await db.IntegrationJobs.Where(row => row.TenantId == TenantId).ExecuteDeleteAsync();
            await db.WebhookSubscriptions.Where(row => row.TenantId == TenantId).ExecuteDeleteAsync();
            await db.PlatformCapabilities.Where(row => row.TenantId == TenantId).ExecuteDeleteAsync();
            await db.PlatformCredentials.Where(row => row.TenantId == TenantId).ExecuteDeleteAsync();
            await db.ConnectionSyncPolicies.Where(row => row.TenantId == TenantId).ExecuteDeleteAsync();
            await db.OperationalIssues.Where(row => row.TenantId == TenantId).ExecuteDeleteAsync();
            await db.SyncCursors.Where(row => row.TenantId == TenantId).ExecuteDeleteAsync();
            await db.PlatformConnections.Where(row => row.TenantId == TenantId).ExecuteDeleteAsync();
            await db.Tenants.Where(row => row.Id == TenantId).ExecuteDeleteAsync();
        }

        private InstantNotificationService Notifications(AppDbContext db)
        {
            var clients = new Factory(Shop);
            var authentication = new ShopifyAuthenticationHandler(db, Protection, clients, NullLogger<ShopifyAuthenticationHandler>.Instance, new ShopifyTokenCache(TimeProvider.System));
            var shopify = new ShopifyHttpClient(clients, authentication, Options.Create(new ShopifyOptions()), TimeProvider.System, NullLogger<ShopifyHttpClient>.Instance, db, configuration);
            return new(db, shopify, hasher, Protection, configuration, fixture.TimeProvider, NullLogger<InstantNotificationService>.Instance);
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed record Subscription(string Id, string Topic, string Uri);

    // The store's webhook subscriptions behind Shopify's GraphQL answers.
    private sealed class Shop : HttpMessageHandler
    {
        public List<Subscription> Subscriptions { get; } = [];
        public int Created { get; private set; }
        public bool RefusesCreation { get; set; }
        public string Refusal { get; set; } = "Access denied";
        public bool BreaksOnCreation { get; set; }
        public int Deleted { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
            var query = body["query"]!.GetValue<string>();
            JsonObject data;
            if (BreaksOnCreation && query.Contains("webhookSubscriptionCreate", StringComparison.Ordinal)) throw new InvalidOperationException("broken");
            if (query.Contains("webhookSubscriptionCreate", StringComparison.Ordinal) && RefusesCreation)
                data = new() { ["webhookSubscriptionCreate"] = new JsonObject { ["webhookSubscription"] = null, ["userErrors"] = new JsonArray(new JsonObject { ["field"] = new JsonArray("topic"), ["message"] = Refusal }) } };
            else if (query.Contains("webhookSubscriptionCreate", StringComparison.Ordinal))
            {
                var id = (100 + ++Created).ToString(System.Globalization.CultureInfo.InvariantCulture);
                Subscriptions.Add(new(id, body["variables"]!["topic"]!.GetValue<string>(), body["variables"]!["webhookSubscription"]!["uri"]!.GetValue<string>()));
                data = new() { ["webhookSubscriptionCreate"] = new JsonObject { ["webhookSubscription"] = new JsonObject { ["id"] = Gid(id) }, ["userErrors"] = new JsonArray() } };
            }
            else if (query.Contains("webhookSubscriptionDelete", StringComparison.Ordinal))
            {
                var gid = body["variables"]!["id"]!.GetValue<string>();
                Deleted++;
                Subscriptions.RemoveAll(x => Gid(x.Id) == gid);
                data = new() { ["webhookSubscriptionDelete"] = new JsonObject { ["deletedWebhookSubscriptionId"] = gid, ["userErrors"] = new JsonArray() } };
            }
            else
            {
                Assert.Contains("webhookSubscriptions(first:100)", query);
                var nodes = new JsonArray([.. Subscriptions.Select(x => (JsonNode)new JsonObject { ["id"] = Gid(x.Id), ["topic"] = x.Topic, ["uri"] = x.Uri })]);
                data = new() { ["webhookSubscriptions"] = new JsonObject { ["nodes"] = nodes } };
            }
            return new(HttpStatusCode.OK) { RequestMessage = request, Content = new StringContent(new JsonObject { ["data"] = data }.ToJsonString(), Encoding.UTF8, "application/json") };
        }

        private static string Gid(string id) => $"gid://shopify/WebhookSubscription/{id}";
    }
}
