using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed partial class MarketplaceComparisonPostgreSqlTests
{
    // A page the adapter could not read whole makes the list incomplete (25 Dec 2026): a linked variant it did not show is
    // unknown, never "Pazaryerinde Yok", and the nightly plan sends it as before. The same page read whole says it is missing.
    [PostgreSqlTheory]
    [InlineData("PTTAVM", "PTTAVM_VARIANT_LIST_UNAVAILABLE")]
    [InlineData("PTTAVM", "PRODUCT_VARIANT_INVALID")]
    [InlineData("PAZARAMA", "PRODUCT_INVALID")]
    public async Task A_page_the_adapter_could_not_read_whole_leaves_what_it_did_not_show_unknown(string platform, string code)
    {
        var seed = await Seed(platform);
        IReadOnlyList<IReadOnlyList<RemoteCatalogProduct>> pages = [[Remote(seed.Higher.Barcode!, 2m), Remote(seed.Safety.Barcode!, 4m)], [Remote(seed.Lower.Barcode!, 3m), Remote(seed.NoStock.Barcode!, 6m)]];
        async Task<NightlyDiffSelection> ReadAsync(int minutes, IReadOnlyList<AdapterPageIssue>? issues, string outcome, string note)
        {
            var clock = new MovableClock(Start.AddMinutes(minutes));
            var runId = (await StartAsync(seed, clock, $"read-{minutes}")).Runs[0].Id;
            var done = await RunJob(seed, runId, new ScriptedProductPort { Pages = pages, Issues = issues }, clock);
            Assert.True(done.Succeeded, done.ErrorSummary);
            await using var check = fixture.CreateContext();
            var row = await check.MarketplaceComparisonRows.AsNoTracking().SingleAsync(x => x.RunId == runId && x.VariantId == seed.Missing.Id);
            Assert.Equal((outcome, note), (row.Outcome, row.Note));
            return NightlyDiffPolicy.Select(await FullStockReconcileNightly.ReadRowsAsync(check, seed.Tenant.Id, runId, CancellationToken.None), [seed.Missing.Id]);
        }
        var incomplete = await ReadAsync(0, [new(code, "x", "okunamadı")], MarketplaceComparisonOutcomes.Unreadable, MarketplaceComparisonNotes.ListShifted);
        Assert.Empty(incomplete.Of(NightlyReadKinds.Missing));
        Assert.Equal([seed.Missing.Id], incomplete.Send);
        var whole = await ReadAsync(30, null, MarketplaceComparisonOutcomes.Missing, MarketplaceComparisonNotes.NotListed);
        Assert.Equal([seed.Missing.Id], whole.Of(NightlyReadKinds.Missing));
    }
}
