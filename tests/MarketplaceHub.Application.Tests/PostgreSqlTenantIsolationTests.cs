using System.Data.Common;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Api.Catalog;
using MarketplaceHub.Api.Realtime;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using MarketplaceHub.Infrastructure.Identity;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using Xunit.Abstractions;

namespace MarketplaceHub.Application.Tests;

[Collection("postgres-integration")]
public sealed partial class PostgreSqlTenantIsolationTests(PostgreSqlTenantIsolationShadowFixture fixture, ITestOutputHelper output) : IClassFixture<PostgreSqlTenantIsolationShadowFixture>
{
    // Products imported before desi was read are preserved on the next import (updateExistingProducts off). KATALOG-14
    // phase D5b: the desi is the model's, so the desi entered locally on one variant is every variant's (the empty one takes
    // it when the card is saved) and the marketplace's values move neither the model nor a variant.
    [PostgreSqlFact]
    public async Task ProductSync_KeepsTheModelsDesi_OnEveryVariantOfAPreservedProduct()
    {
        var tenant = NewTenant("marketplace-desi-fill");
        var connection = NewQuestionConnection(tenant);
        // A Shopify import reads no brand or category reference and only observes existing products; the desi fill
        // runs the same way for every marketplace.
        connection.PlatformCode = "SHOPIFY";
        var productId = Guid.CreateVersion7();
        var emptyVariantId = Guid.CreateVersion7();
        var enteredVariantId = Guid.CreateVersion7();
        ProductVariant Variant(Guid id, string sku, decimal? desi, int sortOrder) => new()
        {
            Id = id,
            TenantId = tenant.Id,
            ProductId = productId,
            SortOrder = sortOrder,
            Sku = sku,
            SkuNormalized = sku,
            OptionSignature = "-",
            Desi = desi,
            CreatedAt = fixture.Now.AddDays(-1),
            UpdatedAt = fixture.Now.AddDays(-1),
            Version = 3
        };
        RemoteCatalogVariant Remote(string id, string sku, decimal desi) => new(id, sku, null, null, new Dictionary<string, string>(), false, null, null, null, null, null, "{}", Desi: desi);
        var productPort = new ReadOnlyCatalogProductTestPort(new RemoteCatalogProduct(
            "remote-desi-product", "DESI", "Remote title", "", null, null, null, null, [],
            [Remote("remote-desi-empty", "DESI-EMPTY", 4.5m), Remote("remote-desi-entered", "DESI-ENTERED", 9m)],
            "{}"));

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.Products.Add(new Product { Id = productId, TenantId = tenant.Id, Title = "Local title", Description = "", Status = ProductStatus.Active, CreatedAt = fixture.Now.AddDays(-2), UpdatedAt = fixture.Now.AddDays(-1), Version = 5 });
            seedDb.ProductVariants.AddRange(Variant(emptyVariantId, "DESI-EMPTY", null, 0), Variant(enteredVariantId, "DESI-ENTERED", 2m, 1));
            seedDb.MarketplaceProductLinks.Add(new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ProductId = productId, ExternalId = "remote-desi-product", LastImportedProductVersion = 5, SyncStatus = "SYNCED", Version = 1 });
            seedDb.MarketplaceVariantLinks.AddRange(
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = emptyVariantId, ExternalId = "remote-desi-empty", Version = 1 },
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = enteredVariantId, ExternalId = "remote-desi-entered", Version = 1 });
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using (var processorDb = fixture.CreateContext())
            {
                var processor = new MarketplaceJobProcessor(
                    processorDb, null!, null!, productPort, null!, null!, null!, null!, null!, null!, null!,
                    new ConfigurationBuilder().Build(), fixture.TimeProvider);
                var result = await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ProductSync,
                    "{\"full\":true,\"updateExistingProducts\":false}", "marketplace-desi-fill", CancellationToken.None);
                Assert.True(result.Succeeded, result.ErrorSummary);
            }

            await using var verificationDb = fixture.CreateContext();
            Assert.Equal(2m, (await EffectiveCatalog.Variants(verificationDb).SingleAsync(row => row.Id == emptyVariantId)).Desi);
            Assert.Equal(2m, (await EffectiveCatalog.Variants(verificationDb).SingleAsync(row => row.Id == enteredVariantId)).Desi);
            Assert.Equal("Local title", (await verificationDb.Products.AsNoTracking().SingleAsync(row => row.Id == productId)).Title);
        }
        finally
        {
            await DeleteCatalogOptionRepairTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task TrendyolOptionRepair_UpdatesOnlyMappedVariantOptionsWithoutWritingRemotely()
    {
        var tenant = NewTenant("trendyol-options-only");
        var connection = NewQuestionConnection(tenant);
        var productId = Guid.CreateVersion7();
        var variantId = Guid.CreateVersion7();
        var colorOptionId = Guid.CreateVersion7();
        var legacyWebColorOptionId = Guid.CreateVersion7();
        var oldColorValueId = Guid.CreateVersion7();
        var legacyWebColorValueId = Guid.CreateVersion7();
        var importFailureIssue = new OperationalIssue
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            DedupeKey = $"product-sync-import:{connection.Id}:remote-product-1",
            Code = "PRODUCT_IMPORT_FAILED",
            Summary = "The previous option signature exceeded the database limit.",
            Status = IssueStatus.Open,
            FirstSeenAt = fixture.Now.AddMinutes(-10),
            LastSeenAt = fixture.Now.AddMinutes(-10),
            OccurrenceCount = 1
        };
        var variant = new ProductVariant
        {
            Id = variantId,
            TenantId = tenant.Id,
            ProductId = productId,
            SortOrder = 0,
            Sku = "MZ005S26",
            SkuNormalized = "MZ005S26",
            ModelCode = "MZ005S26",
            OptionSignature = "Renk: Lacivert | Beden: XL",
            CreatedAt = fixture.Now.AddDays(-1),
            UpdatedAt = fixture.Now.AddDays(-1),
            Version = 4
        };
        var remoteOptions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Renk"] = "İndigo",
            ["Web Color"] = "Lacivert",
            ["Beden"] = "XL"
        };
        for (var index = 1; index <= 5; index++)
            remoteOptions[$"Additional option {index}"] = new string((char)('A' + index), 120);

        var remoteProduct = new RemoteCatalogProduct(
            "remote-product-1", "MZ005", "Remote title", "Remote description", null, null, null, null,
            ["https://example.invalid/remote.jpg"],
            [new RemoteCatalogVariant(
                "remote-variant-1", "MZ005S26", "869000000526", "MZ005S26",
                remoteOptions,
                Archived: false,
                SalePrice: 499m,
                ListPrice: 799m,
                VatRate: 10m,
                StockQuantity: 17m,
                Currency: "TRY",
                RawJson: "{}")],
            "{}");
        var productPort = new ReadOnlyCatalogProductTestPort(remoteProduct);

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.Products.Add(new Product
            {
                Id = productId,
                TenantId = tenant.Id,
                Title = "Locally managed title",
                Description = "Locally managed description",
                Status = ProductStatus.Active,
                CreatedAt = fixture.Now.AddDays(-2),
                UpdatedAt = fixture.Now.AddDays(-1),
                Version = 7
            });
            seedDb.ProductVariants.Add(variant);
            seedDb.MarketplaceProductLinks.Add(new MarketplaceProductLink
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                ConnectionId = connection.Id,
                ProductId = productId,
                ExternalId = "remote-product-1",
                LastImportedProductVersion = 7,
                SyncStatus = "SYNCED",
                Version = 2
            });
            seedDb.MarketplaceVariantLinks.Add(new MarketplaceVariantLink
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                ConnectionId = connection.Id,
                VariantId = variantId,
                ExternalId = "remote-variant-1",
                Version = 1
            });
            seedDb.ProductOptions.AddRange(
                new ProductOption { Id = colorOptionId, TenantId = tenant.Id, ProductId = productId, Label = "Renk", NormalizedKey = "RENK", SortOrder = 0 },
                new ProductOption { Id = legacyWebColorOptionId, TenantId = tenant.Id, ProductId = productId, Label = "Web Color", NormalizedKey = "WEB-COLOR", SortOrder = 1 });
            seedDb.ProductOptionValues.AddRange(
                new ProductOptionValue { Id = oldColorValueId, TenantId = tenant.Id, OptionId = colorOptionId, Label = "Lacivert", NormalizedKey = "LACIVERT", SortOrder = 0 },
                new ProductOptionValue { Id = legacyWebColorValueId, TenantId = tenant.Id, OptionId = legacyWebColorOptionId, Label = "Lacivert", NormalizedKey = "LACIVERT", SortOrder = 0 });
            seedDb.OperationalIssues.Add(importFailureIssue);
            seedDb.VariantOptionValues.AddRange(
                new VariantOptionValue { Id = Guid.CreateVersion7(), TenantId = tenant.Id, VariantId = variantId, OptionId = colorOptionId, OptionValueId = oldColorValueId },
                new VariantOptionValue { Id = Guid.CreateVersion7(), TenantId = tenant.Id, VariantId = variantId, OptionId = legacyWebColorOptionId, OptionValueId = legacyWebColorValueId });
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using (var processorDb = fixture.CreateContext())
            {
                var processor = new MarketplaceJobProcessor(
                    processorDb, null!, null!, productPort, null!, null!, null!, null!, null!, null!, null!,
                    new ConfigurationBuilder().Build(), fixture.TimeProvider);
                var result = await processor.ProcessAsync(
                    tenant.Id,
                    connection.Id,
                    MarketplaceJobTypes.ProductSync,
                    "{\"full\":true,\"existingOnly\":true,\"optionsOnly\":true,\"includeArchived\":true,\"includePendingApproval\":true,\"updateExistingProducts\":false}",
                    "trendyol-options-only",
                    CancellationToken.None);

                Assert.True(result.Succeeded, result.ErrorSummary);
            }

            await using var verificationDb = fixture.CreateContext();
            var persistedProduct = await verificationDb.Products.AsNoTracking().SingleAsync(row => row.TenantId == tenant.Id && row.Id == productId);
            var persistedVariant = await verificationDb.ProductVariants.AsNoTracking().SingleAsync(row => row.TenantId == tenant.Id && row.Id == variantId);
            Assert.Equal("Locally managed title", persistedProduct.Title);
            Assert.Equal("Locally managed description", (await EffectiveCatalog.Products(verificationDb).SingleAsync(row => row.Id == productId)).Description);
            Assert.Equal(7, persistedProduct.Version);
            Assert.Equal("MZ005S26", persistedVariant.Sku);
            Assert.StartsWith("Renk: İndigo | Beden: XL", persistedVariant.OptionSignature, StringComparison.Ordinal);
            Assert.True(persistedVariant.OptionSignature.Length <= 512);
            Assert.Equal(5, persistedVariant.Version);
            Assert.Equal(0, await verificationDb.InventoryItems.CountAsync(row => row.TenantId == tenant.Id && row.VariantId == variantId));
            Assert.Equal(0, await verificationDb.ChannelOffers.CountAsync(row => row.TenantId == tenant.Id && row.VariantId == variantId));
            Assert.Equal(0, await verificationDb.ProductMedia.CountAsync(row => row.TenantId == tenant.Id && row.ProductId == productId));
            Assert.False(await verificationDb.ProductOptions.AnyAsync(row => row.TenantId == tenant.Id && row.ProductId == productId && row.NormalizedKey == "WEB-COLOR"));
            Assert.Equal(5, await verificationDb.ProductOptions.CountAsync(row => row.TenantId == tenant.Id && row.ProductId == productId && row.Label.StartsWith("Additional option ")));
            Assert.Equal(IssueStatus.Resolved, (await verificationDb.OperationalIssues.AsNoTracking().SingleAsync(row => row.Id == importFailureIssue.Id)).Status);
            var assignedColor = await (from assignment in verificationDb.VariantOptionValues.AsNoTracking()
                                       join option in verificationDb.ProductOptions.AsNoTracking() on new { assignment.TenantId, assignment.OptionId } equals new { option.TenantId, OptionId = option.Id }
                                       join value in verificationDb.ProductOptionValues.AsNoTracking() on new { assignment.TenantId, assignment.OptionValueId } equals new { value.TenantId, OptionValueId = value.Id }
                                       where assignment.TenantId == tenant.Id && assignment.VariantId == variantId && option.NormalizedKey == "RENK"
                                       select value.Label).SingleAsync();
            Assert.Equal("İndigo", assignedColor);
            Assert.Equal(1, productPort.ReadCalls);
            Assert.Equal(0, productPort.WriteAttempts);
        }
        finally
        {
            await DeleteCatalogOptionRepairTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task OperationsRealtimeDispatchLease_IsExclusiveAcrossDatabaseConnections()
    {
        await using var firstDb = fixture.CreateContext();
        await using var secondDb = fixture.CreateContext();
        await firstDb.Database.OpenConnectionAsync();
        await secondDb.Database.OpenConnectionAsync();
        var firstConnection = firstDb.Database.GetDbConnection();
        var secondConnection = secondDb.Database.GetDbConnection();
        var firstOwnsLease = false;
        var secondOwnsLease = false;

        try
        {
            firstOwnsLease = await OperationsRealtimeDispatchLease.TryAcquireAsync(firstConnection, CancellationToken.None);
            Assert.True(firstOwnsLease);
            Assert.False(await OperationsRealtimeDispatchLease.TryAcquireAsync(secondConnection, CancellationToken.None));

            await OperationsRealtimeDispatchLease.ReleaseAsync(firstConnection, CancellationToken.None);
            firstOwnsLease = false;

            secondOwnsLease = await OperationsRealtimeDispatchLease.TryAcquireAsync(secondConnection, CancellationToken.None);
            Assert.True(secondOwnsLease);
        }
        finally
        {
            if (secondOwnsLease)
                await OperationsRealtimeDispatchLease.ReleaseAsync(secondConnection, CancellationToken.None);
            if (firstOwnsLease)
                await OperationsRealtimeDispatchLease.ReleaseAsync(firstConnection, CancellationToken.None);
        }
    }

    [PostgreSqlFact]
    public async Task OperationsRealtimeOutboxRetention_DeletesOnlyExpiredPublishedEventsInBoundedBatches()
    {
        var tenant = NewTenant("outbox-retention");
        var now = fixture.Now;
        // Just past the retention, and just inside it.
        var expired = now - OperationsRealtimeOutboxRetention.RetentionPeriod - TimeSpan.FromHours(1);
        var retained = now - OperationsRealtimeOutboxRetention.RetentionPeriod + TimeSpan.FromHours(1);
        await using (var db = fixture.CreateContext())
        {
            db.Tenants.Add(tenant);
            await db.SaveChangesAsync();

            var oldPublished = Enumerable.Range(0, OperationsRealtimeOutboxRetention.BatchSize + 2)
                .Select(_ => NewOutboxEvent(tenant.Id, now, expired))
                .ToArray();
            db.IntegrationOutboxEvents.AddRange(oldPublished);
            db.IntegrationOutboxEvents.Add(NewOutboxEvent(tenant.Id, now, retained));
            db.IntegrationOutboxEvents.Add(NewOutboxEvent(tenant.Id, now, publishedAt: null));
            await db.SaveChangesAsync();
        }

        try
        {
            await using var db = fixture.CreateContext();
            var deletedFirstBatch = await OperationsRealtimeOutboxRetention.DeleteExpiredPublishedBatchAsync(db, now, CancellationToken.None);
            Assert.Equal(OperationsRealtimeOutboxRetention.BatchSize, deletedFirstBatch);

            var remainingOldPublished = await db.IntegrationOutboxEvents.CountAsync(row => row.TenantId == tenant.Id && row.PublishedAt < now - OperationsRealtimeOutboxRetention.RetentionPeriod);
            var recentPublished = await db.IntegrationOutboxEvents.CountAsync(row => row.TenantId == tenant.Id && row.PublishedAt == retained);
            var unpublished = await db.IntegrationOutboxEvents.CountAsync(row => row.TenantId == tenant.Id && row.PublishedAt == null);
            Assert.Equal(2, remainingOldPublished);
            Assert.Equal(1, recentPublished);
            Assert.Equal(1, unpublished);

            var deletedSecondBatch = await OperationsRealtimeOutboxRetention.DeleteExpiredPublishedBatchAsync(db, now, CancellationToken.None);
            Assert.Equal(2, deletedSecondBatch);
            Assert.Equal(2, await db.IntegrationOutboxEvents.CountAsync(row => row.TenantId == tenant.Id));
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task OperationsRealtimeBroadcaster_RedeliversStableEventId_WhenStoppedAfterSendBeforePublishMark()
    {
        var tenant = NewTenant("outbox-send-before-mark");
        var outboxEvent = NewOutboxEvent(tenant.Id, await FirstInTheOutboxAsync(), publishedAt: null);
        await using (var db = fixture.CreateContext())
        {
            db.Tenants.Add(tenant);
            db.IntegrationOutboxEvents.Add(outboxEvent);
            await db.SaveChangesAsync();
        }

        // Other events go out in the same passes; only the deliveries of this test's event are counted.
        var deliveredIds = new System.Collections.Concurrent.ConcurrentQueue<Guid>();
        using var firstStop = new CancellationTokenSource();
        var firstHub = new RecordingOperationsHubContext((arguments, _) =>
        {
            if (!SendsOutboxEvent(arguments, outboxEvent.Id)) return;
            deliveredIds.Enqueue(outboxEvent.Id);
            firstStop.Cancel();
        });

        try
        {
            await using (var firstServices = CreateOutboxDispatcherServices())
            {
                var firstDispatcher = CreateOutboxDispatcher(firstServices, firstHub);
                await firstDispatcher.StartAsync(firstStop.Token);
                await WaitForCountAsync(deliveredIds, 1);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    firstDispatcher.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10)));
            }

            await using (var db = fixture.CreateContext())
            {
                var afterInterruptedAck = await db.IntegrationOutboxEvents.AsNoTracking()
                    .SingleAsync(row => row.Id == outboxEvent.Id);
                Assert.Null(afterInterruptedAck.PublishedAt);
            }

            using var secondStop = new CancellationTokenSource();
            var secondHub = new RecordingOperationsHubContext((arguments, _) =>
            {
                if (SendsOutboxEvent(arguments, outboxEvent.Id)) deliveredIds.Enqueue(outboxEvent.Id);
            });
            await using (var secondServices = CreateOutboxDispatcherServices())
            {
                var secondDispatcher = CreateOutboxDispatcher(secondServices, secondHub);
                await secondDispatcher.StartAsync(secondStop.Token);
                await WaitForCountAsync(deliveredIds, 2);

                var publishDeadline = DateTimeOffset.UtcNow.AddSeconds(10);
                while (DateTimeOffset.UtcNow < publishDeadline)
                {
                    await using var db = fixture.CreateContext();
                    var publishedAt = await db.IntegrationOutboxEvents.AsNoTracking()
                        .Where(row => row.Id == outboxEvent.Id)
                        .Select(row => row.PublishedAt)
                        .SingleAsync();
                    if (publishedAt.HasValue) break;
                    await Task.Delay(20);
                }

                await secondStop.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    secondDispatcher.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10)));
            }

            Assert.Equal([outboxEvent.Id, outboxEvent.Id], deliveredIds.ToArray());
            await using var finalDb = fixture.CreateContext();
            var afterRetry = await finalDb.IntegrationOutboxEvents.AsNoTracking()
                .SingleAsync(row => row.Id == outboxEvent.Id);
            Assert.NotNull(afterRetry.PublishedAt);
            Assert.Equal(1, afterRetry.DispatchAttempts);
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task BulkPublication_SkipsCardsAlreadyOnTheMarketplaceAndReportsCardsWithoutAPrice()
    {
        var tenant = NewTenant("bulk-publication");
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "STAGE", DisplayName = "Bulk publication test", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V2", Version = 1 };
        ProductVariant NewVariant(Product product)
        {
            var sku = $"BULK-{Guid.NewGuid():N}";
            return new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, SortOrder = 0, Sku = sku, SkuNormalized = sku, OptionSignature = "Renk=Test", CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };
        }
        var linkedProduct = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "A linked card", Description = "Bulk publication test", CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };
        var unpricedProduct = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "B unpriced card", Description = "Bulk publication test", CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };
        var linkedVariant = NewVariant(linkedProduct);
        var unpricedVariant = NewVariant(unpricedProduct);
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.Products.AddRange(linkedProduct, unpricedProduct);
        db.ProductVariants.AddRange(linkedVariant, unpricedVariant);
        db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = linkedVariant.Id, ExternalId = "external-1" });
        await db.SaveChangesAsync();

        var service = CatalogServiceGraph.Create(db, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider, new MemoryCache(new MemoryCacheOptions()));
        var result = await service.EnqueueBulkPublicationAsync(tenant.Id, Guid.CreateVersion7(), new BulkPublicationCommand([linkedProduct.Id, unpricedProduct.Id], [connection.Id]), "bulk-test", "trace", CancellationToken.None);

        Assert.True(result.Succeeded, result.Error?.Message);
        Assert.Equal(0, result.Value!.Queued);
        Assert.Equal(1, result.Value.Skipped);
        var failure = Assert.Single(result.Value.Failed);
        Assert.Equal(unpricedProduct.Id, failure.ProductId);
        Assert.Equal("CHANNEL_OFFER_REQUIRED", failure.Code);
        Assert.False(await db.ChannelOffers.AnyAsync(offer => offer.TenantId == tenant.Id));
    }

    [PostgreSqlFact]
    public async Task ProductViews_ReadAVariantTheMarketplaceNoLongerKnowsAsMissingAndSendItAgain()
    {
        var tenant = NewTenant("listing-health");
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "STAGE", DisplayName = "Listing health test", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V2", Version = 1 };
        var created = fixture.Now;
        Product NewProduct(string title, ProductStatus status = ProductStatus.Active)
        {
            created = created.AddSeconds(1);
            return new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = title, Description = "Listing health test", Status = status, CreatedAt = created, UpdatedAt = created, Version = 1 };
        }
        ProductVariant NewVariant(Product product, int order)
        {
            var sku = $"HEALTH-{Guid.NewGuid():N}";
            return new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, SortOrder = order, Sku = sku, SkuNormalized = sku, OptionSignature = $"Beden={order}", CreatedAt = created, UpdatedAt = created, Version = 1 };
        }
        MarketplaceVariantLink Link(ProductVariant variant, string? health) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = variant.Id, ExternalId = variant.Sku, HealthStatus = health };
        ChannelListingProfile LiveProfile(Product product) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, ConnectionId = connection.Id, Enabled = true, DesiredStatus = "LIVE", ActualStatus = "LIVE", Version = 1 };
        ChannelListingVariant LiveListing(ChannelListingProfile profile, ProductVariant variant) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProfileId = profile.Id, VariantId = variant.Id, DesiredStatus = "LIVE", ActualStatus = "LIVE" };

        // Every published variant gone; one of two gone; a SUSPECT link (one miss only); an archived product; a family
        // send's LIVE listing with no link of its own.
        var gone = NewProduct("Gone card");
        var partial = NewProduct("Partial card");
        var suspect = NewProduct("Suspect card");
        var archived = NewProduct("Archived card", ProductStatus.Archived);
        var familySend = NewProduct("Family send card");
        var goneVariants = new[] { NewVariant(gone, 0), NewVariant(gone, 1) };
        var partialVariants = new[] { NewVariant(partial, 0), NewVariant(partial, 1) };
        var suspectVariant = NewVariant(suspect, 0);
        var archivedVariant = NewVariant(archived, 0);
        var familySendVariant = NewVariant(familySend, 0);
        var goneProfile = LiveProfile(gone);
        var partialProfile = LiveProfile(partial);
        var familySendProfile = LiveProfile(familySend);
        // A code typed by hand that the marketplace never held (never seen, never published live): not published, not
        // gone. A code a scan once saw there that is gone now: Bulunamadı, even with no panel publication.
        var neverListed = NewProduct("Never listed card");
        var neverListedVariant = NewVariant(neverListed, 0);
        var seenGone = NewProduct("Seen then gone card");
        var seenGoneVariant = NewVariant(seenGone, 0);
        var seenGoneLink = Link(seenGoneVariant, MarketplaceVariantLinkHealth.NotFound);
        seenGoneLink.LastSeenAt = fixture.Now.AddDays(-1);

        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.Products.AddRange(gone, partial, suspect, archived, familySend, neverListed, seenGone);
        db.ProductVariants.AddRange([.. goneVariants, .. partialVariants, suspectVariant, archivedVariant, familySendVariant, neverListedVariant, seenGoneVariant]);
        db.MarketplaceVariantLinks.AddRange(
            Link(goneVariants[0], MarketplaceVariantLinkHealth.NotFound), Link(goneVariants[1], MarketplaceVariantLinkHealth.Rejected),
            Link(partialVariants[0], null), Link(partialVariants[1], MarketplaceVariantLinkHealth.NotFound),
            Link(suspectVariant, MarketplaceVariantLinkHealth.Suspect),
            Link(archivedVariant, MarketplaceVariantLinkHealth.NotFound),
            Link(neverListedVariant, MarketplaceVariantLinkHealth.NotFound), seenGoneLink);
        db.ChannelListingProfiles.AddRange(goneProfile, partialProfile, familySendProfile);
        db.ChannelListingVariants.AddRange(
            LiveListing(goneProfile, goneVariants[0]), LiveListing(goneProfile, goneVariants[1]),
            LiveListing(partialProfile, partialVariants[0]), LiveListing(partialProfile, partialVariants[1]),
            LiveListing(familySendProfile, familySendVariant));
        await db.SaveChangesAsync();

        var service = CatalogServiceGraph.Create(db, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider, new MemoryCache(new MemoryCacheOptions()));
        ProductPlatformStatusView StatusOf(ProductView view) => Assert.Single(view.PlatformStatuses!, x => x.Platform == connection.DisplayName);
        async Task<ProductView> View(Product product) => (await service.GetProductAsync(tenant.Id, product.Id, CancellationToken.None)).Value!;

        var goneStatus = StatusOf(await View(gone));
        Assert.Equal(("NOT_FOUND", 0, 2), (goneStatus.Status, goneStatus.MatchedVariantCount, goneStatus.MissingVariantCount));
        var partialView = await View(partial);
        var partialStatus = StatusOf(partialView);
        Assert.Equal(("PARTIAL_LIVE", 1, 1), (partialStatus.Status, partialStatus.MatchedVariantCount, partialStatus.MissingVariantCount));
        var missingVariantStatus = Assert.Single(partialView.Variants.Single(x => x.Id == partialVariants[1].Id).PlatformStatuses!);
        Assert.True(missingVariantStatus.IsMissing);
        Assert.False(missingVariantStatus.IsMatched);
        Assert.Equal("NOT_FOUND", missingVariantStatus.Status);
        Assert.Equal(("LINKED", 0), (StatusOf(await View(suspect)).Status, StatusOf(await View(suspect)).MissingVariantCount));
        Assert.Equal(0, StatusOf(await View(archived)).MissingVariantCount);
        var familySendVariantStatus = Assert.Single((await View(familySend)).Variants.Single().PlatformStatuses!);
        Assert.True(familySendVariantStatus.IsMatched);
        Assert.False(familySendVariantStatus.IsMissing);
        var neverListedStatus = StatusOf(await View(neverListed));
        Assert.Equal(("UNLINKED", 0, 0), (neverListedStatus.Status, neverListedStatus.MatchedVariantCount, neverListedStatus.MissingVariantCount));
        var neverListedVariantStatus = Assert.Single((await View(neverListed)).Variants.Single().PlatformStatuses!);
        Assert.False(neverListedVariantStatus.IsMatched);
        Assert.False(neverListedVariantStatus.IsMissing);
        Assert.Equal(("NOT_FOUND", 1), (StatusOf(await View(seenGone)).Status, StatusOf(await View(seenGone)).MissingVariantCount));

        async Task<Guid[]> Filtered(string platform) => (await service.ListProductsAsync(tenant.Id, 50, null, null, null, platform, null, null, CancellationToken.None)).Items.Select(x => x.Id).Order().ToArray();
        Assert.Equal(new[] { gone.Id, seenGone.Id }.Order(), await Filtered("TRENDYOL:NOT_FOUND"));
        Assert.Contains(neverListed.Id, await Filtered("TRENDYOL:PASSIVE"));
        Assert.Contains(partial.Id, await Filtered("TRENDYOL:PARTIAL"));
        Assert.DoesNotContain(gone.Id, await Filtered("TRENDYOL:PASSIVE"));
        Assert.DoesNotContain(partial.Id, await Filtered("TRENDYOL:ACTIVE"));
        Assert.Contains(suspect.Id, await Filtered("TRENDYOL:ACTIVE"));

        // The gone and partial cards are not skipped as already live: they reach the price check (no offer here).
        var result = await service.EnqueueBulkPublicationAsync(tenant.Id, Guid.CreateVersion7(), new BulkPublicationCommand([gone.Id, partial.Id, suspect.Id], [connection.Id]), "health-bulk", "trace", CancellationToken.None);
        Assert.True(result.Succeeded, result.Error?.Message);
        Assert.Equal(1, result.Value!.Skipped);
        Assert.Equal(new[] { gone.Id, partial.Id }.Order(), result.Value.Failed.Where(x => x.Code == "CHANNEL_OFFER_REQUIRED").Select(x => x.ProductId).Order());

        await transaction.RollbackAsync();
    }

    // T2-D30: a live listing the marketplace closed to sale keeps its publication status (LIVE), carries its sale state
    // beside it and is found by the Satışa Kapalı filter; a closure only for a stock of 0 is counted but not filtered.
    [PostgreSqlFact]
    public async Task ProductViews_CarryTheSaleStateBesideALiveStatusAndTheFilterFindsClosedListings()
    {
        var tenant = NewTenant("listing-sale-state");
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "STAGE", DisplayName = "Sale state test", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V2", Version = 1 };
        var created = fixture.Now;
        Product NewProduct(string title)
        {
            created = created.AddSeconds(1);
            return new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = title, Description = "Sale state test", Status = ProductStatus.Active, CreatedAt = created, UpdatedAt = created, Version = 1 };
        }
        ProductVariant NewVariant(Product product, int order)
        {
            var sku = $"SALE-{Guid.NewGuid():N}";
            return new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, SortOrder = order, Sku = sku, SkuNormalized = sku, OptionSignature = $"Beden={order}", CreatedAt = created, UpdatedAt = created, Version = 1 };
        }
        MarketplaceVariantLink Link(ProductVariant variant, string? state, string? reason = null) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = variant.Id, ExternalId = variant.Sku, LastSeenAt = fixture.Now, SaleState = state, SaleStateReason = reason };
        ChannelListingProfile LiveProfile(Product product) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, ConnectionId = connection.Id, Enabled = true, DesiredStatus = "LIVE", ActualStatus = "LIVE", Version = 1 };

        var closed = NewProduct("Closed card");
        var stockOut = NewProduct("Stock out card");
        var open = NewProduct("Open card");
        var closedVariants = new[] { NewVariant(closed, 0), NewVariant(closed, 1) };
        var stockOutVariant = NewVariant(stockOut, 0);
        var openVariant = NewVariant(open, 0);

        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.Products.AddRange(closed, stockOut, open);
        db.ProductVariants.AddRange([.. closedVariants, stockOutVariant, openVariant]);
        db.MarketplaceVariantLinks.AddRange(
            Link(closedVariants[0], ListingSaleState.OffSale, ListingSaleState.BySeller), Link(closedVariants[1], ListingSaleState.OffSale, null),
            Link(stockOutVariant, ListingSaleState.OffSale, ListingSaleState.StockZero),
            Link(openVariant, ListingSaleState.OnSale));
        db.ChannelListingProfiles.AddRange(LiveProfile(closed), LiveProfile(stockOut), LiveProfile(open));
        await db.SaveChangesAsync();

        var service = CatalogServiceGraph.Create(db, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider, new MemoryCache(new MemoryCacheOptions()));
        async Task<ProductView> View(Product product) => (await service.GetProductAsync(tenant.Id, product.Id, CancellationToken.None)).Value!;
        ProductPlatformStatusView StatusOf(ProductView view) => Assert.Single(view.PlatformStatuses!, x => x.Platform == connection.DisplayName);

        var closedView = await View(closed);
        var closedStatus = StatusOf(closedView);
        Assert.Equal(("LIVE", 2, 0, 2, 0), (closedStatus.Status, closedStatus.MatchedVariantCount, closedStatus.OnSaleVariantCount, closedStatus.OffSaleVariantCount, closedStatus.OffSaleStockZeroVariantCount));
        var variantStatus = Assert.Single(closedView.Variants.Single(x => x.Id == closedVariants[0].Id).PlatformStatuses!);
        Assert.Equal(("LIVE", ListingSaleState.OffSale, ListingSaleState.BySeller), (variantStatus.Status, variantStatus.SaleState, variantStatus.SaleStateReason));
        var stockOutStatus = StatusOf(await View(stockOut));
        // The by-seller closure is counted by its reason; the unnamed one is the rest (2 - 0 - 1).
        Assert.Equal(new Dictionary<string, int> { [ListingSaleState.BySeller] = 1 }, closedStatus.OffSaleReasonCounts);
        Assert.Equal(("LIVE", 1, 1), (stockOutStatus.Status, stockOutStatus.OffSaleVariantCount, stockOutStatus.OffSaleStockZeroVariantCount));
        Assert.Empty(stockOutStatus.OffSaleReasonCounts!);
        var openStatus = StatusOf(await View(open));
        Assert.Equal(("LIVE", 1, 0), (openStatus.Status, openStatus.OnSaleVariantCount, openStatus.OffSaleVariantCount));

        async Task<Guid[]> Filtered(string platform) => (await service.ListProductsAsync(tenant.Id, 50, null, null, null, platform, null, null, CancellationToken.None)).Items.Select(x => x.Id).Order().ToArray();
        Assert.Equal(new[] { closed.Id }, await Filtered("TRENDYOL:OFF_SALE"));
        // Closed or not, every card is still live and active there.
        Assert.Equal(new[] { closed.Id, stockOut.Id, open.Id }.Order(), await Filtered("TRENDYOL:ACTIVE"));

        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task ProductVariantAttributesAndDefaultPrices_RoundTripThroughProductUpdateAndReload()
    {
        var tenant = NewTenant("product-price-defaults");
        var attributeId = Guid.CreateVersion7();
        var valueId = Guid.CreateVersion7();
        var product = new Product
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            Title = $"Price defaults {Guid.NewGuid():N}",
            // A draft: the saves below send only what the test is about; a card on sale needs every required field.
            Status = ProductStatus.Draft,
            VatRate = 10m,
            VatInclusion = "INCLUDED",
            Description = "Persistence round-trip test",
            DefaultListPrice = 0m,
            DefaultSalePrice = 0m,
            CreatedAt = fixture.Now,
            UpdatedAt = fixture.Now,
            Version = 1
        };
        var sku = $"PRICE-{Guid.NewGuid():N}";
        var variant = new ProductVariant
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ProductId = product.Id,
            SortOrder = 0,
            Sku = sku,
            SkuNormalized = sku,
            OptionSignature = "Renk=Test",
            // A cost set elsewhere (Maliyet Excel): an update that sends none leaves it as it is.
            CostPrice = 12.5m,
            CreatedAt = fixture.Now,
            UpdatedAt = fixture.Now,
            Version = 1
        };
        var attribute = new AttributeDefinition
        {
            Id = attributeId,
            TenantId = tenant.Id,
            Code = $"TEST-{Guid.NewGuid():N}",
            Name = "Test varyant özelliği",
            DataType = AttributeDataType.SingleSelect,
            CreatedAt = fixture.Now,
            UpdatedAt = fixture.Now,
            Version = 1
        };
        var attributeValue = new AttributeValue
        {
            Id = valueId,
            TenantId = tenant.Id,
            AttributeId = attributeId,
            Value = "Değer",
            NormalizedValue = "DEGER",
            SortOrder = 0,
            Version = 1
        };
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.Products.Add(product);
        db.ProductVariants.Add(variant);
        db.AttributeDefinitions.Add(attribute);
        db.AttributeValues.Add(attributeValue);
        db.ProductAttributeAssignments.Add(new ProductAttributeAssignment
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ProductId = product.Id,
            VariantId = variant.Id,
            AttributeId = attributeId,
            ValueId = valueId,
            SortOrder = 0,
            Version = 1
        });
        await db.SaveChangesAsync();

        var service = CatalogServiceGraph.Create(
            db,
            null!,
            new ConfigurationBuilder().Build(),
            fixture.TimeProvider,
            new MemoryCache(new MemoryCacheOptions()));
        var updated = await service.UpdateProductAsync(
            tenant.Id,
            product.Id,
            product.Version,
            new UpdateProductCommand(
                product.Title,
                Product.OpeningOf(product).Description!,
                null,
                null,
                VariantUpdates: [new UpdateVariantCommand(variant.Id, variant.Sku, null, null, DefaultListPrice: 899m, DefaultSalePrice: 799m)],
                DefaultListPrice: 699m,
                DefaultSalePrice: 0m),
            CancellationToken.None);

        Assert.True(updated.Succeeded, updated.Error?.Message);
        Assert.Equal(699m, updated.Value?.DefaultListPrice);
        Assert.Equal(0m, updated.Value?.DefaultSalePrice);
        Assert.Equal(899m, updated.Value?.Variants.Single().DefaultListPrice);
        Assert.Equal(799m, updated.Value?.Variants.Single().DefaultSalePrice);
        Assert.Equal(valueId, Assert.Single(updated.Value!.Variants.Single().Attributes!).ValueId);

        var reloadedView = await service.GetProductAsync(tenant.Id, product.Id, CancellationToken.None);
        Assert.Equal(699m, reloadedView.Value?.DefaultListPrice);
        Assert.Equal(0m, reloadedView.Value?.DefaultSalePrice);
        Assert.Equal(799m, reloadedView.Value?.StartingPrice);
        Assert.Equal(899m, reloadedView.Value?.Variants.Single().DefaultListPrice);
        Assert.Equal(799m, reloadedView.Value?.Variants.Single().DefaultSalePrice);
        Assert.Equal(valueId, Assert.Single(reloadedView.Value!.Variants.Single().Attributes!).ValueId);

        var listedProducts = await service.ListProductsAsync(tenant.Id, 20, null, null, null, null, null, null, CancellationToken.None);
        Assert.Equal(799m, Assert.Single(listedProducts.Items).StartingPrice);

        db.ChangeTracker.Clear();
        var reloaded = await db.Products.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.Id == product.Id);
        Assert.Equal(699m, reloaded.DefaultListPrice);
        Assert.Equal(0m, reloaded.DefaultSalePrice);
        var reloadedVariant = await db.ProductVariants.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.Id == variant.Id);
        Assert.Equal(899m, reloadedVariant.DefaultListPrice);
        Assert.Equal(799m, reloadedVariant.DefaultSalePrice);
        Assert.Equal(12.5m, reloadedVariant.CostPrice);

        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task UpdateProductAsync_WhenTheCostChangedSinceTheEditorLoadedIt_RefusesTheStaleCostAndAcceptsACurrentOne()
    {
        var tenant = NewTenant("product-cost-stale");
        var product = new Product
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            Title = $"Stale cost {Guid.NewGuid():N}",
            // A draft: the saves below send only what the test is about; a card on sale needs every required field.
            Status = ProductStatus.Draft,
            VatRate = 10m,
            VatInclusion = "INCLUDED",
            Description = "Stale cost test",
            DefaultListPrice = 0m,
            DefaultSalePrice = 0m,
            CreatedAt = fixture.Now,
            UpdatedAt = fixture.Now,
            Version = 1
        };
        ProductVariant NewVariant(int order, decimal? cost)
        {
            var code = $"COST-{order}-{Guid.NewGuid():N}";
            return new ProductVariant
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                ProductId = product.Id,
                SortOrder = order,
                Sku = code,
                SkuNormalized = code,
                OptionSignature = $"Beden={order}",
                CostPrice = cost,
                CreatedAt = fixture.Now,
                UpdatedAt = fixture.Now,
                Version = 1
            };
        }
        // The editor loaded 40; a Maliyet Excel import then set 55, bumping only the variant's version.
        var imported = NewVariant(0, 55m);
        imported.Version = 2;
        var empty = NewVariant(1, null);
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.Products.Add(product);
        db.ProductVariants.AddRange(imported, empty);
        await db.SaveChangesAsync();

        var service = CatalogServiceGraph.Create(
            db,
            null!,
            new ConfigurationBuilder().Build(),
            fixture.TimeProvider,
            new MemoryCache(new MemoryCacheOptions()));
        Task<ServiceResult<ProductView>> SaveAsync(decimal importedCost, decimal? importedLoadedCost) => service.UpdateProductAsync(
            tenant.Id,
            product.Id,
            product.Version,
            new UpdateProductCommand(
                product.Title,
                Product.OpeningOf(product).Description!,
                null,
                null,
                VariantUpdates:
                [
                    new UpdateVariantCommand(imported.Id, imported.Sku, null, null, 0, CostPrice: importedCost, LoadedCostPrice: importedLoadedCost),
                    new UpdateVariantCommand(empty.Id, empty.Sku, null, null, 1, CostPrice: 30m, LoadedCostPrice: null)
                ]),
            CancellationToken.None);

        var stale = await SaveAsync(45m, 40m);
        Assert.False(stale.Succeeded);
        Assert.Equal("VARIANT_COST_CHANGED", stale.Error!.Code);
        Assert.Equal(409, stale.Error.Status);
        Assert.Contains("55 TL", stale.Error.Message);
        db.ChangeTracker.Clear();
        var afterRefusal = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenant.Id).OrderBy(x => x.SortOrder).ToListAsync();
        Assert.Equal([55m, null], afterRefusal.Select(x => x.CostPrice));
        Assert.Equal([2L, 1L], afterRefusal.Select(x => x.Version));

        // After a reload the editor carries the current cost (55; the empty one stays empty) and the save goes through.
        var current = await SaveAsync(45m, 55m);
        Assert.True(current.Succeeded, current.Error?.Message);
        db.ChangeTracker.Clear();
        var afterSave = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenant.Id).OrderBy(x => x.SortOrder).ToListAsync();
        Assert.Equal([45m, 30m], afterSave.Select(x => x.CostPrice));

        // Desi the same way: the editor opened with no desi, then the products import set 4 on the first variant.
        await db.ProductVariants.Where(x => x.Id == imported.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Version, x => x.Version + 1));
        // KATALOG-14 D5 step C: the desi is the model's; the import gave it to the model.
        await db.ProductModels.Where(x => db.Products.Any(p => p.Id == product.Id && p.FamilyId == x.Id)).ExecuteUpdateAsync(set => set.SetProperty(x => x.Desi, 4m));
        var productVersion = (await db.Products.AsNoTracking().SingleAsync(x => x.Id == product.Id)).Version;
        Task<ServiceResult<ProductView>> SaveDesiAsync(decimal? loadedDesi) => service.UpdateProductAsync(
            tenant.Id,
            product.Id,
            productVersion,
            new UpdateProductCommand(
                product.Title,
                Product.OpeningOf(product).Description!,
                null,
                null,
                VariantUpdates:
                [
                    new UpdateVariantCommand(imported.Id, imported.Sku, null, null, 0, Desi: 3m, LoadedDesi: loadedDesi),
                    new UpdateVariantCommand(empty.Id, empty.Sku, null, null, 1)
                ]),
            CancellationToken.None);
        var staleDesi = await SaveDesiAsync(null);
        Assert.Equal(("VARIANT_DESI_CHANGED", (int?)409), (staleDesi.Error?.Code, staleDesi.Error?.Status));
        db.ChangeTracker.Clear();
        Assert.Equal(4m, (await EffectiveCatalog.Variants(db).SingleAsync(x => x.Id == imported.Id)).Desi);
        var currentDesi = await SaveDesiAsync(4m);
        Assert.True(currentDesi.Succeeded, currentDesi.Error?.Message);
        db.ChangeTracker.Clear();
        var afterDesi = await EffectiveCatalog.Variants(db).Where(x => x.TenantId == tenant.Id).OrderBy(x => x.SortOrder).ToListAsync();
        // KATALOG-14 phase D5b: the desi is the model's, so the one given to a variant reaches every variant.
        Assert.Equal([3m, 3m], afterDesi.Select(x => x.Desi));

        await transaction.RollbackAsync();
    }

    // O7: an updated and a new variant given the same code in one save are refused as a 409 naming the code and both
    // rows, nothing written (the unique index made it a 500). D6: a deleted variant's code may go to a kept one.
    [PostgreSqlFact]
    public async Task UpdateProductAsync_RefusesOneCodeOnTwoRowsOfTheSave_AndLetsADeletedVariantsCodeMove()
    {
        var tenant = NewTenant("variant-code-save");
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = $"Code save {Guid.NewGuid():N}", Status = ProductStatus.Draft, VatRate = 10m, VatInclusion = "INCLUDED", Description = "Code save test", DefaultListPrice = 0m, DefaultSalePrice = 0m, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };
        var suffix = Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        ProductVariant NewVariant(int order)
        {
            var code = $"CS{order}-{suffix}";
            return new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, SortOrder = order, Sku = code, SkuNormalized = CatalogKeyNormalizer.Key(code), OptionSignature = $"Beden={order}", CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };
        }
        var kept = NewVariant(0);
        var removed = NewVariant(1);
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.Products.Add(product);
        db.ProductVariants.AddRange(kept, removed);
        await db.SaveChangesAsync();
        var service = CatalogServiceGraph.Create(db, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider, new MemoryCache(new MemoryCacheOptions()));

        var shared = $"CSX-{suffix}";
        var clash = await service.UpdateProductAsync(tenant.Id, product.Id, product.Version,
            new UpdateProductCommand(product.Title, Product.OpeningOf(product).Description!, null, null,
                VariantUpdates: [new UpdateVariantCommand(kept.Id, shared, null, null)],
                VariantsToCreate: [new CreateVariantCommand(shared, null, null)]),
            CancellationToken.None);
        Assert.False(clash.Succeeded);
        Assert.Equal("VARIANT_CODE_CONFLICT_REVIEW_REQUIRED", clash.Error!.Code);
        Assert.Equal(409, clash.Error.Status);
        Assert.Contains($"{shared} iki varyantta kullanılıyor", clash.Error.Message);
        var entry = Assert.Single(clash.Error.FieldErrors!["variantCodeConflicts"]);
        Assert.Equal($"sku\t{shared}\t\tSAME_SAVE\tnew:0,variant:{kept.Id:D}", entry);
        db.ChangeTracker.Clear();
        Assert.Equal(kept.Sku, (await db.ProductVariants.AsNoTracking().SingleAsync(x => x.Id == kept.Id)).Sku);
        Assert.Equal(2, await db.ProductVariants.AsNoTracking().CountAsync(x => x.TenantId == tenant.Id));

        // D6: the deleted row's stock code goes to the kept row in the same save.
        var moved = await service.UpdateProductAsync(tenant.Id, product.Id, product.Version,
            new UpdateProductCommand(product.Title, Product.OpeningOf(product).Description!, null, null,
                VariantUpdates: [new UpdateVariantCommand(kept.Id, removed.Sku, null, null)],
                VariantIdsToDelete: [removed.Id]),
            CancellationToken.None);
        Assert.True(moved.Succeeded, moved.Error?.Message);
        db.ChangeTracker.Clear();
        var left = Assert.Single(await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToListAsync());
        Assert.Equal((kept.Id, removed.Sku), (left.Id, left.Sku));

        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task UpdateProductAsync_WhenVariantIdsToDeleteAreSent_RemovesThemWithTheirStockAndKeepsTheRest()
    {
        var tenant = NewTenant("variant-delete");
        var product = new Product
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            Title = $"Variant delete {Guid.NewGuid():N}",
            // A draft: the saves below send only what the test is about; a card on sale needs every required field.
            Status = ProductStatus.Draft,
            VatRate = 10m,
            VatInclusion = "INCLUDED",
            Description = "Variant delete test",
            DefaultListPrice = 0m,
            DefaultSalePrice = 0m,
            CreatedAt = fixture.Now,
            UpdatedAt = fixture.Now,
            Version = 1
        };
        ProductVariant NewVariant(int order)
        {
            var code = $"DEL-{order}-{Guid.NewGuid():N}";
            return new ProductVariant
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                ProductId = product.Id,
                SortOrder = order,
                Sku = code,
                SkuNormalized = code,
                OptionSignature = $"Beden={order}",
                CreatedAt = fixture.Now,
                UpdatedAt = fixture.Now,
                Version = 1
            };
        }
        var kept = NewVariant(0);
        var removed = NewVariant(1);
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.Products.Add(product);
        db.ProductVariants.AddRange(kept, removed);
        db.InventoryItems.AddRange(
            new InventoryItem { Id = Guid.CreateVersion7(), TenantId = tenant.Id, VariantId = kept.Id, LocationCode = "MAIN", OnHand = 5, Available = 5 },
            new InventoryItem { Id = Guid.CreateVersion7(), TenantId = tenant.Id, VariantId = removed.Id, LocationCode = "MAIN", OnHand = 3, Available = 3 });
        await db.SaveChangesAsync();

        var service = CatalogServiceGraph.Create(
            db,
            null!,
            new ConfigurationBuilder().Build(),
            fixture.TimeProvider,
            new MemoryCache(new MemoryCacheOptions()));

        var blocked = await service.UpdateProductAsync(
            tenant.Id,
            product.Id,
            product.Version,
            new UpdateProductCommand(product.Title, Product.OpeningOf(product).Description!, null, null, VariantIdsToDelete: [kept.Id, removed.Id]),
            CancellationToken.None);
        Assert.False(blocked.Succeeded);

        var updated = await service.UpdateProductAsync(
            tenant.Id,
            product.Id,
            product.Version,
            new UpdateProductCommand(product.Title, Product.OpeningOf(product).Description!, null, null, VariantIdsToDelete: [removed.Id]),
            CancellationToken.None);
        Assert.True(updated.Succeeded, updated.Error?.Message);
        Assert.Equal(kept.Id, Assert.Single(updated.Value!.Variants).Id);

        db.ChangeTracker.Clear();
        Assert.False(await db.ProductVariants.AsNoTracking().AnyAsync(x => x.TenantId == tenant.Id && x.Id == removed.Id));
        Assert.False(await db.InventoryItems.AsNoTracking().AnyAsync(x => x.TenantId == tenant.Id && x.VariantId == removed.Id));
        Assert.True(await db.InventoryItems.AsNoTracking().AnyAsync(x => x.TenantId == tenant.Id && x.VariantId == kept.Id));
        // The deleted variant left its audit row in the same save (B14B review); the refused attempt left none.
        var audit = Assert.Single(await db.AuditLogs.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.Action == ProductDeleteService.VariantDeletedAuditAction).ToListAsync());
        Assert.Equal((removed.Id.ToString("D"), "ProductVariant"), (audit.TargetId, audit.TargetType));
        Assert.Contains(removed.Sku, audit.Reason, StringComparison.Ordinal);

        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task UpdateProductAsync_WhenDeletedVariantHasOrderStockMovement_IsRefusedAndKeepsTheLedger()
    {
        var tenant = NewTenant("variant-delete-ledger");
        var product = new Product
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            Title = $"Ledger delete {Guid.NewGuid():N}",
            VatRate = 10m,
            VatInclusion = "INCLUDED",
            Description = "Ledger delete test",
            DefaultListPrice = 0m,
            DefaultSalePrice = 0m,
            CreatedAt = fixture.Now,
            UpdatedAt = fixture.Now,
            Version = 1
        };
        ProductVariant NewVariant(int order)
        {
            var code = $"LDG-{order}-{Guid.NewGuid():N}";
            return new ProductVariant
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                ProductId = product.Id,
                SortOrder = order,
                Sku = code,
                SkuNormalized = code,
                OptionSignature = $"Beden={order}",
                CreatedAt = fixture.Now,
                UpdatedAt = fixture.Now,
                Version = 1
            };
        }
        var kept = NewVariant(0);
        var sold = NewVariant(1);
        var soldItem = new InventoryItem { Id = Guid.CreateVersion7(), TenantId = tenant.Id, VariantId = sold.Id, LocationCode = "MAIN", OnHand = 3, Reserved = 1, Available = 2 };
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.Products.Add(product);
        db.ProductVariants.AddRange(kept, sold);
        db.InventoryItems.AddRange(
            new InventoryItem { Id = Guid.CreateVersion7(), TenantId = tenant.Id, VariantId = kept.Id, LocationCode = "MAIN", OnHand = 5, Available = 5 },
            soldItem);
        db.StockLedgerEntries.Add(new StockLedgerEntry
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            InventoryItemId = soldItem.Id,
            MovementType = "ORDER_RESERVED",
            QuantityDelta = -1,
            SourceType = "ORDER_LINE",
            SourceId = Guid.NewGuid().ToString("D"),
            SourceEventId = "ledger-delete-test",
            IdempotencyKey = $"ledger-delete-test:{Guid.NewGuid():N}",
            OccurredAt = fixture.Now,
            RecordedAt = fixture.Now,
            CorrelationId = "ledger-delete-test"
        });
        await db.SaveChangesAsync();

        var service = CatalogServiceGraph.Create(
            db,
            null!,
            new ConfigurationBuilder().Build(),
            fixture.TimeProvider,
            new MemoryCache(new MemoryCacheOptions()));

        var variantDelete = await service.UpdateProductAsync(
            tenant.Id,
            product.Id,
            product.Version,
            new UpdateProductCommand(product.Title, Product.OpeningOf(product).Description!, null, null, VariantIdsToDelete: [sold.Id]),
            CancellationToken.None);
        Assert.False(variantDelete.Succeeded);
        Assert.Equal("VARIANT_DELETE_BLOCKED", variantDelete.Error!.Code);
        Assert.Equal(409, variantDelete.Error.Status);

        db.ChangeTracker.Clear();
        Assert.True(await db.ProductVariants.AsNoTracking().AnyAsync(x => x.TenantId == tenant.Id && x.Id == sold.Id));
        Assert.True(await db.StockLedgerEntries.AsNoTracking().AnyAsync(x => x.TenantId == tenant.Id && x.InventoryItemId == soldItem.Id));

        await transaction.RollbackAsync();
    }

    // A product is deleted with its stock history: an order stock movement and an open reservation no longer refuse it.
    [PostgreSqlFact]
    public async Task DeleteProductAsync_WithOrderStockMovementAndReservation_DeletesTheProductAndItsStockHistory()
    {
        var tenant = NewTenant("product-delete-history");
        var product = new Product
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            Title = $"History delete {Guid.NewGuid():N}",
            VatRate = 10m,
            VatInclusion = "INCLUDED",
            Description = "History delete test",
            DefaultListPrice = 0m,
            DefaultSalePrice = 0m,
            CreatedAt = fixture.Now,
            UpdatedAt = fixture.Now,
            Version = 1
        };
        var code = $"HST-{Guid.NewGuid():N}";
        var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = code, SkuNormalized = code, OptionSignature = "Beden=M", CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };
        var item = new InventoryItem { Id = Guid.CreateVersion7(), TenantId = tenant.Id, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 3, Reserved = 1, Available = 2 };
        // The delete opens its own transaction, so the rows are committed and the tenant removed at the end.
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.Products.Add(product);
        db.ProductVariants.Add(variant);
        db.InventoryItems.Add(item);
        db.StockLedgerEntries.Add(new StockLedgerEntry
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            InventoryItemId = item.Id,
            MovementType = "ORDER_RESERVED",
            QuantityDelta = -1,
            SourceType = "ORDER_LINE",
            SourceId = Guid.NewGuid().ToString("D"),
            SourceEventId = "history-delete-test",
            IdempotencyKey = $"history-delete-test:{Guid.NewGuid():N}",
            OccurredAt = fixture.Now,
            RecordedAt = fixture.Now,
            CorrelationId = "history-delete-test"
        });
        db.StockReservations.Add(new StockReservation { Id = Guid.CreateVersion7(), TenantId = tenant.Id, InventoryItemId = item.Id, SourceType = "ORDER_LINE", SourceId = Guid.NewGuid().ToString("D"), Quantity = 1 });
        await db.SaveChangesAsync();
        // A closed report worked out after the seed and before the delete.
        var reported = new ReportCache.Entry(null!, DateTimeOffset.UtcNow + ReportCache.CommitSlack, fixture.Now.AddDays(-30), fixture.Now.AddDays(-1), true);
        Assert.False(await ReportCache.ChangedSinceAsync(db, tenant.Id, reported, CancellationToken.None));

        var service = CatalogServiceGraph.Create(db, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider, new MemoryCache(new MemoryCacheOptions()));
        var deleted = await service.DeleteProductAsync(tenant.Id, product.Id, product.Version, CancellationToken.None);

        Assert.True(deleted.Succeeded, deleted.Error?.Message);
        db.ChangeTracker.Clear();
        // The SQL delete raises no change event of its own: the delete announces the product, and the report is dropped.
        Assert.True(await db.IntegrationOutboxEvents.AsNoTracking().AnyAsync(x => x.TenantId == tenant.Id && x.AggregateType == "Product"
            && x.AggregateId == product.Id && x.OperationType == "deleted"));
        Assert.True(await ReportCache.ChangedSinceAsync(db, tenant.Id, reported, CancellationToken.None));
        Assert.False(await db.Products.AsNoTracking().AnyAsync(x => x.TenantId == tenant.Id && x.Id == product.Id));
        Assert.False(await db.InventoryItems.AsNoTracking().AnyAsync(x => x.TenantId == tenant.Id && x.Id == item.Id));
        Assert.False(await db.StockLedgerEntries.AsNoTracking().AnyAsync(x => x.TenantId == tenant.Id && x.InventoryItemId == item.Id));
        Assert.False(await db.StockReservations.AsNoTracking().AnyAsync(x => x.TenantId == tenant.Id && x.InventoryItemId == item.Id));

        await db.IntegrationOutboxEvents.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
        await db.Tenants.Where(x => x.Id == tenant.Id).ExecuteDeleteAsync();
    }

    // A delete the user confirmed goes through: the publication and price/stock jobs still waiting for the product (an
    // approval check that keeps retrying, a running one included, and a price send of its own) are cancelled with it,
    // a bulk send that also carries another product stays, and the order keeps its line without the variant.
    [PostgreSqlFact]
    public async Task BulkDeleteProductsAsync_WithPendingJobs_DeletesAndCancelsThem_KeepingOrders()
    {
        var tenant = NewTenant("product-delete-pending-jobs");
        var connection = NewQuestionConnection(tenant);
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Silinecek ürün", Description = "", CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };
        var other = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Kalan ürün", Description = "", CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };
        var code = $"DEL-{Guid.NewGuid():N}";
        var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = code, SkuNormalized = code, OptionSignature = "-", CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };
        var otherCode = $"KEEP-{Guid.NewGuid():N}";
        var otherVariant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = other.Id, Sku = otherCode, SkuNormalized = otherCode, OptionSignature = "-", CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };
        IntegrationJob Job(string type, JobStatus status, string payload, string? dedup = null)
        {
            var job = NewJob(tenant.Id);
            job.ConnectionId = connection.Id;
            job.JobType = type; job.Stamped();
            job.Status = status;
            job.PayloadJson = payload;
            if (dedup is not null) job.JobDedupKey = dedup;
            if (status == JobStatus.Leased) { job.LeaseTokenHash = "lease"; job.LeaseExpiresAt = fixture.Now.AddMinutes(5); }
            return job;
        }
        PriceInventoryPushLine Line(Guid variantId) => new(variantId, Guid.CreateVersion7(), "B", 1m, 100m, 90m, "TRY", 1, 1, "h");
        var approval = Job(MarketplaceJobTypes.ProductApprovalReconcile, JobStatus.RetryScheduled, $$"""{"ProductId":"{{product.Id:D}}"}""", $"product-approval:{connection.Id:N}:{product.Id:N}");
        var runningApproval = Job(MarketplaceJobTypes.ProductApprovalReconcile, JobStatus.Leased, $$"""{"ProductId":"{{product.Id:D}}","attempt":2}""");
        var ownSend = Job(MarketplaceJobTypes.PriceInventorySync, JobStatus.Pending, JsonSerializer.Serialize(new PriceInventoryJobPayload(Guid.CreateVersion7(), connection.Id, "SUBMIT", "h", "{}", [Line(variant.Id)], null, null)));
        var orderId = Guid.CreateVersion7();
        var lineId = Guid.CreateVersion7();

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.Products.AddRange(product, other);
            seedDb.ProductVariants.AddRange(variant, otherVariant);
            seedDb.IntegrationJobs.AddRange(approval, runningApproval, ownSend);
            seedDb.Orders.Add(NewInvoiceTestOrder(tenant.Id, connection.Id, orderId, "delete-order-1", isReturnClaim: false, fixture.Now));
            seedDb.OrderLines.Add(new OrderLine { Id = lineId, TenantId = tenant.Id, OrderId = orderId, VariantId = variant.Id, ExternalLineId = "line-1", Sku = code, TitleSnapshot = "Silinecek ürün", OrderedQuantity = 1m, UnitPrice = 100m, VatRate = 10m, RawStatus = "Created", Version = 1 });
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using (var db = fixture.CreateContext())
            {
                var service = CatalogServiceGraph.Create(db, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider, new MemoryCache(new MemoryCacheOptions()));
                var preview = await service.PreviewProductDeleteAsync(tenant.Id, new([product.Id]), CancellationToken.None);
                Assert.Equal(3, preview.Value!.PendingJobCount);
                var deleted = await service.BulkDeleteProductsAsync(tenant.Id, new([product.Id]), CancellationToken.None);
                Assert.True(deleted.Succeeded, deleted.Error?.Message);
                Assert.Equal(new ProductDeleteResult(1, 3), deleted.Value);
            }

            await using var verificationDb = fixture.CreateContext();
            Assert.False(await verificationDb.Products.AsNoTracking().AnyAsync(x => x.TenantId == tenant.Id && x.Id == product.Id));
            Assert.True(await verificationDb.Products.AsNoTracking().AnyAsync(x => x.TenantId == tenant.Id && x.Id == other.Id));
            var jobs = await verificationDb.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToListAsync();
            Assert.All(jobs, job => Assert.Equal(JobStatus.Cancelled, job.Status));
            Assert.All(jobs, job => Assert.Equal("PRODUCT_DELETED", job.LastErrorCode));
            Assert.All(jobs, job => Assert.Null(job.LeaseTokenHash));
            // K2: the job screens hear of each cancelled job (a product's few jobs, one event each).
            var jobIds = jobs.Select(job => (Guid?)job.Id).ToList();
            Assert.Equal(jobs.Count, await verificationDb.IntegrationOutboxEvents.AsNoTracking().CountAsync(x => x.ResourceType == "jobs" && jobIds.Contains(x.AggregateId)));
            var line = await verificationDb.OrderLines.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.Id == lineId);
            Assert.Null(line.VariantId);
            Assert.True(await verificationDb.Orders.AsNoTracking().AnyAsync(x => x.TenantId == tenant.Id && x.Id == orderId));

            // A bulk send that also carries another product's line belongs to that product too: it is not cancelled,
            // and the delete waits for it.
            var shared = Job(MarketplaceJobTypes.PriceInventorySync, JobStatus.Pending, JsonSerializer.Serialize(new PriceInventoryJobPayload(Guid.CreateVersion7(), connection.Id, "SUBMIT", "h", "{}", [Line(otherVariant.Id), Line(Guid.CreateVersion7())], null, null)));
            verificationDb.IntegrationJobs.Add(shared);
            await verificationDb.SaveChangesAsync();
            var service2 = CatalogServiceGraph.Create(verificationDb, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider, new MemoryCache(new MemoryCacheOptions()));
            var refused = await service2.BulkDeleteProductsAsync(tenant.Id, new([other.Id]), CancellationToken.None);
            Assert.Equal("PRODUCT_DELETE_BLOCKED", refused.Error?.Code);
            Assert.Equal(JobStatus.Pending, (await verificationDb.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == shared.Id)).Status);
        }
        finally
        {
            await using var cleanupDb = fixture.CreateContext();
            await cleanupDb.IntegrationJobs.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.IntegrationOutboxEvents.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.OrderLines.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.Orders.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.ProductVariants.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.Products.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.PlatformConnections.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.Tenants.Where(x => x.Id == tenant.Id).ExecuteDeleteAsync();
        }
    }

    [PostgreSqlFact]
    public async Task UpdateProductAsync_WhenDeletedVariantIsNamedOnlyByABlockedJob_DeletesItButAPendingJobStillRefuses()
    {
        var tenant = NewTenant("variant-delete-blocked-job");
        var product = new Product
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            Title = $"Blocked job delete {Guid.NewGuid():N}",
            // A draft: the saves below send only what the test is about; a card on sale needs every required field.
            Status = ProductStatus.Draft,
            VatRate = 10m,
            VatInclusion = "INCLUDED",
            Description = "Blocked job delete test",
            DefaultListPrice = 0m,
            DefaultSalePrice = 0m,
            CreatedAt = fixture.Now,
            UpdatedAt = fixture.Now,
            Version = 1
        };
        ProductVariant NewVariant(int order)
        {
            var code = $"BLK-{order}-{Guid.NewGuid():N}";
            return new ProductVariant
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                ProductId = product.Id,
                SortOrder = order,
                Sku = code,
                SkuNormalized = code,
                OptionSignature = $"Beden={order}",
                CreatedAt = fixture.Now,
                UpdatedAt = fixture.Now,
                Version = 1
            };
        }
        var kept = NewVariant(0);
        var removed = NewVariant(1);
        // A bulk price/stock sync names every variant of the connection in its payload.
        var job = NewJob(tenant.Id);
        job.JobType = MarketplaceJobTypes.PriceInventorySync; job.Stamped();
        job.PayloadJson = $$"""{"variantIds":["{{kept.Id:D}}","{{removed.Id:D}}"]}""";
        job.Status = JobStatus.Pending;
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.Products.Add(product);
        db.ProductVariants.AddRange(kept, removed);
        db.IntegrationJobs.Add(job);
        await db.SaveChangesAsync();

        var service = CatalogServiceGraph.Create(
            db,
            null!,
            new ConfigurationBuilder().Build(),
            fixture.TimeProvider,
            new MemoryCache(new MemoryCacheOptions()));

        var whilePending = await service.UpdateProductAsync(
            tenant.Id,
            product.Id,
            product.Version,
            new UpdateProductCommand(product.Title, Product.OpeningOf(product).Description!, null, null, VariantIdsToDelete: [removed.Id]),
            CancellationToken.None);
        Assert.False(whilePending.Succeeded);
        Assert.Equal("VARIANT_DELETE_BLOCKED", whilePending.Error!.Code);
        Assert.Equal(409, whilePending.Error.Status);

        // Blocked is terminal: the job will never run, so it no longer holds the variant.
        db.ChangeTracker.Clear();
        await db.IntegrationJobs.Where(x => x.Id == job.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Blocked));
        var whileBlocked = await service.UpdateProductAsync(
            tenant.Id,
            product.Id,
            product.Version,
            new UpdateProductCommand(product.Title, Product.OpeningOf(product).Description!, null, null, VariantIdsToDelete: [removed.Id]),
            CancellationToken.None);
        Assert.True(whileBlocked.Succeeded, whileBlocked.Error?.Message);
        Assert.Equal(kept.Id, Assert.Single(whileBlocked.Value!.Variants).Id);

        db.ChangeTracker.Clear();
        Assert.False(await db.ProductVariants.AsNoTracking().AnyAsync(x => x.TenantId == tenant.Id && x.Id == removed.Id));
        var storedJob = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == job.Id);
        Assert.Equal(JobStatus.Blocked, storedJob.Status);
        Assert.Equal(job.PayloadJson, storedJob.PayloadJson);

        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task UpdateProductAsync_WhenEditorSendsTheWholeFamily_TouchesOnlySiblingsWhoseDataChanged()
    {
        var tenant = NewTenant("family-save");
        var modelCode = $"MODEL-{Guid.NewGuid():N}";
        Product NewProduct(string title, ProductStatus status) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            Title = title,
            VatRate = 10m,
            VatInclusion = "INCLUDED",
            Description = "Family save test",
            Status = status,
            DefaultListPrice = 0m,
            DefaultSalePrice = 0m,
            CreatedAt = fixture.Now,
            UpdatedAt = fixture.Now,
            Version = 1
        };
        ProductVariant NewVariant(Product owner, string color, ProductStatus status)
        {
            var code = $"FAM-{color}-{Guid.NewGuid():N}";
            return new ProductVariant
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                ProductId = owner.Id,
                Sku = code,
                SkuNormalized = code,
                Barcode = code,
                BarcodeNormalized = code,
                Desi = 1m,
                ModelCode = modelCode,
                OptionSignature = $"Renk: {color}",
                Status = status,
                DefaultSalePrice = 100m,
                DefaultListPrice = 100m,
                CreatedAt = fixture.Now,
                UpdatedAt = fixture.Now,
                Version = 1
            };
        }
        var primary = NewProduct("Siyah", ProductStatus.Draft);
        var archivedSibling = NewProduct("Kırmızı", ProductStatus.Archived);
        var draftSibling = NewProduct("Mavi", ProductStatus.Draft);
        var pricedSibling = NewProduct("Yeşil", ProductStatus.Draft);
        var primaryVariant = NewVariant(primary, "Siyah", ProductStatus.Draft);
        var archivedVariant = NewVariant(archivedSibling, "Kırmızı", ProductStatus.Archived);
        var draftVariant = NewVariant(draftSibling, "Mavi", ProductStatus.Draft);
        var pricedVariant = NewVariant(pricedSibling, "Yeşil", ProductStatus.Draft);
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        // The family goes on sale below, so it carries the required brand and category (ProductRequiredFields).
        var brand = new Brand { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Name = "Ravencia", NormalizedName = "RAVENCIA", CreatedAt = fixture.Now, UpdatedAt = fixture.Now };
        var category = new Category { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Name = "Bluz", NormalizedName = "BLUZ", Path = "Bluz", CreatedAt = fixture.Now, UpdatedAt = fixture.Now };
        db.Brands.Add(brand);
        db.Categories.Add(category);
        db.Products.AddRange(primary, archivedSibling, draftSibling, pricedSibling);
        db.ProductVariants.AddRange(primaryVariant, archivedVariant, draftVariant, pricedVariant);
        await db.SaveChangesAsync();
        var service = CatalogServiceGraph.Create(db, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider, new MemoryCache(new MemoryCacheOptions()));
        UpdateVariantCommand Row(ProductVariant variant, int order, decimal salePrice = 100m) =>
            new(variant.Id, variant.Sku, variant.Barcode, modelCode, order, new Dictionary<string, string> { ["Renk"] = variant.OptionSignature["Renk: ".Length..] }, DefaultListPrice: 100m, DefaultSalePrice: salePrice);

        // The editor always sends the family's status and every family row; only the green row changes.
        var saved = await service.UpdateProductAsync(
            tenant.Id,
            primary.Id,
            primary.Version,
            new UpdateProductCommand(primary.Title, Product.OpeningOf(primary).Description!, null, null, Status: "DRAFT", VariantUpdates: [Row(primaryVariant, 0), Row(archivedVariant, 0), Row(draftVariant, 0), Row(pricedVariant, 0, salePrice: 90m)]),
            CancellationToken.None);
        Assert.True(saved.Succeeded, saved.Error?.Message);
        db.ChangeTracker.Clear();
        var products = await db.Products.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToDictionaryAsync(x => x.Id);
        Assert.Equal(ProductStatus.Archived, products[archivedSibling.Id].Status);
        Assert.Equal(1, products[archivedSibling.Id].Version);
        Assert.Equal(1, products[draftSibling.Id].Version);
        Assert.Equal(2, products[pricedSibling.Id].Version);
        var variants = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToDictionaryAsync(x => x.Id);
        Assert.Equal(1, variants[archivedVariant.Id].Version);
        Assert.Equal(1, variants[draftVariant.Id].Version);
        Assert.Equal(90m, variants[pricedVariant.Id].DefaultSalePrice);

        // Activating the family moves the siblings that were on the same status, never the archived colour.
        var activated = await service.UpdateProductAsync(
            tenant.Id,
            primary.Id,
            products[primary.Id].Version,
            new UpdateProductCommand(primary.Title, Product.OpeningOf(primary).Description!, brand.Id, category.Id, Status: "ACTIVE", VariantUpdates: [Row(primaryVariant, 0), Row(archivedVariant, 0), Row(draftVariant, 0), Row(pricedVariant, 0, salePrice: 90m)]),
            CancellationToken.None);
        Assert.True(activated.Succeeded, activated.Error?.Message);
        db.ChangeTracker.Clear();
        products = await db.Products.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToDictionaryAsync(x => x.Id);
        Assert.Equal(ProductStatus.Active, products[primary.Id].Status);
        Assert.Equal(ProductStatus.Active, products[draftSibling.Id].Status);
        Assert.Equal(ProductStatus.Archived, products[archivedSibling.Id].Status);
        Assert.Equal(1, products[archivedSibling.Id].Version);
        variants = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToDictionaryAsync(x => x.Id);
        Assert.Equal(ProductStatus.Archived, variants[archivedVariant.Id].Status);
        Assert.Equal(ProductStatus.Active, variants[draftVariant.Id].Status);

        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task ReceiveAsync_WhenSameWebhookArrivesConcurrently_CreatesOneInboxMessageAndOneJob()
    {
        var tenant = NewTenant("webhook");
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = "TRENDYOL",
            Environment = "STAGE",
            DisplayName = "Concurrent webhook test",
            ExternalStoreId = $"store-{Guid.NewGuid():N}",
            Status = "ACTIVE",
            ApiVersion = "V2",
            Version = 1
        };
        const string routeToken = "concurrent-webhook-route-token";
        var subscription = new WebhookSubscription
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            RouteTokenHash = fixture.TokenHasher.Hash(routeToken),
            AuthenticationType = "API_KEY",
            ProtectedVerifierSecret = "test-secret",
            Status = "ACTIVE",
            Version = 1
        };
        const string externalMessageId = "content:concurrent-event";
        const string firstRawJson = "{\"content\":[{\"id\":\"concurrent-event\"}],\"page\":0}";
        const string secondRawJson = "{ \"page\": 0, \"content\": [ { \"id\": \"concurrent-event\" } ] }";
        var firstVerifier = new FixedWebhookVerifier(new(externalMessageId, "payload-hash-a", "ORDERS", firstRawJson));
        var secondVerifier = new FixedWebhookVerifier(new(externalMessageId, "payload-hash-b", "ORDERS", secondRawJson));

        try
        {
            await using (var setupDb = fixture.CreateContext())
            {
                setupDb.Tenants.Add(tenant);
                setupDb.PlatformConnections.Add(connection);
                setupDb.WebhookSubscriptions.Add(subscription);
                await setupDb.SaveChangesAsync();
            }

            var requests = Enumerable.Range(0, 16)
                .Select(index => index % 2 == 0
                    ? ReceiveWebhookAsync(connection.PublicId, routeToken, firstRawJson, $"concurrent-{index}", firstVerifier)
                    : ReceiveWebhookAsync(connection.PublicId, routeToken, secondRawJson, $"concurrent-{index}", secondVerifier))
                .ToArray();
            var results = await Task.WhenAll(requests);

            Assert.All(results, result => Assert.True(result.Succeeded, result.Error?.Code));

            await using var verifyDb = fixture.CreateContext();
            var inboxCount = await verifyDb.InboxMessages.CountAsync(x =>
                x.TenantId == tenant.Id &&
                x.Source == "TRENDYOL_WEBHOOK" &&
                x.ExternalMessageId == externalMessageId);
            var jobDedupKey = $"webhook:{connection.Id}:{externalMessageId}";
            var jobCount = await verifyDb.IntegrationJobs.CountAsync(x =>
                x.TenantId == tenant.Id &&
                x.JobType == MarketplaceJobTypes.WebhookIngest &&
                x.JobDedupKey == jobDedupKey);
            var persistedSubscription = await verifyDb.WebhookSubscriptions.AsNoTracking().SingleAsync(x => x.Id == subscription.Id);

            Assert.Equal(1, inboxCount);
            Assert.Equal(1, jobCount);
            Assert.NotNull(persistedSubscription.LastReceivedAt);
        }
        finally
        {
            await using var cleanupDb = fixture.CreateContext();
            await cleanupDb.IntegrationJobs.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.InboxMessages.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.IntegrationOutboxEvents.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.WebhookSubscriptions.Where(x => x.Id == subscription.Id).ExecuteDeleteAsync();
            await cleanupDb.PlatformConnections.Where(x => x.Id == connection.Id).ExecuteDeleteAsync();
            await cleanupDb.Tenants.Where(x => x.Id == tenant.Id).ExecuteDeleteAsync();
        }
    }

    [PostgreSqlFact]
    public async Task ReceiveAsync_HepsiburadaClaimPackageQueuesPlatformSpecificIngestJob()
    {
        var tenant = NewTenant("hb-claim-package");
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = "HEPSIBURADA",
            Environment = "STAGE",
            DisplayName = "Hepsiburada claim package webhook test",
            ExternalStoreId = $"merchant-{Guid.NewGuid():N}",
            Status = "ACTIVE",
            ApiVersion = "V1.0",
            Version = 1
        };
        const string routeToken = "hepsiburada-claim-package-route-token";
        var subscription = new WebhookSubscription
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            RouteTokenHash = fixture.TokenHasher.Hash(routeToken),
            AuthenticationType = "API_KEY",
            ProtectedVerifierSecret = "test-secret",
            Status = "ACTIVE",
            Version = 1
        };
        const string externalMessageId = "claim_package:replacement-17:stable-hash";
        const string rawJson = """
        {
          "packageNumber":"replacement-17",
          "status":"Open",
          "claims":[{
            "number":"claim-17",
            "status":"Accepted",
            "claimType":"RenewProduct",
            "claimDate":"2026-09-28T12:15:00Z",
            "orderNumber":"order-17",
            "orderDate":"2026-09-20T10:00:00Z",
            "quantity":1,
            "line":{"lineItemId":"line-17","quantity":1,"merchantSku":"sku-17","price":9.99}
          }]
        }
        """;
        var verifier = new FixedWebhookVerifier(new(externalMessageId, "payload-hash", "CLAIM_PACKAGE", rawJson));

        try
        {
            await using (var setupDb = fixture.CreateContext())
            {
                setupDb.Tenants.Add(tenant);
                setupDb.PlatformConnections.Add(connection);
                setupDb.WebhookSubscriptions.Add(subscription);
                await setupDb.SaveChangesAsync();
            }

            var received = await ReceiveWebhookAsync(connection.PublicId, routeToken, rawJson, "claim-package-webhook-test", verifier);

            Assert.True(received.Succeeded, received.Error?.Code);
            await using var verifyDb = fixture.CreateContext();
            var inbox = await verifyDb.InboxMessages.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
            var job = await verifyDb.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
            using var jobPayload = System.Text.Json.JsonDocument.Parse(job.PayloadJson);
            Assert.Equal("HEPSIBURADA_WEBHOOK", inbox.Source);
            Assert.Equal($"{connection.Id:N}:{externalMessageId}", inbox.ExternalMessageId);
            Assert.Equal(MarketplaceJobTypes.HepsiburadaWebhookIngest, job.JobType);
            Assert.Equal("CLAIM_PACKAGE", jobPayload.RootElement.GetProperty("resourceType").GetString());
            Assert.Equal($"{connection.Id:N}:{externalMessageId}", jobPayload.RootElement.GetProperty("externalMessageId").GetString());
        }
        finally
        {
            await using var cleanupDb = fixture.CreateContext();
            await cleanupDb.IntegrationJobs.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.InboxMessages.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.IntegrationOutboxEvents.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.WebhookSubscriptions.Where(x => x.Id == subscription.Id).ExecuteDeleteAsync();
            await cleanupDb.PlatformConnections.Where(x => x.Id == connection.Id).ExecuteDeleteAsync();
            await cleanupDb.Tenants.Where(x => x.Id == tenant.Id).ExecuteDeleteAsync();
        }
    }

    private async Task<ServiceResult<bool>> ReceiveWebhookAsync(Guid connectionPublicId, string routeToken, string rawJson, string correlationId, IWebhookVerifier verifier)
    {
        await using var db = fixture.CreateContext();
        var service = new MarketplaceWebhookService(db, fixture.TokenHasher, verifier, fixture.TimeProvider);
        return await service.ReceiveAsync(
            connectionPublicId,
            routeToken,
            Encoding.UTF8.GetBytes(rawJson),
            new Dictionary<string, string>(),
            correlationId,
            CancellationToken.None);
    }

    [PostgreSqlFact]
    public async Task OperationalIssueDedupeKey_AllowsSameKeyAcrossTenants_ButRejectsDuplicateWithinTenant()
    {
        var firstTenant = NewTenant("tenant-a");
        var secondTenant = NewTenant("tenant-b");
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        {
            db.Tenants.AddRange(firstTenant, secondTenant);
            db.OperationalIssues.AddRange(
                NewIssue(firstTenant.Id, "same-key"),
                NewIssue(secondTenant.Id, "same-key"));
            await db.SaveChangesAsync();

            db.ChangeTracker.Clear();
            db.OperationalIssues.Add(NewIssue(firstTenant.Id, "same-key"));
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }
        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task ADraftConnectionIsRetestedAfterAPassingFaultOrARefusalOfUnchangedCredentials()
    {
        var tenant = NewTenant("connection-retest");
        var connection = NewQuestionConnection(tenant);
        connection.PlatformCode = "PAZARAMA";
        connection.Environment = "PRODUCTION";
        connection.ApiVersion = "V1";
        connection.Status = "DRAFT";
        connection.LastTestedAt = fixture.Now.AddMinutes(-20);
        connection.LastErrorCode = "PAZARAMA_GATEWAY_BLOCKED";
        var refused = NewQuestionConnection(tenant);
        refused.PlatformCode = "PAZARAMA";
        refused.Environment = "PRODUCTION";
        refused.ApiVersion = "V1";
        refused.ExternalStoreId = "seller-18";
        refused.Status = "DRAFT";
        refused.LastTestedAt = fixture.Now.AddHours(-2);
        refused.LastErrorCode = "PAZARAMA_CREDENTIALS_REJECTED";
        // The identity service refused credentials saved three hours ago (an outage on its side); refused for an hour
        // at the last test two hours ago, so the doubling pause (one hour) is over: retried.
        var refusedDuringOutage = NewQuestionConnection(tenant);
        refusedDuringOutage.PlatformCode = "PAZARAMA";
        refusedDuringOutage.Environment = "PRODUCTION";
        refusedDuringOutage.ApiVersion = "V1";
        refusedDuringOutage.ExternalStoreId = "seller-19";
        refusedDuringOutage.Status = "DRAFT";
        refusedDuringOutage.LastTestedAt = fixture.Now.AddHours(-2);
        refusedDuringOutage.LastErrorCode = "PAZARAMA_CREDENTIALS_REJECTED";
        // Refused for more than a day: the seller has to look at the credentials.
        var refusedLongAgo = NewQuestionConnection(tenant);
        refusedLongAgo.PlatformCode = "PAZARAMA";
        refusedLongAgo.Environment = "PRODUCTION";
        refusedLongAgo.ApiVersion = "V1";
        refusedLongAgo.ExternalStoreId = "seller-20";
        refusedLongAgo.Status = "DRAFT";
        refusedLongAgo.LastTestedAt = fixture.Now.AddHours(-2);
        refusedLongAgo.LastErrorCode = "PAZARAMA_CREDENTIALS_REJECTED";
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.AddRange(connection, refused, refusedDuringOutage, refusedLongAgo);
        PlatformCredential Credential(PlatformConnection owner, DateTimeOffset savedAt) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = owner.Id, CredentialType = "PAZARAMA_CLIENT", ProtectedPayload = "protected", MaskedHint = "test", CreatedAt = savedAt, Version = 1 };
        db.PlatformCredentials.AddRange(
            Credential(connection, fixture.Now),
            // Saved after the refused test: the new credentials get their own test, not a retry.
            Credential(refused, fixture.Now),
            Credential(refusedDuringOutage, fixture.Now.AddHours(-3)),
            Credential(refusedLongAgo, fixture.Now.AddHours(-30)));
        await db.SaveChangesAsync();
        var producer = new ScheduledJobProducer(db, fixture.TimeProvider, new ConfigurationBuilder().Build());

        var first = await producer.RetestTransientDraftsAsync(fixture.Now, CancellationToken.None);
        var second = await producer.RetestTransientDraftsAsync(fixture.Now, CancellationToken.None);

        Assert.Equal(2, first);
        Assert.Equal(0, second);
        var jobs = await db.IntegrationJobs.Where(x => x.TenantId == tenant.Id).ToListAsync();
        Assert.Equal(new[] { connection.Id, refusedDuringOutage.Id }.Order(), jobs.Select(job => job.ConnectionId!.Value).Order());
        Assert.All(jobs, job => Assert.Equal(MarketplaceJobTypes.PazaramaConnectionTest, job.JobType));
        Assert.All(jobs, job => Assert.StartsWith($"scheduled:connection-retest:{job.ConnectionId:N}:", job.JobDedupKey));
        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task AConnectionInUseThatCarriesAnErrorIsRetestedOnTheRecoveryLadder()
    {
        var tenant = NewTenant("connection-recover");
        var lastWeek = fixture.Now.AddDays(-7);
        PlatformConnection Connection(string store, string status, string? code, DateTimeOffset? testedAt)
        {
            var connection = NewQuestionConnection(tenant);
            connection.PlatformCode = "PAZARAMA";
            connection.Environment = "PRODUCTION";
            connection.ApiVersion = "V1";
            connection.ExternalStoreId = store;
            connection.Status = status;
            connection.LastErrorCode = code;
            connection.LastTestedAt = testedAt;
            connection.LastSuccessAt = lastWeek;
            return connection;
        }
        // Sync reads were refused from 20 minutes ago on (the last one 2 minutes ago): a quarter hour after the first, due.
        var refusedBySync = Connection("recover-1", "ACTIVE", "PAZARAMA_CREDENTIALS_REJECTED", lastWeek);
        // Refused for the first time 5 minutes ago: not yet.
        var refusedJustNow = Connection("recover-2", "ACTIVE", "PAZARAMA_CREDENTIALS_REJECTED", lastWeek);
        // Waiting for the seller's activation, its test failed 20 minutes ago: due (and it stays VERIFIED).
        var verifiedFailedTest = Connection("recover-3", "VERIFIED", "PAZARAMA_GATEWAY_BLOCKED", fixture.Now.AddMinutes(-20));
        // Two retests already failed, the last 5 hours ago: the six-hour step is not over.
        var onSixHourStep = Connection("recover-4", "ACTIVE", "PAZARAMA_CREDENTIALS_REJECTED", fixture.Now.AddHours(-5));
        // Disabled by the seller, or healthy: never tested on its own.
        var disabled = Connection("recover-5", "DISABLED", "PAZARAMA_CREDENTIALS_REJECTED", fixture.Now.AddHours(-3));
        var healthy = Connection("recover-6", "ACTIVE", null, lastWeek);
        var connections = new[] { refusedBySync, refusedJustNow, verifiedFailedTest, onSixHourStep, disabled, healthy };
        // Never PENDING: the lease tests in the same database take any pending job.
        IntegrationJob Job(PlatformConnection owner, string jobType, string dedup, DateTimeOffset createdAt) => new IntegrationJob
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = owner.Id,
            JobType = jobType,
            PayloadJson = "{}",
            PayloadVersion = 1,
            PayloadHash = "test-payload-hash",
            JobDedupKey = dedup,
            EffectIdempotencyKey = $"effect-{Guid.NewGuid():N}",
            Priority = 1,
            Status = JobStatus.Blocked,
            AvailableAt = createdAt,
            AttemptCount = 1,
            CorrelationId = $"corr-{Guid.NewGuid():N}",
            CreatedAt = createdAt,
            CompletedAt = createdAt,
            Version = 1
        }.Stamped();
        JobAttempt Attempt(IntegrationJob job, int number, DateTimeOffset startedAt) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            JobId = job.Id,
            AttemptNumber = number,
            StartedAt = startedAt,
            CompletedAt = startedAt.AddSeconds(1),
            Succeeded = false,
            ErrorCode = "PAZARAMA_CREDENTIALS_REJECTED"
        };
        var syncOfRefused = Job(refusedBySync, MarketplaceJobTypes.PazaramaOrderSync, $"scheduled:orders:{refusedBySync.Id:N}:1", fixture.Now.AddMinutes(-21));
        var syncOfJustRefused = Job(refusedJustNow, MarketplaceJobTypes.PazaramaOrderSync, $"scheduled:orders:{refusedJustNow.Id:N}:1", fixture.Now.AddMinutes(-6));
        var recoveryPrefix = $"scheduled:connection-recover:{onSixHourStep.Id:N}:";
        var firstRetest = Job(onSixHourStep, MarketplaceJobTypes.PazaramaConnectionTest, $"{recoveryPrefix}1", fixture.Now.AddHours(-6).AddMinutes(-20));
        var secondRetest = Job(onSixHourStep, MarketplaceJobTypes.PazaramaConnectionTest, $"{recoveryPrefix}2", fixture.Now.AddHours(-5));

        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.AddRange(connections);
        db.PlatformCredentials.AddRange(connections.Select(owner => new PlatformCredential { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = owner.Id, CredentialType = "CLIENT_CREDENTIALS", ProtectedPayload = "protected", MaskedHint = "test", CreatedAt = lastWeek.AddDays(-1), Version = 1 }));
        db.IntegrationJobs.AddRange(syncOfRefused, syncOfJustRefused, firstRetest, secondRetest);
        db.JobAttempts.AddRange(
            Attempt(syncOfRefused, 1, fixture.Now.AddMinutes(-20)),
            Attempt(syncOfRefused, 2, fixture.Now.AddMinutes(-2)),
            Attempt(syncOfJustRefused, 1, fixture.Now.AddMinutes(-5)));
        await db.SaveChangesAsync();
        var producer = new ScheduledJobProducer(db, fixture.TimeProvider, new ConfigurationBuilder().Build());

        await producer.RetestFailedOperationalConnectionsAsync(fixture.Now, CancellationToken.None);
        // A retest waiting for the connection is not doubled.
        await producer.RetestFailedOperationalConnectionsAsync(fixture.Now, CancellationToken.None);

        var queued = await db.IntegrationJobs.Where(x => x.TenantId == tenant.Id && x.Status == JobStatus.Pending).ToListAsync();
        Assert.Equal(new[] { refusedBySync.Id, verifiedFailedTest.Id }.Order(), queued.Select(job => job.ConnectionId!.Value).Order());
        Assert.All(queued, job =>
        {
            Assert.Equal(MarketplaceJobTypes.PazaramaConnectionTest, job.JobType);
            Assert.StartsWith($"scheduled:connection-recover:{job.ConnectionId:N}:", job.JobDedupKey);
            Assert.True(ConnectionAutoRecoveryPolicy.IsRecoveryPayload(job.PayloadJson));
            Assert.Equal(1, job.MaxAttempts);
        });
        // Queuing a retest changes no connection: a VERIFIED one is not activated, a disabled one stays disabled.
        var statuses = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToDictionaryAsync(x => x.Id, x => x.Status);
        Assert.Equal("VERIFIED", statuses[verifiedFailedTest.Id]);
        Assert.Equal("DISABLED", statuses[disabled.Id]);
        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task OperationalIssueRetention_ResolvesIssuesNotSeenForAMonthAndKeepsTheRest()
    {
        var tenant = NewTenant("issue-retention");
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        var stale = NewIssue(tenant.Id, "stale");
        stale.FirstSeenAt = stale.LastSeenAt = fixture.Now.AddDays(-45);
        var fresh = NewIssue(tenant.Id, "fresh");
        fresh.LastSeenAt = fixture.Now.AddDays(-3);
        var alreadyResolved = NewIssue(tenant.Id, "resolved");
        alreadyResolved.Status = IssueStatus.Resolved;
        alreadyResolved.LastSeenAt = fixture.Now.AddDays(-60);
        db.OperationalIssues.AddRange(stale, fresh, alreadyResolved);
        await db.SaveChangesAsync();

        var resolved = await new OperationalIssueRetentionService(db, fixture.TimeProvider).ResolveStaleAsync(TimeSpan.FromDays(30), CancellationToken.None);

        // The pass covers every tenant: other tests' open issues in the same database may be stale too (the nightly check's
        // runs leave theirs), so this tenant's stale one is counted among them and checked by itself below.
        Assert.True(resolved >= 1);
        db.ChangeTracker.Clear();
        Assert.Equal(IssueStatus.Resolved, (await db.OperationalIssues.SingleAsync(x => x.Id == stale.Id)).Status);
        Assert.Equal(IssueStatus.Open, (await db.OperationalIssues.SingleAsync(x => x.Id == fresh.Id)).Status);
        await transaction.RollbackAsync();
    }

    // Live 2 Nov 2026: refusals of Trendyol split parents kept recurring (4080000001, whose child 4080000002 was read) or
    // stayed open for a parent Trendyol removed (4040000001). Superseded or no longer listed, they are resolved.
    [PostgreSqlFact]
    public async Task OperationalIssueRetention_ResolvesQuantityRefusalsOfSupersededOrRemovedTrendyolPackages()
    {
        var tenant = NewTenant("issue-split-parent");
        var trendyol = NewQuestionConnection(tenant);
        var shopify = NewQuestionConnection(tenant);
        shopify.PlatformCode = "SHOPIFY";
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.AddRange(trendyol, shopify);
        var orderId = Guid.CreateVersion7();
        db.Orders.Add(NewInvoiceTestOrder(tenant.Id, trendyol.Id, orderId, "split-parent-order", isReturnClaim: false, fixture.Now));
        db.ShipmentPackages.Add(new ShipmentPackage { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = trendyol.Id, OrderId = orderId, ExternalPackageId = "child-1", OriginExternalPackageId = "parent-1", Status = ShipmentPackageStatus.Delivered, RawStatus = "Delivered", StatusOccurredAt = fixture.Now, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 });
        db.ShipmentPackages.Add(new ShipmentPackage { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = trendyol.Id, OrderId = orderId, ExternalPackageId = "stored-1", Status = ShipmentPackageStatus.Delivered, RawStatus = "Delivered", StatusOccurredAt = fixture.Now, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 });
        OperationalIssue Refusal(Guid connectionId, string packageId, double daysAgo)
        {
            var issue = NewIssue(tenant.Id, $"package-quantity:{connectionId}:{packageId}:1787028283965");
            issue.Code = OperationalIssueRetentionService.PackageQuantityRejectedCode;
            issue.FirstSeenAt = issue.LastSeenAt = fixture.Now.AddDays(-daysAgo);
            return issue;
        }
        var superseded = Refusal(trendyol.Id, "parent-1", 0.1);
        var removed = Refusal(trendyol.Id, "gone-1", 5);
        var recent = Refusal(trendyol.Id, "gone-2", 1);
        var stored = Refusal(trendyol.Id, "stored-1", 5);
        var otherPlatform = Refusal(shopify.Id, "gone-3", 5);
        db.OperationalIssues.AddRange(superseded, removed, recent, stored, otherPlatform);
        await db.SaveChangesAsync();

        var resolved = await new OperationalIssueRetentionService(db, fixture.TimeProvider).ResolveSupersededPackageQuantityIssuesAsync(TimeSpan.FromDays(3), CancellationToken.None);

        db.ChangeTracker.Clear();
        var statuses = await db.OperationalIssues.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToDictionaryAsync(x => x.Id, x => x.Status);
        Assert.Equal(IssueStatus.Resolved, statuses[superseded.Id]);
        Assert.Equal(IssueStatus.Resolved, statuses[removed.Id]);
        Assert.Equal(IssueStatus.Open, statuses[recent.Id]);
        Assert.Equal(IssueStatus.Open, statuses[stored.Id]);
        Assert.Equal(IssueStatus.Open, statuses[otherPlatform.Id]);
        Assert.True(resolved >= 2);
        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task SessionForDisabledTenant_DoesNotReceiveTenantClaims()
    {
        var tenant = NewTenant("disabled-tenant");
        tenant.Status = RecordStatus.Disabled;
        var user = NewUser();
        var membership = NewMembership(tenant.Id, user.Id, MembershipRole.Administrator);
        var rawToken = TokenHasher.NewToken();
        var session = NewSession(user.Id, tenant.Id, rawToken, fixture.Now);

        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        {
            db.Tenants.Add(tenant);
            db.Users.Add(user);
            db.TenantMemberships.Add(membership);
            db.UserSessions.Add(session);
            await db.SaveChangesAsync();

            var context = NewHttpContext(rawToken);
            var called = false;
            var middleware = new SessionAuthMiddleware(_ =>
            {
                called = true;
                return Task.CompletedTask;
            });

            await middleware.InvokeAsync(context, db, fixture.TokenHasher, fixture.TimeProvider);

            Assert.True(called);
            Assert.True(context.User.Identity?.IsAuthenticated);
            Assert.Null(context.User.FindFirstValue("tenant_id"));
            Assert.Null(context.User.FindFirstValue(ClaimTypes.Role));
        }
        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task SessionForActiveTenant_ReceivesTenantAndRoleClaims()
    {
        var tenant = NewTenant("active-tenant");
        var user = NewUser();
        var membership = NewMembership(tenant.Id, user.Id, MembershipRole.Operations);
        var rawToken = TokenHasher.NewToken();
        var session = NewSession(user.Id, tenant.Id, rawToken, fixture.Now);

        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        {
            db.Tenants.Add(tenant);
            db.Users.Add(user);
            db.TenantMemberships.Add(membership);
            db.UserSessions.Add(session);
            await db.SaveChangesAsync();

            var context = NewHttpContext(rawToken);
            var middleware = new SessionAuthMiddleware(_ => Task.CompletedTask);

            await middleware.InvokeAsync(context, db, fixture.TokenHasher, fixture.TimeProvider);

            Assert.Equal(tenant.Id.ToString(), context.User.FindFirstValue("tenant_id"));
            Assert.Equal("OPERATIONS", context.User.FindFirstValue(ClaimTypes.Role));
        }
        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task JobLease_IsExclusive_WhenTwoWorkersRace()
    {
        await ClearLeasableJobsLeftByOtherTestsAsync();
        var tenant = NewTenant("lease-tenant");
        var job = NewJob(tenant.Id);

        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.Add(tenant);
            setup.IntegrationJobs.Add(job);
            await setup.SaveChangesAsync();
        }

        try
        {
            LeasedJob?[] leases;
            await using (var firstDb = fixture.CreateContext())
            await using (var secondDb = fixture.CreateContext())
            {
                var firstWorker = JobLeases.For(firstDb, fixture.TokenHasher, fixture.TimeProvider);
                var secondWorker = JobLeases.For(secondDb, fixture.TokenHasher, fixture.TimeProvider);
                leases = await Task.WhenAll(
                    firstWorker.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None),
                    secondWorker.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None));
            }

            Assert.Single(leases, lease => lease is not null);
            Assert.Single(leases, lease => lease is null);

            await using var verification = fixture.CreateContext();
            var persisted = await verification.IntegrationJobs.SingleAsync(x => x.Id == job.Id);
            Assert.Equal(JobStatus.Leased, persisted.Status);
            Assert.Equal(1, persisted.AttemptCount);
            Assert.Equal(1, await verification.JobAttempts.CountAsync(x => x.JobId == job.Id));
        }
        finally
        {
            await DeleteJobAndTenantAsync(job.Id, tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task JobLease_AllPriorityLanes_HandleNullOptionalFilters()
    {
        await ClearLeasableJobsLeftByOtherTestsAsync();
        var tenant = NewTenant("lease-priority-lanes");
        var initialSyncJob = NewJob(tenant.Id);
        initialSyncJob.Priority = -1;
        var unboundedJob = NewJob(tenant.Id);
        unboundedJob.Priority = 0;
        var hotJob = NewJob(tenant.Id);
        hotJob.Priority = 1;
        var backgroundJob = NewJob(tenant.Id);
        backgroundJob.Priority = 3;
        var boundedJob = NewJob(tenant.Id);
        boundedJob.Priority = 5;

        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.Add(tenant);
            setup.IntegrationJobs.AddRange(initialSyncJob, unboundedJob, hotJob, backgroundJob, boundedJob);
            await setup.SaveChangesAsync();
        }

        try
        {
            await using var db = fixture.CreateContext();
            var leaseService = JobLeases.For(db, fixture.TokenHasher, fixture.TimeProvider);

            var initialSyncLease = await leaseService.TryLeaseAsync(TimeSpan.FromMinutes(2), -1, -1, CancellationToken.None);
            var unboundedLease = await leaseService.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None);
            var backgroundLease = await leaseService.TryLeaseAsync(TimeSpan.FromMinutes(2), null, 3, CancellationToken.None);
            var hotLease = await leaseService.TryLeaseAsync(TimeSpan.FromMinutes(2), 2, null, CancellationToken.None);
            var boundedLease = await leaseService.TryLeaseAsync(TimeSpan.FromMinutes(2), 6, 4, CancellationToken.None);

            Assert.Equal(initialSyncJob.Id, initialSyncLease?.Id);
            Assert.Equal(unboundedJob.Id, unboundedLease?.Id);
            Assert.Equal(backgroundJob.Id, backgroundLease?.Id);
            Assert.Equal(hotJob.Id, hotLease?.Id);
            Assert.Equal(boundedJob.Id, boundedLease?.Id);
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            var jobIds = new[] { initialSyncJob.Id, unboundedJob.Id, hotJob.Id, backgroundJob.Id, boundedJob.Id };
            await cleanup.IntegrationJobs.Where(x => jobIds.Contains(x.Id)).ExecuteDeleteAsync();
            await cleanup.IntegrationOutboxEvents.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.Tenants.Where(x => x.Id == tenant.Id).ExecuteDeleteAsync();
        }
    }

    [PostgreSqlFact]
    public async Task JobLease_HotLaneSelectsOldestSamePriorityHepsiburadaLifecycleBeforeTrendyolOrders()
    {
        await ClearLeasableJobsLeftByOtherTestsAsync();
        var tenant = NewTenant("lease-fifo-same-priority");
        var hepsiburadaLifecycle = NewJob(tenant.Id);
        hepsiburadaLifecycle.JobType = MarketplaceJobTypes.HepsiburadaOrderStatusSync; hepsiburadaLifecycle.Stamped();
        hepsiburadaLifecycle.Priority = 0;
        var trendyolOrders = NewJob(tenant.Id);
        trendyolOrders.JobType = MarketplaceJobTypes.OrderSync; trendyolOrders.Stamped();
        trendyolOrders.Priority = 0;
        trendyolOrders.CreatedAt = hepsiburadaLifecycle.CreatedAt.AddSeconds(1);
        trendyolOrders.AvailableAt = hepsiburadaLifecycle.AvailableAt.AddSeconds(1);

        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.Add(tenant);
            setup.IntegrationJobs.AddRange(hepsiburadaLifecycle, trendyolOrders);
            await setup.SaveChangesAsync();
        }

        try
        {
            await using var db = fixture.CreateContext();
            var leaseService = JobLeases.For(db, fixture.TokenHasher, fixture.TimeProvider);
            var lease = await leaseService.TryLeaseAsync(TimeSpan.FromMinutes(2), 2, null, CancellationToken.None);

            Assert.Equal(hepsiburadaLifecycle.Id, lease?.Id);
        }
        finally
        {
            var jobIds = new[] { hepsiburadaLifecycle.Id, trendyolOrders.Id };
            await using var cleanup = fixture.CreateContext();
            await cleanup.IntegrationJobs.Where(x => jobIds.Contains(x.Id)).ExecuteDeleteAsync();
            await cleanup.IntegrationOutboxEvents.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.Tenants.Where(x => x.Id == tenant.Id).ExecuteDeleteAsync();
        }
    }

    [PostgreSqlFact]
    public async Task JobLease_SkipsJobsWhoseConnectionLockGroupIsAlreadyRunning()
    {
        await ClearLeasableJobsLeftByOtherTestsAsync();
        var tenant = NewTenant("lease-lock-group");
        var busyConnectionId = Guid.CreateVersion7();
        var freeConnectionId = Guid.CreateVersion7();
        var running = NewJob(tenant.Id);
        running.JobType = MarketplaceJobTypes.OrderSync; running.Stamped();
        running.ConnectionId = busyConnectionId;
        running.Status = JobStatus.Leased;
        running.AttemptCount = 1;
        running.LeaseTokenHash = "running-lease";
        running.LeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2);
        // Same connection and the same "orders" lock group as the running job: must wait.
        var sameGroup = NewJob(tenant.Id);
        sameGroup.JobType = MarketplaceJobTypes.OrderStatusSync; sameGroup.Stamped();
        sameGroup.ConnectionId = busyConnectionId;
        sameGroup.Priority = 0;
        // Same connection, different lock group: may run next to it.
        var otherGroup = NewJob(tenant.Id);
        otherGroup.JobType = MarketplaceJobTypes.ReturnSync; otherGroup.Stamped();
        otherGroup.ConnectionId = busyConnectionId;
        otherGroup.Priority = 1;
        // Same lock group on another connection: may run.
        var otherConnection = NewJob(tenant.Id);
        otherConnection.JobType = MarketplaceJobTypes.OrderStatusSync; otherConnection.Stamped();
        otherConnection.ConnectionId = freeConnectionId;
        otherConnection.Priority = 2;

        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.Add(tenant);
            setup.IntegrationJobs.AddRange(running, sameGroup, otherGroup, otherConnection);
            await setup.SaveChangesAsync();
        }

        var jobIds = new[] { running.Id, sameGroup.Id, otherGroup.Id, otherConnection.Id };
        try
        {
            await using var db = fixture.CreateContext();
            var leaseService = JobLeases.For(db, fixture.TokenHasher, fixture.TimeProvider);

            var first = await leaseService.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None);
            var second = await leaseService.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None);
            var third = await leaseService.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None);

            Assert.Equal(otherGroup.Id, first?.Id);
            Assert.Equal(otherConnection.Id, second?.Id);
            Assert.Null(third);

            // Once the running job's lease has expired it no longer holds the group back.
            await db.IntegrationJobs.Where(x => x.Id == running.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LeaseExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
            var afterExpiry = await leaseService.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None);
            Assert.Equal(sameGroup.Id, afterExpiry?.Id);
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.JobAttempts.Where(x => jobIds.Contains(x.JobId)).ExecuteDeleteAsync();
            await cleanup.IntegrationJobs.Where(x => jobIds.Contains(x.Id)).ExecuteDeleteAsync();
            await cleanup.IntegrationOutboxEvents.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.Tenants.Where(x => x.Id == tenant.Id).ExecuteDeleteAsync();
        }
    }

    [PostgreSqlFact]
    public async Task JobMetrics_ReportWaitDurationFailuresAndQueueDepthPerJobType()
    {
        var tenant = NewTenant("job-metrics");
        var now = DateTimeOffset.UtcNow;
        var done = NewJob(tenant.Id);
        done.JobType = MarketplaceJobTypes.OrderSync; done.Stamped();
        done.Status = JobStatus.Succeeded;
        done.AttemptCount = 1;
        done.AvailableAt = now.AddMinutes(-10);
        var failed = NewJob(tenant.Id);
        failed.JobType = MarketplaceJobTypes.OrderSync; failed.Stamped();
        failed.Status = JobStatus.RetryScheduled;
        failed.AttemptCount = 1;
        failed.AvailableAt = now.AddHours(1);
        var queued = NewJob(tenant.Id);
        queued.JobType = MarketplaceJobTypes.OrderSync; queued.Stamped();
        queued.AvailableAt = now.AddMinutes(-1);

        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.Add(tenant);
            setup.IntegrationJobs.AddRange(done, failed, queued);
            setup.JobAttempts.AddRange(
                // Started 4 s after it became runnable and ran for 20 s.
                new JobAttempt { Id = Guid.NewGuid(), TenantId = tenant.Id, JobId = done.Id, AttemptNumber = 1, StartedAt = done.AvailableAt.AddSeconds(4), CompletedAt = done.AvailableAt.AddSeconds(24), Succeeded = true },
                new JobAttempt { Id = Guid.NewGuid(), TenantId = tenant.Id, JobId = failed.Id, AttemptNumber = 1, StartedAt = now.AddMinutes(-5), CompletedAt = now.AddMinutes(-4), Succeeded = false, ErrorCode = "REMOTE_TIMEOUT" });
            await setup.SaveChangesAsync();
        }

        try
        {
            await using var db = fixture.CreateContext();
            var metrics = await new JobOperationsService(db, fixture.TimeProvider).MetricsAsync(tenant.Id, TimeSpan.FromHours(24), null, CancellationToken.None);
            // These jobs have no connection, so a platform choice leaves them out of every card.
            Assert.DoesNotContain(await new JobOperationsService(db, fixture.TimeProvider).MetricsAsync(tenant.Id, TimeSpan.FromHours(24), ["TRENDYOL"], CancellationToken.None), row => row.JobType == MarketplaceJobTypes.OrderSync);

            var orderSync = Assert.Single(metrics, row => row.JobType == MarketplaceJobTypes.OrderSync);
            Assert.Equal(2, orderSync.Attempts);
            Assert.Equal(1, orderSync.Failed);
            Assert.Equal(1, orderSync.Queued);
            Assert.Equal(0, orderSync.Running);
            Assert.NotNull(orderSync.AverageDurationSeconds);
            Assert.InRange(orderSync.AverageWaitSeconds!.Value, 3.9, 4.1);
        }
        finally
        {
            var ids = new[] { done.Id, failed.Id, queued.Id };
            await using var cleanup = fixture.CreateContext();
            await cleanup.IntegrationJobs.Where(job => ids.Contains(job.Id)).ExecuteDeleteAsync();
            await cleanup.Tenants.Where(x => x.Id == tenant.Id).ExecuteDeleteAsync();
        }
    }

    [PostgreSqlFact]
    public async Task QueueHealth_ReportsTheTrendyolOrderQuotaOfTheLastHour()
    {
        var tenant = NewTenant("quota-usage");
        var connection = NewQuestionConnection(tenant);
        connection.ExternalStoreId = $"seller-{Guid.NewGuid():N}";
        var foregroundKey = $"trendyol:orders:apigw.trendyol.com:{connection.ExternalStoreId}:fg";
        var backgroundKey = $"trendyol:orders:apigw.trendyol.com:{connection.ExternalStoreId}:bg";
        var now = fixture.Now;
        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            await seedDb.SaveChangesAsync();
            await seedDb.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO integration.rate_limit_usage ("Key", "Minute", "Requests") VALUES
                ({foregroundKey}, {now.AddMinutes(-5)}, 4), ({foregroundKey}, {now.AddMinutes(-2)}, 8),
                ({backgroundKey}, {now.AddMinutes(-3)}, 12), ({backgroundKey}, {now.AddHours(-2)}, 18)
                """);
            // Queue phase 0: the card reads the buckets the worker saw the connection use (QuotaBucketOwners).
            await seedDb.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO integration.rate_limit_bucket_connections ("Key", "ConnectionId", "LastSeenAt") VALUES ({foregroundKey}, {connection.Id}, {now}), ({backgroundKey}, {connection.Id}, {now})
                """);
        }

        try
        {
            await using var db = fixture.CreateContext();
            var service = new QueueHealthService(db, Options.Create(new MarketplaceHub.Infrastructure.Adapters.Trendyol.TrendyolOptions()), fixture.TimeProvider);
            var quota = await service.QuotaAsync(tenant.Id, CancellationToken.None);

            var foreground = Assert.Single(quota, row => row.Bucket == "TRENDYOL:ORDERS_FG");
            Assert.Equal(12d, foreground.LimitPerMinute);
            Assert.Equal(12, foreground.LastHourRequests);
            Assert.Equal(8, foreground.PeakMinuteRequests);
            var background = Assert.Single(quota, row => row.Bucket == "TRENDYOL:ORDERS_BG");
            Assert.Equal(18d, background.LimitPerMinute);
            Assert.Equal(12, background.LastHourRequests);
            // One row per worker lane (Q21), not per priority band.
            Assert.Equal(MarketplaceHub.Infrastructure.Jobs.WorkerLanes.All().Count, (await service.LanesAsync(tenant.Id, TimeSpan.FromHours(1), CancellationToken.None)).Count);
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.rate_limit_usage WHERE \"Key\" IN ({foregroundKey}, {backgroundKey})");
            await cleanup.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.rate_limit_bucket_connections WHERE \"ConnectionId\" = {connection.Id}");
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    // The usage table has no tenant column: a seller id with LIKE wildcards must not add up other sellers' requests.
    [PostgreSqlFact]
    public async Task QueueHealth_QuotaOfASellerIdWithWildcardsCountsOnlyThatSeller()
    {
        var tenant = NewTenant("quota-wildcard");
        var connection = NewQuestionConnection(tenant);
        connection.ExternalStoreId = "%";
        var otherKey = $"trendyol:orders:apigw.trendyol.com:other-{Guid.NewGuid():N}:fg";
        var now = fixture.Now;
        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            await seedDb.SaveChangesAsync();
            await seedDb.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO integration.rate_limit_usage ("Key", "Minute", "Requests") VALUES ({otherKey}, {now.AddMinutes(-4)}, 9)
                """);
        }

        try
        {
            await using var db = fixture.CreateContext();
            var service = new QueueHealthService(db, Options.Create(new MarketplaceHub.Infrastructure.Adapters.Trendyol.TrendyolOptions()), fixture.TimeProvider);
            var quota = await service.QuotaAsync(tenant.Id, CancellationToken.None);

            Assert.All(quota, row => Assert.Equal(0, row.LastHourRequests));
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.rate_limit_usage WHERE \"Key\" = {otherKey}");
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task QueueHealth_OldestRunnableJobIgnoresJobsWaitingForTheirLockGroupOrAQuotaBackoff()
    {
        var tenant = NewTenant("queue-oldest-runnable");
        var busyConnection = Guid.CreateVersion7();
        var backoffConnection = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;
        // Whole seconds (PostgreSQL keeps microseconds) and far older than any job another test queues: the runnable job is the
        // global minimum, and either blocked job (older still) would be it if it counted.
        var ancient = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds()).AddYears(-20);
        var running = NewJob(tenant.Id);
        running.JobType = MarketplaceJobTypes.OrderSync; running.Stamped();
        running.ConnectionId = busyConnection;
        running.Status = JobStatus.Leased;
        running.AttemptCount = 1;
        running.LeaseExpiresAt = now.AddMinutes(10);
        var behindRunning = NewJob(tenant.Id);
        behindRunning.JobType = MarketplaceJobTypes.OrderSync; behindRunning.Stamped();
        behindRunning.ConnectionId = busyConnection;
        behindRunning.AvailableAt = ancient;
        var behindBackoff = NewJob(tenant.Id);
        behindBackoff.JobType = MarketplaceJobTypes.OrderSync; behindBackoff.Stamped();
        behindBackoff.ConnectionId = backoffConnection;
        behindBackoff.AvailableAt = ancient.AddSeconds(1);
        // Nothing holds this one back: another connection, no running job, no backoff.
        var runnable = NewJob(tenant.Id);
        runnable.JobType = MarketplaceJobTypes.OrderSync; runnable.Stamped();
        runnable.ConnectionId = Guid.CreateVersion7();
        runnable.AvailableAt = ancient.AddSeconds(2);
        var lockGroup = MarketplaceSyncExecutionLock.GroupFor(MarketplaceJobTypes.OrderSync);
        var until = now.AddHours(1);

        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.Add(tenant);
            setup.IntegrationJobs.AddRange(running, behindRunning, behindBackoff, runnable);
            await setup.SaveChangesAsync();
            await setup.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO integration.connection_backoffs ("ConnectionId", "LockGroup", "Until", "Reason")
                VALUES ({backoffConnection}, {lockGroup}, {until}, 'TEST')
                """);
        }

        var jobIds = new[] { running.Id, behindRunning.Id, behindBackoff.Id, runnable.Id };
        try
        {
            await using var db = fixture.CreateContext();
            var oldest = await QueueHealthService.OldestRunnableAvailableAtAsync(db, DateTimeOffset.UtcNow, CancellationToken.None);

            Assert.Equal(runnable.AvailableAt, oldest);
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.connection_backoffs WHERE \"ConnectionId\" = {backoffConnection}");
            await cleanup.IntegrationJobs.Where(x => jobIds.Contains(x.Id)).ExecuteDeleteAsync();
            await cleanup.Tenants.Where(x => x.Id == tenant.Id).ExecuteDeleteAsync();
        }
    }

    [PostgreSqlFact]
    public async Task Orders_SortByWhenTheyWereHandedToTheCarrier()
    {
        var tenant = NewTenant("ship-sort");
        var connection = NewQuestionConnection(tenant);
        var now = DateTimeOffset.FromUnixTimeSeconds(fixture.Now.ToUnixTimeSeconds());
        var early = NewInvoiceTestOrder(tenant.Id, connection.Id, Guid.CreateVersion7(), "ship-early", isReturnClaim: false, now);
        var late = NewInvoiceTestOrder(tenant.Id, connection.Id, Guid.CreateVersion7(), "ship-late", isReturnClaim: false, now);
        var never = NewInvoiceTestOrder(tenant.Id, connection.Id, Guid.CreateVersion7(), "ship-never", isReturnClaim: false, now);
        never.DerivedStatus = "NEW";
        OrderStatusHistory Shipped(Order order, DateTimeOffset at, string eventId) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            OrderId = order.Id,
            CanonicalStatus = "SHIPPED",
            RawStatus = "Shipped",
            SourceEventId = eventId,
            OccurredAt = at,
            RecordedAt = at
        };
        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.Orders.AddRange(early, late, never);
            // The first shipped status counts: a later repeat must not move the order.
            seedDb.OrderStatusHistory.AddRange(Shipped(early, now.AddDays(-3), "early-1"), Shipped(early, now.AddHours(-1), "early-2"), Shipped(late, now.AddDays(-1), "late-1"));
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using var db = fixture.CreateContext();
            var sales = new MarketplaceSalesService(db,
                new CursorCodec(new EphemeralDataProtectionProvider(), fixture.TimeProvider),
                new ConfigurationBuilder().Build(), null!, null!, null!, null!, fixture.TimeProvider);

            var newest = await sales.OrdersAsync(tenant.Id, 20, 1, null, new OrderListQuery(Sort: "SHIP_DESC"), CancellationToken.None);
            Assert.Equal(["ship-late", "ship-early", "ship-never"], newest.Items.Select(order => order.OrderNumber));
            Assert.Equal(now.AddDays(-3), newest.Items.Single(order => order.OrderNumber == "ship-early").ShippedAt);
            Assert.Null(newest.Items.Single(order => order.OrderNumber == "ship-never").ShippedAt);

            var oldest = await sales.OrdersAsync(tenant.Id, 20, 1, null, new OrderListQuery(Sort: "SHIP_ASC"), CancellationToken.None);
            Assert.Equal(["ship-early", "ship-late", "ship-never"], oldest.Items.Select(order => order.OrderNumber));

            var first = await sales.OrdersAsync(tenant.Id, 1, 1, null, new OrderListQuery(Sort: "SHIP_DESC"), CancellationToken.None);
            var second = await sales.OrdersAsync(tenant.Id, 1, 1, first.NextCursor, new OrderListQuery(Sort: "SHIP_DESC"), CancellationToken.None);
            var third = await sales.OrdersAsync(tenant.Id, 1, 1, second.NextCursor, new OrderListQuery(Sort: "SHIP_DESC"), CancellationToken.None);
            Assert.Equal(["ship-late", "ship-early", "ship-never"], new[] { first, second, third }.Select(page => Assert.Single(page.Items).OrderNumber));
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task Orders_KeepTheFirstLabelPrintAndFilterByIt()
    {
        var tenant = NewTenant("label-printed");
        var connection = NewQuestionConnection(tenant);
        var now = DateTimeOffset.FromUnixTimeSeconds(fixture.Now.ToUnixTimeSeconds());
        var printed = NewInvoiceTestOrder(tenant.Id, connection.Id, Guid.CreateVersion7(), "label-printed", isReturnClaim: false, now);
        var waiting = NewInvoiceTestOrder(tenant.Id, connection.Id, Guid.CreateVersion7(), "label-waiting", isReturnClaim: false, now);
        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.Orders.AddRange(printed, waiting);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using var db = fixture.CreateContext();
            var sales = new MarketplaceSalesService(db,
                new CursorCodec(new EphemeralDataProtectionProvider(), fixture.TimeProvider),
                new ConfigurationBuilder().Build(), null!, null!, null!, null!, fixture.TimeProvider);

            Assert.True((await sales.MarkLabelPrintedAsync(tenant.Id, printed.Id, CancellationToken.None)).Value);
            var firstPrint = (await db.Orders.AsNoTracking().SingleAsync(x => x.Id == printed.Id)).LabelPrintedAt;
            Assert.NotNull(firstPrint);
            // Printing again keeps the first time; an unknown order is reported as missing.
            Assert.True((await sales.MarkLabelPrintedAsync(tenant.Id, printed.Id, CancellationToken.None)).Value);
            Assert.Equal(firstPrint, (await db.Orders.AsNoTracking().SingleAsync(x => x.Id == printed.Id)).LabelPrintedAt);
            Assert.False((await sales.MarkLabelPrintedAsync(tenant.Id, Guid.CreateVersion7(), CancellationToken.None)).Value);
            // The first print is announced once to the other screens (an "orders" outbox event); printing again is not.
            var announced = await db.IntegrationOutboxEvents.AsNoTracking()
                .Where(x => x.TenantId == tenant.Id && x.ResourceType == "orders" && x.AggregateId == printed.Id)
                .ToListAsync();
            // PayloadJson is jsonb: the text match runs here, not in SQL (jsonb has no LIKE).
            announced = announced.Where(x => x.PayloadJson.Contains("labelPrinted")).ToList();
            var announcement = Assert.Single(announced);
            Assert.Equal("updated", announcement.OperationType);
            Assert.Null(announcement.PublishedAt);

            var onlyPrinted = await sales.OrdersAsync(tenant.Id, 20, 1, null, new OrderListQuery(LabelPrinted: true), CancellationToken.None);
            Assert.Equal(["label-printed"], onlyPrinted.Items.Select(order => order.OrderNumber));
            Assert.NotNull(onlyPrinted.Items[0].LabelPrintedAt);
            Assert.Contains("labelPrinted", onlyPrinted.SupportedFilters!);
            var notPrinted = await sales.OrdersAsync(tenant.Id, 20, 1, null, new OrderListQuery(LabelPrinted: false), CancellationToken.None);
            Assert.Equal(["label-waiting"], notPrinted.Items.Select(order => order.OrderNumber));
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task EffectSweep_ReachesANewRecordBehindAHundredAlreadyQueued()
    {
        var tenant = NewTenant("effect-sweep");
        var connection = NewQuestionConnection(tenant);
        var now = fixture.TimeProvider.GetUtcNow();
        ExternalEffectRecord Effect(int minutesAgo, string key) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, EffectType = "TRENDYOL_INSTANT_PICKING", IdempotencyKey = key, CreatedAt = now.AddMinutes(-minutesAgo), ConnectionId = connection.Id, TargetId = Guid.NewGuid(), Action = "PICKING" };
        var queued = Enumerable.Range(0, 105).Select(index => Effect(60 + index, $"sweep-queued-{index}")).ToArray();
        var fresh = Effect(5, "sweep-fresh");
        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.ExternalEffectRecords.AddRange(queued);
            seedDb.ExternalEffectRecords.Add(fresh);
            seedDb.IntegrationJobs.AddRange(queued.Select(effect => ExternalEffectReconcilePolicy.NewJob(effect, now, now)));
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using (var db = fixture.CreateContext())
                await new ExternalEffectSweep(db, fixture.TimeProvider).SweepAsync(CancellationToken.None);

            await using var check = fixture.CreateContext();
            var freshKey = ExternalEffectReconcilePolicy.JobDedupKey(fresh.Id);
            Assert.True(await check.IntegrationJobs.AnyAsync(x => x.TenantId == tenant.Id && x.JobDedupKey == freshKey));
            Assert.Equal(106, await check.IntegrationJobs.CountAsync(x => x.TenantId == tenant.Id));
        }
        finally
        {
            await using var cleanupDb = fixture.CreateContext();
            await cleanupDb.IntegrationJobs.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.ExternalEffectRecords.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task RunNow_StartsAFlowOnceAndRefusesStockWithoutWrites()
    {
        var tenant = NewTenant("run-now");
        var connection = NewQuestionConnection(tenant);
        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using var db = fixture.CreateContext();
            var producer = new ScheduledJobProducer(db, fixture.TimeProvider, new ConfigurationBuilder().Build());

            var first = await producer.RunNowAsync(tenant.Id, connection.Id, "orders", "run-now-test", CancellationToken.None);
            var second = await producer.RunNowAsync(tenant.Id, connection.Id, "ORDERS", "run-now-test", CancellationToken.None);
            Assert.Null(first.Error);
            Assert.Equal(first.Value, second.Value);
            var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == first.Value);
            Assert.Equal("user", job.TriggerType);
            Assert.Equal(MarketplaceJobTypes.OrderSync, job.JobType);

            Assert.Equal("EXTERNAL_WRITES_DISABLED", (await producer.RunNowAsync(tenant.Id, connection.Id, "STOCK_RECONCILE_SHORT", "run-now-test", CancellationToken.None)).Error!.Code);
            Assert.Equal("SYNC_FLOW_NOT_RUNNABLE", (await producer.RunNowAsync(tenant.Id, connection.Id, "UNKNOWN_FLOW", "run-now-test", CancellationToken.None)).Error!.Code);
        }
        finally
        {
            await using var cleanupDb = fixture.CreateContext();
            await cleanupDb.IntegrationJobs.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task SharedRateLimiter_TakesTokensUntilTheBucketIsEmptyThenReportsTheWait()
    {
        var key = $"test:rate:{Guid.NewGuid():N}";
        await using var connectionSource = fixture.CreateContext();
        await using var dataSource = Npgsql.NpgsqlDataSource.Create(connectionSource.Database.GetConnectionString()!);
        var limiter = new MarketplaceHub.Infrastructure.Adapters.PostgresSharedRateLimiter(dataSource);
        try
        {
            // Capacity 2 and a slow refill: two immediate tokens, then a wait of about 10 s.
            Assert.Equal(TimeSpan.Zero, await limiter.TryTakeAsync(key, 2, 0.1, CancellationToken.None));
            Assert.Equal(TimeSpan.Zero, await limiter.TryTakeAsync(key, 2, 0.1, CancellationToken.None));
            var wait = await limiter.TryTakeAsync(key, 2, 0.1, CancellationToken.None);
            Assert.InRange(wait.TotalSeconds, 8, 10.5);
            // Only taken tokens are counted, per minute.
            var counted = await connectionSource.Database.SqlQuery<int>($"SELECT coalesce(sum(\"Requests\"), 0)::int AS \"Value\" FROM integration.rate_limit_usage WHERE \"Key\" = {key}").SingleAsync();
            Assert.Equal(2, counted);
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.rate_limit_buckets WHERE \"Key\" = {key}");
            await cleanup.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.rate_limit_usage WHERE \"Key\" = {key}");
        }
    }

    [PostgreSqlFact]
    public async Task JobRetention_RemovesOnlyOldFinishedScheduledJobs()
    {
        var tenant = NewTenant("job-retention");
        var now = DateTimeOffset.UtcNow;
        IntegrationJob Finished(string dedupPrefix, JobStatus status, int ageDays, string jobType = MarketplaceJobTypes.OrderSync)
        {
            var job = NewJob(tenant.Id);
            job.JobType = jobType; job.Stamped();
            job.JobDedupKey = $"{dedupPrefix}:{Guid.NewGuid():N}";
            job.Status = status;
            job.CreatedAt = now.AddDays(-ageDays);
            job.CompletedAt = now.AddDays(-ageDays);
            return job;
        }
        var oldScheduledSuccess = Finished("scheduled", JobStatus.Succeeded, 20);
        var recentScheduledSuccess = Finished("scheduled", JobStatus.Succeeded, 3);
        var oldScheduledDead = Finished("scheduled", JobStatus.Dead, 40);
        var youngerScheduledDead = Finished("scheduled", JobStatus.Dead, 20);
        // Effect-guarding dedup keys and product syncs are never purged.
        var oldEffectJob = Finished("product-create", JobStatus.Succeeded, 400, MarketplaceJobTypes.ProductCreate);
        var oldProductSync = Finished("scheduled", JobStatus.Succeeded, 400, MarketplaceJobTypes.ProductSync);
        var oldPending = Finished("scheduled", JobStatus.Pending, 400);
        oldPending.CompletedAt = null;
        // Scan 25 Nov 2026 (E-5): a webhook ingest job lives as long as its inbox row (30 days): a delivery repeated after the
        // job went but while the inbox row stays would otherwise queue the processed order again.
        var webhookAfterTwoWeeks = Finished("webhook", JobStatus.Succeeded, 20, MarketplaceJobTypes.WebhookIngest);
        var webhookAfterAMonth = Finished("webhook", JobStatus.Succeeded, 40, MarketplaceJobTypes.WebhookIngest);
        var all = new[] { oldScheduledSuccess, recentScheduledSuccess, oldScheduledDead, youngerScheduledDead, oldEffectJob, oldProductSync, oldPending, webhookAfterTwoWeeks, webhookAfterAMonth };

        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.Add(tenant);
            setup.IntegrationJobs.AddRange(all);
            setup.JobAttempts.Add(new JobAttempt { Id = Guid.NewGuid(), TenantId = tenant.Id, JobId = oldScheduledSuccess.Id, AttemptNumber = 1, StartedAt = now.AddDays(-20) });
            await setup.SaveChangesAsync();
        }

        try
        {
            await using var db = fixture.CreateContext();
            var service = new JobRetentionService(db, fixture.TimeProvider);
            await service.PurgeAsync(TimeSpan.FromDays(14), TimeSpan.FromDays(30), maximumBatches: 5, CancellationToken.None);

            var ids = all.Select(job => job.Id).ToArray();
            var remaining = await db.IntegrationJobs.AsNoTracking().Where(job => ids.Contains(job.Id)).Select(job => job.Id).ToListAsync();
            Assert.DoesNotContain(oldScheduledSuccess.Id, remaining);
            Assert.DoesNotContain(oldScheduledDead.Id, remaining);
            Assert.Contains(recentScheduledSuccess.Id, remaining);
            Assert.Contains(youngerScheduledDead.Id, remaining);
            Assert.Contains(oldEffectJob.Id, remaining);
            Assert.Contains(oldProductSync.Id, remaining);
            Assert.Contains(oldPending.Id, remaining);
            Assert.Contains(webhookAfterTwoWeeks.Id, remaining);
            Assert.DoesNotContain(webhookAfterAMonth.Id, remaining);
            Assert.False(await db.JobAttempts.AsNoTracking().AnyAsync(attempt => attempt.JobId == oldScheduledSuccess.Id));
        }
        finally
        {
            var ids = all.Select(job => job.Id).ToArray();
            await using var cleanup = fixture.CreateContext();
            await cleanup.IntegrationJobs.Where(job => ids.Contains(job.Id)).ExecuteDeleteAsync();
            await cleanup.Tenants.Where(x => x.Id == tenant.Id).ExecuteDeleteAsync();
        }
    }

    [PostgreSqlFact]
    public async Task JobRetention_RemovesFinishedReadsAndProcessedInboxRowsButKeepsEffectGuards()
    {
        var tenant = NewTenant("job-retention-reads");
        var now = DateTimeOffset.UtcNow;
        IntegrationJob Finished(string dedupPrefix, JobStatus status, int ageDays, string jobType)
        {
            var job = NewJob(tenant.Id);
            job.JobType = jobType; job.Stamped();
            job.JobDedupKey = $"{dedupPrefix}:{Guid.NewGuid():N}";
            job.Status = status;
            job.CreatedAt = now.AddDays(-ageDays);
            job.CompletedAt = now.AddDays(-ageDays);
            return job;
        }
        var oldWebhook = Finished("webhook", JobStatus.Succeeded, 40, MarketplaceJobTypes.WebhookIngest); // past the inbox row's 30 days (E-5)
        var recentWebhook = Finished("webhook", JobStatus.Succeeded, 3, MarketplaceJobTypes.WebhookIngest);
        var oldVerification = Finished("effect-reconcile", JobStatus.Succeeded, 20, MarketplaceJobTypes.ExternalEffectReconcile);
        var deadManual = Finished("manual:scheduled:orders", JobStatus.Dead, 20, MarketplaceJobTypes.OrderSync);
        var olderDeadManual = Finished("manual:scheduled:orders", JobStatus.Dead, 40, MarketplaceJobTypes.OrderSync);
        var oldTargetedRead = Finished("targeted-order", JobStatus.Succeeded, 40, MarketplaceJobTypes.OrderSync);
        var youngerTargetedRead = Finished("targeted-order", JobStatus.Succeeded, 20, MarketplaceJobTypes.OrderSync);
        // Effect guards and activation bootstraps stay whatever their age or dedup key.
        var oldManualWrite = Finished("manual", JobStatus.Succeeded, 400, MarketplaceJobTypes.ShipmentAction);
        var oldInvoiceSubmit = Finished("invoice-submit", JobStatus.Succeeded, 400, InvoicingJobTypes.InvoiceSubmit);
        var oldBootstrap = Finished("activation-bootstrap:connection", JobStatus.Succeeded, 400, MarketplaceJobTypes.OrderRecoverySync);
        var all = new[] { oldWebhook, recentWebhook, oldVerification, deadManual, olderDeadManual, oldTargetedRead, youngerTargetedRead, oldManualWrite, oldInvoiceSubmit, oldBootstrap };
        InboxMessage Inbox(int? processedDaysAgo) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            Source = "TRENDYOL_WEBHOOK",
            ExternalMessageId = Guid.NewGuid().ToString("N"),
            PayloadHash = "hash",
            ReceivedAt = now.AddDays(-(processedDaysAgo ?? 60)),
            ProcessedAt = processedDaysAgo is { } days ? now.AddDays(-days) : null
        };
        var oldProcessed = Inbox(40);
        var recentProcessed = Inbox(10);
        var neverProcessed = Inbox(null);

        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.Add(tenant);
            setup.IntegrationJobs.AddRange(all);
            setup.InboxMessages.AddRange(oldProcessed, recentProcessed, neverProcessed);
            await setup.SaveChangesAsync();
        }

        try
        {
            await using var db = fixture.CreateContext();
            var service = new JobRetentionService(db, fixture.TimeProvider);
            await service.PurgeAsync(TimeSpan.FromDays(14), TimeSpan.FromDays(30), maximumBatches: 5, CancellationToken.None);
            await service.PurgeInboxAsync(TimeSpan.FromDays(30), TimeSpan.FromDays(90), maximumBatches: 5, CancellationToken.None);

            var ids = all.Select(job => job.Id).ToArray();
            var remaining = await db.IntegrationJobs.AsNoTracking().Where(job => ids.Contains(job.Id)).Select(job => job.Id).ToListAsync();
            Assert.DoesNotContain(oldWebhook.Id, remaining);
            Assert.DoesNotContain(oldVerification.Id, remaining);
            Assert.DoesNotContain(olderDeadManual.Id, remaining);
            Assert.DoesNotContain(oldTargetedRead.Id, remaining);
            Assert.Contains(recentWebhook.Id, remaining);
            Assert.Contains(deadManual.Id, remaining);
            Assert.Contains(youngerTargetedRead.Id, remaining);
            Assert.Contains(oldManualWrite.Id, remaining);
            Assert.Contains(oldInvoiceSubmit.Id, remaining);
            Assert.Contains(oldBootstrap.Id, remaining);
            var inbox = await db.InboxMessages.AsNoTracking().Where(row => row.TenantId == tenant.Id).Select(row => row.Id).ToListAsync();
            Assert.DoesNotContain(oldProcessed.Id, inbox);
            Assert.Contains(recentProcessed.Id, inbox);
            Assert.Contains(neverProcessed.Id, inbox);
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.IntegrationJobs.Where(job => job.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.InboxMessages.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.Tenants.Where(x => x.Id == tenant.Id).ExecuteDeleteAsync();
        }
    }

    [PostgreSqlFact]
    public async Task OperationalIssueRetention_DeletesResolvedIssuesNotSeenForAMonth()
    {
        var tenant = NewTenant("issue-retention-delete");
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        // Every tenant's old resolved issues go: what other classes left under a past clock is taken out of the count first (rolled back below).
        await new OperationalIssueRetentionService(db, fixture.TimeProvider).DeleteResolvedAsync(TimeSpan.FromDays(30), CancellationToken.None);
        db.Tenants.Add(tenant);
        var oldResolved = NewIssue(tenant.Id, "old-resolved");
        oldResolved.Status = IssueStatus.Resolved;
        oldResolved.FirstSeenAt = oldResolved.LastSeenAt = fixture.Now.AddDays(-45);
        var recentResolved = NewIssue(tenant.Id, "recent-resolved");
        recentResolved.Status = IssueStatus.Resolved;
        recentResolved.LastSeenAt = fixture.Now.AddDays(-5);
        var oldOpen = NewIssue(tenant.Id, "old-open");
        oldOpen.FirstSeenAt = oldOpen.LastSeenAt = fixture.Now.AddDays(-45);
        db.OperationalIssues.AddRange(oldResolved, recentResolved, oldOpen);
        await db.SaveChangesAsync();

        var deleted = await new OperationalIssueRetentionService(db, fixture.TimeProvider).DeleteResolvedAsync(TimeSpan.FromDays(30), CancellationToken.None);

        Assert.Equal(1, deleted);
        db.ChangeTracker.Clear();
        var remaining = await db.OperationalIssues.AsNoTracking().Where(x => x.TenantId == tenant.Id).Select(x => x.Id).ToListAsync();
        Assert.DoesNotContain(oldResolved.Id, remaining);
        Assert.Contains(recentResolved.Id, remaining);
        Assert.Contains(oldOpen.Id, remaining);
        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task EffectSweep_RequeuesAVerificationWhoseJobEndedAndClosesTheRecordAfterTheCap()
    {
        var tenant = NewTenant("effect-sweep-requeue");
        var connection = NewQuestionConnection(tenant);
        var now = fixture.TimeProvider.GetUtcNow();
        ExternalEffectRecord Effect(string key) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, EffectType = "TRENDYOL_INSTANT_PICKING", IdempotencyKey = key, CreatedAt = now.AddMinutes(-40), ConnectionId = connection.Id, TargetId = Guid.NewGuid(), Action = "PICKING" };
        IntegrationJob Ended(ExternalEffectRecord effect, string key, JobStatus status)
        {
            var job = ExternalEffectReconcilePolicy.NewJob(effect, now.AddMinutes(-30), now.AddMinutes(-30));
            job.JobDedupKey = key;
            job.EffectIdempotencyKey = key;
            job.Status = status;
            job.CompletedAt = now.AddMinutes(-20);
            return job;
        }
        var deadOnce = Effect("sweep-dead-once");
        var exhausted = Effect("sweep-exhausted");
        var exhaustedKeys = ExternalEffectSweep.VerificationKeys(exhausted.Id);
        // The sweep looks at every tenant's open records; the transaction keeps the jobs it would queue for
        // records other tests left behind from ever being committed (and leased by the lease tests).
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.ExternalEffectRecords.AddRange(deadOnce, exhausted);
        db.IntegrationJobs.Add(Ended(deadOnce, ExternalEffectReconcilePolicy.JobDedupKey(deadOnce.Id), JobStatus.Dead));
        db.IntegrationJobs.AddRange(exhaustedKeys.Select(key => Ended(exhausted, key, JobStatus.Blocked)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        Assert.True(await new ExternalEffectSweep(db, fixture.TimeProvider).SweepAsync(CancellationToken.None) >= 2);

        db.ChangeTracker.Clear();
        var retry = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.JobDedupKey == $"{ExternalEffectReconcilePolicy.JobDedupKey(deadOnce.Id)}:2");
        Assert.Equal(JobStatus.Pending, retry.Status);
        Assert.Null((await db.ExternalEffectRecords.AsNoTracking().SingleAsync(x => x.Id == deadOnce.Id)).CompletedAt);
        var closed = await db.ExternalEffectRecords.AsNoTracking().SingleAsync(x => x.Id == exhausted.Id);
        Assert.Equal("UNRESOLVED", closed.Outcome);
        Assert.NotNull(closed.CompletedAt);
        Assert.True(await db.OperationalIssues.AnyAsync(x => x.TenantId == tenant.Id && x.DedupeKey == $"external-effect:{exhausted.Id}" && x.Status == IssueStatus.Open));
        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task JobLease_BumpsTheVersionAndTellsThePanelTheJobStarted()
    {
        var tenant = NewTenant("lease-outbox");
        var job = NewJob(tenant.Id);
        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.Add(tenant);
            setup.IntegrationJobs.Add(job);
            await setup.SaveChangesAsync();
        }

        try
        {
            await using var db = fixture.CreateContext();
            var lease = await JobLeases.For(db, fixture.TokenHasher, fixture.TimeProvider)
                .TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None, onlyJobId: job.Id);
            Assert.Equal(job.Id, lease?.Id);

            await using var verification = fixture.CreateContext();
            var leased = await verification.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == job.Id);
            Assert.Equal(JobStatus.Leased, leased.Status);
            Assert.Equal(2, leased.Version);
            var started = await verification.IntegrationOutboxEvents.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.AggregateId == job.Id);
            Assert.Equal(2, started.AggregateVersion);
            Assert.Contains("LEASED", started.PayloadJson);
            // Job state changes are "jobs" events; the job's domain travels in the payload.
            Assert.Equal("jobs", started.ResourceType);
            Assert.Contains("\"resource\"", started.PayloadJson);
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.JobAttempts.Where(x => x.JobId == job.Id).ExecuteDeleteAsync();
            await DeleteJobAndTenantAsync(job.Id, tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task LeaseReaper_RecoversExhaustedAndExpiredJobsInOnePass()
    {
        var tenant = NewTenant("lease-reaper");
        var exhausted = NewJob(tenant.Id);
        exhausted.Status = JobStatus.RetryScheduled;
        exhausted.AttemptCount = exhausted.MaxAttempts;
        var expired = NewJob(tenant.Id);
        expired.Status = JobStatus.Leased;
        expired.AttemptCount = 1;
        expired.LeaseTokenHash = "expired-lease";
        expired.LeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.Add(tenant);
            setup.IntegrationJobs.AddRange(exhausted, expired);
            setup.JobAttempts.Add(new JobAttempt { Id = Guid.NewGuid(), TenantId = tenant.Id, JobId = expired.Id, AttemptNumber = 1, StartedAt = DateTimeOffset.UtcNow.AddMinutes(-10) });
            await setup.SaveChangesAsync();
        }

        var jobIds = new[] { exhausted.Id, expired.Id };
        try
        {
            await using var db = fixture.CreateContext();
            var reaped = await JobLeases.For(db, fixture.TokenHasher, fixture.TimeProvider).ReapExpiredAsync(CancellationToken.None);

            Assert.True(reaped >= 2);
            await using var verification = fixture.CreateContext();
            Assert.Equal(JobStatus.Dead, (await verification.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == exhausted.Id)).Status);
            var recovered = await verification.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == expired.Id);
            Assert.Equal(JobStatus.RetryScheduled, recovered.Status);
            Assert.Equal("LEASE_EXPIRED", recovered.LastErrorCode);
            Assert.Equal(2, await verification.IntegrationOutboxEvents.CountAsync(x => x.TenantId == tenant.Id));
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.JobAttempts.Where(x => jobIds.Contains(x.JobId)).ExecuteDeleteAsync();
            await cleanup.IntegrationJobs.Where(x => jobIds.Contains(x.Id)).ExecuteDeleteAsync();
            await cleanup.IntegrationOutboxEvents.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.Tenants.Where(x => x.Id == tenant.Id).ExecuteDeleteAsync();
        }
    }

    [PostgreSqlFact]
    public async Task Scheduler_RemembersWhenItQueuedAPolicyAndLeavesUserPoliciesAlone()
    {
        var tenant = NewTenant("scheduler-policies");
        var connection = NewQuestionConnection(tenant);
        // A user chose a historical default for the order poll; it must survive the defaults pass.
        var userOrders = new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = "ORDERS", IntervalSeconds = 180, OverlapSeconds = 600, JitterSeconds = 5, Enabled = true, UserDefined = true, Version = 1 };
        // An untouched historical default is upgraded.
        var defaultReturns = new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = "RETURNS", IntervalSeconds = 60, OverlapSeconds = 900, JitterSeconds = 5, Enabled = true, Version = 1 };
        // The scheduler works on every operational connection in the database. Inside a transaction that is
        // rolled back, the policies and jobs it would create for connections other tests left behind are never
        // committed, so no other test can lease them.
        await using var db = fixture.CreateStrictContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await PostgreSqlSharedDatabaseRaces.HoldTenantsAndConnectionsAsync(db);
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.ConnectionSyncPolicies.AddRange(userOrders, defaultReturns);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var producer = new ScheduledJobProducer(db, fixture.TimeProvider, new ConfigurationBuilder().Build());
        await producer.MaintainPoliciesAsync(includeDefaults: true, CancellationToken.None);
        await producer.EnqueueDueAsync(CancellationToken.None);

        db.ChangeTracker.Clear();
        var orders = await db.ConnectionSyncPolicies.AsNoTracking().SingleAsync(x => x.Id == userOrders.Id);
        Assert.Equal(180, orders.IntervalSeconds);
        Assert.Equal(1, orders.Version);
        Assert.NotEqual(60, (await db.ConnectionSyncPolicies.AsNoTracking().SingleAsync(x => x.Id == defaultReturns.Id)).IntervalSeconds);
        var queued = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.JobType == MarketplaceJobTypes.OrderSync);
        Assert.Equal(queued.AvailableAt, orders.LastScheduledAt);
        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task TrendyolOrderSync_WritesNoHistoryRowWhenOnlyTheModificationDateChanged()
    {
        var tenant = NewTenant("ty-history-unchanged");
        var connection = NewQuestionConnection(tenant);
        var orderId = Guid.CreateVersion7();
        var lineId = Guid.CreateVersion7();
        var packageId = Guid.CreateVersion7();
        const string externalOrderId = "11600000006";
        const string packageNumber = "4230000002";
        var createdAt = DateTimeOffset.FromUnixTimeSeconds(fixture.Now.AddMinutes(-30).ToUnixTimeSeconds());
        var modifiedAt = createdAt.AddMinutes(5);
        var order = NewInvoiceTestOrder(tenant.Id, connection.Id, orderId, externalOrderId, isReturnClaim: false, fixture.Now);
        order.DerivedStatus = "NEW";
        order.LastRemoteModifiedAt = createdAt;
        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.Orders.Add(order);
            seedDb.OrderLines.Add(new OrderLine { Id = lineId, TenantId = tenant.Id, OrderId = orderId, ExternalLineId = "line-1", Sku = "SKU-1", TitleSnapshot = "Test ürün", OrderedQuantity = 1m, UnitPrice = 100m, VatRate = 10m, RawStatus = "Created", Version = 1 });
            seedDb.ShipmentPackages.Add(new ShipmentPackage { Id = packageId, TenantId = tenant.Id, ConnectionId = connection.Id, OrderId = orderId, ExternalPackageId = packageNumber, GrossAmount = 100m, NetAmount = 100m, Status = ShipmentPackageStatus.New, RawStatus = "Created", StatusOccurredAt = createdAt, CreatedAt = createdAt, UpdatedAt = createdAt, Version = 1 });
            seedDb.PackageLineAllocations.Add(new PackageLineAllocation { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PackageId = packageId, OrderLineId = lineId, AllocatedQuantity = 1m, SourceEventId = PackageIngestionSafety.EventId(packageNumber, createdAt) });
            seedDb.OrderStatusHistory.Add(new OrderStatusHistory { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = orderId, PackageId = packageId, CanonicalStatus = "NEW", RawStatus = "Created", SourceEventId = PackageIngestionSafety.EventId(packageNumber, createdAt), OccurredAt = createdAt, RecordedAt = createdAt });
            await seedDb.SaveChangesAsync();
        }

        async Task SyncAsync(string rawStatus, DateTimeOffset occurredAt)
        {
            var remotePackage = new RemotePackage(packageNumber, null, rawStatus, occurredAt, null, null,
                [new RemotePackageAllocation("line-1", 1m, 0m, 0m, 0m, 0m)], GrossAmount: 100m, NetAmount: 100m);
            var remoteOrder = new RemoteOrder(externalOrderId, externalOrderId, createdAt.AddMinutes(-1), occurredAt, "TRY", 100m, 0m, 100m, "{}", "{}", "{}",
                [new RemoteOrderLine("line-1", "SKU-1", null, "Test ürün", 1m, 100m, 10m, rawStatus)], [remotePackage], "{}");
            await using var processorDb = fixture.CreateContext();
            var processor = new MarketplaceJobProcessor(
                processorDb,
                null!, null!, null!, null!, new ReadOnlyOrderTestPort(remotePackage, externalOrderId: externalOrderId, directOrderResult: remoteOrder), null!, null!, null!, null!, null!,
                new ConfigurationBuilder().Build(), fixture.TimeProvider);
            var result = await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.OrderSync,
                $$"""{"externalOrderId":"{{externalOrderId}}","full":false,"packageNumber":"{{packageNumber}}"}""", "history-unchanged", CancellationToken.None);
            Assert.True(result.Succeeded, result.ErrorSummary);
        }

        try
        {
            // Same status, newer modification date: the package moves on, the history does not grow.
            await SyncAsync("Created", modifiedAt);
            long versionAfterChange;
            await using (var check = fixture.CreateContext())
            {
                Assert.Equal(1, await check.OrderStatusHistory.CountAsync(x => x.TenantId == tenant.Id));
                var package = await check.ShipmentPackages.AsNoTracking().SingleAsync(x => x.Id == packageId);
                Assert.Equal(modifiedAt, package.StatusOccurredAt);
                versionAfterChange = package.Version;
            }

            // The overlap window reads the same observation again: nothing changes.
            await SyncAsync("Created", modifiedAt);
            await using (var check = fixture.CreateContext())
            {
                Assert.Equal(1, await check.OrderStatusHistory.CountAsync(x => x.TenantId == tenant.Id));
                Assert.Equal(versionAfterChange, (await check.ShipmentPackages.AsNoTracking().SingleAsync(x => x.Id == packageId)).Version);
            }

            // A real status change is recorded.
            await SyncAsync("Picking", modifiedAt.AddMinutes(5));
            await using (var check = fixture.CreateContext())
                Assert.Equal(2, await check.OrderStatusHistory.CountAsync(x => x.TenantId == tenant.Id));
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    // Live 1 Nov 2026: a package first built from an undelivered-shipment return claim holds the claim's modification
    // time; Trendyol's package read (status Returned, shipmentPackageStatus UnDeliveredAndReturned, with the tracking
    // number) was a few seconds older and was dropped whole, so the order stayed "Teslim Edilemedi" without tracking.
    [PostgreSqlFact]
    public async Task TrendyolOrderSync_AnOlderPackageReadClosesAClaimBuiltUndeliveredPackageAsReturnedWithItsTracking()
    {
        var tenant = NewTenant("ty-undelivered-returned");
        var connection = NewQuestionConnection(tenant);
        var orderId = Guid.CreateVersion7();
        var lineId = Guid.CreateVersion7();
        var packageId = Guid.CreateVersion7();
        const string externalOrderId = "11700000002";
        const string packageNumber = "4250000002";
        var claimAt = DateTimeOffset.FromUnixTimeMilliseconds(fixture.Now.AddDays(-9).ToUnixTimeMilliseconds());
        var packageReadAt = claimAt.AddSeconds(-4);
        var order = NewInvoiceTestOrder(tenant.Id, connection.Id, orderId, externalOrderId, isReturnClaim: false, fixture.Now);
        order.DerivedStatus = "UNDELIVERED";
        order.LastRemoteModifiedAt = packageReadAt;
        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.Orders.Add(order);
            seedDb.OrderLines.Add(new OrderLine { Id = lineId, TenantId = tenant.Id, OrderId = orderId, ExternalLineId = "line-1", Sku = "SKU-1", TitleSnapshot = "Test ürün", OrderedQuantity = 1m, UnitPrice = 100m, VatRate = 10m, RawStatus = "UnDelivered", Version = 1 });
            seedDb.ShipmentPackages.Add(new ShipmentPackage { Id = packageId, TenantId = tenant.Id, ConnectionId = connection.Id, OrderId = orderId, ExternalPackageId = packageNumber, GrossAmount = 100m, NetAmount = 100m, Status = ShipmentPackageStatus.Undelivered, RawStatus = "UnDelivered", StatusOccurredAt = claimAt, CreatedAt = claimAt, UpdatedAt = claimAt, Version = 1 });
            seedDb.PackageLineAllocations.Add(new PackageLineAllocation { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PackageId = packageId, OrderLineId = lineId, AllocatedQuantity = 1m, ShippedQuantity = 1m, SourceEventId = PackageIngestionSafety.EventId(packageNumber, claimAt) });
            seedDb.OrderStatusHistory.Add(new OrderStatusHistory { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = orderId, PackageId = packageId, CanonicalStatus = "UNDELIVERED", RawStatus = "UnDelivered", SourceEventId = PackageIngestionSafety.EventId(packageNumber, claimAt), OccurredAt = claimAt, RecordedAt = claimAt });
            await seedDb.SaveChangesAsync();
        }

        async Task SyncAsync()
        {
            var remotePackage = new RemotePackage(packageNumber, null, "Returned", packageReadAt, "Trendyol Express", "7330000000000014",
                [new RemotePackageAllocation("line-1", 1m, 0m, 0m, 0m, 0m)], GrossAmount: 100m, NetAmount: 100m);
            var remoteOrder = new RemoteOrder(externalOrderId, externalOrderId, claimAt.AddDays(-5), packageReadAt, "TRY", 100m, 0m, 100m, "{}", "{}", "{}",
                [new RemoteOrderLine("line-1", "SKU-1", null, "Test ürün", 1m, 100m, 10m, "Returned")], [remotePackage], "{}");
            await using var processorDb = fixture.CreateContext();
            var processor = new MarketplaceJobProcessor(
                processorDb,
                null!, null!, null!, null!, new ReadOnlyOrderTestPort(remotePackage, externalOrderId: externalOrderId, directOrderResult: remoteOrder), null!, null!, null!, null!, null!,
                new ConfigurationBuilder().Build(), fixture.TimeProvider);
            var result = await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.OrderSync,
                $$"""{"externalOrderId":"{{externalOrderId}}","full":false,"packageNumber":"{{packageNumber}}"}""", "undelivered-returned", CancellationToken.None);
            Assert.True(result.Succeeded, result.ErrorSummary);
        }

        try
        {
            await SyncAsync();
            long version;
            await using (var check = fixture.CreateContext())
            {
                var package = await check.ShipmentPackages.AsNoTracking().SingleAsync(x => x.Id == packageId);
                Assert.Equal(ShipmentPackageStatus.Returned, package.Status);
                Assert.Equal("Returned", package.RawStatus);
                Assert.Equal("7330000000000014", package.CargoTrackingNumber);
                Assert.Equal("Trendyol Express", package.CargoProviderExternalId);
                // The return is not dated before the undelivered status it ends.
                Assert.Equal(claimAt, package.StatusOccurredAt);
                version = package.Version;
                Assert.Equal("RETURNED", (await check.Orders.AsNoTracking().SingleAsync(x => x.Id == orderId)).DerivedStatus);
                var history = await check.OrderStatusHistory.AsNoTracking().Where(x => x.PackageId == packageId).OrderBy(x => x.RecordedAt).ToListAsync();
                Assert.Equal(["UNDELIVERED", "RETURNED"], history.Select(x => x.CanonicalStatus));
                Assert.False(await check.OperationalIssues.AnyAsync(x => x.TenantId == tenant.Id && x.Code.StartsWith("PACKAGE_")));
            }

            // The same read again changes nothing.
            await SyncAsync();
            await using (var check = fixture.CreateContext())
            {
                Assert.Equal(version, (await check.ShipmentPackages.AsNoTracking().SingleAsync(x => x.Id == packageId)).Version);
                Assert.Equal(2, await check.OrderStatusHistory.CountAsync(x => x.TenantId == tenant.Id));
            }
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    // An older read that cannot change the status still fills the tracking number and carrier a package lacks, and
    // never replaces one the package already holds.
    [PostgreSqlTheory]
    [InlineData(null, "7330000000000012")]
    [InlineData("7330000000000000", "7330000000000000")]
    public async Task TrendyolOrderSync_AnOlderReadFillsOnlyMissingCargoDetails(string? storedTracking, string expectedTracking)
    {
        var tenant = NewTenant("ty-older-cargo");
        var connection = NewQuestionConnection(tenant);
        var orderId = Guid.CreateVersion7();
        var lineId = Guid.CreateVersion7();
        var packageId = Guid.CreateVersion7();
        const string externalOrderId = "11700000001";
        const string packageNumber = "4250000001";
        var deliveredAt = DateTimeOffset.FromUnixTimeMilliseconds(fixture.Now.AddDays(-9).ToUnixTimeMilliseconds());
        var packageReadAt = deliveredAt.AddSeconds(-4);
        var order = NewInvoiceTestOrder(tenant.Id, connection.Id, orderId, externalOrderId, isReturnClaim: false, fixture.Now);
        order.DerivedStatus = "DELIVERED";
        order.LastRemoteModifiedAt = packageReadAt;
        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.Orders.Add(order);
            seedDb.OrderLines.Add(new OrderLine { Id = lineId, TenantId = tenant.Id, OrderId = orderId, ExternalLineId = "line-1", Sku = "SKU-1", TitleSnapshot = "Test ürün", OrderedQuantity = 1m, UnitPrice = 100m, VatRate = 10m, RawStatus = "Delivered", Version = 1 });
            seedDb.ShipmentPackages.Add(new ShipmentPackage { Id = packageId, TenantId = tenant.Id, ConnectionId = connection.Id, OrderId = orderId, ExternalPackageId = packageNumber, GrossAmount = 100m, NetAmount = 100m, Status = ShipmentPackageStatus.Delivered, RawStatus = "Delivered", StatusOccurredAt = deliveredAt, CargoTrackingNumber = storedTracking, CreatedAt = deliveredAt, UpdatedAt = deliveredAt, Version = 1 });
            seedDb.PackageLineAllocations.Add(new PackageLineAllocation { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PackageId = packageId, OrderLineId = lineId, AllocatedQuantity = 1m, ShippedQuantity = 1m, DeliveredQuantity = 1m, SourceEventId = PackageIngestionSafety.EventId(packageNumber, deliveredAt) });
            seedDb.OrderStatusHistory.Add(new OrderStatusHistory { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = orderId, PackageId = packageId, CanonicalStatus = "DELIVERED", RawStatus = "Delivered", SourceEventId = PackageIngestionSafety.EventId(packageNumber, deliveredAt), OccurredAt = deliveredAt, RecordedAt = deliveredAt });
            await seedDb.SaveChangesAsync();
        }

        try
        {
            var remotePackage = new RemotePackage(packageNumber, null, "Delivered", packageReadAt, "Aras Kargo", "7330000000000012",
                [new RemotePackageAllocation("line-1", 1m, 0m, 1m, 1m, 0m)], GrossAmount: 100m, NetAmount: 100m);
            var remoteOrder = new RemoteOrder(externalOrderId, externalOrderId, deliveredAt.AddDays(-3), packageReadAt, "TRY", 100m, 0m, 100m, "{}", "{}", "{}",
                [new RemoteOrderLine("line-1", "SKU-1", null, "Test ürün", 1m, 100m, 10m, "Delivered")], [remotePackage], "{}");
            await using (var processorDb = fixture.CreateContext())
            {
                var processor = new MarketplaceJobProcessor(
                    processorDb,
                    null!, null!, null!, null!, new ReadOnlyOrderTestPort(remotePackage, externalOrderId: externalOrderId, directOrderResult: remoteOrder), null!, null!, null!, null!, null!,
                    new ConfigurationBuilder().Build(), fixture.TimeProvider);
                var result = await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.OrderSync,
                    $$"""{"externalOrderId":"{{externalOrderId}}","full":false,"packageNumber":"{{packageNumber}}"}""", "older-cargo", CancellationToken.None);
                Assert.True(result.Succeeded, result.ErrorSummary);
            }

            await using var check = fixture.CreateContext();
            var package = await check.ShipmentPackages.AsNoTracking().SingleAsync(x => x.Id == packageId);
            Assert.Equal(ShipmentPackageStatus.Delivered, package.Status);
            Assert.Equal(deliveredAt, package.StatusOccurredAt);
            Assert.Equal(expectedTracking, package.CargoTrackingNumber);
            Assert.Equal("Aras Kargo", package.CargoProviderExternalId);
            Assert.Equal(1, await check.OrderStatusHistory.CountAsync(x => x.TenantId == tenant.Id));
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    // Audit S4: PTT AVM sends no status time; its made-up event time (order time + status step) names the event only.
    // The package stores the time the status was first seen, and a replay of the same read changes nothing.
    [PostgreSqlFact]
    public async Task OrderSync_WithoutAStatusTimeStoresTheTimeTheStatusWasFirstSeen()
    {
        var tenant = NewTenant("status-time-unknown");
        var connection = NewQuestionConnection(tenant);
        var orderId = Guid.CreateVersion7();
        var lineId = Guid.CreateVersion7();
        var packageId = Guid.CreateVersion7();
        const string externalOrderId = "11600000007";
        const string packageNumber = "4230000003";
        var orderedAt = DateTimeOffset.FromUnixTimeSeconds(fixture.Now.AddDays(-3).ToUnixTimeSeconds());
        var createdEventAt = orderedAt.AddSeconds(2);
        var order = NewInvoiceTestOrder(tenant.Id, connection.Id, orderId, externalOrderId, isReturnClaim: false, fixture.Now);
        order.DerivedStatus = "NEW";
        order.OrderedAt = orderedAt;
        order.LastRemoteModifiedAt = createdEventAt;
        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.Orders.Add(order);
            seedDb.OrderLines.Add(new OrderLine { Id = lineId, TenantId = tenant.Id, OrderId = orderId, ExternalLineId = "line-1", Sku = "SKU-1", TitleSnapshot = "Test ürün", OrderedQuantity = 1m, UnitPrice = 100m, VatRate = 10m, RawStatus = "Created", Version = 1 });
            seedDb.ShipmentPackages.Add(new ShipmentPackage { Id = packageId, TenantId = tenant.Id, ConnectionId = connection.Id, OrderId = orderId, ExternalPackageId = packageNumber, GrossAmount = 100m, NetAmount = 100m, Status = ShipmentPackageStatus.New, RawStatus = "Created", StatusOccurredAt = createdEventAt, CreatedAt = createdEventAt, UpdatedAt = createdEventAt, Version = 1 });
            seedDb.PackageLineAllocations.Add(new PackageLineAllocation { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PackageId = packageId, OrderLineId = lineId, AllocatedQuantity = 1m, SourceEventId = PackageIngestionSafety.EventId(packageNumber, createdEventAt) });
            seedDb.OrderStatusHistory.Add(new OrderStatusHistory { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = orderId, PackageId = packageId, CanonicalStatus = "NEW", RawStatus = "Created", SourceEventId = PackageIngestionSafety.EventId(packageNumber, createdEventAt), OccurredAt = createdEventAt, RecordedAt = createdEventAt });
            await seedDb.SaveChangesAsync();
        }

        async Task SyncAsync(string rawStatus, DateTimeOffset eventAt)
        {
            var delivered = rawStatus == "Delivered" ? 1m : 0m;
            var remotePackage = new RemotePackage(packageNumber, null, rawStatus, eventAt, null, null,
                [new RemotePackageAllocation("line-1", 1m, 0m, delivered, delivered, 0m)], GrossAmount: 100m, NetAmount: 100m, StatusTimeUnknown: true);
            var remoteOrder = new RemoteOrder(externalOrderId, externalOrderId, orderedAt, eventAt, "TRY", 100m, 0m, 100m, "{}", "{}", "{}",
                [new RemoteOrderLine("line-1", "SKU-1", null, "Test ürün", 1m, 100m, 10m, rawStatus)], [remotePackage], "{}");
            await using var processorDb = fixture.CreateContext();
            var processor = new MarketplaceJobProcessor(
                processorDb,
                null!, null!, null!, null!, new ReadOnlyOrderTestPort(remotePackage, externalOrderId: externalOrderId, directOrderResult: remoteOrder), null!, null!, null!, null!, null!,
                new ConfigurationBuilder().Build(), fixture.TimeProvider);
            var result = await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.OrderSync,
                $$"""{"externalOrderId":"{{externalOrderId}}","full":false,"packageNumber":"{{packageNumber}}"}""", "status-time-unknown", CancellationToken.None);
            Assert.True(result.Succeeded, result.ErrorSummary);
        }

        try
        {
            var deliveredEventAt = orderedAt.AddSeconds(5);
            var before = DateTimeOffset.UtcNow;
            await SyncAsync("Delivered", deliveredEventAt);
            var after = DateTimeOffset.UtcNow;
            DateTimeOffset seenAt;
            long version;
            await using (var check = fixture.CreateContext())
            {
                var package = await check.ShipmentPackages.AsNoTracking().SingleAsync(x => x.Id == packageId);
                Assert.Equal(ShipmentPackageStatus.Delivered, package.Status);
                // The delivery time is when the panel saw it, not the order time plus five seconds.
                Assert.InRange(package.StatusOccurredAt, before.AddSeconds(-1), after.AddSeconds(1));
                seenAt = package.StatusOccurredAt;
                version = package.Version;
                var history = await check.OrderStatusHistory.AsNoTracking().Where(x => x.PackageId == packageId).OrderBy(x => x.RecordedAt).ToListAsync();
                Assert.Equal(2, history.Count);
                // The event keeps its deterministic name, so a replay is still known.
                Assert.Equal(PackageIngestionSafety.EventId(packageNumber, deliveredEventAt), history[1].SourceEventId);
                Assert.Equal(seenAt, history[1].OccurredAt);
                // Audit 29 Oct S-1: the line follows the event that was applied, not one named by the seen time.
                var line = await check.OrderLines.AsNoTracking().SingleAsync(x => x.Id == lineId);
                Assert.Equal(1m, line.ShippedQuantity);
                Assert.Equal(1m, line.DeliveredQuantity);
            }

            // The next read sees the same status: nothing changes and the time stays where it was first seen.
            await SyncAsync("Delivered", deliveredEventAt);
            await using (var check = fixture.CreateContext())
            {
                var package = await check.ShipmentPackages.AsNoTracking().SingleAsync(x => x.Id == packageId);
                Assert.Equal(seenAt, package.StatusOccurredAt);
                Assert.Equal(version, package.Version);
                Assert.Equal(2, await check.OrderStatusHistory.CountAsync(x => x.PackageId == packageId));
                // T2-DO1: the package line keeps one allocation, rewritten by the delivered event.
                var allocation = await check.PackageLineAllocations.AsNoTracking().SingleAsync(x => x.PackageId == packageId);
                Assert.Equal(PackageIngestionSafety.EventId(packageNumber, deliveredEventAt), allocation.SourceEventId);
                var line = await check.OrderLines.AsNoTracking().SingleAsync(x => x.Id == lineId);
                Assert.Equal(1m, line.DeliveredQuantity);
            }
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    // Audit 29 Oct S-1: a PTT AVM package stores the time its status was first seen, so that time names no event.
    // A cancellation still reaches the line (and so the stock), and a line a read left unprojected since 24 Oct is
    // projected again by the next read of the same status.
    [PostgreSqlFact]
    public async Task OrderSync_WithoutAStatusTimeProjectsTheAppliedEventOntoTheLines()
    {
        var tenant = NewTenant("status-time-unknown-lines");
        var connection = NewQuestionConnection(tenant);
        var orderedAt = DateTimeOffset.FromUnixTimeSeconds(fixture.Now.AddDays(-3).ToUnixTimeSeconds());
        var seenAt = fixture.Now.AddDays(-1);
        var createdEventAt = orderedAt.AddSeconds(2);
        var deliveredEventAt = orderedAt.AddSeconds(5);
        var cancelledEventAt = orderedAt.AddSeconds(6);
        const string cancelledOrderId = "11600000008";
        const string cancelledPackage = "order:PTT-CANCEL-1";
        const string deliveredOrderId = "11600000009";
        const string deliveredPackage = "order:PTT-DELIVERED-1";
        var cancelledLineId = Guid.CreateVersion7();
        var deliveredLineId = Guid.CreateVersion7();

        void Seed(AppDbContext db, string externalOrderId, string packageNumber, Guid lineId, string rawStatus, ShipmentPackageStatus status, DateTimeOffset eventAt, decimal shipped, decimal delivered) =>
            SeedUnprojectedPackage(db, tenant.Id, connection.Id, externalOrderId, packageNumber, lineId, rawStatus, status, orderedAt, seenAt, eventAt, new RemotePackageAllocation("line-1", 1m, 0m, shipped, delivered, 0m));

        async Task SyncAsync(string externalOrderId, string packageNumber, string rawStatus, DateTimeOffset eventAt, RemotePackageAllocation allocation)
        {
            var remotePackage = new RemotePackage(packageNumber, null, rawStatus, eventAt, null, null, [allocation], GrossAmount: 100m, NetAmount: 100m, StatusTimeUnknown: true);
            var remoteOrder = new RemoteOrder(externalOrderId, externalOrderId, orderedAt, eventAt, "TRY", 100m, 0m, 100m, "{}", "{}", "{}",
                [new RemoteOrderLine("line-1", "SKU-1", null, "Test ürün", 1m, 100m, 10m, rawStatus, CancelledQuantity: allocation.CancelledQuantity)], [remotePackage], "{}");
            await using var processorDb = fixture.CreateContext();
            var processor = new MarketplaceJobProcessor(
                processorDb,
                null!, null!, null!, null!, new ReadOnlyOrderTestPort(remotePackage, externalOrderId: externalOrderId, directOrderResult: remoteOrder), null!, null!, null!, null!, null!,
                new ConfigurationBuilder().Build(), fixture.TimeProvider);
            var result = await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.OrderSync,
                $$"""{"externalOrderId":"{{externalOrderId}}","full":false,"packageNumber":"{{packageNumber}}"}""", "status-time-unknown-lines", CancellationToken.None);
            Assert.True(result.Succeeded, result.ErrorSummary);
        }

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            Seed(seedDb, cancelledOrderId, cancelledPackage, cancelledLineId, "Created", ShipmentPackageStatus.New, createdEventAt, 0m, 0m);
            Seed(seedDb, deliveredOrderId, deliveredPackage, deliveredLineId, "Delivered", ShipmentPackageStatus.Delivered, deliveredEventAt, 1m, 1m);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            // The customer cancels: PTT AVM's mapper sends the cancelled units as cancelled, none allocated.
            await SyncAsync(cancelledOrderId, cancelledPackage, "Cancelled", cancelledEventAt, new RemotePackageAllocation("line-1", 0m, 1m, 0m, 0m, 0m));
            // A delivered order read again with the status it already holds.
            await SyncAsync(deliveredOrderId, deliveredPackage, "Delivered", deliveredEventAt, new RemotePackageAllocation("line-1", 1m, 0m, 1m, 1m, 0m));

            await using var check = fixture.CreateContext();
            var cancelledLine = await check.OrderLines.AsNoTracking().SingleAsync(x => x.Id == cancelledLineId);
            Assert.Equal(1m, cancelledLine.CancelledQuantity);
            Assert.Equal(0m, cancelledLine.ShippedQuantity);
            Assert.Equal(ShipmentPackageStatus.Cancelled, (await check.ShipmentPackages.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ExternalPackageId == cancelledPackage)).Status);
            var deliveredLine = await check.OrderLines.AsNoTracking().SingleAsync(x => x.Id == deliveredLineId);
            Assert.Equal(0m, deliveredLine.CancelledQuantity);
            Assert.Equal(1m, deliveredLine.ShippedQuantity);
            Assert.Equal(1m, deliveredLine.DeliveredQuantity);
            // The repair is a projection only: the replay writes no history row and no allocation.
            Assert.Equal(1, await check.OrderStatusHistory.CountAsync(x => x.TenantId == tenant.Id && x.OrderId == deliveredLine.OrderId));
            Assert.Equal(1, await check.PackageLineAllocations.CountAsync(x => x.TenantId == tenant.Id && x.OrderLineId == deliveredLineId));
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    // A PTT AVM order of two lines: one is cancelled while the other still waits, so the package stays Created and its
    // event (named by the status alone) is the one already recorded. The cancelled line's quantity still follows the read.
    [PostgreSqlFact]
    public async Task OrderSync_WithoutAStatusTimeProjectsALineCancelledUnderTheSamePackageStatus()
    {
        var tenant = NewTenant("status-time-unknown-line-cancel");
        var connection = NewQuestionConnection(tenant);
        var orderedAt = DateTimeOffset.FromUnixTimeSeconds(fixture.Now.AddDays(-3).ToUnixTimeSeconds());
        var seenAt = fixture.Now.AddDays(-1);
        var createdEventAt = orderedAt.AddSeconds(2);
        const string externalOrderId = "11600000010";
        const string packageNumber = "order:PTT-TWO-LINES-1";
        var (orderId, packageId, keptLineId, cancelledLineId) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        var eventId = PackageIngestionSafety.EventId(packageNumber, createdEventAt);

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            var order = NewInvoiceTestOrder(tenant.Id, connection.Id, orderId, externalOrderId, isReturnClaim: false, seenAt);
            order.OrderedAt = orderedAt;
            order.LastRemoteModifiedAt = createdEventAt;
            seedDb.Orders.Add(order);
            foreach (var (lineId, external) in new[] { (keptLineId, "line-1"), (cancelledLineId, "line-2") })
            {
                seedDb.OrderLines.Add(new OrderLine { Id = lineId, TenantId = tenant.Id, OrderId = orderId, ExternalLineId = external, Sku = $"SKU-{external}", TitleSnapshot = "Test ürün", OrderedQuantity = 1m, UnitPrice = 50m, VatRate = 10m, RawStatus = "Created", Version = 1 });
                seedDb.PackageLineAllocations.Add(new PackageLineAllocation { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PackageId = packageId, OrderLineId = lineId, AllocatedQuantity = 1m, SourceEventId = eventId });
            }
            seedDb.ShipmentPackages.Add(new ShipmentPackage { Id = packageId, TenantId = tenant.Id, ConnectionId = connection.Id, OrderId = orderId, ExternalPackageId = packageNumber, GrossAmount = 100m, NetAmount = 100m, Status = ShipmentPackageStatus.New, RawStatus = "Created", StatusOccurredAt = seenAt, CreatedAt = seenAt, UpdatedAt = seenAt, Version = 1 });
            seedDb.OrderStatusHistory.Add(new OrderStatusHistory { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = orderId, PackageId = packageId, CanonicalStatus = "NEW", RawStatus = "Created", SourceEventId = eventId, OccurredAt = seenAt, RecordedAt = seenAt });
            await seedDb.SaveChangesAsync();
        }

        try
        {
            var remotePackage = new RemotePackage(packageNumber, null, "Created", createdEventAt, null, null,
                [new RemotePackageAllocation("line-1", 1m, 0m, 0m, 0m, 0m), new RemotePackageAllocation("line-2", 0m, 1m, 0m, 0m, 0m)],
                GrossAmount: 50m, NetAmount: 50m, StatusTimeUnknown: true);
            var remoteOrder = new RemoteOrder(externalOrderId, externalOrderId, orderedAt, createdEventAt, "TRY", 50m, 0m, 50m, "{}", "{}", "{}",
                [new RemoteOrderLine("line-1", "SKU-line-1", null, "Test ürün", 1m, 50m, 10m, "Created"),
                 new RemoteOrderLine("line-2", "SKU-line-2", null, "Test ürün", 1m, 50m, 10m, "Cancelled", CancelledQuantity: 1m)],
                [remotePackage], "{}");
            await using (var processorDb = fixture.CreateContext())
            {
                var processor = new MarketplaceJobProcessor(
                    processorDb,
                    null!, null!, null!, null!, new ReadOnlyOrderTestPort(remotePackage, externalOrderId: externalOrderId, directOrderResult: remoteOrder), null!, null!, null!, null!, null!,
                    new ConfigurationBuilder().Build(), fixture.TimeProvider);
                var result = await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.OrderSync,
                    $$"""{"externalOrderId":"{{externalOrderId}}","full":false,"packageNumber":"{{packageNumber}}"}""", "status-time-unknown-line-cancel", CancellationToken.None);
                Assert.True(result.Succeeded, result.ErrorSummary);
            }

            await using var check = fixture.CreateContext();
            Assert.Equal(1m, (await check.OrderLines.AsNoTracking().SingleAsync(x => x.Id == cancelledLineId)).CancelledQuantity);
            Assert.Equal(0m, (await check.OrderLines.AsNoTracking().SingleAsync(x => x.Id == keptLineId)).CancelledQuantity);
            Assert.Equal(ShipmentPackageStatus.New, (await check.ShipmentPackages.AsNoTracking().SingleAsync(x => x.Id == packageId)).Status);
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    // Pazarama dates its package event by the items' latest history entry, and an item can change status without a new
    // entry (live 674000001). One item of a delivered order is returned (10) while the other stays delivered: the package
    // keeps its status and its event, and the returned item's quantity still follows the read.
    [PostgreSqlFact]
    public async Task OrderSync_APazaramaItemReturnedUnderTheSameEventIsProjected()
    {
        var tenant = NewTenant("pazarama-item-same-event");
        var connection = NewQuestionConnection(tenant);
        connection.PlatformCode = "PAZARAMA";
        var orderedAt = DateTimeOffset.FromUnixTimeSeconds(fixture.Now.AddDays(-10).ToUnixTimeSeconds());
        var eventAt = DateTimeOffset.FromUnixTimeSeconds(fixture.Now.AddDays(-3).ToUnixTimeSeconds());
        const string externalOrderId = "674000002";
        const string packageNumber = "order:674000002";
        var (orderId, packageId, keptLineId, returnedLineId) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        var eventId = PackageIngestionSafety.EventId(packageNumber, eventAt);

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            var order = NewInvoiceTestOrder(tenant.Id, connection.Id, orderId, externalOrderId, isReturnClaim: false, eventAt);
            order.OrderedAt = orderedAt;
            order.LastRemoteModifiedAt = eventAt;
            seedDb.Orders.Add(order);
            foreach (var (lineId, external) in new[] { (keptLineId, "item-1"), (returnedLineId, "item-2") })
            {
                seedDb.OrderLines.Add(new OrderLine { Id = lineId, TenantId = tenant.Id, OrderId = orderId, ExternalLineId = external, Sku = $"SKU-{external}", TitleSnapshot = "Test ürün", OrderedQuantity = 1m, ShippedQuantity = 1m, DeliveredQuantity = 1m, UnitPrice = 50m, VatRate = 10m, RawStatus = "Delivered", Version = 1 });
                seedDb.PackageLineAllocations.Add(new PackageLineAllocation { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PackageId = packageId, OrderLineId = lineId, AllocatedQuantity = 1m, ShippedQuantity = 1m, DeliveredQuantity = 1m, SourceEventId = eventId });
            }
            seedDb.ShipmentPackages.Add(new ShipmentPackage { Id = packageId, TenantId = tenant.Id, ConnectionId = connection.Id, OrderId = orderId, ExternalPackageId = packageNumber, GrossAmount = 100m, NetAmount = 100m, Status = ShipmentPackageStatus.Delivered, RawStatus = "Delivered", StatusOccurredAt = eventAt, CreatedAt = eventAt, UpdatedAt = eventAt, Version = 1 });
            seedDb.OrderStatusHistory.Add(new OrderStatusHistory { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = orderId, PackageId = packageId, CanonicalStatus = "DELIVERED", RawStatus = "Delivered", SourceEventId = eventId, OccurredAt = eventAt, RecordedAt = eventAt });
            await seedDb.SaveChangesAsync();
        }

        try
        {
            var remotePackage = new RemotePackage(packageNumber, null, "Delivered", eventAt, null, null,
                [new RemotePackageAllocation("item-1", 1m, 0m, 1m, 1m, 0m), new RemotePackageAllocation("item-2", 1m, 0m, 1m, 1m, 1m)],
                GrossAmount: 100m, NetAmount: 100m);
            var remoteOrder = new RemoteOrder(externalOrderId, externalOrderId, orderedAt, eventAt, "TRY", 100m, 0m, 100m, "{}", "{}", "{}",
                [new RemoteOrderLine("item-1", "SKU-item-1", null, "Test ürün", 1m, 50m, 10m, "Delivered"),
                 new RemoteOrderLine("item-2", "SKU-item-2", null, "Test ürün", 1m, 50m, 10m, "Returned")],
                [remotePackage], "{}");
            await using (var processorDb = fixture.CreateContext())
            {
                var processor = new MarketplaceJobProcessor(
                    processorDb,
                    null!, null!, null!, null!, new ReadOnlyOrderTestPort(remotePackage, externalOrderId: externalOrderId, directOrderResult: remoteOrder), null!, null!, null!, null!, null!,
                    new ConfigurationBuilder().Build(), fixture.TimeProvider);
                var result = await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.OrderSync,
                    $$"""{"externalOrderId":"{{externalOrderId}}","full":false,"packageNumber":"{{packageNumber}}"}""", "pazarama-item-same-event", CancellationToken.None);
                Assert.True(result.Succeeded, result.ErrorSummary);
            }

            await using var check = fixture.CreateContext();
            Assert.Equal(1m, (await check.OrderLines.AsNoTracking().SingleAsync(x => x.Id == returnedLineId)).ReturnedQuantity);
            Assert.Equal(0m, (await check.OrderLines.AsNoTracking().SingleAsync(x => x.Id == keptLineId)).ReturnedQuantity);
            Assert.Equal(ShipmentPackageStatus.Delivered, (await check.ShipmentPackages.AsNoTracking().SingleAsync(x => x.Id == packageId)).Status);
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    // A package held in review under a raw status the panel did not know (Trendyol's UnDeliveredAndReturned before it was
    // mapped) leaves the review as Returned on its next read: its line is returned too, not kept as sold.
    [PostgreSqlFact]
    public async Task OrderSync_APackageLeavingReviewAsReturnedReturnsItsLines()
    {
        var tenant = NewTenant("review-to-returned-lines");
        var connection = NewQuestionConnection(tenant);
        var orderedAt = DateTimeOffset.FromUnixTimeSeconds(fixture.Now.AddDays(-10).ToUnixTimeSeconds());
        var seenAt = fixture.Now.AddDays(-2);
        var eventAt = DateTimeOffset.FromUnixTimeSeconds(fixture.Now.AddDays(-3).ToUnixTimeSeconds());
        const string externalOrderId = "11600000011";
        const string packageNumber = "3399001";
        var lineId = Guid.CreateVersion7();

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            SeedUnprojectedPackage(seedDb, tenant.Id, connection.Id, externalOrderId, packageNumber, lineId, "UnDeliveredAndReturned", ShipmentPackageStatus.ManualReview,
                orderedAt, seenAt, eventAt, new RemotePackageAllocation("line-1", 1m, 0m, 1m, 0m, 0m));
            await seedDb.SaveChangesAsync();
        }

        try
        {
            var remotePackage = new RemotePackage(packageNumber, null, "UnDeliveredAndReturned", eventAt, null, null, [new RemotePackageAllocation("line-1", 1m, 0m, 1m, 1m, 1m)],
                GrossAmount: 100m, NetAmount: 100m);
            var remoteOrder = new RemoteOrder(externalOrderId, externalOrderId, orderedAt, eventAt, "TRY", 100m, 0m, 100m, "{}", "{}", "{}",
                [new RemoteOrderLine("line-1", "SKU-1", null, "Test ürün", 1m, 100m, 10m, "Returned")], [remotePackage], "{}");
            await using (var processorDb = fixture.CreateContext())
            {
                var processor = new MarketplaceJobProcessor(
                    processorDb,
                    null!, null!, null!, null!, new ReadOnlyOrderTestPort(remotePackage, externalOrderId: externalOrderId, directOrderResult: remoteOrder), null!, null!, null!, null!, null!,
                    new ConfigurationBuilder().Build(), fixture.TimeProvider);
                var result = await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.OrderSync,
                    $$"""{"externalOrderId":"{{externalOrderId}}","full":false,"packageNumber":"{{packageNumber}}"}""", "review-to-returned-lines", CancellationToken.None);
                Assert.True(result.Succeeded, result.ErrorSummary);
            }

            await using var check = fixture.CreateContext();
            Assert.Equal(ShipmentPackageStatus.Returned, (await check.ShipmentPackages.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ExternalPackageId == packageNumber)).Status);
            var line = await check.OrderLines.AsNoTracking().SingleAsync(x => x.Id == lineId);
            Assert.Equal((1m, 1m), (line.DeliveredQuantity, line.ReturnedQuantity));
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    // Audit 29 Oct S-1 data fix: closed PTT AVM orders are not read again, so the migration projects the lines the
    // reads since 24 October left at 0 from the allocations already stored. Other marketplaces are left alone.
    [PostgreSqlFact]
    public async Task ProjectPttAvmPackageLinesMigration_ProjectsTheStoredEventOfPttAvmPackagesOnly()
    {
        var tenant = NewTenant("ptt-line-projection-fix");
        var ptt = NewQuestionConnection(tenant);
        ptt.PlatformCode = "PTTAVM";
        var trendyol = NewQuestionConnection(tenant);
        var orderedAt = DateTimeOffset.FromUnixTimeSeconds(fixture.Now.AddDays(-3).ToUnixTimeSeconds());
        var seenAt = fixture.Now.AddDays(-1);
        var cancelledLineId = Guid.CreateVersion7();
        var deliveredLineId = Guid.CreateVersion7();
        var projectedLineId = Guid.CreateVersion7();
        var trendyolLineId = Guid.CreateVersion7();
        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.AddRange(ptt, trendyol);
            SeedUnprojectedPackage(seedDb, tenant.Id, ptt.Id, "PTT-FIX-1", "order:PTT-FIX-1", cancelledLineId, "Cancelled", ShipmentPackageStatus.Cancelled, orderedAt, seenAt, orderedAt.AddSeconds(6), new RemotePackageAllocation("line-1", 0m, 1m, 0m, 0m, 0m));
            SeedUnprojectedPackage(seedDb, tenant.Id, ptt.Id, "PTT-FIX-2", "order:PTT-FIX-2", deliveredLineId, "Delivered", ShipmentPackageStatus.Delivered, orderedAt, seenAt, orderedAt.AddSeconds(5), new RemotePackageAllocation("line-1", 1m, 0m, 1m, 1m, 0m));
            // A package from before 24 October: its status time names its event, so the order sync projects it and the
            // migration does not.
            SeedUnprojectedPackage(seedDb, tenant.Id, ptt.Id, "PTT-FIX-3", "order:PTT-FIX-3", projectedLineId, "Delivered", ShipmentPackageStatus.Delivered, orderedAt, orderedAt.AddSeconds(5), orderedAt.AddSeconds(5), new RemotePackageAllocation("line-1", 1m, 0m, 1m, 1m, 0m));
            SeedUnprojectedPackage(seedDb, tenant.Id, trendyol.Id, "TY-FIX-1", "TY-FIX-1", trendyolLineId, "Delivered", ShipmentPackageStatus.Delivered, orderedAt, seenAt, orderedAt.AddSeconds(5), new RemotePackageAllocation("line-1", 1m, 0m, 1m, 1m, 0m));
            await seedDb.SaveChangesAsync();
        }

        try
        {
            var migration = new MarketplaceHub.Infrastructure.Persistence.Migrations.ProjectPttAvmPackageLines();
            await using (var db = fixture.CreateContext())
                foreach (var operation in migration.UpOperations.OfType<Microsoft.EntityFrameworkCore.Migrations.Operations.SqlOperation>())
                    await db.Database.ExecuteSqlRawAsync(operation.Sql);

            await using var check = fixture.CreateContext();
            var lines = await check.OrderLines.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToDictionaryAsync(x => x.Id);
            Assert.Equal((1m, 0m, 0m, 2L), (lines[cancelledLineId].CancelledQuantity, lines[cancelledLineId].ShippedQuantity, lines[cancelledLineId].DeliveredQuantity, lines[cancelledLineId].Version));
            Assert.Equal((0m, 1m, 1m, 2L), (lines[deliveredLineId].CancelledQuantity, lines[deliveredLineId].ShippedQuantity, lines[deliveredLineId].DeliveredQuantity, lines[deliveredLineId].Version));
            // Neither the package whose status time names its event nor another marketplace's line is touched.
            Assert.Equal((0m, 1L), (lines[projectedLineId].DeliveredQuantity, lines[projectedLineId].Version));
            Assert.Equal((0m, 1L), (lines[trendyolLineId].DeliveredQuantity, lines[trendyolLineId].Version));
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    // 11700000003: built from a return claim (sale 1.598, discount 0), then completed by the order read. The Delivered
    // event was already recorded, so the package kept the claim's amounts and the order totals rebuilt from it showed
    // "İndirim 0". The order read's amounts are not a status: they replace the claim's.
    [PostgreSqlFact]
    public async Task TrendyolOrderRead_ReplacesTheClaimBuiltPackageAmountsWhenTheStatusIsAlreadyRecorded()
    {
        var tenant = NewTenant("ty-claim-amounts");
        var connection = NewQuestionConnection(tenant);
        var orderId = Guid.CreateVersion7();
        var packageId = Guid.CreateVersion7();
        const string externalOrderId = "11700000003";
        const string packageNumber = "4260000001";
        var deliveredAt = DateTimeOffset.FromUnixTimeSeconds(fixture.Now.AddDays(-4).ToUnixTimeSeconds());
        var order = NewInvoiceTestOrder(tenant.Id, connection.Id, orderId, externalOrderId, isReturnClaim: true, fixture.Now);
        order.GrossAmount = 1598m;
        order.NetAmount = 1598m;
        order.LastRemoteModifiedAt = DateTimeOffset.UnixEpoch;
        var eventId = PackageIngestionSafety.EventId(packageNumber, deliveredAt);
        var claimLines = new[] { Guid.CreateVersion7(), Guid.CreateVersion7() };
        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.Orders.Add(order);
            for (var index = 0; index < claimLines.Length; index++)
                seedDb.OrderLines.Add(new OrderLine { Id = claimLines[index], TenantId = tenant.Id, OrderId = orderId, ExternalLineId = $"line-{index + 1}", Sku = $"SKU-{index + 1}", TitleSnapshot = "Bluz", OrderedQuantity = 1m, DeliveredQuantity = 1m, ShippedQuantity = 1m, UnitPrice = 799m, VatRate = 10m, RawStatus = "Delivered", Version = 1 });
            seedDb.ShipmentPackages.Add(new ShipmentPackage { Id = packageId, TenantId = tenant.Id, ConnectionId = connection.Id, OrderId = orderId, ExternalPackageId = packageNumber, GrossAmount = 1598m, DiscountAmount = 0m, NetAmount = 1598m, Status = ShipmentPackageStatus.Delivered, RawStatus = "Delivered", StatusOccurredAt = deliveredAt, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 });
            foreach (var lineId in claimLines)
                seedDb.PackageLineAllocations.Add(new PackageLineAllocation { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PackageId = packageId, OrderLineId = lineId, AllocatedQuantity = 1m, ShippedQuantity = 1m, DeliveredQuantity = 1m, SourceEventId = eventId });
            seedDb.OrderStatusHistory.Add(new OrderStatusHistory { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = orderId, PackageId = packageId, CanonicalStatus = "DELIVERED", RawStatus = "Delivered", SourceEventId = eventId, OccurredAt = deliveredAt, RecordedAt = fixture.Now });
            await seedDb.SaveChangesAsync();
        }

        async Task SyncAsync(RemotePackage remotePackage)
        {
            var remoteOrder = new RemoteOrder(externalOrderId, externalOrderId, deliveredAt.AddDays(-2), deliveredAt, "TRY", 1598m, 80.98m, 1517.02m, """{"customerFirstName":"Test"}""", "{}", "{}",
                [new RemoteOrderLine("line-1", "SKU-1", null, "Bluz", 1m, 758.51m, 10m, "Delivered"), new RemoteOrderLine("line-2", "SKU-2", null, "Bluz", 1m, 758.51m, 10m, "Delivered")], [remotePackage], "{}");
            await using var processorDb = fixture.CreateContext();
            var processor = new MarketplaceJobProcessor(
                processorDb,
                null!, null!, null!, null!, new ReadOnlyOrderTestPort(remotePackage, externalOrderId: externalOrderId, directOrderResult: remoteOrder), null!, null!, null!, null!, null!,
                new ConfigurationBuilder().Build(), fixture.TimeProvider);
            var result = await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.OrderSync,
                $$"""{"externalOrderId":"{{externalOrderId}}","full":false,"packageNumber":"{{packageNumber}}"}""", "claim-amounts", CancellationToken.None);
            Assert.True(result.Succeeded, result.ErrorSummary);
        }

        var allocations = new[] { new RemotePackageAllocation("line-1", 1m, 0m, 1m, 1m, 0m), new RemotePackageAllocation("line-2", 1m, 0m, 1m, 1m, 0m) };
        try
        {
            await SyncAsync(new RemotePackage(packageNumber, null, "Delivered", deliveredAt, null, null, allocations, 1598m, 80.98m, 1517.02m));
            await using (var check = fixture.CreateContext())
            {
                var stored = await check.Orders.AsNoTracking().SingleAsync(x => x.Id == orderId);
                Assert.Equal((1598m, 80.98m, 1517.02m), (stored.GrossAmount, stored.DiscountAmount, stored.NetAmount));
                var package = await check.ShipmentPackages.AsNoTracking().SingleAsync(x => x.Id == packageId);
                Assert.Equal((1598m, 80.98m, 1517.02m), (package.GrossAmount, package.DiscountAmount, package.NetAmount));
                Assert.Equal(1, await check.OrderStatusHistory.CountAsync(x => x.TenantId == tenant.Id));
            }

            // A later status observation without amounts (a webhook, a status list) leaves the known totals alone.
            await SyncAsync(new RemotePackage(packageNumber, null, "Delivered", deliveredAt.AddHours(1), null, null, allocations, IsStatusObservation: true));
            await using (var check = fixture.CreateContext())
            {
                var stored = await check.Orders.AsNoTracking().SingleAsync(x => x.Id == orderId);
                Assert.Equal((1598m, 80.98m, 1517.02m), (stored.GrossAmount, stored.DiscountAmount, stored.NetAmount));
            }
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    // A claim-built order held only the returned line when its Delivered event was recorded; the order read that brings
    // the other line finds the event already recorded and still allocates that line, once, without touching the
    // returned line's allocation.
    [PostgreSqlFact]
    public async Task TrendyolOrderRead_AllocatesALineTheRecordedEventLeftOut()
    {
        var tenant = NewTenant("ty-claim-allocation");
        var connection = NewQuestionConnection(tenant);
        var orderId = Guid.CreateVersion7();
        var packageId = Guid.CreateVersion7();
        var returnedLineId = Guid.CreateVersion7();
        const string externalOrderId = "11400000001";
        const string packageNumber = "4198765432";
        var deliveredAt = DateTimeOffset.FromUnixTimeSeconds(fixture.Now.AddDays(-4).ToUnixTimeSeconds());
        var eventId = PackageIngestionSafety.EventId(packageNumber, deliveredAt);
        var order = NewInvoiceTestOrder(tenant.Id, connection.Id, orderId, externalOrderId, isReturnClaim: true, fixture.Now);
        order.LastRemoteModifiedAt = DateTimeOffset.UnixEpoch;
        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.Orders.Add(order);
            seedDb.OrderLines.Add(new OrderLine { Id = returnedLineId, TenantId = tenant.Id, OrderId = orderId, ExternalLineId = "line-1", Sku = "SKU-1", TitleSnapshot = "Bluz", OrderedQuantity = 1m, ShippedQuantity = 1m, DeliveredQuantity = 1m, UnitPrice = 875m, VatRate = 10m, RawStatus = "Delivered", Version = 1 });
            seedDb.ShipmentPackages.Add(new ShipmentPackage { Id = packageId, TenantId = tenant.Id, ConnectionId = connection.Id, OrderId = orderId, ExternalPackageId = packageNumber, GrossAmount = 875m, NetAmount = 875m, Status = ShipmentPackageStatus.Delivered, RawStatus = "Delivered", StatusOccurredAt = deliveredAt, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 });
            seedDb.PackageLineAllocations.Add(new PackageLineAllocation { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PackageId = packageId, OrderLineId = returnedLineId, AllocatedQuantity = 1m, ShippedQuantity = 1m, DeliveredQuantity = 1m, SourceEventId = eventId });
            seedDb.OrderStatusHistory.Add(new OrderStatusHistory { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = orderId, PackageId = packageId, CanonicalStatus = "DELIVERED", RawStatus = "Delivered", SourceEventId = eventId, OccurredAt = deliveredAt, RecordedAt = fixture.Now });
            await seedDb.SaveChangesAsync();
        }

        async Task SyncAsync()
        {
            var remotePackage = new RemotePackage(packageNumber, null, "Delivered", deliveredAt, null, null,
                [new RemotePackageAllocation("line-1", 1m, 0m, 1m, 1m, 0m), new RemotePackageAllocation("line-2", 1m, 0m, 1m, 1m, 0m)], 1750m, 40m, 1710m);
            var remoteOrder = new RemoteOrder(externalOrderId, externalOrderId, deliveredAt.AddDays(-2), deliveredAt, "TRY", 1750m, 40m, 1710m, """{"customerFirstName":"Test"}""", "{}", "{}",
                [new RemoteOrderLine("line-1", "SKU-1", null, "Bluz", 1m, 855m, 10m, "Delivered"), new RemoteOrderLine("line-2", "SKU-2", null, "Bluz", 1m, 855m, 10m, "Delivered")], [remotePackage], "{}");
            await using var processorDb = fixture.CreateContext();
            var processor = new MarketplaceJobProcessor(
                processorDb,
                null!, null!, null!, null!, new ReadOnlyOrderTestPort(remotePackage, externalOrderId: externalOrderId, directOrderResult: remoteOrder), null!, null!, null!, null!, null!,
                new ConfigurationBuilder().Build(), fixture.TimeProvider);
            var result = await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.OrderSync,
                $$"""{"externalOrderId":"{{externalOrderId}}","full":false,"packageNumber":"{{packageNumber}}"}""", "claim-allocation", CancellationToken.None);
            Assert.True(result.Succeeded, result.ErrorSummary);
        }

        try
        {
            // Read twice: the second read finds the line allocated and adds nothing.
            await SyncAsync();
            await SyncAsync();
            await using var check = fixture.CreateContext();
            var lines = await check.OrderLines.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToListAsync();
            var allocations = await check.PackageLineAllocations.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToListAsync();
            Assert.Equal(2, lines.Count);
            Assert.Equal(2, allocations.Count);
            Assert.All(allocations, allocation => Assert.Equal((packageId, eventId, 1m, 1m, 1m), (allocation.PackageId, allocation.SourceEventId, allocation.AllocatedQuantity, allocation.ShippedQuantity, allocation.DeliveredQuantity)));
            Assert.Single(allocations, allocation => allocation.OrderLineId == returnedLineId);
            Assert.All(lines, line => Assert.Equal((1m, 1m, 0m), (line.ShippedQuantity, line.DeliveredQuantity, line.CancelledQuantity)));
            Assert.Equal(1, await check.OrderStatusHistory.CountAsync(x => x.TenantId == tenant.Id));
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    // The Trendyol order-time correction moves only Trendyol order times back three hours, and the recorded migration
    // (its history row is written with it) changes nothing when its SQL runs again.
    [PostgreSqlFact]
    public async Task CorrectTrendyolOrderTimesMigration_MovesOnlyTrendyolOrderTimesAndRunsOnce()
    {
        var tenant = NewTenant("ty-order-time-correction");
        var trendyol = NewQuestionConnection(tenant);
        var shopify = NewQuestionConnection(tenant);
        shopify.PlatformCode = "SHOPIFY";
        var storedAt = DateTimeOffset.FromUnixTimeSeconds(fixture.Now.AddDays(-1).ToUnixTimeSeconds());
        var trendyolOrder = NewInvoiceTestOrder(tenant.Id, trendyol.Id, Guid.CreateVersion7(), "ty-time-1", isReturnClaim: false, fixture.Now);
        var shopifyOrder = NewInvoiceTestOrder(tenant.Id, shopify.Id, Guid.CreateVersion7(), "sh-time-1", isReturnClaim: false, fixture.Now);
        foreach (var order in new[] { trendyolOrder, shopifyOrder }) { order.OrderedAt = storedAt; order.ShipmentDueAt = storedAt.AddDays(1); order.LastRemoteModifiedAt = storedAt; order.Version = 1; }
        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.AddRange(trendyol, shopify);
            seedDb.Orders.AddRange(trendyolOrder, shopifyOrder);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using (var db = fixture.CreateContext())
            {
                // The correction itself, kept to this test's tenant so the shared database's other rows stay as they are.
                var tenantShift = MarketplaceHub.Infrastructure.Persistence.Migrations.CorrectTrendyolOrderTimes.Shift.TrimEnd().TrimEnd(';') + " AND o.\"TenantId\" = {0}";
                await db.Database.ExecuteSqlRawAsync(tenantShift, tenant.Id);
                // The fixture database is migrated, so the guarded migration SQL finds itself recorded and does nothing.
                foreach (var operation in new MarketplaceHub.Infrastructure.Persistence.Migrations.CorrectTrendyolOrderTimes().UpOperations.OfType<Microsoft.EntityFrameworkCore.Migrations.Operations.SqlOperation>())
                    await db.Database.ExecuteSqlRawAsync(operation.Sql);
            }

            await using var check = fixture.CreateContext();
            var orders = await check.Orders.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToDictionaryAsync(x => x.Id);
            var corrected = orders[trendyolOrder.Id];
            Assert.Equal((storedAt.AddHours(-3), storedAt.AddDays(1), storedAt, 2L), (corrected.OrderedAt, corrected.ShipmentDueAt!.Value, corrected.LastRemoteModifiedAt, corrected.Version));
            var untouched = orders[shopifyOrder.Id];
            Assert.Equal((storedAt, 1L), (untouched.OrderedAt, untouched.Version));
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    // T2-DO1: the collapse keeps the row of the package's current event (not merely the latest one), writes every other
    // row to the audit log, deletes them, does nothing on a second run, and leaves the table fit for the unique
    // (tenant, package, line) index. It runs inside a transaction that drops the index first and is rolled back.
    [PostgreSqlFact]
    public async Task CollapsePackageLineAllocationsMigration_KeepsTheCurrentEventRowOnce()
    {
        var tenant = NewTenant("collapse-allocations");
        var connection = NewQuestionConnection(tenant);
        var orderId = Guid.CreateVersion7();
        var lineId = Guid.CreateVersion7();
        var packageId = Guid.CreateVersion7();
        const string packageNumber = "4300000001";
        var current = DateTimeOffset.FromUnixTimeMilliseconds(fixture.Now.AddHours(-2).ToUnixTimeMilliseconds());
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("DROP INDEX sales.\"IX_package_line_allocations_TenantId_PackageId_OrderLineId\"");
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.Orders.Add(NewInvoiceTestOrder(tenant.Id, connection.Id, orderId, "11700000012", isReturnClaim: false, fixture.Now));
        db.OrderLines.Add(new OrderLine { Id = lineId, TenantId = tenant.Id, OrderId = orderId, ExternalLineId = "line-1", Sku = "SKU-1", TitleSnapshot = "Test ürün", OrderedQuantity = 1m, UnitPrice = 100m, VatRate = 10m, RawStatus = "Shipped", Version = 1 });
        db.ShipmentPackages.Add(new ShipmentPackage { Id = packageId, TenantId = tenant.Id, ConnectionId = connection.Id, OrderId = orderId, ExternalPackageId = packageNumber, GrossAmount = 100m, NetAmount = 100m, Status = ShipmentPackageStatus.Shipped, RawStatus = "Shipped", StatusOccurredAt = current, CreatedAt = current, UpdatedAt = current, Version = 1 });
        PackageLineAllocation Row(string eventId, decimal shipped) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PackageId = packageId, OrderLineId = lineId, AllocatedQuantity = 1m, ShippedQuantity = shipped, SourceEventId = eventId };
        var kept = Row(PackageIngestionSafety.EventId(packageNumber, current), 1m);
        db.PackageLineAllocations.AddRange(Row(PackageIngestionSafety.EventId(packageNumber, current.AddHours(-1)), 0m), kept, Row(PackageIngestionSafety.EventId(packageNumber, current.AddMinutes(30)), 0m), Row("seed", 0m));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        // ExecuteSqlRaw formats its text like string.Format, so the regex quantifiers ({1,18}) are escaped here; the
        // migration itself runs the text as it is (migrationBuilder.Sql does not format).
        var collapse = MarketplaceHub.Infrastructure.Persistence.Migrations.CollapsePackageLineAllocations.Collapse.Replace("{", "{{").Replace("}", "}}");
        for (var run = 0; run < 2; run++)
            await db.Database.ExecuteSqlRawAsync(collapse);

        var left = await db.PackageLineAllocations.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToListAsync();
        Assert.Equal(kept.Id, Assert.Single(left).Id);
        Assert.Equal(3, await db.AuditLogs.CountAsync(x => x.TenantId == tenant.Id && x.CorrelationId == "migration:20261105140159_CollapsePackageLineAllocations"));
        await db.Database.ExecuteSqlRawAsync("CREATE UNIQUE INDEX \"IX_package_line_allocations_TenantId_PackageId_OrderLineId\" ON sales.package_line_allocations (\"TenantId\", \"PackageId\", \"OrderLineId\")");
        await transaction.RollbackAsync();
    }

    // The repair of the lines the recorded event left without an allocation: only a line of a completed Trendyol order
    // with one Delivered package whose allocations carry one event; run twice, it adds each allocation once.
    [PostgreSqlFact]
    public async Task RepairTrendyolClaimBuiltLineAllocationsMigration_AllocatesTheLeftOutLinesOnly()
    {
        var tenant = NewTenant("ty-claim-allocation-repair");
        var trendyol = NewQuestionConnection(tenant);
        var shopify = NewQuestionConnection(tenant);
        shopify.PlatformCode = "SHOPIFY";
        var seenAt = DateTimeOffset.FromUnixTimeSeconds(fixture.Now.AddDays(-4).ToUnixTimeSeconds());
        var missing = new Dictionary<string, Guid>();

        void Seed(AppDbContext db, Guid connectionId, string name, bool isReturnClaim = false, ShipmentPackageStatus status = ShipmentPackageStatus.Delivered, int packages = 1)
        {
            var orderId = Guid.CreateVersion7();
            db.Orders.Add(NewInvoiceTestOrder(tenant.Id, connectionId, orderId, $"{name}-{orderId:N}", isReturnClaim, fixture.Now));
            var allocatedLineId = Guid.CreateVersion7();
            var missingLineId = Guid.CreateVersion7();
            missing[name] = missingLineId;
            db.OrderLines.Add(new OrderLine { Id = allocatedLineId, TenantId = tenant.Id, OrderId = orderId, ExternalLineId = "line-1", Sku = "SKU-1", TitleSnapshot = "Bluz", OrderedQuantity = 1m, ShippedQuantity = 1m, DeliveredQuantity = 1m, UnitPrice = 100m, VatRate = 10m, RawStatus = "Delivered", Version = 1 });
            db.OrderLines.Add(new OrderLine { Id = missingLineId, TenantId = tenant.Id, OrderId = orderId, ExternalLineId = "line-2", Sku = "SKU-2", TitleSnapshot = "Bluz", OrderedQuantity = 2m, UnitPrice = 100m, VatRate = 10m, RawStatus = "Delivered", Version = 1 });
            for (var index = 1; index <= packages; index++)
            {
                var packageId = Guid.CreateVersion7();
                var packageNumber = $"{orderId:N}-{index}";
                db.ShipmentPackages.Add(new ShipmentPackage { Id = packageId, TenantId = tenant.Id, ConnectionId = connectionId, OrderId = orderId, ExternalPackageId = packageNumber, GrossAmount = 300m, NetAmount = 300m, Status = status, RawStatus = status.ToString(), StatusOccurredAt = seenAt, CreatedAt = seenAt, UpdatedAt = seenAt, Version = 1 });
                if (index == 1)
                    db.PackageLineAllocations.Add(new PackageLineAllocation { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PackageId = packageId, OrderLineId = allocatedLineId, AllocatedQuantity = 1m, ShippedQuantity = 1m, DeliveredQuantity = 1m, SourceEventId = PackageIngestionSafety.EventId(packageNumber, seenAt) });
            }
        }

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.AddRange(trendyol, shopify);
            Seed(seedDb, trendyol.Id, "repaired");
            Seed(seedDb, trendyol.Id, "still-claim", isReturnClaim: true);
            Seed(seedDb, trendyol.Id, "shipped", status: ShipmentPackageStatus.Shipped);
            Seed(seedDb, trendyol.Id, "two-packages", packages: 2);
            Seed(seedDb, shopify.Id, "shopify");
            await seedDb.SaveChangesAsync();
        }

        try
        {
            var migration = new MarketplaceHub.Infrastructure.Persistence.Migrations.RepairTrendyolClaimBuiltLineAllocations();
            for (var run = 0; run < 2; run++)
                await using (var db = fixture.CreateContext())
                    foreach (var operation in migration.UpOperations.OfType<Microsoft.EntityFrameworkCore.Migrations.Operations.SqlOperation>())
                        await db.Database.ExecuteSqlRawAsync(operation.Sql);

            await using var check = fixture.CreateContext();
            var lines = await check.OrderLines.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToDictionaryAsync(x => x.Id);
            var allocations = await check.PackageLineAllocations.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToListAsync();
            var repaired = lines[missing["repaired"]];
            Assert.Equal((2m, 2m, 2L), (repaired.ShippedQuantity, repaired.DeliveredQuantity, repaired.Version));
            var added = Assert.Single(allocations, x => x.OrderLineId == repaired.Id);
            var sibling = Assert.Single(allocations, x => x.PackageId == added.PackageId && x.OrderLineId != repaired.Id);
            Assert.Equal((sibling.SourceEventId, 2m, 0m, 2m, 2m, 0m), (added.SourceEventId, added.AllocatedQuantity, added.CancelledQuantity, added.ShippedQuantity, added.DeliveredQuantity, added.ReturnedQuantity));
            foreach (var name in new[] { "still-claim", "shipped", "two-packages", "shopify" })
            {
                var untouched = lines[missing[name]];
                Assert.Equal((0m, 0m, 1L), (untouched.ShippedQuantity, untouched.DeliveredQuantity, untouched.Version));
                Assert.DoesNotContain(allocations, x => x.OrderLineId == untouched.Id);
            }
            // The repair moves no stock.
            Assert.Equal(0, await check.StockLedgerEntries.CountAsync(x => x.TenantId == tenant.Id));
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    // The repair of the orders the claim-built amounts left wrong: only a completed Trendyol order with one package,
    // discount 0, net = gross and lines that carry Trendyol's amount, discount and price takes its lines' totals.
    [PostgreSqlFact]
    public async Task RepairTrendyolClaimBuiltOrderAmountsMigration_TakesTheLineTotalsOfTheClaimBuiltOrdersOnly()
    {
        var tenant = NewTenant("ty-claim-amount-repair");
        var trendyol = NewQuestionConnection(tenant);
        var shopify = NewQuestionConnection(tenant);
        shopify.PlatformCode = "SHOPIFY";
        const string line = """{"amount":799.00,"discount":40.49,"price":758.51}""";
        var repaired = Guid.CreateVersion7();
        var stillClaim = Guid.CreateVersion7();
        var alreadyRight = Guid.CreateVersion7();
        var twoPackages = Guid.CreateVersion7();
        var otherMarketplace = Guid.CreateVersion7();
        var noDiscountField = Guid.CreateVersion7();

        void Seed(AppDbContext db, Guid connectionId, Guid orderId, bool isReturnClaim, decimal gross, decimal discount, decimal net, string snapshot, int packages = 1)
        {
            var order = NewInvoiceTestOrder(tenant.Id, connectionId, orderId, orderId.ToString("N"), isReturnClaim, fixture.Now);
            (order.GrossAmount, order.DiscountAmount, order.NetAmount) = (gross, discount, net);
            db.Orders.Add(order);
            for (var index = 1; index <= 2; index++)
                db.OrderLines.Add(new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = orderId, ExternalLineId = $"line-{index}", Sku = "SKU", TitleSnapshot = "Bluz", OrderedQuantity = 1m, UnitPrice = 758.51m, VatRate = 10m, RawStatus = "Delivered", SourceSnapshotJson = snapshot, Version = 1 });
            for (var index = 1; index <= packages; index++)
                db.ShipmentPackages.Add(new ShipmentPackage { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connectionId, OrderId = orderId, ExternalPackageId = $"{orderId:N}-{index}", GrossAmount = gross, DiscountAmount = discount, NetAmount = net, Status = ShipmentPackageStatus.Delivered, RawStatus = "Delivered", StatusOccurredAt = fixture.Now, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 });
        }

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.AddRange(trendyol, shopify);
            Seed(seedDb, trendyol.Id, repaired, false, 799m, 0m, 799m, line);
            Seed(seedDb, trendyol.Id, stillClaim, true, 799m, 0m, 799m, line);
            Seed(seedDb, trendyol.Id, alreadyRight, false, 1598m, 80.98m, 1517.02m, line);
            Seed(seedDb, trendyol.Id, twoPackages, false, 799m, 0m, 799m, line, packages: 2);
            Seed(seedDb, shopify.Id, otherMarketplace, false, 799m, 0m, 799m, line);
            Seed(seedDb, trendyol.Id, noDiscountField, false, 799m, 0m, 799m, """{"amount":799.00,"price":758.51}""");
            await seedDb.SaveChangesAsync();
        }

        try
        {
            var migration = new MarketplaceHub.Infrastructure.Persistence.Migrations.RepairTrendyolClaimBuiltOrderAmounts();
            for (var run = 0; run < 2; run++)
                await using (var db = fixture.CreateContext())
                    foreach (var operation in migration.UpOperations.OfType<Microsoft.EntityFrameworkCore.Migrations.Operations.SqlOperation>())
                        await db.Database.ExecuteSqlRawAsync(operation.Sql);

            await using var check = fixture.CreateContext();
            var orders = await check.Orders.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToDictionaryAsync(x => x.Id);
            var packages = await check.ShipmentPackages.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToListAsync();
            // Repaired once: the second run finds discount above 0 and changes nothing.
            Assert.Equal((1598m, 80.98m, 1517.02m, 2L), (orders[repaired].GrossAmount, orders[repaired].DiscountAmount, orders[repaired].NetAmount, orders[repaired].Version));
            var package = Assert.Single(packages, x => x.OrderId == repaired);
            Assert.Equal((1598m, 80.98m, 1517.02m, 2L), (package.GrossAmount, package.DiscountAmount, package.NetAmount, package.Version));
            foreach (var untouched in new[] { stillClaim, twoPackages, otherMarketplace, noDiscountField })
            {
                Assert.Equal((799m, 0m, 799m, 1L), (orders[untouched].GrossAmount, orders[untouched].DiscountAmount, orders[untouched].NetAmount, orders[untouched].Version));
                Assert.All(packages.Where(x => x.OrderId == untouched), x => Assert.Equal((799m, 0m, 1L), (x.GrossAmount, x.DiscountAmount, x.Version)));
            }
            Assert.Equal((1598m, 80.98m, 1L), (orders[alreadyRight].GrossAmount, orders[alreadyRight].DiscountAmount, orders[alreadyRight].Version));
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    // A package as the reads since 24 October left it: the status stored at seenAt, the allocations and the status row
    // under the event the read named (eventAt), the line not projected.
    private static void SeedUnprojectedPackage(AppDbContext db, Guid tenantId, Guid connectionId, string externalOrderId, string packageNumber, Guid lineId, string rawStatus, ShipmentPackageStatus status, DateTimeOffset orderedAt, DateTimeOffset seenAt, DateTimeOffset eventAt, RemotePackageAllocation allocation)
    {
        var orderId = Guid.CreateVersion7();
        var packageId = Guid.CreateVersion7();
        var order = NewInvoiceTestOrder(tenantId, connectionId, orderId, externalOrderId, isReturnClaim: false, seenAt);
        order.OrderedAt = orderedAt;
        order.LastRemoteModifiedAt = eventAt;
        db.Orders.Add(order);
        db.OrderLines.Add(new OrderLine { Id = lineId, TenantId = tenantId, OrderId = orderId, ExternalLineId = "line-1", Sku = "SKU-1", TitleSnapshot = "Test ürün", OrderedQuantity = 1m, UnitPrice = 100m, VatRate = 10m, RawStatus = rawStatus, Version = 1 });
        db.ShipmentPackages.Add(new ShipmentPackage { Id = packageId, TenantId = tenantId, ConnectionId = connectionId, OrderId = orderId, ExternalPackageId = packageNumber, GrossAmount = 100m, NetAmount = 100m, Status = status, RawStatus = rawStatus, StatusOccurredAt = seenAt, CreatedAt = seenAt, UpdatedAt = seenAt, Version = 1 });
        db.PackageLineAllocations.Add(new PackageLineAllocation { Id = Guid.CreateVersion7(), TenantId = tenantId, PackageId = packageId, OrderLineId = lineId, AllocatedQuantity = allocation.AllocatedQuantity, CancelledQuantity = allocation.CancelledQuantity, ShippedQuantity = allocation.ShippedQuantity, DeliveredQuantity = allocation.DeliveredQuantity, SourceEventId = PackageIngestionSafety.EventId(packageNumber, eventAt) });
        db.OrderStatusHistory.Add(new OrderStatusHistory { Id = Guid.CreateVersion7(), TenantId = tenantId, OrderId = orderId, PackageId = packageId, CanonicalStatus = status.ToString().ToUpperInvariant(), RawStatus = rawStatus, SourceEventId = PackageIngestionSafety.EventId(packageNumber, eventAt), OccurredAt = seenAt, RecordedAt = seenAt });
    }

    [PostgreSqlFact]
    public async Task JobsTrigger_NotifiesListenersWhenAJobBecomesRunnable()
    {
        var tenant = NewTenant("job-notify");
        var job = NewJob(tenant.Id);
        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.Add(tenant);
            await setup.SaveChangesAsync();
        }

        try
        {
            await using var listenerDb = fixture.CreateContext();
            var listener = (Npgsql.NpgsqlConnection)listenerDb.Database.GetDbConnection();
            await listener.OpenAsync();
            var notifications = 0;
            listener.Notification += (_, args) => { if (args.Channel == IntegrationJobNotifications.Channel) notifications++; };
            await using (var listen = new Npgsql.NpgsqlCommand($"LISTEN {IntegrationJobNotifications.Channel}", listener))
                await listen.ExecuteNonQueryAsync();

            await using (var writer = fixture.CreateContext())
            {
                writer.IntegrationJobs.Add(job);
                await writer.SaveChangesAsync();
            }

            Assert.True(await listener.WaitAsync(TimeSpan.FromSeconds(5)));
            // Other test classes may insert jobs concurrently, so at least one notification is expected.
            Assert.True(notifications >= 1);
        }
        finally
        {
            await DeleteJobAndTenantAsync(job.Id, tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task JobLease_SkipsAConnectionLockGroupThatHitAQuotaUntilItsBackoffEnds()
    {
        await ClearLeasableJobsLeftByOtherTestsAsync();
        var tenant = NewTenant("lease-quota-backoff");
        var connectionId = Guid.CreateVersion7();
        var limitedRead = NewJob(tenant.Id);
        limitedRead.JobType = MarketplaceJobTypes.OrderSync; limitedRead.Stamped();
        limitedRead.ConnectionId = connectionId;
        limitedRead.Priority = 0;
        var sameGroupRead = NewJob(tenant.Id);
        sameGroupRead.JobType = MarketplaceJobTypes.OrderStatusSync; sameGroupRead.Stamped();
        sameGroupRead.ConnectionId = connectionId;
        sameGroupRead.Priority = 1;
        var otherGroup = NewJob(tenant.Id);
        otherGroup.JobType = MarketplaceJobTypes.ReturnSync; otherGroup.Stamped();
        otherGroup.ConnectionId = connectionId;
        otherGroup.Priority = 2;

        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.Add(tenant);
            setup.IntegrationJobs.AddRange(limitedRead, sameGroupRead, otherGroup);
            await setup.SaveChangesAsync();
        }

        var jobIds = new[] { limitedRead.Id, sameGroupRead.Id, otherGroup.Id };
        try
        {
            await using var db = fixture.CreateContext();
            var leaseService = JobLeases.For(db, fixture.TokenHasher, fixture.TimeProvider);
            var first = await leaseService.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None);
            Assert.Equal(limitedRead.Id, first?.Id);

            var quota = JobExecutionResult.FromAdapterError(new AdapterError(AdapterErrorClass.RateLimit, "REMOTE_RATE_LIMITED", "Platform hız sınırı yanıtı verdi.", 429, TimeSpan.FromMinutes(2), null));
            Assert.True(await leaseService.CompleteAsync(first!.Id, first.LeaseToken, quota, CancellationToken.None));

            // The orders group of this connection is backing off; the returns group is not.
            var second = await leaseService.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None);
            var third = await leaseService.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None);
            Assert.Equal(otherGroup.Id, second?.Id);
            Assert.Null(third);

            await using var verification = fixture.CreateContext();
            var limited = await verification.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == limitedRead.Id);
            Assert.Equal(0, limited.AttemptCount);
            Assert.Equal(JobStatus.RetryScheduled, limited.Status);
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.connection_backoffs WHERE \"ConnectionId\" = {connectionId}");
            await cleanup.IntegrationOutboxEvents.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.JobAttempts.Where(x => jobIds.Contains(x.JobId)).ExecuteDeleteAsync();
            await cleanup.IntegrationJobs.Where(x => jobIds.Contains(x.Id)).ExecuteDeleteAsync();
            await cleanup.Tenants.Where(x => x.Id == tenant.Id).ExecuteDeleteAsync();
        }
    }

    [PostgreSqlFact]
    public async Task JobLease_PrefersTheTenantWithFewerRunningJobsWithinOnePriority()
    {
        await ClearLeasableJobsLeftByOtherTestsAsync();
        var busyTenant = NewTenant("lease-fair-busy");
        var quietTenant = NewTenant("lease-fair-quiet");
        var running = NewJob(busyTenant.Id);
        running.Status = JobStatus.Leased;
        running.AttemptCount = 1;
        running.LeaseTokenHash = "running-lease";
        running.LeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2);
        var busyQueued = NewJob(busyTenant.Id);
        var quietQueued = NewJob(quietTenant.Id);
        // The busy tenant's job is older; without fairness it would be leased first.
        quietQueued.AvailableAt = busyQueued.AvailableAt.AddSeconds(5);
        quietQueued.CreatedAt = busyQueued.CreatedAt.AddSeconds(5);
        // A higher-priority job still wins regardless of fairness.
        var urgentBusy = NewJob(busyTenant.Id);
        urgentBusy.Priority = 0;

        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.AddRange(busyTenant, quietTenant);
            setup.IntegrationJobs.AddRange(running, busyQueued, quietQueued, urgentBusy);
            await setup.SaveChangesAsync();
        }

        var jobIds = new[] { running.Id, busyQueued.Id, quietQueued.Id, urgentBusy.Id };
        try
        {
            await using var db = fixture.CreateContext();
            var leaseService = JobLeases.For(db, fixture.TokenHasher, fixture.TimeProvider);

            var first = await leaseService.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None);
            var second = await leaseService.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None);
            var third = await leaseService.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None);

            Assert.Equal(urgentBusy.Id, first?.Id);
            Assert.Equal(quietQueued.Id, second?.Id);
            Assert.Equal(busyQueued.Id, third?.Id);
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.JobAttempts.Where(x => jobIds.Contains(x.JobId)).ExecuteDeleteAsync();
            await cleanup.IntegrationJobs.Where(x => jobIds.Contains(x.Id)).ExecuteDeleteAsync();
            await cleanup.IntegrationOutboxEvents.Where(x => x.TenantId == busyTenant.Id || x.TenantId == quietTenant.Id).ExecuteDeleteAsync();
            await cleanup.Tenants.Where(x => x.Id == busyTenant.Id || x.Id == quietTenant.Id).ExecuteDeleteAsync();
        }
    }

    [PostgreSqlFact]
    public async Task JobLease_KeepsFairnessWhenOneTenantQueuedMoreOlderJobsThanTheCandidateLimit()
    {
        await ClearLeasableJobsLeftByOtherTestsAsync();
        var busyTenant = NewTenant("lease-fair-flood");
        var quietTenant = NewTenant("lease-fair-flood-quiet");
        var running = NewJob(busyTenant.Id);
        running.Status = JobStatus.Leased;
        running.AttemptCount = 1;
        running.LeaseTokenHash = "running-lease";
        running.LeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2);
        // The busy tenant's queued jobs are all older than the quiet tenant's one and outnumber the candidate list.
        var flood = Enumerable.Range(0, JobLeaseService.CandidateLimit + 10).Select(index =>
        {
            var job = NewJob(busyTenant.Id);
            job.AvailableAt = job.AvailableAt.AddSeconds(-600 + index);
            job.CreatedAt = job.CreatedAt.AddSeconds(-600 + index);
            return job;
        }).ToList();
        var quietQueued = NewJob(quietTenant.Id);

        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.AddRange(busyTenant, quietTenant);
            setup.IntegrationJobs.Add(running);
            setup.IntegrationJobs.AddRange(flood);
            setup.IntegrationJobs.Add(quietQueued);
            await setup.SaveChangesAsync();
        }

        var jobIds = flood.Select(job => job.Id).Append(running.Id).Append(quietQueued.Id).ToArray();
        try
        {
            await using var db = fixture.CreateContext();
            var leaseService = JobLeases.For(db, fixture.TokenHasher, fixture.TimeProvider);

            var first = await leaseService.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None);

            Assert.Equal(quietQueued.Id, first?.Id);
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.JobAttempts.Where(x => jobIds.Contains(x.JobId)).ExecuteDeleteAsync();
            await cleanup.IntegrationJobs.Where(x => jobIds.Contains(x.Id)).ExecuteDeleteAsync();
            await cleanup.IntegrationOutboxEvents.Where(x => x.TenantId == busyTenant.Id || x.TenantId == quietTenant.Id).ExecuteDeleteAsync();
            await cleanup.Tenants.Where(x => x.Id == busyTenant.Id || x.Id == quietTenant.Id).ExecuteDeleteAsync();
        }
    }

    [PostgreSqlFact]
    public async Task JobLease_HepsiburadaStatusLaneSkipsOtherMarketplaceJobs()
    {
        var tenant = NewTenant("lease-hepsiburada-status-lane");
        var unrelatedJob = NewJob(tenant.Id);
        unrelatedJob.JobType = MarketplaceJobTypes.OrderStatusSync; unrelatedJob.Stamped();
        unrelatedJob.Priority = 0;
        var hepsiburadaLifecycle = NewJob(tenant.Id);
        hepsiburadaLifecycle.JobType = MarketplaceJobTypes.HepsiburadaOrderStatusSync; hepsiburadaLifecycle.Stamped();
        hepsiburadaLifecycle.Priority = 0;
        hepsiburadaLifecycle.CreatedAt = unrelatedJob.CreatedAt.AddSeconds(1);
        hepsiburadaLifecycle.AvailableAt = unrelatedJob.AvailableAt.AddSeconds(1);

        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.Add(tenant);
            setup.IntegrationJobs.AddRange(unrelatedJob, hepsiburadaLifecycle);
            await setup.SaveChangesAsync();
        }

        try
        {
            await using var db = fixture.CreateContext();
            var leaseService = JobLeases.For(db, fixture.TokenHasher, fixture.TimeProvider);
            var lease = await leaseService.TryLeaseAsync(
                TimeSpan.FromMinutes(2),
                2,
                null,
                CancellationToken.None,
                MarketplaceJobTypes.HepsiburadaOrderStatusSync);

            Assert.Equal(hepsiburadaLifecycle.Id, lease?.Id);
            await using var verification = fixture.CreateContext();
            Assert.Equal(JobStatus.Pending, (await verification.IntegrationJobs.SingleAsync(x => x.Id == unrelatedJob.Id)).Status);
        }
        finally
        {
            var jobIds = new[] { unrelatedJob.Id, hepsiburadaLifecycle.Id };
            await using var cleanup = fixture.CreateContext();
            await cleanup.IntegrationJobs.Where(x => jobIds.Contains(x.Id)).ExecuteDeleteAsync();
            await cleanup.IntegrationOutboxEvents.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.Tenants.Where(x => x.Id == tenant.Id).ExecuteDeleteAsync();
        }
    }

    [PostgreSqlFact]
    public async Task ApiIdempotencyKey_IsScopedToTenant_ButDuplicateWithinTenantIsRejected()
    {
        var firstTenant = NewTenant("idempotency-a");
        var secondTenant = NewTenant("idempotency-b");
        const string route = "/api/v1/catalog/products";
        const string key = "same-idempotency-key";

        await using var db = fixture.CreateContext();
        try
        {
            db.Tenants.AddRange(firstTenant, secondTenant);
            db.ApiIdempotencyRecords.AddRange(
                NewIdempotencyRecord(firstTenant.Id, route, key),
                NewIdempotencyRecord(secondTenant.Id, route, key));
            await db.SaveChangesAsync();

            db.ChangeTracker.Clear();
            db.ApiIdempotencyRecords.Add(NewIdempotencyRecord(firstTenant.Id, route, key));
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }
        finally
        {
            await DeleteIdempotencyRecordsAndTenantsAsync(firstTenant.Id, secondTenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task IdempotencyMiddleware_ReplaysCompletedResponseFromPostgreSql()
    {
        var tenant = NewTenant("middleware-replay");
        const string path = "/api/v1/catalog/products";
        const string key = "middleware-replay-key";
        const string requestBody = "{}";
        const string responseBody = "{\"id\":\"replayed\"}";

        await using var db = fixture.CreateContext();
        try
        {
            db.Tenants.Add(tenant);
            var record = NewIdempotencyRecord(tenant.Id, path, IdempotencyRequestDigest.StoredKey(Guid.Empty, key));
            record.RequestHash = ComputeRequestHash("POST", path, string.Empty, requestBody);
            record.State = "COMPLETED";
            record.ResponseStatus = StatusCodes.Status201Created;
            record.ResponseBody = responseBody;
            db.ApiIdempotencyRecords.Add(record);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var context = NewIdempotencyHttpContext(path, key, requestBody);
            var nextCalled = false;
            var middleware = new IdempotencyMiddleware(_ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            });

            await middleware.InvokeAsync(context, db, new FixedTenantContextAccessor(tenant.Id), fixture.TimeProvider, IdempotencyTestHasher, IdempotencyAnswerMask.None);

            Assert.False(nextCalled);
            Assert.Equal(StatusCodes.Status201Created, context.Response.StatusCode);
            Assert.Equal("true", context.Response.Headers["Idempotency-Replayed"].ToString());
            context.Response.Body.Position = 0;
            using var reader = new StreamReader(context.Response.Body, Encoding.UTF8, leaveOpen: true);
            Assert.Equal(responseBody, await reader.ReadToEndAsync());
        }
        finally
        {
            await DeleteIdempotencyRecordsAndTenantsAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task IdempotencyMiddleware_SavesOnlyTheKeyAfterARefusal()
    {
        var tenant = NewTenant("middleware-refusal");
        const string path = "/api/v1/products/transfer/apply";
        const string key = "middleware-refusal-key";

        await using var db = fixture.CreateContext();
        try
        {
            db.Tenants.Add(tenant);
            await db.SaveChangesAsync();

            // The endpoint changes a tracked entity, then refuses without saving it.
            var context = NewIdempotencyHttpContext(path, key, "{}");
            var middleware = new IdempotencyMiddleware(http =>
            {
                tenant.DisplayName = "half applied";
                http.Response.StatusCode = StatusCodes.Status409Conflict;
                return Task.CompletedTask;
            });
            await middleware.InvokeAsync(context, db, new FixedTenantContextAccessor(tenant.Id), fixture.TimeProvider, IdempotencyTestHasher, IdempotencyAnswerMask.None);

            await using var check = fixture.CreateContext();
            Assert.NotEqual("half applied", (await check.Tenants.AsNoTracking().SingleAsync(x => x.Id == tenant.Id)).DisplayName);
            var stored = await check.ApiIdempotencyRecords.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.RouteTemplate == path);
            Assert.Equal(("COMPLETED", (int?)StatusCodes.Status409Conflict), (stored.State, stored.ResponseStatus));
        }
        finally
        {
            await DeleteIdempotencyRecordsAndTenantsAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task IdempotencyMiddleware_PersistsUnknownAfterEndpointFailure()
    {
        var tenant = NewTenant("middleware-unknown");
        const string path = "/api/v1/catalog/products";
        const string key = "middleware-unknown-key";

        await using var db = fixture.CreateContext();
        try
        {
            db.Tenants.Add(tenant);
            await db.SaveChangesAsync();

            var context = NewIdempotencyHttpContext(path, key, "{\"title\":\"test\"}");
            var middleware = new IdempotencyMiddleware(_ => throw new InvalidOperationException("simulated endpoint failure"));

            await Assert.ThrowsAsync<InvalidOperationException>(() => middleware.InvokeAsync(
                context,
                db,
                new FixedTenantContextAccessor(tenant.Id),
                fixture.TimeProvider,
                IdempotencyTestHasher,
                IdempotencyAnswerMask.None));

            db.ChangeTracker.Clear();
            var persisted = await db.ApiIdempotencyRecords.SingleAsync(x => x.TenantId == tenant.Id && x.RouteTemplate == path && x.IdempotencyKey == IdempotencyRequestDigest.StoredKey(Guid.Empty, key));
            Assert.Equal("UNKNOWN", persisted.State);
            Assert.Null(persisted.ResponseStatus);
            Assert.Null(persisted.ResponseBody);
            Assert.True(persisted.ExpiresAt > fixture.Now.AddDays(6));
        }
        finally
        {
            await DeleteIdempotencyRecordsAndTenantsAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task AnswerAsync_ReconcilesMatchingRemoteMerchantMessageWithoutSendingAnotherAnswer()
    {
        var tenant = NewTenant("question-answer-reconciled");
        var connection = NewQuestionConnection(tenant);
        var question = NewUncertainQuestion(tenant.Id, connection.Id, fixture.Now);
        var remote = NewRemoteQuestion("WAITING_FOR_ANSWER", [new("Merchant", "Önceki cevap", fixture.Now)], fixture.Now);
        var port = new FixedQuestionPort(remote);

        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.MarketplaceQuestions.Add(question);
        await db.SaveChangesAsync();

        var service = new MarketplaceQuestionService(db, port, new SteppingTimeProvider(fixture.Now), NullLogger<MarketplaceQuestionService>.Instance);
        var result = await service.AnswerAsync(tenant.Id, Guid.CreateVersion7(), question.Id, question.Version, "yeni cevap metni", Guid.NewGuid().ToString("N"), "question-answer-reconciled", CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("QUESTION_ANSWER_RECONCILED", result.Error?.Code);
        Assert.Equal(0, port.AnswerCalls);
        Assert.Equal("SUBMITTED", question.AnswerSubmissionStatus);
        Assert.Equal("ANSWER_SUBMITTED", question.Status);
        Assert.Null(question.PendingAnswerText);
    }

    [PostgreSqlFact]
    public async Task AnswerAsync_ReleasesASubmissionTheMarketplaceRejectedAndAcceptsANewAnswer()
    {
        var tenant = NewTenant("question-answer-rejected");
        var connection = NewQuestionConnection(tenant);
        var question = NewUncertainQuestion(tenant.Id, connection.Id, fixture.Now);
        question.AnswerSubmissionStatus = "SUBMITTED";
        var remote = NewRemoteQuestion("REJECTED", [new("Merchant", "Önceki cevap", fixture.Now, "Uygunsuz içerik")], fixture.Now);
        var port = new FixedQuestionPort(remote);

        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.MarketplaceQuestions.Add(question);
        await db.SaveChangesAsync();

        var service = new MarketplaceQuestionService(db, port, new SteppingTimeProvider(fixture.Now), NullLogger<MarketplaceQuestionService>.Instance);
        var first = await service.AnswerAsync(tenant.Id, Guid.CreateVersion7(), question.Id, question.Version, "yeni cevap metni", Guid.NewGuid().ToString("N"), "question-answer-rejected-1", CancellationToken.None);

        Assert.Equal("QUESTION_ANSWER_REJECTED", first.Error?.Code);
        Assert.Equal("REJECTED", question.AnswerSubmissionStatus);
        Assert.Equal("REJECTED", question.Status);
        Assert.Null(question.PendingAnswerText);

        var second = await service.AnswerAsync(tenant.Id, Guid.CreateVersion7(), question.Id, question.Version, "Düzeltilmiş yeni cevap metni", Guid.NewGuid().ToString("N"), "question-answer-rejected-2", CancellationToken.None);

        Assert.Null(second.Error);
        Assert.Equal(1, port.AnswerCalls);
        Assert.Equal("SUBMITTED", question.AnswerSubmissionStatus);
    }

    [PostgreSqlFact]
    public async Task AnswerAsync_LeavesUncertainSubmissionBlockedWhenRemoteHasNoMatchingMerchantMessage()
    {
        var tenant = NewTenant("question-answer-unresolved");
        var connection = NewQuestionConnection(tenant);
        var question = NewUncertainQuestion(tenant.Id, connection.Id, fixture.Now);
        var remote = NewRemoteQuestion("WAITING_FOR_ANSWER", [new("Customer", "Önceki cevap", fixture.Now)], fixture.Now);
        var port = new FixedQuestionPort(remote);

        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.MarketplaceQuestions.Add(question);
        await db.SaveChangesAsync();

        var service = new MarketplaceQuestionService(db, port, new SteppingTimeProvider(fixture.Now), NullLogger<MarketplaceQuestionService>.Instance);
        var result = await service.AnswerAsync(tenant.Id, Guid.CreateVersion7(), question.Id, question.Version, "başka cevap", Guid.NewGuid().ToString("N"), "question-answer-unresolved", CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("QUESTION_ANSWER_RESULT_UNKNOWN", result.Error?.Code);
        Assert.Equal(0, port.AnswerCalls);
        Assert.Equal("UNKNOWN", question.AnswerSubmissionStatus);
        Assert.Equal("ANSWER_SUBMITTED", question.Status);
        Assert.Equal("Önceki cevap", question.PendingAnswerText);
    }

    [PostgreSqlFact]
    public async Task SyncConnectionAsync_ReconcilesOldUncertainSubmissionByQuestionDetailRead()
    {
        var tenant = NewTenant("question-answer-sync-reconcile");
        var connection = NewQuestionConnection(tenant);
        var question = NewUncertainQuestion(tenant.Id, connection.Id, fixture.Now);
        var remote = NewRemoteQuestion("WAITING_FOR_ANSWER", [new("Merchant", "Önceki cevap", fixture.Now)], fixture.Now);
        var port = new FixedQuestionPort(remote);

        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.MarketplaceQuestions.Add(question);
        db.MarketplaceQuestionSyncStates.Add(new MarketplaceQuestionSyncState
        {
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            HistoryImported = true,
            HistoryStartedAt = fixture.Now.AddYears(-1),
            ProgressStatus = "IDLE",
            LastSuccessAt = fixture.Now.AddMinutes(-1),
            Version = 1
        });
        await db.SaveChangesAsync();

        var service = new MarketplaceQuestionService(db, port, new SteppingTimeProvider(fixture.Now), NullLogger<MarketplaceQuestionService>.Instance);
        var sync = await service.SyncConnectionAsync(tenant.Id, connection.Id, null, CancellationToken.None);

        Assert.Null(sync.Error);
        Assert.Equal(1, port.DetailCalls);
        Assert.Equal(0, port.AnswerCalls);
        Assert.Equal("SUBMITTED", question.AnswerSubmissionStatus);
        Assert.Equal("ANSWER_SUBMITTED", question.Status);
        Assert.Null(question.PendingAnswerText);
    }

    [PostgreSqlFact]
    public async Task SyncConnectionAsync_ReopensAnAnswerThatStillDidNotArriveAfterTwentyMinutes()
    {
        var tenant = NewTenant("q-nd");
        var connection = NewQuestionConnection(tenant);
        var question = NewUncertainQuestion(tenant.Id, connection.Id, fixture.Now);
        question.AnswerSubmissionKey = QuestionAnswerSubmission.Stamp(Guid.NewGuid().ToString("N"), fixture.Now.AddMinutes(-25));
        var port = new FixedQuestionPort(NewRemoteQuestion("WAITING_FOR_ANSWER", [], fixture.Now));

        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.MarketplaceQuestions.Add(question);
        db.MarketplaceQuestionSyncStates.Add(new MarketplaceQuestionSyncState { TenantId = tenant.Id, ConnectionId = connection.Id, HistoryImported = true, HistoryStartedAt = fixture.Now.AddYears(-1), ProgressStatus = "IDLE", LastSuccessAt = fixture.Now.AddMinutes(-1), Version = 1 });
        await db.SaveChangesAsync();

        var service = new MarketplaceQuestionService(db, port, new SteppingTimeProvider(fixture.Now), NullLogger<MarketplaceQuestionService>.Instance);
        var sync = await service.SyncConnectionAsync(tenant.Id, connection.Id, null, CancellationToken.None);

        Assert.Null(sync.Error);
        Assert.Equal(0, port.AnswerCalls);
        Assert.Equal("NOT_DELIVERED", question.AnswerSubmissionStatus);
        Assert.Equal("WAITING_FOR_ANSWER", question.Status);
        Assert.Equal("Önceki cevap", question.PendingAnswerText);
        var view = await service.GetAsync(tenant.Id, question.Id, CancellationToken.None);
        Assert.Equal("Önceki cevap", view!.PendingAnswerText);
    }

    // O18: an answer counted as not delivered that shows up on the marketplace later is settled, not sent again.
    [PostgreSqlFact]
    public async Task AnswerAsync_SettlesANotDeliveredAnswerThatTheMarketplaceShowsInsteadOfSendingItAgain()
    {
        var tenant = NewTenant("q-nd-late");
        var connection = NewQuestionConnection(tenant);
        var question = NewUncertainQuestion(tenant.Id, connection.Id, fixture.Now);
        question.AnswerSubmissionKey = QuestionAnswerSubmission.Stamp(Guid.NewGuid().ToString("N"), fixture.Now.AddMinutes(-40));
        question.AnswerSubmissionStatus = "NOT_DELIVERED";
        question.Status = "WAITING_FOR_ANSWER";
        var port = new FixedQuestionPort(NewRemoteQuestion("WAITING_FOR_ANSWER", [new("Merchant", "Önceki cevap", fixture.Now.AddMinutes(-30))], fixture.Now));

        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.MarketplaceQuestions.Add(question);
        await db.SaveChangesAsync();

        var service = new MarketplaceQuestionService(db, port, new SteppingTimeProvider(fixture.Now), NullLogger<MarketplaceQuestionService>.Instance);
        var result = await service.AnswerAsync(tenant.Id, Guid.CreateVersion7(), question.Id, question.Version, "Önceki cevap", Guid.NewGuid().ToString("N"), "question-answer-late", CancellationToken.None);

        Assert.Equal("QUESTION_ANSWER_RECONCILED", result.Error?.Code);
        Assert.Equal(0, port.AnswerCalls);
        Assert.Equal("SUBMITTED", question.AnswerSubmissionStatus);
        Assert.Null(question.PendingAnswerText);
        // The panel no longer offers the draft for a resend.
        var view = await service.GetAsync(tenant.Id, question.Id, CancellationToken.None);
        Assert.Null(view!.PendingAnswerText);
        Assert.Equal("SUBMITTED", view.AnswerSubmissionStatus);
    }

    [PostgreSqlFact]
    public async Task InvoiceReconciliation_RunsBesideAnOrderJobWithoutVersionWritesAndSkipsOnlyThePartialOrder()
    {
        var tenant = NewTenant("invoice-return-lock-fairness");
        var connection = NewQuestionConnection(tenant);
        connection.PlatformCode = "TRENDYOL";
        var partialOrderId = Guid.Parse("0199a5a1-1c00-7000-8000-000000000001");
        var regularOrderId = Guid.Parse("0199a5a1-1c00-7000-8000-000000000002");
        var partialPackageId = Guid.CreateVersion7();
        var regularPackageId = Guid.CreateVersion7();
        var partialOrder = NewInvoiceTestOrder(tenant.Id, connection.Id, partialOrderId, "partial-order", isReturnClaim: true, fixture.Now);
        var regularOrder = NewInvoiceTestOrder(tenant.Id, connection.Id, regularOrderId, "regular-order", isReturnClaim: false, fixture.Now);
        var partialPackage = NewInvoiceTestPackage(tenant.Id, connection.Id, partialOrderId, partialPackageId, "partial-package", fixture.Now);
        var regularPackage = NewInvoiceTestPackage(tenant.Id, connection.Id, regularOrderId, regularPackageId, "regular-package", fixture.Now);
        var orderPort = new ReadOnlyOrderTestPort(new RemotePackage(
            "regular-package", null, "Delivered", fixture.Now, null, null, [],
            GrossAmount: 100m, NetAmount: 100m,
            Invoice: new RemotePackageInvoiceObservation("NotInvoiced", null, null, fixture.Now)));

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.Orders.AddRange(partialOrder, regularOrder);
            seedDb.ShipmentPackages.AddRange(partialPackage, regularPackage);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using var blockingDb = fixture.CreateContext();
            await using var orderLock = await MarketplaceSyncExecutionLock.TryAcquireAsync(
                blockingDb, connection.Id, MarketplaceJobTypes.OrderSync, CancellationToken.None);
            Assert.NotNull(orderLock);

            await using var processorDb = fixture.CreateContext();
            var processor = new MarketplaceJobProcessor(
                processorDb,
                null!, null!, null!, null!, orderPort, null!, null!, null!, null!, null!,
                new ConfigurationBuilder().Build(), fixture.TimeProvider);
            var result = await processor.ProcessAsync(
                tenant.Id,
                connection.Id,
                MarketplaceJobTypes.OrderInvoiceReconciliation,
                "{}",
                "invoice-return-lock-fairness",
                CancellationToken.None);

            // The invoice check has its own "order-invoices" lock (audit 2026-10-20 G14) and writes only invoice
            // columns without a version check, so it runs while an order job holds the "orders" lock. Only the
            // partial return-claim order, whose completion is a full versioned order write, waits for that lock.
            Assert.True(result.Succeeded, result.ErrorSummary);
            Assert.Equal(0, orderPort.OrderReadCalls);

            var persistedPackages = await processorDb.ShipmentPackages.AsNoTracking()
                .Where(package => package.TenantId == tenant.Id && package.ConnectionId == connection.Id)
                .ToDictionaryAsync(package => package.ExternalPackageId);
            Assert.Equal(MarketplaceInvoiceStatus.Unknown, persistedPackages["partial-package"].MarketplaceInvoiceStatus);
            Assert.Equal(MarketplaceInvoiceStatus.NotInvoiced, persistedPackages["regular-package"].MarketplaceInvoiceStatus);
            // Version-free: an order read that loaded the package before this write still saves.
            Assert.Equal(1, persistedPackages["regular-package"].Version);
            Assert.True(await processorDb.OperationalIssues.AsNoTracking().AnyAsync(issue => issue.TenantId == tenant.Id && issue.Code == "RETURN_ORDER_HYDRATION_BUSY"));
            Assert.True(await processorDb.IntegrationOutboxEvents.AsNoTracking().AnyAsync(item => item.TenantId == tenant.Id && item.AggregateId == regularPackageId && item.ResourceType == "orders"));
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    // A claim-built order (an SA micro-export order outside the order API window) that the hydration cannot read: the
    // invoice package read fills its customer and address and names its storefront, but the order keeps its RETURN_CLAIM
    // mark, so it is not taken for a complete domestic order (once the mark went with no storefront, and the report counted
    // it in Istanbul).
    [PostgreSqlTheory]
    [InlineData("""{"orderCountryCode":"SA"}""", null, "SA")]
    [InlineData("{}", "AE", "AE")]
    [InlineData("{}", null, null)]
    public async Task InvoiceReconciliation_CarriesTheStorefrontOfAClaimBuiltOrderAndKeepsItsMark(string packageJson, string? readStorefront, string? expectedStorefront)
    {
        var tenant = NewTenant("invoice-claim-storefront");
        var connection = NewQuestionConnection(tenant);
        connection.PlatformCode = "TRENDYOL";
        var orderId = Guid.CreateVersion7();
        var order = NewInvoiceTestOrder(tenant.Id, connection.Id, orderId, "claim-order", isReturnClaim: true, fixture.Now);
        var package = NewInvoiceTestPackage(tenant.Id, connection.Id, orderId, Guid.CreateVersion7(), "claim-package", fixture.Now);
        var remotePackage = new RemotePackage("claim-package", null, "Delivered", fixture.Now, null, null, [],
            GrossAmount: 100m, NetAmount: 100m, Invoice: new RemotePackageInvoiceObservation("NotInvoiced", null, null, fixture.Now));
        var snapshot = new RemoteOrder("claim-order", "claim-order", fixture.Now.AddDays(-1), fixture.Now.AddDays(-1), "TRY", 100m, 0m, 100m,
            """{"customerFirstName":"Ada"}""", """{"city":"İstanbul","district":"Esenyurt"}""", "{}", [], [remotePackage], packageJson, StoreFrontCode: readStorefront);
        var orderPort = new ReadOnlyOrderTestPort(remotePackage, snapshot, "claim-order",
            directOrderError: new AdapterError(AdapterErrorClass.NotFound, "REMOTE_ORDER_NOT_FOUND", "Sipariş bulunamadı.", 404, null, null));

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.Orders.Add(order);
            seedDb.ShipmentPackages.Add(package);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            async Task<Order> RunAsync(int run)
            {
                await using var processorDb = fixture.CreateContext();
                var processor = new MarketplaceJobProcessor(
                    processorDb,
                    null!, null!, null!, null!, orderPort, null!, null!, null!, null!, null!,
                    new ConfigurationBuilder().Build(), fixture.TimeProvider);
                var result = await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.OrderInvoiceReconciliation, "{}", $"invoice-claim-storefront-{run}", CancellationToken.None);
                Assert.True(result.Succeeded, result.ErrorSummary);
                await using var verifyDb = fixture.CreateContext();
                return await verifyDb.Orders.AsNoTracking().SingleAsync(row => row.TenantId == tenant.Id && row.Id == orderId);
            }

            var stored = await RunAsync(0);
            Assert.Equal(expectedStorefront, stored.StoreFrontCode);
            Assert.True(MarketplaceHub.Infrastructure.Adapters.Trendyol.Mapping.TrendyolJsonMapper.IsReturnClaimReadModelSnapshot(stored.CustomerSnapshotJson));
            Assert.Contains("Ada", stored.CustomerSnapshotJson, StringComparison.Ordinal);
            Assert.Contains("Esenyurt", stored.ShipmentAddressSnapshotJson, StringComparison.Ordinal);
            // The invoice check writes the order without a version (beside the order reads).
            Assert.Equal(1, stored.Version);
            // The snapshots the check wrote carry their derived columns (the name, the buyer kind and a stamp), as they did when the SaveChanges hooks set them.
            Assert.Equal("Ada", stored.CustomerSearchName);
            Assert.Equal("Individual", stored.BuyerType);
            Assert.NotNull(stored.CustomerSearchStamp);

            // A later check keeps the storefront and the mark and rewrites nothing.
            var again = await RunAsync(1);
            Assert.Equal(stored.UpdatedAt, again.UpdatedAt);
            Assert.Equal(stored.CustomerSnapshotJson, again.CustomerSnapshotJson);
            Assert.Equal(stored.CustomerSearchStamp, again.CustomerSearchStamp);
            Assert.Equal(expectedStorefront, again.StoreFrontCode);
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task InvoiceReconciliation_StopsWithinTimeBudgetAndCheckpointsFinishedOrders()
    {
        var tenant = NewTenant("invoice-time-budget");
        var connection = NewQuestionConnection(tenant);
        connection.PlatformCode = "TRENDYOL";
        var orderIds = new[]
        {
            Guid.Parse("0199a5a1-1c00-7000-8000-000000000011"),
            Guid.Parse("0199a5a1-1c00-7000-8000-000000000012"),
            Guid.Parse("0199a5a1-1c00-7000-8000-000000000013")
        };
        var orders = orderIds.Select((id, index) => NewInvoiceTestOrder(tenant.Id, connection.Id, id, $"budget-order-{index}", isReturnClaim: false, fixture.Now)).ToArray();
        var packages = orderIds.Select((id, index) => NewInvoiceTestPackage(tenant.Id, connection.Id, id, Guid.CreateVersion7(), $"budget-package-{index}", fixture.Now)).ToArray();
        var clock = new SteppingTimeProvider(fixture.TimeProvider.GetUtcNow());
        // Every package read takes 400 seconds; with a 600 second budget only two orders fit.
        var orderPort = new ReadOnlyOrderTestPort(
            new RemotePackage("budget-package", null, "Delivered", fixture.Now, null, null, [],
                GrossAmount: 100m, NetAmount: 100m,
                Invoice: new RemotePackageInvoiceObservation("NotInvoiced", null, null, fixture.Now)),
            onPackageRead: () => clock.Advance(TimeSpan.FromSeconds(400)));

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.Orders.AddRange(orders);
            seedDb.ShipmentPackages.AddRange(packages);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using var processorDb = fixture.CreateContext();
            var processor = new MarketplaceJobProcessor(
                processorDb,
                null!, null!, null!, null!, orderPort, null!, null!, null!, null!, null!,
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["MarketplaceSync:OrderInvoiceReconciliation:TrendyolSliceSeconds"] = "600"
                }).Build(),
                clock);
            var result = await processor.ProcessAsync(
                tenant.Id,
                connection.Id,
                MarketplaceJobTypes.OrderInvoiceReconciliation,
                "{}",
                "invoice-time-budget",
                CancellationToken.None);

            // The slice ran out with an order left, so the job continues shortly from its checkpoint.
            Assert.True(result.Continues);
            Assert.Equal(["budget-package-0", "budget-package-1"], orderPort.PackageReadCalls);

            await using var verifyDb = fixture.CreateContext();
            var persistedCursor = await verifyDb.SyncCursors.AsNoTracking().SingleAsync(cursor => cursor.TenantId == tenant.Id
                && cursor.ConnectionId == connection.Id
                && cursor.ResourceType == TrendyolInvoiceReconciliationPolicy.SweepCursorResource);
            Assert.Equal(OrderInvoiceReconciliationBatchPolicy.WriteCursor(orderIds[1]), persistedCursor.OpaqueCursor);
            Assert.Null(persistedCursor.LastSuccessAt);
            var persistedPackages = await verifyDb.ShipmentPackages.AsNoTracking()
                .Where(package => package.TenantId == tenant.Id && package.ConnectionId == connection.Id)
                .ToDictionaryAsync(package => package.ExternalPackageId);
            Assert.Equal(MarketplaceInvoiceStatus.NotInvoiced, persistedPackages["budget-package-0"].MarketplaceInvoiceStatus);
            Assert.Equal(MarketplaceInvoiceStatus.NotInvoiced, persistedPackages["budget-package-1"].MarketplaceInvoiceStatus);
            Assert.Equal(MarketplaceInvoiceStatus.Unknown, persistedPackages["budget-package-2"].MarketplaceInvoiceStatus);
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task TrendyolInvoiceReconciliation_SweepsOnlyRecentUninvoicedShippedPackages()
    {
        var tenant = NewTenant("trendyol-invoice-sweep-scope");
        var connection = NewQuestionConnection(tenant);
        connection.PlatformCode = "TRENDYOL";
        var ids = Enumerable.Range(1, 5).Select(index => Guid.Parse($"0199a5a1-1c00-7000-8000-00000000002{index}")).ToArray();
        var orders = ids.Select((id, index) => NewInvoiceTestOrder(tenant.Id, connection.Id, id, $"sweep-order-{index}", isReturnClaim: false, fixture.Now)).ToArray();
        var packages = ids.Select((id, index) => NewInvoiceTestPackage(tenant.Id, connection.Id, id, Guid.CreateVersion7(), $"sweep-package-{index}", fixture.Now)).ToArray();
        // 0: delivered, uninvoiced, recent → read. 1: already invoiced → skipped.
        // 2: new (not picked yet) → skipped. 3: ordered 120 days ago → skipped. 4: shipped, uninvoiced → read.
        packages[0].MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.NotInvoiced;
        packages[1].MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Invoiced;
        packages[2].Status = ShipmentPackageStatus.New;
        packages[2].RawStatus = "Created";
        orders[3].OrderedAt = fixture.Now.AddDays(-120);
        packages[4].Status = ShipmentPackageStatus.Shipped;
        packages[4].RawStatus = "Shipped";
        var orderPort = new ReadOnlyOrderTestPort(new RemotePackage(
            "sweep-package", null, "Delivered", fixture.Now, null, null, [],
            GrossAmount: 100m, NetAmount: 100m,
            Invoice: new RemotePackageInvoiceObservation("NotInvoiced", null, null, fixture.Now)));

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.Orders.AddRange(orders);
            seedDb.ShipmentPackages.AddRange(packages);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            async Task RunAsync()
            {
                await using var processorDb = fixture.CreateContext();
                var processor = new MarketplaceJobProcessor(
                    processorDb,
                    null!, null!, null!, null!, orderPort, null!, null!, null!, null!, null!,
                    new ConfigurationBuilder().Build(), fixture.TimeProvider);
                var result = await processor.ProcessAsync(
                    tenant.Id,
                    connection.Id,
                    MarketplaceJobTypes.OrderInvoiceReconciliation,
                    "{}",
                    "trendyol-invoice-sweep-scope",
                    CancellationToken.None);
                Assert.True(result.Succeeded, result.ErrorSummary);
            }

            await RunAsync();
            Assert.Equal(["sweep-package-0", "sweep-package-4"], orderPort.PackageReadCalls);

            // The sweep just finished: a run within six hours reads nothing.
            await RunAsync();
            Assert.Equal(2, orderPort.PackageReadCalls.Count);
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task TrendyolOrderSync_ReadsHotStorefrontsEveryRunAQuietOneWhenDueAndProbesOneInactiveStorefront()
    {
        var tenant = NewTenant("trendyol-active-storefronts");
        var connection = NewQuestionConnection(tenant);
        var orderPort = new StorefrontRecordingOrderPort();
        var now = fixture.Now;

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.SyncCursors.Add(new SyncCursor
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                ConnectionId = connection.Id,
                ResourceType = "ORDERS_HOT",
                LastModifiedWatermark = now.AddMinutes(-1),
                LastSuccessAt = now.AddMinutes(-1),
                Version = 1
            });
            // GR sold an hour ago (hot), DE two days ago (quiet, last read an hour ago); every other international
            // storefront has never been probed.
            seedDb.SyncCursors.Add(new SyncCursor
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                ConnectionId = connection.Id,
                ResourceType = TrendyolStorefrontPolicy.CursorResource,
                OpaqueCursor = JsonSerializer.Serialize(new Dictionary<string, TrendyolStorefrontActivity>
                {
                    ["GR"] = new(now.AddHours(-1), now.AddMinutes(-3)),
                    ["DE"] = new(now.AddDays(-2), now.AddHours(-1))
                }),
                Version = 1
            });
            await seedDb.SaveChangesAsync();
        }

        try
        {
            async Task RunAsync()
            {
                await using var processorDb = fixture.CreateContext();
                var processor = new MarketplaceJobProcessor(
                    processorDb,
                    null!, null!, null!, null!, orderPort, null!, null!, null!, null!, null!,
                    new ConfigurationBuilder().Build(), fixture.TimeProvider);
                var result = await processor.ProcessAsync(
                    tenant.Id,
                    connection.Id,
                    MarketplaceJobTypes.OrderSync,
                    "{}",
                    "trendyol-active-storefronts",
                    CancellationToken.None);
                Assert.True(result.Succeeded, result.ErrorSummary);
            }

            // Audit 2026-10-24 Q2: a quiet storefront is no longer read on every run (each stream request waits for a
            // quota token while the orders lock is held). It is read when due, from its last read on.
            await RunAsync();
            Assert.Equal(["TR", "GR", "DE", "AE"], orderPort.PolledStorefronts);
            Assert.Equal(now.AddHours(-1) - TimeSpan.FromSeconds(120), orderPort.PolledWindows.Single(window => window.StoreFrontCode == "DE").ModifiedAfter);

            orderPort.PolledStorefronts.Clear();
            await RunAsync();
            Assert.Equal(["TR", "GR", "SA"], orderPort.PolledStorefronts);
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task TrendyolOpenPackageScan_ReadsRecentPackagesInOneBatchAndOlderOnesOnceADay()
    {
        var tenant = NewTenant("trendyol-open-package-scan");
        var connection = NewQuestionConnection(tenant);
        var orderPort = new StorefrontRecordingOrderPort();
        var now = fixture.Now;
        var ids = Enumerable.Range(1, 4).Select(index => Guid.Parse($"0199a5a1-1c00-7000-8000-00000000003{index}")).ToArray();
        var orders = ids.Select((id, index) => NewInvoiceTestOrder(tenant.Id, connection.Id, id, $"open-order-{index}", isReturnClaim: false, now)).ToArray();
        var packages = ids.Select((id, index) => NewInvoiceTestPackage(tenant.Id, connection.Id, id, Guid.CreateVersion7(), $"open-package-{index}", now)).ToArray();
        // 0 and 1: shipped in Türkiye this week. 2: shipped, ordered 40 days ago. 3: delivered (not open).
        foreach (var index in new[] { 0, 1, 2 }) { packages[index].Status = ShipmentPackageStatus.Shipped; packages[index].RawStatus = "Shipped"; orders[index].StoreFrontCode = "TR"; }
        orders[2].OrderedAt = now.AddDays(-40);
        orders[2].LastRemoteModifiedAt = now.AddDays(-35);

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.Orders.AddRange(orders);
            seedDb.ShipmentPackages.AddRange(packages);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            async Task RunAsync()
            {
                await using var processorDb = fixture.CreateContext();
                var processor = new MarketplaceJobProcessor(
                    processorDb,
                    null!, null!, null!, null!, orderPort, null!, null!, null!, null!, null!,
                    new ConfigurationBuilder().Build(), fixture.TimeProvider);
                var result = await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.OrderStatusSync, "{}", "trendyol-open-package-scan", CancellationToken.None);
                Assert.True(result.Succeeded, result.ErrorSummary);
            }

            await RunAsync();
            var batch = Assert.Single(orderPort.PackageBatches);
            Assert.Equal(["open-package-0", "open-package-1"], batch.PackageIds.Order());
            Assert.Equal("TR", batch.Hint?.StoreFrontCode);
            var olderRead = Assert.Single(orderPort.OrderReads);
            Assert.Equal("open-order-2", olderRead.OrderId);
            // PostgreSQL keeps microseconds, so compare at that precision.
            Assert.True(Math.Abs((now.AddDays(-35) - olderRead.Hint!.LastModifiedAt!.Value).TotalMilliseconds) < 1);

            // Within a day the older order is not read again; the recent batch is.
            await RunAsync();
            Assert.Equal(2, orderPort.PackageBatches.Count);
            Assert.Single(orderPort.OrderReads);
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task TrendyolOrderReconciliation_ReadsStreamWindowsInSlicesAndResumes()
    {
        var tenant = NewTenant("trendyol-reconcile-windows");
        var connection = NewQuestionConnection(tenant);
        var orderPort = new StorefrontRecordingOrderPort();
        var clock = new SteppingTimeProvider(fixture.Now);
        // Every stream page takes 20 seconds, so a 30-second slice reads two pages.
        orderPort.OnPoll = () => clock.Advance(TimeSpan.FromSeconds(20));

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            async Task<JobExecutionResult> RunAsync()
            {
                await using var processorDb = fixture.CreateContext();
                var processor = new MarketplaceJobProcessor(
                    processorDb,
                    null!, null!, null!, null!, orderPort, null!, null!, null!, null!, null!,
                    new ConfigurationBuilder().Build(), clock);
                return await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.OrderReconciliation, """{"lookbackDays":90}""", "trendyol-reconcile-windows", CancellationToken.None);
            }

            // 90 days = seven 14-day windows of the Türkiye storefront (the only active one).
            var first = await RunAsync();
            Assert.True(first.Continues);
            Assert.Equal(2, orderPort.PolledWindows.Count);
            var second = await RunAsync();
            Assert.True(second.Continues);
            Assert.Equal(4, orderPort.PolledWindows.Count);
            await RunAsync();
            var last = await RunAsync();
            Assert.True(last.Succeeded, last.ErrorSummary);
            Assert.Equal(7, orderPort.PolledWindows.Count);
            Assert.All(orderPort.PolledStorefronts, storefront => Assert.Equal("TR", storefront));
            Assert.Equal(fixture.Now.AddDays(-90), orderPort.PolledWindows[^1].ModifiedAfter);
            Assert.Equal(orderPort.PolledWindows.Count, orderPort.PolledWindows.Select(window => window.ModifiedBefore).Distinct().Count());
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task TrendyolInvoiceSweep_ReadsRecentPackagesInBatchesAndOnlyTheRestOneByOne()
    {
        var tenant = NewTenant("trendyol-invoice-sweep-batch");
        var connection = NewQuestionConnection(tenant);
        connection.PlatformCode = "TRENDYOL";
        var ids = Enumerable.Range(1, 2).Select(index => Guid.Parse($"0199a5a1-1c00-7000-8000-00000000004{index}")).ToArray();
        var orders = ids.Select((id, index) => NewInvoiceTestOrder(tenant.Id, connection.Id, id, $"batch-order-{index}", isReturnClaim: false, fixture.Now)).ToArray();
        var packages = ids.Select((id, index) => NewInvoiceTestPackage(tenant.Id, connection.Id, id, Guid.CreateVersion7(), $"batch-package-{index}", fixture.Now)).ToArray();
        var orderPort = new ReadOnlyOrderTestPort(new RemotePackage(
            "batch-package", null, "Delivered", fixture.Now, null, null, [],
            GrossAmount: 100m, NetAmount: 100m,
            Invoice: new RemotePackageInvoiceObservation("Invoiced", "INV-1", "https://example.test/invoice.pdf", fixture.Now)))
        {
            // Trendyol returns only the first package for the batch; the second is read on its own.
            BatchReturns = new HashSet<string> { "batch-package-0" }
        };

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.Orders.AddRange(orders);
            seedDb.ShipmentPackages.AddRange(packages);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using (var processorDb = fixture.CreateContext())
            {
                var processor = new MarketplaceJobProcessor(
                    processorDb,
                    null!, null!, null!, null!, orderPort, null!, null!, null!, null!, null!,
                    new ConfigurationBuilder().Build(), fixture.TimeProvider);
                var result = await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.OrderInvoiceReconciliation, "{}", "trendyol-invoice-sweep-batch", CancellationToken.None);
                Assert.True(result.Succeeded, result.ErrorSummary);
            }

            var batch = Assert.Single(orderPort.BatchReadCalls);
            Assert.Equal(["batch-package-0", "batch-package-1"], batch.Order());
            Assert.Equal(["batch-package-1"], orderPort.PackageReadCalls);
            await using var verifyDb = fixture.CreateContext();
            var invoiced = await verifyDb.ShipmentPackages.AsNoTracking()
                .Where(package => package.TenantId == tenant.Id)
                .ToDictionaryAsync(package => package.ExternalPackageId, package => package.MarketplaceInvoiceStatus);
            Assert.Equal(MarketplaceInvoiceStatus.Invoiced, invoiced["batch-package-0"]);
            Assert.Equal(MarketplaceInvoiceStatus.Invoiced, invoiced["batch-package-1"]);
            // Both invoices were first seen by the reconciliation, not the order stream.
            var discovery = await verifyDb.SyncCursors.AsNoTracking().SingleAsync(cursor => cursor.TenantId == tenant.Id && cursor.ResourceType == "TRENDYOL_INVOICE_DISCOVERY");
            using var counts = JsonDocument.Parse(discovery.OpaqueCursor!);
            Assert.Equal(2, counts.RootElement.GetProperty("Reconciliation").GetInt32());
            Assert.Equal(0, counts.RootElement.GetProperty("Stream").GetInt32());
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task TrendyolInvoiceCheck_DoesNotOverwriteANewerObservationWrittenMeanwhile()
    {
        var tenant = NewTenant("ty-invoice-newer");
        var connection = NewQuestionConnection(tenant);
        var orderId = Guid.CreateVersion7();
        var order = NewInvoiceTestOrder(tenant.Id, connection.Id, orderId, "newer-observation-order", isReturnClaim: false, fixture.Now);
        var packages = Enumerable.Range(0, 2)
            .Select(index => NewInvoiceTestPackage(tenant.Id, connection.Id, orderId, Guid.CreateVersion7(), $"newer-observation-package-{index}", fixture.Now))
            .ToArray();
        ReadOnlyOrderTestPort? orderPort = null;
        orderPort = new ReadOnlyOrderTestPort(
            new RemotePackage(
                "newer-observation-package", null, "Delivered", fixture.Now, null, null, [],
                GrossAmount: 100m, NetAmount: 100m,
                Invoice: new RemotePackageInvoiceObservation("Invoiced", "INV-OLD", "https://example.test/old.pdf", fixture.Now)),
            externalOrderId: "newer-observation-order",
            onPackageRead: () =>
            {
                // While the check reads the second package, an order read stores a newer invoice on the first one.
                if (orderPort!.PackageReadCalls.Count != 2) return;
                var firstPackage = packages.Single(package => package.ExternalPackageId == orderPort.PackageReadCalls[0]);
                using var orderReadDb = fixture.CreateContext();
                orderReadDb.ShipmentPackages
                    .Where(package => package.TenantId == tenant.Id && package.Id == firstPackage.Id)
                    .ExecuteUpdate(setters => setters
                        .SetProperty(package => package.MarketplaceInvoiceStatus, MarketplaceInvoiceStatus.Invoiced)
                        .SetProperty(package => package.MarketplaceInvoiceNumber, "INV-NEW")
                        .SetProperty(package => package.MarketplaceInvoiceUrl, "https://example.test/new.pdf")
                        .SetProperty(package => package.MarketplaceInvoiceSourceUpdatedAt, fixture.Now.AddMinutes(1))
                        .SetProperty(package => package.MarketplaceInvoiceObservedAt, fixture.Now.AddMinutes(1))
                        .SetProperty(package => package.Version, package => package.Version + 1));
            });

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.Orders.Add(order);
            seedDb.ShipmentPackages.AddRange(packages);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using (var processorDb = fixture.CreateContext())
            {
                var processor = new MarketplaceJobProcessor(
                    processorDb,
                    null!, null!, null!, null!, orderPort, null!, null!, null!, null!, null!,
                    new ConfigurationBuilder().Build(), fixture.TimeProvider);
                var result = await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.OrderInvoiceReconciliation, "{}", "trendyol-invoice-newer-observation", CancellationToken.None);
                Assert.True(result.Succeeded, result.ErrorSummary);
            }

            // The conflicting order was read once more; the newly invoiced package is no longer part of the sweep.
            Assert.Equal(3, orderPort.PackageReadCalls.Count);
            await using var verifyDb = fixture.CreateContext();
            var stored = await verifyDb.ShipmentPackages.AsNoTracking()
                .Where(package => package.TenantId == tenant.Id)
                .ToDictionaryAsync(package => package.ExternalPackageId);
            var first = stored[orderPort.PackageReadCalls[0]];
            Assert.Equal("INV-NEW", first.MarketplaceInvoiceNumber);
            Assert.Equal(fixture.Now.AddMinutes(1), first.MarketplaceInvoiceObservedAt!.Value, TimeSpan.FromMilliseconds(1));
            var second = stored.Values.Single(package => package.Id != first.Id);
            Assert.Equal(MarketplaceInvoiceStatus.Invoiced, second.MarketplaceInvoiceStatus);
            Assert.Equal("INV-OLD", second.MarketplaceInvoiceNumber);
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task InstantNotifications_RegisterABasicAuthWebhookAndRemoveIt()
    {
        var tenant = NewTenant("trendyol-instant-notifications");
        var connection = NewQuestionConnection(tenant);
        var port = new RecordingWebhookPort();
        // The server's external write switch on too: opening and closing a Trendyol webhook obeys both (owner, 11 Dec 2026).
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Marketplace:PublicBaseUrl"] = "https://panel.ravencia.com", ["FeatureFlags:ExternalWrites"] = "true" }).Build();
        var dataProtection = new EphemeralDataProtectionProvider();
        var hasher = new TokenHasher(new byte[32]);

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            InstantNotificationService Service(AppDbContext db) => new(db, port, hasher, dataProtection, configuration, fixture.TimeProvider, NullLogger<InstantNotificationService>.Instance);

            await using (var db = fixture.CreateContext())
            {
                var enabled = await Service(db).EnableAsync(tenant.Id, connection.Id, "enable", CancellationToken.None);
                Assert.Null(enabled.Error);
                // Registered, but nothing has come yet: never "Bildirimler düzenli geliyor" before the first notification.
                Assert.Equal("WAITING", enabled.Value!.State);
                Assert.DoesNotContain(port.CreatedUrl!.Split('/').Last(), enabled.Value.Endpoint);
                var waiting = (await Service(db).StatusAsync(tenant.Id, connection.Id, "status", CancellationToken.None)).Value!;
                Assert.Equal("WAITING", waiting.State);
                Assert.StartsWith("Henüz bildirim gelmedi", waiting.Message);
            }
            Assert.StartsWith($"https://panel.ravencia.com/api/v1/hooks/{connection.PublicId:D}/", port.CreatedUrl);
            Assert.StartsWith(InstantNotificationService.ManagedUserPrefix, port.CreatedUsername);

            // A delivery with the wrong password is refused and noted; the address Trendyol was given is accepted with the
            // same Basic Auth, and that accepted delivery closes the refusal.
            await using (var db = fixture.CreateContext())
            {
                var receiver = new MarketplaceWebhookService(db, hasher, new TrendyolWebhookVerifier(db, dataProtection), fixture.TimeProvider);
                var routeToken = port.CreatedUrl!.Split('/').Last();
                var wrong = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{port.CreatedUsername}:wrong-password"));
                var refused = await receiver.ReceiveAsync(connection.PublicId, routeToken, Encoding.UTF8.GetBytes("""{"content":[{"orderNumber":"1","shipmentPackageId":1}]}"""), new Dictionary<string, string> { ["Authorization"] = wrong }, "webhook-test", CancellationToken.None);
                Assert.NotNull(refused.Error);
                Assert.True(await db.OperationalIssues.AnyAsync(x => x.TenantId == tenant.Id && x.DedupeKey.StartsWith(MarketplaceWebhookService.RejectedPrefix(connection.Id)) && x.Status == IssueStatus.Open));
                var basic = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{port.CreatedUsername}:{port.CreatedPassword}"));
                var received = await receiver.ReceiveAsync(connection.PublicId, routeToken, Encoding.UTF8.GetBytes("""{"content":[{"orderNumber":"1","shipmentPackageId":1}]}"""), new Dictionary<string, string> { ["Authorization"] = basic }, "webhook-test", CancellationToken.None);
                Assert.Null(received.Error);
                Assert.False(await db.OperationalIssues.AnyAsync(x => x.TenantId == tenant.Id && x.DedupeKey.StartsWith(MarketplaceWebhookService.RejectedPrefix(connection.Id)) && x.Status != IssueStatus.Resolved));
            }

            await using (var db = fixture.CreateContext())
            {
                var active = (await Service(db).StatusAsync(tenant.Id, connection.Id, "status", CancellationToken.None)).Value!;
                Assert.Equal("ACTIVE", active.State);
                Assert.Null(active.LastRejectedAt);
                // A package of another seller (supplierId) is answered 200, recorded and dropped; this seller's is taken.
                var receiver = new MarketplaceWebhookService(db, hasher, new TrendyolWebhookVerifier(db, dataProtection), fixture.TimeProvider);
                var routeToken = port.CreatedUrl!.Split('/').Last();
                var basic = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{port.CreatedUsername}:{port.CreatedPassword}"));
                var foreign = await receiver.ReceiveAsync(connection.PublicId, routeToken, Encoding.UTF8.GetBytes("""{"content":[{"orderNumber":"2","shipmentPackageId":2,"supplierId":99999999}]}"""), new Dictionary<string, string> { ["Authorization"] = basic }, "webhook-test", CancellationToken.None);
                Assert.Null(foreign.Error);
                Assert.False(foreign.Value);
                Assert.True(await db.OperationalIssues.AnyAsync(x => x.TenantId == tenant.Id && x.DedupeKey == MarketplaceWebhookService.RejectedPrefix(connection.Id) + MarketplaceWebhookService.MerchantMismatchCode && x.Status == IssueStatus.Open));
                var own = await receiver.ReceiveAsync(connection.PublicId, routeToken, Encoding.UTF8.GetBytes($$"""{"content":[{"orderNumber":"3","shipmentPackageId":3,"supplierId":"{{connection.ExternalStoreId}}"}]}"""), new Dictionary<string, string> { ["Authorization"] = basic }, "webhook-test", CancellationToken.None);
                Assert.True(own.Value);
                var disabled = await Service(db).DisableAsync(tenant.Id, connection.Id, "disable", CancellationToken.None);
                Assert.Equal("OFF", disabled.Value!.State);
            }
            Assert.Equal("remote-webhook-1", port.DeletedId);
        }
        finally
        {
            await using var cleanupDb = fixture.CreateContext();
            await cleanupDb.OperationalIssues.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.InboxMessages.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.IntegrationJobs.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.WebhookSubscriptions.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    // A webhook subscription made through POST /connections/{id}/webhooks is revoked on its own; its route token and
    // secret are refused from then on, while the connection stays active.
    [PostgreSqlFact]
    public async Task WebhookSubscription_RevokedOnItsOwn_RefusesTheNextDelivery()
    {
        var tenant = NewTenant("webhook-revoke");
        var other = NewTenant("webhook-revoke-other");
        var connection = NewQuestionConnection(tenant);
        var dataProtection = new EphemeralDataProtectionProvider();
        var hasher = new TokenHasher(new byte[32]);

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.AddRange(tenant, other);
            seedDb.PlatformConnections.Add(connection);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            MarketplaceConnectionService Connections(AppDbContext db) => new(db, new CursorCodec(dataProtection, fixture.TimeProvider), dataProtection, hasher, fixture.TimeProvider, new ConfigurationBuilder().Build());
            async Task<ServiceResult<bool>> DeliverAsync(string routeToken, string orderNumber)
            {
                await using var db = fixture.CreateContext();
                var receiver = new MarketplaceWebhookService(db, hasher, new TrendyolWebhookVerifier(db, dataProtection), fixture.TimeProvider);
                return await receiver.ReceiveAsync(connection.PublicId, routeToken, Encoding.UTF8.GetBytes($$"""{"content":[{"orderNumber":"{{orderNumber}}","shipmentPackageId":{{orderNumber}}}]}"""), new Dictionary<string, string> { ["x-api-key"] = "revocable-key" }, "webhook-revoke", CancellationToken.None);
            }

            CreatedWebhookSubscription created;
            await using (var db = fixture.CreateContext())
                created = (await Connections(db).CreateWebhookAsync(tenant.Id, connection.Id, new("API_KEY", null, null, "revocable-key"), CancellationToken.None)).Value!;
            Assert.Null((await DeliverAsync(created.RouteToken, "1")).Error);

            await using (var db = fixture.CreateContext())
                Assert.Equal(404, (await Connections(db).RevokeWebhookAsync(other.Id, connection.Id, created.Subscription.Id, CancellationToken.None)).Error?.Status);
            Assert.Null((await DeliverAsync(created.RouteToken, "2")).Error);

            await using (var db = fixture.CreateContext())
            {
                var revoked = await Connections(db).RevokeWebhookAsync(tenant.Id, connection.Id, created.Subscription.Id, CancellationToken.None);
                Assert.Null(revoked.Error);
                Assert.Equal("DELETED", revoked.Value!.Status);
            }
            Assert.Equal(404, (await DeliverAsync(created.RouteToken, "3")).Error?.Status);

            // Revoking again answers with the same revoked subscription.
            await using (var db = fixture.CreateContext())
                Assert.Equal("DELETED", (await Connections(db).RevokeWebhookAsync(tenant.Id, connection.Id, created.Subscription.Id, CancellationToken.None)).Value!.Status);

            // A subscription the marketplace holds is switched off through instant notifications, which also removes the remote one.
            var managed = new WebhookSubscription { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, RouteTokenHash = hasher.Hash(TokenHasher.NewToken()), AuthenticationType = "BASIC_AUTHENTICATION", ProtectedVerifierSecret = "unused", ExternalSubscriptionId = "remote-webhook-1", Status = "ACTIVE", Version = 1 };
            await using (var db = fixture.CreateContext())
            {
                db.WebhookSubscriptions.Add(managed);
                await db.SaveChangesAsync();
            }
            await using (var db = fixture.CreateContext())
                Assert.Equal("WEBHOOK_MANAGED_BY_INSTANT_NOTIFICATIONS", (await Connections(db).RevokeWebhookAsync(tenant.Id, connection.Id, managed.Id, CancellationToken.None)).Error?.Code);

            await using var verification = fixture.CreateContext();
            Assert.Equal("ACTIVE", (await verification.PlatformConnections.SingleAsync(row => row.Id == connection.Id)).Status);
            Assert.Equal("ACTIVE", (await verification.WebhookSubscriptions.SingleAsync(row => row.Id == managed.Id)).Status);
        }
        finally
        {
            await using var cleanupDb = fixture.CreateContext();
            await cleanupDb.InboxMessages.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.IntegrationJobs.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.WebhookSubscriptions.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await DeleteInvoiceTestTenantAsync(tenant.Id);
            await DeleteInvoiceTestTenantAsync(other.Id);
        }
    }

    [PostgreSqlFact]
    public async Task InstantNotifications_PrepareHepsiburadaWithoutCallingHepsiburada()
    {
        var tenant = NewTenant("hb-notifications");
        var connection = NewQuestionConnection(tenant);
        connection.PlatformCode = "HEPSIBURADA";
        var port = new RecordingWebhookPort();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Marketplace:PublicBaseUrl"] = "https://panel.ravencia.com" }).Build();
        var dataProtection = new EphemeralDataProtectionProvider();
        var hasher = new TokenHasher(new byte[32]);

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            InstantNotificationService Service(AppDbContext db) => new(db, port, hasher, dataProtection, configuration, fixture.TimeProvider, NullLogger<InstantNotificationService>.Instance);

            WebhookSetupInstructions setup;
            await using (var db = fixture.CreateContext())
            {
                var prepared = await Service(db).EnableAsync(tenant.Id, connection.Id, "prepare", CancellationToken.None);
                Assert.Null(prepared.Error);
                Assert.Equal("WAITING", prepared.Value!.State);
                setup = prepared.Value.Setup!;
            }
            Assert.Null(port.CreatedUrl);
            Assert.StartsWith($"https://panel.ravencia.com/api/v1/hooks/{connection.PublicId:D}/", setup.BaseUrl);
            Assert.Contains("PUT /lineitems/{lineitemid}/cancel", setup.Paths);

            // Hepsiburada calls a path below the base address with the prepared Basic Auth.
            await using (var db = fixture.CreateContext())
            {
                var receiver = new MarketplaceWebhookService(db, hasher, new MarketplaceHub.Infrastructure.Adapters.Hepsiburada.HepsiburadaWebhookVerifier(db, dataProtection), fixture.TimeProvider);
                var basic = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{setup.Username}:{setup.Password}"));
                var headers = new Dictionary<string, string> { ["Authorization"] = basic, [WebhookEventPath.Header] = "lineitems/b17553de/cancel" };
                var received = await receiver.ReceiveAsync(connection.PublicId, setup.BaseUrl.Split('/').Last(), Encoding.UTF8.GetBytes("""{"orderNumber":"0123456789","id":"b17553de","cancelledBy":"Customer"}"""), headers, "webhook-test", CancellationToken.None);
                Assert.Null(received.Error);
                Assert.True(await db.IntegrationJobs.AnyAsync(job => job.TenantId == tenant.Id && job.PayloadJson.Contains("ORDER_EVENT")));
            }

            await using (var db = fixture.CreateContext())
                Assert.Equal("ACTIVE", (await Service(db).StatusAsync(tenant.Id, connection.Id, "status", CancellationToken.None)).Value!.State);

            // Hours of silence with no new order is a quiet store, not a broken webhook.
            var now = fixture.TimeProvider.GetUtcNow();
            await using (var db = fixture.CreateContext())
                await db.WebhookSubscriptions.Where(row => row.TenantId == tenant.Id).ExecuteUpdateAsync(row => row.SetProperty(x => x.LastReceivedAt, now.AddHours(-7)));
            await using (var db = fixture.CreateContext())
            {
                var silent = (await Service(db).StatusAsync(tenant.Id, connection.Id, "status", CancellationToken.None)).Value!;
                Assert.Equal("ACTIVE", silent.State);
                Assert.Contains("yeni sipariş gelmedi", silent.Message, StringComparison.Ordinal);
            }

            // An order the regular read brought in after the last notification, with none since: notifications stopped.
            var unnotified = NewInvoiceTestOrder(tenant.Id, connection.Id, Guid.CreateVersion7(), "hb-unnotified-1", false, now);
            await using (var db = fixture.CreateContext())
            {
                db.Orders.Add(unnotified);
                await db.SaveChangesAsync();
                await db.Orders.Where(row => row.Id == unnotified.Id).ExecuteUpdateAsync(row => row.SetProperty(x => x.CreatedAt, now.AddHours(-5)));
            }
            await using (var db = fixture.CreateContext())
            {
                Assert.Equal("QUIET", (await Service(db).StatusAsync(tenant.Id, connection.Id, "status", CancellationToken.None)).Value!.State);
                Assert.Equal("OFF", (await Service(db).DisableAsync(tenant.Id, connection.Id, "disable", CancellationToken.None)).Value!.State);
            }
            Assert.Null(port.DeletedId);
        }
        finally
        {
            await using var cleanupDb = fixture.CreateContext();
            await cleanupDb.InboxMessages.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.IntegrationJobs.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.WebhookSubscriptions.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task InstantNotifications_ShopifyVerifiesWithAGivenClientSecret()
    {
        var tenant = NewTenant("shopify-notifications");
        var connection = NewQuestionConnection(tenant);
        connection.PlatformCode = "SHOPIFY";
        var port = new RecordingWebhookPort();
        // The server's external write switch on too: opening a Shopify webhook obeys both, as Trendyol's does.
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Marketplace:PublicBaseUrl"] = "https://panel.ravencia.com", ["FeatureFlags:ExternalWrites"] = "true" }).Build();
        var dataProtection = new EphemeralDataProtectionProvider();
        var hasher = new TokenHasher(new byte[32]);

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            InstantNotificationService Service(AppDbContext db) => new(db, port, hasher, dataProtection, configuration, fixture.TimeProvider, NullLogger<InstantNotificationService>.Instance);

            await using (var db = fixture.CreateContext())
            {
                // An access token typed in place of the app's secret is refused: every delivery would fail its signature.
                var token = await Service(db).EnableAsync(tenant.Id, connection.Id, "enable", CancellationToken.None, "shpat_not_the_secret");
                Assert.Equal("SHOPIFY_CLIENT_SECRET_INVALID", token.Error?.Code);
                var enabled = await Service(db).EnableAsync(tenant.Id, connection.Id, "enable", CancellationToken.None, "shpss_test_secret");
                Assert.Null(enabled.Error);
                Assert.Equal("WAITING", enabled.Value!.State);
                Assert.Contains("Shopify", enabled.Value.Message);
                Assert.DoesNotContain("Trendyol", enabled.Value.Message);
            }

            // A delivery signed with another key is refused with what to do about it.
            await using (var db = fixture.CreateContext())
            {
                var receiver = new MarketplaceWebhookService(db, hasher, new MarketplaceHub.Infrastructure.Adapters.Shopify.ShopifyWebhookVerifier(db, dataProtection), fixture.TimeProvider);
                var body = Encoding.UTF8.GetBytes("""{"id":986,"order_id":123}""");
                var signature = Convert.ToBase64String(System.Security.Cryptography.HMACSHA256.HashData(Encoding.UTF8.GetBytes("another_app_secret"), body));
                var headers = new Dictionary<string, string> { ["X-Shopify-Hmac-Sha256"] = signature, ["X-Shopify-Topic"] = "refunds/create" };
                var refused = await receiver.ReceiveAsync(connection.PublicId, port.CreatedUrl!.Split('/').Last(), body, headers, "webhook-test", CancellationToken.None);
                Assert.Equal("SHOPIFY_WEBHOOK_SIGNATURE_INVALID", refused.Error?.Code);
                Assert.Contains("API secret key", refused.Error!.Message);
            }

            // The refusal shows on the subscription it happened to, and not on one opened after it.
            await using (var db = fixture.CreateContext())
            {
                var shown = await Service(db).StatusAsync(tenant.Id, connection.Id, "status", CancellationToken.None);
                Assert.Contains("SHOPIFY_WEBHOOK_SIGNATURE_INVALID", shown.Value!.LastRejectedReason);
                var subscription = await db.WebhookSubscriptions.SingleAsync(x => x.ConnectionId == connection.Id && x.Status == "ACTIVE");
                var verifiedAt = subscription.VerifiedAt;
                subscription.VerifiedAt = DateTimeOffset.UtcNow.AddMinutes(1);
                await db.SaveChangesAsync();
                var reopened = await Service(db).StatusAsync(tenant.Id, connection.Id, "status", CancellationToken.None);
                Assert.Null(reopened.Value!.LastRejectedReason);
                Assert.Null(reopened.Value.LastRejectedAt);
                subscription.VerifiedAt = verifiedAt;
                await db.SaveChangesAsync();
            }

            // A refund delivery signed with the client secret is accepted and names its order by order_id.
            await using (var db = fixture.CreateContext())
            {
                var receiver = new MarketplaceWebhookService(db, hasher, new MarketplaceHub.Infrastructure.Adapters.Shopify.ShopifyWebhookVerifier(db, dataProtection), fixture.TimeProvider);
                var body = Encoding.UTF8.GetBytes("""{"id":987,"order_id":123}""");
                var signature = Convert.ToBase64String(System.Security.Cryptography.HMACSHA256.HashData(Encoding.UTF8.GetBytes("shpss_test_secret"), body));
                var headers = new Dictionary<string, string> { ["X-Shopify-Hmac-Sha256"] = signature, ["X-Shopify-Topic"] = "refunds/create", ["X-Shopify-Webhook-Id"] = "delivery-1" };
                var received = await receiver.ReceiveAsync(connection.PublicId, port.CreatedUrl!.Split('/').Last(), body, headers, "webhook-test", CancellationToken.None);
                Assert.Null(received.Error);
                Assert.True(await db.IntegrationJobs.AnyAsync(job => job.TenantId == tenant.Id && job.PayloadJson.Contains("REFUNDS")));
                // The accepted delivery closes the earlier refusal.
                Assert.False(await db.OperationalIssues.AnyAsync(x => x.TenantId == tenant.Id && x.Status != IssueStatus.Resolved));
            }
        }
        finally
        {
            await using var cleanupDb = fixture.CreateContext();
            await cleanupDb.OperationalIssues.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.InboxMessages.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.IntegrationJobs.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.WebhookSubscriptions.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task InstantNotifications_ShopifyWithoutSecretAdmitsDeliveriesByTheirSecretRoute()
    {
        var tenant = NewTenant("shopify-route");
        var connection = NewQuestionConnection(tenant);
        connection.PlatformCode = "SHOPIFY";
        var port = new RecordingWebhookPort();
        // The server's external write switch on too: opening a Shopify webhook obeys both, as Trendyol's does.
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Marketplace:PublicBaseUrl"] = "https://panel.ravencia.com", ["FeatureFlags:ExternalWrites"] = "true" }).Build();
        var dataProtection = new EphemeralDataProtectionProvider();
        var hasher = new TokenHasher(new byte[32]);

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using (var db = fixture.CreateContext())
            {
                var enabled = await new InstantNotificationService(db, port, hasher, dataProtection, configuration, fixture.TimeProvider, NullLogger<InstantNotificationService>.Instance)
                    .EnableAsync(tenant.Id, connection.Id, "enable", CancellationToken.None);
                Assert.Null(enabled.Error);
                Assert.Equal("ROUTE_TOKEN", (await db.WebhookSubscriptions.SingleAsync(x => x.TenantId == tenant.Id)).AuthenticationType);
            }

            await using (var db = fixture.CreateContext())
            {
                var receiver = new MarketplaceWebhookService(db, hasher, new MarketplaceHub.Infrastructure.Adapters.Shopify.ShopifyWebhookVerifier(db, dataProtection), fixture.TimeProvider);
                var route = port.CreatedUrl!.Split('/').Last();
                // A route-only delivery must name this store (X-Shopify-Shop-Domain): nothing else ties it to the store.
                var headers = new Dictionary<string, string> { ["X-Shopify-Hmac-Sha256"] = "unverifiable", ["X-Shopify-Topic"] = "orders/updated", ["X-Shopify-Webhook-Id"] = "delivery-2", ["X-Shopify-Shop-Domain"] = $"{connection.ExternalStoreId}.myshopify.com" };
                var received = await receiver.ReceiveAsync(connection.PublicId, route, Encoding.UTF8.GetBytes("""{"id":123}"""), headers, "webhook-test", CancellationToken.None);
                Assert.Null(received.Error);
                Assert.True(received.Value);
                var wrongRoute = await receiver.ReceiveAsync(connection.PublicId, "wrong-route", Encoding.UTF8.GetBytes("""{"id":123}"""), headers, "webhook-test", CancellationToken.None);
                Assert.NotNull(wrongRoute.Error);
                // Another store's delivery, or one naming no store, is answered 200, recorded and dropped.
                var otherShop = new Dictionary<string, string>(headers) { ["X-Shopify-Shop-Domain"] = "another-store.myshopify.com" };
                var foreign = await receiver.ReceiveAsync(connection.PublicId, route, Encoding.UTF8.GetBytes("""{"id":124}"""), otherShop, "webhook-test", CancellationToken.None);
                Assert.Null(foreign.Error);
                Assert.False(foreign.Value);
                var unnamed = new Dictionary<string, string>(headers);
                unnamed.Remove("X-Shopify-Shop-Domain");
                Assert.False((await receiver.ReceiveAsync(connection.PublicId, route, Encoding.UTF8.GetBytes("""{"id":125}"""), unnamed, "webhook-test", CancellationToken.None)).Value);
                // A topic the panel does not subscribe to is recorded as an unknown event, not taken for an order.
                var unknownTopic = new Dictionary<string, string>(headers) { ["X-Shopify-Topic"] = "customers/create" };
                var unknown = await receiver.ReceiveAsync(connection.PublicId, route, Encoding.UTF8.GetBytes("""{"id":126}"""), unknownTopic, "webhook-test", CancellationToken.None);
                Assert.Null(unknown.Error);
                Assert.False(unknown.Value);
                Assert.True(await db.OperationalIssues.AnyAsync(x => x.TenantId == tenant.Id && x.Code == "WEBHOOK_UNKNOWN_EVENT"));
                Assert.Equal(1, await db.IntegrationJobs.CountAsync(x => x.TenantId == tenant.Id && x.TriggerType == "webhook"));
            }
        }
        finally
        {
            await using var cleanupDb = fixture.CreateContext();
            await cleanupDb.OperationalIssues.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.InboxMessages.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.IntegrationJobs.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.WebhookSubscriptions.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task InstantNotifications_HepsiburadaMovesTheTestStoresDefinitionToTheLiveConnectionWithItsAddress()
    {
        var tenant = NewTenant("hb-adopt");
        var live = NewQuestionConnection(tenant);
        live.PlatformCode = "HEPSIBURADA";
        live.Environment = "PRODUCTION";
        var test = NewQuestionConnection(tenant);
        test.PlatformCode = "HEPSIBURADA";
        test.Environment = "STAGE";
        test.ExternalStoreId = $"{live.ExternalStoreId}-sit";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Marketplace:PublicBaseUrl"] = "https://panel.ravencia.com" }).Build();
        var dataProtection = new EphemeralDataProtectionProvider();
        var hasher = new TokenHasher(new byte[32]);

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.AddRange(live, test);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            InstantNotificationService Service(AppDbContext db) => new(db, new RecordingWebhookPort(), hasher, dataProtection, configuration, fixture.TimeProvider, NullLogger<InstantNotificationService>.Instance);
            WebhookSetupInstructions given;
            await using (var db = fixture.CreateContext())
            {
                // The test store's details went to Hepsiburada; the live connection has an unused one of its own.
                given = (await Service(db).EnableAsync(tenant.Id, test.Id, "enable-test", CancellationToken.None)).Value!.Setup!;
                Assert.Null((await Service(db).EnableAsync(tenant.Id, live.Id, "enable-live", CancellationToken.None)).Error);
                await db.WebhookSubscriptions.Where(row => row.ConnectionId == test.Id).ExecuteUpdateAsync(row => row.SetProperty(x => x.LastReceivedAt, fixture.TimeProvider.GetUtcNow()));
                await db.PlatformConnections.Where(row => row.Id == test.Id).ExecuteUpdateAsync(row => row.SetProperty(x => x.Status, "DISABLED"));
            }

            await using (var db = fixture.CreateContext())
            {
                var offered = (await Service(db).StatusAsync(tenant.Id, live.Id, "status", CancellationToken.None)).Value!.AdoptableFrom;
                Assert.Equal("Test (SIT)", offered?.Environment);
                var moved = await Service(db).AdoptFromInactiveAsync(tenant.Id, live.Id, "adopt", CancellationToken.None);
                Assert.Null(moved.Error);
                // Waiting for the live store's first notification; the test deliveries do not count, and the live
                // connection's own definition is kept to restore.
                Assert.Equal("WAITING", moved.Value!.State);
                Assert.StartsWith($"https://panel.ravencia.com/api/v1/hooks/{test.PublicId:D}/", moved.Value.Endpoint);
                Assert.NotNull(moved.Value.PreviousPreparedAt);
                Assert.Null(moved.Value.AdoptableFrom);
                Assert.Equal("WEBHOOK_ADOPTABLE_MISSING", (await Service(db).AdoptFromInactiveAsync(tenant.Id, live.Id, "adopt-again", CancellationToken.None)).Error?.Code);
            }

            // Hepsiburada calls the address and password it was given; the live connection takes the notification.
            await using (var db = fixture.CreateContext())
            {
                var receiver = new MarketplaceWebhookService(db, hasher, new MarketplaceHub.Infrastructure.Adapters.Hepsiburada.HepsiburadaWebhookVerifier(db, dataProtection), fixture.TimeProvider);
                var headers = new Dictionary<string, string> { ["Authorization"] = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{given.Username}:{given.Password}")), [WebhookEventPath.Header] = "lineitems/b17553de/cancel" };
                var received = await receiver.ReceiveAsync(test.PublicId, given.BaseUrl.Split('/').Last(), Encoding.UTF8.GetBytes("""{"orderNumber":"0123456789","id":"b17553de","cancelledBy":"Customer"}"""), headers, "webhook-adopted", CancellationToken.None);
                Assert.Null(received.Error);
                Assert.True(await db.IntegrationJobs.AnyAsync(job => job.TenantId == tenant.Id && job.ConnectionId == live.Id));
                // The live connection's own address does not take that route token.
                Assert.Equal(404, (await receiver.ReceiveAsync(live.PublicId, given.BaseUrl.Split('/').Last(), Encoding.UTF8.GetBytes("{}"), headers, "webhook-own-address", CancellationToken.None)).Error?.Status);
                // The test store's feed still reaching the moved address is acknowledged and dropped, and the panel told.
                var jobs = await db.IntegrationJobs.CountAsync(job => job.TenantId == tenant.Id);
                var orderHeaders = new Dictionary<string, string>(headers) { [WebhookEventPath.Header] = "orders" };
                var foreign = await receiver.ReceiveAsync(test.PublicId, given.BaseUrl.Split('/').Last(), Encoding.UTF8.GetBytes($$"""{"items":[{"orderNumber":"9","merchantId":"{{test.ExternalStoreId}}"}]}"""), orderHeaders, "webhook-foreign", CancellationToken.None);
                Assert.Null(foreign.Error);
                Assert.False(foreign.Value);
                Assert.Equal(jobs, await db.IntegrationJobs.CountAsync(job => job.TenantId == tenant.Id));
                Assert.True(await db.OperationalIssues.AnyAsync(issue => issue.TenantId == tenant.Id && issue.DedupeKey.EndsWith("WEBHOOK_MERCHANT_MISMATCH")));
            }
        }
        finally
        {
            await using var cleanupDb = fixture.CreateContext();
            await cleanupDb.OperationalIssues.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.InboxMessages.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.IntegrationJobs.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.WebhookSubscriptions.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task InstantNotifications_HepsiburadaRestoresTheDefinitionItWasGivenOverAnUnusedNewOne()
    {
        var tenant = NewTenant("hb-restore");
        var connection = NewQuestionConnection(tenant);
        connection.PlatformCode = "HEPSIBURADA";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Marketplace:PublicBaseUrl"] = "https://panel.ravencia.com" }).Build();
        var hasher = new TokenHasher(new byte[32]);

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using var db = fixture.CreateContext();
            var service = new InstantNotificationService(db, new RecordingWebhookPort(), hasher, new EphemeralDataProtectionProvider(), configuration, fixture.TimeProvider, NullLogger<InstantNotificationService>.Instance);
            var given = await service.EnableAsync(tenant.Id, connection.Id, "enable", CancellationToken.None);
            Assert.Null((await service.StatusAsync(tenant.Id, connection.Id, "status", CancellationToken.None)).Value!.PreviousPreparedAt);

            // Closed and prepared again before Hepsiburada was given the new details.
            await service.DisableAsync(tenant.Id, connection.Id, "disable", CancellationToken.None);
            var prepared = await service.EnableAsync(tenant.Id, connection.Id, "enable-again", CancellationToken.None);
            Assert.NotEqual(given.Value!.Setup!.BaseUrl, prepared.Value!.Setup!.BaseUrl);
            Assert.NotNull((await service.StatusAsync(tenant.Id, connection.Id, "status", CancellationToken.None)).Value!.PreviousPreparedAt);

            // The click carries the definition the panel showed: another one (or none) is refused and nothing changes.
            var shown = (await service.StatusAsync(tenant.Id, connection.Id, "status", CancellationToken.None)).Value!.PreviousPreparedAt!.Value;
            foreach (var stale in new DateTimeOffset?[] { shown.AddMilliseconds(-1), null })
            {
                var refused = await service.RestorePreviousAsync(tenant.Id, connection.Id, stale, "restore-stale", CancellationToken.None);
                Assert.Equal((InstantNotificationService.PreviousChangedCode, 409), (refused.Error?.Code, refused.Error?.Status));
                Assert.StartsWith("Öneri Değişti, Yeniden Bakın", refused.Error!.Message);
                db.ChangeTracker.Clear();
                Assert.Equal(hasher.Hash(prepared.Value!.Setup!.BaseUrl.Split('/').Last()), (await db.WebhookSubscriptions.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.Status == "ACTIVE")).RouteTokenHash);
            }

            var restored = await RestoreOfferedAsync(service, tenant.Id, connection.Id, "restore");

            Assert.Null(restored.Error);
            Assert.Equal("WAITING", restored.Value!.State);
            Assert.Null(restored.Value.PreviousPreparedAt);
            var active = await db.WebhookSubscriptions.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.Status == "ACTIVE");
            Assert.Equal(hasher.Hash(given.Value.Setup.BaseUrl.Split('/').Last()), active.RouteTokenHash);
            Assert.Equal("WEBHOOK_PREVIOUS_MISSING", (await RestoreOfferedAsync(service, tenant.Id, connection.Id, "restore-again")).Error?.Code);
        }
        finally
        {
            await using var cleanupDb = fixture.CreateContext();
            await cleanupDb.WebhookSubscriptions.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    // Live 19-23 Nov 2026: the definition Hepsiburada delivered to was closed (Webhook'u Kapat) and "Önceki Tanımı Geri
    // Yükle" brought back a newer one that had never received anything, so Hepsiburada's calls kept ending in 404.
    [PostgreSqlFact]
    public async Task InstantNotifications_HepsiburadaRestoresTheDefinitionThatReceivedNotificationsNotTheNewestOne()
    {
        var tenant = NewTenant("hb-restore-used");
        var connection = NewQuestionConnection(tenant);
        connection.PlatformCode = "HEPSIBURADA";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Marketplace:PublicBaseUrl"] = "https://panel.ravencia.com" }).Build();
        var hasher = new TokenHasher(new byte[32]);

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using var db = fixture.CreateContext();
            var service = new InstantNotificationService(db, new RecordingWebhookPort(), hasher, new EphemeralDataProtectionProvider(), configuration, fixture.TimeProvider, NullLogger<InstantNotificationService>.Instance);
            // Whole seconds: PostgreSQL keeps microseconds.
            var lastNotification = DateTimeOffset.FromUnixTimeSeconds(fixture.TimeProvider.GetUtcNow().AddDays(-4).ToUnixTimeSeconds());
            async Task<Guid> PrepareAndCloseAsync(string name, DateTimeOffset? receivedAt)
            {
                // Version 7 ids order by the millisecond they were made in.
                await Task.Delay(5);
                Assert.Null((await service.EnableAsync(tenant.Id, connection.Id, name, CancellationToken.None)).Error);
                var id = await db.WebhookSubscriptions.Where(x => x.TenantId == tenant.Id && x.Status == "ACTIVE").Select(x => x.Id).SingleAsync();
                if (receivedAt is not null)
                    await db.WebhookSubscriptions.Where(x => x.Id == id).ExecuteUpdateAsync(x => x.SetProperty(row => row.LastReceivedAt, receivedAt));
                db.ChangeTracker.Clear();
                Assert.Null((await service.DisableAsync(tenant.Id, connection.Id, $"{name}-close", CancellationToken.None)).Error);
                return id;
            }
            var older = await PrepareAndCloseAsync("unused-older", null);
            var used = await PrepareAndCloseAsync("used", lastNotification);
            var newest = await PrepareAndCloseAsync("unused-newest", null);
            // As the live rows of 19-23 Nov: closed before the panel kept why (no reason).
            await db.WebhookSubscriptions.Where(x => x.TenantId == tenant.Id).ExecuteUpdateAsync(x => x.SetProperty(row => row.ClosedReason, (string?)null).SetProperty(row => row.ClosedAt, (DateTimeOffset?)null));
            db.ChangeTracker.Clear();

            // Off, three closed definitions: the one Hepsiburada delivered to is offered and restored, not the newest.
            var offered = (await service.StatusAsync(tenant.Id, connection.Id, "status", CancellationToken.None)).Value!;
            Assert.Equal("OFF", offered.State);
            Assert.Equal(InstantNotificationService.PreparedAt(used), offered.PreviousPreparedAt);
            Assert.Equal(lastNotification, offered.PreviousLastReceivedAt);
            var restored = await RestoreOfferedAsync(service, tenant.Id, connection.Id, "restore");
            Assert.Null(restored.Error);
            Assert.Equal(used, (await db.WebhookSubscriptions.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.Status == "ACTIVE")).Id);
            // It receives: it is not swapped for another one.
            Assert.Equal(409, (await RestoreOfferedAsync(service, tenant.Id, connection.Id, "restore-in-use")).Error?.Status);

            // An unused definition is active (older than the used one): the used one is still offered and restored.
            await db.WebhookSubscriptions.Where(x => x.TenantId == tenant.Id).ExecuteUpdateAsync(x => x.SetProperty(row => row.Status, row => row.Id == older ? "ACTIVE" : "DELETED"));
            db.ChangeTracker.Clear();
            Assert.Equal(InstantNotificationService.PreparedAt(used), (await service.StatusAsync(tenant.Id, connection.Id, "status-older", CancellationToken.None)).Value!.PreviousPreparedAt);
            Assert.Null((await RestoreOfferedAsync(service, tenant.Id, connection.Id, "restore-over-older")).Error);
            Assert.Equal(used, (await db.WebhookSubscriptions.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.Status == "ACTIVE")).Id);

            // The live state of 23 Nov: the newest unused one was restored by mistake; pressing again brings the used one back.
            await db.WebhookSubscriptions.Where(x => x.TenantId == tenant.Id).ExecuteUpdateAsync(x => x.SetProperty(row => row.Status, row => row.Id == newest ? "ACTIVE" : "DELETED"));
            db.ChangeTracker.Clear();
            Assert.Null((await RestoreOfferedAsync(service, tenant.Id, connection.Id, "restore-over-newest")).Error);
            var rows = await db.WebhookSubscriptions.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToDictionaryAsync(x => x.Id, x => x.Status);
            Assert.Equal("ACTIVE", rows[used]);
            Assert.Equal("DELETED", rows[newest]);
            Assert.Equal("DELETED", rows[older]);

            // Another tenant does not reach the connection.
            Assert.Equal(404, (await RestoreOfferedAsync(service, Guid.NewGuid(), connection.Id, "restore-other-tenant")).Error?.Status);
        }
        finally
        {
            await using var cleanupDb = fixture.CreateContext();
            await cleanupDb.OperationalIssues.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.WebhookSubscriptions.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    // Live 19-23 Nov 2026: the definition moved from a (since deleted) test connection was closed and Hepsiburada's calls to
    // it were refused for four days without a trace on the panel.
    [PostgreSqlFact]
    public async Task InstantNotifications_CallsToAClosedMovedDefinitionLeaveARefusalAndAWarningThatCloses()
    {
        var tenant = NewTenant("hb-closed-called");
        var live = NewQuestionConnection(tenant);
        live.PlatformCode = "HEPSIBURADA";
        live.Environment = "PRODUCTION";
        var test = NewQuestionConnection(tenant);
        test.PlatformCode = "HEPSIBURADA";
        test.Environment = "STAGE";
        test.ExternalStoreId = $"{live.ExternalStoreId}-sit";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Marketplace:PublicBaseUrl"] = "https://panel.ravencia.com" }).Build();
        var dataProtection = new EphemeralDataProtectionProvider();
        var hasher = new TokenHasher(new byte[32]);

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.AddRange(live, test);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using var db = fixture.CreateContext();
            var service = new InstantNotificationService(db, new RecordingWebhookPort(), hasher, dataProtection, configuration, fixture.TimeProvider, NullLogger<InstantNotificationService>.Instance);
            var receiver = new MarketplaceWebhookService(db, hasher, new MarketplaceHub.Infrastructure.Adapters.Hepsiburada.HepsiburadaWebhookVerifier(db, dataProtection), fixture.TimeProvider);
            var token = (await service.EnableAsync(tenant.Id, test.Id, "enable-test", CancellationToken.None)).Value!.Setup!.BaseUrl.Split('/').Last();
            await db.PlatformConnections.Where(row => row.Id == test.Id).ExecuteUpdateAsync(row => row.SetProperty(x => x.Status, "DISABLED"));
            Assert.Null((await service.AdoptFromInactiveAsync(tenant.Id, live.Id, "adopt", CancellationToken.None)).Error);
            // The test connection is gone; the moved definition is closed by hand.
            await db.PlatformConnections.Where(row => row.Id == test.Id).ExecuteUpdateAsync(row => row.SetProperty(x => x.Status, "DELETED"));
            db.ChangeTracker.Clear();
            Assert.Null((await service.DisableAsync(tenant.Id, live.Id, "close", CancellationToken.None)).Error);
            var moved = await db.WebhookSubscriptions.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.RoutePublicId == test.PublicId);
            Assert.Equal(WebhookCloseReasons.Manual, moved.ClosedReason);
            var issueKey = MarketplaceWebhookService.RejectedPrefix(live.Id) + MarketplaceWebhookService.CallsRejectedCode;

            // An address that names nothing leaves no trace.
            Assert.Null(await receiver.NoteRouteRefusedAsync(Guid.NewGuid(), token, CancellationToken.None));
            Assert.False(await db.OperationalIssues.AnyAsync(x => x.TenantId == tenant.Id));

            // Hepsiburada calls the closed definition's address: the row and a warning keep it.
            Assert.Equal(MarketplaceWebhookService.CallsRejectedCode, await receiver.NoteRouteRefusedAsync(test.PublicId, token, CancellationToken.None));
            Assert.NotNull((await db.WebhookSubscriptions.AsNoTracking().SingleAsync(x => x.Id == moved.Id)).LastRefusedAt);
            var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.DedupeKey == issueKey);
            Assert.Equal(IssueStatus.Open, issue.Status);
            Assert.Equal(MarketplaceWebhookService.CallsRejectedCode, issue.Code);
            // A second call within the minute adds nothing.
            await receiver.NoteRouteRefusedAsync(test.PublicId, token, CancellationToken.None);
            Assert.Equal(1, (await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.DedupeKey == issueKey)).OccurrenceCount);

            // The panel says calls come while it is off, and offers that definition, naming that it was closed by hand.
            var status = (await service.StatusAsync(tenant.Id, live.Id, "status", CancellationToken.None)).Value!;
            Assert.Equal(InstantNotificationService.CalledWhileOffState, status.State);
            Assert.StartsWith("Bu adrese istek geliyor (son: ", status.Message);
            Assert.Equal(InstantNotificationService.PreparedAt(moved.Id), status.PreviousPreparedAt);
            Assert.NotNull(status.PreviousLastRefusedAt);
            Assert.NotNull(status.PreviousClosedByHandAt);

            // A day without calls closes the warning in the hourly upkeep.
            var dayAgo = fixture.TimeProvider.GetUtcNow().AddHours(-25);
            await db.OperationalIssues.Where(x => x.DedupeKey == issueKey && x.TenantId == tenant.Id).ExecuteUpdateAsync(x => x.SetProperty(row => row.LastSeenAt, dayAgo));
            await service.RetryConnectionWebhooksAsync(CancellationToken.None);
            Assert.Equal(IssueStatus.Resolved, (await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.DedupeKey == issueKey && x.TenantId == tenant.Id)).Status);

            // A call opens it again; restoring the called definition closes it, and the address takes deliveries again.
            await receiver.NoteRouteRefusedAsync(test.PublicId, token, CancellationToken.None);
            Assert.Equal(IssueStatus.Open, (await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.DedupeKey == issueKey && x.TenantId == tenant.Id)).Status);
            db.ChangeTracker.Clear();
            var restored = await RestoreOfferedAsync(service, tenant.Id, live.Id, "restore");
            Assert.Null(restored.Error);
            Assert.Equal("WAITING", restored.Value!.State);
            Assert.Equal(IssueStatus.Resolved, (await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.DedupeKey == issueKey && x.TenantId == tenant.Id)).Status);
            Assert.Equal("ACTIVE", (await db.WebhookSubscriptions.AsNoTracking().SingleAsync(x => x.Id == moved.Id)).Status);
        }
        finally
        {
            await using var cleanupDb = fixture.CreateContext();
            await cleanupDb.OperationalIssues.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.WebhookSubscriptions.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    // A random address (no connection, no definition) costs one lookup (two before B14B-W01) and no write.
    [PostgreSqlFact]
    public async Task Webhooks_ARefusedAddressThatNamesNothingCostsOneQueryAndNoWrite()
    {
        var counter = new CommandCounter();
        await using var db = fixture.CreateContextWith(counter);
        var receiver = new MarketplaceWebhookService(db, new TokenHasher(new byte[32]), new MarketplaceHub.Infrastructure.Adapters.Hepsiburada.HepsiburadaWebhookVerifier(db, new EphemeralDataProtectionProvider()), fixture.TimeProvider);

        Assert.Null(await receiver.NoteRouteRefusedAsync(Guid.NewGuid(), "random-token", CancellationToken.None));

        Assert.Equal(1, counter.Count);
        Assert.Equal(0, counter.Writes);
    }

    // B14B-W01 and its review: a connection's public id is no secret. A caller with a token no definition of it has (open or
    // closed) gets the mismatch code for the endpoint's log line; the calls are counted in memory and only
    // WebhookWrongTokenSignal.Threshold of them within its window leave one record per connection, refreshed at most hourly,
    // worded as of an unverified source, never naming the token, closed after a quiet day. Single calls write nothing. A
    // call with a closed definition's token is recorded at once (InstantNotifications_CallsToAClosedMovedDefinitionLeaveARefusalAndAWarningThatCloses above).
    [PostgreSqlFact]
    public async Task Webhooks_WrongTokensForAKnownAddressLeaveOneBoundedRecordOnlyAfterRepeatedCalls()
    {
        var tenant = NewTenant("wrong-token");
        var connection = NewQuestionConnection(tenant);
        connection.PlatformCode = "TRENDYOL";
        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            await seedDb.SaveChangesAsync();
        }
        try
        {
            var counter = new CommandCounter();
            await using var db = fixture.CreateContextWith(counter);
            var signal = new WebhookWrongTokenSignal(fixture.TimeProvider);
            var receiver = new MarketplaceWebhookService(db, new TokenHasher(new byte[32]), new MarketplaceHub.Infrastructure.Adapters.Hepsiburada.HepsiburadaWebhookVerifier(db, new EphemeralDataProtectionProvider()), fixture.TimeProvider, signal);
            var issueKey = MarketplaceWebhookService.RejectedPrefix(connection.Id) + MarketplaceWebhookService.RouteTokenMismatchCode;

            for (var call = 1; call < WebhookWrongTokenSignal.Threshold; call++)
                Assert.Equal(MarketplaceWebhookService.RouteTokenMismatchCode, await receiver.NoteRouteRefusedAsync(connection.PublicId, $"guessed-{call}", CancellationToken.None));
            // Two lookups a call (the address, then the closed definitions), never a write, below the threshold.
            Assert.Equal(2 * (WebhookWrongTokenSignal.Threshold - 1), counter.Count);
            Assert.Equal(0, counter.Writes);
            await using (var check = fixture.CreateContext())
                Assert.False(await check.OperationalIssues.AnyAsync(x => x.TenantId == tenant.Id));

            Assert.Equal(MarketplaceWebhookService.RouteTokenMismatchCode, await receiver.NoteRouteRefusedAsync(connection.PublicId, "guessed-secret-value", CancellationToken.None));
            var writes = counter.Writes;
            Assert.True(writes > 0);
            await using (var check = fixture.CreateContext())
            {
                var issue = await check.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
                Assert.Equal((issueKey, IssueStatus.Open, 1), (issue.DedupeKey, issue.Status, issue.OccurrenceCount));
                Assert.Contains("kaynağı doğrulanmamış", issue.Summary, StringComparison.Ordinal);
                Assert.DoesNotContain("guessed", issue.Summary, StringComparison.Ordinal);
            }
            // The calls go on within the hour: nothing more is written.
            for (var call = 0; call < 20; call++) await receiver.NoteRouteRefusedAsync(connection.PublicId, $"again-{call}", CancellationToken.None);
            Assert.Equal(writes, counter.Writes);

            // A quiet day closes it in the hourly upkeep.
            var dataProtection = new EphemeralDataProtectionProvider();
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Marketplace:PublicBaseUrl"] = "https://panel.ravencia.com" }).Build();
            await using (var upkeepDb = fixture.CreateContext())
            {
                await upkeepDb.OperationalIssues.Where(x => x.TenantId == tenant.Id && x.DedupeKey == issueKey).ExecuteUpdateAsync(x => x.SetProperty(row => row.LastSeenAt, fixture.TimeProvider.GetUtcNow().AddHours(-25)));
                await new InstantNotificationService(upkeepDb, new RecordingWebhookPort(), new TokenHasher(new byte[32]), dataProtection, configuration, fixture.TimeProvider, NullLogger<InstantNotificationService>.Instance).RetryConnectionWebhooksAsync(CancellationToken.None);
                Assert.Equal(IssueStatus.Resolved, (await upkeepDb.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.DedupeKey == issueKey)).Status);
            }
        }
        finally
        {
            await using var cleanupDb = fixture.CreateContext();
            await cleanupDb.OperationalIssues.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    private sealed class CommandCounter : DbCommandInterceptor
    {
        public int Count { get; private set; }
        public int Writes { get; private set; }
        private void Seen(DbCommand command)
        {
            Count++;
            if (System.Text.RegularExpressions.Regex.IsMatch(command.CommandText, @"^\s*(INSERT|UPDATE|DELETE)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Multiline)) Writes++;
        }
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) { Seen(command); return base.ReaderExecutingAsync(command, eventData, result, cancellationToken); }
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) { Seen(command); return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken); }
        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default) { Seen(command); return base.ScalarExecutingAsync(command, eventData, result, cancellationToken); }
    }

    // A definition the user closed by hand is not offered over one prepared in the last day, even while calls come to its
    // address (anyone who knows the address can make them).
    [PostgreSqlFact]
    public async Task InstantNotifications_HepsiburadaDoesNotOfferADefinitionClosedByHandOverAFreshOneEvenWhileItsAddressIsCalled()
    {
        var tenant = NewTenant("hb-closed-by-hand");
        var connection = NewQuestionConnection(tenant);
        connection.PlatformCode = "HEPSIBURADA";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Marketplace:PublicBaseUrl"] = "https://panel.ravencia.com" }).Build();
        var dataProtection = new EphemeralDataProtectionProvider();
        var hasher = new TokenHasher(new byte[32]);

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using var db = fixture.CreateContext();
            var service = new InstantNotificationService(db, new RecordingWebhookPort(), hasher, dataProtection, configuration, fixture.TimeProvider, NullLogger<InstantNotificationService>.Instance);
            var receiver = new MarketplaceWebhookService(db, hasher, new MarketplaceHub.Infrastructure.Adapters.Hepsiburada.HepsiburadaWebhookVerifier(db, dataProtection), fixture.TimeProvider);
            // A received notifications and was closed on purpose; B was prepared right after and given to Hepsiburada.
            var oldToken = (await service.EnableAsync(tenant.Id, connection.Id, "enable-a", CancellationToken.None)).Value!.Setup!.BaseUrl.Split('/').Last();
            await db.WebhookSubscriptions.Where(x => x.TenantId == tenant.Id).ExecuteUpdateAsync(x => x.SetProperty(row => row.LastReceivedAt, fixture.TimeProvider.GetUtcNow().AddDays(-2)));
            db.ChangeTracker.Clear();
            Assert.Null((await service.DisableAsync(tenant.Id, connection.Id, "close-a", CancellationToken.None)).Error);
            await Task.Delay(5);
            Assert.Null((await service.EnableAsync(tenant.Id, connection.Id, "enable-b", CancellationToken.None)).Error);
            var fresh = await db.WebhookSubscriptions.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.Status == "ACTIVE");

            Assert.Null((await service.StatusAsync(tenant.Id, connection.Id, "status", CancellationToken.None)).Value!.PreviousPreparedAt);
            Assert.Equal("WEBHOOK_PREVIOUS_MISSING", (await RestoreOfferedAsync(service, tenant.Id, connection.Id, "restore")).Error?.Code);
            Assert.Equal(fresh.Id, (await db.WebhookSubscriptions.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.Status == "ACTIVE")).Id);

            // Calls come to A's address: anyone who has it can make them, so they do not set A before the fresh B. The panel
            // warns that calls come and offers nothing; B stays.
            Assert.Equal(MarketplaceWebhookService.CallsRejectedCode, await receiver.NoteRouteRefusedAsync(connection.PublicId, oldToken, CancellationToken.None));
            db.ChangeTracker.Clear();
            var called = (await service.StatusAsync(tenant.Id, connection.Id, "status-called", CancellationToken.None)).Value!;
            Assert.Equal(InstantNotificationService.CalledWhileOffState, called.State);
            Assert.StartsWith("Bu adrese istek geliyor (son: ", called.Message);
            Assert.DoesNotContain("Hepsiburada", called.Message);
            Assert.Null(called.PreviousPreparedAt);
            Assert.Equal("WEBHOOK_PREVIOUS_MISSING", (await RestoreOfferedAsync(service, tenant.Id, connection.Id, "restore-called")).Error?.Code);
            Assert.Equal(fresh.Id, (await db.WebhookSubscriptions.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.Status == "ACTIVE")).Id);
        }
        finally
        {
            await using var cleanupDb = fixture.CreateContext();
            await cleanupDb.OperationalIssues.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.WebhookSubscriptions.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    // Önceki Tanımı Geri Yükle as the panel sends it: with the definition the status it just read offered.
    private static async Task<ServiceResult<InstantNotificationView>> RestoreOfferedAsync(InstantNotificationService service, Guid tenantId, Guid connectionId, string correlationId) =>
        await service.RestorePreviousAsync(tenantId, connectionId, (await service.StatusAsync(tenantId, connectionId, correlationId, CancellationToken.None)).Value?.PreviousPreparedAt, correlationId, CancellationToken.None);

    private sealed class RecordingWebhookPort : IWebhookRegistrationPort
    {
        public string? CreatedUrl { get; private set; }
        public string? CreatedUsername { get; private set; }
        public string? CreatedPassword { get; private set; }
        public string? DeletedId { get; private set; }

        public Task<AdapterResult<IReadOnlyList<RemoteWebhook>>> ListWebhooksAsync(AdapterContext context, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<IReadOnlyList<RemoteWebhook>>.Success(CreatedUrl is null || DeletedId is not null ? [] : [new RemoteWebhook("remote-webhook-1", CreatedUrl, "ACTIVE", CreatedUsername)]));

        public Task<AdapterResult<string>> CreateWebhookAsync(AdapterContext context, string url, string username, string password, CancellationToken cancellationToken)
        {
            (CreatedUrl, CreatedUsername, CreatedPassword) = (url, username, password);
            return Task.FromResult(AdapterResult<string>.Success("remote-webhook-1"));
        }

        public Task<AdapterResult<bool>> DeleteWebhookAsync(AdapterContext context, string externalId, CancellationToken cancellationToken)
        {
            DeletedId = externalId;
            return Task.FromResult(AdapterResult<bool>.Success(true));
        }

        public Task<AdapterResult<bool>> ActivateWebhookAsync(AdapterContext context, string externalId, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<bool>.Success(true));
    }

    // GET /connections/{id}/instant-notifications keeps the marketplace's webhook list for a minute (WebhookStatusCache):
    // the second read does not ask the marketplace, a change the panel makes there does, another tenant's connection is
    // asked on its own and a failed read is asked again and still shows UNKNOWN.
    [PostgreSqlFact]
    public async Task InstantNotifications_StatusKeepsTheMarketplaceAnswerForAMinuteUntilTheUserChangesIt()
    {
        var tenant = NewTenant("webhook-status-cache");
        var otherTenant = NewTenant("webhook-status-cache-other");
        var connection = NewQuestionConnection(tenant);
        var otherConnection = NewQuestionConnection(otherTenant);
        // The server's external write switch on too: opening and closing a Trendyol webhook obeys both (owner, 11 Dec 2026).
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Marketplace:PublicBaseUrl"] = "https://panel.ravencia.com", ["FeatureFlags:ExternalWrites"] = "true" }).Build();
        var hasher = new TokenHasher(new byte[32]);
        var cache = new WebhookStatusCache(new MemoryCache(new MemoryCacheOptions { SizeLimit = 100 }));
        var port = new CountingWebhookPort();

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.AddRange(tenant, otherTenant);
            seedDb.PlatformConnections.AddRange(connection, otherConnection);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using var db = fixture.CreateContext();
            var service = new InstantNotificationService(db, port, hasher, new EphemeralDataProtectionProvider(), configuration, fixture.TimeProvider, NullLogger<InstantNotificationService>.Instance, cache);
            Task<ServiceResult<InstantNotificationView>> StatusAsync(Tenant owner, PlatformConnection of) => service.StatusAsync(owner.Id, of.Id, "status", CancellationToken.None);
            Assert.Null((await service.EnableAsync(tenant.Id, connection.Id, "enable", CancellationToken.None)).Error);
            Assert.Null((await service.EnableAsync(otherTenant.Id, otherConnection.Id, "enable-other", CancellationToken.None)).Error);

            var before = port.ListCalls;
            var first = await StatusAsync(tenant, connection);
            var second = await StatusAsync(tenant, connection);
            Assert.Equal(before + 1, port.ListCalls);
            Assert.Equal(first.Value!.State, second.Value!.State);

            // Another tenant's connection is read on its own.
            await StatusAsync(otherTenant, otherConnection);
            Assert.Equal(before + 2, port.ListCalls);

            // Closing and opening again at the marketplace: the next status asks the marketplace.
            Assert.Null((await service.DisableAsync(tenant.Id, connection.Id, "disable", CancellationToken.None)).Error);
            Assert.Null((await service.EnableAsync(tenant.Id, connection.Id, "enable-again", CancellationToken.None)).Error);
            var listsBefore = port.ListCalls;
            await StatusAsync(tenant, connection);
            Assert.Equal(listsBefore + 1, port.ListCalls);
            // A change at the marketplace by another tenant's action also clears it (it is never served stale).
            await StatusAsync(otherTenant, otherConnection);
            Assert.Equal(listsBefore + 2, port.ListCalls);

            // A failed read is not kept: asked again, UNKNOWN both times.
            cache.InvalidateAll();
            port.Fail = true;
            var failed = await StatusAsync(tenant, connection);
            var failedAgain = await StatusAsync(tenant, connection);
            Assert.Equal(listsBefore + 4, port.ListCalls);
            Assert.Equal(("UNKNOWN", "UNKNOWN"), (failed.Value!.State, failedAgain.Value!.State));
            port.Fail = false;
            await StatusAsync(tenant, connection);
            await StatusAsync(tenant, connection);
            Assert.Equal(listsBefore + 5, port.ListCalls);
        }
        finally
        {
            await using var cleanupDb = fixture.CreateContext();
            foreach (var id in new[] { tenant.Id, otherTenant.Id })
            {
                await cleanupDb.WebhookSubscriptions.Where(row => row.TenantId == id).ExecuteDeleteAsync();
                await DeleteInvoiceTestTenantAsync(id);
            }
        }
    }

    private sealed class CountingWebhookPort : IWebhookRegistrationPort
    {
        private readonly HashSet<string> registered = new(StringComparer.Ordinal);
        private int next;
        public int ListCalls { get; private set; }
        public bool Fail { get; set; }

        public Task<AdapterResult<IReadOnlyList<RemoteWebhook>>> ListWebhooksAsync(AdapterContext context, CancellationToken cancellationToken)
        {
            ListCalls++;
            return Task.FromResult(Fail
                ? AdapterResult<IReadOnlyList<RemoteWebhook>>.Failure(new(AdapterErrorClass.Remote5xx, "TEST_DOWN", "Pazaryeri yanıt vermedi.", null, null, null))
                : AdapterResult<IReadOnlyList<RemoteWebhook>>.Success(registered.Select(id => new RemoteWebhook(id, null, "ACTIVE", null)).ToList()));
        }

        public Task<AdapterResult<string>> CreateWebhookAsync(AdapterContext context, string url, string username, string password, CancellationToken cancellationToken)
        {
            var id = $"remote-webhook-{++next}";
            registered.Add(id);
            return Task.FromResult(AdapterResult<string>.Success(id));
        }

        public Task<AdapterResult<bool>> DeleteWebhookAsync(AdapterContext context, string externalId, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<bool>.Success(registered.Remove(externalId)));

        public Task<AdapterResult<bool>> ActivateWebhookAsync(AdapterContext context, string externalId, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<bool>.Success(true));
    }

    [PostgreSqlFact]
    public async Task ExternalEffectReconcile_ReadsTheMarketplaceAndCompletesOrReleasesThePickingEffect()
    {
        var tenant = NewTenant("external-effect-reconcile");
        var connection = NewQuestionConnection(tenant);
        RemoteOrder RemoteWith(string rawStatus, int minutesAgo)
        {
            var package = new RemotePackage("effect-package", null, rawStatus, fixture.Now.AddMinutes(-minutesAgo), null, null,
                [new RemotePackageAllocation("effect-line", 1m, 0m, 0m, 0m, 0m)], GrossAmount: 100m, NetAmount: 100m);
            return new RemoteOrder("effect-order", "effect-order", fixture.Now.AddDays(-1), fixture.Now.AddMinutes(-minutesAgo), "TRY", 100m, 0m, 100m, "{}", "{}", "{}",
                [new RemoteOrderLine("effect-line", "SKU-1", "SKU-1", "Test ürün", 1m, 100m, 10m, rawStatus)], [package], "{}");
        }
        var port = new SwitchableOrderPort(RemoteWith("Created", 10));

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            async Task<JobExecutionResult> RunAsync(string jobType, string payload)
            {
                await using var processorDb = fixture.CreateContext();
                var processor = new MarketplaceJobProcessor(
                    processorDb,
                    null!, null!, null!, null!, port, null!, null!, null!, null!, null!,
                    new ConfigurationBuilder().Build(), fixture.TimeProvider);
                return await processor.ProcessAsync(tenant.Id, connection.Id, jobType, payload, "external-effect-reconcile", CancellationToken.None);
            }
            async Task<ExternalEffectRecord> EffectAsync(string key)
            {
                await using var db = fixture.CreateContext();
                var packageId = await db.ShipmentPackages.Where(x => x.TenantId == tenant.Id && x.ExternalPackageId == "effect-package").Select(x => x.Id).SingleAsync();
                var effect = new ExternalEffectRecord { Id = Guid.CreateVersion7(), TenantId = tenant.Id, EffectType = "TRENDYOL_INSTANT_PICKING", IdempotencyKey = key, CreatedAt = fixture.Now.AddMinutes(-5), ConnectionId = connection.Id, TargetId = packageId, Action = "PICKING" };
                db.ExternalEffectRecords.Add(effect);
                await db.SaveChangesAsync();
                return effect;
            }

            Assert.True((await RunAsync(MarketplaceJobTypes.OrderSync, """{"externalOrderId":"effect-order","full":false}""")).Succeeded);

            // Trendyol still shows the package as new five minutes later: the effect is released.
            var notApplied = await EffectAsync("not-applied");
            Assert.True((await RunAsync(MarketplaceJobTypes.ExternalEffectReconcile, $$"""{"effectId":"{{notApplied.Id}}"}""")).Succeeded);
            await using (var db = fixture.CreateContext())
                Assert.False(await db.ExternalEffectRecords.AnyAsync(x => x.Id == notApplied.Id));

            // Trendyol shows the package being picked: the effect is completed and the package updated.
            var applied = await EffectAsync("applied");
            port.Order = RemoteWith("Picking", 1);
            Assert.True((await RunAsync(MarketplaceJobTypes.ExternalEffectReconcile, $$"""{"effectId":"{{applied.Id}}"}""")).Succeeded);
            await using (var db = fixture.CreateContext())
            {
                var settled = await db.ExternalEffectRecords.AsNoTracking().SingleAsync(x => x.Id == applied.Id);
                Assert.Equal("APPLIED", settled.Outcome);
                Assert.NotNull(settled.CompletedAt);
                Assert.Equal(ShipmentPackageStatus.Processing, (await db.ShipmentPackages.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ExternalPackageId == "effect-package")).Status);
            }
        }
        finally
        {
            await using var cleanupDb = fixture.CreateContext();
            await cleanupDb.ExternalEffectRecords.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    // Q-2: a manual retry of a shipment action whose effect was closed as unresolved neither sends it again nor
    // succeeds unread. A split (no read can judge it) stays in manual review; a picking succeeds only once the
    // order read shows the package picked.
    [PostgreSqlFact]
    public async Task ShipmentActionRetry_DoesNotTakeAnUnresolvedEffectAsApplied()
    {
        var tenant = NewTenant("shipment-unresolved-effect");
        var connection = NewQuestionConnection(tenant);
        RemoteOrder RemoteWith(string rawStatus, int minutesAgo)
        {
            var package = new RemotePackage("unresolved-package", null, rawStatus, fixture.Now.AddMinutes(-minutesAgo), null, null,
                [new RemotePackageAllocation("unresolved-line", 1m, 0m, 0m, 0m, 0m)], GrossAmount: 100m, NetAmount: 100m);
            return new RemoteOrder("unresolved-order", "unresolved-order", fixture.Now.AddDays(-1), fixture.Now.AddMinutes(-minutesAgo), "TRY", 100m, 0m, 100m, "{}", "{}", "{}",
                [new RemoteOrderLine("unresolved-line", "SKU-1", "SKU-1", "Test ürün", 1m, 100m, 10m, rawStatus)], [package], "{}");
        }
        // Its ExecutePackageActionAsync throws: nothing here may send the action again.
        var port = new SwitchableOrderPort(RemoteWith("Created", 10));

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            async Task<JobExecutionResult> RunAsync(string jobType, string payload)
            {
                await using var processorDb = fixture.CreateContext();
                var processor = new MarketplaceJobProcessor(
                    processorDb,
                    null!, null!, null!, null!, port, null!, null!, null!, null!, null!,
                    new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build(), fixture.TimeProvider);
                return await processor.ProcessAsync(tenant.Id, connection.Id, jobType, payload, "shipment-unresolved-effect", CancellationToken.None);
            }
            async Task<(string Payload, Guid EffectId)> ReviewedActionAsync(string action, string? effectAction)
            {
                await using var db = fixture.CreateContext();
                var packageId = await db.ShipmentPackages.Where(x => x.TenantId == tenant.Id && x.ExternalPackageId == "unresolved-package").Select(x => x.Id).SingleAsync();
                var job = NewJob(tenant.Id);
                job.ConnectionId = connection.Id;
                job.JobType = MarketplaceJobTypes.ShipmentAction; job.Stamped();
                job.Status = JobStatus.ManualReview;
                job.PayloadJson = JsonSerializer.Serialize(new ShipmentActionJobPayload(job.Id, packageId, action, "{}"));
                var effect = new ExternalEffectRecord { Id = Guid.CreateVersion7(), TenantId = tenant.Id, EffectType = MarketplaceJobTypes.ShipmentAction, IdempotencyKey = job.EffectIdempotencyKey, CreatedAt = fixture.Now.AddDays(-8), CompletedAt = fixture.Now.AddDays(-1), Outcome = "UNRESOLVED", ConnectionId = connection.Id, TargetId = packageId, Action = effectAction };
                db.IntegrationJobs.Add(job);
                db.ExternalEffectRecords.Add(effect);
                await db.SaveChangesAsync();
                return (job.PayloadJson, effect.Id);
            }

            Assert.True((await RunAsync(MarketplaceJobTypes.OrderSync, """{"externalOrderId":"unresolved-order","full":false}""")).Succeeded);

            var (split, _) = await ReviewedActionAsync("SPLIT", null);
            var splitResult = await RunAsync(MarketplaceJobTypes.ShipmentAction, split);
            Assert.Equal(JobCompletionKind.ManualReview, splitResult.Kind);
            Assert.Equal("EXTERNAL_EFFECT_UNRESOLVED", splitResult.ErrorCode);

            var (picking, pickingEffectId) = await ReviewedActionAsync("PICKING", "PICKING");
            var stillNew = await RunAsync(MarketplaceJobTypes.ShipmentAction, picking);
            Assert.Equal(JobCompletionKind.ManualReview, stillNew.Kind);
            port.Order = RemoteWith("Picking", 1);
            Assert.True((await RunAsync(MarketplaceJobTypes.ShipmentAction, picking)).Succeeded);
            await using (var db = fixture.CreateContext())
                Assert.Equal("APPLIED", (await db.ExternalEffectRecords.AsNoTracking().SingleAsync(x => x.Id == pickingEffectId)).Outcome);
        }
        finally
        {
            await using var cleanupDb = fixture.CreateContext();
            await cleanupDb.ExternalEffectRecords.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.JobAttempts.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.IntegrationJobs.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    // Q-2: a manual retry of a return action whose effect was closed as unresolved does not mark the decision
    // submitted. It reads the claim once (never sends again): a claim still waiting keeps the job in manual
    // review and the decision failed; an accepted claim settles the decision and the job succeeds.
    [PostgreSqlFact]
    public async Task ReturnActionRetry_DoesNotTakeAnUnresolvedEffectAsSubmitted()
    {
        var tenant = NewTenant("return-unresolved-effect");
        var connection = NewQuestionConnection(tenant);
        var orderId = Guid.CreateVersion7();
        var order = NewInvoiceTestOrder(tenant.Id, connection.Id, orderId, "unresolved-return-order", isReturnClaim: false, fixture.Now);
        var orderLine = new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = orderId, ExternalLineId = "unresolved-return-line", Sku = "SKU-1", TitleSnapshot = "Test ürün", OrderedQuantity = 1, UnitPrice = 100, VatRate = 20, RawStatus = "Delivered" };
        var claim = NewReturnLifecycleClaim(tenant.Id, connection.Id, orderId, Guid.CreateVersion7(), "unresolved-claim", fixture.Now, hasCargo: false);
        claim.Status = ReturnClaimStatus.ActionRequired;
        claim.RawStatus = "WaitingInAction";
        var key = $"return-unresolved-{Guid.NewGuid():N}";
        var decision = new ReturnDecision { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ClaimId = claim.Id, Action = "APPROVE", IdempotencyKey = key, Status = "FAILED", ErrorCode = "EXTERNAL_EFFECT_UNRESOLVED", ActorUserId = Guid.CreateVersion7(), CreatedAt = fixture.Now.AddDays(-8), CompletedAt = fixture.Now.AddDays(-1) };
        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.Orders.Add(order);
            seedDb.OrderLines.Add(orderLine);
            seedDb.ReturnClaims.Add(claim);
            seedDb.ReturnLines.Add(new ReturnLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ClaimId = claim.Id, OrderLineId = orderLine.Id, ExternalLineId = "unresolved-return-line", Quantity = 1, RawStatus = "WaitingInAction" });
            seedDb.ReturnDecisions.Add(decision);
            seedDb.ExternalEffectRecords.Add(new ExternalEffectRecord { Id = Guid.CreateVersion7(), TenantId = tenant.Id, EffectType = MarketplaceJobTypes.ReturnAction, IdempotencyKey = key, CreatedAt = fixture.Now.AddDays(-8), CompletedAt = fixture.Now.AddDays(-1), Outcome = "UNRESOLVED", ConnectionId = connection.Id, TargetId = claim.Id, Action = "RETURN_APPROVE" });
            await seedDb.SaveChangesAsync();
        }

        try
        {
            async Task<JobExecutionResult> RetryAsync(ReadOnlyReturnTestPort port)
            {
                await using var db = fixture.CreateContext();
                var processor = new MarketplaceJobProcessor(
                    db, null!, null!, null!, null!, null!, null!, null!, port, null!, null!,
                    new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build(), fixture.TimeProvider);
                return await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ReturnAction, $$"""{"decisionId":"{{decision.Id}}"}""", "return-unresolved-effect", CancellationToken.None);
            }
            async Task<ReturnDecision> DecisionAsync()
            {
                await using var db = fixture.CreateContext();
                return await db.ReturnDecisions.AsNoTracking().SingleAsync(x => x.Id == decision.Id);
            }

            // Its ExecuteAsync throws: the retry may read the claim, never send the decision again.
            var waiting = new ReadOnlyReturnTestPort(fixture.Now, rawStatus: "WaitingInAction", externalOrderId: order.ExternalOrderId);
            var stillWaiting = await RetryAsync(waiting);
            Assert.Equal(JobCompletionKind.ManualReview, stillWaiting.Kind);
            Assert.Equal("EXTERNAL_EFFECT_UNRESOLVED", stillWaiting.ErrorCode);
            Assert.Equal(["unresolved-claim"], waiting.ReadCalls);
            Assert.Equal("FAILED", (await DecisionAsync()).Status);

            Assert.True((await RetryAsync(new ReadOnlyReturnTestPort(fixture.Now.AddMinutes(1), rawStatus: "Accepted", externalOrderId: order.ExternalOrderId))).Succeeded);
            Assert.Equal("SUCCEEDED", (await DecisionAsync()).Status);
        }
        finally
        {
            await using var cleanupDb = fixture.CreateContext();
            await cleanupDb.ExternalEffectRecords.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.ReturnDecisions.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.ReturnLines.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.OrderLines.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await DeleteReturnLifecycleTestTenantAsync(tenant.Id);
        }
    }

    private sealed class SwitchableOrderPort(RemoteOrder order) : IOrderPort
    {
        public RemoteOrder Order { get; set; } = order;

        public Task<AdapterResult<AdapterPageResult<RemoteOrder>>> PollAsync(AdapterContext context, OrderPollWindow window, AdapterPageRequest page, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<AdapterResult<RemoteOrder>> GetAsync(AdapterContext context, string externalOrderId, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<RemoteOrder>.Success(Order));
        public Task<AdapterResult<PackageActionResult>> ExecutePackageActionAsync(AdapterContext context, PackageActionCommand command, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Verification must never send the action again.");
        public Task<AdapterResult<IReadOnlyList<RemoteCargoCompany>>> GetChangeableCargoCompaniesAsync(AdapterContext context, string externalPackageId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<IReadOnlyList<RemotePackageableLine>>> GetPackageableLineItemsAsync(AdapterContext context, string externalLineItemId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<CreateOrderPackageResult>> CreateOrderPackageAsync(AdapterContext context, CreateOrderPackageCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<bool>> CreateCommonLabelAsync(AdapterContext context, CommonLabelRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<CommonLabelDocument>> GetCommonLabelAsync(AdapterContext context, string cargoTrackingNumber, CancellationToken cancellationToken, string format = "ZPL") => throw new NotSupportedException();
        public Task<AdapterResult<StageTestOrderResult>> CreateStageTestOrderAsync(AdapterContext context, string barcode, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    [PostgreSqlFact]
    public async Task InstantPicking_SendsPazaramaGuidLineIds()
    {
        var tenant = NewTenant("pazarama-instant-picking");
        var connection = NewQuestionConnection(tenant);
        connection.PlatformCode = "PAZARAMA";
        var orderId = Guid.CreateVersion7();
        var order = NewInvoiceTestOrder(tenant.Id, connection.Id, orderId, "pazarama-order", isReturnClaim: false, fixture.Now);
        order.DerivedStatus = "NEW";
        var package = NewInvoiceTestPackage(tenant.Id, connection.Id, orderId, Guid.CreateVersion7(), "pazarama-package", fixture.Now);
        package.Status = ShipmentPackageStatus.New;
        package.RawStatus = "Created";
        var lineId = "3f2b1c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d";
        var line = new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = orderId, ExternalLineId = lineId, Sku = "SKU-1", TitleSnapshot = "Test ürün", OrderedQuantity = 1, UnitPrice = 100, VatRate = 20, RawStatus = "Created" };
        var port = new RecordingActionPort();

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = MarketplaceExternalWritePolicies.Shipment, IntervalSeconds = 0, Enabled = true, Version = 1 });
            seedDb.Orders.Add(order);
            seedDb.OrderLines.Add(line);
            seedDb.ShipmentPackages.Add(package);
            seedDb.PackageLineAllocations.Add(new PackageLineAllocation { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PackageId = package.Id, OrderLineId = line.Id, AllocatedQuantity = 1, SourceEventId = "seed" });
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using var db = fixture.CreateContext();
            var service = new MarketplaceSalesService(db, null!, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build(), null!, port, null!, null!, fixture.TimeProvider);
            var result = await service.ProcessShipmentInstantAsync(tenant.Id, package.Id, package.Version, "instant-picking:pazarama:v1", "pazarama-instant-picking", CancellationToken.None);

            Assert.Null(result.Error);
            using var sent = JsonDocument.Parse(port.Payload!);
            Assert.Equal(lineId, sent.RootElement.GetProperty("lines")[0].GetProperty("lineId").GetString());
            Assert.True(await db.ExternalEffectRecords.AnyAsync(x => x.TenantId == tenant.Id && x.EffectType == "PAZARAMA_INSTANT_PICKING" && x.CompletedAt != null));
            // The marketplace's own Picking event must stay newer than the
            // stored status time, and the local step leaves a history row.
            var picked = await db.ShipmentPackages.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.Id == package.Id);
            Assert.Equal(ShipmentPackageStatus.Processing, picked.Status);
            // PostgreSQL keeps microseconds; the seeded value carries 100 ns ticks.
            Assert.True((picked.StatusOccurredAt - package.StatusOccurredAt).Duration() < TimeSpan.FromMicroseconds(1), $"{picked.StatusOccurredAt:O} != {package.StatusOccurredAt:O}");
            Assert.True(await db.OrderStatusHistory.AnyAsync(x => x.TenantId == tenant.Id && x.PackageId == package.Id && x.CanonicalStatus == "PROCESSING"));
        }
        finally
        {
            await using var cleanupDb = fixture.CreateContext();
            await cleanupDb.ExternalEffectRecords.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.ConnectionSyncPolicies.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    private sealed class RecordingActionPort : IOrderPort
    {
        public string? Payload { get; private set; }
        public Task<AdapterResult<PackageActionResult>> ExecutePackageActionAsync(AdapterContext context, PackageActionCommand command, CancellationToken cancellationToken)
        {
            Payload = command.PayloadJson;
            return Task.FromResult(AdapterResult<PackageActionResult>.Success(new(command.ExternalPackageId, "Processing", null)));
        }
        public Task<AdapterResult<AdapterPageResult<RemoteOrder>>> PollAsync(AdapterContext context, OrderPollWindow window, AdapterPageRequest page, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOrder>> GetAsync(AdapterContext context, string externalOrderId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<IReadOnlyList<RemoteCargoCompany>>> GetChangeableCargoCompaniesAsync(AdapterContext context, string externalPackageId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<IReadOnlyList<RemotePackageableLine>>> GetPackageableLineItemsAsync(AdapterContext context, string externalLineItemId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<CreateOrderPackageResult>> CreateOrderPackageAsync(AdapterContext context, CreateOrderPackageCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<bool>> CreateCommonLabelAsync(AdapterContext context, CommonLabelRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<CommonLabelDocument>> GetCommonLabelAsync(AdapterContext context, string cargoTrackingNumber, CancellationToken cancellationToken, string format = "ZPL") => throw new NotSupportedException();
        public Task<AdapterResult<StageTestOrderResult>> CreateStageTestOrderAsync(AdapterContext context, string barcode, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    [PostgreSqlFact]
    public async Task TargetedTrendyolOrderSync_UsesOrderNumberBeforeSuppliedPackage()
    {
        var tenant = NewTenant("trendyol-package-first-sync");
        var connection = NewQuestionConnection(tenant);
        connection.ApiVersion = "V2";
        const string externalOrderId = "116000000001";
        const string packageNumber = "419000001";
        var package = new RemotePackage(
            packageNumber,
            null,
            "Shipped",
            fixture.Now.AddDays(-2),
            "TRENDYOL_EXPRESS",
            "7330000000000010",
            [new RemotePackageAllocation("line-1", 1m, 0m, 1m, 0m, 0m)],
            GrossAmount: 454.31m,
            NetAmount: 454.31m);
        var order = new RemoteOrder(
            externalOrderId,
            externalOrderId,
            fixture.Now.AddDays(-2),
            fixture.Now.AddDays(-1),
            "TRY",
            454.31m,
            0m,
            454.31m,
            "{}",
            "{}",
            "{}",
            [new RemoteOrderLine("line-1", "RY-P001", "RY-P001", "Test ürün", 1m, 454.31m, 10m, "Shipped")],
            [package],
            "{}");
        var orderPort = new ReadOnlyOrderTestPort(package, order, externalOrderId, directOrderResult: order);

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using (var processorDb = fixture.CreateContext())
            {
                var processor = new MarketplaceJobProcessor(
                    processorDb,
                    null!, null!, null!, null!, orderPort, null!, null!, null!, null!, null!,
                    new ConfigurationBuilder().Build(), fixture.TimeProvider);
                var result = await processor.ProcessAsync(
                    tenant.Id,
                    connection.Id,
                    MarketplaceJobTypes.OrderSync,
                    $$"""{"externalOrderId":"{{externalOrderId}}","full":false,"packageNumber":"{{packageNumber}}"}""",
                    "targeted-trendyol-package-first-sync",
                    CancellationToken.None);

                Assert.True(result.Succeeded, result.ErrorSummary);
                Assert.Equal(1, orderPort.OrderReadCalls);
                Assert.Empty(orderPort.PackageReadCalls);
            }

            await using var verifyDb = fixture.CreateContext();
            var persistedOrder = await verifyDb.Orders.AsNoTracking().SingleAsync(row => row.TenantId == tenant.Id && row.ExternalOrderId == externalOrderId);
            Assert.Equal(externalOrderId, persistedOrder.OrderNumber);
            var persistedPackage = await verifyDb.ShipmentPackages.AsNoTracking().SingleAsync(row => row.TenantId == tenant.Id && row.ExternalPackageId == packageNumber);
            Assert.Equal(persistedOrder.Id, persistedPackage.OrderId);
            Assert.Equal("7330000000000010", persistedPackage.CargoTrackingNumber);
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    // T-2 (live 29 Oct 2026): a Hepsiburada claim read without vatRate stored 0% over the order read's 10%.
    [PostgreSqlFact]
    public async Task AReadWithoutTheLineVatRateKeepsTheRateAnEarlierReadStored()
    {
        var tenant = NewTenant("hb-claim-vat-rate");
        var connection = NewQuestionConnection(tenant);
        connection.PlatformCode = "HEPSIBURADA";
        const string externalOrderId = "4100000017";
        var package = new RemotePackage("hb-package-17", null, "Delivered", fixture.Now.AddDays(-3), null, null, [new RemotePackageAllocation("line-17", 1m, 0m, 1m, 1m, 0m)]);
        var orderRead = new RemoteOrder(externalOrderId, externalOrderId, fixture.Now.AddDays(-4), fixture.Now.AddDays(-3), "TRY", 100m, 0m, 100m, "{}", "{}", "{}",
            [new RemoteOrderLine("line-17", "SKU-17", null, "Test ürün", 1m, 100m, 10m, "Delivered", """{"id":"line-17","merchantSku":"SKU-17","vatRate":10}""")],
            [package], "{}");
        var claimRead = orderRead with
        {
            LastModifiedAt = fixture.Now.AddDays(-1),
            Lines = [new RemoteOrderLine("line-17", "SKU-17", null, "Test ürün", 1m, 100m, null, "ClaimCreated", """{"lineItemId":"line-17","merchantSku":"SKU-17"}""")],
            Packages = []
        };

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            foreach (var (read, key) in new[] { (orderRead, "hb-order-read"), (claimRead, "hb-claim-read") })
            {
                await using var processorDb = fixture.CreateContext();
                var processor = new MarketplaceJobProcessor(
                    processorDb,
                    null!, null!, null!, null!, new ReadOnlyOrderTestPort(package, read, externalOrderId, directOrderResult: read), null!, null!, null!, null!, null!,
                    new ConfigurationBuilder().Build(), fixture.TimeProvider);
                var result = await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.OrderSync,
                    $$"""{"externalOrderId":"{{externalOrderId}}","full":false}""", key, CancellationToken.None);
                Assert.True(result.Succeeded, result.ErrorSummary);
            }

            await using var verifyDb = fixture.CreateContext();
            var line = await verifyDb.OrderLines.AsNoTracking().SingleAsync(row => row.TenantId == tenant.Id);
            Assert.Equal("ClaimCreated", line.RawStatus);
            Assert.Equal(10m, line.VatRate);
            Assert.False(InvoiceIssuePolicy.IsLineVatRateUnknown("HEPSIBURADA", line.SourceSnapshotJson));
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task TrendyolOrderTotals_SumSiblingPackagesReadOnSeparatePages()
    {
        var tenant = NewTenant("trendyol-sibling-totals");
        var connection = NewQuestionConnection(tenant);
        connection.ApiVersion = "V2";
        const string externalOrderId = "116000000002";
        RemoteOrder Page(string packageNumber, string lineId, decimal amount, DateTimeOffset at) => new(
            externalOrderId, externalOrderId, fixture.Now.AddDays(-1), at, "TRY", amount, 0m, amount, "{}", "{}", "{}",
            [new RemoteOrderLine(lineId, $"SKU-{lineId}", $"BC-{lineId}", "Test ürün", 1m, amount, 10m, "Created")],
            [new RemotePackage(packageNumber, null, "Created", at, null, null, [new RemotePackageAllocation(lineId, 1m, 0m, 0m, 0m, 0m)], amount, 0m, amount)],
            "{}");

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            // Each stream page carries one sibling package of the same order.
            foreach (var (page, key) in new[] { (Page("P-300", "line-1", 300m, fixture.Now.AddHours(-2)), "first"), (Page("P-200", "line-2", 200m, fixture.Now.AddHours(-1)), "second") })
            {
                await using var processorDb = fixture.CreateContext();
                var processor = new MarketplaceJobProcessor(
                    processorDb,
                    null!, null!, null!, null!, new ReadOnlyOrderTestPort(page.Packages[0], page, externalOrderId, directOrderResult: page), null!, null!, null!, null!, null!,
                    new ConfigurationBuilder().Build(), fixture.TimeProvider);
                var result = await processor.ProcessAsync(
                    tenant.Id, connection.Id, MarketplaceJobTypes.OrderSync,
                    $$"""{"externalOrderId":"{{externalOrderId}}","full":false}""",
                    $"sibling-totals-{key}", CancellationToken.None);
                Assert.True(result.Succeeded, result.ErrorSummary);
            }

            await using var verifyDb = fixture.CreateContext();
            var order = await verifyDb.Orders.AsNoTracking().SingleAsync(row => row.TenantId == tenant.Id && row.ExternalOrderId == externalOrderId);
            Assert.Equal(500m, order.GrossAmount);
            Assert.Equal(500m, order.NetAmount);
            Assert.Equal(2, await verifyDb.ShipmentPackages.CountAsync(row => row.TenantId == tenant.Id && row.OrderId == order.Id));
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task RefusedPackageTransition_KeepsCargoDetailsAndIsRecordedOnce()
    {
        var tenant = NewTenant("trendyol-refused-transition");
        var connection = NewQuestionConnection(tenant);
        connection.ApiVersion = "V2";
        const string externalOrderId = "116000000003";
        var shippedAt = fixture.Now.AddHours(-3);
        var cancelledAt = fixture.Now.AddHours(-1);
        RemoteOrder Read(string status, DateTimeOffset at, string? tracking) => new(
            externalOrderId, externalOrderId, fixture.Now.AddDays(-1), at, "TRY", 100m, 0m, 100m, "{}", "{}", "{}",
            [new RemoteOrderLine("line-1", "SKU-1", "BC-1", "Test ürün", 1m, 100m, 10m, status)],
            [new RemotePackage("P-1", null, status, at, "TRENDYOL_EXPRESS", tracking, [new RemotePackageAllocation("line-1", 1m, 0m, status == "Shipped" ? 1m : 0m, 0m, 0m)], 100m, 0m, 100m)],
            "{}");

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            async Task SyncAsync(RemoteOrder read, string key)
            {
                await using var processorDb = fixture.CreateContext();
                var processor = new MarketplaceJobProcessor(
                    processorDb,
                    null!, null!, null!, null!, new ReadOnlyOrderTestPort(read.Packages[0], read, externalOrderId, directOrderResult: read), null!, null!, null!, null!, null!,
                    new ConfigurationBuilder().Build(), fixture.TimeProvider);
                var result = await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.OrderSync,
                    $$"""{"externalOrderId":"{{externalOrderId}}","full":false}""", key, CancellationToken.None);
                Assert.True(result.Succeeded, result.ErrorSummary);
            }

            await SyncAsync(Read("Shipped", shippedAt, null), "refused-1");
            // Shipped -> Cancelled is refused; the newer tracking number is still taken.
            await SyncAsync(Read("Cancelled", cancelledAt, "7330000000001"), "refused-2");
            await SyncAsync(Read("Cancelled", cancelledAt, "7330000000001"), "refused-3");

            await using var verifyDb = fixture.CreateContext();
            var package = await verifyDb.ShipmentPackages.AsNoTracking().SingleAsync(row => row.TenantId == tenant.Id && row.ExternalPackageId == "P-1");
            Assert.Equal("7330000000001", package.CargoTrackingNumber);
            Assert.Equal(ShipmentPackageStatus.ManualReview, package.Status);
            Assert.Equal(1, await verifyDb.OrderStatusHistory.CountAsync(row => row.TenantId == tenant.Id && row.SourceEventId.StartsWith("REJECTED:")));
            Assert.True(await verifyDb.OperationalIssues.AnyAsync(row => row.TenantId == tenant.Id && row.Code == "PACKAGE_TERMINAL_STATUS_CONFLICT"));
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    // Live 25 Nov 2026: a delivered Trendyol package was reported Shipped (a return on its way), the panel refused the
    // transition and opened PACKAGE_TRANSITION_REJECTED; two days later Returned came and was accepted, yet the issue stayed
    // open. While the panel is behind the marketplace's latest status the issue stays open with a Turkish text naming what to
    // check; once a later marketplace status is accepted the daily pass resolves it, for its own tenant only.
    [PostgreSqlFact]
    public async Task RefusedPackageTransition_StaysOpenWhileThePanelIsBehind_AndResolvesOnceALaterStatusIsAccepted()
    {
        var tenant = NewTenant("trendyol-stale-transition");
        var other = NewTenant("trendyol-stale-transition-other");
        var connection = NewQuestionConnection(tenant);
        connection.ApiVersion = "V2";
        const string externalOrderId = "116000000004";
        RemoteOrder Read(string status, DateTimeOffset at) => new(
            externalOrderId, externalOrderId, fixture.Now.AddDays(-20), at, "TRY", 100m, 0m, 100m, "{}", "{}", "{}",
            [new RemoteOrderLine("line-1", "SKU-1", "BC-1", "Test ürün", 1m, 100m, 10m, status)],
            [new RemotePackage("P-STALE-1", null, status, at, "TRENDYOL_EXPRESS", "7330000000002",
                [new RemotePackageAllocation("line-1", 1m, 0m, 1m, status == "Delivered" ? 1m : 0m, status == "Returned" ? 1m : 0m)], 100m, 0m, 100m)],
            "{}");

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.AddRange(tenant, other);
            seedDb.PlatformConnections.Add(connection);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            async Task SyncAsync(RemoteOrder read, string key)
            {
                await using var processorDb = fixture.CreateContext();
                var processor = new MarketplaceJobProcessor(
                    processorDb,
                    null!, null!, null!, null!, new ReadOnlyOrderTestPort(read.Packages[0], read, externalOrderId, directOrderResult: read), null!, null!, null!, null!, null!,
                    new ConfigurationBuilder().Build(), fixture.TimeProvider);
                var result = await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.OrderSync,
                    $$"""{"externalOrderId":"{{externalOrderId}}","full":false}""", key, CancellationToken.None);
                Assert.True(result.Succeeded, result.ErrorSummary);
            }
            async Task<OperationalIssue> IssueAsync()
            {
                await using var db = fixture.CreateContext();
                return await db.OperationalIssues.AsNoTracking().SingleAsync(row => row.TenantId == tenant.Id && row.Code == PackageIngestionSafety.TransitionRejectedCode);
            }
            async Task PassAsync(Guid tenantId)
            {
                await using var db = fixture.CreateContext();
                await OrphanedOperationalIssues.ResolveAsync(db, tenantId, DateTimeOffset.UtcNow, 500, 5, OrphanedOperationalIssues.MaintenanceActor, CancellationToken.None);
            }

            await SyncAsync(Read("Delivered", fixture.Now.AddDays(-20)), "stale-1");
            await SyncAsync(Read("Shipped", fixture.Now.AddDays(-3)), "stale-2");

            var refused = await IssueAsync();
            Assert.Equal(IssueStatus.Open, refused.Status);
            Assert.Equal(PackageIngestionSafety.TransitionRejectedSummary("P-STALE-1", "Delivered", "Shipped"), refused.Summary);
            Assert.Contains("P-STALE-1", refused.Summary, StringComparison.Ordinal);
            Assert.Contains("kontrol edin", refused.Summary, StringComparison.Ordinal);
            Assert.DoesNotContain("Out-of-order", refused.Summary, StringComparison.Ordinal);
            Assert.DoesNotContain("package", refused.Summary, StringComparison.Ordinal);

            // The panel still shows Delivered while the marketplace's latest status is Shipped: the pass leaves it open.
            await PassAsync(tenant.Id);
            Assert.Equal(IssueStatus.Open, (await IssueAsync()).Status);

            // Returned comes later, with an event time after the refusal was recorded (live: 27 Nov against 25 Nov).
            await SyncAsync(Read("Returned", DateTimeOffset.UtcNow.AddSeconds(1)), "stale-3");
            await using (var db = fixture.CreateContext())
                Assert.Equal(ShipmentPackageStatus.Returned, (await db.ShipmentPackages.AsNoTracking().SingleAsync(row => row.TenantId == tenant.Id && row.ExternalPackageId == "P-STALE-1")).Status);

            // Another tenant's pass does not touch it.
            await PassAsync(other.Id);
            Assert.Equal(IssueStatus.Open, (await IssueAsync()).Status);

            await PassAsync(tenant.Id);
            var resolved = await IssueAsync();
            Assert.Equal(IssueStatus.Resolved, resolved.Status);
            Assert.NotNull(resolved.ResolvedAt);
            Assert.EndsWith($"({OrphanedOperationalIssues.MaintenanceActor}): koşul artık geçerli değil — pazaryerinden sonra gelen daha yeni bir durum panelde kabul edildi.", resolved.Summary, StringComparison.Ordinal);
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
            await DeleteInvoiceTestTenantAsync(other.Id);
        }
    }

    // A Trendyol split parent (UnPacked) lists lines beyond what the order still holds; it is not quantity-checked,
    // carries no allocation, and the refusal it caused before is resolved (live: 4080000001 refused 19 times).
    [PostgreSqlFact]
    public async Task TrendyolOrderSync_SkipsTheQuantityCheckOfASplitParentAndResolvesItsRefusal()
    {
        var tenant = NewTenant("ty-split-parent");
        var connection = NewQuestionConnection(tenant);
        var orderId = Guid.CreateVersion7();
        const string externalOrderId = "11500000002";
        var occurredAt = fixture.Now.AddMinutes(-10);
        var order = NewInvoiceTestOrder(tenant.Id, connection.Id, orderId, externalOrderId, isReturnClaim: false, fixture.Now);
        order.LastRemoteModifiedAt = occurredAt.AddMinutes(-5);
        var line = new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = orderId, ExternalLineId = "line-1", Sku = "SKU-1", TitleSnapshot = "Test ürün", OrderedQuantity = 1m, UnitPrice = 100m, VatRate = 10m, RawStatus = "Created", Version = 1 };
        var oldRefusal = NewIssue(tenant.Id, $"package-quantity:{connection.Id}:4080000001:1787028283965");
        oldRefusal.Code = OperationalIssueRetentionService.PackageQuantityRejectedCode;
        var parent = new RemotePackage("4080000001", null, "UnPacked", occurredAt, null, null, [new RemotePackageAllocation("line-1", 2m, 0m, 0m, 0m, 0m)], GrossAmount: 200m, NetAmount: 200m);
        var child = new RemotePackage("4080000002", "4080000001", "Delivered", occurredAt, null, null, [new RemotePackageAllocation("line-1", 1m, 0m, 1m, 1m, 0m)], GrossAmount: 100m, NetAmount: 100m);
        var remoteOrder = new RemoteOrder(externalOrderId, externalOrderId, occurredAt.AddDays(-1), occurredAt, "TRY", 100m, 0m, 100m, "{}", "{}", "{}",
            [new RemoteOrderLine("line-1", "SKU-1", null, "Test ürün", 1m, 100m, 10m, "Delivered")], [parent, child], "{}");
        var orderPort = new ReadOnlyOrderTestPort(child, externalOrderId: externalOrderId, directOrderResult: remoteOrder);

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.Orders.Add(order);
            seedDb.OrderLines.Add(line);
            seedDb.OperationalIssues.Add(oldRefusal);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using (var processorDb = fixture.CreateContext())
            {
                var processor = new MarketplaceJobProcessor(
                    processorDb,
                    null!, null!, null!, null!, orderPort, null!, null!, null!, null!, null!,
                    new ConfigurationBuilder().Build(), fixture.TimeProvider);
                var result = await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.OrderSync,
                    $$"""{"externalOrderId":"{{externalOrderId}}","full":false,"packageNumber":"4080000002"}""", "trendyol-split-parent", CancellationToken.None);
                Assert.True(result.Succeeded, result.ErrorSummary);
            }

            await using var verifyDb = fixture.CreateContext();
            var issues = await verifyDb.OperationalIssues.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.Code == OperationalIssueRetentionService.PackageQuantityRejectedCode).ToListAsync();
            Assert.Equal(IssueStatus.Resolved, Assert.Single(issues).Status);
            var packages = await verifyDb.ShipmentPackages.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.OrderId == orderId).ToDictionaryAsync(x => x.ExternalPackageId);
            Assert.Equal(ShipmentPackageStatus.Cancelled, packages["4080000001"].Status);
            Assert.Equal(ShipmentPackageStatus.Delivered, packages["4080000002"].Status);
            Assert.False(await verifyDb.PackageLineAllocations.AnyAsync(x => x.TenantId == tenant.Id && x.PackageId == packages["4080000001"].Id));
            var persistedOrder = await verifyDb.Orders.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.Id == orderId);
            Assert.Equal("DELIVERED", persistedOrder.DerivedStatus);
            Assert.Equal(1m, (await verifyDb.OrderLines.AsNoTracking().SingleAsync(x => x.Id == line.Id)).DeliveredQuantity);
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    // O8: a split parent Trendyol lists again under another status than UnPacked (live: 4080000001, 4110000001,
    // 4140000001, 4140000002, refused on every run) is known by the stored child that names it as its origin: the read is
    // skipped without a refusal, the parent is not opened and the order keeps its quantities.
    [PostgreSqlFact]
    public async Task TrendyolOrderSync_SkipsAKnownSplitParentQuietly()
    {
        var tenant = NewTenant("ty-known-parent");
        var connection = NewQuestionConnection(tenant);
        var orderId = Guid.CreateVersion7();
        var lineId = Guid.CreateVersion7();
        var childId = Guid.CreateVersion7();
        const string externalOrderId = "11500000003";
        var occurredAt = fixture.Now.AddMinutes(-10);
        var order = NewInvoiceTestOrder(tenant.Id, connection.Id, orderId, externalOrderId, isReturnClaim: false, fixture.Now);
        order.LastRemoteModifiedAt = occurredAt.AddMinutes(-5);
        var parent = new RemotePackage("4110000001", null, "Cancelled", occurredAt, null, null, [new RemotePackageAllocation("line-1", 2m, 0m, 0m, 0m, 0m)], GrossAmount: 200m, NetAmount: 200m);
        var remoteOrder = new RemoteOrder(externalOrderId, externalOrderId, occurredAt.AddDays(-1), occurredAt, "TRY", 200m, 0m, 200m, "{}", "{}", "{}",
            [new RemoteOrderLine("line-1", "SKU-1", null, "Test ürün", 2m, 100m, 10m, "Cancelled")], [parent], "{}");

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.Orders.Add(order);
            // The line as the child's delivered allocation projected it; the skipped parent must leave it so.
            seedDb.OrderLines.Add(new OrderLine { Id = lineId, TenantId = tenant.Id, OrderId = orderId, ExternalLineId = "line-1", Sku = "SKU-1", TitleSnapshot = "Test ürün", OrderedQuantity = 1m, ShippedQuantity = 1m, DeliveredQuantity = 1m, UnitPrice = 100m, VatRate = 10m, RawStatus = "Delivered", Version = 1 });
            seedDb.ShipmentPackages.Add(new ShipmentPackage { Id = childId, TenantId = tenant.Id, ConnectionId = connection.Id, OrderId = orderId, ExternalPackageId = "4110000002", OriginExternalPackageId = "4110000001", GrossAmount = 100m, NetAmount = 100m, Status = ShipmentPackageStatus.Delivered, RawStatus = "Delivered", StatusOccurredAt = occurredAt.AddMinutes(-5), CreatedAt = occurredAt.AddMinutes(-5), UpdatedAt = occurredAt.AddMinutes(-5), Version = 1 });
            seedDb.PackageLineAllocations.Add(new PackageLineAllocation { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PackageId = childId, OrderLineId = lineId, AllocatedQuantity = 1m, ShippedQuantity = 1m, DeliveredQuantity = 1m, SourceEventId = PackageIngestionSafety.EventId("4110000002", occurredAt.AddMinutes(-5)) });
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using (var processorDb = fixture.CreateContext())
            {
                var processor = new MarketplaceJobProcessor(
                    processorDb,
                    null!, null!, null!, null!, new ReadOnlyOrderTestPort(parent, externalOrderId: externalOrderId, directOrderResult: remoteOrder), null!, null!, null!, null!, null!,
                    new ConfigurationBuilder().Build(), fixture.TimeProvider);
                var result = await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.OrderSync,
                    $$"""{"externalOrderId":"{{externalOrderId}}","full":false}""", "trendyol-known-parent", CancellationToken.None);
                Assert.True(result.Succeeded, result.ErrorSummary);
            }

            await using var verifyDb = fixture.CreateContext();
            Assert.False(await verifyDb.OperationalIssues.AnyAsync(x => x.TenantId == tenant.Id && x.Code == OperationalIssueRetentionService.PackageQuantityRejectedCode));
            Assert.Equal(["4110000002"], await verifyDb.ShipmentPackages.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.OrderId == orderId).Select(x => x.ExternalPackageId).ToListAsync());
            var line = await verifyDb.OrderLines.AsNoTracking().SingleAsync(x => x.Id == lineId);
            Assert.Equal((1m, 1m), (line.OrderedQuantity, line.DeliveredQuantity));
            Assert.Equal(1, await verifyDb.PackageLineAllocations.CountAsync(x => x.TenantId == tenant.Id));
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    // One rule for every marketplace (5 Nov 2026): a package read with a product line the adapter could not read is
    // stored for shipping with the line counted, the order gets an open "okunamayan satır" issue and joins the re-read
    // list; a later read with every line clears the count and resolves the issue.
    [PostgreSqlFact]
    public async Task OrderSync_KeepsAPackageWithAnUnreadableLineCountedUntilARereadFillsItIn()
    {
        var tenant = NewTenant("unreadable-line");
        var connection = NewQuestionConnection(tenant);
        var orderId = Guid.CreateVersion7();
        const string externalOrderId = "11600000001";
        var occurredAt = fixture.Now.AddMinutes(-10);
        var order = NewInvoiceTestOrder(tenant.Id, connection.Id, orderId, externalOrderId, isReturnClaim: false, fixture.Now);
        order.LastRemoteModifiedAt = occurredAt.AddMinutes(-5);
        var line = new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = orderId, ExternalLineId = "line-1", Sku = "SKU-1", TitleSnapshot = "Test ürün", OrderedQuantity = 1m, UnitPrice = 100m, VatRate = 10m, RawStatus = "Created", Version = 1 };
        RemoteOrder Read(int unreadable)
        {
            var package = new RemotePackage("4200000001", null, "Created", occurredAt, null, null, [new RemotePackageAllocation("line-1", 1m, 0m, 0m, 0m, 0m)], GrossAmount: 250m, NetAmount: 250m, UnreadableLineCount: unreadable);
            return new RemoteOrder(externalOrderId, externalOrderId, occurredAt.AddDays(-1), occurredAt, "TRY", 250m, 0m, 250m, "{}", "{}", "{}",
                [new RemoteOrderLine("line-1", "SKU-1", null, "Test ürün", 1m, 100m, 10m, "Created", """{"vatRate":10}""")], [package], "{}");
        }

        async Task SyncAsync(RemoteOrder remote, string correlation)
        {
            await using var processorDb = fixture.CreateContext();
            var processor = new MarketplaceJobProcessor(
                processorDb,
                null!, null!, null!, null!, new ReadOnlyOrderTestPort(remote.Packages[0], externalOrderId: externalOrderId, directOrderResult: remote), null!, null!, null!, null!, null!,
                new ConfigurationBuilder().Build(), fixture.TimeProvider);
            var result = await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.OrderSync,
                $$"""{"externalOrderId":"{{externalOrderId}}","full":false}""", correlation, CancellationToken.None);
            Assert.True(result.Succeeded, result.ErrorSummary);
        }

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.Orders.Add(order);
            seedDb.OrderLines.Add(line);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await SyncAsync(Read(1), "unreadable-line-1");

            await using (var verifyDb = fixture.CreateContext())
            {
                var package = await verifyDb.ShipmentPackages.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.OrderId == orderId);
                Assert.Equal(1, package.UnreadableLineCount);
                var issue = await verifyDb.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.Code == "ORDER_PACKAGE_LINE_INVALID");
                Assert.Equal(IssueStatus.Open, issue.Status);
                Assert.Equal($"unreadable-lines:{connection.Id}:4200000001", issue.DedupeKey);
                var reread = await verifyDb.SyncCursors.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ConnectionId == connection.Id && x.ResourceType == RejectedOrderRereadPolicy.CursorResource);
                Assert.Contains(externalOrderId, reread.OpaqueCursor, StringComparison.Ordinal);
                Assert.True(await InvoicePreIssueCheck.HasUnreadableLinesAsync(verifyDb, tenant.Id, orderId, CancellationToken.None));
            }

            await SyncAsync(Read(0), "unreadable-line-2");

            await using (var verifyDb = fixture.CreateContext())
            {
                Assert.Equal(0, (await verifyDb.ShipmentPackages.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.OrderId == orderId)).UnreadableLineCount);
                Assert.Equal(IssueStatus.Resolved, (await verifyDb.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.Code == "ORDER_PACKAGE_LINE_INVALID")).Status);
                Assert.False(await InvoicePreIssueCheck.HasUnreadableLinesAsync(verifyDb, tenant.Id, orderId, CancellationToken.None));
            }
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task TrendyolOrderSync_RepairsLegacyZeroPackageHoldWhenRealPackageExists()
    {
        var tenant = NewTenant("ty-zero-hold");
        var connection = NewQuestionConnection(tenant);
        var orderId = Guid.CreateVersion7();
        var lineId = Guid.CreateVersion7();
        var legacyPackageId = Guid.CreateVersion7();
        var currentPackageId = Guid.CreateVersion7();
        const string externalOrderId = "11600000005";
        const string currentPackageNumber = "4230000001";
        var occurredAt = fixture.Now.AddMinutes(-10);
        var order = NewInvoiceTestOrder(tenant.Id, connection.Id, orderId, externalOrderId, isReturnClaim: false, fixture.Now);
        order.DerivedStatus = "ON_HOLD";
        order.LastRemoteModifiedAt = occurredAt;
        var line = new OrderLine
        {
            Id = lineId,
            TenantId = tenant.Id,
            OrderId = orderId,
            ExternalLineId = "line-1",
            Sku = "SKU-1",
            TitleSnapshot = "Test ürün",
            OrderedQuantity = 1m,
            UnitPrice = 100m,
            VatRate = 10m,
            RawStatus = "Created",
            Version = 1
        };
        var legacyPackage = new ShipmentPackage
        {
            Id = legacyPackageId,
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            OrderId = orderId,
            ExternalPackageId = "0",
            GrossAmount = 100m,
            NetAmount = 100m,
            Status = ShipmentPackageStatus.OnHold,
            RawStatus = "Awaiting",
            StatusOccurredAt = occurredAt,
            CreatedAt = occurredAt,
            UpdatedAt = occurredAt,
            Version = 1
        };
        var currentPackage = new ShipmentPackage
        {
            Id = currentPackageId,
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            OrderId = orderId,
            ExternalPackageId = currentPackageNumber,
            GrossAmount = 100m,
            NetAmount = 100m,
            Status = ShipmentPackageStatus.New,
            RawStatus = "Created",
            StatusOccurredAt = occurredAt,
            CreatedAt = occurredAt,
            UpdatedAt = occurredAt,
            Version = 1
        };
        var remotePackage = new RemotePackage(
            currentPackageNumber,
            null,
            "Created",
            occurredAt,
            null,
            null,
            [new RemotePackageAllocation("line-1", 1m, 0m, 0m, 0m, 0m)],
            GrossAmount: 100m,
            NetAmount: 100m);
        var remoteOrder = new RemoteOrder(
            externalOrderId,
            externalOrderId,
            occurredAt.AddMinutes(-1),
            occurredAt,
            "TRY",
            100m,
            0m,
            100m,
            "{}",
            "{}",
            "{}",
            [new RemoteOrderLine("line-1", "SKU-1", null, "Test ürün", 1m, 100m, 10m, "Created")],
            [remotePackage],
            "{}");
        var orderPort = new ReadOnlyOrderTestPort(remotePackage, externalOrderId: externalOrderId, directOrderResult: remoteOrder);

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.Orders.Add(order);
            seedDb.OrderLines.Add(line);
            seedDb.ShipmentPackages.AddRange(legacyPackage, currentPackage);
            seedDb.PackageLineAllocations.AddRange(
                new PackageLineAllocation
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenant.Id,
                    PackageId = legacyPackageId,
                    OrderLineId = lineId,
                    AllocatedQuantity = 1m,
                    SourceEventId = PackageIngestionSafety.EventId("0", occurredAt)
                },
                new PackageLineAllocation
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenant.Id,
                    PackageId = currentPackageId,
                    OrderLineId = lineId,
                    AllocatedQuantity = 1m,
                    SourceEventId = PackageIngestionSafety.EventId(currentPackageNumber, occurredAt)
                });
            seedDb.OrderStatusHistory.AddRange(
                new OrderStatusHistory
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenant.Id,
                    OrderId = orderId,
                    PackageId = legacyPackageId,
                    CanonicalStatus = "ON_HOLD",
                    RawStatus = "Awaiting",
                    SourceEventId = PackageIngestionSafety.EventId("0", occurredAt),
                    OccurredAt = occurredAt,
                    RecordedAt = occurredAt
                },
                new OrderStatusHistory
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenant.Id,
                    OrderId = orderId,
                    PackageId = currentPackageId,
                    CanonicalStatus = "NEW",
                    RawStatus = "Created",
                    SourceEventId = PackageIngestionSafety.EventId(currentPackageNumber, occurredAt),
                    OccurredAt = occurredAt,
                    RecordedAt = occurredAt
                });
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using (var processorDb = fixture.CreateContext())
            {
                var processor = new MarketplaceJobProcessor(
                    processorDb,
                    null!, null!, null!, null!, orderPort, null!, null!, null!, null!, null!,
                    new ConfigurationBuilder().Build(), fixture.TimeProvider);
                var result = await processor.ProcessAsync(
                    tenant.Id,
                    connection.Id,
                    MarketplaceJobTypes.OrderSync,
                    $$"""{"externalOrderId":"{{externalOrderId}}","full":false,"packageNumber":"{{currentPackageNumber}}"}""",
                    "trendyol-zero-package-hold-repair",
                    CancellationToken.None);

                Assert.True(result.Succeeded, result.ErrorSummary);
                Assert.Equal(1, orderPort.OrderReadCalls);
            }

            await using var verifyDb = fixture.CreateContext();
            var persistedOrder = await verifyDb.Orders.AsNoTracking().SingleAsync(row => row.TenantId == tenant.Id && row.ExternalOrderId == externalOrderId);
            var persistedPackages = await verifyDb.ShipmentPackages.AsNoTracking()
                .Where(row => row.TenantId == tenant.Id && row.OrderId == orderId)
                .ToDictionaryAsync(row => row.ExternalPackageId);
            Assert.Equal("NEW", persistedOrder.DerivedStatus);
            Assert.Equal(ShipmentPackageStatus.Cancelled, persistedPackages["0"].Status);
            Assert.Equal(ShipmentPackageStatus.New, persistedPackages[currentPackageNumber].Status);
            var sales = new MarketplaceSalesService(verifyDb,
                new CursorCodec(new EphemeralDataProtectionProvider(), fixture.TimeProvider),
                new ConfigurationBuilder().Build(), null!, null!, null!, null!, fixture.TimeProvider);
            Assert.Equal(currentPackageId, Assert.Single(await sales.CurrentShipmentPackages()
                .Where(package => package.TenantId == tenant.Id).ToListAsync()).Id);
            var summary = await sales.OrderSummaryAsync(tenant.Id, "TRENDYOL", CancellationToken.None);
            Assert.Equal(1, summary.All);
            Assert.Equal(1, summary.New);
            Assert.Equal(0, summary.OnHold);
            Assert.Equal(0, summary.PaymentPending);
            var paymentPending = await sales.OrdersAsync(tenant.Id, 20, 1, null,
                new OrderListQuery(Status: "PAYMENT_PENDING"), CancellationToken.None);
            Assert.Equal(0, paymentPending.TotalCount);
            Assert.Empty(paymentPending.Items);
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    // Live 6 Nov: every new awaiting-payment order carries Trendyol's package "0", which an older order already held, so
    // it was dropped as ORDER_PACKAGE_ID_CONFLICT and the Ödeme Bekleyen tab missed it. It now imports beside the older
    // "0", and its own "0" is superseded once its real package arrives.
    [PostgreSqlFact]
    public async Task TrendyolOrderSync_ImportsAwaitingPaymentOrdersBesideAnotherOrdersZeroPlaceholder()
    {
        var tenant = NewTenant("ty-zero-placeholder");
        var connection = NewQuestionConnection(tenant);
        var now = fixture.Now;
        var heldOrderId = Guid.CreateVersion7();
        var heldOrder = NewInvoiceTestOrder(tenant.Id, connection.Id, heldOrderId, "11700000007", isReturnClaim: false, now);
        heldOrder.DerivedStatus = "PAYMENT_PENDING";
        var heldPlaceholder = NewInvoiceTestPackage(tenant.Id, connection.Id, heldOrderId, Guid.CreateVersion7(), "0", now);
        heldPlaceholder.Status = ShipmentPackageStatus.OnHold;
        heldPlaceholder.RawStatus = "Awaiting";
        const string newOrderNumber = "11780000001";
        const string realPackageNumber = "4234400001";
        var orderedAt = now.AddMinutes(-5);
        var line = new RemoteOrderLine("line-1", "SKU-1", null, "Test ürün", 1m, 100m, 10m, "Awaiting");
        var awaiting = new RemoteOrder(newOrderNumber, newOrderNumber, orderedAt, orderedAt, "TRY", 100m, 0m, 100m, "{}", "{}", "{}",
            [line],
            [new RemotePackage("0", null, "Awaiting", orderedAt, null, null, [new RemotePackageAllocation("line-1", 1m, 0m, 0m, 0m, 0m)], GrossAmount: 100m, NetAmount: 100m)],
            "{}", StoreFrontCode: "TR");
        var orderPort = new StorefrontRecordingOrderPort { PollItems = [awaiting] };

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.Orders.Add(heldOrder);
            seedDb.ShipmentPackages.Add(heldPlaceholder);
            seedDb.SyncCursors.Add(new SyncCursor
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                ConnectionId = connection.Id,
                ResourceType = "ORDERS_HOT",
                LastModifiedWatermark = now.AddMinutes(-10),
                LastSuccessAt = now.AddMinutes(-10),
                Version = 1
            });
            await seedDb.SaveChangesAsync();
        }

        try
        {
            async Task RunAsync()
            {
                await using var processorDb = fixture.CreateContext();
                var processor = new MarketplaceJobProcessor(
                    processorDb,
                    null!, null!, null!, null!, orderPort, null!, null!, null!, null!, null!,
                    new ConfigurationBuilder().Build(), fixture.TimeProvider);
                var result = await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.OrderSync, "{}", "trendyol-zero-placeholder", CancellationToken.None);
                Assert.True(result.Succeeded, result.ErrorSummary);
            }

            async Task<List<ShipmentPackage>> PackagesOf(string externalOrderId)
            {
                await using var verifyDb = fixture.CreateContext();
                return await (from package in verifyDb.ShipmentPackages.AsNoTracking()
                              join order in verifyDb.Orders.AsNoTracking() on package.OrderId equals order.Id
                              where order.TenantId == tenant.Id && order.ExternalOrderId == externalOrderId
                              select package).ToListAsync();
            }

            await RunAsync();
            await using (var verifyDb = fixture.CreateContext())
            {
                Assert.False(await verifyDb.OperationalIssues.AnyAsync(issue => issue.TenantId == tenant.Id && issue.Code == "ORDER_PACKAGE_ID_CONFLICT"));
            }
            Assert.Equal("0", Assert.Single(await PackagesOf(newOrderNumber)).ExternalPackageId);
            Assert.Equal(ShipmentPackageStatus.OnHold, Assert.Single(await PackagesOf("11700000007")).Status);

            orderPort.PollItems = [awaiting with
            {
                LastModifiedAt = orderedAt.AddMinutes(2),
                Lines = [line with { RawStatus = "Created" }],
                Packages = [new RemotePackage(realPackageNumber, null, "Created", orderedAt.AddMinutes(2), null, null, [new RemotePackageAllocation("line-1", 1m, 0m, 0m, 0m, 0m)], GrossAmount: 100m, NetAmount: 100m)]
            }];
            await RunAsync();

            var packages = await PackagesOf(newOrderNumber);
            Assert.Equal(2, packages.Count);
            Assert.Equal(realPackageNumber, Assert.Single(ShipmentPackageSupersession.Current(packages)).ExternalPackageId);
            Assert.Equal(ShipmentPackageStatus.Cancelled, packages.Single(package => package.ExternalPackageId == "0").Status);
            Assert.Equal(ShipmentPackageStatus.OnHold, Assert.Single(await PackagesOf("11700000007")).Status);
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task SyncPolicies_ReportCursorTelemetryAndConnectionScopedBacklog()
    {
        var tenant = NewTenant("sync-policy-health");
        var connection = NewQuestionConnection(tenant);
        var otherConnection = NewQuestionConnection(tenant);
        otherConnection.ExternalStoreId = "seller-sync-health-other";
        var now = DateTimeOffset.FromUnixTimeSeconds(fixture.Now.ToUnixTimeSeconds());
        var policy = new ConnectionSyncPolicy
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            ResourceType = "ORDERS",
            IntervalSeconds = 300,
            OverlapSeconds = 120,
            JitterSeconds = 5,
            Enabled = true,
            Version = 1
        };
        var dailyPolicy = new ConnectionSyncPolicy
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            ResourceType = "ORDER_RECONCILE_DAILY",
            IntervalSeconds = 86_400,
            OverlapSeconds = 0,
            JitterSeconds = 900,
            Enabled = true,
            Version = 1
        };
        var recoveryPolicy = new ConnectionSyncPolicy
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            ResourceType = "ORDER_RECOVERY",
            IntervalSeconds = 900,
            OverlapSeconds = 600,
            JitterSeconds = 30,
            Enabled = true,
            Version = 1
        };
        var cursor = new SyncCursor
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            ResourceType = "ORDERS",
            LastAttemptAt = now.AddMinutes(-3),
            LastSuccessAt = now.AddMinutes(-4),
            LastModifiedWatermark = now.AddDays(-3),
            LastCursorAdvancedAt = now.AddMinutes(-20),
            CursorStagnantSince = now.AddMinutes(-20),
            LastDurationMs = 4_500,
            LastRequestCount = 2,
            LastReceivedCount = 20,
            LastChangedCount = 7,
            LastInsertedCount = 3,
            LastUpdatedCount = 4,
            LastSkippedCount = 1,
            LastFailedCount = 2,
            LastRetryCount = 1,
            LastRateLimitCount = 1,
            ConsecutiveFailureCount = 1,
            Version = 1
        };
        var dailyCursor = new SyncCursor
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            ResourceType = "ORDER_RECONCILIATION",
            LastAttemptAt = now.AddHours(-24).AddMinutes(-18),
            LastSuccessAt = now.AddHours(-24).AddMinutes(-18),
            LastModifiedWatermark = now.AddDays(-2),
            LastCursorAdvancedAt = now.AddDays(-2),
            Version = 1
        };
        var recoveryCursor = new SyncCursor
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            ResourceType = "ORDERS_RECOVERY",
            LastAttemptAt = now.AddMinutes(-4),
            LastSuccessAt = now.AddMinutes(-5),
            LastModifiedWatermark = now.AddHours(-1),
            LastReceivedCount = 2,
            LastCursorAdvancedAt = now.AddMinutes(-5),
            Version = 1
        };
        IntegrationJob Job(JobStatus status, DateTimeOffset createdAt, DateTimeOffset? completedAt = null) => new IntegrationJob
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            JobType = MarketplaceJobTypes.OrderSync,
            PayloadJson = "{}",
            PayloadVersion = 1,
            PayloadHash = "sync-policy-health-payload",
            JobDedupKey = $"sync-policy-health:{Guid.NewGuid():N}",
            EffectIdempotencyKey = $"sync-policy-health:{Guid.NewGuid():N}",
            Status = status,
            AvailableAt = createdAt,
            CorrelationId = "sync-policy-health-test",
            CreatedAt = createdAt,
            CompletedAt = completedAt,
            Version = 1
        }.Stamped();

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.AddRange(connection, otherConnection);
            seedDb.ConnectionSyncPolicies.AddRange(policy, dailyPolicy, recoveryPolicy);
            seedDb.SyncCursors.AddRange(cursor, dailyCursor, recoveryCursor);
            seedDb.IntegrationJobs.AddRange(
                Job(JobStatus.Pending, now.AddMinutes(-12)),
                Job(JobStatus.Leased, now.AddMinutes(-1)),
                Job(JobStatus.RetryScheduled, now.AddMinutes(-5)),
                Job(JobStatus.Blocked, now.AddDays(-3)),
                Job(JobStatus.ManualReview, now.AddHours(-2)),
                Job(JobStatus.Dead, now.AddHours(-3), now.AddHours(-2)),
                Job(JobStatus.Dead, now.AddDays(-2), now.AddHours(-25)),
                new IntegrationJob
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenant.Id,
                    ConnectionId = otherConnection.Id,
                    JobType = MarketplaceJobTypes.OrderSync,
                    PayloadJson = "{}",
                    PayloadVersion = 1,
                    PayloadHash = "other-connection-payload",
                    JobDedupKey = "sync-policy-health:other-connection",
                    EffectIdempotencyKey = "sync-policy-health:other-connection",
                    Status = JobStatus.Pending,
                    AvailableAt = now.AddHours(-4),
                    CorrelationId = "sync-policy-health-other-connection",
                    CreatedAt = now.AddHours(-4),
                    Version = 1
                }.Stamped());
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using var db = fixture.CreateContext();
            var dataProtection = new EphemeralDataProtectionProvider();
            var service = new MarketplaceConnectionService(
                db,
                new CursorCodec(dataProtection, fixture.TimeProvider),
                dataProtection,
                fixture.TokenHasher,
                new FixedTimeProvider(now),
                new ConfigurationBuilder().Build());

            var result = await service.SyncPoliciesAsync(tenant.Id, connection.Id, CancellationToken.None);

            Assert.True(result.Succeeded);
            var view = Assert.Single(result.Value!, item => item.ResourceType == "ORDERS");
            var dailyView = Assert.Single(result.Value!, item => item.ResourceType == "ORDER_RECONCILE_DAILY");
            var recoveryView = Assert.Single(result.Value!, item => item.ResourceType == "ORDER_RECOVERY");
            Assert.Equal(now.AddMinutes(-3), view.LastAttemptAt);
            Assert.Equal(now.AddMinutes(-4), view.LastSuccessAt);
            Assert.Equal(now.AddMinutes(-20), view.LastCursorAdvancedAt);
            Assert.Equal("STALLED", view.CursorProgressStatus);
            Assert.Equal(4_500, view.LastDurationMs);
            Assert.Equal(2, view.LastRequestCount);
            Assert.Equal(20, view.LastReceivedCount);
            Assert.Equal(7, view.LastChangedCount);
            Assert.Equal(3, view.LastInsertedCount);
            // The blocked job of three days ago has stopped: it is not in the queue and does not date it.
            Assert.Equal(3, view.ConnectionBacklogCount);
            Assert.Equal(now.AddMinutes(-12), view.ConnectionOldestBacklogAt);
            Assert.Equal(1, view.ConnectionManualReviewCount);
            Assert.Equal(1, view.ConnectionDeadJobCount24h);
            Assert.Equal("DELAYED", dailyView.HealthStatus);
            Assert.Equal("NODATA", dailyView.CursorProgressStatus);
            Assert.Equal(now.AddMinutes(-4), recoveryView.LastAttemptAt);
            Assert.Equal(now.AddMinutes(-5), recoveryView.LastSuccessAt);
            Assert.Equal("HEALTHY", recoveryView.HealthStatus);
        }
        finally
        {
            await using var cleanupDb = fixture.CreateContext();
            await cleanupDb.IntegrationOutboxEvents.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.IntegrationJobs.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.ConnectionSyncPolicies.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.SyncCursors.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.PlatformConnections.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanupDb.Tenants.Where(row => row.Id == tenant.Id).ExecuteDeleteAsync();
        }
    }

    [PostgreSqlFact]
    public async Task ConnectionActivation_RefusesDeletedHiddenAndStaleTestedConnections()
    {
        var tenant = NewTenant("connection-activation-rules");
        var now = fixture.Now;
        PlatformConnection Connection(string status, string store) { var connection = NewQuestionConnection(tenant); connection.Status = status; connection.ExternalStoreId = store; connection.LastSuccessAt = now.AddHours(-2); return connection; }
        var disabled = Connection("DISABLED", "seller-disabled");
        disabled.DisabledAt = now.AddHours(-1);
        var hidden = Connection("HIDDEN", "seller-hidden");
        var deleted = Connection("DELETED", "seller-deleted");
        PlatformCapability Test(PlatformConnection connection) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, Code = MarketplaceCapabilities.ConnectionTest, SupportLevel = CapabilitySupportLevel.Supported, ApiVersion = connection.ApiVersion, Environment = connection.Environment, StoreScope = connection.ExternalStoreId, Version = 1 };

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.AddRange(disabled, hidden, deleted);
            seedDb.PlatformCapabilities.AddRange(Test(disabled), Test(hidden), Test(deleted));
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using var db = fixture.CreateContext();
            var dataProtection = new EphemeralDataProtectionProvider();
            var service = new MarketplaceConnectionService(db, new CursorCodec(dataProtection, fixture.TimeProvider), dataProtection, fixture.TokenHasher, new FixedTimeProvider(now), new ConfigurationBuilder().Build());

            Assert.Equal("CONNECTION_TEST_REQUIRED", (await service.SetActiveAsync(tenant.Id, disabled.Id, disabled.Version, true, CancellationToken.None)).Error?.Code);
            Assert.Equal("CONNECTION_HIDDEN", (await service.SetActiveAsync(tenant.Id, hidden.Id, hidden.Version, true, CancellationToken.None)).Error?.Code);
            Assert.Equal("RESOURCE_NOT_FOUND", (await service.SetActiveAsync(tenant.Id, deleted.Id, deleted.Version, true, CancellationToken.None)).Error?.Code);
            Assert.Equal("RESOURCE_NOT_FOUND", (await service.GetAsync(tenant.Id, deleted.Id, CancellationToken.None)).Error?.Code);
        }
        finally
        {
            await using (var cleanupDb = fixture.CreateContext())
            {
                await cleanupDb.IntegrationJobs.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
                await cleanupDb.PlatformCapabilities.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            }
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    // P-5 (30 Oct 2026 owner decision): a connection keeps its environment and store, with or without data; another
    // environment or store is a new connection. The name stays editable, and values sent back unchanged pass.
    [PostgreSqlFact]
    public async Task ConnectionEnvironmentOrStoreChange_IsRefusedWithOrWithoutData()
    {
        var tenant = NewTenant("connection-environment-change");
        var withData = NewQuestionConnection(tenant);
        withData.ExternalStoreId = "seller-with-data";
        withData.Status = "DRAFT";
        var empty = NewQuestionConnection(tenant);
        empty.ExternalStoreId = "seller-empty";
        empty.Status = "DRAFT";
        var order = NewInvoiceTestOrder(tenant.Id, withData.Id, Guid.CreateVersion7(), "environment-change-order", isReturnClaim: false, fixture.Now);

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.AddRange(withData, empty);
            seedDb.Orders.Add(order);
            seedDb.PlatformCredentials.Add(new PlatformCredential { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = empty.Id, CredentialType = "BASIC", ProtectedPayload = "protected", MaskedHint = "***1", CreatedAt = fixture.Now, Version = 1 });
            seedDb.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = empty.Id, ResourceType = "ORDERS", OpaqueCursor = "stage-cursor", Version = 1 });
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using var db = fixture.CreateContext();
            var dataProtection = new EphemeralDataProtectionProvider();
            var service = new MarketplaceConnectionService(db, new CursorCodec(dataProtection, fixture.TimeProvider), dataProtection, fixture.TokenHasher, fixture.TimeProvider, new ConfigurationBuilder().Build());

            foreach (var connection in new[] { withData, empty })
            {
                var environment = await service.UpdateAsync(tenant.Id, connection.Id, connection.Version, new UpdateConnectionCommand(connection.DisplayName, null, Environment: "PRODUCTION"), CancellationToken.None);
                Assert.Equal("CONNECTION_SCOPE_IMMUTABLE", environment.Error?.Code);
                Assert.Equal("Ortam ya da mağaza değiştirilemez; yeni bir bağlantı ekleyin.", environment.Error?.Message);
                var store = await service.UpdateAsync(tenant.Id, connection.Id, connection.Version, new UpdateConnectionCommand(connection.DisplayName, null, ExternalStoreId: "another-seller"), CancellationToken.None);
                Assert.Equal("CONNECTION_SCOPE_IMMUTABLE", store.Error?.Code);
            }

            var renamed = await service.UpdateAsync(tenant.Id, empty.Id, empty.Version, new UpdateConnectionCommand("Yeni ad", null, Environment: empty.Environment, ExternalStoreId: empty.ExternalStoreId), CancellationToken.None);
            Assert.Null(renamed.Error);
            Assert.Equal(("Yeni ad", "STAGE", "seller-empty"), (renamed.Value!.DisplayName, renamed.Value.Environment, renamed.Value.ExternalStoreId));
            Assert.True(renamed.Value.HasCredential);
            Assert.True(await db.SyncCursors.AnyAsync(row => row.TenantId == tenant.Id && row.ConnectionId == empty.Id));
        }
        finally
        {
            await using (var cleanupDb = fixture.CreateContext())
            {
                await cleanupDb.PlatformCredentials.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
                await cleanupDb.PlatformCapabilities.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            }
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task SyncCursorProgressAndOutboxTimes_FollowTheInjectedClock()
    {
        var tenant = NewTenant("sync-cursor-clock");
        var connection = NewQuestionConnection(tenant);
        var clock = new SteppingTimeProvider(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero));
        var cursor = new SyncCursor { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = "ORDERS", OpaqueCursor = "cursor-1", Version = 1 };

        try
        {
            await using var db = fixture.CreateContext(clock);
            db.Tenants.Add(tenant);
            db.PlatformConnections.Add(connection);
            db.SyncCursors.Add(cursor);
            await db.SaveChangesAsync();

            Assert.Equal(clock.GetUtcNow(), cursor.LastCursorAdvancedAt);
            Assert.All(await db.IntegrationOutboxEvents.AsNoTracking().Where(row => row.TenantId == tenant.Id).ToListAsync(),
                row => Assert.Equal(clock.GetUtcNow(), row.CreatedAt));
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task SyncCursorProgress_ChangesOnlyWhenCursorOrWatermarkAdvances()
    {
        var tenant = NewTenant("sync-cursor-progress");
        var connection = NewQuestionConnection(tenant);
        var cursor = new SyncCursor
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            ResourceType = "ORDERS",
            OpaqueCursor = "cursor-1",
            LastModifiedWatermark = fixture.Now.AddHours(-1),
            LastSuccessAt = fixture.Now.AddMinutes(-2),
            Version = 1
        };

        try
        {
            await using var db = fixture.CreateContext();
            db.Tenants.Add(tenant);
            db.PlatformConnections.Add(connection);
            db.SyncCursors.Add(cursor);
            await db.SaveChangesAsync();
            var initialProgressAt = Assert.IsType<DateTimeOffset>(cursor.LastCursorAdvancedAt);

            await Task.Delay(5);
            cursor.LastSuccessAt = fixture.Now;
            cursor.LastReceivedCount = 0;
            await db.SaveChangesAsync();
            Assert.Equal(initialProgressAt, cursor.LastCursorAdvancedAt);
            Assert.Null(cursor.CursorStagnantSince);

            cursor.LastSuccessAt = fixture.Now.AddMinutes(1);
            cursor.LastReceivedCount = 3;
            await db.SaveChangesAsync();
            var stagnantSince = Assert.IsType<DateTimeOffset>(cursor.CursorStagnantSince);

            cursor.LastSuccessAt = fixture.Now.AddMinutes(2);
            await db.SaveChangesAsync();
            Assert.Equal(stagnantSince, cursor.CursorStagnantSince);

            cursor.LastSuccessAt = fixture.Now.AddMinutes(3);
            cursor.LastReceivedCount = 0;
            await db.SaveChangesAsync();
            Assert.Null(cursor.CursorStagnantSince);

            cursor.LastSuccessAt = fixture.Now.AddMinutes(4);
            cursor.LastReceivedCount = 3;
            await db.SaveChangesAsync();
            Assert.NotNull(cursor.CursorStagnantSince);

            await Task.Delay(5);
            cursor.OpaqueCursor = "cursor-2";
            cursor.LastSuccessAt = fixture.Now.AddMinutes(5);
            await db.SaveChangesAsync();
            Assert.True(cursor.LastCursorAdvancedAt > initialProgressAt);
            Assert.Null(cursor.CursorStagnantSince);

            var advancedAt = cursor.LastCursorAdvancedAt;
            cursor.OpaqueCursor = null;
            cursor.LastModifiedWatermark = fixture.Now.AddDays(-2);
            await db.SaveChangesAsync();
            Assert.Equal(advancedAt, cursor.LastCursorAdvancedAt);
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task InvoiceWorkspace_ShowsOpenMarketplaceInvoiceReadFailureAndSummaryCountsAOnceHiddenPackage()
    {
        var tenant = NewTenant("invoice-read-issue-workspace");
        var connection = NewQuestionConnection(tenant);
        var orderId = Guid.CreateVersion7();
        var packageId = Guid.CreateVersion7();
        var order = NewInvoiceTestOrder(tenant.Id, connection.Id, orderId, "invoice-read-error-order", isReturnClaim: false, fixture.Now);
        var package = NewInvoiceTestPackage(tenant.Id, connection.Id, orderId, packageId, "invoice-read-error-package", fixture.Now);
        package.CreatedBy = "MARKETPLACE_DETAIL";
        package.StatusOccurredAt = fixture.Now.AddDays(-6);
        package.MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.NotInvoiced;
        var issue = new OperationalIssue
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            DedupeKey = $"trendyol-invoice-package-read:{connection.Id}:{package.Id}",
            Code = "REMOTE_5XX",
            Summary = "Trendyol fatura durumu okunamadı; tekrar denenecek.",
            Status = IssueStatus.Open,
            FirstSeenAt = fixture.Now,
            LastSeenAt = fixture.Now,
            OccurrenceCount = 1
        };

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.Orders.Add(order);
            seedDb.ShipmentPackages.Add(package);
            seedDb.OperationalIssues.Add(issue);
            seedDb.TenantSettings.Add(new TenantSetting
            {
                TenantId = tenant.Id,
                Key = "invoice-workspace-hidden-packages",
                ValueJson = JsonSerializer.Serialize(new[] { packageId }),
                UpdatedAt = fixture.Now
            });
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using var db = fixture.CreateContext();
            var dataProtection = new EphemeralDataProtectionProvider();
            var service = InvoicingBillingServiceGraph.Create(
                db,
                new CursorCodec(dataProtection, fixture.TimeProvider),
                dataProtection,
                null!,
                new ConfigurationBuilder().Build(),
                fixture.TimeProvider,
                null!);

            var items = await service.WorkspaceAsync(tenant.Id, CancellationToken.None);
            var summary = await service.WorkspaceSummaryAsync(tenant.Id, CancellationToken.None);

            var item = Assert.Single(items);
            Assert.Equal(package.Id, item.PackageId);
            Assert.Equal("FATURA_BEKLIYOR", item.InvoiceStatus);
            Assert.Equal("REMOTE_5XX", item.MarketplaceInvoiceReadErrorCode);
            Assert.Equal(issue.Summary, item.MarketplaceInvoiceReadErrorSummary);
            Assert.True(item.IsDueSoon);
            Assert.Equal(1, summary.DueSoonCount); // Gizlenenler removed (owner, 1 Dec 2026): a once hidden package counts again.
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task InvoiceWorkspacePage_FiltersAndPagesStableRowsWithPageOnlyDetails()
    {
        var tenant = NewTenant("invoice-workspace-page");
        var connection = NewQuestionConnection(tenant);
        var hepsiburadaConnection = NewQuestionConnection(tenant);
        hepsiburadaConnection.PlatformCode = "HEPSIBURADA";
        hepsiburadaConnection.DisplayName = "Hepsiburada fatura filtre testi";
        var seededRows = Enumerable.Range(0, 21).Select(index =>
        {
            var orderId = Guid.CreateVersion7();
            var order = NewInvoiceTestOrder(tenant.Id, connection.Id, orderId, $"page-order-{index:D2}", isReturnClaim: false, fixture.Now);
            var package = NewInvoiceTestPackage(tenant.Id, connection.Id, orderId, Guid.CreateVersion7(), $"page-package-{index:D2}", fixture.Now);
            if (index == 0) package.ConnectionId = hepsiburadaConnection.Id;
            package.CreatedBy = "MARKETPLACE_DETAIL";
            package.StatusOccurredAt = fixture.Now.AddDays(-(6 + index));
            package.MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.NotInvoiced;
            return (order, package);
        }).ToArray();

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.PlatformConnections.Add(hepsiburadaConnection);
            seedDb.Orders.AddRange(seededRows.Select(row => row.order));
            seedDb.ShipmentPackages.AddRange(seededRows.Select(row => row.package));
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using var db = fixture.CreateContext();
            var dataProtection = new EphemeralDataProtectionProvider();
            var service = InvoicingBillingServiceGraph.Create(
                db,
                new CursorCodec(dataProtection, fixture.TimeProvider),
                dataProtection,
                null!,
                new ConfigurationBuilder().Build(),
                fixture.TimeProvider,
                null!);

            var firstPage = await service.WorkspacePageAsync(tenant.Id,
                new InvoiceWorkspacePageQuery(PageNumber: 1, PageSize: 20, Tab: "DUE_SOON"), CancellationToken.None);
            var allPage = await service.WorkspacePageAsync(tenant.Id,
                new InvoiceWorkspacePageQuery(PageNumber: 1, PageSize: 20, Tab: "ALL"), CancellationToken.None);
            var secondPage = await service.WorkspacePageAsync(tenant.Id,
                new InvoiceWorkspacePageQuery(PageNumber: 2, PageSize: 20, Tab: "DUE_SOON"), CancellationToken.None);
            var clampedPage = await service.WorkspacePageAsync(tenant.Id,
                new InvoiceWorkspacePageQuery(PageNumber: 8, PageSize: 20, Tab: "DUE_SOON"), CancellationToken.None);
            var searchedPage = await service.WorkspacePageAsync(tenant.Id,
                new InvoiceWorkspacePageQuery(
                    PageNumber: 1,
                    PageSize: 20,
                    Tab: "DUE_SOON",
                    Search: "PAGE-ORDER-20",
                    PlatformCodes: ["TRENDYOL"],
                    InvoiceStatus: "FATURA_BEKLIYOR",
                    InvoiceAction: "CREATABLE",
                    From: fixture.Now.AddDays(-2),
                    To: fixture.Now,
                    ProviderHasCredential: true), CancellationToken.None);
            var customerSearchPage = await service.WorkspacePageAsync(tenant.Id,
                new InvoiceWorkspacePageQuery(PageNumber: 1, PageSize: 20, Tab: "DUE_SOON", Search: "test"), CancellationToken.None);
            var hepsiburadaPage = await service.WorkspacePageAsync(tenant.Id,
                new InvoiceWorkspacePageQuery(PageNumber: 1, PageSize: 20, Tab: "DUE_SOON", PlatformCodes: ["HEPSIBURADA"]), CancellationToken.None);

            Assert.Equal(21, firstPage.TotalCount);
            Assert.Equal(21, allPage.TotalCount);
            Assert.Equal(21, firstPage.DueSoonCount);
            Assert.Equal(21, firstPage.UninvoicedCount);
            Assert.Equal(21, firstPage.TotalPackageCount);
            Assert.True(firstPage.HasPendingMarketplaceInvoices);
            Assert.Equal(2, firstPage.TotalPages);
            Assert.Equal(20, firstPage.Items.Count);
            Assert.Equal("Test", firstPage.Items[0].CustomerName);
            Assert.Equal("{}", firstPage.Items[0].ShipmentAddressJson);
            Assert.Equal("{}", firstPage.Items[0].InvoiceAddressJson);
            Assert.Single(secondPage.Items);
            Assert.Equal(2, clampedPage.PageNumber);
            Assert.Equal(secondPage.Items.Single().PackageId, Assert.Single(clampedPage.Items).PackageId);
            Assert.Equal(21, secondPage.TotalCount);
            Assert.Equal(seededRows[0].package.Id, firstPage.Items[0].PackageId);
            Assert.Empty(firstPage.Items[0].Lines!);
            Assert.Equal(1, searchedPage.TotalCount);
            // A tab badge counts with the list's filters, so the badge of the open tab equals the list.
            Assert.Equal(searchedPage.TotalCount, searchedPage.DueSoonCount);
            Assert.Equal(1, searchedPage.UninvoicedCount);
            Assert.Equal(0, searchedPage.InvoicedCount);
            Assert.Equal(seededRows[20].package.Id, Assert.Single(searchedPage.Items).PackageId);
            Assert.Equal(21, customerSearchPage.TotalCount);
            Assert.Equal("Test", customerSearchPage.Items[0].CustomerName);
            Assert.Equal(1, hepsiburadaPage.TotalCount);
            Assert.Equal("HEPSIBURADA", Assert.Single(hepsiburadaPage.Items).PlatformCode);
            // Platform counts ignore the platform filter but keep the tab and every other filter.
            Assert.Equal(1, hepsiburadaPage.PlatformCounts!["HEPSIBURADA"]);
            Assert.Equal(20, hepsiburadaPage.PlatformCounts!["TRENDYOL"]);
            Assert.Equal(1, searchedPage.PlatformCounts!["TRENDYOL"]);
            Assert.Equal(0, searchedPage.PlatformCounts!["HEPSIBURADA"]);
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    // Owner, 1 Dec 2026: "Gizlenenleri kaldır." The stored hidden ids are no longer read: every package once hidden is listed
    // where it belongs again (nothing deleted), the old tab=HIDDEN opens Tümü and no count says "hidden" any more.
    public async Task InvoiceWorkspacePage_OnceHiddenPackagesAreListedAgainAfterGizlenenlerWasRemoved()
    {
        var tenant = NewTenant("invoice-workspace-hidden");
        var connection = NewQuestionConnection(tenant);
        var rows = Enumerable.Range(0, 3).Select(index =>
        {
            var orderId = Guid.CreateVersion7();
            var order = NewInvoiceTestOrder(tenant.Id, connection.Id, orderId, $"hidden-order-{index}", isReturnClaim: false, fixture.Now);
            var package = NewInvoiceTestPackage(tenant.Id, connection.Id, orderId, Guid.CreateVersion7(), $"hidden-package-{index}", fixture.Now);
            package.CreatedBy = "MARKETPLACE_DETAIL";
            package.StatusOccurredAt = fixture.Now.AddDays(-(6 + index));
            package.MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.NotInvoiced;
            return (order, package);
        }).ToArray();
        // Two live packages and one deleted since it was hidden (a reset or a resync removed it).
        var hiddenIds = new[] { rows[0].package.Id, rows[1].package.Id, Guid.CreateVersion7() };

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.Orders.AddRange(rows.Select(row => row.order));
            seedDb.ShipmentPackages.AddRange(rows.Select(row => row.package));
            seedDb.TenantSettings.Add(new TenantSetting { TenantId = tenant.Id, Key = "invoice-workspace-hidden-packages", ValueJson = JsonSerializer.Serialize(hiddenIds), UpdatedAt = fixture.Now, Version = 1 });
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using var db = fixture.CreateContext();
            var dataProtection = new EphemeralDataProtectionProvider();
            var service = InvoicingBillingServiceGraph.Create(db, new CursorCodec(dataProtection, fixture.TimeProvider), dataProtection, null!,
                new ConfigurationBuilder().Build(), fixture.TimeProvider, null!);

            var hidden = await service.WorkspacePageAsync(tenant.Id, new InvoiceWorkspacePageQuery(PageNumber: 1, PageSize: 20, Tab: "HIDDEN"), CancellationToken.None);
            var all = await service.WorkspacePageAsync(tenant.Id, new InvoiceWorkspacePageQuery(PageNumber: 1, PageSize: 20, Tab: "ALL"), CancellationToken.None);

            Assert.Equal((0, 0), (hidden.HiddenCount, all.HiddenCount));
            Assert.Equal(3, all.Items.Count);
            Assert.Equal(all.Items.Select(x => x.PackageId).Order(), hidden.Items.Select(x => x.PackageId).Order());
            await using var check = fixture.CreateContext();
            Assert.True(await check.TenantSettings.AnyAsync(x => x.TenantId == tenant.Id && x.Key == "invoice-workspace-hidden-packages"));
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task InvoiceWorkspacePage_KeepsUnverifiedCustomerInvoiceSnapshotUninvoiced()
    {
        var tenant = NewTenant("invoice-unknown");
        var connection = NewQuestionConnection(tenant);
        var orderId = Guid.CreateVersion7();
        var order = NewInvoiceTestOrder(tenant.Id, connection.Id, orderId, "unknown-invoice-status-order", isReturnClaim: false, fixture.Now);
        order.CustomerSnapshotJson = "{\"customerFirstName\":\"Test\",\"invoiceStatus\":\"Invoiced\"}"; order.Derived();
        var package = NewInvoiceTestPackage(tenant.Id, connection.Id, orderId, Guid.CreateVersion7(), "unknown-invoice-status-package", fixture.Now);
        package.CreatedBy = "MARKETPLACE_DETAIL";
        package.StatusOccurredAt = fixture.Now.AddDays(-6);
        package.MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Unknown;

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.Orders.Add(order);
            seedDb.ShipmentPackages.Add(package);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using var db = fixture.CreateContext();
            var dataProtection = new EphemeralDataProtectionProvider();
            var service = InvoicingBillingServiceGraph.Create(
                db,
                new CursorCodec(dataProtection, fixture.TimeProvider),
                dataProtection,
                null!,
                new ConfigurationBuilder().Build(),
                fixture.TimeProvider,
                null!);

            var page = await service.WorkspacePageAsync(tenant.Id,
                new InvoiceWorkspacePageQuery(PageNumber: 1, PageSize: 20, Tab: "UNINVOICED"),
                CancellationToken.None);

            Assert.Equal(1, page.TotalCount);
            Assert.Equal(package.Id, Assert.Single(page.Items).PackageId);
            Assert.Equal("FATURA_KONTROLDE", page.Items.Single().InvoiceStatus);

            var invoicedPage = await service.WorkspacePageAsync(tenant.Id,
                new InvoiceWorkspacePageQuery(PageNumber: 1, PageSize: 20, Tab: "INVOICED"),
                CancellationToken.None);
            Assert.Equal(0, invoicedPage.TotalCount);
            Assert.Empty(invoicedPage.Items);

            // "Tümü" lists every visible package, whichever side of the invoiced line it is on.
            package.MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Invoiced;
            await using (var updateDb = fixture.CreateContext())
            {
                updateDb.ShipmentPackages.Update(package);
                await updateDb.SaveChangesAsync();
            }
            var allPage = await service.WorkspacePageAsync(tenant.Id,
                new InvoiceWorkspacePageQuery(PageNumber: 1, PageSize: 20, Tab: "ALL"),
                CancellationToken.None);
            Assert.Equal(1, allPage.InvoicedCount);
            Assert.Equal(package.Id, Assert.Single(allPage.Items).PackageId);
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact(Lane = PostgreSqlLane.Load)]
    public async Task InvoiceWorkspacePage_ProcessesOneHundredThousandCandidatesWithUnknownStatusSnapshotsAndReturnsOnlyOnePage()
    {
        const int candidateCount = 100_000;
        const int batchSize = 500;
        const int unknownStatusPeriod = 96;
        const int unknownStatusesPerPeriod = 11;
        var tenant = NewTenant("invoice-workspace-load-100k");
        var connection = NewQuestionConnection(tenant);

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            for (var firstIndex = 0; firstIndex < candidateCount; firstIndex += batchSize)
            {
                await using var seedDb = fixture.CreateContext();
                var batch = Enumerable.Range(firstIndex, Math.Min(batchSize, candidateCount - firstIndex)).Select(index =>
                {
                    var orderId = Guid.CreateVersion7();
                    var order = NewInvoiceTestOrder(tenant.Id, connection.Id, orderId, $"load-order-{index:D5}", isReturnClaim: false, fixture.Now);
                    var package = NewInvoiceTestPackage(tenant.Id, connection.Id, orderId, Guid.CreateVersion7(), $"load-package-{index:D5}", fixture.Now);
                    var hasUnknownInvoiceStatus = index % unknownStatusPeriod < unknownStatusesPerPeriod;
                    package.CreatedBy = "MARKETPLACE_DETAIL";
                    package.StatusOccurredAt = fixture.Now.AddDays(-6);
                    package.MarketplaceInvoiceStatus = hasUnknownInvoiceStatus
                        ? MarketplaceInvoiceStatus.Unknown
                        : MarketplaceInvoiceStatus.NotInvoiced;
                    if (hasUnknownInvoiceStatus)
                    {
                        order.CustomerSnapshotJson = $"{{\"customerId\":\"synthetic-customer\",\"name\":\"Synthetic Customer\",\"marketplaceInvoiceStatus\":\"NOT_INVOICED\",\"phone\":\"0000000000\",\"city\":\"Synthetic City\",\"metadata\":\"{new string('x', 110)}\"}}"; order.Derived();
                    }
                    return (order, package);
                }).ToArray();
                seedDb.Orders.AddRange(batch.Select(row => row.order));
                seedDb.ShipmentPackages.AddRange(batch.Select(row => row.package));
                await seedDb.SaveChangesAsync();
            }

            var testConnectionString = Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")
                ?? throw new InvalidOperationException("PostgreSQL load test requires the isolated test connection.");
            var queryPlanInterceptor = new ExplainFirstInvoiceWorkspaceScanInterceptor(output);
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql(testConnectionString)
                .AddInterceptors(queryPlanInterceptor)
                .LogTo(message =>
                {
                    const string marker = "Executed DbCommand (";
                    var markerStart = message.IndexOf(marker, StringComparison.Ordinal);
                    if (markerStart < 0) return;
                    var durationStart = markerStart + marker.Length;
                    var durationEnd = message.IndexOf("ms)", durationStart, StringComparison.Ordinal);
                    if (durationEnd <= durationStart || !int.TryParse(message.AsSpan(durationStart, durationEnd - durationStart), out var durationMs) || durationMs < 100) return;
                    var commandStart = message.IndexOf("SELECT", durationEnd, StringComparison.OrdinalIgnoreCase);
                    if (commandStart < 0) commandStart = message.IndexOf("WITH", durationEnd, StringComparison.OrdinalIgnoreCase);
                    var command = commandStart < 0 ? message[durationEnd..] : message[commandStart..];
                    command = command.Replace('\r', ' ').Replace('\n', ' ');
                    output.WriteLine($"Fatura tarama SQL'i {durationMs} ms: {command[..Math.Min(command.Length, 220)]}");
                }, Microsoft.Extensions.Logging.LogLevel.Information)
                .Options;
            await using var db = new AppDbContext(options);
            var dataProtection = new EphemeralDataProtectionProvider();
            var service = InvoicingBillingServiceGraph.Create(
                db,
                new CursorCodec(dataProtection, fixture.TimeProvider),
                dataProtection,
                null!,
                new ConfigurationBuilder().Build(),
                fixture.TimeProvider,
                null!);
            var request = new InvoiceWorkspacePageQuery(PageNumber: 1, PageSize: 20, Tab: "DUE_SOON");
            var sampleDurations = new long[5];
            InvoiceWorkspacePageView? page = null;
            for (var sampleIndex = 0; sampleIndex < sampleDurations.Length; sampleIndex++)
            {
                var timer = System.Diagnostics.Stopwatch.StartNew();
                var measuredPage = await service.WorkspacePageAsync(tenant.Id, request, CancellationToken.None);
                timer.Stop();
                sampleDurations[sampleIndex] = timer.ElapsedMilliseconds;
                page ??= measuredPage;
                Assert.Equal(candidateCount, measuredPage.TotalCount);
                Assert.Equal(candidateCount, measuredPage.DueSoonCount);
                Assert.Equal(candidateCount, measuredPage.UninvoicedCount);
                Assert.Equal(20, measuredPage.Items.Count);
                Assert.Equal(5_000, measuredPage.TotalPages);
            }

            Array.Sort(sampleDurations);
            var p95Sample = sampleDurations[(int)Math.Ceiling(sampleDurations.Length * 0.95) - 1];
            output.WriteLine($"100.000 fatura adayı: {sampleDurations.Length} istek, örnek ms=[{string.Join(",", sampleDurations)}], nearest-rank p95={p95Sample} ms; dönen satır: {page!.Items.Count}.");

            queryPlanInterceptor.CaptureNext = true;
            var diagnosticPage = await service.WorkspacePageAsync(tenant.Id, request, CancellationToken.None);
            Assert.Equal(candidateCount, diagnosticPage.TotalCount);

            await db.Database.OpenConnectionAsync();
            try
            {
                // The 100k rows were inserted just now; without fresh statistics the planner sometimes
                // picks a sequential scan, which made this plan assertion fail intermittently in CI.
                await using (var analyze = db.Database.GetDbConnection().CreateCommand())
                {
                    analyze.CommandText = "ANALYZE sales.shipment_packages";
                    await analyze.ExecuteNonQueryAsync(CancellationToken.None);
                }
                await using var explainCommand = db.Database.GetDbConnection().CreateCommand();
                explainCommand.CommandText = "EXPLAIN (ANALYZE, BUFFERS) SELECT \"Id\", \"StatusOccurredAt\" FROM sales.shipment_packages WHERE \"TenantId\" = @tenantId ORDER BY \"StatusOccurredAt\" DESC, \"Id\" DESC LIMIT 2000";
                var tenantParameter = explainCommand.CreateParameter();
                tenantParameter.ParameterName = "tenantId";
                tenantParameter.Value = tenant.Id;
                explainCommand.Parameters.Add(tenantParameter);
                var planLines = new List<string>();
                await using var planReader = await explainCommand.ExecuteReaderAsync(CancellationToken.None);
                while (await planReader.ReadAsync(CancellationToken.None)) planLines.Add(planReader.GetString(0));
                var plan = string.Join(Environment.NewLine, planLines);
                output.WriteLine($"Fatura aday anahtar-imleç EXPLAIN: {plan}");
                Assert.Contains("IX_shipment_packages_TenantId_StatusOccurredAt_Id", plan, StringComparison.Ordinal);
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }

            Assert.NotNull(page);
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task ReturnLifecycle_CursorsBothCargoGroupsAcrossRuns()
    {
        var tenant = NewTenant("return-cursor");
        var connection = NewQuestionConnection(tenant);
        var orderId = Guid.CreateVersion7();
        var order = NewInvoiceTestOrder(tenant.Id, connection.Id, orderId, "return-lifecycle-order", isReturnClaim: false, fixture.Now);
        var missingCargoClaims = Enumerable.Range(0, 30)
            .Select(index => NewReturnLifecycleClaim(tenant.Id, connection.Id, orderId, Guid.Parse($"0199a5a1-1c00-7000-8000-{index + 1:D12}"), $"missing-{index:D2}", fixture.Now, hasCargo: false))
            .ToArray();
        var completeCargoClaims = Enumerable.Range(0, 10)
            .Select(index => NewReturnLifecycleClaim(tenant.Id, connection.Id, orderId, Guid.Parse($"0199a5a1-1c00-7000-8000-{index + 31:D12}"), $"complete-{index:D2}", fixture.Now, hasCargo: true))
            .ToArray();
        var returnsPort = new ReadOnlyReturnTestPort(fixture.Now);

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.Orders.Add(order);
            seedDb.ReturnClaims.AddRange(missingCargoClaims.Concat(completeCargoClaims));
            await seedDb.SaveChangesAsync();
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["MarketplaceSync:ReturnLifecycle:BatchSize"] = "4"
        }).Build();

        try
        {
            for (var run = 0; run < 2; run++)
            {
                await using var db = fixture.CreateContext();
                var processor = new MarketplaceJobProcessor(
                    db, null!, null!, null!, null!, null!, null!, null!, returnsPort, null!, null!,
                    configuration, fixture.TimeProvider);
                var result = await processor.ProcessAsync(
                    tenant.Id,
                    connection.Id,
                    MarketplaceJobTypes.ReturnStatusSync,
                    "{}",
                    $"return-lifecycle-cursor-{run}",
                    CancellationToken.None);

                Assert.True(result.Succeeded);
            }

            Assert.Equal(8, returnsPort.ReadCalls.Count);
            Assert.Equal(missingCargoClaims.Take(4).Select(claim => claim.ExternalClaimId), returnsPort.ReadCalls.Where(id => id.StartsWith("missing-", StringComparison.Ordinal)));
            Assert.Equal(completeCargoClaims.Take(4).Select(claim => claim.ExternalClaimId), returnsPort.ReadCalls.Where(id => id.StartsWith("complete-", StringComparison.Ordinal)));

            await using var verificationDb = fixture.CreateContext();
            var cursors = await verificationDb.SyncCursors.AsNoTracking()
                .Where(cursor => cursor.TenantId == tenant.Id && cursor.ConnectionId == connection.Id)
                .ToDictionaryAsync(cursor => cursor.ResourceType);
            Assert.Equal(missingCargoClaims[3].Id.ToString("D"), cursors["RETURN_LIFECYCLE_CARGO_MISSING"].OpaqueCursor);
            Assert.Equal(completeCargoClaims[3].Id.ToString("D"), cursors["RETURN_LIFECYCLE_CARGO_COMPLETE"].OpaqueCursor);
        }
        finally
        {
            await DeleteReturnLifecycleTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task HepsiburadaAcceptedReturnSync_MovesClaimOutOfActionRequiredIntoApprovedList()
    {
        var tenant = NewTenant("hepsiburada-return-status-sync");
        var connection = NewQuestionConnection(tenant);
        connection.PlatformCode = "HEPSIBURADA";
        connection.ApiVersion = "V1.0";
        var orderId = Guid.CreateVersion7();
        var order = NewInvoiceTestOrder(tenant.Id, connection.Id, orderId, "return-status-order", isReturnClaim: false, fixture.Now);
        var claim = NewReturnLifecycleClaim(tenant.Id, connection.Id, orderId, Guid.CreateVersion7(), "accepted-claim", fixture.Now, hasCargo: false);
        claim.Status = ReturnClaimStatus.ActionRequired;
        claim.RawStatus = "AwaitingAction";
        claim.LastRemoteModifiedAt = fixture.Now.AddMinutes(-10);
        var returnsPort = new ReadOnlyReturnTestPort(fixture.Now, rawStatus: "Accepted", externalOrderId: order.ExternalOrderId, listedClaimId: "accepted-claim");

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.Orders.Add(order);
            seedDb.ReturnClaims.Add(claim);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using (var processorDb = fixture.CreateContext())
            {
                var processor = new MarketplaceJobProcessor(
                    processorDb, null!, null!, null!, null!, null!, null!, null!, returnsPort, null!, null!,
                    new ConfigurationBuilder().Build(), fixture.TimeProvider);
                var result = await processor.ProcessAsync(
                    tenant.Id,
                    connection.Id,
                    MarketplaceJobTypes.ReturnStatusSync,
                    "{}",
                    "hepsiburada-return-status-sync",
                    CancellationToken.None);

                Assert.True(result.Succeeded);
                // Hepsiburada has no single-claim read: the open claim is found in the status it moved on to.
                Assert.Empty(returnsPort.ReadCalls);
                Assert.Equal("Accepted", returnsPort.ListedStatuses[0]);
            }

            await using var verificationDb = fixture.CreateContext();
            var persistedClaim = await verificationDb.ReturnClaims.AsNoTracking().SingleAsync(row => row.TenantId == tenant.Id && row.Id == claim.Id);
            Assert.Equal(ReturnClaimStatus.Approved, persistedClaim.Status);
            Assert.Equal("Accepted", persistedClaim.RawStatus);

            var listService = new MarketplaceSalesService(
                verificationDb,
                new CursorCodec(new EphemeralDataProtectionProvider(), fixture.TimeProvider),
                new ConfigurationBuilder().Build(),
                null!, null!, null!, null!, fixture.TimeProvider);
            var approved = await listService.ReturnsAsync(tenant.Id, 20, null, new ReturnListQuery(Status: "APPROVED"), latest: true, CancellationToken.None);
            var actionRequired = await listService.ReturnsAsync(tenant.Id, 20, null, new ReturnListQuery(Status: "ACTION_REQUIRED"), latest: true, CancellationToken.None);
            var analysis = await listService.ReturnsAsync(tenant.Id, 20, null, new ReturnListQuery(Status: "REVIEW"), latest: true, CancellationToken.None);

            Assert.Equal(1, approved.TotalCount);
            Assert.Equal("APPROVED", Assert.Single(approved.Items).Status);
            Assert.Equal(0, actionRequired.TotalCount);
            Assert.Empty(actionRequired.Items);
            Assert.Equal(0, analysis.TotalCount);
            Assert.Empty(analysis.Items);
        }
        finally
        {
            await DeleteReturnLifecycleTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task HepsiburadaCancelledReturn_WithADecisionIsKeptAsCancelled()
    {
        var tenant = NewTenant("hb-cancelled-with-history");
        var connection = NewQuestionConnection(tenant);
        connection.PlatformCode = "HEPSIBURADA";
        connection.ApiVersion = "V1.0";
        var orderId = Guid.CreateVersion7();
        var order = NewInvoiceTestOrder(tenant.Id, connection.Id, orderId, "cancelled-history-order", isReturnClaim: false, fixture.Now);
        var claim = NewReturnLifecycleClaim(tenant.Id, connection.Id, orderId, Guid.CreateVersion7(), "cancelled-claim", fixture.Now, hasCargo: false);
        claim.Status = ReturnClaimStatus.ActionRequired;
        claim.RawStatus = "AwaitingAction";
        claim.LastRemoteModifiedAt = fixture.Now.AddMinutes(-10);
        var decision = new ReturnDecision { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ClaimId = claim.Id, Action = "APPROVE", IdempotencyKey = $"cancelled-history:{Guid.NewGuid():N}", Status = "MANUAL_REVIEW", ErrorCode = "EXTERNAL_EFFECT_VERIFYING", ActorUserId = Guid.NewGuid(), CreatedAt = fixture.Now.AddMinutes(-5) };
        var returnsPort = new ReadOnlyReturnTestPort(fixture.Now, rawStatus: "Cancelled", externalOrderId: order.ExternalOrderId, listedClaimId: "cancelled-claim");

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.Orders.Add(order);
            seedDb.ReturnClaims.Add(claim);
            seedDb.ReturnDecisions.Add(decision);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using (var processorDb = fixture.CreateContext())
            {
                var processor = new MarketplaceJobProcessor(
                    processorDb, null!, null!, null!, null!, null!, null!, null!, returnsPort, null!, null!,
                    new ConfigurationBuilder().Build(), fixture.TimeProvider);
                var result = await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ReturnStatusSync, "{}", "hepsiburada-cancelled-with-history", CancellationToken.None);
                Assert.True(result.Succeeded, result.ErrorSummary);
            }

            await using var verificationDb = fixture.CreateContext();
            var persistedClaim = await verificationDb.ReturnClaims.AsNoTracking().SingleAsync(row => row.TenantId == tenant.Id && row.Id == claim.Id);
            Assert.Equal(ReturnClaimStatus.Cancelled, persistedClaim.Status);
            var persistedDecision = await verificationDb.ReturnDecisions.AsNoTracking().SingleAsync(row => row.TenantId == tenant.Id && row.Id == decision.Id);
            Assert.Equal("MANUAL_REVIEW", persistedDecision.Status);
            Assert.Equal("RETURN_ACTION_READBACK_CONFLICT", persistedDecision.ErrorCode);
            Assert.True(await verificationDb.OperationalIssues.AnyAsync(row => row.TenantId == tenant.Id && row.Code == "RETURN_CLAIM_CANCELLED_WITH_HISTORY"));
        }
        finally
        {
            await using (var cleanupDb = fixture.CreateContext())
                await cleanupDb.ReturnDecisions.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await DeleteReturnLifecycleTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task HepsiburadaClaimSentForReview_IsFollowedUpAndItsDecisionSettled()
    {
        var tenant = NewTenant("hb-preapproval-follow-up");
        var connection = NewQuestionConnection(tenant);
        connection.PlatformCode = "HEPSIBURADA";
        connection.ApiVersion = "V1.0";
        var orderId = Guid.CreateVersion7();
        var order = NewInvoiceTestOrder(tenant.Id, connection.Id, orderId, "preapproval-order", isReturnClaim: false, fixture.Now);
        var claim = NewReturnLifecycleClaim(tenant.Id, connection.Id, orderId, Guid.CreateVersion7(), "preapproval-claim", fixture.Now, hasCargo: false);
        claim.Status = ReturnClaimStatus.AwaitingShipment;
        claim.RawStatus = "PREAPPROVAL_CONFIRM_SUBMITTED";
        claim.LastRemoteModifiedAt = fixture.Now.AddMinutes(-10);
        var decision = new ReturnDecision { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ClaimId = claim.Id, Action = "PREAPPROVAL_CONFIRM", IdempotencyKey = $"preapproval:{Guid.NewGuid():N}", Status = "MANUAL_REVIEW", ErrorCode = "EXTERNAL_EFFECT_VERIFYING", ActorUserId = Guid.NewGuid(), CreatedAt = fixture.Now.AddMinutes(-5) };
        var returnsPort = new ReadOnlyReturnTestPort(fixture.Now, rawStatus: "AwaitingAction", externalOrderId: order.ExternalOrderId, listedClaimId: "preapproval-claim");

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.Orders.Add(order);
            seedDb.ReturnClaims.Add(claim);
            seedDb.ReturnDecisions.Add(decision);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using (var processorDb = fixture.CreateContext())
            {
                var processor = new MarketplaceJobProcessor(
                    processorDb, null!, null!, null!, null!, null!, null!, null!, returnsPort, null!, null!,
                    new ConfigurationBuilder().Build(), fixture.TimeProvider);
                var result = await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ReturnStatusSync, "{}", "hepsiburada-preapproval-follow-up", CancellationToken.None);
                Assert.True(result.Succeeded, result.ErrorSummary);
            }

            await using var verificationDb = fixture.CreateContext();
            Assert.Equal("AwaitingAction", (await verificationDb.ReturnClaims.AsNoTracking().SingleAsync(row => row.TenantId == tenant.Id && row.Id == claim.Id)).RawStatus);
            Assert.Equal("SUCCEEDED", (await verificationDb.ReturnDecisions.AsNoTracking().SingleAsync(row => row.TenantId == tenant.Id && row.Id == decision.Id)).Status);
        }
        finally
        {
            await using (var cleanupDb = fixture.CreateContext())
                await cleanupDb.ReturnDecisions.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await DeleteReturnLifecycleTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task UnresolvedReturnEffect_FailsTheDecisionInsteadOfLeavingItInProgress()
    {
        var tenant = NewTenant("unresolved-return-effect");
        var connection = NewQuestionConnection(tenant);
        connection.PlatformCode = "HEPSIBURADA";
        connection.ApiVersion = "V1.0";
        var orderId = Guid.CreateVersion7();
        var order = NewInvoiceTestOrder(tenant.Id, connection.Id, orderId, "unresolved-effect-order", isReturnClaim: false, fixture.Now);
        var claim = NewReturnLifecycleClaim(tenant.Id, connection.Id, orderId, Guid.CreateVersion7(), "unresolved-claim", fixture.Now, hasCargo: false);
        claim.Status = ReturnClaimStatus.ActionRequired;
        claim.RawStatus = "AwaitingAction";
        var key = $"unresolved-effect:{Guid.NewGuid():N}";
        var decision = new ReturnDecision { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ClaimId = claim.Id, Action = "APPROVE", IdempotencyKey = key, Status = "MANUAL_REVIEW", ErrorCode = "EXTERNAL_EFFECT_VERIFYING", ActorUserId = Guid.NewGuid(), CreatedAt = fixture.Now.AddMinutes(-31) };
        var effect = new ExternalEffectRecord
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            EffectType = "HEPSIBURADA_INSTANT_RETURN_ACTION",
            IdempotencyKey = key,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-31),
            ConnectionId = connection.Id,
            TargetId = claim.Id,
            Action = "RETURN_APPROVE",
            // Four unclear reads over 30 min of verification already happened (Q5); this read is the fifth.
            UnclearChecks = 4,
            VerificationSeconds = 30 * 60,
            LastCheckedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
        };

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.Orders.Add(order);
            seedDb.ReturnClaims.Add(claim);
            seedDb.ReturnDecisions.Add(decision);
            seedDb.ExternalEffectRecords.Add(effect);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using (var processorDb = fixture.CreateContext())
            {
                var processor = new MarketplaceJobProcessor(
                    processorDb, null!, null!, null!, null!, null!, null!, null!, new UnreadableReturnTestPort(), null!, null!,
                    new ConfigurationBuilder().Build(), TimeProvider.System);
                var result = await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ExternalEffectReconcile, $$"""{"effectId":"{{effect.Id}}"}""", "unresolved-return-effect", CancellationToken.None);
                Assert.Equal((JobCompletionKind.ManualReview, "EXTERNAL_EFFECT_UNRESOLVED"), (result.Kind, result.ErrorCode));
            }

            await using var verificationDb = fixture.CreateContext();
            var persistedDecision = await verificationDb.ReturnDecisions.AsNoTracking().SingleAsync(row => row.TenantId == tenant.Id && row.Id == decision.Id);
            Assert.Equal("FAILED", persistedDecision.Status);
            Assert.Equal("EXTERNAL_EFFECT_UNRESOLVED", persistedDecision.ErrorCode);
            Assert.Equal("UNRESOLVED", (await verificationDb.ExternalEffectRecords.AsNoTracking().SingleAsync(row => row.TenantId == tenant.Id && row.Id == effect.Id)).Outcome);
        }
        finally
        {
            await using (var cleanupDb = fixture.CreateContext())
            {
                await cleanupDb.ExternalEffectRecords.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
                await cleanupDb.ReturnDecisions.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
                await cleanupDb.PanelNotifications.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            }
            await DeleteReturnLifecycleTestTenantAsync(tenant.Id);
        }
    }

    private sealed class UnreadableReturnTestPort : IReturnPort
    {
        public Task<AdapterResult<AdapterPageResult<RemoteReturnClaim>>> PollAsync(AdapterContext context, ReturnPollWindow window, AdapterPageRequest page, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteReturnClaim>> GetAsync(AdapterContext context, string externalReturnId, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<RemoteReturnClaim>.Failure(new AdapterError(AdapterErrorClass.NotSupported, "RETURN_READ_UNSUPPORTED", "unsupported", null, null, null)));
        public Task<AdapterResult<IReadOnlyList<ReturnIssueReason>>> IssueReasonsAsync(AdapterContext context, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<ReturnActionResult>> ExecuteAsync(AdapterContext context, ReturnActionCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    [PostgreSqlFact]
    public async Task ReturnsList_ShowsClaimsForTenantWhoseOnlyMarketplaceIsN11()
    {
        var tenant = NewTenant("n11-only-returns-list");
        var connection = NewQuestionConnection(tenant);
        connection.PlatformCode = "N11";
        var orderId = Guid.CreateVersion7();
        var order = NewInvoiceTestOrder(tenant.Id, connection.Id, orderId, "n11-return-order", isReturnClaim: false, fixture.Now);
        var claim = NewReturnLifecycleClaim(tenant.Id, connection.Id, orderId, Guid.CreateVersion7(), "n11-claim", fixture.Now, hasCargo: false);

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.Orders.Add(order);
            seedDb.ReturnClaims.Add(claim);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using var db = fixture.CreateContext();
            var listService = new MarketplaceSalesService(
                db,
                new CursorCodec(new EphemeralDataProtectionProvider(), fixture.TimeProvider),
                new ConfigurationBuilder().Build(),
                null!, null!, null!, null!, fixture.TimeProvider);
            var returns = await listService.ReturnsAsync(tenant.Id, 20, null, new ReturnListQuery(), latest: true, CancellationToken.None);

            Assert.Equal(1, returns.TotalCount);
            var item = Assert.Single(returns.Items);
            Assert.Equal(claim.Id, item.Id);
            Assert.Equal("N11", item.PlatformCode);
        }
        finally
        {
            await DeleteReturnLifecycleTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task RequiredAttributeMappingSummary_MatchesPublicationReadinessForCurrentSnapshot()
    {
        var tenant = NewTenant("required-attribute-snapshot");
        var connection = NewQuestionConnection(tenant);
        var productId = Guid.CreateVersion7();
        var categoryId = Guid.CreateVersion7();
        var brandId = Guid.CreateVersion7();
        var attributeId = Guid.CreateVersion7();
        var categorySnapshot = NewReferenceSnapshot(tenant.Id, connection.Id, "CATEGORIES", "", fixture.Now, "categories-v1");
        var brandSnapshot = NewReferenceSnapshot(tenant.Id, connection.Id, "BRANDS", "", fixture.Now, "brands-v1");
        var oldAttributeSnapshot = NewReferenceSnapshot(tenant.Id, connection.Id, "CATEGORY_ATTRIBUTES", "123", fixture.Now.AddDays(-1), "attributes-v1", isCurrent: false);
        var currentAttributeSnapshot = NewReferenceSnapshot(tenant.Id, connection.Id, "CATEGORY_ATTRIBUTES", "123", fixture.Now, "attributes-v2");
        var category = new Category
        {
            Id = categoryId,
            TenantId = tenant.Id,
            Name = "Test kategori",
            NormalizedName = "TEST KATEGORI",
            Path = "Test kategori",
            IsLeaf = true,
            IsActive = true,
            CreatedAt = fixture.Now,
            UpdatedAt = fixture.Now,
            Version = 1
        };
        var brand = new Brand
        {
            Id = brandId,
            TenantId = tenant.Id,
            Name = "Test marka",
            NormalizedName = "TEST MARKA",
            IsActive = true,
            CreatedAt = fixture.Now,
            UpdatedAt = fixture.Now,
            Version = 1
        };
        var attribute = new AttributeDefinition
        {
            Id = attributeId,
            TenantId = tenant.Id,
            Code = $"REQUIRED-{Guid.NewGuid():N}",
            Name = "Beden",
            DataType = AttributeDataType.Text,
            CreatedAt = fixture.Now,
            UpdatedAt = fixture.Now,
            Version = 1
        };
        var product = new Product
        {
            Id = productId,
            TenantId = tenant.Id,
            Title = "Test ürün",
            Description = "Snapshot doğrulama testi",
            CategoryId = categoryId,
            BrandId = brandId,
            CreatedAt = fixture.Now,
            UpdatedAt = fixture.Now,
            Version = 1
        };
        var categoryMapping = new CategoryMapping
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            SnapshotId = categorySnapshot.Id,
            LocalId = categoryId,
            ExternalId = "123",
            Status = "VERIFIED",
            VerifiedAt = fixture.Now,
            Version = 1
        };
        var brandMapping = new BrandMapping
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            SnapshotId = brandSnapshot.Id,
            LocalId = brandId,
            ExternalId = "456",
            Status = "VERIFIED",
            VerifiedAt = fixture.Now,
            Version = 1
        };
        var attributeMapping = new AttributeMapping
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            SnapshotId = oldAttributeSnapshot.Id,
            LocalId = attributeId,
            ScopeExternalId = "123",
            ExternalId = "size",
            Status = "VERIFIED",
            VerifiedAt = fixture.Now.AddDays(-1),
            Version = 1
        };
        var profile = new ChannelListingProfile
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            ProductId = productId,
            Enabled = true,
            DesiredStatus = "ACTIVE",
            ActualStatus = "DRAFT",
            Version = 1
        };

        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.Categories.Add(category);
        db.Brands.Add(brand);
        db.AttributeDefinitions.Add(attribute);
        db.Products.Add(product);
        db.ReferenceSnapshots.AddRange(categorySnapshot, brandSnapshot, oldAttributeSnapshot, currentAttributeSnapshot);
        db.ReferenceItems.AddRange(
            NewReferenceItem(tenant.Id, connection.Id, categorySnapshot.Id, "CATEGORIES", "123", "Test kategori", isLeaf: true),
            NewReferenceItem(tenant.Id, connection.Id, brandSnapshot.Id, "BRANDS", "456", "Test marka"),
            NewReferenceItem(tenant.Id, connection.Id, oldAttributeSnapshot.Id, "CATEGORY_ATTRIBUTES", "size", "Beden", isRequired: true),
            NewReferenceItem(tenant.Id, connection.Id, currentAttributeSnapshot.Id, "CATEGORY_ATTRIBUTES", "size", "Beden", isRequired: true));
        db.CategoryMappings.Add(categoryMapping);
        db.BrandMappings.Add(brandMapping);
        db.AttributeMappings.Add(attributeMapping);
        db.ChannelListingProfiles.Add(profile);
        await db.SaveChangesAsync();

        var referenceData = new ReferenceDataService(db, fixture.TimeProvider);
        var publicationComposer = new ProductPublicationComposer(db, new ConfigurationBuilder().Build());
        var staleSummary = await referenceData.ListMappingsAsync(tenant.Id, "categories", connection.Id, "*", CancellationToken.None);
        var stalePublication = await publicationComposer.BuildAsync(tenant.Id, productId, connection.Id, CancellationToken.None);

        Assert.True(staleSummary.Succeeded, staleSummary.Error?.Message);
        Assert.Equal(1, Assert.Single(staleSummary.Value!).MissingRequiredAttributeCount);
        Assert.Equal("REQUIRED_ATTRIBUTE_MAPPING_REQUIRED", stalePublication.Error?.Code);

        attributeMapping.SnapshotId = currentAttributeSnapshot.Id;
        attributeMapping.Version++;
        await db.SaveChangesAsync();

        var currentSummary = await referenceData.ListMappingsAsync(tenant.Id, "categories", connection.Id, "*", CancellationToken.None);
        var currentPublication = await publicationComposer.BuildAsync(tenant.Id, productId, connection.Id, CancellationToken.None);

        Assert.True(currentSummary.Succeeded, currentSummary.Error?.Message);
        Assert.Equal(0, Assert.Single(currentSummary.Value!).MissingRequiredAttributeCount);
        Assert.NotEqual("REQUIRED_ATTRIBUTE_MAPPING_REQUIRED", currentPublication.Error?.Code);
        Assert.Equal("PRODUCT_VARIANT_REQUIRED", currentPublication.Error?.Code);
    }

    [PostgreSqlFact]
    public async Task NameHints_BridgeTheNamesUsedOnTheOtherMarketplace()
    {
        var tenant = NewTenant("name-hints");
        var trendyol = NewQuestionConnection(tenant);
        var hepsiburada = NewQuestionConnection(tenant);
        hepsiburada.PlatformCode = "HEPSIBURADA";
        var fabricId = Guid.CreateVersion7();
        var cotton = new AttributeValue { Id = Guid.CreateVersion7(), TenantId = tenant.Id, AttributeId = fabricId, Value = "Pamuklu", NormalizedValue = "PAMUKLU", SortOrder = 0, IsActive = true, Version = 1 };
        var attributes = NewReferenceSnapshot(tenant.Id, trendyol.Id, "CATEGORY_ATTRIBUTES", "100", fixture.Now, "attributes");
        var fabrics = NewReferenceSnapshot(tenant.Id, trendyol.Id, "ATTRIBUTE_VALUES", "100/21", fixture.Now, "fabrics");

        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.AddRange(trendyol, hepsiburada);
        db.AttributeDefinitions.Add(new AttributeDefinition { Id = fabricId, TenantId = tenant.Id, Code = $"FABRIC-{Guid.NewGuid():N}", Name = "Kumaş", DataType = AttributeDataType.Text, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 });
        db.AttributeValues.Add(cotton);
        db.ReferenceSnapshots.AddRange(attributes, fabrics);
        db.ReferenceItems.AddRange(
            NewReferenceItem(tenant.Id, trendyol.Id, attributes.Id, "CATEGORY_ATTRIBUTES", "21", "Materyal"),
            NewReferenceItem(tenant.Id, trendyol.Id, fabrics.Id, "ATTRIBUTE_VALUES", "301", "%100 Pamuk"));
        db.AttributeMappingTemplates.Add(new AttributeMappingTemplate { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = trendyol.Id, ExternalAttributeId = "21", LocalAttributeId = fabricId, UpdatedAt = fixture.Now });
        db.AttributeValueMappingTemplates.Add(new AttributeValueMappingTemplate { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = trendyol.Id, ExternalAttributeId = "21", LocalValueId = cotton.Id, ExternalValueId = "301", UpdatedAt = fixture.Now });
        await db.SaveChangesAsync();
        var service = new ReferenceDataService(db, fixture.TimeProvider);

        var valueHints = await service.MarketplaceNameHintsAsync(tenant.Id, fabricId, hepsiburada.Id, CancellationToken.None);
        var attributeHints = await service.AttributeNameHintsAsync(tenant.Id, hepsiburada.Id, CancellationToken.None);
        var ownHints = await service.MarketplaceNameHintsAsync(tenant.Id, fabricId, trendyol.Id, CancellationToken.None);

        Assert.Equal(["Materyal"], valueHints.Value!.AttributeNames);
        Assert.Equal(["%100 Pamuk"], valueHints.Value.ValueNames[cotton.Id]);
        Assert.Equal(["Materyal"], attributeHints.Value![fabricId]);
        // The target connection's own decisions are not offered as hints for itself.
        Assert.Empty(ownHints.Value!.AttributeNames);
        Assert.Empty(ownHints.Value.ValueNames);
        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task MappingConflicts_ListSameCategoryDuplicatesAndCrossCategoryDifferences()
    {
        var tenant = NewTenant("mapping-conflicts");
        var connection = NewQuestionConnection(tenant);
        var colourId = Guid.CreateVersion7();
        var black = new AttributeValue { Id = Guid.CreateVersion7(), TenantId = tenant.Id, AttributeId = colourId, Value = "Siyah", NormalizedValue = "SİYAH", SortOrder = 0, IsActive = true, Version = 1 };
        var tshirtColours = NewReferenceSnapshot(tenant.Id, connection.Id, "ATTRIBUTE_VALUES", "100/12", fixture.Now, "tshirt-colours");
        var blouseColours = NewReferenceSnapshot(tenant.Id, connection.Id, "ATTRIBUTE_VALUES", "200/12", fixture.Now, "blouse-colours");
        AttributeValueMapping Mapping(ReferenceSnapshot snapshot, string externalId) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = snapshot.Id, LocalId = black.Id, ScopeExternalId = snapshot.ScopeExternalId, ExternalId = externalId, Status = "VERIFIED", VerifiedAt = fixture.Now, Version = 1 };

        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.AttributeDefinitions.Add(new AttributeDefinition { Id = colourId, TenantId = tenant.Id, Code = $"COLOUR-{Guid.NewGuid():N}", Name = "Renk", DataType = AttributeDataType.Text, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 });
        db.AttributeValues.Add(black);
        db.ReferenceSnapshots.AddRange(tshirtColours, blouseColours);
        db.ReferenceItems.AddRange(
            NewReferenceItem(tenant.Id, connection.Id, tshirtColours.Id, "ATTRIBUTE_VALUES", "13", "Siyah"),
            NewReferenceItem(tenant.Id, connection.Id, tshirtColours.Id, "ATTRIBUTE_VALUES", "14", "Siyah Melanj"),
            NewReferenceItem(tenant.Id, connection.Id, blouseColours.Id, "ATTRIBUTE_VALUES", "15", "Gece Siyahı"));
        // T-shirt maps Siyah to both 13 and 14; Bluz maps it to 15.
        db.AttributeValueMappings.AddRange(Mapping(tshirtColours, "13"), Mapping(tshirtColours, "14"), Mapping(blouseColours, "15"));
        await db.SaveChangesAsync();

        var conflicts = await new ReferenceDataService(db, fixture.TimeProvider).ListMappingConflictsAsync(tenant.Id, connection.Id, CancellationToken.None);

        Assert.True(conflicts.Succeeded, conflicts.Error?.Message);
        var same = Assert.Single(conflicts.Value!.SameCategory);
        Assert.Equal(("100/12", "Siyah"), (same.ScopeExternalId, same.LocalValueName));
        Assert.Equal(new[] { "Siyah", "Siyah Melanj" }, same.Options.Select(option => option.Name).Order());
        var cross = Assert.Single(conflicts.Value.CrossCategory);
        Assert.Equal(3, cross.Options.Count);
        // Each cross-category option names the categories holding it with their versions, for the "use this everywhere" save.
        var blouseScope = Assert.Single(cross.Options.Single(option => option.ExternalId == "15").Scopes!);
        Assert.Equal(("200/12", 1L), (blouseScope.ScopeExternalId, blouseScope.Version));
        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task ConnectionDefault_CoversARequiredAttributeTheProductLeavesEmpty()
    {
        var tenant = NewTenant("attribute-default");
        var connection = NewQuestionConnection(tenant);
        var categoryId = Guid.CreateVersion7();
        var brandId = Guid.CreateVersion7();
        var productId = Guid.CreateVersion7();
        var categories = NewReferenceSnapshot(tenant.Id, connection.Id, "CATEGORIES", "", fixture.Now, "categories");
        var brands = NewReferenceSnapshot(tenant.Id, connection.Id, "BRANDS", "", fixture.Now, "brands");
        var attributes = NewReferenceSnapshot(tenant.Id, connection.Id, "CATEGORY_ATTRIBUTES", "123", fixture.Now, "attributes");
        var origins = NewReferenceSnapshot(tenant.Id, connection.Id, "ATTRIBUTE_VALUES", "123/500", fixture.Now, "origins");

        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.Categories.Add(new Category { Id = categoryId, TenantId = tenant.Id, Name = "Test kategori", NormalizedName = "TEST KATEGORI", Path = "Test kategori", IsLeaf = true, IsActive = true, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 });
        db.Brands.Add(new Brand { Id = brandId, TenantId = tenant.Id, Name = "Test marka", NormalizedName = "TEST MARKA", IsActive = true, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 });
        db.Products.Add(new Product { Id = productId, TenantId = tenant.Id, Title = "Test ürün", Description = "Varsayılan testi", CategoryId = categoryId, BrandId = brandId, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 });
        db.ReferenceSnapshots.AddRange(categories, brands, attributes, origins);
        db.ReferenceItems.AddRange(
            NewReferenceItem(tenant.Id, connection.Id, categories.Id, "CATEGORIES", "123", "Test kategori", isLeaf: true),
            NewReferenceItem(tenant.Id, connection.Id, brands.Id, "BRANDS", "456", "Test marka"),
            NewReferenceItem(tenant.Id, connection.Id, attributes.Id, "CATEGORY_ATTRIBUTES", "500", "Menşei", isRequired: true),
            NewReferenceItem(tenant.Id, connection.Id, origins.Id, "ATTRIBUTE_VALUES", "77", "TR"));
        db.CategoryMappings.Add(new CategoryMapping { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = categories.Id, LocalId = categoryId, ExternalId = "123", Status = "VERIFIED", VerifiedAt = fixture.Now, Version = 1 });
        db.BrandMappings.Add(new BrandMapping { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = brands.Id, LocalId = brandId, ExternalId = "456", Status = "VERIFIED", VerifiedAt = fixture.Now, Version = 1 });
        db.ChannelListingProfiles.Add(new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ProductId = productId, Enabled = true, DesiredStatus = "ACTIVE", ActualStatus = "DRAFT", Version = 1 });
        await db.SaveChangesAsync();

        var referenceData = new ReferenceDataService(db, fixture.TimeProvider);
        var composer = new ProductPublicationComposer(db, new ConfigurationBuilder().Build());
        Assert.Equal("REQUIRED_ATTRIBUTE_MAPPING_REQUIRED", (await composer.BuildAsync(tenant.Id, productId, connection.Id, CancellationToken.None)).Error?.Code);

        Assert.Equal("ATTRIBUTE_DEFAULT_VALUE_REQUIRED", (await referenceData.UpsertAttributeDefaultAsync(tenant.Id, connection.Id, "500", new UpsertConnectionAttributeDefaultCommand("Menşei", null, null, null), CancellationToken.None)).Error?.Code);
        var saved = await referenceData.UpsertAttributeDefaultAsync(tenant.Id, connection.Id, "500", new UpsertConnectionAttributeDefaultCommand("Menşei", "77", "TR", null), CancellationToken.None);
        Assert.True(saved.Succeeded, saved.Error?.Message);

        // The required attribute no longer blocks: the next check is the missing variant.
        Assert.Equal("PRODUCT_VARIANT_REQUIRED", (await composer.BuildAsync(tenant.Id, productId, connection.Id, CancellationToken.None)).Error?.Code);
        var summary = await referenceData.ListMappingsAsync(tenant.Id, "categories", connection.Id, "*", CancellationToken.None);
        Assert.Equal(0, Assert.Single(summary.Value!).MissingRequiredAttributeCount);
        Assert.Equal("TR", Assert.Single((await referenceData.ListAttributeDefaultsAsync(tenant.Id, connection.Id, CancellationToken.None)).Value!).ValueName);

        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task ProductFieldDefault_SendsEachVariantsOwnModelCode()
    {
        var tenant = NewTenant("product-field-default");
        var connection = NewQuestionConnection(tenant);
        var pazarama = NewQuestionConnection(tenant);
        pazarama.PlatformCode = "PAZARAMA";
        var categoryId = Guid.CreateVersion7();
        var brandId = Guid.CreateVersion7();
        var productId = Guid.CreateVersion7();
        var variantId = Guid.CreateVersion7();
        var categories = NewReferenceSnapshot(tenant.Id, connection.Id, "CATEGORIES", "", fixture.Now, "categories");
        var brands = NewReferenceSnapshot(tenant.Id, connection.Id, "BRANDS", "", fixture.Now, "brands");
        var attributes = NewReferenceSnapshot(tenant.Id, connection.Id, "CATEGORY_ATTRIBUTES", "123", fixture.Now, "attributes");

        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.AddRange(connection, pazarama);
        db.Categories.Add(new Category { Id = categoryId, TenantId = tenant.Id, Name = "Test kategori", NormalizedName = "TEST KATEGORI", Path = "Test kategori", IsLeaf = true, IsActive = true, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 });
        db.Brands.Add(new Brand { Id = brandId, TenantId = tenant.Id, Name = "Test marka", NormalizedName = "TEST MARKA", IsActive = true, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 });
        db.Products.Add(new Product { Id = productId, TenantId = tenant.Id, Title = "Test ürün", Description = "Ürün bilgisi testi", CategoryId = categoryId, BrandId = brandId, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 });
        db.ReferenceSnapshots.AddRange(categories, brands, attributes);
        db.ReferenceItems.AddRange(
            NewReferenceItem(tenant.Id, connection.Id, categories.Id, "CATEGORIES", "123", "Test kategori", isLeaf: true),
            NewReferenceItem(tenant.Id, connection.Id, brands.Id, "BRANDS", "456", "Test marka"),
            NewReferenceItem(tenant.Id, connection.Id, attributes.Id, "CATEGORY_ATTRIBUTES", "600", "Kombin Kodu", isRequired: true, allowsCustomValue: true));
        db.CategoryMappings.Add(new CategoryMapping { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = categories.Id, LocalId = categoryId, ExternalId = "123", Status = "VERIFIED", VerifiedAt = fixture.Now, Version = 1 });
        db.BrandMappings.Add(new BrandMapping { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = brands.Id, LocalId = brandId, ExternalId = "456", Status = "VERIFIED", VerifiedAt = fixture.Now, Version = 1 });
        db.ChannelListingProfiles.Add(new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ProductId = productId, Enabled = true, DesiredStatus = "ACTIVE", ActualStatus = "DRAFT", Version = 1 });
        await db.SaveChangesAsync();

        var referenceData = new ReferenceDataService(db, fixture.TimeProvider);
        var composer = new ProductPublicationComposer(db, new ConfigurationBuilder().Build());
        Assert.Equal("ATTRIBUTE_DEFAULT_SOURCE_INVALID", (await referenceData.UpsertAttributeDefaultAsync(tenant.Id, connection.Id, "600", new UpsertConnectionAttributeDefaultCommand("Kombin Kodu", null, null, null, "COLOUR"), CancellationToken.None)).Error?.Code);
        Assert.Equal("ATTRIBUTE_DEFAULT_VALUE_REQUIRED", (await referenceData.UpsertAttributeDefaultAsync(tenant.Id, connection.Id, "600", new UpsertConnectionAttributeDefaultCommand("Kombin Kodu", null, null, "K-1", "MODEL_CODE"), CancellationToken.None)).Error?.Code);
        // Pazarama sends listed value ids only, so a product field is refused there.
        Assert.Equal("ATTRIBUTE_DEFAULT_SOURCE_UNSUPPORTED", (await referenceData.UpsertAttributeDefaultAsync(tenant.Id, pazarama.Id, "600", new UpsertConnectionAttributeDefaultCommand("Kombin Kodu", null, null, null, "MODEL_CODE"), CancellationToken.None)).Error?.Code);
        var saved = await referenceData.UpsertAttributeDefaultAsync(tenant.Id, connection.Id, "600", new UpsertConnectionAttributeDefaultCommand("Kombin Kodu", null, null, null, "model_code"), CancellationToken.None);
        Assert.True(saved.Succeeded, saved.Error?.Message);
        Assert.Equal("MODEL_CODE", saved.Value!.SourceField);

        // The required attribute no longer blocks: the next check is the missing variant.
        Assert.Equal("PRODUCT_VARIANT_REQUIRED", (await composer.BuildAsync(tenant.Id, productId, connection.Id, CancellationToken.None)).Error?.Code);
        var summary = await referenceData.ListMappingsAsync(tenant.Id, "categories", connection.Id, "*", CancellationToken.None);
        Assert.Equal(0, Assert.Single(summary.Value!).MissingRequiredAttributeCount);

        // A panel attribute the category has no field for (Cep) is left out instead of stopping the publication.
        var pocketId = Guid.CreateVersion7();
        db.AttributeDefinitions.Add(new AttributeDefinition { Id = pocketId, TenantId = tenant.Id, Code = $"POCKET-{Guid.NewGuid():N}", Name = "Cep", DataType = AttributeDataType.Text, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 });
        db.ProductAttributeAssignments.Add(new ProductAttributeAssignment { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = productId, AttributeId = pocketId, TextValue = "Var", Version = 1 });
        // With a model-coded variant the next check is its price offer, not the attribute.
        db.ProductVariants.Add(new ProductVariant { Id = variantId, TenantId = tenant.Id, ProductId = productId, Sku = "PF-1", SkuNormalized = "PF-1", Barcode = "8690000000017", BarcodeNormalized = "8690000000017", ModelCode = "MC-77", OptionSignature = "", CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 });
        await db.SaveChangesAsync();
        Assert.Equal("CHANNEL_OFFER_REQUIRED", (await composer.BuildAsync(tenant.Id, productId, connection.Id, CancellationToken.None)).Error?.Code);
        Assert.Equal("MODEL_CODE", Assert.Single((await referenceData.ListAttributeDefaultsAsync(tenant.Id, connection.Id, CancellationToken.None)).Value!).SourceField);

        await transaction.RollbackAsync();
    }

    // Live 10.11.2026 (MZ052BOD, 7 colours): "Platformlarda Güncelle" with Görseller alone refused two approved colours with
    // "Her varyant için etkin Trendyol fiyat teklifi gerekir": a variant had no price there, although no price goes. The
    // pictures now go; a pick that sends a VAT rate (VAT Oranı) still needs every offer, and the unapproved update
    // sends no price or stock (15.11.2026).
    [PostgreSqlFact]
    public async Task TrendyolImagesOnlyUpdate_DoesNotNeedPriceOffers_ButVatStillDoes()
    {
        var tenant = NewTenant("images-only-update");
        var connection = NewQuestionConnection(tenant);
        var categoryId = Guid.CreateVersion7();
        var brandId = Guid.CreateVersion7();
        var productId = Guid.CreateVersion7();
        var priced = Guid.CreateVersion7();
        var unpriced = Guid.CreateVersion7();
        var categories = NewReferenceSnapshot(tenant.Id, connection.Id, "CATEGORIES", "", fixture.Now, "categories");
        var brands = NewReferenceSnapshot(tenant.Id, connection.Id, "BRANDS", "", fixture.Now, "brands");
        var attributes = NewReferenceSnapshot(tenant.Id, connection.Id, "CATEGORY_ATTRIBUTES", "123", fixture.Now, "attributes");

        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.Categories.Add(new Category { Id = categoryId, TenantId = tenant.Id, Name = "Test kategori", NormalizedName = "TEST KATEGORI", Path = "Test kategori", IsLeaf = true, IsActive = true, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 });
        db.Brands.Add(new Brand { Id = brandId, TenantId = tenant.Id, Name = "Test marka", NormalizedName = "TEST MARKA", IsActive = true, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 });
        db.Products.Add(new Product { Id = productId, TenantId = tenant.Id, Title = "Test ürün", Description = "Görsel testi", CategoryId = categoryId, BrandId = brandId, Status = ProductStatus.Active, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 });
        db.ReferenceSnapshots.AddRange(categories, brands, attributes);
        db.ReferenceItems.AddRange(
            NewReferenceItem(tenant.Id, connection.Id, categories.Id, "CATEGORIES", "123", "Test kategori", isLeaf: true),
            NewReferenceItem(tenant.Id, connection.Id, brands.Id, "BRANDS", "456", "Test marka"));
        db.CategoryMappings.Add(new CategoryMapping { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = categories.Id, LocalId = categoryId, ExternalId = "123", Status = "VERIFIED", VerifiedAt = fixture.Now, Version = 1 });
        db.BrandMappings.Add(new BrandMapping { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = brands.Id, LocalId = brandId, ExternalId = "456", Status = "VERIFIED", VerifiedAt = fixture.Now, Version = 1 });
        db.ChannelListingProfiles.Add(new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ProductId = productId, Enabled = true, DesiredStatus = "ACTIVE", ActualStatus = "ACTIVE", Version = 1 });
        foreach (var (variantId, code) in new[] { (priced, "MZ052BOD-26"), (unpriced, "MZ052BOD-29") })
        {
            db.ProductVariants.Add(new ProductVariant { Id = variantId, TenantId = tenant.Id, ProductId = productId, Sku = code, SkuNormalized = code, Barcode = code, BarcodeNormalized = code, ModelCode = "MZ052BOD", OptionSignature = "", CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 });
            db.InventoryItems.Add(new InventoryItem { Id = Guid.CreateVersion7(), TenantId = tenant.Id, VariantId = variantId, LocationCode = "MAIN", OnHand = 3m, Available = 3m, ProjectionVersion = 1, Version = 1 });
            var asset = new FileAsset { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Classification = "PRODUCT_MEDIA_URL", RelativePath = $"https://cdn.example.com/{code}.jpg", MimeType = "image/jpeg", Sha256 = Guid.NewGuid().ToString("N"), Status = "ACTIVE", CreatedAt = fixture.Now };
            db.FileAssets.Add(asset);
            db.ProductMedia.Add(new ProductMedia { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = productId, VariantId = variantId, FileAssetId = asset.Id, MediaRole = "PRIMARY", SortOrder = 0, Status = "ACTIVE" });
            // Approved on Trendyol: each variant linked by its barcode.
            db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = variantId, ExternalId = code, ExternalBarcode = code });
        }
        db.ChannelOffers.Add(new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = priced, ListPrice = 599m, SalePrice = 599m, Currency = "TRY", VatRate = 10m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE", PriceVersion = 1, Version = 1 });
        // The unpriced colour's offer is inactive at zero, as on live.
        db.ChannelOffers.Add(new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = unpriced, ListPrice = 0m, SalePrice = 0m, Currency = "TRY", VatRate = 10m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "INACTIVE", PriceVersion = 1, Version = 1 });
        await db.SaveChangesAsync();

        var composer = new ProductUpdateComposer(db, new ConfigurationBuilder().Build());
        var images = await composer.BuildAsync(tenant.Id, productId, connection.Id, CancellationToken.None, ProductUpdateFields.Sections(["IMAGES"]).Value);
        Assert.True(images.Succeeded, images.Error?.Message);
        Assert.Equal("APPROVED", images.Value!.Publication.Mode);
        var content = System.Text.Json.Nodes.JsonNode.Parse(images.Value.Publication.ApprovedContentPayloadJson)!["items"]!.AsArray();
        Assert.Equal(["MZ052BOD-26", "MZ052BOD-29"], content.Select(item => item!["barcode"]!.GetValue<string>()).Order().ToArray());
        Assert.All(content, item => Assert.Equal(["barcode", "images"], item!.AsObject().Select(pair => pair.Key).Order().ToArray()));
        Assert.Equal("{\"items\":[]}", images.Value.Publication.ApprovedVariantPayloadJson);

        // VAT Oranı goes from the offer: still refused without one.
        Assert.Equal("CHANNEL_OFFER_REQUIRED", (await composer.BuildAsync(tenant.Id, productId, connection.Id, CancellationToken.None, ProductUpdateFields.Sections(["VAT_RATE"]).Value)).Error?.Code);
        // Yayınla (the publication) still needs every offer.
        Assert.Equal("CHANNEL_OFFER_REQUIRED", (await new ProductPublicationComposer(db, new ConfigurationBuilder().Build()).BuildAsync(tenant.Id, productId, connection.Id, CancellationToken.None)).Error?.Code);

        // Not approved yet (no link): the whole card goes to unapproved-bulk-update, which takes no price or stock
        // ("Onaysız Ürün v2" updates the product information only; 15.11.2026), so no offer is required; the desi is.
        await db.MarketplaceVariantLinks.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
        Assert.Equal("DESI_REQUIRED", (await composer.BuildAsync(tenant.Id, productId, connection.Id, CancellationToken.None, ProductUpdateFields.Sections(["IMAGES"]).Value)).Error?.Code);

        await transaction.RollbackAsync();
    }

    [Fact]
    public void ProductFieldSources_ReadTheVariantsOwnFields()
    {
        var variant = new CatalogVariant { Id = Guid.CreateVersion7(), TenantId = Guid.CreateVersion7(), ProductId = Guid.CreateVersion7(), Sku = "SKU-1", SkuNormalized = "SKU-1", Barcode = " 869 ", ModelCode = "  ", OptionSignature = "", CreatedAt = DateTimeOffset.UnixEpoch, UpdatedAt = DateTimeOffset.UnixEpoch, Version = 1 };
        Assert.Equal("SKU-1", ProductFieldSources.Value(ProductFieldSources.Sku, variant, "Ürün"));
        Assert.Equal("869", ProductFieldSources.Value(ProductFieldSources.Barcode, variant, "Ürün"));
        Assert.Equal("Ürün", ProductFieldSources.Value(ProductFieldSources.Title, variant, "Ürün"));
        // A blank model code is no model code: the publication stops instead of sending spaces.
        Assert.Null(ProductFieldSources.Value(ProductFieldSources.ModelCode, variant, "Ürün"));
    }

    [PostgreSqlFact]
    public async Task ConnectionDefault_CoversAHepsiburadaRequiredAttributeOnlyWhileItsValueIsOffered()
    {
        var tenant = NewTenant("hb-attribute-default");
        var connection = NewQuestionConnection(tenant);
        connection.PlatformCode = "HEPSIBURADA";
        var categoryId = Guid.CreateVersion7();
        var productId = Guid.CreateVersion7();
        var categories = NewReferenceSnapshot(tenant.Id, connection.Id, "CATEGORIES", "", fixture.Now, "categories");
        var attributes = NewReferenceSnapshot(tenant.Id, connection.Id, "CATEGORY_ATTRIBUTES", "123", fixture.Now, "attributes");
        var origins = NewReferenceSnapshot(tenant.Id, connection.Id, "ATTRIBUTE_VALUES", "123/mensei", fixture.Now, "origins");

        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.Categories.Add(new Category { Id = categoryId, TenantId = tenant.Id, Name = "Test kategori", NormalizedName = "TEST KATEGORI", Path = "Test kategori", IsLeaf = true, IsActive = true, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 });
        db.Products.Add(new Product { Id = productId, TenantId = tenant.Id, Title = "Test ürün", Description = "Varsayılan testi", CategoryId = categoryId, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 });
        db.ReferenceSnapshots.AddRange(categories, attributes, origins);
        db.ReferenceItems.AddRange(
            NewReferenceItem(tenant.Id, connection.Id, categories.Id, "CATEGORIES", "123", "Test kategori", isLeaf: true),
            NewReferenceItem(tenant.Id, connection.Id, attributes.Id, "CATEGORY_ATTRIBUTES", "mensei", "Menşei", isRequired: true),
            NewReferenceItem(tenant.Id, connection.Id, origins.Id, "ATTRIBUTE_VALUES", "tr", "Türkiye"));
        db.CategoryMappings.Add(new CategoryMapping { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = categories.Id, LocalId = categoryId, ExternalId = "123", Status = "VERIFIED", VerifiedAt = fixture.Now, Version = 1 });
        db.ChannelListingProfiles.Add(new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ProductId = productId, Enabled = true, DesiredStatus = "ACTIVE", ActualStatus = "DRAFT", Version = 1 });
        await db.SaveChangesAsync();

        var referenceData = new ReferenceDataService(db, fixture.TimeProvider);
        var composer = new HepsiburadaProductPublicationComposer(db, new ConfigurationBuilder().Build());
        Assert.Equal("REQUIRED_ATTRIBUTE_MAPPING_REQUIRED", (await composer.BuildAsync(tenant.Id, productId, connection.Id, CancellationToken.None)).Error?.Code);

        // A default whose value is not in the category's value list does not count.
        Assert.True((await referenceData.UpsertAttributeDefaultAsync(tenant.Id, connection.Id, "mensei", new UpsertConnectionAttributeDefaultCommand("Menşei", "cn", "Çin", null), CancellationToken.None)).Succeeded);
        Assert.Equal("REQUIRED_ATTRIBUTE_MAPPING_REQUIRED", (await composer.BuildAsync(tenant.Id, productId, connection.Id, CancellationToken.None)).Error?.Code);

        Assert.True((await referenceData.UpsertAttributeDefaultAsync(tenant.Id, connection.Id, "mensei", new UpsertConnectionAttributeDefaultCommand("Menşei", "tr", "Türkiye", null), CancellationToken.None)).Succeeded);
        // The required attribute no longer blocks: the next check is the missing brand.
        Assert.Equal("BRAND_REQUIRED", (await composer.BuildAsync(tenant.Id, productId, connection.Id, CancellationToken.None)).Error?.Code);

        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task SavedMappings_KeepTheConnectionWideTemplatesUpToDate()
    {
        var tenant = NewTenant("mapping-templates");
        var connection = NewQuestionConnection(tenant);
        var attributeId = Guid.CreateVersion7();
        var blackId = Guid.CreateVersion7();
        var attribute = new AttributeDefinition { Id = attributeId, TenantId = tenant.Id, Code = $"COLOUR-{Guid.NewGuid():N}", Name = "Renk", DataType = AttributeDataType.Text, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };
        var black = new AttributeValue { Id = blackId, TenantId = tenant.Id, AttributeId = attributeId, Value = "Siyah", NormalizedValue = "SİYAH", SortOrder = 0, IsActive = true, Version = 1 };
        // T-shirt (100) and Bluz (200) both list Trendyol attribute 12.
        var tshirtAttributes = NewReferenceSnapshot(tenant.Id, connection.Id, "CATEGORY_ATTRIBUTES", "100", fixture.Now, "tshirt-attributes");
        var tshirtColours = NewReferenceSnapshot(tenant.Id, connection.Id, "ATTRIBUTE_VALUES", "100/12", fixture.Now, "tshirt-colours");
        var blouseColours = NewReferenceSnapshot(tenant.Id, connection.Id, "ATTRIBUTE_VALUES", "200/12", fixture.Now, "blouse-colours");

        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.AttributeDefinitions.Add(attribute);
        db.AttributeValues.Add(black);
        db.ReferenceSnapshots.AddRange(tshirtAttributes, tshirtColours, blouseColours);
        db.ReferenceItems.AddRange(
            NewReferenceItem(tenant.Id, connection.Id, tshirtAttributes.Id, "CATEGORY_ATTRIBUTES", "12", "Renk"),
            NewReferenceItem(tenant.Id, connection.Id, tshirtColours.Id, "ATTRIBUTE_VALUES", "13", "Siyah"),
            NewReferenceItem(tenant.Id, connection.Id, blouseColours.Id, "ATTRIBUTE_VALUES", "13", "Siyah"),
            NewReferenceItem(tenant.Id, connection.Id, blouseColours.Id, "ATTRIBUTE_VALUES", "14", "Siyah Melanj"));
        await db.SaveChangesAsync();
        var service = new ReferenceDataService(db, fixture.TimeProvider);

        var attributeSaved = await service.UpsertMappingAsync(tenant.Id, "attributes", attributeId, null, new UpsertCatalogMappingCommand(connection.Id, tshirtAttributes.Id, "12", "VERIFIED"), CancellationToken.None);
        var tshirtSaved = await service.UpsertMappingAsync(tenant.Id, "attribute-values", blackId, null, new UpsertCatalogMappingCommand(connection.Id, tshirtColours.Id, "13", "VERIFIED"), CancellationToken.None);
        Assert.True(attributeSaved.Succeeded, attributeSaved.Error?.Message);
        Assert.True(tshirtSaved.Succeeded, tshirtSaved.Error?.Message);
        var attributeTemplate = await db.AttributeMappingTemplates.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
        Assert.Equal(("12", attributeId, "ATTRIBUTE"), (attributeTemplate.ExternalAttributeId, attributeTemplate.LocalAttributeId, attributeTemplate.Role));
        Assert.Equal("13", (await db.AttributeValueMappingTemplates.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id)).ExternalValueId);

        // A later decision in another category becomes the template.
        var blouseSaved = await service.UpsertMappingAsync(tenant.Id, "attribute-values", blackId, null, new UpsertCatalogMappingCommand(connection.Id, blouseColours.Id, "14", "VERIFIED"), CancellationToken.None);
        Assert.True(blouseSaved.Succeeded, blouseSaved.Error?.Message);
        Assert.Equal("14", (await db.AttributeValueMappingTemplates.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id)).ExternalValueId);

        // Removing it falls back to the T-shirt decision; removing that too clears the template.
        Assert.True((await service.DeleteMappingAsync(tenant.Id, "attribute-values", blackId, connection.Id, "200/12", "14", blouseSaved.Value!.Version, CancellationToken.None)).Succeeded);
        Assert.Equal("13", (await db.AttributeValueMappingTemplates.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id)).ExternalValueId);
        Assert.True((await service.DeleteMappingAsync(tenant.Id, "attribute-values", blackId, connection.Id, "100/12", "13", tshirtSaved.Value!.Version, CancellationToken.None)).Succeeded);
        Assert.False(await db.AttributeValueMappingTemplates.AsNoTracking().AnyAsync(x => x.TenantId == tenant.Id));

        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task SharedValueMapping_ReachesTheOtherMappedCategoriesAtOnce()
    {
        var tenant = NewTenant("mapping-template-share");
        var connection = NewQuestionConnection(tenant);
        var sizeId = Guid.CreateVersion7();
        var xxlId = Guid.CreateVersion7();
        var size = new AttributeDefinition { Id = sizeId, TenantId = tenant.Id, Code = $"SIZE-{Guid.NewGuid():N}", Name = "Beden", DataType = AttributeDataType.Text, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };
        var xxl = new AttributeValue { Id = xxlId, TenantId = tenant.Id, AttributeId = sizeId, Value = "2XL", NormalizedValue = "2XL", SortOrder = 0, IsActive = true, Version = 1 };
        // T-shirt (100), Bluz (200), Etek (300) and Ceket (400) map Panel Beden to Trendyol 338; Şort (500) does not.
        var snapshots = new[] { "100", "200", "300", "400", "500" }.ToDictionary(category => category, category => NewReferenceSnapshot(tenant.Id, connection.Id, "ATTRIBUTE_VALUES", $"{category}/338", fixture.Now, $"sizes-{category}"));
        var tshirtAttributes = NewReferenceSnapshot(tenant.Id, connection.Id, "CATEGORY_ATTRIBUTES", "100", fixture.Now, "tshirt-attributes");

        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.AttributeDefinitions.Add(size);
        db.AttributeValues.Add(xxl);
        db.ReferenceSnapshots.AddRange(snapshots.Values.Append(tshirtAttributes));
        db.ReferenceItems.Add(NewReferenceItem(tenant.Id, connection.Id, tshirtAttributes.Id, "CATEGORY_ATTRIBUTES", "338", "Beden"));
        // Etek's list has no 2XL (5367); the others do.
        foreach (var category in new[] { "100", "200", "400", "500" }) db.ReferenceItems.Add(NewReferenceItem(tenant.Id, connection.Id, snapshots[category].Id, "ATTRIBUTE_VALUES", "5367", "2XL"));
        db.ReferenceItems.Add(NewReferenceItem(tenant.Id, connection.Id, snapshots["300"].Id, "ATTRIBUTE_VALUES", "9999", "XXL"));
        foreach (var category in new[] { "100", "200", "300", "400" })
            db.AttributeMappings.Add(new AttributeMapping { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = tshirtAttributes.Id, LocalId = sizeId, ScopeExternalId = category, ExternalId = "338", Status = "VERIFIED", VerifiedAt = fixture.Now, Version = 1 });
        // Ceket already maps 2XL its own way: the user's decision there stays.
        db.AttributeValueMappings.Add(new AttributeValueMapping { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = snapshots["400"].Id, LocalId = xxlId, ScopeExternalId = "400/338", ExternalId = "5368", Status = "VERIFIED", VerifiedAt = fixture.Now, Version = 1 });
        await db.SaveChangesAsync();
        var service = new ReferenceDataService(db, fixture.TimeProvider);

        // Not shared: only T-shirt gets it.
        var unshared = await service.UpsertMappingAsync(tenant.Id, "attribute-values", xxlId, null, new UpsertCatalogMappingCommand(connection.Id, snapshots["100"].Id, "5367", "VERIFIED", UpdateTemplate: false), CancellationToken.None);
        Assert.True(unshared.Succeeded, unshared.Error?.Message);
        Assert.False(await db.AttributeValueMappings.AsNoTracking().AnyAsync(x => x.TenantId == tenant.Id && x.ScopeExternalId == "200/338"));

        // Shared ("Eşlemeleri Kaydet" in the publish window): Bluz gets it now, as a template fill.
        var shared = await service.UpsertMappingAsync(tenant.Id, "attribute-values", xxlId, unshared.Value!.Version, new UpsertCatalogMappingCommand(connection.Id, snapshots["100"].Id, "5367", "VERIFIED"), CancellationToken.None);
        Assert.True(shared.Succeeded, shared.Error?.Message);
        var byScope = await db.AttributeValueMappings.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToDictionaryAsync(x => x.ScopeExternalId);
        Assert.Equal(("5367", MappingSources.Template), (byScope["200/338"].ExternalId, byScope["200/338"].Source));
        Assert.Equal(snapshots["200"].Id, byScope["200/338"].SnapshotId);
        Assert.False(byScope.ContainsKey("300/338"));
        Assert.Equal(("5368", MappingSources.Manual), (byScope["400/338"].ExternalId, byScope["400/338"].Source));
        Assert.False(byScope.ContainsKey("500/338"));
        Assert.Equal(3, byScope.Count);

        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task UsedAttributeValues_ComeFromAttributeAssignmentsAndSameNamedVariantOptions()
    {
        var tenant = NewTenant("used-attribute-values");
        var colourId = Guid.CreateVersion7();
        var black = new AttributeValue { Id = Guid.CreateVersion7(), TenantId = tenant.Id, AttributeId = colourId, Value = "Siyah", NormalizedValue = "SİYAH", SortOrder = 0, IsActive = true, Version = 1 };
        var purple = new AttributeValue { Id = Guid.CreateVersion7(), TenantId = tenant.Id, AttributeId = colourId, Value = "Mor", NormalizedValue = "MOR", SortOrder = 1, IsActive = true, Version = 1 };
        var white = new AttributeValue { Id = Guid.CreateVersion7(), TenantId = tenant.Id, AttributeId = colourId, Value = "Beyaz", NormalizedValue = "BEYAZ", SortOrder = 2, IsActive = true, Version = 1 };
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = $"Used values {Guid.NewGuid():N}", Description = "Used values test", DefaultListPrice = 0m, DefaultSalePrice = 0m, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };
        var option = new ProductOption { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Label = "Renk", NormalizedKey = "RENK", SortOrder = 0 };

        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.AttributeDefinitions.Add(new AttributeDefinition { Id = colourId, TenantId = tenant.Id, Code = $"COLOUR-{Guid.NewGuid():N}", Name = "Renk", DataType = AttributeDataType.Text, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 });
        db.AttributeValues.AddRange(black, purple, white);
        db.Products.Add(product);
        db.ProductOptions.Add(option);
        // Siyah is a variant option value, Mor a product attribute; Beyaz is not used.
        db.ProductOptionValues.Add(new ProductOptionValue { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OptionId = option.Id, Label = "Siyah", NormalizedKey = "SİYAH", SortOrder = 0 });
        db.ProductAttributeAssignments.Add(new ProductAttributeAssignment { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, AttributeId = colourId, ValueId = purple.Id, Version = 1 });
        await db.SaveChangesAsync();

        var service = CatalogServiceGraph.Create(db, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider, new MemoryCache(new MemoryCacheOptions()));
        var used = await service.UsedAttributeValueIdsAsync(tenant.Id, colourId, CancellationToken.None);

        Assert.True(used.Succeeded, used.Error?.Message);
        Assert.Equal(new[] { black.Id, purple.Id }.Order(), used.Value!.Order());
        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task MappingANewCategory_FillsItFromTheTemplatesButRespectsTheUser()
    {
        var tenant = NewTenant("mapping-template-fill");
        var connection = NewQuestionConnection(tenant);
        var colourId = Guid.CreateVersion7();
        var blackId = Guid.CreateVersion7();
        var whiteId = Guid.CreateVersion7();
        var blouseId = Guid.CreateVersion7();
        var colour = new AttributeDefinition { Id = colourId, TenantId = tenant.Id, Code = $"COLOUR-{Guid.NewGuid():N}", Name = "Renk", DataType = AttributeDataType.Text, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };
        var black = new AttributeValue { Id = blackId, TenantId = tenant.Id, AttributeId = colourId, Value = "Siyah", NormalizedValue = "SİYAH", SortOrder = 0, IsActive = true, Version = 1 };
        var white = new AttributeValue { Id = whiteId, TenantId = tenant.Id, AttributeId = colourId, Value = "Beyaz", NormalizedValue = "BEYAZ", SortOrder = 1, IsActive = true, Version = 1 };
        var blouse = new Category { Id = blouseId, TenantId = tenant.Id, Name = "Bluz", NormalizedName = "BLUZ", Path = "Bluz", IsLeaf = true, IsActive = true, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };
        var categories = NewReferenceSnapshot(tenant.Id, connection.Id, "CATEGORIES", "", fixture.Now, "categories");
        var blouseAttributes = NewReferenceSnapshot(tenant.Id, connection.Id, "CATEGORY_ATTRIBUTES", "200", fixture.Now, "blouse-attributes");
        var blouseColours = NewReferenceSnapshot(tenant.Id, connection.Id, "ATTRIBUTE_VALUES", "200/12", fixture.Now, "blouse-colours");

        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.AttributeDefinitions.Add(colour);
        db.AttributeValues.AddRange(black, white);
        db.Categories.Add(blouse);
        db.ReferenceSnapshots.AddRange(categories, blouseAttributes, blouseColours);
        db.ReferenceItems.AddRange(
            NewReferenceItem(tenant.Id, connection.Id, categories.Id, "CATEGORIES", "200", "Bluz", isLeaf: true),
            NewReferenceItem(tenant.Id, connection.Id, blouseAttributes.Id, "CATEGORY_ATTRIBUTES", "12", "Renk", isRequired: true),
            // Bluz offers Siyah (13) but not the Beyaz value (15) chosen in T-shirt.
            NewReferenceItem(tenant.Id, connection.Id, blouseColours.Id, "ATTRIBUTE_VALUES", "13", "Siyah"));
        // Decisions made earlier in T-shirt: Panel Renk = Trendyol 12, Siyah = 13, Beyaz = 15.
        db.AttributeMappingTemplates.Add(new AttributeMappingTemplate { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalAttributeId = "12", LocalAttributeId = colourId, Role = "ATTRIBUTE", UpdatedAt = fixture.Now });
        db.AttributeValueMappingTemplates.AddRange(
            new AttributeValueMappingTemplate { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalAttributeId = "12", LocalValueId = blackId, ExternalValueId = "13", UpdatedAt = fixture.Now },
            new AttributeValueMappingTemplate { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalAttributeId = "12", LocalValueId = whiteId, ExternalValueId = "15", UpdatedAt = fixture.Now });
        await db.SaveChangesAsync();
        var service = new ReferenceDataService(db, fixture.TimeProvider);

        var mapped = await service.UpsertMappingAsync(tenant.Id, "categories", blouseId, null, new UpsertCatalogMappingCommand(connection.Id, categories.Id, "200", "VERIFIED"), CancellationToken.None);
        Assert.True(mapped.Succeeded, mapped.Error?.Message);

        var attributeMapping = await db.AttributeMappings.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ScopeExternalId == "200");
        Assert.Equal((colourId, "12", MappingSources.Template), (attributeMapping.LocalId, attributeMapping.ExternalId, attributeMapping.Source));
        var requirement = await db.CategoryAttributeRequirements.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.CategoryId == blouseId);
        Assert.True(requirement.IsRequired);
        var valueMapping = await db.AttributeValueMappings.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ScopeExternalId == "200/12");
        Assert.Equal((blackId, "13", MappingSources.Template), (valueMapping.LocalId, valueMapping.ExternalId, valueMapping.Source));

        // The user removes Siyah from Bluz: a later fill (e.g. the next reference sync) leaves it out.
        Assert.True((await service.DeleteMappingAsync(tenant.Id, "attribute-values", blackId, connection.Id, "200/12", "13", valueMapping.Version, CancellationToken.None)).Succeeded);
        Assert.Equal(0, await MappingTemplateFiller.FillValuesAsync(db, tenant.Id, connection.Id, "200/12", fixture.Now, CancellationToken.None));
        Assert.False(await db.AttributeValueMappings.AsNoTracking().AnyAsync(x => x.TenantId == tenant.Id && x.ScopeExternalId == "200/12"));

        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task ReferenceSync_RevalidatesUnchangedMappingsButKeepsChangedContractsStale()
    {
        var tenant = NewTenant("reference-revalidation");
        var connection = NewQuestionConnection(tenant);
        var categoryId = Guid.CreateVersion7();
        var brandId = Guid.CreateVersion7();
        var attributeId = Guid.CreateVersion7();
        var valueId = Guid.CreateVersion7();
        var oldCategories = NewReferenceSnapshot(tenant.Id, connection.Id, "CATEGORIES", "", fixture.Now.AddDays(-1), "categories-old");
        var oldBrands = NewReferenceSnapshot(tenant.Id, connection.Id, "BRANDS", "", fixture.Now.AddDays(-1), "brands-old");
        var oldAttributes = NewReferenceSnapshot(tenant.Id, connection.Id, "CATEGORY_ATTRIBUTES", "123", fixture.Now.AddDays(-1), "attributes-old");
        var oldValues = NewReferenceSnapshot(tenant.Id, connection.Id, "ATTRIBUTE_VALUES", "123/size", fixture.Now.AddDays(-1), "values-old");
        var category = new Category
        {
            Id = categoryId,
            TenantId = tenant.Id,
            Name = "Test kategori",
            NormalizedName = "TEST KATEGORI",
            Path = "Test kategori",
            IsLeaf = true,
            IsActive = true,
            CreatedAt = fixture.Now,
            UpdatedAt = fixture.Now,
            Version = 1
        };
        var attribute = new AttributeDefinition
        {
            Id = attributeId,
            TenantId = tenant.Id,
            Code = $"REFERENCE-{Guid.NewGuid():N}",
            Name = "Beden",
            DataType = AttributeDataType.Text,
            CreatedAt = fixture.Now,
            UpdatedAt = fixture.Now,
            Version = 1
        };
        var brand = new Brand
        {
            Id = brandId,
            TenantId = tenant.Id,
            Name = "Test marka",
            NormalizedName = "TEST MARKA",
            IsActive = true,
            CreatedAt = fixture.Now,
            UpdatedAt = fixture.Now,
            Version = 1
        };
        var attributeValue = new AttributeValue
        {
            Id = valueId,
            TenantId = tenant.Id,
            AttributeId = attributeId,
            Value = "Mürdüm",
            NormalizedValue = "MÜRDÜM",
            SortOrder = 0,
            IsActive = true,
            Version = 1
        };
        var categoryRemote = new RemoteReferenceItem("CATEGORIES", "123", null, "Test kategori", "Test kategori", 0, true, true, "{\"id\":\"123\"}");
        var anotherCategory = new RemoteReferenceItem("CATEGORIES", "999", null, "Başka kategori", "Başka kategori", 0, true, true, "{\"id\":\"999\"}");
        var brandRemote = new RemoteReferenceItem("BRANDS", "456", null, "Test marka", "Test marka", 0, false, true, "{\"id\":\"456\"}");
        var anotherBrand = new RemoteReferenceItem("BRANDS", "789", null, "Başka marka", "Başka marka", 0, false, true, "{\"id\":\"789\"}");
        var requiredSize = new RemoteReferenceItem("CATEGORY_ATTRIBUTES", "size", "123", "Beden", "Beden", 0, true, true, "{\"id\":\"size\"}", true, false, false);
        var newlyAddedColor = new RemoteReferenceItem("CATEGORY_ATTRIBUTES", "color", "123", "Renk", "Renk", 0, true, true, "{\"id\":\"color\"}", false, false, false);
        var changedSizeContract = requiredSize with { AllowsMultipleValues = true, RawJson = "{\"id\":\"size\",\"multiple\":true}" };
        var valueRemote = new RemoteReferenceItem("ATTRIBUTE_VALUES", "mauve", "123/size", "Mürdüm", "Mürdüm", 0, false, true, "{\"id\":\"mauve\"}");
        var anotherValue = new RemoteReferenceItem("ATTRIBUTE_VALUES", "navy", "123/size", "Lacivert", "Lacivert", 0, false, true, "{\"id\":\"navy\"}");
        var referencePort = new ScriptedReferenceDataTestPort();
        referencePort.Enqueue(new("CATEGORIES", null), [categoryRemote, anotherCategory]);
        referencePort.Enqueue(new("BRANDS", null), [brandRemote, anotherBrand]);
        referencePort.Enqueue(new("CATEGORY_ATTRIBUTES", "123"), [requiredSize, newlyAddedColor]);
        referencePort.Enqueue(new("CATEGORY_ATTRIBUTES", "123"), [changedSizeContract, newlyAddedColor]);
        referencePort.Enqueue(new("ATTRIBUTE_VALUES", "123/size"), [valueRemote, anotherValue]);

        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.Categories.Add(category);
        db.Brands.Add(brand);
        db.AttributeDefinitions.Add(attribute);
        db.AttributeValues.Add(attributeValue);
        db.ReferenceSnapshots.AddRange(oldCategories, oldBrands, oldAttributes, oldValues);
        db.ReferenceItems.AddRange(
            NewReferenceItem(tenant.Id, connection.Id, oldCategories.Id, "CATEGORIES", "123", "Test kategori", isLeaf: true),
            NewReferenceItem(tenant.Id, connection.Id, oldBrands.Id, "BRANDS", "456", "Test marka"),
            NewReferenceItem(tenant.Id, connection.Id, oldAttributes.Id, "CATEGORY_ATTRIBUTES", "size", "Beden", isLeaf: true,
                isRequired: true, parentExternalId: "123", allowsCustomValue: false, allowsMultipleValues: false),
            NewReferenceItem(tenant.Id, connection.Id, oldValues.Id, "ATTRIBUTE_VALUES", "mauve", "Mürdüm", parentExternalId: "123/size"));
        db.CategoryMappings.Add(new CategoryMapping
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            SnapshotId = oldCategories.Id,
            LocalId = categoryId,
            ExternalId = "123",
            Status = "VERIFIED",
            VerifiedAt = fixture.Now.AddDays(-1),
            Version = 1
        });
        db.BrandMappings.Add(new BrandMapping
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            SnapshotId = oldBrands.Id,
            LocalId = brandId,
            ExternalId = "456",
            Status = "VERIFIED",
            VerifiedAt = fixture.Now.AddDays(-1),
            Version = 1
        });
        db.AttributeMappings.Add(new AttributeMapping
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            SnapshotId = oldAttributes.Id,
            LocalId = attributeId,
            ScopeExternalId = "123",
            ExternalId = "size",
            Status = "VERIFIED",
            VerifiedAt = fixture.Now.AddDays(-1),
            Version = 1
        });
        db.AttributeValueMappings.Add(new AttributeValueMapping
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            SnapshotId = oldValues.Id,
            LocalId = valueId,
            ScopeExternalId = "123/size",
            ExternalId = "mauve",
            Status = "VERIFIED",
            VerifiedAt = fixture.Now.AddDays(-1),
            Version = 1
        });
        await db.SaveChangesAsync();

        var processor = new MarketplaceJobProcessor(
            db, null!, referencePort, null!, null!, null!, null!, null!, null!, null!, null!,
            // The brand step pins the full-copy path: a brand list moved to a new snapshot carries the mapping along (the diff
            // path keeps the snapshot and the mapping where they are; PostgreSqlTenantIsolationTests.BrandReferenceDiff).
            BrandWriteConfiguration(diff: false), fixture.TimeProvider);
        var brandSync = await processor.ProcessAsync(
            tenant.Id, connection.Id, MarketplaceJobTypes.ReferenceSync, "{\"resourceType\":\"BRANDS\"}", "reference-revalidation-brands", CancellationToken.None);
        Assert.True(brandSync.Succeeded, brandSync.ErrorSummary);
        var brandMapping = await db.BrandMappings.SingleAsync(mapping => mapping.TenantId == tenant.Id && mapping.LocalId == brandId);
        var currentBrands = await db.ReferenceSnapshots.SingleAsync(snapshot => snapshot.TenantId == tenant.Id && snapshot.ResourceType == "BRANDS" && snapshot.IsCurrent);
        Assert.Equal(currentBrands.Id, brandMapping.SnapshotId);
        Assert.Equal(2, brandMapping.Version);

        var categorySync = await processor.ProcessAsync(
            tenant.Id, connection.Id, MarketplaceJobTypes.ReferenceSync, "{\"resourceType\":\"CATEGORIES\"}", "reference-revalidation-categories", CancellationToken.None);
        Assert.True(categorySync.Succeeded, categorySync.ErrorSummary);

        var categoryMapping = await db.CategoryMappings.SingleAsync(mapping => mapping.TenantId == tenant.Id && mapping.LocalId == categoryId);
        var currentCategories = await db.ReferenceSnapshots.SingleAsync(snapshot => snapshot.TenantId == tenant.Id && snapshot.ResourceType == "CATEGORIES" && snapshot.IsCurrent);
        Assert.Equal(currentCategories.Id, categoryMapping.SnapshotId);
        Assert.Equal(2, categoryMapping.Version);

        var firstAttributeSync = await processor.ProcessAsync(
            tenant.Id, connection.Id, MarketplaceJobTypes.ReferenceSync,
            "{\"resourceType\":\"CATEGORY_ATTRIBUTES\",\"parentExternalId\":\"123\"}",
            "reference-revalidation-attributes-unchanged", CancellationToken.None);
        Assert.True(firstAttributeSync.Succeeded, firstAttributeSync.ErrorSummary);

        var attributeMapping = await db.AttributeMappings.SingleAsync(mapping => mapping.TenantId == tenant.Id && mapping.LocalId == attributeId);
        var firstCurrentAttributes = await db.ReferenceSnapshots.SingleAsync(snapshot => snapshot.TenantId == tenant.Id && snapshot.ResourceType == "CATEGORY_ATTRIBUTES" && snapshot.IsCurrent);
        Assert.Equal(firstCurrentAttributes.Id, attributeMapping.SnapshotId);
        Assert.Equal(2, attributeMapping.Version);

        var changedAttributeSync = await processor.ProcessAsync(
            tenant.Id, connection.Id, MarketplaceJobTypes.ReferenceSync,
            "{\"resourceType\":\"CATEGORY_ATTRIBUTES\",\"parentExternalId\":\"123\"}",
            "reference-revalidation-attributes-changed", CancellationToken.None);
        Assert.True(changedAttributeSync.Succeeded, changedAttributeSync.ErrorSummary);

        var latestAttributes = await db.ReferenceSnapshots.SingleAsync(snapshot => snapshot.TenantId == tenant.Id && snapshot.ResourceType == "CATEGORY_ATTRIBUTES" && snapshot.IsCurrent);
        Assert.NotEqual(latestAttributes.Id, attributeMapping.SnapshotId);
        Assert.Equal(2, attributeMapping.Version);

        var valueSync = await processor.ProcessAsync(
            tenant.Id, connection.Id, MarketplaceJobTypes.ReferenceSync,
            "{\"resourceType\":\"ATTRIBUTE_VALUES\",\"parentExternalId\":\"123/size\"}",
            "reference-revalidation-values", CancellationToken.None);
        Assert.True(valueSync.Succeeded, valueSync.ErrorSummary);
        var valueMapping = await db.AttributeValueMappings.SingleAsync(mapping => mapping.TenantId == tenant.Id && mapping.LocalId == valueId);
        var currentValues = await db.ReferenceSnapshots.SingleAsync(snapshot => snapshot.TenantId == tenant.Id && snapshot.ResourceType == "ATTRIBUTE_VALUES" && snapshot.IsCurrent);
        Assert.Equal(currentValues.Id, valueMapping.SnapshotId);
        Assert.Equal(2, valueMapping.Version);
        var mappings = await new ReferenceDataService(db, fixture.TimeProvider)
            .ListMappingsAsync(tenant.Id, "categories", connection.Id, "*", CancellationToken.None);
        Assert.True(mappings.Succeeded, mappings.Error?.Message);
        Assert.Equal(1, Assert.Single(mappings.Value!).MissingRequiredAttributeCount);
    }

    [PostgreSqlFact]
    public async Task TrendyolLiveQuestionSync_ResumesTheNextPageAcrossRunsAfterHistoryImport()
    {
        var tenant = NewTenant("question-live-cursor");
        var connection = NewQuestionConnection(tenant);
        var syncState = new MarketplaceQuestionSyncState
        {
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            HistoryImported = true,
            HistoryStartedAt = fixture.Now.AddYears(-1),
            ProgressStatus = "IDLE",
            HistoryStatusIndex = 0,
            HistoryKindIndex = 0,
            HistoryPageIndex = 0,
            LastSuccessAt = fixture.Now.AddMinutes(-1),
            Version = 1
        };
        var questionPort = new PagedLiveQuestionTestPort(fixture.Now);

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.MarketplaceQuestionSyncStates.Add(syncState);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using var db = fixture.CreateContext();
            var service = new MarketplaceQuestionService(db, questionPort, fixture.TimeProvider, NullLogger<MarketplaceQuestionService>.Instance);

            var firstRun = await service.SyncConnectionAsync(tenant.Id, connection.Id, "PRODUCT", CancellationToken.None);
            var stateAfterFirstRun = await db.MarketplaceQuestionSyncStates.SingleAsync(state => state.TenantId == tenant.Id && state.ConnectionId == connection.Id);
            Assert.Equal(300, firstRun.Added);
            Assert.Equal(1, stateAfterFirstRun.HistoryStatusIndex);
            Assert.Equal(1, stateAfterFirstRun.HistoryPageIndex);

            var secondRun = await service.SyncConnectionAsync(tenant.Id, connection.Id, "PRODUCT", CancellationToken.None);

            Assert.Equal(200, secondRun.Added);
            Assert.Equal(12, questionPort.ReadCalls.Count);
            Assert.Equal(Enumerable.Range(0, 5).Select(page => ("WAITING_FOR_ANSWER", page)), questionPort.ReadCalls.Take(5));
            Assert.Equal(("ANSWERED", 0), questionPort.ReadCalls[5]);
            Assert.Equal(Enumerable.Range(1, 4).Select(page => ("ANSWERED", page)), questionPort.ReadCalls.Skip(6).Take(4));
            Assert.Equal(("REPORTED", 0), questionPort.ReadCalls[10]);
            Assert.Equal(("REJECTED", 0), questionPort.ReadCalls[11]);

            var persistedQuestionCount = await db.MarketplaceQuestions.CountAsync(question => question.TenantId == tenant.Id && question.ConnectionId == connection.Id);
            Assert.Equal(500, persistedQuestionCount);
        }
        finally
        {
            await DeleteQuestionSyncTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task QuestionSync_KeepsTheVersionOfAQuestionThatDidNotChange()
    {
        var tenant = NewTenant("question-version-stable");
        var connection = NewQuestionConnection(tenant);
        var syncState = new MarketplaceQuestionSyncState
        {
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            HistoryImported = true,
            HistoryStartedAt = fixture.Now.AddYears(-1),
            ProgressStatus = "IDLE",
            LastSuccessAt = fixture.Now.AddMinutes(-1),
            Version = 1
        };
        // Marketplaces send milliseconds; the fixture clock has ticks PostgreSQL would round away.
        var askedAt = DateTimeOffset.FromUnixTimeMilliseconds(fixture.Now.AddMinutes(-5).ToUnixTimeMilliseconds());
        var remote = NewRemoteQuestion("WAITING_FOR_ANSWER", [new("Customer", "Ürün birebir aynı mı?", askedAt)], askedAt);
        var port = new WaitingQuestionListPort(remote);

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.MarketplaceQuestionSyncStates.Add(syncState);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            async Task<long> SyncAndReadVersionAsync()
            {
                await using var db = fixture.CreateContext();
                var service = new MarketplaceQuestionService(db, port, fixture.TimeProvider, NullLogger<MarketplaceQuestionService>.Instance);
                var sync = await service.SyncConnectionAsync(tenant.Id, connection.Id, "PRODUCT", CancellationToken.None);
                Assert.Null(sync.Error);
                return await db.MarketplaceQuestions.AsNoTracking().Where(question => question.TenantId == tenant.Id).Select(question => question.Version).SingleAsync();
            }

            var first = await SyncAndReadVersionAsync();
            Assert.Equal(first, await SyncAndReadVersionAsync());
            Assert.Equal(first, await SyncAndReadVersionAsync());
        }
        finally
        {
            await DeleteQuestionSyncTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task TrendyolOrderStreamPoll_PreservesIncrementalDatesWithoutLegacyOrderDates()
    {
        var tenant = NewTenant("trendyol-order-stream-contract");
        var anchor = DateTimeOffset.Parse("2026-10-02T00:00:00Z");
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = "TRENDYOL",
            Environment = "STAGE",
            DisplayName = "Trendyol stream contract test",
            ExternalStoreId = "seller-contract-test",
            Status = "ACTIVE",
            ApiVersion = "V2",
            SettingsJson = JsonSerializer.Serialize(new { UserAgentIdentity = "ravencia-contract-test", ExternalWritesEnabled = false })
        };
        var dataProtection = new EphemeralDataProtectionProvider();
        var protector = dataProtection.CreateProtector("MarketplaceHub.PlatformCredential.v1");
        var credential = new PlatformCredential
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            CredentialType = "TRENDYOL_API_KEY",
            ProtectedPayload = protector.Protect(JsonSerializer.Serialize(new { ApiKey = "test-key", ApiSecret = "test-secret" })),
            MaskedHint = "test",
            CreatedAt = anchor,
            Version = 1
        };
        var requests = new RecordingHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"content\":[],\"nextCursor\":null,\"hasMore\":false}", Encoding.UTF8, "application/json")
        });

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.PlatformCredentials.Add(credential);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using var db = fixture.CreateContext();
            var authentication = new TrendyolAuthenticationHandler(
                db,
                dataProtection,
                Options.Create(new TrendyolOptions()),
                NullLogger<TrendyolAuthenticationHandler>.Instance);
            var client = new TrendyolHttpClient(
                new RecordingHttpClientFactory(requests),
                authentication,
                new ConfigurationBuilder().Build(),
                Options.Create(new TrendyolOptions()),
                new FixedTimeProvider(anchor),
                NullLogger<TrendyolHttpClient>.Instance);
            var modifiedAfter = anchor.AddMinutes(-10);
            var modifiedBefore = anchor;
            var context = new AdapterContext(tenant.Id, connection.Id, "trendyol-order-stream-contract", "contract-test", anchor.AddMinutes(1));

            var result = await client.PollAsync(context, new OrderPollWindow(modifiedAfter, modifiedBefore), new(null, 200), CancellationToken.None);

            Assert.True(result.IsSuccess, result.Error?.SafeMessage);
            var requestUri = Assert.Single(requests.Requests);
            Assert.Equal("/integration/order/sellers/seller-contract-test/orders/stream", requestUri.AbsolutePath);
            Assert.Equal(modifiedAfter.ToUnixTimeMilliseconds(), QueryLong(requestUri, "lastModifiedStartDate"));
            Assert.Equal(modifiedBefore.ToUnixTimeMilliseconds(), QueryLong(requestUri, "lastModifiedEndDate"));
            Assert.Null(QueryValue(requestUri, "startDate"));
            Assert.Null(QueryValue(requestUri, "endDate"));
            Assert.Null(QueryValue(requestUri, "status"));
        }
        finally
        {
            await using var cleanupDb = fixture.CreateContext();
            await cleanupDb.PlatformCredentials.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task TrendyolShipmentPackageReadback_UsesV2AndStreamWithoutLegacyOrdersEndpoint()
    {
        var tenant = NewTenant("trendyol-package-readback");
        var anchor = DateTimeOffset.Parse("2026-10-02T00:00:00Z");
        var occurredAt = anchor.AddDays(-1);
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = "TRENDYOL",
            Environment = "STAGE",
            DisplayName = "Trendyol package readback contract test",
            ExternalStoreId = "seller-contract-test",
            Status = "ACTIVE",
            ApiVersion = "V2",
            SettingsJson = JsonSerializer.Serialize(new { UserAgentIdentity = "ravencia-contract-test", ExternalWritesEnabled = false })
        };
        var dataProtection = new EphemeralDataProtectionProvider();
        var protector = dataProtection.CreateProtector("MarketplaceHub.PlatformCredential.v1");
        var credential = new PlatformCredential
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            CredentialType = "TRENDYOL_API_KEY",
            ProtectedPayload = protector.Protect(JsonSerializer.Serialize(new { ApiKey = "test-key", ApiSecret = "test-secret" })),
            MaskedHint = "test",
            CreatedAt = anchor,
            Version = 1
        };
        var requests = new RecordingHttpMessageHandler(request =>
        {
            var content = request.RequestUri!.AbsolutePath.EndsWith("/v2/orders", StringComparison.Ordinal)
                ? """
                  {"content":[{"shipmentPackageId":4050000001,"orderNumber":"11400000002","status":"Delivered","lastModifiedDate":1790899200000,"orderDate":1790899200000,"currencyCode":"TRY","lines":[]}],"page":0,"totalPages":1}
                  """
                : """
                  {"content":[{"shipmentPackageId":4050000001,"orderNumber":"11400000002","status":"Delivered","lastModifiedDate":1790899200000,"orderDate":1790899200000,"currencyCode":"TRY","cargoTrackingNumber":62700000000001,"cargoProviderName":"hepsiJET","invoiceStatus":"Invoiced","invoiceNumber":"INV-42","invoiceUrl":"https://example.invalid/invoice/42","lines":[]}],"nextCursor":null,"hasMore":false}
                  """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(content, Encoding.UTF8, "application/json")
            };
        });

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.PlatformCredentials.Add(credential);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using var db = fixture.CreateContext();
            var authentication = new TrendyolAuthenticationHandler(
                db,
                dataProtection,
                Options.Create(new TrendyolOptions()),
                NullLogger<TrendyolAuthenticationHandler>.Instance);
            var client = new TrendyolHttpClient(
                new RecordingHttpClientFactory(requests),
                authentication,
                new ConfigurationBuilder().Build(),
                Options.Create(new TrendyolOptions()),
                new FixedTimeProvider(anchor),
                NullLogger<TrendyolHttpClient>.Instance);
            var context = new AdapterContext(tenant.Id, connection.Id, "trendyol-package-readback-contract", "contract-test", anchor.AddMinutes(1));

            var result = await client.GetShipmentPackageAsync(context, "4050000001", occurredAt, CancellationToken.None);

            Assert.True(result.IsSuccess, result.Error?.SafeMessage);
            Assert.Equal("hepsiJET", result.Value!.Package.CargoProviderExternalId);
            Assert.Equal("62700000000001", result.Value.Package.CargoTrackingNumber);
            Assert.Equal("Invoiced", result.Value.Package.Invoice?.RawStatus);
            Assert.Equal("INV-42", result.Value.Package.Invoice?.InvoiceNumber);
            Assert.Equal(2, requests.Requests.Count);
            Assert.Equal("/integration/order/sellers/seller-contract-test/v2/orders", requests.Requests[0].AbsolutePath);
            Assert.Equal("4050000001", QueryValue(requests.Requests[0], "shipmentPackageIds"));
            Assert.Equal(anchor.AddDays(-14).ToUnixTimeMilliseconds().ToString(), QueryValue(requests.Requests[0], "startDate"));
            Assert.Equal(anchor.ToUnixTimeMilliseconds().ToString(), QueryValue(requests.Requests[0], "endDate"));
            Assert.Equal("/integration/order/sellers/seller-contract-test/orders/stream", requests.Requests[1].AbsolutePath);
            Assert.DoesNotContain(requests.Requests, uri => uri.AbsolutePath == "/integration/order/sellers/seller-contract-test/orders");
        }
        finally
        {
            await using var cleanupDb = fixture.CreateContext();
            await cleanupDb.PlatformCredentials.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task TrendyolTargetedReads_SearchInternationalStorefrontAndUseTwoWeekWindow()
    {
        var tenant = NewTenant("trendyol-intl-package");
        var anchor = DateTimeOffset.Parse("2026-10-02T00:00:00Z");
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = "TRENDYOL",
            Environment = "STAGE",
            DisplayName = "Trendyol international package readback contract test",
            ExternalStoreId = "seller-contract-test",
            Status = "ACTIVE",
            ApiVersion = "V2",
            SettingsJson = JsonSerializer.Serialize(new { UserAgentIdentity = "ravencia-contract-test", ExternalWritesEnabled = false })
        };
        var dataProtection = new EphemeralDataProtectionProvider();
        var protector = dataProtection.CreateProtector("MarketplaceHub.PlatformCredential.v1");
        var credential = new PlatformCredential
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            CredentialType = "TRENDYOL_API_KEY",
            ProtectedPayload = protector.Protect(JsonSerializer.Serialize(new { ApiKey = "test-key", ApiSecret = "test-secret" })),
            MaskedHint = "test",
            CreatedAt = anchor,
            Version = 1
        };
        var storeFrontCodes = new List<string>();
        var requests = new RecordingHttpMessageHandler(request =>
        {
            var storeFrontCode = request.Headers.GetValues("storeFrontCode").Single();
            storeFrontCodes.Add(storeFrontCode);
            var content = storeFrontCode == "AE"
                ? """
                  {"content":[{"shipmentPackageId":419000001,"orderNumber":"116000000001","status":"Shipped","lastModifiedDate":1790899200000,"orderDate":1790899200000,"currencyCode":"TRY","lines":[]}],"page":0,"totalPages":1}
                  """
                : """
                  {"content":[],"page":0,"totalPages":0}
                  """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(content, Encoding.UTF8, "application/json")
            };
        });

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.PlatformCredentials.Add(credential);
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using var db = fixture.CreateContext();
            var authentication = new TrendyolAuthenticationHandler(
                db,
                dataProtection,
                Options.Create(new TrendyolOptions()),
                NullLogger<TrendyolAuthenticationHandler>.Instance);
            var client = new TrendyolHttpClient(
                new RecordingHttpClientFactory(requests),
                authentication,
                new ConfigurationBuilder().Build(),
                Options.Create(new TrendyolOptions()),
                new FixedTimeProvider(anchor),
                NullLogger<TrendyolHttpClient>.Instance);
            var context = new AdapterContext(tenant.Id, connection.Id, "trendyol-international-package-readback-contract", "contract-test", anchor.AddMinutes(1));

            var result = await client.GetShipmentPackageAsync(context, "419000001", CancellationToken.None);

            Assert.True(result.IsSuccess, result.Error?.SafeMessage);
            Assert.Equal("116000000001", result.Value!.OrderSnapshot!.ExternalOrderId);
            Assert.Equal("419000001", result.Value.Package.ExternalPackageId);
            Assert.Equal(["TR", "AE"], storeFrontCodes);
            Assert.Equal(2, requests.Requests.Count);
            Assert.All(requests.Requests, uri => Assert.Equal("/integration/order/sellers/seller-contract-test/v2/orders", uri.AbsolutePath));
            Assert.All(requests.Requests, uri => Assert.Equal("419000001", QueryValue(uri, "shipmentPackageIds")));
            Assert.All(requests.Requests, uri => Assert.Equal(anchor.AddDays(-14).ToUnixTimeMilliseconds().ToString(), QueryValue(uri, "startDate")));
            Assert.All(requests.Requests, uri => Assert.Equal(anchor.ToUnixTimeMilliseconds().ToString(), QueryValue(uri, "endDate")));

            var orderLookupStart = requests.Requests.Count;
            var orderResult = await client.GetAsync(context, "116000000001", CancellationToken.None);

            Assert.True(orderResult.IsSuccess, orderResult.Error?.SafeMessage);
            Assert.Equal("116000000001", orderResult.Value!.ExternalOrderId);
            var orderLookupRequests = requests.Requests.Skip(orderLookupStart).ToArray();
            // The quoted order number is tried only after a 400, so a miss costs one request per storefront.
            Assert.Equal(["TR", "AE"], storeFrontCodes.Skip(2));
            Assert.Equal("AE", orderResult.Value.StoreFrontCode);
            Assert.All(orderLookupRequests, uri => Assert.Equal("116000000001", QueryValue(uri, "orderNumber")));
            Assert.All(orderLookupRequests, uri => Assert.Equal(anchor.AddDays(-14).ToUnixTimeMilliseconds().ToString(), QueryValue(uri, "startDate")));
            Assert.All(orderLookupRequests, uri => Assert.Equal(anchor.ToUnixTimeMilliseconds().ToString(), QueryValue(uri, "endDate")));

            // A known order is asked for in its own storefront only.
            storeFrontCodes.Clear();
            var knownOrder = new OrderLookupHint(anchor.AddDays(-3), anchor.AddDays(-1), "AE");
            Assert.True((await client.GetAsync(context, "116000000001", knownOrder, CancellationToken.None)).IsSuccess);
            Assert.True((await client.GetShipmentPackageAsync(context, "419000001", new PackageLookup(anchor.AddDays(-1), knownOrder, InvoiceOnly: true), CancellationToken.None)).IsSuccess);
            Assert.Equal(["AE", "AE"], storeFrontCodes);

            // An order older than Order V2's month is read from the stream around its last change.
            storeFrontCodes.Clear();
            var streamLookupStart = requests.Requests.Count;
            var oldOrder = new OrderLookupHint(anchor.AddDays(-40), anchor.AddDays(-35), "AE");
            var oldResult = await client.GetAsync(context, "116000000001", oldOrder, CancellationToken.None);
            Assert.True(oldResult.IsSuccess, oldResult.Error?.SafeMessage);
            var streamRequest = Assert.Single(requests.Requests.Skip(streamLookupStart));
            Assert.Equal("/integration/order/sellers/seller-contract-test/orders/stream", streamRequest.AbsolutePath);
            Assert.Equal(anchor.AddDays(-41).ToUnixTimeMilliseconds().ToString(), QueryValue(streamRequest, "lastModifiedStartDate"));
            Assert.Equal(anchor.AddDays(-29).ToUnixTimeMilliseconds().ToString(), QueryValue(streamRequest, "lastModifiedEndDate"));
            Assert.Equal(["AE"], storeFrontCodes);

            // ADAPTOR-TY-HB-3 step 2: a package of that order with no status time is looked for in the stream around the
            // order's last change, as the order itself is.
            var packageStreamStart = requests.Requests.Count;
            var undated = await client.GetShipmentPackageAsync(context, "419000001", new PackageLookup(null, oldOrder), CancellationToken.None);
            Assert.True(undated.IsSuccess, undated.Error?.SafeMessage);
            var packageStream = Assert.Single(requests.Requests.Skip(packageStreamStart));
            Assert.Equal("/integration/order/sellers/seller-contract-test/orders/stream", packageStream.AbsolutePath);
            Assert.Equal(anchor.AddDays(-41).ToUnixTimeMilliseconds().ToString(), QueryValue(packageStream, "lastModifiedStartDate"));

            // Audit 2026-11-15 ADAPTOR-TY-HB-3: a package whose status time is older than the stream's three months, or
            // whose order lies outside every window, cannot be asked for. No request goes out and the answer says so
            // instead of "Trendyol did not find the package"; its class and status stay NotFound/404, so every caller
            // takes the path it took.
            var oldestOrder = new OrderLookupHint(anchor.AddMonths(-4), anchor.AddMonths(-4), "AE");
            foreach (var (statusTime, order) in new (DateTimeOffset?, OrderLookupHint)[] { (null, oldestOrder), (anchor.AddMonths(-4), oldOrder) })
            {
                var unaddressableStart = requests.Requests.Count;
                var unaddressable = await client.GetShipmentPackageAsync(context, "419000001", new PackageLookup(statusTime, order), CancellationToken.None);
                Assert.Equal(unaddressableStart, requests.Requests.Count);
                Assert.False(unaddressable.IsSuccess);
                Assert.Equal(TrendyolHttpClient.PackageNotAddressableCode, unaddressable.Error!.Code);
                Assert.Equal(AdapterErrorClass.NotFound, unaddressable.Error.Class);
                Assert.Equal(404, unaddressable.Error.HttpStatus);
                Assert.Contains("bilinmiyor", unaddressable.Error.SafeMessage, StringComparison.Ordinal);
                Assert.True(InvoiceWorkspaceReadIssuePolicy.ShouldDisplay(unaddressable.Error.Code));
            }
            Assert.False(InvoiceWorkspaceReadIssuePolicy.ShouldDisplay("REMOTE_PACKAGE_NOT_FOUND"));
        }
        finally
        {
            await using var cleanupDb = fixture.CreateContext();
            await cleanupDb.PlatformCredentials.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    private static Order NewInvoiceTestOrder(Guid tenantId, Guid connectionId, Guid id, string externalId, bool isReturnClaim, DateTimeOffset now) => new Order
    {
        Id = id,
        TenantId = tenantId,
        ConnectionId = connectionId,
        ExternalOrderId = externalId,
        OrderNumber = externalId,
        Currency = "TRY",
        GrossAmount = 100m,
        NetAmount = 100m,
        OrderedAt = now.AddDays(-1),
        LastRemoteModifiedAt = now.AddDays(-1),
        CustomerSnapshotJson = isReturnClaim ? "{\"_ravenciaReadModelSource\":\"RETURN_CLAIM\"}" : "{\"customerFirstName\":\"Test\"}",
        ShipmentAddressSnapshotJson = "{}",
        InvoiceAddressSnapshotJson = "{}",
        DerivedStatus = "DELIVERED",
        CreatedAt = now,
        UpdatedAt = now,
        Version = 1
    }.Derived();

    private static ShipmentPackage NewInvoiceTestPackage(Guid tenantId, Guid connectionId, Guid orderId, Guid id, string externalId, DateTimeOffset now) => new()
    {
        Id = id,
        TenantId = tenantId,
        ConnectionId = connectionId,
        OrderId = orderId,
        ExternalPackageId = externalId,
        GrossAmount = 100m,
        NetAmount = 100m,
        Status = ShipmentPackageStatus.Delivered,
        RawStatus = "Delivered",
        StatusOccurredAt = now.AddDays(-1),
        MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Unknown,
        CreatedAt = now,
        UpdatedAt = now,
        Version = 1
    };

    // Scan, 13 Nov 2026: a manual attribute mapping lists the attribute in every panel category mapped to the marketplace
    // category (it went to one picked at random); an option group goes in only where all have room, checked first; and a
    // refused mapping keeps the user's earlier removal of the template's mapping.
    [PostgreSqlFact]
    public async Task AManualAttributeMapping_ReachesEveryMappedCategory_AndARefusalKeepsTheRemoval()
    {
        var tenant = NewTenant("mapping-manual-all");
        var connection = NewQuestionConnection(tenant);
        AttributeDefinition Attribute(string name) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Code = $"{name}-{Guid.NewGuid():N}", Name = name, DataType = AttributeDataType.Text, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };
        Category PanelCategory(string name) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Name = name, NormalizedName = name.ToUpperInvariant(), Path = name, CreatedAt = fixture.Now, UpdatedAt = fixture.Now };
        var pattern = Attribute("Desen");
        var colour = Attribute("Renk");
        var size = Attribute("Beden");
        var blouse = PanelCategory("Bluz");
        var shirt = PanelCategory("Gomlek");
        var categories = NewReferenceSnapshot(tenant.Id, connection.Id, "CATEGORIES", "", fixture.Now, "manual-all-categories");
        var attributes = NewReferenceSnapshot(tenant.Id, connection.Id, "CATEGORY_ATTRIBUTES", "300", fixture.Now, "manual-all-attributes");

        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.AttributeDefinitions.AddRange(pattern, colour, size);
        db.Categories.AddRange(blouse, shirt);
        db.ReferenceSnapshots.AddRange(categories, attributes);
        db.ReferenceItems.AddRange(
            NewReferenceItem(tenant.Id, connection.Id, categories.Id, "CATEGORIES", "300", "Gömlek", isLeaf: true),
            NewReferenceItem(tenant.Id, connection.Id, attributes.Id, "CATEGORY_ATTRIBUTES", "33", "Desen"));
        foreach (var category in new[] { blouse, shirt })
            db.CategoryMappings.Add(new CategoryMapping { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = categories.Id, LocalId = category.Id, ExternalId = "300", Status = "VERIFIED", VerifiedAt = fixture.Now, Version = 1 });
        // Gömlek holds its two option groups already.
        foreach (var option in new[] { colour, size })
            db.CategoryAttributeRequirements.Add(new CategoryAttributeRequirement { Id = Guid.CreateVersion7(), TenantId = tenant.Id, CategoryId = shirt.Id, AttributeId = option.Id, IsPanelScoped = true, Role = "OPTION" });
        db.MappingTemplateDismissals.Add(new MappingTemplateDismissal { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, Kind = MappingTemplateFiller.AttributeKind, ScopeExternalId = "300", LocalId = pattern.Id, CreatedAt = fixture.Now });
        await db.SaveChangesAsync();
        var service = new ReferenceDataService(db, fixture.TimeProvider);

        var refused = await service.UpsertMappingAsync(tenant.Id, "attributes", pattern.Id, null, new UpsertCatalogMappingCommand(connection.Id, attributes.Id, "33", "VERIFIED", Role: "OPTION"), CancellationToken.None);
        Assert.Equal("OPTION_LIMIT_EXCEEDED", refused.Error?.Code);
        db.ChangeTracker.Clear();
        Assert.True(await db.MappingTemplateDismissals.AnyAsync(x => x.TenantId == tenant.Id && x.LocalId == pattern.Id));
        Assert.False(await db.CategoryAttributeRequirements.AnyAsync(x => x.TenantId == tenant.Id && x.AttributeId == pattern.Id));

        var saved = await service.UpsertMappingAsync(tenant.Id, "attributes", pattern.Id, null, new UpsertCatalogMappingCommand(connection.Id, attributes.Id, "33", "VERIFIED"), CancellationToken.None);
        Assert.True(saved.Succeeded, saved.Error?.Message);
        db.ChangeTracker.Clear();
        var listed = await db.CategoryAttributeRequirements.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.AttributeId == pattern.Id).Select(x => x.CategoryId).ToListAsync();
        Assert.Equal(new[] { blouse.Id, shirt.Id }.Order(), listed.Order());
        Assert.False(await db.MappingTemplateDismissals.AnyAsync(x => x.TenantId == tenant.Id && x.LocalId == pattern.Id));

        await transaction.RollbackAsync();
    }

    private static ReferenceSnapshot NewReferenceSnapshot(Guid tenantId, Guid connectionId, string resourceType, string scopeExternalId, DateTimeOffset fetchedAt, string sourceVersion, bool isCurrent = true) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        ConnectionId = connectionId,
        ResourceType = resourceType,
        ScopeExternalId = scopeExternalId,
        SourceVersion = sourceVersion,
        ContentHash = $"hash-{sourceVersion}",
        FetchedAt = fetchedAt,
        IsCurrent = isCurrent,
        ItemCount = 1
    };

    private static ReferenceItem NewReferenceItem(
        Guid tenantId,
        Guid connectionId,
        Guid snapshotId,
        string resourceType,
        string externalId,
        string name,
        bool isLeaf = false,
        bool? isRequired = null,
        string? parentExternalId = null,
        bool? allowsCustomValue = null,
        bool? allowsMultipleValues = null) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = connectionId,
            SnapshotId = snapshotId,
            ResourceType = resourceType,
            ExternalId = externalId,
            ParentExternalId = parentExternalId,
            Name = name,
            NormalizedName = name.ToUpperInvariant(),
            Path = name,
            Depth = 0,
            IsLeaf = isLeaf,
            IsActive = true,
            IsRequired = isRequired,
            AllowsCustomValue = allowsCustomValue,
            AllowsMultipleValues = allowsMultipleValues,
            PayloadHash = $"payload-{resourceType}-{externalId}"
        };

    private async Task DeleteInvoiceTestTenantAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.IntegrationOutboxEvents.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OperationalIssues.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.SyncCursors.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        // An order read that stored new orders leaves a "Yeni Sipariş" notification (NewOrderNoticePolicy).
        await db.PanelNotifications.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PackageLineAllocations.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OrderStatusHistory.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OrderLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ShipmentPackages.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Orders.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await PostgreSqlSharedDatabaseRaces.DeleteConnectionsAndTenantAsync(db, tenantId);
    }

    // A product published from the panel keeps its colours in one product and links only its variants on Trendyol;
    // Trendyol lists each colour as its own content. Reading those contents back opened an empty product per colour
    // (no variant: they belong to the panel product). No import mode opens one: "Mevcut Ürünleri Güncelle" never
    // opens a product, and every mode finds the panel product through its variants and keeps its content.
    // emptyProductLinked: an earlier import already opened that empty product and linked the content to it; the content
    // still goes to the panel product, and the empty one is left as it is (not filled in again).
    [PostgreSqlTheory]
    [InlineData("{\"existingOnly\":true,\"includeArchived\":true,\"updateExistingProducts\":false,\"updateExistingPricesAndStock\":true}", false)]
    [InlineData("{\"full\":true,\"includeArchived\":true,\"updateExistingProducts\":true}", false)]
    [InlineData("{\"newOnly\":true,\"includeArchived\":true}", false)]
    [InlineData("{\"full\":true,\"includeArchived\":true,\"updateExistingProducts\":true}", true)]
    [InlineData("{\"existingOnly\":true,\"includeArchived\":true,\"updateExistingProducts\":false,\"updateExistingPricesAndStock\":true}", true)]
    public async Task TrendyolColourContent_OfAPanelProduct_OpensNoEmptyProduct(string payloadJson, bool emptyProductLinked)
    {
        var emptyProductId = Guid.CreateVersion7();
        var tenant = NewTenant("trendyol-colour-content");
        var connection = NewQuestionConnection(tenant);
        var productId = Guid.CreateVersion7();
        var variantId = Guid.CreateVersion7();
        var remoteProduct = new RemoteCatalogProduct(
            "1227181871", "MZ036YNC", "Kışlık Yonca Yaka Etek", "", null, null, null, null,
            ["https://example.invalid/colour.jpg"],
            [new RemoteCatalogVariant("ty-variant-1", "MZ036YNC-01", "MZ036YNC-01", "MZ036YNC", new Dictionary<string, string>(), Archived: false, SalePrice: 1099m, ListPrice: 1299m, VatRate: 10m, StockQuantity: 7m, Currency: "TRY", RawJson: "{}")],
            "{}");
        var productPort = new ReadOnlyCatalogProductTestPort(remoteProduct);

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            // Current references: the import reads no brand or category list from the marketplace here.
            seedDb.ReferenceSnapshots.AddRange(
                new ReferenceSnapshot { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = "BRANDS", SourceVersion = "test", ContentHash = "test", FetchedAt = fixture.Now, IsCurrent = true },
                new ReferenceSnapshot { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = "CATEGORIES", SourceVersion = "test", ContentHash = "test", FetchedAt = fixture.Now, IsCurrent = true });
            seedDb.Products.Add(new Product { Id = productId, TenantId = tenant.Id, Title = "Panel ürünü", Description = "Panel açıklaması", Status = ProductStatus.Active, CreatedAt = fixture.Now.AddDays(-2), UpdatedAt = fixture.Now.AddDays(-1), Version = 4 });
            seedDb.ProductVariants.Add(new ProductVariant { Id = variantId, TenantId = tenant.Id, ProductId = productId, SortOrder = 0, Sku = "MZ036YNC-01", SkuNormalized = "MZ036YNC-01", Barcode = "MZ036YNC-01", BarcodeNormalized = "MZ036YNC-01", ModelCode = "MZ036YNC", OptionSignature = "-", CreatedAt = fixture.Now.AddDays(-2), UpdatedAt = fixture.Now.AddDays(-1), Version = 2 });
            seedDb.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = variantId, ExternalId = "ty-variant-1", Version = 1 });
            if (emptyProductLinked)
            {
                seedDb.Products.Add(new Product { Id = emptyProductId, TenantId = tenant.Id, Title = "Boş ürün", Description = "", Status = ProductStatus.Active, CreatedAt = fixture.Now.AddDays(-1), UpdatedAt = fixture.Now.AddDays(-1), Version = 1 });
                seedDb.MarketplaceProductLinks.Add(new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ProductId = emptyProductId, ExternalId = "1227181871", Version = 1 });
            }
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using (var processorDb = fixture.CreateContext())
            {
                var processor = new MarketplaceJobProcessor(
                    processorDb, null!, null!, productPort, null!, null!, null!, null!, null!, null!, null!,
                    new ConfigurationBuilder().Build(), fixture.TimeProvider);
                var result = await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ProductSync, payloadJson, "trendyol-colour-content", CancellationToken.None);
                Assert.True(result.Succeeded, result.ErrorSummary);
            }

            await using var verificationDb = fixture.CreateContext();
            var products = await verificationDb.Products.AsNoTracking().Where(row => row.TenantId == tenant.Id).ToListAsync();
            Assert.Equal(emptyProductLinked ? 2 : 1, products.Count);
            Assert.Equal("Panel ürünü", products.Single(row => row.Id == productId).Title);
            Assert.Equal(productId, (await verificationDb.ProductVariants.AsNoTracking().SingleAsync(row => row.TenantId == tenant.Id)).ProductId);
            var productLinks = await verificationDb.MarketplaceProductLinks.AsNoTracking().Where(row => row.TenantId == tenant.Id).ToListAsync();
            if (emptyProductLinked)
            {
                var empty = products.Single(row => row.Id == emptyProductId);
                Assert.Equal("Boş ürün", empty.Title);
                Assert.Equal(1, empty.Version);
                Assert.Equal(emptyProductId, Assert.Single(productLinks).ProductId);
                Assert.False(await verificationDb.ProductMedia.AnyAsync(row => row.TenantId == tenant.Id && row.ProductId == emptyProductId));
            }
            else Assert.Empty(productLinks);
            Assert.Equal(0, productPort.WriteAttempts);
        }
        finally
        {
            await using (var cleanupDb = fixture.CreateContext())
            {
                await cleanupDb.ChannelPriceHistory.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
                await cleanupDb.StockLedgerEntries.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
                await cleanupDb.IntegrationJobs.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
                await cleanupDb.ReferenceSnapshots.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            }
            await DeleteCatalogOptionRepairTestTenantAsync(tenant.Id);
        }
    }

    // Owner decision 6 Nov 2026: a product sync that reads the products' information completes the listing profile of a
    // product it matched (ImportedListingProfiles); a new-only run does not. The import itself writes nothing remote.
    [PostgreSqlFact]
    public async Task TrendyolImport_CompletesTheMatchedProductsListingProfile_OnlyInARunThatReadsItsInformation()
    {
        var tenant = NewTenant("trendyol-import-profile");
        var connection = NewQuestionConnection(tenant);
        var productId = Guid.CreateVersion7();
        var variantId = Guid.CreateVersion7();
        var listing = new RemoteCatalogProduct(
            "content-ryp003t", "RYP003T", "Kadın Haki Kazak", "", "100", "Uzak Marka", null, null, [],
            [new RemoteCatalogVariant("1489791218", "RYP003T20", "RYP003T20", "RYP003T", new Dictionary<string, string>(), Archived: false, SalePrice: 100m, ListPrice: 120m, VatRate: 10m, StockQuantity: 2m, Currency: "TRY", RawJson: "{}")],
            "{}");

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.ReferenceSnapshots.AddRange(
                new ReferenceSnapshot { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = "BRANDS", SourceVersion = "test", ContentHash = "test", FetchedAt = fixture.Now, IsCurrent = true },
                new ReferenceSnapshot { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = "CATEGORIES", SourceVersion = "test", ContentHash = "test", FetchedAt = fixture.Now, IsCurrent = true });
            seedDb.Products.Add(new Product { Id = productId, TenantId = tenant.Id, Title = "Kadın Haki Kazak", Description = "", Status = ProductStatus.Active, CreatedAt = fixture.Now.AddDays(-2), UpdatedAt = fixture.Now.AddDays(-2), Version = 1 });
            seedDb.ProductVariants.Add(new ProductVariant { Id = variantId, TenantId = tenant.Id, ProductId = productId, SortOrder = 0, Sku = "RYP003T20", SkuNormalized = "RYP003T20", Barcode = "RYP003T20", BarcodeNormalized = "RYP003T20", ModelCode = "RYP003T", OptionSignature = "RYP003T20", CreatedAt = fixture.Now.AddDays(-2), UpdatedAt = fixture.Now.AddDays(-2) });
            seedDb.MarketplaceProductLinks.Add(new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ProductId = productId, ExternalId = "content-ryp003t", LastImportedProductVersion = 1, SyncStatus = "SYNCED", Version = 1 });
            seedDb.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = variantId, ExternalId = "1489791218", Version = 1 });
            await seedDb.SaveChangesAsync();
        }

        async Task RunAsync(string payloadJson)
        {
            await using var processorDb = fixture.CreateContext();
            var port = new ReadOnlyCatalogProductTestPort(listing);
            var processor = new MarketplaceJobProcessor(processorDb, null!, null!, port, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);
            var result = await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ProductSync, payloadJson, "trendyol-import-profile", CancellationToken.None);
            Assert.True(result.Succeeded, result.ErrorSummary);
            Assert.Equal(0, port.WriteAttempts);
        }

        try
        {
            await RunAsync("{\"newOnly\":true}");
            await using (var db = fixture.CreateContext())
                Assert.False(await db.ChannelListingProfiles.AnyAsync(row => row.TenantId == tenant.Id));

            await RunAsync("{\"existingOnly\":true,\"updateExistingProducts\":true}");
            await using (var db = fixture.CreateContext())
            {
                var profile = await db.ChannelListingProfiles.AsNoTracking().SingleAsync(row => row.TenantId == tenant.Id);
                Assert.Equal((productId, ChannelListingProfileSource.MarketplaceImport, true, "UNKNOWN"), (profile.ProductId, profile.Source, profile.Enabled, profile.ActualStatus));
                // The listing's category and brand stay out of the profile: the card's verified mappings decide.
                Assert.Null(profile.ExternalCategoryId);
                Assert.Null(profile.ExternalBrandId);
                var listed = await db.ChannelListingVariants.AsNoTracking().SingleAsync(row => row.TenantId == tenant.Id);
                Assert.Equal((variantId, "RYP003T20", "RYP003T20"), (listed.VariantId, listed.ExternalBarcode, listed.ExternalSku));
            }

            // A second run finds it complete.
            await RunAsync("{\"existingOnly\":true,\"updateExistingProducts\":true}");
            await using (var db = fixture.CreateContext())
            {
                Assert.Equal(1, await db.ChannelListingProfiles.CountAsync(row => row.TenantId == tenant.Id));
                Assert.Equal(1, await db.ChannelListingVariants.CountAsync(row => row.TenantId == tenant.Id));
            }
        }
        finally
        {
            await using (var cleanupDb = fixture.CreateContext())
            {
                await cleanupDb.ChannelPriceHistory.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
                await cleanupDb.StockLedgerEntries.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
                await cleanupDb.IntegrationJobs.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
                await cleanupDb.ProductChangeEntries.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
                await cleanupDb.ReferenceSnapshots.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            }
            await DeleteCatalogOptionRepairTestTenantAsync(tenant.Id);
        }
    }

    // A listing whose barcode the panel does not know but whose stock code is another panel product's opened a product
    // with no variant on the barcode-keyed marketplaces (the variant goes to no one twice). No mode keeps it.
    [PostgreSqlTheory]
    [InlineData("PAZARAMA", "{\"newOnly\":true,\"includeArchived\":true}")]
    [InlineData("PTTAVM", "{\"full\":true,\"includeArchived\":true,\"updateExistingProducts\":true}")]
    public async Task ListingWhoseVariantsAreAnotherProducts_OpensNoEmptyProduct(string platformCode, string payloadJson)
    {
        var tenant = NewTenant("listing-owned-variants");
        var connection = NewQuestionConnection(tenant);
        connection.PlatformCode = platformCode;
        var productId = Guid.CreateVersion7();
        var remoteProduct = new RemoteCatalogProduct(
            "remote-1", "MDL-1", "Pazar yeri başlığı", "", null, null, null, null,
            ["https://example.invalid/remote.jpg"],
            [new RemoteCatalogVariant("remote-variant-1", "SK-1", "REMOTE-BARCODE-1", "MDL-1", new Dictionary<string, string>(), Archived: false, SalePrice: 100m, ListPrice: 120m, VatRate: 10m, StockQuantity: 3m, Currency: "TRY", RawJson: "{}")],
            "{}");
        var productPort = new ReadOnlyCatalogProductTestPort(remoteProduct);

        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            // A current category list: the import reads none from the marketplace here.
            seedDb.ReferenceSnapshots.Add(new ReferenceSnapshot { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = "CATEGORIES", SourceVersion = "test", ContentHash = "test", FetchedAt = fixture.Now, IsCurrent = true });
            seedDb.Products.Add(new Product { Id = productId, TenantId = tenant.Id, Title = "Panel ürünü", Description = "", Status = ProductStatus.Active, CreatedAt = fixture.Now.AddDays(-2), UpdatedAt = fixture.Now.AddDays(-1), Version = 1 });
            seedDb.ProductVariants.Add(new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = productId, SortOrder = 0, Sku = "SK-1", SkuNormalized = "SK-1", Barcode = "PANEL-BARCODE-1", BarcodeNormalized = "PANEL-BARCODE-1", ModelCode = "MDL-1", OptionSignature = "-", CreatedAt = fixture.Now.AddDays(-2), UpdatedAt = fixture.Now.AddDays(-1), Version = 1 });
            await seedDb.SaveChangesAsync();
        }

        try
        {
            await using (var processorDb = fixture.CreateContext())
            {
                var processor = new MarketplaceJobProcessor(
                    processorDb, null!, null!, productPort, null!, null!, null!, null!, null!, null!, null!,
                    new ConfigurationBuilder().Build(), fixture.TimeProvider);
                var result = await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ProductSync, payloadJson, "listing-owned-variants", CancellationToken.None);
                Assert.True(result.Succeeded, result.ErrorSummary);
            }

            await using var verificationDb = fixture.CreateContext();
            Assert.Equal(productId, (await verificationDb.Products.AsNoTracking().SingleAsync(row => row.TenantId == tenant.Id)).Id);
            Assert.Equal(productId, (await verificationDb.ProductVariants.AsNoTracking().SingleAsync(row => row.TenantId == tenant.Id)).ProductId);
            Assert.False(await verificationDb.MarketplaceProductLinks.AnyAsync(row => row.TenantId == tenant.Id));
            Assert.False(await verificationDb.ProductMedia.AnyAsync(row => row.TenantId == tenant.Id));
            Assert.Equal(0, productPort.WriteAttempts);
        }
        finally
        {
            await using (var cleanupDb = fixture.CreateContext())
            {
                await cleanupDb.ChannelPriceHistory.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
                await cleanupDb.StockLedgerEntries.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
                await cleanupDb.IntegrationJobs.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
                await cleanupDb.ReferenceSnapshots.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            }
            await DeleteCatalogOptionRepairTestTenantAsync(tenant.Id);
        }
    }

    private async Task DeleteCatalogOptionRepairTestTenantAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.ProductImportStagingRecords.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ProductImportSessions.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.VariantOptionValues.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ProductOptionValues.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ProductOptions.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OperationalIssues.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.MarketplaceVariantLinks.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.MarketplaceProductLinks.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ProductMedia.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ChannelOffers.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.InventoryItems.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ProductVariants.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Products.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.BrandMappings.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Brands.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.SyncCursors.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(row => row.Id == tenantId).ExecuteDeleteAsync();
    }

    private async Task DeleteReturnLifecycleTestTenantAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.IntegrationOutboxEvents.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OperationalIssues.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.SyncCursors.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnClaims.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Orders.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(row => row.Id == tenantId).ExecuteDeleteAsync();
    }

    private async Task DeleteQuestionSyncTestTenantAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.IntegrationOutboxEvents.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.MarketplaceQuestions.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.MarketplaceQuestionSyncStates.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.SyncCursors.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(row => row.Id == tenantId).ExecuteDeleteAsync();
    }

    private static ReturnClaim NewReturnLifecycleClaim(Guid tenantId, Guid connectionId, Guid orderId, Guid id, string externalClaimId, DateTimeOffset now, bool hasCargo) => new()
    {
        Id = id,
        TenantId = tenantId,
        ConnectionId = connectionId,
        OrderId = orderId,
        ExternalClaimId = externalClaimId,
        Status = ReturnClaimStatus.Requested,
        RawStatus = "NEWREQUEST",
        CargoProviderName = hasCargo ? "PTT" : null,
        CargoTrackingNumber = hasCargo ? $"tracking-{externalClaimId}" : null,
        LastRemoteModifiedAt = now.AddDays(-1),
        CreatedAt = now.AddDays(-1),
        UpdatedAt = now.AddDays(-1),
        Version = 1
    };

    private static PlatformConnection NewQuestionConnection(Tenant tenant) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant.Id,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = "TRENDYOL",
        Environment = "STAGE",
        DisplayName = "Soru cevap test mağazası",
        ExternalStoreId = "seller-17",
        Status = "ACTIVE",
        ApiVersion = "V1",
        // A test store meets the write switches like a live one (owner decision, 10 Dec 2026): its own switch is on here.
        SettingsJson = "{\"ExternalWritesEnabled\":true}"
    };

    // The submission is stamped from fixture.Now, which is fixed when the fixture is built: the service under test needs
    // a clock standing at that same instant (new SteppingTimeProvider(fixture.Now)). With the wall clock, a run that
    // reaches these tests more than 15 minutes after the fixture started sees the answer as older than the 20-minute
    // NotDeliveredAfter window and settles it as NOT_DELIVERED.
    private static MarketplaceQuestion NewUncertainQuestion(Guid tenantId, Guid connectionId, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        ConnectionId = connectionId,
        ExternalQuestionId = "external-question",
        Kind = "PRODUCT",
        Status = "ANSWER_SUBMITTED",
        QuestionText = "Ürün sorusu",
        PendingAnswerText = "Önceki cevap",
        AnswerSubmissionStatus = "UNKNOWN",
        // Sent five minutes ago: still inside the window in which an unconfirmed answer may yet show up.
        AnswerSubmissionKey = QuestionAnswerSubmission.Stamp(Guid.NewGuid().ToString("N"), now.AddMinutes(-5)),
        CreatedAt = now.AddHours(-1),
        LastRemoteModifiedAt = now.AddMinutes(-1),
        LastSyncedAt = now.AddMinutes(-10),
        Version = 4
    };

    private static RemoteMarketplaceQuestion NewRemoteQuestion(string status, IReadOnlyList<RemoteQuestionConversation> conversations, DateTimeOffset modifiedAt) =>
        new("external-question", "PRODUCT", status, "Ürün sorusu", null, null, null, null, null, "Müşteri", null, modifiedAt.AddHours(-1), null, modifiedAt, conversations);

    private sealed class ScriptedReferenceDataTestPort : IReferenceDataPort
    {
        private readonly Dictionary<(string ResourceType, string ParentExternalId), Queue<IReadOnlyList<RemoteReferenceItem>>> responses = [];

        public void Enqueue(ReferenceResource resource, IReadOnlyList<RemoteReferenceItem> items)
        {
            var key = (resource.ResourceType, resource.ParentExternalId ?? "");
            if (!responses.TryGetValue(key, out var queue)) responses[key] = queue = new Queue<IReadOnlyList<RemoteReferenceItem>>();
            queue.Enqueue(items);
        }

        public Task<AdapterResult<AdapterPageResult<RemoteReferenceItem>>> ReadAsync(AdapterContext context, ReferenceResource resource, AdapterPageRequest page, CancellationToken cancellationToken)
        {
            var key = (resource.ResourceType, resource.ParentExternalId ?? "");
            if (!responses.TryGetValue(key, out var queue) || queue.Count == 0)
                throw new InvalidOperationException($"Unexpected reference read: {resource.ResourceType}/{resource.ParentExternalId}.");
            var items = queue.Dequeue();
            return Task.FromResult(AdapterResult<AdapterPageResult<RemoteReferenceItem>>.Success(new(items, null, false, items.Count)));
        }
    }

    private sealed class ReadOnlyCatalogProductTestPort(params RemoteCatalogProduct[] snapshots) : IProductPort
    {
        public int ReadCalls { get; private set; }
        public int WriteAttempts { get; private set; }

        public Task<AdapterResult<AdapterPageResult<RemoteCatalogProduct>>> ListCatalogAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken)
        {
            ReadCalls++;
            return Task.FromResult(AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Success(new(snapshots, null, false, snapshots.Length)));
        }

        public Task<AdapterResult<AdapterPageResult<RemoteProduct>>> ListAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<AdapterResult<RemoteOperationRef>> CreateAsync(AdapterContext context, ProductPublication publication, CancellationToken cancellationToken) =>
            RejectWrite<RemoteOperationRef>();

        public Task<AdapterResult<RemoteOperationRef>> UpdateUnapprovedAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) =>
            RejectWrite<RemoteOperationRef>();

        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedContentAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) =>
            RejectWrite<RemoteOperationRef>();

        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedVariantsAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) =>
            RejectWrite<RemoteOperationRef>();

        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedDeliveryAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) =>
            RejectWrite<RemoteOperationRef>();

        public Task<AdapterResult<RemoteOperationStatus>> GetOperationAsync(AdapterContext context, string externalOperationId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<AdapterResult<RemotePublicationStatus>> GetPublicationStatusAsync(AdapterContext context, string barcode, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<AdapterResult<RemoteOperationRef>> ArchiveAsync(AdapterContext context, string payloadJson, CancellationToken cancellationToken) =>
            RejectWrite<RemoteOperationRef>();

        private Task<AdapterResult<T>> RejectWrite<T>()
        {
            WriteAttempts++;
            throw new InvalidOperationException("The option-only import test must never write to the marketplace.");
        }
    }

    private sealed class FixedQuestionPort(RemoteMarketplaceQuestion remote) : IQuestionPort
    {
        public int AnswerCalls { get; private set; }
        public int DetailCalls { get; private set; }

        public Task<AdapterResult<MarketplaceQuestionPage>> ListQuestionsAsync(AdapterContext context, QuestionPollRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<MarketplaceQuestionPage>.Success(new([], request.Page, request.Page, 0)));

        public Task<AdapterResult<RemoteMarketplaceQuestion>> GetQuestionAsync(AdapterContext context, string questionId, string kind, CancellationToken cancellationToken)
        {
            DetailCalls++;
            return Task.FromResult(AdapterResult<RemoteMarketplaceQuestion>.Success(remote));
        }

        public Task<AdapterResult<RemoteQuestionAnswerResult>> AnswerQuestionAsync(AdapterContext context, string questionId, string kind, string answer, CancellationToken cancellationToken)
        {
            AnswerCalls++;
            return Task.FromResult(AdapterResult<RemoteQuestionAnswerResult>.Success(new(true, false, null)));
        }

        public QuestionReportCapability ReportCapability(string platformCode) => QuestionReportCapability.Unsupported(platformCode, "test", null);

        public Task<AdapterResult<RemoteQuestionReportResult>> ReportQuestionAsync(AdapterContext context, string questionId, string kind, RemoteQuestionReport report, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class SteppingTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;
        public void Advance(TimeSpan delta) => now = now.Add(delta);
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class ReadOnlyOrderTestPort(RemotePackage package, RemoteOrder? orderSnapshot = null, string externalOrderId = "regular-order", RemoteOrder? directOrderResult = null, Action? onPackageRead = null, AdapterError? directOrderError = null) : IOrderPort
    {
        public int OrderReadCalls { get; private set; }
        public List<string> PackageReadCalls { get; } = [];
        // Package IDs the batch read returns; null keeps batch reads unsupported.
        public IReadOnlySet<string>? BatchReturns { get; init; }
        public List<IReadOnlyList<string>> BatchReadCalls { get; } = [];

        public Task<AdapterResult<IReadOnlyList<RemoteOrder>>> GetShipmentPackagesAsync(AdapterContext context, IReadOnlyList<string> externalPackageIds, OrderLookupHint? hint, CancellationToken cancellationToken)
        {
            if (BatchReturns is null)
                return Task.FromResult(AdapterResult<IReadOnlyList<RemoteOrder>>.Failure(new(AdapterErrorClass.NotSupported, "ORDER_PACKAGE_BATCH_READ_UNSUPPORTED", "unsupported", null, null, null)));
            BatchReadCalls.Add(externalPackageIds);
            IReadOnlyList<RemoteOrder> found = [.. externalPackageIds.Where(BatchReturns.Contains).Select(id => new RemoteOrder(
                id, id, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, "TRY", 0, 0, 0, "{}", "{}", "{}", [], [package with { ExternalPackageId = id }], "{}"))];
            return Task.FromResult(AdapterResult<IReadOnlyList<RemoteOrder>>.Success(found));
        }

        public Task<AdapterResult<AdapterPageResult<RemoteOrder>>> PollAsync(AdapterContext context, OrderPollWindow window, AdapterPageRequest page, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Invoice reconciliation test must not poll order pages.");

        public Task<AdapterResult<RemoteOrder>> GetAsync(AdapterContext context, string externalOrderId, CancellationToken cancellationToken)
        {
            OrderReadCalls++;
            if (directOrderResult is not null)
                return Task.FromResult(AdapterResult<RemoteOrder>.Success(directOrderResult));
            if (directOrderError is not null)
                return Task.FromResult(AdapterResult<RemoteOrder>.Failure(directOrderError));
            throw new NotSupportedException("Return hydration must defer while the order lane is locked.");
        }

        public Task<AdapterResult<RemoteOrderPackage>> GetShipmentPackageAsync(AdapterContext context, string externalPackageId, DateTimeOffset? packageStatusOccurredAt, CancellationToken cancellationToken)
        {
            PackageReadCalls.Add(externalPackageId);
            onPackageRead?.Invoke();
            return Task.FromResult(AdapterResult<RemoteOrderPackage>.Success(new(externalOrderId, package, orderSnapshot)));
        }

        public Task<AdapterResult<PackageActionResult>> ExecutePackageActionAsync(AdapterContext context, PackageActionCommand command, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<AdapterResult<IReadOnlyList<RemoteCargoCompany>>> GetChangeableCargoCompaniesAsync(AdapterContext context, string externalPackageId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<AdapterResult<IReadOnlyList<RemotePackageableLine>>> GetPackageableLineItemsAsync(AdapterContext context, string externalLineItemId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<AdapterResult<CreateOrderPackageResult>> CreateOrderPackageAsync(AdapterContext context, CreateOrderPackageCommand command, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<AdapterResult<bool>> CreateCommonLabelAsync(AdapterContext context, CommonLabelRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<AdapterResult<CommonLabelDocument>> GetCommonLabelAsync(AdapterContext context, string cargoTrackingNumber, CancellationToken cancellationToken, string format = "ZPL") =>
            throw new NotSupportedException();

        public Task<AdapterResult<StageTestOrderResult>> CreateStageTestOrderAsync(AdapterContext context, string barcode, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class StorefrontRecordingOrderPort : IOrderPort
    {
        public List<string?> PolledStorefronts { get; } = [];
        public List<OrderPollWindow> PolledWindows { get; } = [];
        public Action? OnPoll { get; set; }
        // The orders the TR stream returns.
        public IReadOnlyList<RemoteOrder> PollItems { get; set; } = [];
        public List<(IReadOnlyList<string> PackageIds, OrderLookupHint? Hint)> PackageBatches { get; } = [];
        public List<(string OrderId, OrderLookupHint? Hint)> OrderReads { get; } = [];
        // Storefronts whose next N stream reads are answered 404 (IND-005).
        public Dictionary<string, int> Refusals { get; } = new(StringComparer.Ordinal);

        public Task<AdapterResult<IReadOnlyList<RemoteOrder>>> GetShipmentPackagesAsync(AdapterContext context, IReadOnlyList<string> externalPackageIds, OrderLookupHint? hint, CancellationToken cancellationToken)
        {
            PackageBatches.Add((externalPackageIds, hint));
            return Task.FromResult(AdapterResult<IReadOnlyList<RemoteOrder>>.Success([]));
        }

        public Task<AdapterResult<RemoteOrder>> GetAsync(AdapterContext context, string externalOrderId, OrderLookupHint? hint, CancellationToken cancellationToken)
        {
            OrderReads.Add((externalOrderId, hint));
            if (PollItems.FirstOrDefault(order => order.ExternalOrderId == externalOrderId) is { } polled)
                return Task.FromResult(AdapterResult<RemoteOrder>.Success(polled));
            return Task.FromResult(AdapterResult<RemoteOrder>.Failure(new(AdapterErrorClass.NotFound, "REMOTE_ORDER_NOT_FOUND", "Platform siparişi bulunamadı.", 404, null, null)));
        }

        public Task<AdapterResult<AdapterPageResult<RemoteOrder>>> PollAsync(AdapterContext context, OrderPollWindow window, AdapterPageRequest page, CancellationToken cancellationToken)
        {
            PolledStorefronts.Add(window.StoreFrontCode);
            PolledWindows.Add(window);
            OnPoll?.Invoke();
            if (window.StoreFrontCode is { } code && Refusals.TryGetValue(code, out var left) && left > 0)
            {
                Refusals[code] = left - 1;
                return Task.FromResult(AdapterResult<AdapterPageResult<RemoteOrder>>.Failure(new(AdapterErrorClass.NotFound, "TRENDYOL_NOT_FOUND", "Vitrin bulunamadı.", 404, null, null)));
            }
            return Task.FromResult(AdapterResult<AdapterPageResult<RemoteOrder>>.Success(new(window.StoreFrontCode == "TR" ? PollItems : [], null, false)));
        }

        public Task<AdapterResult<RemoteOrder>> GetAsync(AdapterContext context, string externalOrderId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<AdapterResult<PackageActionResult>> ExecutePackageActionAsync(AdapterContext context, PackageActionCommand command, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<AdapterResult<IReadOnlyList<RemoteCargoCompany>>> GetChangeableCargoCompaniesAsync(AdapterContext context, string externalPackageId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<AdapterResult<IReadOnlyList<RemotePackageableLine>>> GetPackageableLineItemsAsync(AdapterContext context, string externalLineItemId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<AdapterResult<CreateOrderPackageResult>> CreateOrderPackageAsync(AdapterContext context, CreateOrderPackageCommand command, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<AdapterResult<bool>> CreateCommonLabelAsync(AdapterContext context, CommonLabelRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<AdapterResult<CommonLabelDocument>> GetCommonLabelAsync(AdapterContext context, string cargoTrackingNumber, CancellationToken cancellationToken, string format = "ZPL") =>
            throw new NotSupportedException();

        public Task<AdapterResult<StageTestOrderResult>> CreateStageTestOrderAsync(AdapterContext context, string barcode, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class ReadOnlyReturnTestPort(DateTimeOffset lastModifiedAt, string rawStatus = "NewRequest", string externalOrderId = "return-lifecycle-order", string? listedClaimId = null) : IReturnPort
    {
        public List<string> ReadCalls { get; } = [];
        public List<string> ListedStatuses { get; } = [];

        public Task<AdapterResult<AdapterPageResult<RemoteReturnClaim>>> PollAsync(AdapterContext context, ReturnPollWindow window, AdapterPageRequest page, CancellationToken cancellationToken)
        {
            if (listedClaimId is null) throw new NotSupportedException("Return lifecycle test must use individual claim reads.");
            ListedStatuses.Add(window.Status ?? "");
            IReadOnlyList<RemoteReturnClaim> items = string.Equals(window.Status, rawStatus, StringComparison.Ordinal)
                ? [new(listedClaimId, externalOrderId, rawStatus, null, null, null, lastModifiedAt, [], "{}")]
                : [];
            return Task.FromResult(AdapterResult<AdapterPageResult<RemoteReturnClaim>>.Success(new(items, null, false)));
        }

        public Task<AdapterResult<RemoteReturnClaim>> GetAsync(AdapterContext context, string externalReturnId, CancellationToken cancellationToken)
        {
            ReadCalls.Add(externalReturnId);
            return Task.FromResult(AdapterResult<RemoteReturnClaim>.Success(new(
                externalReturnId,
                externalOrderId,
                rawStatus,
                null,
                null,
                null,
                lastModifiedAt,
                [],
                "{}")));
        }

        public Task<AdapterResult<IReadOnlyList<ReturnIssueReason>>> IssueReasonsAsync(AdapterContext context, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<AdapterResult<ReturnActionResult>> ExecuteAsync(AdapterContext context, ReturnActionCommand command, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class WaitingQuestionListPort(RemoteMarketplaceQuestion remote) : IQuestionPort
    {
        public Task<AdapterResult<MarketplaceQuestionPage>> ListQuestionsAsync(AdapterContext context, QuestionPollRequest request, CancellationToken cancellationToken)
        {
            IReadOnlyList<RemoteMarketplaceQuestion> items = request.Status == remote.Status && request.Page == 0 ? [remote] : [];
            return Task.FromResult(AdapterResult<MarketplaceQuestionPage>.Success(new(items, request.Page, items.Count == 0 ? 0 : 1, items.Count)));
        }

        public Task<AdapterResult<RemoteMarketplaceQuestion>> GetQuestionAsync(AdapterContext context, string questionId, string kind, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<RemoteMarketplaceQuestion>.Success(remote));

        public Task<AdapterResult<RemoteQuestionAnswerResult>> AnswerQuestionAsync(AdapterContext context, string questionId, string kind, string answer, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public QuestionReportCapability ReportCapability(string platformCode) => QuestionReportCapability.Unsupported(platformCode, "test", null);

        public Task<AdapterResult<RemoteQuestionReportResult>> ReportQuestionAsync(AdapterContext context, string questionId, string kind, RemoteQuestionReport report, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class PagedLiveQuestionTestPort(DateTimeOffset lastModifiedAt) : IQuestionPort
    {
        public List<(string Status, int Page)> ReadCalls { get; } = [];

        public Task<AdapterResult<MarketplaceQuestionPage>> ListQuestionsAsync(AdapterContext context, QuestionPollRequest request, CancellationToken cancellationToken)
        {
            var status = request.Status ?? "";
            ReadCalls.Add((status, request.Page));
            var pagedStatus = status is "WAITING_FOR_ANSWER" or "ANSWERED";
            var totalPages = pagedStatus ? 5 : 0;
            IReadOnlyList<RemoteMarketplaceQuestion> items = pagedStatus
                ? Enumerable.Range(0, request.Size)
                    .Select(index => NewRemoteQuestion(
                        $"{status}-{request.Page:D2}-{index:D2}",
                        status,
                        lastModifiedAt))
                    .ToArray()
                : [];
            return Task.FromResult(AdapterResult<MarketplaceQuestionPage>.Success(new(items, request.Page, totalPages, pagedStatus ? (long)totalPages * request.Size : 0)));
        }

        public Task<AdapterResult<RemoteMarketplaceQuestion>> GetQuestionAsync(AdapterContext context, string questionId, string kind, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<AdapterResult<RemoteQuestionAnswerResult>> AnswerQuestionAsync(AdapterContext context, string questionId, string kind, string answer, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public QuestionReportCapability ReportCapability(string platformCode) => QuestionReportCapability.Unsupported(platformCode, "test", null);

        public Task<AdapterResult<RemoteQuestionReportResult>> ReportQuestionAsync(AdapterContext context, string questionId, string kind, RemoteQuestionReport report, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        private static RemoteMarketplaceQuestion NewRemoteQuestion(string id, string status, DateTimeOffset modifiedAt) =>
            new(id, "PRODUCT", status, "Ürün sorusu", null, null, null, null, null, "Müşteri", null, modifiedAt.AddDays(-1), null, modifiedAt, []);
    }

    private static DefaultHttpContext NewHttpContext(string rawToken)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection()
                .AddSingleton<IConfiguration>(new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?> { ["MARKETPLACEHUB_ENVIRONMENT"] = "PILOT_LOCAL" })
                    .Build())
                .BuildServiceProvider()
        };
        context.Request.Scheme = "http";
        context.Request.Headers.Cookie = $"{SessionAuthMiddleware.PilotLocalCookieName}={rawToken}";
        return context;
    }

    private static string? QueryValue(Uri uri, string key)
    {
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=');
            var name = separator < 0 ? pair : pair[..separator];
            if (!string.Equals(Uri.UnescapeDataString(name), key, StringComparison.Ordinal)) continue;
            return separator < 0 ? string.Empty : Uri.UnescapeDataString(pair[(separator + 1)..]);
        }
        return null;
    }

    private static long QueryLong(Uri uri, string key) =>
        long.Parse(QueryValue(uri, key) ?? throw new Xunit.Sdk.XunitException($"Expected query parameter '{key}' in '{uri.Query}'."));

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class RecordingHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class RecordingHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responseFactory) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri ?? throw new InvalidOperationException("Request URI was not assigned."));
            return Task.FromResult(responseFactory(request));
        }
    }

    private static Tenant NewTenant(string code) => new()
    {
        Id = Guid.CreateVersion7(),
        Code = $"{code}-{Guid.NewGuid():N}",
        DisplayName = code,
        Status = RecordStatus.Active,
        Timezone = "Europe/Istanbul",
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        Version = 1
    };

    private static IntegrationOutboxEvent NewOutboxEvent(Guid tenantId, DateTimeOffset createdAt, DateTimeOffset? publishedAt) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        ResourceType = "orders",
        OperationType = "updated",
        AggregateType = "order",
        AggregateId = Guid.CreateVersion7(),
        AggregateVersion = 1,
        PayloadJson = "{}",
        CreatedAt = createdAt,
        PublishedAt = publishedAt,
        NextAttemptAt = createdAt
    };

    private static ApplicationUser NewUser()
    {
        var id = Guid.CreateVersion7();
        return new ApplicationUser
        {
            Id = id,
            UserName = $"test-{id:N}",
            NormalizedUserName = $"TEST-{id:N}",
            Email = $"test-{id:N}@example.invalid",
            NormalizedEmail = $"TEST-{id:N}@EXAMPLE.INVALID",
            DisplayName = "Tenant isolation test user",
            Status = "ACTIVE",
            ForcePasswordChange = false,
            SessionVersion = 1,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            SecurityStamp = Guid.NewGuid().ToString("N")
        };
    }

    private static TenantMembership NewMembership(Guid tenantId, Guid userId, MembershipRole role) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        UserId = userId,
        Role = role,
        Status = RecordStatus.Active,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        Version = 1
    };

    private static UserSession NewSession(Guid userId, Guid tenantId, string rawToken, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(),
        UserId = userId,
        TenantId = tenantId,
        State = SessionState.Active,
        TokenHash = new TokenHasher(Encoding.UTF8.GetBytes("tenant-isolation-test-key-32-bytes!!")).Hash(rawToken),
        SessionVersion = 1,
        IssuedAt = now,
        ReauthenticatedAt = now,
        LastSeenAt = now,
        ExpiresAt = now.AddMinutes(30),
        AbsoluteExpiresAt = now.AddHours(12)
    };

    private static OperationalIssue NewIssue(Guid tenantId, string key) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        DedupeKey = key,
        Code = "TEST",
        Summary = "Tenant isolation test",
        Status = IssueStatus.Open,
        FirstSeenAt = DateTimeOffset.UtcNow,
        LastSeenAt = DateTimeOffset.UtcNow,
        OccurrenceCount = 1
    };

    private static IntegrationJob NewJob(Guid tenantId)
    {
        var now = DateTimeOffset.UtcNow;
        var suffix = Guid.NewGuid().ToString("N");
        return new IntegrationJob
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            JobType = "TEST_LEASE",
            PayloadJson = "{}",
            PayloadVersion = 1,
            PayloadHash = "test-payload-hash",
            JobDedupKey = $"lease-{suffix}",
            EffectIdempotencyKey = $"effect-{suffix}",
            Priority = 1,
            Status = JobStatus.Pending,
            AvailableAt = now.AddMinutes(-1),
            MaxAttempts = 3,
            CorrelationId = $"corr-{suffix}",
            CreatedAt = now,
            Version = 1
        }.Stamped();
    }

    private static ApiIdempotencyRecord NewIdempotencyRecord(Guid tenantId, string route, string key) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        RouteTemplate = route,
        IdempotencyKey = key,
        RequestHash = "test-request-hash",
        State = "IN_PROGRESS",
        CreatedAt = DateTimeOffset.UtcNow,
        ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
    };

    // The lease tests lease without a job filter, and the lease takes a pending job of any tenant: a job another test
    // class left queued would be leased in place of the test's own. Before seeding, those leasable leftovers are removed
    // (attempts and results go with them); the postgres-integration collection runs one class at a time, so no running
    // test owns them.
    private async Task ClearLeasableJobsLeftByOtherTestsAsync()
    {
        await using var db = fixture.CreateContext();
        var horizon = DateTimeOffset.UtcNow.AddMinutes(10);
        await db.IntegrationJobs.Where(x => (x.Status == JobStatus.Pending || x.Status == JobStatus.RetryScheduled) && x.AvailableAt <= horizon).ExecuteDeleteAsync();
    }

    private async Task DeleteJobAndTenantAsync(Guid jobId, Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.IntegrationJobs.Where(x => x.Id == jobId).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(x => x.Id == tenantId).ExecuteDeleteAsync();
    }

    private async Task DeleteIdempotencyRecordsAndTenantsAsync(Guid firstTenantId, Guid? secondTenantId = null)
    {
        await using var db = fixture.CreateContext();
        await db.ApiIdempotencyRecords
            .Where(x => x.TenantId == firstTenantId || (secondTenantId.HasValue && x.TenantId == secondTenantId.Value))
            .ExecuteDeleteAsync();
        await db.Tenants
            .Where(x => x.Id == firstTenantId || (secondTenantId.HasValue && x.Id == secondTenantId.Value))
            .ExecuteDeleteAsync();
    }

    private static DefaultHttpContext NewIdempotencyHttpContext(string path, string key, string body)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = path;
        context.Request.Headers["Idempotency-Key"] = key;
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static readonly MarketplaceHub.Infrastructure.Security.TokenHasher IdempotencyTestHasher = new(Enumerable.Repeat((byte)7, 32).ToArray());

    private static string ComputeRequestHash(string method, string path, string query, string body)
    {
        var prefix = Encoding.UTF8.GetBytes($"{method}\n{path}\n{query}\n");
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var combined = new byte[prefix.Length + bodyBytes.Length];
        prefix.CopyTo(combined, 0);
        bodyBytes.CopyTo(combined, prefix.Length);
        return IdempotencyTestHasher.HashBytes(IdempotencyRequestDigest.Prefix(combined));
    }

    // The dispatcher publishes every unpublished event of the database oldest first, 250 a pass and one pass a second,
    // and in the shared test database nothing else publishes them: inside the full suite about 2,000 other tests'
    // events (data changes, deletes, job leases) wait in front of a new one, which then came out after ~9 of the
    // 10 seconds the waits allow (measured 16 Nov 2026). A dispatcher test's event is therefore made the oldest unpublished
    // one, so it is in the first batch whatever the backlog; it stays well inside the outbox retention (3 days).
    private async Task<DateTimeOffset> FirstInTheOutboxAsync()
    {
        await using var db = fixture.CreateContext();
        var oldestWaiting = await db.IntegrationOutboxEvents.AsNoTracking().Where(x => x.PublishedAt == null)
            .MinAsync(x => (DateTimeOffset?)x.CreatedAt);
        var floor = DateTimeOffset.UtcNow.AddDays(-1);
        var createdAt = (oldestWaiting is { } oldest && oldest < fixture.Now ? oldest : fixture.Now).AddMinutes(-1);
        return createdAt < floor ? floor : createdAt;
    }

    private ServiceProvider CreateOutboxDispatcherServices() => new ServiceCollection()
        .AddScoped(_ => fixture.CreateContext())
        .AddScoped<OperationsRealtimeOutbox>()
        .AddScoped<IDashboardReadService>(_ => new NoopDashboardReadService())
        .BuildServiceProvider();

    private OperationsRealtimeBroadcaster CreateOutboxDispatcher(IServiceProvider services, IHubContext<OperationsHub> hub) =>
        new(services.GetRequiredService<IServiceScopeFactory>(), hub, fixture.TimeProvider, NullLogger<OperationsRealtimeBroadcaster>.Instance);

    private static bool SendsOutboxEvent(object?[] arguments, Guid eventId) =>
        arguments.Length == 1
        && JsonSerializer.SerializeToElement(arguments[0]).GetProperty("events").EnumerateArray()
            .Any(sent => sent.GetProperty("eventId").GetGuid() == eventId);


    private static async Task WaitForCountAsync(System.Collections.Concurrent.ConcurrentQueue<Guid> values, int expectedCount)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < deadline && values.Count < expectedCount)
            await Task.Delay(20);
        Assert.Equal(expectedCount, values.Count);
    }

    private sealed class FixedWebhookVerifier(VerifiedWebhookEnvelope envelope) : IWebhookVerifier
    {
        public ValueTask<AdapterResult<VerifiedWebhookEnvelope>> VerifyAsync(
            ReadOnlyMemory<byte> rawBody,
            IReadOnlyDictionary<string, string> headers,
            Guid connectionId,
            Guid subscriptionId,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult(AdapterResult<VerifiedWebhookEnvelope>.Success(envelope));
    }

    private sealed class FixedTenantContextAccessor(Guid tenantId) : ITenantContextAccessor
    {
        public TenantContext? Current { get; } = new(Guid.Empty, tenantId, "ADMIN");
    }

    private sealed class NoopDashboardReadService : IDashboardReadService
    {
        public Task<DashboardBootstrapView> BootstrapAsync(Guid tenantId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ServiceResult<DashboardPerformanceView>> PerformanceAsync(Guid tenantId, DateOnly? from, DateOnly? to, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ServiceResult<DashboardCancellationsView>> CancellationsAsync(Guid tenantId, DateOnly? day, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task RebuildTenantAsync(Guid tenantId, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class ExplainFirstInvoiceWorkspaceScanInterceptor(ITestOutputHelper output) : DbCommandInterceptor
    {
        private int captureNext;

        public bool CaptureNext
        {
            get => Volatile.Read(ref captureNext) == 1;
            set => Volatile.Write(ref captureNext, value ? 1 : 0);
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("shipment_packages", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("orders", StringComparison.OrdinalIgnoreCase)
                && Interlocked.CompareExchange(ref captureNext, 0, 1) == 1)
            {
                await using var explainCommand = command.Connection!.CreateCommand();
                explainCommand.Transaction = command.Transaction;
                explainCommand.CommandTimeout = command.CommandTimeout;
                explainCommand.CommandText = $"EXPLAIN (ANALYZE, BUFFERS, VERBOSE) {command.CommandText}";
                foreach (DbParameter parameter in command.Parameters)
                    explainCommand.Parameters.Add(((ICloneable)parameter).Clone());

                var planLines = new List<string>();
                await using var planReader = await explainCommand.ExecuteReaderAsync(cancellationToken);
                while (await planReader.ReadAsync(cancellationToken)) planLines.Add(planReader.GetString(0));
                output.WriteLine($"Fatura çalışma alanı servis aday sorgusu EXPLAIN: {Environment.NewLine}{string.Join(Environment.NewLine, planLines)}");
            }

            return result;
        }
    }

    private sealed class RecordingOperationsHubContext(Action<object?[], CancellationToken> onSend) : IHubContext<OperationsHub>
    {
        public IHubClients Clients { get; } = new RecordingHubClients(new RecordingClientProxy(onSend));
        public IGroupManager Groups { get; } = new NoopHubGroupManager();
    }

    private sealed class RecordingHubClients(IClientProxy proxy) : IHubClients
    {
        public IClientProxy All => proxy;
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => proxy;
        public IClientProxy Client(string connectionId) => proxy;
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => proxy;
        public IClientProxy Group(string groupName) => proxy;
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => proxy;
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => proxy;
        public IClientProxy User(string userId) => proxy;
        public IClientProxy Users(IReadOnlyList<string> userIds) => proxy;
    }

    private sealed class RecordingClientProxy(Action<object?[], CancellationToken> onSend) : IClientProxy
    {
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken)
        {
            onSend(args, cancellationToken);
            return Task.CompletedTask;
        }
    }

    private sealed class NoopHubGroupManager : IGroupManager
    {
        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}

public class PostgreSqlTenantIsolationFixture : IAsyncLifetime
{
    private static readonly SemaphoreSlim MigrationGate = new(1, 1);
    private readonly bool shouldMigrate = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION"));
    private readonly string databaseConnectionString = ConnectionString();

    // The test database is reached the way the panel reaches its own: with PostgreSQL's JIT off (MarketplaceHub.Infrastructure
    // DependencyInjection.WithoutJit, sent with every production connection). CI's PostgreSQL image has JIT; a wide query whose
    // cost estimate passes jit_above_cost (100 000) is compiled before it runs, and the dispatcher plan test's lease query
    // (95 parameters) then ran past the 30 s command timeout on 11 Dec 2026 (three CI runs, 52 s to 1 m 28 s). Tests that open
    // their own connection take the string from here too.
    public static string ConnectionString() => MarketplaceHub.Infrastructure.DependencyInjection.WithoutJit(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")
        ?? "Host=localhost;Port=5432;Database=marketplacehub;Username=marketplacehub;Password=development-only");

    public DateTimeOffset Now { get; } = DateTimeOffset.UtcNow;
    public TimeProvider TimeProvider { get; } = TimeProvider.System;
    public TokenHasher TokenHasher { get; } = new(Encoding.UTF8.GetBytes("tenant-isolation-test-key-32-bytes!!"));

    public async Task InitializeAsync()
    {
        if (!shouldMigrate) return;
        await MigrationGate.WaitAsync();
        try
        {
            await using var db = CreateContext();
            await db.Database.MigrateAsync();
        }
        finally
        {
            MigrationGate.Release();
        }
    }

    // ARC-011 F1: the plain fixture adds nothing to its contexts; the shadow fixture below adds the tenant filter shadow (counts only).
    protected virtual DbContextOptionsBuilder<AppDbContext> Observe(DbContextOptionsBuilder<AppDbContext> builder) => builder;

    // ARC-011 F2: every context of these fixtures carries the global tenant filter in its model as live does (TenantQueryFilter, on by
    // code default), without a tenant scope, as the worker's loops do: the suites then show that the filtered model translates every
    // query they run and changes no result. Until 26 Dec 2026 they ran without it (86-3). The switch's own variable, which the API test
    // hosts read too, turns it off for a run: Database__TenantFilter__Enforce=false (docs/RUNBOOK-GERI-ALMA.md, 16). A test that is about
    // the unfiltered model makes its own context with TenantQueryScope(enforced: false).
    internal static readonly bool TenantFilterOn = bool.TryParse(Environment.GetEnvironmentVariable("Database__TenantFilter__Enforce"), out var enforced) ? enforced : TenantQueryFilter.EnforcedByDefault;

    private static AppDbContext New(DbContextOptions<AppDbContext> options, TimeProvider? clock = null)
    {
        options = WithServices(options);
        return TenantFilterOn ? new(options, clock ?? TimeProvider.System, new TenantQueryScope(enforced: true)) : clock is null ? new(options) : new(options, clock);
    }

    // A flow can give every context these fixtures make the application services a host's container would (UseServices): a path that
    // reads its settings through its context (WriteGateSwitches.Of) then reads the ones that flow put in its container, as a context the
    // container made would. Without it a context has no container, like the migrator's.
    private static readonly AsyncLocal<IServiceProvider?> FlowServices = new();

    internal static IDisposable UseServices(IServiceProvider services)
    {
        var previous = FlowServices.Value;
        FlowServices.Value = services;
        return new FlowServicesScope(() => FlowServices.Value = previous);
    }

    // One service put in place for the rest of the flow over the services it already has (an offer write model for one story, say):
    // the contexts made meanwhile (a context carries the services of the flow it was made in) resolve it from their container
    // (OfferWriteModel.Of) and everything else as before; disposing the scope puts the previous services back.
    internal static IDisposable UseService<T>(T service) where T : class => UseServices(new LayeredServices(typeof(T), service, FlowServices.Value));

    private sealed class LayeredServices(Type type, object service, IServiceProvider? inner) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType == type ? service : inner?.GetService(serviceType);
    }

    private sealed class FlowServicesScope(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    // The options with the flow's services, for a test that makes its contexts itself (a story's own World).
    internal static DbContextOptions<AppDbContext> WithServices(DbContextOptions<AppDbContext> options) =>
        FlowServices.Value is not { } services ? options
            : (DbContextOptions<AppDbContext>)options.WithExtension((options.FindExtension<Microsoft.EntityFrameworkCore.Infrastructure.CoreOptionsExtension>() ?? new()).WithApplicationServiceProvider(services));

    public AppDbContext CreateContext() => New(Observe(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(databaseConnectionString)).Options);

    // KUYRUK-10 follow-up (16 Nov 2026): a context on which EF's "row limit without OrderBy" warning (10102) throws, for
    // the scheduler tests: a Take/First without an ordering EF keeps reads an arbitrary row.
    public AppDbContext CreateStrictContext() => New(Observe(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(databaseConnectionString))
        .ConfigureWarnings(warnings => warnings.Throw(CoreEventId.RowLimitingOperationWithoutOrderByWarning)).Options);

    public AppDbContext CreateContextWith(IInterceptor interceptor) => New(Observe(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(databaseConnectionString)).AddInterceptors(interceptor).Options);

    public AppDbContext CreateContext(TimeProvider clock) => New(Observe(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(databaseConnectionString)).Options, clock);

    public virtual Task DisposeAsync() => Task.CompletedTask;
}

// The fixture of the tenant isolation tests: its contexts carry the process-wide tenant filter shadow (TenantFilterShadowTestSupport.Shared,
// one instance so EF keeps one internal service provider for them), and at the end of the class it fails when the shadow has seen a query of
// our own production code that lost its TenantId condition and is not a named path (TenantFilterShadowKnownPaths). Other classes use the plain
// fixture and are not observed.
public sealed class PostgreSqlTenantIsolationShadowFixture : PostgreSqlTenantIsolationFixture
{
    protected override DbContextOptionsBuilder<AppDbContext> Observe(DbContextOptionsBuilder<AppDbContext> builder) => builder.AddInterceptors(TenantFilterShadowTestSupport.Shared);

    public override Task DisposeAsync()
    {
        TenantFilterShadowTestSupport.AssertNoUnknownPaths();
        return base.DisposeAsync();
    }
}

// Every PostgreSQL test carries the trait Category=PostgreSql through its attribute, and a test that
// sets Lane also carries PostgreSqlLane=<lane>. CI splits the tests with complementary filters
// ("Category!=PostgreSql", "Category=PostgreSql&PostgreSqlLane!=Load", "PostgreSqlLane=Load"), so
// together the jobs always run every test whatever the traits say.
public sealed class PostgreSqlTraitDiscoverer : Xunit.Sdk.ITraitDiscoverer
{
    public const string TypeName = "MarketplaceHub.Application.Tests.PostgreSqlTraitDiscoverer";
    public const string AssemblyName = "MarketplaceHub.Application.Tests";

    public IEnumerable<KeyValuePair<string, string>> GetTraits(IAttributeInfo traitAttribute)
    {
        yield return new KeyValuePair<string, string>("Category", "PostgreSql");
        var lane = traitAttribute.GetNamedArgument<string>(nameof(PostgreSqlFactAttribute.Lane));
        if (!string.IsNullOrWhiteSpace(lane))
            yield return new KeyValuePair<string, string>("PostgreSqlLane", lane);
    }
}

public static class PostgreSqlLane
{
    // Long seeding/load tests; CI runs them in their own job beside the other PostgreSQL tests.
    public const string Load = "Load";
}

[Xunit.Sdk.TraitDiscoverer(PostgreSqlTraitDiscoverer.TypeName, PostgreSqlTraitDiscoverer.AssemblyName)]
public sealed class PostgreSqlFactAttribute : FactAttribute, Xunit.Sdk.ITraitAttribute
{
    public string? Lane { get; set; }
    public bool Unprivileged { get; set { field = value; if (value && UnprivilegedFactAttribute.IsRoot) Skip ??= UnprivilegedFactAttribute.RootReason; } }

    public PostgreSqlFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")))
            Skip = "PostgreSQL integration test requires MARKETPLACEHUB_TEST_CONNECTION pointing to a dedicated test database.";
    }
}

[Xunit.Sdk.TraitDiscoverer(PostgreSqlTraitDiscoverer.TypeName, PostgreSqlTraitDiscoverer.AssemblyName)]
public sealed class PostgreSqlTheoryAttribute : TheoryAttribute, Xunit.Sdk.ITraitAttribute
{
    public string? Lane { get; set; }

    public PostgreSqlTheoryAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")))
            Skip = "PostgreSQL integration test requires MARKETPLACEHUB_TEST_CONNECTION pointing to a dedicated test database.";
    }
}
