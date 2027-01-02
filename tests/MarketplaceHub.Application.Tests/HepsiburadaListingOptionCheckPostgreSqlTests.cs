using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The nightly verification of a Hepsiburada store reads the colour and size Hepsiburada names for each listing and counts how the ties
// fit them (HepsiburadaListingOptionCheck). It changes no tie.
[Collection("postgres-integration")]
public sealed class HepsiburadaListingOptionCheckPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private sealed record Row(string Code, Dictionary<string, string> Options, string? Group = null);

    private static Row Listing(int index, string? colour, string? size)
    {
        var options = new Dictionary<string, string> { ["Cinsiyet"] = "Kadın" };
        if (colour is not null) options["Renk"] = colour;
        if (size is not null) options["Beden"] = size;
        return new($"HB{index}", options);
    }

    // Variants: 0 Siyah S, 1 Siyah M, 2 Bej S, 3 Bej M; HBn is tied to variant n.
    [PostgreSqlFact]
    public async Task CountsTheTiesThatHepsiburadasOwnColourAndSizeContradict_AndChangesNone()
    {
        var seed = await SeedAsync();
        var before = await LinksAsync(seed);

        // HB0 fits; HB1 is Bej M by Hepsiburada, another variant of the model; HB2 is a colour the panel does not know; HB3 names neither.
        var result = await VerifyAsync(seed, [Listing(0, "SİYAH", "s"), Listing(1, "Bej", "M"), Listing(2, "Krem", "S"), Listing(3, null, null), Listing(9, "Bej", "L")]);

        Assert.Equal((5, 4, 4, 4), (result.Listed, result.Named, result.Both, result.Linked));
        Assert.Equal((1, 0, 1, 1, 1), (result.Same, result.Partly, result.Another, result.Differs, result.Silent));
        Assert.Equal([seed.Variants[1]], result.Variants);
        Assert.Equal(["Beden", "Renk", "Cinsiyet"], result.Options);
        Assert.Equal(["Siyah > Bej: 1"], result.AnotherPairs);
        Assert.Equal(["Bej > Krem: 1"], result.DiffersPairs);
        // Bej M is the tie of a listing that says nothing of itself: HB1 could not take it.
        Assert.Equal((0, 0), (result.Alone, result.TwoNames));
        Assert.Equal((true, 3, 5, 5, (string?)null), (result.Whole, result.Pages, result.Received, result.Total, result.Error));
        Assert.Equal(before, await LinksAsync(seed));
    }

    // The codes of two listings swapped: each names the other's variant, which no one else names or holds. A colour the marketplace writes wrong
    // names a variant whose own listing is there too, so it does not stand alone.
    [PostgreSqlFact]
    public async Task ASwappedPairStandsAlone_AWrongColourOfAListedVariantDoesNot()
    {
        var swapped = await VerifyAsync(await SeedAsync(), [Listing(0, "Siyah", "M"), Listing(1, "Siyah", "S"), Listing(2, "Bej", "S"), Listing(3, "Bej", "M")]);
        var wrongColour = await VerifyAsync(await SeedAsync(), [Listing(0, "Bej", "S"), Listing(1, "Siyah", "M"), Listing(2, "Bej", "S"), Listing(3, "Bej", "M")]);

        Assert.Equal((2, 2, 2), (swapped.Same, swapped.Another, swapped.Alone));
        Assert.Equal(["M > S: 1", "S > M: 1"], swapped.AnotherPairs);
        Assert.Equal((3, 1, 0), (wrongColour.Same, wrongColour.Another, wrongColour.Alone));
    }

    // A listing that is tied to nothing counts for the model of its group: the variant it names is not free.
    [PostgreSqlTheory]
    [InlineData("G1", 0)]
    [InlineData("G2", 1)]
    public async Task AnUntiedListingOfTheGroupNamesItsVariantToo(string group, int alone)
    {
        var seed = await SeedAsync();
        await using (var db = fixture.CreateContext())
            await db.MarketplaceVariantLinks.Where(x => x.ConnectionId == seed.ConnectionId && x.ExternalId == "HB2").ExecuteDeleteAsync();

        var result = await VerifyAsync(seed, [Listing(0, "Bej", "S") with { Group = "G1" }, Listing(1, "Siyah", "M") with { Group = "G1" }, Listing(2, "Bej", "S") with { Group = group }]);

        Assert.Equal((1, 1, alone), (result.Same, result.Another, result.Alone));
    }

    // A value that is no valid text leaves the verification as it was.
    [PostgreSqlFact]
    public async Task AValueThatIsNoText_LeavesTheVerificationDone()
    {
        var seed = await SeedAsync();

        await ProcessAsync(seed, new CatalogPort([Listing(0, "Mavi\uFFFE", "S")]));

        await using var db = fixture.CreateContext();
        Assert.Equal(1, ListingVerificationState.Parse((await db.SyncCursors.SingleAsync(x => x.ConnectionId == seed.ConnectionId && x.ResourceType == ListingVerificationPolicy.StateCursorResource)).OpaqueCursor).CompletedRuns);
    }

    // The colour named by the variant attribute's own id is the listing's; the general "Renk" beside it is not.
    [PostgreSqlFact]
    public async Task TheVariantAttributeOutranksTheGeneralName()
    {
        var result = await VerifyAsync(await SeedAsync(), [new("HB0", new() { ["Renk"] = "Bej", ["Beden"] = "S", ["renk_variant_property"] = "Siyah", ["beden_variant_property"] = "s" })]);

        Assert.Equal((1, 1, 1), (result.Linked, result.Same, result.TwoNames));
    }

    // The record fits its column however long the names are; the counts stay.
    [Fact]
    public void ALongRecordKeepsItsCountsAndTheCommonestPairs()
    {
        string[] pairs = [.. Enumerable.Range(0, 60).Select(index => $"{new string('Ş', 40)} > {new string('ı', 40)}, {new string('Ş', 40)} > {index:D40}: 1")];
        var text = HepsiburadaListingOptionCheck.Fit(new(fixture.Now, 1, 1, 1, true, 1, 1, 1, 1, 1, 1, 77, 88, 1, 1, 1, pairs, pairs, pairs, [.. Enumerable.Range(0, 30).Select(_ => Guid.CreateVersion7())], null));

        Assert.InRange(text.Length, 1_000, 4_000);
        Assert.Contains("\"another\":77,\"differs\":88", text, StringComparison.Ordinal);
        Assert.Contains(pairs[0], text, StringComparison.Ordinal);
        Assert.Contains("\"variants\":[\"", text, StringComparison.Ordinal);
    }

    // Attributes named by their own ids count; a listing that names one of the two axes proves only that one; a link the owner cut and an
    // archived variant are not counted; a list shorter than Hepsiburada's own count is not whole.
    [PostgreSqlFact]
    public async Task CountsOnlyWhatTheListProves()
    {
        var seed = await SeedAsync();
        await using (var db = fixture.CreateContext())
        {
            await db.MarketplaceVariantLinks.Where(x => x.ConnectionId == seed.ConnectionId && x.ExternalId == "HB2").ExecuteUpdateAsync(set => set.SetProperty(x => x.HealthStatus, MarketplaceVariantLinkHealth.Unlinked));
            await db.ProductVariants.Where(x => x.Id == seed.Variants[3]).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, ProductStatus.Archived));
        }

        var result = await VerifyAsync(seed, [new("HB0", new() { ["renk_variant_property"] = "Siyah", ["beden_variant_property"] = "S" }), Listing(1, "Siyah", null), Listing(2, "Siyah", "S"), Listing(3, "Siyah", "S")], total: 9);

        Assert.Equal((4, 2, 1, 1), (result.Listed, result.Linked, result.Same, result.Partly));
        Assert.Equal((0, 0, 0), (result.Another, result.Differs, result.Silent));
        Assert.Equal((false, 4, 9), (result.Whole, result.Received, result.Total));
    }

    // A check that breaks writes nothing, and the verification after it runs to its end.
    [PostgreSqlFact]
    public async Task ABrokenCheck_LeavesTheVerificationDone()
    {
        var seed = await SeedAsync();

        await ProcessAsync(seed, new CatalogPort(null, breaks: true));

        await using var db = fixture.CreateContext();
        Assert.False(await db.SyncCursors.AnyAsync(x => x.ConnectionId == seed.ConnectionId && x.ResourceType == HepsiburadaListingOptionCheck.Resource));
        Assert.Equal(1, ListingVerificationState.Parse((await db.SyncCursors.SingleAsync(x => x.ConnectionId == seed.ConnectionId && x.ResourceType == ListingVerificationPolicy.StateCursorResource)).OpaqueCursor).CompletedRuns);
    }

    // A job cut inside the check (a release stops the worker) has lost nothing: the run has not begun, and none is counted as done.
    [PostgreSqlFact]
    public async Task ACutInsideTheCheck_LosesNoRun()
    {
        var seed = await SeedAsync();
        using var stop = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ProcessAsync(seed, new CatalogPort([Listing(0, "Siyah", "S")], stop: stop), stop.Token));
        var result = await VerifyAsync(seed, [Listing(0, "Siyah", "S")]);

        await using var db = fixture.CreateContext();
        Assert.Equal(1, result.Same);
        Assert.Equal(1, ListingVerificationState.Parse((await db.SyncCursors.SingleAsync(x => x.ConnectionId == seed.ConnectionId && x.ResourceType == ListingVerificationPolicy.StateCursorResource)).OpaqueCursor).CompletedRuns);
    }

    // A second run within hours (a manual start, a first page tried again) keeps the record it has.
    [PostgreSqlFact]
    public async Task ASecondRunWithinHours_DoesNotAskAgain()
    {
        var seed = await SeedAsync();
        var first = await VerifyAsync(seed, [Listing(0, "Siyah", "S")]);

        var second = await VerifyAsync(seed, [Listing(0, "Bej", "S")]);

        Assert.Equal((first.At, 1), (second.At, second.Same));
    }

    // The list Hepsiburada refuses leaves the verification as it was and the reason in the record.
    [PostgreSqlFact]
    public async Task ARefusedList_LeavesTheVerificationDone()
    {
        var seed = await SeedAsync();

        var result = await VerifyAsync(seed, null);

        Assert.Equal((0, 0, false, "HEPSIBURADA_TEST"), (result.Listed, result.Linked, result.Whole, result.Error));
    }

    private sealed record Seed(Guid TenantId, Guid ConnectionId, Guid[] Variants);

    private async Task<Seed> SeedAsync()
    {
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"optcheck-{Guid.NewGuid():N}", DisplayName = "optcheck", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = PlatformCodes.Hepsiburada,
            Environment = "PRODUCTION",
            DisplayName = "HB",
            ExternalStoreId = $"store-{Guid.NewGuid():N}",
            Status = "ACTIVE",
            SettingsJson = "{}",
            ApiVersion = "v1",
            Version = 1
        };
        await using var db = fixture.CreateContext();
        db.AddRange(tenant, connection);
        var variants = new Guid[4];
        for (var card = 0; card < 2; card++)
        {
            var colour = card == 0 ? "Siyah" : "Bej";
            var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = $"Bluz {colour}", Description = "d", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now, Version = 1 };
            db.Add(product);
            for (var size = 0; size < 2; size++)
            {
                var index = card * 2 + size;
                variants[index] = Guid.CreateVersion7();
                db.Add(new ProductVariant
                {
                    Id = variants[index],
                    TenantId = tenant.Id,
                    ProductId = product.Id,
                    Sku = $"SB-{index}",
                    SkuNormalized = $"SB-{index}",
                    Barcode = $"BC-{index}",
                    BarcodeNormalized = $"BC-{index}",
                    ModelCode = "SB",
                    OptionSignature = $"Renk: {colour} | Beden: {(size == 0 ? "S" : "M")}",
                    Status = ProductStatus.Active,
                    CreatedAt = now,
                    UpdatedAt = now,
                    Version = 1
                });
            }
        }
        for (var index = 0; index < 4; index++)
            db.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = variants[index], ExternalId = $"HB{index}", Version = 1 });
        await db.SaveChangesAsync();
        return new(tenant.Id, connection.Id, variants);
    }

    private async Task<Dictionary<string, Guid>> LinksAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        return await db.MarketplaceVariantLinks.AsNoTracking().Where(x => x.TenantId == seed.TenantId).ToDictionaryAsync(x => x.ExternalId, x => x.VariantId);
    }

    private async Task ProcessAsync(Seed seed, CatalogPort port, CancellationToken cancellationToken = default)
    {
        await using var db = fixture.CreateContext();
        var processor = new MarketplaceJobProcessor(db, null!, new NoReferencePort(), port, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);
        var done = await processor.ProcessAsync(seed.TenantId, seed.ConnectionId, MarketplaceJobTypes.ListingVerify, "{}", $"optcheck-{Guid.NewGuid():N}", cancellationToken);
        Assert.True(done.Succeeded, done.ErrorSummary);
    }

    private async Task<HepsiburadaListingOptionCheck.Result> VerifyAsync(Seed seed, Row[]? structure, int? total = null)
    {
        await ProcessAsync(seed, new CatalogPort(structure, total));
        await using var read = fixture.CreateContext();
        var stored = await read.SyncCursors.AsNoTracking().SingleAsync(x => x.ConnectionId == seed.ConnectionId && x.ResourceType == HepsiburadaListingOptionCheck.Resource);
        return System.Text.Json.JsonSerializer.Deserialize<HepsiburadaListingOptionCheck.Result>(stored.OpaqueCursor!, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
    }

    private sealed class NoReferencePort : IReferenceDataPort
    {
        public Task<AdapterResult<AdapterPageResult<RemoteReferenceItem>>> ReadAsync(AdapterContext context, ReferenceResource resource, AdapterPageRequest page, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<AdapterPageResult<RemoteReferenceItem>>.Success(new([], null, false, 0)));
    }

    // The listing read names codes only; the merchant's product list (CatalogStructure) two at a time, or refuses.
    private sealed class CatalogPort(Row[]? structure, int? total = null, bool breaks = false, CancellationTokenSource? stop = null) : IProductPort
    {
        public Task<AdapterResult<AdapterPageResult<RemoteCatalogProduct>>> ListCatalogAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken)
        {
            if (!filter.CatalogStructure)
                return Answer([.. Enumerable.Range(0, 4).Select(index => OwnCreatedListingLinksTests.Product(false, OwnCreatedListingLinksTests.Variant($"SB-{index}", $"HB{index}")))], null);
            if (breaks) throw new TimeoutException();
            stop?.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            if (structure is null)
                return Task.FromResult(AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Failure(new(AdapterErrorClass.RateLimit, "HEPSIBURADA_TEST", "Sınır", null, null, null)));
            var start = int.Parse(page.Cursor ?? "0", System.Globalization.CultureInfo.InvariantCulture);
            return Answer([.. structure.Skip(start).Take(2).Select(row => OwnCreatedListingLinksTests.Product(false, OwnCreatedListingLinksTests.Variant(row.Code, row.Code) with { Options = row.Options, ModelCode = row.Group }))],
                start + 2 < structure.Length ? (start + 2).ToString(System.Globalization.CultureInfo.InvariantCulture) : null, total ?? structure.Length);
        }

        private static Task<AdapterResult<AdapterPageResult<RemoteCatalogProduct>>> Answer(RemoteCatalogProduct[] items, string? next, int? count = null) =>
            Task.FromResult(AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Success(new(items, next, next is not null, count)));
        public Task<AdapterResult<AdapterPageResult<RemoteProduct>>> ListAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> CreateAsync(AdapterContext context, ProductPublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateUnapprovedAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedContentAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedVariantsAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedDeliveryAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationStatus>> GetOperationAsync(AdapterContext context, string externalOperationId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemotePublicationStatus>> GetPublicationStatusAsync(AdapterContext context, string barcode, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> ArchiveAsync(AdapterContext context, string payloadJson, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
