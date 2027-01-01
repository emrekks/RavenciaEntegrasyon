using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

using CategoryAttributeContext = MarketplaceHub.Infrastructure.Persistence.CatalogAttributeService.CategoryAttributeContext;

namespace MarketplaceHub.Infrastructure.Persistence;

internal sealed partial class CatalogImportService
{
    private async Task<bool> UpsertCatalogProduct(Guid tenantId, Guid connectionId, RemoteCatalogProduct snapshot, CategoryAttributeContext? categoryContext, ConnectionInventoryPolicy? inventoryPolicy, CancellationToken cancellationToken, bool saveChanges = true, bool onlyNewVariants = false, bool observeOnly = false, bool preferBarcode = false, bool onlyExistingVariants = false, bool updateExistingProducts = true, bool overwriteLocalChanges = false, bool updatePrices = false, bool updateStock = false, bool isHepsiburada = false, bool matchBySku = false, string? observedPlatformName = null, DateTimeOffset? createdAt = null, bool allowNewProduct = true, IReadOnlySet<string>? onlyAddExternalVariantIds = null, bool brandMappedByExternalId = false)
    {
        var upsert = new CatalogUpsert
        {
            TenantId = tenantId,
            ConnectionId = connectionId,
            Snapshot = snapshot,
            CategoryContext = categoryContext,
            InventoryPolicy = inventoryPolicy,
            SaveChanges = saveChanges,
            OnlyNewVariants = onlyNewVariants,
            ObserveOnly = observeOnly,
            PreferBarcode = preferBarcode,
            OnlyExistingVariants = onlyExistingVariants,
            UpdateExistingProducts = updateExistingProducts,
            OverwriteLocalChanges = overwriteLocalChanges,
            UpdatePrices = updatePrices,
            UpdateStock = updateStock,
            IsHepsiburada = isHepsiburada,
            MatchBySku = matchBySku,
            ObservedPlatformName = observedPlatformName,
            CreatedAt = createdAt,
            AllowNewProduct = allowNewProduct,
            OnlyAddExternalVariantIds = onlyAddExternalVariantIds,
            BrandMappedByExternalId = brandMappedByExternalId,
            Now = timeProvider.GetUtcNow(),
            ExternalProductId = Short(snapshot.ExternalProductId, 256),
            // New sizes added to a card the panel already links ("Yeni Ürünleri Aktar"): nothing of the card changes.
            AddOnly = onlyNewVariants && !observeOnly
        };
        await ReadListingBrandAndLink(upsert, cancellationToken);
        if (observeOnly)
        {
            if (await MatchObservedListingProduct(upsert, cancellationToken) is { } refused) return refused;
            if (await MatchHepsiburadaListingProduct(upsert, cancellationToken) is { } unmatched) return unmatched;
        }
        if (await KeepPanelOwnedListing(upsert, cancellationToken) is { } kept) return kept;
        if (OpenListingProduct(upsert) is { } notOpened) return notOpened;
        await ReadVariantLinkCoverage(upsert, cancellationToken);

        // Runs before the unchanged-payload and preserved-product paths, so a product imported before desi was read
        // (or edited locally since) still gets the marketplace desi on its empty variants.
        // Adding new sizes only ("Yeni Ürünleri Aktar") leaves the panel's variants as they are, an empty desi too.
        if (!upsert.IsNewProduct && !upsert.AddOnly)
            await FillMissingImportedDesi(tenantId, connectionId, snapshot, upsert.Now, cancellationToken);

        if (await SkipUnchangedListing(upsert, cancellationToken) is { } skipped) return skipped;
        await ApplyProductContent(upsert, cancellationToken);

        if (!upsert.PreserveLocal || onlyNewVariants || observeOnly)
        {
            if (await UpsertListingVariants(upsert, cancellationToken) is { } dropped) return dropped;
        }
        else
            await KeepPreservedListing(upsert, cancellationToken);
        // Adding new sizes to a card the panel holds leaves its link as it was: the card's content was not taken, so the
        // payload hash, the import marks and the local-change flags must not say it was (a later pull would otherwise
        // skip the content as already applied).
        if (upsert.AddOnly)
        {
            run.ProductImportedNewVariantCount = upsert.ImportedNewVariantCount;
            if (saveChanges)
                await db.SaveChangesAsync(cancellationToken);
            return upsert.ImportedNewVariantCount > 0;
        }
        await StampProductLink(upsert, cancellationToken);
        return onlyNewVariants
            ? upsert.ImportedNewVariantCount > 0
            : observeOnly
                ? !upsert.IsNewProduct
                : !upsert.PreserveLocal;
    }

    // One marketplace listing as it moves through UpsertCatalogProduct's steps (split from one method on 9 Dec 2026, behaviour
    // unchanged): the import options it was called with, and what each step leaves for the next (the link and the panel product
    // found or opened, the content decision, the variant count).
    private sealed class CatalogUpsert
    {
        public required Guid TenantId { get; init; }
        public required Guid ConnectionId { get; init; }
        public required RemoteCatalogProduct Snapshot { get; init; }
        public required CategoryAttributeContext? CategoryContext { get; init; }
        public required ConnectionInventoryPolicy? InventoryPolicy { get; init; }
        public required bool SaveChanges { get; init; }
        public required bool OnlyNewVariants { get; init; }
        public required bool ObserveOnly { get; init; }
        public required bool PreferBarcode { get; init; }
        public required bool OnlyExistingVariants { get; init; }
        public required bool UpdateExistingProducts { get; init; }
        public required bool OverwriteLocalChanges { get; init; }
        public required bool UpdatePrices { get; init; }
        public required bool UpdateStock { get; init; }
        public required bool IsHepsiburada { get; init; }
        public required bool MatchBySku { get; init; }
        public required string? ObservedPlatformName { get; init; }
        public required DateTimeOffset? CreatedAt { get; init; }
        public required bool AllowNewProduct { get; init; }
        public required IReadOnlySet<string>? OnlyAddExternalVariantIds { get; init; }
        public required bool BrandMappedByExternalId { get; init; }
        public required DateTimeOffset Now { get; init; }
        public required string ExternalProductId { get; init; }
        public required bool AddOnly { get; init; }
        public string BrandPlatformName { get; set; } = null!;
        public Guid? MappedBrandId { get; set; }
        public string RemoteHash { get; set; } = null!;
        public bool IsNewProduct { get; set; }
        public MarketplaceProductLink? Link { get; set; }
        public Product? Product { get; set; }
        public bool HasCompleteVariantLinks { get; set; }
        public bool PreserveLocal { get; set; }
        public bool PreserveDueToLocalChanges { get; set; }
        public int ImportedNewVariantCount { get; set; }
    }

    private async Task ReadListingBrandAndLink(CatalogUpsert upsert, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId, snapshot, observeOnly, isHepsiburada) = (upsert.TenantId, upsert.ConnectionId, upsert.Snapshot, upsert.ObserveOnly, upsert.IsHepsiburada);
        var (matchBySku, observedPlatformName, brandMappedByExternalId, externalProductId) = (upsert.MatchBySku, upsert.ObservedPlatformName, upsert.BrandMappedByExternalId, upsert.ExternalProductId);
        var addOnly = upsert.AddOnly;
        // The listing's brand is mapped like its category (owner decision 12 Nov 2026, ImportBrandId): the mapping on
        // this connection, else the panel brand of the same name (mapped now), else a new panel brand (mapped now).
        // An observe-only read (Hepsiburada, Shopify, n11, Pazarama, PTT AVM) only gives a brand to a product it opens,
        // so its brand is settled where the product is written; a run that adds sizes to a linked card only reads it.
        var brandPlatformName = observedPlatformName ?? (isHepsiburada ? "Hepsiburada" : matchBySku ? "N11" : observeOnly ? "Shopify" : "Trendyol");
        var mappedBrandId = observeOnly ? null : await ImportBrandId(tenantId, connectionId, snapshot, brandPlatformName, brandMappedByExternalId, create: !addOnly, cancellationToken);
        // Keep the import contract version in the hash. This invalidates older
        // snapshots after changing option-role or brand-mapping interpretation,
        // so catalog records receive the corrected local relationships on the
        // next scan. The mapped brand is part of it: a brand the user maps later
        // reaches the products on the next scan although the listing is unchanged.
        var remoteHash = observeOnly
            ? Hash(JsonSerializer.Serialize(new
            {
                Snapshot = snapshot,
                OptionRoleVersion = "catalog-options-v10-shopify-variant-first-match"
            }))
            : Hash(JsonSerializer.Serialize(new
            {
                Snapshot = snapshot,
                // Reprocess existing catalog products after changing mapped
                // attribute assignment semantics, not only newly fetched rows.
                OptionRoleVersion = "catalog-options-v9-web-color-adapter",
                BrandRule = $"user-mapping-v1:{mappedBrandId:D}"
            }));
        var isNewProduct = false;
        var link = await db.MarketplaceProductLinks.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ExternalId == externalProductId, cancellationToken);
        Product? product = link is null
            ? null
            : await db.Products.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == link.ProductId, cancellationToken);
        (upsert.BrandPlatformName, upsert.MappedBrandId, upsert.RemoteHash, upsert.IsNewProduct, upsert.Link) = (brandPlatformName, mappedBrandId, remoteHash, isNewProduct, link);
        upsert.Product = product;
    }

    private async Task<bool?> MatchObservedListingProduct(CatalogUpsert upsert, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId, snapshot, preferBarcode, onlyExistingVariants) = (upsert.TenantId, upsert.ConnectionId, upsert.Snapshot, upsert.PreferBarcode, upsert.OnlyExistingVariants);
        var (matchBySku, observedPlatformName, externalProductId, link) = (upsert.MatchBySku, upsert.ObservedPlatformName, upsert.ExternalProductId, upsert.Link);
        var product = upsert.Product;
        // Shopify has no main-product/model-code identity for this
        // integration. Resolve local products from their variants first,
        // even when an older product link already exists. A Shopify product
        // may contain one model's colours while Ravencia stores each colour
        // as a separate Product row, so existing-only sync may need to link
        // variants across more than one local product.
        var allowCrossProductVariantMatch = preferBarcode && onlyExistingVariants;
        var observedPlatform = observedPlatformName ?? (matchBySku ? "N11" : "Shopify");
        var identityCodes = CatalogKeyNormalizer.LookupKeys(snapshot.Variants.Select(variant => variant.Barcode))
            .ToHashSet(StringComparer.Ordinal);
        // n11 keys every listing by the seller stock code, which is the
        // panel SKU; the barcode is only the fallback there.
        var skuCodes = matchBySku
            ? CatalogKeyNormalizer.LookupKeys(snapshot.Variants.Select(variant => variant.Sku)).ToHashSet(StringComparer.Ordinal)
            : [];
        if (identityCodes.Count > 0 || skuCodes.Count > 0)
        {
            var identityProductIds = skuCodes.Count == 0
                ? []
                : await db.ProductVariants.AsNoTracking()
                    .Where(x => x.TenantId == tenantId && skuCodes.Contains(x.SkuNormalized))
                    .Select(x => x.ProductId)
                    .Distinct()
                    .OrderBy(id => id).Take(2)
                    .ToListAsync(cancellationToken);
            if (identityProductIds.Count == 0 && identityCodes.Count > 0)
                identityProductIds = await db.ProductVariants.AsNoTracking()
                    .Where(x => x.TenantId == tenantId
                        && x.BarcodeNormalized != null
                        && identityCodes.Contains(x.BarcodeNormalized))
                    .Select(x => x.ProductId)
                    .Distinct()
                    .OrderBy(id => id).Take(2)
                    .ToListAsync(cancellationToken);
            var barcodeConflictKey = $"product-sync-barcode-conflict:{connectionId}:{(skuCodes.Count > 0 ? skuCodes.First() : identityCodes.First())}";
            // Y5 review (23 Nov 2026): the listing's whole code set lands on one panel product (or none) now, so the clash
            // this listing reported is gone; only this check knows the whole set, the key holds its first code alone.
            // Two listings may share that first code (Shopify allows one barcode on several products), so the warning
            // names its listing and only that listing settles it (review 24 Nov 2026); one written before the name was
            // added names no listing, so no listing settles it: the next import of a listing that still clashes writes its
            // name into it, else the 30-day stale pass closes it. One that names its listing is not closed for its age
            // (OperationalIssueRetentionService).
            var conflictListing = $"{UnmatchedListingIssues.ConflictListingStart}{externalProductId})";
            if (identityProductIds.Count <= 1) await ResolveListingConflicts(tenantId, connectionId, conflictListing, cancellationToken);
            if (identityProductIds.Count > 1)
            {
                if (!allowCrossProductVariantMatch)
                {
                    await RecordIssue(tenantId, barcodeConflictKey, "PRODUCT_BARCODE_CONFLICT", $"{observedPlatform} ürününün stok kodu veya barkodu birden fazla yerel üründe bulundu; otomatik eşleştirme yapılmadı {conflictListing}.", cancellationToken);
                    return false;
                }

                // Keep the existing product link stable when one exists;
                // individual variants are resolved globally by barcode
                // below and can therefore belong to sibling colour rows.
                var representativeProductId = link?.ProductId ?? identityProductIds[0];
                product = await db.Products.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == representativeProductId, cancellationToken);
            }
            if (identityProductIds.Count == 1)
            {
                var variantMatchedProduct = await db.Products.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == identityProductIds[0], cancellationToken);
                if (variantMatchedProduct is not null && link is not null && link.ProductId != variantMatchedProduct.Id)
                {
                    await RecordIssue(tenantId, $"product-sync-link-conflict:{connectionId}:{externalProductId}", "PRODUCT_LINK_CONFLICT", $"{observedPlatform} ürünü aynı bağlantıda başka bir dış ürünle eşleşmiş yerel ürüne bağlanmadı.", cancellationToken);
                    return false;
                }
                if (variantMatchedProduct is not null && await db.MarketplaceProductLinks.AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ProductId == variantMatchedProduct.Id && x.ExternalId != externalProductId, cancellationToken))
                {
                    await RecordIssue(tenantId, $"product-sync-link-conflict:{connectionId}:{externalProductId}", "PRODUCT_LINK_CONFLICT", $"{observedPlatform} varyantı aynı bağlantıda başka bir dış ürünle eşleşmiş yerel ürüne bağlanmadı.", cancellationToken);
                    return false;
                }
                product = variantMatchedProduct;
            }
        }
        upsert.Product = product;
        return null;
    }

    private async Task<bool?> MatchHepsiburadaListingProduct(CatalogUpsert upsert, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId, snapshot, isHepsiburada, externalProductId) = (upsert.TenantId, upsert.ConnectionId, upsert.Snapshot, upsert.IsHepsiburada, upsert.ExternalProductId);
        var product = upsert.Product;
        // Hepsiburada links to the panel's products the way the import always matched: by barcode, then the seller's
        // stock code, then the model code. A listing none of them finds opens no product (a Hepsiburada code is not
        // a panel product: the SIT test listings carry nothing else); it is reported as unmatched.
        if (isHepsiburada && product is null)
        {
            var stockCodes = CatalogKeyNormalizer.LookupKeys(snapshot.Variants.Select(variant => variant.Sku)).ToHashSet(StringComparer.Ordinal);
            var modelCodes = snapshot.Variants.Select(variant => variant.ModelCode?.Trim()).Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value!).Distinct(StringComparer.Ordinal).ToArray();
            var matchedProductIds = stockCodes.Count == 0 ? [] : await db.ProductVariants.AsNoTracking()
                .Where(x => x.TenantId == tenantId && stockCodes.Contains(x.SkuNormalized)).Select(x => x.ProductId).Distinct().OrderBy(id => id).Take(2).ToListAsync(cancellationToken);
            // A model code names every colour and size of the model: the product is the one whose variants carry the
            // listing's colours and sizes, never the only card that happens to hold the model code (Y5).
            var modelCodeUndecided = false;
            if (matchedProductIds.Count == 0 && modelCodes.Length > 0)
            {
                var modelVariants = await db.ProductVariants.AsNoTracking()
                    .Where(x => x.TenantId == tenantId && x.ModelCode != null && modelCodes.Contains(x.ModelCode))
                    .Select(x => new ModelCodeVariant(x.ProductId, x.ModelCode!, x.OptionSignature))
                    .ToListAsync(cancellationToken);
                matchedProductIds = ModelCodeProducts(modelVariants, snapshot.Variants, snapshot.Title);
                modelCodeUndecided = modelVariants.Count > 0 && matchedProductIds.Count == 0;
            }
            if (matchedProductIds.Count == 1
                && !await db.MarketplaceProductLinks.AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ProductId == matchedProductIds[0] && x.ExternalId != externalProductId, cancellationToken))
                product = await db.Products.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == matchedProductIds[0], cancellationToken);
            if (product is null)
            {
                await ReportUnmatchedListings(tenantId, connectionId, snapshot, externalProductId, matchedProductIds.Count > 1 ? "Birden fazla panel ürünü aday çıktı."
                    : modelCodeUndecided ? "Model kodu panelde var ama hiçbir panel varyantının rengi ve bedeni bu ürününkiyle aynı değil; ürün seçilmedi."
                    : "Panelde aynı barkod, stok kodu veya model kodu yok; Hepsiburada ürünü panelde yeni ürün olarak açılmaz.", cancellationToken);
                return false;
            }
        }
        upsert.Product = product;
        return null;
    }

    // One record per listing variant no panel variant is tied to, under the key Ürün Eşleme gives it. A tied one (by hand, by the panel's own
    // publication) is matched whatever its stock code says: nothing is said of it, and what was said before closes.
    private async Task ReportUnmatchedListings(Guid tenantId, Guid connectionId, RemoteCatalogProduct snapshot, string externalProductId, string why, CancellationToken cancellationToken)
    {
        var listings = snapshot.Variants.Where(variant => !string.IsNullOrWhiteSpace(variant.ExternalVariantId)).ToList();
        var tied = await TiedListingsAsync(tenantId, connectionId, listings, cancellationToken);
        var untied = listings.Where(variant => !tied.Contains(Short(variant.ExternalVariantId, 256))).ToList();
        foreach (var remote in untied)
            await RecordIssue(tenantId, $"product-mapping-unmatched:{connectionId}:{Short(remote.ExternalVariantId, 256)}", "PRODUCT_MAPPING_UNMATCHED",
                Short($"Hepsiburada ürünü panelde eşleşmedi: barkod {remote.Barcode ?? "yok"}, stok kodu {remote.Sku ?? "yok"}, model kodu {remote.ModelCode ?? "yok"} ({snapshot.Title}). {why}", 1000), cancellationToken);
        // Until 1 Jan 2027 the record was the product's, not the listing's.
        foreach (var settled in tied.Append(Short(externalProductId, 256)).Where(id => !untied.Exists(variant => Short(variant.ExternalVariantId, 256) == id)).Distinct(StringComparer.Ordinal))
            await ResolveIssue(tenantId, $"product-mapping-unmatched:{connectionId}:{settled}", cancellationToken);
    }

    private async Task<bool?> KeepPanelOwnedListing(CatalogUpsert upsert, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId, snapshot, inventoryPolicy, saveChanges) = (upsert.TenantId, upsert.ConnectionId, upsert.Snapshot, upsert.InventoryPolicy, upsert.SaveChanges);
        var (observeOnly, updatePrices, updateStock, now, externalProductId) = (upsert.ObserveOnly, upsert.UpdatePrices, upsert.UpdateStock, upsert.Now, upsert.ExternalProductId);
        var product = upsert.Product;
        // A listing without a product link of its own can still be a panel product's: Trendyol lists each colour as
        // its own content, while a product published from the panel keeps its colours in one product and links only
        // its variants. Its variants find it; the listing then brings only its stock and prices (the panel's content
        // stays), and no second, empty product is opened beside it. A link that already leads to such an empty product
        // (one an earlier import opened) gives way to the owner too, so that product is not filled in again.
        var linkedProductHollow = product is not null && !observeOnly && !await db.ProductVariants.AnyAsync(x => x.TenantId == tenantId && x.ProductId == product.Id, cancellationToken);
        if ((product is null || linkedProductHollow) && !observeOnly)
        {
            var owners = await CatalogProductsOwningVariants(tenantId, connectionId, snapshot, cancellationToken);
            if (owners.Count > 1)
            {
                await RecordIssue(tenantId, $"product-sync-variant-owner-conflict:{connectionId}:{Short(externalProductId, 200)}", "PRODUCT_VARIANT_CONFLICT", Short($"Pazar yeri ürününün varyantları panelde birden fazla ürüne ait; yeni ürün açılmadı, mevcut kayıtlar korundu ({snapshot.Title})", 1000), cancellationToken);
                return false;
            }
            if (owners.Count == 1 && await db.Products.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == owners[0], cancellationToken) is { } owner)
            {
                await SyncCatalogInventoryForPreservedProduct(tenantId, connectionId, owner, snapshot, inventoryPolicy, now, cancellationToken, updatePrices: updatePrices, updateStock: updateStock);
                if (saveChanges)
                    await db.SaveChangesAsync(cancellationToken);
                run.SkippedCount++;
                return updatePrices || updateStock;
            }
        }
        return null;
    }

    private bool? OpenListingProduct(CatalogUpsert upsert)
    {
        var (tenantId, connectionId, snapshot, observeOnly, createdAt) = (upsert.TenantId, upsert.ConnectionId, upsert.Snapshot, upsert.ObserveOnly, upsert.CreatedAt);
        var (allowNewProduct, now, externalProductId, remoteHash) = (upsert.AllowNewProduct, upsert.Now, upsert.ExternalProductId, upsert.RemoteHash);
        var isNewProduct = upsert.IsNewProduct;
        var link = upsert.Link;
        var product = upsert.Product;
        // "Mevcut Ürünleri Güncelle" never opens a product, and no mode opens one without a variant it can keep.
        if (product is null && (!allowNewProduct || !snapshot.Variants.Any(variant => !string.IsNullOrWhiteSpace(NormalizeCatalogKey(variant.Sku ?? variant.Barcode ?? variant.ExternalVariantId, 160)))))
        {
            run.SkippedCount++;
            return false;
        }
        if (product is null)
        {
            isNewProduct = true;
            // KATALOG-14 phase D5b: the order the marketplace sent the listings in (page and row) decides which new card gives a
            // new model its values (ProductModelLinks.FirstBroughtIn).
            var listingVatRate = ListingVatRate(snapshot);
            product = new Product
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                Title = ProductTitle(snapshot.Title, externalProductId),
                Description = snapshot.Description ?? "",
                // The card's VAT is the listing's own (the rate its offers below are priced with); a listing that
                // carries none leaves it unknown.
                VatRate = listingVatRate,
                VatInclusion = listingVatRate is null ? null : "INCLUDED",
                // A marketplace listing carries no panel warranty: the new card starts at 0 (no warranty), as the
                // editor's new product form does. An existing card's warranty is never touched by an import.
                WarrantyMonths = 0,
                Status = ProductStatus.Active,
                CreatedAt = createdAt ?? now,
                UpdatedAt = now,
                Version = 1
            };
            db.Products.Add(product);
            db.ModelOrderHint[product.Id] = db.ModelOrderHint.Count;
            run.InsertedCount++;
            if (link is null)
            {
                link = new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ProductId = product.Id, ExternalId = externalProductId, LastImportedPayloadHash = remoteHash, SyncStatus = "SYNCED", Version = 1 };
                db.MarketplaceProductLinks.Add(link);
                run.InsertedCount++;
            }
        }
        else if (link is null && observeOnly)
        {
            link = new MarketplaceProductLink
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ConnectionId = connectionId,
                ProductId = product.Id,
                ExternalId = externalProductId,
                LastImportedPayloadHash = remoteHash,
                SyncStatus = "SYNCED",
                Version = 1
            };
            db.MarketplaceProductLinks.Add(link);
            run.InsertedCount++;
        }
        (upsert.Product, upsert.Link, upsert.IsNewProduct) = (product, link, isNewProduct);
        return null;
    }

    private async Task ReadVariantLinkCoverage(CatalogUpsert upsert, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId, snapshot) = (upsert.TenantId, upsert.ConnectionId, upsert.Snapshot);
        var product = upsert.Product!;
        var expectedVariantExternalIds = snapshot.Variants
            .Select(variant => Short(variant.ExternalVariantId, 256))
            .Where(externalId => !string.IsNullOrWhiteSpace(externalId))
            .Select(MarketplaceVariantLinkCoverage.Normalize)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var linkedVariantExternalIds = expectedVariantExternalIds.Length == 0
            ? []
            : await (from variantLink in db.MarketplaceVariantLinks.AsNoTracking()
                     join variant in db.ProductVariants.AsNoTracking()
                         on new { variantLink.TenantId, variantLink.VariantId }
                         equals new { variant.TenantId, VariantId = variant.Id }
                     where variantLink.TenantId == tenantId
                         && variantLink.ConnectionId == connectionId
                         && variant.ProductId == product!.Id
                         && expectedVariantExternalIds.Contains(variantLink.ExternalId.Trim().ToUpper())
                     select variantLink.ExternalId.Trim().ToUpper()).ToListAsync(cancellationToken);
        var hasCompleteVariantLinks = MarketplaceVariantLinkCoverage.IsComplete(expectedVariantExternalIds, linkedVariantExternalIds);
        upsert.HasCompleteVariantLinks = hasCompleteVariantLinks;
    }

    private async Task<bool?> SkipUnchangedListing(CatalogUpsert upsert, CancellationToken cancellationToken)
    {
        // 25-3: "Mevcut Ürün Bilgilerini Güncelle" writes the marketplace's content whether or not the listing changed: a panel edit, or
        // what an earlier plain pull left as it was while it noted the listing's new payload, is not "already applied". Only the
        // owner's tick does: Durumu Yenile and a failed model's own retry overwrite too, but only where the listing changed.
        if (upsert.OverwriteLocalChanges && run.RewriteUnchangedListings) return null;
        var (tenantId, connectionId, snapshot, categoryContext, inventoryPolicy) = (upsert.TenantId, upsert.ConnectionId, upsert.Snapshot, upsert.CategoryContext, upsert.InventoryPolicy);
        var (saveChanges, onlyNewVariants, observeOnly, preferBarcode, updatePrices) = (upsert.SaveChanges, upsert.OnlyNewVariants, upsert.ObserveOnly, upsert.PreferBarcode, upsert.UpdatePrices);
        var (updateStock, now, remoteHash, isNewProduct, link) = (upsert.UpdateStock, upsert.Now, upsert.RemoteHash, upsert.IsNewProduct, upsert.Link);
        var hasCompleteVariantLinks = upsert.HasCompleteVariantLinks;
        var product = upsert.Product!;
        // A catalog scan can revisit hundreds of products whose last imported
        // payload and local projection are already in sync. In that case the
        // inventory/media reconciliation below only repeats database reads;
        // the version marker is sufficient to prove that no local edit is
        // waiting to be preserved and that this exact remote payload was
        // already applied. Keep the legacy reconciliation path for older links
        // that do not have a trustworthy imported-product version yet.
        if (!onlyNewVariants
            && !isNewProduct
            && !updatePrices
            && !updateStock
            && link is not null
            && string.Equals(link.LastImportedPayloadHash, remoteHash, StringComparison.OrdinalIgnoreCase)
            && link.LastImportedProductVersion == product!.Version
            && string.Equals(link.SyncStatus, "SYNCED", StringComparison.OrdinalIgnoreCase)
            && hasCompleteVariantLinks)
        {
            await RepairMissingCatalogOptionAssignments(tenantId, connectionId, product.Id, snapshot, categoryContext, cancellationToken);
            if (saveChanges)
                await db.SaveChangesAsync(cancellationToken);
            run.SkippedCount++;
            return observeOnly;
        }

        if (!onlyNewVariants && !isNewProduct && link is not null && hasCompleteVariantLinks && string.Equals(link.LastImportedPayloadHash, remoteHash, StringComparison.OrdinalIgnoreCase) && await CatalogSnapshotAlreadyApplied(tenantId, product.Id, snapshot, cancellationToken))
        {
            // Repair missing option values/assignments even when the product payload
            // itself was already imported and no longer needs a full upsert.
            await RepairMissingCatalogOptionAssignments(tenantId, connectionId, product.Id, snapshot, categoryContext, cancellationToken);
            // A previous import may have stored the remote observation while
            // leaving the untouched local projection at zero. Reconcile that
            // legacy state even when the payload itself has not changed.
            await SyncCatalogInventoryForPreservedProduct(tenantId, connectionId, product, snapshot, inventoryPolicy, now, cancellationToken, observeOnly, preferBarcode, updatePrices, updateStock);
            if (saveChanges)
                await db.SaveChangesAsync(cancellationToken);
            run.SkippedCount++;
            // A Shopify read-only observation is still a successful match even
            // when the local product hash is unchanged. The local catalog is
            // intentionally preserved, but progress must report the linked
            // product as processed rather than silently skipped.
            return observeOnly;
        }
        return null;
    }

    private async Task ApplyProductContent(CatalogUpsert upsert, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId, snapshot, categoryContext, onlyNewVariants) = (upsert.TenantId, upsert.ConnectionId, upsert.Snapshot, upsert.CategoryContext, upsert.OnlyNewVariants);
        var (observeOnly, updateExistingProducts, overwriteLocalChanges, isHepsiburada) = (upsert.ObserveOnly, upsert.UpdateExistingProducts, upsert.OverwriteLocalChanges, upsert.IsHepsiburada);
        var (brandMappedByExternalId, now, externalProductId, addOnly) = (upsert.BrandMappedByExternalId, upsert.Now, upsert.ExternalProductId, upsert.AddOnly);
        var (brandPlatformName, mappedBrandId, isNewProduct, link) = (upsert.BrandPlatformName, upsert.MappedBrandId, upsert.IsNewProduct, upsert.Link);
        var product = upsert.Product!;
        // KATALOG-14 D5 step C: an existing card compares the listing's values with its model's (what every reader sees); the
        // description and category are given to the card's model (the card stores none), which an import never moves (ModelMirror).
        var shownCard = isNewProduct ? null : (await EffectiveCatalog.CardsAsync(db, tenantId, [product.Id], cancellationToken)).GetValueOrDefault(product.Id);
        var preserveDueToLocalChanges = link is not null && (!overwriteLocalChanges && ProductImportMergePolicy.PreserveLocalChanges(product.Version, link.LastImportedProductVersion, link.DirtyFieldsJson) || observeOnly && !isNewProduct);
        var preserveDueToImportOption = link is not null && !updateExistingProducts && !isNewProduct;
        var preserveLocal = preserveDueToLocalChanges || preserveDueToImportOption;
        if (!onlyNewVariants && !preserveLocal)
        {
            // A title or description the listing does not carry is unknown, not empty: the panel's stays.
            if (isNewProduct || !string.IsNullOrWhiteSpace(snapshot.Title)) product.Title = ProductTitle(snapshot.Title, externalProductId);
            if ((isNewProduct || snapshot.Description is not null) && (shownCard is null || shownCard.Description != (snapshot.Description ?? ""))) db.GiveModelDescription(product, snapshot.Description ?? "");
            // The panel product's own status is the user's (report item 19): the import never activates or archives
            // it. What the marketplace says about the listing stays on its links (SaleState) and offers.
            product.UpdatedAt = now;
            product.BumpVersion();
            run.UpdatedCount++;
        }
        else if (preserveLocal)
        {
            run.SkippedCount++;
            if (isHepsiburada)
                await RepairHepsiburadaVariantLinks(tenantId, connectionId, product, snapshot, cancellationToken);
        }

        // K13: a mapped panel category the user switched off or split into sub-categories cannot take
        // products, the same rule UpsertCatalogCategory applies; the product stays without a category and
        // the mapping is reported once per category.
        // An observe-only read (Pazarama, PttAVM, N11, Hepsiburada) gives a product it opens the panel category its
        // marketplace category is mapped to (the import made that mapping), as it gives it the brand; an existing
        // product's category is never touched (preserved above).
        var category = ObservedProductCategory(observeOnly, addOnly, isNewProduct, categoryContext?.LocalCategory)
            ?? (observeOnly || addOnly ? null : categoryContext?.LocalCategory ?? await UpsertCatalogCategory(tenantId, snapshot.CategoryName, cancellationToken));
        if (category is { } mappedCategory && categoryContext is not null && (!mappedCategory.IsActive || !mappedCategory.IsLeaf))
        {
            await RecordIssue(tenantId, $"category-mapping-unusable:{connectionId:D}:{mappedCategory.Id:D}", "CATEGORY_MAPPING_UNUSABLE", $"Pazaryeri kategorisinin eşlendiği \"{Short(mappedCategory.Name, 120)}\" kategorisi {(mappedCategory.IsActive ? "alt kategorilere bölünmüş" : "kapalı")}; ürünler kategorisiz çekildi. Eşleştirmeyi etkin bir yaprak kategoriye çevirin.", cancellationToken);
            category = null;
        }
        if (!preserveLocal && !onlyNewVariants)
        {
            // An observe-only read writes only a product it opens (an existing one is preserved above), so its brand
            // is mapped here, for that product alone.
            if (observeOnly && isNewProduct)
                mappedBrandId = await ImportBrandId(tenantId, connectionId, snapshot, brandPlatformName, brandMappedByExternalId, create: true, cancellationToken);
            product.BrandId = ImportedBrandRule.NextProductBrand(isNewProduct, product.BrandId, mappedBrandId);
            if (shownCard is null || shownCard.CategoryId != category?.Id) db.GiveModelCategory(product, category?.Id);
        }
        (upsert.PreserveDueToLocalChanges, upsert.PreserveLocal) = (preserveDueToLocalChanges, preserveLocal);
    }

    private async Task<bool?> UpsertListingVariants(CatalogUpsert upsert, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId, snapshot, categoryContext, inventoryPolicy) = (upsert.TenantId, upsert.ConnectionId, upsert.Snapshot, upsert.CategoryContext, upsert.InventoryPolicy);
        var (saveChanges, onlyNewVariants, observeOnly, preferBarcode) = (upsert.SaveChanges, upsert.OnlyNewVariants, upsert.ObserveOnly, upsert.PreferBarcode);
        var (onlyExistingVariants, updatePrices, updateStock, onlyAddExternalVariantIds) = (upsert.OnlyExistingVariants, upsert.UpdatePrices, upsert.UpdateStock, upsert.OnlyAddExternalVariantIds);
        var (now, externalProductId, addOnly, isNewProduct) = (upsert.Now, upsert.ExternalProductId, upsert.AddOnly, upsert.IsNewProduct);
        var product = upsert.Product!;
        var importedNewVariantCount = 0;
        if (!onlyNewVariants)
            await NormalizeLegacyWebColorOptions(tenantId, product.Id, cancellationToken);
        var existingVariantExternalIds = onlyNewVariants
            ? (await db.MarketplaceVariantLinks.AsNoTracking()
                    .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId)
                    .Select(x => x.ExternalId)
                    .ToListAsync(cancellationToken))
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;
        var importedVariants = new List<ProductVariant>(snapshot.Variants.Count);
        foreach (var (remote, sortOrder) in snapshot.Variants.Select((remote, index) => (remote, index)))
        {
            var externalVariantId = Short(remote.ExternalVariantId, 256);
            if (onlyNewVariants && existingVariantExternalIds!.Contains(externalVariantId))
                continue;
            // A variant the panel holds under another code (stock code or barcode, no link yet) is not new: it is
            // neither linked nor rewritten here ("Ürün Eşleme" links it).
            if (addOnly && onlyAddExternalVariantIds is not null && !onlyAddExternalVariantIds.Contains(externalVariantId))
                continue;
            var importedVariant = await UpsertCatalogVariant(tenantId, connectionId, product, remote, sortOrder, categoryContext, inventoryPolicy, now, cancellationToken, observeOnly, preferBarcode, onlyExistingVariants, updatePrices, updateStock);
            if (importedVariant is not null)
            {
                importedVariants.Add(importedVariant);
                if (onlyNewVariants) importedNewVariantCount++;
                existingVariantExternalIds?.Add(externalVariantId);
            }
        }
        await FlushPanelRepricesAsync(tenantId, connectionId, now, cancellationToken);
        // The new sizes a plain pull reported on this card are in the panel now.
        if (!observeOnly && !isNewProduct && importedVariants.Any(variant => db.Entry(variant).State == EntityState.Added))
            await ResolveIssue(tenantId, $"product-new-sizes:{connectionId:D}:{Short(externalProductId, 200)}", cancellationToken);
        // Whatever the import options, a product is never opened without a variant of its own: when every variant
        // turned out to be another panel product's, the new product, its link and options are dropped again.
        if (isNewProduct && importedVariants.Count == 0)
        {
            DropNewCatalogProduct(db, product);
            run.InsertedCount = Math.Max(0, run.InsertedCount - 2);
            run.SkippedCount++;
            var noVariantKey = $"product-sync-no-variant:{connectionId}:{Short(externalProductId, 200)}";
            // A listing whose every variant is tied to a panel variant is in the panel already: nothing to open, nothing wrong.
            if (await EveryVariantIsTied(tenantId, connectionId, snapshot, cancellationToken))
                await ResolveIssue(tenantId, noVariantKey, cancellationToken);
            else await RecordIssue(tenantId, noVariantKey, "PRODUCT_VARIANT_CONFLICT", Short($"Pazar yeri ürünü panelde açılmadı: varyantlarının hiçbiri eklenemedi (stok kodları başka panel ürünlerinde) ({snapshot.Title})", 1000), cancellationToken);
            if (saveChanges)
                await db.SaveChangesAsync(cancellationToken);
            return false;
        }
        // "Ekli Olmayan Ürünler" brings what the panel lacks and never rewrites a card's own fields: the attributes
        // common to the new sizes alone are not the card's. An observe-only read (n11, Pazarama, Hepsiburada, PTT AVM) writes no
        // attribute of an existing card, so it settles none either: only the card it opened takes the listing's shared ones.
        if (categoryContext is not null && importedVariants.Count > 0 && !onlyNewVariants && (!observeOnly || isNewProduct))
            await PromoteCommonImportedAttributes(tenantId, product, importedVariants, categoryContext, cancellationToken);

        if (!onlyNewVariants)
        {
            var productImageUrls = CatalogImageIdentity.DistinctUrls(
                snapshot.ImageUrls.Concat(snapshot.Variants.SelectMany(variant => variant.ImageUrls ?? [])));
            // A listing read without images says nothing about them: the panel's gallery stays.
            if (productImageUrls.Count > 0 || isNewProduct)
                await UpsertCatalogMedia(tenantId, product, null, productImageUrls, product.Title, cancellationToken);
        }
        upsert.ImportedNewVariantCount = importedNewVariantCount;
        return null;
    }

    private async Task<bool> EveryVariantIsTied(Guid tenantId, Guid connectionId, RemoteCatalogProduct snapshot, CancellationToken cancellationToken)
    {
        var ids = snapshot.Variants.Select(variant => Short(variant.ExternalVariantId, 256)).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToArray();
        return ids.Length > 0 && await db.MarketplaceVariantLinks.AsNoTracking()
            .CountAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && ids.Contains(x.ExternalId), cancellationToken) == ids.Length;
    }

    private async Task KeepPreservedListing(CatalogUpsert upsert, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId, snapshot, inventoryPolicy, observeOnly) = (upsert.TenantId, upsert.ConnectionId, upsert.Snapshot, upsert.InventoryPolicy, upsert.ObserveOnly);
        var (preferBarcode, updateExistingProducts, updatePrices, updateStock, now) = (upsert.PreferBarcode, upsert.UpdateExistingProducts, upsert.UpdatePrices, upsert.UpdateStock, upsert.Now);
        var externalProductId = upsert.ExternalProductId;
        var product = upsert.Product!;
        // Local product edits must not block stock observations. Match
        // existing variants without touching their local content/options,
        // then apply the inventory part of the remote snapshot. Trendyol
        // media is a separate remote projection, so a manual product edit
        // must not leave an older Shopify gallery in place.
        await SyncCatalogInventoryForPreservedProduct(tenantId, connectionId, product, snapshot, inventoryPolicy, now, cancellationToken, observeOnly, preferBarcode, updatePrices, updateStock, syncMedia: !observeOnly && updateExistingProducts);
        // A plain pull keeps the card whole, a size Trendyol added since included (the owner's rule, 12 Nov 2026: only
        // "Ekli Olmayan Ürünler" or "Mevcut Ürün Bilgilerini Güncelle" add it). The owner is told it is there.
        if (!observeOnly)
        {
            var unadded = (await RemoteVariantsMissingFromPanel(tenantId, connectionId, snapshot, cancellationToken)).Count;
            var issueKey = $"product-new-sizes:{connectionId:D}:{Short(externalProductId, 200)}";
            if (unadded > 0)
            {
                run.ProductUnaddedSizeCount = unadded;
                run.UnaddedSizeCount += unadded;
                await RecordIssue(tenantId, issueKey, "PRODUCT_NEW_SIZES_NOT_IMPORTED", Short($"{product.Title}: Trendyol'da panelde olmayan {UnaddedSizesNote(unadded)}", 1000), cancellationToken);
            }
            else
                await ResolveIssue(tenantId, issueKey, cancellationToken);
        }
        if (!observeOnly && updateExistingProducts && snapshot.ImageUrls.Count > 0)
        {
            var productImageUrls = CatalogImageIdentity.DistinctUrls(snapshot.ImageUrls);
            await UpsertCatalogMedia(tenantId, product, null, productImageUrls, product.Title, cancellationToken);
        }
    }

    private async Task StampProductLink(CatalogUpsert upsert, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId, saveChanges, onlyNewVariants, now) = (upsert.TenantId, upsert.ConnectionId, upsert.SaveChanges, upsert.OnlyNewVariants, upsert.Now);
        var (externalProductId, remoteHash, link, preserveLocal) = (upsert.ExternalProductId, upsert.RemoteHash, upsert.Link, upsert.PreserveLocal);
        var preserveDueToLocalChanges = upsert.PreserveDueToLocalChanges;
        var product = upsert.Product!;
        link ??= await db.MarketplaceProductLinks.SingleAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ExternalId == externalProductId, cancellationToken);
        link.LastImportedPayloadHash = remoteHash;
        link.LastImportedAt = now;
        if (preserveDueToLocalChanges && !onlyNewVariants)
        {
            link.SyncStatus = "LOCAL_CHANGES_PENDING";
            link.DirtyFieldsJson ??= "[\"product\"]";
        }
        else if (!preserveLocal)
        {
            link.LastImportedProductVersion = product.Version;
            link.SyncStatus = "SYNCED";
            link.DirtyFieldsJson = null;
            link.LastError = null;
        }
        link.BumpVersion();
        if (saveChanges)
            await db.SaveChangesAsync(cancellationToken);
    }

    // Takes back a product this import added and has not saved yet, with every row added for it (its link, options,
    // media). Shared rows the import may have added beside it (a category, a brand another row uses) stay; a brand added
    // for this product alone (an observe-only read opens a brand only for a product it opens) goes with it.
    // The mapped panel category an observe-only read gives a product it opens; null otherwise (an existing product, a
    // plain or add-only read, which choose their category themselves, or no mapped category).
    internal static Category? ObservedProductCategory(bool observeOnly, bool addOnly, bool isNewProduct, Category? mapped) =>
        observeOnly && !addOnly && isNewProduct ? mapped : null;

    internal static void DropNewCatalogProduct(AppDbContext db, Product product)
    {
        var brandId = product.BrandId;
        foreach (var entry in db.ChangeTracker.Entries().Where(entry => entry.State == EntityState.Added).ToList())
        {
            if (ReferenceEquals(entry.Entity, product)
                || entry.Metadata.FindProperty("ProductId") is { } productIdProperty && entry.Property(productIdProperty.Name).CurrentValue is Guid owner && owner == product.Id)
                entry.State = EntityState.Detached;
        }
        if (brandId is not { } id) return;
        var brand = db.ChangeTracker.Entries<Brand>().FirstOrDefault(entry => entry.State == EntityState.Added && entry.Entity.Id == id);
        if (brand is null) return;
        var usedElsewhere = db.ChangeTracker.Entries().Any(entry => entry.State != EntityState.Detached && !ReferenceEquals(entry.Entity, brand.Entity)
            && entry.Metadata.FindProperty("BrandId") is { } brandProperty && entry.Property(brandProperty.Name).CurrentValue is Guid used && used == id);
        if (usedElsewhere) return;
        // The mapping the import wrote for the brand it opened goes with it.
        foreach (var mapping in db.ChangeTracker.Entries<BrandMapping>().Where(entry => entry.State == EntityState.Added && entry.Entity.LocalId == id).ToList())
            mapping.State = EntityState.Detached;
        brand.State = EntityState.Detached;
    }

    // The panel products a listing's variants already belong to: by this connection's variant link, then the stock
    // code, then the barcode. At most two, which is enough to tell one owner from a conflict.
    private async Task<List<Guid>> CatalogProductsOwningVariants(Guid tenantId, Guid connectionId, RemoteCatalogProduct snapshot, CancellationToken cancellationToken)
    {
        var externalIds = snapshot.Variants.Select(variant => Short(variant.ExternalVariantId, 256)).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToArray();
        var owners = externalIds.Length == 0 ? [] : await (from variantLink in db.MarketplaceVariantLinks.AsNoTracking()
                                                           join variant in db.ProductVariants.AsNoTracking()
                                                               on new { variantLink.TenantId, variantLink.VariantId }
                                                               equals new { variant.TenantId, VariantId = variant.Id }
                                                           where variantLink.TenantId == tenantId && variantLink.ConnectionId == connectionId && externalIds.Contains(variantLink.ExternalId)
                                                           select variant.ProductId).Distinct().OrderBy(id => id).Take(2).ToListAsync(cancellationToken);
        if (owners.Count > 0) return owners;
        var skuKeys = snapshot.Variants.SelectMany(variant => CatalogLookupKeys(string.IsNullOrWhiteSpace(variant.Sku) ? variant.Barcode ?? variant.ExternalVariantId : variant.Sku)).Where(key => key.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        if (skuKeys.Length > 0)
            owners = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && skuKeys.Contains(x.SkuNormalized)).Select(x => x.ProductId).Distinct().OrderBy(id => id).Take(2).ToListAsync(cancellationToken);
        if (owners.Count > 0) return owners;
        var barcodeKeys = snapshot.Variants.SelectMany(variant => CatalogLookupKeys(variant.Barcode)).Where(key => key.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        return barcodeKeys.Length == 0 ? [] : await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && x.BarcodeNormalized != null && barcodeKeys.Contains(x.BarcodeNormalized)).Select(x => x.ProductId).Distinct().OrderBy(id => id).Take(2).ToListAsync(cancellationToken);
    }

    // Returns the panel variants it matched (by link, then stock code, then barcode inside the card).
    private async Task<List<Guid>> SyncCatalogInventoryForPreservedProduct(
        Guid tenantId,
        Guid connectionId,
        Product product,
        RemoteCatalogProduct snapshot,
        ConnectionInventoryPolicy? inventoryPolicy,
        DateTimeOffset now,
        CancellationToken cancellationToken,
        bool observeOnly = false,
        bool preferBarcode = false,
        bool updatePrices = false, bool updateStock = false,
        bool syncMedia = false)
    {
        var matched = new List<Guid>();
        var variants = await db.ProductVariants
            .Where(x => x.TenantId == tenantId && x.ProductId == product.Id)
            .ToListAsync(cancellationToken);
        if (variants.Count == 0) return matched;

        var externalIds = snapshot.Variants
            .Select(x => Short(x.ExternalVariantId, 256))
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var links = externalIds.Length == 0
            ? new List<MarketplaceVariantLink>()
            : await db.MarketplaceVariantLinks
                .AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && externalIds.Contains(x.ExternalId))
                .ToListAsync(cancellationToken);

        foreach (var remote in snapshot.Variants)
        {
            var externalId = Short(remote.ExternalVariantId, 256);
            var linkedVariantId = links.FirstOrDefault(x => string.Equals(x.ExternalId, externalId, StringComparison.Ordinal))?.VariantId;
            var sku = Short(string.IsNullOrWhiteSpace(remote.Sku) ? remote.Barcode ?? remote.ExternalVariantId : remote.Sku, 160);
            var skuNormalized = NormalizeCatalogKey(sku, 160);
            var barcodeNormalized = NormalizeCatalogKey(remote.Barcode, 160);
            var variant = linkedVariantId is Guid variantId
                ? variants.FirstOrDefault(x => x.Id == variantId)
                : null;
            // Tied to another card's variant: its stock and price are that variant's, never those of the one a code names here.
            if (variant is null && observeOnly && linkedVariantId is Guid tiedId)
                variant = await db.ProductVariants.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == tiedId, cancellationToken);
            if (preferBarcode)
            {
                if (!string.IsNullOrWhiteSpace(barcodeNormalized))
                    variant ??= variants.FirstOrDefault(x => CatalogKeyNormalizer.SameKey(x.BarcodeNormalized, barcodeNormalized));
            }
            else
            {
                variant ??= variants.FirstOrDefault(x => CatalogKeyNormalizer.SameKey(x.SkuNormalized, skuNormalized));
                if (variant is null && !string.IsNullOrWhiteSpace(barcodeNormalized))
                    variant = variants.FirstOrDefault(x => CatalogKeyNormalizer.SameKey(x.BarcodeNormalized, barcodeNormalized));
            }
            if (variant is null) continue;

            matched.Add(variant.Id);
            await UpsertCatalogOfferAndInventory(tenantId, connectionId, variant, remote, inventoryPolicy, now, cancellationToken, updateOffer: updatePrices, observeOnly: observeOnly, updateStock: updateStock, forceStockUpdate: updateStock, updatePanelPrice: updatePrices);
            if (syncMedia && remote.ImageUrls is not null)
                await UpsertCatalogMedia(tenantId, product, variant.Id, remote.ImageUrls, $"{product.Title} · {OptionSignature(remote.Options)}", cancellationToken);
        }
        await FlushPanelRepricesAsync(tenantId, connectionId, now, cancellationToken);
        return matched;
    }

    // The focused price/stock path (ProductImportScanPolicy.FocusedPriceStock): the listing finds its panel card the way
    // UpsertCatalogProduct finds it (the product link, else the card owning its variants by link, stock code, barcode;
    // a link to a card without variants gives way to that owner too), and every variant its panel variant the way the
    // preserved-card path does (SyncCatalogInventoryForPreservedProduct: link, stock code, barcode). Only the ticked
    // prices (sale and list, with their price history) and stock (through the ledger) are written, by the same
    // UpsertCatalogOfferAndInventory; the listing's sale state was recorded when its page was read (MarkVariantLinksSeen).
    // No category context, attribute, reference, picture, content, desi, brand, category, link or local-change mark
    // changes. A size the panel lacks is not added: it is reported (PRODUCT_NEW_SIZES_NOT_IMPORTED), as a plain pull does.
    private async Task<FocusedPriceStockOutcome> ApplyFocusedPriceStock(Guid tenantId, Guid connectionId, RemoteCatalogProduct snapshot, ConnectionInventoryPolicy? inventoryPolicy, bool updatePrices, bool updateStock, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var externalProductId = Short(snapshot.ExternalProductId, 256);
        var productId = await db.MarketplaceProductLinks.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ExternalId == externalProductId)
            .Select(x => (Guid?)x.ProductId)
            .SingleOrDefaultAsync(cancellationToken);
        var product = productId is { } linkedId
            ? await db.Products.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == linkedId, cancellationToken)
            : null;
        if (product is null || !await db.ProductVariants.AnyAsync(x => x.TenantId == tenantId && x.ProductId == product.Id, cancellationToken))
        {
            var owners = await CatalogProductsOwningVariants(tenantId, connectionId, snapshot, cancellationToken);
            if (owners.Count > 1)
            {
                await RecordIssue(tenantId, $"product-sync-variant-owner-conflict:{connectionId}:{Short(externalProductId, 200)}", "PRODUCT_VARIANT_CONFLICT", Short($"Pazar yeri ürününün varyantları panelde birden fazla ürüne ait; yeni ürün açılmadı, mevcut kayıtlar korundu ({snapshot.Title})", 1000), cancellationToken);
                return FocusedPriceStockOutcome.Conflict;
            }
            product = owners.Count == 1 ? await db.Products.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == owners[0], cancellationToken) : null;
        }
        if (product is null) return FocusedPriceStockOutcome.NotInPanel;

        var pricesBefore = run.PriceChangedVariantIds.Count;
        var stockBefore = run.StockChangedVariantIds.Count;
        var matched = await SyncCatalogInventoryForPreservedProduct(tenantId, connectionId, product, snapshot, inventoryPolicy, now, cancellationToken, updatePrices: updatePrices, updateStock: updateStock);
        run.UnchangedVariantCount += matched.Distinct().Count(id => !run.PriceChangedVariantIds.Contains(id) && !run.StockChangedVariantIds.Contains(id));

        var unadded = (await RemoteVariantsMissingFromPanel(tenantId, connectionId, snapshot, cancellationToken)).Count;
        var issueKey = $"product-new-sizes:{connectionId:D}:{Short(externalProductId, 200)}";
        if (unadded > 0)
        {
            run.ProductUnaddedSizeCount = unadded;
            run.UnaddedSizeCount += unadded;
            await RecordIssue(tenantId, issueKey, "PRODUCT_NEW_SIZES_NOT_IMPORTED", Short($"{product.Title}: Trendyol'da panelde olmayan {UnaddedSizesNote(unadded)}", 1000), cancellationToken);
        }
        else
            await ResolveIssue(tenantId, issueKey, cancellationToken);
        return run.PriceChangedVariantIds.Count > pricesBefore || run.StockChangedVariantIds.Count > stockBefore
            ? FocusedPriceStockOutcome.Changed
            : FocusedPriceStockOutcome.Unchanged;
    }

    private async Task<bool> CatalogSnapshotAlreadyApplied(Guid tenantId, Guid productId, RemoteCatalogProduct snapshot, CancellationToken cancellationToken)
    {
        var product = await EffectiveCatalog.Products(db).SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == productId, cancellationToken);
        if (product is null || !string.Equals(product.Title, ProductTitle(snapshot.Title, snapshot.ExternalProductId), StringComparison.Ordinal) || !string.Equals(product.Description, snapshot.Description ?? "", StringComparison.Ordinal)) return false;
        var variantCount = await db.ProductVariants.AsNoTracking().CountAsync(x => x.TenantId == tenantId && x.ProductId == productId, cancellationToken);
        if (variantCount < snapshot.Variants.Count) return false;
        // A gallery the user manages is not compared with the remote one; the import leaves it as it is.
        if (await MediaIsUserManagedAsync(tenantId, productId, null, cancellationToken)) return true;

        var expectedUrls = CatalogImageIdentity.DistinctUrls(snapshot.ImageUrls);
        var mediaRows = await (from media in db.ProductMedia.AsNoTracking()
                               join asset in db.FileAssets.AsNoTracking()
                                   on new { media.TenantId, media.FileAssetId } equals new { asset.TenantId, FileAssetId = asset.Id }
                               where media.TenantId == tenantId
                                   && media.ProductId == productId
                                   && media.VariantId == null
                                   && media.Status == "ACTIVE"
                                   && asset.Status == "ACTIVE"
                                   && asset.ArchivedAt == null
                                   && (asset.Classification == "PRODUCT_MEDIA_URL" || asset.Classification == "PRODUCT_MEDIA")
                               orderby media.SortOrder
                               select new { media.FileAssetId, asset.Classification, asset.RelativePath }).ToListAsync(cancellationToken);
        var actualUrls = mediaRows
            .Select(row => row.Classification == "PRODUCT_MEDIA_URL"
                ? row.RelativePath
                : $"/api/v1/files/product-media/{row.FileAssetId:D}/content")
            .ToList();
        return actualUrls.SequenceEqual(expectedUrls, StringComparer.OrdinalIgnoreCase);
    }

    // The panel brand a product import gives the listing's brand (owner decision 12 Nov 2026), the way EnsureMappedCategory
    // settles its category, from what the listing carries alone (no marketplace call):
    //   1. the brand mapping on this connection for the listing's brand id (re-verified when it was not VERIFIED);
    //   2. else the panel brand the name names (PanelBrandByName, the rule the file imports share too), mapped now;
    //   3. else a new panel brand under the listing's name, mapped now (VERIFIED, Source IMPORT).
    // A mapping is written only where the marketplace has a brand list and the listing carries the brand's id
    // (byExternalId: Trendyol brand.id). Hepsiburada, n11, Pazarama, PTT AVM and Shopify listings carry a brand name only
    // (or a vendor with no list behind it), so for them the brand is matched by name in the panel and no mapping is made.
    // A panel brand the user switched off is opened again only when the user ticked "Mevcut Ürün Bilgilerini Güncelle" for this pull (owner,
    // 24 Dec 2026: "Ürün bilgilerini güncelle diye çektiysem marka da gelmeli"), else it stays closed; two panel brands mapped to one marketplace brand are the user's
    // to settle; both leave the product without a brand and list the brand on the mapping page (BRAND_MAPPING_MISSING).
    // With create false (sizes added to a linked card) only an existing mapping is read and nothing is written.
    private async Task<Guid?> ImportBrandId(Guid tenantId, Guid connectionId, RemoteCatalogProduct snapshot, string platformName, bool byExternalId, bool create, CancellationToken cancellationToken)
    {
        var externalId = byExternalId && !string.IsNullOrWhiteSpace(snapshot.BrandExternalId) ? Short(snapshot.BrandExternalId, 256) : null;
        var brandName = Short(snapshot.BrandName, 160);
        var now = timeProvider.GetUtcNow();
        Task Unusable(string reason) => externalId is null
            ? Task.CompletedTask
            : RecordIssue(tenantId, ImportedBrandRule.IssueKey(connectionId, externalId), ImportedBrandRule.IssueCode, Short(ImportedBrandRule.UnusableSummary(platformName, externalId, snapshot.BrandName, reason), 1000), cancellationToken);

        if (externalId is not null)
        {
            var mappings = db.BrandMappings.Local
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ScopeExternalId == "" && x.ExternalId == externalId && db.Entry(x).State == EntityState.Added)
                .ToList();
            mappings.AddRange(await db.BrandMappings
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ScopeExternalId == "" && x.ExternalId == externalId)
                .ToListAsync(cancellationToken));
            if (mappings.Count > 0)
            {
                var localIds = mappings.Select(x => x.LocalId).Distinct().ToArray();
                if (create && run.RewriteUnchangedListings && localIds.Length == 1 && await PanelBrandByName.ReopenAsync(db, tenantId, localIds[0], now, cancellationToken))
                    await ResolveIssue(tenantId, ImportedBrandRule.IssueKey(connectionId, externalId), cancellationToken);
                var activeIds = db.Brands.Local.Where(x => x.TenantId == tenantId && localIds.Contains(x.Id) && x.IsActive).Select(x => x.Id)
                    .Concat(await db.Brands.AsNoTracking().Where(x => x.TenantId == tenantId && localIds.Contains(x.Id) && x.IsActive).Select(x => x.Id).ToListAsync(cancellationToken))
                    .Distinct().ToArray();
                if (ImportedBrandRule.Resolve(activeIds) is { } mappedId && localIds.Length == 1)
                {
                    foreach (var stale in mappings.Where(x => create && x.Status != "VERIFIED"))
                    {
                        stale.Status = "VERIFIED";
                        stale.VerifiedAt = now;
                        stale.BumpVersion();
                    }
                    return mappedId;
                }
                if (create) await Unusable(localIds.Length > 1 ? "birden fazla panel markasına eşli" : "eşlendiği panel markası kapalı");
                return null;
            }
        }
        if (!create) return null;

        // By name: the rule every import shares (PanelBrandByName).
        var byName = await new PanelBrandByName(db, tenantId).FindOrCreateAsync(brandName, now, cancellationToken, reopenClosed: run.RewriteUnchangedListings);
        if (byName.SwitchedOff is { } switchedOff)
        {
            await Unusable($"aynı adlı panel markası «{Short(switchedOff.Name, 120)}» kapalı");
            return null;
        }
        if (byName.Brand is not { } brand) return null;
        if (externalId is null) return brand.Id;

        // A panel brand maps to one marketplace brand per connection (unique index): one already mapped to another id
        // keeps its mapping; the product still takes it by name and the brand is listed for the user to check.
        var brandId = brand.Id;
        var alreadyMapped = db.BrandMappings.Local.Any(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ScopeExternalId == "" && x.LocalId == brandId && db.Entry(x).State != EntityState.Deleted)
            || await db.BrandMappings.AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ScopeExternalId == "" && x.LocalId == brandId, cancellationToken);
        if (alreadyMapped)
        {
            await Unusable($"aynı adlı panel markası «{Short(brand.Name, 120)}» bu bağlantıda başka bir markaya eşli; ürünler bu panel markasıyla çekildi, eşleme yazılmadı");
            return brandId;
        }
        var brandSnapshotId = await db.ReferenceSnapshots.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == "BRANDS" && x.ScopeExternalId == "" && x.IsCurrent)
            .Select(x => (Guid?)x.Id)
            .FirstOrDefaultAsync(cancellationToken);
        db.BrandMappings.Add(new BrandMapping { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, SnapshotId = brandSnapshotId ?? Guid.Empty, LocalId = brandId, ScopeExternalId = "", ExternalId = externalId, Status = "VERIFIED", VerifiedAt = now, Source = MappingSources.Import, Version = 1 });
        await ResolveIssue(tenantId, ImportedBrandRule.IssueKey(connectionId, externalId), cancellationToken);
        return brandId;
    }
}
