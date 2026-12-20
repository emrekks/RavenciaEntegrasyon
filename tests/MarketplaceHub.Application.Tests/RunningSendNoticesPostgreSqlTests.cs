using System.Text.Json;
using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner, 20 Dec 2026: "sonuçlar bildirim kutusunda olsun, buradan kalksın". A person's send leaves Çalışanlar as it ends and its
// result is the bell's: the browser that started it tells it; the server tells a send no browser told, once, after the browser's
// follow is over. An open send, an automatic one, one a newer update replaced and one started before the release are never told.
[Collection("postgres-integration")]
public sealed class RunningSendNoticesPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    // Two hours after the release that brought these notices, in whole seconds.
    private static readonly DateTimeOffset Start = RunningSendNoticePolicy.StartedFrom.ToUniversalTime().AddHours(2);

    [PostgreSqlFact]
    public async Task A_send_no_browser_told_is_told_once_after_the_browsers_follow()
    {
        var seeded = await ModelComposerGoldenPostgreSqlTests.SeedAsync(fixture, "same");
        var tenantId = seeded.Tenant.Id;
        Guid Connection(string platform) => seeded.Connections.Single(x => x.PlatformCode == platform).Id;
        var cards = seeded.Cards;
        var ids = new Dictionary<string, Guid>();
        await using (var db = fixture.CreateContext())
        {
            void Add(string name, string platform, object payload, string correlation, JobStatus status, double minute, string? code = null, string? summary = null,
                string trigger = RunningSendPolicy.UserTrigger, string jobType = MarketplaceJobTypes.ProductUpdate)
            {
                var at = Start.AddMinutes(minute);
                var job = JobEnqueuer.Add(db, new IntegrationJobRequest(tenantId, Connection(platform), jobType, JsonSerializer.Serialize(payload), $"send-notice:{name}:{Guid.NewGuid():N}", correlation, at)
                {
                    TriggerType = trigger,
                    CreatedAt = at
                });
                job.Status = status;
                job.LastErrorCode = code;
                job.LastErrorSummary = summary;
                job.CompletedAt = status is JobStatus.Pending or JobStatus.Leased or JobStatus.RetryScheduled ? null : at.AddMinutes(1);
                ids[name] = job.Id;
            }
            ProductUpdateJobPayload Update(Guid card) => new(Guid.NewGuid(), card, Guid.NewGuid(), "SUBMIT_CONTENT", "APPROVED", "hash", "", "{}", "{}", "{}", null, null);

            // Hepsiburada: the model's two colour cards; one went, one was refused.
            Add("hb-0", "HEPSIBURADA", Update(cards[0].Id), "send-1", JobStatus.Succeeded, 0);
            // Queued half a minute after the first: two jobs queued in the same millisecond would leave the send's first job (its key,
            // its card) to the random tail of their version 7 ids.
            Add("hb-1", "HEPSIBURADA", Update(cards[1].Id), "send-1", JobStatus.Blocked, 0.5, "PRODUCT_UPDATE_REJECTED", "Görsel linki geçersiz.");
            // Trendyol: the browser told it.
            Add("ty", "TRENDYOL", Update(cards[0].Id), "send-2", JobStatus.Succeeded, 1);
            // n11: still waiting for its result.
            Add("n11", "N11", Update(cards[0].Id), "send-3", JobStatus.RetryScheduled, 2, "PRODUCT_UPDATE_BATCH_PENDING");
            // Pazarama: an automatic update.
            Add("pz", "PAZARAMA", Update(cards[0].Id), "auto", JobStatus.Succeeded, 3, trigger: "scheduled");
            // Shopify: replaced by a newer update, which tells its own result.
            Add("sh", "SHOPIFY", Update(cards[0].Id), "send-4", JobStatus.Cancelled, 4, RunningSendNoticeText.SupersededCode);
            // PTT AVM: started the day before the release.
            Add("ptt", "PTTAVM", Update(cards[0].Id), "send-5", JobStatus.Succeeded, -24 * 60);
            await db.SaveChangesAsync();
            // The browser's own result of Trendyol's send names its job as told.
            db.PanelNotifications.Add(new PanelNotification
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                UserId = Guid.NewGuid(),
                ClientKey = $"{Guid.NewGuid():N}"[..20],
                Severity = "SUCCESS",
                Category = "PRODUCT",
                Title = "Güncellendi",
                Message = "Ürün Trendyol’da güncellendi.",
                Payload = JsonSerializer.Serialize(new { settledJobIds = new[] { ids["ty"].ToString() } }),
                CreatedAt = Start.AddMinutes(2),
                UpdatedAt = Start.AddMinutes(2)
            });
            await db.SaveChangesAsync();
        }

        async Task<List<PanelNotification>> TellAsync(DateTimeOffset now)
        {
            await using (var db = fixture.CreateContext()) await RunningSendNotices.RaiseAsync(db, now, CancellationToken.None);
            await using var read = fixture.CreateContext();
            return await read.PanelNotifications.AsNoTracking().Where(x => x.TenantId == tenantId && x.ClientKey.StartsWith(RunningSendNoticePolicy.KeyPrefix)).ToListAsync();
        }

        // The browser that started it may still tell it: nothing yet.
        Assert.Empty(await TellAsync(Start.AddMinutes(30)));
        var told = Assert.Single(await TellAsync(Start.AddMinutes(40)));
        Assert.Equal(RunningSendNoticePolicy.NoticeKey(ids["hb-0"]), told.ClientKey);
        Assert.Null(told.UserId);
        Assert.Equal(("WARNING", "Ürün Bilgisi Güncellemesi Kısmen Tamamlandı", "MZ300, Hepsiburada: 1 / 2 kart güncellendi, 1 kart güncellenemedi: Görsel linki geçersiz.",
            $"/products/{cards[0].Id}", "Ürünü Aç", "HEPSIBURADA", 2), (told.Severity, told.Title, told.Message, told.Href, told.ActionLabel, told.PlatformCode, told.Count));
        using (var payload = JsonDocument.Parse(told.Payload!))
        {
            Assert.Equal("Ürün Bilgisi Güncellemesi", payload.RootElement.GetProperty("operation").GetString());
            var item = Assert.Single(payload.RootElement.GetProperty("items").EnumerateArray());
            Assert.Equal(("MZ300", "error", "Görsel linki geçersiz."), (item.GetProperty("label").GetString(), item.GetProperty("result").GetString(), item.GetProperty("reason").GetString()));
        }
        // Once: a later pass writes nothing more.
        Assert.Single(await TellAsync(Start.AddMinutes(60)));
        // Every person's bell pulls it with the other server notices.
        await using (var db = fixture.CreateContext())
            Assert.Contains(await new PanelNotificationService(db, TimeProvider.System).NewOrdersAsync(tenantId, Guid.CreateVersion7(), CancellationToken.None),
                view => view.ClientKey == told.ClientKey);
    }
}
