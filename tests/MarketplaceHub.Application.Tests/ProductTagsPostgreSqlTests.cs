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
// go with their model (a deleted product) and with their tag (a deleted tag); a card the model links move takes its tags along.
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
        var again = await tags.CreateAsync(seed.TenantId, new SaveProductTagCommand("PENYE-BLUZ"), CancellationToken.None);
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
        // The Turkish dotless ı is the same letter for the key: "ıslak" is "Islak".
        Assert.Equal(409, (await tags.CreateAsync(seed.TenantId, new SaveProductTagCommand("ıslak"), CancellationToken.None)).Error!.Status);
        // Another tenant's tag is not found here.
        var otherTag = (await Tags(db).ListAsync(other.TenantId, CancellationToken.None)).Items.Single().Id;
        Assert.Equal(404, (await tags.RenameAsync(seed.TenantId, otherTag, new SaveProductTagCommand("Yeni"), CancellationToken.None)).Error!.Status);
        Assert.Equal(404, (await tags.DeleteAsync(seed.TenantId, otherTag, CancellationToken.None)).Error!.Status);
        Assert.Equal(["Islak", "PENYE BLUZ"], (await tags.ListAsync(seed.TenantId, CancellationToken.None)).Items.Select(tag => tag.Name));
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

    [PostgreSqlFact]
    public async Task A_card_the_model_links_move_takes_its_models_tags_along()
    {
        var seed = await SeedAsync("tag-move");
        var penye = await TagAsync(seed.TenantId, "Penye Bluz");
        var yaz = await TagAsync(seed.TenantId, "Yazlık");
        await using (var db = fixture.CreateContext())
        {
            Assert.True((await Tags(db).AssignAsync(seed.TenantId, new([seed.ModelA[0]], [penye], []), CancellationToken.None)).Succeeded);
            Assert.True((await Tags(db).AssignAsync(seed.TenantId, new([seed.ModelB[0]], [yaz], []), CancellationToken.None)).Succeeded);
        }
        var modelA = await ModelOfAsync(seed.ModelA[0]);
        var modelB = await ModelOfAsync(seed.ModelB[0]);

        // B's only card is given A's code: it joins model A, model B (no card left) goes, and B's tag comes along to A.
        await using (var db = fixture.CreateContext())
        {
            await db.ProductVariants.Where(variant => variant.TenantId == seed.TenantId && variant.ProductId == seed.ModelB[0]).ExecuteUpdateAsync(setters => setters.SetProperty(variant => variant.ModelCode, "TAGA"));
            await ProductModelLinks.ReconcileTenantAsync(db, seed.TenantId, DateTimeOffset.UtcNow, CancellationToken.None);
            Assert.False(await db.ProductModels.AnyAsync(model => model.TenantId == seed.TenantId && model.Id == modelB));
        }
        Assert.Equal(modelA, await ModelOfAsync(seed.ModelB[0]));
        Assert.Equal(new List<(Guid, Guid)> { (modelA, penye), (modelA, yaz) }.OrderBy(x => x.Item2).ToList(), await LinksAsync(seed.TenantId));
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

    // Review M3: the carry runs inside product saves and the startup and nightly link runs, so it must never fail them. A tag deleted
    // while it runs is skipped (the old statement broke the link's key and rolled the save back); a card that is gone, a card still on
    // the model it is said to leave and a model that is not the tenant's carry nothing.
    [PostgreSqlFact]
    public async Task The_carry_skips_a_tag_deleted_meanwhile_and_cards_that_name_no_other_model()
    {
        var seed = await SeedAsync("tag-carry");
        var other = await SeedAsync("tag-carry-other");
        var yaz = await TagAsync(seed.TenantId, "Yazlık");
        var kis = await TagAsync(seed.TenantId, "Kışlık");
        var foreign = await TagAsync(other.TenantId, "Yazlık");
        var modelA = await ModelOfAsync(seed.ModelA[0]);
        var modelB = await ModelOfAsync(seed.ModelB[0]);
        var otherModel = await ModelOfAsync(other.ModelA[0]);
        await using (var db = fixture.CreateContext())
        {
            Assert.True((await Tags(db).AssignAsync(seed.TenantId, new([seed.ModelB[0]], [yaz, kis], []), CancellationToken.None)).Succeeded);
            Assert.True((await Tags(db).AssignAsync(other.TenantId, new([other.ModelA[0]], [foreign], []), CancellationToken.None)).Succeeded);
        }
        await using var deleter = fixture.CreateContext();
        await using var deleting = await deleter.Database.BeginTransactionAsync();
        Assert.Equal(1, await deleter.Set<ProductTag>().Where(tag => tag.TenantId == seed.TenantId && tag.Id == yaz).ExecuteDeleteAsync());

        // A's first card "left" model B (takes B's tags), B's own card is still on B, one card is gone, one names another tenant's model.
        (Guid Card, Guid From)[] moved = [(seed.ModelA[0], modelB), (seed.ModelB[0], modelB), (Guid.CreateVersion7(), modelB), (seed.ModelA[1], otherModel)];
        await using var saver = fixture.CreateContext();
        await using var saving = await saver.Database.BeginTransactionAsync();
        var carry = Task.Run(() => ProductTagCarry.CarryAsync(saver, seed.TenantId, moved, DateTimeOffset.UtcNow, CancellationToken.None));
        await WaitForARowLockWaitAsync();
        Assert.False(carry.IsCompleted);
        await deleting.CommitAsync();
        Assert.Equal(1, await carry);
        await saving.CommitAsync();

        Assert.Equal(new List<(Guid, Guid)> { (modelA, kis), (modelB, kis) }.OrderBy(x => x.Item1).ToList(), await LinksAsync(seed.TenantId));
        Assert.Equal([(otherModel, foreign)], await LinksAsync(other.TenantId));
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
}
