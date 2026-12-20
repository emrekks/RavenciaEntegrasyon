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

    // The newest read wins (review of 19 Dec 2026): a page asked for before the link's last read, or before the owner's sale request,
    // writes nothing; a page asked for after the request writes; a page that names no state never erases a known one.
    [PostgreSqlFact]
    public async Task A_stale_page_never_overwrites_a_newer_read_or_a_later_request_and_unknown_never_erases_known()
    {
        var seed = await Seed("HEPSIBURADA");
        var clock = new MovableClock(Start);
        await using (var db = fixture.CreateContext())
        {
            // Read on sale after this page was asked for (the sale-status job's read-back, say).
            await db.MarketplaceVariantLinks.Where(x => x.VariantId == seed.Higher.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ExternalId, "HBCV0000HIGHER")
                .SetProperty(x => x.SaleState, ListingSaleState.OnSale).SetProperty(x => x.SaleStateReadAt, Start.AddMinutes(5)));
            // The owner asked to close it after this page was asked for: the page says nothing of the request's outcome.
            await db.MarketplaceVariantLinks.Where(x => x.VariantId == seed.Safety.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ExternalId, "HBCV0000SAFETY")
                .SetProperty(x => x.PanelSaleRequest, ListingSaleState.OffSale).SetProperty(x => x.PanelSaleRequestedAt, Start.AddMinutes(1)));
            // Asked before the page: the page is the newer word.
            await db.MarketplaceVariantLinks.Where(x => x.VariantId == seed.NoStock.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ExternalId, "HBCV0000NOSTOCK")
                .SetProperty(x => x.PanelSaleRequest, ListingSaleState.OnSale).SetProperty(x => x.PanelSaleRequestedAt, Start.AddMinutes(-30))
                .SetProperty(x => x.SaleState, ListingSaleState.OffSale).SetProperty(x => x.SaleStateReason, ListingSaleState.BySeller).SetProperty(x => x.SaleStateReadAt, Start.AddHours(-1)));
            // Known closed; this page does not say.
            await db.MarketplaceVariantLinks.Where(x => x.VariantId == seed.Lower.Id).ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.SaleState, ListingSaleState.OffSale).SetProperty(x => x.SaleStateReason, ListingSaleState.BySeller).SetProperty(x => x.SaleStateReadAt, Start.AddHours(-2)));
        }
        var runId = (await StartAsync(seed, clock)).Runs[0].Id;
        var catalog = new List<RemoteCatalogProduct>
        {
            Sold("HBCV0000HIGHER", "SC-HIGHER", seed.Higher.Barcode, 2m, ListingSaleState.OffSale, ListingSaleState.BySeller),
            Sold("HBCV0000SAFETY", "SC-SAFETY", seed.Safety.Barcode, 4m, ListingSaleState.OnSale, null),
            Sold("HBCV0000NOSTOCK", "SC-NOSTOCK", seed.NoStock.Barcode, 6m, ListingSaleState.OnSale, null),
            Sold(seed.Lower.Barcode!, "SC-LOWER", seed.Lower.Barcode, 3m, null, null)
        };
        Assert.True((await RunJob(seed, runId, new ScriptedProductPort { Catalog = catalog }, clock)).Succeeded);

        await using var check = fixture.CreateContext();
        var links = await check.MarketplaceVariantLinks.AsNoTracking().Where(x => x.ConnectionId == seed.Connection.Id).ToDictionaryAsync(x => x.VariantId);
        Assert.Equal((ListingSaleState.OnSale, (DateTimeOffset?)Start.AddMinutes(5)), (links[seed.Higher.Id].SaleState, links[seed.Higher.Id].SaleStateReadAt));
        Assert.Equal(((string?)null, (DateTimeOffset?)null), (links[seed.Safety.Id].SaleState, links[seed.Safety.Id].SaleStateReadAt));
        Assert.Equal((ListingSaleState.OnSale, (string?)null, (DateTimeOffset?)Start), (links[seed.NoStock.Id].SaleState, links[seed.NoStock.Id].SaleStateReason, links[seed.NoStock.Id].SaleStateReadAt));
        Assert.Equal((ListingSaleState.OffSale, ListingSaleState.BySeller, (DateTimeOffset?)Start.AddHours(-2)), (links[seed.Lower.Id].SaleState, links[seed.Lower.Id].SaleStateReason, links[seed.Lower.Id].SaleStateReadAt));
    }

    // PTT AVM's list names a model's state (the verification matches it by colour and size): a comparison records nothing there.
    [PostgreSqlFact]
    public async Task A_comparison_read_of_ptt_avm_records_no_sale_state()
    {
        var seed = await Seed("PTTAVM");
        var clock = new MovableClock(Start);
        var runId = (await StartAsync(seed, clock)).Runs[0].Id;
        var catalog = new List<RemoteCatalogProduct> { Sold(seed.Higher.Barcode!, "SC-HIGHER", seed.Higher.Barcode, 2m, ListingSaleState.OffSale, ListingSaleState.Draft) };
        Assert.True((await RunJob(seed, runId, new ScriptedProductPort { Catalog = catalog }, clock)).Succeeded);
        await using var check = fixture.CreateContext();
        Assert.False(await check.MarketplaceVariantLinks.AnyAsync(x => x.ConnectionId == seed.Connection.Id && (x.SaleState != null || x.SaleStateReadAt != null)));
    }

    // Shopify (19 Dec 2026): the read names a product on the Online Store as on sale and a draft as closed (ShopifyCatalogSaleState); an
    // active product the Online Store does not list stays unknown, with its ACTIVE kept as the reason for the sale-status switch.
    [PostgreSqlFact]
    public async Task A_comparison_read_of_shopify_records_the_state_its_read_names_and_leaves_an_unpublished_active_product_unknown()
    {
        var seed = await Seed("SHOPIFY");
        var clock = new MovableClock(Start);
        var runId = (await StartAsync(seed, clock)).Runs[0].Id;
        var catalog = new List<RemoteCatalogProduct>
        {
            Sold(seed.Higher.Barcode!, "SC-HIGHER", seed.Higher.Barcode, 2m, ListingSaleState.OnSale, null),
            Sold(seed.Safety.Barcode!, "SC-SAFETY", seed.Safety.Barcode, 4m, ListingSaleState.OffSale, ListingSaleState.Draft)
        };
        var unpublished = Sold(seed.Lower.Barcode!, "SC-LOWER", seed.Lower.Barcode, 3m, null, null);
        catalog.Add(unpublished with { Variants = [unpublished.Variants[0] with { ListedActive = true }] });
        Assert.True((await RunJob(seed, runId, new ScriptedProductPort { Catalog = catalog }, clock)).Succeeded);

        await using var check = fixture.CreateContext();
        var links = await check.MarketplaceVariantLinks.AsNoTracking().Where(x => x.ConnectionId == seed.Connection.Id).ToDictionaryAsync(x => x.VariantId);
        Assert.Equal((ListingSaleState.OnSale, (string?)null, (DateTimeOffset?)Start), (links[seed.Higher.Id].SaleState, links[seed.Higher.Id].SaleStateReason, links[seed.Higher.Id].SaleStateReadAt));
        Assert.Equal((ListingSaleState.OffSale, ListingSaleState.Draft, (DateTimeOffset?)Start), (links[seed.Safety.Id].SaleState, links[seed.Safety.Id].SaleStateReason, links[seed.Safety.Id].SaleStateReadAt));
        Assert.Equal(((string?)null, ListingSaleState.ListedActive, (DateTimeOffset?)null), (links[seed.Lower.Id].SaleState, links[seed.Lower.Id].SaleStateReason, links[seed.Lower.Id].SaleStateReadAt));
    }

    // SaleClosedPriceStock (owner, 20 Dec 2026): Trendyol refuses every price and stock write of a blacklisted listing, so no send
    // carries it. Its difference, and an unknown its answer leaves (no price: live 19 Dec 2026 the four blacklisted barcodes read
    // without one were sent by the nightly check and refused), is "skipped" with the reason, never a difference the nightly check
    // sends. An archived listing keeps its rule.
    [PostgreSqlFact]
    public async Task A_blacklisted_listing_is_skipped_with_its_reason_whether_it_differs_or_names_no_price()
    {
        var seed = await Seed();
        var clock = new MovableClock(Start);
        Guid runId;
        await using (var db = fixture.CreateContext())
        {
            var started = await new Infrastructure.Persistence.MarketplaceComparisonService(db, clock).StartAsync(seed.Tenant.Id, null,
                new([seed.Connection.Id], [MarketplaceComparisonFields.Stock, MarketplaceComparisonFields.SalePrice, MarketplaceComparisonFields.ListPrice]), "blacklist", "test", CancellationToken.None);
            Assert.True(started.Succeeded, started.Error?.Message);
            runId = started.Value!.Runs[0].Id;
        }
        var unpriced = Sold(seed.Safety.Barcode!, "SC-SAFETY", seed.Safety.Barcode, 4m, ListingSaleState.OffSale, ListingSaleState.Blacklisted);
        var catalog = new List<RemoteCatalogProduct>
        {
            // Panel 0, listing 2: a difference.
            Sold(seed.Higher.Barcode!, "SC-HIGHER", seed.Higher.Barcode, 2m, ListingSaleState.OffSale, ListingSaleState.Blacklisted),
            // The same stock, no price in the answer: an unknown.
            unpriced with { Variants = [unpriced.Variants[0] with { SalePrice = 0m, ListPrice = 0m }] },
            // Archived with a difference: closed, as before.
            Sold(seed.Lower.Barcode!, "SC-LOWER", seed.Lower.Barcode, 3m, ListingSaleState.OffSale, ListingSaleState.Archived)
        };
        Assert.True((await RunJob(seed, runId, new ScriptedProductPort { Catalog = catalog }, clock)).Succeeded);

        await using var check = fixture.CreateContext();
        var rows = await check.MarketplaceComparisonRows.AsNoTracking().Where(x => x.RunId == runId && x.VariantId != null).ToDictionaryAsync(x => x.VariantId!.Value);
        Assert.Equal((MarketplaceComparisonOutcomes.Skipped, MarketplaceComparisonNotes.SaleClosedRefused), (rows[seed.Higher.Id].Outcome, rows[seed.Higher.Id].Note));
        Assert.Equal((MarketplaceComparisonOutcomes.Skipped, MarketplaceComparisonNotes.SaleClosedRefused), (rows[seed.Safety.Id].Outcome, rows[seed.Safety.Id].Note));
        Assert.Equal((MarketplaceComparisonOutcomes.Skipped, MarketplaceComparisonNotes.ListingClosed), (rows[seed.Lower.Id].Outcome, rows[seed.Lower.Id].Note));
        // The nightly check's plan sends none of them.
        var read = await Infrastructure.Persistence.FullStockReconcileNightly.ReadRowsAsync(check, seed.Tenant.Id, runId, CancellationToken.None);
        var selection = NightlyDiffPolicy.Select(read, [seed.Higher.Id, seed.Safety.Id, seed.Lower.Id]);
        Assert.Empty(selection.Send);
        Assert.All(selection.Choices, choice => Assert.Equal(NightlyReadKinds.Skipped, choice.Kind));
    }

    private static RemoteCatalogProduct Sold(string externalId, string sku, string? barcode, decimal? stock, string? saleState, string? reason) =>
        new($"P-{externalId}", $"M-{sku}", $"İlan {sku}", "", null, null, null, null, [],
            [new RemoteCatalogVariant(externalId, sku, barcode, $"M-{sku}", new Dictionary<string, string>(), false, 120m, 150m, 20m, stock, "TRY", "{}", SaleState: saleState, SaleStateReason: reason)], "{}");
}
