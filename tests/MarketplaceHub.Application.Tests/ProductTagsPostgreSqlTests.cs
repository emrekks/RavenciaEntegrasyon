using System.Data.Common;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Ürün etiketleri (15 Dec 2026) against PostgreSQL, under the tenant filter shadow: tags are the tenant's own, an assignment
// reaches the whole model of every named card in one set-based request and is idempotent, another tenant's cards and tags are
// never touched, the products list filters by tag (any, all) and carries each row's tags in one extra statement, and the links
// go with their model (a deleted product) and with their tag (a deleted tag); a card the model links move carries no tag
// (owner, 16 Dec 2026) and no save or link run writes the tag tables.
[Collection("postgres-integration")]
public sealed class ProductTagsPostgreSqlTests(PostgreSqlTenantIsolationShadowFixture fixture) : IClassFixture<PostgreSqlTenantIsolationShadowFixture>
{
    private sealed record Seed(Guid TenantId, Guid[] ModelA, Guid[] ModelB, Guid Single);

    // Model A (code TAGA) has two colour cards, model B (TAGB) one, and a code-less card is a model of its own.
    private async Task<Seed> SeedAsync(string code)
    {
        var now = DateTimeOffset.UtcNow.AddMinutes(-30);
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}", DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        var step = 0;
        Guid Card(string title, string? modelCode)
        {
            step++;
            var card = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = title, Status = ProductStatus.Active, CreatedAt = now.AddMinutes(step), UpdatedAt = now.AddMinutes(step), Version = 1 };
            db.Products.Add(card);
            var sku = $"TAG-{Guid.NewGuid():N}"[..24].ToUpperInvariant();
            db.ProductVariants.Add(new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = card.Id, Sku = sku, SkuNormalized = sku, ModelCode = modelCode, OptionSignature = $"Renk: {title}", Status = ProductStatus.Active, CreatedAt = card.CreatedAt, UpdatedAt = card.CreatedAt, Version = 1 });
            return card.Id;
        }
        var a = new[] { Card("TAGA Siyah", "TAGA"), Card("TAGA Beyaz", "TAGA") };
        var b = new[] { Card("TAGB Mavi", "TAGB") };
        var single = Card("Kodsuz", null);
        await db.SaveChangesAsync();
        await ProductModelLinks.ReconcileTenantAsync(db, tenant.Id, DateTimeOffset.UtcNow, CancellationToken.None);
        return new(tenant.Id, a, b, single);
    }

    private static ProductTagService Tags(AppDbContext db) => new(db, TimeProvider.System);

    private static CatalogService Catalog(AppDbContext db) =>
        CatalogServiceGraph.Create(db, new CursorCodec(new EphemeralDataProtectionProvider(), TimeProvider.System), new ConfigurationBuilder().Build(), TimeProvider.System, new MemoryCache(new MemoryCacheOptions()));

    private async Task<Guid> TagAsync(Guid tenantId, string name)
    {
        await using var db = fixture.CreateContext();
        var created = await Tags(db).CreateAsync(tenantId, new SaveProductTagCommand(name), CancellationToken.None);
        Assert.True(created.Succeeded, created.Error?.Message);
        return created.Value!.Id;
    }

    private async Task<List<(Guid ModelId, Guid TagId)>> LinksAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        return [.. (await db.Set<ProductModelTag>().AsNoTracking().Where(link => link.TenantId == tenantId).OrderBy(link => link.ModelId).ThenBy(link => link.TagId).ToListAsync())
            .Select(link => (link.ModelId, link.TagId))];
    }

    private async Task<Guid> ModelOfAsync(Guid productId)
    {
        await using var db = fixture.CreateContext();
        return (await db.Products.AsNoTracking().SingleAsync(card => card.Id == productId)).FamilyId!.Value;
    }

    [PostgreSqlFact]
    public async Task A_tag_name_is_unique_per_tenant_by_its_key_and_a_rename_never_merges()
    {
        var seed = await SeedAsync("tag-names");
        var other = await SeedAsync("tag-names-other");
        var penye = await TagAsync(seed.TenantId, "  Penye   Bluz ");
        await using var db = fixture.CreateContext();
        var tags = Tags(db);
        var again = await tags.CreateAsync(seed.TenantId, new SaveProductTagCommand("PENYE  BLUZ "), CancellationToken.None);
        Assert.Equal(("PRODUCT_TAG_EXISTS", 409), (again.Error!.Code, again.Error.Status));
        Assert.Equal("“Penye Bluz” adında bir etiket zaten var.", again.Error.Message);
        // Another tenant may hold the same name.
        Assert.True((await Tags(db).CreateAsync(other.TenantId, new SaveProductTagCommand("Penye Bluz"), CancellationToken.None)).Succeeded);
        Assert.Equal("VALIDATION_FAILED", (await tags.CreateAsync(seed.TenantId, new SaveProductTagCommand(new string('x', 41)), CancellationToken.None)).Error!.Code);

        var islak = await TagAsync(seed.TenantId, "Islak");
        var refused = await tags.RenameAsync(seed.TenantId, islak, new SaveProductTagCommand("penye bluz"), CancellationToken.None);
        Assert.Equal(("PRODUCT_TAG_EXISTS", 409), (refused.Error!.Code, refused.Error.Status));
        // Its own name in another case is kept as typed.
        var recased = await tags.RenameAsync(seed.TenantId, penye, new SaveProductTagCommand("PENYE BLUZ"), CancellationToken.None);
        Assert.Equal("PENYE BLUZ", recased.Value!.Name);
        // The Turkish dotless ı is the lower case of I: "ıslak" is "Islak". The dotted "islak" is another word and another tag.
        Assert.Equal(409, (await tags.CreateAsync(seed.TenantId, new SaveProductTagCommand("ıslak"), CancellationToken.None)).Error!.Status);
        Assert.True((await tags.CreateAsync(seed.TenantId, new SaveProductTagCommand("islak"), CancellationToken.None)).Succeeded);
        Assert.Equal(409, (await tags.CreateAsync(seed.TenantId, new SaveProductTagCommand("İSLAK"), CancellationToken.None)).Error!.Status);
        // Owner, 16 Dec 2026: an accent or a punctuation mark makes another tag.
        foreach (var name in new[] { "Şal", "Sal", "40+", "40", "Penye-Bluz" })
            Assert.True((await tags.CreateAsync(seed.TenantId, new SaveProductTagCommand(name), CancellationToken.None)).Succeeded, name);
        Assert.Equal("“Şal” adında bir etiket zaten var.", (await tags.CreateAsync(seed.TenantId, new SaveProductTagCommand(" ŞAL"), CancellationToken.None)).Error!.Message);
        Assert.Equal("“Sal” adında bir etiket zaten var.", (await tags.CreateAsync(seed.TenantId, new SaveProductTagCommand("sal"), CancellationToken.None)).Error!.Message);
        // "Ş" typed as "S" + a combining cedilla is the same tag.
        Assert.Equal(409, (await tags.CreateAsync(seed.TenantId, new SaveProductTagCommand("S\u0327al"), CancellationToken.None)).Error!.Status);
        // A rename onto another tag's name is refused; onto a name only an accent away it is not.
        var sal = (await tags.ListAsync(seed.TenantId, CancellationToken.None)).Items.Single(tag => tag.Name == "Sal").Id;
        Assert.Equal(409, (await tags.RenameAsync(seed.TenantId, sal, new SaveProductTagCommand("şal"), CancellationToken.None)).Error!.Status);
        Assert.Equal("Sál", (await tags.RenameAsync(seed.TenantId, sal, new SaveProductTagCommand("Sál"), CancellationToken.None)).Value!.Name);
        // Another tenant's tag is not found here.
        var otherTag = (await Tags(db).ListAsync(other.TenantId, CancellationToken.None)).Items.Single().Id;
        Assert.Equal(404, (await tags.RenameAsync(seed.TenantId, otherTag, new SaveProductTagCommand("Yeni"), CancellationToken.None)).Error!.Status);
        Assert.Equal(404, (await tags.DeleteAsync(seed.TenantId, otherTag, CancellationToken.None)).Error!.Status);
        Assert.Equal(new[] { "40", "40+", "Islak", "islak", "PENYE BLUZ", "Penye-Bluz", "Sál", "Şal" }.Order(StringComparer.Ordinal), (await tags.ListAsync(seed.TenantId, CancellationToken.None)).Items.Select(tag => tag.Name).Order(StringComparer.Ordinal));
    }

    // Review of 96edea7ff: a row can still hold an old-style key (the previous image wrote it during the deploy, or after an image
    // rollback): "Şal" stored with the key SAL. It must not stand in the way of "Sal": the create finds the stale row on the unique
    // index, gives it its own key and goes through; only a real holder of the name answers PRODUCT_TAG_EXISTS, with its real name.
    [PostgreSqlFact]
    public async Task A_row_with_a_stale_key_is_rekeyed_instead_of_refusing_another_name_and_a_rename_heals_its_own_key()
    {
        var seed = await SeedAsync("tag-stale");
        async Task<Guid> StaleAsync(string name, string key)
        {
            var id = await TagAsync(seed.TenantId, name);
            await using var db = fixture.CreateContext();
            Assert.Equal(1, await db.Set<ProductTag>().Where(tag => tag.Id == id).ExecuteUpdateAsync(setters => setters.SetProperty(tag => tag.NameKey, key)));
            return id;
        }
        async Task<ProductTag> RowAsync(Guid id)
        {
            await using var db = fixture.CreateContext();
            return await db.Set<ProductTag>().AsNoTracking().SingleAsync(tag => tag.Id == id);
        }
        var sal = await StaleAsync("Şal", "SAL");
        var kis = await StaleAsync("Kış", "KIS");
        var etek = await StaleAsync("Etek", "OLD-ETEK");
        var etekBefore = await RowAsync(etek);
        await using var db = fixture.CreateContext();
        var tags = Tags(db);

        // "Sal" is another tag: the stale row gets its exact key and the create succeeds.
        var created = await tags.CreateAsync(seed.TenantId, new SaveProductTagCommand("Sal"), CancellationToken.None);
        Assert.True(created.Succeeded, created.Error?.Message);
        Assert.Equal("ŞAL", (await RowAsync(sal)).NameKey);
        Assert.Equal("SAL", (await RowAsync(created.Value!.Id)).NameKey);
        // A real duplicate is still refused, with the holder's real name, stale key or not.
        Assert.Equal("“Şal” adında bir etiket zaten var.", (await tags.CreateAsync(seed.TenantId, new SaveProductTagCommand("şal"), CancellationToken.None)).Error!.Message);
        var again = await tags.CreateAsync(seed.TenantId, new SaveProductTagCommand("kış"), CancellationToken.None);
        Assert.Equal(("PRODUCT_TAG_EXISTS", 409, "“Kış” adında bir etiket zaten var."), (again.Error!.Code, again.Error.Status, again.Error.Message));

        // A rename onto a name whose key a stale row holds goes through the same way.
        var renamed = await tags.RenameAsync(seed.TenantId, created.Value.Id, new SaveProductTagCommand("KIS"), CancellationToken.None);
        Assert.True(renamed.Succeeded, renamed.Error?.Message);
        Assert.Equal("KIŞ", (await RowAsync(kis)).NameKey);
        Assert.Equal("KIS", (await RowAsync(created.Value.Id)).NameKey);

        // A save of a tag's own name writes its exact key; the name did not change, so UpdatedAt does not either.
        var same = await tags.RenameAsync(seed.TenantId, etek, new SaveProductTagCommand("Etek"), CancellationToken.None);
        Assert.True(same.Succeeded, same.Error?.Message);
        var etekAfter = await RowAsync(etek);
        Assert.Equal(("ETEK", etekBefore.UpdatedAt), (etekAfter.NameKey, etekAfter.UpdatedAt));

        // Two rows the previous image let in side by side ("Yün" with the old key, "yün" with the exact one): the stale one cannot
        // take its key, so a name on its old key is refused (409, never an error) and nothing changes.
        var yun = await StaleAsync("Yün", "YUN");
        await using (var raw = fixture.CreateContext())
        {
            raw.Set<ProductTag>().Add(new ProductTag { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, Name = "yün", NameKey = "YÜN", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            await raw.SaveChangesAsync();
        }
        Assert.Equal(("PRODUCT_TAG_EXISTS", 409), ((await tags.CreateAsync(seed.TenantId, new SaveProductTagCommand("Yun"), CancellationToken.None)).Error is { } error ? (error.Code, error.Status) : ("", 0)));
        Assert.Equal("YUN", (await RowAsync(yun)).NameKey);
    }

    // Two requests that open the same name at once: one tag, one PRODUCT_TAG_EXISTS, whatever the case they typed.
    [PostgreSqlFact]
    public async Task Two_creates_of_one_name_at_once_make_one_tag()
    {
        var seed = await SeedAsync("tag-twice");
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(async index =>
        {
            await using var db = fixture.CreateContext();
            return await Tags(db).CreateAsync(seed.TenantId, new SaveProductTagCommand(index % 2 == 0 ? "Keten" : "KETEN"), CancellationToken.None);
        }));
        Assert.Equal(1, results.Count(result => result.Succeeded));
        Assert.All(results.Where(result => !result.Succeeded), result => Assert.Equal(("PRODUCT_TAG_EXISTS", 409), (result.Error!.Code, result.Error.Status)));
        await using var read = fixture.CreateContext();
        Assert.Single((await Tags(read).ListAsync(seed.TenantId, CancellationToken.None)).Items);
    }
    [PostgreSqlFact]
    public async Task An_assignment_reaches_whole_models_once_is_idempotent_and_never_touches_another_tenant()
    {
        var seed = await SeedAsync("tag-assign");
        var other = await SeedAsync("tag-assign-other");
        var penye = await TagAsync(seed.TenantId, "Penye Bluz");
        var yaz = await TagAsync(seed.TenantId, "Yazlık");
        var foreign = await TagAsync(other.TenantId, "Penye Bluz");
        var modelA = await ModelOfAsync(seed.ModelA[0]);
        var modelB = await ModelOfAsync(seed.ModelB[0]);
        Assert.Equal(modelA, await ModelOfAsync(seed.ModelA[1]));

        await using (var db = fixture.CreateContext())
        {
            var tags = Tags(db);
            // One colour of A names the whole model; A's second colour and another tenant's card change nothing more.
            var first = await tags.AssignAsync(seed.TenantId, new([seed.ModelA[0], seed.ModelA[1], seed.ModelB[0], other.ModelA[0]], [penye, yaz], []), CancellationToken.None);
            Assert.Equal(new ProductTagAssignmentResult(2, 4, 0), first.Value);
            var repeat = await tags.AssignAsync(seed.TenantId, new([seed.ModelA[0], seed.ModelB[0]], [penye, yaz], []), CancellationToken.None);
            Assert.Equal(new ProductTagAssignmentResult(2, 0, 0), repeat.Value);
            var removed = await tags.AssignAsync(seed.TenantId, new([seed.ModelB[0]], [], [yaz]), CancellationToken.None);
            Assert.Equal(new ProductTagAssignmentResult(1, 0, 1), removed.Value);
            // Another tenant's tag is refused whole: nothing is written.
            var refused = await tags.AssignAsync(seed.TenantId, new([seed.Single], [penye, foreign], []), CancellationToken.None);
            Assert.Equal(("PRODUCT_TAG_NOT_FOUND", 404), (refused.Error!.Code, refused.Error.Status));
            Assert.Equal(422, (await tags.AssignAsync(seed.TenantId, new([seed.Single], [penye], [penye]), CancellationToken.None)).Error!.Status);
            Assert.Equal(422, (await tags.AssignAsync(seed.TenantId, new([], [penye], []), CancellationToken.None)).Error!.Status);
            Assert.Equal("BULK_PRODUCT_LIMIT", (await tags.AssignAsync(seed.TenantId, new([.. Enumerable.Range(0, 2001).Select(_ => Guid.CreateVersion7())], [penye], []), CancellationToken.None)).Error!.Code);
            // Only the other tenant's own request reaches its cards.
            Assert.True((await tags.AssignAsync(other.TenantId, new([other.ModelB[0], seed.ModelB[0]], [foreign], []), CancellationToken.None)).Succeeded);
        }
        var expected = new List<(Guid, Guid)> { (modelA, penye), (modelA, yaz), (modelB, penye) }.OrderBy(x => x.Item1).ThenBy(x => x.Item2).ToList();
        Assert.Equal(expected, await LinksAsync(seed.TenantId));
        Assert.Equal([(await ModelOfAsync(other.ModelB[0]), foreign)], await LinksAsync(other.TenantId));
        await using var read = fixture.CreateContext();
        var counts = (await Tags(read).ListAsync(seed.TenantId, CancellationToken.None)).Items.ToDictionary(tag => tag.Name, tag => tag.ModelCount);
        Assert.Equal(new Dictionary<string, int> { ["Penye Bluz"] = 2, ["Yazlık"] = 1 }, counts);
    }

    [PostgreSqlFact]
    public async Task The_products_list_filters_by_any_or_all_tags_and_carries_the_rows_tags_in_one_extra_statement()
    {
        var seed = await SeedAsync("tag-list");
        var other = await SeedAsync("tag-list-other");
        var penye = await TagAsync(seed.TenantId, "Penye Bluz");
        var yaz = await TagAsync(seed.TenantId, "Yazlık");
        var foreign = await TagAsync(other.TenantId, "Penye Bluz");
        await using (var db = fixture.CreateContext())
        {
            Assert.True((await Tags(db).AssignAsync(seed.TenantId, new([seed.ModelA[0], seed.ModelB[0]], [penye], []), CancellationToken.None)).Succeeded);
            Assert.True((await Tags(db).AssignAsync(seed.TenantId, new([seed.ModelA[1]], [yaz], []), CancellationToken.None)).Succeeded);
            Assert.True((await Tags(db).AssignAsync(other.TenantId, new([other.ModelA[0], other.Single], [foreign], []), CancellationToken.None)).Succeeded);
        }

        var recorder = new TagReadRecorder();
        await using var list = fixture.CreateContextWith(recorder);
        var catalog = Catalog(list);
        async Task<List<string>> TitlesAsync(ProductTagFilter? filter, string? sort = null)
        {
            var page = await catalog.ListProductsAsync(seed.TenantId, 20, null, null, null, null, null, sort, CancellationToken.None, filter);
            return [.. page.Items.Select(item => item.Title).Order(StringComparer.Ordinal)];
        }

        Assert.Equal(["Kodsuz", "TAGA Beyaz", "TAGA Siyah", "TAGB Mavi"], await TitlesAsync(null));
        Assert.Equal(["TAGA Beyaz", "TAGA Siyah", "TAGB Mavi"], await TitlesAsync(new([penye], false)));
        Assert.Equal(["TAGA Beyaz", "TAGA Siyah", "TAGB Mavi"], await TitlesAsync(new([penye, yaz], false)));
        Assert.Equal(["TAGA Beyaz", "TAGA Siyah"], await TitlesAsync(new([penye, yaz], true)));
        Assert.Equal(["TAGA Beyaz", "TAGA Siyah"], await TitlesAsync(new([penye, yaz], true), ProductCatalogSort.PriceAscending));
        // Another tenant's tag finds nothing here.
        Assert.Empty(await TitlesAsync(new([foreign], false)));

        // Every card of a row carries its model's tags, by name; a row without one carries none.
        recorder.Clear();
        var page = await catalog.ListProductsAsync(seed.TenantId, 20, null, null, null, null, null, null, CancellationToken.None);
        Assert.Equal(1, recorder.TagReads);
        var byTitle = page.Items.ToDictionary(item => item.Title, item => item.Tags?.Select(tag => tag.Name).ToArray());
        Assert.Equal(["Penye Bluz", "Yazlık"], byTitle["TAGA Siyah"]!);
        Assert.Equal(["Penye Bluz", "Yazlık"], byTitle["TAGA Beyaz"]!);
        Assert.Equal(["Penye Bluz"], byTitle["TAGB Mavi"]!);
        Assert.Null(byTitle["Kodsuz"]);
        // A larger page is still one tag read.
        recorder.Clear();
        await catalog.ListProductsAsync(seed.TenantId, 100, null, null, null, null, null, null, CancellationToken.None);
        Assert.Equal(1, recorder.TagReads);
        // The editor's card is unchanged (no tags there).
        Assert.Null((await catalog.GetProductAsync(seed.TenantId, seed.ModelA[0], CancellationToken.None)).Value!.Tags);
    }

    [PostgreSqlFact]
    public async Task Links_go_with_their_model_when_its_last_card_is_deleted_and_with_their_tag_when_it_is_deleted()
    {
        var seed = await SeedAsync("tag-delete");
        var penye = await TagAsync(seed.TenantId, "Penye Bluz");
        var yaz = await TagAsync(seed.TenantId, "Yazlık");
        var modelA = await ModelOfAsync(seed.ModelA[0]);
        await using (var db = fixture.CreateContext())
            Assert.True((await Tags(db).AssignAsync(seed.TenantId, new([seed.ModelA[0], seed.ModelB[0]], [penye, yaz], []), CancellationToken.None)).Succeeded);

        // One colour of A goes: the model stays with its tags. B's only card goes: B and its links go, the tags stay.
        await using (var db = fixture.CreateContext())
        {
            var deleted = await Catalog(db).BulkDeleteProductsAsync(seed.TenantId, new([seed.ModelA[1], seed.ModelB[0]]), CancellationToken.None);
            Assert.True(deleted.Succeeded, deleted.Error?.Message);
        }
        Assert.Equal(new List<(Guid, Guid)> { (modelA, penye), (modelA, yaz) }.OrderBy(x => x.Item2).ToList(), await LinksAsync(seed.TenantId));

        await using (var db = fixture.CreateContext())
        {
            var removed = await Tags(db).DeleteAsync(seed.TenantId, yaz, CancellationToken.None);
            Assert.Equal(1, removed.Value!.RemovedModelCount);
            Assert.Equal(404, (await Tags(db).DeleteAsync(seed.TenantId, yaz, CancellationToken.None)).Error!.Status);
            Assert.Equal(["Penye Bluz"], (await Tags(db).ListAsync(seed.TenantId, CancellationToken.None)).Items.Select(tag => tag.Name));
        }
        Assert.Equal([(modelA, penye)], await LinksAsync(seed.TenantId));
    }

    // Owner, 16 Dec 2026 ("Etiket taşınmasın"): a card that moves to another model carries no tag. It shows the tags of the model
    // it joined; the model it left keeps its own, and when that model has no card left its links go with it. A product save, an
    // import (both save through the context) and the startup and nightly link run send no statement to the tag tables at all.
    [PostgreSqlFact]
    public async Task A_card_that_moves_to_another_model_carries_no_tag_and_no_save_or_link_run_writes_the_tag_tables()
    {
        var seed = await SeedAsync("tag-move");
        var penye = await TagAsync(seed.TenantId, "Penye Bluz");
        var yaz = await TagAsync(seed.TenantId, "Yazlık");
        var kis = await TagAsync(seed.TenantId, "Kışlık");
        await using (var db = fixture.CreateContext())
        {
            Assert.True((await Tags(db).AssignAsync(seed.TenantId, new([seed.ModelA[0]], [penye], []), CancellationToken.None)).Succeeded);
            Assert.True((await Tags(db).AssignAsync(seed.TenantId, new([seed.ModelB[0]], [yaz], []), CancellationToken.None)).Succeeded);
            Assert.True((await Tags(db).AssignAsync(seed.TenantId, new([seed.Single], [kis], []), CancellationToken.None)).Succeeded);
        }
        var modelA = await ModelOfAsync(seed.ModelA[0]);
        var modelB = await ModelOfAsync(seed.ModelB[0]);
        var own = await ModelOfAsync(seed.Single);
        async Task<List<(Guid Id, string Name, string NameKey, DateTimeOffset UpdatedAt)>> TagRowsAsync()
        {
            await using var db = fixture.CreateContext();
            return [.. (await db.Set<ProductTag>().AsNoTracking().Where(tag => tag.TenantId == seed.TenantId).OrderBy(tag => tag.Id).ToListAsync()).Select(tag => (tag.Id, tag.Name, tag.NameKey, tag.UpdatedAt))];
        }
        var tagsBefore = await TagRowsAsync();
        var recorder = new TagStatementRecorder();

        // A product save (the path an import takes too): the code-less card is given a code of its own. Whatever the model links
        // do with its model, the save names no tag table (checked below) and the other models keep their tags.
        await using (var db = fixture.CreateContextWith(recorder))
        {
            var variant = await db.ProductVariants.SingleAsync(x => x.TenantId == seed.TenantId && x.ProductId == seed.Single);
            variant.ModelCode = "TAGS";
            await db.SaveChangesAsync();
        }
        own = await ModelOfAsync(seed.Single);
        Assert.Equal(new List<(Guid, Guid)> { (modelA, penye), (modelB, yaz), (own, kis) }.OrderBy(x => x.Item1).ThenBy(x => x.Item2).ToList(), await LinksAsync(seed.TenantId));

        // The startup and nightly link run: B's only card and the card of the save above are found with A's code. Both join model A and
        // show A's tag; their tags do not come along, and their models (no card left) go with their links.
        await using (var db = fixture.CreateContextWith(recorder))
        {
            await db.ProductVariants.Where(variant => variant.TenantId == seed.TenantId && (variant.ProductId == seed.ModelB[0] || variant.ProductId == seed.Single)).ExecuteUpdateAsync(setters => setters.SetProperty(variant => variant.ModelCode, "TAGA"));
            await ProductModelLinks.ReconcileTenantAsync(db, seed.TenantId, DateTimeOffset.UtcNow, CancellationToken.None);
            Assert.False(await db.ProductModels.AnyAsync(model => model.TenantId == seed.TenantId && (model.Id == modelB || model.Id == own)));
        }
        foreach (var id in new[] { seed.ModelA[0], seed.ModelA[1], seed.ModelB[0], seed.Single }) Assert.Equal(modelA, await ModelOfAsync(id));
        Assert.Equal([(modelA, penye)], await LinksAsync(seed.TenantId));
        // The tags themselves are as they were, and neither path named a tag table in any statement.
        Assert.Equal(tagsBefore, await TagRowsAsync());
        Assert.Empty(recorder.Statements);

        // What the list shows: every card now on A carries A's tag and no other.
        await using var read = fixture.CreateContext();
        var page = await Catalog(read).ListProductsAsync(seed.TenantId, 20, null, null, null, null, null, null, CancellationToken.None);
        var byId = page.Items.ToDictionary(item => item.Id, item => item.Tags?.Select(tag => tag.Name).ToArray());
        Assert.All(new[] { seed.ModelA[0], seed.ModelA[1], seed.ModelB[0], seed.Single }, id => Assert.Equal(["Penye Bluz"], byId[id]!));
    }

    // Review M3: a tag another request deletes while an assignment runs. The assignment waits for that delete (it holds the named
    // tags), then answers the missing-tag answer with nothing written; it used to pass its check and break the link's key (23503 → 500).
    [PostgreSqlFact]
    public async Task An_assignment_racing_a_tag_delete_answers_not_found_and_writes_nothing()
    {
        var seed = await SeedAsync("tag-race");
        var penye = await TagAsync(seed.TenantId, "Penye Bluz");
        var yaz = await TagAsync(seed.TenantId, "Yazlık");
        await using var deleter = fixture.CreateContext();
        await using var deleting = await deleter.Database.BeginTransactionAsync();
        Assert.Equal(1, await deleter.Set<ProductTag>().Where(tag => tag.TenantId == seed.TenantId && tag.Id == yaz).ExecuteDeleteAsync());

        await using var db = fixture.CreateContext();
        var assignment = Task.Run(() => Tags(db).AssignAsync(seed.TenantId, new([seed.ModelA[0], seed.ModelB[0]], [penye, yaz], []), CancellationToken.None));
        await WaitForARowLockWaitAsync();
        Assert.False(assignment.IsCompleted);
        await deleting.CommitAsync();

        var refused = await assignment;
        Assert.Equal(("PRODUCT_TAG_NOT_FOUND", 404), (refused.Error!.Code, refused.Error.Status));
        Assert.Empty(await LinksAsync(seed.TenantId));
        // The request without the deleted tag goes through afterwards.
        await using var after = fixture.CreateContext();
        Assert.Equal(new ProductTagAssignmentResult(2, 2, 0), (await Tags(after).AssignAsync(seed.TenantId, new([seed.ModelA[0], seed.ModelB[0]], [penye], []), CancellationToken.None)).Value);
    }

    // Review L-a: the list keeps its counts for 15 s. A tag-filtered count follows every assignment and tag delete at once, so
    // "Toplam N ürün", the pager and "Bu Etikete Sahip Tüm Ürünleri Seç (N)" never show the number from before the change.
    [PostgreSqlFact]
    public async Task A_tag_filtered_count_follows_assignments_and_a_tag_delete_at_once()
    {
        var seed = await SeedAsync("tag-count");
        var penye = await TagAsync(seed.TenantId, "Penye Bluz");
        await using var db = fixture.CreateContext();
        // One catalog service, so one count cache, as the API's requests share theirs.
        var catalog = Catalog(db);
        async Task<int?> CountAsync() => (await catalog.ListProductsAsync(seed.TenantId, 20, null, null, null, null, null, null, CancellationToken.None, new([penye], false))).TotalCount;

        Assert.Equal(0, await CountAsync());
        Assert.True((await Tags(db).AssignAsync(seed.TenantId, new([seed.ModelA[0]], [penye], []), CancellationToken.None)).Succeeded);
        Assert.Equal(1, await CountAsync());
        Assert.True((await Tags(db).AssignAsync(seed.TenantId, new([seed.ModelB[0], seed.Single], [penye], []), CancellationToken.None)).Succeeded);
        Assert.Equal(3, await CountAsync());
        Assert.True((await Tags(db).AssignAsync(seed.TenantId, new([seed.ModelB[0]], [], [penye]), CancellationToken.None)).Succeeded);
        Assert.Equal(2, await CountAsync());
        Assert.True((await Tags(db).DeleteAsync(seed.TenantId, penye, CancellationToken.None)).Succeeded);
        Assert.Equal(0, await CountAsync());
    }

    // Until a session of this database waits for a row lock (the statement under test has reached the row the other transaction holds).
    private async Task WaitForARowLockWaitAsync()
    {
        await using var db = fixture.CreateContext();
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var waiting = await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'""").SingleAsync();
            if (waiting > 0) return;
            await Task.Delay(50);
        }
        Assert.Fail("No session waited for a row lock within 10 s.");
    }

    // Counts the statements that read the tags of a page (the join of products, links and tags).
    private sealed class TagReadRecorder : DbCommandInterceptor
    {
        private int reads;
        public int TagReads => reads;
        public void Clear() => reads = 0;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("product_tags", StringComparison.Ordinal) && command.CommandText.Contains("product_model_tags", StringComparison.Ordinal)) Interlocked.Increment(ref reads);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    // Every statement that names a tag table, whatever it does.
    private sealed class TagStatementRecorder : DbCommandInterceptor
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Statements { get; } = new();

        private void See(DbCommand command)
        {
            if (command.CommandText.Contains("product_tags", StringComparison.OrdinalIgnoreCase) || command.CommandText.Contains("product_model_tags", StringComparison.OrdinalIgnoreCase)) Statements.Enqueue(command.CommandText);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            See(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            See(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            See(command);
            return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
