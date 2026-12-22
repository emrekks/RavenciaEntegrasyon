using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using static MarketplaceHub.Application.Tests.RegistrationTestHosts;

namespace MarketplaceHub.Application.Tests;

// Faz B, second step: the classes behind the ICatalogService facade come from DI instead of the facade's own `new`. In the
// API's and the worker's composition, built with ValidateOnBuild and ValidateScopes, every class is registered once and
// scoped like the facade, a scope holds one of each, and the facade and its classes are wired exactly as the facade wired
// them before: the same AppDbContext, TimeProvider, cursor codec and configuration everywhere, the shared IMemoryCache and
// CategoryRequirementsCache, the list logging under the CatalogService category, one ProductViewBuilder for the list and the
// editor read, and the editor save over the scope's delete service and editor read.
public sealed class CatalogServiceRegistrationTests
{
    private static readonly Type[] FamilyTypes =
    [
        typeof(ICatalogService), typeof(ProductViewBuilder), typeof(CatalogTaxonomyService), typeof(CatalogPublicationService),
        typeof(ProductDeleteService), typeof(ProductMarketplaceCodesService), typeof(CatalogBulkEditService), typeof(CatalogProductQueryService),
        typeof(ProductEditorReadService), typeof(ProductEditorSaveService)
    ];

    [Fact]
    public void WorkerCompositionBuildsTheFamilyPerScope()
    {
        using var host = BuildWorkerHost(AssertRegisteredScoped);
        AssertWiring(host.Services);
    }

    [Fact]
    public void ApiCompositionBuildsTheFamilyPerScope()
    {
        using var api = new ValidatingApiHost();
        var services = api.Services;
        Assert.NotNull(api.Registrations);
        AssertRegisteredScoped(api.Registrations!);
        AssertWiring(services);
    }

    private static void AssertRegisteredScoped(IServiceCollection services)
    {
        foreach (var type in FamilyTypes)
        {
            var descriptor = Assert.Single(services, d => d.ServiceType == type && !d.IsKeyedService);
            Assert.Equal(ServiceLifetime.Scoped, descriptor.Lifetime);
        }
    }

    private static void AssertWiring(IServiceProvider root)
    {
        // Scoped, not singleton or transient: not resolvable from the root (ValidateScopes), one per scope, another in the next.
        Assert.Throws<InvalidOperationException>(() => root.GetRequiredService<ICatalogService>());
        using var scope = root.CreateScope();
        using var other = root.CreateScope();
        var provider = scope.ServiceProvider;
        foreach (var type in FamilyTypes)
        {
            Assert.Same(provider.GetRequiredService(type), provider.GetRequiredService(type));
            Assert.NotSame(provider.GetRequiredService(type), other.ServiceProvider.GetRequiredService(type));
        }

        var facade = Assert.IsType<CatalogService>(provider.GetRequiredService<ICatalogService>());
        var db = provider.GetRequiredService<AppDbContext>();
        var clock = provider.GetRequiredService<TimeProvider>();
        var cursors = provider.GetRequiredService<CursorCodec>();
        var viewBuilder = provider.GetRequiredService<ProductViewBuilder>();
        var taxonomy = provider.GetRequiredService<CatalogTaxonomyService>();
        var publication = provider.GetRequiredService<CatalogPublicationService>();
        var deletes = provider.GetRequiredService<ProductDeleteService>();
        var marketplaceCodes = provider.GetRequiredService<ProductMarketplaceCodesService>();
        var bulkEdits = provider.GetRequiredService<CatalogBulkEditService>();
        var productQueries = provider.GetRequiredService<CatalogProductQueryService>();
        var editorReads = provider.GetRequiredService<ProductEditorReadService>();
        var editorSaves = provider.GetRequiredService<ProductEditorSaveService>();

        // The facade holds the scope's instances.
        Assert.Same(taxonomy, Field(facade, "_taxonomy"));
        Assert.Same(publication, Field(facade, "_publication"));
        Assert.Same(deletes, Field(facade, "_deletes"));
        Assert.Same(marketplaceCodes, Field(facade, "_marketplaceCodes"));
        Assert.Same(bulkEdits, Field(facade, "_bulkEdits"));
        Assert.Same(productQueries, Field(facade, "_productQueries"));
        Assert.Same(editorReads, Field(facade, "_editorReads"));
        Assert.Same(editorSaves, Field(facade, "_editorSaves"));

        // Every class works over the scope's one DbContext; those that took the clock take the scope's.
        foreach (var instance in new object[] { viewBuilder, taxonomy, publication, deletes, marketplaceCodes, bulkEdits, productQueries, editorReads, editorSaves })
            Assert.Same(db, Captured(instance, "db"));
        foreach (var instance in new object[] { taxonomy, publication, deletes, marketplaceCodes, bulkEdits, editorSaves })
            Assert.Same(clock, Captured(instance, "timeProvider"));

        // The edges the facade's constructor made, one by one.
        Assert.Same(cursors, Captured(taxonomy, "cursors"));
        Assert.Same(provider.GetRequiredService<CategoryRequirementsCache>(), Captured(taxonomy, "requirementsCache"));
        Assert.Same(provider.GetRequiredService<IConfiguration>(), Captured(publication, "configuration"));
        Assert.Same(cursors, Captured(productQueries, "cursors"));
        Assert.Same(provider.GetRequiredService<IMemoryCache>(), Captured(productQueries, "countCache"));
        Assert.Same(viewBuilder, Captured(productQueries, "viewBuilder"));
        var logger = Assert.IsAssignableFrom<ILogger<CatalogService>>(Captured(productQueries, "logger"));
        Assert.Same(provider.GetRequiredService<ILogger<CatalogService>>(), logger);
        Assert.Same(viewBuilder, Captured(editorReads, "viewBuilder"));
        // The save hands the delete service to its checks and its variant writes; it keeps no copy of its own.
        Assert.Same(deletes, Captured(Field(editorSaves, "checks")!, "deletes"));
        Assert.Same(deletes, Captured(Field(editorSaves, "writes")!, "deletes"));
        Assert.Same(editorReads, Captured(editorSaves, "reads"));

        // The list still logs under the facade's category.
        Assert.Equal("MarketplaceHub.Infrastructure.Persistence.CatalogService", typeof(CatalogService).FullName);
    }
}
