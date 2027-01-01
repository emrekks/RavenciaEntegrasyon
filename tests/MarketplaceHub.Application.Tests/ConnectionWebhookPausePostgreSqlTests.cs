using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Pasife Al closes the connection's webhook at the marketplace and activation opens it again; a marketplace that
// refuses either call never stops the connection's own change, and the hourly upkeep tries again.
[Collection("postgres-integration")]
public sealed class ConnectionWebhookPausePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task PasifeAl_ClosesTheWebhookAndActivationOpensItAgain()
    {
        var context = await SeedWebhookPauseAsync("webhook-pause", "TRENDYOL");
        try
        {
            await using (var db = fixture.CreateContext())
                Assert.Null((await context.Notifications(db).EnableAsync(context.TenantId, context.ConnectionId, "enable", CancellationToken.None)).Error);

            await using (var db = fixture.CreateContext())
            {
                var deactivated = await context.Connections(db).SetActiveAsync(context.TenantId, context.ConnectionId, await VersionAsync(db, context), false, CancellationToken.None);
                Assert.Null(deactivated.Error);
                Assert.Equal("DISABLED", deactivated.Value!.Status);
                Assert.Null(deactivated.Value.WebhookNotice);
                // Trendyol: set passive with its deactivate service, never removed; the row keeps its id and address.
                Assert.Equal(["remote-webhook-1"], context.Port.Deactivated);
                Assert.Empty(context.Port.Deleted);
                var paused = await db.WebhookSubscriptions.SingleAsync(x => x.TenantId == context.TenantId);
                Assert.Equal(InstantNotificationService.PausedStatus, paused.Status);
                Assert.Equal("remote-webhook-1", paused.ExternalSubscriptionId);
                var view = await context.Notifications(db).StatusAsync(context.TenantId, context.ConnectionId, "status", CancellationToken.None);
                Assert.Equal("OFF", view.Value!.State);
                Assert.Contains("kendiliğinden açar", view.Value.Message);
            }

            await using (var db = fixture.CreateContext())
            {
                await PassConnectionTestAsync(db, context);
                var activated = await context.Connections(db).SetActiveAsync(context.TenantId, context.ConnectionId, await VersionAsync(db, context), true, CancellationToken.None);
                Assert.Null(activated.Error);
                Assert.Equal("ACTIVE", activated.Value!.Status);
                Assert.Null(activated.Value.WebhookNotice);
                // The same Trendyol webhook is activated again: no new registration, the same row and address.
                Assert.Equal(1, context.Port.Created);
                Assert.Equal(["remote-webhook-1"], context.Port.Activated);
                var subscriptions = await db.WebhookSubscriptions.AsNoTracking().Where(x => x.TenantId == context.TenantId).ToListAsync();
                Assert.Equal("remote-webhook-1", Assert.Single(subscriptions, x => x.Status == "ACTIVE").ExternalSubscriptionId);
                Assert.DoesNotContain(subscriptions, x => x.Status == InstantNotificationService.PausedStatus);
                // The activation's catch-up read (the bootstrap with the full order recovery) is queued as before.
                Assert.True(await db.IntegrationJobs.AnyAsync(x => x.TenantId == context.TenantId && x.JobDedupKey.StartsWith(MarketplaceJobTypes.ActivationBootstrapPrefix)));
                // The pause's customer questions are read at once too (29 Nov 2026), under the activation's own reads key:
                // never the activation-bootstrap prefix, which holds the incremental order reads back while it has an open job.
                var questionRead = await db.IntegrationJobs.SingleAsync(x => x.TenantId == context.TenantId && x.JobType == MarketplaceJobTypes.QuestionSync);
                Assert.StartsWith($"{ReactivationCatchUpPolicy.ReadsPrefix}{context.ConnectionId:N}:", questionRead.JobDedupKey, StringComparison.Ordinal);
                Assert.EndsWith(":questions", questionRead.JobDedupKey, StringComparison.Ordinal);
                // And the pause snapshot the catch-up note compares with.
                Assert.True(await db.SyncCursors.AnyAsync(x => x.TenantId == context.TenantId && x.ResourceType == ReactivationCatchUpPolicy.PauseResource && x.OpaqueCursor != null));
            }
        }
        finally
        {
            await DeleteWebhookPauseTenantAsync(context.TenantId);
        }
    }

    [PostgreSqlFact]
    public async Task PasifeAl_KeepsTheConnectionChangeWhenTheMarketplaceRefusesAndRetriesHourly()
    {
        var context = await SeedWebhookPauseAsync("webhook-pause-fail", "SHOPIFY");
        try
        {
            await using (var db = fixture.CreateContext())
                Assert.Null((await context.Notifications(db).EnableAsync(context.TenantId, context.ConnectionId, "enable", CancellationToken.None, "shpss_pause_secret")).Error);

            // The close is refused: the connection is still set Pasif, the webhook stays and a retry is kept.
            context.Port.FailDelete = true;
            await using (var db = fixture.CreateContext())
            {
                var deactivated = await context.Connections(db).SetActiveAsync(context.TenantId, context.ConnectionId, await VersionAsync(db, context), false, CancellationToken.None);
                Assert.Null(deactivated.Error);
                Assert.Equal("DISABLED", deactivated.Value!.Status);
                Assert.Contains("Shopify webhook'u kapatılamadı", deactivated.Value.WebhookNotice);
                Assert.Contains("Webhook'u Kapat", deactivated.Value.WebhookNotice);
                Assert.Equal("ACTIVE", (await db.WebhookSubscriptions.SingleAsync(x => x.TenantId == context.TenantId)).Status);
                Assert.True(await db.OperationalIssues.AnyAsync(x => x.TenantId == context.TenantId && x.DedupeKey == InstantNotificationService.PausePendingKey(context.ConnectionId) && x.Status == IssueStatus.Open));
            }

            context.Port.FailDelete = false;
            await using (var db = fixture.CreateContext())
            {
                Assert.True(await context.Notifications(db).RetryConnectionWebhooksAsync(CancellationToken.None) >= 1);
                Assert.Equal(InstantNotificationService.PausedStatus, (await db.WebhookSubscriptions.SingleAsync(x => x.TenantId == context.TenantId)).Status);
                Assert.False(await db.OperationalIssues.AnyAsync(x => x.TenantId == context.TenantId && x.DedupeKey.StartsWith("webhook-pause:") && x.Status != IssueStatus.Resolved));
            }

            // The reopening is refused: the connection is still activated, with a warning that names Webhook'u Aç.
            context.Port.FailCreate = true;
            await using (var db = fixture.CreateContext())
            {
                await PassConnectionTestAsync(db, context);
                var activated = await context.Connections(db).SetActiveAsync(context.TenantId, context.ConnectionId, await VersionAsync(db, context), true, CancellationToken.None);
                Assert.Null(activated.Error);
                Assert.Equal("ACTIVE", activated.Value!.Status);
                Assert.Contains("yeniden açılamadı", activated.Value.WebhookNotice);
                Assert.Contains("Webhook'u Aç", activated.Value.WebhookNotice);
                Assert.Equal(InstantNotificationService.PausedStatus, (await db.WebhookSubscriptions.SingleAsync(x => x.TenantId == context.TenantId)).Status);
                var view = await context.Notifications(db).StatusAsync(context.TenantId, context.ConnectionId, "status", CancellationToken.None);
                Assert.Equal("OFF", view.Value!.State);
                Assert.Contains("Webhook'u Aç", view.Value.Message);
            }

            context.Port.FailCreate = false;
            await using (var db = fixture.CreateContext())
            {
                Assert.True(await context.Notifications(db).RetryConnectionWebhooksAsync(CancellationToken.None) >= 1);
                var subscriptions = await db.WebhookSubscriptions.AsNoTracking().Where(x => x.TenantId == context.TenantId).ToListAsync();
                var reopened = Assert.Single(subscriptions, x => x.Status == "ACTIVE");
                // The reopened Shopify webhook is signed with the secret the closed one had.
                Assert.Equal("HMAC_SHA256", reopened.AuthenticationType);
                Assert.DoesNotContain(subscriptions, x => x.Status == InstantNotificationService.PausedStatus);
                Assert.False(await db.OperationalIssues.AnyAsync(x => x.TenantId == context.TenantId && x.DedupeKey.StartsWith("webhook-resume:") && x.Status != IssueStatus.Resolved));
            }
        }
        finally
        {
            await DeleteWebhookPauseTenantAsync(context.TenantId);
        }
    }

    [PostgreSqlFact]
    public async Task PasifeAl_LeavesAHepsiburadaWebhookAsItIsWithItsNote()
    {
        var context = await SeedWebhookPauseAsync("webhook-pause-hb", "HEPSIBURADA");
        try
        {
            await using (var db = fixture.CreateContext())
                Assert.Null((await context.Notifications(db).EnableAsync(context.TenantId, context.ConnectionId, "enable", CancellationToken.None)).Error);
            await using (var db = fixture.CreateContext())
            {
                var deactivated = await context.Connections(db).SetActiveAsync(context.TenantId, context.ConnectionId, await VersionAsync(db, context), false, CancellationToken.None);
                Assert.Null(deactivated.Error);
                Assert.Equal(InstantNotificationService.HepsiburadaPauseNote, deactivated.Value!.WebhookNotice);
                Assert.Empty(context.Port.Deleted);
                Assert.Equal("ACTIVE", (await db.WebhookSubscriptions.SingleAsync(x => x.TenantId == context.TenantId)).Status);
            }
        }
        finally
        {
            await DeleteWebhookPauseTenantAsync(context.TenantId);
        }
    }

    // A Trendyol webhook that does not activate again is replaced: one Trendyol no longer has (404) is not removed, one
    // that refuses otherwise is removed first so no passive copy stays registered.
    [PostgreSqlTheory]
    [InlineData(AdapterErrorClass.NotFound, false)]
    [InlineData(AdapterErrorClass.Validation, true)]
    public async Task Activation_RemakesTheTrendyolWebhookWhenItDoesNotActivate(AdapterErrorClass refusal, bool removesTheOldOne)
    {
        var context = await SeedWebhookPauseAsync("webhook-activate-fallback", "TRENDYOL");
        try
        {
            await using (var db = fixture.CreateContext())
                Assert.Null((await context.Notifications(db).EnableAsync(context.TenantId, context.ConnectionId, "enable", CancellationToken.None)).Error);
            await using (var db = fixture.CreateContext())
                Assert.Null((await context.Connections(db).SetActiveAsync(context.TenantId, context.ConnectionId, await VersionAsync(db, context), false, CancellationToken.None)).Value!.WebhookNotice);

            context.Port.FailActivate = refusal;
            await using (var db = fixture.CreateContext())
            {
                await PassConnectionTestAsync(db, context);
                var activated = await context.Connections(db).SetActiveAsync(context.TenantId, context.ConnectionId, await VersionAsync(db, context), true, CancellationToken.None);
                Assert.Null(activated.Value!.WebhookNotice);
                Assert.Equal(2, context.Port.Created);
                Assert.Equal(removesTheOldOne ? new[] { "remote-webhook-1" } : Array.Empty<string>(), context.Port.Deleted);
                var subscriptions = await db.WebhookSubscriptions.AsNoTracking().Where(x => x.TenantId == context.TenantId).ToListAsync();
                Assert.Equal("remote-webhook-2", Assert.Single(subscriptions, x => x.Status == "ACTIVE").ExternalSubscriptionId);
                Assert.DoesNotContain(subscriptions, x => x.Status == InstantNotificationService.PausedStatus);
            }
        }
        finally
        {
            await DeleteWebhookPauseTenantAsync(context.TenantId);
        }
    }

    // A passing fault (quota wait, network, server) on the activation leaves the passive Trendyol webhook as it is: nothing
    // is removed or made, and the hourly upkeep activates the same webhook once Trendyol answers.
    [PostgreSqlTheory]
    [InlineData(AdapterErrorClass.Remote5xx)]
    [InlineData(AdapterErrorClass.RateLimit)]
    [InlineData(AdapterErrorClass.TransientNetwork)]
    public async Task Activation_KeepsThePassiveTrendyolWebhookOnAPassingFaultAndActivatesItHourly(AdapterErrorClass fault)
    {
        var context = await SeedWebhookPauseAsync("webhook-activate-later", "TRENDYOL");
        try
        {
            await using (var db = fixture.CreateContext())
                Assert.Null((await context.Notifications(db).EnableAsync(context.TenantId, context.ConnectionId, "enable", CancellationToken.None)).Error);
            await using (var db = fixture.CreateContext())
                await context.Connections(db).SetActiveAsync(context.TenantId, context.ConnectionId, await VersionAsync(db, context), false, CancellationToken.None);

            context.Port.FailActivate = fault;
            await using (var db = fixture.CreateContext())
            {
                await PassConnectionTestAsync(db, context);
                var activated = await context.Connections(db).SetActiveAsync(context.TenantId, context.ConnectionId, await VersionAsync(db, context), true, CancellationToken.None);
                Assert.Equal("ACTIVE", activated.Value!.Status);
                Assert.Contains("yeniden açılamadı", activated.Value.WebhookNotice);
                Assert.Equal(1, context.Port.Created);
                Assert.Empty(context.Port.Deleted);
                Assert.Equal(InstantNotificationService.PausedStatus, (await db.WebhookSubscriptions.AsNoTracking().SingleAsync(x => x.TenantId == context.TenantId)).Status);
            }

            context.Port.FailActivate = null;
            await using (var db = fixture.CreateContext())
            {
                Assert.True(await context.Notifications(db).RetryConnectionWebhooksAsync(CancellationToken.None) >= 1);
                Assert.Equal(["remote-webhook-1"], context.Port.Activated);
                Assert.Equal(1, context.Port.Created);
                var row = await db.WebhookSubscriptions.AsNoTracking().SingleAsync(x => x.TenantId == context.TenantId);
                Assert.Equal(("ACTIVE", "remote-webhook-1"), (row.Status, row.ExternalSubscriptionId));
                Assert.False(await db.OperationalIssues.AnyAsync(x => x.TenantId == context.TenantId && x.DedupeKey.StartsWith("webhook-resume:") && x.Status != IssueStatus.Resolved));
            }
        }
        finally
        {
            await DeleteWebhookPauseTenantAsync(context.TenantId);
        }
    }

    // A passive Trendyol webhook replaced by a new one but not removable at Trendyol stays PAUSED with a pending record,
    // never retired in the panel alone (an ownerless passive webhook would hold one of Trendyol's 15 places for good);
    // the hourly upkeep removes it.
    [PostgreSqlFact]
    public async Task AReplacedPassiveTrendyolWebhook_IsRemovedAtTrendyolBeforeItIsRetired()
    {
        var context = await SeedWebhookPauseAsync("webhook-passive-left", "TRENDYOL");
        try
        {
            await using (var db = fixture.CreateContext())
                Assert.Null((await context.Notifications(db).EnableAsync(context.TenantId, context.ConnectionId, "enable", CancellationToken.None)).Error);
            await using (var db = fixture.CreateContext())
                await context.Connections(db).SetActiveAsync(context.TenantId, context.ConnectionId, await VersionAsync(db, context), false, CancellationToken.None);

            context.Port.FailActivate = AdapterErrorClass.Validation;
            context.Port.FailDelete = true;
            await using (var db = fixture.CreateContext())
            {
                await PassConnectionTestAsync(db, context);
                var activated = await context.Connections(db).SetActiveAsync(context.TenantId, context.ConnectionId, await VersionAsync(db, context), true, CancellationToken.None);
                Assert.Null(activated.Value!.WebhookNotice);
                Assert.Equal(2, context.Port.Created);
                var subscriptions = await db.WebhookSubscriptions.AsNoTracking().Where(x => x.TenantId == context.TenantId).ToListAsync();
                Assert.Equal("remote-webhook-2", Assert.Single(subscriptions, x => x.Status == "ACTIVE").ExternalSubscriptionId);
                Assert.Equal("remote-webhook-1", Assert.Single(subscriptions, x => x.Status == InstantNotificationService.PausedStatus).ExternalSubscriptionId);
                Assert.True(await db.OperationalIssues.AnyAsync(x => x.TenantId == context.TenantId && x.DedupeKey == InstantNotificationService.ResumePendingKey(context.ConnectionId) && x.Status == IssueStatus.Open));
            }

            context.Port.FailDelete = false;
            await using (var db = fixture.CreateContext())
            {
                await context.Notifications(db).RetryConnectionWebhooksAsync(CancellationToken.None);
                Assert.Equal(["remote-webhook-1"], context.Port.Deleted);
                var subscriptions = await db.WebhookSubscriptions.AsNoTracking().Where(x => x.TenantId == context.TenantId).ToListAsync();
                Assert.DoesNotContain(subscriptions, x => x.Status == InstantNotificationService.PausedStatus);
                Assert.Equal("remote-webhook-2", Assert.Single(subscriptions, x => x.Status == "ACTIVE").ExternalSubscriptionId);
                Assert.False(await db.OperationalIssues.AnyAsync(x => x.TenantId == context.TenantId && x.DedupeKey.StartsWith("webhook-resume:") && x.Status != IssueStatus.Resolved));
            }
        }
        finally
        {
            await DeleteWebhookPauseTenantAsync(context.TenantId);
        }
    }

    // A Shopify registration Shopify removed altogether whose reopening fails is kept (PAUSED, with its secret) and opened
    // again by the hourly retry, never silently gone.
    [PostgreSqlFact]
    public async Task AShopifyRegistrationWhoseReopeningFails_IsOpenedAgainHourly()
    {
        var context = await SeedWebhookPauseAsync("webhook-shopify-reopen-fail", "SHOPIFY");
        try
        {
            await using (var db = fixture.CreateContext())
                Assert.Null((await context.Notifications(db).EnableAsync(context.TenantId, context.ConnectionId, "enable", CancellationToken.None, "shpss_reopen_secret")).Error);

            context.Port.ShopifyRemovedAll = true;
            context.Port.FailCreate = true;
            await using (var db = fixture.CreateContext())
            {
                Assert.Equal(0, await context.Notifications(db).ReactivatePassiveAsync(CancellationToken.None));
                Assert.Equal(InstantNotificationService.PausedStatus, (await db.WebhookSubscriptions.AsNoTracking().SingleAsync(x => x.TenantId == context.TenantId)).Status);
                Assert.True(await db.OperationalIssues.AnyAsync(x => x.TenantId == context.TenantId && x.DedupeKey == InstantNotificationService.ResumePendingKey(context.ConnectionId) && x.Status == IssueStatus.Open));
            }

            context.Port.FailCreate = false;
            context.Port.ShopifyRemovedAll = false;
            await using (var db = fixture.CreateContext())
            {
                Assert.True(await context.Notifications(db).RetryConnectionWebhooksAsync(CancellationToken.None) >= 1);
                var subscriptions = await db.WebhookSubscriptions.AsNoTracking().Where(x => x.TenantId == context.TenantId).ToListAsync();
                var reopened = Assert.Single(subscriptions, x => x.Status == "ACTIVE");
                Assert.Equal("HMAC_SHA256", reopened.AuthenticationType);
                Assert.DoesNotContain(subscriptions, x => x.Status == InstantNotificationService.PausedStatus);
            }
        }
        finally
        {
            await DeleteWebhookPauseTenantAsync(context.TenantId);
        }
    }

    // The seller renews the app's Client Secret and saves it here: Shopify signs with the old one until it is revoked and with the new
    // one from then on. Both are accepted, also after the webhook is opened anew.
    [PostgreSqlFact]
    public async Task AReplacedShopifyClientSecret_KeepsTheWebhookVerifying()
    {
        var context = await SeedWebhookPauseAsync("webhook-shopify-rotated", "SHOPIFY");
        try
        {
            await using (var db = fixture.CreateContext())
            {
                Assert.Null((await context.Notifications(db).EnableAsync(context.TenantId, context.ConnectionId, "enable", CancellationToken.None, "shpss_old")).Error);
                Assert.Equal((true, false), (await VerifiesAsync("shpss_old"), await VerifiesAsync("shpss_new")));
                db.PlatformCredentials.Add(new PlatformCredential
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = context.TenantId,
                    ConnectionId = context.ConnectionId,
                    CredentialType = "SHOPIFY_CLIENT_CREDENTIALS",
                    ProtectedPayload = BoundSecret.ProtectForConnection(context.DataProtection.CreateProtector(BoundSecret.CredentialPurpose), context.TenantId, context.ConnectionId, """{"ClientId":"id","ClientSecret":"shpss_new"}"""),
                    MaskedHint = "••id",
                    CreatedAt = DateTimeOffset.UtcNow
                });
                await db.SaveChangesAsync();
            }
            Assert.Equal((true, true, false), (await VerifiesAsync("shpss_old"), await VerifiesAsync("shpss_new"), await VerifiesAsync("shpss_other")));

            context.Port.ShopifyRemovedAll = true;
            await using (var db = fixture.CreateContext())
                Assert.Equal(1, await context.Notifications(db).ReactivatePassiveAsync(CancellationToken.None));
            Assert.Equal((true, true, false), (await VerifiesAsync("shpss_old"), await VerifiesAsync("shpss_new"), await VerifiesAsync("shpss_other")));
        }
        finally
        {
            await using (var db = fixture.CreateContext()) await db.PlatformCredentials.Where(x => x.TenantId == context.TenantId).ExecuteDeleteAsync();
            await DeleteWebhookPauseTenantAsync(context.TenantId);
        }

        async Task<bool> VerifiesAsync(string secret)
        {
            await using var db = fixture.CreateContext();
            var subscription = await db.WebhookSubscriptions.AsNoTracking().SingleAsync(x => x.TenantId == context.TenantId && x.Status == "ACTIVE");
            var body = System.Text.Encoding.UTF8.GetBytes("""{"id":1}""");
            var headers = new Dictionary<string, string>
            {
                ["X-Shopify-Topic"] = "orders/updated",
                ["X-Shopify-Hmac-Sha256"] = Convert.ToBase64String(System.Security.Cryptography.HMACSHA256.HashData(System.Text.Encoding.UTF8.GetBytes(secret), body))
            };
            return (await new MarketplaceHub.Infrastructure.Adapters.Shopify.ShopifyWebhookVerifier(db, context.DataProtection).VerifyAsync(body, headers, context.ConnectionId, subscription.Id, CancellationToken.None)).IsSuccess;
        }
    }

    // Webhook'u Kapat on a Pasif Shopify connection retires the definition Pasife Al kept: activation opens nothing.
    [PostgreSqlFact]
    public async Task ClosingAPassiveConnectionsShopifyWebhook_DoesNotOpenItAgainOnActivation()
    {
        var context = await SeedWebhookPauseAsync("webhook-shopify-passive-close", "SHOPIFY");
        try
        {
            await using (var db = fixture.CreateContext())
                Assert.Null((await context.Notifications(db).EnableAsync(context.TenantId, context.ConnectionId, "enable", CancellationToken.None, "shpss_close_secret")).Error);
            await using (var db = fixture.CreateContext())
                await context.Connections(db).SetActiveAsync(context.TenantId, context.ConnectionId, await VersionAsync(db, context), false, CancellationToken.None);

            await using (var db = fixture.CreateContext())
            {
                Assert.Null((await context.Notifications(db).DisableAsync(context.TenantId, context.ConnectionId, "close", CancellationToken.None)).Error);
                Assert.Equal("DELETED", (await db.WebhookSubscriptions.AsNoTracking().SingleAsync(x => x.TenantId == context.TenantId)).Status);
            }
            await using (var db = fixture.CreateContext())
            {
                await PassConnectionTestAsync(db, context);
                var activated = await context.Connections(db).SetActiveAsync(context.TenantId, context.ConnectionId, await VersionAsync(db, context), true, CancellationToken.None);
                Assert.Null(activated.Value!.WebhookNotice);
                Assert.Equal(1, context.Port.Created);
                Assert.DoesNotContain(await db.WebhookSubscriptions.AsNoTracking().Where(x => x.TenantId == context.TenantId).ToListAsync(), x => x.Status == "ACTIVE");
            }
        }
        finally
        {
            await DeleteWebhookPauseTenantAsync(context.TenantId);
        }
    }

    // Webhook'u Kapat (also what Bağlantıyı Sil runs) on a connection whose Trendyol webhook Pasife Al set passive removes
    // it at Trendyol, and it no longer opens with the connection.
    [PostgreSqlFact]
    public async Task ClosingAPassiveConnectionsTrendyolWebhook_RemovesItAtTrendyol()
    {
        var context = await SeedWebhookPauseAsync("webhook-passive-close", "TRENDYOL");
        try
        {
            await using (var db = fixture.CreateContext())
                Assert.Null((await context.Notifications(db).EnableAsync(context.TenantId, context.ConnectionId, "enable", CancellationToken.None)).Error);
            await using (var db = fixture.CreateContext())
                await context.Connections(db).SetActiveAsync(context.TenantId, context.ConnectionId, await VersionAsync(db, context), false, CancellationToken.None);

            await using (var db = fixture.CreateContext())
            {
                Assert.Null((await context.Notifications(db).DisableAsync(context.TenantId, context.ConnectionId, "close", CancellationToken.None)).Error);
                Assert.Equal(["remote-webhook-1"], context.Port.Deleted);
                Assert.Equal("DELETED", (await db.WebhookSubscriptions.AsNoTracking().SingleAsync(x => x.TenantId == context.TenantId)).Status);
            }
        }
        finally
        {
            await DeleteWebhookPauseTenantAsync(context.TenantId);
        }
    }

    // Shopify removes a subscription after eight failed deliveries in a row. A registration the panel keeps as open but
    // Shopify no longer lists is opened anew, on activation and in the hourly upkeep, signed with the secret it had.
    [PostgreSqlFact]
    public async Task AShopifyRegistrationShopifyRemoved_IsOpenedAgainOnActivationAndHourly()
    {
        var context = await SeedWebhookPauseAsync("webhook-shopify-removed", "SHOPIFY");
        try
        {
            await using (var db = fixture.CreateContext())
                Assert.Null((await context.Notifications(db).EnableAsync(context.TenantId, context.ConnectionId, "enable", CancellationToken.None, "shpss_removed_secret")).Error);

            // Hourly upkeep: Shopify lists none of them any more.
            context.Port.ShopifyRemovedAll = true;
            await using (var db = fixture.CreateContext())
            {
                Assert.Equal(1, await context.Notifications(db).ReactivatePassiveAsync(CancellationToken.None));
                var subscriptions = await db.WebhookSubscriptions.AsNoTracking().Where(x => x.TenantId == context.TenantId).ToListAsync();
                var reopened = Assert.Single(subscriptions, x => x.Status == "ACTIVE");
                Assert.Equal("remote-webhook-2", reopened.ExternalSubscriptionId);
                Assert.Equal("HMAC_SHA256", reopened.AuthenticationType);
                Assert.Single(subscriptions, x => x.Status == "DELETED");
            }

            // Activation of a connection whose registration stayed open (its close failed while Pasif): checked too.
            context.Port.FailDelete = true;
            await using (var db = fixture.CreateContext())
                await context.Connections(db).SetActiveAsync(context.TenantId, context.ConnectionId, await VersionAsync(db, context), false, CancellationToken.None);
            context.Port.FailDelete = false;
            await using (var db = fixture.CreateContext())
            {
                await PassConnectionTestAsync(db, context);
                var activated = await context.Connections(db).SetActiveAsync(context.TenantId, context.ConnectionId, await VersionAsync(db, context), true, CancellationToken.None);
                Assert.Null(activated.Value!.WebhookNotice);
                Assert.Equal(3, context.Port.Created);
                Assert.Equal("remote-webhook-3", (await db.WebhookSubscriptions.AsNoTracking().SingleAsync(x => x.TenantId == context.TenantId && x.Status == "ACTIVE")).ExternalSubscriptionId);
            }
        }
        finally
        {
            await DeleteWebhookPauseTenantAsync(context.TenantId);
        }
    }

    // Audit 14 Nov 2026: Pasife Al saved DISABLED and then called the marketplace; a request cut off there (the tab closed
    // before PUT /active had the server budget, a shutdown) left the webhook open with no retry record. The retry record
    // is written before the call, so the hourly upkeep closes it.
    [PostgreSqlFact]
    public async Task PasifeAl_CutOffWhileClosingTheWebhook_LeavesTheCloseToTheHourlyUpkeep()
    {
        var context = await SeedWebhookPauseAsync("webhook-pause-cut", "TRENDYOL");
        try
        {
            await using (var db = fixture.CreateContext())
                Assert.Null((await context.Notifications(db).EnableAsync(context.TenantId, context.ConnectionId, "enable", CancellationToken.None)).Error);
            context.Port.CancelDeactivate = true;
            await using (var db = fixture.CreateContext())
                await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                    await context.Connections(db).SetActiveAsync(context.TenantId, context.ConnectionId, await VersionAsync(db, context), false, CancellationToken.None));
            await using (var db = fixture.CreateContext())
            {
                Assert.Equal("DISABLED", (await db.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == context.ConnectionId)).Status);
                Assert.True(await db.OperationalIssues.AnyAsync(x => x.TenantId == context.TenantId && x.DedupeKey == InstantNotificationService.PausePendingKey(context.ConnectionId) && x.Status == IssueStatus.Open));
            }
            context.Port.CancelDeactivate = false;
            await using (var db = fixture.CreateContext())
            {
                Assert.True(await context.Notifications(db).RetryConnectionWebhooksAsync(CancellationToken.None) >= 1);
                Assert.Equal(["remote-webhook-1"], context.Port.Deactivated);
                Assert.Equal(InstantNotificationService.PausedStatus, (await db.WebhookSubscriptions.AsNoTracking().SingleAsync(x => x.TenantId == context.TenantId)).Status);
                Assert.False(await db.OperationalIssues.AnyAsync(x => x.TenantId == context.TenantId && x.DedupeKey.StartsWith("webhook-pause:") && x.Status != IssueStatus.Resolved));
            }
        }
        finally
        {
            await DeleteWebhookPauseTenantAsync(context.TenantId);
        }
    }

    // Audit 14 Nov 2026: an opening that ended unclear (no marketplace id) was taken as "nothing to close" by Pasife Al,
    // and the hourly settlement then adopted it and left it open on the passive connection. Now Pasife Al keeps the close
    // pending, and the settlement closes what it adopts for a passive connection.
    [PostgreSqlFact]
    public async Task PasifeAl_WithAnUnclearOpening_ClosesTheWebhookOnceTheHourlySettlementAdoptsIt()
    {
        var context = await SeedWebhookPauseAsync("webhook-pause-unclear", "TRENDYOL");
        try
        {
            await using (var db = fixture.CreateContext())
            {
                Assert.Null((await context.Notifications(db).EnableAsync(context.TenantId, context.ConnectionId, "enable", CancellationToken.None)).Error);
                // The same registration as one whose answer never came, made ten minutes ago (past the grace).
                var opened = await db.WebhookSubscriptions.SingleAsync(x => x.TenantId == context.TenantId);
                db.WebhookSubscriptions.Remove(opened);
                db.WebhookSubscriptions.Add(new WebhookSubscription { Id = Guid.CreateVersion7(DateTimeOffset.UtcNow.AddMinutes(-10)), TenantId = opened.TenantId, ConnectionId = opened.ConnectionId, RouteTokenHash = opened.RouteTokenHash, AuthenticationType = opened.AuthenticationType, ProtectedVerifierSecret = opened.ProtectedVerifierSecret, ExternalSubscriptionId = null, Status = "ACTIVE", RoutePublicId = opened.RoutePublicId });
                await db.SaveChangesAsync();
            }
            await using (var db = fixture.CreateContext())
            {
                var deactivated = await context.Connections(db).SetActiveAsync(context.TenantId, context.ConnectionId, await VersionAsync(db, context), false, CancellationToken.None);
                Assert.Equal("DISABLED", deactivated.Value!.Status);
                Assert.Contains("belirsiz", deactivated.Value.WebhookNotice);
                Assert.True(await db.OperationalIssues.AnyAsync(x => x.TenantId == context.TenantId && x.DedupeKey == InstantNotificationService.PausePendingKey(context.ConnectionId) && x.Status == IssueStatus.Open));
            }
            // Trendyol lists the webhook: the hourly upkeep adopts it and, the connection being passive, sets it passive.
            context.Port.Listed.Add(new RemoteWebhook("remote-webhook-1", context.Port.LastUrl, "ACTIVE", null));
            await using (var db = fixture.CreateContext())
            {
                await context.Notifications(db).RetryConnectionWebhooksAsync(CancellationToken.None);
                Assert.Equal(["remote-webhook-1"], context.Port.Deactivated);
                var row = await db.WebhookSubscriptions.AsNoTracking().SingleAsync(x => x.TenantId == context.TenantId);
                Assert.Equal((InstantNotificationService.PausedStatus, "remote-webhook-1"), (row.Status, row.ExternalSubscriptionId));
                Assert.False(await db.OperationalIssues.AnyAsync(x => x.TenantId == context.TenantId && x.DedupeKey.StartsWith("webhook-pause:") && x.Status != IssueStatus.Resolved));
            }
        }
        finally
        {
            await DeleteWebhookPauseTenantAsync(context.TenantId);
        }
    }

    // Owner, 11 Dec 2026: Trendyol's webhook writes obey the external write switches. Off, the user's buttons are refused in
    // plain words and nothing goes to Trendyol; on again, the same buttons call Trendyol.
    [PostgreSqlFact]
    public async Task WritesOff_WebhookButtonsAreRefusedAndCallNothing()
    {
        var context = await SeedWebhookPauseAsync("webhook-writes-off-buttons", PlatformCodes.Trendyol);
        try
        {
            await SetConnectionWritesAsync(context, open: false);
            await using (var db = fixture.CreateContext())
            {
                var refused = await context.Notifications(db).EnableAsync(context.TenantId, context.ConnectionId, "enable", CancellationToken.None);
                Assert.Equal(("EXTERNAL_WRITES_DISABLED", 422), (refused.Error!.Code, refused.Error.Status));
                Assert.Contains("dış yazma kapalı", refused.Error.Message);
                Assert.Equal(0, context.Port.Created);
                Assert.False(await db.WebhookSubscriptions.AnyAsync(x => x.TenantId == context.TenantId));
            }

            await SetConnectionWritesAsync(context, open: true);
            await using (var db = fixture.CreateContext())
                Assert.Null((await context.Notifications(db).EnableAsync(context.TenantId, context.ConnectionId, "enable", CancellationToken.None)).Error);
            Assert.Equal(1, context.Port.Created);

            await SetConnectionWritesAsync(context, open: false);
            await using (var db = fixture.CreateContext())
            {
                var refused = await context.Notifications(db).DisableAsync(context.TenantId, context.ConnectionId, "disable", CancellationToken.None);
                Assert.Equal("EXTERNAL_WRITES_DISABLED", refused.Error!.Code);
                Assert.Contains("kapatılmadı", refused.Error.Message);
                Assert.Empty(context.Port.Deleted);
                Assert.Equal("ACTIVE", (await db.WebhookSubscriptions.AsNoTracking().SingleAsync(x => x.TenantId == context.TenantId)).Status);
            }

            await SetConnectionWritesAsync(context, open: true);
            await using (var db = fixture.CreateContext())
                Assert.Null((await context.Notifications(db).DisableAsync(context.TenantId, context.ConnectionId, "disable", CancellationToken.None)).Error);
            Assert.Equal(["remote-webhook-1"], context.Port.Deleted);
        }
        finally
        {
            await DeleteWebhookPauseTenantAsync(context.TenantId);
        }
    }

    // Bağlantıyı Sil is the one exception: the deleted connection's Trendyol webhook is removed with the switches off too.
    [PostgreSqlFact]
    public async Task WritesOff_ConnectionDeletionStillRemovesTheTrendyolWebhook()
    {
        var context = await SeedWebhookPauseAsync("webhook-writes-off-delete", PlatformCodes.Trendyol);
        try
        {
            await using (var db = fixture.CreateContext())
                Assert.Null((await context.Notifications(db).EnableAsync(context.TenantId, context.ConnectionId, "enable", CancellationToken.None)).Error);
            await SetConnectionWritesAsync(context, open: false);
            await using (var db = fixture.CreateContext())
            {
                Assert.Null((await context.Notifications(db).RemoveForDeletedConnectionAsync(context.TenantId, context.ConnectionId, "delete", CancellationToken.None)).Error);
                Assert.Equal(["remote-webhook-1"], context.Port.Deleted);
                Assert.Equal("DELETED", (await db.WebhookSubscriptions.AsNoTracking().SingleAsync(x => x.TenantId == context.TenantId)).Status);
            }
        }
        finally
        {
            await DeleteWebhookPauseTenantAsync(context.TenantId);
        }
    }

    // The automatic paths (Pasife Al, activation and their hourly retry) call nothing at Trendyol while the switches are off,
    // and say why in the connection's note; once the switches are on, the hourly retry does what was left.
    [PostgreSqlFact]
    public async Task WritesOff_PauseAndActivationCallNothingAndLeaveANote()
    {
        var context = await SeedWebhookPauseAsync("webhook-writes-off-pause", PlatformCodes.Trendyol);
        try
        {
            await using (var db = fixture.CreateContext())
                Assert.Null((await context.Notifications(db).EnableAsync(context.TenantId, context.ConnectionId, "enable", CancellationToken.None)).Error);
            await SetConnectionWritesAsync(context, open: false);
            await using (var db = fixture.CreateContext())
            {
                var deactivated = await context.Connections(db).SetActiveAsync(context.TenantId, context.ConnectionId, await VersionAsync(db, context), false, CancellationToken.None);
                Assert.Equal("DISABLED", deactivated.Value!.Status);
                Assert.Contains("dış yazma kapalı", deactivated.Value.WebhookNotice);
                Assert.Equal("ACTIVE", (await db.WebhookSubscriptions.AsNoTracking().SingleAsync(x => x.TenantId == context.TenantId)).Status);
                Assert.True(await db.OperationalIssues.AnyAsync(x => x.TenantId == context.TenantId && x.DedupeKey == InstantNotificationService.PausePendingKey(context.ConnectionId) && x.Status == IssueStatus.Open));
                await context.Notifications(db).RetryConnectionWebhooksAsync(CancellationToken.None);
            }
            Assert.Empty(context.Port.Deactivated);
            Assert.Empty(context.Port.Deleted);

            await SetConnectionWritesAsync(context, open: true);
            await using (var db = fixture.CreateContext())
            {
                await context.Notifications(db).RetryConnectionWebhooksAsync(CancellationToken.None);
                Assert.Equal(InstantNotificationService.PausedStatus, (await db.WebhookSubscriptions.AsNoTracking().SingleAsync(x => x.TenantId == context.TenantId)).Status);
            }
            Assert.Equal(["remote-webhook-1"], context.Port.Deactivated);

            await SetConnectionWritesAsync(context, open: false);
            await using (var db = fixture.CreateContext())
            {
                await PassConnectionTestAsync(db, context);
                var activated = await context.Connections(db).SetActiveAsync(context.TenantId, context.ConnectionId, await VersionAsync(db, context), true, CancellationToken.None);
                Assert.Equal("ACTIVE", activated.Value!.Status);
                Assert.Contains("dış yazma kapalı", activated.Value.WebhookNotice);
                Assert.True(await db.OperationalIssues.AnyAsync(x => x.TenantId == context.TenantId && x.DedupeKey == InstantNotificationService.ResumePendingKey(context.ConnectionId) && x.Status == IssueStatus.Open));
                await context.Notifications(db).RetryConnectionWebhooksAsync(CancellationToken.None);
            }
            Assert.Empty(context.Port.Activated);
            Assert.Equal(1, context.Port.Created);
            Assert.Empty(context.Port.Deleted);

            await SetConnectionWritesAsync(context, open: true);
            await using (var db = fixture.CreateContext())
            {
                await context.Notifications(db).RetryConnectionWebhooksAsync(CancellationToken.None);
                Assert.Equal("ACTIVE", (await db.WebhookSubscriptions.AsNoTracking().SingleAsync(x => x.TenantId == context.TenantId)).Status);
            }
            Assert.Equal(["remote-webhook-1"], context.Port.Activated);
        }
        finally
        {
            await DeleteWebhookPauseTenantAsync(context.TenantId);
        }
    }

    // The worker's hourly reactivation of a webhook Trendyol set passive: with the switches off it calls nothing and records
    // why on the connection; on again, it activates the webhook and the record closes.
    [PostgreSqlFact]
    public async Task WritesOff_HourlyReactivationCallsNothingAndRecordsWhy()
    {
        var context = await SeedWebhookPauseAsync("webhook-writes-off-upkeep", PlatformCodes.Trendyol);
        try
        {
            await using (var db = fixture.CreateContext())
                Assert.Null((await context.Notifications(db).EnableAsync(context.TenantId, context.ConnectionId, "enable", CancellationToken.None)).Error);
            context.Port.Listed.Add(new("remote-webhook-1", context.Port.LastUrl, "PASSIVE", null));
            var key = InstantNotificationService.WritesOffPendingKey(context.ConnectionId);

            await SetConnectionWritesAsync(context, open: false);
            await using (var db = fixture.CreateContext())
            {
                await context.Notifications(db).ReactivatePassiveAsync(CancellationToken.None);
                var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == context.TenantId && x.DedupeKey == key);
                Assert.Equal((IssueStatus.Open, "EXTERNAL_WRITES_DISABLED"), (issue.Status, issue.Code));
                Assert.Contains("dış yazma kapalı", issue.Summary);
            }
            Assert.Empty(context.Port.Activated);

            // On again, but Trendyol's list cannot be read: the note says that now, not the switch.
            await SetConnectionWritesAsync(context, open: true);
            context.Port.FailList = true;
            await using (var db = fixture.CreateContext())
            {
                await context.Notifications(db).ReactivatePassiveAsync(CancellationToken.None);
                var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == context.TenantId && x.DedupeKey == key);
                Assert.Equal((IssueStatus.Open, "WEBHOOK_RESUME_FAILED"), (issue.Status, issue.Code));
                Assert.Contains("Trendyol'da eksik ya da durdurulmuş bildirim kaydı yeniden açılamadı. Neden: Pazaryeri ya", issue.Summary);
                Assert.DoesNotContain("dış yazma kapalı", issue.Summary);
            }
            context.Port.FailList = false;
            await using (var db = fixture.CreateContext())
            {
                await context.Notifications(db).ReactivatePassiveAsync(CancellationToken.None);
                Assert.Equal(IssueStatus.Resolved, (await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == context.TenantId && x.DedupeKey == key)).Status);
            }
            Assert.Equal(["remote-webhook-1"], context.Port.Activated);
        }
        finally
        {
            await DeleteWebhookPauseTenantAsync(context.TenantId);
        }
    }

    // L14-6: a webhook that is gone from Trendyol's list was skipped without a word. It is said, never made again unasked.
    [PostgreSqlFact]
    public async Task AWebhookGoneFromTrendyol_IsToldOnTheConnection_AndNotCreatedAgain()
    {
        var context = await SeedWebhookPauseAsync("webhook-gone-upkeep", PlatformCodes.Trendyol);
        try
        {
            var key = InstantNotificationService.WritesOffPendingKey(context.ConnectionId);
            await using var db = fixture.CreateContext();
            var service = context.Notifications(db);
            Task<OperationalIssue> NoteAsync() => db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == context.TenantId && x.DedupeKey == key);
            Assert.Null((await service.EnableAsync(context.TenantId, context.ConnectionId, "enable", CancellationToken.None)).Error);
            var url = context.Port.LastUrl;

            context.Port.Listed.Clear();
            Assert.Equal(0, await service.ReactivatePassiveAsync(CancellationToken.None));
            var gone = await NoteAsync();
            Assert.Equal(IssueStatus.Open, gone.Status);
            Assert.Contains("Trendyol'da bu bildirim kaydı bulunamadı. Webhook bölümünden Webhook'u Kapat'a", gone.Summary);
            Assert.Equal(url, context.Port.LastUrl);
            Assert.Empty(context.Port.Activated);

            context.Port.Listed.Add(new("remote-webhook-1", url, "ACTIVE", null));
            await service.ReactivatePassiveAsync(CancellationToken.None);
            Assert.Equal(IssueStatus.Resolved, (await NoteAsync()).Status);
        }
        finally
        {
            await DeleteWebhookPauseTenantAsync(context.TenantId);
        }
    }

    // The upkeep's "not reactivated, writes off" note closes when its webhook is closed by hand (Webhook'u Kapat), with the
    // connection deleted (Bağlantıyı Sil, switches off) or with the connection set passive (Pasife Al, switches off).
    [PostgreSqlTheory]
    [InlineData("close")]
    [InlineData("delete")]
    [InlineData("pause")]
    public async Task WritesOffNote_ClosesWhenTheWebhookOrTheConnectionGoes(string path)
    {
        var context = await SeedWebhookPauseAsync($"webhook-writes-off-note-{path}", PlatformCodes.Trendyol);
        try
        {
            await using (var db = fixture.CreateContext())
                Assert.Null((await context.Notifications(db).EnableAsync(context.TenantId, context.ConnectionId, "enable", CancellationToken.None)).Error);
            if (path != "close") await SetConnectionWritesAsync(context, open: false);
            var key = InstantNotificationService.WritesOffPendingKey(context.ConnectionId);
            await using (var db = fixture.CreateContext())
            {
                var now = DateTimeOffset.UtcNow;
                db.OperationalIssues.Add(new OperationalIssue
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = context.TenantId,
                    DedupeKey = key,
                    Code = "EXTERNAL_WRITES_DISABLED",
                    Summary = "not",
                    Status = IssueStatus.Open,
                    FirstSeenAt = now,
                    LastSeenAt = now,
                    OccurrenceCount = 1
                });
                await db.SaveChangesAsync();
            }
            await using (var db = fixture.CreateContext())
            {
                var notifications = context.Notifications(db);
                if (path == "close") Assert.Null((await notifications.DisableAsync(context.TenantId, context.ConnectionId, "close", CancellationToken.None)).Error);
                else if (path == "delete") Assert.Null((await notifications.RemoveForDeletedConnectionAsync(context.TenantId, context.ConnectionId, "delete", CancellationToken.None)).Error);
                else Assert.Equal("DISABLED", (await context.Connections(db).SetActiveAsync(context.TenantId, context.ConnectionId, await VersionAsync(db, context), false, CancellationToken.None)).Value!.Status);
                Assert.Equal(IssueStatus.Resolved, (await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == context.TenantId && x.DedupeKey == key)).Status);
            }
        }
        finally
        {
            await DeleteWebhookPauseTenantAsync(context.TenantId);
        }
    }

    // A store connected from 31 Dec 2026 on opens with its writes on, and at Trendyol with its webhook (NewStoreWebhook). Refused there: the
    // store is open all the same, the card says why and the hourly upkeep opens it. One its owner closes stays closed.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANewTrendyolStore_OpensWithItsWebhook_ARefusalKeepsItOpenAndIsRetried(bool refused)
    {
        var context = await SeedWebhookPauseAsync("webhook-new-store", PlatformCodes.Trendyol);
        try
        {
            await MakeNewAsync(context, DateTimeOffset.UtcNow.AddDays(-2));
            context.Port.FailCreate = refused;
            await using (var db = fixture.CreateContext())
            {
                var opened = (await context.Connections(db).SetActiveAsync(context.TenantId, context.ConnectionId, await VersionAsync(db, context), true, CancellationToken.None)).Value!;
                Assert.Equal("ACTIVE", opened.Status);
                // Its orders count from the opening, not from the day its keys were typed.
                Assert.True((await db.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == context.ConnectionId)).ConnectedAt > DateTimeOffset.UtcNow.AddHours(-1));
                Assert.True(await db.IntegrationJobs.AnyAsync(x => x.ConnectionId == context.ConnectionId && x.JobDedupKey.EndsWith(":orders")));
                var note = await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == context.TenantId && x.DedupeKey == InstantNotificationService.ResumePendingKey(context.ConnectionId));
                Assert.Equal((refused ? IssueStatus.Open : IssueStatus.Resolved, refused ? 0 : 1), (note.Status, context.Port.Created));
                Assert.Equal(refused ? WebhookNoticeCodes.NotOpened : null, opened.WebhookNoticeCode);
                var card = (await context.Notifications(db).StatusAsync(context.TenantId, context.ConnectionId, "status", CancellationToken.None)).Value!;
                if (refused)
                {
                    Assert.StartsWith("Trendyol webhook'u açılamadı. Neden: ", opened.WebhookNotice);
                    Assert.Equal(("OFF", opened.WebhookNotice), (card.State, card.Message));
                }
                else Assert.NotEqual("OFF", card.State);
            }
            context.Port.FailCreate = false;
            await using (var db = fixture.CreateContext()) await context.Notifications(db).RetryConnectionWebhooksAsync(CancellationToken.None);
            Assert.Equal(1, context.Port.Created);
            await using (var db = fixture.CreateContext())
            {
                var notifications = context.Notifications(db);
                Assert.Null((await notifications.DisableAsync(context.TenantId, context.ConnectionId, "close", CancellationToken.None)).Error);
                await notifications.RetryConnectionWebhooksAsync(CancellationToken.None);
                Assert.Null(await notifications.ResumeAfterActivationAsync(context.TenantId, context.ConnectionId, "again", CancellationToken.None));
                Assert.Null((await notifications.StatusAsync(context.TenantId, context.ConnectionId, "status", CancellationToken.None)).Value!.Message);
            }
            Assert.Equal(1, context.Port.Created);
        }
        finally
        {
            await DeleteWebhookPauseTenantAsync(context.TenantId);
        }
    }

    // Another firm's Trendyol store connected before a store opened with its webhook: the hourly pass asks for its first one. Once it had one,
    // its owner's closing stays, and with its writes off nothing is asked.
    [PostgreSqlFact]
    public async Task ATrendyolStoreConnectedBefore_GetsItsFirstWebhook_AndNoneAfterItsOwnerClosedIt()
    {
        var context = await SeedWebhookPauseAsync("webhook-connected-before", PlatformCodes.Trendyol);
        var host = await SeedWebhookPauseAsync("webhook-host", PlatformCodes.Trendyol);
        // One pass asks for both stores through this port: a webhook made for the host's would count.
        context.Port.Stores.Add(host.ConnectionId);
        try
        {
            await using (var db = fixture.CreateContext()) await HostMarker.SetAsync(db, host.TenantId);
            async Task CatchUpAsync()
            {
                await using var db = fixture.CreateContext();
                var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build();
                var catchUp = new ConnectedStoreCatchUp(db, configuration, TimeProvider.System, NullLogger<ConnectedStoreCatchUp>.Instance);
                foreach (var store in new[] { context, host }) await catchUp.AdvanceAsync(store.TenantId, store.ConnectionId, CancellationToken.None);
                await context.Notifications(db).RetryConnectionWebhooksAsync(CancellationToken.None);
            }
            await using (var db = fixture.CreateContext())
            {
                await db.PlatformConnections.Where(x => x.Id == context.ConnectionId || x.Id == host.ConnectionId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, "ACTIVE").SetProperty(x => x.Environment, "PRODUCTION"));
                await db.PlatformCapabilities.Where(x => x.ConnectionId == context.ConnectionId || x.ConnectionId == host.ConnectionId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Environment, "PRODUCTION"));
                db.AuditLogs.Add(new AuditLog { TenantId = context.TenantId, Action = ConnectionSyncPolicies.WriteSwitchedAuditAction, TargetType = "PlatformConnection", TargetId = context.ConnectionId.ToString("D"), Reason = "TRENDYOL: STOCK_WRITE açıldı.", CorrelationId = "test", CreatedAt = DateTimeOffset.UtcNow });
                await db.SaveChangesAsync();
            }
            await SetConnectionWritesAsync(context, open: false);
            await CatchUpAsync();
            Assert.Equal(0, context.Port.Created);
            await SetConnectionWritesAsync(context, open: true);
            await SetConnectionWritesAsync(host, open: true);
            await CatchUpAsync();
            await CatchUpAsync();
            Assert.Equal((1, 0), (context.Port.Created, host.Port.Created));
            await using (var db = fixture.CreateContext())
            {
                Assert.Null((await context.Notifications(db).DisableAsync(context.TenantId, context.ConnectionId, "close", CancellationToken.None)).Error);
                Assert.Null((await db.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == context.ConnectionId)).FirstSendState);
            }
            await CatchUpAsync();
            Assert.Equal(1, context.Port.Created);
        }
        finally
        {
            await using (var db = fixture.CreateContext()) await HostMarker.ForgetAsync(db, host.TenantId);
            await DeleteWebhookPauseTenantAsync(context.TenantId);
            await DeleteWebhookPauseTenantAsync(host.TenantId);
        }
    }

    // Pasife Al takes the request of a webhook that never opened back; the next activation asks again.
    [PostgreSqlFact]
    public async Task ANewTrendyolStoreSwitchedOffBeforeItsWebhookOpened_AsksForItAgain()
    {
        var context = await SeedWebhookPauseAsync("webhook-asked-again", PlatformCodes.Trendyol);
        try
        {
            await MakeNewAsync(context, DateTimeOffset.UtcNow);
            context.Port.FailCreate = true;
            foreach (var active in new[] { true, false, true })
            {
                await using var db = fixture.CreateContext();
                if (active) await db.PlatformConnections.Where(x => x.Id == context.ConnectionId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastSuccessAt, DateTimeOffset.UtcNow.AddSeconds(1)));
                var switched = await context.Connections(db).SetActiveAsync(context.TenantId, context.ConnectionId, await VersionAsync(db, context), active, CancellationToken.None);
                Assert.Equal(active ? "ACTIVE" : "DISABLED", switched.Value?.Status);
                Assert.Equal(active, await db.OperationalIssues.AnyAsync(x => x.TenantId == context.TenantId && x.DedupeKey == InstantNotificationService.ResumePendingKey(context.ConnectionId) && x.Status == IssueStatus.Open));
            }
            context.Port.FailCreate = false;
            await using (var db = fixture.CreateContext()) await context.Notifications(db).RetryConnectionWebhooksAsync(CancellationToken.None);
            Assert.Equal(1, context.Port.Created);
        }
        finally
        {
            await DeleteWebhookPauseTenantAsync(context.TenantId);
        }
    }

    // Nothing is registered unasked for a store connected before, for one whose writes do not come on (a test store) and at Shopify.
    [PostgreSqlTheory]
    [InlineData(PlatformCodes.Trendyol, false, true)]
    [InlineData(PlatformCodes.Trendyol, true, false)]
    [InlineData(PlatformCodes.Shopify, true, true)]
    public async Task NoWebhookIsOpenedUnasked_ForAnOlderStore_ATestStore_OrShopify(string platform, bool connectedNow, bool writesComeOn)
    {
        var context = await SeedWebhookPauseAsync("webhook-not-asked", platform);
        try
        {
            await MakeNewAsync(context, connectedNow ? DateTimeOffset.UtcNow : null, connectedNow && writesComeOn ? FirstSendStates.Orders : null);
            await using var db = fixture.CreateContext();
            var opened = (await context.Connections(db).SetActiveAsync(context.TenantId, context.ConnectionId, await VersionAsync(db, context), true, CancellationToken.None)).Value!;
            Assert.Equal(("ACTIVE", null), (opened.Status, opened.WebhookNotice));
            await context.Notifications(db).RetryConnectionWebhooksAsync(CancellationToken.None);
            Assert.Equal(0, context.Port.Created);
            Assert.False(await db.OperationalIssues.AnyAsync(x => x.TenantId == context.TenantId && x.DedupeKey == InstantNotificationService.ResumePendingKey(context.ConnectionId)));
        }
        finally
        {
            await DeleteWebhookPauseTenantAsync(context.TenantId);
        }
    }

    // The seeded store as it is before its first opening: its test has passed, its writes are off.
    private async Task MakeNewAsync(WebhookPauseContext context, DateTimeOffset? connectedAt, string? firstSend = FirstSendStates.Orders)
    {
        await SetConnectionWritesAsync(context, open: false);
        await using var db = fixture.CreateContext();
        await db.PlatformConnections.Where(x => x.TenantId == context.TenantId && x.Id == context.ConnectionId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, "VERIFIED").SetProperty(x => x.ConnectedAt, connectedAt)
                .SetProperty(x => x.Environment, connectedAt != null && firstSend != null ? "PRODUCTION" : "STAGE")
                .SetProperty(x => x.OpeningState, connectedAt == null ? null : ConnectionOpeningStates.New).SetProperty(x => x.FirstSendState, firstSend));
        await db.PlatformCapabilities.Where(x => x.TenantId == context.TenantId && x.ConnectionId == context.ConnectionId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Environment, connectedAt != null && firstSend != null ? "PRODUCTION" : "STAGE"));
    }

    private const string WritesOn = """{"ExternalWritesEnabled":true}""";

    // The connection's own external write switch (the server's stays on).
    private async Task SetConnectionWritesAsync(WebhookPauseContext context, bool open)
    {
        await using var db = fixture.CreateContext();
        await db.PlatformConnections.Where(x => x.TenantId == context.TenantId && x.Id == context.ConnectionId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SettingsJson, open ? WritesOn : """{"ExternalWritesEnabled":false}"""));
    }

    private sealed record WebhookPauseContext(Guid TenantId, Guid ConnectionId, SwitchableWebhookPort Port, Func<AppDbContext, InstantNotificationService> Notifications, Func<AppDbContext, MarketplaceConnectionService> Connections, EphemeralDataProtectionProvider DataProtection);

    private async Task<WebhookPauseContext> SeedWebhookPauseAsync(string code, string platformCode)
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}", DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), DisplayName = "Webhook test mağazası", Environment = "STAGE", ExternalStoreId = "seller-17", Status = "ACTIVE", ApiVersion = "V1", PlatformCode = platformCode };

        connection.Version = 1;
        // Both external write switches on (the server's below): Trendyol's webhook writes obey them (owner, 11 Dec 2026).
        connection.SettingsJson = WritesOn;
        connection.LastSuccessAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.PlatformCapabilities.Add(new PlatformCapability { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, Code = MarketplaceCapabilities.ConnectionTest, SupportLevel = CapabilitySupportLevel.Supported, ApiVersion = connection.ApiVersion, Environment = connection.Environment, StoreScope = connection.ExternalStoreId, VerifiedAt = DateTimeOffset.UtcNow, Version = 1 });
            await seedDb.SaveChangesAsync();
        }
        var port = new SwitchableWebhookPort { Stores = { connection.Id } };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Marketplace:PublicBaseUrl"] = "https://panel.ravencia.com", ["FeatureFlags:ExternalWrites"] = "true" }).Build();
        var dataProtection = new EphemeralDataProtectionProvider();
        var hasher = new TokenHasher(new byte[32]);
        InstantNotificationService Notifications(AppDbContext db) => new(db, port, hasher, dataProtection, configuration, fixture.TimeProvider, NullLogger<InstantNotificationService>.Instance);
        MarketplaceConnectionService Connections(AppDbContext db) => new(db, new CursorCodec(dataProtection, fixture.TimeProvider), dataProtection, hasher, fixture.TimeProvider, configuration, Notifications(db));
        return new(tenant.Id, connection.Id, port, Notifications, Connections, dataProtection);
    }

    private static Task<long> VersionAsync(AppDbContext db, WebhookPauseContext context) =>
        db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == context.TenantId && x.Id == context.ConnectionId).Select(x => x.Version).SingleAsync();

    // A connection set Pasif needs a new successful test before it can be activated.
    private static Task PassConnectionTestAsync(AppDbContext db, WebhookPauseContext context) =>
        db.PlatformConnections.Where(x => x.TenantId == context.TenantId && x.Id == context.ConnectionId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastSuccessAt, DateTimeOffset.UtcNow.AddSeconds(5)));

    private async Task DeleteWebhookPauseTenantAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.IntegrationOutboxEvents.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.WebhookSubscriptions.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformCapabilities.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ConnectionSyncPolicies.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OperationalIssues.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.SyncCursors.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(row => row.Id == tenantId).ExecuteDeleteAsync();
    }

    private sealed class SwitchableWebhookPort : IWebhookRegistrationPort
    {
        // The stores this port answers for. The hourly pass goes over every firm of the shared database, so it also asks for stores other test
        // classes left behind: those are refused and not counted.
        public HashSet<Guid> Stores { get; } = [];
        public int Created { get; private set; }
        public List<string> Deleted { get; } = [];
        public bool FailDelete { get; set; }
        public bool FailCreate { get; set; }
        public bool FailList { get; set; }
        private static AdapterError Refused => new(AdapterErrorClass.TransientNetwork, "TEST_REFUSED", "Pazaryeri yanıt vermedi.", 503, null, null);

        // What the marketplace lists (empty by default); the address of the last registration made.
        public List<RemoteWebhook> Listed { get; } = [];
        public string? LastUrl { get; private set; }
        // The close is cut off midway (a shutdown or the request budget's hard stop).
        public bool CancelDeactivate { get; set; }

        public Task<AdapterResult<IReadOnlyList<RemoteWebhook>>> ListWebhooksAsync(AdapterContext context, CancellationToken cancellationToken) =>
            Task.FromResult(FailList ? AdapterResult<IReadOnlyList<RemoteWebhook>>.Failure(Refused) : AdapterResult<IReadOnlyList<RemoteWebhook>>.Success(Listed.ToList()));

        public Task<AdapterResult<string>> CreateWebhookAsync(AdapterContext context, string url, string username, string password, CancellationToken cancellationToken)
        {
            if (FailCreate || !Stores.Contains(context.ConnectionId)) return Task.FromResult(AdapterResult<string>.Failure(Refused));
            LastUrl = url;
            Created++;
            return Task.FromResult(AdapterResult<string>.Success($"remote-webhook-{Created}"));
        }

        public Task<AdapterResult<bool>> DeleteWebhookAsync(AdapterContext context, string externalId, CancellationToken cancellationToken)
        {
            if (FailDelete) return Task.FromResult(AdapterResult<bool>.Failure(Refused));
            Deleted.Add(externalId);
            return Task.FromResult(AdapterResult<bool>.Success(true));
        }

        // Shopify's answer when it lists none of the subscriptions any more (eight failed deliveries remove one).
        public bool ShopifyRemovedAll { get; set; }
        public List<string> Restored { get; } = [];

        public Task<AdapterResult<string?>> RestoreMissingWebhooksAsync(AdapterContext context, string externalId, CancellationToken cancellationToken)
        {
            Restored.Add(externalId);
            return Task.FromResult(ShopifyRemovedAll
                ? AdapterResult<string?>.Failure(new(AdapterErrorClass.NotFound, MarketplaceHub.Infrastructure.Adapters.Shopify.ShopifyHttpClient.WebhooksRemovedCode, "Shopify panelin bütün bildirim aboneliklerini kaldırmış.", 404, null, null))
                : AdapterResult<string?>.Success(null));
        }

        public List<string> Activated { get; } = [];
        public List<string> Deactivated { get; } = [];
        // The class of the activation's refusal (null: activated).
        public AdapterErrorClass? FailActivate { get; set; }

        public Task<AdapterResult<bool>> ActivateWebhookAsync(AdapterContext context, string externalId, CancellationToken cancellationToken)
        {
            if (FailActivate is { } errorClass) return Task.FromResult(AdapterResult<bool>.Failure(new(errorClass, "TEST_ACTIVATE_REFUSED", "Etkinleştirilemedi.", errorClass == AdapterErrorClass.NotFound ? 404 : 500, null, null)));
            if (!Stores.Contains(context.ConnectionId)) return Task.FromResult(AdapterResult<bool>.Failure(Refused));
            Activated.Add(externalId);
            return Task.FromResult(AdapterResult<bool>.Success(true));
        }

        public Task<AdapterResult<bool>> DeactivateWebhookAsync(AdapterContext context, string externalId, CancellationToken cancellationToken)
        {
            if (CancelDeactivate) throw new OperationCanceledException("cut off");
            if (FailDelete) return Task.FromResult(AdapterResult<bool>.Failure(Refused));
            Deactivated.Add(externalId);
            return Task.FromResult(AdapterResult<bool>.Success(true));
        }
    }
}
