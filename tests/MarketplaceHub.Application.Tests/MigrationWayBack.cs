using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Application.Tests;

// A test that migrates the shared database down passes MakeChannelOfferVatNullable, whose way back stops on an offer of unknown VAT.
// Other tests leave such offers behind, so every such test fills them first.
internal static class MigrationWayBack
{
    public static async Task FillUnknownOfferVatAsync(PostgreSqlTenantIsolationFixture fixture)
    {
        await using var db = fixture.CreateContext();
        await db.ChannelOffers.Where(x => x.VatRate == null).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.VatRate, 10m));
    }
}
