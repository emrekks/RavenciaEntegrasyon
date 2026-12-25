using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner, 25 Dec 2026 ("Göndermesin, Bildirsin"): a variant two trusted nights in a row did not find on the marketplace gets
// nothing from the night's run (PTT AVM's products still go whole), and the owner is told once per set.
public sealed partial class FullStockReconcilePostgreSqlTests
{
    // One night: started, its read closed with the given lines and the named variants "Pazaryerinde Yok", and planned.
    private async Task<(Guid RunId, string? Code)> NightWithMissingAsync(Seed seed, GoldenMarketplace port, string mode, ReadLine[] read, params string[] missing)
    {
        await NightPassesAsync(seed);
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

    // The runs so far ended a day earlier than they did, their jobs gone.
    private async Task NightPassesAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        var tenant = seed.Run.Tenant.Id;
        await db.IntegrationJobs.Where(x => x.TenantId == tenant).ExecuteDeleteAsync();
        await db.FullStockReconcileRuns.Where(x => x.TenantId == tenant).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, FullStockReconcilePolicy.Completed).SetProperty(x => x.CreatedAt, x => x.CreatedAt.AddDays(-1)));
    }

    private async Task<(string? Kind, string? Outcome)> LineOfAsync(Seed seed, Guid runId, string key)
    {
        var line = Assert.Single(await LinesAsync(runId), line => line.VariantId == seed.Variants[key]);
        return (line.ReadOutcome, line.Outcome);
    }

    [PostgreSqlFact]
    public async Task AVariantMissingInTwoNightsInARow_IsNotSent_AndTheOwnerIsToldOncePerSet()
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        var port = new Scripted().Port("TRENDYOL");
        ReadLine[] same = [new("A-S", 0, 0), new("A-M", 5, 5)];
        // The first night: sent as before, no bell.
        var (first, code) = await NightWithMissingAsync(seed, port, FullStockReconcileModes.Diff, same, "B-S");
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", code);
        Assert.Equal(seed.Variants["B-S"], Assert.Single((await PendingBatchAsync(seed)).Lines).VariantId);
        Assert.Equal((NightlyReadKinds.MissingFirst, null), await LineOfAsync(seed, first, "B-S"));
        Assert.Empty(await NotListedNoticesAsync(seed));

        // The second: nothing goes, the bell rings.
        var (runId, _) = await NightWithMissingAsync(seed, port, FullStockReconcileModes.Diff, same, "B-S");
        var run = await RunRowAsync(runId);
        Assert.Equal((FullStockReconcilePolicy.Completed, 0, 0, 0, 1), (run.Status, run.PlannedCount, run.SentCount, run.UnreadableSentCount, run.UnreadableNotSendableCount));
        Assert.Equal((NightlyReadKinds.MissingConfirmed, NightlyReconcileOutcomes.NotSentNotListed), await LineOfAsync(seed, runId, "B-S"));
        Assert.Contains("pazaryerinde bulunamayan 1 seçeneğe gönderilmedi, 0 okunamadı", FullStockReconcileNightly.View(run).Line, StringComparison.Ordinal);
        await using (var db = fixture.CreateContext())
        {
            Assert.False(await db.IntegrationJobs.AnyAsync(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync));
            // The window lists which variants they are.
            Assert.Equal("NOT_LISTED", Assert.Single((await Service(db).LinesAsync(seed.Run.Tenant.Id, runId, openOnly: true, CancellationToken.None)).Value!).OutcomeKind);
        }
        var notice = Assert.Single(await NotListedNoticesAsync(seed));
        Assert.Contains("bulunamayan 1 seçenek var; gece kontrolü bunlara stok ve fiyat göndermiyor", notice, StringComparison.Ordinal);

        // The same set the next night, even after the bell's notice was removed: silent.
        await using (var db = fixture.CreateContext()) await db.PanelNotifications.Where(x => x.TenantId == seed.Run.Tenant.Id).ExecuteDeleteAsync();
        await NightWithMissingAsync(seed, port, FullStockReconcileModes.Diff, same, "B-S");
        Assert.Empty(await NotListedNoticesAsync(seed));
        // Another set: told on its second night. The first set again, two nights: its notice is back though dismissed meanwhile.
        ReadLine[] others = [new("A-S", 0, 0), new("B-S", 3, 3)];
        await NightWithMissingAsync(seed, port, FullStockReconcileModes.Diff, others, "A-M");
        Assert.Empty(await NotListedNoticesAsync(seed));
        await NightWithMissingAsync(seed, port, FullStockReconcileModes.Diff, others, "A-M");
        Assert.Single(await NotListedNoticesAsync(seed));
        await NightWithMissingAsync(seed, port, FullStockReconcileModes.Diff, same, "B-S");
        await NightWithMissingAsync(seed, port, FullStockReconcileModes.Diff, same, "B-S");
        await using (var db = fixture.CreateContext()) await db.PanelNotifications.Where(x => x.TenantId == seed.Run.Tenant.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.DismissedAt, Start));
        await NightWithMissingAsync(seed, port, FullStockReconcileModes.Diff, others, "A-M");
        await NightWithMissingAsync(seed, port, FullStockReconcileModes.Diff, others, "A-M");
        await using (var db = fixture.CreateContext()) Assert.Equal(1, await db.PanelNotifications.CountAsync(x => x.TenantId == seed.Run.Tenant.Id && x.ClientKey.Contains(":not-listed:") && x.DismissedAt == null));
    }

    // A night in between that listed it, or could not tell, starts the count again; a second run of the same evening is no second night.
    [PostgreSqlFact]
    public async Task TheNightsMustFollowEachOther_AndARunHoursLaterIsNoSecondNight()
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        var port = new Scripted().Port("TRENDYOL");
        ReadLine[] same = [new("A-S", 0, 0), new("A-M", 5, 5)];
        await NightWithMissingAsync(seed, port, FullStockReconcileModes.Diff, same, "B-S");
        await NightWithMissingAsync(seed, port, FullStockReconcileModes.Diff, [.. same, new("B-S", 3, 3)]);
        var (again, _) = await NightWithMissingAsync(seed, port, FullStockReconcileModes.Diff, [.. same, new("B-S", 3, null)]);
        Assert.Equal(NightlyReadKinds.UnreadableSent, (await LineOfAsync(seed, again, "B-S")).Kind);
        // The earlier reads listed three: leave them out of the short-list rule, which is another test's.
        await using (var db = fixture.CreateContext()) await db.FullStockReconcileRuns.Where(x => x.TenantId == seed.Run.Tenant.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.ListingsRead, 2));
        var (first, _) = await NightWithMissingAsync(seed, port, FullStockReconcileModes.Diff, same, "B-S");
        Assert.Equal(NightlyReadKinds.MissingFirst, (await LineOfAsync(seed, first, "B-S")).Kind);
        // The next run comes a day later by the helper; put the last one back to two hours before it.
        await using (var db = fixture.CreateContext()) await db.FullStockReconcileRuns.Where(x => x.Id == first).ExecuteUpdateAsync(set => set.SetProperty(x => x.CreatedAt, x => x.CreatedAt.AddHours(22)));
        var (evening, _) = await NightWithMissingAsync(seed, port, FullStockReconcileModes.Diff, same, "B-S");
        Assert.Equal(NightlyReadKinds.MissingFirst, (await LineOfAsync(seed, evening, "B-S")).Kind);
        Assert.Empty(await NotListedNoticesAsync(seed));
    }

    // SHADOW sends the full plan without the variant two nights did not list too.
    [PostgreSqlFact]
    public async Task Shadow_SendsTheFullPlan_WithoutTheVariantTwoNightsDidNotList()
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        var port = new Scripted().Port("TRENDYOL");
        ReadLine[] same = [new("A-S", 0, 0), new("A-M", 5, 5)];
        await NightWithMissingAsync(seed, port, FullStockReconcileModes.Shadow, same, "B-S");
        Assert.Equal(3, (await PendingBatchAsync(seed)).Lines.Count);
        var (_, code) = await NightWithMissingAsync(seed, port, FullStockReconcileModes.Shadow, same, "B-S");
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
        for (var night = 0; night < 2; night++)
        {
            var (runId, code) = await NightWithMissingAsync(seed, port, FullStockReconcileModes.Diff, same, "B-S");
            Assert.Equal("FULL_STOCK_BATCH_QUEUED", code);
            Assert.Equal(seed.Variants["B-S"], Assert.Single((await PendingBatchAsync(seed)).Lines).VariantId);
            Assert.Equal((NightlyReadKinds.UnreadableSent, null), await LineOfAsync(seed, runId, "B-S"));
        }
        Assert.Empty(await NotListedNoticesAsync(seed));
    }

    // A listing the panel knows to be in review or refused is not in an approved list: unknown, however many nights pass.
    [PostgreSqlTheory]
    [InlineData("APPROVAL_PENDING")]
    [InlineData("REJECTED")]
    public async Task AListingInReviewOrRefused_IsNeverCountedAsNotFound(string state)
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        await using (var db = fixture.CreateContext())
        {
            var profile = new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, ConnectionId = seed.Run.Connection.Id, ProductId = seed.CardB, Enabled = true, DesiredStatus = "LIVE", ActualStatus = state, Source = ChannelListingProfileSource.MarketplaceImport, Version = 1 };
            db.ChannelListingProfiles.Add(profile);
            db.ChannelListingVariants.Add(new ChannelListingVariant { Id = Guid.CreateVersion7(), TenantId = profile.TenantId, ProfileId = profile.Id, VariantId = seed.Variants["B-S"], DesiredStatus = "LIVE", ActualStatus = state });
            await db.SaveChangesAsync();
        }
        var port = new Scripted().Port("TRENDYOL");
        for (var night = 0; night < 2; night++)
        {
            var (runId, code) = await NightWithMissingAsync(seed, port, FullStockReconcileModes.Diff, [new("A-S", 0, 0), new("A-M", 5, 5)], "B-S");
            Assert.Equal("FULL_STOCK_BATCH_QUEUED", code);
            Assert.Equal((NightlyReadKinds.UnreadableSent, null), await LineOfAsync(seed, runId, "B-S"));
        }
        Assert.Empty(await NotListedNoticesAsync(seed));
    }

    // PTT AVM takes a product whole: every size goes as before, the size two nights did not list too; the owner is only told.
    [PostgreSqlFact]
    public async Task PttAvm_SendsTheProductWhole_AndOnlyTellsOfTheSizeItsListDoesNotHold()
    {
        var seed = await SeedAsync("PTTAVM");
        await SplitPttProductsAsync(seed);
        await ConfirmPricesAsync(seed, seed.Run.Connection.Id, new() { ["A-S"] = 500m, ["A-M"] = 500m, ["B-S"] = 500m });
        var script = new Scripted();
        var port = script.Port("PTTAVM");
        await NightWithMissingAsync(seed, port, FullStockReconcileModes.Shadow, [new("A-S", 0, 0), new("B-S", 3, 3)], "A-M");
        Assert.Empty(await NotListedNoticesAsync(seed));
        var (runId, code) = await NightWithMissingAsync(seed, port, FullStockReconcileModes.Shadow, [new("A-S", 0, 0), new("B-S", 3, 3)], "A-M");
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", code);
        var run = await RunRowAsync(runId);
        Assert.Equal((3, 1, 0), (run.PlannedCount, run.UnreadableSentCount, run.UnreadableNotSendableCount));
        Assert.Equal((NightlyReadKinds.MissingConfirmed, null), await LineOfAsync(seed, runId, "A-M"));
        Assert.Equal(JobCompletionKind.Succeeded, (await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "batch"))!.Kind);
        var item = Assert.Single(PttAvmPriceInventoryRules.Items(script.Pushes[0])!, item => item.Barcode == Model);
        Assert.Equal(2, item.Variants!.Count);
        Assert.Contains("bulunamayan 1 seçenek var; PttAVM ürünü bütün aldığı için gönderim sürüyor", Assert.Single(await NotListedNoticesAsync(seed)), StringComparison.Ordinal);
        await using var db = fixture.CreateContext();
        Assert.Equal(seed.Variants["A-M"], Assert.Single((await Service(db).LinesAsync(seed.Run.Tenant.Id, runId, openOnly: true, CancellationToken.None)).Value!).VariantId);
    }
}
