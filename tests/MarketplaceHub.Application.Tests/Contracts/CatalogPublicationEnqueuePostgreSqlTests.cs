using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// Class split plan, slice K3 (12 Dec 2026): what the panel's publication commands put in the queue, pinned before they move
// out of CatalogService. ProductJobGoldenPostgreSqlTests already pins the job rows and every marketplace call of a create,
// an update and Pazarama's sale switch, but its goldens mask every SHA-256 (the payload hash and the hashed idempotency key
// of the effect key). This class pins what that leaves open: the dedup key and the effect key byte for byte, the job's
// type, attempts, priority, trigger and correlation, the payload's ids and phase, the same request sent twice, the write
// switches off, the status refresh's approval check and the PTT AVM product update path. Cards and connections are the
// model-composer golden's; nothing calls a marketplace.
[Collection("postgres-integration")]
public sealed class CatalogPublicationEnqueuePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Start = JobGolden.Start;

    // The request's idempotency key arrives with blanks around it; the effect key hashes it trimmed.
    private const string IdempotencyKey = "  golden-publish\t";

    private static IConfiguration Configuration(bool externalWrites = true) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["FeatureFlags:ExternalWrites"] = externalWrites ? "true" : "false",
        ["Hepsiburada:AuthenticationMode"] = "BASIC"
    }).Build();

    private static CatalogService Catalog(AppDbContext db, bool externalWrites = true) => CatalogServiceGraph.Create(db, null!, Configuration(externalWrites), new FrozenClock(Start), new MemoryCache(new MemoryCacheOptions()));

    private static string Sha256Hex(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private async Task<(ModelComposerGoldenPostgreSqlTests.Seeded Seeded, PlatformConnection Connection)> SeedAsync(string platform, bool connectionWrites = true)
    {
        var seeded = await ModelComposerGoldenPostgreSqlTests.SeedAsync(fixture, "same");
        var connection = seeded.Connections.Single(x => x.PlatformCode == platform);
        await using var db = fixture.CreateContext();
        var writes = connectionWrites ? "true" : "false";
        await db.PlatformConnections.Where(x => x.Id == connection.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SettingsJson,
            platform == "N11" ? $$"""{"N11ShipmentTemplate":"Standart","ExternalWritesEnabled":{{writes}}}""" : $$"""{"ExternalWritesEnabled":{{writes}}}"""));
        if (platform == "PTTAVM")
            db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = seeded.Tenant.Id, ConnectionId = connection.Id, ResourceType = MarketplaceExternalWritePolicies.Manual, Enabled = true, UserDefined = true });
        string[] evidence = platform switch
        {
            "HEPSIBURADA" => [MarketplaceCapabilities.PriceWrite, MarketplaceCapabilities.InventoryWrite],
            "SHOPIFY" => [MarketplaceCapabilities.ProductWrite, MarketplaceCapabilities.InventoryWrite, MarketplaceCapabilities.PublicationRead, MarketplaceCapabilities.PublicationWrite],
            _ => []
        };
        foreach (var code in evidence)
            db.PlatformCapabilities.Add(new PlatformCapability { Id = Guid.CreateVersion7(), TenantId = seeded.Tenant.Id, ConnectionId = connection.Id, Code = code, SupportLevel = CapabilitySupportLevel.Supported, ApiVersion = connection.ApiVersion, Environment = connection.Environment, StoreScope = connection.ExternalStoreId, SourceUrl = $"https://{CapabilityEvidencePolicy.OfficialDocumentationHost(platform)}/docs", SourceVersion = "V1", VerifiedAt = Start.AddDays(-1), Version = 1 });
        await db.SaveChangesAsync();
        return (seeded, connection);
    }

    // Not on the marketplace yet: the card's listing rows are drafts (as ProductJobGoldenPostgreSqlTests sets them for a create).
    private async Task MakeDraftListingsAsync(Guid tenantId, Guid connectionId)
    {
        await using var db = fixture.CreateContext();
        var profileIds = await db.ChannelListingProfiles.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId).Select(x => x.Id).ToListAsync();
        await db.ChannelListingVariants.Where(x => x.TenantId == tenantId && profileIds.Contains(x.ProfileId)).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ActualStatus, "DRAFT"));
    }

    // Live on the marketplace: the publication was accepted earlier (as ProductJobGoldenPostgreSqlTests sets it for an update).
    private async Task MakeLiveAsync(Guid tenantId, Guid connectionId)
    {
        await using var db = fixture.CreateContext();
        await db.ChannelListingProfiles.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ActualStatus, "LIVE"));
        foreach (var variantId in await db.ProductVariants.Where(x => x.TenantId == tenantId).Select(x => x.Id).ToListAsync())
            db.MarketplaceListingStates.Add(new MarketplaceListingState { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, VariantId = variantId, DesiredStatus = "ACTIVE", ActualStatus = "LIVE", Version = 1 });
        await db.SaveChangesAsync();
    }

    private async Task<List<IntegrationJob>> JobsAsync(Guid tenantId, string? jobType = null)
    {
        await using var db = fixture.CreateContext();
        return await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenantId && (jobType == null || x.JobType == jobType)).OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToListAsync();
    }

    private async Task<ChannelListingProfile> ProfileAsync(Guid tenantId, Guid productId, Guid connectionId)
    {
        await using var db = fixture.CreateContext();
        return await db.ChannelListingProfiles.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.ProductId == productId && x.ConnectionId == connectionId);
    }

    [PostgreSqlTheory]
    [InlineData("TRENDYOL")]
    [InlineData("N11")]
    [InlineData("PAZARAMA")]
    [InlineData("PTTAVM")]
    [InlineData("SHOPIFY")]
    public async Task APublication_QueuesOneCreateJobUnderItsDedupAndEffectKeys_AndTheSameRequestAgainGetsTheSameJob(string platform)
    {
        var (seeded, connection) = await SeedAsync(platform);
        var card = seeded.Cards[0];
        await MakeDraftListingsAsync(seeded.Tenant.Id, connection.Id);

        Guid jobId;
        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var queued = await Catalog(db).EnqueuePublicationAsync(seeded.Tenant.Id, card.Id, connection.Id, IdempotencyKey, "golden", CancellationToken.None);
            Assert.True(queued.Succeeded, queued.Error?.Code);
            jobId = queued.Value;
        }

        var job = Assert.Single(await JobsAsync(seeded.Tenant.Id, MarketplaceJobTypes.ProductCreate));
        Assert.Equal(jobId, job.Id);
        var payload = JsonSerializer.Deserialize<ProductPublicationJobPayload>(job.PayloadJson)!;
        var profile = await ProfileAsync(seeded.Tenant.Id, card.Id, connection.Id);
        var dedup = $"product-create:{connection.Id:N}:{card.Id:N}:{payload.PayloadHash}";
        Assert.Equal(dedup, job.JobDedupKey);
        Assert.Equal($"{dedup}:{Sha256Hex("golden-publish")}", job.EffectIdempotencyKey);
        Assert.Equal((JobStatus.Pending, 10, "user", "golden", JobPriorityPolicy.For(MarketplaceJobTypes.ProductCreate, userInitiated: true), connection.Id),
            (job.Status, job.MaxAttempts, job.TriggerType, job.CorrelationId, job.Priority, job.ConnectionId!.Value));
        Assert.Equal((jobId, card.Id, profile.Id, "SUBMIT", (string?)null, (DateTimeOffset?)null), (payload.JobId, payload.ProductId, payload.ProfileId, payload.Phase, payload.ExternalOperationId, payload.SubmittedAt));
        Assert.False(string.IsNullOrWhiteSpace(payload.PayloadJson));
        Assert.Equal(("LIVE", "QUEUED"), (profile.DesiredStatus, profile.ActualStatus));
        await using (var read = fixture.CreateContext())
        {
            var states = await read.MarketplaceListingStates.AsNoTracking().Where(x => x.TenantId == seeded.Tenant.Id && x.ConnectionId == connection.Id && x.PayloadHash == payload.PayloadHash).ToListAsync();
            Assert.NotEmpty(states);
            Assert.All(states, state => Assert.Equal(("LIVE", "QUEUED"), (state.DesiredStatus, state.ActualStatus)));
        }

        // The same request again (another idempotency key too) finds the pending job: no second row.
        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var again = await Catalog(db).EnqueuePublicationAsync(seeded.Tenant.Id, card.Id, connection.Id, "another-key", "golden-2", CancellationToken.None);
            Assert.True(again.Succeeded, again.Error?.Code);
            Assert.Equal(jobId, again.Value);
        }
        Assert.Single(await JobsAsync(seeded.Tenant.Id, MarketplaceJobTypes.ProductCreate));
    }

    // Owner decision, 25 Dec 2026: a card whose links the owner cut is never opened again by Yayınla, on any marketplace; the refusal
    // says who cut it. n11 leaves out a cut variant of a card whose others can go.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL", "Trendyol")]
    [InlineData("HEPSIBURADA", "Hepsiburada")]
    [InlineData("N11", "N11")]
    [InlineData("PAZARAMA", "Pazarama")]
    [InlineData("PTTAVM", "PttAVM")]
    [InlineData("SHOPIFY", "Shopify")]
    public async Task APublicationOfACutCard_IsRefusedWithWhoCutIt_AndQueuesNothing(string platform, string name)
    {
        var (seeded, connection) = await SeedAsync(platform);
        var card = seeded.Cards[0];
        await MakeDraftListingsAsync(seeded.Tenant.Id, connection.Id);
        await using (var db = fixture.CreateContext())
        {
            var variantIds = await db.ProductVariants.Where(x => x.TenantId == seeded.Tenant.Id && x.ProductId == card.Id).Select(x => x.Id).ToListAsync();
            await db.MarketplaceVariantLinks.Where(x => x.TenantId == seeded.Tenant.Id && x.ConnectionId == connection.Id && variantIds.Contains(x.VariantId)).ExecuteDeleteAsync();
            db.MarketplaceVariantLinks.AddRange(variantIds.Select(id => new MarketplaceVariantLink
            {
                Id = Guid.CreateVersion7(),
                TenantId = seeded.Tenant.Id,
                ConnectionId = connection.Id,
                VariantId = id,
                ExternalId = $"cut-{id:N}",
                HealthStatus = MarketplaceVariantLinkHealth.Unlinked,
                HealthReason = MarketplaceVariantLinkHealth.UnlinkedReasonPrefix + MarketplaceVariantLinkHealth.NotFound
            }));
            await db.SaveChangesAsync();
        }

        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            await db.MarketplaceVariantLinks.Where(x => x.ConnectionId == connection.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.HealthReason, MarketplaceVariantLinkHealth.UnlinkedByLookupReasonPrefix + MarketplaceVariantLinkHealth.NotFound));
            Assert.StartsWith($"Bu ürün {NoticeTurkish.Locative(name)} bulunamadı, bağlantısı koparıldı. ", (await PublicationUnsentVariants.CutRefusalAsync(db, seeded.Tenant.Id, card.Id, connection.Id, false, CancellationToken.None))!.Message);
            await db.MarketplaceVariantLinks.Where(x => x.ConnectionId == connection.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.HealthReason, MarketplaceVariantLinkHealth.UnlinkedReasonPrefix + MarketplaceVariantLinkHealth.NotFound));
            var refused = await Catalog(db).EnqueuePublicationAsync(seeded.Tenant.Id, card.Id, connection.Id, IdempotencyKey, "golden", CancellationToken.None);
            Assert.Equal(("PRODUCT_ALREADY_LIVE", 409, $"Bu ürünün {name} bağlantısını sen kopardın. Yeniden bağlamak için platform menüsünden Bağlantıyı Geri Al'ı kullan."),
                (refused.Error!.Code, refused.Error.Status, refused.Error.Message));
        }
        Assert.Empty(await JobsAsync(seeded.Tenant.Id));

        // The publish window's check reads the cut cards many at a time (WhollyCutCardsAsync) and says of each what the send does.
        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var check = new PublicationReadinessService(db, new CatalogPublicationService(db, PublicationReadinessPostgreSqlTests.Configuration(), new FrozenClock(Start)));
            Assert.Equal(PublicationReadinessStates.AlreadyThere, Assert.Single((await check.ReadAsync(seeded.Tenant.Id, new([card.Id], [connection.Id]), CancellationToken.None)).Value!.Items).State);
            async Task<(bool Check, bool Send)> WhollyCutAsync()
            {
                var variants = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == seeded.Tenant.Id && x.ProductId == card.Id).ToListAsync();
                return ((await PublicationUnsentVariants.WhollyCutCardsAsync(db, seeded.Tenant.Id, connection.Id, [card.Id], variants, CancellationToken.None)).Contains(card.Id),
                    await PublicationUnsentVariants.CutRefusalAsync(db, seeded.Tenant.Id, card.Id, connection.Id, false, CancellationToken.None) is not null);
            }
            Assert.Equal((true, true), await WhollyCutAsync());
            var one = await db.ProductVariants.Where(x => x.TenantId == seeded.Tenant.Id && x.ProductId == card.Id).Select(x => x.Id).FirstAsync();
            await db.MarketplaceVariantLinks.Where(x => x.ConnectionId == connection.Id && x.VariantId == one).ExecuteDeleteAsync();
            Assert.Equal((false, false), await WhollyCutAsync());
        }
    }

    // Some variants cut, the others there: nothing is left to send, and the refusal counts the cut ones.
    [PostgreSqlFact]
    public async Task APublicationOfAPartlyCutCardWhoseRestIsThere_SaysHowManyWereCut()
    {
        var (seeded, connection) = await SeedAsync("TRENDYOL");
        var card = seeded.Cards[0];
        await MakeLiveAsync(seeded.Tenant.Id, connection.Id);
        await using (var db = fixture.CreateContext())
        {
            var variantIds = await db.ProductVariants.Where(x => x.TenantId == seeded.Tenant.Id && x.ProductId == card.Id).OrderBy(x => x.Id).Select(x => x.Id).ToListAsync();
            Assert.True(variantIds.Count > 1);
            await db.MarketplaceVariantLinks.Where(x => x.TenantId == seeded.Tenant.Id && x.ConnectionId == connection.Id && variantIds.Contains(x.VariantId)).ExecuteDeleteAsync();
            db.MarketplaceVariantLinks.AddRange(variantIds.Select((id, index) => new MarketplaceVariantLink
            {
                Id = Guid.CreateVersion7(),
                TenantId = seeded.Tenant.Id,
                ConnectionId = connection.Id,
                VariantId = id,
                ExternalId = $"partly-cut-{id:N}",
                HealthStatus = index == 0 ? MarketplaceVariantLinkHealth.Unlinked : null,
                HealthReason = index == 0 ? MarketplaceVariantLinkHealth.UnlinkedReasonPrefix + MarketplaceVariantLinkHealth.NotFound : null
            }));
            await db.SaveChangesAsync();
        }

        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var refused = await Catalog(db).EnqueuePublicationAsync(seeded.Tenant.Id, card.Id, connection.Id, IdempotencyKey, "golden", CancellationToken.None);
            Assert.Equal(("PRODUCT_ALREADY_LIVE", 409,
                "Bu ürünün 1 varyantının Trendyol bağlantısını sen kopardın; öteki varyantlar zaten orada. Yeniden bağlamak için platform menüsünden Bağlantıyı Geri Al'ı kullan."),
                (refused.Error!.Code, refused.Error.Status, refused.Error.Message));
        }
        Assert.Empty(await JobsAsync(seeded.Tenant.Id));
    }

    // The cut variant holds no LIVE state, so only its link says it is there.
    [PostgreSqlFact]
    public async Task AnN11Send_LeavesOutTheVariantTheOwnerCut_AndGoesWithTheOthers()
    {
        var (seeded, connection) = await SeedAsync("N11");
        var card = seeded.Cards[0];
        await MakeDraftListingsAsync(seeded.Tenant.Id, connection.Id);
        await using var db = fixture.CreateContext(new FrozenClock(Start));
        var variantIds = await db.ProductVariants.Where(x => x.TenantId == seeded.Tenant.Id && x.ProductId == card.Id).OrderBy(x => x.Id).Select(x => x.Id).ToListAsync();
        Assert.True(variantIds.Count > 1);
        await db.MarketplaceVariantLinks.Where(x => x.TenantId == seeded.Tenant.Id && x.ConnectionId == connection.Id && variantIds.Contains(x.VariantId)).ExecuteDeleteAsync();
        db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink
        {
            Id = Guid.CreateVersion7(),
            TenantId = seeded.Tenant.Id,
            ConnectionId = connection.Id,
            VariantId = variantIds[0],
            ExternalId = "cut-n11",
            HealthStatus = MarketplaceVariantLinkHealth.Unlinked,
            HealthReason = MarketplaceVariantLinkHealth.UnlinkedReasonPrefix + MarketplaceVariantLinkHealth.NotFound
        });
        await db.SaveChangesAsync();

        var built = await new N11ProductPublicationComposer(db, Configuration()).BuildAsync(seeded.Tenant.Id, card.Id, connection.Id, CancellationToken.None);
        Assert.True(built.Succeeded, built.Error?.Message);
        Assert.Equal(variantIds.Skip(1).Order(), built.Value!.Variants.Select(x => x.VariantId).Order());
    }

    [PostgreSqlTheory]
    [InlineData("TRENDYOL", false, true)]
    [InlineData("TRENDYOL", true, false)]
    [InlineData("PTTAVM", true, false)]
    [InlineData("SHOPIFY", false, true)]
    public async Task AWriteSwitchOff_RefusesThePublicationAndTheUpdate_AndQueuesNothing(string platform, bool global, bool connectionSwitch)
    {
        var (seeded, connection) = await SeedAsync(platform, connectionSwitch);
        var card = seeded.Cards[0];
        await MakeDraftListingsAsync(seeded.Tenant.Id, connection.Id);
        var before = await ProfileAsync(seeded.Tenant.Id, card.Id, connection.Id);

        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var publication = await Catalog(db, global).EnqueuePublicationAsync(seeded.Tenant.Id, card.Id, connection.Id, IdempotencyKey, "golden", CancellationToken.None);
            Assert.Equal(("EXTERNAL_WRITES_DISABLED", 422), (publication.Error!.Code, publication.Error.Status));
        }
        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var update = await Catalog(db, global).EnqueueProductUpdateWithNoticesAsync(seeded.Tenant.Id, card.Id, connection.Id, IdempotencyKey, "golden", CancellationToken.None);
            Assert.Equal(("EXTERNAL_WRITES_DISABLED", 422), (update.Error!.Code, update.Error.Status));
        }

        Assert.Empty(await JobsAsync(seeded.Tenant.Id));
        var after = await ProfileAsync(seeded.Tenant.Id, card.Id, connection.Id);
        Assert.Equal((before.DesiredStatus, before.ActualStatus, before.Version), (after.DesiredStatus, after.ActualStatus, after.Version));
    }

    [PostgreSqlTheory]
    [InlineData("TRENDYOL")]
    [InlineData("HEPSIBURADA")]
    [InlineData("N11")]
    [InlineData("PAZARAMA")]
    [InlineData("PTTAVM")]
    public async Task AProductUpdate_QueuesOneUpdateJobUnderItsDedupAndEffectKeys_AndTheSameRequestAgainGetsTheSameJob(string platform)
    {
        var (seeded, connection) = await SeedAsync(platform);
        var card = seeded.Cards[0];
        await MakeLiveAsync(seeded.Tenant.Id, connection.Id);

        Guid jobId;
        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var queued = await Catalog(db).EnqueueProductUpdateWithNoticesAsync(seeded.Tenant.Id, card.Id, connection.Id, IdempotencyKey, "golden", CancellationToken.None);
            Assert.True(queued.Succeeded, queued.Error?.Code);
            jobId = queued.Value!.JobId;
        }

        var job = Assert.Single(await JobsAsync(seeded.Tenant.Id, MarketplaceJobTypes.ProductUpdate));
        Assert.Equal(jobId, job.Id);
        var payload = JsonSerializer.Deserialize<ProductUpdateJobPayload>(job.PayloadJson)!;
        var profile = await ProfileAsync(seeded.Tenant.Id, card.Id, connection.Id);
        var dedup = $"product-update:{connection.Id:N}:{card.Id:N}:{payload.PayloadHash}";
        Assert.Equal(dedup, job.JobDedupKey);
        Assert.Equal($"{dedup}:{Sha256Hex("golden-publish")}", job.EffectIdempotencyKey);
        Assert.Equal((JobStatus.Pending, 12, "user", "golden", JobPriorityPolicy.For(MarketplaceJobTypes.ProductUpdate, userInitiated: true)),
            (job.Status, job.MaxAttempts, job.TriggerType, job.CorrelationId, job.Priority));
        Assert.Equal((jobId, card.Id, profile.Id), (payload.JobId, payload.ProductId, payload.ProfileId));
        // PTT AVM's update is one unapproved-style request (PttAvmProductUpdateComposer) with no approved parts; the others
        // take their phase from the composer's mode.
        if (platform == "PTTAVM")
            Assert.Equal(("SUBMIT_UNAPPROVED", "", "", ""), (payload.Phase, payload.ApprovedContentPayloadJson, payload.ApprovedVariantPayloadJson, payload.ApprovedDeliveryPayloadJson));
        else
            Assert.Equal(payload.Mode == "APPROVED" ? "SUBMIT_CONTENT" : "SUBMIT_UNAPPROVED", payload.Phase);
        Assert.Equal(("LIVE", "UPDATE_QUEUED", (string?)null), (profile.DesiredStatus, profile.ActualStatus, profile.LastRejectionCode));

        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var again = await Catalog(db).EnqueueProductUpdateWithNoticesAsync(seeded.Tenant.Id, card.Id, connection.Id, "another-key", "golden-2", CancellationToken.None);
            Assert.True(again.Succeeded, again.Error?.Code);
            Assert.Equal(jobId, again.Value!.JobId);
        }
        Assert.Single(await JobsAsync(seeded.Tenant.Id, MarketplaceJobTypes.ProductUpdate));

        // 21-3, VLY-1: with another update of the card (other content, so another dedup key) still running, a new one is refused and
        // the running one stays current; once it ended, the new one is taken.
        async Task<ServiceResult<ProductUpdateQueued>> AskAsync()
        {
            await using var db = fixture.CreateContext(new FrozenClock(Start));
            return await Catalog(db).EnqueueProductUpdateWithNoticesAsync(seeded.Tenant.Id, card.Id, connection.Id, "later", "golden-3", CancellationToken.None);
        }
        await using (var db = fixture.CreateContext())
            await db.IntegrationJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(set => set.SetProperty(x => x.JobDedupKey, $"product-update:{connection.Id:N}:{card.Id:N}:other").SetProperty(x => x.Status, JobStatus.RetryScheduled));
        var version = (await ProfileAsync(seeded.Tenant.Id, card.Id, connection.Id)).Version;
        var refused = await AskAsync();
        Assert.Equal((409, CatalogPublicationService.PublicationWriteInProgressCode), (refused.Error?.Status, refused.Error?.Code));
        Assert.Single(await JobsAsync(seeded.Tenant.Id, MarketplaceJobTypes.ProductUpdate));
        Assert.Equal(version, (await ProfileAsync(seeded.Tenant.Id, card.Id, connection.Id)).Version);
        await using (var db = fixture.CreateContext())
            await db.IntegrationJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, JobStatus.Succeeded));
        var taken = await AskAsync();
        Assert.True(taken.Succeeded, taken.Error?.Code);
        Assert.NotEqual(jobId, taken.Value!.JobId);
    }

    // Çalışanlar (owner, 19 Dec 2026) names a send by what was picked: the job keeps the pick (an update of every field keeps
    // none), and the pictures alone are a picture send there.
    [PostgreSqlFact]
    public async Task AProductUpdate_KeepsThePickedFields_AndThePicturesAloneAreAPictureSendInCalisanlar()
    {
        var (seeded, connection) = await SeedAsync("TRENDYOL");
        await MakeLiveAsync(seeded.Tenant.Id, connection.Id);

        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            Assert.True((await Catalog(db).EnqueueProductUpdateWithNoticesAsync(seeded.Tenant.Id, seeded.Cards[0].Id, connection.Id, IdempotencyKey, "golden-all", CancellationToken.None)).Succeeded);
            var pictures = await Catalog(db).EnqueueProductUpdateWithNoticesAsync(seeded.Tenant.Id, seeded.Cards[1].Id, connection.Id, "pictures", "golden-pictures", CancellationToken.None, [" images"]);
            Assert.True(pictures.Succeeded, pictures.Error?.Code);
        }

        var jobs = (await JobsAsync(seeded.Tenant.Id, MarketplaceJobTypes.ProductUpdate)).ToDictionary(job => job.CorrelationId);
        Assert.Null(JsonSerializer.Deserialize<ProductUpdateJobPayload>(jobs["golden-all"].PayloadJson)!.Fields);
        Assert.DoesNotContain("\"Fields\"", jobs["golden-all"].PayloadJson, StringComparison.Ordinal);
        Assert.Equal(["IMAGES"], JsonSerializer.Deserialize<ProductUpdateJobPayload>(jobs["golden-pictures"].PayloadJson)!.Fields);
        await using var read = fixture.CreateContext();
        var sends = await new BackgroundRunService(read, TimeProvider.System).RunningSendsAsync(seeded.Tenant.Id, [], CancellationToken.None);
        Assert.Equal([("golden-all", RunningSendPolicy.Update), ("golden-pictures", RunningSendPolicy.Pictures)],
            sends.Select(send => (jobs.Values.Single(job => $"{job.Id:N}" == send.Key).CorrelationId, send.Operation)).OrderBy(x => x.CorrelationId, StringComparer.Ordinal).ToArray());
    }

    [PostgreSqlFact]
    public async Task APazaramaSaleSwitch_QueuesOneArchiveJobUnderItsKeys_AndTheSameBarcodesAgainGetTheSameJob()
    {
        var (seeded, connection) = await SeedAsync("PAZARAMA");
        var card = seeded.Cards[0];
        List<string> barcodes;
        await using (var db = fixture.CreateContext())
        {
            var variants = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == seeded.Tenant.Id && x.ProductId == card.Id).ToListAsync();
            foreach (var variant in variants)
                db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = seeded.Tenant.Id, ConnectionId = connection.Id, VariantId = variant.Id, ExternalId = variant.Barcode!, ExternalBarcode = variant.Barcode, ExternalSku = variant.Sku, Version = 1 });
            await db.SaveChangesAsync();
            barcodes = [.. variants.Select(x => x.Barcode!)];
        }
        // Sent in reverse order with a repeat and blanks: the job takes them trimmed, distinct and in ordinal order.
        var sent = barcodes.AsEnumerable().Reverse().Select(code => $" {code} ").Append(barcodes[0]).ToList();
        var normalized = barcodes.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToList();

        Guid jobId;
        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var queued = await Catalog(db).EnqueuePazaramaSaleStatusAsync(seeded.Tenant.Id, connection.Id, sent, close: true, IdempotencyKey, "golden", CancellationToken.None);
            Assert.True(queued.Succeeded, queued.Error?.Code);
            jobId = queued.Value;
        }

        var job = Assert.Single(await JobsAsync(seeded.Tenant.Id));
        var dedup = $"pazarama-sale:{connection.Id:N}:True:{Sha256Hex(string.Join('|', normalized))}";
        Assert.Equal((jobId, MarketplaceJobTypes.ProductArchive), (job.Id, job.JobType));
        Assert.Equal($"{dedup}:{jobId:N}", job.JobDedupKey);
        // The key also marks what was asked for (the barcodes): the same key with other barcodes is another request (B23).
        Assert.Equal($"{dedup}:r{Sha256Hex(string.Join('|', normalized.Select(code => code.ToUpperInvariant())))[..16]}:{Sha256Hex("golden-publish")}", job.EffectIdempotencyKey);
        Assert.Equal((JobStatus.Pending, 3, "user", "golden", JobPriorityPolicy.For(MarketplaceJobTypes.ProductArchive, userInitiated: true)),
            (job.Status, job.MaxAttempts, job.TriggerType, job.CorrelationId, job.Priority));
        var payload = JsonSerializer.Deserialize<SaleStatusJobPayload>(job.PayloadJson)!;
        Assert.Equal((jobId, true, Start), (payload.JobId, payload.Close, payload.StartedAt));
        Assert.Equal(normalized, payload.SaleStatusBarcodes);

        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var again = await Catalog(db).EnqueuePazaramaSaleStatusAsync(seeded.Tenant.Id, connection.Id, normalized, close: true, "another-key", "golden-2", CancellationToken.None);
            Assert.Equal(jobId, again.Value);
            Assert.Equal(jobId, (await Catalog(db).EnqueuePazaramaSaleStatusAsync(seeded.Tenant.Id, connection.Id, sent, close: true, IdempotencyKey, "golden-3", CancellationToken.None)).Value);
            var other = await Catalog(db).EnqueuePazaramaSaleStatusAsync(seeded.Tenant.Id, connection.Id, [normalized[0]], close: true, IdempotencyKey, "golden-4", CancellationToken.None);
            Assert.Equal((409, "IDEMPOTENCY_KEY_CONFLICT"), (other.Error!.Status, other.Error.Code));
        }
        Assert.Single(await JobsAsync(seeded.Tenant.Id));
        // Çalışanlar (owner, 19 Dec 2026): the sale close is the person's send, named by its model, until it ends.
        await using (var read = fixture.CreateContext())
        {
            var send = Assert.Single(await new BackgroundRunService(read, TimeProvider.System).RunningSendsAsync(seeded.Tenant.Id, [], CancellationToken.None));
            Assert.Equal(($"{jobId:N}", "PAZARAMA", RunningSendPolicy.SaleClose, RunningSendPolicy.Queued, (string?)"MZ300", 1, (Guid?)card.Id),
                (send.Key, send.PlatformCode, send.Operation, send.State, send.Subject, send.Products, send.ProductId));
        }
        await using (var db = fixture.CreateContext())
            await db.IntegrationJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Succeeded));
        await using (var read = fixture.CreateContext())
            Assert.Empty(await new BackgroundRunService(read, TimeProvider.System).RunningSendsAsync(seeded.Tenant.Id, [], CancellationToken.None));
    }

    [PostgreSqlFact]
    public async Task AStatusRefresh_WaitsForTheRunningCreate_ThenQueuesTheApprovalCheckUnderItsKey()
    {
        var (seeded, connection) = await SeedAsync("TRENDYOL");
        var card = seeded.Cards[0];
        await MakeDraftListingsAsync(seeded.Tenant.Id, connection.Id);
        Guid createId;
        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
            createId = (await Catalog(db).EnqueuePublicationAsync(seeded.Tenant.Id, card.Id, connection.Id, IdempotencyKey, "golden", CancellationToken.None)).Value;

        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var refused = await Catalog(db).RequestPublicationStatusRefreshAsync(seeded.Tenant.Id, card.Id, connection.Id, CancellationToken.None);
            Assert.Equal(("PUBLICATION_WRITE_IN_PROGRESS", 409), (refused.Error!.Code, refused.Error.Status));
        }

        await using (var db = fixture.CreateContext())
            await db.IntegrationJobs.Where(x => x.Id == createId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Succeeded));
        var profile = await ProfileAsync(seeded.Tenant.Id, card.Id, connection.Id);
        Guid checkId;
        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var refreshed = await Catalog(db).RequestPublicationStatusRefreshAsync(seeded.Tenant.Id, card.Id, connection.Id, CancellationToken.None);
            Assert.True(refreshed.Succeeded, refreshed.Error?.Code);
            checkId = refreshed.Value;
        }

        var check = Assert.Single(await JobsAsync(seeded.Tenant.Id, MarketplaceJobTypes.ProductApprovalReconcile));
        var hash = JsonSerializer.Deserialize<ProductPublicationJobPayload>((await JobsAsync(seeded.Tenant.Id, MarketplaceJobTypes.ProductCreate)).Single().PayloadJson)!.PayloadHash;
        Assert.Equal(checkId, check.Id);
        Assert.Equal($"product-approval:{connection.Id:N}:{profile.Id:N}:{hash}", check.JobDedupKey);
        Assert.Equal((JobStatus.Pending, (7 * 24 * 12) + 1, "user", $"publication-status:{card.Id:N}", JobPriorityPolicy.For(MarketplaceJobTypes.ProductApprovalReconcile, userInitiated: true)),
            (check.Status, check.MaxAttempts, check.TriggerType, check.CorrelationId, check.Priority));
        var payload = JsonSerializer.Deserialize<ProductApprovalReconciliationJobPayload>(check.PayloadJson)!;
        Assert.Equal((checkId, card.Id, profile.Id, hash, Start, Start.AddDays(7), (string?)null), (payload.JobId, payload.ProductId, payload.ProfileId, payload.PayloadHash, payload.StartedAt, payload.DeadlineAt, payload.ExternalOperationId));
        Assert.Equal(profile.Version + 1, (await ProfileAsync(seeded.Tenant.Id, card.Id, connection.Id)).Version);

        // Asked again while the check waits: the same check is put back in line, not a second one.
        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
            Assert.Equal(checkId, (await Catalog(db).RequestPublicationStatusRefreshAsync(seeded.Tenant.Id, card.Id, connection.Id, CancellationToken.None)).Value);
        Assert.Single(await JobsAsync(seeded.Tenant.Id, MarketplaceJobTypes.ProductApprovalReconcile));
    }
}
