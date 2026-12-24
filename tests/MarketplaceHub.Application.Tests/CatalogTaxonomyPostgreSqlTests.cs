using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Characterization of the catalog taxonomy (categories, brands, attribute values and category requirements) as it
// behaves on 12 Dec 2026, written before it moves out of CatalogService (class split plan, slice K1). The expected
// values are read from the code. The two findings it first pinned (stale leaf flags after a move, a blank name accepted on
// update) were fixed on 12 Dec 2026 and are tested here as the corrected behaviour.
[Collection("postgres-integration")]
public sealed partial class CatalogTaxonomyPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task Categories_AreCreatedUnderTheirParent_AndADuplicateNameUnderTheSameParentIsRefused()
    {
        var tenantId = await SeedTenantAsync();
        try
        {
            await using var db = fixture.CreateContext();
            var service = Service(db);

            var root = Ok(await service.CreateCategoryAsync(tenantId, new CreateCategoryCommand("Giyim", null), CancellationToken.None));
            Assert.Equal(("Giyim", "Giyim", 0, true, true, 1L), (root.Name, root.Path, root.Depth, root.IsLeaf, root.IsActive, root.Version));
            Assert.Null(root.ParentId);

            var child = Ok(await service.CreateCategoryAsync(tenantId, new CreateCategoryCommand(" Elbise ", root.Id), CancellationToken.None));
            Assert.Equal(("Elbise", "Giyim / Elbise", 1, true, root.Id), (child.Name, child.Path, child.Depth, child.IsLeaf, child.ParentId));
            await using (var read = fixture.CreateContext())
            {
                var storedRoot = await read.Categories.AsNoTracking().SingleAsync(x => x.Id == root.Id);
                Assert.Equal((false, 2L), (storedRoot.IsLeaf, storedRoot.Version));
                Assert.Equal("ELBISE", (await read.Categories.AsNoTracking().SingleAsync(x => x.Id == child.Id)).NormalizedName);
            }

            // The same name under the same parent in another case or with a Turkish İ is the same key.
            AssertError(await service.CreateCategoryAsync(tenantId, new CreateCategoryCommand("ELBİSE", root.Id), CancellationToken.None), "CATEGORY_DUPLICATE", 409);
            // Under another parent (here: the root level) the name is free.
            Assert.Null(Ok(await service.CreateCategoryAsync(tenantId, new CreateCategoryCommand("Elbise", null), CancellationToken.None)).ParentId);

            AssertError(await service.CreateCategoryAsync(tenantId, new CreateCategoryCommand("   ", null), CancellationToken.None), "VALIDATION_FAILED", 422, "name");
            AssertError(await service.CreateCategoryAsync(tenantId, new CreateCategoryCommand(new string('k', 161), null), CancellationToken.None), "VALIDATION_FAILED", 422, "name");
            AssertError(await service.CreateCategoryAsync(tenantId, new CreateCategoryCommand("Yeni", Guid.CreateVersion7()), CancellationToken.None), "RESOURCE_NOT_FOUND", 404);
            AssertError(await service.GetCategoryAsync(Guid.CreateVersion7(), root.Id, CancellationToken.None), "RESOURCE_NOT_FOUND", 404);
            Assert.Equal(root.Id, Ok(await service.GetCategoryAsync(tenantId, root.Id, CancellationToken.None)).Id);
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    [PostgreSqlFact]
    public async Task AnInactiveCategoryOfTheSameName_IsReopenedInsteadOfAddingAnother()
    {
        var tenantId = await SeedTenantAsync();
        try
        {
            await using var db = fixture.CreateContext();
            var service = Service(db);
            var created = Ok(await service.CreateCategoryAsync(tenantId, new CreateCategoryCommand("Aksesuar", null), CancellationToken.None));
            var closed = Ok(await service.UpdateCategoryAsync(tenantId, created.Id, created.Version, new UpdateCategoryCommand("Aksesuar", null, false), CancellationToken.None));
            Assert.Equal((false, 2L), (closed.IsActive, closed.Version));

            var reopened = Ok(await service.CreateCategoryAsync(tenantId, new CreateCategoryCommand("aksesuar", null), CancellationToken.None));
            Assert.Equal((created.Id, "aksesuar", "aksesuar", true, true, 3L), (reopened.Id, reopened.Name, reopened.Path, reopened.IsActive, reopened.IsLeaf, reopened.Version));
            await using var read = fixture.CreateContext();
            Assert.Equal(1, await read.Categories.CountAsync(x => x.TenantId == tenantId));
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    [PostgreSqlFact]
    public async Task UpdatingACategory_RefusesCyclesStaleVersionsAndSiblingNames_AndRebuildsTheDescendantsPaths()
    {
        var tenantId = await SeedTenantAsync();
        try
        {
            await using var db = fixture.CreateContext();
            var service = Service(db);
            var a = Ok(await service.CreateCategoryAsync(tenantId, new CreateCategoryCommand("A", null), CancellationToken.None));
            var b = Ok(await service.CreateCategoryAsync(tenantId, new CreateCategoryCommand("B", a.Id), CancellationToken.None));
            var c = Ok(await service.CreateCategoryAsync(tenantId, new CreateCategoryCommand("C", b.Id), CancellationToken.None));
            Ok(await service.CreateCategoryAsync(tenantId, new CreateCategoryCommand("D", a.Id), CancellationToken.None));
            Assert.Equal("A / B / C", c.Path);
            var bVersion = (await db.Categories.AsNoTracking().SingleAsync(x => x.Id == b.Id)).Version;

            AssertError(await service.UpdateCategoryAsync(tenantId, b.Id, bVersion + 5, new UpdateCategoryCommand("B", a.Id, true), CancellationToken.None), "CONCURRENCY_CONFLICT", 412);
            var self = AssertError(await service.UpdateCategoryAsync(tenantId, b.Id, bVersion, new UpdateCategoryCommand("B", b.Id, true), CancellationToken.None), "CATEGORY_PARENT_CYCLE", 409);
            Assert.Equal("Kategori kendisinin üst kategorisi olamaz.", self.Message);
            var below = AssertError(await service.UpdateCategoryAsync(tenantId, b.Id, bVersion, new UpdateCategoryCommand("B", c.Id, true), CancellationToken.None), "CATEGORY_PARENT_CYCLE", 409);
            Assert.Equal("Kategori kendi altına taşınamaz.", below.Message);
            AssertError(await service.UpdateCategoryAsync(tenantId, b.Id, bVersion, new UpdateCategoryCommand("d", a.Id, true), CancellationToken.None), "CATEGORY_DUPLICATE", 409);
            AssertError(await service.UpdateCategoryAsync(tenantId, b.Id, bVersion, new UpdateCategoryCommand("B", Guid.CreateVersion7(), true), CancellationToken.None), "RESOURCE_NOT_FOUND", 404);
            AssertError(await service.UpdateCategoryAsync(tenantId, Guid.CreateVersion7(), 1, new UpdateCategoryCommand("B", null, true), CancellationToken.None), "RESOURCE_NOT_FOUND", 404);

            var renamed = Ok(await service.UpdateCategoryAsync(tenantId, b.Id, bVersion, new UpdateCategoryCommand(" Bx ", a.Id, true), CancellationToken.None));
            Assert.Equal(("Bx", "A / Bx", 1, bVersion + 1), (renamed.Name, renamed.Path, renamed.Depth, renamed.Version));
            await using var read = fixture.CreateContext();
            var storedC = await read.Categories.AsNoTracking().SingleAsync(x => x.Id == c.Id);
            Assert.Equal(("A / Bx / C", 2, c.Version + 1), (storedC.Path, storedC.Depth, storedC.Version));
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    // A parent is a leaf while no active category sits under it, also right after a move, a switch-off or a switch-on: the
    // edited category counts where it goes and as what it becomes, not where the database still holds it before the save.
    [PostgreSqlFact]
    public async Task MovingSwitchingOffAndOnACategory_SetsBothParentsLeafFlags()
    {
        var tenantId = await SeedTenantAsync();
        try
        {
            await using var db = fixture.CreateContext();
            var service = Service(db);
            var first = Ok(await service.CreateCategoryAsync(tenantId, new CreateCategoryCommand("Kök 1", null), CancellationToken.None));
            var second = Ok(await service.CreateCategoryAsync(tenantId, new CreateCategoryCommand("Kök 2", null), CancellationToken.None));
            var moved = Ok(await service.CreateCategoryAsync(tenantId, new CreateCategoryCommand("Alt", first.Id), CancellationToken.None));
            var other = Ok(await service.CreateCategoryAsync(tenantId, new CreateCategoryCommand("Diğer", first.Id), CancellationToken.None));

            // Moved under the second root: that root is no longer a leaf; the first keeps its other child.
            var result = Ok(await service.UpdateCategoryAsync(tenantId, moved.Id, moved.Version, new UpdateCategoryCommand("Alt", second.Id, true), CancellationToken.None));
            Assert.Equal(("Kök 2 / Alt", 1, second.Id), (result.Path, result.Depth, result.ParentId));
            Assert.Equal((false, 3L), await LeafAsync(first.Id));
            Assert.Equal((false, 2L), await LeafAsync(second.Id));

            // The first root's last active child is switched off: it is a leaf; switched on again: it is not.
            Ok(await service.UpdateCategoryAsync(tenantId, other.Id, other.Version, new UpdateCategoryCommand("Diğer", first.Id, false), CancellationToken.None));
            Assert.Equal((true, 4L), await LeafAsync(first.Id));
            Ok(await service.UpdateCategoryAsync(tenantId, other.Id, other.Version + 1, new UpdateCategoryCommand("Diğer", first.Id, true), CancellationToken.None));
            Assert.Equal((false, 5L), await LeafAsync(first.Id));

            // The second root's only child goes to the root level: the second root is a leaf again.
            Ok(await service.UpdateCategoryAsync(tenantId, moved.Id, result.Version, new UpdateCategoryCommand("Alt", null, true), CancellationToken.None));
            Assert.Equal((true, 3L), await LeafAsync(second.Id));
            Assert.Equal((false, 5L), await LeafAsync(first.Id));
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    // Create and update share one name rule: trimmed, 1-160 characters, VALIDATION_FAILED on "name" otherwise.
    [PostgreSqlFact]
    public async Task UpdatingACategory_RefusesABlankOrTooLongNameLikeCreating()
    {
        var tenantId = await SeedTenantAsync();
        try
        {
            await using var db = fixture.CreateContext();
            var service = Service(db);
            var created = Ok(await service.CreateCategoryAsync(tenantId, new CreateCategoryCommand("Ayakkabı", null), CancellationToken.None));
            var createBlank = AssertError(await service.CreateCategoryAsync(tenantId, new CreateCategoryCommand("   ", null), CancellationToken.None), "VALIDATION_FAILED", 422, "name");
            var updateBlank = AssertError(await service.UpdateCategoryAsync(tenantId, created.Id, created.Version, new UpdateCategoryCommand("   ", null, true), CancellationToken.None), "VALIDATION_FAILED", 422, "name");
            Assert.Equal(createBlank.Message, updateBlank.Message);
            AssertError(await service.UpdateCategoryAsync(tenantId, created.Id, created.Version, new UpdateCategoryCommand(new string('k', 161), null, true), CancellationToken.None), "VALIDATION_FAILED", 422, "name");
            Assert.Equal(("Ayakkabı", created.Version), await NameAsync(created.Id));

            var exactly160 = new string('k', 160);
            var renamed = Ok(await service.UpdateCategoryAsync(tenantId, created.Id, created.Version, new UpdateCategoryCommand($" {exactly160} ", null, true), CancellationToken.None));
            Assert.Equal((exactly160, exactly160), (renamed.Name, renamed.Path));
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    private async Task<(bool IsLeaf, long Version)> LeafAsync(Guid id)
    {
        await using var read = fixture.CreateContext();
        var row = await read.Categories.AsNoTracking().SingleAsync(x => x.Id == id);
        return (row.IsLeaf, row.Version);
    }

    private async Task<(string Name, long Version)> NameAsync(Guid id)
    {
        await using var read = fixture.CreateContext();
        var row = await read.Categories.AsNoTracking().SingleAsync(x => x.Id == id);
        return (row.Name, row.Version);
    }

    [PostgreSqlFact]
    public async Task ListingCategories_PagesByTheCursor()
    {
        var tenantId = await SeedTenantAsync();
        try
        {
            await using var db = fixture.CreateContext();
            var service = Service(db);
            var ids = new HashSet<Guid>();
            foreach (var name in new[] { "Bir", "İki", "Üç" }) ids.Add(Ok(await service.CreateCategoryAsync(tenantId, new CreateCategoryCommand(name, null), CancellationToken.None)).Id);

            var first = await service.ListCategoriesAsync(tenantId, 2, null, CancellationToken.None);
            Assert.Equal(2, first.Items.Count);
            Assert.True(first.HasMore);
            Assert.NotNull(first.NextCursor);
            var second = await service.ListCategoriesAsync(tenantId, 2, first.NextCursor, CancellationToken.None);
            Assert.Single(second.Items);
            Assert.False(second.HasMore);
            Assert.Null(second.NextCursor);
            Assert.True(ids.SetEquals(first.Items.Concat(second.Items).Select(x => x.Id)));
            await Assert.ThrowsAsync<ArgumentException>(() => service.ListCategoriesAsync(tenantId, 2, "not-a-cursor", CancellationToken.None));
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    [PostgreSqlFact]
    public async Task Brands_AreOneNameKey_AndAClosedBrandIsNotOpenedAgainByANewOne()
    {
        var tenantId = await SeedTenantAsync();
        try
        {
            await using var db = fixture.CreateContext();
            var service = Service(db);
            var brand = Ok(await service.CreateBrandAsync(tenantId, new CreateBrandCommand(" Gümüş Moda "), CancellationToken.None));
            Assert.Equal(("Gümüş Moda", true, 1L), (brand.Name, brand.IsActive, brand.Version));
            await using (var read = fixture.CreateContext())
                Assert.Equal("GUMUS-MODA", (await read.Brands.AsNoTracking().SingleAsync(x => x.Id == brand.Id)).NormalizedName);

            var duplicate = AssertError(await service.CreateBrandAsync(tenantId, new CreateBrandCommand("GUMUS-MODA"), CancellationToken.None), "BRAND_DUPLICATE", 409);
            Assert.Equal("Bu marka zaten var.", duplicate.Message);
            AssertError(await service.CreateBrandAsync(tenantId, new CreateBrandCommand(""), CancellationToken.None), "VALIDATION_FAILED", 422, "name");
            AssertError(await service.CreateBrandAsync(tenantId, new CreateBrandCommand(new string('m', 161)), CancellationToken.None), "VALIDATION_FAILED", 422, "name");

            var closed = Ok(await service.UpdateBrandAsync(tenantId, brand.Id, brand.Version, new UpdateBrandCommand("Gümüş Moda", false), CancellationToken.None));
            Assert.Equal((false, 2L), (closed.IsActive, closed.Version));
            AssertError(await service.CreateBrandAsync(tenantId, new CreateBrandCommand("gümüş moda"), CancellationToken.None), "BRAND_DUPLICATE", 409);

            var other = Ok(await service.CreateBrandAsync(tenantId, new CreateBrandCommand("Ravencia"), CancellationToken.None));
            AssertError(await service.UpdateBrandAsync(tenantId, other.Id, other.Version, new UpdateBrandCommand("Gumus Moda", true), CancellationToken.None), "BRAND_DUPLICATE", 409);
            AssertError(await service.UpdateBrandAsync(tenantId, other.Id, other.Version + 1, new UpdateBrandCommand("Ravencia 2", true), CancellationToken.None), "CONCURRENCY_CONFLICT", 412);
            var renamed = Ok(await service.UpdateBrandAsync(tenantId, other.Id, other.Version, new UpdateBrandCommand(" Ravencia 2 ", true), CancellationToken.None));
            Assert.Equal(("Ravencia 2", 2L), (renamed.Name, renamed.Version));
            AssertError(await service.GetBrandAsync(Guid.CreateVersion7(), brand.Id, CancellationToken.None), "RESOURCE_NOT_FOUND", 404);
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    [PostgreSqlFact]
    public async Task AttributeValues_AreAddedReorderedClosedAndReopened()
    {
        var tenantId = await SeedTenantAsync();
        try
        {
            await using var db = fixture.CreateContext();
            var service = Service(db);
            var attribute = Ok(await service.CreateAttributeAsync(tenantId, new CreateAttributeCommand("kumas", "Kumaş", "TEXT", null, null, []), CancellationToken.None));
            Assert.Equal(("KUMAS", "TEXT", 1L), (attribute.Code, attribute.DataType, attribute.Version));

            // A text attribute that gets values becomes a single select; each value goes after the highest sort order.
            var added = Ok(await service.AddAttributeValuesAsync(tenantId, attribute.Id, [new("Pamuk", 9), new(" Keten ", 9)], CancellationToken.None));
            Assert.Equal(("SINGLE_SELECT", "SINGLE", 2L), (added.DataType, added.SelectionMode, added.Version));
            Assert.Equal([("Pamuk", 0, true), ("Keten", 1, true)], added.Values.Select(x => (x.Value, x.SortOrder, x.IsActive)));
            var pamuk = added.Values[0].Id;
            var keten = added.Values[1].Id;

            AssertError(await service.AddAttributeValuesAsync(tenantId, attribute.Id, [new("PAMUK", 0)], CancellationToken.None), "ATTRIBUTE_VALUE_DUPLICATE", 409);
            AssertError(await service.AddAttributeValuesAsync(tenantId, attribute.Id, [new("Saten", 0), new("saten", 1)], CancellationToken.None), "VALIDATION_FAILED", 422, "values");
            AssertError(await service.AddAttributeValuesAsync(tenantId, attribute.Id, [], CancellationToken.None), "VALIDATION_FAILED", 422, "values");
            AssertError(await service.AddAttributeValuesAsync(tenantId, Guid.CreateVersion7(), [new("Saten", 0)], CancellationToken.None), "RESOURCE_NOT_FOUND", 404);

            var closed = Ok(await service.DeactivateAttributeValueAsync(tenantId, attribute.Id, pamuk, CancellationToken.None));
            Assert.Equal(3L, closed.Version);
            Assert.False(closed.Values.Single(x => x.Id == pamuk).IsActive);
            AssertError(await service.DeactivateAttributeValueAsync(tenantId, attribute.Id, Guid.CreateVersion7(), CancellationToken.None), "ATTRIBUTE_VALUE_NOT_FOUND", 404);

            // The order names every active value exactly once; the closed value keeps its sort order and is still listed.
            AssertError(await service.ReorderAttributeValuesAsync(tenantId, attribute.Id, 3, new ReorderAttributeValuesCommand([]), CancellationToken.None), "VALIDATION_FAILED", 422, "valueIds");
            AssertError(await service.ReorderAttributeValuesAsync(tenantId, attribute.Id, 3, new ReorderAttributeValuesCommand([keten, keten]), CancellationToken.None), "VALIDATION_FAILED", 422, "valueIds");
            AssertError(await service.ReorderAttributeValuesAsync(tenantId, attribute.Id, 3, new ReorderAttributeValuesCommand([keten, pamuk]), CancellationToken.None), "VALIDATION_FAILED", 422, "valueIds");
            AssertError(await service.ReorderAttributeValuesAsync(tenantId, attribute.Id, 2, new ReorderAttributeValuesCommand([keten]), CancellationToken.None), "CONCURRENCY_CONFLICT", 412);
            var reordered = Ok(await service.ReorderAttributeValuesAsync(tenantId, attribute.Id, 3, new ReorderAttributeValuesCommand([keten]), CancellationToken.None));
            Assert.Equal(4L, reordered.Version);
            Assert.True(new HashSet<(Guid, int, bool)> { (pamuk, 0, false), (keten, 0, true) }.SetEquals(reordered.Values.Select(x => (x.Id, x.SortOrder, x.IsActive))));
            Assert.Equal(2, reordered.Values.Count);

            // Adding a closed value's name opens that value again after the highest sort order (here 0 + 1).
            var reopened = Ok(await service.AddAttributeValuesAsync(tenantId, attribute.Id, [new("PAMUK", 0)], CancellationToken.None));
            var pamukView = reopened.Values.Single(x => x.Id == pamuk);
            Assert.Equal(("PAMUK", 1, true, 5L), (pamukView.Value, pamukView.SortOrder, pamukView.IsActive, reopened.Version));
            Assert.Equal(2, reopened.Values.Count);

            var number = Ok(await service.CreateAttributeAsync(tenantId, new CreateAttributeCommand("en", "En", "NUMBER", null, "cm", []), CancellationToken.None));
            AssertError(await service.AddAttributeValuesAsync(tenantId, number.Id, [new("10", 0)], CancellationToken.None), "VALIDATION_FAILED", 422, "values");
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    // L12-03: the name of a removed value is refused with what to do about it, and names longer than their column by their
    // field; both were an unexpected error (500) of the database.
    [PostgreSqlFact]
    public async Task AValueRenamedToARemovedOnesName_AndNamesLongerThanTheirColumn_AreRefusedByName()
    {
        var tenantId = await SeedTenantAsync();
        try
        {
            await using var db = fixture.CreateContext();
            var service = Service(db);
            var attribute = Ok(await service.CreateAttributeAsync(tenantId, new CreateAttributeCommand("kumas", "Kumaş", "SINGLE_SELECT", "SINGLE", null, [new("Pamuk", 0), new("Keten", 1)]), CancellationToken.None));
            var keten = attribute.Values.Single(x => x.Value == "Keten").Id;
            Ok(await service.DeactivateAttributeValueAsync(tenantId, attribute.Id, attribute.Values.Single(x => x.Value == "Pamuk").Id, CancellationToken.None));

            var removed = AssertError(await service.UpdateAttributeValueAsync(tenantId, attribute.Id, keten, 2, new UpdateAttributeValueCommand("pamuk", 1), CancellationToken.None), "ATTRIBUTE_VALUE_DUPLICATE", 409);
            Assert.Equal("\"Pamuk\" adı bu özellikten daha önce kaldırılmış bir değere ait. Bu adı kullanmak için \"Pamuk\" değerini yeniden ekleyin.", removed.Message);
            Assert.Equal("Keten kumaş", Ok(await service.UpdateAttributeValueAsync(tenantId, attribute.Id, keten, 2, new UpdateAttributeValueCommand("Keten kumaş", 1), CancellationToken.None)).Values.Single(x => x.Id == keten).Value);

            var longValue = new string('d', 321);
            AssertError(await service.UpdateAttributeValueAsync(tenantId, attribute.Id, keten, 3, new UpdateAttributeValueCommand(longValue, 1), CancellationToken.None), "VALIDATION_FAILED", 422, "value");
            AssertError(await service.AddAttributeValuesAsync(tenantId, attribute.Id, [new(longValue, 0)], CancellationToken.None), "VALIDATION_FAILED", 422, "values");
            AssertError(await service.CreateAttributeAsync(tenantId, new CreateAttributeCommand("uzun", "Uzun", "SINGLE_SELECT", "SINGLE", null, [new(longValue, 0)]), CancellationToken.None), "VALIDATION_FAILED", 422, "values");
            AssertError(await service.CreateAttributeAsync(tenantId, new CreateAttributeCommand("uzun", new string('a', 161), "TEXT", null, null, []), CancellationToken.None), "VALIDATION_FAILED", 422, "name");
            AssertError(await service.CreateAttributeAsync(tenantId, new CreateAttributeCommand("bos", " ", "TEXT", null, null, []), CancellationToken.None), "VALIDATION_FAILED", 422, "name");
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    [PostgreSqlFact]
    public async Task ReplacingRequirements_ChecksTheListAndTheVersion_AndTheCacheKeepsItsCopyUntilItIsCleared()
    {
        var tenantId = await SeedTenantAsync();
        try
        {
            await using var db = fixture.CreateContext();
            var cache = new CategoryRequirementsCache(new MemoryCache(new MemoryCacheOptions { SizeLimit = 100 }));
            cache.SetActive(true);
            var service = Service(db, cache);
            var category = Ok(await service.CreateCategoryAsync(tenantId, new CreateCategoryCommand("Elbise", null), CancellationToken.None));
            var colour = Ok(await service.CreateAttributeAsync(tenantId, new CreateAttributeCommand("renk", "Renk", "SINGLE_SELECT", "SINGLE", null, [new("Mavi", 0)]), CancellationToken.None));
            var size = Ok(await service.CreateAttributeAsync(tenantId, new CreateAttributeCommand("beden", "Beden", "SINGLE_SELECT", "SINGLE", null, [new("M", 0)]), CancellationToken.None));
            var fabric = Ok(await service.CreateAttributeAsync(tenantId, new CreateAttributeCommand("kumas", "Kumaş", "TEXT", null, null, []), CancellationToken.None));
            var closed = Ok(await service.CreateAttributeAsync(tenantId, new CreateAttributeCommand("eski", "Eski", "TEXT", null, null, []), CancellationToken.None));
            Ok(await service.DeactivateAttributeAsync(tenantId, closed.Id, closed.Version, CancellationToken.None));

            AssertError(await service.ReplaceRequirementsAsync(tenantId, category.Id, category.Version + 1, [], CancellationToken.None), "CONCURRENCY_CONFLICT", 412);
            AssertError(await service.ReplaceRequirementsAsync(tenantId, Guid.CreateVersion7(), 1, [], CancellationToken.None), "RESOURCE_NOT_FOUND", 404);
            AssertError(await service.ReplaceRequirementsAsync(tenantId, category.Id, category.Version, [new(colour.Id, true, false, 0), new(colour.Id, false, false, 1)], CancellationToken.None), "VALIDATION_FAILED", 422, "requirements");
            AssertError(await service.ReplaceRequirementsAsync(tenantId, category.Id, category.Version, [new(colour.Id, true, false, 0, "OPTION"), new(size.Id, true, false, 1, "option"), new(fabric.Id, false, false, 2, " Option ")], CancellationToken.None), "VALIDATION_FAILED", 422, "requirements");
            AssertError(await service.ReplaceRequirementsAsync(tenantId, category.Id, category.Version, [new(closed.Id, true, false, 0)], CancellationToken.None), "VALIDATION_FAILED", 422, "requirements");

            Ok(await service.ReplaceRequirementsAsync(tenantId, category.Id, category.Version, [new(colour.Id, true, false, 0, " option ")], CancellationToken.None));
            var first = Ok(await service.GetRequirementsAsync(tenantId, category.Id, CancellationToken.None));
            var only = Assert.Single(first);
            Assert.Equal((colour.Id, true, "OPTION", false), (only.AttributeId, only.IsRequired, only.Role, only.IsWebColor));
            Assert.Equal(["OPTION"], only.Attribute.Roles!);
            Assert.Same(first, Ok(await service.GetRequirementsAsync(tenantId, category.Id, CancellationToken.None)));
            await using (var read = fixture.CreateContext())
            {
                Assert.Equal(category.Version + 1, (await read.Categories.AsNoTracking().SingleAsync(x => x.Id == category.Id)).Version);
                Assert.Equal("OPTION", (await read.CategoryAttributeRequirements.AsNoTracking().SingleAsync(x => x.CategoryId == category.Id)).Role);
            }

            // The replace itself leaves the cached copy (the change listener clears it on the committed write); once
            // cleared, the new list is read.
            Ok(await service.ReplaceRequirementsAsync(tenantId, category.Id, category.Version + 1, [new(fabric.Id, false, true, 0), new(size.Id, true, false, 1)], CancellationToken.None));
            Assert.Same(first, Ok(await service.GetRequirementsAsync(tenantId, category.Id, CancellationToken.None)));
            cache.InvalidateAll();
            var replaced = Ok(await service.GetRequirementsAsync(tenantId, category.Id, CancellationToken.None));
            Assert.Equal([(fabric.Id, false, "ATTRIBUTE"), (size.Id, true, "ATTRIBUTE")], replaced.Select(x => (x.AttributeId, x.IsRequired, x.Role)));
            AssertError(await service.GetRequirementsAsync(tenantId, Guid.CreateVersion7(), CancellationToken.None), "RESOURCE_NOT_FOUND", 404);
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    private CatalogService Service(AppDbContext db, CategoryRequirementsCache? cache = null) =>
        CatalogServiceGraph.Create(db, new CursorCodec(new EphemeralDataProtectionProvider(), TimeProvider.System), new ConfigurationBuilder().Build(), fixture.TimeProvider, new MemoryCache(new MemoryCacheOptions()), cache);

    private static T Ok<T>(ServiceResult<T> result)
    {
        Assert.True(result.Succeeded, result.Error?.Message);
        return result.Value!;
    }

    private static ServiceError AssertError<T>(ServiceResult<T> result, string code, int status, string? field = null)
    {
        Assert.False(result.Succeeded);
        var error = result.Error!;
        Assert.Equal((code, status), (error.Code, error.Status));
        if (field is not null) Assert.True(error.FieldErrors?.ContainsKey(field), $"{code} names no field {field}.");
        return error;
    }

    private async Task<Guid> SeedTenantAsync()
    {
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"catalog-taxonomy-{Guid.NewGuid():N}", DisplayName = "catalog-taxonomy", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync();
        return tenant.Id;
    }

    private async Task CleanupAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.CategoryAttributeRequirements.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.AttributeValues.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.AttributeDefinitions.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        // Children first: a category's parent link is a restricting foreign key.
        while (await db.Categories.Where(x => x.TenantId == tenantId && !db.Categories.Any(child => child.TenantId == tenantId && child.ParentId == x.Id)).ExecuteDeleteAsync() > 0)
        {
        }
        await db.Brands.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(x => x.Id == tenantId).ExecuteDeleteAsync();
    }
}
