using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Shopify;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// Scan of 2 December 2026 (product, catalogue and publication): a card's publication sends and the checks they queue.
[Collection("postgres-integration")]
public sealed class PublicationScanFixesPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Start = JobGolden.Start;

    private sealed class Run(PostgreSqlTenantIsolationFixture fixture)
    {
        public readonly GoldenClock Clock = new(Start);
        public ModelComposerGoldenPostgreSqlTests.Seeded Seeded = null!;
        public PlatformConnection Connection = null!;
        public Guid TenantId => Seeded.Tenant.Id;

        public IConfiguration Configuration => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["FeatureFlags:ExternalWrites"] = "true",
            ["Hepsiburada:AuthenticationMode"] = "BASIC"
        }).Build();

        public async Task SeedAsync(string platform)
        {
            Seeded = await ModelComposerGoldenPostgreSqlTests.SeedAsync(fixture, "same");
            Connection = Seeded.Connections.Single(x => x.PlatformCode == platform);
            await using var db = fixture.CreateContext();
            await db.PlatformConnections.Where(x => x.Id == Connection.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SettingsJson, """{"ExternalWritesEnabled":true}"""));
            string[] evidence = platform switch
            {
                "HEPSIBURADA" => [MarketplaceCapabilities.PriceWrite, MarketplaceCapabilities.InventoryWrite],
                "SHOPIFY" => [MarketplaceCapabilities.ProductWrite, MarketplaceCapabilities.InventoryWrite, MarketplaceCapabilities.PublicationRead, MarketplaceCapabilities.PublicationWrite],
                _ => []
            };
            if (evidence.Length > 0)
            {
                foreach (var code in evidence)
                    db.PlatformCapabilities.Add(new PlatformCapability { Id = Guid.CreateVersion7(), TenantId = TenantId, ConnectionId = Connection.Id, Code = code, SupportLevel = CapabilitySupportLevel.Supported, ApiVersion = Connection.ApiVersion, Environment = Connection.Environment, StoreScope = Connection.ExternalStoreId, SourceUrl = $"https://{CapabilityEvidencePolicy.OfficialDocumentationHost(platform)}/docs", SourceVersion = "V1", VerifiedAt = Start.AddDays(-1), Version = 1 });
                await db.SaveChangesAsync();
            }
            var profileIds = await db.ChannelListingProfiles.Where(x => x.TenantId == TenantId && x.ConnectionId == Connection.Id).Select(x => x.Id).ToListAsync();
            await db.ChannelListingVariants.Where(x => x.TenantId == TenantId && profileIds.Contains(x.ProfileId)).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ActualStatus, "DRAFT"));
        }

        public CatalogService Catalog(AppDbContext db) => CatalogServiceGraph.Create(db, null!, Configuration, new FrozenClock(Start), new MemoryCache(new MemoryCacheOptions()));

        public async Task<ServiceResult<Guid>> PublishAsync(Guid productId, string key)
        {
            await using var db = fixture.CreateContext(new FrozenClock(Start));
            return await Catalog(db).EnqueuePublicationAsync(TenantId, productId, Connection.Id, key, "scan", CancellationToken.None);
        }

        public async Task<JobExecutionResult> RunAsync(Guid jobId, GoldenMarketplace port)
        {
            var job = await JobAsync(jobId);
            await using var db = fixture.CreateContext(new FrozenClock(Start));
            return await new MarketplaceJobProcessor(db, port, port, port, port, port, port, port, port, null!, port, Configuration, Clock)
                .ProcessAsync(TenantId, Connection.Id, job.JobType, job.PayloadJson, $"scan-{Guid.NewGuid():N}", CancellationToken.None, job.Id);
        }

        public async Task<IntegrationJob> JobAsync(Guid id)
        {
            await using var db = fixture.CreateContext();
            return await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == id);
        }

        // The job's payload and status as the queue stores them after a run.
        public async Task StoreAsync(Guid jobId, JobExecutionResult result)
        {
            await using var db = fixture.CreateContext();
            var status = result.Kind switch
            {
                JobCompletionKind.Retry => JobStatus.RetryScheduled,
                JobCompletionKind.Succeeded => JobStatus.Succeeded,
                JobCompletionKind.ManualReview => JobStatus.ManualReview,
                _ => JobStatus.Blocked
            };
            await db.IntegrationJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, status).SetProperty(x => x.LastErrorCode, result.ErrorCode));
        }

        public async Task<ChannelListingProfile> ProfileAsync(Guid productId)
        {
            await using var db = fixture.CreateContext();
            return await db.ChannelListingProfiles.AsNoTracking().SingleAsync(x => x.TenantId == TenantId && x.ConnectionId == Connection.Id && x.ProductId == productId);
        }
    }

    private static GoldenMarketplace Port(string operationStatus, IEnumerable<RemoteOperationLine>? lines = null)
    {
        var port = new GoldenMarketplace();
        port.Answers["products.Create"] = _ => AdapterResult<RemoteOperationRef>.Success(new("product-op-1", "PRODUCT", Start.AddMinutes(1)));
        port.Answers["products.GetOperation"] = _ => AdapterResult<RemoteOperationStatus>.Success(new("product-op-1", operationStatus, [.. lines ?? []]));
        return port;
    }

    // A variant's barcode changed on the card, so its next publication carries another payload.
    private static Task<int> Rebarcode(AppDbContext db, Guid productId, string from, string to) =>
        db.ProductVariants.Where(x => x.ProductId == productId && x.Barcode == from)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Barcode, to).SetProperty(x => x.BarcodeNormalized, to));

    // UK-1: a card whose create is still out is not sent again when its payload changed; the API answers that a send runs.
    [PostgreSqlFact]
    public async Task UK1_PublishRefusesASecondCreateWhileTheCardsSendRuns()
    {
        var run = new Run(fixture);
        await run.SeedAsync("TRENDYOL");
        var card = run.Seeded.Cards[0];
        var first = await run.PublishAsync(card.Id, "first");
        Assert.True(first.Succeeded, first.Error?.Message);
        await using (var db = fixture.CreateContext())
            await Rebarcode(db, card.Id, "869000000111", "869000000199");

        var second = await run.PublishAsync(card.Id, "second");

        Assert.False(second.Succeeded);
        Assert.Equal("PUBLICATION_WRITE_IN_PROGRESS", second.Error!.Code);
        Assert.Equal(409, second.Error.Status);
        await using var check = fixture.CreateContext();
        Assert.Equal(1, await check.IntegrationJobs.CountAsync(x => x.TenantId == run.TenantId && x.JobType == MarketplaceJobTypes.ProductCreate));
        // The same payload asked again is the running send itself (an idempotent retry of the request).
        await using (var db = fixture.CreateContext())
            await Rebarcode(db, card.Id, "869000000199", "869000000111");
        var again = await run.PublishAsync(card.Id, "again");
        Assert.True(again.Succeeded, again.Error?.Message);
        Assert.Equal(first.Value, again.Value);
    }

    // A Trendyol create whose batch accepted the card's M and refused its L: the card is PARTIAL_FAILURE and the M waits for
    // approval behind the check the job queued.
    private static async Task<Guid> PartlyRefusedSendAsync(Run run, Guid productId)
    {
        var queued = await run.PublishAsync(productId, "first");
        Assert.True(queued.Succeeded, queued.Error?.Message);
        await run.StoreAsync(queued.Value, await run.RunAsync(queued.Value, Port("IN_PROGRESS")));
        var answered = await run.RunAsync(queued.Value, Port("COMPLETED",
            [new RemoteOperationLine("869000000011", true, "remote-m", null, false), new RemoteOperationLine("869000000111", false, null, "REMOTE_VALIDATION", false)]));
        Assert.Equal("PRODUCT_BATCH_PARTIAL_FAILURE", answered.ErrorCode);
        await run.StoreAsync(queued.Value, answered);
        Assert.Equal("PARTIAL_FAILURE", (await run.ProfileAsync(productId)).ActualStatus);
        return queued.Value;
    }

    // UK-2: a variant the marketplace accepted and still reviews is on it; only the refused variant is sent again.
    [PostgreSqlFact]
    public async Task UK2_PublishSendsOnlyTheRefusedVariantNotTheOneAwaitingApproval()
    {
        var run = new Run(fixture);
        await run.SeedAsync("TRENDYOL");
        var card = run.Seeded.Cards[0];
        await PartlyRefusedSendAsync(run, card.Id);

        await using var db = fixture.CreateContext();
        var draft = await new ProductPublicationComposer(db, run.Configuration).BuildAsync(run.TenantId, card.Id, run.Connection.Id, CancellationToken.None, onlyUnsentVariants: true);

        Assert.True(draft.Succeeded, draft.Error?.Message);
        Assert.Equal(["869000000111"], draft.Value!.Variants.Select(x => x.Barcode).ToArray());
    }

    // Review of 2 Dec 2026, item 1: a card whose accepted variant still waits behind its approval check is not sent again
    // while the check runs (a send of only the refused variant would take the variant out of the check, which would then
    // stop as superseded and leave the accepted one unfollowed).
    [PostgreSqlFact]
    public async Task Review1_PublishRefusesWhileTheCardsApprovalCheckRuns()
    {
        var run = new Run(fixture);
        await run.SeedAsync("TRENDYOL");
        var card = run.Seeded.Cards[0];
        await PartlyRefusedSendAsync(run, card.Id);
        await using (var db = fixture.CreateContext())
            await Rebarcode(db, card.Id, "869000000111", "869000000199");

        var again = await run.PublishAsync(card.Id, "fixed");

        Assert.False(again.Succeeded);
        Assert.Equal("PUBLICATION_WRITE_IN_PROGRESS", again.Error!.Code);
        Assert.Contains("İşlem Takibi", again.Error.Message, StringComparison.Ordinal);
        await using var check = fixture.CreateContext();
        Assert.Equal(1, await check.IntegrationJobs.CountAsync(x => x.TenantId == run.TenantId && x.JobType == MarketplaceJobTypes.ProductCreate));
        Assert.NotEqual(JobStatus.Cancelled, (await check.IntegrationJobs.SingleAsync(x => x.TenantId == run.TenantId && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile)).Status);
    }

    // Review of 2 Dec 2026, item 5b: İşlem Takibi names a variant left out of a send because it still waits for approval
    // as waiting, not as already on the marketplace.
    [PostgreSqlFact]
    public Task Review5b_JobVariantResultsNameAVariantAwaitingApprovalAsWaiting() =>
        LeftOutVariantSaysAsync(null, JobVariantResultPolicy.AwaitingApprovalReason);

    // L37-04: one whose last send ended without an answer is not said to wait for an approval.
    [PostgreSqlFact]
    public Task L37_JobVariantResultsNameAVariantWithoutAnAnswerAsUnknown() =>
        LeftOutVariantSaysAsync(ProductBatchResultPolicy.ResultUnknownStatus, JobVariantResultPolicy.ResultUnknownReason);

    private async Task LeftOutVariantSaysAsync(string? listingStatus, string reason)
    {
        var run = new Run(fixture);
        await run.SeedAsync("TRENDYOL");
        var card = run.Seeded.Cards[0];
        await PartlyRefusedSendAsync(run, card.Id);
        // The owner cancelled the waiting check and sent the refused size again.
        await using (var db = fixture.CreateContext())
        {
            await db.IntegrationJobs.Where(x => x.TenantId == run.TenantId && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Cancelled));
            await Rebarcode(db, card.Id, "869000000111", "869000000199");
            if (listingStatus is not null)
            {
                var accepted = await db.ProductVariants.Where(x => x.TenantId == run.TenantId && x.Barcode == "869000000011").Select(x => x.Id).SingleAsync();
                Assert.Equal(1, await db.ChannelListingVariants
                    .Where(x => x.TenantId == run.TenantId && x.VariantId == accepted && db.ChannelListingProfiles.Any(profile => profile.Id == x.ProfileId && profile.ConnectionId == run.Connection.Id))
                    .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ActualStatus, listingStatus)));
            }
        }
        var resend = await run.PublishAsync(card.Id, "resend");
        Assert.True(resend.Succeeded, resend.Error?.Message);

        await using var read = fixture.CreateContext();
        var detail = await new JobOperationsService(read, TimeProvider.System).GetAsync(run.TenantId, resend.Value, CancellationToken.None);

        Assert.True(detail.Succeeded, detail.Error?.Message);
        var waiting = Assert.Single(detail.Value!.VariantResults!.Items, x => x.Barcode == "869000000011");
        Assert.Equal(reason, waiting.Reason);
    }

    // Review of 2 Dec 2026, item 6: İşlem Takibi's retry of an old create does not run it while another send of the card runs.
    [PostgreSqlFact]
    public async Task Review6_RetryOfAnOldCreateWaitsForTheCardsRunningSend()
    {
        var run = new Run(fixture);
        await run.SeedAsync("TRENDYOL");
        var card = run.Seeded.Cards[0];
        var old = await run.PublishAsync(card.Id, "old");
        Assert.True(old.Succeeded, old.Error?.Message);
        await using (var db = fixture.CreateContext())
        {
            await db.IntegrationJobs.Where(x => x.Id == old.Value).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Blocked));
            var dedup = $"product-update:{run.Connection.Id:N}:{card.Id:N}:running";
            db.IntegrationJobs.Add(new IntegrationJob { Id = Guid.CreateVersion7(), TenantId = run.TenantId, ConnectionId = run.Connection.Id, JobType = MarketplaceJobTypes.ProductUpdate, PayloadJson = "{}", PayloadVersion = 1, PayloadHash = "h", JobDedupKey = dedup, EffectIdempotencyKey = dedup, Priority = 10, Status = JobStatus.Pending, AvailableAt = Start, MaxAttempts = 10, CorrelationId = "review6", CreatedAt = Start, Version = 1 }.Stamped());
            await db.SaveChangesAsync();
        }

        await using var retry = fixture.CreateContext();
        var result = await new JobOperationsService(retry, TimeProvider.System).RetryAsync(run.TenantId, old.Value, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("PUBLICATION_WRITE_IN_PROGRESS", result.Error!.Code);
        Assert.Equal(JobStatus.Blocked, (await run.JobAsync(old.Value)).Status);
    }

    // Review of 2 Dec 2026, item 6: a create's answer that a newer send of the card took over leaves the card's status to it
    // on the normal result path too.
    [PostgreSqlFact]
    public async Task Review6_ACreatesAnswerLeavesTheNewerSendsCardStatus()
    {
        var run = new Run(fixture);
        await run.SeedAsync("TRENDYOL");
        var card = run.Seeded.Cards[0];
        var queued = await run.PublishAsync(card.Id, "first");
        Assert.True(queued.Succeeded, queued.Error?.Message);
        await run.StoreAsync(queued.Value, await run.RunAsync(queued.Value, Port("IN_PROGRESS")));
        var profile = await run.ProfileAsync(card.Id);
        await using (var db = fixture.CreateContext())
        {
            var variants = await db.ProductVariants.Where(x => x.ProductId == card.Id).Select(x => new { x.Id, x.Barcode }).ToListAsync();
            var small = variants.Single(x => x.Barcode == "869000000011").Id;
            var large = variants.Single(x => x.Barcode == "869000000111").Id;
            // The newer send carries S; M's state row is gone, so this job's answer for M still reads.
            await db.MarketplaceListingStates.Where(x => x.ConnectionId == run.Connection.Id && x.VariantId == small).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.PayloadHash, "NEWERSEND"));
            await db.MarketplaceListingStates.Where(x => x.ConnectionId == run.Connection.Id && x.VariantId == large).ExecuteDeleteAsync();
            await db.ChannelListingProfiles.Where(x => x.Id == profile.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ActualStatus, "QUEUED"));
        }

        await run.RunAsync(queued.Value, Port("COMPLETED", [new RemoteOperationLine("869000000111", true, "remote-l", null, false)]));

        Assert.Equal("QUEUED", (await run.ProfileAsync(card.Id)).ActualStatus);
    }

    // Review of 2 Dec 2026, item 7 (owner: "bekliyor say"): a Hepsiburada create line "Can not update product in matched or
    // in catalog progress status" is the product in Hepsiburada's catalog process from an earlier upload, not a refusal.
    // The send waits for the approval check, which reads it seldom (the trackingId answer does not change) and says where
    // to look; nothing is sent again.
    [PostgreSqlFact]
    public async Task Review7_AHepsiburadaCatalogProcessLineWaitsForTheApprovalCheckInsteadOfARefusal()
    {
        const string catalogProcess = "Can not update product in matched or in catalog progress status";
        var run = new Run(fixture);
        await run.SeedAsync("HEPSIBURADA");
        var card = run.Seeded.Cards[0];
        // A card not on Hepsiburada yet: the seed's links of it go.
        await using (var db = fixture.CreateContext())
        {
            var variantIds = await db.ProductVariants.Where(x => x.ProductId == card.Id).Select(x => x.Id).ToListAsync();
            await db.MarketplaceVariantLinks.Where(x => x.ConnectionId == run.Connection.Id && variantIds.Contains(x.VariantId)).ExecuteDeleteAsync();
        }
        var queued = await run.PublishAsync(card.Id, "first");
        Assert.True(queued.Succeeded, queued.Error?.Message);
        var skus = await SkusAsync(card.Id);
        GoldenMarketplace HbPort() => Port("COMPLETED", [.. skus.Select(sku => new RemoteOperationLine(sku, false, null, catalogProcess, false))]);
        await run.StoreAsync(queued.Value, await run.RunAsync(queued.Value, Port("IN_PROGRESS")));

        var created = await run.RunAsync(queued.Value, HbPort());

        Assert.NotEqual("PRODUCT_BATCH_REJECTED", created.ErrorCode);
        Assert.NotEqual(JobCompletionKind.Blocked, created.Kind);
        Assert.Contains(ProductBatchResultPolicy.HepsiburadaCatalogProcessNote, created.ErrorSummary ?? "", StringComparison.Ordinal);
        var profile = await run.ProfileAsync(card.Id);
        IntegrationJob approval;
        await using (var check = fixture.CreateContext())
        {
            Assert.All(await check.ChannelListingVariants.Where(x => x.ProfileId == profile.Id).Select(x => x.ActualStatus).ToListAsync(),
                status => Assert.Equal(ProductBatchResultPolicy.ResultUnknownStatus, status));
            approval = await check.IntegrationJobs.SingleAsync(x => x.TenantId == run.TenantId && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile);
        }
        // Yayınla does not send these barcodes again while their check runs.
        Assert.Equal("PUBLICATION_WRITE_IN_PROGRESS", (await run.PublishAsync(card.Id, "again")).Error?.Code);

        var port = HbPort();
        var checkResult = await run.RunAsync(approval.Id, port);

        Assert.Equal(JobCompletionKind.Retry, checkResult.Kind);
        Assert.True(checkResult.RetryAfter >= TimeSpan.FromMinutes(30), $"{checkResult.RetryAfter}");
        Assert.Contains(ProductBatchResultPolicy.HepsiburadaCatalogProcessNote, checkResult.ErrorSummary ?? "", StringComparison.Ordinal);
        Assert.DoesNotContain(port.Calls, call => call.StartsWith("products.Create", StringComparison.Ordinal));
        await using var after = fixture.CreateContext();
        Assert.All(await after.ChannelListingVariants.Where(x => x.ProfileId == profile.Id).Select(x => x.ActualStatus).ToListAsync(),
            status => Assert.Equal("APPROVAL_PENDING", status));
    }

    private async Task<List<string>> SkusAsync(Guid productId)
    {
        await using var db = fixture.CreateContext();
        return await db.ProductVariants.Where(x => x.ProductId == productId).OrderBy(x => x.SortOrder).Select(x => x.Sku).ToListAsync();
    }

    // UK-2: Toplu Yayınla leaves a card whose approval check still runs, as it leaves one whose send runs.
    [PostgreSqlFact]
    public async Task UK2_BulkPublishSkipsACardWhoseApprovalCheckStillRuns()
    {
        var run = new Run(fixture);
        await run.SeedAsync("TRENDYOL");
        var card = run.Seeded.Cards[0];
        await PartlyRefusedSendAsync(run, card.Id);

        BulkPublicationResult result;
        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var bulk = await run.Catalog(db).EnqueueBulkPublicationAsync(run.TenantId, Guid.CreateVersion7(), new BulkPublicationCommand([card.Id], [run.Connection.Id]), $"bulk-{Guid.NewGuid():N}", "scan", CancellationToken.None);
            Assert.True(bulk.Succeeded, bulk.Error?.Message);
            result = bulk.Value!;
        }

        Assert.Equal(0, result.Queued);
        Assert.Equal(1, result.Skipped);
        await using var check = fixture.CreateContext();
        Assert.Equal(1, await check.IntegrationJobs.CountAsync(x => x.TenantId == run.TenantId && x.JobType == MarketplaceJobTypes.ProductCreate));
        var approval = await check.IntegrationJobs.SingleAsync(x => x.TenantId == run.TenantId && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile);
        Assert.NotEqual(JobStatus.Cancelled, approval.Status);
    }

    // UK-4: a batch whose result did not come in four hours queues the approval check, which reads the products' state;
    // nothing is created again and the card does not wait in review for a hand refresh.
    [PostgreSqlFact]
    public async Task UK4_AnExpiredBatchResultQueuesTheApprovalCheckWithoutSendingAgain()
    {
        var run = new Run(fixture);
        await run.SeedAsync("TRENDYOL");
        var card = run.Seeded.Cards[0];
        var queued = await run.PublishAsync(card.Id, "first");
        Assert.True(queued.Succeeded, queued.Error?.Message);
        await run.StoreAsync(queued.Value, await run.RunAsync(queued.Value, Port("IN_PROGRESS")));
        run.Clock.Advance(TimeSpan.FromHours(5));
        var port = Port("IN_PROGRESS");

        var result = await run.RunAsync(queued.Value, port);

        Assert.Equal("PRODUCT_BATCH_RESULT_EXPIRED", result.ErrorCode);
        Assert.DoesNotContain(port.Calls, call => call.StartsWith("products.Create", StringComparison.Ordinal));
        // Review of 2 Dec 2026, item 5a: the card claims nothing; its result is unknown and being checked.
        Assert.Equal(ProductBatchResultPolicy.ResultUnknownStatus, (await run.ProfileAsync(card.Id)).ActualStatus);
        Assert.True(CatalogPublicationService.IsPlatformUpdateInProgress(ProductBatchResultPolicy.ResultUnknownStatus));
        Assert.Contains("sonuç bilinmiyor", result.ErrorSummary, StringComparison.Ordinal);
        await using var check = fixture.CreateContext();
        var approval = await check.IntegrationJobs.SingleAsync(x => x.TenantId == run.TenantId && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile);
        Assert.Equal(JobStatus.Pending, approval.Status);
        var profile = await run.ProfileAsync(card.Id);
        Assert.All(await check.ChannelListingVariants.Where(x => x.ProfileId == profile.Id).Select(x => x.ActualStatus).ToListAsync(),
            status => Assert.Equal(ProductBatchResultPolicy.ResultUnknownStatus, status));
    }

    // UK-1: an earlier send whose variants a newer send of the card took over leaves the card's status to the newer send.
    [PostgreSqlFact]
    public async Task UK1_AnEarlierSendsOutcomeDoesNotOverwriteTheNewerSendsCardStatus()
    {
        var run = new Run(fixture);
        await run.SeedAsync("TRENDYOL");
        var card = run.Seeded.Cards[0];
        var queued = await run.PublishAsync(card.Id, "first");
        Assert.True(queued.Succeeded, queued.Error?.Message);
        var submitted = await run.RunAsync(queued.Value, Port("IN_PROGRESS"));
        Assert.Equal(JobCompletionKind.Retry, submitted.Kind);
        await run.StoreAsync(queued.Value, submitted);
        // A newer send of the card (queued before this rule, or by another path) now carries every variant.
        var profile = await run.ProfileAsync(card.Id);
        await using (var db = fixture.CreateContext())
        {
            var variantIds = await db.ChannelListingVariants.Where(x => x.ProfileId == profile.Id).Select(x => x.VariantId).ToListAsync();
            await db.MarketplaceListingStates.Where(x => x.TenantId == run.TenantId && x.ConnectionId == run.Connection.Id && variantIds.Contains(x.VariantId))
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.PayloadHash, "NEWERSEND").SetProperty(x => x.ActualStatus, "QUEUED"));
            await db.ChannelListingProfiles.Where(x => x.Id == profile.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ActualStatus, "QUEUED"));
        }

        // The earlier send's answer names barcodes it no longer owns: its own job goes to review, the card stays the newer send's.
        var result = await run.RunAsync(queued.Value, Port("COMPLETED", [new RemoteOperationLine("86900000" + "0011", true, "remote-1", null, false)]));

        Assert.Equal(JobCompletionKind.ManualReview, result.Kind);
        Assert.Equal("QUEUED", (await run.ProfileAsync(card.Id)).ActualStatus);
    }

    // A card not on Hepsiburada yet, sent once with success; its rows then read as `status`.
    private async Task<(Run Run, Guid ProductId, Guid Sent)> SentOnceAsync(string status)
    {
        var run = new Run(fixture);
        await run.SeedAsync("HEPSIBURADA");
        var card = run.Seeded.Cards[0].Id;
        await using (var db = fixture.CreateContext())
            await db.MarketplaceVariantLinks.Where(x => x.ConnectionId == run.Connection.Id).ExecuteDeleteAsync();
        var sent = await run.PublishAsync(card, "first");
        Assert.True(sent.Succeeded, sent.Error?.Message);
        await FinishAsync(run, card, sent.Value, status, Start.AddHours(-2));
        return (run, card, sent.Value);
    }

    private async Task FinishAsync(Run run, Guid productId, Guid jobId, string status, DateTimeOffset createdAt)
    {
        await using var db = fixture.CreateContext();
        await db.IntegrationJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Succeeded).SetProperty(x => x.CreatedAt, createdAt));
        var profile = await run.ProfileAsync(productId);
        await db.ChannelListingProfiles.Where(x => x.Id == profile.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ActualStatus, status));
        await db.ChannelListingVariants.Where(x => x.ProfileId == profile.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ActualStatus, status));
        var variantIds = await db.ProductVariants.Where(x => x.ProductId == productId).Select(x => x.Id).ToListAsync();
        await db.MarketplaceListingStates.Where(x => x.ConnectionId == run.Connection.Id && variantIds.Contains(x.VariantId)).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ActualStatus, status));
    }

    // L12-02: a refused card published again unchanged goes again; one nobody refused is still the send it was.
    [PostgreSqlTheory]
    [InlineData("REJECTED", true)]
    [InlineData("DRAFT", false)]
    public async Task L1202_ARefusedCardPublishedAgainUnchangedIsSentAgain(string status, bool goesAgain)
    {
        var (run, card, sent) = await SentOnceAsync(status);

        var again = await run.PublishAsync(card, "again");

        Assert.True(again.Succeeded, again.Error?.Message);
        Assert.Equal(goesAgain, again.Value != sent);
        Assert.Equal(goesAgain ? JobStatus.Pending : JobStatus.Succeeded, (await run.JobAsync(again.Value)).Status);
    }

    // L05-2: content sent as A, then as B, then turned back to A is sent: the old A's success is not what the marketplace holds now.
    [PostgreSqlFact]
    public async Task L052_ContentTurnedBackToAnEarlierSendIsSentAgain()
    {
        var (run, card, first) = await SentOnceAsync("DRAFT");
        await using (var db = fixture.CreateContext()) await Rebarcode(db, card, "869000000111", "869000000199");
        var second = await run.PublishAsync(card, "second");
        Assert.True(second.Succeeded, second.Error?.Message);
        Assert.NotEqual(first, second.Value);
        await FinishAsync(run, card, second.Value, "DRAFT", Start.AddHours(-1));
        await using (var db = fixture.CreateContext()) await Rebarcode(db, card, "869000000199", "869000000111");

        var third = await run.PublishAsync(card, "third");

        Assert.True(third.Succeeded, third.Error?.Message);
        Assert.NotEqual(first, third.Value);
        Assert.Equal(JobStatus.Pending, (await run.JobAsync(third.Value)).Status);
    }

    // The card live on Shopify by the panel's own send, its variants linked there.
    private async Task<(Run Run, Guid ProductId, Guid Sent)> LiveOnShopifyAsync()
    {
        var run = new Run(fixture);
        await run.SeedAsync("SHOPIFY");
        var card = run.Seeded.Cards[0].Id;
        await using (var db = fixture.CreateContext())
        {
            await db.MarketplaceVariantLinks.Where(x => x.ConnectionId == run.Connection.Id).ExecuteDeleteAsync();
            await db.ProductVariants.Where(x => x.TenantId == run.TenantId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ModelCode, "L23A"));
        }
        var sent = await run.PublishAsync(card, "first");
        Assert.True(sent.Succeeded, sent.Error?.Message);
        await FinishAsync(run, card, sent.Value, "LIVE", Start.AddHours(-2));
        await using (var db = fixture.CreateContext())
        {
            foreach (var variantId in await db.ProductVariants.Where(x => x.ProductId == card).Select(x => x.Id).ToListAsync())
                db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = run.TenantId, ConnectionId = run.Connection.Id, VariantId = variantId, ExternalId = $"gid://shopify/ProductVariant/{variantId:N}", Version = 1 });
            await db.SaveChangesAsync();
        }
        return (run, card, sent.Value);
    }

    private async Task<ServiceResult<ProductUpdateQueued>> UpdateAsync(Run run, Guid productId, string key)
    {
        await using var db = fixture.CreateContext(new FrozenClock(Start));
        return await run.Catalog(db).EnqueueProductUpdateWithNoticesAsync(run.TenantId, productId, run.Connection.Id, key, "scan", CancellationToken.None);
    }

    // Güncelle finds no product under the card's handle. The panel's own product was deleted in Shopify: its links go. A card matched
    // to a product the panel did not open (a variant id typed by hand) never had that handle: its links stay (owner, 1 Jan 2027).
    [PostgreSqlTheory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task AShopifyUpdateWithoutItsProduct_DropsOnlyThePanelsOwnLinks(bool openedByPanel, bool lastSendFailed)
    {
        var (run, card, _) = await LiveOnShopifyAsync();
        var profile = await run.ProfileAsync(card);
        await using (var db = fixture.CreateContext())
        {
            if (lastSendFailed)
                await db.ChannelListingVariants.Where(x => x.ProfileId == profile.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ActualStatus, "BLOCKED"));
            if (!openedByPanel)
            {
                await db.ChannelListingVariants.Where(x => x.ProfileId == profile.Id).ExecuteDeleteAsync();
                await db.IntegrationJobs.Where(x => x.TenantId == run.TenantId && x.JobType == MarketplaceJobTypes.ProductCreate).ExecuteDeleteAsync();
            }
        }
        var port = new GoldenMarketplace();
        port.Answers["products.Create"] = _ => AdapterResult<RemoteOperationRef>.Failure(new(AdapterErrorClass.Validation, ShopifyHttpClient.UpdateTargetMissingCode, "yok", 422, null, null));
        async Task<int> LinksAsync()
        {
            await using var db = fixture.CreateContext();
            return await db.MarketplaceVariantLinks.CountAsync(x => x.ConnectionId == run.Connection.Id);
        }
        var linked = await LinksAsync();
        Assert.NotEqual(0, linked);

        // Pressed twice: what the first press left says nothing else to the second.
        for (var press = 0; press < (openedByPanel ? 1 : 2); press++)
        {
            var update = await UpdateAsync(run, card, $"update-{press}");
            Assert.True(update.Succeeded, update.Error?.Message);
            var result = await run.RunAsync(update.Value!.JobId, port);
            await run.StoreAsync(update.Value.JobId, result);
            Assert.Equal((JobCompletionKind.Blocked, ShopifyHttpClient.UpdateTargetMissingCode), (result.Kind, result.ErrorCode));
            Assert.Equal(openedByPanel, result.ErrorSummary!.Contains("bağları kaldırıldı", StringComparison.Ordinal));
        }

        Assert.Equal(openedByPanel ? 0 : linked, await LinksAsync());
        // A matched card's price and stock go by its links while the panel holds no listing row of its own (StandardPriceInventoryBuild).
        await using (var db = fixture.CreateContext())
            Assert.Equal(openedByPanel, await db.ChannelListingVariants.AnyAsync(x => x.ProfileId == profile.Id));
    }

    // The panel's product was deleted in Shopify and the card reset; then the owner typed the variant ids of another Shopify product. The
    // next Güncelle finds no product of the panel's again: the typed ids stay, also once the night's check confirmed them.
    [PostgreSqlTheory]
    [InlineData(MarketplaceVariantLinkHealth.Unverified)]
    [InlineData(null)]
    public async Task AShopifyUpdateAfterAReset_KeepsTheIdsTypedSince(string? health)
    {
        var (run, card, _) = await LiveOnShopifyAsync();
        var port = new GoldenMarketplace();
        port.Answers["products.Create"] = _ => AdapterResult<RemoteOperationRef>.Failure(new(AdapterErrorClass.Validation, ShopifyHttpClient.UpdateTargetMissingCode, "yok", 422, null, null));
        async Task<string> PressAsync(string key)
        {
            var update = await UpdateAsync(run, card, key);
            Assert.True(update.Succeeded, update.Error?.Message);
            var result = await run.RunAsync(update.Value!.JobId, port);
            await run.StoreAsync(update.Value.JobId, result);
            return result.ErrorSummary!;
        }

        Assert.Contains("bağları kaldırıldı", await PressAsync("deleted"), StringComparison.Ordinal);
        int typed;
        await using (var db = fixture.CreateContext())
        {
            var variantIds = await db.ProductVariants.Where(x => x.ProductId == card).Select(x => x.Id).ToListAsync();
            typed = variantIds.Count;
            foreach (var (variantId, index) in variantIds.Select((id, index) => (id, index)))
                db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = run.TenantId, ConnectionId = run.Connection.Id, VariantId = variantId, ExternalId = $"4410000000{index}", HealthStatus = health, Version = 1 });
            await db.SaveChangesAsync();
        }

        Assert.Contains("Eşleşme korundu", await PressAsync("typed"), StringComparison.Ordinal);
        await using var check = fixture.CreateContext();
        Assert.Equal(typed, await check.MarketplaceVariantLinks.CountAsync(x => x.ConnectionId == run.Connection.Id));
    }

    // L05-2 on Shopify: Güncelle always goes; the adapter compares the content with what Shopify holds.
    [PostgreSqlFact]
    public async Task L052_AShopifyUpdateIsNeverAnsweredWithAnEarlierSend()
    {
        var (run, card, sent) = await LiveOnShopifyAsync();

        var update = await UpdateAsync(run, card, "update");

        Assert.True(update.Succeeded, update.Error?.Message);
        Assert.NotEqual(sent, update.Value!.JobId);
        Assert.Equal(JobStatus.Pending, (await run.JobAsync(update.Value.JobId)).Status);
    }

    // L23-2: the model code changed after the card went live on Shopify. Neither send may go: the update would take the product for
    // deleted, the publication would open a second one. Once Shopify no longer has the old product, the card is published again.
    [PostgreSqlFact]
    public async Task L232_AModelCodeChangedAfterTheShopifyPublicationStopsBothSends()
    {
        var (run, card, _) = await LiveOnShopifyAsync();
        await using (var db = fixture.CreateContext())
            await db.ProductVariants.Where(x => x.TenantId == run.TenantId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ModelCode, "L23B"));

        var update = await UpdateAsync(run, card, "update");
        var publish = await run.PublishAsync(card, "publish");

        Assert.Equal(("SHOPIFY_PRODUCT_ADDRESS_CHANGED", 409), (update.Error?.Code, update.Error?.Status));
        Assert.Equal("SHOPIFY_PRODUCT_ADDRESS_CHANGED", publish.Error?.Code);
        Assert.Contains("başka renkler varsa onu Shopify'dan silmeyin", publish.Error?.Message, StringComparison.Ordinal);
        await using (var db = fixture.CreateContext())
        {
            Assert.Equal(1, await db.IntegrationJobs.CountAsync(x => x.TenantId == run.TenantId && x.JobType == MarketplaceJobTypes.ProductCreate));
            await db.MarketplaceVariantLinks.Where(x => x.ConnectionId == run.Connection.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.HealthStatus, MarketplaceVariantLinkHealth.NotFound));
        }
        var afterDeletion = await run.PublishAsync(card, "after");
        Assert.True(afterDeletion.Succeeded, afterDeletion.Error?.Message);

        // The product under the new address is written: the family's sends go on, whatever the old links say.
        await FinishAsync(run, card, afterDeletion.Value, "LIVE", Start.AddHours(-1));
        await using (var db = fixture.CreateContext())
            await db.MarketplaceVariantLinks.Where(x => x.ConnectionId == run.Connection.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.HealthStatus, (string?)null));
        var next = await UpdateAsync(run, card, "next");
        Assert.True(next.Succeeded, next.Error?.Message);
    }

    // L23-2: the colour went to Shopify with its sibling's send, so it has no send of its own. Moved to another model code (a file
    // may move one colour), it stops too: the product under the old address holds it.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task L232_AColourSentWithItsSiblingAndMovedToAnotherModelCodeIsStopped(bool sentBySibling)
    {
        var (run, card, sent) = await LiveOnShopifyAsync();
        var colour = run.Seeded.Cards[1].Id;
        await using (var db = fixture.CreateContext())
        {
            var variants = await db.ProductVariants.AsNoTracking().Where(x => x.ProductId == colour).ToListAsync();
            Assert.All(variants, variant => Assert.Contains(variant.Sku, db.IntegrationJobs.Single(x => x.Id == sent).PayloadJson, StringComparison.Ordinal));
            foreach (var variant in variants)
                db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = run.TenantId, ConnectionId = run.Connection.Id, VariantId = variant.Id, ExternalId = $"gid://shopify/ProductVariant/{variant.Id:N}", Version = 1 });
            var family = await db.Products.Where(x => x.Id == colour).Select(x => x.FamilyId).SingleAsync();
            var moved = await db.ProductModels.AsNoTracking().SingleAsync(x => x.Id == family);
            (moved.Id, moved.ModelCode, moved.ModelCodeKey) = (Guid.CreateVersion7(), "L23B", "L23B");
            db.ProductModels.Add(moved);
            await db.SaveChangesAsync();
            await db.Products.Where(x => x.Id == colour).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.FamilyId, moved.Id));
            await db.ProductVariants.Where(x => x.ProductId == colour).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ModelCode, "L23B"));
            // The counterpart: a send that never carried the colour says nothing of it.
            if (!sentBySibling)
                foreach (var variant in variants)
                    await db.ProductVariants.Where(x => x.Id == variant.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Sku, variant.Sku + "-N").SetProperty(x => x.SkuNormalized, variant.SkuNormalized + "-N"));
        }

        // The update found nothing under the new address and dropped the links; Yayınla would then open the second product.
        var update = await UpdateAsync(run, colour, "update");

        Assert.Equal(sentBySibling ? "SHOPIFY_PRODUCT_ADDRESS_CHANGED" : null, update.Error?.Code);
        if (sentBySibling)
        {
            // Yayınla goes past the "not opened by the panel" gate once the card counts as live there.
            var profile = await run.ProfileAsync(colour);
            await using (var db = fixture.CreateContext())
                await db.ChannelListingVariants.Where(x => x.ProfileId == profile.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ActualStatus, "LIVE"));
            Assert.Equal("SHOPIFY_PRODUCT_ADDRESS_CHANGED", (await run.PublishAsync(colour, "publish")).Error?.Code);
        }
        // The colour that stayed under the old code is not stopped.
        var stayed = await UpdateAsync(run, card, "stayed");
        Assert.True(stayed.Succeeded, stayed.Error?.Message);
    }
}
