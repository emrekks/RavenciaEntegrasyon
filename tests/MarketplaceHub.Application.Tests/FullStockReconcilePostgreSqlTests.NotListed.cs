using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner, 25 Dec 2026 ("Göndermesin, Bildirsin"): a variant the marketplace's complete list does not hold gets nothing from the
// night's run, and the owner is told once per set.
public sealed partial class FullStockReconcilePostgreSqlTests
{
    // One night: started, its read closed with the given lines and the named variants "Pazaryerinde Yok", and planned.
    private async Task<(Guid RunId, string? Code)> NightWithMissingAsync(Seed seed, GoldenMarketplace port, string mode, ReadLine[] read, params string[] missing)
    {
        var runId = await StartModeAsync(seed, mode);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "read");
        var readId = (await RunRowAsync(runId)).ReadComparisonRunId!.Value;
        await CompleteComparisonAsync(seed, readId, read);
        await using (var db = fixture.CreateContext())
        {
            db.MarketplaceComparisonRows.AddRange(missing.Select(key => new MarketplaceComparisonRow
            {
                Id = Guid.CreateVersion7(),
                TenantId = seed.Run.Tenant.Id,
                RunId = readId,
                Outcome = MarketplaceComparisonOutcomes.Missing,
                VariantId = seed.Variants[key],
                Note = MarketplaceComparisonNotes.NotListed
            }));
            await db.SaveChangesAsync();
        }
        return (runId, (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "plan"))!.ErrorCode);
    }

    private async Task<List<string>> NotListedNoticesAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        return await db.PanelNotifications.AsNoTracking().Where(x => x.TenantId == seed.Run.Tenant.Id && x.ClientKey.Contains(":not-listed:")).OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).Select(x => x.Message).ToListAsync();
    }

    [PostgreSqlFact]
    public async Task AVariantTheListDoesNotHold_IsNotSent_AndTheOwnerIsToldOncePerSet()
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        var port = new Scripted().Port("TRENDYOL");
        ReadLine[] same = [new("A-S", 0, 0), new("A-M", 5, 5)];
        var (runId, _) = await NightWithMissingAsync(seed, port, FullStockReconcileModes.Diff, same, "B-S");
        var run = await RunRowAsync(runId);
        Assert.Equal((FullStockReconcilePolicy.Completed, 0, 0, 0, 1), (run.Status, run.PlannedCount, run.SentCount, run.UnreadableSentCount, run.UnreadableNotSendableCount));
        var line = Assert.Single(await LinesAsync(runId));
        Assert.Equal((seed.Variants["B-S"], NightlyReadKinds.Missing, NightlyReconcileOutcomes.NotSentNotListed), (line.VariantId, line.ReadOutcome, line.Outcome));
        Assert.Contains("pazaryerinde bulunamayan 1 seçeneğe gönderilmedi", FullStockReconcileNightly.View(run).Line, StringComparison.Ordinal);
        await using (var db = fixture.CreateContext())
        {
            Assert.False(await db.IntegrationJobs.AnyAsync(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync));
            // The window lists which variants they are.
            Assert.Equal("NOT_LISTED", Assert.Single((await Service(db).LinesAsync(seed.Run.Tenant.Id, runId, openOnly: true, CancellationToken.None)).Value!).OutcomeKind);
        }
        Assert.Contains("pazaryerinde bulunamayan 1 seçenek var", Assert.Single(await NotListedNoticesAsync(seed)), StringComparison.Ordinal);

        // The same set the next night, even after the bell's notice was removed: silent. Another set: told again.
        await using (var db = fixture.CreateContext()) await db.PanelNotifications.Where(x => x.TenantId == seed.Run.Tenant.Id).ExecuteDeleteAsync();
        await NightWithMissingAsync(seed, port, FullStockReconcileModes.Diff, same, "B-S");
        Assert.Empty(await NotListedNoticesAsync(seed));
        await NightWithMissingAsync(seed, port, FullStockReconcileModes.Diff, [new("A-S", 0, 0), new("B-S", 3, 3)], "A-M");
        Assert.Single(await NotListedNoticesAsync(seed));
        // The first set again is a change too: its notice, read and dismissed meanwhile, is back.
        await NightWithMissingAsync(seed, port, FullStockReconcileModes.Diff, same, "B-S");
        Assert.Equal(2, (await NotListedNoticesAsync(seed)).Count);
        await using (var db = fixture.CreateContext()) await db.PanelNotifications.Where(x => x.TenantId == seed.Run.Tenant.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.DismissedAt, Start));
        await NightWithMissingAsync(seed, port, FullStockReconcileModes.Diff, [new("A-S", 0, 0), new("B-S", 3, 3)], "A-M");
        await using (var db = fixture.CreateContext()) Assert.Equal(1, await db.PanelNotifications.CountAsync(x => x.TenantId == seed.Run.Tenant.Id && x.ClientKey.Contains(":not-listed:") && x.DismissedAt == null));
    }

    // SHADOW sends the full plan without the unlisted variant too.
    [PostgreSqlFact]
    public async Task Shadow_SendsTheFullPlan_WithoutTheVariantTheListDoesNotHold()
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        var (_, code) = await NightWithMissingAsync(seed, new Scripted().Port("TRENDYOL"), FullStockReconcileModes.Shadow, [new("A-S", 0, 0), new("A-M", 5, 5)], "B-S");
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", code);
        Assert.Equal(new[] { seed.Variants["A-S"], seed.Variants["A-M"] }.Order(), (await PendingBatchAsync(seed)).Lines.Select(line => line.VariantId).Order());
    }

    // A read much shorter than the week's largest proves no absence: the variant is an unknown and goes as before, nothing is told.
    [PostgreSqlFact]
    public async Task AListShorterThanTheEarlierReads_ProvesNoAbsence_AndTheVariantGoesAsBefore()
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        var port = new Scripted().Port("TRENDYOL");
        ReadLine[] same = [new("A-S", 0, 0), new("A-M", 5, 5)];
        var (earlier, _) = await NightWithMissingAsync(seed, port, FullStockReconcileModes.Diff, [.. same, new("B-S", 3, 3)]);
        Assert.Equal(3, (await RunRowAsync(earlier)).ListingsRead);
        var (runId, code) = await NightWithMissingAsync(seed, port, FullStockReconcileModes.Diff, same, "B-S");
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", code);
        Assert.Equal(seed.Variants["B-S"], Assert.Single((await PendingBatchAsync(seed)).Lines).VariantId);
        Assert.Equal((1, 0), ((await RunRowAsync(runId)).UnreadableSentCount, (await RunRowAsync(runId)).UnreadableNotSendableCount));
        Assert.Equal((NightlyReadKinds.UnreadableSent, (string?)null), Assert.Single((await LinesAsync(runId)).Select(line => (line.ReadOutcome, line.Outcome))));
        Assert.Empty(await NotListedNoticesAsync(seed));
    }

    // PTT AVM sends a product whole: the unlisted size is left out of the request by name, at SUBMIT too; its listed sibling goes.
    [PostgreSqlFact]
    public async Task PttAvm_SendsTheProductWithoutTheSizeItsListDoesNotHold()
    {
        var seed = await SeedAsync("PTTAVM");
        await SplitPttProductsAsync(seed);
        await ConfirmPricesAsync(seed, seed.Run.Connection.Id, new() { ["A-S"] = 500m, ["A-M"] = 500m, ["B-S"] = 500m });
        var script = new Scripted();
        var port = script.Port("PTTAVM");
        var (runId, code) = await NightWithMissingAsync(seed, port, FullStockReconcileModes.Shadow, [new("A-S", 0, 0)], "A-M", "B-S");
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", code);
        Assert.Equal(1, (await RunRowAsync(runId)).PlannedCount);
        Assert.Equal(JobCompletionKind.Succeeded, (await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "batch"))!.Kind);
        var item = Assert.Single(PttAvmPriceInventoryRules.Items(Assert.Single(script.Pushes))!);
        Assert.Equal((Model, 500m), (item.Barcode, item.PriceWithVat));
        Assert.Equal(0, Assert.Single(item.Variants!).Quantity);
        Assert.Contains("bulunamayan 2 seçenek", Assert.Single(await NotListedNoticesAsync(seed)), StringComparison.Ordinal);
    }
}
