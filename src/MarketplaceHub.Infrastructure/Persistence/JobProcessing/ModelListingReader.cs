using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// What a marketplace lists under the codes of one panel model, asked by those codes alone (never a catalog read):
//   Trendyol: the model code (productMainId), then the barcodes it did not show, 50 a read. n11: the model code (productMainId), then
//   each stock code. Pazarama: each barcode or stock code (Code). Hepsiburada: each stock code (merchantSkuList). Shopify: the model code
//   as a stock code, then each barcode and stock code; a product comes whole. PTT AVM: the products its variant list names for the barcodes,
//   the model code and each barcode.
// Draft, unapproved and archived listings are left out, as Ürün Eşleme leaves them out without "Arşiv Ürünlerini
// Dahil Et" (its window opens with it ticked); PTT AVM's closed products stay (ModelLookupProfile.TakesArchived).
// A read that fails ends the job with its reason; an answer that was not read to its end leaves its variants unclear, never missing.
internal sealed class ModelListingReader(AppDbContext db, IProductPort products, JobRunContext run, Func<string, CancellationToken, AdapterContext> context)
{
    private const int PageSize = 100;
    private readonly List<RemoteCatalogProduct> listings = [];
    // Listings that carry an asked code but are drafts or archived.
    private readonly List<RemoteCatalogProduct> hidden = [];
    private ModelLookupProfile lookup = null!;
    // On the flat catalogs a listing awaiting approval is a real one (CatalogImportService.ProductImport: includePendingApproval).
    private bool takesPending;
    private bool modelShown;
    private readonly HashSet<string> askedModels = new(StringComparer.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<RemoteCatalogProduct>> ReadAsync(Guid tenantId, Guid connectionId, string platform, IReadOnlyList<ProductVariant> asked, ModelMatchRun match, CancellationToken cancellationToken)
    {
        var models = asked.Select(variant => variant.ModelCode?.Trim()).OfType<string>().Where(code => code.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        (lookup, takesPending) = (PlatformProfile.Of(platform).ModelLookup, PlatformProfile.Of(platform).FlatCatalog);
        // The variant list first: a job that cannot read it says so and links nothing.
        if (lookup.NamesProductsHoldingABarcode) await AskHoldersAsync(asked, match, cancellationToken);
        foreach (var model in models) await AskModelAsync(model, cancellationToken);
        if (lookup.BarcodesPerRead > 1) await AskBarcodesAsync(asked, match, cancellationToken);
        else
        {
            foreach (var variant in asked) await AskVariantAsync(variant, match, cancellationToken);
        }
        // Pazarama answers one barcode a read (n11 one stock code). Which panel product a new group belongs to is decided over all its
        // variants, as a whole run decides it, so a group without a product link is read whole.
        if (PlatformProfile.Of(platform).FlatCatalog && !modelShown) await CompleteGroupsAsync(tenantId, connectionId, asked, models, cancellationToken);
        match.Leave(asked.Where(variant => !Seen(variant) && hidden.Any(listing => Holds(listing, variant))), "pazaryerindeki ilanı arşivde, kapalı, onayda ya da taslak");
        return listings;
    }

    private async Task AskModelAsync(string model, CancellationToken cancellationToken)
    {
        if (lookup.ModelCode is not { } slot || !askedModels.Add(model)) return;
        var filter = Filter(slot, model);
        // As a stock code: a product kept under the panel's model code is one Ürün Eşleme matches too.
        bool OfModel(RemoteCatalogProduct listing) => slot == ProductLookupSlot.StockCode ? listing.Variants.Any(variant => CatalogKeyNormalizer.SameKey(variant.Sku, model))
            : CatalogKeyNormalizer.SameKey(listing.ProductMainId, model) || listing.Variants.Any(variant => CatalogKeyNormalizer.SameKey(variant.ModelCode, model));
        var before = listings.Count;
        await AskAsync(filter, model, OfModel, cancellationToken);
        modelShown |= listings.Count > before;
        // Trendyol compares the model code letter by letter (Tek Ürün Çekimi asks again the same way).
        if (lookup.RetriesModelInUpperCase && listings.Count == before && ProductImportMergePolicy.UpperCaseLookupRetry(filter) is { } upper) await AskAsync(upper, model, OfModel, cancellationToken);
    }

    private async Task AskBarcodesAsync(IReadOnlyList<ProductVariant> asked, ModelMatchRun match, CancellationToken cancellationToken)
    {
        match.Leave(asked.Where(variant => !Seen(variant) && string.IsNullOrWhiteSpace(variant.Barcode)), "barkodu yok, sorulamadı");
        foreach (var part in asked.Where(variant => !Seen(variant) && !string.IsNullOrWhiteSpace(variant.Barcode)).Chunk(lookup.BarcodesPerRead))
        {
            var codes = part.Select(variant => variant.Barcode!.Trim()).ToList();
            var filter = codes.Count == 1 ? new ProductReadFilter(null, Barcode: codes[0]) : new ProductReadFilter(null, Barcodes: codes);
            if (!await AskAsync(filter, codes[0], listing => part.Any(variant => Holds(listing, variant)), cancellationToken)) match.Leave(part.Where(variant => !Seen(variant)), Unanswered);
        }
    }

    // PTT AVM's variant list names the products that hold the barcodes, whatever code each is kept under.
    private async Task AskHoldersAsync(IReadOnlyList<ProductVariant> asked, ModelMatchRun match, CancellationToken cancellationToken)
    {
        if (products is not IListingCodeCheckPort lists) throw new InvalidOperationException("PTT AVM gives no variant list, so a barcode listed twice could not be told.");
        var codes = asked.SelectMany(Codes).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        run.TrackRequest();
        var answer = await lists.ProductsHoldingAsync(context("holders", cancellationToken), codes, cancellationToken);
        if (!answer.IsSuccess) throw Failed(answer.Error!);
        // Counted from the list itself: a second product under the barcode may not come back when it is asked for.
        match.RepeatedBarcodes.UnionWith(answer.Value!.Where(held => held.Value.Count > 1).Select(held => CatalogKeyNormalizer.Key(held.Key)));
        foreach (var product in answer.Value!.Values.SelectMany(held => held).Distinct(StringComparer.OrdinalIgnoreCase)) await AskModelAsync(product, cancellationToken);
    }

    private async Task AskVariantAsync(ProductVariant variant, ModelMatchRun match, CancellationToken cancellationToken)
    {
        var questions = new List<(ProductLookupSlot Slot, string Code)>();
        if (lookup.AsksBarcode && variant.Barcode?.Trim() is { Length: > 0 } barcode) questions.Add((ProductLookupSlot.Barcode, barcode));
        if (lookup.StockCode is { } slot && variant.Sku?.Trim() is { Length: > 0 } sku && !questions.Contains((slot, sku))) questions.Add((slot, sku));
        if (questions.Count == 0) match.Leave([variant], "barkodu ve stok kodu yok, sorulamadı");
        foreach (var question in questions)
        {
            // On PTT AVM a barcode is asked though its model showed it: another product under it would make it no variant's own.
            if (!lookup.NamesProductsHoldingABarcode && Seen(variant)) break;
            if (!await AskAsync(Filter(question.Slot, question.Code), question.Code, listing => Holds(listing, variant), cancellationToken)) match.Leave([variant], Unanswered);
            // Found under another model code: that model whole, as a whole run sees it.
            if (lookup.ModelCode == ProductLookupSlot.Model && listings.LastOrDefault(listing => Holds(listing, variant))?.ProductMainId?.Trim() is { Length: > 0 } other) await AskModelAsync(other, cancellationToken);
        }
    }

    private ProductReadFilter Filter(ProductLookupSlot slot, string code) => slot switch
    {
        ProductLookupSlot.Model => new(null, ProductMainId: code),
        ProductLookupSlot.StockCode => new(null, Sku: code),
        _ => new(null, Barcode: code, IncludePendingApproval: lookup.IncludesPending)
    };

    private async Task CompleteGroupsAsync(Guid tenantId, Guid connectionId, IReadOnlyList<ProductVariant> asked, List<string> models, CancellationToken cancellationToken)
    {
        var groups = listings.Where(listing => asked.Any(variant => Holds(listing, variant))).Select(listing => listing.ExternalProductId).Distinct().ToArray();
        if (groups.Length == 0 || models.Count == 0) return;
        var linked = await db.MarketplaceProductLinks.AsNoTracking().Where(link => link.TenantId == tenantId && link.ConnectionId == connectionId && groups.Contains(link.ExternalId)).CountAsync(cancellationToken);
        if (linked == groups.Length) return;
        var askedIds = asked.Select(variant => variant.Id).ToArray();
        var siblings = await db.ProductVariants.AsNoTracking()
            .Where(variant => variant.TenantId == tenantId && variant.Status != ProductStatus.Archived && variant.ModelCode != null && models.Contains(variant.ModelCode) && !askedIds.Contains(variant.Id))
            .ToListAsync(cancellationToken);
        foreach (var sibling in siblings)
            foreach (var code in Codes(sibling))
            {
                if (Seen(sibling)) break;
                await AskAsync(Filter(ProductLookupSlot.Barcode, code), code, listing => Holds(listing, sibling), cancellationToken);
            }
    }

    // One question read to its end (at most MaxLookupPages pages); keeps the listings it asked for. False: the answer does not say whether
    // the marketplace holds the code (not read to its end, or so long that the filter was not applied: ListingVerificationPolicy.Outcome).
    private async Task<bool> AskAsync(ProductReadFilter filter, string code, Func<RemoteCatalogProduct, bool> wanted, CancellationToken cancellationToken)
    {
        string? next = null;
        var others = 0;
        for (var page = 0; page < ListingVerificationPolicy.MaxLookupPages; page++)
        {
            run.TrackRequest();
            var answer = await products.ListCatalogAsync(context(code, cancellationToken), new(next, PageSize), filter, cancellationToken);
            if (!answer.IsSuccess) throw Failed(answer.Error!);
            // PTT AVM's product without its variants: nothing may be linked from it.
            if (answer.Value!.Issues?.Any(issue => issue.Code == "PTTAVM_VARIANT_LIST_UNAVAILABLE") == true) return false;
            foreach (var listing in answer.Value!.Items)
            {
                if (!wanted(listing)) { others += listing.Variants.Count; continue; }
                run.TrackReceived(changed: false);
                var open = listing.IsDraft || listing.IsPendingApproval && !takesPending ? []
                    : listing.Variants.Where(variant => lookup.TakesArchived || !variant.Archived).ToList();
                if (open.Count < listing.Variants.Count) hidden.Add(listing with { Variants = [.. listing.Variants.Except(open)] });
                if (open.Count > 0) listings.Add(listing with { Variants = open });
            }
            if (others > ListingVerificationPolicy.MaxLookupVariants) return false;
            if (!answer.Value.HasMore) return true;
            next = answer.Value.NextCursor;
            if (string.IsNullOrWhiteSpace(next)) return false;
        }
        return false;
    }

    private JobProcessingException Failed(AdapterError error)
    {
        run.TrackResultFailure(error);
        return JobProcessingException.FromAdapter(error);
    }

    private const string Unanswered = "pazaryerinin yanıtı tamamlanmadı";

    private bool Seen(ProductVariant variant) => listings.Any(listing => Holds(listing, variant));

    private static bool Holds(RemoteCatalogProduct listing, ProductVariant variant) => listing.Variants.Any(remote => Carries(remote, variant));

    // The listing's variant names the panel variant by one of its own codes.
    internal static bool Carries(RemoteCatalogVariant remote, ProductVariant variant) =>
        new[] { remote.ExternalVariantId, remote.Sku, remote.Barcode }.Any(code => CatalogKeyNormalizer.SameKey(code, variant.Barcode) || CatalogKeyNormalizer.SameKey(code, variant.Sku));

    private static IEnumerable<string> Codes(ProductVariant variant) =>
        new[] { variant.Barcode, variant.Sku }.Where(code => !string.IsNullOrWhiteSpace(code)).Select(code => code!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase);
}
