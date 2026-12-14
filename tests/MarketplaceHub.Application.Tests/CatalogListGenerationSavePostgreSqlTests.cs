using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-002 (CatalogListGenerationBump): the product list's rule-check generation (CatalogListGenerations, an in-process counter per
// tenant) as real saves leave it, step by step: which saves move it, by how much, and what EF's write sees. The counts are literal
// and were recorded on the code before the rule's door was guarded: the rule may move beside its door, when and how often it moves
// may not change.
[Collection("postgres-integration")]
public sealed class CatalogListGenerationSavePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    // The generations of the watched tenants at each moment EF writes rows (after the steps before the write, before those after it).
    private sealed class AtWrite(params Guid[] tenants) : SaveChangesInterceptor
    {
        public List<long[]> Seen { get; } = [];

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Seen.Add([.. tenants.Select(CatalogListGenerations.Of)]);
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private Tenant NewTenant(string code) => new()
    {
        Id = Guid.CreateVersion7(),
        Code = $"{code}-{Guid.NewGuid():N}",
        DisplayName = code,
        Status = RecordStatus.Active,
        Timezone = "Europe/Istanbul",
        CreatedAt = fixture.Now,
        UpdatedAt = fixture.Now,
        Version = 1
    };

    private Product NewCard(Guid tenantId, string title) => new() { Id = Guid.CreateVersion7(), TenantId = tenantId, Title = title, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };

    private ProductVariant NewVariant(Product card, string sku) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = card.TenantId,
        ProductId = card.Id,
        Sku = sku,
        SkuNormalized = CatalogKeyNormalizer.Key(sku),
        Barcode = sku,
        ModelCode = "GEN-1",
        OptionSignature = sku,
        CreatedAt = fixture.Now,
        UpdatedAt = fixture.Now,
        Version = 1
    };

    [PostgreSqlFact]
    public async Task The_saves_of_cards_and_variants_move_their_tenants_generation_as_recorded()
    {
        var a = NewTenant("gen-a");
        var b = NewTenant("gen-b");
        var watch = new AtWrite(a.Id, b.Id);
        var steps = new List<string>();
        var writes = 0;
        // "<step>: <n> write(s) saw [A, B] / after [A, B]": what EF's writes of the step saw (each) and what the step left.
        void Record(string step)
        {
            var seen = watch.Seen.Skip(writes).Select(x => $"[{string.Join(", ", x)}]").ToList();
            writes = watch.Seen.Count;
            steps.Add($"{step}: {seen.Count} write(s) saw {string.Join(" ", seen)} / after [{CatalogListGenerations.Of(a.Id)}, {CatalogListGenerations.Of(b.Id)}]");
        }

        await using (var db = fixture.CreateContextWith(watch))
        {
            db.Tenants.AddRange(a, b);
            await db.SaveChangesAsync();
        }
        Record("tenants");

        var card = NewCard(a.Id, "Generation Card");
        var first = NewVariant(card, "GEN-1-S");
        var second = NewVariant(card, "GEN-1-M");
        await using (var db = fixture.CreateContextWith(watch))
        {
            db.Products.Add(card);
            db.ProductVariants.AddRange(first, second);
            await db.SaveChangesAsync();
        }
        Record("new card of A with two variants");

        await using (var db = fixture.CreateContextWith(watch))
        {
            (await db.ProductVariants.SingleAsync(x => x.Id == first.Id)).Barcode = "GEN-1-S-NEW";
            await db.SaveChangesAsync();
        }
        Record("variant of A changed alone");

        var cardB = NewCard(b.Id, "Generation Card B");
        await using (var db = fixture.CreateContextWith(watch))
        {
            db.Products.Add(cardB);
            db.ProductVariants.Add(NewVariant(cardB, "GEN-B-S"));
            (await db.Products.SingleAsync(x => x.Id == card.Id)).UpdatedAt = fixture.Now.AddMinutes(1);
            await db.SaveChangesAsync();
        }
        Record("new card of B and a changed card of A");

        await using (var db = fixture.CreateContextWith(watch))
        {
            _ = await db.Products.SingleAsync(x => x.Id == card.Id);
            (await db.Tenants.SingleAsync(x => x.Id == a.Id)).DisplayName = "gen-a renamed";
            await db.SaveChangesAsync();
        }
        Record("card loaded unchanged, tenant renamed");

        await using (var db = fixture.CreateContextWith(watch))
        {
            db.ProductVariants.Remove(await db.ProductVariants.SingleAsync(x => x.Id == second.Id));
            await db.SaveChangesAsync();
        }
        Record("variant of A deleted");

        await using (var db = fixture.CreateContextWith(watch))
        {
            var duplicate = NewVariant(card, "GEN-1-S");
            duplicate.Barcode = "GEN-1-S-DUP";
            db.ProductVariants.Add(duplicate);
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }
        Record("variant of A with a taken SKU (the write fails)");

        Assert.Equal(
        [
            // No card in the save: nothing moves.
            "tenants: 1 write(s) saw [0, 0] / after [0, 0]",
            // Once before the write (the write sees it), once after it, and once more when the save links the new card to its model
            // (ProductModelLinks writes the links and moves the tenant's generation itself).
            "new card of A with two variants: 1 write(s) saw [1, 0] / after [3, 0]",
            "variant of A changed alone: 1 write(s) saw [4, 0] / after [5, 0]",
            // Each tenant once per step, however many of its rows the save holds; B's new card is linked to its model too.
            "new card of B and a changed card of A: 1 write(s) saw [6, 1] / after [7, 3]",
            "card loaded unchanged, tenant renamed: 1 write(s) saw [7, 3] / after [7, 3]",
            "variant of A deleted: 1 write(s) saw [8, 3] / after [10, 3]",
            // The step before the write has moved it; the steps after the write never run.
            "variant of A with a taken SKU (the write fails): 1 write(s) saw [11, 3] / after [11, 3]",
        ], steps);
    }
}
