using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner, 21 Dec 2026 (OwnCreatedListingLinks): a Hepsiburada listing the panel created itself whose approval was never read is
// linked by the read that sees its exact stock code with one hbSku. The pure rules.
public sealed class OwnCreatedListingLinksTests
{
    internal static RemoteCatalogVariant Variant(string merchantSku, string hbSku) =>
        new(hbSku, merchantSku, merchantSku, null, new Dictionary<string, string>(), false, 100m, 120m, 20m, 3m, "TRY", "{}");

    internal static RemoteCatalogProduct Product(bool pending = false, params RemoteCatalogVariant[] variants) =>
        new(variants[0].ExternalVariantId, null, "t", "d", null, null, null, null, [], variants, "{}", IsPendingApproval: pending);

    [Theory]
    [InlineData("CREATE_ACCEPTED", null, true)]
    [InlineData("CREATE_REJECTED", "Can not update product in matched or in catalog progress status", true)]
    [InlineData("CREATE_REJECTED", "PRODUCT_MISSING_INFO", false)]
    [InlineData("CREATE_REJECTED", null, false)]
    [InlineData("IMPORT_ACCEPTED", null, false)]
    [InlineData("LIVE", null, false)]
    [InlineData("APPROVAL_PENDING", null, false)]
    [InlineData("QUEUED", null, false)]
    [InlineData("MANUAL_REVIEW", "PRODUCT_APPROVAL_DEADLINE_EXPIRED", true)]
    [InlineData("MANUAL_REVIEW", "HEPSIBURADA_PRODUCT_IDENTITY_CONFLICT", false)]
    public void Only_the_panels_own_create_the_marketplace_took_counts(string status, string? rejection, bool own) =>
        Assert.Equal(own, OwnCreatedListingLinks.IsOwnCreate(status, rejection));

    [Fact]
    public void A_stock_code_counts_only_with_exactly_one_hepsiburada_sku_on_an_approved_listing()
    {
        var page = new[]
        {
            Product(false, Variant("RYP003T-04", "HBCV0000SUM9KJ")),
            Product(false, Variant("TWO", "HBCV0000AAAAAA"), Variant("TWO", "HBCV0000BBBBBB")),
            Product(false, Variant("SAME-TWICE", "HBCV0000CCCCCC")),
            Product(false, Variant("SAME-TWICE", "HBCV0000CCCCCC")),
            Product(true, Variant("PENDING", "HBCV0000DDDDDD")),
            Product(false, Variant("NOT-HB", "NOT-HB")),
            Product(false, Variant("NO-ID", ""))
        };
        Assert.Equal(new Dictionary<string, string> { ["RYP003T-04"] = "HBCV0000SUM9KJ", ["SAME-TWICE"] = "HBCV0000CCCCCC" }, OwnCreatedListingLinks.UniqueListings(page));
        Assert.False(OwnCreatedListingLinks.Supports(PlatformCodes.Trendyol));
        Assert.True(OwnCreatedListingLinks.Supports(PlatformCodes.Hepsiburada));
        Assert.Equal([PlatformCodes.Hepsiburada], PlatformProfile.All.Where(profile => profile.LinksOwnCreatedListingsOnRead).Select(profile => profile.Code));
    }
}

[Collection("postgres-integration")]
public sealed class OwnCreatedListingLinksPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Created = new(2026, 12, 1, 12, 8, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Read = new(2026, 12, 22, 0, 45, 0, TimeSpan.Zero);
    private const string CatalogProcess = "Can not update product in matched or in catalog progress status";

    private sealed record Card(Guid ProductId, Guid ProfileId, Guid NewVariant, Guid? ApprovalJob);

    private sealed class Seed(Guid tenantId, PlatformConnection connection)
    {
        public Guid TenantId { get; } = tenantId;
        public PlatformConnection Connection { get; } = connection;
        public List<object> Rows { get; } = [];
        private int index;

        // One colour card on Hepsiburada: an earlier size imported and linked (IMPORT_ACCEPTED), the new size the panel created
        // (status, rejection), and optionally the approval check left in review.
        public Card AddCard(string newSku, string status, string? rejection = null, bool approvalInReview = true, string oldSkuSuffix = "")
        {
            var product = new Product { Id = Guid.CreateVersion7(), TenantId = TenantId, Title = $"card {newSku}", Description = "d", Status = ProductStatus.Active, CreatedAt = Created, UpdatedAt = Created };
            var profile = new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = TenantId, ConnectionId = Connection.Id, ProductId = product.Id, Enabled = true, DesiredStatus = "LIVE", ActualStatus = "IMPORT_ACCEPTED" };
            Rows.Add(product);
            Rows.Add(profile);
            var oldVariant = AddVariant(product, profile, $"OLD{newSku}{oldSkuSuffix}", "IMPORT_ACCEPTED", null);
            Rows.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = TenantId, ConnectionId = Connection.Id, VariantId = oldVariant, ExternalId = $"HBCV00OLD{index:00}", LastSeenAt = Created, Version = 1 });
            var newVariant = AddVariant(product, profile, newSku, status, rejection);
            Guid? job = null;
            if (approvalInReview)
            {
                job = Guid.CreateVersion7();
                var payload = JsonSerializer.Serialize(new ProductApprovalReconciliationJobPayload(job.Value, product.Id, profile.Id, "h", Created, Created.AddDays(7), "PRODUCT_UPDATE:x", [newVariant]));
                Rows.Add(new IntegrationJob { Id = job.Value, TenantId = TenantId, ConnectionId = Connection.Id, JobType = MarketplaceJobTypes.ProductApprovalReconcile, PayloadJson = payload, PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"approval:{job:N}", EffectIdempotencyKey = $"approval:{job:N}", Status = JobStatus.ManualReview, LastErrorCode = "PRODUCT_APPROVAL_BARCODES_INVALID", LastErrorSummary = "Onay uzlaştırması için kabul edilmiş ve benzersiz barkod listesi bulunamadı.", AvailableAt = Created, CorrelationId = "c", CreatedAt = Created.AddHours(4), CompletedAt = Created.AddHours(4), Version = 1 }.Stamped());
            }
            return new(product.Id, profile.Id, newVariant, job);
        }

        public Guid AddVariant(Product product, ChannelListingProfile profile, string sku, string status, string? rejection, string? listingSku = null)
        {
            index++;
            var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = TenantId, ProductId = product.Id, Sku = sku, SkuNormalized = sku, Barcode = sku, BarcodeNormalized = sku, ModelCode = "RYP003T", OptionSignature = $"Beden={index}", CreatedAt = Created, UpdatedAt = Created };
            Rows.Add(variant);
            Rows.Add(new ChannelListingVariant { Id = Guid.CreateVersion7(), TenantId = TenantId, ProfileId = profile.Id, VariantId = variant.Id, ExternalSku = listingSku ?? sku, ExternalBarcode = listingSku ?? sku, DesiredStatus = "LIVE", ActualStatus = status, RejectionCode = rejection });
            Rows.Add(new MarketplaceListingState { Id = Guid.CreateVersion7(), TenantId = TenantId, ConnectionId = Connection.Id, VariantId = variant.Id, DesiredStatus = "LIVE", ActualStatus = status, LastRejectionCode = rejection });
            return variant.Id;
        }
    }

    private async Task<Seed> SeedAsync(Action<Seed> build)
    {
        var tenantId = Guid.CreateVersion7();
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenantId, PublicId = Guid.CreateVersion7(), PlatformCode = PlatformCodes.Hepsiburada, Environment = "PRODUCTION", DisplayName = "Hepsiburada", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}", Version = 1 };
        var seed = new Seed(tenantId, connection);
        build(seed);
        await using var db = fixture.CreateContext();
        db.Tenants.Add(new Tenant { Id = tenantId, Code = $"own-{Guid.NewGuid():N}"[..30], DisplayName = "own", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = Created, UpdatedAt = Created, Version = 1 });
        db.PlatformConnections.Add(connection);
        foreach (var row in seed.Rows) db.Add(row);
        await db.SaveChangesAsync();
        return seed;
    }

    private async Task<IReadOnlyList<Guid>> ReadAsync(Seed seed, params RemoteCatalogProduct[] page)
    {
        await using var db = fixture.CreateContext();
        return await OwnCreatedListingLinks.LinkAsync(db, seed.TenantId, seed.Connection.Id, PlatformCodes.Hepsiburada, page, Read, CancellationToken.None);
    }

    private static RemoteCatalogProduct Listing(string merchantSku, string hbSku) => OwnCreatedListingLinksTests.Product(false, OwnCreatedListingLinksTests.Variant(merchantSku, hbSku));

    // Live 1 Dec 2026, replayed: the RYP003T 2XL sizes the panel created (five accepted, -12 held in Hepsiburada's catalog process),
    // five approval checks in review, and the merchant's listings showing the six stock codes with their hbSku. The read links the
    // six as an approval read would (ExternalId = hbSku), sets their listing rows LIVE and closes the five checks as settled; a
    // second read changes nothing.
    [PostgreSqlFact]
    public async Task TheRyp003tSizesTheReadSeesAreLinked_AndTheirApprovalChecksClose()
    {
        var cards = new Dictionary<string, Card>();
        var seed = await SeedAsync(s =>
        {
            foreach (var sku in new[] { "RYP003T-04", "RYP003T-08", "RYP003T-16", "RYP003T-20", "RYP003T-28" }) cards[sku] = s.AddCard(sku, "CREATE_ACCEPTED");
            cards["RYP003T-12"] = s.AddCard("RYP003T-12", "CREATE_REJECTED", CatalogProcess, approvalInReview: false);
        });
        var hbSkus = new Dictionary<string, string>
        {
            ["RYP003T-04"] = "HBCV0000SUM9KJ",
            ["RYP003T-08"] = "HBCV0000SSJWAI",
            ["RYP003T-12"] = "HBCV0000STUEDL",
            ["RYP003T-16"] = "HBCV0000SUL381",
            ["RYP003T-20"] = "HBCV0000SSWNM3",
            ["RYP003T-28"] = "HBCV0000SUKFAS"
        };
        try
        {
            var linked = await ReadAsync(seed, [.. hbSkus.Select(x => Listing(x.Key, x.Value)), Listing("SOMEONE-ELSE", "HBCV0000ZZZZZZ")]);
            Assert.Equal(6, linked.Count);
            await using (var db = fixture.CreateContext())
            {
                foreach (var (sku, card) in cards)
                {
                    var link = await db.MarketplaceVariantLinks.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.VariantId == card.NewVariant);
                    Assert.Equal((hbSkus[sku], (string?)null, Read), (link.ExternalId, link.HealthStatus, link.LastSeenAt!.Value));
                    var listing = await db.ChannelListingVariants.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.VariantId == card.NewVariant);
                    Assert.Equal(("LIVE", (string?)null), (listing.ActualStatus, listing.RejectionCode));
                    var state = await db.MarketplaceListingStates.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.VariantId == card.NewVariant);
                    Assert.Equal("LIVE", state.ActualStatus);
                }
                var jobs = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == seed.TenantId).ToListAsync();
                Assert.Equal(5, jobs.Count);
                Assert.All(jobs, job => Assert.Equal((JobStatus.Cancelled, OwnCreatedListingLinks.SettledCode), (job.Status, job.LastErrorCode)));
                Assert.Equal(12, await db.MarketplaceVariantLinks.CountAsync(x => x.TenantId == seed.TenantId));
            }
            Assert.Empty(await ReadAsync(seed, [.. hbSkus.Select(x => Listing(x.Key, x.Value))]));
        }
        finally { await CleanupAsync(seed.TenantId); }
    }

    // Nothing is linked when it is not the panel's own create, the stock code is not unique on either side, the hbSku already
    // belongs to another link, the variant already has a link or the listing waits for approval; an approval check whose card still
    // has an unlinked variant stays in review.
    [PostgreSqlFact]
    public async Task NothingIsLinkedWithoutTheOwnCreateOrWithMoreThanOneCandidate()
    {
        var cards = new Dictionary<string, Card>();
        Guid twinA = Guid.Empty, twinB = Guid.Empty;
        var seed = await SeedAsync(s =>
        {
            cards["IMPORTED"] = s.AddCard("IMPORTED", "IMPORT_ACCEPTED");
            cards["REFUSED"] = s.AddCard("REFUSED", "CREATE_REJECTED", "PRODUCT_MISSING_INFO");
            cards["TWO-HB"] = s.AddCard("TWO-HB", "CREATE_ACCEPTED");
            cards["TAKEN"] = s.AddCard("TAKEN", "CREATE_ACCEPTED", oldSkuSuffix: "x");
            cards["PENDING"] = s.AddCard("PENDING", "CREATE_ACCEPTED");
            cards["OK"] = s.AddCard("OK", "CREATE_ACCEPTED");
            // The same stock code on two cards of the connection.
            var twin = s.AddCard("TWIN", "CREATE_ACCEPTED", approvalInReview: false);
            twinA = twin.NewVariant;
            var product = new Product { Id = Guid.CreateVersion7(), TenantId = s.TenantId, Title = "twin", Description = "d", Status = ProductStatus.Active, CreatedAt = Created, UpdatedAt = Created };
            var profile = new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = s.TenantId, ConnectionId = s.Connection.Id, ProductId = product.Id, Enabled = true, DesiredStatus = "LIVE", ActualStatus = "IMPORT_ACCEPTED" };
            s.Rows.Add(product);
            s.Rows.Add(profile);
            twinB = s.AddVariant(product, profile, "TWIN-B", "CREATE_ACCEPTED", null, listingSku: "TWIN");
        });
        try
        {
            // "TAKEN": its hbSku is already the old size's link of another card (HBCV00OLD..).
            string takenId;
            await using (var db = fixture.CreateContext())
                takenId = await db.MarketplaceVariantLinks.AsNoTracking().Where(x => x.TenantId == seed.TenantId).OrderBy(x => x.ExternalId).Select(x => x.ExternalId).FirstAsync();
            var linked = await ReadAsync(seed,
                Listing("IMPORTED", "HBCV0000IMPORT"),
                Listing("REFUSED", "HBCV0000REFUSE"),
                OwnCreatedListingLinksTests.Product(false, OwnCreatedListingLinksTests.Variant("TWO-HB", "HBCV0000TWOAAA"), OwnCreatedListingLinksTests.Variant("TWO-HB", "HBCV0000TWOBBB")),
                Listing("TAKEN", takenId),
                OwnCreatedListingLinksTests.Product(true, OwnCreatedListingLinksTests.Variant("PENDING", "HBCV0000PENDIN")),
                Listing("TWIN", "HBCV0000TWINXX"),
                Listing("OK", "HBCV0000OKOKOK"));
            Assert.Equal([cards["OK"].NewVariant], linked);
            await using var check = fixture.CreateContext();
            foreach (var key in new[] { "IMPORTED", "REFUSED", "TWO-HB", "TAKEN", "PENDING" })
                Assert.False(await check.MarketplaceVariantLinks.AnyAsync(x => x.TenantId == seed.TenantId && x.VariantId == cards[key].NewVariant), key);
            Assert.False(await check.MarketplaceVariantLinks.AnyAsync(x => x.TenantId == seed.TenantId && (x.VariantId == twinA || x.VariantId == twinB)));
            var jobs = await check.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == seed.TenantId).ToDictionaryAsync(x => x.Id);
            Assert.Equal(JobStatus.Cancelled, jobs[cards["OK"].ApprovalJob!.Value].Status);
            foreach (var key in new[] { "IMPORTED", "REFUSED", "TWO-HB", "TAKEN", "PENDING" })
                Assert.Equal(JobStatus.ManualReview, jobs[cards[key].ApprovalJob!.Value].Status);
        }
        finally { await CleanupAsync(seed.TenantId); }
    }

    private async Task CleanupAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.IntegrationJobs.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.MarketplaceVariantLinks.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.MarketplaceListingStates.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ChannelListingVariants.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ChannelListingProfiles.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
    }
}
