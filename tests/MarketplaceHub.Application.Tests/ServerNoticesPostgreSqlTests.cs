using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-020: the server's shared bell notices go through one door (ServerNotices). These pin what each repeat rule does to a row
// the producers wrote with their own SQL before (the same columns change, the same marks reset), the dedupe on (tenant, key),
// the payload cap, the store name clip, that a person's own row is never touched, and that Read reads only shared unread rows.
[Collection("postgres-integration")]
public sealed class ServerNoticesPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>, IAsyncLifetime
{
    private static readonly System.Collections.Concurrent.ConcurrentBag<Guid> CreatedTenants = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        var tenantIds = CreatedTenants.ToArray();
        if (tenantIds.Length == 0) return;
        await using var db = fixture.CreateContext();
        await db.PanelNotificationUserStates.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
        await db.PanelNotifications.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
    }

    private async Task<Guid> TenantAsync(string name)
    {
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{name}-{Guid.NewGuid():N}", DisplayName = name, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        CreatedTenants.Add(tenant.Id);
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync();
        return tenant.Id;
    }

    private static ServerNotices.Notice First(Guid tenantId, string key, DateTimeOffset at) =>
        new(tenantId, key, PanelNotificationSeverities.Warning, "JOB", "İlk Başlık", "İlk mesaj", "/operations?ilk=1", "İlk Eylem", "TRENDYOL", "Mağaza", 1, "{\"a\":1}", at);

    private static ServerNotices.Notice Second(Guid tenantId, string key, DateTimeOffset at) =>
        new(tenantId, key, PanelNotificationSeverities.Error, "ORDER", "İkinci Başlık", "İkinci mesaj", "/operations?ikinci=1", "İkinci Eylem", "HEPSIBURADA", "Başka Mağaza", 5, "{\"b\":2}", at);

    private async Task<int> WriteAsync(ServerNotices.Notice notice, ServerNotices.Repeat repeat)
    {
        await using var db = fixture.CreateContext();
        return await ServerNotices.WriteAsync(db, notice, repeat, CancellationToken.None);
    }

    private async Task<PanelNotification> RowAsync(Guid tenantId, string key)
    {
        await using var db = fixture.CreateContext();
        return await db.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.ClientKey == key);
    }

    // The notice was read and dismissed by the tenant and by one person, as the bell does.
    private async Task MarkAsync(Guid tenantId, string key, Guid userId, DateTimeOffset at)
    {
        await using var db = fixture.CreateContext();
        var row = await db.PanelNotifications.SingleAsync(x => x.TenantId == tenantId && x.ClientKey == key);
        row.ReadAt = at;
        row.DismissedAt = at;
        db.PanelNotificationUserStates.Add(new PanelNotificationUserState { TenantId = tenantId, NotificationId = row.Id, UserId = userId, ReadAt = at, DismissedAt = at });
        await db.SaveChangesAsync();
    }

    private async Task<PanelNotificationUserState> MarkOfAsync(Guid userId)
    {
        await using var db = fixture.CreateContext();
        return await db.PanelNotificationUserStates.AsNoTracking().SingleAsync(x => x.UserId == userId);
    }

    [PostgreSqlFact]
    public async Task Keep_writes_the_row_once_and_a_repeat_changes_nothing()
    {
        var tenantId = await TenantAsync("notice-keep");
        var at = fixture.Now.AddMinutes(-10);
        Assert.Equal(1, await WriteAsync(First(tenantId, "k:keep", at), ServerNotices.Repeat.Keep));
        Assert.Equal(0, await WriteAsync(Second(tenantId, "k:keep", at.AddMinutes(5)), ServerNotices.Repeat.Keep));

        var row = await RowAsync(tenantId, "k:keep");
        Assert.Null(row.UserId);
        Assert.Equal(("İlk Başlık", "İlk mesaj", PanelNotificationSeverities.Warning, "JOB", 1), (row.Title, row.Message, row.Severity, row.Category, row.Count));
        Assert.Equal(("/operations?ilk=1", "İlk Eylem", "TRENDYOL", "Mağaza", "{\"a\":1}"), (row.Href, row.ActionLabel, row.PlatformCode, row.StoreName, row.Payload));
        Assert.Equal(at.UtcTicks / 10, row.CreatedAt.UtcTicks / 10);
        Assert.Equal(at.UtcTicks / 10, row.UpdatedAt.UtcTicks / 10);
        Assert.Null(row.ReadAt);
    }

    [PostgreSqlFact]
    public async Task Grow_changes_message_count_payload_and_time_and_keeps_every_read_mark()
    {
        var tenantId = await TenantAsync("notice-grow");
        var userId = Guid.CreateVersion7();
        var at = fixture.Now.AddMinutes(-10);
        await WriteAsync(First(tenantId, "k:grow", at), ServerNotices.Repeat.Grow);
        await MarkAsync(tenantId, "k:grow", userId, at);
        Assert.Equal(1, await WriteAsync(Second(tenantId, "k:grow", at.AddMinutes(5)), ServerNotices.Repeat.Grow));

        var row = await RowAsync(tenantId, "k:grow");
        Assert.Equal(("İkinci mesaj", 5, "{\"b\":2}"), (row.Message, row.Count, row.Payload));
        Assert.Equal(("İlk Başlık", PanelNotificationSeverities.Warning, "/operations?ilk=1", "İlk Eylem", "Mağaza"), (row.Title, row.Severity, row.Href, row.ActionLabel, row.StoreName));
        Assert.Equal(at.AddMinutes(5).UtcTicks / 10, row.UpdatedAt.UtcTicks / 10);
        Assert.Equal(at.UtcTicks / 10, row.CreatedAt.UtcTicks / 10);
        Assert.NotNull(row.ReadAt);
        Assert.NotNull((await MarkOfAsync(userId)).ReadAt);
    }

    [PostgreSqlFact]
    public async Task GrowUnread_is_unread_again_for_the_tenant_and_every_person_but_stays_dismissed()
    {
        var tenantId = await TenantAsync("notice-grow-unread");
        var userId = Guid.CreateVersion7();
        var at = fixture.Now.AddMinutes(-10);
        await WriteAsync(First(tenantId, "k:grow-unread", at), ServerNotices.Repeat.GrowUnread);
        await MarkAsync(tenantId, "k:grow-unread", userId, at);
        await WriteAsync(Second(tenantId, "k:grow-unread", at.AddMinutes(5)), ServerNotices.Repeat.GrowUnread);

        var row = await RowAsync(tenantId, "k:grow-unread");
        Assert.Equal(("İkinci mesaj", 5), (row.Message, row.Count));
        Assert.Null(row.ReadAt);
        Assert.NotNull(row.DismissedAt);
        var mark = await MarkOfAsync(userId);
        Assert.Null(mark.ReadAt);
        Assert.NotNull(mark.DismissedAt);
    }

    [PostgreSqlFact]
    public async Task Refresh_changes_what_the_notice_says_and_keeps_its_title_count_and_marks()
    {
        var tenantId = await TenantAsync("notice-refresh");
        var userId = Guid.CreateVersion7();
        var at = fixture.Now.AddMinutes(-10);
        await WriteAsync(First(tenantId, "k:refresh", at), ServerNotices.Repeat.Refresh);
        await MarkAsync(tenantId, "k:refresh", userId, at);
        await WriteAsync(Second(tenantId, "k:refresh", at.AddMinutes(5)), ServerNotices.Repeat.Refresh);

        var row = await RowAsync(tenantId, "k:refresh");
        Assert.Equal(("İkinci mesaj", "/operations?ikinci=1", "İkinci Eylem", "Başka Mağaza", "{\"b\":2}"), (row.Message, row.Href, row.ActionLabel, row.StoreName, row.Payload));
        Assert.Equal(("İlk Başlık", PanelNotificationSeverities.Warning, "TRENDYOL", 1), (row.Title, row.Severity, row.PlatformCode, row.Count));
        Assert.NotNull(row.ReadAt);
        Assert.NotNull((await MarkOfAsync(userId)).ReadAt);
    }

    [PostgreSqlFact]
    public async Task Reopen_says_it_all_again_and_is_new_for_everyone()
    {
        var tenantId = await TenantAsync("notice-reopen");
        var userId = Guid.CreateVersion7();
        var at = fixture.Now.AddMinutes(-10);
        await WriteAsync(First(tenantId, "k:reopen", at), ServerNotices.Repeat.Reopen);
        await MarkAsync(tenantId, "k:reopen", userId, at);
        await WriteAsync(Second(tenantId, "k:reopen", at.AddMinutes(5)), ServerNotices.Repeat.Reopen);

        var row = await RowAsync(tenantId, "k:reopen");
        Assert.Equal(("İkinci Başlık", "İkinci mesaj", PanelNotificationSeverities.Error, "/operations?ikinci=1", "İkinci Eylem", 5), (row.Title, row.Message, row.Severity, row.Href, row.ActionLabel, row.Count));
        // The store, platform and payload stay as first written (the re-activation notice's own rule).
        Assert.Equal(("Mağaza", "TRENDYOL", "{\"a\":1}"), (row.StoreName, row.PlatformCode, row.Payload));
        Assert.Null(row.ReadAt);
        Assert.Null(row.DismissedAt);
        var mark = await MarkOfAsync(userId);
        Assert.Null(mark.ReadAt);
        Assert.Null(mark.DismissedAt);
    }

    [PostgreSqlFact]
    public async Task Renew_is_a_notice_of_the_writes_own_time()
    {
        var tenantId = await TenantAsync("notice-renew");
        var userId = Guid.CreateVersion7();
        var at = fixture.Now.AddDays(-6);
        await WriteAsync(First(tenantId, "k:renew", at), ServerNotices.Repeat.Renew);
        await MarkAsync(tenantId, "k:renew", userId, at);
        await WriteAsync(Second(tenantId, "k:renew", fixture.Now), ServerNotices.Repeat.Renew);

        var row = await RowAsync(tenantId, "k:renew");
        Assert.Equal(("İkinci Başlık", "İkinci mesaj", "Başka Mağaza", "{\"b\":2}", 5), (row.Title, row.Message, row.StoreName, row.Payload, row.Count));
        Assert.Equal((row.UpdatedAt, null, null), (row.CreatedAt, row.ReadAt, row.DismissedAt));
        Assert.True(row.CreatedAt > at.AddDays(5));
        Assert.Null((await MarkOfAsync(userId)).ReadAt);
    }

    [PostgreSqlFact]
    public async Task Restate_tells_the_outcome_again_and_keeps_the_category_store_and_every_mark()
    {
        var tenantId = await TenantAsync("notice-restate");
        var userId = Guid.CreateVersion7();
        var at = fixture.Now.AddMinutes(-10);
        await WriteAsync(First(tenantId, "k:restate", at), ServerNotices.Repeat.Keep);
        await MarkAsync(tenantId, "k:restate", userId, at);
        Assert.Equal(1, await WriteAsync(Second(tenantId, "k:restate", at.AddMinutes(5)), ServerNotices.Repeat.Restate));

        var row = await RowAsync(tenantId, "k:restate");
        Assert.Equal(("İkinci Başlık", "İkinci mesaj", PanelNotificationSeverities.Error, "/operations?ikinci=1", "İkinci Eylem", "HEPSIBURADA", 5, "{\"b\":2}"),
            (row.Title, row.Message, row.Severity, row.Href, row.ActionLabel, row.PlatformCode, row.Count, row.Payload));
        Assert.Equal(("JOB", "Mağaza"), (row.Category, row.StoreName));
        Assert.Equal(at.UtcTicks / 10, row.CreatedAt.UtcTicks / 10);
        Assert.Equal(at.AddMinutes(5).UtcTicks / 10, row.UpdatedAt.UtcTicks / 10);
        Assert.NotNull(row.ReadAt);
        Assert.NotNull(row.DismissedAt);
        Assert.NotNull((await MarkOfAsync(userId)).ReadAt);
    }

    private static ServerNotices.Notice Numbered(Guid tenantId, string stem, string title, DateTimeOffset at) =>
        new(tenantId, stem, PanelNotificationSeverities.Error, "INVOICE", title, "Fatura mesajı", "/invoices?ara=1", "Faturaya Git", "TRENDYOL", "  Mağaza  ", 1, "{\"n\":1}", at);

    private static readonly string[] OpenSeverities = [PanelNotificationSeverities.Error, PanelNotificationSeverities.Warning];

    [PostgreSqlFact]
    public async Task A_numbered_notice_is_raised_once_while_open_and_comes_back_as_the_next_number()
    {
        var tenantId = await TenantAsync("notice-numbered");
        var stem = $"invoice-problem:{Guid.NewGuid():N}:delivery-failed:";
        var at = fixture.Now.AddMinutes(-10);
        await using (var db = fixture.CreateContext())
        {
            Assert.Equal(1, await ServerNotices.RaiseNumberedAsync(db, Numbered(tenantId, stem, "Birinci", at), OpenSeverities, CancellationToken.None));
            // Still open: nothing is added.
            Assert.Equal(0, await ServerNotices.RaiseNumberedAsync(db, Numbered(tenantId, stem, "İkinci", at.AddMinutes(1)), OpenSeverities, CancellationToken.None));
            Assert.Equal(1, await ServerNotices.SettleNumberedAsync(db, tenantId, stem, OpenSeverities, PanelNotificationSeverities.Success, "Çözüldü", "Teslim edildi.", "{\"s\":1}", at.AddMinutes(2), CancellationToken.None));
            // Settled already: closing again changes nothing.
            Assert.Equal(0, await ServerNotices.SettleNumberedAsync(db, tenantId, stem, OpenSeverities, PanelNotificationSeverities.Success, "Çözüldü", "Teslim edildi.", null, at.AddMinutes(3), CancellationToken.None));
            Assert.Equal(1, await ServerNotices.RaiseNumberedAsync(db, Numbered(tenantId, stem, "Üçüncü", at.AddMinutes(4)), OpenSeverities, CancellationToken.None));
            await Assert.ThrowsAsync<ArgumentException>(() => ServerNotices.RaiseNumberedAsync(db, Numbered(tenantId, "no-colon", "X", at), OpenSeverities, CancellationToken.None));
        }

        var first = await RowAsync(tenantId, stem + "1");
        Assert.Equal((PanelNotificationSeverities.Success, "Çözüldü", "Teslim edildi.", "{\"s\":1}"), (first.Severity, first.Title, first.Message, first.Payload));
        Assert.Equal(("INVOICE", "/invoices?ara=1", "Faturaya Git", "Mağaza"), (first.Category, first.Href, first.ActionLabel, first.StoreName));
        Assert.Equal(at.UtcTicks / 10, first.CreatedAt.UtcTicks / 10);
        Assert.Equal(at.AddMinutes(2).UtcTicks / 10, first.UpdatedAt.UtcTicks / 10);
        var second = await RowAsync(tenantId, stem + "2");
        Assert.Equal((PanelNotificationSeverities.Error, "Üçüncü", "{\"n\":1}"), (second.Severity, second.Title, second.Payload));
        await using var read = fixture.CreateContext();
        Assert.Equal(2, await read.PanelNotifications.CountAsync(x => x.TenantId == tenantId && x.ClientKey.StartsWith(stem)));
    }

    [PostgreSqlFact]
    public async Task Merge_keeps_the_first_raise_never_shrinks_the_count_and_a_grown_shared_burst_is_unread_for_everyone()
    {
        var tenantId = await TenantAsync("notice-merge");
        var reader = Guid.CreateVersion7();
        var at = fixture.Now.AddMinutes(-10);
        ServerNotices.Notice Browser(int count, string? payload, DateTimeOffset sent) =>
            new(tenantId, "k:merge", PanelNotificationSeverities.Warning, "OTHER", "Tarayıcı", $"{count} sorun", Count: count, Payload: payload, At: sent);
        await using (var db = fixture.CreateContext())
            Assert.Equal(1, await ServerNotices.MergeAsync(db, Browser(2, "{\"p\":1}", at), null, at.AddMinutes(-1), read: false, CancellationToken.None));
        await MarkAsync(tenantId, "k:merge", reader, at);
        await using (var db = fixture.CreateContext())
        {
            // A smaller count and no payload: the count and payload stay, the row stays read.
            await ServerNotices.MergeAsync(db, Browser(1, null, at.AddMinutes(1)), null, at.AddMinutes(1), read: false, CancellationToken.None);
        }
        var kept = await RowAsync(tenantId, "k:merge");
        Assert.Equal((2, "{\"p\":1}"), (kept.Count, kept.Payload));
        Assert.Equal(at.AddMinutes(-1).UtcTicks / 10, kept.CreatedAt.UtcTicks / 10);
        Assert.NotNull(kept.ReadAt);
        Assert.NotNull((await MarkOfAsync(reader)).ReadAt);
        await using (var db = fixture.CreateContext())
            await ServerNotices.MergeAsync(db, Browser(5, null, at.AddMinutes(2)), null, at.AddMinutes(2), read: false, CancellationToken.None);
        var grown = await RowAsync(tenantId, "k:merge");
        Assert.Equal((5, "5 sorun"), (grown.Count, grown.Message));
        Assert.Null(grown.ReadAt);
        Assert.NotNull(grown.DismissedAt);
        Assert.Null((await MarkOfAsync(reader)).ReadAt);
        // A person's own notice never takes the shared row's key over.
        await using (var db = fixture.CreateContext())
            Assert.Equal(0, await ServerNotices.MergeAsync(db, Browser(9, null, at.AddMinutes(3)), reader, at.AddMinutes(3), read: true, CancellationToken.None));
        Assert.Null((await RowAsync(tenantId, "k:merge")).UserId);
    }

    [PostgreSqlFact]
    public async Task A_long_payload_is_dropped_unless_kept_whole_the_store_name_is_cut_and_no_time_takes_the_databases()
    {
        var tenantId = await TenantAsync("notice-rules");
        var longPayload = $"{{\"keys\":\"{new string('x', PanelNotificationPolicy.MaximumPayloadLength)}\"}}";
        var store = "  " + new string('M', 200) + "  ";
        await WriteAsync(new ServerNotices.Notice(tenantId, "k:long", PanelNotificationSeverities.Info, "JOB", "T", "M", StoreName: store, Payload: longPayload), ServerNotices.Repeat.Keep);
        await WriteAsync(new ServerNotices.Notice(tenantId, "k:whole", PanelNotificationSeverities.Info, "JOB", "T", "M", StoreName: "   ", Payload: longPayload, WholePayload: true), ServerNotices.Repeat.Keep);

        var dropped = await RowAsync(tenantId, "k:long");
        Assert.Null(dropped.Payload);
        Assert.Equal(new string('M', ServerNotices.StoreNameLength), dropped.StoreName);
        // No time given: the database's own (now()), not an empty one.
        Assert.True(dropped.CreatedAt > DateTimeOffset.UtcNow.AddDays(-1));
        var whole = await RowAsync(tenantId, "k:whole");
        Assert.Equal(longPayload, whole.Payload);
        Assert.Null(whole.StoreName);
    }

    [PostgreSqlFact]
    public async Task A_persons_own_row_with_the_key_is_never_touched_and_another_tenants_key_is_its_own()
    {
        var tenantId = await TenantAsync("notice-own");
        var stranger = await TenantAsync("notice-stranger");
        var userId = Guid.CreateVersion7();
        var at = fixture.Now.AddMinutes(-10);
        await using (var seed = fixture.CreateContext())
        {
            seed.PanelNotifications.Add(new PanelNotification
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                UserId = userId,
                ClientKey = "k:own",
                Severity = PanelNotificationSeverities.Info,
                Category = "OTHER",
                Title = "Kendi",
                Message = "Kendi mesajı",
                CreatedAt = at,
                UpdatedAt = at
            });
            await seed.SaveChangesAsync();
        }
        foreach (var repeat in Enum.GetValues<ServerNotices.Repeat>())
            Assert.Equal(0, await WriteAsync(Second(tenantId, "k:own", at.AddMinutes(5)), repeat));
        var own = await RowAsync(tenantId, "k:own");
        Assert.Equal((userId, "Kendi mesajı"), (own.UserId, own.Message));

        Assert.Equal(1, await WriteAsync(First(stranger, "k:own", at), ServerNotices.Repeat.Keep));
        Assert.Null((await RowAsync(stranger, "k:own")).UserId);
    }

    [PostgreSqlFact]
    public async Task Read_reads_the_tenants_unread_shared_rows_of_the_keys_only()
    {
        var tenantId = await TenantAsync("notice-read");
        var stranger = await TenantAsync("notice-read-stranger");
        var at = fixture.Now.AddMinutes(-10);
        foreach (var key in new[] { "k:a", "k:b", "k:c" }) await WriteAsync(First(tenantId, key, at), ServerNotices.Repeat.Keep);
        await WriteAsync(First(stranger, "k:a", at), ServerNotices.Repeat.Keep);

        await using (var db = fixture.CreateContext())
        {
            Assert.Equal(2, await ServerNotices.ReadAsync(db, tenantId, ["k:a", "k:b", "k:missing"], fixture.Now, CancellationToken.None));
            Assert.Equal(0, await ServerNotices.ReadAsync(db, tenantId, ["k:a"], fixture.Now, CancellationToken.None));
            Assert.Equal(0, await ServerNotices.ReadAsync(db, tenantId, [], fixture.Now, CancellationToken.None));
        }
        Assert.NotNull((await RowAsync(tenantId, "k:a")).ReadAt);
        Assert.NotNull((await RowAsync(tenantId, "k:b")).ReadAt);
        Assert.Null((await RowAsync(tenantId, "k:c")).ReadAt);
        Assert.Null((await RowAsync(stranger, "k:a")).ReadAt);
    }
}
