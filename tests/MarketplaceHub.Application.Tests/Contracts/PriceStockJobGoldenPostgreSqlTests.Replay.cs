using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// Offer write model F4b (review of 20 Dec 2026), the real path: the 15-minute pass (STOCK_RECONCILIATION) decides from the model with
// both reasons accepted and queues its PRICE_INVENTORY_SYNC job; that job is then run by the processor with the payload read back
// from the job row, as the queue runs it. Its SUBMIT rebuild replays the model's choices from the JSON, so the request goes as
// queued (not PRICE_INVENTORY_SUPERSEDED for a decision alone); once a value moves under it, it is superseded as before.
public sealed partial class PriceStockJobGoldenPostgreSqlTests
{
    private static OfferWriteModel DecidingWithBothReasons(string platform) => new(true, null, TimeSpan.FromSeconds(10))
    {
        Mirror = true,
        DecideFrom = OfferWriteModel.ModelByDefault,
        Accept = new Dictionary<string, string> { [platform] = OfferWriteModel.AcceptByDefault }
    };

    // Both offers as sent and confirmed: 5 at 120/150 (PTT AVM: its one price, 120) for their barcode, marks current.
    private async Task MarkSentAsync(GoldenRun run, string platform)
    {
        await using var db = fixture.CreateContext();
        var offers = await db.ChannelOffers.Where(x => x.TenantId == run.Tenant.Id && x.ConnectionId == run.Connection.Id).ToListAsync();
        var variants = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == run.Tenant.Id).ToDictionaryAsync(x => x.Id, x => x.Barcode);
        var projections = await db.InventoryItems.AsNoTracking().Where(x => x.TenantId == run.Tenant.Id).ToDictionaryAsync(x => x.VariantId, x => x.ProjectionVersion);
        foreach (var offer in offers)
        {
            offer.LastSentCode = variants[offer.VariantId];
            offer.LastSentQuantity = 5m;
            offer.LastSentSalePrice = 120m;
            offer.LastSentListPrice = platform == "PTTAVM" ? 120m : 150m;
            offer.LastSentAt = Start;
            offer.LastStockProjectionVersion = projections[offer.VariantId];
            offer.LastPriceHash = PriceInventoryComposer.CurrentPriceHash(platform, offer);
        }
        await db.SaveChangesAsync();
    }

    private async Task<(Guid Id, string Payload)> QueuedSyncJobAsync(GoldenRun run)
    {
        await using var db = fixture.CreateContext();
        var job = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync && x.Status == JobStatus.Pending)
            .OrderByDescending(x => x.CreatedAt).Select(x => new { x.Id, x.PayloadJson }).FirstAsync();
        // The queue leases it before running it.
        await db.IntegrationJobs.Where(x => x.Id == job.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, JobStatus.Leased));
        return (job.Id, job.PayloadJson);
    }

    // A second job row with the same payload (the same queued request, run after a value moved).
    private async Task<Guid> CopyJobAsync(GoldenRun run, string payloadJson)
    {
        var id = run.NewId();
        var payload = JsonSerializer.Deserialize<PriceInventoryJobPayload>(payloadJson)! with { JobId = id };
        await using var db = fixture.CreateContext();
        db.IntegrationJobs.Add(new IntegrationJob { Id = id, TenantId = run.Tenant.Id, ConnectionId = run.Connection.Id, JobType = MarketplaceJobTypes.PriceInventorySync, PayloadJson = JsonSerializer.Serialize(payload), PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"replay-copy:{id:N}", EffectIdempotencyKey = $"price-inventory:{id:N}", Status = JobStatus.Leased, AvailableAt = Start, CorrelationId = "replay", CreatedAt = Start, Version = 1 }.Stamped());
        await db.SaveChangesAsync();
        return id;
    }

    [PostgreSqlTheory]
    [InlineData("TRENDYOL")]
    [InlineData("PAZARAMA")]
    [InlineData("PTTAVM")]
    public async Task AnAutomaticJobTheModelDecidedIsSubmittedAsQueuedAndSupersededOnlyWhenAValueMoves(string platform)
    {
        using var culture = JobGolden.InvariantCulture();
        using var scope = PostgreSqlTenantIsolationFixture.UseService(DecidingWithBothReasons(platform));
        var (run, _, variants) = await SeedAsync(platform, writesOn: true, MarketplaceExternalWritePolicies.Stock, MarketplaceExternalWritePolicies.Price);
        await MarkSentAsync(run, platform);
        var port = new GoldenMarketplace();
        var pushes = 0;
        port.Answers["inventory.Push"] = _ =>
        {
            pushes++;
            return AdapterResult<RemoteOperationRef>.Success(new(platform == "PAZARAMA" ? "s:id-1:1:0" : "batch-replay-1", "PRICE_INVENTORY", Start.AddMinutes(1)));
        };

        // A first pass has nothing to send (every mark current); its fold seeds both offers' model rows from LastSent*.
        await run.RunAsync("seed-pass", MarketplaceJobTypes.StockReconciliation, port);
        await using (var db = fixture.CreateContext())
        {
            Assert.False(await db.IntegrationJobs.AnyAsync(x => x.TenantId == run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync));
            Assert.Equal(2, await db.OfferWriteStates.CountAsync(x => x.TenantId == run.Tenant.Id));
            // The first offer's last stock send ended UNKNOWN (its marks still say "sent"); the second offer's stock went 5 -> 6.
            await db.OfferWriteStates.Where(x => x.TenantId == run.Tenant.Id && x.VariantId == variants[0]).ExecuteUpdateAsync(set => set.SetProperty(x => x.StockConfirmedState, OfferConfirmedStates.Unknown));
            await db.InventoryItems.Where(x => x.VariantId == variants[1]).ExecuteUpdateAsync(set => set.SetProperty(x => x.Available, 6m).SetProperty(x => x.OnHand, 6m).SetProperty(x => x.ProjectionVersion, x => x.ProjectionVersion + 1));
        }

        await run.RunAsync("pass", MarketplaceJobTypes.StockReconciliation, port);
        var (jobId, payloadJson) = await QueuedSyncJobAsync(run);
        var payload = JsonSerializer.Deserialize<PriceInventoryJobPayload>(payloadJson)!;
        Assert.NotNull(payload.ModelChoices);
        Assert.Contains(payload.ModelChoices!, choice => choice.Stock);
        var copyId = await CopyJobAsync(run, payloadJson);

        var submitted = await run.RunAsync("submit", MarketplaceJobTypes.PriceInventorySync, port, payloadJson, jobId);
        Assert.NotEqual("PRICE_INVENTORY_SUPERSEDED", submitted.ErrorCode);
        Assert.True(pushes > 0, $"{platform}: {submitted.Kind} {submitted.ErrorCode}");

        // The same queued request after a value moved under it: superseded, nothing sent.
        var before = pushes;
        await using (var db = fixture.CreateContext())
            await db.InventoryItems.Where(x => x.VariantId == variants[1]).ExecuteUpdateAsync(set => set.SetProperty(x => x.Available, 7m).SetProperty(x => x.OnHand, 7m).SetProperty(x => x.ProjectionVersion, x => x.ProjectionVersion + 1));
        string copyPayload;
        await using (var db = fixture.CreateContext())
            copyPayload = await db.IntegrationJobs.Where(x => x.Id == copyId).Select(x => x.PayloadJson).SingleAsync();
        var moved = await run.RunAsync("submit-moved", MarketplaceJobTypes.PriceInventorySync, port, copyPayload, copyId);
        Assert.Equal("PRICE_INVENTORY_SUPERSEDED", moved.ErrorCode);
        Assert.Equal(before, pushes);
    }
}
