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
    // Barcodes (keys) the marketplace's own list names under more than one product.
    public HashSet<string> RepeatedBarcodes { get; } = new(StringComparer.Ordinal);
    // ModelLookupProfile.LinksByOwnCodeOnly of the marketplace asked.
    public bool OwnCodesOnly { get; init; }
    // Model codes the marketplace lists with a colour or size the panel's variants do not single out.
    public HashSet<string> UndecidedModels { get; } = new(StringComparer.OrdinalIgnoreCase);

    public void Leave(IEnumerable<ProductVariant> variants, string reason)
    {
        foreach (var variant in variants) if (Scope.Contains(variant.Id) && !Linked.Contains(variant.Id)) Left.TryAdd(variant.Id, reason);
    }
}

// "Eşleştirmeyi Dene" on a product a marketplace lists no link for (owner, 25 Dec 2026): Ürün Eşleme for one model. The model is asked
// for by its own codes, never by reading the catalog, and what the marketplace answers goes through the same mapping as a whole run
// (CatalogImportService.MapSnapshotAsync; PttAvmProductMapping on PTT AVM), but on Hepsiburada by the variant's own code alone
// (ModelLookupProfile.LinksByOwnCodeOnly). It makes links and their offers (n11, Pazarama and PTT AVM as Ürün Eşleme does, the others as
// "Eksik Teklifleri Aç" does): no product, price or stock of the panel is written and nothing is sent; the usual sends carry them later.
internal sealed class ModelMatchJob(AppDbContext db, IProductPort products, TimeProvider timeProvider, CatalogImportService catalogImport, JobRunContext run)
{
    public async Task<string> RunAsync(Guid tenantId, Guid connectionId, string platform, IReadOnlyCollection<Guid> variantIds, Guid? userId, string correlationId, CancellationToken cancellationToken)
    {
        var asked = await UnmatchedVariants.Of(db, tenantId, connectionId).Where(variant => variantIds.Contains(variant.Id))
            .OrderBy(variant => variant.SortOrder).ThenBy(variant => variant.Sku).ThenBy(variant => variant.Id).ToListAsync(cancellationToken);
        // Asked for without a link, linked since: an earlier attempt of this job stopped after it saved them.
        var before = await db.ProductVariants.AsNoTracking().Where(variant => variant.TenantId == tenantId && variantIds.Contains(variant.Id) && db.MarketplaceVariantLinks.Any(link =>
            link.TenantId == tenantId && link.ConnectionId == connectionId && link.VariantId == variant.Id && link.HealthStatus != MarketplaceVariantLinkHealth.Unlinked)).ToListAsync(cancellationToken);
        if (asked.Count + before.Count == 0) return UnmatchedVariants.NothingLeft;
        var match = new ModelMatchRun(asked.Select(variant => variant.Id).ToHashSet()) { OwnCodesOnly = PlatformProfile.Of(platform).ModelLookup.LinksByOwnCodeOnly };
        match.Linked.UnionWith(before.Select(variant => variant.Id));
        var previous = db.MarketplaceCatalogImport;
        (db.MarketplaceCatalogImport, run.Match) = (true, match);
        try
        {
            var listings = await new ModelListingReader(db, products, run, (code, _) => new(tenantId, connectionId, correlationId, $"model-match:{code}", timeProvider.GetUtcNow().AddMinutes(2)))
                .ReadAsync(tenantId, connectionId, platform, asked, match, cancellationToken);
            await MapModelListingsAsync(tenantId, connectionId, platform, OwnCodesFirst(listings, asked), match, userId, cancellationToken);
        }
        finally { (db.MarketplaceCatalogImport, run.Match) = (previous, null); }
        match.Leave(asked.Where(variant => variant.ModelCode is { } code && match.UndecidedModels.Contains(code.Trim())), "model pazaryerinde var, rengi ya da bedeni eşleşmedi");
        var linked = match.Linked.ToArray();
        var offers = await db.ChannelOffers.AsNoTracking().Where(offer => offer.TenantId == tenantId && offer.ConnectionId == connectionId && linked.Contains(offer.VariantId))
            .Select(offer => new { offer.VariantId, offer.Status }).ToListAsync(cancellationToken);
        var without = linked.Except(offers.Select(offer => offer.VariantId)).ToHashSet();
        var candidates = without.Count == 0 ? [] : await PanelPriceOffers.CandidatesAsync(db, tenantId, connectionId, cancellationToken, without);
        return UnmatchedVariants.Summary(platform, [.. asked, .. before], match, without.ToDictionary(id => id, id => PanelPriceOffers.WhyNotOpened(platform, candidates.FirstOrDefault(x => x.VariantId == id), before.Any(x => x.Id == id))),
            paused: offers.Count(offer => offer.Status != "ACTIVE"));
    }

    // A listing that carries an asked variant's own code is mapped before one that only shares its colour and size, in the listing and among
    // the listings, and is the one kept of copies under one variant id: the variant goes to its own code, never to a copy that came first.
    internal static List<RemoteCatalogProduct> OwnCodesFirst(IReadOnlyList<RemoteCatalogProduct> listings, IReadOnlyList<ProductVariant> asked)
    {
        bool Own(RemoteCatalogVariant remote) => asked.Any(variant => ModelListingReader.Carries(remote, variant));
        var own = listings.SelectMany(listing => listing.Variants).Where(Own).Select(remote => remote.ExternalVariantId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. listings.Select(listing => listing with { Variants = [.. listing.Variants.Where(remote => Own(remote) || !own.Contains(remote.ExternalVariantId)).OrderBy(remote => Own(remote) ? 0 : 1)] })
            .Where(listing => listing.Variants.Count > 0).OrderBy(listing => listing.Variants.Any(Own) ? 0 : 1)];
    }

    private async Task MapModelListingsAsync(Guid tenantId, Guid connectionId, string platform, IReadOnlyList<RemoteCatalogProduct> listings, ModelMatchRun match, Guid? userId, CancellationToken cancellationToken)
    {
        var profile = PlatformProfile.Of(platform);
        var (isPttAvm, isShopify) = (profile.ModelLookup.NamesProductsHoldingABarcode, profile.MapsByBarcodeFirst);
        run.PttAvmMapping.ReadsPttAvm = isPttAvm;
        // Every PTT AVM product that holds one of the asked barcodes was asked for or counted, so this says of them what a whole run says.
        if (isPttAvm) run.PttAvmMapping.RepeatedBarcodes = PttAvmVariantMatch.RepeatedBarcodes(listings).Union(match.RepeatedBarcodes).ToHashSet(StringComparer.Ordinal);
        var inventoryPolicy = await db.ConnectionInventoryPolicies.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId, cancellationToken);
        // The links and their offers together or not at all: no variant stays linked with an offer that was never opened.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var linkedBefore = match.Linked.ToHashSet();
        foreach (var snapshot in listings.GroupBy(listing => listing.ExternalProductId, StringComparer.OrdinalIgnoreCase).Select(CatalogImportService.MergeCatalogSnapshots).ToList())
        {
            db.ForgetGivenModelFields();
            await catalogImport.MapSnapshotAsync(tenantId, connectionId, platform, snapshot, isShopify, isPttAvm, inventoryPolicy, cancellationToken);
            await catalogImport.SaveModelLinksAsync(tenantId, connectionId, platform, isPttAvm, [snapshot], onlyAdded: true, cancellationToken);
        }
        // Trendyol, Hepsiburada and Shopify, where the mapping opens none (owner, 25 Dec 2026): what "Eksik Teklifleri Aç" opens, for the
        // variants linked here alone. An offer opens at the panel price and counts as sent, so nothing goes out until the next change.
        var linkedNow = match.Linked.Except(linkedBefore).ToArray();
        if (!profile.FlatCatalog && linkedNow.Length > 0)
        {
            await PanelPriceOffers.OpenAsync(db, tenantId, connectionId, platform, userId, timeProvider.GetUtcNow(), cancellationToken, linkedNow);
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }
}
