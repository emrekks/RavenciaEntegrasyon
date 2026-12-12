using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The classes CatalogService was split into (K1-K6), each built here on its own instead of through the facade, on a tenant
// of their own. Each test pins a decision the facade tests do not reach; a test tagged Finding pins today's behaviour
// where it is probably not what was meant (left unchanged, reported).
public sealed partial class CatalogTaxonomyPostgreSqlTests
{
    private CatalogTaxonomyService Taxonomy(AppDbContext db) =>
        new(db, new CursorCodec(new EphemeralDataProtectionProvider(), TimeProvider.System), fixture.TimeProvider, requirementsCache: null);

    private sealed record CardSeed(Guid TenantId, PlatformConnection Connection, Product Product, ProductVariant[] Variants);

    // A card with the given variant signatures on a Trendyol connection (writes closed), nothing else tied to it.
    private async Task<CardSeed> SeedCardAsync(params string[] signatures)
    {
        var tenantId = await SeedTenantAsync();
        var now = fixture.Now;
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = PlatformCodes.Trendyol,
            Environment = "PRODUCTION",
            DisplayName = "Trendyol direct",
            ExternalStoreId = $"direct-{Guid.NewGuid():N}",
            Status = "ACTIVE",
            ApiVersion = "V1",
            SettingsJson = "{}"
        };
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenantId, Title = "Direkt kart", Description = "Uzun açıklama", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        var variants = signatures.Select((signature, index) => new ProductVariant
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ProductId = product.Id,
            Sku = $"DIRECT-{index}-{Guid.NewGuid():N}"[..20],
            SkuNormalized = $"DIRECT-{index}-{Guid.NewGuid():N}"[..20].ToUpperInvariant(),
            OptionSignature = signature,
            SortOrder = index,
            Weight = 1.2m,
            CostPrice = 50m,
            CreatedAt = now,
            UpdatedAt = now
        }).ToArray();
        await using var db = fixture.CreateContext();
        db.PlatformConnections.Add(connection);
        db.Products.Add(product);
        db.ProductVariants.AddRange(variants);
        await db.SaveChangesAsync();
        return new(tenantId, connection, product, variants);
    }

    private ChannelOffer Offer(CardSeed seed, ProductVariant variant) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = seed.TenantId,
        ConnectionId = seed.Connection.Id,
        VariantId = variant.Id,
        ListPrice = 150m,
        SalePrice = 120m,
        Currency = "TRY",
        VatRate = 20m,
        VatInclusion = "INCLUDED",
        RoundingMode = "HALF_EVEN",
        Status = "ACTIVE"
    };

    private async Task CleanupCardAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.IntegrationOutboxEvents.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ChannelOffers.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ProductVariants.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Products.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await CleanupAsync(tenantId);
    }

    // A brand name is checked the same way on create and on rename (as a category's): trimmed, 1-160 characters; a refused
    // rename stores nothing.
    [PostgreSqlFact]
    public async Task CatalogTaxonomyService_UpdateBrand_RefusesABlankOrTooLongName_AndTrimsAValidOne()
    {
        var tenantId = await SeedTenantAsync();
        try
        {
            await using var db = fixture.CreateContext();
            var taxonomy = Taxonomy(db);
            var brand = Ok(await taxonomy.CreateBrandAsync(tenantId, new CreateBrandCommand("Ravencia"), CancellationToken.None));
            AssertError(await taxonomy.CreateBrandAsync(tenantId, new CreateBrandCommand("   "), CancellationToken.None), "VALIDATION_FAILED", 422, "name");
            AssertError(await taxonomy.CreateBrandAsync(tenantId, new CreateBrandCommand(new string('m', 161)), CancellationToken.None), "VALIDATION_FAILED", 422, "name");

            AssertError(await taxonomy.UpdateBrandAsync(tenantId, brand.Id, brand.Version, new UpdateBrandCommand("   ", true), CancellationToken.None), "VALIDATION_FAILED", 422, "name");
            AssertError(await taxonomy.UpdateBrandAsync(tenantId, brand.Id, brand.Version, new UpdateBrandCommand(new string('m', 161), true), CancellationToken.None), "VALIDATION_FAILED", 422, "name");
            await using (var read = fixture.CreateContext())
            {
                var stored = await read.Brands.AsNoTracking().SingleAsync(x => x.Id == brand.Id);
                Assert.Equal(("Ravencia", brand.Version), (stored.Name, stored.Version));
            }

            var renamed = Ok(await taxonomy.UpdateBrandAsync(tenantId, brand.Id, brand.Version, new UpdateBrandCommand($" {new string('m', 160)} ", true), CancellationToken.None));
            Assert.Equal((new string('m', 160), brand.Version + 1), (renamed.Name, renamed.Version));
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    [PostgreSqlFact]
    public async Task CatalogTaxonomyService_RenameKeepsTheVersionForTheSameName_RefusesAnotherAttributesName_AndDeactivateClosesEveryValue()
    {
        var tenantId = await SeedTenantAsync();
        try
        {
            await using var db = fixture.CreateContext();
            var taxonomy = Taxonomy(db);
            var colour = Ok(await taxonomy.CreateAttributeAsync(tenantId, new CreateAttributeCommand("RENK", "Renk", "SINGLE_SELECT", "SINGLE", null, [new("Siyah", 0), new("Beyaz", 1)]), CancellationToken.None));
            var size = Ok(await taxonomy.CreateAttributeAsync(tenantId, new CreateAttributeCommand("BEDEN", "Beden", "TEXT", null, null, []), CancellationToken.None));

            // The same name (trimmed) saves nothing: the version stays.
            Assert.Equal(colour.Version, Ok(await taxonomy.RenameAttributeAsync(tenantId, colour.Id, colour.Version, new RenameAttributeCommand(" Renk "), CancellationToken.None)).Version);
            // Another active attribute's name, in another case: refused.
            AssertError(await taxonomy.RenameAttributeAsync(tenantId, size.Id, size.Version, new RenameAttributeCommand("RENK"), CancellationToken.None), "ATTRIBUTE_NAME_DUPLICATE", 409);
            AssertError(await taxonomy.RenameAttributeAsync(tenantId, size.Id, size.Version + 1, new RenameAttributeCommand("Ölçü"), CancellationToken.None), "CONCURRENCY_CONFLICT", 412);

            var closed = Ok(await taxonomy.DeactivateAttributeAsync(tenantId, colour.Id, colour.Version, CancellationToken.None));
            Assert.Equal((false, colour.Version + 1), (closed.IsActive, closed.Version));
            Assert.All(closed.Values, value => Assert.False(value.IsActive));
            Assert.Equal(2, closed.Values.Count);
            // Closed: it is no longer found for a rename, and its name is free for another attribute.
            AssertError(await taxonomy.RenameAttributeAsync(tenantId, colour.Id, closed.Version, new RenameAttributeCommand("Renk 2"), CancellationToken.None), "RESOURCE_NOT_FOUND", 404);
            Assert.Equal("Renk", Ok(await taxonomy.RenameAttributeAsync(tenantId, size.Id, size.Version, new RenameAttributeCommand("Renk"), CancellationToken.None)).Name);
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    // Only a defined status name passes the check: a number ("7", "-1", even the defined "2"), a comma list ("Archived, Active")
    // and DRAFT are refused before any card is read; ACTIVE / ARCHIVED in any case still go on (here: no such card).
    [PostgreSqlFact]
    public async Task CatalogBulkEditService_BulkStatus_RefusesANumericOrCombinedStatus()
    {
        var tenantId = await SeedTenantAsync();
        try
        {
            await using var db = fixture.CreateContext();
            var bulk = new CatalogBulkEditService(db, fixture.TimeProvider);
            foreach (var status in new[] { "7", "Archived, Active", "-1", "2", "DRAFT", "draft" })
                AssertError(await bulk.BulkSetStatusAsync(tenantId, new BulkProductStatusCommand([Guid.CreateVersion7()], status), CancellationToken.None), "BULK_PRODUCT_STATUS_INVALID", 422);
            foreach (var status in new[] { "ACTIVE", "archived", " Active " })
                AssertError(await bulk.BulkSetStatusAsync(tenantId, new BulkProductStatusCommand([Guid.CreateVersion7()], status), CancellationToken.None), "BULK_PRODUCT_NOT_FOUND", 404);
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    // On a real card a refused status writes nothing: the card keeps its status and version; no new outbox event, job or
    // change entry.
    [PostgreSqlFact]
    public async Task CatalogBulkEditService_BulkStatus_AnInvalidStatusWritesNothingOnARealCard()
    {
        var seed = await SeedCardAsync("Renk=Siyah");
        try
        {
            async Task<(long Version, int Events, int Jobs, int Changes)> Written()
            {
                await using var read = fixture.CreateContext();
                return ((await read.Products.AsNoTracking().SingleAsync(x => x.Id == seed.Product.Id)).Version,
                    await read.IntegrationOutboxEvents.CountAsync(x => x.TenantId == seed.TenantId),
                    await read.IntegrationJobs.CountAsync(x => x.TenantId == seed.TenantId),
                    await read.ProductChangeEntries.CountAsync(x => x.TenantId == seed.TenantId));
            }
            var before = await Written();
            await using (var db = fixture.CreateContext())
            {
                var bulk = new CatalogBulkEditService(db, fixture.TimeProvider);
                foreach (var status in new[] { "7", "-1", "Archived, Active", "1" })
                    AssertError(await bulk.BulkSetStatusAsync(seed.TenantId, new BulkProductStatusCommand([seed.Product.Id], status), CancellationToken.None), "BULK_PRODUCT_STATUS_INVALID", 422);
            }
            Assert.Equal(before, await Written());
            await using (var after = fixture.CreateContext())
                Assert.Equal(ProductStatus.Active, (await after.Products.AsNoTracking().SingleAsync(x => x.Id == seed.Product.Id)).Status);

            // The same card archived by name, lower case: today's behaviour stays.
            await using (var db = fixture.CreateContext())
                Assert.Equal(1, Ok(await new CatalogBulkEditService(db, fixture.TimeProvider).BulkSetStatusAsync(seed.TenantId, new BulkProductStatusCommand([seed.Product.Id], "archived"), CancellationToken.None)).UpdatedCount);
            await using var archived = fixture.CreateContext();
            Assert.Equal(ProductStatus.Archived, (await archived.Products.AsNoTracking().SingleAsync(x => x.Id == seed.Product.Id)).Status);
        }
        finally
        {
            await using (var db = fixture.CreateContext())
            {
                await db.ProductChangeEntries.Where(x => x.TenantId == seed.TenantId).ExecuteDeleteAsync();
                await db.AuditLogs.Where(x => x.TenantId == seed.TenantId).ExecuteDeleteAsync();
            }
            await CleanupCardAsync(seed.TenantId);
        }
    }

    [PostgreSqlFact]
    public async Task ProductDeleteService_RemovesAnUntiedPlaceholderOnlyWhileAnotherVariantStays()
    {
        var seed = await SeedCardAsync("Tek Ürün", "-", "Renk=Siyah");
        var (free, offered, real) = (seed.Variants[0], seed.Variants[1], seed.Variants[2]);
        try
        {
            await using (var db = fixture.CreateContext())
            {
                db.ChannelOffers.Add(Offer(seed, offered));
                await db.SaveChangesAsync();
            }
            await using var context = fixture.CreateContext();
            var deletes = new ProductDeleteService(context, fixture.TimeProvider);
            var all = await context.ProductVariants.AsNoTracking().Where(x => x.ProductId == seed.Product.Id).OrderBy(x => x.SortOrder).ToListAsync();
            var none = new HashSet<Guid>();

            // The offered placeholder is tied; the free one goes, the real variant stays.
            Assert.Equal([free.Id], await deletes.RemovablePlaceholderVariantIdsAsync(seed.TenantId, all, [free.Id, offered.Id], [], 0, none, CancellationToken.None));
            // The free placeholder alone, with nothing created and the others deleted: the last variant stays.
            Assert.Empty(await deletes.RemovablePlaceholderVariantIdsAsync(seed.TenantId, all, [free.Id], [offered.Id, real.Id], 0, none, CancellationToken.None));
            // The same with one generated variant on its way: it may go.
            Assert.Equal([free.Id], await deletes.RemovablePlaceholderVariantIdsAsync(seed.TenantId, all, [free.Id], [offered.Id, real.Id], 1, none, CancellationToken.None));
        }
        finally
        {
            await CleanupCardAsync(seed.TenantId);
        }
    }

    [PostgreSqlFact]
    public async Task ProductDeleteService_OnlyAPendingCatalogWriteNamingTheCardBlocksItsDelete()
    {
        var seed = await SeedCardAsync("Renk=Siyah");
        IntegrationJob Job(string jobType, string dedup, string payload, JobStatus status)
        {
            var job = IntegrationJobFactory.New(new IntegrationJobRequest(seed.TenantId, seed.Connection.Id, jobType, payload, dedup, "direct", fixture.Now) { CreatedAt = fixture.Now });
            job.Status = status;
            return job;
        }
        try
        {
            await using var context = fixture.CreateContext();
            var deletes = new ProductDeleteService(context, fixture.TimeProvider);
            async Task<string?> Block() => await deletes.StockHistoryDeleteBlockAsync(seed.TenantId, [seed.Product.Id], [seed.Variants[0].Id], [], CancellationToken.None);

            async Task Add(IntegrationJob job)
            {
                await using var db = fixture.CreateContext();
                db.IntegrationJobs.Add(job);
                await db.SaveChangesAsync();
            }

            Assert.Null(await Block());
            // Blocked is terminal and an order read is no catalogue write: neither counts.
            await Add(Job(MarketplaceJobTypes.ProductCreate, $"product-create:{seed.Connection.Id:N}:{seed.Product.Id:N}:blocked", "{}", JobStatus.Blocked));
            await Add(Job(MarketplaceJobTypes.OrderSync, $"order-sync:{seed.Product.Id:N}", $"{{\"productId\":\"{seed.Product.Id}\"}}", JobStatus.Pending));
            Assert.Null(await Block());
            // A waiting price/stock job naming the variant in its payload (the D form) blocks.
            await Add(Job(MarketplaceJobTypes.PriceInventorySync, $"price-sync:{Guid.NewGuid():N}", $"{{\"variantIds\":[\"{seed.Variants[0].Id}\"]}}", JobStatus.RetryScheduled));
            Assert.Equal("bekleyen yayın veya fiyat-stok işine", await Block());
        }
        finally
        {
            await CleanupCardAsync(seed.TenantId);
        }
    }

    [PostgreSqlFact]
    public async Task ProductViewBuilder_TheListShapeLeavesOutWhatOnlyTheEditorReads()
    {
        var seed = await SeedCardAsync("Renk=Siyah");
        var offer = Offer(seed, seed.Variants[0]);
        try
        {
            await using (var db = fixture.CreateContext())
            {
                db.ChannelOffers.Add(offer);
                await db.SaveChangesAsync();
            }
            await using var context = fixture.CreateContext();
            var builder = new ProductViewBuilder(context);
            var cards = await EffectiveCatalog.Products(context).Where(x => x.TenantId == seed.TenantId && x.Id == seed.Product.Id).ToListAsync();
            var variants = await context.ProductVariants.AsNoTracking().Where(x => x.TenantId == seed.TenantId && x.ProductId == seed.Product.Id).ToListAsync();

            var full = Assert.Single(await builder.BuildProductViewsAsync(seed.TenantId, cards, variants, CancellationToken.None));
            var list = Assert.Single(await builder.BuildProductViewsAsync(seed.TenantId, cards, variants, CancellationToken.None, listShape: true));
            Assert.Equal(("Uzun açıklama", ""), (full.Description, list.Description));
            var fullVariant = Assert.Single(full.Variants);
            var listVariant = Assert.Single(list.Variants);
            Assert.Equal((1.2m, 50m, offer.Id, 20m), (fullVariant.Weight, fullVariant.CostPrice, fullVariant.OfferId, fullVariant.VatRate));
            Assert.Equal(((decimal?)null, (decimal?)null, (Guid?)null, (decimal?)null), (listVariant.Weight, listVariant.CostPrice, listVariant.OfferId, listVariant.VatRate));
            // What the list shows stays: the code, the price and the card's starting price.
            Assert.Equal((fullVariant.Sku, 120m, 120m), (listVariant.Sku, listVariant.SalePrice, list.StartingPrice));
            Assert.Null(list.Attributes);
            Assert.NotNull(full.Attributes);
        }
        finally
        {
            await CleanupCardAsync(seed.TenantId);
        }
    }

    [PostgreSqlFact]
    public async Task CatalogPublicationService_PublicationStatus_NamesTheLatestJobOfTheCardOnThatConnectionOnly()
    {
        var seed = await SeedCardAsync("Renk=Siyah");
        try
        {
            await using var context = fixture.CreateContext();
            var publication = new CatalogPublicationService(context, new ConfigurationBuilder().Build(), fixture.TimeProvider);
            AssertError(await publication.GetPublicationStatusAsync(seed.TenantId, Guid.CreateVersion7(), seed.Connection.Id, CancellationToken.None), "RESOURCE_NOT_FOUND", 404);
            AssertError(await publication.GetPublicationStatusAsync(seed.TenantId, seed.Product.Id, Guid.CreateVersion7(), CancellationToken.None), "RESOURCE_NOT_FOUND", 404);

            var empty = Ok(await publication.GetPublicationStatusAsync(seed.TenantId, seed.Product.Id, seed.Connection.Id, CancellationToken.None));
            Assert.Equal(((Guid?)null, (Guid?)null, (string?)null), (empty.ProfileId, empty.LastJobId, empty.LastJobStatus));
            Assert.Empty(empty.Lines);

            IntegrationJob Job(string type, string dedup, DateTimeOffset createdAt, JobStatus status)
            {
                var job = IntegrationJobFactory.New(new IntegrationJobRequest(seed.TenantId, seed.Connection.Id, type, "{}", dedup, "direct", createdAt) { CreatedAt = createdAt });
                job.Status = status;
                return job;
            }
            var older = Job(MarketplaceJobTypes.ProductCreate, $"product-create:{seed.Connection.Id:N}:{seed.Product.Id:N}:1", fixture.Now.AddHours(-2), JobStatus.Succeeded);
            var latest = Job(MarketplaceJobTypes.ProductUpdate, $"product-update:{seed.Connection.Id:N}:{seed.Product.Id:N}:2", fixture.Now.AddHours(-1), JobStatus.RetryScheduled);
            // Newer, but of another card: not this card's.
            var otherCard = Job(MarketplaceJobTypes.ProductUpdate, $"product-update:{seed.Connection.Id:N}:{Guid.CreateVersion7():N}:3", fixture.Now, JobStatus.Pending);
            await using (var db = fixture.CreateContext())
            {
                db.IntegrationJobs.AddRange(older, latest, otherCard);
                await db.SaveChangesAsync();
            }
            var status = Ok(await publication.GetPublicationStatusAsync(seed.TenantId, seed.Product.Id, seed.Connection.Id, CancellationToken.None));
            Assert.Equal(((Guid?)latest.Id, "RETRY_SCHEDULED"), (status.LastJobId, status.LastJobStatus));
        }
        finally
        {
            await CleanupCardAsync(seed.TenantId);
        }
    }
}
