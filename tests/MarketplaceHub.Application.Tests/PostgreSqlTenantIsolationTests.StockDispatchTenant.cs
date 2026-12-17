using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Live 15-17 Dec 2026, the tenant filter shadow's last two unknown pairs: a stock dispatch read its own job row by id alone
// (StockDispatchOrigin.ReadAsync) and the stock resend preview joined a card's brand by id alone. Both now carry the tenant
// condition; for the tenant's own rows the answers are what they were, and another tenant's job id reads nothing.
public sealed partial class PostgreSqlTenantIsolationTests
{
    [PostgreSqlFact]
    public async Task StockDispatchOrigin_ReadsTheTenantsOwnJobAsBefore_AndNothingOfAForeignJobId()
    {
        var tenant = NewTenant("dispatch-origin");
        var other = NewTenant("dispatch-origin-other");
        var raised = NewJob(tenant.Id);
        raised.Priority = JobPriorityPolicy.ForStockSend(StockSendTier.Sale);
        raised.Stamped();
        var plain = NewJob(tenant.Id);
        plain.Priority = JobPriorityPolicy.ForStockSend(StockSendTier.PriceOrIncrease);
        plain.Stamped();
        var foreign = NewJob(other.Id);
        foreign.Priority = JobPriorityPolicy.ForStockSend(StockSendTier.Sale);
        foreign.Stamped();
        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.AddRange(tenant, other);
            setup.IntegrationJobs.AddRange(raised, plain, foreign);
            await setup.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        var polled = Guid.CreateVersion7();
        var lowered = await StockDispatchOrigin.ReadAsync(db, tenant.Id, StockProjectionOutboxPolicy.SupersededSourcePrefix + polled.ToString("N"), raised.Id, CancellationToken.None);
        Assert.NotNull(lowered);
        Assert.Equal(StockSendTier.Sale, lowered.Tier);
        Assert.Equal(polled, lowered.FollowUp?.PolledJobId);
        var ordinary = await StockDispatchOrigin.ReadAsync(db, tenant.Id, null, plain.Id, CancellationToken.None);
        Assert.NotNull(ordinary);
        Assert.Equal(StockSendTier.PriceOrIncrease, ordinary.Tier);
        Assert.Null(ordinary.FollowUp);
        Assert.Null(await StockDispatchOrigin.ReadAsync(db, tenant.Id, null, foreign.Id, CancellationToken.None));
    }

    [PostgreSqlFact]
    public async Task StockResendCards_NameTheTenantsOwnBrand_AndACardWithoutABrand()
    {
        var tenant = NewTenant("resend-cards");
        var now = fixture.Now;
        var brand = new Brand { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Name = "Kendi Marka", NormalizedName = "KENDI MARKA", IsActive = true, CreatedAt = now, UpdatedAt = now };
        Product Card(Guid? brandId, ProductStatus status) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Kazak", Description = "", BrandId = brandId, Status = status, CreatedAt = now, UpdatedAt = now, Version = 1 };
        var branded = Card(brand.Id, ProductStatus.Active);
        var unbranded = Card(null, ProductStatus.Archived);
        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.Add(tenant);
            setup.Brands.Add(brand);
            setup.Products.AddRange(branded, unbranded);
            await setup.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        var cards = await StockResendCard.Query(db, tenant.Id, [branded.Id, unbranded.Id]).ToDictionaryAsync(x => x.Id);
        Assert.Equal(new StockResendCard(branded.Id, "Kazak", brand.Id, "Kendi Marka", ProductStatus.Active), cards[branded.Id]);
        Assert.Equal(new StockResendCard(unbranded.Id, "Kazak", null, null, ProductStatus.Archived), cards[unbranded.Id]);
        Assert.Empty(await StockResendCard.Query(db, Guid.CreateVersion7(), [branded.Id]).ToListAsync());
    }
}
