using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// Owner, 21 Dec 2026 (ListingSendHold): on Trendyol a variant whose link is archived, blacklisted, removed, not found or not
// confirmed gets no price/stock send on any path; a send from the panel names it per row; it goes again once a read sees it on
// sale. Every path builds through the composer: the event send and the 15-minute catch-up (a whole-connection automatic build),
// the nightly and hourly checks and the full reconcile (a resend build of their variants, PriceStockService.FullStockReconcile),
// the offer write model (it decides inside the same build) and the panel's sends (a product or one variant).
[Collection("postgres-integration")]
public sealed class ListingSendHoldPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Start = JobGolden.Start;
    private static readonly DateTimeOffset Seen = Start.AddHours(-20);

    private sealed record Seeded(GoldenRun Run, Guid ProductId, Dictionary<string, Guid> Variants);

    // published: the panel published the variant (listing rows, LIVE), so it goes by its link's codes or the listing's own barcode;
    // imported: only its link carries the codes. link: null = no link row at all.
    private sealed record Row(string Sku, bool Published, Action<MarketplaceVariantLink>? Link, string? LinkBarcode = "own");

    private async Task<Seeded> SeedAsync(params Row[] rows)
    {
        var run = new GoldenRun(fixture, "TRENDYOL") { ConnectionSettingsJson = "{\"ExternalWritesEnabled\":true}" };
        run.Settings["FeatureFlags:ExternalWrites"] = "true";
        var productId = Guid.Empty;
        var variants = new Dictionary<string, Guid>(StringComparer.Ordinal);
        await run.SeedAsync(db =>
        {
            var product = new Product { Id = run.NewId(), TenantId = run.Tenant.Id, Title = "Gönderim tutma", Description = "golden", Status = ProductStatus.Active, CreatedAt = Start, UpdatedAt = Start };
            productId = product.Id;
            db.Products.Add(product);
            Guid? profileId = null;
            foreach (var (row, index) in rows.Select((row, index) => (row, index)))
            {
                var variant = new ProductVariant { Id = run.NewId(), TenantId = run.Tenant.Id, ProductId = product.Id, Sku = row.Sku, SkuNormalized = row.Sku, Barcode = row.Sku, BarcodeNormalized = row.Sku, ModelCode = "HOLD-MODEL", OptionSignature = $"Beden={index}", CreatedAt = Start, UpdatedAt = Start };
                variants[row.Sku] = variant.Id;
                db.ProductVariants.Add(variant);
                db.InventoryItems.Add(new InventoryItem { Id = run.NewId(), TenantId = run.Tenant.Id, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 0m, Available = 0m });
                db.ChannelOffers.Add(new ChannelOffer { Id = run.NewId(), TenantId = run.Tenant.Id, ConnectionId = run.Connection.Id, VariantId = variant.Id, ListPrice = 150m, SalePrice = 120m, Currency = "TRY", VatRate = 20m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE" });
                if (row.Published)
                {
                    if (profileId is null)
                    {
                        var profile = new ChannelListingProfile { Id = run.NewId(), TenantId = run.Tenant.Id, ConnectionId = run.Connection.Id, ProductId = product.Id, Enabled = true, DesiredStatus = "LIVE", ActualStatus = "LIVE" };
                        db.ChannelListingProfiles.Add(profile);
                        profileId = profile.Id;
                    }
                    db.ChannelListingVariants.Add(new ChannelListingVariant { Id = run.NewId(), TenantId = run.Tenant.Id, ProfileId = profileId.Value, VariantId = variant.Id, ExternalSku = row.Sku, ExternalBarcode = row.Sku, DesiredStatus = "LIVE", ActualStatus = "LIVE" });
                    db.MarketplaceListingStates.Add(new MarketplaceListingState { Id = run.NewId(), TenantId = run.Tenant.Id, ConnectionId = run.Connection.Id, VariantId = variant.Id, DesiredStatus = "LIVE", ActualStatus = "LIVE" });
                }
                if (row.Link is { } shape)
                {
                    var link = new MarketplaceVariantLink
                    {
                        Id = run.NewId(),
                        TenantId = run.Tenant.Id,
                        ConnectionId = run.Connection.Id,
                        VariantId = variant.Id,
                        ExternalId = row.Sku,
                        ExternalBarcode = row.LinkBarcode is "own" ? row.Sku : row.LinkBarcode,
                        ExternalSku = row.Sku,
                        LastSeenAt = Seen,
                        SaleState = ListingSaleState.OnSale,
                        SaleStateReadAt = Seen,
                        Version = 1
                    };
                    shape(link);
                    db.MarketplaceVariantLinks.Add(link);
                }
            }
        });
        return new(run, productId, variants);
    }

    private static void OnSale(MarketplaceVariantLink link) { }

    private static void Archived(MarketplaceVariantLink link) => (link.SaleState, link.SaleStateReason) = (ListingSaleState.OffSale, ListingSaleState.Archived);

    private static void StockZero(MarketplaceVariantLink link) => (link.SaleState, link.SaleStateReason) = (ListingSaleState.OffSale, ListingSaleState.StockZero);

    private async Task<(ServiceResult<PriceInventoryDraft> Draft, List<(Guid VariantId, string Sku, string Reason, DateTimeOffset? LastSeenAt)> Held, List<InvalidPriceInventoryOffer> Rows)> BuildAsync(
        Seeded seeded, PriceInventoryBuildOptions options)
    {
        await using var db = fixture.CreateContext(new FrozenClock(Start));
        var composer = new PriceInventoryComposer(db);
        var draft = await composer.BuildAsync(seeded.Run.Tenant.Id, seeded.Run.Connection.Id, options, CancellationToken.None);
        return (draft, [.. composer.SaleClosed], [.. composer.InvalidOrSaleClosed("TRENDYOL")]);
    }

    private static string[] Sent(ServiceResult<PriceInventoryDraft> draft) => draft.Succeeded ? [.. draft.Value!.Lines.Select(line => line.Barcode).Order(StringComparer.Ordinal)] : [];

    // The paths' builds: the event send and the 15-minute catch-up, the nightly/hourly checks and the full reconcile, the panel's
    // send of the product and of one variant.
    private static IEnumerable<(string Path, PriceInventoryBuildOptions Options)> Paths(Seeded seeded, Guid? oneVariant = null)
    {
        var all = seeded.Variants.Values.ToArray();
        yield return ("event and catch-up", new() { Automatic = true });
        yield return ("nightly, hourly and full reconcile", new() { Automatic = true, ResendVariantIds = all, ResendRideAlong = true, ResendPrice = true });
        yield return ("panel product send", new() { ProductId = seeded.ProductId });
        if (oneVariant is { } variant)
        {
            yield return ("panel variant send", new() { VariantId = variant });
            yield return ("automatic variant send", new() { Automatic = true, VariantId = variant });
        }
    }

    // Each state of the rule on every path; the on-sale and stock-zero listings still go, a closure for a stock of 0 included.
    [PostgreSqlFact]
    public async Task EveryPathLeavesOutTheHeldListings_AndSendsTheOthers()
    {
        var seeded = await SeedAsync(
            new("ON-SALE", false, OnSale),
            new("STOCK-ZERO", false, StockZero),
            new("SUSPECT", false, link => link.HealthStatus = MarketplaceVariantLinkHealth.Suspect),
            new("ARCHIVED", false, Archived),
            new("BLACKLISTED", false, link => (link.SaleState, link.SaleStateReason) = (ListingSaleState.OffSale, ListingSaleState.Blacklisted)),
            new("LOOKUP-NF", false, link => (link.LastLookupOutcome, link.LastLookupAt) = (MarketplaceListingLookupOutcome.NotFound, Seen.AddHours(3))),
            new("SCAN-NF", false, link => link.HealthStatus = MarketplaceVariantLinkHealth.NotFound),
            new("UNLINKED", false, link => link.HealthStatus = MarketplaceVariantLinkHealth.Unlinked),
            new("UNVERIFIED", false, link => link.HealthStatus = MarketplaceVariantLinkHealth.Unverified),
            new("PUB-ON-SALE", true, OnSale, LinkBarcode: null),
            new("PUB-NO-LINK", true, null));
        string[] sent = ["ON-SALE", "PUB-ON-SALE", "STOCK-ZERO", "SUSPECT"];
        var expectedHeld = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["ARCHIVED"] = ListingSaleState.Archived,
            ["BLACKLISTED"] = ListingSaleState.Blacklisted,
            ["LOOKUP-NF"] = ListingSendHold.NotFound,
            ["SCAN-NF"] = ListingSendHold.NotFound,
            ["UNLINKED"] = ListingSendHold.NotLinked,
            ["UNVERIFIED"] = ListingSendHold.NotLinked,
            ["PUB-NO-LINK"] = ListingSendHold.NotLinked
        };
        foreach (var (path, options) in Paths(seeded))
        {
            var build = await BuildAsync(seeded, options);
            Assert.True(build.Draft.Succeeded, $"{path}: {build.Draft.Error?.Code}");
            Assert.Equal(sent, Sent(build.Draft));
            Assert.Equal(expectedHeld.OrderBy(x => x.Key, StringComparer.Ordinal), build.Held.Select(x => KeyValuePair.Create(x.Sku, x.Reason)).OrderBy(x => x.Key, StringComparer.Ordinal));
        }
        // A send from the panel shows each left-out row with its state in the owner's words.
        var rows = (await BuildAsync(seeded, new() { ProductId = seeded.ProductId })).Rows.ToDictionary(x => x.Sku, StringComparer.Ordinal);
        Assert.Equal("Trendyol'da Satışa Kapalı (arşivde); fiyat ve stok gönderilmez.", rows["ARCHIVED"].Message);
        Assert.Equal(ListingSendHold.Code, rows["ARCHIVED"].Code);
        Assert.Equal($"Trendyol'da Bulunamadı (son görülme {Seen.ToOffset(TurkeyClock.Offset):dd.MM.yyyy}); fiyat ve stok gönderilmez.", rows["LOOKUP-NF"].Message);
        Assert.Equal("Trendyol'da Eşleşmedi; fiyat ve stok gönderilmez.", rows["PUB-NO-LINK"].Message);
        Assert.Equal((SaleClosedPriceStock.Code, SaleClosedPriceStock.Note("TRENDYOL", ListingSaleState.Blacklisted)), (rows["BLACKLISTED"].Code, rows["BLACKLISTED"].Message));
        Assert.All(rows.Values, row => Assert.DoesNotContain(" · ", row.Message));

        // A send for one held variant alone: nothing goes, and the build says why.
        foreach (var (path, options) in Paths(seeded, seeded.Variants["ARCHIVED"]).Where(x => x.Options.VariantId is not null))
        {
            var alone = await BuildAsync(seeded, options);
            Assert.False(alone.Draft.Succeeded, path);
            Assert.Equal("ARCHIVED", Assert.Single(alone.Held).Sku);
        }
    }

    // Live 20 Dec 2026 21:02 UTC, replayed: the nightly full reconcile sent 31 Trendyol rows, all answered "ürün bulunamadı". 24 were
    // the published MZ048 variants (link without a barcode of its own, archived), 7 imported links archived; all 31 links still read
    // healthy at send time. Both that state and today's (MZ048 suspect after the refusal; the 7 not found by the lookup and then
    // removed by the owner) now send none of them; an on-sale variant beside them still goes.
    [PostgreSqlFact]
    public async Task The20DecemberBatchWouldNowSendNoneOfIts31Rows()
    {
        string[] seven = ["0101010101412", "0101010101452", "0101010101453", "1101010103531", "1111010103321", "1111010103322", "REY280101010"];
        var mz048 = Enumerable.Range(1, 24).Select(index => $"MZ048-{index:00}").ToArray();
        var seeded = await SeedAsync([
            .. mz048.Select(sku => new Row(sku, true, Archived, LinkBarcode: null)),
            .. seven.Select(sku => new Row(sku, false, Archived)),
            new Row("ON-SALE", false, OnSale)]);
        var all = seeded.Variants.Values.ToArray();
        var reconcile = new PriceInventoryBuildOptions { Automatic = true, ResendVariantIds = all, ResendRideAlong = true, ResendPrice = true };

        var atSend = await BuildAsync(seeded, reconcile);
        Assert.Equal(["ON-SALE"], Sent(atSend.Draft));
        Assert.Equal(31, atSend.Held.Count);
        Assert.All(atSend.Held, held => Assert.Equal(ListingSaleState.Archived, held.Reason));

        await using (var db = fixture.CreateContext())
        {
            await db.MarketplaceVariantLinks.Where(x => x.TenantId == seeded.Run.Tenant.Id && mz048.Contains(x.ExternalId))
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.HealthStatus, MarketplaceVariantLinkHealth.Suspect));
            await db.MarketplaceVariantLinks.Where(x => x.TenantId == seeded.Run.Tenant.Id && seven.Contains(x.ExternalId))
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.HealthStatus, MarketplaceVariantLinkHealth.Unlinked)
                    .SetProperty(x => x.LastLookupOutcome, MarketplaceListingLookupOutcome.NotFound).SetProperty(x => x.LastLookupAt, Start));
        }
        var today = await BuildAsync(seeded, reconcile);
        Assert.Equal(["ON-SALE"], Sent(today.Draft));
        Assert.Equal(31, today.Held.Count);
        Assert.Equal(24, today.Held.Count(x => x.Reason == ListingSaleState.Archived));
        Assert.Equal(7, today.Held.Count(x => x.Reason == ListingSendHold.NotLinked));
    }

    // Nothing is written while a listing is held; the next read that sees it (MarkSeen moves LastSeenAt past the lookup and clears
    // NOT_FOUND) and names it on sale lets the next build carry it again, the first-price and offer records untouched.
    [PostgreSqlFact]
    public async Task AHeldListingGoesAgainOnceAReadSeesItOnSale()
    {
        var seeded = await SeedAsync(
            new("ON-SALE", false, OnSale),
            new("ARCHIVED", false, Archived),
            new("NOT-FOUND", false, link => (link.HealthStatus, link.LastLookupOutcome, link.LastLookupAt) = (MarketplaceVariantLinkHealth.NotFound, MarketplaceListingLookupOutcome.NotFound, Seen.AddHours(3))));
        var automatic = new PriceInventoryBuildOptions { Automatic = true };
        Assert.Equal(["ON-SALE"], Sent((await BuildAsync(seeded, automatic)).Draft));
        await using (var db = fixture.CreateContext())
        {
            var offers = await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == seeded.Run.Tenant.Id && x.VariantId != seeded.Variants["ON-SALE"]).ToListAsync();
            Assert.All(offers, offer => Assert.True(offer.LastSentAt is null && offer.LastPriceHash is null && offer.LastStockProjectionVersion is null));
        }

        // The nightly verification's read sees both on sale again.
        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            foreach (var link in await db.MarketplaceVariantLinks.Where(x => x.TenantId == seeded.Run.Tenant.Id).ToListAsync())
            {
                MarketplaceVariantLinkHealth.MarkSeen(link, Start);
                (link.SaleState, link.SaleStateReason, link.SaleStateReadAt) = (ListingSaleState.OnSale, null, Start);
            }
            await db.SaveChangesAsync();
        }
        var again = await BuildAsync(seeded, automatic);
        Assert.Equal(["ARCHIVED", "NOT-FOUND", "ON-SALE"], Sent(again.Draft));
        Assert.Empty(again.Held);
    }
}
