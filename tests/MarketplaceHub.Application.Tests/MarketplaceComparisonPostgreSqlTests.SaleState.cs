using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A comparison's read (the hourly read of Stok ve Fiyat Kontrolü too) records the sale state its page names on the links it names,
// as the nightly listing verification does, and nothing else of a link (live 18 Dec 2026, MZ048 on Hepsiburada: published at 13:42
// UTC, read SAME every hour, its 24 variants "Satış Durumu: bilinmiyor" until the next night). A link waiting for its listing stays
// waiting: its price and stock sends are not opened by a comparison.
public sealed partial class MarketplaceComparisonPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task A_comparison_read_records_the_sale_state_it_names_and_leaves_the_links_health_and_seen_time()
    {
        var seed = await Seed("HEPSIBURADA");
        var clock = new MovableClock(Start);
        var waitingSince = Start.AddHours(-3);
        await using (var db = fixture.CreateContext())
        {
            await db.MarketplaceVariantLinks.Where(x => x.VariantId == seed.Higher.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ExternalId, "HBCV0000HIGHER")
                .SetProperty(x => x.HealthStatus, MarketplaceVariantLinkHealth.ListingPending).SetProperty(x => x.HealthReason, MarketplaceVariantLinkHealth.ListingPendingReason)
                .SetProperty(x => x.HealthChangedAt, waitingSince));
            await db.MarketplaceVariantLinks.Where(x => x.VariantId == seed.Safety.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ExternalId, "HBCV0000SAFETY"));
            // Read on sale last night; this read does not name it, so it keeps what it had.
            await db.MarketplaceVariantLinks.Where(x => x.VariantId == seed.NoStock.Id).ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.SaleState, ListingSaleState.OnSale).SetProperty(x => x.SaleStateReadAt, Start.AddHours(-8)));
        }
        var runId = (await StartAsync(seed, clock)).Runs[0].Id;
        var catalog = new List<RemoteCatalogProduct>
        {
            Sold("HBCV0000HIGHER", "SC-HIGHER", seed.Higher.Barcode, 2m, ListingSaleState.OnSale, null),
            Sold("HBCV0000SAFETY", "SC-SAFETY", seed.Safety.Barcode, 0m, ListingSaleState.OffSale, ListingSaleState.StockZero),
            // The list does not say: unknown stays unknown.
            Sold(seed.Lower.Barcode!, "SC-LOWER", seed.Lower.Barcode, 3m, null, null)
        };
        Assert.True((await RunJob(seed, runId, new ScriptedProductPort { Catalog = catalog }, clock)).Succeeded);

        await using var check = fixture.CreateContext();
        var links = await check.MarketplaceVariantLinks.AsNoTracking().Where(x => x.ConnectionId == seed.Connection.Id).ToDictionaryAsync(x => x.VariantId);
        var higher = links[seed.Higher.Id];
        Assert.Equal((ListingSaleState.OnSale, (string?)null, (DateTimeOffset?)Start), (higher.SaleState, higher.SaleStateReason, higher.SaleStateReadAt));
        // Still waiting for its listing: no price or stock until a listing verification heals it, never by a comparison.
        Assert.Equal((MarketplaceVariantLinkHealth.ListingPending, (DateTimeOffset?)waitingSince, (DateTimeOffset?)null), (higher.HealthStatus, higher.HealthChangedAt, higher.LastSeenAt));
        var safety = links[seed.Safety.Id];
        Assert.Equal((ListingSaleState.OffSale, ListingSaleState.StockZero, (DateTimeOffset?)Start), (safety.SaleState, safety.SaleStateReason, safety.SaleStateReadAt));
        Assert.Null(safety.LastSeenAt);
        var lower = links[seed.Lower.Id];
        Assert.Equal(((string?)null, (DateTimeOffset?)null), (lower.SaleState, lower.SaleStateReadAt));
        var noStock = links[seed.NoStock.Id];
        Assert.Equal((ListingSaleState.OnSale, (DateTimeOffset?)Start.AddHours(-8)), (noStock.SaleState, noStock.SaleStateReadAt));
        // The links' own versions do not move: a send that loaded one before the read saves it as before.
        Assert.All(links.Values, link => Assert.Equal(1L, link.Version));
    }

    [PostgreSqlFact]
    public async Task A_comparison_read_of_shopify_or_ptt_avm_records_no_sale_state()
    {
        foreach (var platform in new[] { "SHOPIFY", "PTTAVM" })
        {
            var seed = await Seed(platform);
            var clock = new MovableClock(Start);
            var runId = (await StartAsync(seed, clock)).Runs[0].Id;
            var catalog = new List<RemoteCatalogProduct> { Sold(seed.Higher.Barcode!, "SC-HIGHER", seed.Higher.Barcode, 2m, ListingSaleState.OffSale, ListingSaleState.Draft) };
            Assert.True((await RunJob(seed, runId, new ScriptedProductPort { Catalog = catalog }, clock)).Succeeded);
            await using var check = fixture.CreateContext();
            Assert.False(await check.MarketplaceVariantLinks.AnyAsync(x => x.ConnectionId == seed.Connection.Id && (x.SaleState != null || x.SaleStateReadAt != null)), platform);
        }
    }

    private static RemoteCatalogProduct Sold(string externalId, string sku, string? barcode, decimal? stock, string? saleState, string? reason) =>
        new($"P-{externalId}", $"M-{sku}", $"İlan {sku}", "", null, null, null, null, [],
            [new RemoteCatalogVariant(externalId, sku, barcode, $"M-{sku}", new Dictionary<string, string>(), false, 120m, 150m, 20m, stock, "TRY", "{}", SaleState: saleState, SaleStateReason: reason)], "{}");
}
