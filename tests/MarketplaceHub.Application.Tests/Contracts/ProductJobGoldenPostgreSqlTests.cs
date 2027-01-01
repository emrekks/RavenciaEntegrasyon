using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// ISLEYICI-9 stage 5 step 3d (16 Nov 2026): the product writes (PRODUCT_CREATE with the approval check it queues,
// PRODUCT_UPDATE, PRODUCT_ARCHIVE as Pazarama's sale-status switch) pinned before they move out of the processor together
// with the publication-side link writes (ProductLinks). The cards are the model-composer golden's (one model in three
// colours, publishable on every marketplace); the jobs are queued the way the panel queues them (CatalogService), so the
// exact body each marketplace receives is the composer's. For every marketplace: an accepted send read to its end, a
// refused send, a batch that stays pending, and the same job run again after it was accepted; the update accepted and
// refused; Pazarama's sale-status switch accepted and refused. Each records every call, every result and the tenant's rows.
// A scenario's name is its ending, asserted beside the golden: the marketplace answers its lines under the key the panel reads them
// by (Hepsiburada, n11 and Shopify the stock code, the others the barcode), so an accepted send is one that ends accepted.
[Collection("postgres-integration")]
public sealed class ProductJobGoldenPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Start = JobGolden.Start;
    private static readonly string[] Platforms = ["TRENDYOL", "HEPSIBURADA", "N11", "PAZARAMA", "PTTAVM", "SHOPIFY"];

    private static readonly string[] WriteMethods =
        ["products.Create", "products.UpdateUnapproved", "products.UpdateApprovedContent", "products.UpdateApprovedVariants", "products.UpdateApprovedDelivery", "products.Archive"];

    private sealed class ProductRun(PostgreSqlTenantIsolationFixture fixture)
    {
        public readonly GoldenClock Clock = new(Start);
        public readonly Dictionary<Guid, string> Known = [];
        public readonly List<object> Runs = [];
        private readonly List<string> calls = [];
        // What Hepsiburada's create says while it waits, checked beside the golden (its texts are not in GoldenMessageTexts).
        public readonly List<string> HepsiburadaWaits = [];
        public ModelComposerGoldenPostgreSqlTests.Seeded Seeded = null!;
        public PlatformConnection Connection = null!;

        public IConfiguration Configuration => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["FeatureFlags:ExternalWrites"] = "true",
            ["Hepsiburada:AuthenticationMode"] = "BASIC"
        }).Build();

        public async Task SeedAsync(string platform)
        {
            Seeded = await ModelComposerGoldenPostgreSqlTests.SeedAsync(fixture, "same");
            Connection = Seeded.Connections.Single(x => x.PlatformCode == platform);
            Known[Seeded.Tenant.Id] = "tenant";
            foreach (var connection in Seeded.Connections) { Known[connection.Id] = $"connection-{connection.PlatformCode}"; Known[connection.PublicId] = $"connection-public-{connection.PlatformCode}"; }
            foreach (var (card, index) in Seeded.Cards.Select((card, index) => (card, index))) Known[card.Id] = $"card-{index}";
            await using var db = fixture.CreateContext();
            // A seeded connection starts with its writes off; the owner's switch is turned on for this one.
            await db.PlatformConnections.Where(x => x.Id == Connection.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SettingsJson, platform == "N11" ? """{"N11ShipmentTemplate":"Standart","ExternalWritesEnabled":true}""" : """{"ExternalWritesEnabled":true}"""));
            if (platform == "PTTAVM")
                db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = Seeded.Tenant.Id, ConnectionId = Connection.Id, ResourceType = MarketplaceExternalWritePolicies.Manual, Enabled = true, UserDefined = true });
            // The write evidence a connection test leaves (Hepsiburada's price and stock writes, Shopify's publication scopes).
            string[] evidence = platform switch
            {
                "HEPSIBURADA" => [MarketplaceCapabilities.PriceWrite, MarketplaceCapabilities.InventoryWrite],
                "SHOPIFY" => [MarketplaceCapabilities.ProductWrite, MarketplaceCapabilities.InventoryWrite, MarketplaceCapabilities.PublicationRead, MarketplaceCapabilities.PublicationWrite],
                _ => []
            };
            foreach (var code in evidence)
            {
                var capability = new PlatformCapability { Id = Guid.CreateVersion7(), TenantId = Seeded.Tenant.Id, ConnectionId = Connection.Id, Code = code, SupportLevel = CapabilitySupportLevel.Supported, ApiVersion = Connection.ApiVersion, Environment = Connection.Environment, StoreScope = Connection.ExternalStoreId, SourceUrl = $"https://{CapabilityEvidencePolicy.OfficialDocumentationHost(platform)}/docs", SourceVersion = "V1", VerifiedAt = Start.AddDays(-1), Version = 1 };
                Known[capability.Id] = $"capability-{code}";
                db.PlatformCapabilities.Add(capability);
            }
            await db.SaveChangesAsync();
            foreach (var variant in await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == Seeded.Tenant.Id).ToListAsync()) Known[variant.Id] = $"variant-{variant.Sku}";
            foreach (var profile in await db.ChannelListingProfiles.AsNoTracking().Where(x => x.TenantId == Seeded.Tenant.Id).ToListAsync()) Known[profile.Id] = $"profile-{Known[profile.ConnectionId]}-{Known[profile.ProductId]}";
            foreach (var listing in await db.ChannelListingVariants.AsNoTracking().Where(x => x.TenantId == Seeded.Tenant.Id).ToListAsync()) Known[listing.Id] = $"listing-{Known[listing.ProfileId]}-{listing.ExternalSku}";
            foreach (var offer in await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == Seeded.Tenant.Id).ToListAsync()) Known[offer.Id] = $"offer-{Known[offer.ConnectionId]}-{Known[offer.VariantId]}";
            foreach (var link in await db.MarketplaceVariantLinks.AsNoTracking().Where(x => x.TenantId == Seeded.Tenant.Id).ToListAsync()) Known[link.Id] = $"link-{Known[link.ConnectionId]}-{Known[link.VariantId]}";
        }

        public CatalogService Catalog(AppDbContext db) => CatalogServiceGraph.Create(db, null!, Configuration, new FrozenClock(Start), new MemoryCache(new MemoryCacheOptions()));

        public async Task<JobExecutionResult> RunAsync(string label, IntegrationJob job, GoldenMarketplace port)
        {
            JobExecutionResult result;
            await using (var db = fixture.CreateContext(new FrozenClock(Start)))
                result = await new MarketplaceJobProcessor(db, port, port, port, port, port, port, port, port, null!, port, Configuration, Clock)
                    .ProcessAsync(Seeded.Tenant.Id, Connection.Id, job.JobType, job.PayloadJson, $"pjg-{label}", CancellationToken.None, job.Id);
            var recorded = result;
            if (Connection.PlatformCode == "HEPSIBURADA" && result is { ErrorCode: "PRODUCT_BATCH_PENDING", ErrorSummary: { } waiting })
            {
                HepsiburadaWaits.Add(waiting);
                recorded = result with { ErrorSummary = null };
            }
            Runs.Add(new { Run = label, job.JobType, Result = recorded, Calls = port.Calls.ToList() });
            calls.AddRange(port.Calls);
            port.Calls.Clear();
            return result;
        }

        // How many times a call was made over every run.
        public int CallsOf(string method) => calls.Count(call => call.StartsWith($"{method} ", StringComparison.Ordinal));

        public async Task<IntegrationJob> JobAsync(Guid id)
        {
            await using var db = fixture.CreateContext();
            return await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == id);
        }

        // The job run again by the queue with the payload its last run left, until it stops retrying.
        public async Task<JobExecutionResult> RunUntilDoneAsync(string label, Guid jobId, GoldenMarketplace port, int runs = 4)
        {
            JobExecutionResult result = JobExecutionResult.Success();
            for (var index = 0; index < runs; index++)
            {
                if (index > 0) Clock.Advance(TimeSpan.FromMinutes(2));
                result = await RunAsync($"{label}-{index}", await JobAsync(jobId), port);
                if (result.Kind != JobCompletionKind.Retry) break;
            }
            return result;
        }

        public async Task MatchesAsync(string goldenPath)
        {
            await using var check = fixture.CreateContext();
            foreach (var job in await check.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == Seeded.Tenant.Id).OrderBy(x => x.JobType).ThenBy(x => x.Id).ToListAsync())
                Known.TryAdd(job.Id, $"job-{job.JobType}");
            var tables = await JobGolden.TablesAsync(check, Seeded.Tenant.Id, Known);
            JobGolden.Matches(goldenPath, new { Runs, Tables = tables }, Known, maskPayloadHashes: true);
        }
    }

    private static bool KeyedBySku(string platform) => platform is "HEPSIBURADA" or "N11" or "SHOPIFY";

    // The id each marketplace gives an accepted line: Shopify's variant gid, Hepsiburada's HB code.
    private static string RemoteId(string platform, string key, int index) => platform switch
    {
        "SHOPIFY" => $"gid://shopify/ProductVariant/{9001 + index}",
        "HEPSIBURADA" => $"HBCV0000GOLDEN{index}",
        _ => $"remote-{key}"
    };

    private static GoldenMarketplace Port(string platform, string scenario, IReadOnlyList<string> keys)
    {
        var port = new GoldenMarketplace();
        var refused = GoldenMarketplace.Error(AdapterErrorClass.Validation, "REMOTE_VALIDATION", 400);
        var accepted = AdapterResult<RemoteOperationRef>.Success(new("product-op-1", "PRODUCT", Start.AddMinutes(1)));
        port.Answers["products.Create"] = _ => scenario == "refused" ? AdapterResult<RemoteOperationRef>.Failure(refused) : accepted;
        foreach (var method in WriteMethods.Where(method => method != "products.Create"))
            port.Answers[method] = _ => scenario == "refused" ? AdapterResult<RemoteOperationRef>.Failure(refused) : accepted;
        port.Answers["products.GetOperation"] = _ => scenario == "pending"
            ? AdapterResult<RemoteOperationStatus>.Success(new("product-op-1", "IN_PROGRESS", []))
            : AdapterResult<RemoteOperationStatus>.Success(new("product-op-1", "COMPLETED",
                [.. keys.Select((key, index) => new RemoteOperationLine(key, true, RemoteId(platform, key, index), null, false, platform == "HEPSIBURADA" ? "MATCHED" : null))]));
        port.Answers["products.GetPublicationStatus"] = args => AdapterResult<RemotePublicationStatus>.Success(new((string)args[0]!, "APPROVED", "remote-product-1", $"remote-{args[0]}", null, "{}"));
        return port;
    }

    public static TheoryData<string, string> CreateScenarios()
    {
        var data = new TheoryData<string, string>();
        foreach (var platform in Platforms)
            foreach (var scenario in new[] { "accepted", "refused", "pending", "repeat" })
                data.Add(platform, scenario);
        return data;
    }

    [PostgreSqlTheory]
    [MemberData(nameof(CreateScenarios))]
    public async Task AProductCreateSendsAndStoresTheSameThings(string platform, string scenario)
    {
        using var culture = JobGolden.InvariantCulture();
        var run = new ProductRun(fixture);
        await run.SeedAsync(platform);
        var card = run.Seeded.Cards[0];
        await MakeUnpublishedAsync(run);
        Guid jobId;
        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var queued = await run.Catalog(db).EnqueuePublicationAsync(run.Seeded.Tenant.Id, card.Id, run.Connection.Id, "golden-publish", "golden", CancellationToken.None);
            Assert.True(queued.Succeeded, queued.Error?.Code);
            jobId = queued.Value;
        }
        run.Known[jobId] = "create-job";
        var port = Port(platform, scenario, await ResultKeys(run, card.Id));
        var submitted = await run.JobAsync(jobId);
        AssertEnding(scenario, await run.RunUntilDoneAsync("create", jobId, port));
        if (scenario == "repeat")
        {
            run.Clock.Advance(TimeSpan.FromMinutes(5));
            var again = await run.RunAsync("create-again", submitted, port);
            Assert.Equal((JobCompletionKind.ManualReview, "EXTERNAL_EFFECT_AMBIGUOUS"), (again.Kind, again.ErrorCode));
        }
        Assert.Equal(1, run.CallsOf("products.Create"));
        if (platform == "HEPSIBURADA" && scenario != "refused")
            Assert.Equal(["Hepsiburada ürün import sonucu bekleniyor.", .. scenario == "pending" ? Enumerable.Repeat("Hepsiburada ürün import işlemi sürüyor.", 3) : []], run.HepsiburadaWaits);
        // The approval check the send queued, run once as the queue would.
        IntegrationJob? approval;
        await using (var db = fixture.CreateContext())
            approval = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == run.Seeded.Tenant.Id && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile).OrderBy(x => x.Id).FirstOrDefaultAsync();
        if (approval is not null)
        {
            run.Known[approval.Id] = "approval-job";
            run.Clock.Advance(TimeSpan.FromMinutes(5));
            var approved = await run.RunAsync("approval", approval, port);
            if (scenario == "accepted") Assert.Equal((JobCompletionKind.Succeeded, null), (approved.Kind, approved.ErrorCode));
        }
        // Shopify has no approval step: its accepted product is live at once.
        Assert.Equal(scenario is "accepted" or "repeat" && platform != "SHOPIFY", approval is not null);
        await run.MatchesAsync($"ProductJobs/{platform.ToLowerInvariant()}-product_create-{scenario}.golden.json");
    }

    public static TheoryData<string, string> UpdateScenarios()
    {
        var data = new TheoryData<string, string>();
        foreach (var platform in Platforms)
            foreach (var scenario in new[] { "accepted", "refused" })
                data.Add(platform, scenario);
        return data;
    }

    [PostgreSqlTheory]
    [MemberData(nameof(UpdateScenarios))]
    public async Task AProductUpdateSendsAndStoresTheSameThings(string platform, string scenario)
    {
        using var culture = JobGolden.InvariantCulture();
        var run = new ProductRun(fixture);
        await run.SeedAsync(platform);
        var card = run.Seeded.Cards[0];
        await MakeLiveAsync(run);
        Guid jobId;
        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var queued = await run.Catalog(db).EnqueueProductUpdateWithNoticesAsync(run.Seeded.Tenant.Id, card.Id, run.Connection.Id, "golden-update", "golden", CancellationToken.None);
            Assert.True(queued.Succeeded, queued.Error?.Code);
            jobId = queued.Value!.JobId;
        }
        run.Known[jobId] = "update-job";
        var port = Port(platform, scenario, await ResultKeys(run, card.Id));
        AssertEnding(scenario, await run.RunUntilDoneAsync("update", jobId, port, runs: 6));
        await run.MatchesAsync($"ProductJobs/{platform.ToLowerInvariant()}-product_update-{scenario}.golden.json");
    }

    // An update refused once and sent again: the second, accepted one starts clean. The variant kept the first one's refusal, so the accepted
    // update was reported as refused with the old reason and no approval check was queued (scan 1 Jan 2027).
    [PostgreSqlTheory]
    [InlineData("TRENDYOL")]
    [InlineData("HEPSIBURADA")]
    [InlineData("N11")]
    [InlineData("PAZARAMA")]
    public async Task AnUpdateAcceptedAfterARefusalKeepsNothingOfTheRefusal(string platform)
    {
        var run = new ProductRun(fixture);
        await run.SeedAsync(platform);
        var card = run.Seeded.Cards[0];
        await MakeLiveAsync(run);
        var keys = await ResultKeys(run, card.Id);
        async Task<JobExecutionResult> SendAsync(string name, bool refused)
        {
            Guid jobId;
            await using (var db = fixture.CreateContext(new FrozenClock(Start)))
            {
                var queued = await run.Catalog(db).EnqueueProductUpdateWithNoticesAsync(run.Seeded.Tenant.Id, card.Id, run.Connection.Id, name, "golden", CancellationToken.None);
                Assert.True(queued.Succeeded, queued.Error?.Code);
                jobId = queued.Value!.JobId;
            }
            var port = Port(platform, "accepted", keys);
            if (refused)
                port.Answers["products.GetOperation"] = _ => AdapterResult<RemoteOperationStatus>.Success(new("product-op-1", "COMPLETED",
                    [.. keys.Select((key, index) => new RemoteOperationLine(key, false, RemoteId(platform, key, index), "REMOTE_LINE_REFUSED", false))]));
            var ended = await run.RunUntilDoneAsync(name, jobId, port, runs: 6);
            // As the queue stores the ended job, so the same content sent again gets a job of its own.
            await using (var db = fixture.CreateContext())
                await db.IntegrationJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, refused ? JobStatus.Blocked : JobStatus.Succeeded).SetProperty(x => x.LastErrorCode, ended.ErrorCode));
            return ended;
        }
        async Task<(List<string> Statuses, List<string?> Codes, string Card)> RowsAsync()
        {
            await using var db = fixture.CreateContext();
            var profile = await db.ChannelListingProfiles.AsNoTracking().SingleAsync(x => x.ConnectionId == run.Connection.Id && x.ProductId == card.Id);
            var rows = await db.ChannelListingVariants.AsNoTracking().Where(x => x.ProfileId == profile.Id).ToListAsync();
            return ([.. rows.Select(x => x.ActualStatus)], [.. rows.Select(x => x.RejectionCode)], profile.ActualStatus);
        }

        Assert.Equal(JobCompletionKind.Blocked, (await SendAsync("refused", refused: true)).Kind);
        Assert.Contains("UPDATE_REJECTED", (await RowsAsync()).Statuses);

        var second = await SendAsync("accepted", refused: false);

        Assert.True(second.Kind == JobCompletionKind.Succeeded, $"{platform}: {second.Kind} {second.ErrorCode} {second.ErrorSummary}");
        var (statuses, codes, cardStatus) = await RowsAsync();
        Assert.DoesNotContain("UPDATE_REJECTED", statuses);
        Assert.All(codes, Assert.Null);
        Assert.DoesNotContain("REJECTED", cardStatus, StringComparison.Ordinal);
    }

    // The answers an accepted product update's poll reads, pinned before UpdateProduct is broken into stages: one line
    // refused (keyed the way each marketplace answers: Hepsiburada, n11 and Shopify by stock code, the others by barcode), the whole
    // request rejected, a status the panel does not know, and a poll the marketplace refuses.
    public static TheoryData<string, string> UpdatePollScenarios() => new()
    {
        { "TRENDYOL", "line-refused" }, { "TRENDYOL", "rejected" }, { "TRENDYOL", "status-unknown" }, { "TRENDYOL", "poll-refused" },
        { "HEPSIBURADA", "line-refused" }, { "HEPSIBURADA", "rejected" }, { "N11", "line-refused" }, { "N11", "rejected" },
        { "PAZARAMA", "line-refused" }, { "SHOPIFY", "line-refused" }
    };

    [PostgreSqlTheory]
    [MemberData(nameof(UpdatePollScenarios))]
    public async Task AProductUpdatePollAnswerIsReadTheSameWay(string platform, string scenario)
    {
        using var culture = JobGolden.InvariantCulture();
        var run = new ProductRun(fixture);
        await run.SeedAsync(platform);
        var card = run.Seeded.Cards[0];
        await MakeLiveAsync(run);
        var keys = await ResultKeys(run, card.Id);
        Guid jobId;
        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var queued = await run.Catalog(db).EnqueueProductUpdateWithNoticesAsync(run.Seeded.Tenant.Id, card.Id, run.Connection.Id, "golden-update", "golden", CancellationToken.None);
            Assert.True(queued.Succeeded, queued.Error?.Code);
            jobId = queued.Value!.JobId;
        }
        run.Known[jobId] = "update-job";
        var port = Port(platform, "accepted", keys);
        port.Answers["products.GetOperation"] = _ => scenario switch
        {
            "rejected" => AdapterResult<RemoteOperationStatus>.Success(new("product-op-1", "REJECTED", [])),
            "status-unknown" => AdapterResult<RemoteOperationStatus>.Success(new("product-op-1", "PAUSED", [])),
            "poll-refused" => AdapterResult<RemoteOperationStatus>.Failure(GoldenMarketplace.Error(AdapterErrorClass.Validation, "REMOTE_VALIDATION", 400)),
            _ => AdapterResult<RemoteOperationStatus>.Success(new("product-op-1", "COMPLETED",
                [.. keys.Select((key, index) => new RemoteOperationLine(key, index != 0, RemoteId(platform, key, index), index == 0 ? "REMOTE_LINE_REFUSED" : null, false))]))
        };
        var ended = await run.RunUntilDoneAsync("update", jobId, port, runs: 6);
        // Whatever the answer is, it is read to an end that is no success.
        Assert.True(ended.Kind is JobCompletionKind.Blocked or JobCompletionKind.ManualReview, $"{platform} {scenario}: {ended.Kind} {ended.ErrorCode}");
        await run.MatchesAsync($"ProductJobs/{platform.ToLowerInvariant()}-product_update_poll-{scenario}.golden.json");
    }

    // A finished answer that names the products by a code the panel did not send (here the barcode instead of the stock code) is
    // no acceptance: Hepsiburada's and n11's go to review, and Shopify's, whose answer carries the whole family, waits for the
    // card's own lines.
    [PostgreSqlTheory]
    [InlineData("HEPSIBURADA", true, JobCompletionKind.ManualReview, "PRODUCT_UPDATE_BATCH_CONTRACT_INVALID")]
    [InlineData("N11", false, JobCompletionKind.ManualReview, "PRODUCT_BATCH_CONTRACT_INVALID")]
    [InlineData("SHOPIFY", false, JobCompletionKind.Retry, "PRODUCT_BATCH_PENDING")]
    public async Task AnAnswerThatNamesOtherCodesIsNoAcceptance(string platform, bool update, JobCompletionKind kind, string code)
    {
        using var culture = JobGolden.InvariantCulture();
        var run = new ProductRun(fixture);
        await run.SeedAsync(platform);
        var card = run.Seeded.Cards[0];
        await (update ? MakeLiveAsync(run) : MakeUnpublishedAsync(run));
        var jobId = await QueueAsync(run, card.Id, update, "golden-other-codes");
        run.Known[jobId] = update ? "update-job" : "create-job";
        var port = Port(platform, "accepted", await ListingBarcodes(run, card.Id));
        var ended = await run.RunUntilDoneAsync(update ? "update" : "create", jobId, port);
        Assert.Equal((kind, code), (ended.Kind, ended.ErrorCode));
        await run.MatchesAsync($"ProductJobs/{platform.ToLowerInvariant()}-product_{(update ? "update" : "create")}-other-codes.golden.json");
    }

    [PostgreSqlTheory]
    [InlineData("accepted")]
    [InlineData("refused")]
    public async Task APazaramaSaleStatusSwitchSendsAndStoresTheSameThings(string scenario)
    {
        using var culture = JobGolden.InvariantCulture();
        var run = new ProductRun(fixture);
        await run.SeedAsync("PAZARAMA");
        var barcodes = await ListingBarcodes(run, run.Seeded.Cards[0].Id);
        await using (var db = fixture.CreateContext())
        {
            // Pazarama addresses a product by its barcode: the links an import would have made.
            foreach (var variant in await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == run.Seeded.Tenant.Id && x.ProductId == run.Seeded.Cards[0].Id).ToListAsync())
                db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = run.Seeded.Tenant.Id, ConnectionId = run.Connection.Id, VariantId = variant.Id, ExternalId = variant.Barcode!, ExternalBarcode = variant.Barcode, ExternalSku = variant.Sku, Version = 1 });
            await db.SaveChangesAsync();
        }
        Guid jobId;
        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var queued = await run.Catalog(db).EnqueuePazaramaSaleStatusAsync(run.Seeded.Tenant.Id, run.Connection.Id, barcodes, close: true, "golden-sale", "golden", CancellationToken.None);
            Assert.True(queued.Succeeded, queued.Error?.Code);
            jobId = queued.Value;
        }
        run.Known[jobId] = "archive-job";
        var port = Port("PAZARAMA", scenario, barcodes);
        // Pazarama's approved list names a barcode without saying whether it is on sale (marketplace-docs/pazarama.md).
        port.Answers["products.ListCatalog"] = _ => AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Success(new([new($"code:{barcodes[0]}", barcodes[0], "golden", "", null, null, null, null, [],
            [new(barcodes[0], barcodes[0], barcodes[0], null, new Dictionary<string, string>(), false, null, null, null, null, "TRY", "{}")], "{}")], null, false, 1, []));
        await run.RunUntilDoneAsync("archive", jobId, port);
        await run.MatchesAsync($"ProductJobs/pazarama-product_archive-{scenario}.golden.json");
    }

    // An answer that never came (a timeout) leaves the send in doubt: the job goes to review and the same job run again asks for
    // a look instead of sending the product a second time, on every marketplace.
    public static TheoryData<string, bool> EveryWrite()
    {
        var data = new TheoryData<string, bool>();
        foreach (var platform in Platforms) { data.Add(platform, false); data.Add(platform, true); }
        return data;
    }

    [PostgreSqlTheory]
    [MemberData(nameof(EveryWrite))]
    public async Task AProductWriteLeftInDoubtIsNeverSentAgain(string platform, bool update)
    {
        var run = new ProductRun(fixture);
        await run.SeedAsync(platform);
        var card = run.Seeded.Cards[0];
        await (update ? MakeLiveAsync(run) : MakeUnpublishedAsync(run));
        var jobId = await QueueAsync(run, card.Id, update, "doubt");
        var port = Port(platform, "accepted", await ResultKeys(run, card.Id));
        var writes = 0;
        foreach (var method in WriteMethods)
            port.Answers[method] = _ =>
            {
                writes++;
                return AdapterResult<RemoteOperationRef>.Failure(GoldenMarketplace.Error(AdapterErrorClass.TransientNetwork, "NETWORK_TIMEOUT"));
            };

        // Pazarama's create first waits for its family's order, its update skips an empty phase.
        var first = await run.RunUntilDoneAsync("doubt", jobId, port);
        Assert.Equal((JobCompletionKind.ManualReview, "EXTERNAL_EFFECT_AMBIGUOUS", 1), (first.Kind, first.ErrorCode, writes));
        run.Clock.Advance(TimeSpan.FromMinutes(5));
        var again = await run.RunAsync("doubt-again", await run.JobAsync(jobId), port);
        Assert.Equal((JobCompletionKind.ManualReview, "EXTERNAL_EFFECT_AMBIGUOUS", 1), (again.Kind, again.ErrorCode, writes));
    }

    // The card's create or update, queued as the panel queues it.
    private async Task<Guid> QueueAsync(ProductRun run, Guid cardId, bool update, string key)
    {
        await using var db = fixture.CreateContext(new FrozenClock(Start));
        if (update)
        {
            var updated = await run.Catalog(db).EnqueueProductUpdateWithNoticesAsync(run.Seeded.Tenant.Id, cardId, run.Connection.Id, key, "golden", CancellationToken.None);
            Assert.True(updated.Succeeded, updated.Error?.Code);
            return updated.Value!.JobId;
        }
        var published = await run.Catalog(db).EnqueuePublicationAsync(run.Seeded.Tenant.Id, cardId, run.Connection.Id, key, "golden", CancellationToken.None);
        Assert.True(published.Succeeded, published.Error?.Code);
        return published.Value;
    }

    // Not on the marketplace yet: the card's listing rows are drafts, and no variant is linked (the seed links Hepsiburada's and n11's).
    private async Task MakeUnpublishedAsync(ProductRun run)
    {
        await using var db = fixture.CreateContext();
        var profileIds = await db.ChannelListingProfiles.Where(x => x.TenantId == run.Seeded.Tenant.Id && x.ConnectionId == run.Connection.Id).Select(x => x.Id).ToListAsync();
        await db.ChannelListingVariants.Where(x => x.TenantId == run.Seeded.Tenant.Id && profileIds.Contains(x.ProfileId)).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ActualStatus, "DRAFT"));
        await db.MarketplaceVariantLinks.Where(x => x.TenantId == run.Seeded.Tenant.Id && x.ConnectionId == run.Connection.Id).ExecuteDeleteAsync();
    }

    // The card is live on the marketplace: its publication was accepted earlier.
    private async Task MakeLiveAsync(ProductRun run)
    {
        await using var db = fixture.CreateContext();
        await db.ChannelListingProfiles.Where(x => x.TenantId == run.Seeded.Tenant.Id && x.ConnectionId == run.Connection.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ActualStatus, "LIVE"));
        var variantIds = await db.ProductVariants.Where(x => x.TenantId == run.Seeded.Tenant.Id).Select(x => x.Id).ToListAsync();
        foreach (var variantId in variantIds)
            db.MarketplaceListingStates.Add(new MarketplaceListingState { Id = Guid.CreateVersion7(), TenantId = run.Seeded.Tenant.Id, ConnectionId = run.Connection.Id, VariantId = variantId, DesiredStatus = "ACTIVE", ActualStatus = "LIVE", Version = 1 });
        await db.SaveChangesAsync();
    }

    private static void AssertEnding(string scenario, JobExecutionResult ended) =>
        Assert.Equal(scenario switch
        {
            "refused" => (JobCompletionKind.Blocked, "REMOTE_VALIDATION"),
            "pending" => (JobCompletionKind.Retry, "PRODUCT_BATCH_PENDING"),
            _ => (JobCompletionKind.Succeeded, null)
        }, (ended.Kind, ended.ErrorCode));

    // The key a marketplace's answer names each of the card's variants by.
    private async Task<IReadOnlyList<string>> ResultKeys(ProductRun run, Guid productId)
    {
        if (!KeyedBySku(run.Connection.PlatformCode)) return await ListingBarcodes(run, productId);
        await using var db = fixture.CreateContext();
        return [.. (await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == run.Seeded.Tenant.Id && x.ProductId == productId).Select(x => x.Sku).ToListAsync()).Order(StringComparer.Ordinal)];
    }

    private async Task<IReadOnlyList<string>> ListingBarcodes(ProductRun run, Guid productId)
    {
        await using var db = fixture.CreateContext();
        return [.. (await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == run.Seeded.Tenant.Id && x.ProductId == productId).Select(x => x.Barcode!).ToListAsync()).Order(StringComparer.Ordinal)];
    }
}
