using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ISLEYICI-10 (15 Nov 2026) characterization of the product writes' ExternalEffect records: create, update, archive and
// Pazarama's sale status change, for each answer of the marketplace (accepted, unclear, quota, refused), and a second run
// after an unclear answer (nothing is sent again) or a quota answer (sent again). Written against the code before
// ExternalEffectGuard, so moving the sites onto the guard must keep every line of it.
[Collection("postgres-integration")]
public sealed class ExternalEffectProductSitesPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlTheory]
    [InlineData("success", JobCompletionKind.Retry, "PRODUCT_BATCH_PENDING", true, "BATCH_SUBMITTED")]
    [InlineData("uncertain", JobCompletionKind.ManualReview, "EXTERNAL_EFFECT_AMBIGUOUS", false, "MANUAL_REVIEW")]
    [InlineData("quota", JobCompletionKind.Retry, "TRENDYOL_RATE_LIMITED", null, "RETRY_SCHEDULED")]
    [InlineData("refused", JobCompletionKind.Blocked, "TRENDYOL_VALIDATION", null, "BLOCKED")]
    public async Task Create(string outcome, JobCompletionKind kind, string code, bool? effectCompleted, string profileStatus)
    {
        var seed = await SeedCardAsync($"ef-create-{outcome}", "TRENDYOL", "PENDING", "PENDING");
        var jobId = Guid.CreateVersion7();
        var payload = JsonSerializer.Serialize(new ProductPublicationJobPayload(jobId, seed.ProductId, seed.ProfileId, "SUBMIT", "H-EF", """{"items":[]}""", null, null));
        await AddJobAsync(seed, jobId, MarketplaceJobTypes.ProductCreate, payload);
        var port = new Port(PostgreSqlTenantIsolationTests.EffectAnswer(outcome));

        var result = await RunAsync(seed, port, MarketplaceJobTypes.ProductCreate, payload, jobId);

        Assert.Equal(kind, result.Kind);
        Assert.Equal(code, result.ErrorCode);
        Assert.Equal(1, port.Creates);
        await AssertEffectAsync(seed, MarketplaceJobTypes.ProductCreate, $"ef:{jobId:N}", effectCompleted);
        await AssertProfileAsync(seed, profileStatus);
        await AssertSecondRunAsync(outcome, () => RunAsync(seed, port, MarketplaceJobTypes.ProductCreate, payload, jobId), () => port.Creates);
    }

    [PostgreSqlTheory]
    [InlineData("success", JobCompletionKind.Retry, "PRODUCT_UPDATE_BATCH_PENDING", true, "UPDATE_VARIANTS_SUBMITTED")]
    [InlineData("uncertain", JobCompletionKind.ManualReview, "EXTERNAL_EFFECT_AMBIGUOUS", false, "MANUAL_REVIEW")]
    // J2 (15 Nov 2026): a quota answer leaves the card as it was while the job sends the update again.
    [InlineData("quota", JobCompletionKind.Retry, "TRENDYOL_RATE_LIMITED", null, "LIVE")]
    [InlineData("refused", JobCompletionKind.Blocked, "TRENDYOL_VALIDATION", null, "UPDATE_BLOCKED")]
    public async Task Update(string outcome, JobCompletionKind kind, string code, bool? effectCompleted, string profileStatus)
    {
        var seed = await SeedCardAsync($"ef-update-{outcome}", "TRENDYOL", "LIVE", "LIVE");
        var jobId = Guid.CreateVersion7();
        var variants = $$"""{"items":[{"barcode":"ef-update-{{outcome}}-0","dimensionalWeight":2}]}""";
        var payload = JsonSerializer.Serialize(new ProductUpdateJobPayload(jobId, seed.ProductId, seed.ProfileId, "SUBMIT_VARIANTS", "APPROVED", "H-EF", "{}", """{"items":[]}""", variants, """{"items":[]}""", null, null));
        await AddJobAsync(seed, jobId, MarketplaceJobTypes.ProductUpdate, payload);
        var port = new Port(PostgreSqlTenantIsolationTests.EffectAnswer(outcome));

        var result = await RunAsync(seed, port, MarketplaceJobTypes.ProductUpdate, payload, jobId);

        Assert.Equal(kind, result.Kind);
        Assert.Equal(code, result.ErrorCode);
        Assert.Equal(1, port.Updates);
        await AssertEffectAsync(seed, $"{MarketplaceJobTypes.ProductUpdate}:SUBMIT_VARIANTS", $"ef:{jobId:N}:SUBMIT_VARIANTS", effectCompleted);
        await AssertProfileAsync(seed, profileStatus);
        await AssertSecondRunAsync(outcome, () => RunAsync(seed, port, MarketplaceJobTypes.ProductUpdate, payload, jobId), () => port.Updates);
    }

    // The workspace was closed and opened again between two parts of an update (TenantReopening): the part not sent yet does not go out by
    // itself, and Tekrar Gönder sends it.
    [PostgreSqlFact]
    public async Task Update_NextPartAfterAClosing_WaitsForTheOwner()
    {
        var seed = await SeedCardAsync("ef-update-closing", "TRENDYOL", "LIVE", "LIVE");
        var jobId = Guid.CreateVersion7();
        const string variants = """{"items":[{"barcode":"ef-update-closing-0","dimensionalWeight":2}]}""";
        var payload = JsonSerializer.Serialize(new ProductUpdateJobPayload(jobId, seed.ProductId, seed.ProfileId, "SUBMIT_VARIANTS", "APPROVED", "H-EF", "{}", """{"items":[]}""", variants, """{"items":[]}""", null, null, StopAfterAnswer: true));
        await AddJobAsync(seed, jobId, MarketplaceJobTypes.ProductUpdate, payload);
        var port = new Port(PostgreSqlTenantIsolationTests.EffectAnswer("success"));

        var result = await RunAsync(seed, port, MarketplaceJobTypes.ProductUpdate, payload, jobId);

        Assert.Equal((JobCompletionKind.Blocked, "CONNECTION_INACTIVE", 0), (result.Kind, result.ErrorCode, port.Updates));
        string stored;
        await using (var db = fixture.CreateContext()) stored = (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == jobId)).PayloadJson;
        Assert.DoesNotContain("StopAfterAnswer", stored, StringComparison.Ordinal);
        Assert.Equal("PRODUCT_UPDATE_BATCH_PENDING", (await RunAsync(seed, port, MarketplaceJobTypes.ProductUpdate, stored, jobId)).ErrorCode);
        Assert.Equal(1, port.Updates);
    }

    [PostgreSqlTheory]
    [InlineData("success", JobCompletionKind.Retry, "PRODUCT_ARCHIVE_BATCH_PENDING", true, "ARCHIVE_BATCH_SUBMITTED")]
    [InlineData("uncertain", JobCompletionKind.ManualReview, "EXTERNAL_EFFECT_AMBIGUOUS", false, "MANUAL_REVIEW")]
    [InlineData("quota", JobCompletionKind.Retry, "TRENDYOL_RATE_LIMITED", null, "LIVE")]
    [InlineData("refused", JobCompletionKind.Blocked, "TRENDYOL_VALIDATION", null, "ARCHIVE_BLOCKED")]
    public async Task Archive(string outcome, JobCompletionKind kind, string code, bool? effectCompleted, string profileStatus)
    {
        var seed = await SeedCardAsync($"ef-archive-{outcome}", "TRENDYOL", "LIVE", "LIVE");
        var jobId = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;
        var payload = JsonSerializer.Serialize(new ProductArchiveJobPayload(jobId, seed.ProductId, seed.ProfileId, true, "SUBMIT", "H-EF", $$"""{"items":[{"barcode":"ef-archive-{{outcome}}-0","archived":true}]}""", null, now.AddMinutes(-1), now.AddHours(4)));
        await AddJobAsync(seed, jobId, MarketplaceJobTypes.ProductArchive, payload);
        var port = new Port(PostgreSqlTenantIsolationTests.EffectAnswer(outcome));

        var result = await RunAsync(seed, port, MarketplaceJobTypes.ProductArchive, payload, jobId);

        Assert.Equal(kind, result.Kind);
        Assert.Equal(code, result.ErrorCode);
        Assert.Equal(1, port.Archives);
        await AssertEffectAsync(seed, MarketplaceJobTypes.ProductArchive, $"ef:{jobId:N}", effectCompleted);
        await AssertProfileAsync(seed, profileStatus);
        await AssertSecondRunAsync(outcome, () => RunAsync(seed, port, MarketplaceJobTypes.ProductArchive, payload, jobId), () => port.Archives);
    }

    [PostgreSqlTheory]
    // Since 16 Dec 2026 (SaleStatusJobService) an answered call, unclear or not, goes on to read the marketplace's list back; an
    // unclear one ends in review after it and is never sent again. A payload without units is one queued before.
    [InlineData("success", JobCompletionKind.Retry, JobExecutionResult.ContinueCode, true)]
    [InlineData("uncertain", JobCompletionKind.Retry, JobExecutionResult.ContinueCode, false)]
    [InlineData("quota", JobCompletionKind.Retry, "TRENDYOL_RATE_LIMITED", null)]
    [InlineData("refused", JobCompletionKind.Blocked, "PAZARAMA_SALE_STATUS_REJECTED", null)]
    public async Task PazaramaSaleStatus(string outcome, JobCompletionKind kind, string? code, bool? effectCompleted)
    {
        var seed = await SeedCardAsync($"ef-pzr-{outcome}", "PAZARAMA", "LIVE", "LIVE");
        var jobId = Guid.CreateVersion7();
        var payload = JsonSerializer.Serialize(new SaleStatusJobPayload(jobId, [$"ef-pzr-{outcome}-0"], true, DateTimeOffset.UtcNow));
        await AddJobAsync(seed, jobId, MarketplaceJobTypes.ProductArchive, payload);
        var port = new Port(PostgreSqlTenantIsolationTests.EffectAnswer(outcome)) { SaleLines = outcome == "success" ? [new($"ef-pzr-{outcome}-0", true, null, null, false)] : null };

        var result = await RunAsync(seed, port, MarketplaceJobTypes.ProductArchive, payload, jobId);

        Assert.Equal(kind, result.Kind);
        Assert.Equal(code, result.ErrorCode);
        Assert.Equal(1, port.Archives);
        await AssertEffectAsync(seed, MarketplaceJobTypes.ProductArchive, $"ef:{jobId:N}", effectCompleted);
        if (outcome == "refused") return;
        var again = await RunAsync(seed, port, MarketplaceJobTypes.ProductArchive, payload, jobId);
        Assert.Equal(outcome == "quota" ? 2 : 1, port.Archives);
        if (outcome == "uncertain") Assert.Equal("PAZARAMA_SALE_STATUS_RESULT_UNKNOWN", again.ErrorCode);
        if (outcome == "success") Assert.Equal((JobCompletionKind.Succeeded, "PAZARAMA_SALE_STATUS_UNCONFIRMED"), (again.Kind, again.ErrorCode));
    }

    // B-4: the second barcode of a sale-status change met a 5xx (or Pazarama's answer named no result for it). Its result is
    // unknown: no "reddetti" issue, the job goes to review, and nothing is sent again (not on a second run either).
    [PostgreSqlTheory]
    [InlineData("5xx")]
    [InlineData("no-result")]
    public async Task PazaramaSaleStatus_ALaterBarcodeWithAnUnknownResult_GoesToReviewNotRefusal(string answer)
    {
        var seed = await SeedCardAsync($"ef-pzr-unk-{answer}", "PAZARAMA", "LIVE", "LIVE");
        var jobId = Guid.CreateVersion7();
        var (first, second) = ($"ef-pzr-unk-{answer}-0", $"ef-pzr-unk-{answer}-1");
        var payload = JsonSerializer.Serialize(new SaleStatusJobPayload(jobId, [first, second], true, DateTimeOffset.UtcNow));
        await AddJobAsync(seed, jobId, MarketplaceJobTypes.ProductArchive, payload);
        var unknown = answer == "5xx"
            ? MarketplaceHub.Infrastructure.Adapters.Pazarama.PazaramaProductWriteMapper.SaleFailure(second, new(AdapterErrorClass.Remote5xx, "PAZARAMA_REMOTE_5XX", "Pazarama geçici hata verdi.", 502, null, null))
            : MarketplaceHub.Infrastructure.Adapters.Pazarama.PazaramaProductWriteMapper.SaleResult(JsonDocument.Parse("""{"data":{"result":[]}}""").RootElement, second);
        var port = new Port(null) { SaleLines = [new(first, true, null, null, false), unknown] };

        Assert.True((await RunAsync(seed, port, MarketplaceJobTypes.ProductArchive, payload, jobId)).Continues);
        var result = await RunAsync(seed, port, MarketplaceJobTypes.ProductArchive, payload, jobId);

        Assert.Equal(JobCompletionKind.ManualReview, result.Kind);
        Assert.Equal("PAZARAMA_SALE_STATUS_RESULT_UNKNOWN", result.ErrorCode);
        await using (var db = fixture.CreateContext())
        {
            var issue = Assert.Single(await db.OperationalIssues.AsNoTracking().Where(x => x.TenantId == seed.TenantId && x.DedupeKey.StartsWith("pazarama-sale-status:")).ToListAsync());
            Assert.Contains(second, issue.Summary);
            Assert.DoesNotContain("reddetti", issue.Summary);
            Assert.Contains("belirsiz", issue.Summary);
        }
        var again = await RunAsync(seed, port, MarketplaceJobTypes.ProductArchive, payload, jobId);
        Assert.Equal(JobCompletionKind.ManualReview, again.Kind);
        Assert.Equal(1, port.Archives);
    }

    // B-10.5: Pazarama confirmed the barcode in another letter case than the panel's link holds ("ABC" for "abc"). The
    // success is matched to the link case-insensitively (K28), so the variant's offer follows the sale status.
    [PostgreSqlFact]
    public async Task PazaramaSaleStatus_ASuccessInAnotherLetterCase_ClosesTheOffer()
    {
        var seed = await SeedCardAsync("ef-pzr-case", "PAZARAMA", "LIVE", "LIVE");
        var jobId = Guid.CreateVersion7();
        Guid offerId;
        await using (var db = fixture.CreateContext())
        {
            var variantId = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == seed.TenantId).Select(x => x.Id).SingleAsync();
            db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, VariantId = variantId, ExternalId = "pzr-Case-0", Version = 1 });
            var offer = new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, VariantId = variantId, ListPrice = 100m, SalePrice = 90m, Currency = "TRY", VatRate = 20m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", SafetyStock = 0, Status = "ACTIVE", PriceVersion = 1, Version = 1 };
            db.ChannelOffers.Add(offer);
            offerId = offer.Id;
            await db.SaveChangesAsync();
        }
        var payload = JsonSerializer.Serialize(new SaleStatusJobPayload(jobId, ["PZR-CASE-0"], true, DateTimeOffset.UtcNow));
        await AddJobAsync(seed, jobId, MarketplaceJobTypes.ProductArchive, payload);
        var port = new Port(null) { SaleLines = [new("PZR-CASE-0", true, null, null, false)] };

        var result = await RunAsync(seed, port, MarketplaceJobTypes.ProductArchive, payload, jobId);

        Assert.True(result.Continues, result.ErrorSummary);
        await using var check = fixture.CreateContext();
        Assert.Equal("INACTIVE", (await check.ChannelOffers.AsNoTracking().SingleAsync(x => x.Id == offerId)).Status);
    }

    // After an unclear answer the record blocks a resend; after a quota answer the request goes again.
    private static async Task AssertSecondRunAsync(string outcome, Func<Task<JobExecutionResult>> run, Func<int> calls)
    {
        if (outcome is not ("uncertain" or "quota")) return;
        var again = await run();
        if (outcome == "uncertain")
        {
            Assert.Equal(JobCompletionKind.ManualReview, again.Kind);
            Assert.Equal("EXTERNAL_EFFECT_AMBIGUOUS", again.ErrorCode);
            Assert.Equal(1, calls());
        }
        else Assert.Equal(2, calls());
    }

    private async Task AssertEffectAsync(Seed seed, string effectType, string key, bool? completed)
    {
        await using var db = fixture.CreateContext();
        var effects = await db.ExternalEffectRecords.AsNoTracking().Where(x => x.TenantId == seed.TenantId).ToListAsync();
        if (completed is null) { Assert.Empty(effects); return; }
        var effect = Assert.Single(effects);
        Assert.Equal(effectType, effect.EffectType);
        Assert.Equal(key, effect.IdempotencyKey);
        Assert.Null(effect.ConnectionId);
        Assert.Null(effect.TargetId);
        Assert.Null(effect.Action);
        Assert.Null(effect.Outcome);
        Assert.Equal(completed.Value, effect.CompletedAt is not null);
    }

    private async Task AssertProfileAsync(Seed seed, string status)
    {
        await using var db = fixture.CreateContext();
        Assert.Equal(status, (await db.ChannelListingProfiles.AsNoTracking().SingleAsync(x => x.Id == seed.ProfileId)).ActualStatus);
    }

    private async Task<JobExecutionResult> RunAsync(Seed seed, Port port, string jobType, string fallbackPayload, Guid jobId)
    {
        await using var db = fixture.CreateContext();
        var payload = await db.IntegrationJobs.AsNoTracking().Where(x => x.Id == jobId).Select(x => x.PayloadJson).SingleAsync();
        var processor = new MarketplaceJobProcessor(db, null!, null!, port, null!, null!, null!, null!, null!, null!, null!,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build(), fixture.TimeProvider);
        return await processor.ProcessAsync(seed.TenantId, seed.ConnectionId, jobType, string.IsNullOrWhiteSpace(payload) ? fallbackPayload : payload, "ef", CancellationToken.None, jobId);
    }

    private async Task AddJobAsync(Seed seed, Guid jobId, string jobType, string payload)
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = fixture.CreateContext();
        db.IntegrationJobs.Add(new IntegrationJob { Id = jobId, TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, JobType = jobType, PayloadJson = payload, PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"ef:{jobId:N}", EffectIdempotencyKey = $"ef:{jobId:N}", Status = JobStatus.Pending, AvailableAt = now, CorrelationId = "ef", CreatedAt = now, Version = 1 }.Stamped());
        await db.SaveChangesAsync();
    }

    private sealed record Seed(Guid TenantId, Guid ConnectionId, Guid ProfileId, Guid ProductId);

    // A card of one size with external writes on.
    private async Task<Seed> SeedCardAsync(string code, string platformCode, string profileStatus, string listingStatus)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}", DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platformCode, Environment = "PRODUCTION", DisplayName = code, ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V2", SettingsJson = "{\"ExternalWritesEnabled\":true}", Version = 1 };
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Kazak", Description = "Triko", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        var profile = new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ProductId = product.Id, Enabled = true, DesiredStatus = "LIVE", ActualStatus = profileStatus };
        var barcode = $"{code}-0";
        var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = barcode, SkuNormalized = barcode, Barcode = barcode, BarcodeNormalized = barcode, ModelCode = code, OptionSignature = barcode, CreatedAt = now, UpdatedAt = now };
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.Products.Add(product);
        db.ChannelListingProfiles.Add(profile);
        db.ProductVariants.Add(variant);
        db.ChannelListingVariants.Add(new ChannelListingVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProfileId = profile.Id, VariantId = variant.Id, ExternalSku = barcode, ExternalBarcode = barcode, DesiredStatus = "LIVE", ActualStatus = listingStatus });
        db.MarketplaceListingStates.Add(new MarketplaceListingState { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = variant.Id, DesiredStatus = "LIVE", ActualStatus = listingStatus, PayloadHash = "H-EF" });
        await db.SaveChangesAsync();
        return new(tenant.Id, connection.Id, profile.Id, product.Id);
    }

    private sealed class Port(AdapterError? answer) : IProductPort
    {
        public int Creates { get; private set; }
        public int Updates { get; private set; }
        public int Archives { get; private set; }

        private AdapterResult<RemoteOperationRef> Answer(string kind) => answer is not null
            ? AdapterResult<RemoteOperationRef>.Failure(answer)
            : AdapterResult<RemoteOperationRef>.Success(new RemoteOperationRef($"batch-{kind}", kind, DateTimeOffset.UtcNow));

        public Task<AdapterResult<RemoteOperationRef>> CreateAsync(AdapterContext context, ProductPublication publication, CancellationToken cancellationToken) { Creates++; return Task.FromResult(Answer("CREATE")); }
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedVariantsAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) { Updates++; return Task.FromResult(Answer("PRODUCT_UPDATE_VARIANTS_V2")); }
        // Pazarama answers each barcode at once: the lines travel in a completed operation id (as PazaramaHttpClient does).
        public IReadOnlyList<RemoteOperationLine>? SaleLines { get; init; }

        public Task<AdapterResult<RemoteOperationRef>> ArchiveAsync(AdapterContext context, string payloadJson, CancellationToken cancellationToken) { Archives++; return Task.FromResult(SaleLines is { } lines ? AdapterResult<RemoteOperationRef>.Success(new RemoteOperationRef(MarketplaceHub.Infrastructure.Adapters.Pazarama.PazaramaOperationId.Completed(lines), "SALE_STATUS", DateTimeOffset.UtcNow)) : Answer("ARCHIVE")); }

        public Task<AdapterResult<RemoteOperationStatus>> GetOperationAsync(AdapterContext context, string externalOperationId, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<RemoteOperationStatus>.Success(new RemoteOperationStatus(externalOperationId, "COMPLETED", SaleLines ?? [])));
        // Pazarama's list names the barcode without a sale state (marketplace-docs/pazarama.md).
        public Task<AdapterResult<AdapterPageResult<RemoteCatalogProduct>>> ListCatalogAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Success(new([new RemoteCatalogProduct($"code:{filter.Barcode}", filter.Barcode!, "Kazak", "", null, null, null, null, [],
                [new RemoteCatalogVariant(filter.Barcode!, filter.Barcode!, filter.Barcode, null, new Dictionary<string, string>(), false, null, null, null, null, "TRY", "{}")], "{}")], null, false, 1, [])));
        public Task<AdapterResult<AdapterPageResult<RemoteProduct>>> ListAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateUnapprovedAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedContentAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedDeliveryAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemotePublicationStatus>> GetPublicationStatusAsync(AdapterContext context, string barcode, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
