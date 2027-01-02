using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// One run of Pazaryeri Karşılaştırması (MARKETPLACE_COMPARISON), started by the owner only. It reads the connection's
// catalog through the adapter read the imports and the link verification use (IProductPort.ListCatalogAsync), in slices
// that resume from the saved page, and stores per linked variant what the chosen fields say on both sides. It never writes
// to a marketplace and never writes the panel's stock, prices, links or products; of a link it records only the sale state the
// read names, where the list names one per variant (MarketplaceComparisonPolicy.RecordsSaleState). A whole-catalog read also
// opens and closes the records of listings sold with more stock than the panel holds and sends (UnsentOversellNotices).
internal sealed class MarketplaceComparisonJob(
    AppDbContext db,
    IProductPort products,
    TimeProvider timeProvider,
    JobRunContext run,
    MarketplaceComparisonRetention.Settings? retention = null,
    bool keepSameRows = false)
{
    // The run's "same" results kept beside its rows (MarketplaceComparisonSameLedger), loaded once per slice; and whether this
    // read keeps its own there instead of in rows (an hourly check's read, PRF-011).
    private MarketplaceComparisonSameLedger? same;
    private bool sameAside;

    // Adapters bring it to their own page limit (Trendyol and Pazarama 100, Shopify 5, n11 250,
    // Hepsiburada 10 or the size its read probe proved).
    internal const int PageSize = 250;
    internal const int PagesPerSlice = 25;
    internal static readonly TimeSpan SliceTime = TimeSpan.FromMinutes(4);

    internal sealed record Payload(Guid RunId);

    internal sealed record LinkCodes(Guid VariantId, string ExternalId, string? ExternalSku, string? ExternalBarcode, bool? FulfilledByMarketplace, string? HealthStatus);

    internal async Task<JobExecutionResult> RunAsync(Guid tenantId, Guid connectionId, string payloadJson, Guid? jobId, string correlationId, CancellationToken cancellationToken)
    {
        Payload? payload;
        try { payload = JsonSerializer.Deserialize<Payload>(payloadJson, new JsonSerializerOptions(JsonSerializerDefaults.Web)); }
        catch (JsonException) { payload = null; }
        var comparison = payload is null ? null : await db.MarketplaceComparisonRuns.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == payload.RunId && x.ConnectionId == connectionId, cancellationToken);
        if (comparison is null) return JobExecutionResult.Blocked("MARKETPLACE_COMPARISON_PAYLOAD_INVALID", "Karşılaştırma işi geçerli bir çalıştırmaya bağlı değil.");
        if (!MarketplaceComparisonStatuses.Open(comparison.Status))
            return JobExecutionResult.SuccessWithNote("MARKETPLACE_COMPARISON_ALREADY_DONE", $"Bu karşılaştırma zaten {MarketplaceComparisonPolicy.StatusLabel(comparison.Status).ToLowerInvariant()}.");
        var connection = await db.PlatformConnections.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.Id == connectionId, cancellationToken);
        var fields = comparison.Fields.Split(',', StringSplitOptions.RemoveEmptyEntries).Where(field => MarketplaceComparisonFields.Available(connection.PlatformCode, field)).ToList();
        if (comparison.CancelRequested) return await Finish(comparison, MarketplaceComparisonStatuses.Cancelled, null, cancellationToken);
        if (fields.Count == 0) return await Finish(comparison, MarketplaceComparisonStatuses.Failed, MarketplaceComparisonFields.UnavailableText, cancellationToken);

        var now = timeProvider.GetUtcNow().ToUniversalTime();
        comparison.Status = MarketplaceComparisonStatuses.Running;
        comparison.StartedAt ??= now;
        comparison.JobId ??= jobId;
        comparison.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        same = await MarketplaceComparisonSameLedger.LoadAsync(db, tenantId, comparison.Id, cancellationToken);
        sameAside = !keepSameRows && comparison.Purpose == MarketplaceComparisonPurposes.NightlyRead && comparison.ReconcileRunId is { } reconcileId
            && await db.FullStockReconcileRuns.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.Id == reconcileId && x.Cycle == FullStockReconcileCycles.Hourly, cancellationToken);

        var sliceStarted = timeProvider.GetUtcNow();
        var slicePages = 0;
        // Every page already read (a run that stopped after its last page, before closing): straight to the end.
        var pagesDone = comparison.PagesRead > 0 && comparison.NextCursor is null;
        while (!pagesDone)
        {
            // Durdur: asked between two pages; what was read stays in the result.
            if (await db.MarketplaceComparisonRuns.AsNoTracking().AnyAsync(x => x.Id == comparison.Id && x.CancelRequested, cancellationToken))
                return await Finish(comparison, MarketplaceComparisonStatuses.Cancelled, null, cancellationToken);
            run.TrackRequest();
            var fetchedAt = timeProvider.GetUtcNow();
            var result = await products.ListCatalogAsync(
                new AdapterContext(tenantId, connectionId, correlationId, $"comparison:{comparison.Id:N}:{comparison.NextCursor ?? "0"}", timeProvider.GetUtcNow().AddMinutes(2)),
                new(comparison.NextCursor, PageSize), new ProductReadFilter(null, InventoryLevels: connection.PlatformCode == PlatformCodes.Shopify && fields.Contains(MarketplaceComparisonFields.Stock)), cancellationToken);
            if (!result.IsSuccess)
            {
                run.TrackResultFailure(result.Error);
                // A refused sign-in does not pass by retrying: the run ends and says so. Anything else is retried by the job.
                if (result.Error!.Class == AdapterErrorClass.Authentication)
                    return await Finish(comparison, MarketplaceComparisonStatuses.Failed, $"Pazaryeri okuması reddedildi: {result.Error.SafeMessage}", cancellationToken, blocked: result.Error.Code);
                // The marketplace's limit: only the comparison pauses and goes on from its cursor after the wait. It never
                // backs the connection off (a quota result would hold the store's other work in its lock group too).
                if (result.Error.Class == AdapterErrorClass.RateLimit)
                    return JobExecutionResult.Continue($"Pazaryeri sınırı: karşılaştırma bekliyor ({TurkishNumber.Count(comparison.PagesRead)} sayfa okundu).", ComparisonThrottleWait(result.Error.RetryAfter));
                throw JobProcessingException.FromAdapter(result.Error!);
            }
            var page = result.Value!;
            foreach (var _ in page.Items) run.TrackReceived(changed: false);
            if (page.HasMore && string.IsNullOrWhiteSpace(page.NextCursor))
                throw new InvalidOperationException("Pazar yeri ürün sayfası hasMore=true ancak sonraki sayfa imleci boş döndü.");
            // Before the page is compared: a typed code whose stock code is filled here is no longer one the send leaves out.
            await VariantLinkBookkeeping.FillTypedLinkCodesAsync(db, tenantId, connectionId, connection.PlatformCode, page.Items, cancellationToken);
            var read = await RecordPage(tenantId, connection, comparison, fields, page.Items, cancellationToken);
            // A list read by position whose total moved between two pages moved under the read: a listing may be skipped.
            if (MarketplaceComparisonPolicy.ReadByPosition(connection.PlatformCode) && MarketplaceComparisonPolicy.TotalMoved(comparison.PagesRead, comparison.TotalListings, page.TotalCount))
                comparison.ListShifts++;
            // The adapter says it could not read the page whole (a product without its code, PTT AVM's variant list, a repeated
            // page): the list is incomplete, so what it does not show is unknown.
            if (page.Issues is { Count: > 0 }) comparison.ListShifts++;
            comparison.NextCursor = page.HasMore ? page.NextCursor : null;
            comparison.PagesRead++;
            comparison.ListingsRead += read;
            comparison.TotalListings = page.TotalCount ?? comparison.TotalListings;
            // A walk whose total is exact ended with another number of distinct listings: as untrusted as a list that moved.
            if (!page.HasMore && page.TotalMustMatch && comparison.ListShifts == 0 && comparison.ListingsRead != comparison.TotalListings) comparison.ListShifts++;
            comparison.BumpVersion();
            // The page's rows (and its kept "same" results) and the cursor past it are one save: a page read again after a
            // cut has left nothing behind.
            same!.Flush(db, timeProvider.GetUtcNow());
            await db.SaveChangesAsync(cancellationToken);
            // The sale state the page names goes onto the links it names, as the listing verification records it.
            if (MarketplaceComparisonPolicy.RecordsSaleState(connection.PlatformCode))
                await VariantLinkBookkeeping.RecordSaleStatesOnly(db, tenantId, connectionId, page.Items, fetchedAt, cancellationToken);
            slicePages++;
            if (!page.HasMore) break;
            if (slicePages >= PagesPerSlice || timeProvider.GetUtcNow() - sliceStarted >= SliceTime)
                return JobExecutionResult.Continue($"Pazaryeri karşılaştırması sürüyor: {TurkishNumber.Count(comparison.PagesRead)} sayfa, {TurkishNumber.Count(comparison.ListingsRead)} ilan okundu.");
        }

        var (linked, missing) = await RecordMissing(tenantId, connection, comparison, cancellationToken);
        // Before the notes: a surplus the panel sends no stock to is a "cannot be sent" record (its rows are PASSIVE_OFFER, never noted).
        // A read that found almost none of the linked variants says its result cannot be trusted (never a quiet "Missing"): it opens and closes none.
        var untrusted = MarketplaceComparisonPolicy.LowMatchWarning(linked - missing, linked);
        if (untrusted is null && comparison.Scope == MarketplaceComparisonPolicy.ScopeAll && fields.Contains(MarketplaceComparisonFields.Stock))
            await UnsentOversellNotices.ApplyAsync(db, connection, comparison, timeProvider.GetUtcNow(), cancellationToken);
        await NoteStockDifferences(tenantId, connection, comparison, cancellationToken);
        return await Finish(comparison, MarketplaceComparisonStatuses.Completed, untrusted, cancellationToken);
    }

    private async Task<JobExecutionResult> Finish(MarketplaceComparisonRun comparison, string status, string? error, CancellationToken cancellationToken, string? blocked = null)
    {
        var counts = await db.MarketplaceComparisonRows.AsNoTracking()
            .Where(x => x.TenantId == comparison.TenantId && x.RunId == comparison.Id)
            .GroupBy(x => x.Outcome).Select(group => new { Outcome = group.Key, Count = group.Count() })
            .ToDictionaryAsync(x => x.Outcome, x => x.Count, cancellationToken);
        comparison.Same = counts.GetValueOrDefault(MarketplaceComparisonOutcomes.Same) + await MarketplaceComparisonSameLedger.CountAsync(db, comparison.TenantId, comparison.Id, cancellationToken);
        comparison.Different = counts.GetValueOrDefault(MarketplaceComparisonOutcomes.Different);
        comparison.Unreadable = counts.GetValueOrDefault(MarketplaceComparisonOutcomes.Unreadable);
        comparison.Unmatched = counts.GetValueOrDefault(MarketplaceComparisonOutcomes.Unmatched);
        comparison.Skipped = counts.GetValueOrDefault(MarketplaceComparisonOutcomes.Skipped);
        comparison.PassiveOffer = counts.GetValueOrDefault(MarketplaceComparisonOutcomes.PassiveOffer);
        comparison.SecondListing = counts.GetValueOrDefault(MarketplaceComparisonOutcomes.SecondListing);
        comparison.NotApproved = counts.GetValueOrDefault(MarketplaceComparisonOutcomes.NotApproved);
        // What the marketplace lacks is known only after a complete read.
        comparison.Missing = status == MarketplaceComparisonStatuses.Completed ? counts.GetValueOrDefault(MarketplaceComparisonOutcomes.Missing) : null;
        comparison.Status = status;
        comparison.Error = error;
        comparison.NextCursor = null;
        comparison.CompletedAt = timeProvider.GetUtcNow().ToUniversalTime();
        comparison.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        // A run that ended makes the connection's history move on (MarketplaceComparisonRetention).
        await MarketplaceComparisonRetention.ApplyAsync(db, retention ?? MarketplaceComparisonRetention.Settings.Default, timeProvider.GetUtcNow(), comparison.TenantId, comparison.ConnectionId, cancellationToken);
        var summary = $"Pazaryeri karşılaştırması {MarketplaceComparisonPolicy.StatusLabel(status).ToLowerInvariant()}: {TurkishNumber.Count(comparison.ListingsRead)} ilan okundu; "
            + $"{TurkishNumber.Count(comparison.Same)} aynı, {TurkishNumber.Count(comparison.Different)} farklı, "
            + $"{TurkishNumber.Count(comparison.Unmatched)} pazaryerinde var panelde eşleşme yok, {(comparison.Missing is { } missing ? TurkishNumber.Count(missing) : "hesaplanmadı")} panelde var pazaryerinde yok, "
                + $"{TurkishNumber.Count(comparison.Skipped)} gönderimin atladığı ilanda farklı, {TurkishNumber.Count(comparison.Unreadable)} okunamadı."
            + (comparison.ListShifts > 0 ? $" Pazaryeri listesi okuma sırasında kaydı ({TurkishNumber.Count(comparison.ListShifts)} kez) ya da eksik geldi: okumada görülmeyen bağlı ilanlar \"Pazaryerinde Yok\" değil, okunamadı sayıldı." : "")
            + " Hiçbir şey gönderilmedi.";
        return blocked is not null
            ? JobExecutionResult.Blocked(blocked, error)
            : JobExecutionResult.SuccessWithNote(status == MarketplaceComparisonStatuses.Completed ? "MARKETPLACE_COMPARISON_COMPLETED" : $"MARKETPLACE_COMPARISON_{status}", summary);
    }

    // One page: each listing variant is tied to the panel variant whose link carries one of its codes (the link's own id
    // first), PTT AVM's model variants by their colour and size values; a listing tied to none or to more than one is a
    // result of its own. Returns the listing variants read.
    private async Task<int> RecordPage(Guid tenantId, PlatformConnection connection, MarketplaceComparisonRun comparison, IReadOnlyList<string> fields, IReadOnlyList<RemoteCatalogProduct> page, CancellationToken cancellationToken)
    {
        // A listing awaiting approval or rejected (IsPendingApproval) is not on sale: it is compared with nothing, but a variant
        // whose only listing it is, is named by its state ("Onay Bekliyor", "Reddedildi"), never "Pazaryerinde Yok" (scan O-4);
        // a live listing of the variant always takes its place. Chosen models (Ürünler › Pazaryeriyle Karşılaştır): only their variants get rows; listings the panel does not know
        // belong to no chosen model and are left out.
        var scope = ScopeOf(comparison);
        var listings = page.SelectMany(product => product.Variants.Select(variant => (Product: product, Variant: variant))).ToList();
        if (listings.Count == 0) return 0;
        listings = await DropListingsReadBeforeAsync(tenantId, connection, comparison, listings, cancellationToken);
        if (listings.Count == 0) return 0;
        var liveListings = listings.Count(item => !item.Product.IsPendingApproval);
        var matches = await MatchPageListingsAsync(tenantId, connection, comparison, scope, listings, cancellationToken);
        var (matched, seconds, demoted, demotedKept, _) = matches;

        if (matched.Count > 0 || seconds.Count > 0 || demoted.Count > 0 || demotedKept.Count > 0)
        {
            var (ids, variants) = await RecordFurtherListingsAsync(tenantId, comparison, scope, matches, cancellationToken);
            await RecordComparedListingsAsync(tenantId, connection, comparison, fields, matched, ids, variants, cancellationToken);
        }
        // A listing awaiting approval is not counted as read (it is not on sale).
        return liveListings;
    }

    // What a page's listings matched: the compared listing of each variant, its further listings, the earlier rows and kept
    // "same" results a better listing displaced, and the variants' compared listings of earlier pages.
    private sealed record PageMatches(
        Dictionary<Guid, (RemoteCatalogProduct Product, RemoteCatalogVariant Variant, LinkCodes? Link, int Rank)> Matched,
        List<(Guid VariantId, RemoteCatalogProduct Product, RemoteCatalogVariant Variant)> Seconds,
        List<(Guid VariantId, MarketplaceComparisonRow Row)> Demoted,
        List<(Guid VariantId, MarketplaceComparisonSameLedger.Entry Entry)> DemotedKept,
        Dictionary<Guid, (string? Code, int Rank, List<MarketplaceComparisonRow> Rows, MarketplaceComparisonSameLedger.Entry? Kept)> Primaries);

    // A listing this run already read is not read again where its code names one listing (OneListingPerCode); the first
    // read stays. Shopify pages by update time (scan D-1): a product updated during the run comes back on a later page.
    // Hepsiburada pages by offset: a listing that comes again means the list moved and one beside it may be skipped
    // (8 Dec 2026, live), which the run notes (ListShifts) so that what it did not see stays unknown.
    private async Task<List<(RemoteCatalogProduct Product, RemoteCatalogVariant Variant)>> DropListingsReadBeforeAsync(Guid tenantId, PlatformConnection connection,
        MarketplaceComparisonRun comparison, List<(RemoteCatalogProduct Product, RemoteCatalogVariant Variant)> listings, CancellationToken cancellationToken)
    {
        if (MarketplaceComparisonPolicy.OneListingPerCode(connection.PlatformCode))
        {
            var before = listings.Count;
            listings = await NotReadBeforeAsync(tenantId, comparison.Id, listings, cancellationToken);
            if (MarketplaceComparisonPolicy.ReadByPosition(connection.PlatformCode)) comparison.ListShifts += before - listings.Count;
        }
        return listings;
    }

    // Each listing tied to its panel variant; a listing the panel does not know gets its own row here.
    private async Task<PageMatches> MatchPageListingsAsync(Guid tenantId, PlatformConnection connection, MarketplaceComparisonRun comparison, Guid[]? scope,
        List<(RemoteCatalogProduct Product, RemoteCatalogVariant Variant)> listings, CancellationToken cancellationToken)
    {
        var connectionId = connection.Id;
        // One key on both sides: trimmed and upper-cased, in SQL as in memory.
        var codes = listings.SelectMany(item => Codes(item.Variant)).Distinct(StringComparer.Ordinal).ToArray();
        var links = codes.Length == 0 ? [] : await LinksByCode(db, tenantId, connectionId, codes)
            .Select(x => new LinkCodes(x.VariantId, x.ExternalId, x.ExternalSku, x.ExternalBarcode, x.FulfilledByMarketplace, x.HealthStatus))
            .ToListAsync(cancellationToken);
        var pttModels = connection.PlatformCode == PlatformCodes.PttAvm
            ? await PttModelVariantsAsync(tenantId, connectionId, listings.Select(item => item.Product), cancellationToken) : new Dictionary<string,
            IReadOnlyList<(Guid Id, string? ModelCode, string? OptionSignature)>>();
        var candidateIds = links.Select(link => link.VariantId).Concat(pttModels.Values.SelectMany(list => list.Select(item => item.Id))).Distinct().ToArray();
        // One listing per variant is compared (its "primary"); a further listing of the same variant is named beside it
        // ("İkinci İlan"). The primary is the listing the stock send writes to: the one carrying the link's code (the
        // barcode the send addresses, else the link's id); among equals one that is not archived; among equals the first
        // read. A better listing read later takes the place of one an earlier page compared.
        var earlier = await db.MarketplaceComparisonRows
            .Where(x => x.TenantId == tenantId && x.RunId == comparison.Id && x.VariantId != null && candidateIds.Contains(x.VariantId.Value) && x.Outcome != MarketplaceComparisonOutcomes.SecondListing)
            .ToListAsync(cancellationToken);
        var primaries = earlier.GroupBy(x => x.VariantId!.Value)
            .ToDictionary(group => group.Key,
                group =>
                    (Code: group.First().ExternalCode, Rank: group.First().PrimaryRank ?? 0, Rows: group.ToList(),
                        Kept: (MarketplaceComparisonSameLedger.Entry?)null));
        // An earlier page's "same" result kept beside the rows (an hourly check's read) is its variant's compared listing too.
        foreach (var candidate in candidateIds)
            if (!primaries.ContainsKey(candidate) && same!.TryGet(candidate, out var kept)) primaries[candidate] = (kept.ExternalCode, kept.Rank, [], kept);

        var matched = new Dictionary<Guid, (RemoteCatalogProduct Product, RemoteCatalogVariant Variant, LinkCodes? Link, int Rank)>();
        var seconds = new List<(Guid VariantId, RemoteCatalogProduct Product, RemoteCatalogVariant Variant)>();
        var demoted = new List<(Guid VariantId, MarketplaceComparisonRow Row)>();
        var demotedKept = new List<(Guid VariantId, MarketplaceComparisonSameLedger.Entry Entry)>();
        // A listing that only stands for its variant (rank below 0: not live, or a PTT AVM model listed by its values) is
        // never compared and never a second listing; any compared listing of the variant takes its place.
        void Consider(Guid id, RemoteCatalogProduct product, RemoteCatalogVariant variant, LinkCodes? link, int rank)
        {
            var standIn = rank < 0;
            if (matched.TryGetValue(id, out var current))
            {
                if (rank > current.Rank) { if (current.Rank >= 0) seconds.Add((id, current.Product, current.Variant)); matched[id] = (product, variant, link, rank); }
                else if (!standIn) seconds.Add((id, product, variant));
                return;
            }
            if (primaries.TryGetValue(id, out var stored))
            {
                if (rank <= stored.Rank) { if (!standIn) seconds.Add((id, product, variant)); return; }
                // An earlier page's stand-in row gives way; a compared listing not the send's becomes the second listing.
                if (stored.Rank < 0) db.MarketplaceComparisonRows.RemoveRange(stored.Rows);
                else foreach (var row in stored.Rows) demoted.Add((id, row));
                if (stored.Kept is { } keptEntry) demotedKept.Add((id, keptEntry));
                primaries.Remove(id);
            }
            matched[id] = (product, variant, link, rank);
        }
        // PTT AVM lists a model's colours and sizes as separate entries (each with its own id and no stock of its own),
        // not its variants (live, 2 Dec 2026: 1,577 such entries of 183 models). Such a product is matched as a whole, by the
        // rule its link verification uses (every value of the panel variant listed): its variants are on the marketplace,
        // but their stock and price cannot be read one by one. Never "Pazaryerinde Yok", never "Panelde Eşleşme Yok".
        var listedByValues = new HashSet<RemoteCatalogProduct>(ReferenceEqualityComparer.Instance);
        if (connection.PlatformCode == PlatformCodes.PttAvm)
            foreach (var product in listings.Select(item => item.Product).Distinct(ReferenceEqualityComparer.Instance).Cast<RemoteCatalogProduct>())
            {
                if (!ListedByValues(product) || product.ProductMainId?.Trim() is not { Length: > 0 } model || !pttModels.TryGetValue(model, out var panelVariants)) continue;
                var seen = ListingVerificationService.PttAvmModelVariantsSeen(product, panelVariants);
                if (seen.Count == 0) continue;
                listedByValues.Add(product);
                foreach (var id in seen) Consider(id, product, product.Variants[0], links.FirstOrDefault(item => item.VariantId == id), product.IsPendingApproval ? NotLiveRank : ValuesOnlyRank);
            }
        foreach (var (product, variant) in listings)
        {
            if (listedByValues.Contains(product)) continue;
            var notLive = product.IsPendingApproval;
            var (variantId, note, related) = Match(connection.PlatformCode, variant, product, links, pttModels);
            // A listing the panel does not know that is not on sale is not a result of its own.
            if (variantId is not { } id) { if (scope is null && !notLive) db.MarketplaceComparisonRows.Add(Unmatched(comparison, product, variant, note!, related)); continue; }
            var link = links.FirstOrDefault(item => item.VariantId == id);
            Consider(id, product, variant, link, notLive ? NotLiveRank : PrimaryRank(connection.PlatformCode, variant, link));
        }
        return new(matched, seconds, demoted, demotedKept, primaries);
    }

    // The scope applied to the matches; the displaced rows and kept results and the further listings recorded as second
    // listings naming the compared one. Returns the page's variant ids and the panel's side of them.
    private async Task<(Guid[] Ids, Dictionary<Guid, PanelVariant> Variants)> RecordFurtherListingsAsync(Guid tenantId, MarketplaceComparisonRun comparison, Guid[]? scope,
        PageMatches matches, CancellationToken cancellationToken)
    {
        var (matched, seconds, demoted, demotedKept, primaries) = matches;
        var ids = matched.Keys.Concat(seconds.Select(item => item.VariantId)).Concat(demoted.Select(item => item.VariantId)).Concat(demotedKept.Select(item => item.VariantId)).Distinct().ToArray();
        var variants = await PanelVariantsAsync(tenantId, ids, cancellationToken);
        if (scope is not null)
        {
            bool Outside(Guid id) => !variants.TryGetValue(id, out var known) || known.ModelId is not { } model || !scope.Contains(model);
            foreach (var id in matched.Keys.Where(Outside).ToList()) matched.Remove(id);
            seconds.RemoveAll(item => Outside(item.VariantId));
        }
        string? PrimaryCode(Guid variantId) => matched.TryGetValue(variantId, out var chosen) ? Optional(chosen.Variant.ExternalVariantId, 256) : primaries.TryGetValue(variantId, out var stored) ? stored.Code : null;
        foreach (var group in demoted.GroupBy(item => item.VariantId))
        {
            var keep = group.First().Row;
            keep.Outcome = MarketplaceComparisonOutcomes.SecondListing;
            keep.Field = null; keep.Direction = null; keep.PanelValue = null; keep.Difference = null; keep.PrimaryRank = null;
            keep.Note = $"{MarketplaceComparisonNotes.Duplicate}; asıl ilan: {PrimaryCode(group.Key) ?? "—"}";
            keep.RelatedVariantIds = group.Key.ToString("N");
            foreach (var (_, extra) in group.Skip(1)) db.MarketplaceComparisonRows.Remove(extra);
        }
        // A kept "same" result whose place a better listing took: the second-listing row its stored row would have become
        // (the panel's side as read now; the listing's code, stock and cells as that page read them).
        foreach (var (variantId, entry) in demotedKept)
        {
            same!.Remove(variantId);
            var row = variants.TryGetValue(variantId, out var panel)
                ? PanelRow(comparison, panel, MarketplaceComparisonOutcomes.SecondListing, null)
                : new MarketplaceComparisonRow { Id = Guid.CreateVersion7(), TenantId = comparison.TenantId, RunId = comparison.Id, Outcome = MarketplaceComparisonOutcomes.SecondListing, VariantId = variantId };
            row.ExternalCode = entry.ExternalCode;
            row.MarketplaceValue = entry.MarketplaceValue;
            row.Cells = JsonSerializer.Serialize(entry.Cells, CellJson);
            row.DifferingFields = MarketplaceComparisonCells.DifferingFields(entry.Cells);
            row.Note = $"{MarketplaceComparisonNotes.Duplicate}; asıl ilan: {PrimaryCode(variantId) ?? "—"}";
            row.RelatedVariantIds = variantId.ToString("N");
            db.MarketplaceComparisonRows.Add(row);
        }
        foreach (var (variantId, product, remote) in seconds)
        {
            if (!variants.TryGetValue(variantId, out var panel)) continue;
            var row = PanelRow(comparison, panel, MarketplaceComparisonOutcomes.SecondListing, remote);
            row.MarketplaceValue = Number(remote.StockQuantity);
            row.Note = $"{MarketplaceComparisonNotes.Duplicate}; asıl ilan: {PrimaryCode(variantId) ?? "—"}";
            row.RelatedVariantIds = variantId.ToString("N");
            db.MarketplaceComparisonRows.Add(row);
        }
        return (ids, variants);
    }

    // Each compared listing against the panel: the stock and the chosen fields, then the row's outcome, kept beside the
    // rows instead for an hourly check's "same" result.
    private async Task RecordComparedListingsAsync(Guid tenantId, PlatformConnection connection, MarketplaceComparisonRun comparison, IReadOnlyList<string> fields,
        Dictionary<Guid, (RemoteCatalogProduct Product, RemoteCatalogVariant Variant, LinkCodes? Link, int Rank)> matched, Guid[] ids,
        Dictionary<Guid, PanelVariant> variants, CancellationToken cancellationToken)
    {
        var connectionId = connection.Id;
        var offers = await db.ChannelOffers.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && ids.Contains(x.VariantId))
            .ToDictionaryAsync(x => x.VariantId, cancellationToken);
        var inventory = await db.InventoryItems.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.LocationCode == "MAIN" && ids.Contains(x.VariantId))
            .Select(x => new { x.VariantId, x.Available })
            .ToDictionaryAsync(x => x.VariantId, cancellationToken);
        var others = fields.Where(field => field != MarketplaceComparisonFields.Stock).ToList();
        var facts = others.Count == 0 ? null : await PanelFactsAsync(tenantId, connection, matched.Keys.Where(variants.ContainsKey).Select(id => variants[id]).ToList(), offers, cancellationToken);
        // n11 (PlatformProfile.SalePriceReadMayShowDiscount): what the marketplace last confirmed of each offer's prices (the model row,
        // else LastSent*), to tell a price it took and shows discounted (MarketplaceComparisonPolicy.DiscountShown) from a difference.
        var confirmed = others.Contains(MarketplaceComparisonFields.SalePrice) && PlatformProfile.TryOfIgnoreCase(connection.PlatformCode)?.SalePriceReadMayShowDiscount == true
            ? await OfferConfirmedReader.RowsAsync(db, tenantId, offers.Values.Select(x => x.Id), cancellationToken) : null;
        foreach (var (variantId, (product, remote, link, rank)) in matched)
        {
            if (!variants.TryGetValue(variantId, out var panel)) continue;
            if (rank == ValuesOnlyRank)
            {
                var valuesOnly = PanelRow(comparison, panel, MarketplaceComparisonOutcomes.Unreadable, remote);
                valuesOnly.PrimaryRank = ValuesOnlyRank;
                valuesOnly.ExternalCode = Optional(product.ProductMainId, 256);
                valuesOnly.Note = MarketplaceComparisonNotes.PttModelValuesOnly;
                db.MarketplaceComparisonRows.Add(valuesOnly);
                continue;
            }
            if (rank == NotLiveRank)
            {
                var waiting = PanelRow(comparison, panel, MarketplaceComparisonOutcomes.NotApproved, remote);
                waiting.PrimaryRank = NotLiveRank;
                waiting.Note = Optional(MarketplaceComparisonPolicy.NotApprovedNote(product.ApprovalStatus, product.RejectionReason), 512);
                db.MarketplaceComparisonRows.Add(waiting);
                continue;
            }
            offers.TryGetValue(variantId, out var offer);
            inventory.TryGetValue(variantId, out var stock);
            var active = offer is not null && offer.Status == "ACTIVE";
            var cells = new List<MarketplaceComparisonCell>();
            StockCellOutcome? stockCell = null;
            decimal? expected = null, quantity = null;
            string? unreadable = null;
            if (fields.Contains(MarketplaceComparisonFields.Stock))
            {
                quantity = remote.StockQuantity is { } read ? decimal.Round(Math.Max(0m, read), 4, MidpointRounding.ToEven) : null;
                unreadable = UnreadableStockNote(connection.PlatformCode, remote, link?.FulfilledByMarketplace, noActiveOffer: false);
                // A passive (or missing) offer still shows what the panel holds for it (its safety stock, else none).
                expected = stock is not null && (active || unreadable is null) ? PanelStockExpectation.Quantity(connection.PlatformCode, stock.Available, offer?.SafetyStock ?? 0m) : null;
                stockCell = MarketplaceComparisonPolicy.CompareStock(expected, quantity, unreadable);
                cells.Add(new(MarketplaceComparisonFields.Stock, stockCell.Outcome, Number(expected), Number(quantity), stockCell.Note));
            }
            if (facts is not null && facts.TryGetValue(variantId, out var panelFacts))
            {
                cells.AddRange(others.Select(field => MarketplaceComparisonCells.Compare(connection.PlatformCode, field, panelFacts, product, remote)));
                // Confirmed at this listing's own code only (another code's confirmation says nothing of this listing).
                if (confirmed is not null && offer is not null && OfferConfirmed.Of(confirmed.GetValueOrDefault(offer.Id), offer) is { PriceCode: { } code } sent && Codes(remote).Contains(Key(code)!))
                    MarketplaceComparisonCells.MarkDiscountShown(cells, panelFacts, remote, sent.SalePrice, sent.ListPrice);
            }

            var row = PanelRow(comparison, panel, MarketplaceComparisonOutcomes.Same, remote);
            row.PrimaryRank = rank;
            row.Cells = JsonSerializer.Serialize(cells, CellJson);
            row.DifferingFields = MarketplaceComparisonCells.DifferingFields(cells);
            if (stockCell is not null)
            {
                row.Field = MarketplaceComparisonFields.Stock;
                row.PanelValue = Number(expected);
                row.MarketplaceValue = Number(quantity);
            }
            if (!active && (stockCell is null || unreadable is null && quantity is not null))
            {
                // The panel sends nothing for an inactive (or missing) offer: both values, its own group.
                var passive = MarketplaceComparisonPolicy.PassiveOfferCell(expected, quantity, offer is not null);
                row.Outcome = passive.Outcome;
                row.Difference = stockCell is null ? null : passive.Difference;
                row.Note = passive.Note;
            }
            else if (!active)
            {
                row.Outcome = MarketplaceComparisonOutcomes.Unreadable;
                row.Note = unreadable ?? MarketplaceComparisonNotes.NoActiveOffer;
                row.DifferingFields = null;
            }
            else
            {
                // A listing closed for a reason under which the marketplace refuses every price and stock write (SaleClosedPriceStock:
                // Trendyol's blacklist) is skipped by every send: its difference, and an unknown it would answer none for, is its own group.
                var closedForGood = SaleClosedPriceStock.Refuses(connection.PlatformCode, remote.SaleState, remote.SaleStateReason);
                var skip = closedForGood ? MarketplaceComparisonNotes.SaleClosedRefused
                    : PlatformSkipNote(connection.PlatformCode, link) ?? MarketplaceComparisonPolicy.SendSkipNote(MarketplaceVariantLinkHealth.SkipsPush(link?.HealthStatus, variantScoped: false), remote.Archived,
                        ListingSaleState.ClosedBeyondStock(remote.SaleState, remote.SaleStateReason));
                var outcome = MarketplaceComparisonCells.RowOutcome(cells);
                row.Outcome = (outcome == MarketplaceComparisonOutcomes.Different || closedForGood && outcome == MarketplaceComparisonOutcomes.Unreadable) && skip is not null
                    ? MarketplaceComparisonOutcomes.Skipped : outcome;
                row.Direction = stockCell?.Direction;
                row.Difference = stockCell?.Difference;
                row.Note = row.Outcome == MarketplaceComparisonOutcomes.Skipped ? skip
                    : row.Outcome == MarketplaceComparisonOutcomes.Unreadable ? cells.First(cell => cell.Outcome == MarketplaceComparisonOutcomes.Unreadable).Note
                    : null;
            }
            // An hourly check's read keeps a "same" result beside the rows, never as one (PRF-011).
            if (sameAside && row.Outcome == MarketplaceComparisonOutcomes.Same)
                same!.Add(new(variantId, rank, row.ExternalCode, row.MarketplaceValue, cells));
            else db.MarketplaceComparisonRows.Add(row);
        }
    }

    // The connection's links carrying one of the codes (trimmed, upper-cased). The three keys are written as
    // upper(btrim(column)) in SQL, the expressions the PerformanceAuditIndexes migration indexes (PRF-016). One WHERE with the
    // three keys OR-ed was never answered from those indexes (live 11 Dec 2026: the table's most expensive statement, 3 ms for
    // 40 rows: the planner priced the partial-index arms at about 400 rows each, so it read the whole connection, 2,700 to
    // 3,700 links, and filtered): a key per query, joined by UNION (a link matching two keys comes once, as the OR gave it),
    // answers each from its own index (local copy of 18,900 links: 1.3 ms and 382 buffers became 0.3 ms and 84).
    internal static IQueryable<MarketplaceVariantLink> LinksByCode(AppDbContext db, Guid tenantId, Guid connectionId, string[] codes)
    {
        var connectionLinks = db.MarketplaceVariantLinks.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId);
        return connectionLinks.Where(x => codes.Contains(x.ExternalId.Trim().ToUpper()))
            .Union(connectionLinks.Where(x => x.ExternalSku != null && codes.Contains(x.ExternalSku.Trim().ToUpper())))
            .Union(connectionLinks.Where(x => x.ExternalBarcode != null && codes.Contains(x.ExternalBarcode.Trim().ToUpper())));
    }

    private async Task<List<(RemoteCatalogProduct Product, RemoteCatalogVariant Variant)>> NotReadBeforeAsync(Guid tenantId, Guid runId, List<(RemoteCatalogProduct Product, RemoteCatalogVariant Variant)> listings, CancellationToken cancellationToken)
    {
        var codes = listings.Select(item => Optional(item.Variant.ExternalVariantId, 256)).Where(code => code is not null).Select(code => code!).Distinct(StringComparer.Ordinal).ToArray();
        var readBefore = codes.Length == 0 ? [] : (await db.MarketplaceComparisonRows.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.RunId == runId && x.ExternalCode != null && codes.Contains(x.ExternalCode))
            .Select(x => x.ExternalCode!).ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);
        if (same is not null) readBefore.UnionWith(same.ExternalCodes);
        var readNow = new HashSet<string>(StringComparer.Ordinal);
        return listings.Where(item => Optional(item.Variant.ExternalVariantId, 256) is not { } code || !readBefore.Contains(code) && readNow.Add(code)).ToList();
    }

    // How fit a listing is to be its variant's compared one: 2 for the listing the stock send addresses, 1 more for one that
    // is not archived. The code each send addresses (the composers): Trendyol and Pazarama the barcode (else the link's id),
    // Hepsiburada the hbSku (the link's id), n11 the stock code, PTT AVM the link's id, Shopify the variant id.
    internal static int PrimaryRank(string platformCode, RemoteCatalogVariant variant, (string ExternalId, string? ExternalSku, string? ExternalBarcode)? link)
    {
        var target = link is not { } codes ? null : platformCode switch
        {
            PlatformCodes.Trendyol or PlatformCodes.Pazarama => Key(codes.ExternalBarcode) ?? Key(codes.ExternalId),
            PlatformCodes.N11 => Key(codes.ExternalSku) ?? Key(codes.ExternalId),
            _ => Key(codes.ExternalId)
        };
        var isTarget = target is not null && (Key(variant.ExternalVariantId) == target || Key(variant.Barcode) == target || Key(variant.Sku) == target);
        return (isTarget ? 2 : 0) + (variant.Archived ? 0 : 1);
    }

    private static int PrimaryRank(string platformCode, RemoteCatalogVariant variant, LinkCodes? link) => PrimaryRank(platformCode, variant, link is null ? null : (link.ExternalId, link.ExternalSku, link.ExternalBarcode));

    // A platform's own reason the stock send skips a linked listing: Hepsiburada sends only by a verified merchantSku and
    // hbSku pair (PriceInventoryComposer, HEPSIBURADA_LISTING_LINK_REQUIRED).
    internal static string? PlatformSkipNote(string platformCode, (string ExternalId, string? ExternalSku)? link) =>
        platformCode == PlatformCodes.Hepsiburada && link is { } codes && (string.IsNullOrWhiteSpace(codes.ExternalSku) || !HepsiburadaStageCertificationPolicy.LooksLikeHepsiburadaSku(codes.ExternalId))
            ? MarketplaceComparisonNotes.HepsiburadaLinkUnverified
            : null;

    private static string? PlatformSkipNote(string platformCode, LinkCodes? link) => PlatformSkipNote(platformCode, link is null ? null : (link.ExternalId, link.ExternalSku));

    // What makes a listing's stock not comparable at all. An inactive offer: the panel sends this marketplace nothing.
    internal static string? UnreadableStockNote(string platformCode, RemoteCatalogVariant variant, bool? linkFulfilled, bool noActiveOffer) =>
        (variant.FulfilledByMarketplace ?? linkFulfilled) == true ? MarketplaceComparisonNotes.MarketplaceFulfilled
        // Shopify's send writes the variant's one active location: the read gives that location's stock (the levels read
        // beside the page); anything the send would refuse there leaves it unknown with the reason.
        : platformCode == PlatformCodes.Shopify && variant.StockReadNote is { } shopifyNote ? shopifyNote
        : platformCode == PlatformCodes.Shopify && variant.InventoryLevels is { Count: > 1 } ? MarketplaceComparisonNotes.MultiLocation
        : platformCode == PlatformCodes.Shopify && variant.InventoryLevels is not { Count: 1 } ? MarketplaceComparisonNotes.ShopifyNoActiveLocation
        : noActiveOffer ? MarketplaceComparisonNotes.NoActiveOffer
        : null;

    internal sealed record PanelVariant(Guid Id, Guid ProductId, string Sku, string? Barcode, string? ModelCode, string Title, string? OptionSignature, Guid? ModelId, string? Brand);

    // The panel side of the rows: the variant, its colour card's name and its model (brand + model code).
    private async Task<Dictionary<Guid, PanelVariant>> PanelVariantsAsync(Guid tenantId, Guid[] ids, CancellationToken cancellationToken) =>
        await (from variant in db.ProductVariants.AsNoTracking()
               join card in db.Products.AsNoTracking() on new { variant.TenantId, Id = variant.ProductId } equals new { card.TenantId, card.Id }
               join model in db.ProductModels.AsNoTracking() on new { card.TenantId, Id = card.FamilyId } equals new { model.TenantId, Id = (Guid?)model.Id } into models
               from model in models.DefaultIfEmpty()
               join brand in db.Brands.AsNoTracking() on new { TenantId = model == null ? card.TenantId : model.TenantId, Id = model == null ? card.BrandId : model.BrandId } equals new { brand.TenantId, Id = (Guid?)brand.Id } into brands
               from brand in brands.DefaultIfEmpty()
               where variant.TenantId == tenantId && ids.Contains(variant.Id)
               select new PanelVariant(variant.Id, variant.ProductId, variant.Sku, variant.Barcode, variant.ModelCode, card.Title, variant.OptionSignature, card.FamilyId, brand == null ? null : brand.Name))
            .ToDictionaryAsync(x => x.Id, cancellationToken);

    private static MarketplaceComparisonRow PanelRow(MarketplaceComparisonRun comparison, PanelVariant panel, string outcome, RemoteCatalogVariant? remote)
    {
        var (colour, size) = MarketplaceComparisonPolicy.ColourAndSize(panel.OptionSignature);
        return new MarketplaceComparisonRow
        {
            Id = Guid.CreateVersion7(),
            TenantId = comparison.TenantId,
            RunId = comparison.Id,
            Outcome = outcome,
            VariantId = panel.Id,
            ProductId = panel.ProductId,
            ModelCode = Optional(panel.ModelCode, 256),
            Sku = Optional(panel.Sku, 256),
            Barcode = Optional(panel.Barcode, 256),
            Title = Optional(panel.Title, 512),
            ExternalCode = remote is null ? null : Optional(remote.ExternalVariantId, 256),
            ModelId = panel.ModelId,
            Brand = Optional(panel.Brand, 256),
            Colour = Optional(colour, 256),
            Size = Optional(size, 256)
        };
    }

    private static MarketplaceComparisonRow Unmatched(MarketplaceComparisonRun comparison, RemoteCatalogProduct product, RemoteCatalogVariant variant, string note, IReadOnlyCollection<Guid>? related)
    {
        var (colour, size) = MarketplaceComparisonPolicy.ColourAndSize(variant.Options);
        var onSale = variant.StockQuantity is > 0;
        return new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = comparison.TenantId,
            RunId = comparison.Id,
            Outcome = MarketplaceComparisonOutcomes.Unmatched,
            // Stock on a listing the panel does not know: the marketplace sells it (flagged, listed first).
            Direction = onSale ? MarketplaceComparisonDirections.MarketplaceOnSale : null,
            Brand = Optional(product.BrandName, 256),
            Colour = Optional(colour, 256),
            Size = Optional(size, 256),
            ModelCode = Optional(variant.ModelCode ?? product.ProductMainId, 256),
            Sku = Optional(variant.Sku, 256),
            Barcode = Optional(variant.Barcode, 256),
            Title = Optional(product.Title, 512),
            MarketplaceValue = Number(variant.StockQuantity),
            Note = note,
            ExternalCode = Optional(variant.ExternalVariantId, 256),
            RelatedVariantIds = related is { Count: > 0 } ? Optional(string.Join(',', related.Select(id => id.ToString("N"))), 4000) : null
        };
    }

    // A linked panel variant (not archived) the complete read never listed: "Pazaryerinde Yok", or unknown when the list
    // moved under the read or came incomplete (ListShifts), since a skipped listing is not one the marketplace lacks.
    // Returns the linked variants (in scope) and how many of them the read did not see (either way).
    private async Task<(int Linked, int Missing)> RecordMissing(Guid tenantId, PlatformConnection connection, MarketplaceComparisonRun comparison, CancellationToken cancellationToken)
    {
        var connectionId = connection.Id;
        var runId = comparison.Id;
        // Idempotent: a close that is run again replaces what it wrote.
        await NotSeenRows(db, tenantId, runId).ExecuteDeleteAsync(cancellationToken);
        // The variants an ambiguous (or second) listing could be were listed: none of them is missing on the marketplace.
        var related = (await db.MarketplaceComparisonRows.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.RunId == runId && x.RelatedVariantIds != null).Select(x => x.RelatedVariantIds!).ToListAsync(cancellationToken))
            .SelectMany(text => text.Split(',', StringSplitOptions.RemoveEmptyEntries)).Select(Guid.Parse).ToHashSet();
        var scope = ScopeOf(comparison);
        var missing = await (from link in db.MarketplaceVariantLinks.AsNoTracking()
                             join variant in db.ProductVariants.AsNoTracking() on new { link.TenantId, Id = link.VariantId } equals new { variant.TenantId, variant.Id }
                             join card in db.Products.AsNoTracking() on new { variant.TenantId, Id = variant.ProductId } equals new { card.TenantId, card.Id }
                             where link.TenantId == tenantId && link.ConnectionId == connectionId && variant.Status != ProductStatus.Archived && card.Status != ProductStatus.Archived
                                 && (scope == null || card.FamilyId != null && scope.Contains(card.FamilyId.Value))
                                 && !db.MarketplaceComparisonRows.Any(row => row.TenantId == tenantId && row.RunId == runId && row.VariantId == variant.Id)
                             select new { variant.Id, variant.ProductId, variant.Sku, variant.Barcode, variant.ModelCode, card.Title, link.ExternalId })
            .ToListAsync(cancellationToken);
        // A variant with a "same" result kept beside the rows was listed (an hourly check's read).
        var listedSame = same?.VariantIds.ToHashSet() ?? (await MarketplaceComparisonSameLedger.EntriesAsync(db, tenantId, runId, cancellationToken)).Select(entry => entry.VariantId).ToHashSet();
        var absent = missing.Where(row => !related.Contains(row.Id) && !listedSame.Contains(row.Id)).ToList();
        var panels = await PanelVariantsAsync(tenantId, absent.Select(row => row.Id).ToArray(), cancellationToken);
        var shifted = comparison.ListShifts > 0;
        foreach (var row in absent)
        {
            if (!panels.TryGetValue(row.Id, out var panel)) continue;
            var line = PanelRow(comparison, panel, shifted ? MarketplaceComparisonOutcomes.Unreadable : MarketplaceComparisonOutcomes.Missing, null);
            line.Note = shifted ? MarketplaceComparisonNotes.ListShifted : MarketplaceComparisonNotes.NotListed;
            line.ExternalCode = Optional(row.ExternalId, 256);
            db.MarketplaceComparisonRows.Add(line);
        }
        await db.SaveChangesAsync(cancellationToken);
        var linked = await (from link in db.MarketplaceVariantLinks.AsNoTracking()
                            join variant in db.ProductVariants.AsNoTracking() on new { link.TenantId, Id = link.VariantId } equals new { variant.TenantId, variant.Id }
                            join card in db.Products.AsNoTracking() on new { variant.TenantId, Id = variant.ProductId } equals new { card.TenantId, card.Id }
                            where link.TenantId == tenantId && link.ConnectionId == connectionId && variant.Status != ProductStatus.Archived && card.Status != ProductStatus.Archived
                                && (scope == null || card.FamilyId != null && scope.Contains(card.FamilyId.Value))
                            select variant.Id).Distinct().CountAsync(cancellationToken);
        return (linked, absent.Count(row => panels.ContainsKey(row.Id)));
    }

    // The rows the close of a complete read writes for linked variants it did not see ("Pazaryerinde Yok", or unknown after
    // a moving list): a close run again, or a run closed as not complete, removes them.
    internal static IQueryable<MarketplaceComparisonRow> NotSeenRows(AppDbContext db, Guid tenantId, Guid runId) =>
        db.MarketplaceComparisonRows.Where(x => x.TenantId == tenantId && x.RunId == runId
            && (x.Outcome == MarketplaceComparisonOutcomes.Missing || x.Outcome == MarketplaceComparisonOutcomes.Unreadable && x.Note == MarketplaceComparisonNotes.ListShifted));

    // Beside each stock difference: what may make it momentary (a send on its way, an order during the read). The row stays.
    private async Task NoteStockDifferences(Guid tenantId, PlatformConnection connection, MarketplaceComparisonRun comparison, CancellationToken cancellationToken)
    {
        var rows = await db.MarketplaceComparisonRows
            .Where(x => x.TenantId == tenantId && x.RunId == comparison.Id && x.DifferingFields != null && x.DifferingFields.Contains(StockKey) && x.Outcome == MarketplaceComparisonOutcomes.Different && x.VariantId != null)
            .ToListAsync(cancellationToken);
        if (rows.Count == 0) return;
        var connectionId = connection.Id;
        var ids = rows.Select(x => x.VariantId!.Value).Distinct().ToArray();
        var startedAt = comparison.StartedAt ?? comparison.CreatedAt;
        var writesOpen = await AutomaticPriceStockWrites.IsOpenAsync(db, tenantId, connectionId, cancellationToken);
        var offers = await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && ids.Contains(x.VariantId))
            .Select(x => new { x.Id, x.VariantId, x.LastSentAt, x.LastStockProjectionVersion }).ToDictionaryAsync(x => x.VariantId, cancellationToken);
        // F4: the offer's last confirmation is its model row's (OfferConfirmed.At), LastSentAt only for an offer without one.
        var model = await OfferConfirmedReader.RowsAsync(db, tenantId, offers.Values.Select(x => x.Id), cancellationToken);
        // "On its way" is said of the offer whose own stock is in a job still open, never because the store has some other job
        // (V8a-2: two PTT AVM sizes that never went read "yolda" for days).
        var carrying = model.Values.Select(x => x.StockInFlightJobId).OfType<Guid>().Distinct().ToArray();
        var openJobs = carrying.Length == 0 ? [] : await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && carrying.Contains(x.Id) && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled))
            .Select(x => x.Id).ToListAsync(cancellationToken);
        var unsendable = await UnsendableAsync(db, tenantId, connectionId, ids, cancellationToken);
        var versions = await db.InventoryItems.AsNoTracking().Where(x => x.TenantId == tenantId && x.LocationCode == "MAIN" && ids.Contains(x.VariantId))
            .Select(x => new { x.VariantId, x.ProjectionVersion }).ToDictionaryAsync(x => x.VariantId, x => x.ProjectionVersion, cancellationToken);
        var since = startedAt - MarketplaceComparisonPolicy.OrderActivityMargin;
        var activity = (await (from line in db.OrderLines.AsNoTracking()
                               join order in db.Orders.AsNoTracking() on new { line.TenantId, Id = line.OrderId } equals new { order.TenantId, order.Id }
                               where line.TenantId == tenantId && order.ConnectionId == connectionId && line.VariantId != null && ids.Contains(line.VariantId.Value)
                                   && (order.OrderedAt >= since || line.CancelledAt >= since || line.CancelSeenAt >= since)
                               select new { VariantId = line.VariantId!.Value, order.OrderedAt, line.CancelledAt, line.CancelSeenAt }).ToListAsync(cancellationToken))
            .GroupBy(x => x.VariantId)
            .ToDictionary(group => group.Key, group => group.Max(x => new[] { x.OrderedAt, x.CancelledAt ?? DateTimeOffset.MinValue, x.CancelSeenAt ?? DateTimeOffset.MinValue }.Max()));
        foreach (var row in rows)
        {
            var variantId = row.VariantId!.Value;
            offers.TryGetValue(variantId, out var offer);
            var pending = writesOpen && offer is not null && versions.TryGetValue(variantId, out var version) && offer.LastStockProjectionVersion != version;
            var lastSentAt = offer is null ? null : model.TryGetValue(offer.Id, out var state) ? OfferConfirmed.Model(state).At : offer.LastSentAt;
            var sendInFlight = offer is not null && model.TryGetValue(offer.Id, out var lane) && lane.StockInFlightJobId is { } job && openJobs.Contains(job);
            row.Note = MarketplaceComparisonPolicy.StockNote(sendInFlight, pending, lastSentAt, activity.TryGetValue(variantId, out var at) ? at : null, startedAt, unsendable.Contains(variantId));
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    // The variants whose offer has an open "cannot be sent" record; a PTT AVM product without its code, or with a name two variants share, has one for all its variants.
    private static async Task<HashSet<Guid>> UnsendableAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid[] variantIds, CancellationToken cancellationToken)
    {
        var open = (await PriceInventoryOfferIssues.Open(db, tenantId, PriceInventoryOfferIssues.ConnectionPrefix(connectionId)).Select(x => new { x.DedupeKey, x.Code }).ToListAsync(cancellationToken))
            .Select(x => (PriceInventoryOfferIssues.Parse(x.DedupeKey)?.VariantId, x.Code)).Where(x => x.VariantId is not null).ToList();
        var result = open.Select(x => x.VariantId!.Value).ToHashSet();
        var holders = open.Where(x => x.Code is PriceStockOfferIssueCodes.PttAvmProductCodeMissing or PriceStockOfferIssueCodes.PttAvmVariantNameRepeated).Select(x => x.VariantId!.Value).ToArray();
        if (holders.Length > 0)
            result.UnionWith(await db.ProductVariants.AsNoTracking()
                .Where(x => x.TenantId == tenantId && variantIds.Contains(x.Id) && db.ProductVariants.Any(holder => holder.TenantId == tenantId && holders.Contains(holder.Id) && holder.ProductId == x.ProductId))
                .Select(x => x.Id).ToListAsync(cancellationToken));
        return result;
    }

    // The listing's codes a link may carry; listing placeholders are never a code.
    private static IEnumerable<string> Codes(RemoteCatalogVariant variant) =>
        new[] { variant.ExternalVariantId, variant.Sku, variant.Barcode }
            .Where(code => !string.IsNullOrWhiteSpace(code) && !MarketplaceVariantLinkHealth.IsListingPlaceholder(code))
            .Select(code => Key(code)!).Distinct(StringComparer.Ordinal);

    // The matching key of a code: trimmed and upper-cased (SQL upper() and ToUpperInvariant agree on codes).
    private static string? Key(string? code) => string.IsNullOrWhiteSpace(code) ? null : Short(code.Trim(), 256).ToUpperInvariant();

    // The key of a code that names a listing: none for a listing placeholder.
    private static string? Code(string? code) => MarketplaceVariantLinkHealth.IsListingPlaceholder(code) ? null : Key(code);

    // The panel variant of one listing variant: the link whose id is the listing's own id, else the one variant whose link
    // carries any of the listing's codes; more than one is ambiguous (never guessed).
    internal static (Guid? VariantId, string? Note, IReadOnlyCollection<Guid>? Related) Match(string platformCode, RemoteCatalogVariant variant,
        RemoteCatalogProduct product, IReadOnlyList<LinkCodes> links, IReadOnlyDictionary<string,
        IReadOnlyList<(Guid Id, string? ModelCode, string? OptionSignature)>> pttModels)
    {
        var id = Key(variant.ExternalVariantId);
        // Trendyol's listing is its barcode (the price/stock send addresses it); its variantId can name more than one barcode
        // (live 9 Dec 2026: 18 variantIds with 2-53 barcodes each, all but the linked one unknown to the panel). A link
        // holding another barcode is another listing's: matching it by the shared variantId showed each copy as "İkinci İlan".
        var barcode = platformCode == PlatformCodes.Trendyol ? Code(variant.Barcode) : null;
        bool OtherListing(LinkCodes link) => barcode is not null && Code(link.ExternalBarcode) is { } linked && linked != barcode;
        var own = links.Where(link => !OtherListing(link)).ToList();
        var byId = own.Where(link => Key(link.ExternalId) == id).Select(link => link.VariantId).Distinct().ToList();
        if (byId.Count == 1) return (byId[0], null, null);
        var codes = Codes(variant).ToHashSet(StringComparer.Ordinal);
        var candidates = own
            .Where(link => new[] { link.ExternalId, link.ExternalSku, link.ExternalBarcode }.Any(code => Key(code) is { } key && codes.Contains(key)))
            .Select(link => link.VariantId).Distinct().ToList();
        if (candidates.Count == 1) return (candidates[0], null, null);
        if (candidates.Count > 1) return (null, MarketplaceComparisonNotes.Ambiguous, candidates);
        // PTT AVM names a model's variants only by their colour and size values: the one linked panel variant of the model
        // whose values the listing variant carries (the rule its link verification and mapping use).
        if (PttAvmVariantMapper.IsModelVariantId(variant.ExternalVariantId) && product.ProductMainId?.Trim() is { Length: > 0 } model
            && pttModels.TryGetValue(model, out var panelVariants))
        {
            var seen = ListingVerificationService.PttAvmModelVariantsSeen(product with { Variants = [variant] }, panelVariants);
            if (seen.Count == 1) return (seen[0], null, null);
            if (seen.Count > 1) return (null, MarketplaceComparisonNotes.Ambiguous, seen);
        }
        return (null, MarketplaceComparisonNotes.NoLink, null);
    }

    // The panel variants of the listed PTT AVM models that hold a link of this connection, by model code.
    private async Task<Dictionary<string, IReadOnlyList<(Guid Id, string? ModelCode, string? OptionSignature)>>> PttModelVariantsAsync(Guid tenantId, Guid connectionId, IEnumerable<RemoteCatalogProduct> listed, CancellationToken cancellationToken)
    {
        var models = listed.Where(product => product.Variants.Any(variant => PttAvmVariantMapper.IsModelVariantId(variant.ExternalVariantId)))
            .Select(product => product.ProductMainId?.Trim()).Where(code => !string.IsNullOrEmpty(code)).Select(code => code!).Distinct(StringComparer.Ordinal).ToArray();
        if (models.Length == 0) return [];
        var rows = await db.ProductVariants.AsNoTracking()
            .Where(variant => variant.TenantId == tenantId && variant.Status != ProductStatus.Archived && variant.ModelCode != null && models.Contains(variant.ModelCode)
                && db.MarketplaceVariantLinks.Any(link => link.TenantId == tenantId && link.ConnectionId == connectionId && link.VariantId == variant.Id))
            .Select(variant => new { variant.Id, variant.ModelCode, variant.OptionSignature })
            .ToListAsync(cancellationToken);
        return rows.GroupBy(row => row.ModelCode!.Trim(), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<(Guid, string?, string?)>)group.Select(row => (row.Id, (string?)row.ModelCode, (string?)row.OptionSignature)).ToList(), StringComparer.Ordinal);
    }

    // The chosen models of a run started for them; null for every product.
    internal static Guid[]? ScopeOf(MarketplaceComparisonRun comparison) =>
        comparison.Scope == MarketplaceComparisonPolicy.ScopeModels
            ? (comparison.ScopeModelIds ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(text => Guid.TryParse(text, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).ToArray()
            : null;

    // The pause after the marketplace's limit: what it named, at least 30 s, at most 5 minutes.
    internal static TimeSpan ComparisonThrottleWait(TimeSpan? named) =>
        named is { } wait && wait > TimeSpan.FromSeconds(30) ? wait > TimeSpan.FromMinutes(5) ? TimeSpan.FromMinutes(5) : wait : TimeSpan.FromSeconds(30);

    // The rank of a listing awaiting approval or rejected: below every live listing.
    internal const int NotLiveRank = -1;
    // A PTT AVM model listed by its colours and sizes, not its variants: below every listing that carries the variant.
    internal const int ValuesOnlyRank = -2;

    // A PTT AVM product whose entries are only its option values (each linked as "{model}/{id}", no barcode).
    internal static bool ListedByValues(RemoteCatalogProduct product) =>
        product.Variants.Count > 0 && product.Variants.All(variant => PttAvmVariantMapper.IsModelVariantId(variant.ExternalVariantId) && string.IsNullOrWhiteSpace(variant.Barcode));

    private const string StockKey = "," + MarketplaceComparisonFields.Stock + ",";
    private static readonly JsonSerializerOptions CellJson = new(JsonSerializerDefaults.Web);

    // The panel side of the fields beside the stock, as the sends would carry it for this connection: the price in force,
    // the codes, the card's (or the listing profile's) name and description, the model's VAT, brand, category and desi with
    // this connection's verified mappings, the colour and size, and the card's active pictures.
    private async Task<Dictionary<Guid,
        MarketplaceComparisonCells.Panel>> PanelFactsAsync(Guid tenantId, PlatformConnection connection, IReadOnlyList<PanelVariant> panels,
            IReadOnlyDictionary<Guid, ChannelOffer> offers, CancellationToken cancellationToken)
    {
        var connectionId = connection.Id;
        var variantIds = panels.Select(x => x.Id).ToArray();
        var productIds = panels.Select(x => x.ProductId).Distinct().ToArray();
        var entities = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && variantIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, cancellationToken);
        var cards = await EffectiveCatalog.CardsAsync(db, tenantId, productIds, cancellationToken);
        var cardPrices = await PriceInventoryComposer.CardPanelPricesAsync(db, tenantId, productIds, cancellationToken);
        var desi = await EffectiveCatalog.ModelDesiOfCardsAsync(db, tenantId, productIds, cancellationToken);
        var profiles = await db.ChannelListingProfiles.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && productIds.Contains(x.ProductId))
            .Select(x => new { x.ProductId, x.TitleOverride, x.DescriptionOverride }).ToDictionaryAsync(x => x.ProductId, cancellationToken);
        var brandIds = cards.Values.Where(x => x.BrandId != null).Select(x => x.BrandId!.Value).Distinct().ToArray();
        var categoryIds = cards.Values.Where(x => x.CategoryId != null).Select(x => x.CategoryId!.Value).Distinct().ToArray();
        // A mapping counts when it is verified and names one marketplace id (two ids for one panel value: unknown).
        static Dictionary<Guid, string> Single(IEnumerable<(Guid LocalId, string ExternalId)> rows) => rows.GroupBy(x => x.LocalId)
            .Where(group => group.Select(x => x.ExternalId.Trim()).Distinct(StringComparer.Ordinal).Count() == 1)
            .ToDictionary(group => group.Key, group => group.First().ExternalId.Trim());
        var brandMappings = Single((await db.BrandMappings.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Status == "VERIFIED" && brandIds.Contains(x.LocalId))
            .Select(x => new { x.LocalId, x.ExternalId }).ToListAsync(cancellationToken)).Select(x => (x.LocalId, x.ExternalId)));
        var categoryMappings = Single((await db.CategoryMappings.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Status == "VERIFIED" && categoryIds.Contains(x.LocalId))
            .Join(db.ReferenceSnapshots.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == "CATEGORIES" && x.IsCurrent),
                mapping => mapping.SnapshotId, snapshot => snapshot.Id, (mapping, _) => new { mapping.LocalId, mapping.ExternalId })
            .ToListAsync(cancellationToken)).Select(x => (x.LocalId, x.ExternalId)));
        // The card's pictures a publication would take (active, on an active asset).
        var pictures = await (from media in db.ProductMedia.AsNoTracking()
                              join asset in db.FileAssets.AsNoTracking() on media.FileAssetId equals asset.Id
                              where media.TenantId == tenantId && productIds.Contains(media.ProductId) && media.Status == "ACTIVE" && asset.TenantId == tenantId && asset.Status == "ACTIVE" && asset.ArchivedAt == null
                                  && (asset.Classification == "PRODUCT_MEDIA_URL" || asset.Classification == "PRODUCT_MEDIA")
                              group media by media.ProductId into byCard
                              select new { ProductId = byCard.Key, Count = byCard.Count() }).ToDictionaryAsync(x => x.ProductId, x => x.Count, cancellationToken);
        var workspace = (await db.Tenants.AsNoTracking().Where(x => x.Id == tenantId).Select(x => x.DisplayName).SingleAsync(cancellationToken)).Trim();
        var result = new Dictionary<Guid, MarketplaceComparisonCells.Panel>();
        foreach (var panel in panels)
        {
            cards.TryGetValue(panel.ProductId, out var card);
            offers.TryGetValue(panel.Id, out var offer);
            profiles.TryGetValue(panel.ProductId, out var profile);
            var (listPrice, salePrice) = offer is not null && entities.TryGetValue(panel.Id, out var entity) ? PriceInventoryComposer.ComparisonPrices(connection.PlatformCode, offer, entity, cardPrices) : (null, null);
            var (colour, size) = MarketplaceComparisonPolicy.ColourAndSize(panel.OptionSignature);
            result[panel.Id] = new(salePrice, listPrice, panel.Barcode, panel.Sku, offer is not null && offer.Status == "ACTIVE",
                card is null ? null : (profile?.TitleOverride ?? card.Title).Trim(), card?.VatRate, panel.Brand,
                card?.BrandId is { } brandId && brandMappings.TryGetValue(brandId, out var brandExternal) ? brandExternal : null,
                card?.CategoryId is { } categoryId && categoryMappings.TryGetValue(categoryId, out var categoryExternal) ? categoryExternal : null,
                colour, size, pictures.GetValueOrDefault(panel.ProductId), desi.GetValueOrDefault(panel.ProductId),
                card is null ? null : (profile?.DescriptionOverride ?? card.Description).Trim(), workspace);
        }
        return result;
    }

    private static string? Number(decimal? value) => value?.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);

    private static string Short(string? value, int maximum) => CatalogAttributeService.Short(value?.Trim(), maximum) ?? string.Empty;

    private static string? Optional(string? value, int maximum) => string.IsNullOrWhiteSpace(value) ? null : CatalogAttributeService.Short(value.Trim(), maximum);
}
