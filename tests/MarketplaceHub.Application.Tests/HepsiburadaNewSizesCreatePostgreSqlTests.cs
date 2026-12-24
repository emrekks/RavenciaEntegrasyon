using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Live 1 Dec 2026: Yayınla of a Hepsiburada card already on sale sent only its new sizes (one per colour). Two of the
// colours ended in manual review on a status line with an empty productStatus but importStatus FAILED, and every
// colour's approval check cancelled itself as superseded at once, because the sizes the file did not carry hold an
// earlier payload's hash. Synthetic data only.
[Collection("postgres-integration")]
public sealed class HepsiburadaNewSizesCreatePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task ANewSizeAccepted_IsFollowedByItsApprovalCheck_WhileTheSizesOnSaleAreLeftOut()
    {
        var seed = await SeedCardAsync("hb-new-ok");
        var port = new Port { Operation = new("trk-ok", "COMPLETED", [new(seed.NewSku, true, null, null, false, "WAITING")]) };

        var created = await RunAsync(seed, port, MarketplaceJobTypes.ProductCreate, seed.JobId);

        Assert.NotEqual(JobCompletionKind.ManualReview, created.Kind);
        await using var db = fixture.CreateContext();
        var approval = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile);
        var approvalPayload = JsonSerializer.Deserialize<ProductApprovalReconciliationJobPayload>(approval.PayloadJson)!;
        Assert.Equal([seed.KeptVariantId], approvalPayload.NotSentVariantIds);

        var checkedOnce = await RunAsync(seed, port, MarketplaceJobTypes.ProductApprovalReconcile, approval.Id);
        Assert.NotEqual("PRODUCT_APPROVAL_SUPERSEDED", checkedOnce.ErrorCode);
        // The size on sale keeps its own state.
        var kept = await db.MarketplaceListingStates.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.VariantId == seed.KeptVariantId);
        Assert.Equal(("UNKNOWN", "H-OLD"), (kept.ActualStatus, kept.PayloadHash));
    }

    // Scan 1 Dec 2026, live finding 2: a new size Hepsiburada answered MATCHED was linked and sent stock four minutes later,
    // before its listing existed (ListingNotFound). The link now waits for the listing (LISTING_PENDING, no price or stock).
    [PostgreSqlFact]
    public async Task ANewSizeHepsiburadaMatched_IsLinkedAsWaitingForItsListing()
    {
        var seed = await SeedCardAsync("hb-new-matched");
        var port = new Port { Operation = new("trk", "COMPLETED", [new(seed.NewSku, true, "HBCV-NEW-1", null, false, "MATCHED")]) };
        await RunAsync(seed, port, MarketplaceJobTypes.ProductCreate, seed.JobId);
        Guid approvalId;
        await using (var db = fixture.CreateContext())
            approvalId = (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile)).Id;

        await RunAsync(seed, port, MarketplaceJobTypes.ProductApprovalReconcile, approvalId);

        await using var after = fixture.CreateContext();
        var link = await after.MarketplaceVariantLinks.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.VariantId == seed.NewVariantId);
        Assert.Equal(("HBCV-NEW-1", MarketplaceVariantLinkHealth.ListingPending), (link.ExternalId, link.HealthStatus));
        Assert.True(MarketplaceVariantLinkHealth.SkipsPush(link.HealthStatus, variantScoped: true));
        Assert.False(MarketplaceVariantLinkHealth.IsBroken(link.HealthStatus));
    }

    // Owner question of 22 Dec 2026 (CreatedOfferPrices): the first listing read that shows the new size at the price its own create
    // carried records that price as sent; the size already on sale, which that create did not carry, keeps nothing recorded.
    [PostgreSqlFact]
    public async Task ANewSizeHepsiburadaMatched_HasItsCreatePriceRecordedAsSent()
    {
        var seed = await SeedCardAsync("hb-new-price");
        await using (var db = fixture.CreateContext())
        {
            foreach (var variantId in new[] { seed.KeptVariantId, seed.NewVariantId })
                db.ChannelOffers.Add(new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, VariantId = variantId, ListPrice = 1200m, SalePrice = 975.5m, Currency = "TRY", VatRate = 10m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE" });
            var job = await db.IntegrationJobs.SingleAsync(x => x.Id == seed.JobId);
            var items = JsonSerializer.Serialize(new[] { new { categoryId = 1, attributes = new { merchantSku = seed.NewSku, price = "975,50", stock = "4" } } });
            job.PayloadJson = JsonSerializer.Serialize(JsonSerializer.Deserialize<ProductPublicationJobPayload>(job.PayloadJson)! with { PayloadJson = items });
            await db.SaveChangesAsync();
        }
        var port = new Port { Operation = new("trk", "COMPLETED", [new(seed.NewSku, true, "HBCV-NEW-P", null, false, "MATCHED")]) };
        await RunAsync(seed, port, MarketplaceJobTypes.ProductCreate, seed.JobId);
        Guid approvalId;
        await using (var db = fixture.CreateContext())
        {
            approvalId = (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile)).Id;
            Assert.All(await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == seed.TenantId).ToListAsync(), offer => Assert.Null(offer.LastSentSalePrice));
        }

        await RunAsync(seed, port, MarketplaceJobTypes.ProductApprovalReconcile, approvalId);
        await using (var db = fixture.CreateContext())
        {
            // The approval says the product matched, not which price its listing took.
            Assert.All(await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == seed.TenantId).ToListAsync(), offer => Assert.Null(offer.LastSentSalePrice));
            var listing = new RemoteCatalogProduct("HBCV-NEW-P", null, "Kazak", "", null, null, null, null, [],
                [new("HBCV-NEW-P", seed.NewSku, null, null, new Dictionary<string, string>(), false, 975.5m, 975.5m, 10m, 4m, "TRY", "{}")], "{}");
            await new VariantLinkBookkeeping(db, TimeProvider.System, new ListingVerificationRules(db)).MarkVariantLinksSeen(seed.TenantId, seed.ConnectionId, [listing], CancellationToken.None, recordsCreated: true);
        }

        await using var after = fixture.CreateContext();
        var offers = await after.ChannelOffers.AsNoTracking().Where(x => x.TenantId == seed.TenantId).ToDictionaryAsync(x => x.VariantId);
        var added = offers[seed.NewVariantId];
        Assert.Equal((seed.NewSku, 975.5m, 1200m, 4m), (added.LastSentCode, added.LastSentSalePrice, added.LastSentListPrice, added.LastSentQuantity));
        Assert.Equal(PriceInventoryComposer.CurrentPriceHash("HEPSIBURADA", added), added.LastPriceHash);
        Assert.Null(offers[seed.KeptVariantId].LastSentSalePrice);
        Assert.Null(offers[seed.KeptVariantId].LastPriceHash);
    }

    // The new size becomes LIVE before a listing verification shows its price: settled by its trackingId and read by a product import
    // (which ends the link's wait), or settled by the five-minute pass, which reads the panel's own records only. Neither records a
    // price; the next verification does, when it shows the create's price (0 is no proof, and a later read may still give it).
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANewSizeSettledWithoutAPrice_HasItRecordedByTheNextVerificationThatShowsIt(bool byThePass)
    {
        var seed = await SeedCardAsync(byThePass ? "hb-late-pass" : "hb-late-track");
        await using (var db = fixture.CreateContext())
        {
            db.ChannelOffers.Add(new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, VariantId = seed.NewVariantId, ListPrice = 1200m, SalePrice = 975.5m, Currency = "TRY", VatRate = 10m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE" });
            var job = await db.IntegrationJobs.SingleAsync(x => x.Id == seed.JobId);
            var items = JsonSerializer.Serialize(new[] { new { categoryId = 1, attributes = new { merchantSku = seed.NewSku, price = "975,50", stock = "4" } } });
            job.PayloadJson = JsonSerializer.Serialize(JsonSerializer.Deserialize<ProductPublicationJobPayload>(job.PayloadJson)! with { PayloadJson = items });
            await db.SaveChangesAsync();
        }
        const string hbSku = "HBCV0000LATE1";
        var port = new Port { Operation = new("trk", "COMPLETED", [new(seed.NewSku, true, hbSku, null, false, "MATCHED")]) };
        await RunAsync(seed, port, MarketplaceJobTypes.ProductCreate, seed.JobId);
        await using (var db = fixture.CreateContext())
        {
            var check = await db.IntegrationJobs.SingleAsync(x => x.TenantId == seed.TenantId && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile);
            if (!byThePass) await RunAsync(seed, port, MarketplaceJobTypes.ProductApprovalReconcile, check.Id);
            else
            {
                // The check ended without its answer; the size stands accepted, linked and seen on sale.
                await db.IntegrationJobs.Where(x => x.TenantId == seed.TenantId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.CompletedAt, x => x.CreatedAt));
                await db.IntegrationJobs.Where(x => x.Id == seed.JobId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Succeeded));
                await db.IntegrationJobs.Where(x => x.Id == check.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Cancelled));
                db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, VariantId = seed.NewVariantId, ExternalId = hbSku, ExternalSku = seed.NewSku, SaleState = ListingSaleState.OnSale, SaleStateReadAt = DateTimeOffset.UtcNow.AddHours(1), Version = 1 });
                await db.SaveChangesAsync();
                Assert.Equal("CREATE_ACCEPTED", await NewSizeStatusAsync(seed));
                await using var pass = fixture.CreateContext();
                await ApprovalCheckQueue.QueueMissingAsync(pass, DateTimeOffset.UtcNow, CancellationToken.None);
            }
        }
        Assert.Equal("LIVE", await NewSizeStatusAsync(seed));
        Assert.Null((await NewOfferAsync(seed)).LastSentSalePrice);

        await ReadListingAsync(seed, hbSku, 975.5m, verification: false);
        await using (var db = fixture.CreateContext())
            Assert.Null((await db.MarketplaceVariantLinks.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.VariantId == seed.NewVariantId)).HealthStatus);
        Assert.Null((await NewOfferAsync(seed)).LastSentSalePrice);
        await ReadListingAsync(seed, hbSku, 0m, verification: true);
        Assert.Null((await NewOfferAsync(seed)).LastSentSalePrice);
        Assert.Null((await NewOfferAsync(seed)).LastPriceHash);

        await ReadListingAsync(seed, hbSku, 975.5m, verification: true);
        var recorded = await NewOfferAsync(seed);
        Assert.Equal((seed.NewSku, 975.5m), (recorded.LastSentCode, recorded.LastSentSalePrice));
        Assert.Equal(PriceInventoryComposer.CurrentPriceHash("HEPSIBURADA", recorded), recorded.LastPriceHash);
        await ReadListingAsync(seed, hbSku, 975.5m, verification: true);
        Assert.Equal(recorded.Version, (await NewOfferAsync(seed)).Version);
    }

    private async Task<string> NewSizeStatusAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        return (await db.ChannelListingVariants.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.VariantId == seed.NewVariantId)).ActualStatus;
    }

    private async Task<ChannelOffer> NewOfferAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        return await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.VariantId == seed.NewVariantId);
    }

    private async Task ReadListingAsync(Seed seed, string hbSku, decimal price, bool verification)
    {
        var listing = new RemoteCatalogProduct(hbSku, null, "Kazak", "", null, null, null, null, [], [new(hbSku, seed.NewSku, null, null, new Dictionary<string, string>(), false, price, price, 10m, 4m, "TRY", "{}")], "{}");
        await using var db = fixture.CreateContext();
        await new VariantLinkBookkeeping(db, TimeProvider.System, new ListingVerificationRules(db)).MarkVariantLinksSeen(seed.TenantId, seed.ConnectionId, [listing], CancellationToken.None, recordsCreated: verification);
    }

    // Live 1 Dec 2026: Hepsiburada answered the file line FAILED with its documented "Can not update product in matched or
    // in catalog progress status": the product waits in Hepsiburada's catalog process. It is not refused, and its link that
    // a ListingNotFound refusal made SUSPECT waits for the listing instead (the repair the next check makes on live).
    [PostgreSqlFact]
    public async Task AProductInHepsiburadasCatalogProcess_WaitsAndItsSuspectLinkWaitsForTheListing()
    {
        var seed = await SeedCardAsync("hb-new-catalog");
        var port = new Port { Operation = new("trk", "COMPLETED", [new(seed.NewSku, true, null, null, false, "WAITING")]) };
        await RunAsync(seed, port, MarketplaceJobTypes.ProductCreate, seed.JobId);
        Guid approvalId;
        await using (var db = fixture.CreateContext())
        {
            approvalId = (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile)).Id;
            db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, VariantId = seed.NewVariantId, ExternalId = "HBCV-NEW-2", HealthStatus = MarketplaceVariantLinkHealth.Suspect, HealthReason = "ListingNotFound", Version = 1 });
            await db.SaveChangesAsync();
        }
        const string message = "Can not update product in matched or in catalog progress status";
        port.Operation = new("trk", "COMPLETED", [new(seed.NewSku, false, null, message, false, "IMPORT_FAILED", [message])]);

        var checkedOnce = await RunAsync(seed, port, MarketplaceJobTypes.ProductApprovalReconcile, approvalId);

        // It waits under its own code and is read again seldom (review of 2 Dec 2026, item 7).
        Assert.Equal("HEPSIBURADA_PRODUCT_CATALOG_PROCESS", checkedOnce.ErrorCode);
        Assert.True(checkedOnce.RetryAfter >= TimeSpan.FromMinutes(30));
        await using var after = fixture.CreateContext();
        Assert.Equal("APPROVAL_PENDING", (await after.ChannelListingVariants.AsNoTracking().SingleAsync(x => x.ProfileId == seed.ProfileId && x.VariantId == seed.NewVariantId)).ActualStatus);
        Assert.Equal(MarketplaceVariantLinkHealth.ListingPending, (await after.MarketplaceVariantLinks.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.VariantId == seed.NewVariantId)).HealthStatus);
    }

    // Scan 1 Dec 2026, live finding 1: approval checks that stopped as superseded counted as sync failures (a false
    // "Senkronizasyon Art Arda Başarısız"); a check that waits on Hepsiburada ends a streak.
    [PostgreSqlFact]
    public async Task ASupersededCheckIsNoSyncFailure_AndAWaitingCheckEndsTheStreak()
    {
        var seed = await SeedCardAsync("hb-new-cursor");
        var port = new Port { Operation = new("trk", "COMPLETED", [new(seed.NewSku, true, null, null, false, "WAITING")]) };
        await RunAsync(seed, port, MarketplaceJobTypes.ProductCreate, seed.JobId);
        Guid approvalId, staleId = Guid.CreateVersion7();
        var now = fixture.TimeProvider.GetUtcNow();
        await using (var db = fixture.CreateContext())
        {
            approvalId = (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile)).Id;
            var stale = JsonSerializer.Serialize(new ProductApprovalReconciliationJobPayload(staleId, seed.ProductId, seed.ProfileId, "H-STALE", now.AddMinutes(-5), now.AddDays(7), "trk"));
            db.IntegrationJobs.Add(new IntegrationJob { Id = staleId, TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, JobType = MarketplaceJobTypes.ProductApprovalReconcile, PayloadJson = stale, PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"stale:{staleId:N}", EffectIdempotencyKey = $"stale:{staleId:N}", Status = JobStatus.Pending, AvailableAt = now, CorrelationId = "hb-new", CreatedAt = now, Version = 1 }.Stamped());
            db.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, ResourceType = "PRODUCT_APPROVAL", ConsecutiveFailureCount = 2, LastError = "PRODUCT_APPROVAL_SUPERSEDED", LastErrorAt = now.AddHours(-1) });
            await db.SaveChangesAsync();
        }

        var superseded = await RunAsync(seed, port, MarketplaceJobTypes.ProductApprovalReconcile, staleId);
        Assert.Equal("PRODUCT_APPROVAL_SUPERSEDED", superseded.ErrorCode);
        await using (var db = fixture.CreateContext())
            Assert.Equal(2, (await db.SyncCursors.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.ResourceType == "PRODUCT_APPROVAL")).ConsecutiveFailureCount);

        var waiting = await RunAsync(seed, port, MarketplaceJobTypes.ProductApprovalReconcile, approvalId);
        Assert.Equal("HEPSIBURADA_PRODUCT_APPROVAL_PENDING", waiting.ErrorCode);
        await using var after = fixture.CreateContext();
        var cursor = await after.SyncCursors.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.ResourceType == "PRODUCT_APPROVAL");
        Assert.Equal((0, (string?)null), (cursor.ConsecutiveFailureCount, cursor.LastError));
    }

    // Review of 1 Dec 2026: the cursor is shared by every card's checks; one check waiting must not end another's real
    // failure streak (that sync still alarms).
    [PostgreSqlFact]
    public async Task AWaitingCheckDoesNotEndARealFailureStreak()
    {
        var seed = await SeedCardAsync("hb-new-realfail");
        var port = new Port { Operation = new("trk", "COMPLETED", [new(seed.NewSku, true, null, null, false, "WAITING")]) };
        await RunAsync(seed, port, MarketplaceJobTypes.ProductCreate, seed.JobId);
        Guid approvalId;
        await using (var db = fixture.CreateContext())
        {
            approvalId = (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile)).Id;
            db.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, ResourceType = "PRODUCT_APPROVAL", ConsecutiveFailureCount = 4, LastError = "HEPSIBURADA_CREDENTIALS_REJECTED", LastErrorAt = fixture.TimeProvider.GetUtcNow().AddMinutes(-5) });
            await db.SaveChangesAsync();
        }

        Assert.Equal("HEPSIBURADA_PRODUCT_APPROVAL_PENDING", (await RunAsync(seed, port, MarketplaceJobTypes.ProductApprovalReconcile, approvalId)).ErrorCode);

        await using var after = fixture.CreateContext();
        var cursor = await after.SyncCursors.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.ResourceType == "PRODUCT_APPROVAL");
        Assert.Equal((4, "HEPSIBURADA_CREDENTIALS_REJECTED"), (cursor.ConsecutiveFailureCount, cursor.LastError));
    }

    // Review BLOCKER of 1 Dec 2026: a variant already on sale (its link seen by a listing read) whose file line carries
    // the catalog-process text is never put to waiting: it keeps getting price and stock.
    [PostgreSqlFact]
    public async Task ALinkEverSeenLive_IsNeverPutToWaitingForItsListing()
    {
        var seed = await SeedCardAsync("hb-new-live");
        var port = new Port { Operation = new("trk", "COMPLETED", [new(seed.NewSku, true, null, null, false, "WAITING")]) };
        await RunAsync(seed, port, MarketplaceJobTypes.ProductCreate, seed.JobId);
        Guid approvalId;
        await using (var db = fixture.CreateContext())
        {
            approvalId = (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile)).Id;
            db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, VariantId = seed.NewVariantId, ExternalId = "HBCV-LIVE-1", SaleState = "ON_SALE", SaleStateReadAt = fixture.TimeProvider.GetUtcNow().AddDays(-2), Version = 1 });
            await db.SaveChangesAsync();
        }
        const string message = "Can not update product in matched or in catalog progress status";
        port.Operation = new("trk", "COMPLETED", [new(seed.NewSku, false, null, message, false, "IMPORT_FAILED", [message])]);

        await RunAsync(seed, port, MarketplaceJobTypes.ProductApprovalReconcile, approvalId);

        await using var after = fixture.CreateContext();
        var link = await after.MarketplaceVariantLinks.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.VariantId == seed.NewVariantId);
        Assert.Null(link.HealthStatus);
        Assert.False(MarketplaceVariantLinkHealth.SkipsPush(link.HealthStatus, variantScoped: false));
    }

    // Review of 1 Dec 2026: a link waiting for its listing whose product Hepsiburada then refuses ends visibly, not pending.
    [PostgreSqlFact]
    public async Task AWaitingLinkWhoseProductIsRefused_EndsAsARefusedCode()
    {
        var seed = await SeedCardAsync("hb-new-refused");
        var port = new Port { Operation = new("trk", "COMPLETED", [new(seed.NewSku, true, "HBCV-NEW-3", null, false, "MATCHED")]) };
        await RunAsync(seed, port, MarketplaceJobTypes.ProductCreate, seed.JobId);
        Guid approvalId;
        await using (var db = fixture.CreateContext())
            approvalId = (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile)).Id;
        // The check sees it matched (waiting for its listing), then Hepsiburada refuses it on a later read.
        await RunAsync(seed, port, MarketplaceJobTypes.ProductApprovalReconcile, approvalId);
        await using (var db = fixture.CreateContext())
            Assert.Equal(MarketplaceVariantLinkHealth.ListingPending, (await db.MarketplaceVariantLinks.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.VariantId == seed.NewVariantId)).HealthStatus);
        port.Operation = new("trk", "COMPLETED", [new(seed.NewSku, false, null, "Ürün reddedildi", false, "REJECTED", ["Ürün reddedildi"])]);

        await RunAsync(seed, port, MarketplaceJobTypes.ProductApprovalReconcile, approvalId);

        await using var after = fixture.CreateContext();
        var link = await after.MarketplaceVariantLinks.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.VariantId == seed.NewVariantId);
        Assert.Equal(MarketplaceVariantLinkHealth.Rejected, link.HealthStatus);
        Assert.Contains("Hepsiburada onayı sonuçlanmadı", link.HealthReason, StringComparison.Ordinal);
    }

    // L03-1: a line in "Görev açılmış" waits, and the check's variant row names the state and what Hepsiburada asks for.
    [PostgreSqlFact]
    public async Task AWaitingVariant_SaysWhatHepsiburadaAsksFor()
    {
        var seed = await SeedCardAsync("hb-task");
        var port = new Port { Operation = new("trk", "COMPLETED", [new(seed.NewSku, true, null, null, false, "WAITING")]) };
        await RunAsync(seed, port, MarketplaceJobTypes.ProductCreate, seed.JobId);
        Guid approvalId;
        await using (var db = fixture.CreateContext())
            approvalId = (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile)).Id;
        port.Operation = new("trk", "COMPLETED", [new(seed.NewSku, true, null, null, false, "GOREV_ACILMIS", ["Hepsiburada'daki durumu: Görev açılmış", "Görsel eksik"])]);

        var result = await RunAsync(seed, port, MarketplaceJobTypes.ProductApprovalReconcile, approvalId);

        Assert.Equal(JobCompletionKind.Retry, result.Kind);
        await using var after = fixture.CreateContext();
        Assert.Equal("APPROVAL_PENDING", (await after.ChannelListingVariants.AsNoTracking().SingleAsync(x => x.ProfileId == seed.ProfileId && x.VariantId == seed.NewVariantId)).ActualStatus);
        var row = await after.JobVariantResults.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.JobId == approvalId && x.VariantId == seed.NewVariantId);
        Assert.Equal((JobVariantResultPolicy.Pending, "Hepsiburada'daki durumu: Görev açılmış; Görsel eksik"), (row.Status, row.Reason));
    }

    // Review of 1 Dec 2026: a line still PROCESSING (Retryable) reaching the approval check is not an answer: it waits,
    // never refused (a refusal would invite a second create) and never linked; a FAILED line there is refused with its reason.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheApprovalCheck_WaitsOnALineStillProcessing_AndRefusesAFailedOne(bool processing)
    {
        var seed = await SeedCardAsync($"hb-check-{processing}");
        var port = new Port { Operation = new("trk", "COMPLETED", [new(seed.NewSku, true, null, null, false, "WAITING")]) };
        await RunAsync(seed, port, MarketplaceJobTypes.ProductCreate, seed.JobId);
        Guid approvalId;
        await using (var db = fixture.CreateContext())
            approvalId = (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile)).Id;
        port.Operation = processing
            ? new("trk", "COMPLETED", [new(seed.NewSku, false, null, null, true, "PROCESSING")])
            : new("trk", "COMPLETED", [new(seed.NewSku, false, null, "Barkod başka bir üründe kayıtlı", false, "IMPORT_FAILED", ["Barkod başka bir üründe kayıtlı"])]);

        var checkedOnce = await RunAsync(seed, port, MarketplaceJobTypes.ProductApprovalReconcile, approvalId);

        await using var after = fixture.CreateContext();
        var listing = await after.ChannelListingVariants.AsNoTracking().SingleAsync(x => x.ProfileId == seed.ProfileId && x.VariantId == seed.NewVariantId);
        Assert.False(await after.MarketplaceVariantLinks.AnyAsync(x => x.TenantId == seed.TenantId && x.VariantId == seed.NewVariantId));
        if (processing)
        {
            Assert.Equal(JobCompletionKind.Retry, checkedOnce.Kind);
            Assert.Equal("HEPSIBURADA_PRODUCT_APPROVAL_PENDING", checkedOnce.ErrorCode);
            Assert.Equal("APPROVAL_PENDING", listing.ActualStatus);
            Assert.Null(listing.RejectionCode);
        }
        else
        {
            Assert.Equal("REJECTED", listing.ActualStatus);
            Assert.False(string.IsNullOrWhiteSpace(listing.RejectionCode));
        }
    }

    [PostgreSqlFact]
    public async Task ANewSizeWhoseImportFailed_IsRefusedWithHepsiburadasReason_NotTheWholeJobInReview()
    {
        var seed = await SeedCardAsync("hb-new-failed");
        var port = new Port { Operation = new("trk-failed", "COMPLETED", [new(seed.NewSku, false, null, "Barkod başka bir üründe kayıtlı", false, "IMPORT_FAILED", ["Barkod başka bir üründe kayıtlı"])]) };

        var created = await RunAsync(seed, port, MarketplaceJobTypes.ProductCreate, seed.JobId);

        Assert.NotEqual(JobCompletionKind.ManualReview, created.Kind);
        await using var db = fixture.CreateContext();
        var listing = await db.ChannelListingVariants.AsNoTracking().SingleAsync(x => x.ProfileId == seed.ProfileId && x.VariantId == seed.NewVariantId);
        Assert.Equal("CREATE_REJECTED", listing.ActualStatus);
        Assert.False(string.IsNullOrWhiteSpace(listing.RejectionCode));
        Assert.Equal("UNKNOWN", (await db.ChannelListingVariants.AsNoTracking().SingleAsync(x => x.ProfileId == seed.ProfileId && x.VariantId == seed.KeptVariantId)).ActualStatus);
    }

    // Live 1 Dec 2026, finding 1: the 5 approval checks after the 16:29 partial updates fell to PRODUCT_APPROVAL_BARCODES_INVALID:
    // an imported card's listing rows carry no barcode, yet Hepsiburada answers (and the check matches) by stock code.
    [PostgreSqlFact]
    public async Task AnUpdateApprovalCheck_MatchesByStockCode_WhenTheListingRowsCarryNoBarcode()
    {
        var seed = await SeedCardAsync("hb-upd-nobarcode");
        var approvalId = await QueueApprovalAsync(seed, "PRODUCT_UPDATE:trk-u", notSent: [seed.KeptVariantId], prepare: db =>
        {
            db.ChannelListingVariants.Where(x => x.ProfileId == seed.ProfileId).ExecuteUpdate(set => set.SetProperty(x => x.ExternalBarcode, (string?)null));
            db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, VariantId = seed.NewVariantId, ExternalId = "HBV-NEW-U", SaleStateReadAt = fixture.TimeProvider.GetUtcNow(), Version = 1 });
        });
        var port = new Port { Operation = new("PRODUCT_UPDATE:trk-u", "COMPLETED", [new("HBV-NEW-U", true, "HBV-NEW-U", null, false, "UPDATE_IN_REVIEW")]) };

        var result = await RunAsync(seed, port, MarketplaceJobTypes.ProductApprovalReconcile, approvalId);

        Assert.Equal("HEPSIBURADA_PRODUCT_APPROVAL_PENDING", result.ErrorCode);
    }

    // Live 1 Dec 2026, finding 2 (Lacivert): a later update took over two sizes of the create file (their state holds the
    // update's hash); the create's check then saw three file lines for one size of its own and stopped as "not 1:1".
    [PostgreSqlFact]
    public async Task ACreateCheck_SetsAsideTheLinesOfSizesANewerSendAnswersFor()
    {
        var seed = await SeedCardAsync("hb-new-taken-over");
        var approvalId = await QueueApprovalAsync(seed, "trk-c", notSent: null, prepare: db =>
            db.MarketplaceListingStates.Where(x => x.VariantId == seed.KeptVariantId).ExecuteUpdate(set => set.SetProperty(x => x.ActualStatus, "LIVE").SetProperty(x => x.PayloadHash, "H-LATER-UPDATE")));
        var port = new Port { Operation = new("trk-c", "COMPLETED", [new($"{seed.NewSku[..^4]}-KEPT", true, null, null, false, "WAITING"), new(seed.NewSku, true, null, null, false, "WAITING")]) };

        var result = await RunAsync(seed, port, MarketplaceJobTypes.ProductApprovalReconcile, approvalId);

        Assert.Equal("HEPSIBURADA_PRODUCT_APPROVAL_PENDING", result.ErrorCode);
    }

    // 27-3: an answer without one of the file's sizes sent every size of the card to review.
    [PostgreSqlFact]
    public async Task ASizeTheAnswerLeavesOut_WaitsAlone_AndABrokenAnswerStillGoesToReview()
    {
        var seed = await SeedCardAsync("hb-left-out");
        var approvalId = await QueueApprovalAsync(seed, "trk-l", notSent: null, prepare: db =>
        {
            db.MarketplaceVariantLinks.Where(x => x.VariantId == seed.KeptVariantId).ExecuteDelete();
            db.MarketplaceListingStates.Where(x => x.VariantId == seed.KeptVariantId).ExecuteUpdate(set => set.SetProperty(x => x.PayloadHash, "H-NEW"));
        });
        RemoteOperationLine Matched(string sku, string hbSku) => new(sku, true, hbSku, null, false, "MATCHED");
        var port = new Port { Operation = new("trk-l", "COMPLETED", [Matched(seed.NewSku, "HBCV-L-1")]) };

        var result = await RunAsync(seed, port, MarketplaceJobTypes.ProductApprovalReconcile, approvalId);

        Assert.Equal("HEPSIBURADA_PRODUCT_APPROVAL_PENDING", result.ErrorCode);
        await using (var db = fixture.CreateContext())
        {
            var states = await db.MarketplaceListingStates.AsNoTracking().Where(x => x.TenantId == seed.TenantId).ToDictionaryAsync(x => x.VariantId, x => x.ActualStatus);
            Assert.Equal(("LIVE", "APPROVAL_PENDING"), (states[seed.NewVariantId], states[seed.KeptVariantId]));
            Assert.Null(await db.MarketplaceVariantLinks.AsNoTracking().SingleOrDefaultAsync(x => x.VariantId == seed.KeptVariantId));
        }

        foreach (var broken in new RemoteOperationLine[][] { [], [Matched("NOT-OURS", "HBCV-X")], [Matched(seed.NewSku, "HBCV-L-1"), Matched(seed.NewSku, "HBCV-L-1")] })
        {
            port.Operation = new("trk-l", "COMPLETED", broken);
            Assert.Equal("HEPSIBURADA_PRODUCT_STATUS_CONTRACT_INVALID", (await RunAsync(seed, port, MarketplaceJobTypes.ProductApprovalReconcile, approvalId)).ErrorCode);
        }
    }

    // Live 1 Dec 2026, finding 3: a size whose stock sends were refused twice (REJECTED, ListingNotFound) before its listing
    // existed waits for its listing again when Hepsiburada answers it matched, instead of being healed and refused again.
    [PostgreSqlFact]
    public async Task ARefusedNeverLiveLinkOfANewProduct_WaitsForItsListingWhenHepsiburadaMatchesIt()
    {
        var seed = await SeedCardAsync("hb-new-relink");
        var approvalId = await QueueApprovalAsync(seed, "trk-r", notSent: [seed.KeptVariantId], prepare: db =>
            db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, VariantId = seed.NewVariantId, ExternalId = "HBCV-R-1", HealthStatus = MarketplaceVariantLinkHealth.Rejected, HealthReason = "ListingNotFound", Version = 1 }));
        var port = new Port { Operation = new("trk-r", "COMPLETED", [new(seed.NewSku, true, "HBCV-R-1", null, false, "MATCHED")]) };

        await RunAsync(seed, port, MarketplaceJobTypes.ProductApprovalReconcile, approvalId);

        await using var after = fixture.CreateContext();
        Assert.Equal(MarketplaceVariantLinkHealth.ListingPending, (await after.MarketplaceVariantLinks.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.VariantId == seed.NewVariantId)).HealthStatus);
    }

    // Live 1 Dec 2026, finding 2 (Taş Rengi): the check stopped with "eksik bilgi veya ret içeriyor" and no word of which
    // size or why; the job's summary now names each refused size with Hepsiburada's own reason.
    [PostgreSqlFact]
    public async Task ARefusedSizeIsNamedWithHepsiburadasReasonInTheJobSummary()
    {
        var seed = await SeedCardAsync("hb-new-reason");
        var approvalId = await QueueApprovalAsync(seed, "trk-x", notSent: [seed.KeptVariantId], prepare: _ => { });
        var port = new Port { Operation = new("trk-x", "COMPLETED", [new(seed.NewSku, false, null, "Görsel çözünürlüğü yetersiz", false, "IMPORT_FAILED", ["Görsel çözünürlüğü yetersiz"])]) };

        var result = await RunAsync(seed, port, MarketplaceJobTypes.ProductApprovalReconcile, approvalId);

        Assert.Equal("HEPSIBURADA_PRODUCT_REJECTED", result.ErrorCode);
        Assert.Contains($"Reddedilen: {seed.NewSku} (Görsel çözünürlüğü yetersiz", result.ErrorSummary, StringComparison.Ordinal);
    }

    // Live 2 Dec 2026: Hepsiburada's refusals of the RYP003T variants counted 14 times as a failing approval sync ("Senkronizasyon
    // Art Arda Başarısız"). A refusal of specific variants is the job's answer (MarketplaceRejectionPolicy): it adds no failure
    // and ends an earlier streak of such refusals; a real failure streak (refused credentials) is kept.
    [PostgreSqlFact]
    public async Task ARefusedSizeIsNoSyncFailure_AndEndsAStreakOfRefusals()
    {
        var seed = await SeedCardAsync("hb-new-refusal-streak");
        var approvalId = await QueueApprovalAsync(seed, "trk-r", notSent: [seed.KeptVariantId], prepare: _ => { });
        var now = fixture.TimeProvider.GetUtcNow();
        await using (var db = fixture.CreateContext())
        {
            db.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, ResourceType = "PRODUCT_APPROVAL", ConsecutiveFailureCount = 14, LastError = "HEPSIBURADA_PRODUCT_PARTIAL_REJECTION", LastErrorAt = now.AddHours(-1) });
            await db.SaveChangesAsync();
        }
        var port = new Port { Operation = new("trk-r", "COMPLETED", [new(seed.NewSku, false, null, "Görsel çözünürlüğü yetersiz", false, "IMPORT_FAILED", ["Görsel çözünürlüğü yetersiz"])]) };

        var result = await RunAsync(seed, port, MarketplaceJobTypes.ProductApprovalReconcile, approvalId);

        Assert.Equal("HEPSIBURADA_PRODUCT_REJECTED", result.ErrorCode);
        await using var after = fixture.CreateContext();
        var cursor = await after.SyncCursors.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.ResourceType == "PRODUCT_APPROVAL");
        Assert.Equal((0, (string?)null), (cursor.ConsecutiveFailureCount, cursor.LastError));
    }

    // An approval check of the seeded card's send (hash H-NEW) queued directly, after prepare changed the stored rows.
    private async Task<Guid> QueueApprovalAsync(Seed seed, string operationId, IReadOnlyList<Guid>? notSent, Action<AppDbContext> prepare)
    {
        var now = fixture.TimeProvider.GetUtcNow();
        var jobId = Guid.CreateVersion7();
        await using var db = fixture.CreateContext();
        prepare(db);
        var payload = JsonSerializer.Serialize(new ProductApprovalReconciliationJobPayload(jobId, seed.ProductId, seed.ProfileId, "H-NEW", now.AddMinutes(-5), now.AddDays(7), operationId, notSent));
        db.IntegrationJobs.Add(new IntegrationJob { Id = jobId, TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, JobType = MarketplaceJobTypes.ProductApprovalReconcile, PayloadJson = payload, PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"appr:{jobId:N}", EffectIdempotencyKey = $"appr:{jobId:N}", Status = JobStatus.Pending, AvailableAt = now, CorrelationId = "hb-new", CreatedAt = now, Version = 1 }.Stamped());
        await db.SaveChangesAsync();
        return jobId;
    }

    private async Task<JobExecutionResult> RunAsync(Seed seed, Port port, string jobType, Guid jobId)
    {
        await using var db = fixture.CreateContext();
        var payload = await db.IntegrationJobs.AsNoTracking().Where(x => x.Id == jobId).Select(x => x.PayloadJson).SingleAsync();
        var processor = new MarketplaceJobProcessor(db, null!, null!, port, null!, null!, null!, null!, null!, null!, null!,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build(), fixture.TimeProvider);
        return await processor.ProcessAsync(seed.TenantId, seed.ConnectionId, jobType, payload, "hb-new", CancellationToken.None, jobId);
    }

    private sealed record Seed(Guid TenantId, Guid ConnectionId, Guid ProfileId, Guid ProductId, Guid JobId, Guid KeptVariantId, Guid NewVariantId, string NewSku);

    // A Hepsiburada colour card: one size on sale (linked, imported state UNKNOWN with an earlier hash) and one new size
    // the create job sent (POLL phase, its state holding the job's hash).
    private async Task<Seed> SeedCardAsync(string code)
    {
        var now = fixture.TimeProvider.GetUtcNow();
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}", DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "HEPSIBURADA", Environment = "PRODUCTION", DisplayName = code, ExternalStoreId = $"m-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{\"ExternalWritesEnabled\":true}", Version = 1 };
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Kazak", Description = "Triko", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        var profile = new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ProductId = product.Id, Enabled = true, DesiredStatus = "LIVE", ActualStatus = "IMPORT_SUBMITTED" };
        ProductVariant Variant(string sku) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = sku, SkuNormalized = sku, Barcode = sku, BarcodeNormalized = sku, ModelCode = code, OptionSignature = sku, CreatedAt = now, UpdatedAt = now };
        var kept = Variant($"{code}-KEPT");
        var added = Variant($"{code}-NEW");
        var jobId = Guid.CreateVersion7();
        var payload = JsonSerializer.Serialize(new ProductPublicationJobPayload(jobId, product.Id, profile.Id, "POLL", "H-NEW", "[]", "trk-1", now.AddMinutes(-2)));
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.Products.Add(product);
        db.ChannelListingProfiles.Add(profile);
        db.ProductVariants.AddRange(kept, added);
        db.ChannelListingVariants.Add(new ChannelListingVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProfileId = profile.Id, VariantId = kept.Id, ExternalSku = kept.Sku, ExternalBarcode = kept.Sku, DesiredStatus = "LIVE", ActualStatus = "UNKNOWN" });
        db.ChannelListingVariants.Add(new ChannelListingVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProfileId = profile.Id, VariantId = added.Id, ExternalSku = added.Sku, ExternalBarcode = added.Sku, DesiredStatus = "LIVE", ActualStatus = "IMPORT_SUBMITTED" });
        db.MarketplaceListingStates.Add(new MarketplaceListingState { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = kept.Id, DesiredStatus = "LIVE", ActualStatus = "UNKNOWN", PayloadHash = "H-OLD" });
        db.MarketplaceListingStates.Add(new MarketplaceListingState { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = added.Id, DesiredStatus = "LIVE", ActualStatus = "IMPORT_SUBMITTED", PayloadHash = "H-NEW" });
        db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = kept.Id, ExternalId = "HB-KEPT-1", ExternalSku = kept.Sku, ExternalBarcode = kept.Sku, Version = 1 });
        db.IntegrationJobs.Add(new IntegrationJob { Id = jobId, TenantId = tenant.Id, ConnectionId = connection.Id, JobType = MarketplaceJobTypes.ProductCreate, PayloadJson = payload, PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"product-create:{connection.Id:N}:{product.Id:N}:H-NEW", EffectIdempotencyKey = $"hb-new:{jobId:N}", Status = JobStatus.Pending, AvailableAt = now, CorrelationId = "hb-new", CreatedAt = now, Version = 1 }.Stamped());
        await db.SaveChangesAsync();
        return new(tenant.Id, connection.Id, profile.Id, product.Id, jobId, kept.Id, added.Id, added.Sku);
    }

    private sealed class Port : IProductPort
    {
        public RemoteOperationStatus? Operation { get; set; }

        public Task<AdapterResult<RemoteOperationStatus>> GetOperationAsync(AdapterContext context, string externalOperationId, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<RemoteOperationStatus>.Success(Operation! with { ExternalOperationId = externalOperationId }));
        public Task<AdapterResult<RemoteOperationRef>> CreateAsync(AdapterContext context, ProductPublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedVariantsAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> ArchiveAsync(AdapterContext context, string payloadJson, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<AdapterPageResult<RemoteCatalogProduct>>> ListCatalogAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<AdapterPageResult<RemoteProduct>>> ListAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateUnapprovedAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedContentAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedDeliveryAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemotePublicationStatus>> GetPublicationStatusAsync(AdapterContext context, string barcode, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
