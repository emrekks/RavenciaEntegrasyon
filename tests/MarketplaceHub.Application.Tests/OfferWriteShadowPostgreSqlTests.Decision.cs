using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Offer write model F2, first slice: the no-code rule with Trendyol deciding from the model, through the real composer.
public sealed partial class OfferWriteShadowPostgreSqlTests
{
    // Review of 14 Dec 2026 (O2): an offer whose code is empty is neither sent nor settled; its marks stay due, so the build
    // after its code arrives sends it (a settle would have marked it sent at values never sent, and it would wait for a change).
    [PostgreSqlFact]
    public async Task AnOfferWithoutACodeIsNotSettledAndGoesOnceItsCodeArrives()
    {
        var seed = await SeedAsync(available: 4m, lastSentQuantity: null, marksCurrent: false);
        await SetLinkBarcodeAsync(seed, "");
        var deciding = new OfferWriteModel(true, null, TimeSpan.FromSeconds(10)) { Mirror = true, DecideFrom = new HashSet<string>(StringComparer.Ordinal) { "TRENDYOL" } };
        using var scope = PostgreSqlTenantIsolationFixture.UseService(deciding);

        var withoutCode = await BuildAutomaticAsync(seed);
        Assert.False(withoutCode.Succeeded && withoutCode.Value!.Lines.Count > 0, "no line without a code");
        Assert.Equal(1L, deciding.DecisionNoCode);
        await using (var db = fixture.CreateContext())
        {
            var offer = await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.Id == seed.OfferId);
            Assert.Equal(((long?)null, (string?)null, (string?)null), (offer.LastStockProjectionVersion, offer.LastPriceHash, offer.LastSentCode));
        }

        await SetLinkBarcodeAsync(seed, Barcode);
        var withCode = await BuildAutomaticAsync(seed);
        Assert.True(withCode.Succeeded, withCode.Error?.Code);
        var line = Assert.Single(withCode.Value!.Lines);
        Assert.Equal((Barcode, 4m, false), (line.Barcode, line.Quantity, line.QuantityOmitted));
    }

    private async Task SetLinkBarcodeAsync(Seeded seed, string barcode)
    {
        await using var db = fixture.CreateContext();
        await db.MarketplaceVariantLinks.Where(x => x.TenantId == seed.TenantId && x.VariantId == seed.VariantId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ExternalBarcode, barcode));
    }

    private async Task<ServiceResult<PriceInventoryDraft>> BuildAutomaticAsync(Seeded seed)
    {
        await using var db = fixture.CreateContext();
        return await new PriceInventoryComposer(db, new OfferWriteObservations()).BuildAsync(seed.TenantId, seed.ConnectionId, new() { Automatic = true }, CancellationToken.None);
    }
}
