using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// What the PTT AVM mapping of one run did, or in a preview would do, per product: the job's summary line and its log line.
internal sealed class PttAvmMappingTally
{
    internal sealed record Row(string Model, int Linked, int AlreadyLinked, int NotListed, int Unclear, int NoPanelVariant, int Draft = 0, int Paused = 0);

    // "Yalnız Eşleme Özeti": the run reads PTT AVM and writes no link, offer or warning.
    public bool Preview { get; set; }
    // The run reads PTT AVM: a link a catalog import makes keeps PTT AVM's own names too (OwnNames).
    public bool ReadsPttAvm { get; set; }
    // The barcodes PTT AVM lists more than once in the catalog this run read.
    public IReadOnlySet<string> RepeatedBarcodes { get; set; } = new HashSet<string>();
    // By PTT AVM product, so a model read again after a save conflict counts once.
    public Dictionary<string, Row> Products { get; } = new(StringComparer.OrdinalIgnoreCase);

    // At most 256 characters (IntegrationJob.ProgressLabel).
    public string Label() =>
        $"Eşleme özeti (hiçbir şey değişmedi), Bağlanacak: {Count(row => row.Linked)} seçenek ({Models()} model), Zaten bağlı: {Count(row => row.AlreadyLinked)}, "
        + $"PttAVM'de yok: {Count(row => row.NotListed)}, Belirsiz: {Count(row => row.Unclear)}, Taslak: {Count(row => row.Draft)}, Panelde yok: {Count(row => row.NoPanelVariant)}, "
        + $"PttAVM'de kapalı ve panelde teklifi yok: {Count(row => row.Paused)} (kendiliğinden gönderilmez)";

    public void Log(ILogger? logger, Guid connectionId)
    {
        if (Products.Count == 0) return;
        logger?.LogInformation("PTT AVM mapping {Mode}. ConnectionId: {ConnectionId}, Linked: {Linked}, Models: {Models}, AlreadyLinked: {AlreadyLinked}, "
            + "NotListed: {NotListed}, Unclear: {Unclear}, Draft: {Draft}, NoPanelVariant: {NoPanelVariant}, Paused: {Paused}, ModelCodes: {ModelCodes}",
            Preview ? "preview" : "run", connectionId, Products.Values.Sum(row => row.Linked), Products.Values.Count(row => row.Linked > 0), Products.Values.Sum(row => row.AlreadyLinked),
            Products.Values.Sum(row => row.NotListed), Products.Values.Sum(row => row.Unclear), Products.Values.Sum(row => row.Draft), Products.Values.Sum(row => row.NoPanelVariant), Products.Values.Sum(row => row.Paused),
            string.Join(", ", Products.Values.Where(row => row.Linked > 0).Select(row => $"{row.Model} ({row.Linked})")));
    }

    public string? OwnNames(RemoteCatalogVariant row, ProductVariant variant) => ReadsPttAvm ? PttAvmVariantMatch.OwnSignature(row.Options, variant.OptionSignature) : null;

    private string Count(Func<Row, int> of) => CatalogImportService.TrCount(Products.Values.Sum(of));
    private string Models() => CatalogImportService.TrCount(Products.Values.Count(row => row.Linked > 0));
}

// Ürün Eşleme on PTT AVM: links the panel's variants to the variants PTT AVM lists (PttAvmVariantMatch says which) and opens
// the offers of new links; it never writes a panel product. PTT AVM keeps a product by its barcode, which is also its seller
// stock code: the model code for a product with variants, the product's own code for one without. A healthy existing link
// stays as it is, listed or not; the first price and stock of a new link go with the panel's usual sends. A variant whose
// product card is a draft is never linked: the owner keeps it off the marketplaces on purpose, so it is counted, not warned of.
internal sealed class PttAvmProductMapping(
    AppDbContext db,
    TimeProvider timeProvider,
    JobRunContext run,
    Func<string, string, string, CancellationToken, Task> recordIssue,
    Func<string, CancellationToken, Task> resolveIssue,
    Func<Guid, RemoteCatalogVariant, PttAvmProductMapping.NewLink?, CancellationToken, Task> seedOffer,
    Action<string, string?> recordRead)
{
    // What a new link gives its offer. FamilyStatus: the status of the model's other offers on the connection (one of them sent is
    // enough), so a product read closed for sale still gets the price and stock PTT AVM takes for it, and a model the panel keeps
    // unsent stays so. Null: the model has no other offer there, and the read decides.
    internal sealed record NewLink(string? FamilyStatus);

    // The panel model a PTT AVM product stands for. Compliant: PTT AVM keeps it by the model code, as the panel's rule wants.
    private sealed record PanelModel(List<ProductVariant> Variants, bool Compliant);

    // One variant's verdict with the link it has; Link: a new link is made for it. Draft: it would be
    // looked at for a link, but its product card is a draft.
    private sealed record Step(PttAvmVariantMatch.Verdict Verdict, MarketplaceVariantLink? Own, bool Link, string? Reason, bool Draft = false);

    public async Task<bool> MapAsync(Guid tenantId, Guid connectionId, RemoteCatalogProduct snapshot, bool reportUnmatched, CancellationToken cancellationToken)
    {
        var externalProductId = CatalogImportService.Short(snapshot.ExternalProductId, 256);
        var productCode = snapshot.ProductMainId?.Trim() ?? "";
        var rows = snapshot.Variants.Where(variant => !string.IsNullOrWhiteSpace(variant.ExternalVariantId)).ToList();
        if (externalProductId.Length == 0 || CatalogKeyNormalizer.Key(productCode).Length == 0 || rows.Count == 0) return false;
        var report = reportUnmatched && !run.PttAvmMapping.Preview;
        var holders = await HoldersAsync(tenantId, rows.Select(row => row.Barcode), cancellationToken);
        var byCode = await HoldersAsync(tenantId, [productCode], cancellationToken);
        if (await PanelModelAsync(tenantId, productCode, rows, byCode, holders, cancellationToken) is not { } model)
        {
            var reason = byCode.Count > 1
                ? $"PttAVM ürün kodu {productCode} panelde {byCode.Count} varyantın kodu; hangisi olduğu seçilemedi ({snapshot.Title})."
                : $"PttAVM ürün kodu {productCode} panelde yok: aynı model kodu veya stok kodu bulunamadı ({snapshot.Title}).";
            if (report) await recordIssue($"product-mapping-unmatched:{connectionId}:ptt:{externalProductId}", "PRODUCT_MAPPING_UNMATCHED", CatalogImportService.Short(reason, 1000), cancellationToken);
            run.PttAvmMapping.Products[externalProductId] = new(productCode, 0, 0, 0, 0, rows.Count);
            run.Match?.Leave([.. byCode, .. holders], byCode.Count > 1 ? $"PttAVM ürün kodu {productCode} panelde birden çok varyantın kodu" : $"PttAVM ürün kodu {productCode} panelde tek bir modele uymuyor");
            recordRead(JobReadOutcomes.Skipped, reason);
            return false;
        }
        if (report) await resolveIssue($"product-mapping-unmatched:{connectionId}:ptt:{externalProductId}", cancellationToken);
        if (!model.Compliant && report)
            await recordIssue($"pttavm-product-code:{connectionId}:{externalProductId}", "PTTAVM_PRODUCT_CODE_NOT_MODEL",
                CatalogImportService.Short($"PttAVM'de varyantlı ürünün barkodu/satıcı stok kodu {productCode}, panel model kodu {model.Variants[0].ModelCode}. "
                    + $"Kurala göre PttAVM'de model koduna çevirin ({snapshot.Title}).", 1000), cancellationToken);

        var links = await LinksAsync(tenantId, connectionId, model.Variants, cancellationToken);
        var linkedOptions = model.Variants.Where(variant => links.Any(link => link.VariantId == variant.Id))
            .ToDictionary(variant => variant.Id, variant => links.First(link => link.VariantId == variant.Id).ExternalOptionSignature ?? variant.OptionSignature);
        var match = PttAvmVariantMatch.Decide(rows, model.Variants, holders, run.PttAvmMapping.RepeatedBarcodes, linkedOptions);
        var drafts = await DraftVariantsAsync(tenantId, [.. model.Variants.Concat(match.Outside.Select(verdict => verdict.Variant)).Where(variant => !links.Any(link => link.VariantId == variant.Id))], cancellationToken);
        var steps = match.Verdicts.Select(verdict => Plan(verdict, links, drafts)).ToList();
        if (run.Match is { } asked) steps = OfOneModel(asked, steps, match.Outside);
        var offers = steps.Any(step => step.Link) ? await OfferStatusesAsync(tenantId, connectionId, model.Variants, cancellationToken) : [];
        var newLink = new NewLink(FamilyStatus(offers, steps));
        // A new link of a product closed on PTT AVM whose model has no offer there: its offer opens paused, so nothing sends it.
        var paused = steps.Where(step => step.Link && (newLink.FamilyStatus ?? offers.GetValueOrDefault(step.Verdict.Variant.Id) ?? (step.Verdict.Row!.Archived ? "INACTIVE" : "ACTIVE")) == "INACTIVE").ToList();
        Tally(externalProductId, productCode, match, steps, newLink.FamilyStatus is null ? paused : []);
        if (run.PttAvmMapping.Preview) return steps.Any(step => step.Link || step.Own is not null);

        var matched = 0;
        var refusedNames = RefusedNames(steps, linkedOptions);
        foreach (var step in steps) if (await ApplyAsync(tenantId, connectionId, snapshot, step, newLink, refusedNames.Contains(step.Verdict.Variant.Id), report, cancellationToken)) matched++;
        if (report)
            foreach (var outside in match.Outside.Where(verdict => !drafts.Contains(verdict.Variant.Id) && !links.Any(link => link.VariantId == verdict.Variant.Id)))
                await recordIssue(UnmatchedKey(connectionId, outside.Variant.Id), "PRODUCT_MAPPING_UNMATCHED", Unmatched(outside.Variant, outside.Reason, productCode, snapshot.Title), cancellationToken);
        if (matched == 0) return false;
        await LinkProductAsync(tenantId, connectionId, externalProductId, productCode, snapshot.Title, [.. model.Variants.Where(variant => !drafts.Contains(variant.Id))], report, cancellationToken);
        return true;
    }

    // The active panel variants that hold one of the codes as their barcode or stock code.
    private async Task<List<ProductVariant>> HoldersAsync(Guid tenantId, IEnumerable<string?> codes, CancellationToken cancellationToken)
    {
        var keys = CatalogKeyNormalizer.LookupKeys(codes);
        if (keys.Length == 0) return [];
        return await db.ProductVariants.AsNoTracking()
            .Where(variant => variant.TenantId == tenantId && variant.Status != ProductStatus.Archived
                && ((variant.SkuNormalized != null && keys.Contains(variant.SkuNormalized)) || (variant.BarcodeNormalized != null && keys.Contains(variant.BarcodeNormalized))))
            .ToListAsync(cancellationToken);
    }

    // The model whose code is the product's barcode; else the model of the one variant whose own code it is (a product kept on
    // PTT AVM under one variant's code); else the one model that holds the barcodes PTT AVM lists under the product.
    private async Task<PanelModel?> PanelModelAsync(Guid tenantId, string productCode, List<RemoteCatalogVariant> rows, List<ProductVariant> byCode, List<ProductVariant> holders, CancellationToken cancellationToken)
    {
        var byModel = await ModelVariantsAsync(tenantId, productCode, cancellationToken);
        if (byModel.Count > 0) return new(byModel, true);
        var withoutVariants = rows.Count == 1 && string.IsNullOrWhiteSpace(rows[0].ModelCode);
        if (byCode.Count == 1 && (withoutVariants || string.IsNullOrWhiteSpace(byCode[0].ModelCode))) return new(byCode, true);
        if (byCode.Count > 1) return null;
        var models = (byCode.Count == 1 ? byCode : holders).Select(variant => variant.ModelCode?.Trim()).Distinct(StringComparer.Ordinal).ToList();
        return models is [{ Length: > 0 } modelCode] ? new(await ModelVariantsAsync(tenantId, modelCode, cancellationToken), false) : null;
    }

    private Task<List<ProductVariant>> ModelVariantsAsync(Guid tenantId, string modelCode, CancellationToken cancellationToken) =>
        db.ProductVariants.AsNoTracking()
            .Where(variant => variant.TenantId == tenantId && variant.Status != ProductStatus.Archived && variant.ModelCode != null && variant.ModelCode == modelCode)
            .OrderBy(variant => variant.SortOrder).ThenBy(variant => variant.Id)
            .ToListAsync(cancellationToken);

    // Of the variants without a link, those whose product card is a draft.
    private async Task<HashSet<Guid>> DraftVariantsAsync(Guid tenantId, List<ProductVariant> unlinked, CancellationToken cancellationToken)
    {
        if (unlinked.Count == 0) return [];
        var cards = unlinked.Select(variant => variant.ProductId).Distinct().ToArray();
        var drafts = await db.Products.AsNoTracking().Where(card => card.TenantId == tenantId && cards.Contains(card.Id) && card.Status == ProductStatus.Draft).Select(card => card.Id).ToListAsync(cancellationToken);
        return unlinked.Where(variant => drafts.Contains(variant.ProductId)).Select(variant => variant.Id).ToHashSet();
    }

    private Task<Dictionary<Guid, string>> OfferStatusesAsync(Guid tenantId, Guid connectionId, List<ProductVariant> variants, CancellationToken cancellationToken)
    {
        var ids = variants.Select(variant => variant.Id).ToArray();
        return db.ChannelOffers.AsNoTracking().Where(offer => offer.TenantId == tenantId && offer.ConnectionId == connectionId && ids.Contains(offer.VariantId))
            .ToDictionaryAsync(offer => offer.VariantId, offer => offer.Status, cancellationToken);
    }

    private static string? FamilyStatus(Dictionary<Guid, string> offers, List<Step> steps)
    {
        var statuses = steps.Where(step => !step.Link).Select(step => offers.GetValueOrDefault(step.Verdict.Variant.Id)).ToList();
        return statuses.Contains("ACTIVE") ? "ACTIVE" : statuses.Contains("INACTIVE") ? "INACTIVE" : null;
    }

    private Task<List<MarketplaceVariantLink>> LinksAsync(Guid tenantId, Guid connectionId, List<ProductVariant> variants, CancellationToken cancellationToken)
    {
        var ids = variants.Select(variant => variant.Id).ToArray();
        var codes = variants.Select(VariantCode).OfType<string>().ToArray();
        var links = db.MarketplaceVariantLinks.Where(link => link.TenantId == tenantId && link.ConnectionId == connectionId && (ids.Contains(link.VariantId) || codes.Contains(link.ExternalId)));
        return (run.PttAvmMapping.Preview ? links.AsNoTracking() : links).ToListAsync(cancellationToken);
    }

    // The linked variants whose own name PTT AVM's list changed to another variant's name (WithoutNameClashes looks at new links only).
    private static IReadOnlySet<Guid> RefusedNames(List<Step> steps, Dictionary<Guid, string> linkedOptions)
    {
        static string Listed(Step step) => step.Verdict.OwnOptions ?? step.Verdict.Variant.OptionSignature;
        var renames = steps.Where(step => step.Own?.ExternalOptionSignature is not null && step.Verdict.Outcome == PttAvmVariantMatch.Outcome.Linkable && !PttAvmVariantMatch.SameName(Listed(step), step.Own.ExternalOptionSignature))
            .ToDictionary(step => step.Verdict.Variant.Id, Listed);
        if (renames.Count == 0) return renames.Keys.ToHashSet();
        var sentAs = steps.Where(step => step.Link).Select(step => KeyValuePair.Create(step.Verdict.Variant.Id, Listed(step))).Concat(linkedOptions).ToDictionary();
        return PttAvmVariantMatch.RefusedRenames(sentAs, renames);
    }

    private static Step Plan(PttAvmVariantMatch.Verdict verdict, List<MarketplaceVariantLink> links, HashSet<Guid> drafts)
    {
        var own = links.FirstOrDefault(link => link.VariantId == verdict.Variant.Id);
        if (own is null && drafts.Contains(verdict.Variant.Id)) return new(verdict, null, false, "ürün kartı Taslak", Draft: true);
        if (own is not null || verdict.Outcome != PttAvmVariantMatch.Outcome.Linkable) return new(verdict, own, false, verdict.Reason);
        if (VariantCode(verdict.Variant) is not { } code) return new(verdict, null, false, "panel varyantının stok kodu ve barkodu yok");
        return links.Any(link => string.Equals(link.ExternalId, code, StringComparison.OrdinalIgnoreCase))
            ? new(verdict, null, false, $"PttAVM kodu {code} başka bir panel varyantına bağlı")
            : new(verdict, null, true, null);
    }

    private void Tally(string externalProductId, string productCode, PttAvmVariantMatch.Result match, List<Step> steps, List<Step> paused)
    {
        var linked = steps.Where(step => step.Link).ToList();
        var drafts = steps.Where(step => step.Draft).ToList();
        var left = steps.Where(step => !step.Link && !step.Draft && step.Own is null).ToList();
        var notListed = left.Where(step => step.Verdict.Outcome == PttAvmVariantMatch.Outcome.NotListed).ToList();
        var unclear = left.Except(notListed).ToList();
        run.PttAvmMapping.Products[externalProductId] = new(productCode, linked.Count, steps.Count(step => step.Own is not null), notListed.Count, unclear.Count + match.Outside.Count, match.NoPanelVariant, drafts.Count, paused.Count);
        static string Named(Step step) =>
            step.Verdict.OwnOptions is { } names ? $"{step.Verdict.Variant.Sku} (PttAVM'de {names.Replace(" | ", ", ", StringComparison.Ordinal)})" : step.Verdict.Variant.Sku;
        static string Skus(IEnumerable<Step> of) => string.Join(", ", of.Select(Named));
        var parts = new List<string>();
        if (linked.Count > 0) parts.Add($"{(run.PttAvmMapping.Preview ? "Bağlanacak" : "Bağlandı")} ({linked.Count}): {Skus(linked)}");
        if (paused.Count > 0) parts.Add($"Ürün PttAVM'de kapalı ve modelin teklifi yok, kendiliğinden gönderilmez ({paused.Count}): {Skus(paused)}");
        if (unclear.Count > 0) parts.Add($"Belirsiz, bağlanmaz ({unclear.Count}): {string.Join(", ", unclear.Select(step => $"{step.Verdict.Variant.Sku}: {step.Reason}"))}");
        if (drafts.Count > 0) parts.Add($"Taslak ürün, bağlanmaz ({drafts.Count}): {Skus(drafts)}");
        if (match.Outside.Count > 0) parts.Add($"Başka modelde ({match.Outside.Count}): {string.Join(", ", match.Outside.Select(verdict => verdict.Variant.Sku))}");
        if (notListed.Count > 0) parts.Add($"PttAVM'de yok, bağlanmaz ({notListed.Count}): {Skus(notListed)}");
        if (match.NoPanelVariant > 0) parts.Add($"PttAVM'deki {match.NoPanelVariant} seçeneğin barkodu panelde yok");
        recordRead(parts.Count == 0 ? JobReadOutcomes.Unchanged : linked.Count > 0 && !run.PttAvmMapping.Preview ? JobReadOutcomes.Updated : JobReadOutcomes.Skipped,
            parts.Count == 0 ? null : CatalogImportService.Short(string.Join("; ", parts), 1000));
    }

    // "Eşleştirmeyi Dene" on one product: only the variants it asked for are linked. A variant left without a link says why, except one
    // PTT AVM's list does not have; every link that exists is left out of the steps' work (ApplyAsync).
    private static List<Step> OfOneModel(ModelMatchRun asked, List<Step> steps, IReadOnlyList<PttAvmVariantMatch.Verdict> outside)
    {
        foreach (var step in steps.Where(step => step is { Own: null, Link: false } && step.Verdict.Outcome != PttAvmVariantMatch.Outcome.NotListed))
            asked.Leave([step.Verdict.Variant], step.Reason ?? "PttAVM'nin yanıtı kesin değil");
        foreach (var verdict in outside) asked.Leave([verdict.Variant], verdict.Reason ?? "PttAVM'de başka bir ürünün altında");
        return steps.Select(step => step.Link && !asked.Scope.Contains(step.Verdict.Variant.Id) ? step with { Link = false, Reason = "bu aramada sorulmadı" } : step).ToList();
    }

    // Applies one step; true when the variant is linked and PTT AVM lists it.
    private async Task<bool> ApplyAsync(Guid tenantId, Guid connectionId, RemoteCatalogProduct snapshot, Step step, NewLink newLink, bool nameTaken, bool report, CancellationToken cancellationToken)
    {
        if (run.Match is not null && !step.Link) return false;
        // Left as it is on purpose: a warning an earlier run gave closes.
        if (step.Draft)
        {
            if (report) await resolveIssue(UnmatchedKey(connectionId, step.Verdict.Variant.Id), cancellationToken);
            return false;
        }
        var (variant, own, now) = (step.Verdict.Variant, step.Own, timeProvider.GetUtcNow());
        var stale = own is not null && PttAvmVariantMapper.IsModelVariantId(own.ExternalId) && !CatalogKeyNormalizer.SameKey(own.ExternalId, VariantCode(variant));
        var listed = step.Verdict.Outcome is PttAvmVariantMatch.Outcome.Linkable or PttAvmVariantMatch.Outcome.Listed;
        // An old "MODEL/123" option id names no variant: it takes the variant's code only where a new link would be made.
        if (!step.Link && (own is null || !listed || stale && step.Verdict.Outcome != PttAvmVariantMatch.Outcome.Linkable))
        {
            // Of a variant PTT AVM does not sell it is removed, so price and stock are never sent for it.
            var removed = stale && step.Verdict.Outcome == PttAvmVariantMatch.Outcome.NotListed;
            if (removed) db.MarketplaceVariantLinks.Remove(own!);
            if (report && (own is null || removed))
                await recordIssue(UnmatchedKey(connectionId, variant.Id), "PRODUCT_MAPPING_UNMATCHED", Unmatched(variant, step.Reason, snapshot.ProductMainId, snapshot.Title), cancellationToken);
            return false;
        }
        if (own is null)
        {
            own = new MarketplaceVariantLink
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ConnectionId = connectionId,
                VariantId = variant.Id,
                ExternalId = VariantCode(variant)!,
                ExternalBarcode = variant.Barcode?.Trim(),
                ExternalSku = variant.Sku.Trim(),
                ExternalOptionSignature = step.Verdict.OwnOptions,
                Version = 1
            };
            // Its own row's sale state; a colour or size row stands for the model, read as MarkPttAvmModelLinksSeen does.
            var (saleState, saleReason) = PttAvmVariantMapper.IsModelVariantId(step.Verdict.Row!.ExternalVariantId)
                ? ListingVerificationService.PttAvmModelSaleState(snapshot) : (step.Verdict.Row.SaleState, step.Verdict.Row.SaleStateReason);
            ListingSaleStateReads.ApplyToNewLink(own, saleState, saleReason, now);
            db.MarketplaceVariantLinks.Add(own);
            run.InsertedCount++;
            run.Match?.Linked.Add(variant.Id);
        }
        else Refresh(own, variant, step.Verdict, nameTaken);
        // PTT AVM listed the variant: its code holds there.
        MarketplaceVariantLinkHealth.MarkSeen(own, now);
        if (report && nameTaken)
            await recordIssue(UnmatchedKey(connectionId, variant.Id), "PRODUCT_MAPPING_UNMATCHED",
                CatalogImportService.Short(NameTaken(variant, step.Verdict.OwnOptions ?? variant.OptionSignature, snapshot.ProductMainId, "bağın eski adı kaldı"), 1000), cancellationToken);
        else if (report) await resolveIssue(UnmatchedKey(connectionId, variant.Id), cancellationToken);
        // Only a certain row's stock is the variant's: another row's never marks the panel stock as already sent.
        var row = step.Verdict.Row!;
        await seedOffer(variant.Id, step.Verdict.Outcome == PttAvmVariantMatch.Outcome.Linkable ? row : row with { StockQuantity = null }, step.Link ? newLink : null, cancellationToken);
        return true;
    }

    // An existing link that already goes by one of the variant's codes keeps its address (a changed one unsends its offer).
    private static void Refresh(MarketplaceVariantLink own, ProductVariant variant, PttAvmVariantMatch.Verdict verdict, bool nameTaken)
    {
        var code = VariantCode(variant) ?? own.ExternalId;
        var externalId = CatalogKeyNormalizer.SameKey(own.ExternalId, variant.Barcode) ? own.ExternalId : code;
        // The name PTT AVM gives the variant follows PTT AVM's list only on a link that was made with one.
        var options = own.ExternalOptionSignature is not null && !nameTaken && verdict.Outcome == PttAvmVariantMatch.Outcome.Linkable ? verdict.OwnOptions : own.ExternalOptionSignature;
        if (own.ExternalId == externalId && own.ExternalBarcode == variant.Barcode?.Trim() && own.ExternalSku == variant.Sku.Trim() && own.ExternalOptionSignature == options) return;
        own.ExternalId = externalId;
        own.ExternalBarcode = variant.Barcode?.Trim();
        own.ExternalSku = variant.Sku.Trim();
        own.ExternalOptionSignature = options;
        own.BumpVersion();
    }

    // The panel may keep one model as several products (one per colour, as Trendyol lists it): the PTT AVM product links to the
    // product of the model's first variant; the others reach its barcode through the model code when price and stock are sent.
    private async Task LinkProductAsync(Guid tenantId, Guid connectionId, string externalProductId, string productCode, string title, List<ProductVariant> variants, bool report, CancellationToken cancellationToken)
    {
        var productId = variants.OrderBy(variant => variant.Sku, StringComparer.Ordinal).ThenBy(variant => variant.Id).First().ProductId;
        var now = timeProvider.GetUtcNow();
        var link = await db.MarketplaceProductLinks.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ExternalId == externalProductId, cancellationToken);
        if (link is not null && run.Match is not null) return;
        if (link is not null)
        {
            // B-10: an existing link keeps its sync state (pending panel edits, synced), as on the other marketplaces;
            // mapping only (re)names the product it points at.
            link.ExternalCode = productCode;
            link.LastImportedAt = now;
            link.BumpVersion();
            return;
        }
        if (await db.MarketplaceProductLinks.AsNoTracking().AnyAsync(existing => existing.TenantId == tenantId && existing.ConnectionId == connectionId && existing.ProductId == productId, cancellationToken))
        {
            if (report)
                await recordIssue($"pttavm-product-link:{connectionId}:{externalProductId}", "PRODUCT_MAPPING_UNMATCHED",
                    CatalogImportService.Short($"Panel ürünü başka bir PttAVM ürününe bağlı; {productCode} varyantları bağlandı, ürün bağı kurulmadı ({title}).", 1000), cancellationToken);
            return;
        }
        db.MarketplaceProductLinks.Add(new MarketplaceProductLink
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = connectionId,
            ProductId = productId,
            ExternalId = externalProductId,
            ExternalCode = productCode,
            SyncStatus = "MAPPED",
            LastImportedAt = now,
            Version = 1
        });
        run.InsertedCount++;
    }

    // The code PTT AVM keeps a panel variant by: its stock code (PTT AVM's variant stock code), else its barcode.
    private static string? VariantCode(ProductVariant variant) =>
        !string.IsNullOrWhiteSpace(variant.Sku) ? variant.Sku.Trim() : string.IsNullOrWhiteSpace(variant.Barcode) ? null : variant.Barcode.Trim();

    internal static string NameTaken(ProductVariant variant, string name, string? productCode, string result) =>
        $"PttAVM'deki adı ({name.Replace(" | ", ", ", StringComparison.Ordinal)}) bu modelin başka bir seçeneğiyle aynı; {result} ({VariantCode(variant) ?? "kodsuz"}); ürün {productCode}.";

    // Whether another variant of the model, linked on the connection or by this run, already goes under the name: PTT AVM could not
    // tell the two apart on a send.
    internal static async Task<bool> NameTakenAsync(AppDbContext db, Guid connectionId, ProductVariant variant, string name, CancellationToken cancellationToken)
    {
        var (tenantId, modelCode) = (variant.TenantId, variant.ModelCode);
        var stored = await (from link in db.MarketplaceVariantLinks.AsNoTracking()
                            join other in db.ProductVariants.AsNoTracking() on new { link.TenantId, link.VariantId } equals new { other.TenantId, VariantId = other.Id }
                            where link.TenantId == tenantId && link.ConnectionId == connectionId && other.Id != variant.Id
                                && (other.ProductId == variant.ProductId || modelCode != null && other.ModelCode == modelCode)
                            select link.ExternalOptionSignature ?? other.OptionSignature).ToListAsync(cancellationToken);
        var added = from link in db.MarketplaceVariantLinks.Local.Where(link => link.TenantId == tenantId && link.ConnectionId == connectionId && db.Entry(link).State == EntityState.Added)
                    join other in db.ProductVariants.Local on link.VariantId equals other.Id
                    where other.Id != variant.Id && (other.ProductId == variant.ProductId || modelCode != null && other.ModelCode == modelCode)
                    select link.ExternalOptionSignature ?? other.OptionSignature;
        return stored.Concat(added.ToList()).Any(other => PttAvmVariantMatch.SameName(other, name));
    }

    internal static string UnmatchedKey(Guid connectionId, Guid variantId) => $"product-mapping-unmatched:{connectionId}:{variantId:N}";

    // Starts with "PttAVM": the rule that closes the warning of a deleted variant reads it (OrphanedOperationalIssues).
    private static string Unmatched(ProductVariant variant, string? reason, string? productCode, string title) => CatalogImportService.Short(
        $"{(reason?.StartsWith("PttAVM'de bu renk/beden yok", StringComparison.Ordinal) == true ? reason : $"PttAVM eşlemesi yapılmadı: {reason}")} ({VariantCode(variant) ?? "kodsuz"}); ürün {productCode} ({title}).", 1000);

    // The summary is counted in memory and writes nothing, so a run that starts again (the worker restarted, or an attempt failed)
    // looks at every read model again instead of saying a part of them.
    internal static Task RestageAsync(AppDbContext db, Guid tenantId, Guid jobId, CancellationToken cancellationToken) =>
        db.ProductImportStagingRecords.Where(x => x.TenantId == tenantId && x.JobId == jobId && x.State != "STAGED")
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.State, "STAGED").SetProperty(x => x.FinalizedAt, (DateTimeOffset?)null).SetProperty(x => x.ErrorSummary, (string?)null), cancellationToken);

    // The barcodes the run's staged pages list more than once, read before the models are mapped: a product alone cannot tell
    // that another product lists the same barcode, and the copies within one product are merged before it is mapped.
    internal static async Task<IReadOnlySet<string>> RepeatedBarcodesAsync(AppDbContext db, Guid tenantId, Guid jobId, CancellationToken cancellationToken)
    {
        var snapshots = await db.ProductImportStagingRecords.AsNoTracking().Where(x => x.TenantId == tenantId && x.JobId == jobId).Select(x => x.SnapshotJson).ToListAsync(cancellationToken);
        return PttAvmVariantMatch.RepeatedBarcodes(snapshots.Select(json => JsonSerializer.Deserialize<RemoteCatalogProduct>(json)).OfType<RemoteCatalogProduct>());
    }
}
