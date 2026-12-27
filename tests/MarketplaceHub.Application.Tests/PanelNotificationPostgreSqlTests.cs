using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The notification center on PostgreSQL: a notification the bell sends is kept (a repeat send updates it), removing it
// from the bell only marks it dismissed and the center still lists it, the retention removes rows older than a week,
// and a tenant or a user never sees another's notifications.
[Collection("postgres-integration")]
public sealed class PanelNotificationPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>, IAsyncLifetime
{
    private static readonly System.Collections.Concurrent.ConcurrentBag<Guid> CreatedTenants = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        var tenantIds = CreatedTenants.ToArray();
        if (tenantIds.Length == 0) return;
        await using var db = fixture.CreateContext();
        await db.PanelNotifications.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
    }

    [PostgreSqlFact]
    public async Task A_sent_notification_is_kept_and_a_repeat_updates_the_same_row()
    {
        var tenant = await SeedTenant();
        var user = Guid.NewGuid();

        await Save(tenant, user, Input("bell-1", "Sipariş paketlendi."));
        await Save(tenant, user, Input("bell-1", "3 sipariş paketlendi.") with { Count = 3, Payload = "{\"id\":\"bell-1\"}" });

        var page = await Page(tenant, user);
        var row = Assert.Single(page.Items);
        Assert.Equal(("bell-1", "3 sipariş paketlendi.", 3, "ORDER", "SUCCESS"), (row.ClientKey, row.Message, row.Count, row.Category, row.Severity));
        Assert.Equal("{\"id\":\"bell-1\"}", row.Payload);
        Assert.Null(row.ReadAt);
        Assert.False(row.Shared);
    }

    // L32-7: a card stored before the screen was named İşlem Takibi is read with today's name; the stored row is not rewritten.
    [PostgreSqlFact]
    public async Task An_old_card_names_the_screen_as_it_is_called_today()
    {
        var tenant = await SeedTenant();
        var user = Guid.NewGuid();
        var stored = System.Text.Json.JsonSerializer.Serialize(new { operation = "İş Takibi" });
        await Save(tenant, user, Input("bell-old", "İş Takibi'nde kuyruğu kontrol edin.") with { Payload = stored });

        var row = Assert.Single((await Page(tenant, user)).Items);
        Assert.Equal("İşlem Takibi'nde kuyruğu kontrol edin.", row.Message);
        using var card = System.Text.Json.JsonDocument.Parse(row.Payload!);
        Assert.Equal("İşlem Takibi", card.RootElement.GetProperty("operation").GetString());
    }

    [PostgreSqlFact]
    public async Task Dismissing_from_the_bell_keeps_the_row_in_the_center()
    {
        var tenant = await SeedTenant();
        var user = Guid.NewGuid();
        await Save(tenant, user, Input("bell-a", "Ürün gönderilemedi.") with { Severity = "ERROR", Category = "PRODUCT" }, Input("bell-b", "Fatura kesildi.") with { Category = "INVOICE" });

        await using (var db = fixture.CreateContext())
            Assert.Equal(1, await Service(db).DismissAsync(tenant, user, new(ClientKeys: ["bell-a"]), CancellationToken.None));
        await using (var db = fixture.CreateContext())
            Assert.Equal(2, await Service(db).MarkReadAsync(tenant, user, new(All: true), CancellationToken.None));

        var page = await Page(tenant, user);
        Assert.Equal(2, page.Items.Count);
        Assert.NotNull(page.Items.Single(x => x.ClientKey == "bell-a").DismissedAt);
        Assert.Null(page.Items.Single(x => x.ClientKey == "bell-b").DismissedAt);
        Assert.All(page.Items, item => Assert.NotNull(item.ReadAt));
        var errors = await Page(tenant, user, new(Severities: ["ERROR"]));
        Assert.Equal("bell-a", Assert.Single(errors.Items).ClientKey);
        var search = await Page(tenant, user, new(Search: "fatura"));
        Assert.Equal("bell-b", Assert.Single(search.Items).ClientKey);
        // Case is ignored the Turkish way (TurkishSearchText): the four i letters are one, every capital finds its small letter.
        foreach (var term in new[] { "ÜRÜN GÖNDERİLEMEDİ", "ürün gönderılemedı", "Ürün GÖNDERILEMEDI" })
            Assert.Equal("bell-a", Assert.Single((await Page(tenant, user, new(Search: term))).Items).ClientKey);
        Assert.Empty((await Page(tenant, user, new(Search: "urun gonder"))).Items);
        await using var check = fixture.CreateContext();
        Assert.Equal(new PanelNotificationSummary(2, 0, 1), await Service(check).SummaryAsync(tenant, user, CancellationToken.None));
    }

    [PostgreSqlFact]
    public async Task The_retention_removes_rows_older_than_a_week_only()
    {
        var tenant = await SeedTenant();
        var user = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await using (var db = fixture.CreateContext())
        {
            db.PanelNotifications.Add(Row(tenant, user, "old", now.AddDays(-8)));
            db.PanelNotifications.Add(Row(tenant, user, "recent", now.AddDays(-6)));
            await db.SaveChangesAsync();
        }
        // A notification older than the week is not kept when the browser moves its history over.
        await Save(tenant, user, Input("moved-old", "Eski bildirim.") with { CreatedAt = now.AddDays(-9) });

        Assert.Equal(["recent"], (await Page(tenant, user)).Items.Select(x => x.ClientKey).ToArray());
        await using (var db = fixture.CreateContext())
            Assert.True(await new JobRetentionService(db, fixture.TimeProvider).PurgePanelNotificationsAsync(PanelNotificationPolicy.Retention, 5, CancellationToken.None) >= 1);

        await using var check = fixture.CreateContext();
        Assert.Equal(["recent"], await check.PanelNotifications.Where(x => x.TenantId == tenant).Select(x => x.ClientKey).ToListAsync());
    }

    [PostgreSqlFact]
    public async Task A_tenant_and_a_user_see_only_their_own_and_the_shared_notifications()
    {
        var tenant = await SeedTenant();
        var other = await SeedTenant();
        var user = Guid.NewGuid();
        var colleague = Guid.NewGuid();
        await Save(tenant, user, Input("mine", "Benim bildirimim."), Input("attention-1", "Okuma art arda başarısız.") with { Shared = true, Category = "ATTENTION", Severity = "ERROR" });
        await Save(tenant, colleague, Input("theirs", "Başkasının bildirimi."));
        await Save(other, user, Input("other-tenant", "Başka kiracı."));
        // Another user cannot overwrite a row by sending its key.
        await Save(tenant, colleague, Input("mine", "Üzerine yazma denemesi."));

        Assert.Equal(["attention-1", "mine"], (await Page(tenant, user)).Items.Select(x => x.ClientKey).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(["attention-1", "theirs"], (await Page(tenant, colleague)).Items.Select(x => x.ClientKey).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(["other-tenant"], (await Page(other, user)).Items.Select(x => x.ClientKey).ToArray());
        Assert.Equal("Benim bildirimim.", (await Page(tenant, user)).Items.Single(x => x.ClientKey == "mine").Message);

        await using (var db = fixture.CreateContext())
            Assert.Equal(0, await Service(db).DismissAsync(other, user, new(ClientKeys: ["mine"]), CancellationToken.None));
        await using (var db = fixture.CreateContext())
            Assert.Equal(0, await Service(db).MarkReadAsync(tenant, colleague, new(ClientKeys: ["mine"]), CancellationToken.None));
        Assert.Null((await Page(tenant, user)).Items.Single(x => x.ClientKey == "mine").ReadAt);
    }

    // B14B-I04 review: every person marks his own view of a shared notice; nobody clears another's. Before, one person's
    // "Tümünü Okundu İşaretle" read the shared notices for everyone (and after the first fix it did nothing for them).
    [PostgreSqlFact]
    public async Task Each_person_reads_and_dismisses_a_shared_notice_for_himself_only()
    {
        var tenant = await SeedTenant();
        var owner = Guid.NewGuid();
        var accountant = Guid.NewGuid();
        await Save(tenant, owner, Input("job-alert-1", "İş art arda başarısız.") with { Shared = true, Severity = "ERROR", Category = "ATTENTION" });
        await Save(tenant, accountant, Input("own-1", "Kendi bildirimim."));

        await using (var db = fixture.CreateContext())
            Assert.Equal(2, await Service(db).MarkReadAsync(tenant, accountant, new(All: true), CancellationToken.None));
        await using (var db = fixture.CreateContext())
            Assert.Equal(0, await Service(db).MarkReadAsync(tenant, accountant, new(All: true), CancellationToken.None));
        await using (var db = fixture.CreateContext())
            Assert.Equal(1, await Service(db).DismissAsync(tenant, accountant, new(ClientKeys: ["job-alert-1"]), CancellationToken.None));

        // The accountant's view: read and dismissed; his counter is down to nothing unread.
        var accountantView = (await Page(tenant, accountant)).Items.Single(x => x.ClientKey == "job-alert-1");
        Assert.NotNull(accountantView.ReadAt);
        Assert.NotNull(accountantView.DismissedAt);
        Assert.DoesNotContain((await Page(tenant, accountant, new(State: "UNREAD"))).Items, x => x.ClientKey == "job-alert-1");
        await using (var db = fixture.CreateContext())
            Assert.Equal(0, (await Service(db).SummaryAsync(tenant, accountant, CancellationToken.None)).Unread);
        // The owner's: untouched, still unread and in his bell.
        var ownerView = (await Page(tenant, owner)).Items.Single(x => x.ClientKey == "job-alert-1");
        Assert.Null(ownerView.ReadAt);
        Assert.Null(ownerView.DismissedAt);
        await using (var db = fixture.CreateContext())
            Assert.Equal(1, (await Service(db).SummaryAsync(tenant, owner, CancellationToken.None)).Unread);
        await using (var db = fixture.CreateContext())
            Assert.Null(Assert.Single(await db.PanelNotifications.AsNoTracking().Where(x => x.TenantId == tenant && x.ClientKey == "job-alert-1").Select(x => x.ReadAt).ToListAsync()));

        await using (var db = fixture.CreateContext())
            Assert.Equal(1, await Service(db).MarkReadAsync(tenant, owner, new(ClientKeys: ["job-alert-1"]), CancellationToken.None));
        Assert.NotNull((await Page(tenant, owner)).Items.Single(x => x.ClientKey == "job-alert-1").ReadAt);

        // The notice grows (a new burst): unread again for both; the accountant's dismissal stays.
        await Save(tenant, owner, Input("job-alert-1", "İş art arda başarısız (3).") with { Shared = true, Severity = "ERROR", Category = "ATTENTION", Count = 3 });
        Assert.Null((await Page(tenant, owner)).Items.Single(x => x.ClientKey == "job-alert-1").ReadAt);
        var grown = (await Page(tenant, accountant)).Items.Single(x => x.ClientKey == "job-alert-1");
        Assert.Null(grown.ReadAt);
        Assert.NotNull(grown.DismissedAt);

        // The marks go with their notice (retention).
        await using (var db = fixture.CreateContext())
        {
            await db.PanelNotifications.Where(x => x.TenantId == tenant).ExecuteDeleteAsync();
            Assert.False(await db.PanelNotificationUserStates.AnyAsync(x => x.TenantId == tenant));
        }
    }


    // Owner, 27 Dec 2026: "Okunmadı Yap" in the bell. It takes back this person's own mark only.
    [PostgreSqlFact]
    public async Task Marking_unread_takes_back_the_persons_own_mark_only()
    {
        var tenant = await SeedTenant();
        var other = await SeedTenant();
        var owner = Guid.NewGuid();
        var accountant = Guid.NewGuid();
        await Save(tenant, owner, Input("shared-1", "Ortak.") with { Shared = true }, Input("mine", "Kendi."), Input("mine-2", "Kendi iki."));
        await using (var db = fixture.CreateContext())
        {
            await Service(db).MarkReadAsync(tenant, owner, new(All: true), CancellationToken.None);
            await Service(db).DismissAsync(tenant, owner, new(ClientKeys: ["shared-1"]), CancellationToken.None);
            await Service(db).MarkReadAsync(tenant, accountant, new(All: true), CancellationToken.None);
        }

        await using (var db = fixture.CreateContext())
        {
            Assert.Equal(0, await Service(db).MarkUnreadAsync(other, owner, new(ClientKeys: ["shared-1", "mine"]), CancellationToken.None));
            Assert.Equal(0, await Service(db).MarkUnreadAsync(tenant, accountant, new(ClientKeys: ["mine"]), CancellationToken.None));
            Assert.Equal(0, await Service(db).MarkUnreadAsync(tenant, owner, new(), CancellationToken.None));
            Assert.Equal(2, await Service(db).MarkUnreadAsync(tenant, owner, new(ClientKeys: ["shared-1", "mine"]), CancellationToken.None));
            Assert.Equal(0, await Service(db).MarkUnreadAsync(tenant, owner, new(ClientKeys: ["shared-1", "mine"]), CancellationToken.None));
        }
        var view = (await Page(tenant, owner)).Items.ToDictionary(x => x.ClientKey);
        Assert.Null(view["shared-1"].ReadAt);
        Assert.NotNull(view["shared-1"].DismissedAt);
        Assert.Null(view["mine"].ReadAt);
        Assert.NotNull(view["mine-2"].ReadAt);
        Assert.NotNull((await Page(tenant, accountant)).Items.Single(x => x.ClientKey == "shared-1").ReadAt);

        // A mark of the whole tenant (the server set it on the notice itself) is not a person's to take back.
        await using (var db = fixture.CreateContext())
            await db.PanelNotifications.Where(x => x.TenantId == tenant && x.ClientKey == "shared-1").ExecuteUpdateAsync(set => set.SetProperty(x => x.ReadAt, DateTimeOffset.UtcNow));
        await using (var db = fixture.CreateContext())
            await Service(db).MarkUnreadAsync(tenant, owner, new(ClientKeys: ["shared-1"]), CancellationToken.None);
        Assert.NotNull((await Page(tenant, owner)).Items.Single(x => x.ClientKey == "shared-1").ReadAt);
    }

    // Migration review: a notice removed (retention, a reset) between reading the ids and writing the marks, another tenant's
    // notice and a person's own notification get no mark, and the mark does not fail on its foreign key.
    [PostgreSqlFact]
    public async Task A_mark_on_a_removed_foreign_or_personal_notice_writes_nothing_and_does_not_fail()
    {
        var tenant = await SeedTenant();
        var other = await SeedTenant();
        var user = Guid.NewGuid();
        await Save(tenant, user, Input("shared-1", "Ortak.") with { Shared = true }, Input("own-1", "Kendi."));
        await Save(other, user, Input("shared-x", "Başka kiracı.") with { Shared = true });
        await using var db = fixture.CreateContext();
        var shared = await db.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == tenant && x.ClientKey == "shared-1");
        var own = await db.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == tenant && x.ClientKey == "own-1");
        var foreign = await db.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == other && x.ClientKey == "shared-x");
        await db.PanelNotifications.Where(x => x.Id == shared.Id).ExecuteDeleteAsync();

        var marked = await PanelNotificationService.MarkSharedAsync(db, tenant, user, [shared.Id, own.Id, foreign.Id, Guid.NewGuid()], DateTimeOffset.UtcNow, null, CancellationToken.None);

        Assert.Equal(0, marked);
        Assert.False(await db.PanelNotificationUserStates.AnyAsync(x => x.UserId == user));
    }

    private static PanelNotificationInput Input(string key, string message) => new(key, "SUCCESS", "ORDER", null, message);

    private static PanelNotification Row(Guid tenant, Guid user, string key, DateTimeOffset createdAt) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant,
        UserId = user,
        ClientKey = key,
        Severity = "INFO",
        Category = "OTHER",
        Title = key,
        Message = key,
        CreatedAt = createdAt.ToUniversalTime(),
        UpdatedAt = createdAt.ToUniversalTime()
    };

    private PanelNotificationService Service(AppDbContext db) => new(db, TimeProvider.System);

    private async Task Save(Guid tenant, Guid user, params PanelNotificationInput[] items)
    {
        await using var db = fixture.CreateContext();
        var result = await Service(db).SaveAsync(tenant, user, items, CancellationToken.None);
        Assert.True(result.Succeeded);
    }

    private async Task<PageResult<PanelNotificationView>> Page(Guid tenant, Guid user, PanelNotificationQuery? query = null)
    {
        await using var db = fixture.CreateContext();
        var result = await Service(db).PageAsync(tenant, user, query ?? new(), CancellationToken.None);
        Assert.True(result.Succeeded);
        return result.Value!;
    }

    private async Task<Guid> SeedTenant()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"notify-{Guid.NewGuid():N}", DisplayName = "notify", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        CreatedTenants.Add(tenant.Id);
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync();
        return tenant.Id;
    }
}
