using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// KATALOG-14 D5 step B2b: the copy columns of the model fields are never written (the switch that wrote them,
// Catalog:MirrorModelFields, was removed on 29 Nov 2026): the owner's writers compare against the model (a value equal to
// a stale copy but not to the model is written), no copy column is written, and the colours' marketplace links are still
// marked for the edits.
[Collection("postgres-integration")]
public sealed class ModelFieldCopiesPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private CatalogService Service(AppDbContext db) => CatalogServiceGraph.Create(db, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider, new MemoryCache(new MemoryCacheOptions()));

    // The cards' and variants' old copy columns (not mapped since KATALOG-14 D5 step C, still in the database), read raw.
    private static Task<string> CopiesAsync(AppDbContext db, Guid tenantId) =>
        db.Database.SqlQuery<string>($"""
            SELECT json_build_object(
                'Cards', coalesce((SELECT json_agg(json_build_object('Id', p."Id", 'Description', p."Description", 'VatRate', p."VatRate", 'VatInclusion', p."VatInclusion",
                    'CategoryId', p."CategoryId", 'WarrantyMonths', p."WarrantyMonths", 'DeliveryDays', p."DeliveryDays") ORDER BY p."Id") FROM catalog.products p WHERE p."TenantId" = {tenantId}), '[]'::json),
                'Variants', coalesce((SELECT json_agg(json_build_object('Id', v."Id", 'Desi', v."Desi") ORDER BY v."Id") FROM catalog.product_variants v WHERE v."TenantId" = {tenantId}), '[]'::json))::text AS "Value"
            """).SingleAsync();

    // The lost edit: every copy says 20 % excluded while the model says 10 % included. The owner sets 20 % on one colour
    // (the editor, then the products file, then Toplu Değer Ata on another model value): the model takes it although the
    // value equals the stale copy. Before the rebase the writers compared with the copy, saw no change and wrote nothing.
    [PostgreSqlFact]
    public async Task AValueEqualToAStaleCopyButNotToTheModel_IsWritten()
    {
        var seeded = await ModelComposerGoldenPostgreSqlTests.SeedAsync(fixture, "same");
        await using var db = fixture.CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE catalog.products SET "VatRate" = 20, "VatInclusion" = 'EXCLUDED', "WarrantyMonths" = 6, "Description" = 'Bayat kopya' WHERE "TenantId" = {seeded.Tenant.Id}""");
        var model = await db.ProductModels.AsNoTracking().SingleAsync(x => x.TenantId == seeded.Tenant.Id);
        var card = await db.Products.AsNoTracking().SingleAsync(x => x.Id == seeded.Cards[0].Id);

        // Editor: VAT 20 % excluded and the description that the copies hold.
        var saved = await Service(db).UpdateProductAsync(seeded.Tenant.Id, card.Id, card.Version, new UpdateProductCommand(card.Title, "Bayat kopya", model.BrandId, model.CategoryId, VatRate: 20m, VatInclusion: "EXCLUDED"), CancellationToken.None);
        Assert.True(saved.Succeeded, saved.Error?.Message);
        db.ChangeTracker.Clear();
        var after = await db.ProductModels.AsNoTracking().SingleAsync(x => x.Id == model.Id);
        Assert.Equal(((decimal?)20m, "EXCLUDED", "Bayat kopya"), (after.VatRate, after.VatInclusion, after.Description));

        // Toplu Değer Ata: warranty 6, which every copy holds and the model (24) does not.
        var bulk = await Service(db).BulkSetFieldAsync(seeded.Tenant.Id, new BulkProductFieldCommand([seeded.Cards[1].Id], BulkProductFields.WarrantyMonths, "6", Overwrite: true), CancellationToken.None);
        Assert.True(bulk.Succeeded, bulk.Error?.Message);
        db.ChangeTracker.Clear();
        Assert.Equal((int?)6, (await db.ProductModels.AsNoTracking().SingleAsync(x => x.Id == model.Id)).WarrantyMonths);

        // Products file: VAT 10 % on a colour whose copy says 20 %: the model (now 20) takes 10.
        await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE catalog.products SET "VatRate" = 10 WHERE "TenantId" = {seeded.Tenant.Id}""");
        var third = await db.Products.AsNoTracking().SingleAsync(x => x.Id == seeded.Cards[2].Id);
        var applied = await new ProductTransferService(db, fixture.TimeProvider).ApplyAsync(seeded.Tenant.Id, Guid.CreateVersion7(),
            new ApplyProductTransferCommand([], [new ProductTransferProductChange(third.Id, third.Version, null, 10m)]), $"b2b-{Guid.NewGuid():N}", CancellationToken.None);
        Assert.True(applied.Succeeded, applied.Error?.Message);
        db.ChangeTracker.Clear();
        Assert.Equal((decimal?)10m, (await db.ProductModels.AsNoTracking().SingleAsync(x => x.Id == model.Id)).VatRate);
        Assert.All(await EffectiveCatalog.Products(db).Where(x => x.TenantId == seeded.Tenant.Id).ToListAsync(), x => Assert.Equal(((decimal?)10m, (int?)6), (x.VatRate, x.WarrantyMonths)));
    }

    // The editor, the products file and Toplu Değer Ata (description, VAT, warranty, desi) and a new colour change the model
    // and write no copy column of the seven values; the readers and the composed payloads follow the model, so the
    // poisoned-copy proof still holds after the edits.
    [PostgreSqlFact]
    public async Task OwnerEdits_WriteTheModel_AndNoCopy()
    {
        var seeded = await ModelComposerGoldenPostgreSqlTests.SeedAsync(fixture, "same");
        await using var db = fixture.CreateContext();
        var before = await CopiesAsync(db, seeded.Tenant.Id);
        await EditAsync(db, seeded);
        var model = await db.ProductModels.AsNoTracking().SingleAsync(x => x.TenantId == seeded.Tenant.Id);
        Assert.Equal(("B2b açıklama", (decimal?)20m, (int?)12, (int?)5, (decimal?)2m), (model.Description, model.VatRate, model.WarrantyMonths, model.DeliveryDays, model.Desi));
        var cards = await db.Products.AsNoTracking().Where(x => x.TenantId == seeded.Tenant.Id).ToListAsync();
        var original = seeded.Cards.Select(x => x.Id).ToHashSet();
        // The seeded colours' copies are as they were; the new colour holds only its NOT NULL description.
        var now = JsonSerializer.Deserialize<JsonElement>(await CopiesAsync(db, seeded.Tenant.Id));
        var then = JsonSerializer.Deserialize<JsonElement>(before);
        Assert.Equal(JsonSerializer.Serialize(then.GetProperty("Cards").EnumerateArray()), JsonSerializer.Serialize(now.GetProperty("Cards").EnumerateArray().Where(x => original.Contains(x.GetProperty("Id").GetGuid()))));
        var added = cards.Single(x => !original.Contains(x.Id));
        Assert.Equal(0, await StaleCardCopyReadersPostgreSqlTests.CardsWithCopiesAsync(db, [added.Id]));
        Assert.Equal(0, await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM catalog.product_variants WHERE "ProductId" = {added.Id} AND "Desi" IS NOT NULL""").SingleAsync());
        Assert.All(await EffectiveCatalog.Products(db).Where(x => x.TenantId == seeded.Tenant.Id).ToListAsync(), x => Assert.Equal(("B2b açıklama", (decimal?)20m, (int?)12, (int?)5, model.CategoryId), (x.Description, x.VatRate, x.WarrantyMonths, x.DeliveryDays, x.CategoryId)));
        Assert.All(await EffectiveCatalog.Variants(db).Where(x => x.TenantId == seeded.Tenant.Id).ToListAsync(), x => Assert.Equal((decimal?)2m, x.Desi));
        // No false copy warning.
        Assert.False(await db.OperationalIssues.AsNoTracking().AnyAsync(x => x.TenantId == seeded.Tenant.Id && x.Code == ProductModelValues.DifferCode && x.Status != IssueStatus.Resolved));

        // Poisoned copies change nothing a reader gives.
        var payloads = ModelComposerGoldenPostgreSqlTests.Normalize(await ModelComposerGoldenPostgreSqlTests.PayloadsAsync(fixture, seeded), seeded);
        await StaleCardCopyReadersPostgreSqlTests.PoisonCopiesAsync(db, seeded.Tenant.Id);
        Assert.Equal(payloads, ModelComposerGoldenPostgreSqlTests.Normalize(await ModelComposerGoldenPostgreSqlTests.PayloadsAsync(fixture, seeded), seeded));
    }

    // A save that gives one colour a model field marks the marketplace links of the model's other colours (ModelMirror,
    // MirrorAsync's Mark), although no copy column is written. The editor, the products file and Toplu Değer Ata set the
    // field on every colour themselves (and mark through CatalogLocalEdits), so this is pinned with a save of one tracked
    // card or variant, the path where only the model write marks the siblings. Step by step, the links reset before each.
    [PostgreSqlFact]
    public async Task AModelFieldGivenToOneColour_MarksTheOtherColoursLinks_ThroughTheModelWrite()
    {
        var seeded = await ModelComposerGoldenPostgreSqlTests.SeedAsync(fixture, "same");
        await using var db = fixture.CreateContext();
        foreach (var connection in seeded.Connections)
            foreach (var card in seeded.Cards)
                db.MarketplaceProductLinks.Add(new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = seeded.Tenant.Id, ConnectionId = connection.Id, ProductId = card.Id, ExternalId = $"{connection.PlatformCode}-{card.Id:N}" });
        await db.SaveChangesAsync();

        async Task StepAsync(string step, Guid bringer, Func<Task> edit)
        {
            await db.MarketplaceProductLinks.Where(x => x.TenantId == seeded.Tenant.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.SyncStatus, "SYNCED").SetProperty(x => x.DirtyFieldsJson, (string?)null));
            db.ChangeTracker.Clear();
            await edit();
            db.ChangeTracker.Clear();
            var siblings = seeded.Cards.Select(x => x.Id).Where(id => id != bringer).ToHashSet();
            var links = await db.MarketplaceProductLinks.AsNoTracking().Where(x => x.TenantId == seeded.Tenant.Id && siblings.Contains(x.ProductId)).ToListAsync();
            Assert.Equal(seeded.Connections.Count * siblings.Count, links.Count);
            var unmarked = links.Count(x => x.SyncStatus != "LOCAL_CHANGES_PENDING" || x.DirtyFieldsJson?.Contains("\"product\"", StringComparison.Ordinal) != true);
            Assert.True(unmarked == 0, $"{step}: {unmarked} sibling link(s) left unmarked");
        }
        async Task SaveCardAsync(Guid id, Action<Product> give)
        {
            var card = await db.Products.SingleAsync(x => x.Id == id);
            give(card);
            card.Version++;
            await db.SaveChangesAsync();
        }

        await StepAsync("VAT", seeded.Cards[1].Id, () => SaveCardAsync(seeded.Cards[1].Id, x => db.GiveModelVat(x, 20m, "INCLUDED")));
        await StepAsync("warranty", seeded.Cards[2].Id, () => SaveCardAsync(seeded.Cards[2].Id, x => db.GiveModelWarranty(x, 12)));
        await StepAsync("description", seeded.Cards[0].Id, () => SaveCardAsync(seeded.Cards[0].Id, x => db.GiveModelDescription(x, "Tek renkten açıklama")));
        await StepAsync("desi", seeded.Cards[0].Id, async () =>
        {
            var variant = await db.ProductVariants.Where(x => x.ProductId == seeded.Cards[0].Id).OrderBy(x => x.SortOrder).FirstAsync();
            db.GiveModelDesi(variant, 7m);
            variant.Version++;
            await db.SaveChangesAsync();
        });
        var model = await db.ProductModels.AsNoTracking().SingleAsync(x => x.TenantId == seeded.Tenant.Id);
        Assert.Equal(((decimal?)20m, (int?)12, "Tek renkten açıklama", (decimal?)7m), (model.VatRate, model.WarrantyMonths, model.Description, model.Desi));
    }

    // The owner's edits of the flows above: editor (description, delivery days), products file (VAT), Toplu Değer Ata
    // (warranty, desi) and a new colour from the editor.
    private async Task EditAsync(AppDbContext db, ModelComposerGoldenPostgreSqlTests.Seeded seeded)
    {
        var model = await db.ProductModels.AsNoTracking().SingleAsync(x => x.TenantId == seeded.Tenant.Id);
        var card = await db.Products.AsNoTracking().SingleAsync(x => x.Id == seeded.Cards[0].Id);
        var saved = await Service(db).UpdateProductAsync(seeded.Tenant.Id, card.Id, card.Version, new UpdateProductCommand(card.Title, "B2b açıklama", model.BrandId, model.CategoryId, DeliveryDays: 5), CancellationToken.None);
        Assert.True(saved.Succeeded, saved.Error?.Message);
        db.ChangeTracker.Clear();
        var second = await db.Products.AsNoTracking().SingleAsync(x => x.Id == seeded.Cards[1].Id);
        var applied = await new ProductTransferService(db, fixture.TimeProvider).ApplyAsync(seeded.Tenant.Id, Guid.CreateVersion7(),
            new ApplyProductTransferCommand([], [new ProductTransferProductChange(second.Id, second.Version, null, 20m)]), $"b2b-{Guid.NewGuid():N}", CancellationToken.None);
        Assert.True(applied.Succeeded, applied.Error?.Message);
        db.ChangeTracker.Clear();
        Assert.True((await Service(db).BulkSetFieldAsync(seeded.Tenant.Id, new BulkProductFieldCommand([seeded.Cards[2].Id], BulkProductFields.WarrantyMonths, "12", Overwrite: true), CancellationToken.None)).Succeeded);
        db.ChangeTracker.Clear();
        Assert.True((await Service(db).BulkSetFieldAsync(seeded.Tenant.Id, new BulkProductFieldCommand([seeded.Cards[2].Id], BulkProductFields.Desi, "2", Overwrite: true), CancellationToken.None)).Succeeded);
        db.ChangeTracker.Clear();
        card = await db.Products.AsNoTracking().SingleAsync(x => x.Id == seeded.Cards[0].Id);
        var options = new Dictionary<string, string> { ["Renk"] = "Haki", ["Beden"] = "M" };
        var colour = await Service(db).UpdateProductAsync(seeded.Tenant.Id, card.Id, card.Version, new UpdateProductCommand(card.Title, "B2b açıklama", model.BrandId, model.CategoryId,
            VariantsToCreate: [new CreateVariantCommand("MZ300-HM", "8690000033111", "MZ300", options, Desi: 2m, DefaultListPrice: 900m, DefaultSalePrice: 630m)]), CancellationToken.None);
        Assert.True(colour.Succeeded, colour.Error?.Message);
        db.ChangeTracker.Clear();
    }
}
