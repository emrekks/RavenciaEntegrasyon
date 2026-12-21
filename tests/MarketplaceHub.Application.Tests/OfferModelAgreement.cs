using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Application.Tests;

// Whether the offer write model's confirmed values agree with the pipeline's own record (LastSent* on channel_offers), lane by
// lane, over one tenant's ACTIVE offers. Until the ARC-001 exit (20 Dec 2026) production measured this itself; the two checks
// stay here for the goldens and the model's tests:
// - every lane (the hourly mirror scan's two numbers): a lane is parted when nothing is in flight on it, the pipeline holds a value
//   for the offer's present address and the model confirms another value (or none); a price is its sale and its list price;
// - appliedOnly (the mirror's MIRROR_DIVERGED rows): only the lanes whose last answer the model folded was an applied one, held
//   against LastSent* value and address alike (a lane the marketplace refused as a repeat, or another writer's LastSent* on a lane
//   no answer applied, is left out as the rows left it out).
internal static class OfferModelAgreement
{
    private const string Applied = "APPLIED";

    public static async Task<(long Stock, long Price)> PartedLanesAsync(AppDbContext db, Guid tenantId, bool appliedOnly = false)
    {
        var lanes = await (from state in db.OfferWriteStates.AsNoTracking()
                           join offer in db.ChannelOffers.AsNoTracking() on new { state.TenantId, Id = state.OfferId } equals new { offer.TenantId, offer.Id }
                           where state.TenantId == tenantId && offer.Status == "ACTIVE"
                           select new
                           {
                               state.Code,
                               state.StockMode,
                               state.StockInFlightJobId,
                               state.StockConfirmed,
                               state.StockConfirmedCode,
                               state.StockLastResult,
                               state.PriceInFlightJobId,
                               state.PriceConfirmedSale,
                               state.PriceConfirmedList,
                               state.PriceConfirmedCode,
                               state.PriceLastResult,
                               offer.LastSentCode,
                               offer.LastSentQuantity,
                               offer.LastSentSalePrice,
                               offer.LastSentListPrice
                           }).ToListAsync();
        if (appliedOnly)
            return (lanes.Count(x => x.StockLastResult == Applied && !(x.StockConfirmed == x.LastSentQuantity && x.StockConfirmedCode == x.LastSentCode)),
                lanes.Count(x => x.PriceLastResult == Applied && !(x.PriceConfirmedSale == x.LastSentSalePrice && x.PriceConfirmedList == (x.LastSentListPrice ?? x.LastSentSalePrice)
                    && x.PriceConfirmedCode == x.LastSentCode)));
        // The pipeline's value is for the model's address (SQL's "=": two missing codes are no address).
        var sameAddress = lanes.Where(x => x.Code is not null && x.LastSentCode == x.Code).ToList();
        long stock = sameAddress.Count(x => x.StockInFlightJobId is null && x.StockMode == OfferLaneModes.Send && x.LastSentQuantity is not null && x.StockConfirmed != x.LastSentQuantity);
        long price = sameAddress.Count(x => x.PriceInFlightJobId is null && x.StockMode != OfferLaneModes.Blocked && x.LastSentSalePrice is not null
            && (x.PriceConfirmedSale != x.LastSentSalePrice || x.PriceConfirmedList != (x.LastSentListPrice ?? x.LastSentSalePrice)));
        return (stock, price);
    }
}
