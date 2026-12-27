using System.Text.Json;
using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Shopify;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Çalışanlar's marketplace sends (owner, 19 Dec 2026: MZ048's Trendyol update waited for Trendyol's result while the popover
// said "Çalışan İşlem Yok"): a person's open sends, one row per store and send, named by the model; the automatic sends, the
// ended jobs and the bulk return decision's jobs (a background run of their own) are never listed, except an open automatic
// job the browser was answered with (a price/stock send that reused it).
[Collection("postgres-integration")]
public sealed class RunningSendsPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task A_persons_open_sends_are_listed_one_row_a_store_and_send_by_their_model()
    {
        var seeded = await ModelComposerGoldenPostgreSqlTests.SeedAsync(fixture, "same");
        var tenantId = seeded.Tenant.Id;
        // Whole seconds: PostgreSQL keeps microseconds, the seed's clock carries ticks.
        var start = DateTimeOffset.FromUnixTimeSeconds(seeded.Now.ToUnixTimeSeconds()).AddMinutes(-30);
        Guid Connection(string platform) => seeded.Connections.Single(x => x.PlatformCode == platform).Id;
        var cards = seeded.Cards;
        Guid other;
        Guid[] variantsOf0, variantsOf1;
        await using (var db = fixture.CreateContext())
        {
            // A card of another model (MZ999), for a sale status change of two models.
            var card = new Product { Id = Guid.CreateVersion7(), TenantId = tenantId, Title = "Kadın Siyah Etek", Description = "Etek", BrandId = cards[0].BrandId, Status = ProductStatus.Active, CreatedAt = start, UpdatedAt = start, Version = 1 };
            db.Products.Add(card);
            db.ProductVariants.Add(new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenantId, ProductId = card.Id, SortOrder = 0, Sku = $"MZ999-{card.Id:N}"[..20], SkuNormalized = $"MZ999-{card.Id:N}"[..20], ModelCode = "MZ999", OptionSignature = "Renk: Siyah", Status = ProductStatus.Active, CreatedAt = start, UpdatedAt = start, Version = 1 });
            await db.SaveChangesAsync();
            other = card.Id;
            variantsOf0 = await db.ProductVariants.Where(x => x.TenantId == tenantId && x.ProductId == cards[0].Id).OrderBy(x => x.SortOrder).Select(x => x.Id).ToArrayAsync();
            variantsOf1 = await db.ProductVariants.Where(x => x.TenantId == tenantId && x.ProductId == cards[1].Id).OrderBy(x => x.SortOrder).Select(x => x.Id).ToArrayAsync();
        }
        var variantOf2 = await VariantOfAsync(tenantId, cards[2].Id);

        var minute = 0;
        var keys = new Dictionary<string, Guid>();
        await using (var db = fixture.CreateContext())
        {
            void Add(string name, string platform, string jobType, object payload, string correlation, JobStatus status = JobStatus.Pending, string? code = null, string? trigger = RunningSendPolicy.UserTrigger)
            {
                var job = JobEnqueuer.Add(db, new IntegrationJobRequest(tenantId, Connection(platform), jobType, JsonSerializer.Serialize(payload), $"running-sends:{name}:{Guid.NewGuid():N}", correlation, start)
                {
                    TriggerType = trigger,
                    CreatedAt = start.AddMinutes(++minute)
                });
                job.Status = status;
                job.LastErrorCode = code;
                keys[name] = job.Id;
            }
            ProductUpdateJobPayload Update(Guid card, IReadOnlyList<string>? fields = null) => new(Guid.NewGuid(), card, Guid.NewGuid(), "SUBMIT_CONTENT", "APPROVED", "hash", "", "{}", "{}", "{}", null, null, Fields: fields);
            PriceInventoryJobPayload PriceStock(Guid? variant = null, Guid? card = null, bool holdPrice = false, IReadOnlyList<Guid>? lines = null) =>
                new(Guid.NewGuid(), Guid.Empty, "SUBMIT", "hash", "{}", [.. (lines ?? []).Select(id => new PriceInventoryPushLine(id, Guid.NewGuid(), "869", 1m, 900m, 630m, "TRY", 1, 1, "hash"))], null, null, variant, card, Manual: true, HoldPrice: holdPrice);

            // Trendyol: one "Platformlarda Güncelle" of the model's two colour cards (one send), waiting for the batch result.
            Add("ty-update-0", "TRENDYOL", MarketplaceJobTypes.ProductUpdate, Update(cards[0].Id), "send-1", JobStatus.RetryScheduled, "PRODUCT_UPDATE_BATCH_PENDING");
            Add("ty-update-1", "TRENDYOL", MarketplaceJobTypes.ProductUpdate, Update(cards[1].Id), "send-1", JobStatus.RetryScheduled, "PRODUCT_UPDATE_GROUP_PENDING");
            // Never listed: an automatic update, a person's update that ended or was stopped, a return decision.
            Add("ty-automatic", "TRENDYOL", MarketplaceJobTypes.ProductUpdate, Update(cards[2].Id), "auto", trigger: null);
            Add("ty-ended", "TRENDYOL", MarketplaceJobTypes.ProductUpdate, Update(cards[2].Id), "send-9", JobStatus.Succeeded);
            Add("ty-blocked", "TRENDYOL", MarketplaceJobTypes.ProductUpdate, Update(cards[2].Id), "send-8", JobStatus.Blocked, "PRODUCT_UPDATE_BATCH_FAILED");
            Add("ty-return", "TRENDYOL", MarketplaceJobTypes.ReturnAction, new { ClaimId = Guid.NewGuid() }, "send-7");
            Add("ty-automatic-stock", "TRENDYOL", MarketplaceJobTypes.PriceInventorySync, PriceStock(variant: variantOf2), "auto-2", trigger: null);
            // Hepsiburada: the pictures alone, being sent.
            Add("hb-pictures", "HEPSIBURADA", MarketplaceJobTypes.ProductUpdate, Update(cards[0].Id, ["IMAGES"]), "send-2", JobStatus.Leased);
            // n11: "Stok ve Fiyatı Gönder" of a variant, and the stock alone of a card.
            Add("n11-variant", "N11", MarketplaceJobTypes.PriceInventorySync, PriceStock(variant: variantOf2), "send-3");
            Add("n11-stock", "N11", MarketplaceJobTypes.PriceInventorySync, PriceStock(card: cards[0].Id, holdPrice: true), "send-4", JobStatus.RetryScheduled, "TRENDYOL_RATE_LIMITED");
            // Pazarama: a sale close of two models.
            Add("pz-close", "PAZARAMA", MarketplaceJobTypes.ProductArchive, new SaleStatusJobPayload(Guid.NewGuid(), ["1", "2"], true, start,
                [new SaleStatusUnit("a", "MZ300", ["1"], "1", [cards[0].Id]), new SaleStatusUnit("b", "MZ999", ["2"], "2", [other])]), "send-5", JobStatus.RetryScheduled, "PRODUCT_ARCHIVE_BATCH_PENDING");
            // PTT AVM: a resend whose lines name the model's variants.
            Add("ptt-resend", "PTTAVM", MarketplaceJobTypes.PriceInventorySync, PriceStock(lines: [variantsOf0[0], variantsOf1[1]]), "send-6");
            // Shopify: "Platformlarda Güncelle" (the publication marked update-only) and a publication.
            Add("sh-update", "SHOPIFY", MarketplaceJobTypes.ProductCreate, new ProductPublicationJobPayload(Guid.NewGuid(), cards[1].Id, Guid.NewGuid(), "PUBLISH", "hash", ShopifyHttpClient.MarkUpdateOnly("""{"input":{"title":"x"}}"""), null, null), "send-10");
            Add("sh-publish", "SHOPIFY", MarketplaceJobTypes.ProductCreate, new ProductPublicationJobPayload(Guid.NewGuid(), other, Guid.NewGuid(), "PUBLISH", "hash", """{"input":{"title":"y"}}""", null, null), "send-11", JobStatus.RetryScheduled, "PRODUCT_APPROVAL_PENDING");
            await db.SaveChangesAsync();
        }

        IReadOnlyList<RunningSendView> sends;
        await using (var db = fixture.CreateContext())
            // This browser was answered with the automatic stock job (its send reused it) and an ended one, and names one of nobody's.
            sends = await new BackgroundRunService(db, TimeProvider.System).RunningSendsAsync(tenantId, [keys["ty-automatic-stock"], keys["ty-ended"], Guid.NewGuid()], CancellationToken.None);

        string Key(string name) => $"{keys[name]:N}";
        Assert.Equal([
            new RunningSendView(Key("sh-publish"), "SHOPIFY", RunningSendPolicy.Publish, RunningSendPolicy.AwaitingApproval, "MZ999", 1, other, start.AddMinutes(14)),
            new RunningSendView(Key("sh-update"), "SHOPIFY", RunningSendPolicy.Update, RunningSendPolicy.Queued, "MZ300", 1, cards[1].Id, start.AddMinutes(13)),
            new RunningSendView(Key("pz-close"), "PAZARAMA", RunningSendPolicy.SaleClose, RunningSendPolicy.AwaitingResult, null, 2, null, start.AddMinutes(11)),
            new RunningSendView(Key("n11-stock"), "N11", RunningSendPolicy.Stock, RunningSendPolicy.Retrying, "MZ300", 1, cards[0].Id, start.AddMinutes(10)),
            new RunningSendView(Key("n11-variant"), "N11", RunningSendPolicy.PriceStock, RunningSendPolicy.Queued, "MZ300", 1, cards[2].Id, start.AddMinutes(9)),
            new RunningSendView(Key("hb-pictures"), "HEPSIBURADA", RunningSendPolicy.Pictures, RunningSendPolicy.Sending, "MZ300", 1, cards[0].Id, start.AddMinutes(8)),
            new RunningSendView(Key("ty-automatic-stock"), "TRENDYOL", RunningSendPolicy.PriceStock, RunningSendPolicy.Queued, "MZ300", 1, cards[2].Id, start.AddMinutes(7)),
            new RunningSendView(Key("ty-update-0"), "TRENDYOL", RunningSendPolicy.Update, RunningSendPolicy.AwaitingResult, "MZ300", 1, cards[0].Id, start.AddMinutes(1))
        ], sends.Where(send => send.Key != Key("ptt-resend")).ToList());
        // A resend names its lines' variants: both of the same model, so it is about MZ300.
        var resend = Assert.Single(sends, send => send.Key == Key("ptt-resend"));
        Assert.Equal(("PTTAVM", RunningSendPolicy.PriceStock, RunningSendPolicy.Queued, "MZ300", 1), (resend.PlatformCode, resend.Operation, resend.State, resend.Subject, resend.Products));
        Assert.Contains(resend.ProductId!.Value, new[] { cards[0].Id, cards[1].Id });
    }

    // Owner, 20 Dec 2026: "sonuçlar bildirim kutusunda olsun, buradan kalksın": a run that ended a moment ago is not listed; its
    // end notice tells it.
    [PostgreSqlFact]
    public async Task Only_the_background_runs_going_on_are_listed()
    {
        var seeded = await ModelComposerGoldenPostgreSqlTests.SeedAsync(fixture, "same");
        var now = DateTimeOffset.UtcNow;
        BackgroundRun Run(string title, string status) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = seeded.Tenant.Id,
            ActorUserId = Guid.NewGuid(),
            Kind = BackgroundRunKinds.ReturnBulkApprove,
            Title = title,
            Status = status,
            Total = 2,
            CreatedAt = now.AddMinutes(-1),
            CompletedAt = status == BackgroundRunStatuses.Completed ? now : null
        };
        await using (var db = fixture.CreateContext())
        {
            db.Set<BackgroundRun>().AddRange(Run("Toplu İade Kabulü", BackgroundRunStatuses.Running), Run("Toplu İade Reddi", BackgroundRunStatuses.Completed));
            await db.SaveChangesAsync();
        }
        await using (var read = fixture.CreateContext())
            Assert.Equal(["Toplu İade Kabulü"], (await new BackgroundRunService(read, TimeProvider.System).ActiveAsync(seeded.Tenant.Id, CancellationToken.None)).Select(run => run.Title));
    }

    [PostgreSqlFact]
    public async Task Nothing_is_listed_when_no_person_has_a_send_going_on()
    {
        var seeded = await ModelComposerGoldenPostgreSqlTests.SeedAsync(fixture, "same");
        await using var db = fixture.CreateContext();
        Assert.Empty(await new BackgroundRunService(db, TimeProvider.System).RunningSendsAsync(seeded.Tenant.Id, [], CancellationToken.None));
    }

    private async Task<Guid> VariantOfAsync(Guid tenantId, Guid cardId)
    {
        await using var db = fixture.CreateContext();
        return await db.ProductVariants.Where(x => x.TenantId == tenantId && x.ProductId == cardId).OrderBy(x => x.SortOrder).Select(x => x.Id).FirstAsync();
    }
}
