using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The panel variants one "Eşleştirmeyi Dene" may link (JobRunContext.Match), and what became of them. While it is set the mapping links
// these alone, leaves every other link and offer as it is, and says why a variant stayed without a link here instead of in Sorunlar.
internal sealed class ModelMatchRun(IReadOnlySet<Guid> scope)
{
    public IReadOnlySet<Guid> Scope { get; } = scope;
    public HashSet<Guid> Linked { get; } = [];
    // Listed, or not answered clearly, and left without a link: variant → why.
    public Dictionary<Guid, string> Left { get; } = [];
    // Linked ones the marketplace keeps closed for sale: their offers opened paused, so nothing is sent for them by itself.
    public HashSet<Guid> Paused { get; } = [];
    // Model codes the marketplace lists with a colour or size the panel's variants do not single out.
    public HashSet<string> UndecidedModels { get; } = new(StringComparer.OrdinalIgnoreCase);

    public void Leave(IEnumerable<ProductVariant> variants, string reason)
    {
        foreach (var variant in variants) if (Scope.Contains(variant.Id) && !Linked.Contains(variant.Id)) Left.TryAdd(variant.Id, reason);
    }
}

// "Eşleştirmeyi Dene" on a product a marketplace lists no link for (owner, 25 Dec 2026): Ürün Eşleme for one model. The model is asked
// for by its own codes, never by reading the catalog, and what the marketplace answers goes through the same mapping as a whole run
// (CatalogImportService.MapSnapshotAsync; PttAvmProductMapping on PTT AVM). It makes links and, where Ürün Eşleme does, their offers: no product, price
// or stock of the panel is written and nothing is sent; the usual sends carry a new link by their own rules.
internal sealed class ModelMatchJob(AppDbContext db, IProductPort products, TimeProvider timeProvider, CatalogImportService catalogImport, JobRunContext run)
{
    public async Task<string> RunAsync(Guid tenantId, Guid connectionId, string platform, IReadOnlyCollection<Guid> variantIds, string correlationId, CancellationToken cancellationToken)
    {
        var asked = await UnmatchedVariants.Of(db, tenantId, connectionId).Where(variant => variantIds.Contains(variant.Id))
            .OrderBy(variant => variant.SortOrder).ThenBy(variant => variant.Sku).ThenBy(variant => variant.Id).ToListAsync(cancellationToken);
        if (asked.Count == 0) return UnmatchedVariants.NothingLeft;
        var match = new ModelMatchRun(asked.Select(variant => variant.Id).ToHashSet());
        var previous = db.MarketplaceCatalogImport;
        (db.MarketplaceCatalogImport, run.Match) = (true, match);
        try
        {
            var listings = await new ModelListingReader(db, products, run, (code, _) => new(tenantId, connectionId, correlationId, $"model-match:{code}", timeProvider.GetUtcNow().AddMinutes(2)))
                .ReadAsync(tenantId, connectionId, platform, asked, match, cancellationToken);
            await MapModelListingsAsync(tenantId, connectionId, platform, listings, cancellationToken);
        }
        finally { (db.MarketplaceCatalogImport, run.Match) = (previous, null); }
        match.Leave(asked.Where(variant => variant.ModelCode is { } code && match.UndecidedModels.Contains(code.Trim())), "model pazaryerinde var, rengi ya da bedeni eşleşmedi");
        return UnmatchedVariants.Summary(platform, asked, match);
    }

    private async Task MapModelListingsAsync(Guid tenantId, Guid connectionId, string platform, IReadOnlyList<RemoteCatalogProduct> listings, CancellationToken cancellationToken)
    {
        var profile = PlatformProfile.Of(platform);
        var (isPttAvm, isShopify) = (profile.ModelLookup.NamesProductsHoldingABarcode, profile.MapsByBarcodeFirst);
        run.PttAvmMapping.ReadsPttAvm = isPttAvm;
        // Every PTT AVM product that holds one of the asked barcodes was read, so this says of them what a whole run says.
        if (isPttAvm) run.PttAvmMapping.RepeatedBarcodes = PttAvmVariantMatch.RepeatedBarcodes(listings);
        var inventoryPolicy = await db.ConnectionInventoryPolicies.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId, cancellationToken);
        foreach (var snapshot in listings.GroupBy(listing => listing.ExternalProductId, StringComparer.OrdinalIgnoreCase).Select(CatalogImportService.MergeCatalogSnapshots).ToList())
        {
            db.ForgetGivenModelFields();
            await catalogImport.MapSnapshotAsync(tenantId, connectionId, platform, snapshot, isShopify, isPttAvm, inventoryPolicy, cancellationToken);
            await catalogImport.SaveModelLinksAsync(tenantId, connectionId, platform, isPttAvm, [snapshot], onlyAdded: true, cancellationToken);
        }
    }
}
