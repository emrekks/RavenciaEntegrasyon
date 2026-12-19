using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Offer write model F4, review of 20 Dec 2026, through the real composer (Trendyol):
// - the SUBMIT rebuild of an automatic job replays the job's own model choices (PriceInventoryJobPayload.ModelChoices), so a job
//   whose decision left one offer out (an accepted reason) or sent one legacy would settle (a lane in doubt) is rebuilt to the
//   very request it was queued with (the same PayloadHash: never PRICE_INVENTORY_SUPERSEDED for a decision alone); a legacy
//   rebuild of the same job, as before the fix, is another request;
// - a lane in doubt goes within the retry bound and waits for the nightly read past it;
// - a reader of "sent" whose model read fails uses LastSent* and counts the failure.
public sealed partial class OfferWriteShadowPostgreSqlTests
{
    private const string SecondBarcode = "8690000000788";

    // A second Trendyol offer of the seed's connection: 5 confirmed for its barcode, marks current, projection 3.
    private async Task<(Guid VariantId, Guid OfferId)> AddOfferAsync(Seeded seed)
    {
        var now = fixture.Now;
        var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ProductId = seed.ProductId, Sku = "OWS-2", SkuNormalized = "OWS-2", Barcode = SecondBarcode, BarcodeNormalized = SecondBarcode, OptionSignature = "Beden=L", CreatedAt = now, UpdatedAt = now };
        var offer = new ChannelOffer
        {
            Id = Guid.CreateVersion7(),
            TenantId = seed.TenantId,
            ConnectionId = seed.ConnectionId,
            VariantId = variant.Id,
            ListPrice = 150m,
            SalePrice = 120m,
            Currency = "TRY",
            VatRate = 20m,
            VatInclusion = "INCLUDED",
            RoundingMode = "HALF_EVEN",
            Status = "ACTIVE",
            LastSentCode = SecondBarcode,
            LastSentQuantity = 5m,
            LastSentSalePrice = 120m,
            LastSentListPrice = 150m,
            LastSentAt = now,
            LastStockProjectionVersion = 3
        };
        offer.LastPriceHash = PriceInventoryComposer.CurrentPriceHash("TRENDYOL", offer);
        await using var db = fixture.CreateContext();
        db.ProductVariants.Add(variant);
        db.InventoryItems.Add(new InventoryItem { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 5m, Available = 5m, ProjectionVersion = 3 });
        db.ChannelOffers.Add(offer);
        db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, VariantId = variant.Id, ExternalId = SecondBarcode, ExternalBarcode = SecondBarcode, Version = 1 });
        await db.SaveChangesAsync();
        return (variant.Id, offer.Id);
    }

    // The SUBMIT rebuild as PriceStockService.RebuildAsync makes it for an automatic job (no decision observations), with the job's
    // choices replayed or, as before the review, without them.
    private async Task<ServiceResult<PriceInventoryDraft>> RebuildAsync(Seeded seed, IReadOnlyList<OfferModelChoice>? replay)
    {
        using var scope = OfferWriteShadow.Use(Accepting(Both));
        await using var db = fixture.CreateContext();
        return await new PriceInventoryComposer(db, new OfferWriteObservations().ForRebuild()).BuildAsync(seed.TenantId, seed.ConnectionId, new() { Automatic = true, ReplayModelChoices = replay }, CancellationToken.None);
    }

    private static readonly string Both = $"{OfferWriteDecision.ValueAlreadyConfirmed},{OfferWriteDecision.InFlightCarriesValue}";

    // A two-offer scan: the first offer's confirmed price is left out (VALUE_ALREADY_CONFIRMED), the second offer's stock went 5 -> 6.
    // The queued request is the second offer's line alone; the replayed rebuild is that very request, a legacy rebuild is not.
    [PostgreSqlFact]
    public async Task ASubmitRebuildReplaysASkippedOfferBesideAStockLine()
    {
        var seed = await SeedAsync(available: 5m);
        await ConfirmModelAsync(seed);
        var (secondVariant, secondOffer) = await AddOfferAsync(seed);
        await using (var db = fixture.CreateContext())
        {
            await db.ChannelOffers.Where(x => x.Id == seed.OfferId).ExecuteUpdateAsync(set => set.SetProperty(x => x.LastPriceHash, (string?)null));
            await db.InventoryItems.Where(x => x.VariantId == secondVariant).ExecuteUpdateAsync(set => set.SetProperty(x => x.Available, 6m).SetProperty(x => x.OnHand, 6m).SetProperty(x => x.ProjectionVersion, 4L));
        }

        var decided = await BuildWithAsync(seed, Both);
        var queued = decided.Draft.Value!;
        Assert.Equal(1L, decided.Accepted);
        var line = Assert.Single(queued.Lines);
        Assert.Equal((secondOffer, 6m), (line.OfferId, line.Quantity));
        var choice = Assert.Single(queued.ModelChoices!);
        Assert.Equal((seed.OfferId, true), (choice.OfferId, choice.SkippedPrice));

        var replayed = await RebuildAsync(seed, queued.ModelChoices);
        Assert.Equal(queued.PayloadHash, replayed.Value!.PayloadHash);
        var legacy = await RebuildAsync(seed, null);
        Assert.NotEqual(queued.PayloadHash, legacy.Value!.PayloadHash);
        Assert.Equal(2, legacy.Value.Lines.Count);
        // The skipped offer is not settled by the replay either: its price mark stays due.
        await using (var db = fixture.CreateContext())
            Assert.Null(await db.ChannelOffers.AsNoTracking().Where(x => x.Id == seed.OfferId).Select(x => x.LastPriceHash).SingleAsync());
    }

    // A stock send ended UNKNOWN; the marks say "sent" (legacy settles). The model sends the stock again (the owner's rule); the replayed
    // rebuild carries it, a legacy rebuild has nothing to send. Past the retry bound (three UNKNOWN answers today) it waits.
    [PostgreSqlFact]
    public async Task AStockInDoubtGoesAgainAndItsSubmitRebuildCarriesItWithinTheRetryBound()
    {
        var seed = await SeedAsync(available: 5m);
        await ConfirmModelAsync(seed);
        await using (var db = fixture.CreateContext())
            await db.OfferWriteStates.Where(x => x.OfferId == seed.OfferId).ExecuteUpdateAsync(set => set.SetProperty(x => x.StockConfirmedState, OfferConfirmedStates.Unknown));

        var decided = await BuildWithAsync(seed, Both);
        var queued = decided.Draft.Value!;
        var line = Assert.Single(queued.Lines);
        Assert.Equal((5m, false), (line.Quantity, line.QuantityOmitted));
        Assert.True(Assert.Single(queued.ModelChoices!).Stock);
        Assert.Equal(queued.PayloadHash, (await RebuildAsync(seed, queued.ModelChoices)).Value!.PayloadHash);
        Assert.Equal("NO_EXTERNAL_CHANGES", (await RebuildAsync(seed, null)).Error?.Code);

        await using (var db = fixture.CreateContext())
        {
            for (var i = 0; i <= OfferWriteModelDecider.MaxUncertainRetries; i++)
                db.PriceStockSendLogs.Add(new PriceStockSendLog
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = seed.TenantId,
                    ConnectionId = seed.ConnectionId,
                    PlatformCode = "TRENDYOL",
                    JobId = Guid.CreateVersion7(),
                    VariantId = seed.VariantId,
                    OfferId = seed.OfferId,
                    Barcode = Barcode,
                    NewQuantity = 5m,
                    Currency = "TRY",
                    Trigger = "test",
                    Result = PriceStockSendResults.Unknown,
                    CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-10 * (i + 1))
                });
            await db.SaveChangesAsync();
        }
        Assert.Equal("NO_EXTERNAL_CHANGES", (await BuildWithAsync(seed, Both)).Draft.Error?.Code);
    }

    // A reader of "sent" (OfferConfirmedReader) whose model read fails: no rows (every offer on LastSent*), the failure counted.
    [PostgreSqlFact]
    public async Task AReaderWhoseModelReadFailsUsesLastSentAndCountsIt()
    {
        var seed = await SeedAsync(available: 5m);
        await ConfirmModelAsync(seed);
        var failing = new OfferWriteShadow(true, null, TimeSpan.FromMilliseconds(500)) { Mirror = true, ConnectionFactory = _ => throw new InvalidOperationException("model down") };
        using (OfferWriteShadow.Use(failing))
        {
            await using var db = fixture.CreateContext();
            Assert.Empty(await OfferConfirmedReader.RowsAsync(db, seed.TenantId, [seed.OfferId], CancellationToken.None));
        }
        Assert.Equal((1L, 0L), (failing.ConfirmedReadFailures, failing.DecisionReadFailures));
        using (OfferWriteShadow.Use(new OfferWriteShadow(true, null, TimeSpan.FromSeconds(10)) { Mirror = true }))
        {
            await using var db = fixture.CreateContext();
            Assert.Equal(seed.OfferId, Assert.Single(await OfferConfirmedReader.RowsAsync(db, seed.TenantId, [seed.OfferId], CancellationToken.None)).Key);
        }
    }
}
