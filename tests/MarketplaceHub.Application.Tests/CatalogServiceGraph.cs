using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Application.Tests;

// The CatalogService graph for tests that build the facade by hand: the same wiring the scoped DI registrations make
// (DependencyInjection.AddCatalogClasses, checked by CatalogServiceRegistrationTests) over the given DbContext, cursor codec,
// configuration, clock, count cache, requirements cache and logger: one of each class, the list and the editor read sharing
// one ProductViewBuilder, the editor save over the same delete service and editor read. The parameters are those of the
// facade's constructor before its classes came from DI.
internal static class CatalogServiceGraph
{
    public static CatalogService Create(AppDbContext db, CursorCodec cursors, IConfiguration configuration, TimeProvider timeProvider, IMemoryCache countCache,
        CategoryRequirementsCache? requirementsCache = null, ILogger<CatalogService>? logger = null)
    {
        var taxonomy = new CatalogTaxonomyService(db, cursors, timeProvider, requirementsCache);
        var viewBuilder = new ProductViewBuilder(db);
        var publication = new CatalogPublicationService(db, configuration, timeProvider);
        var deletes = new ProductDeleteService(db, timeProvider);
        var marketplaceCodes = new ProductMarketplaceCodesService(db, timeProvider);
        var bulkEdits = new CatalogBulkEditService(db, timeProvider);
        var productQueries = new CatalogProductQueryService(db, cursors, countCache, viewBuilder, logger);
        var editorReads = new ProductEditorReadService(db, viewBuilder);
        var editorSaves = new ProductEditorSaveService(db, timeProvider, deletes, editorReads);
        return new CatalogService(taxonomy, publication, deletes, marketplaceCodes, bulkEdits, productQueries, editorReads, editorSaves);
    }
}
