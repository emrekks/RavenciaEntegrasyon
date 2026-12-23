using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Toplu Değer Ata for Kategori: the fill-empty run, the preview and the overwrite (the other fields are in
// PostgreSqlTenantIsolationTests.BulkFieldFillEmpty).
public sealed partial class PostgreSqlTenantIsolationTests
{
    [PostgreSqlFact]
    public async Task BulkField_CategoryFillsTheEmptyModel_AndReplacesAHeldOneOnlyWithOverwrite()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var world = await SeedFillWorldAsync(db, "bulk-fill-category");
        var other = new Category { Id = Guid.CreateVersion7(), TenantId = world.Tenant.Id, Name = "Gömlek", NormalizedName = "GOMLEK", Path = "Gömlek", IsLeaf = true, IsActive = true, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };
        db.Categories.Add(other);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var service = CatalogServiceGraph.Create(db, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider, new MemoryCache(new MemoryCacheOptions()));
        var selected = new[] { world.Filled[0].Id, world.Empty[0].Id };
        async Task<Guid?[]> Categories(Product[] cards)
        {
            db.ChangeTracker.Clear();
            var held = new List<Guid?>();
            foreach (var card in cards) held.Add((await BulkFieldStateAsync(db, card.Id)).CategoryId);
            return [.. held];
        }
        async Task<BulkProductFieldPreview?> Preview(Guid category) =>
            (await new ProductBulkFieldPreviewService(db).PreviewAsync(world.Tenant.Id, new BulkProductFieldPreviewCommand(selected, BulkProductFields.Category, category.ToString("D")), CancellationToken.None)).Value;

        // Two models, one without a category; the other holds the first category, which only another one would overwrite.
        Assert.Equal(new(2, 1, 1), await Preview(other.Id));
        Assert.Equal(new(2, 1, 0), await Preview(world.Category.Id));

        var fill = await service.BulkSetFieldAsync(world.Tenant.Id, new BulkProductFieldCommand(selected, BulkProductFields.Category, other.Id.ToString("D")), CancellationToken.None);
        Assert.True(fill.Succeeded, fill.Error?.Message);
        Assert.Equal((2, 1, 0), (fill.Value!.UpdatedCount, fill.Value.LeftFilledModels, fill.Value.OverwrittenModels));
        Assert.Equal([world.Category.Id, world.Category.Id], await Categories(world.Filled));
        Assert.Equal([other.Id, other.Id], await Categories(world.Empty));

        var overwrite = await service.BulkSetFieldAsync(world.Tenant.Id, new BulkProductFieldCommand(selected, BulkProductFields.Category, other.Id.ToString("D"), Overwrite: true), CancellationToken.None);
        Assert.True(overwrite.Succeeded, overwrite.Error?.Message);
        // The model filled above already holds it: only the other one is written over.
        Assert.Equal((2, 2, 0, 1), (overwrite.Value!.UpdatedCount, overwrite.Value.UnchangedCount, overwrite.Value.LeftFilledModels, overwrite.Value.OverwrittenModels));
        Assert.Equal([other.Id, other.Id], await Categories(world.Filled));
    }
}
