using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// ProductEditorReadService and ProductEditorSaveService built on their own (K8), not through CatalogService.
public sealed partial class ProductEditorCharacterizationPostgreSqlTests
{
    // The read side answers every card's editor view as the facade does; the save side creates, saves, refuses, edits a
    // price and a listing profile over the DbContext, clock and delete service it was given, and answers a save with the
    // view of the read side it was given.
    [PostgreSqlFact]
    public async Task TheEditorClassesWorkOnTheirOwn()
    {
        Assert.NotNull(fixture);
        var w = await EditorWorld.CreateAsync();
        await w.Seed();
        await using var db = w.Context();
        var reads = new ProductEditorReadService(db, new ProductViewBuilder(db));
        var saves = new ProductEditorSaveService(db, new FrozenClock(Now.AddHours(1)), new ProductDeleteService(db, TimeProvider.System), reads);

        foreach (var alias in new[] { "A", "B", "C", "S" })
        {
            await using var facadeDb = w.Context();
            var facade = await w.Service(facadeDb).GetProductAsync(w.TenantId, w.IdOf(alias), CancellationToken.None);
            var own = await reads.GetProductAsync(w.TenantId, w.IdOf(alias), CancellationToken.None);
            Assert.Equal(JsonSerializer.Serialize(facade.Value), JsonSerializer.Serialize(own.Value));
        }
        Assert.Equal(404, (await reads.GetProductAsync(w.TenantId, w.OtherTenantCard, CancellationToken.None)).Error?.Status);

        var row = new CreateVariantCommand("DIR-M", "BC-DIR-M", "DIR", new Dictionary<string, string> { ["Renk"] = "Mor", ["Beden"] = "M" }, Desi: 1m, CostPrice: 10m, DefaultListPrice: 120m, DefaultSalePrice: 100m, OnHand: 2m);
        var created = await saves.CreateProductAsync(w.TenantId, new("Direkt Mor", "Açıklama", w.Brand, w.Category, [row], Status: "ACTIVE", DefaultListPrice: 120m, DefaultSalePrice: 100m,
            WarrantyMonths: 6, VatRate: 10m, VatInclusion: "INCLUDED", DeliveryDays: 2), CancellationToken.None, null, "direct-create");
        Assert.True(created.Succeeded, created.Error?.Message);
        var card = created.Value!;
        Assert.Equal(Now.AddHours(1), card.UpdatedAt);

        var both = await saves.UpdateProductAsync(w.TenantId, card.Id, card.Version, new(card.Title, card.Description, card.BrandId, card.CategoryId, WarrantyMonths: 3, ClearWarrantyMonths: true), CancellationToken.None);
        Assert.Equal((422, ProductEditorRules.WarrantyClearConflictMessage), (both.Error?.Status, both.Error?.Message));
        var stale = await saves.UpdateProductAsync(w.TenantId, card.Id, card.Version + 5, new(card.Title, card.Description, card.BrandId, card.CategoryId), CancellationToken.None);
        Assert.Equal(412, stale.Error?.Status);
        var saved = await saves.UpdateProductAsync(w.TenantId, card.Id, card.Version, new(card.Title + " 2", "Yeni", card.BrandId, card.CategoryId, Status: "ACTIVE"), CancellationToken.None, null, "direct-save");
        Assert.True(saved.Succeeded, saved.Error?.Message);
        db.ChangeTracker.Clear();
        Assert.Equal(JsonSerializer.Serialize((await reads.GetProductAsync(w.TenantId, card.Id, CancellationToken.None)).Value), JsonSerializer.Serialize(saved.Value));
        Assert.Equal(("Direkt Mor 2", "Yeni", card.Version + 1), (saved.Value!.Title, saved.Value.Description, saved.Value.Version));

        var variant = saved.Value.Variants.Single();
        var price = await saves.UpdateVariantDefaultPricesAsync(w.TenantId, Guid.Empty, variant.Id, variant.Version, new(150m, 125m), "direct-price", CancellationToken.None);
        Assert.Equal((150m, 125m, variant.Version + 1), (price.Value!.DefaultListPrice, price.Value.DefaultSalePrice, price.Value.Version));

        var profile = await saves.UpsertListingProfileAsync(w.TenantId, card.Id, w.Connection, null, new(" Başlık ", null, null, null, 2, true), CancellationToken.None);
        Assert.True(profile.Succeeded, profile.Error?.Message);
        var readBack = await reads.GetListingProfileAsync(w.TenantId, card.Id, w.Connection, CancellationToken.None);
        Assert.Equal(JsonSerializer.Serialize(profile.Value), JsonSerializer.Serialize(readBack.Value));
        Assert.Equal("Başlık", readBack.Value!.TitleOverride);

        Assert.Equal(ProductEditorRules.ModelCodeMixedCode, ProductEditorRules.MixedModelCodes<ProductView>(["ABC", "abc-x"])?.Error?.Code);
        Assert.Null(ProductEditorRules.MixedModelCodes<ProductView>(["ABC", " abc ", null]));
    }
}
