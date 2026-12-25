using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// One name, one brand (owner decision 12 Nov 2026): Platformdan Ürün Aktar (by name, no brand id) and the file import
// (the products Excel, which reads names through PanelBrandByName in one batch) land every spelling of a
// name on the same panel brand, never revive a switched-off one and open the same new one.
public sealed partial class PostgreSqlTenantIsolationTests
{
    // VD3-2 (owner, 24 Dec 2026): a brand switched off in the panel comes back, by its mapping or by its name, only with a pull that
    // has "Mevcut Ürün Bilgilerini Güncelle" ticked.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ImportBrand_ASwitchedOffBrand_ComesBackOnlyWithATickedPull(bool ticked)
    {
        var (mapped, named) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var seed = await SeedImportBrandTenantAsync("import-brand-closed", (db, tenant, connection, brandSnapshotId) =>
        {
            db.Brands.AddRange(
                new Brand { Id = mapped, TenantId = tenant.Id, Name = "Eşli Marka", NormalizedName = CatalogKeyNormalizer.Key("Eşli Marka"), IsActive = false, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 },
                new Brand { Id = named, TenantId = tenant.Id, Name = "Adıyla Marka", NormalizedName = CatalogKeyNormalizer.Key("Adıyla Marka"), IsActive = false, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 });
            db.BrandMappings.Add(new BrandMapping { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = brandSnapshotId, LocalId = mapped, ScopeExternalId = "", ExternalId = "300", Status = "VERIFIED", VerifiedAt = fixture.Now, Version = 1 });
        });
        try
        {
            await RunImportBrandSyncAsync(seed, $"{{\"full\":true,\"updateExistingProducts\":true,\"rewriteUnchanged\":{(ticked ? "true" : "false")}}}",
                ImportBrandListing("closed-1", "300", "Eşli Marka", "CLS-1"), ImportBrandListing("closed-2", "301", "Adıyla Marka", "CLS-2"));

            await using var db = fixture.CreateContext();
            var brands = await db.Brands.AsNoTracking().Where(row => row.TenantId == seed.Tenant.Id).ToListAsync();
            Assert.Equal(2, brands.Count);
            Assert.All(brands, brand => Assert.Equal(ticked, brand.IsActive));
            var given = await db.Products.AsNoTracking().Where(row => row.TenantId == seed.Tenant.Id).OrderBy(row => row.Title).Select(row => row.BrandId).ToListAsync();
            Assert.Equal(ticked ? [mapped, named] : new Guid?[] { null, null }, given);
            Assert.Equal(ticked ? 2 : 1, await db.BrandMappings.CountAsync(row => row.TenantId == seed.Tenant.Id));
            Assert.Equal(ticked ? 0 : 2, await db.OperationalIssues.CountAsync(row => row.TenantId == seed.Tenant.Id && row.Code == ImportedBrandRule.IssueCode && row.Status != IssueStatus.Resolved));
        }
        finally { await CleanImportBrandTenantAsync(seed.Tenant.Id); }
    }

    // The next product of that name before the save finds the brand open, not the stored closed copy.
    [PostgreSqlFact]
    public async Task BrandByName_AReopenedBrand_IsOpenForTheNextProductBeforeTheSave()
    {
        var closed = Guid.CreateVersion7();
        var seed = await SeedImportBrandTenantAsync("import-brand-reopen", (db, tenant, _, _) =>
            db.Brands.Add(new Brand { Id = closed, TenantId = tenant.Id, Name = "Kapalı Marka", NormalizedName = CatalogKeyNormalizer.Key("Kapalı Marka"), IsActive = false, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 }));
        try
        {
            await using var db = fixture.CreateContext();
            for (var product = 0; product < 2; product++)
                Assert.Equal(closed, (await new PanelBrandByName(db, seed.Tenant.Id).FindOrCreateAsync("Kapalı Marka", fixture.Now, CancellationToken.None, reopenClosed: true)).Brand?.Id);
        }
        finally { await CleanImportBrandTenantAsync(seed.Tenant.Id); }
    }

    [PostgreSqlFact]
    public async Task BrandByName_TheMarketplaceImportAndTheFileImports_LandEveryNameOnTheSameBrand()
    {
        var active = Guid.CreateVersion7();
        var legacy = Guid.CreateVersion7();
        var switchedOff = Guid.CreateVersion7();
        var seed = await SeedImportBrandTenantAsync("brand-by-name", (db, tenant, _, _) => db.Brands.AddRange(
            new Brand { Id = active, TenantId = tenant.Id, Name = "Gümüş Moda", NormalizedName = CatalogKeyNormalizer.Key("Gümüş Moda"), IsActive = true, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 },
            // Stored before the shared key, in the old panel form.
            new Brand { Id = legacy, TenantId = tenant.Id, Name = "Kırmızı Ev", NormalizedName = CatalogKeyNormalizer.Legacy("Kırmızı Ev"), IsActive = true, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 },
            new Brand { Id = switchedOff, TenantId = tenant.Id, Name = "Kapalı Marka", NormalizedName = CatalogKeyNormalizer.Key("Kapalı Marka"), IsActive = false, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 }));
        string[] names = ["gumus-moda", "kırmızı ev", "kapali marka", "Yepyeni Marka"];
        try
        {
            // The marketplace path: listings without a brand id are matched by name.
            await RunImportBrandSyncAsync(seed, "{\"full\":true,\"updateExistingProducts\":true}",
                [.. names.Select((name, index) => ImportBrandListing($"by-name-{index}", null, name, $"BYN-{index}"))]);

            await using var db = fixture.CreateContext();
            var byListing = await db.ProductVariants.AsNoTracking().Where(row => row.TenantId == seed.Tenant.Id)
                .Join(db.Products.AsNoTracking(), variant => variant.ProductId, product => product.Id, (variant, product) => new { variant.Sku, product.BrandId })
                .ToDictionaryAsync(row => row.Sku, row => row.BrandId);
            var opened = await db.Brands.AsNoTracking().SingleAsync(row => row.TenantId == seed.Tenant.Id && row.Name == "Yepyeni Marka");
            Guid?[] expected = [active, legacy, null, opened.Id];
            Assert.Equal(expected, names.Select((_, index) => byListing[$"BYN-{index}"]));

            // The file-import path (one batch, as the Excel reads a file) gives the same answer for every name,
            // and opens nothing new.
            var lookup = new PanelBrandByName(db, seed.Tenant.Id);
            await lookup.PreloadAsync([.. names, "Gümüş Moda", " gümüş   moda "], CancellationToken.None);
            var matches = new List<PanelBrandByName.Match>();
            foreach (var name in names) matches.Add(await lookup.FindOrCreateAsync(name, fixture.Now, CancellationToken.None));
            Assert.Equal(expected, matches.Select(match => match.Id));
            Assert.Equal(switchedOff, matches[2].SwitchedOff!.Id);
            Assert.All(matches, match => Assert.False(match.Created));
            Assert.Equal(active, (await lookup.FindAsync(" gümüş   moda ", CancellationToken.None)).Id);
            Assert.Equal(4, await db.Brands.CountAsync(row => row.TenantId == seed.Tenant.Id));
        }
        finally { await CleanImportBrandTenantAsync(seed.Tenant.Id); }
    }
}
