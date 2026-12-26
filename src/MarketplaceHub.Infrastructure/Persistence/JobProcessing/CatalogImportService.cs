using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using CategoryAttributeContext = MarketplaceHub.Infrastructure.Persistence.CatalogAttributeService.CategoryAttributeContext;
using LocalCategoryAttribute = MarketplaceHub.Infrastructure.Persistence.CatalogAttributeService.LocalCategoryAttribute;

namespace MarketplaceHub.Infrastructure.Persistence;

// ISLEYICI-9 stage 3d step 2 (16 Nov 2026): the catalog import, moved out of the job processor as it was: the product
// sync (SyncProducts with its model, variant, option, offer and link upserts and its retries), the catalog structure
// import, and the product and variant link writes. It works for one run of one job (run) on the job's AppDbContext,
// with the run's catalog attribute service, variant link bookkeeping and order ingestion (for the platform code and the
// catalog stock source); the processor's methods of the same names call into it. Product pulls only read the
// marketplace; brands and categories are mapped by the user, never looked up by name.
internal sealed partial class CatalogImportService(
    AppDbContext db,
    IssueRecorder issues,
    SyncCursorStore cursors,
    IProductPort products,
    TimeProvider timeProvider,
    ILogger? logger,
    CatalogAttributeService catalogAttributes,
    VariantLinkBookkeeping variantLinks,
    OrderIngestionService orderIngestion,
    JobRunContext run)
{
    public JobRunContext Run => run;

    private enum FocusedPriceStockOutcome { NotInPanel, Conflict, Unchanged, Changed }

    // What the moved code used from the processor: the same classes and helpers the processor calls.
    private Task RecordIssue(Guid tenantId, string key, string code, string summary, CancellationToken cancellationToken)
    {
        // The owner's own try on one product is answered on the screen (ModelMatchRun), never in Sorunlar.
        if (run.Match is not null) return Task.CompletedTask;
        foreach (var open in openListingIssueKeys.Values) if (ListingIssuePrefixes.Any(prefix => key.StartsWith(prefix, StringComparison.Ordinal))) open[key] = summary;
        return issues.RecordAsync(tenantId, key, code, summary, timeProvider.GetUtcNow(), cancellationToken);
    }

    private Task ResolveIssue(Guid tenantId, string key, CancellationToken cancellationToken) =>
        issues.ResolveAsync(tenantId, key, timeProvider.GetUtcNow(), cancellationToken);

    // Y5 review (23 Nov 2026): a per-listing check that finds its warning's condition gone resolves the warning under the
    // writer's own key. The open keys of those checks are read once per connection (a run reads thousands of listings and
    // holds a few hundred open warnings), so a listing without one costs no query. A key missing from the set is left as
    // it is (it stays open until a later run), never resolved by guess.
    private static readonly string[] ListingIssuePrefixes = ["product-sync-barcode-conflict:", "product-mapping-unmatched:"];
    private readonly Dictionary<Guid, Dictionary<string, string>> openListingIssueKeys = [];

    private async Task ResolveOpenListingIssue(Guid tenantId, Guid connectionId, string key, CancellationToken cancellationToken)
    {
        var open = await OpenListingIssues(tenantId, connectionId, cancellationToken);
        if (!open.ContainsKey(key)) return;
        if (await issues.ResolveIfOpenAsync(tenantId, key, timeProvider, cancellationToken)) open.Remove(key);
    }

    // The code clash one listing reported, by the name its warning carries: the key holds the listing's first code, which the seller
    // may have changed since (the very fix), and may be another listing's too.
    private async Task ResolveListingConflicts(Guid tenantId, Guid connectionId, string conflictListing, CancellationToken cancellationToken)
    {
        var open = await OpenListingIssues(tenantId, connectionId, cancellationToken);
        var named = open.Where(x => x.Key.StartsWith(ListingIssuePrefixes[0], StringComparison.Ordinal) && x.Value.Contains(conflictListing, StringComparison.Ordinal)).Select(x => x.Key).ToList();
        foreach (var key in named)
            if (await issues.ResolveIfOpenAsync(tenantId, key, timeProvider, cancellationToken, issue => issue.Summary.Contains(conflictListing, StringComparison.Ordinal))) open.Remove(key);
    }

    private async Task<Dictionary<string, string>> OpenListingIssues(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        if (!openListingIssueKeys.TryGetValue(connectionId, out var open))
        {
            var conflicts = $"{ListingIssuePrefixes[0]}{connectionId}:";
            var unmatched = $"{ListingIssuePrefixes[1]}{connectionId}:";
            open = (await db.OperationalIssues.AsNoTracking()
                    .Where(x => x.TenantId == tenantId && x.Status != IssueStatus.Resolved && (x.DedupeKey.StartsWith(conflicts) || x.DedupeKey.StartsWith(unmatched)))
                    .Select(x => new { x.DedupeKey, x.Summary })
                    .ToListAsync(cancellationToken))
                .ToDictionary(x => x.DedupeKey, x => x.Summary, StringComparer.Ordinal);
            openListingIssueKeys[connectionId] = open;
        }
        return open;
    }

    private Task<SyncCursor> Cursor(Guid tenantId, Guid connectionId, string resource, CancellationToken cancellationToken) =>
        cursors.GetAsync(tenantId, connectionId, resource, cancellationToken);

    private AdapterContext Context(Guid tenantId, Guid connectionId, string correlationId, string idempotency) => new(tenantId, connectionId, correlationId, idempotency, timeProvider.GetUtcNow().AddMinutes(2));

    private void TrackRequest() => run.TrackRequest();

    private void TrackResultFailure(AdapterError? error) => run.TrackResultFailure(error);

    private static string Hash(string value) => TextValues.Sha256Hex(value);

    private static bool ReadBoolean(string payloadJson, string propertyName) => JobPayloadReader.Boolean(payloadJson, propertyName);

    private static bool ReadBooleanOrDefault(string payloadJson, string propertyName, bool fallback) => JobPayloadReader.BooleanOrDefault(payloadJson, propertyName, fallback);

    private static string? ReadText(string payloadJson, string propertyName) => JobPayloadReader.Text(payloadJson, propertyName);

    private Task<string?> ConnectionPlatformCode(Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        orderIngestion.ConnectionPlatformCode(tenantId, connectionId, cancellationToken);

    private static StockLedgerSource CatalogStockSource(string movementType, Guid connectionId, string eventId, DateTimeOffset occurredAt, DateTimeOffset now) =>
        OrderIngestionService.CatalogStockSource(movementType, connectionId, eventId, occurredAt, now);

    // The catalog attribute machinery and the variant link bookkeeping, by the names the moved code calls them (the
    // option-key and catalog-key helpers are in the moved ProductImportOptions part).
    private Task<ReferenceSnapshot?> EnsureReferenceSnapshot(Guid tenantId, Guid connectionId, string resourceType, string? parentExternalId, string correlationId, CancellationToken cancellationToken) =>
        catalogAttributes.EnsureReferenceSnapshot(tenantId, connectionId, resourceType, parentExternalId, correlationId, cancellationToken);

    private Task EnsureObservedVariantAttributeValues(Guid tenantId, CategoryAttributeContext categoryContext, RemoteCatalogProduct snapshot, CancellationToken cancellationToken) =>
        catalogAttributes.EnsureObservedVariantAttributeValues(tenantId, categoryContext, snapshot, cancellationToken);

    private Task<LocalCategoryAttribute> EnsureMappedAttribute(Guid tenantId, Guid connectionId, Category category, ReferenceItem remoteCategory, ReferenceSnapshot attributeSnapshot, ReferenceItem remoteAttribute, IReadOnlyList<ReferenceItem> values, IDictionary<string, AttributeDefinition> importedAttributeLibrary, CancellationToken cancellationToken, string codePrefix = "TRD") =>
        catalogAttributes.EnsureMappedAttribute(tenantId, connectionId, category, remoteCategory, attributeSnapshot, remoteAttribute, values, importedAttributeLibrary, cancellationToken, codePrefix);

    private Task EnsureExactWebColorValueMappings(Guid tenantId, Guid connectionId, CategoryAttributeContext categoryContext, CancellationToken cancellationToken) =>
        catalogAttributes.EnsureExactWebColorValueMappings(tenantId, connectionId, categoryContext, cancellationToken);

    private Task UpsertProductAttributeAssignments(Guid tenantId, Guid connectionId, Product product, ProductVariant variant, IReadOnlyDictionary<string, string> options, CategoryAttributeContext categoryContext, CancellationToken cancellationToken) =>
        catalogAttributes.UpsertProductAttributeAssignments(tenantId, connectionId, product, variant, options, categoryContext, cancellationToken);

    private Task PromoteCommonImportedAttributes(Guid tenantId, Product product, IReadOnlyList<ProductVariant> importedVariants, CategoryAttributeContext categoryContext, CancellationToken cancellationToken) =>
        catalogAttributes.PromoteCommonImportedAttributes(tenantId, product, importedVariants, categoryContext, cancellationToken);

    private Task<AttributeValue?> ResolveMappedAttributeValue(Guid tenantId, Guid connectionId, CategoryAttributeContext categoryContext, LocalCategoryAttribute mapped, ReferenceItem? remoteValue, string remoteValueText, CancellationToken cancellationToken, bool removed = false) =>
        catalogAttributes.ResolveMappedAttributeValue(tenantId, connectionId, categoryContext, mapped, remoteValue, remoteValueText, cancellationToken, removed);

    private Task<bool> ExternalIdTaken(Guid tenantId, Guid connectionId, string externalId, Guid? exceptLinkId, CancellationToken cancellationToken) =>
        variantLinks.ExternalIdTaken(tenantId, connectionId, externalId, exceptLinkId, cancellationToken);

    private Task MarkVariantLinksSeen(Guid tenantId, Guid connectionId, IReadOnlyList<RemoteCatalogProduct> page, CancellationToken cancellationToken, bool heal = true, DateTimeOffset? fetchedAt = null) =>
        variantLinks.MarkVariantLinksSeen(tenantId, connectionId, page, cancellationToken, heal, fetchedAt);

    private Task MarkMissingVariantLinks(Guid tenantId, Guid connectionId, string platformCode, DateTimeOffset scanStartedAt, CancellationToken cancellationToken) =>
        variantLinks.MarkMissingVariantLinks(tenantId, connectionId, platformCode, scanStartedAt, cancellationToken);

    private static (string? State, string? Reason) PttAvmModelSaleState(RemoteCatalogProduct product) => ListingVerificationService.PttAvmModelSaleState(product);

    // A product the catalog read pulled: its model code (or the marketplace's product id), its first barcode and how many
    // variants came with it, and every variant's barcode (search and Excel). A failed batch marks each of its products with the error.
    private void RecordProductRead(RemoteCatalogProduct snapshot, string outcome, string? reason)
    {
        if (!run.ReadRecordingEnabled || run.ReadRecordingKind != "PRODUCT") return;
        run.ReadRecorder.Add("PRODUCT", ProductReadRecord(snapshot, outcome, reason));
    }

    internal static JobReadRecord ProductReadRecord(RemoteCatalogProduct snapshot, string outcome, string? reason)
    {
        var reference = string.IsNullOrWhiteSpace(snapshot.ProductMainId) ? snapshot.ExternalProductId : snapshot.ProductMainId!;
        var barcodes = snapshot.Variants.Select(x => x.Barcode?.Trim()).OfType<string>().Where(x => x.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        var barcode = barcodes.FirstOrDefault();
        var secondary = barcode is null ? null : snapshot.Variants.Count > 1 ? $"{barcode} +{snapshot.Variants.Count - 1}" : barcode;
        return new JobReadRecord(reference, secondary, $"{snapshot.Variants.Count} varyant", outcome, reason, barcodes.Count > 1 ? barcodes : null);
    }

    // An offer the import seeded from PTT AVM already holds PTT AVM's price and stock: it is marked as sent, so the
    // first price/stock send carries only what changed in the panel instead of the whole catalog.
    private async Task MarkPttAvmOfferInSyncAsync(Guid tenantId, ChannelOffer offer, RemoteCatalogVariant remote, decimal salePrice, decimal listPrice, CancellationToken cancellationToken)
    {
        var changed = false;
        if (offer.LastPriceHash is null && offer.PriceVersion == 1 && offer.SalePrice == salePrice && offer.ListPrice == listPrice)
        {
            offer.LastPriceHash = Adapters.PttAvm.PttAvmPriceInventoryRules.PriceHash(
                Adapters.PttAvm.PttAvmPriceInventoryRules.Price(PriceInventoryComposer.OutboundSalePrice(offer)), Adapters.PttAvm.PttAvmPriceInventoryRules.VatRate(offer.VatRate), offer.PriceVersion);
            changed = true;
        }
        if (offer.LastStockProjectionVersion is null && remote.StockQuantity is { } remoteStock)
        {
            var inventory = await db.InventoryItems.AsNoTracking().FirstOrDefaultAsync(x => x.TenantId == tenantId && x.VariantId == offer.VariantId && x.LocationCode == "MAIN", cancellationToken);
            if (inventory is not null && Adapters.PttAvm.PttAvmPriceInventoryRules.Quantity(inventory.Available - offer.SafetyStock) == Adapters.PttAvm.PttAvmPriceInventoryRules.Quantity(remoteStock))
            {
                offer.LastStockProjectionVersion = inventory.ProjectionVersion;
                changed = true;
            }
        }
        if (changed && db.Entry(offer).State != EntityState.Added) offer.BumpVersion();
    }

    // Counts only: the internal stage (page number, "referanslar hazırlanıyor", model groups) is not shown to the user.
    // Grouped with dots (1.018), whatever culture the container runs in.
    internal static string TrCount(int value) => value.ToString("N0", System.Globalization.CultureInfo.InvariantCulture).Replace(',', '.');

    internal static string UnaddedSizesNote(int count) =>
        $"{count} yeni beden var; eklemek için Yeni Ürünleri Çek ya da Mevcut Ürün Bilgilerini Güncelle ile çekin.";

    private static ProductReadFilter ProductImportFilter(DateTimeOffset? modifiedAfter, string? lookup, bool includePendingApproval)
    {
        var value = lookup?.Trim();
        if (string.IsNullOrWhiteSpace(value)) return new(modifiedAfter, IncludePendingApproval: includePendingApproval);
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            const string marker = "-p-";
            var markerIndex = uri.AbsolutePath.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (markerIndex >= 0)
            {
                var contentId = uri.AbsolutePath[(markerIndex + marker.Length)..].Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(contentId)) return new(null, ContentId: contentId, ProductUrl: value, IncludePendingApproval: includePendingApproval);
            }
            return new(null, ProductMainId: value, ProductUrl: value, IncludePendingApproval: includePendingApproval);
        }
        return new(null, ProductMainId: value, IncludePendingApproval: includePendingApproval);
    }
}
