using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Push;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Which notices reach which phones, and how often. The answers of APNs are in PushSenderAnswersPostgreSqlTests.
[Collection("postgres-integration")]
public sealed class PushSenderPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>, IDisposable
{
    private readonly PushSenderWorld world = new(fixture);

    public void Dispose() => world.Dispose();

    [PostgreSqlFact]
    public async Task ANewNoticeIsSentOnceToEachDeviceOfTheTenant()
    {
        var (tenant, owner, phone) = await world.OwnerWithPhoneAsync();
        var second = await world.DeviceAsync(tenant, owner, environment: PushEnvironments.Sandbox);
        var viewer = await world.DeviceAsync(tenant, await world.MemberAsync(tenant, MembershipRole.ReadOnly));
        var (_, _, stranger) = await world.OwnerWithPhoneAsync();
        var notice = await world.WriteAsync(world.OrderNotice(tenant));

        Assert.Equal(new PushPassResult(1, 3, 3, 0), await world.PassAsync());
        Assert.Equal(new PushPassResult(0, 0, 0, 0), await world.PassAsync());

        Assert.Equal(new[] { phone.DeviceToken, second.DeviceToken, viewer.DeviceToken }.Order(), world.Apns.Calls.Select(x => x.DeviceToken).Order());
        Assert.DoesNotContain(world.Apns.Calls, call => call.DeviceToken == stranger.DeviceToken);
        Assert.Equal("api.sandbox.push.apple.com", world.Apns.Calls.Single(x => x.DeviceToken == second.DeviceToken).Address.Host);
        Assert.All(world.Apns.Calls, call =>
        {
            Assert.Equal(("Trendyol Ravencia: 1 Yeni Sipariş", "/orders?search=99887"), (call.Text, call.Payload.GetProperty("href").GetString()));
            Assert.Equal(notice, call.Payload.GetProperty("notificationId").GetGuid());
        });
        Assert.All(await world.DeliveriesAsync(tenant), push => Assert.Equal((PushDeliveryStates.Sent, 1, (string?)null), (push.State, push.AttemptCount, push.LastErrorCode)));
    }

    // The hourly stock check's morning report: a line built from its card's two numbers, never from the message.
    [PostgreSqlFact]
    public async Task TheStockCheckDigestTellsItsTwoNumbers()
    {
        var (tenant, _, _) = await world.OwnerWithPhoneAsync();
        await world.WriteAsync(new ServerNotices.Notice(tenant, ReconcileDigestPolicy.ClientKey(new DateOnly(2026, 12, 23)), PanelNotificationSeverities.Success, "JOB", ReconcileDigestPolicy.Title, "Metin",
            ReconcileDigestPolicy.Href, Payload: """{"digest":{"closed":37,"open":2}}""", At: world.Clock.Now));

        Assert.Equal(new PushPassResult(1, 1, 1, 0), await world.PassAsync());
        Assert.Equal(("push: Dün 37 Fark Kapandı, 2 Fark Kapanmadı", "/integrations"), (Assert.Single(world.Apns.Calls).Text, world.Apns.Calls[0].Payload.GetProperty("href").GetString()));
    }

    [PostgreSqlFact]
    public async Task ARefreshedNoticeIsNotSentAgain()
    {
        var (tenant, _, _) = await world.OwnerWithPhoneAsync();
        var notice = world.OrderNotice(tenant);
        await world.WriteAsync(notice);
        await world.PassAsync();
        foreach (var repeat in new[] { ServerNotices.Repeat.Refresh, ServerNotices.Repeat.Grow, ServerNotices.Repeat.Reopen })
        {
            world.Clock.Now += TimeSpan.FromMinutes(1);
            await world.WriteAsync(notice with { Message = "2 yeni sipariş geldi.", Count = 2, At = world.Clock.Now }, repeat);
            await world.PassAsync();
        }
        Assert.Single(world.Apns.Calls);

        // A warning is looked at and not told; turned into an error it is still the same notice.
        var problem = new ServerNotices.Notice(tenant, $"{InvoiceProblemNoticePolicy.KeyPrefix}{Guid.NewGuid():N}:1", PanelNotificationSeverities.Warning, "INVOICE", "Fatura", "Uyarı", At: world.Clock.Now);
        await world.WriteAsync(problem);
        Assert.Equal(new PushPassResult(1, 0, 0, 0), await world.PassAsync());
        await world.WriteAsync(problem with { Severity = PanelNotificationSeverities.Error }, ServerNotices.Repeat.Reopen);
        Assert.Equal(new PushPassResult(0, 0, 0, 0), await world.PassAsync());
        Assert.Single(world.Apns.Calls);
    }

    [PostgreSqlFact]
    public async Task TwoSendersAtOnceSendOnce()
    {
        var (tenant, owner, _) = await world.OwnerWithPhoneAsync();
        await world.DeviceAsync(tenant, owner);
        var other = world.NewWorker(ApnsInstallation.Installed(world.Clock));
        for (var round = 0; round < 5; round++)
        {
            foreach (var store in new[] { "Bir", "İki", "Üç" }) await world.WriteAsync(world.OrderNotice(tenant, store));
            await Task.WhenAll(world.PassAsync(), world.PassAsync(other));
            world.Clock.Now += TimeSpan.FromSeconds(15);
        }
        await world.PassAsync();
        Assert.Equal(30, world.Apns.Calls.Count);
        Assert.Equal(30, world.Apns.Calls.Select(call => call.Headers["apns-id"]).Distinct().Count());
        Assert.Equal(30, world.Apns.Calls.Select(call => (call.DeviceToken, call.Payload.GetProperty("notificationId").GetGuid())).Distinct().Count());
    }

    [PostgreSqlFact]
    public async Task ANoticeCommittedLateIsStillSent()
    {
        var (tenant, _, _) = await world.OwnerWithPhoneAsync();
        await using var late = world.Db();
        await using var transaction = await late.Database.BeginTransactionAsync();
        await ServerNotices.WriteAsync(late, world.OrderNotice(tenant, "Geç"), ServerNotices.Repeat.Refresh, CancellationToken.None);
        world.Clock.Now += TimeSpan.FromSeconds(10);
        await world.WriteAsync(world.OrderNotice(tenant, "Erken"));
        Assert.Equal(1, (await world.PassAsync()).Sent);

        await transaction.CommitAsync();
        world.Clock.Now += TimeSpan.FromSeconds(15);
        Assert.Equal(1, (await world.PassAsync()).Sent);
        Assert.Equal(["Trendyol Erken: 1 Yeni Sipariş", "Trendyol Geç: 1 Yeni Sipariş"], world.Apns.Calls.Select(x => x.Text));
    }

    [PostgreSqlFact]
    public async Task NothingOlderThanTwoHoursOrTheDeviceIsSent()
    {
        var tenant = await world.TenantAsync();
        await world.DeviceAsync(tenant, await world.MemberAsync(tenant), at: world.Clock.Now.AddHours(-1));
        await world.DeviceAsync(tenant, await world.MemberAsync(tenant), at: world.Clock.Now.AddDays(-1));
        await world.WriteAsync(world.OrderNotice(tenant, "Eski", at: world.Clock.Now.AddMinutes(-121)));
        await world.WriteAsync(world.OrderNotice(tenant, "Önce", at: world.Clock.Now.AddMinutes(-61)));
        await world.WriteAsync(world.OrderNotice(tenant, "Sonra", at: world.Clock.Now.AddMinutes(-59)));

        Assert.Equal(new PushPassResult(2, 3, 3, 0), await world.PassAsync());
        Assert.Equal(["Trendyol Sonra: 1 Yeni Sipariş", "Trendyol Sonra: 1 Yeni Sipariş", "Trendyol Önce: 1 Yeni Sipariş"], world.Apns.Calls.Select(x => x.Text).Order(StringComparer.Ordinal));
    }

    [PostgreSqlFact]
    public async Task AUserInTwoTenantsGetsOnlyTheRegisteredTenant()
    {
        var (first, user, phone) = await world.OwnerWithPhoneAsync();
        var second = await world.TenantAsync();
        await world.MemberAsync(second, userId: user);
        await world.WriteAsync(world.OrderNotice(first, "Bir"));
        await world.WriteAsync(world.OrderNotice(second, "İki"));

        // The tenant without a phone has no turn.
        Assert.Equal(new PushPassResult(1, 1, 1, 0), await world.PassAsync());
        var call = Assert.Single(world.Apns.Calls);
        Assert.Equal((phone.DeviceToken, "Trendyol Bir: 1 Yeni Sipariş"), (call.DeviceToken, call.Text));
    }

    [PostgreSqlFact]
    public async Task ADisabledMemberGetsNothing()
    {
        var (tenant, member, _) = await world.OwnerWithPhoneAsync();
        var account = await world.MemberAsync(tenant);
        await world.DeviceAsync(tenant, account);
        var (closed, _, _) = await world.OwnerWithPhoneAsync();
        await using (var db = world.Db())
        {
            await db.TenantMemberships.Where(x => x.UserId == member).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, RecordStatus.Disabled));
            await db.Users.Where(x => x.Id == account).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, "DISABLED"));
            await db.Tenants.Where(x => x.Id == closed).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, RecordStatus.Disabled));
        }
        await world.WriteAsync(world.OrderNotice(tenant));
        await world.WriteAsync(world.OrderNotice(closed));
        Assert.Equal(new PushPassResult(2, 0, 0, 0), await world.PassAsync());
        Assert.Empty(world.Apns.Calls);
    }

    // The keys and severities the panel itself writes (JobFailureAlertPolicy, CancelledOrderNoticePolicy, InvoiceProblemNoticePolicy).
    [PostgreSqlFact]
    public async Task ErrorsCancellationsAndAnUnknownInvoiceResultReachThePhone()
    {
        var (tenant, _, phone) = await world.OwnerWithPhoneAsync();
        async Task<(string Text, string Href)> TellAsync(string key, string severity, string category, string href)
        {
            var before = world.Apns.Calls.Count;
            await world.WriteAsync(new(tenant, key, severity, category, "Başlık", "99887 siparişi", href, PlatformCode: "TRENDYOL", StoreName: "Ravencia", At: world.Clock.Now));
            Assert.Equal(new PushPassResult(1, 1, 1, 0), await world.PassAsync());
            var call = Assert.Single(world.Apns.Calls.Skip(before));
            Assert.Equal(phone.DeviceToken, call.DeviceToken);
            return (call.Text, call.Payload.GetProperty("href").GetString()!);
        }
        string Invoice(InvoiceProblemNoticePolicy.State state) => InvoiceProblemNoticePolicy.KeyStem(Guid.NewGuid(), state) + "1";
        string Severity(InvoiceProblemNoticePolicy.State state) => InvoiceProblemNoticePolicy.Severity(state, null);
        var dead = JobFailureAlertPolicy.Severity(JobFailureAlertPolicy.Kind.Dead);

        Assert.Equal(("Trendyol Ravencia: Sipariş İptal Edildi", "/orders?search=99887"),
            await TellAsync(CancelledOrderNoticePolicy.ClientKey(Guid.NewGuid(), Guid.NewGuid()), PanelNotificationSeverities.Info, "ORDER", "/orders?search=99887"));
        Assert.Equal(("Trendyol Ravencia: İşlem Hatası", "/jobs?ara=1"),
            await TellAsync(JobFailureAlertPolicy.ClientKey(Guid.NewGuid(), "TRENDYOL_ORDER_SYNC", "X", world.Clock.Now), dead, "JOB", "/jobs?ara=1"));
        Assert.Equal(("Trendyol Ravencia: Fatura Hatası", "/jobs?ara=2"),
            await TellAsync(JobFailureAlertPolicy.ClientKey(Guid.NewGuid(), InvoicingJobTypes.InvoiceSubmit, "X", world.Clock.Now, Guid.NewGuid()), dead, "JOB", "/jobs?ara=2"));
        Assert.Equal(("Trendyol Ravencia: Fatura Hatası", "/invoices?q=1"),
            await TellAsync(Invoice(InvoiceProblemNoticePolicy.State.RetriesStopped), Severity(InvoiceProblemNoticePolicy.State.RetriesStopped), "INVOICE", "/invoices?q=1"));
        Assert.Equal(("Trendyol Ravencia: Fatura Sonucu Belirsiz", "/invoices?q=2"),
            await TellAsync(Invoice(InvoiceProblemNoticePolicy.State.ResultUnknown), Severity(InvoiceProblemNoticePolicy.State.ResultUnknown), "INVOICE", "/invoices?q=2"));

        // Settled before a pass saw it, or a warning that is no unknown result: looked at, not told.
        await world.WriteAsync(new(tenant, Invoice(InvoiceProblemNoticePolicy.State.ResultUnknown), PanelNotificationSeverities.Success, "INVOICE", "Fatura Sorunu Çözüldü", "Çözüldü", At: world.Clock.Now));
        await world.WriteAsync(new(tenant, Invoice(InvoiceProblemNoticePolicy.State.ReviewRequired), Severity(InvoiceProblemNoticePolicy.State.ReviewRequired), "INVOICE", "Fatura", "İnceleme", At: world.Clock.Now));
        Assert.Equal(new PushPassResult(2, 0, 0, 0), await world.PassAsync());
    }

    // Four unknown results of one store are one push of that name; with an error among them the push says error.
    [PostgreSqlTheory]
    [InlineData(false, "Trendyol Ravencia: Fatura Sonucu Belirsiz")]
    [InlineData(true, "Trendyol Ravencia: Fatura Hatası")]
    public async Task ABurstOfInvoiceProblemsNamesWhatAllOfThemAre(bool withAnError, string text)
    {
        var (tenant, _, _) = await world.OwnerWithPhoneAsync();
        for (var index = 0; index < 4; index++)
        {
            var state = withAnError && index == 0 ? InvoiceProblemNoticePolicy.State.CreationRefused : InvoiceProblemNoticePolicy.State.ResultUnknown;
            await world.WriteAsync(new(tenant, InvoiceProblemNoticePolicy.KeyStem(Guid.NewGuid(), state) + "1", InvoiceProblemNoticePolicy.Severity(state, null), "INVOICE", "Fatura", "Fatura",
                PlatformCode: "TRENDYOL", StoreName: "Ravencia", At: world.Clock.Now));
        }
        Assert.Equal(new PushPassResult(4, 1, 1, 0), await world.PassAsync());
        Assert.Equal((text, "/invoices"), Assert.Single(world.Apns.Calls.Select(x => (x.Text, x.Payload.GetProperty("href").GetString()!))));
    }

    [PostgreSqlFact]
    public async Task QuarantineReachesOnlyOwnersAndAdministrators()
    {
        var tenant = await world.TenantAsync();
        var phones = new Dictionary<MembershipRole, string>();
        foreach (var role in Enum.GetValues<MembershipRole>())
        {
            var user = await world.MemberAsync(tenant, role);
            phones[role] = (await world.DeviceAsync(tenant, user)).DeviceToken;
            await world.SwitchAsync(tenant, user, PushKinds.OrderQuarantine, true);
        }
        // Off until a user turns it on.
        await world.DeviceAsync(tenant, await world.MemberAsync(tenant));
        await world.WriteAsync(new(tenant, OrderQuarantinePolicy.NoticeKey(Guid.NewGuid()), PanelNotificationSeverities.Warning, "ORDER", "Sipariş İçeri Alınamadı", "99887", OrderQuarantinePolicy.Href,
            PlatformCode: "TRENDYOL", StoreName: "Ravencia", At: world.Clock.Now));

        await world.PassAsync();
        Assert.Equal(new[] { phones[MembershipRole.Owner], phones[MembershipRole.Administrator] }.Order(), world.Apns.Calls.Select(x => x.DeviceToken).Order());
        Assert.All(world.Apns.Calls, call => Assert.Equal("Trendyol Ravencia: Okunamayan Sipariş", call.Text));
    }

    // The Admin Paneli's urgent notices: to the person who manages the installation, whatever the role, and to nobody else of the workspace.
    [PostgreSqlFact]
    public async Task TheAdminPanelsErrorsReachOnlyItsAdministrator()
    {
        var (tenant, _, _) = await world.OwnerWithPhoneAsync();
        var administrator = await world.MemberAsync(tenant, MembershipRole.ReadOnly);
        var former = await world.MemberAsync(tenant);
        var phone = await world.DeviceAsync(tenant, administrator);
        await world.DeviceAsync(tenant, former);
        await using (var db = world.Db())
        {
            db.PlatformAdministrators.AddRange(new() { UserId = administrator, CreatedAt = world.Clock.Now }, new() { UserId = former, CreatedAt = world.Clock.Now, RevokedAt = world.Clock.Now });
            db.UserSecurities.AddRange(new() { UserId = administrator, TotpState = TotpState.Enabled }, new() { UserId = former, TotpState = TotpState.Enabled });
            await db.SaveChangesAsync();
        }
        async Task<(string Text, string? Href)[]> TellAsync(string key, string severity, string? href)
        {
            var before = world.Apns.Calls.Count;
            await world.WriteAsync(new(tenant, key, severity, "JOB", "Başlık", "Deniz Tekstil firmasında bir sorun", href, StoreName: "Deniz Tekstil", At: world.Clock.Now));
            await world.PassAsync();
            Assert.All(world.Apns.Calls.Skip(before), call => Assert.Equal(phone.DeviceToken, call.DeviceToken));
            return [.. world.Apns.Calls.Skip(before).Select(call => (call.Text, call.Payload.TryGetProperty("href", out var at) ? at.GetString() : null))];
        }
        var firm = Guid.NewGuid();

        // A locked phone names no firm.
        Assert.Equal([("Admin Paneli: Bir Firmanın Siparişleri Okunmuyor", InstallationRoomPolicy.FirmHref(firm))], await TellAsync(InstallationRoomPolicy.StalledClientKey(firm, world.Clock.Now), PanelNotificationSeverities.Error, InstallationRoomPolicy.FirmHref(firm)));
        Assert.Equal([("Admin Paneli: Google Drive Yedeğinde Sorun Var", "/settings/system")], await TellAsync(AttentionNoticePolicy.OffsiteBackupClientKey(world.Clock.Now), PanelNotificationSeverities.Error, "/settings/system"));
        Assert.Equal([$"Admin Paneli: {PlatformBlockPolicy.Title}"], (await TellAsync(PlatformBlockPolicy.ClientKey("TRENDYOL", shared: true, world.Clock.Now), PanelNotificationSeverities.Error, "/integrations")).Select(call => call.Text));
        // What only has to be known waits in the bell.
        Assert.Empty(await TellAsync(InstallationRoomPolicy.FirstSignInClientKey(firm), PanelNotificationSeverities.Info, InstallationRoomPolicy.FirmHref(firm)));
        // Without an authenticator there is no Admin Paneli to open.
        await using (var db = world.Db()) await db.UserSecurities.Where(security => security.UserId == administrator).ExecuteUpdateAsync(set => set.SetProperty(security => security.TotpState, TotpState.Disabled));
        Assert.Empty(await TellAsync(InstallationRoomPolicy.StalledClientKey(Guid.NewGuid(), world.Clock.Now), PanelNotificationSeverities.Error, null));
        await using (var db = world.Db()) await db.UserSecurities.Where(security => security.UserId == administrator).ExecuteUpdateAsync(set => set.SetProperty(security => security.TotpState, TotpState.Enabled));
        await world.SwitchAsync(tenant, administrator, PushKinds.PlatformAlerts, false);
        Assert.Empty(await TellAsync(InstallationRoomPolicy.StalledClientKey(Guid.NewGuid(), world.Clock.Now), PanelNotificationSeverities.Error, null));
    }

    [PostgreSqlFact]
    public async Task ASwitchedOffKindIsNotSent()
    {
        var (tenant, user, _) = await world.OwnerWithPhoneAsync();
        await world.SwitchAsync(tenant, user, PushKinds.NewOrders, false);
        await world.WriteAsync(world.OrderNotice(tenant));
        Assert.Equal(new PushPassResult(1, 0, 0, 0), await world.PassAsync());

        // Turned off after the push was made: read again just before the send.
        await world.SwitchAsync(tenant, user, PushKinds.NewOrders, true);
        world.Apns.Always(503, "ServiceUnavailable");
        await world.WriteAsync(world.OrderNotice(tenant));
        await world.PassAsync();
        await world.SwitchAsync(tenant, user, PushKinds.NewOrders, false);
        world.Clock.Now += TimeSpan.FromMinutes(15);
        Assert.Equal(new PushPassResult(0, 0, 0, 1), await world.PassAsync());
        Assert.Single(world.Apns.Calls);
        Assert.Equal((PushDeliveryStates.Dropped, "NOT_WANTED"), Assert.Single((await world.DeliveriesAsync(tenant)).Select(x => (x.State, x.LastErrorCode!))));
    }

    [PostgreSqlFact]
    public async Task BrowserNoticesAreNotSent()
    {
        var (tenant, user, _) = await world.OwnerWithPhoneAsync();
        await using (var db = world.Db())
            await new PanelNotificationService(db, world.Clock).SaveAsync(tenant, user, [new("bell-1", "ERROR", "ORDER", null, "Kendi"), new("bell-2", "ERROR", "ORDER", null, "Ortak", Shared: true)], CancellationToken.None);
        await world.WriteAsync(new(tenant, $"{PanelNotificationPolicy.AttentionKeyPrefix}x", PanelNotificationSeverities.Error, "ATTENTION", "Uyarı", "Uyarı", At: world.Clock.Now));
        Assert.Equal(new PushPassResult(0, 0, 0, 0), await world.PassAsync());
    }

    [PostgreSqlFact]
    public async Task ABurstOfOneStoreBecomesOnePush()
    {
        var (tenant, _, _) = await world.OwnerWithPhoneAsync();
        for (var index = 0; index < 200; index++) await world.WriteAsync(world.OrderNotice(tenant, at: world.Clock.Now.AddSeconds(index - 200)));
        for (var index = 0; index < 3; index++) await world.WriteAsync(world.OrderNotice(tenant, "Diğer"));

        Assert.Equal(new PushPassResult(203, 4, 4, 0), await world.PassAsync());
        Assert.Equal(("Trendyol Ravencia: 200 Yeni Sipariş", NewOrderNoticePolicy.NewTabHref), Assert.Single(world.Apns.Calls.Where(x => x.Text.Contains("Ravencia", StringComparison.Ordinal))
            .Select(x => (x.Text, x.Payload.GetProperty("href").GetString()!))));
        Assert.Equal(3, world.Apns.Calls.Count(x => x.Text == "Trendyol Diğer: 1 Yeni Sipariş"));
    }

    [PostgreSqlFact]
    public async Task ManyStoresAreCappedPerDevice()
    {
        var (tenant, _, _) = await world.OwnerWithPhoneAsync();
        for (var index = 0; index < 15; index++) await world.WriteAsync(world.OrderNotice(tenant, $"Mağaza {index:D2}", at: world.Clock.Now.AddSeconds(-index)));

        Assert.Equal(new PushPassResult(15, 11, 11, 0), await world.PassAsync());
        Assert.Equal(PushPlan.ManyHref, world.Apns.Calls.Single(x => x.Text == "push: 5 Yeni Bildirim").Payload.GetProperty("href").GetString());
        Assert.Equal(Enumerable.Range(0, 10).Select(index => $"Trendyol Mağaza {index:D2}: 1 Yeni Sipariş"), world.Apns.Calls.Select(x => x.Text).Where(x => x.Contains("Mağaza", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
    }

    [PostgreSqlFact]
    public async Task TheBadgeIsTheUsersUnreadCount()
    {
        var (tenant, owner, ownerPhone) = await world.OwnerWithPhoneAsync();
        var worker = await world.MemberAsync(tenant, MembershipRole.Operations);
        var workerPhone = await world.DeviceAsync(tenant, worker);
        var read = await world.WriteAsync(world.OrderNotice(tenant, at: world.Clock.Now.AddHours(-3)));
        var cleared = await world.WriteAsync(world.OrderNotice(tenant, at: world.Clock.Now.AddHours(-3)));
        await world.WriteAsync(new(tenant, OrderQuarantinePolicy.NoticeKey(Guid.NewGuid()), PanelNotificationSeverities.Warning, "ORDER", "Karantina", "Karantina", At: world.Clock.Now.AddHours(-3)));
        await using (var db = world.Db())
        {
            await PanelNotificationService.MarkSharedAsync(db, tenant, owner, [read], world.Clock.Now, null, CancellationToken.None);
            await PanelNotificationService.MarkSharedAsync(db, tenant, owner, [cleared], null, world.Clock.Now, CancellationToken.None);
        }
        await world.WriteAsync(world.OrderNotice(tenant));

        await world.PassAsync();
        int Badge(PushDevice phone) => world.Apns.Calls.Single(x => x.DeviceToken == phone.DeviceToken).Payload.GetProperty("aps").GetProperty("badge").GetInt32();
        // The owner: the new order and the quarantine. The other: both old orders and the new one, never the quarantine.
        Assert.Equal((2, 3), (Badge(ownerPhone), Badge(workerPhone)));
    }

    [PostgreSqlFact]
    public async Task OneKeyServesEveryTenantInOnePass()
    {
        var (first, _, firstPhone) = await world.OwnerWithPhoneAsync();
        var (second, _, secondPhone) = await world.OwnerWithPhoneAsync();
        var phoneless = await world.TenantAsync();
        await world.MemberAsync(phoneless);
        await world.WriteAsync(world.OrderNotice(first, "Bir"));
        await world.WriteAsync(world.OrderNotice(second, "İki"));
        await world.WriteAsync(world.OrderNotice(phoneless));

        Assert.Equal(new PushPassResult(2, 2, 2, 0), await world.PassAsync());
        Assert.Equal(new[] { (firstPhone.DeviceToken, "Trendyol Bir: 1 Yeni Sipariş"), (secondPhone.DeviceToken, "Trendyol İki: 1 Yeni Sipariş") }.Order(), world.Apns.Calls.Select(x => (x.DeviceToken, x.Text)).Order());
        Assert.Single(world.Apns.Calls.Select(x => x.Bearer).Distinct());
    }

    [PostgreSqlFact]
    public async Task WithoutAKeyNothingIsClaimedOrSent()
    {
        var off = world.NewWorker(ApnsInstallation.None(world.Clock));
        var (tenant, _, _) = await world.OwnerWithPhoneAsync();
        await world.WriteAsync(world.OrderNotice(tenant, "Eski", at: world.Clock.Now));
        for (var pass = 0; pass < 2; pass++) Assert.Equal(new PushPassResult(0, 0, 0, 0), await world.PassAsync(off));
        Assert.Equal(LogLevel.Information, Assert.Single(world.Log.Lines).Level);
        await using (var db = world.Db()) Assert.False(await db.PushClaims.AnyAsync(x => x.TenantId == tenant));

        // The worker starts again with a key three hours later: the last two hours arrive bundled, the older notice never does.
        world.Clock.Now += TimeSpan.FromHours(3);
        for (var index = 0; index < 5; index++) await world.WriteAsync(world.OrderNotice(tenant, "Yeni", at: world.Clock.Now.AddMinutes(-60 - index)));
        Assert.Equal(new PushPassResult(5, 1, 1, 0), await world.PassAsync());
        Assert.Equal("Trendyol Yeni: 5 Yeni Sipariş", Assert.Single(world.Apns.Calls).Text);
        Assert.Equal(new PushPassResult(0, 0, 0, 0), await world.PassAsync());
    }

    [PostgreSqlFact]
    public async Task APushThatWaitedWhileTheKeyWasAwayExpires()
    {
        var (tenant, _, _) = await world.OwnerWithPhoneAsync();
        await world.WriteAsync(world.OrderNotice(tenant));
        world.Apns.Always(503, "ServiceUnavailable");
        await world.PassAsync();
        world.Apns.Always(200);
        var off = world.NewWorker(ApnsInstallation.None(world.Clock));
        world.Clock.Now += TimeSpan.FromMinutes(121);
        Assert.Equal(new PushPassResult(0, 0, 0, 0), await world.PassAsync(off));
        Assert.Equal(PushDeliveryStates.Pending, Assert.Single(await world.DeliveriesAsync(tenant)).State);
        Assert.Equal(new PushPassResult(0, 0, 0, 1), await world.PassAsync());
        Assert.Single(world.Apns.Calls);
    }

    [PostgreSqlFact]
    public async Task AnUnusableKeyWarnsOnceInAQuarterOfAnHour()
    {
        var broken = world.NewWorker(ApnsInstallation.Read("not a key", world.Clock));
        var (tenant, _, _) = await world.OwnerWithPhoneAsync();
        await world.WriteAsync(world.OrderNotice(tenant));
        foreach (var (minutes, lines) in new[] { (0, 1), (1, 1), (13, 1), (1, 2) })
        {
            world.Clock.Now += TimeSpan.FromMinutes(minutes);
            Assert.Equal(new PushPassResult(0, 0, 0, 0), await world.PassAsync(broken));
            Assert.Equal(lines, world.Log.Lines.Count);
        }
        Assert.All(world.Log.Lines, line => Assert.Equal(LogLevel.Warning, line.Level));
        Assert.DoesNotContain(world.Log.Lines, line => line.Message.Contains("not a key", StringComparison.Ordinal));
        Assert.Empty(world.Apns.Calls);
    }
}
