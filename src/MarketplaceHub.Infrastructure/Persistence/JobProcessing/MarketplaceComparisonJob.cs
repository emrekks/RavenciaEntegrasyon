using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// One run of Pazaryeri Karşılaştırması (MARKETPLACE_COMPARISON), started by the owner only. It reads the connection's
// catalog through the adapter read the imports and the link verification use (IProductPort.ListCatalogAsync), in slices
// that resume from the saved page, and stores per linked variant what the chosen fields say on both sides. It never writes
// to a marketplace and never writes the panel's stock, prices, links or products.
internal sealed class MarketplaceComparisonJob(
    AppDbContext db,
    IProductPort products,
    TimeProvider timeProvider,
    JobRunContext run)
{
    // Adapters bring it to their own page limit (Trendyol and Pazarama 100, Hepsiburada 10, Shopify 5, n11 250).
    internal const int PageSize = 250;
    internal const int PagesPerSlice = 25;
    internal static readonly TimeSpan SliceTime = TimeSpan.FromMinutes(4);

    internal sealed record Payload(Guid RunId);

    private sealed record LinkCodes(Guid VariantId, string ExternalId, string? ExternalSku, string? ExternalBarcode, bool? FulfilledByMarketplace, string? HealthStatus);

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
        comparison.Version++;
        await db.SaveChangesAsync(cancellationToken);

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
            var result = await products.ListCatalogAsync(
                new AdapterContext(tenantId, connectionId, correlationId, $"comparison:{comparison.Id:N}:{comparison.NextCursor ?? "0"}", timeProvider.GetUtcNow().AddMinutes(2)),
                new(comparison.NextCursor, PageSize), new ProductReadFilter(null), cancellationToken);
            if (!result.IsSuccess)
            {
                run.TrackResultFailure(result.Error);
                // A refused sign-in does not pass by retrying: the run ends and says so. Anything else is retried by the job.
                if (result.Error!.Class == AdapterErrorClass.Authentication)
                    return await Finish(comparison, MarketplaceComparisonStatuses.Failed, $"Pazaryeri okuması reddedildi: {result.Error.SafeMessage}", cancellationToken, blocked: result.Error.Code);
                throw JobProcessingException.FromAdapter(result.Error!);
            }
            var page = result.Value!;
            foreach (var _ in page.Items) run.TrackReceived(changed: false);
            if (page.HasMore && string.IsNullOrWhiteSpace(page.NextCursor))
                throw new InvalidOperationException("Pazar yeri ürün sayfası hasMore=true ancak sonraki sayfa imleci boş döndü.");
            var read = await RecordPage(tenantId, connection, comparison, fields, page.Items, cancellationToken);
            comparison.NextCursor = page.HasMore ? page.NextCursor : null;
            comparison.PagesRead++;
            comparison.ListingsRead += read;
            comparison.TotalListings = page.TotalCount ?? comparison.TotalListings;
            comparison.Version++;
            // The page's rows and the cursor past it are one save: a page read again after a cut has left nothing behind.
            await db.SaveChangesAsync(cancellationToken);
            slicePages++;
            if (!page.HasMore) break;
            if (slicePages >= PagesPerSlice || timeProvider.GetUtcNow() - sliceStarted >= SliceTime)
                return JobExecutionResult.Continue($"Pazaryeri karşılaştırması sürüyor: {comparison.PagesRead:N0} sayfa, {comparison.ListingsRead:N0} ilan okundu.");
        }

        await RecordMissing(tenantId, connection, comparison, cancellationToken);
        await NoteStockDifferences(tenantId, connection, comparison, cancellationToken);
        return await Finish(comparison, MarketplaceComparisonStatuses.Completed, null, cancellationToken);
    }

    private async Task<JobExecutionResult> Finish(MarketplaceComparisonRun comparison, string status, string? error, CancellationToken cancellationToken, string? blocked = null)
    {
        var counts = await db.MarketplaceComparisonRows.AsNoTracking()
            .Where(x => x.TenantId == comparison.TenantId && x.RunId == comparison.Id)
            .GroupBy(x => x.Outcome).Select(group => new { Outcome = group.Key, Count = group.Count() })
            .ToDictionaryAsync(x => x.Outcome, x => x.Count, cancellationToken);
        comparison.Same = counts.GetValueOrDefault(MarketplaceComparisonOutcomes.Same);
        comparison.Different = counts.GetValueOrDefault(MarketplaceComparisonOutcomes.Different);
        comparison.Unreadable = counts.GetValueOrDefault(MarketplaceComparisonOutcomes.Unreadable);
        comparison.Unmatched = counts.GetValueOrDefault(MarketplaceComparisonOutcomes.Unmatched);
        comparison.Skipped = counts.GetValueOrDefault(MarketplaceComparisonOutcomes.Skipped);
        // What the marketplace lacks is known only after a complete read.
        comparison.Missing = status == MarketplaceComparisonStatuses.Completed ? counts.GetValueOrDefault(MarketplaceComparisonOutcomes.Missing) : null;
        comparison.Status = status;
        comparison.Error = error;
        comparison.NextCursor = null;
        comparison.CompletedAt = timeProvider.GetUtcNow().ToUniversalTime();
        comparison.Version++;
        await db.SaveChangesAsync(cancellationToken);
        var summary = $"Pazaryeri karşılaştırması {MarketplaceComparisonPolicy.StatusLabel(status).ToLowerInvariant()}: {comparison.ListingsRead:N0} ilan okundu; {comparison.Same:N0} aynı, {comparison.Different:N0} farklı, "
            + $"{comparison.Unmatched:N0} pazaryerinde var panelde eşleşme yok, {(comparison.Missing is { } missing ? missing.ToString("N0") : "hesaplanmadı")} panelde var pazaryerinde yok, {comparison.Skipped:N0} gönderimin atladığı ilanda farklı, {comparison.Unreadable:N0} okunamadı. Hiçbir şey gönderilmedi.";
        return blocked is not null
            ? JobExecutionResult.Blocked(blocked, error)
            : JobExecutionResult.SuccessWithNote(status == MarketplaceComparisonStatuses.Completed ? "MARKETPLACE_COMPARISON_COMPLETED" : $"MARKETPLACE_COMPARISON_{status}", summary);
    }

    // One page: each listing variant is tied to the panel variant whose link carries one of its codes (the link's own id
    // first), PTT AVM's model variants by their colour and size values; a listing tied to none or to more than one is a
    // result of its own. Returns the listing variants read.
    private async Task<int> RecordPage(Guid tenantId, PlatformConnection connection, MarketplaceComparisonRun comparison, IReadOnlyList<string> fields, IReadOnlyList<RemoteCatalogProduct> page, CancellationToken cancellationToken)
    {
        // A product on the waiting-for-approval list is not on sale; its approved listing (if any) carries the values.
        var listings = page.Where(product => !product.IsPendingApproval).SelectMany(product => product.Variants.Select(variant => (Product: product, Variant: variant))).ToList();
        if (listings.Count == 0) return 0;
        var connectionId = connection.Id;
        // One key on both sides: trimmed and upper-cased, in SQL as in memory.
        var codes = listings.SelectMany(item => Codes(item.Variant)).Distinct(StringComparer.Ordinal).ToArray();
        var links = codes.Length == 0 ? [] : await db.MarketplaceVariantLinks.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId
                && (codes.Contains(x.ExternalId.Trim().ToUpper()) || x.ExternalSku != null && codes.Contains(x.ExternalSku.Trim().ToUpper()) || x.ExternalBarcode != null && codes.Contains(x.ExternalBarcode.Trim().ToUpper())))
            .Select(x => new LinkCodes(x.VariantId, x.ExternalId, x.ExternalSku, x.ExternalBarcode, x.FulfilledByMarketplace, x.HealthStatus))
            .ToListAsync(cancellationToken);
        var pttModels = connection.PlatformCode == "PTTAVM" ? await PttModelVariantsAsync(tenantId, connectionId, listings.Select(item => item.Product), cancellationToken) : new Dictionary<string, IReadOnlyList<(Guid Id, string? ModelCode, string? OptionSignature)>>();
        var candidateIds = links.Select(link => link.VariantId).Concat(pttModels.Values.SelectMany(list => list.Select(item => item.Id))).Distinct().ToArray();
        // A variant a previous page of this run already compared: a second listing of it is not taken as its value.
        var taken = (await db.MarketplaceComparisonRows.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.RunId == comparison.Id && x.VariantId != null && candidateIds.Contains(x.VariantId.Value))
            .Select(x => x.VariantId!.Value).Distinct().ToListAsync(cancellationToken)).ToHashSet();

        var matched = new List<(Guid VariantId, RemoteCatalogProduct Product, RemoteCatalogVariant Variant, LinkCodes? Link)>();
        foreach (var (product, variant) in listings)
        {
            var (variantId, note, related) = Match(variant, product, links, pttModels);
            if (variantId is { } id && !taken.Add(id)) { db.MarketplaceComparisonRows.Add(Unmatched(comparison, product, variant, MarketplaceComparisonNotes.Duplicate, [id])); continue; }
            if (variantId is { } matchedId) matched.Add((matchedId, product, variant, links.FirstOrDefault(link => link.VariantId == matchedId)));
            else db.MarketplaceComparisonRows.Add(Unmatched(comparison, product, variant, note!, related));
        }

        if (matched.Count > 0)
        {
            var ids = matched.Select(item => item.VariantId).ToArray();
            var variants = await (from variant in db.ProductVariants.AsNoTracking()
                                  join card in db.Products.AsNoTracking() on new { variant.TenantId, Id = variant.ProductId } equals new { card.TenantId, card.Id }
                                  where variant.TenantId == tenantId && ids.Contains(variant.Id)
                                  select new { variant.Id, variant.ProductId, variant.Sku, variant.Barcode, variant.ModelCode, card.Title })
                .ToDictionaryAsync(x => x.Id, cancellationToken);
            var offers = await db.ChannelOffers.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && ids.Contains(x.VariantId))
                .Select(x => new { x.VariantId, x.Status, x.SafetyStock })
                .ToDictionaryAsync(x => x.VariantId, cancellationToken);
            var inventory = await db.InventoryItems.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.LocationCode == "MAIN" && ids.Contains(x.VariantId))
                .Select(x => new { x.VariantId, x.Available })
                .ToDictionaryAsync(x => x.VariantId, cancellationToken);
            foreach (var (variantId, product, remote, link) in matched)
            {
                if (!variants.TryGetValue(variantId, out var panel)) continue;
                foreach (var field in fields)
                {
                    if (field != MarketplaceComparisonFields.Stock) continue;
                    offers.TryGetValue(variantId, out var offer);
                    inventory.TryGetValue(variantId, out var stock);
                    var quantity = remote.StockQuantity is { } read ? decimal.Round(Math.Max(0m, read), 4, MidpointRounding.ToEven) : (decimal?)null;
                    var unreadable = UnreadableStockNote(connection.PlatformCode, remote, link?.FulfilledByMarketplace, offer is null || offer.Status != "ACTIVE");
                    decimal? expected = offer is not null && stock is not null ? PanelStockExpectation.Quantity(connection.PlatformCode, stock.Available, offer.SafetyStock) : null;
                    var skip = MarketplaceComparisonPolicy.SendSkipNote(MarketplaceVariantLinkHealth.SkipsPush(link?.HealthStatus, variantScoped: false), remote.Archived,
                        ListingSaleState.ClosedBeyondStock(remote.SaleState, remote.SaleStateReason));
                    var cell = MarketplaceComparisonPolicy.SkippedBySend(MarketplaceComparisonPolicy.CompareStock(expected, quantity, unreadable), skip);
                    db.MarketplaceComparisonRows.Add(new MarketplaceComparisonRow
                    {
                        Id = Guid.CreateVersion7(),
                        TenantId = tenantId,
                        RunId = comparison.Id,
                        Outcome = cell.Outcome,
                        Field = field,
                        Direction = cell.Direction,
                        VariantId = variantId,
                        ProductId = panel.ProductId,
                        ModelCode = Optional(panel.ModelCode, 256),
                        Sku = Optional(panel.Sku, 256),
                        Barcode = Optional(panel.Barcode, 256),
                        Title = Optional(panel.Title, 512),
                        PanelValue = Number(expected),
                        MarketplaceValue = Number(quantity),
                        Difference = cell.Difference,
                        Note = cell.Note,
                        ExternalCode = Optional(remote.ExternalVariantId, 256)
                    });
                }
            }
        }
        return listings.Count;
    }

    // What makes a listing's stock not comparable at all. An inactive offer: the panel sends this marketplace nothing.
    internal static string? UnreadableStockNote(string platformCode, RemoteCatalogVariant variant, bool? linkFulfilled, bool noActiveOffer) =>
        (variant.FulfilledByMarketplace ?? linkFulfilled) == true ? MarketplaceComparisonNotes.MarketplaceFulfilled
        : platformCode == "SHOPIFY" && variant.InventoryLevels is { Count: > 1 } ? MarketplaceComparisonNotes.MultiLocation
        : noActiveOffer ? MarketplaceComparisonNotes.NoActiveOffer
        : null;

    private static MarketplaceComparisonRow Unmatched(MarketplaceComparisonRun comparison, RemoteCatalogProduct product, RemoteCatalogVariant variant, string note, IReadOnlyCollection<Guid>? related) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = comparison.TenantId,
        RunId = comparison.Id,
        Outcome = MarketplaceComparisonOutcomes.Unmatched,
        ModelCode = Optional(variant.ModelCode ?? product.ProductMainId, 256),
        Sku = Optional(variant.Sku, 256),
        Barcode = Optional(variant.Barcode, 256),
        Title = Optional(product.Title, 512),
        MarketplaceValue = Number(variant.StockQuantity),
        Note = note,
        ExternalCode = Optional(variant.ExternalVariantId, 256),
        RelatedVariantIds = related is { Count: > 0 } ? Optional(string.Join(',', related.Select(id => id.ToString("N"))), 4000) : null
    };

    // A linked panel variant (not archived) the complete read never listed.
    private async Task RecordMissing(Guid tenantId, PlatformConnection connection, MarketplaceComparisonRun comparison, CancellationToken cancellationToken)
    {
        var connectionId = connection.Id;
        var runId = comparison.Id;
        // Idempotent: a close that is run again replaces what it wrote.
        await db.MarketplaceComparisonRows.Where(x => x.TenantId == tenantId && x.RunId == runId && x.Outcome == MarketplaceComparisonOutcomes.Missing).ExecuteDeleteAsync(cancellationToken);
        // The variants an ambiguous (or second) listing could be were listed: none of them is missing on the marketplace.
        var related = (await db.MarketplaceComparisonRows.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.RunId == runId && x.RelatedVariantIds != null).Select(x => x.RelatedVariantIds!).ToListAsync(cancellationToken))
            .SelectMany(text => text.Split(',', StringSplitOptions.RemoveEmptyEntries)).Select(Guid.Parse).ToHashSet();
        var missing = await (from link in db.MarketplaceVariantLinks.AsNoTracking()
                             join variant in db.ProductVariants.AsNoTracking() on new { link.TenantId, Id = link.VariantId } equals new { variant.TenantId, variant.Id }
                             join card in db.Products.AsNoTracking() on new { variant.TenantId, Id = variant.ProductId } equals new { card.TenantId, card.Id }
                             where link.TenantId == tenantId && link.ConnectionId == connectionId && variant.Status != ProductStatus.Archived && card.Status != ProductStatus.Archived
                                 && !db.MarketplaceComparisonRows.Any(row => row.TenantId == tenantId && row.RunId == runId && row.VariantId == variant.Id)
                             select new { variant.Id, variant.ProductId, variant.Sku, variant.Barcode, variant.ModelCode, card.Title, link.ExternalId })
            .ToListAsync(cancellationToken);
        foreach (var row in missing.Where(row => !related.Contains(row.Id)))
            db.MarketplaceComparisonRows.Add(new MarketplaceComparisonRow
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                RunId = runId,
                Outcome = MarketplaceComparisonOutcomes.Missing,
                VariantId = row.Id,
                ProductId = row.ProductId,
                ModelCode = Optional(row.ModelCode, 256),
                Sku = Optional(row.Sku, 256),
                Barcode = Optional(row.Barcode, 256),
                Title = Optional(row.Title, 512),
                Note = MarketplaceComparisonNotes.NotListed,
                ExternalCode = Optional(row.ExternalId, 256)
            });
        await db.SaveChangesAsync(cancellationToken);
    }

    // Beside each stock difference: what may make it momentary (a send on its way, an order during the read). The row stays.
    private async Task NoteStockDifferences(Guid tenantId, PlatformConnection connection, MarketplaceComparisonRun comparison, CancellationToken cancellationToken)
    {
        var rows = await db.MarketplaceComparisonRows
            .Where(x => x.TenantId == tenantId && x.RunId == comparison.Id && x.Field == MarketplaceComparisonFields.Stock && x.Outcome == MarketplaceComparisonOutcomes.Different && x.VariantId != null)
            .ToListAsync(cancellationToken);
        if (rows.Count == 0) return;
        var connectionId = connection.Id;
        var ids = rows.Select(x => x.VariantId!.Value).Distinct().ToArray();
        var startedAt = comparison.StartedAt ?? comparison.CreatedAt;
        var sendInFlight = await db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId
            && (x.JobType == MarketplaceJobTypes.PriceInventorySync || x.JobType == MarketplaceJobTypes.StockProjectionDispatch || x.JobType == MarketplaceJobTypes.StockReconciliation)
            && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled), cancellationToken);
        var writesOpen = await AutomaticPriceStockWrites.IsOpenAsync(db, tenantId, connectionId, cancellationToken);
        var offers = await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && ids.Contains(x.VariantId))
            .Select(x => new { x.VariantId, x.LastSentAt, x.LastStockProjectionVersion }).ToDictionaryAsync(x => x.VariantId, cancellationToken);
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
            row.Note = MarketplaceComparisonPolicy.StockNote(sendInFlight, pending, offer?.LastSentAt, activity.TryGetValue(variantId, out var at) ? at : null, startedAt);
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    // The listing's codes a link may carry; listing placeholders are never a code.
    private static IEnumerable<string> Codes(RemoteCatalogVariant variant) =>
        new[] { variant.ExternalVariantId, variant.Sku, variant.Barcode }
            .Where(code => !string.IsNullOrWhiteSpace(code) && !MarketplaceVariantLinkHealth.IsListingPlaceholder(code))
            .Select(code => Key(code)!).Distinct(StringComparer.Ordinal);

    // The matching key of a code: trimmed and upper-cased (SQL upper() and ToUpperInvariant agree on codes).
    private static string? Key(string? code) => string.IsNullOrWhiteSpace(code) ? null : Short(code.Trim(), 256).ToUpperInvariant();

    // The panel variant of one listing variant: the link whose id is the listing's own id, else the one variant whose link
    // carries any of the listing's codes; more than one is ambiguous (never guessed).
    private static (Guid? VariantId, string? Note, IReadOnlyCollection<Guid>? Related) Match(RemoteCatalogVariant variant, RemoteCatalogProduct product, IReadOnlyList<LinkCodes> links, IReadOnlyDictionary<string, IReadOnlyList<(Guid Id, string? ModelCode, string? OptionSignature)>> pttModels)
    {
        var id = Key(variant.ExternalVariantId);
        var byId = links.Where(link => Key(link.ExternalId) == id).Select(link => link.VariantId).Distinct().ToList();
        if (byId.Count == 1) return (byId[0], null, null);
        var codes = Codes(variant).ToHashSet(StringComparer.Ordinal);
        var candidates = links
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

    private static string? Number(decimal? value) => value?.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);

    private static string Short(string? value, int maximum) => CatalogAttributeService.Short(value?.Trim(), maximum) ?? string.Empty;

    private static string? Optional(string? value, int maximum) => string.IsNullOrWhiteSpace(value) ? null : CatalogAttributeService.Short(value.Trim(), maximum);
}
