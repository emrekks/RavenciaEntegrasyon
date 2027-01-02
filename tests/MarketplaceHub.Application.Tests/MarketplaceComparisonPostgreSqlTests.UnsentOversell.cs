using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A listing the panel sends no stock to (no panel price, so no offer; or a paused offer) that is on sale with more units than the
// panel holds: live 2 Jan 2027 one size sold 2 on two marketplaces for weeks while the panel held none, and nothing said so.
public sealed partial class MarketplaceComparisonPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task A_listing_sold_with_more_than_the_panel_holds_and_sends_is_recorded_once_and_closes_by_itself()
    {
        var seed = await Seed("HEPSIBURADA");
        var clock = new MovableClock(Start);
        await using (var db = fixture.CreateContext())
        {
            await db.PlatformConnections.Where(x => x.Id == seed.Connection.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SettingsJson, """{"ExternalWritesEnabled":true}"""));
            foreach (var resource in new[] { MarketplaceExternalWritePolicies.Price, MarketplaceExternalWritePolicies.Stock })
                db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ConnectionId = seed.Connection.Id, ResourceType = resource, IntervalSeconds = 60, Enabled = true, Version = 1 });
            await db.SaveChangesAsync();
            foreach (var variant in new[] { seed.Higher, seed.Safety, seed.Lower, seed.NoStock })
                await db.MarketplaceVariantLinks.Where(x => x.VariantId == variant.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ExternalId, $"HBCV-{variant.Sku}"));
            // No panel price: no offer in three of them. The fourth has a paused one.
            var offerless = new[] { seed.Higher.Id, seed.Safety.Id, seed.NoStock.Id };
            await db.ChannelOffers.Where(x => offerless.Contains(x.VariantId)).ExecuteDeleteAsync();
            await db.ChannelOffers.Where(x => x.VariantId == seed.Lower.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, "INACTIVE"));
        }
        var run = 0;
        async Task<Dictionary<Guid, OperationalIssue>> ReadAsync(decimal higher, decimal lower)
        {
            clock.Advance(TimeSpan.FromHours(1));
            var runId = (await StartAsync(seed, clock, $"read-{++run}")).Runs[0].Id;
            var catalog = new List<RemoteCatalogProduct>
            {
                Sold("HBCV-SC-HIGHER", "SC-HIGHER", seed.Higher.Barcode, higher, ListingSaleState.OnSale, null),
                Sold("HBCV-SC-LOWER", "SC-LOWER", seed.Lower.Barcode, lower, ListingSaleState.OnSale, null),
                // Not above the panel's 5, and above its 6 but closed: neither can be oversold.
                Sold("HBCV-SC-SAFETY", "SC-SAFETY", seed.Safety.Barcode, 5m, ListingSaleState.OnSale, null),
                Sold("HBCV-SC-NOSTOCK", "SC-NOSTOCK", seed.NoStock.Barcode, 9m, ListingSaleState.OffSale, ListingSaleState.BySeller),
                // No panel variant carries it: information only.
                Sold("HBCV-UNKNOWN", "UNKNOWN", "869199999999", 9m, ListingSaleState.OnSale, null)
            };
            Assert.True((await RunJob(seed, runId, new ScriptedProductPort { Catalog = catalog }, clock)).Succeeded);
            await using var check = fixture.CreateContext();
            return (await check.OperationalIssues.AsNoTracking().Where(x => x.TenantId == seed.Tenant.Id && x.DedupeKey.StartsWith(PriceInventoryOfferIssues.KeyPrefix)).ToListAsync())
                .ToDictionary(x => PriceInventoryOfferIssues.VariantOf(x.DedupeKey)!.Value);
        }

        var first = await ReadAsync(higher: 2m, lower: 12m);
        Assert.Equal(new[] { seed.Higher.Id, seed.Lower.Id }.Order(), first.Keys.Order());
        Assert.All(first.Values, issue => Assert.Equal((PriceStockOfferIssueCodes.MarketplaceStockUnsent, IssueStatus.Open, OperationalIssueKinds.OfferUnsendable, (Guid?)seed.Connection.Id),
            (issue.Code, issue.Status, issue.Kind, issue.ConnectionId)));
        Assert.Contains("stoğu 2, paneldeki stok 0. Panel bu ilana stok göndermiyor (panelde satış fiyatı yok)", first[seed.Higher.Id].Summary);
        Assert.Contains("stoğu 12, paneldeki stok 10. Panel bu ilana stok göndermiyor (teklif panelde duraklatılmış)", first[seed.Lower.Id].Summary);

        // The next hourly read says the same: no second record, nothing written.
        var second = await ReadAsync(higher: 2m, lower: 12m);
        Assert.Equal(first.Values.Select(x => (x.Id, x.LastSeenAt, x.OccurrenceCount)).Order(), second.Values.Select(x => (x.Id, x.LastSeenAt, x.OccurrenceCount)).Order());

        // "Gönderilemeyen Teklif" lists it under a reason the panel has words for; "Sorun Yok" holds although there is no offer.
        await using (var db = fixture.CreateContext())
        {
            var monitor = new PriceStockMonitorService(db, new ConfigurationBuilder().Build(), clock);
            var listed = (await monitor.InvalidOffersAsync(seed.Tenant.Id, seed.Connection.Id, null, null, 1, 50, CancellationToken.None)).Value!;
            Assert.Equal((2, PriceStockOfferIssueCodes.ChannelOfferInvalid), (listed.TotalCount, Assert.Single(listed.Reasons).Code));
            var marked = await monitor.MarkOffersNoProblemAsync(seed.Tenant.Id, seed.Connection.Id, [seed.Higher.Id], Guid.CreateVersion7(), "test", CancellationToken.None);
            Assert.True(marked.Succeeded, marked.Error?.Message);
        }
        // The other one no longer shows more than the panel holds: closed by itself.
        var third = await ReadAsync(higher: 2m, lower: 10m);
        Assert.Equal((IssueStatus.Resolved, OperationalIssueKinds.ResolvedUser), (third[seed.Higher.Id].Status, third[seed.Higher.Id].ResolutionKind));
        Assert.Equal((IssueStatus.Resolved, OperationalIssueKinds.ResolvedAuto), (third[seed.Lower.Id].Status, third[seed.Lower.Id].ResolutionKind));

        // Above again it opens again; carried by an active offer it closes, whatever the marketplace still shows.
        Assert.Equal(IssueStatus.Open, (await ReadAsync(higher: 2m, lower: 11m))[seed.Lower.Id].Status);
        await using (var db = fixture.CreateContext())
            await db.ChannelOffers.Where(x => x.VariantId == seed.Lower.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, "ACTIVE"));
        Assert.Equal(IssueStatus.Resolved, (await ReadAsync(higher: 2m, lower: 11m))[seed.Lower.Id].Status);
    }

    // One Trendyol (or other) store with its writes open whose Higher variant (panel 0) has no offer.
    private async Task<Seeded> SeedUnsent(string platform = "TRENDYOL")
    {
        var seed = await Seed(platform);
        await using var db = fixture.CreateContext();
        await db.PlatformConnections.Where(x => x.Id == seed.Connection.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SettingsJson, """{"ExternalWritesEnabled":true}"""));
        foreach (var resource in new[] { MarketplaceExternalWritePolicies.Price, MarketplaceExternalWritePolicies.Stock })
            db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ConnectionId = seed.Connection.Id, ResourceType = resource, IntervalSeconds = 60, Enabled = true, Version = 1 });
        await db.SaveChangesAsync();
        await db.ChannelOffers.Where(x => x.VariantId == seed.Higher.Id).ExecuteDeleteAsync();
        return seed;
    }

    private async Task UpdateLink(Seeded seed, string? saleState, DateTimeOffset? readAt, string? health = null, string? request = null, DateTimeOffset? requestedAt = null)
    {
        await using var db = fixture.CreateContext();
        await db.MarketplaceVariantLinks.Where(x => x.VariantId == seed.Higher.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SaleState, saleState).SetProperty(x => x.SaleStateReadAt, readAt)
            .SetProperty(x => x.HealthStatus, health).SetProperty(x => x.PanelSaleRequest, request).SetProperty(x => x.PanelSaleRequestedAt, requestedAt));
    }

    // Higher's record after one whole-catalog read of these listings.
    private async Task<OperationalIssue?> ReadUnsent(Seeded seed, MovableClock clock, string key, params RemoteCatalogProduct[] catalog)
    {
        var runId = (await StartAsync(seed, clock, key)).Runs[0].Id;
        var result = await RunJob(seed, runId, new ScriptedProductPort { Catalog = catalog }, clock);
        Assert.True(result.Succeeded, result.ErrorSummary);
        await using var check = fixture.CreateContext();
        return await check.OperationalIssues.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == seed.Tenant.Id && x.DedupeKey == PriceInventoryOfferIssues.Key(seed.Connection.Id, seed.Higher.Id));
    }

    private static RemoteCatalogProduct Listed(ProductVariant variant, decimal? stock, string? state, string? reason = null) => Sold(variant.Barcode!, variant.Sku, variant.Barcode, stock, state, reason);

    // Only a sale state this read named opens a record: not one of 20 days ago, not one this read contradicts where it records none
    // (PTT AVM), not one the owner's close, asked for during the read, made doubtful.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL", null, null, false)]
    [InlineData("PTTAVM", ListingSaleState.OffSale, ListingSaleState.BySeller, false)]
    [InlineData("TRENDYOL", ListingSaleState.OnSale, null, true)]
    public async Task An_older_sale_state_opens_no_unsent_record(string platform, string? read, string? reason, bool closedFromPanelMeanwhile)
    {
        var seed = await SeedUnsent(platform);
        await UpdateLink(seed, ListingSaleState.OnSale, Start.AddHours(-20), request: closedFromPanelMeanwhile ? ListingSaleState.OffSale : null, requestedAt: closedFromPanelMeanwhile ? Start.AddMinutes(1) : null);
        Assert.Null(await ReadUnsent(seed, new MovableClock(Start), "older", Listed(seed.Higher, 2m, read, reason)));
    }

    // Unreadable keeps the record; a listing the read no longer shows closes it, whether or not its link is known broken yet.
    [PostgreSqlTheory]
    [InlineData(MarketplaceVariantLinkHealth.NotFound)]
    [InlineData(null)]
    public async Task An_unsent_record_stays_while_unreadable_and_closes_once_the_listing_is_gone(string? health)
    {
        var seed = await SeedUnsent();
        var clock = new MovableClock(Start);
        Assert.Equal(IssueStatus.Open, (await ReadUnsent(seed, clock, "open", Listed(seed.Higher, 2m, ListingSaleState.OnSale), Listed(seed.Safety, 4m, ListingSaleState.OnSale)))!.Status);
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(IssueStatus.Open, (await ReadUnsent(seed, clock, "unreadable", Listed(seed.Higher, null, null), Listed(seed.Safety, 4m, ListingSaleState.OnSale)))!.Status);
        clock.Advance(TimeSpan.FromDays(3));
        await UpdateLink(seed, ListingSaleState.OnSale, Start, health);
        Assert.Equal(IssueStatus.Resolved, (await ReadUnsent(seed, clock, "gone", Listed(seed.Safety, 4m, ListingSaleState.OnSale)))!.Status);
    }

    // A read that found under a fifth of the linked variants is not trusted: what it did not show is no listing gone.
    [PostgreSqlFact]
    public async Task An_untrusted_read_neither_opens_nor_closes_an_unsent_record()
    {
        var seed = await SeedUnsent();
        var clock = new MovableClock(Start);
        Assert.Equal(IssueStatus.Open, (await ReadUnsent(seed, clock, "open", Listed(seed.Higher, 2m, ListingSaleState.OnSale)))!.Status);
        await using (var db = fixture.CreateContext())
        {
            foreach (var index in Enumerable.Range(0, 20))
            {
                var (product, variant) = NewVariant(seed.Tenant, $"SC-MORE-{index}", $"8692000000{index:00}");
                db.Products.Add(product);
                db.ProductVariants.Add(variant);
                db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ConnectionId = seed.Connection.Id, VariantId = variant.Id, ExternalId = variant.Barcode!, ExternalBarcode = variant.Barcode, ExternalSku = variant.Sku, Version = 1 });
            }
            await db.SaveChangesAsync();
        }
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(IssueStatus.Open, (await ReadUnsent(seed, clock, "untrusted", Listed(seed.Safety, 4m, ListingSaleState.OnSale)))!.Status);
    }

    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_archived_product_or_variant_opens_no_unsent_record(bool product)
    {
        var seed = await SeedUnsent();
        await using (var db = fixture.CreateContext())
        {
            if (product) await db.Products.Where(x => x.Id == seed.Higher.ProductId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, ProductStatus.Archived).SetProperty(x => x.ArchivedAt, Start));
            else await db.ProductVariants.Where(x => x.Id == seed.Higher.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, ProductStatus.Archived));
        }
        Assert.Null(await ReadUnsent(seed, new MovableClock(Start), "archived", Listed(seed.Higher, 2m, ListingSaleState.OnSale)));
    }

    // There is no offer to keep the "Sorun Yok" mark by: the variant's link keeps it, and without the link it goes.
    [PostgreSqlFact]
    public async Task A_marked_unsent_record_outlives_the_retention_while_the_variant_is_linked()
    {
        var seed = await SeedUnsent();
        var clock = new MovableClock(Start);
        Assert.NotNull(await ReadUnsent(seed, clock, "open", Listed(seed.Higher, 2m, ListingSaleState.OnSale)));
        await using (var db = fixture.CreateContext())
            Assert.True((await new PriceStockMonitorService(db, new ConfigurationBuilder().Build(), clock).MarkOffersNoProblemAsync(seed.Tenant.Id, seed.Connection.Id, [seed.Higher.Id], Guid.CreateVersion7(), "test", CancellationToken.None)).Succeeded);
        clock.Advance(TimeSpan.FromDays(40));
        await using (var db = fixture.CreateContext())
            await new OperationalIssueRetentionService(db, clock).DeleteResolvedAsync(TimeSpan.FromDays(30), CancellationToken.None);
        Assert.Equal(IssueStatus.Resolved, (await ReadUnsent(seed, clock, "marked", Listed(seed.Higher, 2m, ListingSaleState.OnSale)))!.Status);

        clock.Advance(TimeSpan.FromDays(40));
        await using var check = fixture.CreateContext();
        await check.MarketplaceVariantLinks.Where(x => x.VariantId == seed.Higher.Id).ExecuteDeleteAsync();
        await new OperationalIssueRetentionService(check, clock).DeleteResolvedAsync(TimeSpan.FromDays(30), CancellationToken.None);
        Assert.False(await check.OperationalIssues.AnyAsync(x => x.TenantId == seed.Tenant.Id && x.DedupeKey == PriceInventoryOfferIssues.Key(seed.Connection.Id, seed.Higher.Id)));
    }
}
