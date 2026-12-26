using System.Data.Common;
using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// POST /products/views, the bulk publish window's product read (22 Dec 2026: 577 records were 577 GET /products/{id}, each building the
// whole model again): each card is what GET /products/{id} answers, put together from its own variants and its model's, and a model
// is read once however many of its cards are asked for.
[Collection("postgres-integration")]
public sealed class ProductViewsReadPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture, Xunit.Abstractions.ITestOutputHelper output) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private ProductEditorReadService Reader(AppDbContext db) => new(db, new ProductViewBuilder(db, fixture.TimeProvider));

    // As the web puts a card together (product-views.ts): its model's variants, the card's own first.
    private static ProductView Whole(ProductViewsAnswer answer, ProductView card)
    {
        var variants = answer.Items.Select(item => (item.Id, item.Variants)).Concat(answer.Siblings.Select(item => (Id: item.ProductId, item.Variants))).ToDictionary(item => item.Id, item => item.Variants);
        return card with { Variants = [.. card.FamilyProductIds!.SelectMany(id => variants[id].Select(variant => id == card.Id ? variant : variant with { Attributes = null }))] };
    }

    [PostgreSqlTheory]
    [InlineData("same", false)]
    [InlineData("same", true)]
    [InlineData("differs", false)]
    public async Task EachCardIsWhatTheEditorReads(string shape, bool leavesOneOut)
    {
        var seeded = await ModelComposerGoldenPostgreSqlTests.SeedAsync(fixture, shape);
        await using var db = fixture.CreateContext();
        // A variant's own attribute on every card: only the opened card's variants show it.
        foreach (var variant in await db.ProductVariants.Where(x => x.TenantId == seeded.Tenant.Id && x.SortOrder == 0).ToListAsync())
            db.ProductAttributeAssignments.Add(new ProductAttributeAssignment { Id = Guid.CreateVersion7(), TenantId = seeded.Tenant.Id, ProductId = variant.ProductId, VariantId = variant.Id, AttributeId = await db.AttributeDefinitions.Where(x => x.TenantId == seeded.Tenant.Id).Select(x => x.Id).FirstAsync(), TextValue = variant.Sku, Version = 1 });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var asked = seeded.Cards.Select(card => card.Id).Skip(leavesOneOut ? 1 : 0).ToList();

        var read = await Reader(db).ReadManyAsync(seeded.Tenant.Id, new([.. asked, Guid.CreateVersion7()]), CancellationToken.None);

        Assert.True(read.Succeeded, read.Error?.Message);
        Assert.Equal(asked, read.Value!.Items.Select(item => item.Id)); // the unknown card is left out
        Assert.Equal(leavesOneOut ? [seeded.Cards[0].Id] : [], read.Value.Siblings.Select(item => item.ProductId));
        foreach (var card in read.Value.Items)
        {
            Assert.All(card.Variants, variant => Assert.Equal(card.Id, variant.ProductId));
            var alone = (await Reader(db).GetProductAsync(seeded.Tenant.Id, card.Id, CancellationToken.None)).Value!;
            Assert.Contains(alone.Variants, variant => variant.Attributes is { Count: > 0 });
            Assert.Equal(JsonSerializer.Serialize(alone), JsonSerializer.Serialize(Whole(read.Value, card)));
        }
    }

    [PostgreSqlFact]
    public async Task AModelIsReadOnceHoweverManyOfItsCardsAreAsked()
    {
        var seeded = await ModelComposerGoldenPostgreSqlTests.SeedAsync(fixture, "same");
        var watch = new Statements();
        await using var db = fixture.CreateContextWith(watch);
        async Task<int> CountAsync(Func<Task> read) { var before = watch.Count; await read(); return watch.Count - before; }
        var ids = seeded.Cards.Select(card => card.Id).ToList();
        var apart = await CountAsync(async () => { foreach (var id in ids) await Reader(db).GetProductAsync(seeded.Tenant.Id, id, CancellationToken.None); });
        var one = await CountAsync(() => Reader(db).ReadManyAsync(seeded.Tenant.Id, new([ids[0]]), CancellationToken.None));
        var three = await CountAsync(() => Reader(db).ReadManyAsync(seeded.Tenant.Id, new(ids), CancellationToken.None));
        output.WriteLine($"{ids.Count} cards: {apart} statements apart, {three} together; one card {one}");
        // What a card still adds is what the model record says of it (its saved fields and attributes).
        Assert.InRange((three - one) / (ids.Count - 1d), 0, 5);
        Assert.True(three < apart / 2, $"{three} of {apart}");
    }

    [PostgreSqlFact]
    public async Task TooManyOrNoCardsAreRefused()
    {
        await using var db = fixture.CreateContext();
        Assert.Equal(422, (await Reader(db).ReadManyAsync(Guid.CreateVersion7(), new([]), CancellationToken.None)).Error?.Status);
        Assert.Equal(422, (await Reader(db).ReadManyAsync(Guid.CreateVersion7(), new([.. Enumerable.Range(0, PublicationReadinessPolicy.MaxProducts + 1).Select(_ => Guid.CreateVersion7())]), CancellationToken.None)).Error?.Status);
    }

    private sealed class Statements : DbCommandInterceptor
    {
        public int Count { get; private set; }
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Count++;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
