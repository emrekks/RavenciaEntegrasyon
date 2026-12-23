using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Reads that name a store or a brand, with the same data in a second store and a second tenant beside it.
public sealed partial class PostgreSqlTenantIsolationTests
{
    // A context as a signed-in request or a leased job of the tenant has it: the global tenant filter in the model (as live) or, with the
    // filter off, only the query's own conditions.
    private AppDbContext ContextOf(Guid tenantId, bool tenantFilter)
    {
        if (!tenantFilter) return fixture.CreateContext();
        var scope = new TenantQueryScope(enforced: true);
        scope.Use(tenantId);
        return new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(PostgreSqlTenantIsolationFixture.ConnectionString()).Options, fixture.TimeProvider, scope);
    }

    // Three stores hold a question under the same marketplace id: two of one tenant, one of another. Reading it again for one store
    // changes that store's row only, and a tenant that names another tenant's store reads nothing.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QuestionSync_ChangesOnlyTheReadStoresQuestion_AndRefusesAnotherTenantsStore(bool tenantFilter)
    {
        var tenant = NewTenant("question-two-stores");
        var otherTenant = NewTenant("question-other-tenant");
        var store = NewQuestionConnection(tenant);
        var secondStore = NewQuestionConnection(tenant);
        secondStore.ExternalStoreId = "seller-18";
        var foreignStore = NewQuestionConnection(otherTenant);
        PlatformConnection[] stores = [store, secondStore, foreignStore];
        var askedAt = DateTimeOffset.FromUnixTimeMilliseconds(fixture.Now.AddMinutes(-5).ToUnixTimeMilliseconds());
        RemoteMarketplaceQuestion Question(string text, DateTimeOffset at) => NewRemoteQuestion("WAITING_FOR_ANSWER", [new("Customer", text, at)], at) with { Text = text };

        async Task<QuestionSyncView> SyncAsync(Guid tenantId, Guid connectionId, RemoteMarketplaceQuestion remote)
        {
            await using var db = ContextOf(tenantId, tenantFilter);
            Assert.Equal(tenantFilter || PostgreSqlTenantIsolationFixture.TenantFilterOn, db.TenantFilterEnforced);
            var service = new MarketplaceQuestionService(db, new WaitingQuestionListPort(remote), fixture.TimeProvider, NullLogger<MarketplaceQuestionService>.Instance);
            return await service.SyncConnectionAsync(tenantId, connectionId, "PRODUCT", CancellationToken.None);
        }

        // Everything a store holds of its question: the row, the sync state and the events sent for its tenant.
        async Task<(Guid Id, string Text, string? History, long Version, long StateVersion, int TenantEvents)> StoredAsync(PlatformConnection of)
        {
            await using var db = fixture.CreateContext();
            var row = await db.MarketplaceQuestions.AsNoTracking().SingleAsync(x => x.TenantId == of.TenantId && x.ConnectionId == of.Id);
            var state = await db.MarketplaceQuestionSyncStates.AsNoTracking().SingleAsync(x => x.TenantId == of.TenantId && x.ConnectionId == of.Id);
            return (row.Id, row.QuestionText, row.HistoryJson, row.Version, state.Version, await db.IntegrationOutboxEvents.CountAsync(x => x.TenantId == of.TenantId));
        }

        try
        {
            await using (var seedDb = fixture.CreateContext())
            {
                seedDb.Tenants.AddRange(tenant, otherTenant);
                seedDb.PlatformConnections.AddRange(stores);
                seedDb.MarketplaceQuestionSyncStates.AddRange(stores.Select(x => new MarketplaceQuestionSyncState
                {
                    TenantId = x.TenantId,
                    ConnectionId = x.Id,
                    HistoryImported = true,
                    HistoryStartedAt = fixture.Now.AddYears(-1),
                    ProgressStatus = "IDLE",
                    LastSuccessAt = fixture.Now.AddMinutes(-1),
                    Version = 1
                }));
                await seedDb.SaveChangesAsync();
            }
            for (var i = 0; i < stores.Length; i++)
            {
                var sync = await SyncAsync(stores[i].TenantId, stores[i].Id, Question($"Mağaza {i} sorusu", askedAt));
                Assert.Equal((null, 1), (sync.Error, sync.Added));
            }
            Assert.Equal(["Mağaza 0 sorusu", "Mağaza 1 sorusu", "Mağaza 2 sorusu"],
                new[] { (await StoredAsync(store)).Text, (await StoredAsync(secondStore)).Text, (await StoredAsync(foreignStore)).Text });

            var own = await StoredAsync(store);
            var second = await StoredAsync(secondStore);
            var foreign = await StoredAsync(foreignStore);
            var changed = await SyncAsync(tenant.Id, store.Id, Question("Değişen soru", askedAt.AddMinutes(1)));
            Assert.Equal((null, 0, 1), (changed.Error, changed.Added, changed.Updated));
            var ownAfter = await StoredAsync(store);
            Assert.Equal((own.Id, "Değişen soru"), (ownAfter.Id, ownAfter.Text));
            Assert.True(ownAfter.Version > own.Version);
            // The tenant's other store shares its tenant's events, so only its own rows are compared.
            Assert.Equal(second with { TenantEvents = 0 }, await StoredAsync(secondStore) with { TenantEvents = 0 });
            Assert.Equal(foreign, await StoredAsync(foreignStore));

            var refused = await SyncAsync(otherTenant.Id, store.Id, Question("Öbür kiracının okuması", askedAt.AddMinutes(2)));
            Assert.Equal((0, 0, "Pazaryeri bağlantısı bulunamadı."), (refused.Added, refused.Updated, refused.Error));
            Assert.Equal(ownAfter, await StoredAsync(store));
            Assert.Equal(foreign, await StoredAsync(foreignStore));
        }
        finally
        {
            await DeleteQuestionSyncTestTenantAsync(tenant.Id);
            await DeleteQuestionSyncTestTenantAsync(otherTenant.Id);
        }
    }

    // The join to the brand carries the card's tenant: a card that names another tenant's brand (the foreign key refuses such a row, so it
    // is written here with the keys off, in a transaction that is rolled back) shows no brand name, never the other tenant's.
    [PostgreSqlFact]
    public async Task StockResendCards_NeverNameAnotherTenantsBrand()
    {
        var tenant = NewTenant("resend-brand-own");
        var otherTenant = NewTenant("resend-brand-foreign");
        var now = fixture.Now;
        var foreignBrand = new Brand { Id = Guid.CreateVersion7(), TenantId = otherTenant.Id, Name = "Öbür Kiracının Markası", NormalizedName = "ÖBÜR KİRACININ MARKASI", IsActive = true, CreatedAt = now, UpdatedAt = now };
        Product Card(Guid tenantId) => new() { Id = Guid.CreateVersion7(), TenantId = tenantId, Title = "Kazak", Description = "", BrandId = foreignBrand.Id, Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now, Version = 1 };
        var card = Card(tenant.Id);
        var foreignCard = Card(otherTenant.Id);

        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("SET LOCAL session_replication_role = replica");
        db.Tenants.AddRange(tenant, otherTenant);
        db.Brands.Add(foreignBrand);
        db.Products.AddRange(card, foreignCard);
        await db.SaveChangesAsync();

        Assert.Equal(new StockResendCard(card.Id, "Kazak", foreignBrand.Id, null, ProductStatus.Active),
            Assert.Single(await StockResendCard.Query(db, tenant.Id, [card.Id, foreignCard.Id]).ToListAsync()));
        Assert.Equal(new StockResendCard(foreignCard.Id, "Kazak", foreignBrand.Id, foreignBrand.Name, ProductStatus.Active),
            Assert.Single(await StockResendCard.Query(db, otherTenant.Id, [card.Id, foreignCard.Id]).ToListAsync()));
    }
}
