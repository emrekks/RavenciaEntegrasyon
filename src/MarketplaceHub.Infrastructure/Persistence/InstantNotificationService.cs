using System.Security.Cryptography;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// Order notifications (webhooks) a user turns on for a connection. The panel creates the
// receiving address (a secret route plus Basic Auth credentials of its own), registers it at the
// marketplace and keeps the marketplace's webhook id. Only Trendyol registers through its API.
public sealed class InstantNotificationService(
    AppDbContext db,
    IWebhookRegistrationPort registrations,
    TokenHasher tokenHasher,
    IDataProtectionProvider dataProtection,
    IConfiguration configuration,
    TimeProvider timeProvider,
    ILogger<InstantNotificationService> logger,
    WebhookStatusCache? statusCache = null) : IInstantNotificationService
{
    // Every call to the marketplace goes through this: a change there clears the status answers kept by statusCache.
    private readonly IWebhookRegistrationPort marketplace = statusCache is null ? registrations : new ClearingPort(registrations, statusCache);
    // Passive Trendyol webhooks this scope has already removed at Trendyol (or found gone), so RetirePausedAsync does not
    // ask Trendyol to remove them a second time.
    private readonly HashSet<string> removedAtMarketplace = new(StringComparer.Ordinal);
    // Panel-managed subscriptions are marked by their Basic Auth user name prefix.
    internal const string ManagedUserPrefix = "ravencia-";
    // Hepsiburada registers webhooks by hand (a request from the seller), so the panel only
    // prepares the address and credentials; its subscriptions carry this marker instead of an id.
    internal const string ManualRegistration = "MANUAL";
    internal static readonly string[] HepsiburadaPaths =
    [
        "POST /orders", "POST /packages", "PUT /lineitems/{lineitemid}/cancel",
        "PUT /packages/{packagenumber}/unpack", "PUT /packages/{packagenumber}/intransit",
        "PUT /packages/{packagenumber}/deliver", "PUT /packages/{packagenumber}/undeliver",
        "PUT /orders/{ordernumber}/shippingaddress",
        "PUT /claims/awaitingaction", "PUT /claims/awaitingpreapproval", "PUT /claims/accept", "PUT /claims/reject", "POST /claims/packages"
    ];
    private static readonly string[] ForbiddenUrlParts = ["trendyol", "dolap", "localhost"];
    private readonly IDataProtector protector = dataProtection.CreateProtector("MarketplaceHub.WebhookVerifier.v1");

    public async Task<ServiceResult<InstantNotificationView>> StatusAsync(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken)
    {
        var connection = await ConnectionAsync(tenantId, connectionId, cancellationToken);
        if (connection is null) return NotFound();
        if (connection.PlatformCode is not (PlatformCodes.Trendyol or PlatformCodes.Hepsiburada or PlatformCodes.Shopify)) return ServiceResult<InstantNotificationView>.Ok(new("UNSUPPORTED", null, null, null, 0,
            "Bu pazaryeri için anlık bildirim henüz panelden açılamıyor."));
        var subscription = await ManagedSubscriptionAsync(tenantId, connectionId, cancellationToken);
        if (subscription is null)
        {
            // A webhook closed when the connection was set Pasif (PauseForInactiveConnectionAsync) opens again with it.
            var paused = await db.WebhookSubscriptions.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Status == PausedStatus, cancellationToken);
            // The marketplace still calls a definition the panel closed (refused with 404): said, not shown as plain "off".
            if (!paused && await CalledWhileClosedAsync(tenantId, connectionId, cancellationToken) is { } lastCall)
                return ServiceResult<InstantNotificationView>.Ok(await ViewAsync(connection, null, CalledWhileOffState, CalledWhileClosedMessage(connection, lastCall), cancellationToken));
            return ServiceResult<InstantNotificationView>.Ok(await ViewAsync(connection, null, "OFF", paused ? PausedMessage(connection) : null, cancellationToken));
        }
        if (subscription.ExternalSubscriptionId == ManualRegistration)
        {
            // A connection that is not active refuses every delivery (the address answers 404), so the panel says so
            // instead of waiting for Hepsiburada.
            if (connection.Status is not ("ACTIVE" or "VERIFIED"))
                return ServiceResult<InstantNotificationView>
                    .Ok(await ViewAsync(connection, subscription, "CONNECTION_INACTIVE",
                        "Bağlantı aktif değil; Hepsiburada'dan gelen bildirimler bağlantı etkinleşene kadar reddediliyor. Bağlantıyı kontrol edip etkinleştirin.",
                        cancellationToken));
            // Nothing to ask Hepsiburada: the first notification shows that it has set the address up. After that,
            // silence alone says nothing (a store without new orders sends nothing, 23 Oct 2026 on SIT): only an order
            // the regular read brought in with no notification since shows the notifications have stopped.
            // Before the first notification, an order the regular read brought in after the definition was prepared
            // tells a definition that is not working from one that has had nothing to send.
            var now = timeProvider.GetUtcNow();
            var missed = await ScheduledJobProducer.UnnotifiedOrderAsync(db, tenantId, connectionId, subscription.LastReceivedAt ?? PreparedAt(subscription.Id), now, cancellationToken);
            var silent = subscription.LastReceivedAt is { } last && now - last > WebhookPollingPolicy.SilenceLimit;
            // A definition that has received nothing while Hepsiburada calls a closed one (live 23 Nov 2026: an unused one
            // restored over the one Hepsiburada had): the calls are refused, so that is what the panel says.
            if (subscription.LastReceivedAt is null && await CalledWhileClosedAsync(tenantId, connectionId, cancellationToken) is { } calledAt)
                return ServiceResult<InstantNotificationView>.Ok(await ViewAsync(connection, subscription, CalledWhileOffState, CalledWhileClosedMessage(connection, calledAt), cancellationToken));
            var manualState = subscription.LastReceivedAt is null ? "WAITING" : missed ? "QUIET" : "ACTIVE";
            var manualMessage = InstantNotificationTexts.HepsiburadaStatus(manualState, missed, silent);
            return ServiceResult<InstantNotificationView>.Ok(await ViewAsync(connection, subscription, manualState, manualMessage, cancellationToken));
        }

        var platform = PlatformName(connection.PlatformCode);
        // A connection that is not active refuses every delivery (the receiver admits active connections only), so the
        // registration is not called open whatever the marketplace lists.
        if (connection.Status is not ("ACTIVE" or "VERIFIED"))
            return ServiceResult<InstantNotificationView>
                .Ok(await ViewAsync(connection, subscription, "CONNECTION_INACTIVE",
                    $"Bağlantı aktif değil; {platform}'dan gelen bildirimler bağlantı etkinleşene kadar reddediliyor. Bağlantıyı kontrol edip etkinleştirin.",
                    cancellationToken));
        var remote = await ListForStatusAsync(connection, subscription, correlationId, cancellationToken);
        if (!remote.IsSuccess)
            return ServiceResult<InstantNotificationView>.Ok(await ViewAsync(connection, subscription, "UNKNOWN", $"{platform}'daki durum okunamadı: {remote.Error!.InlineMessage()}", cancellationToken));
        var remoteState = RemoteState(subscription.ExternalSubscriptionId!, remote.Value!);
        var gaps = ScheduledJobProducer.WebhookGaps(await db.SyncCursors.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == WebhookPollingPolicy.HealthCursorResource)
            .Select(x => x.OpaqueCursor)
            .FirstOrDefaultAsync(cancellationToken));
        var healthy = WebhookPollingPolicy.IsHealthy(subscription.LastReceivedAt, subscription.VerifiedAt, gaps, timeProvider.GetUtcNow(),
            await ScheduledJobProducer.UnnotifiedOrderAsync(db, tenantId, connectionId, subscription.LastReceivedAt ?? subscription.VerifiedAt, timeProvider.GetUtcNow(), cancellationToken));
        var state = RegisteredState(remoteState, subscription.LastReceivedAt, healthy);
        // While the notifications count as healthy the order read is only the safety net; otherwise it runs at its own cadence.
        var readMinutes = healthy ? WebhookPollingPolicy.SafetyNetSeconds / 60 : await OrderReadMinutesAsync(tenantId, connectionId, cancellationToken);
        return ServiceResult<InstantNotificationView>.Ok(await ViewAsync(connection, subscription, state, RegisteredMessage(connection.PlatformCode, state, healthy, readMinutes, ClosedSwitch(connection)), cancellationToken));
    }

    // The marketplace's webhook list for the status: a successful answer is kept for a minute (WebhookStatusCache),
    // a failed one is not.
    private async Task<AdapterResult<IReadOnlyList<RemoteWebhook>>> ListForStatusAsync(PlatformConnection connection, WebhookSubscription subscription, string correlationId, CancellationToken cancellationToken)
    {
        var key = new WebhookStatusCache.Key(connection.TenantId, connection.Id, connection.Version, subscription.Id, subscription.ExternalSubscriptionId);
        if (statusCache is not null && statusCache.TryGet(key, out var kept)) return AdapterResult<IReadOnlyList<RemoteWebhook>>.Success(kept);
        var generation = statusCache?.CurrentGeneration ?? CancellationToken.None;
        var remote = await marketplace.ListWebhooksAsync(Context(connection.TenantId, connection.Id, correlationId, "webhook-status"), cancellationToken);
        if (remote is { IsSuccess: true, Value: { } listed }) statusCache?.Set(key, generation, listed);
        return remote;
    }

    // Forwards every call; after a call that can change the marketplace's registrations (whatever its outcome) the kept
    // status answers are cleared.
    private sealed class ClearingPort(IWebhookRegistrationPort inner, WebhookStatusCache cache) : IWebhookRegistrationPort
    {
        public Task<AdapterResult<IReadOnlyList<RemoteWebhook>>> ListWebhooksAsync(AdapterContext context, CancellationToken cancellationToken) =>
            inner.ListWebhooksAsync(context, cancellationToken);
        public Task<AdapterResult<string>> CreateWebhookAsync(AdapterContext context, string url, string username, string password, CancellationToken cancellationToken) =>
            ClearingAsync(inner.CreateWebhookAsync(context, url, username, password, cancellationToken));
        public Task<AdapterResult<bool>> DeleteWebhookAsync(AdapterContext context, string externalId, CancellationToken cancellationToken) =>
            ClearingAsync(inner.DeleteWebhookAsync(context, externalId, cancellationToken));
        public Task<AdapterResult<bool>> ActivateWebhookAsync(AdapterContext context, string externalId, CancellationToken cancellationToken) =>
            ClearingAsync(inner.ActivateWebhookAsync(context, externalId, cancellationToken));
        public Task<AdapterResult<bool>> DeactivateWebhookAsync(AdapterContext context, string externalId, CancellationToken cancellationToken) =>
            ClearingAsync(inner.DeactivateWebhookAsync(context, externalId, cancellationToken));
        public Task<AdapterResult<string?>> RestoreMissingWebhooksAsync(AdapterContext context, string externalId, CancellationToken cancellationToken) =>
            ClearingAsync(inner.RestoreMissingWebhooksAsync(context, externalId, cancellationToken));

        private async Task<T> ClearingAsync<T>(Task<T> call)
        {
            try { return await call; }
            finally { cache.InvalidateAll(); }
        }
    }

    // A registration the marketplace lists as active is "ACTIVE" only once a notification has come and the notifications
    // are healthy: before the first one it waits (WAITING), and an order that came without its notification makes it
    // QUIET. A missing or stopped registration keeps the marketplace's answer.
    internal static string RegisteredState(string remoteState, DateTimeOffset? lastReceivedAt, bool healthy) =>
        remoteState != "ACTIVE" ? remoteState
        : lastReceivedAt is null ? "WAITING"
        : healthy ? "ACTIVE"
        : "QUIET";

    // closedSwitch (ClosedSwitch): a webhook that is missing or stopped is not opened again while the external writes are off, and is not promised to be.
    internal static string RegisteredMessage(string platformCode, string state, bool healthy, int readMinutes, string? closedSwitch = null) =>
        InstantNotificationTexts.Registered(PlatformName(platformCode), removesSubscriptions: platformCode == PlatformCodes.Shopify, state, healthy, readMinutes, closedSwitch);

    // The cadence of the connection's own order read (the fallback while notifications are not coming), in whole minutes.
    private async Task<int> OrderReadMinutesAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        var seconds = await db.ConnectionSyncPolicies.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == "ORDERS")
            .Select(x => (int?)x.IntervalSeconds)
            .FirstOrDefaultAsync(cancellationToken) ?? ScheduledOrderPollingCadencePolicy.UnnotifiedOrderIntervalSeconds;
        return Math.Max(1, (int)Math.Round(Math.Clamp(seconds, 30, ScheduledOrderPollingCadencePolicy.MaximumIntervalSeconds) / 60d));
    }

    public async Task<ServiceResult<InstantNotificationView>> EnableAsync(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken, string? clientSecret = null)
    {
        var connection = await ConnectionAsync(tenantId, connectionId, cancellationToken);
        if (connection is null) return NotFound();
        if (connection.PlatformCode is not (PlatformCodes.Trendyol or PlatformCodes.Hepsiburada or PlatformCodes.Shopify))
            return ServiceResult<InstantNotificationView>.Fail("INSTANT_NOTIFICATIONS_UNSUPPORTED", "Bu pazaryeri için anlık bildirim henüz panelden açılamıyor.", 422);
        // Shopify signs deliveries with the app's client secret. The connection's own secret is used
        // when it has one; without it the secret route alone admits a delivery, which is safe because
        // a Shopify notification only makes the panel read that order from Shopify again.
        clientSecret = string.IsNullOrWhiteSpace(clientSecret)
            ? connection.PlatformCode == PlatformCodes.Shopify ? await StoredShopifyClientSecretAsync(tenantId, connectionId, cancellationToken) : null
            : clientSecret.Trim();
        if (clientSecret is { Length: > 200 })
            return ServiceResult<InstantNotificationView>.Fail("SHOPIFY_CLIENT_SECRET_INVALID", "Shopify gizli anahtarı geçersiz.", 422);
        // An access token typed in place of the secret would make every delivery fail its signature.
        if (connection.PlatformCode == PlatformCodes.Shopify && clientSecret is not null && IsShopifyAccessToken(clientSecret))
            return ServiceResult<InstantNotificationView>
                .Fail("SHOPIFY_CLIENT_SECRET_INVALID",
                    "Webhook gizli anahtarı alanına erişim anahtarı girilmiş. Shopify bildirimleri uygulamanın API Secret Key'i ile imzalar; o anahtarı girin ya da alanı boş bırakın.",
                    422);
        if (connection.Status is not ("ACTIVE" or "VERIFIED"))
            return ServiceResult<InstantNotificationView>.Fail("CONNECTION_INACTIVE", "Bağlantı pasif olduğu için anlık bildirim açılamaz.", 422);
        if (PublicBaseUrl() is not { } baseUrl)
            return ServiceResult<InstantNotificationView>.Fail("WEBHOOK_PUBLIC_URL_INVALID", "Panelin dışarıdan erişilen HTTPS adresi tanımlı değil ya da Trendyol'un kabul etmediği bir ifade içeriyor.", 422);
        var existing = await ManagedSubscriptionAsync(tenantId, connectionId, cancellationToken);
        if (existing is not null) return await StatusAsync(tenantId, connectionId, correlationId, cancellationToken);
        // A registration an earlier attempt left unclear is settled first: the marketplace may already hold it.
        if (connection.PlatformCode is PlatformCodes.Trendyol or PlatformCodes.Shopify)
        {
            if (WebhookWritesClosed(connection)) return WritesClosed(connection, "açılmadı");
            await SettlePendingRegistrationsAsync(connection, TimeSpan.Zero, correlationId, cancellationToken);
            if (await ManagedSubscriptionAsync(tenantId, connectionId, cancellationToken) is not null)
            {
                await RetirePausedAsync(tenantId, connectionId, correlationId, cancellationToken);
                return await StatusAsync(tenantId, connectionId, correlationId, cancellationToken);
            }
        }

        var routeToken = TokenHasher.NewToken();
        var username = ManagedUserPrefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        var password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        // The receiver accepts only active subscriptions, so the row is active before Trendyol
        // is told about it; a first delivery that arrives meanwhile is not rejected.
        var shopify = connection.PlatformCode == PlatformCodes.Shopify;
        var subscription = new WebhookSubscription
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = connectionId,
            RouteTokenHash = tokenHasher.Hash(routeToken),
            // Shopify signs each delivery (HMAC) with the client secret instead of Basic Auth.
            AuthenticationType = shopify ? clientSecret is null ? "ROUTE_TOKEN" : "HMAC_SHA256" : "BASIC_AUTHENTICATION",
            ProtectedVerifierSecret = BoundSecret.ProtectForConnection(protector, tenantId, connectionId, JsonSerializer.Serialize(shopify ? new VerifierPayload(null, null, null, clientSecret) : new VerifierPayload(username, password, null, null))),
            Status = "ACTIVE",
            Version = 1
        };
        var url = $"{baseUrl}/api/v1/hooks/{connection.PublicId:D}/{routeToken}";
        if (connection.PlatformCode == PlatformCodes.Hepsiburada)
        {
            // Prepared only: no request goes to Hepsiburada. The seller sends these details.
            subscription.ExternalSubscriptionId = ManualRegistration;
            db.WebhookSubscriptions.Add(subscription);
            await db.SaveChangesAsync(cancellationToken);
            var setup = new WebhookSetupInstructions(connection.Environment == "PRODUCTION" ? "Canlı" : "Test (SIT)", url, username, password, HepsiburadaPaths);
            return ServiceResult<InstantNotificationView>.Ok(await ViewAsync(connection, subscription, "WAITING", "Bilgileri Hepsiburada'ya iletin. Şifre yalnız bu ekranda gösterilir.", cancellationToken) with { Setup = setup });
        }
        db.WebhookSubscriptions.Add(subscription);
        await db.SaveChangesAsync(cancellationToken);

        var created = await marketplace.CreateWebhookAsync(Context(tenantId, connectionId, correlationId, "webhook-create"), url, username, password, cancellationToken);
        if (!created.IsSuccess)
        {
            // A timeout or server fault may hide a registration the marketplace made: the row is kept until the marketplace's
            // list shows whether one points at this address (adopted) or not (the row goes), never dropped blind.
            if (WriteOutcomePolicy.IsUncertain(created.Error!))
            {
                var settled = await SettleRegistrationAsync(connection, subscription, correlationId, cancellationToken);
                if (settled == RegistrationSettlement.Unknown)
                    return ServiceResult<InstantNotificationView>
                        .Fail("WEBHOOK_REGISTRATION_UNCERTAIN",
                            $"{PlatformName(connection.PlatformCode)} bildirim kaydının sonucu belirsiz ({created.Error!.WithoutRetryPromise().TrimEnd('.')}). Panel kaydı {PlatformName(connection.PlatformCode)}'daki listeden saatte bir kontrol eder; varsa sahiplenir, yoksa kaldırır.",
                            502);
                if (settled == RegistrationSettlement.Absent)
                    return ServiceResult<InstantNotificationView>.Fail("WEBHOOK_REGISTRATION_FAILED", $"{PlatformName(connection.PlatformCode)} bildirim kaydını kabul etmedi: {created.Error!.InlineMessage()}", 502);
            }
            else
            {
                db.WebhookSubscriptions.Remove(subscription);
                await db.SaveChangesAsync(cancellationToken);
                return ServiceResult<InstantNotificationView>
                    .Fail("WEBHOOK_REGISTRATION_FAILED",
                        $"{PlatformName(connection.PlatformCode)} bildirim kaydını kabul etmedi: {created.Error!.InlineMessage()}",
                        created.Error!.HttpStatus is >= 400 and < 500 ? 422 : 502);
            }
        }
        else
        {
            subscription.ExternalSubscriptionId = created.Value;
            subscription.VerifiedAt = timeProvider.GetUtcNow();
            subscription.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
        }
        logger.LogInformation("{Platform} order webhook {WebhookId} registered for connection {ConnectionId}", connection.PlatformCode, subscription.ExternalSubscriptionId, connectionId);
        // A webhook opened again replaces the one Pasife Al closed.
        await RetirePausedAsync(tenantId, connectionId, correlationId, cancellationToken);
        // Registered, but no notification has come yet: the same state the status read gives until the first one.
        return ServiceResult<InstantNotificationView>.Ok(await ViewAsync(connection, subscription, "WAITING", RegisteredMessage(connection.PlatformCode, "WAITING", healthy: true, WebhookPollingPolicy.SafetyNetSeconds / 60), cancellationToken));
    }

    public Task<ServiceResult<InstantNotificationView>> DisableAsync(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken) =>
        DisableAsync(tenantId, connectionId, correlationId, deletedConnection: false, cancellationToken);

    // Bağlantıyı Sil: the one webhook write the external write switches do not stop (see WebhookWritesClosed).
    public Task<ServiceResult<InstantNotificationView>> RemoveForDeletedConnectionAsync(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken) =>
        DisableAsync(tenantId, connectionId, correlationId, deletedConnection: true, cancellationToken);

    private async Task<ServiceResult<InstantNotificationView>> DisableAsync(Guid tenantId, Guid connectionId, string correlationId, bool deletedConnection, CancellationToken cancellationToken)
    {
        var connection = await ConnectionAsync(tenantId, connectionId, cancellationToken);
        if (connection is null) return NotFound();
        var writesClosed = !deletedConnection && WebhookWritesClosed(connection);
        var subscription = await ManagedSubscriptionAsync(tenantId, connectionId, cancellationToken, tracked: true);
        if (subscription is null)
        {
            // A Trendyol webhook Pasife Al set passive is still registered there: closing it (Webhook'u Kapat, Bağlantıyı
            // Sil) removes it at Trendyol and it no longer opens with the connection.
            var passive = connection.PlatformCode == PlatformCodes.Trendyol
                ? await db.WebhookSubscriptions.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Status == PausedStatus && x.ExternalSubscriptionId != null && x.ExternalSubscriptionId != ManualRegistration)
                    .OrderByDescending(x => x.Id).FirstOrDefaultAsync(cancellationToken)
                : null;
            if (passive is not null)
            {
                if (writesClosed) return WritesClosed(connection, "kapatılmadı");
                var removed = await marketplace.DeleteWebhookAsync(Context(tenantId, connectionId, correlationId, "webhook-delete"), passive.ExternalSubscriptionId!, cancellationToken);
                if (!removed.IsSuccess)
                    return ServiceResult<InstantNotificationView>.Fail("WEBHOOK_REMOVAL_FAILED", $"{PlatformName(connection.PlatformCode)} bildirim kaydı silinemedi: {removed.Error!.InlineMessage()}", 502);
                await CloseAsync(passive, "DELETED", cancellationToken);
                await RetirePausedAsync(tenantId, connectionId, correlationId, cancellationToken, deletedConnection);
            }
            // A Shopify webhook Pasife Al closed has no subscription left at Shopify: Webhook'u Kapat retires its kept
            // definition, so it no longer opens again with the connection.
            if (connection.PlatformCode == PlatformCodes.Shopify)
            {
                await RetirePausedAsync(tenantId, connectionId, correlationId, cancellationToken);
                await ResolvePendingAsync(tenantId, ResumePendingKey(connectionId), cancellationToken);
            }
            await ResolvePendingAsync(tenantId, WritesOffPendingKey(connectionId), cancellationToken);
            return ServiceResult<InstantNotificationView>.Ok(await ViewAsync(connection, null, "OFF", null, cancellationToken));
        }
        if (subscription.ExternalSubscriptionId is { } externalId && externalId != ManualRegistration)
        {
            if (writesClosed) return WritesClosed(connection, "kapatılmadı");
            var deleted = await marketplace.DeleteWebhookAsync(Context(tenantId, connectionId, correlationId, "webhook-delete"), externalId, cancellationToken);
            if (!deleted.IsSuccess)
                return ServiceResult<InstantNotificationView>.Fail("WEBHOOK_REMOVAL_FAILED", $"{PlatformName(connection.PlatformCode)} bildirim kaydı silinemedi: {deleted.Error!.InlineMessage()}", 502);
        }
        // Closed by hand while the connection is Pasif (a Pasife Al whose own close failed): it is the webhook the
        // connection had, so it opens again with the connection, as one Pasife Al closed does.
        var paused = connection.Status == "DISABLED" && subscription.ExternalSubscriptionId != ManualRegistration && connection.PlatformCode is PlatformCodes.Trendyol or PlatformCodes.Shopify;
        await CloseAsync(subscription, paused ? PausedStatus : "DELETED", cancellationToken);
        await ResolvePendingAsync(tenantId, PausePendingKey(connectionId), cancellationToken);
        // The webhook is closed (Webhook'u Kapat, Bağlantıyı Sil): the upkeep's "not reactivated, writes off" note has no subject.
        await ResolvePendingAsync(tenantId, WritesOffPendingKey(connectionId), cancellationToken);
        return ServiceResult<InstantNotificationView>.Ok(await ViewAsync(connection, null, "OFF", paused ? PausedMessage(connection) : null, cancellationToken));
    }

    private async Task CloseAsync(WebhookSubscription subscription, string status, CancellationToken cancellationToken)
    {
        subscription.Status = status;
        // A deletion here is the user's Webhook'u Kapat (or Bağlantıyı Sil); a pause keeps the definition to reopen.
        if (status == "DELETED") MarkClosed(subscription, WebhookCloseReasons.Manual);
        subscription.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        // The refusals were the closed definition's: a webhook opened again (with a corrected secret) starts without them.
        var rejectedPrefix = MarketplaceWebhookService.RejectedPrefix(subscription.ConnectionId);
        var now = timeProvider.GetUtcNow();
        await db.OperationalIssues
            .Where(x => x.TenantId == subscription.TenantId && x.Status != IssueStatus.Resolved && x.DedupeKey.StartsWith(rejectedPrefix))
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, IssueStatus.Resolved).SetProperty(x => x.ResolvedAt, now), cancellationToken);
    }

    // Pasife Al closes the connection's webhook at the marketplace (Trendyol, Shopify) with the call Webhook'u Kapat
    // makes, and keeps the closed definition as PAUSED so that activating the connection opens it again. A failure does
    // not stop the deactivation (the receiver refuses a passive connection's deliveries anyway): the returned note says
    // so, and the hourly upkeep tries again. Hepsiburada is registered by hand and stays as it is.
    public async Task<string?> PauseForInactiveConnectionAsync(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken)
    {
        var connection = await ConnectionAsync(tenantId, connectionId, cancellationToken);
        if (connection is null) return null;
        await ResolvePendingAsync(tenantId, ResumePendingKey(connectionId), cancellationToken);
        // A passive connection's webhook is not reactivated by the upkeep at all, so its "writes off" note closes here.
        await ResolvePendingAsync(tenantId, WritesOffPendingKey(connectionId), cancellationToken);
        var subscription = await ManagedSubscriptionAsync(tenantId, connectionId, cancellationToken, tracked: true);
        // An opening that ended unclear (no marketplace id yet) may still be a live webhook at the marketplace: it is not
        // taken as "nothing to close". The record stays pending; the hourly upkeep settles the registration against the
        // marketplace's list and closes what it adopts (audit 14 Nov 2026).
        if (subscription is null && connection.PlatformCode is PlatformCodes.Trendyol or PlatformCodes.Shopify && await HasUnclearRegistrationAsync(tenantId, connectionId, cancellationToken))
        {
            var unclearNote = $"{PlatformName(connection.PlatformCode)} webhook'unun açılışı belirsiz kaldı (pazaryerinin cevabı gelmedi). Panel saatte bir pazaryerindeki kaydı kontrol edip kapatır; bağlantı pasifken gelen bildirimler işlenmez.";
            await NotePendingAsync(tenantId, PausePendingKey(connectionId), "WEBHOOK_PAUSE_PENDING", $"{connection.DisplayName}: {unclearNote}", cancellationToken);
            return unclearNote;
        }
        if (subscription is null || connection.PlatformCode is not (PlatformCodes.Trendyol or PlatformCodes.Shopify or PlatformCodes.Hepsiburada))
        {
            await ResolvePendingAsync(tenantId, PausePendingKey(connectionId), cancellationToken);
            return null;
        }
        if (subscription.ExternalSubscriptionId == ManualRegistration) return HepsiburadaPauseNote;
        var platform = PlatformName(connection.PlatformCode);
        // Written before the marketplace is called (InlineExecutionBudget rule): a request cut off midway (a shutdown, the
        // budget's hard stop, a crash) leaves the close pending for the hourly upkeep instead of a webhook left open on a
        // passive connection with no trace. A close that goes through resolves it below.
        await notes.BeginAsync(tenantId, PausePendingKey(connectionId), "WEBHOOK_PAUSE_PENDING",
            $"{connection.DisplayName}: {platform} webhook'u pasife alınırken kapatılıyor; yarıda kalırsa panel saatte bir yeniden dener.", cancellationToken);
        // Owner, 13 Nov 2026: Trendyol's webhook is set passive (its deactivate service), keeping its id and address for
        // the activation; Shopify has no passive state, so its subscriptions are removed and made again on activation.
        var trendyol = connection.PlatformCode == PlatformCodes.Trendyol;
        // External writes off: nothing goes to the marketplace; the close stays pending (a note the hourly upkeep tries again from).
        if (ClosedSwitch(connection) is { } closedSwitch)
        {
            var closedNote = InstantNotificationTexts.NotPaused(platform, trendyol, closedSwitch);
            await NotePendingAsync(tenantId, PausePendingKey(connectionId), "WEBHOOK_PAUSE_FAILED", $"{connection.DisplayName}: {closedNote}", cancellationToken);
            logger.LogWarning("Order webhook of passive connection {ConnectionId} was not closed at {Platform}: external writes are off", connectionId, connection.PlatformCode);
            return closedNote;
        }
        string? failure;
        try
        {
            var context = Context(tenantId, connectionId, correlationId, "webhook-pause");
            var closed = trendyol
                ? await marketplace.DeactivateWebhookAsync(context, subscription.ExternalSubscriptionId!, cancellationToken)
                : await marketplace.DeleteWebhookAsync(context, subscription.ExternalSubscriptionId!, cancellationToken);
            // A Trendyol webhook that is gone already receives nothing either; the activation makes a new one.
            failure = closed.IsSuccess || trendyol && closed.Error!.Class == AdapterErrorClass.NotFound ? null : closed.Error!.WithoutRetryPromise();
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            failure = $"{platform}'a ulaşılamadı";
        }
        if (failure is not null)
        {
            var note = $"{platform} webhook'u {(trendyol ? "pasife alınamadı" : "kapatılamadı")}. Neden: {failure.TrimEnd('.')}. Bağlantı pasifken gelen bildirimler yine işlenmez; Webhook bölümünden Webhook'u Kapat'a basın, panel de saatte bir yeniden dener.";
            await NotePendingAsync(tenantId, PausePendingKey(connectionId), "WEBHOOK_PAUSE_FAILED", $"{connection.DisplayName}: {note}", cancellationToken);
            logger.LogWarning("Order webhook of passive connection {ConnectionId} could not be closed at {Platform}", connectionId, connection.PlatformCode);
            return note;
        }
        await CloseAsync(subscription, PausedStatus, cancellationToken);
        await ResolvePendingAsync(tenantId, PausePendingKey(connectionId), cancellationToken);
        logger.LogInformation("{Platform} order webhook of connection {ConnectionId} closed while the connection is passive", connection.PlatformCode, connectionId);
        return null;
    }

    // Activating a connection opens the webhook Pasife Al closed, with the call Webhook'u Aç makes (a new address and
    // registration; a Shopify webhook keeps the secret it was signed with). A failure does not stop the activation: the
    // returned note asks for Webhook'u Aç, and the hourly upkeep tries again.
    public async Task<string?> ResumeAfterActivationAsync(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken)
    {
        var connection = await ConnectionAsync(tenantId, connectionId, cancellationToken);
        if (connection is null || connection.Status is not ("ACTIVE" or "VERIFIED")) return null;
        await ResolvePendingAsync(tenantId, PausePendingKey(connectionId), cancellationToken);
        var paused = await db.WebhookSubscriptions.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Status == PausedStatus)
            .OrderByDescending(x => x.Id)
            .FirstOrDefaultAsync(cancellationToken);
        var platform = PlatformName(connection.PlatformCode);
        // A closed webhook to open again: pending before the marketplace is called, so an opening cut off midway is retried
        // hourly (FinishResumeAsync resolves it, ResumeFailedAsync keeps it with the reason).
        if (paused is not null)
            await notes.BeginAsync(tenantId, ResumePendingKey(connectionId), "WEBHOOK_RESUME_PENDING",
                $"{connection.DisplayName}: {platform} webhook'u bağlantı etkinleşirken yeniden açılıyor; yarıda kalırsa panel saatte bir yeniden dener.", cancellationToken);
        string? failure;
        if (paused is null || await ManagedSubscriptionAsync(tenantId, connectionId, cancellationToken) is not null)
        {
            await RetirePausedAsync(tenantId, connectionId, correlationId, cancellationToken);
            // A Shopify registration the panel keeps as open is checked against Shopify's list: Shopify removes a
            // subscription after eight failed deliveries in a row, and one removed altogether is opened anew.
            if (connection.PlatformCode == PlatformCodes.Shopify && await ManagedSubscriptionAsync(tenantId, connectionId, cancellationToken) is { ExternalSubscriptionId: not ManualRegistration } shopify)
            {
                try
                {
                    var check = await EnsureShopifyRegisteredAsync(tenantId, connectionId, shopify.Id, correlationId, cancellationToken);
                    if (check.Outcome == ShopifyRegistrationCheck.WritesClosed)
                    {
                        // The registration is open here: the hourly upkeep (ReactivatePassiveAsync) checks it again, not the resume retry.
                        await FinishResumeAsync(tenantId, connectionId, cancellationToken);
                        return check.Failure;
                    }
                    failure = check.Outcome == ShopifyRegistrationCheck.Failed ? check.Failure : null;
                }
                catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
                {
                    failure = $"{platform}'a ulaşılamadı";
                }
                if (failure is not null) return await ResumeFailedAsync(connection, failure, cancellationToken);
            }
            await FinishResumeAsync(tenantId, connectionId, cancellationToken);
            return null;
        }
        // External writes off: the closed webhook is neither activated nor made anew; the opening stays pending.
        if (WebhookWritesClosed(connection)) return await ResumeFailedAsync(connection, failure: null, cancellationToken);
        // Trendyol: the webhook Pasife Al set passive is activated again (same id and address). One Trendyol no longer has,
        // or that refuses to activate, is removed and a new one is made, as Webhook'u Aç does. A quota wait, a network or
        // server fault leaves the passive webhook as it is: the hourly upkeep activates the same one again.
        if (connection.PlatformCode == PlatformCodes.Trendyol && paused.ExternalSubscriptionId is { } pausedId && pausedId != ManualRegistration)
        {
            var (outcome, reason) = await ActivatePausedTrendyolAsync(connection, paused.Id, pausedId, correlationId, cancellationToken);
            if (outcome == PausedActivation.Activated)
            {
                await FinishResumeAsync(tenantId, connectionId, cancellationToken);
                return null;
            }
            if (outcome == PausedActivation.Later) return await ResumeFailedAsync(connection, reason ?? $"{platform}'a ulaşılamadı", cancellationToken);
        }
        try
        {
            var enabled = await EnableAsync(tenantId, connectionId, correlationId, cancellationToken, PausedClientSecret(paused));
            failure = enabled.Succeeded ? null : enabled.Error!.Message;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            failure = $"{platform}'a ulaşılamadı";
        }
        if (failure is not null) return await ResumeFailedAsync(connection, failure, cancellationToken);
        await FinishResumeAsync(tenantId, connectionId, cancellationToken);
        return null;
    }

    // failure: null when a write switch that is off stopped the opening.
    private async Task<string> ResumeFailedAsync(PlatformConnection connection, string? failure, CancellationToken cancellationToken)
    {
        var note = InstantNotificationTexts.NotResumed(PlatformName(connection.PlatformCode), failure, ClosedSwitch(connection));
        await NotePendingAsync(connection.TenantId, ResumePendingKey(connection.Id), "WEBHOOK_RESUME_FAILED", $"{connection.DisplayName}: {note}", cancellationToken);
        logger.LogWarning("Order webhook of reactivated connection {ConnectionId} could not be opened again at {Platform}", connection.Id, connection.PlatformCode);
        return note;
    }

    internal enum PausedActivation { Activated, Recreate, Later }

    // Whether a failed activation of a passive Trendyol webhook waits for the next try: a quota wait or the panel's own
    // circuit (the request never left), a network or server fault. Only a refusal or a webhook Trendyol no longer has
    // makes a new one; deleting a sound passive webhook for a passing fault left ownerless copies behind.
    internal static bool ActivationRetriesLater(AdapterError? error) =>
        error?.Class is AdapterErrorClass.RateLimit or AdapterErrorClass.TransientNetwork or AdapterErrorClass.Remote5xx;

    // Activates the Trendyol webhook Pasife Al set passive and opens its row again (the same address and credentials).
    // Recreate when Trendyol refuses or no longer has it: that webhook is removed (best effort; RetirePausedAsync tries
    // again once the new one is open, so no passive copy is left counting towards Trendyol's 15) and the caller makes a
    // new one. Later when the failure passes on its own: the row stays PAUSED and the hourly upkeep tries again.
    private async Task<(PausedActivation Outcome, string? Reason)> ActivatePausedTrendyolAsync(PlatformConnection connection, Guid pausedRowId, string externalId, string correlationId, CancellationToken cancellationToken)
    {
        var context = Context(connection.TenantId, connection.Id, correlationId, "webhook-resume");
        AdapterResult<bool> activated;
        try { activated = await marketplace.ActivateWebhookAsync(context, externalId, cancellationToken); }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            activated = AdapterResult<bool>.Failure(new(AdapterErrorClass.TransientNetwork, "WEBHOOK_ACTIVATE_UNREACHABLE", "Trendyol'a ulaşılamadı.", null, null, null));
        }
        if (activated.IsSuccess)
        {
            var row = await db.WebhookSubscriptions.SingleAsync(x => x.TenantId == connection.TenantId && x.Id == pausedRowId, cancellationToken);
            row.Status = "ACTIVE";
            row.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            await RetirePausedAsync(connection.TenantId, connection.Id, correlationId, cancellationToken);
            logger.LogInformation("Trendyol order webhook {WebhookId} of connection {ConnectionId} activated again with the connection", externalId, connection.Id);
            return (PausedActivation.Activated, null);
        }
        if (ActivationRetriesLater(activated.Error))
        {
            logger.LogWarning("Trendyol order webhook {WebhookId} of connection {ConnectionId} did not activate ({Code}); it is tried again hourly", externalId, connection.Id, activated.Error?.Code);
            return (PausedActivation.Later, activated.Error?.SafeMessage);
        }
        logger.LogWarning("Trendyol order webhook {WebhookId} of connection {ConnectionId} did not activate ({Code}); a new one is made", externalId, connection.Id, activated.Error?.Code);
        if (activated.Error?.Class == AdapterErrorClass.NotFound) removedAtMarketplace.Add(externalId);
        else
        {
            try
            {
                var removed = await marketplace.DeleteWebhookAsync(context, externalId, cancellationToken);
                if (removed.IsSuccess) removedAtMarketplace.Add(externalId);
                else logger.LogWarning("Passive Trendyol order webhook {WebhookId} could not be removed: {Code}", externalId, removed.Error?.Code);
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Passive Trendyol order webhook {WebhookId} could not be removed", externalId);
            }
        }
        return (PausedActivation.Recreate, null);
    }

    internal enum ShopifyRegistrationCheck { Unchanged, Restored, Recreated, Failed, WritesClosed }

    // Checks a Shopify registration the panel keeps as open against Shopify's list: missing topics are made again, and
    // one Shopify removed altogether (eight failed deliveries in a row drop a subscription) is closed and opened anew,
    // signed with the secret it had, so the panel never shows as open a registration Shopify no longer has. With the external
    // writes off Shopify's list is only read (CheckShopifyWithWritesClosedAsync), before the panel's own row is touched.
    private async Task<(ShopifyRegistrationCheck Outcome, string? Failure)> EnsureShopifyRegisteredAsync(Guid tenantId, Guid connectionId, Guid subscriptionId, string correlationId, CancellationToken cancellationToken)
    {
        var subscription = await db.WebhookSubscriptions.SingleAsync(x => x.TenantId == tenantId && x.Id == subscriptionId, cancellationToken);
        if (await ConnectionAsync(tenantId, connectionId, cancellationToken) is { } owner && WebhookWritesClosed(owner))
            return await CheckShopifyWithWritesClosedAsync(owner, subscription, correlationId, cancellationToken);
        var restored = await marketplace.RestoreMissingWebhooksAsync(Context(tenantId, connectionId, correlationId, "webhook-check"), subscription.ExternalSubscriptionId!, cancellationToken);
        if (restored.IsSuccess)
        {
            // Closed only now, as Trendyol's: a restore that failed keeps the note, with the marketplace's reason, until a pass goes through.
            await ResolvePendingAsync(tenantId, WritesOffPendingKey(connectionId), cancellationToken);
            if (restored.Value is not { } ids) return (ShopifyRegistrationCheck.Unchanged, null);
            subscription.ExternalSubscriptionId = ids;
            subscription.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            logger.LogInformation("Shopify order webhooks of connection {ConnectionId} were restored", connectionId);
            return (ShopifyRegistrationCheck.Restored, null);
        }
        if (restored.Error!.Code != MarketplaceHub.Infrastructure.Adapters.Shopify.ShopifyHttpClient.WebhooksRemovedCode)
        {
            await notes.NotRestoredAsync(tenantId, connectionId, "Shopify", restored.Error.SafeMessage, cancellationToken);
            return (ShopifyRegistrationCheck.Failed, restored.Error.SafeMessage);
        }
        var secret = PausedClientSecret(subscription);
        // Closed as PAUSED, not DELETED: should the new opening fail (a quota wait, a refused request), the definition and
        // its secret stay for the hourly retry, which opens it again, instead of the webhook being silently gone.
        await CloseAsync(subscription, PausedStatus, cancellationToken);
        var enabled = await EnableAsync(tenantId, connectionId, correlationId, cancellationToken, secret);
        // Opened, the note has no subject; not opened, the resume note below says why and the hourly retry works from it.
        await ResolvePendingAsync(tenantId, WritesOffPendingKey(connectionId), cancellationToken);
        if (!enabled.Succeeded)
        {
            if (await ConnectionAsync(tenantId, connectionId, cancellationToken) is { } connection)
                await ResumeFailedAsync(connection, enabled.Error!.Message, cancellationToken);
            return (ShopifyRegistrationCheck.Failed, enabled.Error!.Message);
        }
        logger.LogInformation("Shopify had removed every order webhook of connection {ConnectionId}; they were made again", connectionId);
        return (ShopifyRegistrationCheck.Recreated, null);
    }

    // Reads Shopify's list and compares it with the panel's registration without changing anything there. Nothing to make: a
    // subscription already at the address is adopted (not a write, as in SettleRegistrationAsync) and the note closes. Something
    // missing: said on the connection, and the hourly upkeep makes it once the switches are on.
    private async Task<(ShopifyRegistrationCheck Outcome, string? Failure)> CheckShopifyWithWritesClosedAsync(PlatformConnection connection, WebhookSubscription subscription, string correlationId, CancellationToken cancellationToken)
    {
        var listed = await marketplace.ListWebhooksAsync(Context(connection.TenantId, connection.Id, correlationId, "webhook-check"), cancellationToken);
        if (!listed.IsSuccess) return (ShopifyRegistrationCheck.Failed, listed.Error!.SafeMessage);
        var plan = MarketplaceHub.Infrastructure.Adapters.Shopify.ShopifyHttpClient.PlanWebhookRestore(subscription.ExternalSubscriptionId!, listed.Value!);
        if (plan.Url is null || plan.MissingTopics.Count > 0)
        {
            var note = InstantNotificationTexts.NotReopened(PlatformName(connection.PlatformCode), missing: plan.Url is null, retried: true, ClosedSwitch(connection)!);
            await NotePendingAsync(connection.TenantId, WritesOffPendingKey(connection.Id), WritesClosedCode, $"{connection.DisplayName}: {note}", cancellationToken);
            logger.LogWarning("Shopify order webhooks of connection {ConnectionId} are missing and were not made again: external writes are off", connection.Id);
            return (ShopifyRegistrationCheck.WritesClosed, note);
        }
        await ResolvePendingAsync(connection.TenantId, WritesOffPendingKey(connection.Id), cancellationToken);
        if (!plan.Changed) return (ShopifyRegistrationCheck.Unchanged, null);
        subscription.ExternalSubscriptionId = string.Join(MarketplaceHub.Infrastructure.Adapters.Shopify.ShopifyHttpClient.WebhookIdSeparator, plan.KeptIds);
        subscription.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        return (ShopifyRegistrationCheck.Restored, null);
    }

    // The hourly retry of a close (Pasife Al) or an opening (activation) that failed, while the connection is still in
    // the state that asked for it; a connection that has changed state since closes the record.
    public async Task<int> RetryConnectionWebhooksAsync(CancellationToken cancellationToken)
    {
        await ResolveQuietCallsRejectedAsync(cancellationToken);
        var pending = await db.OperationalIssues.AcrossTenants("OperationalIssue@InstantNotificationService.RetryConnectionWebhooksAsync").AsNoTracking().OfOpenTenants(db)
            .Where(x => x.TenantId != null && x.Status != IssueStatus.Resolved && (x.DedupeKey.StartsWith(PausePendingPrefix) || x.DedupeKey.StartsWith(ResumePendingPrefix)))
            .Select(x => new { TenantId = x.TenantId!.Value, x.DedupeKey })
            .ToListAsync(cancellationToken);
        var done = 0;
        foreach (var item in pending)
        {
            using var part = db.ServeTenant(item.TenantId);
            var pause = item.DedupeKey.StartsWith(PausePendingPrefix, StringComparison.Ordinal);
            if (!Guid.TryParseExact(item.DedupeKey[(pause ? PausePendingPrefix : ResumePendingPrefix).Length..], "N", out var connectionId)) continue;
            try
            {
                db.ChangeTracker.Clear();
                var connection = await ConnectionAsync(item.TenantId, connectionId, cancellationToken);
                var stillAsked = connection is not null && (pause ? connection.Status == "DISABLED" : connection.Status is "ACTIVE" or "VERIFIED");
                if (!stillAsked)
                {
                    await ResolvePendingAsync(item.TenantId, item.DedupeKey, cancellationToken);
                    continue;
                }
                var correlationId = $"webhook-upkeep:{connectionId:N}";
                var note = pause
                    ? await PauseForInactiveConnectionAsync(item.TenantId, connectionId, correlationId, cancellationToken)
                    : await ResumeAfterActivationAsync(item.TenantId, connectionId, correlationId, cancellationToken);
                if (note is null) done++;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "Webhook retry of connection {ConnectionId} failed", connectionId);
            }
        }
        // Registrations whose opening ended unclear (a timeout or server fault) and that are old enough not to be in
        // flight: the marketplace's list decides whether they are adopted or removed.
        db.ChangeTracker.Clear();
        var unclearConnections = await (from subscription in db.WebhookSubscriptions.AcrossTenants("WebhookSubscription@InstantNotificationService.RetryConnectionWebhooksAsync").AsNoTracking().OfOpenTenants(db)
                                        join connection in db.PlatformConnections.AsNoTracking() on new { subscription.TenantId, subscription.ConnectionId } equals new { connection.TenantId, ConnectionId = connection.Id }
                                        where subscription.Status == "ACTIVE" && subscription.ExternalSubscriptionId == null && (connection.PlatformCode == PlatformCodes.Trendyol || connection.PlatformCode == PlatformCodes.Shopify)
                                        select connection).Distinct().ToListAsync(cancellationToken);
        foreach (var connection in unclearConnections)
        {
            using var part = db.ServeTenant(connection.TenantId);
            try
            {
                db.ChangeTracker.Clear();
                var settled = await SettlePendingRegistrationsAsync(connection, PendingRegistrationGrace, $"webhook-upkeep:{connection.Id:N}", cancellationToken);
                done += settled;
                // A registration adopted for a passive connection is not left open there: it is closed as Pasife Al does
                // (a failure keeps the pause pending for the next hour).
                if (settled > 0 && connection.Status is not ("ACTIVE" or "VERIFIED"))
                {
                    db.ChangeTracker.Clear();
                    await PauseForInactiveConnectionAsync(connection.TenantId, connection.Id, $"webhook-upkeep:{connection.Id:N}", cancellationToken);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "Unclear webhook registration of connection {ConnectionId} could not be settled", connection.Id);
            }
        }
        return done;
    }

    private Task<bool> HasUnclearRegistrationAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        db.WebhookSubscriptions.AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Status == "ACTIVE" && x.ExternalSubscriptionId == null, cancellationToken);

    // An opening younger than this may still be waiting for the marketplace's answer; the hourly upkeep leaves it alone.
    internal static readonly TimeSpan PendingRegistrationGrace = TimeSpan.FromMinutes(5);

    internal enum RegistrationSettlement { Adopted, Absent, Unknown }

    // The connection's registrations left without a marketplace id (their opening ended unclear), older than the grace,
    // settled against the marketplace's list. Returns how many were adopted or removed.
    private async Task<int> SettlePendingRegistrationsAsync(PlatformConnection connection, TimeSpan grace, string correlationId, CancellationToken cancellationToken)
    {
        var cutoff = timeProvider.GetUtcNow() - grace;
        var unclear = (await db.WebhookSubscriptions
                .Where(x => x.TenantId == connection.TenantId && x.ConnectionId == connection.Id && x.Status == "ACTIVE" && x.ExternalSubscriptionId == null)
                .ToListAsync(cancellationToken))
            .Where(x => PreparedAt(x.Id) <= cutoff)
            .OrderByDescending(x => x.Id)
            .ToList();
        var settled = 0;
        foreach (var subscription in unclear)
            if (await SettleRegistrationAsync(connection, subscription, correlationId, cancellationToken) != RegistrationSettlement.Unknown) settled++;
        return settled;
    }

    // Reads the marketplace's webhooks and finds the ones pointing at this subscription's address (its route token). A
    // complete registration is adopted (Trendyol: one webhook; Shopify: one subscription for every topic) and any further
    // copy removed; an incomplete Shopify set is removed with the row; none found removes the row. Unknown when the
    // list (or a removal) could not be read: the row stays for the next try.
    private async Task<RegistrationSettlement> SettleRegistrationAsync(PlatformConnection connection, WebhookSubscription subscription, string correlationId, CancellationToken cancellationToken)
    {
        var context = Context(connection.TenantId, connection.Id, correlationId, "webhook-settle");
        var listed = await marketplace.ListWebhooksAsync(context, cancellationToken);
        if (!listed.IsSuccess) return RegistrationSettlement.Unknown;
        var ours = listed.Value!.Where(webhook => RouteTokenHashOf(webhook.Url) is { } hash && hash == subscription.RouteTokenHash).ToList();
        var adopted = AdoptableIds(connection.PlatformCode, ours);
        var adoptedIds = adopted?.Split(MarketplaceHub.Infrastructure.Adapters.Shopify.ShopifyHttpClient.WebhookIdSeparator) ?? [];
        // External writes off: a further copy is left where it is (the reading and the adoption are not writes).
        var writesClosed = WebhookWritesClosed(connection);
        foreach (var extra in ours.Where(webhook => !adoptedIds.Contains(webhook.Id, StringComparer.Ordinal)))
        {
            if (writesClosed)
            {
                logger.LogWarning("Further {Platform} order webhook {WebhookId} of connection {ConnectionId} was not removed: external writes are off", connection.PlatformCode, extra.Id, connection.Id);
                if (adopted is null) return RegistrationSettlement.Unknown;
                continue;
            }
            var removed = await marketplace.DeleteWebhookAsync(context, extra.Id, cancellationToken);
            if (!removed.IsSuccess && adopted is null) return RegistrationSettlement.Unknown;
        }
        if (adopted is not null)
        {
            subscription.ExternalSubscriptionId = adopted;
            subscription.VerifiedAt = timeProvider.GetUtcNow();
            subscription.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            logger.LogInformation("{Platform} order webhook {WebhookId} of an unclear opening was adopted for connection {ConnectionId}", connection.PlatformCode, adopted, connection.Id);
            return RegistrationSettlement.Adopted;
        }
        db.WebhookSubscriptions.Remove(subscription);
        await db.SaveChangesAsync(cancellationToken);
        return RegistrationSettlement.Absent;
    }

    // Trendyol keeps one webhook per registration; Shopify one subscription per topic, all of which must be there.
    internal static string? AdoptableIds(string platformCode, IReadOnlyList<RemoteWebhook> ours)
    {
        if (ours.Count == 0) return null;
        if (platformCode != PlatformCodes.Shopify) return ours[0].Id;
        var byTopic = MarketplaceHub.Infrastructure.Adapters.Shopify.ShopifyHttpClient.WebhookTopics
            .Select(topic => ours.FirstOrDefault(webhook => string.Equals(webhook.Topic, topic, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        return byTopic.All(webhook => webhook is not null)
            ? string.Join(MarketplaceHub.Infrastructure.Adapters.Shopify.ShopifyHttpClient.WebhookIdSeparator, byTopic.Select(webhook => webhook!.Id))
            : null;
    }

    // The hash of the route token in a receiving address (…/api/v1/hooks/{connection}/{token}), or null for any other URL.
    internal string? RouteTokenHashOf(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var hooks = Array.FindIndex(segments, segment => string.Equals(segment, "hooks", StringComparison.OrdinalIgnoreCase));
        return hooks < 0 || hooks + 2 >= segments.Length ? null : tokenHasher.Hash(Uri.UnescapeDataString(segments[hooks + 2]));
    }

    // The write rule of every marketplace, for the webhooks of Trendyol (owner decision, 11 Dec 2026) and Shopify: every call
    // that creates, activates, sets passive or removes a webhook obeys the
    // external write switches (FeatureFlags:ExternalWrites and the connection's own ExternalWritesEnabled), like every other
    // marketplace write: with either off no such call goes to the marketplace. The user's buttons are refused with
    // EXTERNAL_WRITES_DISABLED; the automatic paths (Pasife Al and activation, the hourly upkeep and reactivation) leave a
    // note on the connection that says why and are tried again hourly. Only the switches count, not the connection's status
    // (Pasife Al closes the webhook of a connection just set passive). Reading the marketplace's list and receiving notifications
    // are not writes and are not gated.
    // The one exception is Bağlantıyı Sil (RemoveForDeletedConnectionAsync): the deleted connection's webhook is removed at
    // the marketplace with the switches off too, or it would go on calling an address no connection owns. Hepsiburada's webhook
    // is registered by hand and never reaches this check.
    internal bool WebhookWritesClosed(PlatformConnection? connection) => ClosedSwitch(connection) is not null;

    // The switch that is off, as the texts name it, or null with both on. The server's comes first: while it is off the
    // connection's own cannot be turned on in Entegrasyonlar.
    private string? ClosedSwitch(PlatformConnection? connection) =>
        connection is null ? null
        : !MarketplaceHub.Infrastructure.Adapters.ExternalWriteGate.GlobalWritesEnabled(configuration) ? InstantNotificationTexts.ServerSwitch
        : MarketplaceHub.Infrastructure.Adapters.ExternalWriteGate.ConnectionWritesEnabled(connection.SettingsJson) ? null : InstantNotificationTexts.ConnectionSwitch;

    internal const string WritesClosedCode = "EXTERNAL_WRITES_DISABLED";
    internal const string WritesOffPendingPrefix = "webhook-writes-off:";
    internal static string WritesOffPendingKey(Guid connectionId) => $"{WritesOffPendingPrefix}{connectionId:N}";

    // action: what did not happen at the marketplace ("açılmadı", "kapatılmadı").
    private ServiceResult<InstantNotificationView> WritesClosed(PlatformConnection connection, string action) =>
        ServiceResult<InstantNotificationView>.Fail(WritesClosedCode, InstantNotificationTexts.Refused(PlatformName(connection.PlatformCode), action, ClosedSwitch(connection)!), 422);

    internal const string PausedStatus = "PAUSED";
    // The marketplace calls a definition the panel has closed (its calls are refused).
    internal const string CalledWhileOffState = "CALLED_WHILE_OFF";
    internal const string PausePendingPrefix = "webhook-pause:";
    internal const string ResumePendingPrefix = "webhook-resume:";
    internal static string PausePendingKey(Guid connectionId) => $"{PausePendingPrefix}{connectionId:N}";
    internal static string ResumePendingKey(Guid connectionId) => $"{ResumePendingPrefix}{connectionId:N}";
    internal const string HepsiburadaPauseNote = "Hepsiburada webhook'u elle tanımlandığı için kapatılmadı. Bağlantı pasifken gelen bildirimler işlenmez; bağlantı etkinleşince yeniden alınır.";

    private string PausedMessage(PlatformConnection connection) =>
        InstantNotificationTexts.Paused(PlatformName(connection.PlatformCode), connection.Status is "ACTIVE" or "VERIFIED", ClosedSwitch(connection));

    // Retires the definitions Pasife Al closed once another webhook is open. A Trendyol one is still registered there
    // (passive): it is removed at Trendyol first (a 404 counts as removed), so no ownerless passive webhook is left
    // counting towards Trendyol's 15. One that cannot be removed stays PAUSED with a pending record, and the hourly
    // upkeep removes it later. Shopify removed its subscriptions on Pasife Al, so its rows only close here.
    // deletedConnection: Bağlantıyı Sil, which removes them with the external write switches off too.
    private async Task RetirePausedAsync(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken, bool deletedConnection = false)
    {
        var rows = await db.WebhookSubscriptions.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Status == PausedStatus).ToListAsync(cancellationToken);
        if (rows.Count == 0) return;
        var connection = await ConnectionAsync(tenantId, connectionId, cancellationToken);
        var writesClosed = !deletedConnection && WebhookWritesClosed(connection);
        var left = 0;
        foreach (var row in rows)
        {
            if (connection?.PlatformCode == PlatformCodes.Trendyol && row.ExternalSubscriptionId is { } externalId && externalId != ManualRegistration && !removedAtMarketplace.Contains(externalId))
            {
                bool removed;
                if (writesClosed) removed = false;
                else
                {
                    try { removed = (await marketplace.DeleteWebhookAsync(Context(tenantId, connectionId, correlationId, "webhook-delete"), externalId, cancellationToken)).IsSuccess; }
                    catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested) { removed = false; }
                }
                if (!removed)
                {
                    left++;
                    logger.LogWarning("Passive Trendyol order webhook {WebhookId} of connection {ConnectionId} could not be removed ({Reason}); it is tried again hourly",
                        externalId, connectionId, writesClosed ? "external writes are off" : "the call failed");
                    continue;
                }
            }
            row.Status = "DELETED";
            MarkClosed(row, WebhookCloseReasons.Retired);
            row.BumpVersion();
        }
        await db.SaveChangesAsync(cancellationToken);
        if (left > 0 && connection is { Status: "ACTIVE" or "VERIFIED" })
            await NotePendingAsync(tenantId, ResumePendingKey(connectionId), "WEBHOOK_PASSIVE_LEFT", writesClosed
                ? $"{connection.DisplayName}: Trendyol'daki eski pasif webhook kaydı, bağlantıda dış yazma kapalı olduğu için silinmedi; dış yazma açılınca panel saatte bir yeniden dener."
                : $"{connection.DisplayName}: Trendyol'daki eski pasif webhook kaydı silinemedi; panel saatte bir yeniden dener. Yeni webhook açık, siparişler gelir.", cancellationToken);
    }

    // The end of a resume: the pending record closes unless a passive definition is still left to remove.
    private async Task FinishResumeAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        if (await db.WebhookSubscriptions.AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Status == PausedStatus, cancellationToken)) return;
        await ResolvePendingAsync(tenantId, ResumePendingKey(connectionId), cancellationToken);
    }

    // The Shopify app secret a paused webhook was signed with, so the reopened one verifies the same way.
    private string? PausedClientSecret(WebhookSubscription paused)
    {
        if (paused.AuthenticationType != "HMAC_SHA256") return null;
        try { return JsonSerializer.Deserialize<VerifierPayload>(BoundSecret.UnprotectForConnection(protector, paused.TenantId, paused.ConnectionId, paused.ProtectedVerifierSecret))?.ClientSecret; }
        catch (Exception exception) when (exception is CryptographicException or JsonException) { return null; }
    }

    private readonly WebhookPendingNotes notes = new(db, timeProvider);
    private Task<int> ResolvePendingAsync(Guid tenantId, string key, CancellationToken cancellationToken) => notes.ResolveAsync(tenantId, key, cancellationToken);

    private Task NotePendingAsync(Guid tenantId, string key, string code, string summary, CancellationToken cancellationToken) => notes.NoteAsync(tenantId, key, code, summary, cancellationToken);

    public async Task<int> ReactivatePassiveAsync(CancellationToken cancellationToken)
    {
        var subscriptions = await (from subscription in db.WebhookSubscriptions.AcrossTenants("WebhookSubscription@InstantNotificationService.ReactivatePassiveAsync").AsNoTracking().OfOpenTenants(db)
                                   join connection in db.PlatformConnections.AcrossTenants("PlatformConnection@InstantNotificationService.ReactivatePassiveAsync").AsNoTracking() on subscription.ConnectionId equals connection.Id
                                   where subscription.Status == "ACTIVE" && subscription.ExternalSubscriptionId != null && subscription.ExternalSubscriptionId != ManualRegistration
                                       && (connection.PlatformCode == PlatformCodes.Trendyol || connection.PlatformCode == PlatformCodes.Shopify) && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")
                                   select new { subscription.Id, subscription.TenantId, subscription.ConnectionId, subscription.ExternalSubscriptionId, Connection = connection })
            .ToListAsync(cancellationToken);
        var reactivated = 0;
        foreach (var subscription in subscriptions)
        {
            using var part = db.ServeTenant(subscription.TenantId);
            // One connection's fault (a database error, an unreachable marketplace) does not end the pass for the others,
            // nor the pending webhook retries that run after it in the same hourly step.
            try
            {
                var context = Context(subscription.TenantId, subscription.ConnectionId, $"webhook-upkeep:{subscription.ConnectionId:N}", "webhook-upkeep");
                if (subscription.Connection.PlatformCode == PlatformCodes.Shopify)
                {
                    // Shopify drops subscriptions after repeated failures (8 in a row): the dropped topics are made again, and
                    // a registration Shopify removed altogether is opened anew instead of being taken for live.
                    db.ChangeTracker.Clear();
                    if (!await StillOpenAsync(subscription.TenantId, subscription.ConnectionId, subscription.Id, cancellationToken)) continue;
                    var check = await EnsureShopifyRegisteredAsync(subscription.TenantId, subscription.ConnectionId, subscription.Id, $"webhook-upkeep:{subscription.ConnectionId:N}", cancellationToken);
                    if (check.Outcome is ShopifyRegistrationCheck.Restored or ShopifyRegistrationCheck.Recreated) reactivated++;
                    // Writes off (WritesClosed): the check has left its note.
                    else if (check.Outcome == ShopifyRegistrationCheck.Failed)
                        logger.LogWarning("Shopify order webhooks of connection {ConnectionId} could not be restored: {Reason}", subscription.ConnectionId, check.Failure);
                    continue;
                }
                var remote = await marketplace.ListWebhooksAsync(context, cancellationToken);
                if (!remote.IsSuccess)
                {
                    if (!WebhookWritesClosed(subscription.Connection)) await notes.NotRestoredAsync(subscription.TenantId, subscription.ConnectionId, "Trendyol", remote.Error?.SafeMessage, cancellationToken);
                    continue;
                }
                var match = remote.Value!.FirstOrDefault(webhook => webhook.Id == subscription.ExternalSubscriptionId);
                if (match is null || match.Status == "ACTIVE")
                {
                    var gone = match is null && await StillOpenAsync(subscription.TenantId, subscription.ConnectionId, subscription.Id, cancellationToken);
                    await notes.ListedAsync(subscription.Connection, gone, ClosedSwitch(subscription.Connection), cancellationToken);
                    continue;
                }
                // Read again right before activating: a Pasife Al made while this pass ran has set the webhook passive on
                // purpose, and activating it would undo that.
                if (!await StillOpenAsync(subscription.TenantId, subscription.ConnectionId, subscription.Id, cancellationToken)) continue;
                // External writes off: not activated, and said so (a note on the connection, open until a later pass finds the
                // webhook active again or activates it), never skipped without a trace.
                if (ClosedSwitch(subscription.Connection) is { } closedSwitch)
                {
                    await NotePendingAsync(subscription.TenantId, WritesOffPendingKey(subscription.ConnectionId), WritesClosedCode,
                        $"{subscription.Connection.DisplayName}: {InstantNotificationTexts.NotReopened("Trendyol", missing: false, retried: true, closedSwitch)}",
                        cancellationToken);
                    logger.LogWarning("Trendyol order webhook {WebhookId} is passive and was not reactivated: external writes are off", subscription.ExternalSubscriptionId);
                    continue;
                }
                var activated = await marketplace.ActivateWebhookAsync(context, subscription.ExternalSubscriptionId!, cancellationToken);
                if (activated.IsSuccess)
                {
                    await ResolvePendingAsync(subscription.TenantId, WritesOffPendingKey(subscription.ConnectionId), cancellationToken);
                    reactivated++;
                    logger.LogInformation("Trendyol order webhook {WebhookId} was passive and has been reactivated", subscription.ExternalSubscriptionId);
                }
                else
                {
                    await notes.NotRestoredAsync(subscription.TenantId, subscription.ConnectionId, "Trendyol", activated.Error?.SafeMessage, cancellationToken);
                    logger.LogWarning("Trendyol order webhook {WebhookId} could not be reactivated: {Code}", subscription.ExternalSubscriptionId, activated.Error?.Code);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "Webhook upkeep of connection {ConnectionId} failed", subscription.ConnectionId);
                if (!WebhookWritesClosed(subscription.Connection)) await notes.CheckFailedAsync(subscription.Connection, cancellationToken);
            }
        }
        return reactivated;
    }

    // The registration is still open and its connection still reads (no Pasife Al since the upkeep listed it).
    private Task<bool> StillOpenAsync(Guid tenantId, Guid connectionId, Guid subscriptionId, CancellationToken cancellationToken) =>
        (from subscription in db.WebhookSubscriptions.AsNoTracking()
         join connection in db.PlatformConnections.AsNoTracking() on subscription.ConnectionId equals connection.Id
         where subscription.TenantId == tenantId && subscription.Id == subscriptionId && subscription.ConnectionId == connectionId && subscription.Status == "ACTIVE"
             && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")
         select subscription.Id).AnyAsync(cancellationToken);

    // Trendyol keeps one webhook; Shopify one subscription per topic, all of which must be listed.
    internal static string RemoteState(string externalId, IReadOnlyList<RemoteWebhook> remote)
    {
        var ids = externalId.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var listed = remote.Where(webhook => ids.Contains(webhook.Id, StringComparer.Ordinal)).ToList();
        if (listed.Count == 0) return "MISSING";
        return listed.Count < ids.Length || listed.Any(webhook => webhook.Status != "ACTIVE") ? "PASSIVE" : "ACTIVE";
    }

    private static string PlatformName(string platformCode) => platformCode is PlatformCodes.Shopify or PlatformCodes.Hepsiburada ? MarketplaceDisplayNames.Of(platformCode)! : "Trendyol";

    // The receiving address must be HTTPS and, for Trendyol, must not name Trendyol, Dolap or localhost.
    internal string? PublicBaseUrl()
    {
        var configured = configuration["Marketplace:PublicBaseUrl"]?.Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(configured) || !Uri.TryCreate(configured, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return null;
        return ForbiddenUrlParts.Any(part => configured.Contains(part, StringComparison.OrdinalIgnoreCase)) ? null : configured;
    }

    private async Task<InstantNotificationView> ViewAsync(PlatformConnection connection, WebhookSubscription? subscription, string state, string? message, CancellationToken cancellationToken)
    {
        var since = timeProvider.GetUtcNow().AddHours(-24);
        var ingestType = MarketplaceJobTypes.ForPlatform(connection.PlatformCode, MarketplaceJobTypes.WebhookIngest);
        var received = subscription is null ? 0 : await db.IntegrationJobs.AsNoTracking()
            .CountAsync(job => job.TenantId == connection.TenantId && job.ConnectionId == connection.Id && job.JobType == ingestType && job.CreatedAt >= since, cancellationToken);
        // The route token is a secret; the page shows only where notifications arrive.
        var endpoint = PublicBaseUrl() is { } baseUrl ? $"{baseUrl}/api/v1/hooks/{subscription?.RoutePublicId ?? connection.PublicId:D}/…" : null;
        // The last delivery the receiver turned away (MarketplaceWebhookService): it tells a marketplace that calls
        // and is refused from one that never calls.
        // A Hepsiburada definition is never verified by a call; it was opened when it was prepared.
        var manual = subscription?.ExternalSubscriptionId == ManualRegistration;
        var registeredAt = subscription?.VerifiedAt ?? (manual ? PreparedAt(subscription!.Id) : null);
        // A refusal from before the current subscription was opened belongs to the one it replaced (for example a
        // Shopify webhook reopened with another key): it is not shown against the new one.
        var rejectedPrefix = MarketplaceWebhookService.RejectedPrefix(connection.Id);
        var rejected = await db.OperationalIssues.AsNoTracking()
            .Where(x => x.TenantId == connection.TenantId && x.DedupeKey.StartsWith(rejectedPrefix) && x.Status == IssueStatus.Open
                && (registeredAt == null || x.LastSeenAt >= registeredAt))
            .OrderByDescending(x => x.LastSeenAt)
            .Select(x => new { x.LastSeenAt, x.Summary })
            .FirstOrDefaultAsync(cancellationToken);
        var previous = connection.PlatformCode == PlatformCodes.Hepsiburada && subscription?.LastReceivedAt is null
            ? await PreviousDefinitionAsync(connection.TenantId, connection.Id, subscription, tracked: false, cancellationToken)
            : null;
        var adoptable = connection.PlatformCode == PlatformCodes.Hepsiburada && subscription?.LastReceivedAt is null && connection.Status is "ACTIVE" or "VERIFIED"
            ? await AdoptableDefinitionAsync(connection, cancellationToken)
            : null;
        return new(state, endpoint, registeredAt, subscription?.LastReceivedAt, received, message, LastRejectedAt: rejected?.LastSeenAt, LastRejectedReason: rejected?.Summary,
            RouteOnly: connection.PlatformCode == PlatformCodes.Shopify && subscription?.AuthenticationType == "ROUTE_TOKEN",
            PreviousPreparedAt: previous is null ? null : PreparedAt(previous.Id),
            PreviousLastReceivedAt: previous?.LastReceivedAt,
            PreviousLastRefusedAt: previous?.LastRefusedAt,
            PreviousClosedByHandAt: previous?.ClosedReason == WebhookCloseReasons.Manual ? previous.ClosedAt : null,
            AdoptableFrom: adoptable is null ? null : new(adoptable.Value.Source.DisplayName, adoptable.Value.Source.Environment == "PRODUCTION" ? "Canlı" : "Test (SIT)", PreparedAt(adoptable.Value.Subscription.Id)));
    }

    public async Task<ServiceResult<InstantNotificationView>> RestorePreviousAsync(Guid tenantId, Guid connectionId, DateTimeOffset? expectedPreparedAt, string correlationId, CancellationToken cancellationToken)
    {
        var connection = await ConnectionAsync(tenantId, connectionId, cancellationToken);
        if (connection is null) return NotFound();
        if (connection.PlatformCode != PlatformCodes.Hepsiburada)
            return ServiceResult<InstantNotificationView>.Fail("INSTANT_NOTIFICATIONS_RESTORE_UNSUPPORTED", "Önceki tanım yalnız Hepsiburada için geri yüklenir.", 422);
        if (connection.Status is not ("ACTIVE" or "VERIFIED"))
            return ServiceResult<InstantNotificationView>.Fail("CONNECTION_INACTIVE", "Bağlantı pasif olduğu için webhook tanımı geri yüklenemez.", 422);
        var current = await ManagedSubscriptionAsync(tenantId, connectionId, cancellationToken, tracked: true);
        // A definition Hepsiburada already delivers to is the one it has; it is not swapped for an older one.
        if (current?.LastReceivedAt is not null)
            return ServiceResult<InstantNotificationView>.Fail("WEBHOOK_IN_USE", "Şu anki tanıma Hepsiburada'dan bildirim geliyor; önceki tanım geri yüklenmez.", 409);
        var previous = await PreviousDefinitionAsync(tenantId, connectionId, current, tracked: true, cancellationToken);
        if (previous is null)
            return ServiceResult<InstantNotificationView>.Fail("WEBHOOK_PREVIOUS_MISSING", "Geri yüklenecek önceki bir Hepsiburada tanımı yok.", 404);
        // The choice is made again at the click and may differ from the one the panel showed (a call to another closed
        // address, a definition closed meanwhile): only the definition the user saw is restored.
        if (expectedPreparedAt is not { } expected || PreparedAt(previous.Id).ToUnixTimeMilliseconds() != expected.ToUnixTimeMilliseconds())
            return ServiceResult<InstantNotificationView>.Fail(PreviousChangedCode, "Öneri Değişti, Yeniden Bakın: geri yüklenecek tanım ekranda gösterilenden farklı.", 409);
        if (current is not null)
        {
            current.Status = "DELETED";
            MarkClosed(current, WebhookCloseReasons.RestoredOver);
            current.BumpVersion();
        }
        previous.Status = "ACTIVE";
        previous.ClosedReason = null;
        previous.ClosedAt = null;
        previous.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        // The definition the marketplace was calling while closed may be the one back: the warning closes, and a call that
        // is still refused opens it again within a minute.
        await ResolveCallsRejectedAsync(tenantId, connectionId, cancellationToken);
        logger.LogInformation("Hepsiburada webhook definition {SubscriptionId} restored for connection {ConnectionId}", previous.Id, connectionId);
        return await StatusAsync(tenantId, connectionId, correlationId, cancellationToken);
    }

    public async Task<ServiceResult<InstantNotificationView>> AdoptFromInactiveAsync(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken)
    {
        var connection = await ConnectionAsync(tenantId, connectionId, cancellationToken);
        if (connection is null) return NotFound();
        if (connection.PlatformCode != PlatformCodes.Hepsiburada)
            return ServiceResult<InstantNotificationView>.Fail("INSTANT_NOTIFICATIONS_ADOPT_UNSUPPORTED", "Başka bağlantının tanımı yalnız Hepsiburada için taşınır.", 422);
        if (connection.Status is not ("ACTIVE" or "VERIFIED"))
            return ServiceResult<InstantNotificationView>.Fail("CONNECTION_INACTIVE", "Bağlantı pasif olduğu için webhook tanımı taşınamaz.", 422);
        var current = await ManagedSubscriptionAsync(tenantId, connectionId, cancellationToken, tracked: true);
        if (current?.LastReceivedAt is not null)
            return ServiceResult<InstantNotificationView>.Fail("WEBHOOK_IN_USE", "Şu anki tanıma Hepsiburada'dan bildirim geliyor; başka tanım taşınmaz.", 409);
        if (await AdoptableDefinitionAsync(connection, cancellationToken) is not { } adoptable)
            return ServiceResult<InstantNotificationView>.Fail("WEBHOOK_ADOPTABLE_MISSING", "Taşınacak bir Hepsiburada tanımı yok: pasif bir Hepsiburada bağlantısında açık tanım bulunamadı.", 404);
        // Read again on its own to be tracked: the query that found it is a no-tracking one.
        var source = adoptable.Source;
        var moved = await db.WebhookSubscriptions.SingleAsync(x => x.TenantId == tenantId && x.Id == adoptable.Subscription.Id, cancellationToken);
        string verifier;
        try { verifier = BoundSecret.UnprotectForConnection(protector, tenantId, source.Id, moved.ProtectedVerifierSecret); }
        catch (CryptographicException) { return ServiceResult<InstantNotificationView>.Fail("WEBHOOK_SECRET_UNREADABLE", "Tanımın şifresi okunamadı; taşınamaz.", 422); }
        if (current is not null)
        {
            current.Status = "DELETED";
            MarkClosed(current, WebhookCloseReasons.Replaced);
            current.BumpVersion();
        }
        // The address keeps the other connection's public id; the password is protected again for this connection, and
        // what that connection received (test deliveries) is not counted here.
        moved.RoutePublicId ??= source.PublicId;
        moved.ConnectionId = connectionId;
        moved.ProtectedVerifierSecret = BoundSecret.ProtectForConnection(protector, tenantId, connectionId, verifier);
        moved.LastReceivedAt = null;
        moved.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Hepsiburada webhook definition {SubscriptionId} moved from connection {SourceConnectionId} to {ConnectionId}", moved.Id, source.Id, connectionId);
        return await StatusAsync(tenantId, connectionId, correlationId, cancellationToken);
    }

    // The newest active Hepsiburada definition of another Hepsiburada connection of the store that does not receive (not
    // active): one a test connection was given, that Hepsiburada may have been asked to set up for the live store.
    private async Task<(PlatformConnection Source, WebhookSubscription Subscription)?> AdoptableDefinitionAsync(PlatformConnection connection, CancellationToken cancellationToken)
    {
        var found = await (from subscription in db.WebhookSubscriptions.AsNoTracking().Where(x => x.TenantId == connection.TenantId && x.ConnectionId != connection.Id && x.Status == "ACTIVE" && x.ExternalSubscriptionId == ManualRegistration)
                           join source in db.PlatformConnections.AsNoTracking() on new { subscription.TenantId, subscription.ConnectionId } equals new { source.TenantId, ConnectionId = source.Id }
                           where source.PlatformCode == PlatformCodes.Hepsiburada && source.Status != "ACTIVE" && source.Status != "VERIFIED" && source.Status != "DELETED"
                           orderby subscription.Id descending
                           select new { Source = source, Subscription = subscription }).FirstOrDefaultAsync(cancellationToken);
        return found is null ? null : (found.Source, found.Subscription);
    }

    // The closed Hepsiburada definition to make active again (callers offer one only while the current one has received
    // nothing). First the one Hepsiburada still calls (a refused call in the last week: MarketplaceWebhookService keeps
    // it), whatever else is true of it: that is the address Hepsiburada has. Then the one that last received a
    // notification, then the last prepared (ids are version 7, so they order by time); live 23 Nov 2026, picking the last
    // prepared alone restored one Hepsiburada was never given over the one it delivered to. One that never received must
    // be older than the current one: one closed after it was restored over is newer and is not offered back; over a
    // definition moved here from another connection, which may be older than this connection's own, the last closed one is
    // offered whatever its age. One that received notifications and that the user then closed by hand was retired on
    // purpose: it is not offered over a definition prepared in the last day (the new one is likely what Hepsiburada was
    // just given). One closed by hand before it ever received (details lost, prepared again) stays offered. The panel
    // names the day either was closed by hand.
    private async Task<WebhookSubscription?> PreviousDefinitionAsync(Guid tenantId, Guid connectionId, WebhookSubscription? current, bool tracked, CancellationToken cancellationToken)
    {
        var query = db.WebhookSubscriptions.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Status == "DELETED" && x.ExternalSubscriptionId == ManualRegistration);
        var closed = await (tracked ? query : query.AsNoTracking()).ToListAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        var called = closed.Where(x => x.LastRefusedAt is { } refused && now - refused <= StillCalledWithin)
            .OrderByDescending(x => x.LastRefusedAt).ThenByDescending(x => x.Id).FirstOrDefault();
        // A call to a closed address is written by anyone who knows that address, so it does not set a definition the user
        // closed by hand before one prepared in the last day; the panel only warns about the calls (CALLED_WHILE_OFF).
        if (called is not null && !(called.ClosedReason == WebhookCloseReasons.Manual && current is not null && now - PreparedAt(current.Id) < FreshDefinitionAge)) return called;
        var previous = closed.OrderBy(x => x.LastReceivedAt is null).ThenByDescending(x => x.LastReceivedAt).ThenByDescending(x => x.Id).FirstOrDefault();
        if (previous is null) return null;
        if (previous.LastReceivedAt is null && current is { RoutePublicId: null } && PreparedAt(previous.Id) >= PreparedAt(current.Id)) return null;
        if (previous is { ClosedReason: WebhookCloseReasons.Manual, LastReceivedAt: not null } && current is not null && now - PreparedAt(current.Id) < FreshDefinitionAge) return null;
        return previous;
    }

    // A closed definition refused a call this recently is still the one the marketplace calls.
    internal const string PreviousChangedCode = "WEBHOOK_PREVIOUS_CHANGED";
    internal static readonly TimeSpan StillCalledWithin = TimeSpan.FromDays(7);
    // A definition prepared this recently is not set aside for one the user closed by hand.
    internal static readonly TimeSpan FreshDefinitionAge = TimeSpan.FromHours(24);
    // How long the panel says calls are coming to a closed definition, and after how much silence the warning closes.
    internal static readonly TimeSpan CallsRejectedQuietAfter = TimeSpan.FromHours(24);

    private void MarkClosed(WebhookSubscription subscription, string reason)
    {
        subscription.ClosedReason = reason;
        subscription.ClosedAt = timeProvider.GetUtcNow();
    }

    private Task<int> ResolveCallsRejectedAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        ResolvePendingAsync(tenantId, MarketplaceWebhookService.RejectedPrefix(connectionId) + MarketplaceWebhookService.CallsRejectedCode, cancellationToken);

    // The warning that a marketplace calls a closed definition closes on its own a day after the last call; so does the
    // bounded wrong-token signal (B14B-W01, refreshed at most hourly while the calls go on).
    private Task<int> ResolveQuietCallsRejectedAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var quietSince = now - CallsRejectedQuietAfter;
        var suffix = ":" + MarketplaceWebhookService.CallsRejectedCode;
        var wrongTokenSuffix = ":" + MarketplaceWebhookService.RouteTokenMismatchCode;
        return db.OperationalIssues.AcrossTenants("OperationalIssue@InstantNotificationService.ResolveQuietCallsRejectedAsync")
            .Where(x => x.Status != IssueStatus.Resolved && x.DedupeKey.StartsWith("webhook-rejected:") && (x.DedupeKey.EndsWith(suffix) || x.DedupeKey.EndsWith(wrongTokenSuffix)) && x.LastSeenAt < quietSince)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, IssueStatus.Resolved).SetProperty(x => x.ResolvedAt, now), cancellationToken);
    }

    // The last refused call to a closed definition of the connection in the last day: the marketplace still calls an
    // address the panel has closed.
    private Task<DateTimeOffset?> CalledWhileClosedAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        var since = timeProvider.GetUtcNow() - CallsRejectedQuietAfter;
        return db.WebhookSubscriptions.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Status != "ACTIVE" && x.LastRefusedAt >= since)
            .MaxAsync(x => x.LastRefusedAt, cancellationToken);
    }

    // Who sends the calls is not known (anyone who has the old address can call it): the text says calls come, not that the
    // marketplace sends them; the marketplace is named only by the connection's own name.
    internal static string CalledWhileClosedMessage(PlatformConnection connection, DateTimeOffset lastCall)
    {
        var at = lastCall.ToOffset(MarketplaceHub.Infrastructure.Adapters.TurkeyTime.Offset).ToString("dd.MM.yyyy HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        return connection.PlatformCode == PlatformCodes.Hepsiburada
            ? $"Bu adrese istek geliyor (son: {at}): kapalı bir webhook tanımının adresine gelen istekler reddediliyor. Bu adres {connection.DisplayName} için verildiyse Önceki Tanımı Geri Yükle ile tanımı geri yükleyin ya da adresin güncellenmesini isteyin."
            : $"Bu adrese istek geliyor (son: {at}): kapalı bir webhook tanımının adresine gelen istekler reddediliyor. Bu adres {connection.DisplayName} için kullanılıyorsa webhook'u açın ya da pazaryerindeki eski kaydı kaldırın.";
    }

    // A version 7 id begins with the Unix milliseconds of its creation: when a definition was prepared.
    internal static DateTimeOffset PreparedAt(Guid id) => DateTimeOffset.FromUnixTimeMilliseconds(Convert.ToInt64(id.ToString("N")[..12], 16));

    private Task<PlatformConnection?> ConnectionAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId, cancellationToken);

    private Task<WebhookSubscription?> ManagedSubscriptionAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken, bool tracked = false)
    {
        var query = db.WebhookSubscriptions.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Status == "ACTIVE" && x.ExternalSubscriptionId != null);
        return (tracked ? query : query.AsNoTracking()).OrderByDescending(x => x.Id).FirstOrDefaultAsync(cancellationToken);
    }

    // The client secret of a Shopify connection saved with client credentials; token-only connections have none.
    private async Task<string?> StoredShopifyClientSecretAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        var protectedPayload = await db.PlatformCredentials.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.RevokedAt == null)
            .OrderByDescending(x => x.CreatedAt)
            .Select(x => x.ProtectedPayload)
            .FirstOrDefaultAsync(cancellationToken);
        if (protectedPayload is null) return null;
        try
        {
            var stored = JsonSerializer.Deserialize<StoredShopifyCredential>(BoundSecret.UnprotectForConnection(dataProtection.CreateProtector(BoundSecret.CredentialPurpose), tenantId, connectionId, protectedPayload));
            var secret = stored?.ClientSecret ?? stored?.ApiSecret;
            return string.IsNullOrWhiteSpace(secret) ? null : secret.Trim();
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException) { return null; }
    }

    private sealed record StoredShopifyCredential(string? ClientSecret, string? ApiSecret);

    // Shopify's access tokens carry a kind prefix (shpat_ Admin API, shpca_ custom app, shppa_ private app, shpua_ user);
    // a client secret is shpss_ or a bare hex string.
    internal static bool IsShopifyAccessToken(string value) =>
        new[] { "shpat_", "shpca_", "shppa_", "shpua_" }.Any(prefix => value.Trim().StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    private AdapterContext Context(Guid tenantId, Guid connectionId, string correlationId, string purpose) =>
        new(tenantId, connectionId, correlationId, $"{purpose}:{connectionId:N}", timeProvider.GetUtcNow().AddSeconds(30));

    private static ServiceResult<InstantNotificationView> NotFound() =>
        ServiceResult<InstantNotificationView>.Fail("RESOURCE_NOT_FOUND", "Bağlantı bulunamadı.", 404);

    private sealed record VerifierPayload(string? Username, string? Password, string? ApiKey, string? ClientSecret);
}
