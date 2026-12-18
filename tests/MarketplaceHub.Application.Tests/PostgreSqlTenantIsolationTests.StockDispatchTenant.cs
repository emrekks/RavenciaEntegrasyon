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

    // A late answer's correction takes the sale's place only for the tenant's own order rows after its own stale send
    // (StockDecreaseFirst.SoldSinceAsync): another tenant's sale, or another tenant's job id, makes nothing a sale.
    [PostgreSqlFact]
    public async Task SoldSince_CountsOnlyTheTenantsOwnOrderRowsAfterItsOwnSend()
    {
        var tenant = NewTenant("sold-since");
        var other = NewTenant("sold-since-other");
        var now = fixture.Now;
        (Product Card, ProductVariant Variant, InventoryItem Item) Stock(Tenant owner, string sku)
        {
            var card = new Product { Id = Guid.CreateVersion7(), TenantId = owner.Id, Title = "Kazak", Description = "", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now, Version = 1 };
            var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = owner.Id, ProductId = card.Id, Sku = sku, SkuNormalized = sku, ModelCode = sku, OptionSignature = "Beden=S", CreatedAt = now, UpdatedAt = now, Version = 1 };
            var item = new InventoryItem { Id = Guid.CreateVersion7(), TenantId = owner.Id, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 4m, Available = 4m, ProjectionVersion = 2, Version = 1 };
            return (card, variant, item);
        }
        StockLedgerEntry Sold(Tenant owner, InventoryItem item, DateTimeOffset at)
        {
            var key = $"order-stock-received:{Guid.NewGuid():N}";
            return new StockLedgerEntry
            {
                Id = Guid.CreateVersion7(),
                TenantId = owner.Id,
                InventoryItemId = item.Id,
                MovementType = ProductActivityTypes.OrderReceived,
                QuantityDelta = -1m,
                SourceType = OrderInventoryStockPolicy.OrderLineSourceType,
                SourceId = "line-1",
                SourceEventId = key,
                IdempotencyKey = key,
                OccurredAt = at,
                RecordedAt = at,
                CorrelationId = "order:test"
            };
        }
        var own = Stock(tenant, "SOLD-OWN");
        var foreign = Stock(other, "SOLD-FOREIGN");
        var polled = NewJob(tenant.Id);
        polled.CreatedAt = now.AddMinutes(-10);
        var foreignPolled = NewJob(other.Id);
        foreignPolled.CreatedAt = now.AddMinutes(-10);
        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.AddRange(tenant, other);
            setup.Products.AddRange(own.Card, foreign.Card);
            setup.ProductVariants.AddRange(own.Variant, foreign.Variant);
            setup.InventoryItems.AddRange(own.Item, foreign.Item);
            setup.IntegrationJobs.AddRange(polled, foreignPolled);
            setup.StockLedgerEntries.Add(Sold(other, foreign.Item, now.AddMinutes(-5)));
            await setup.SaveChangesAsync();
        }

        await using (var db = fixture.CreateContext())
        {
            Assert.Empty(await StockDecreaseFirst.SoldSinceAsync(db, tenant.Id, polled.Id, [own.Variant.Id, foreign.Variant.Id], CancellationToken.None));
            Assert.Empty(await StockDecreaseFirst.SoldSinceAsync(db, tenant.Id, foreignPolled.Id, [own.Variant.Id, foreign.Variant.Id], CancellationToken.None));
        }
        await using (var setup = fixture.CreateContext())
        {
            setup.StockLedgerEntries.Add(Sold(tenant, own.Item, now.AddMinutes(-5)));
            await setup.SaveChangesAsync();
        }
        await using var check = fixture.CreateContext();
        Assert.Equal([own.Variant.Id], await StockDecreaseFirst.SoldSinceAsync(check, tenant.Id, polled.Id, [own.Variant.Id, foreign.Variant.Id], CancellationToken.None));
        Assert.Empty(await StockDecreaseFirst.SoldSinceAsync(check, tenant.Id, foreignPolled.Id, [own.Variant.Id], CancellationToken.None));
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
