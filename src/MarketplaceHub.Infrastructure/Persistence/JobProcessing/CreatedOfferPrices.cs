using System.Globalization;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The price a product create carried, recorded as sent (owner question of 22 Dec 2026). Every marketplace takes the price in the
// create request itself, but only the price/stock pipeline recorded what was sent: a variant the panel had just published still
// read as "price never sent", so the retry pass and the nightly run held its price as a first-ever one and asked the owner to
// approve a price he had approved by publishing (live: Pazarama 105, Hepsiburada 253, Trendyol 77 offers).
// When the marketplace answers such a variant live, the values of that very create job are written where every send writes them:
// channel_offers.LastSent* with the price mark, and the offer's model row (OfferWriteCreated.RecordAsync).
// Recorded only when all of it is known, else nothing is and the price stays held as before:
// - the create job of exactly this publication (its payload hash) carried a price for the variant, and the marketplace accepted it:
//   the job's answer named the variant accepted, or (Pazarama: a finished batch names no accepted code) the approval read itself
//   shows the marketplace holding that price. A refused or already existing barcode is never recorded;
// - Hepsiburada always needs a listing read that shows the price: it accepts a create whose price is out of its range or badly
//   formatted and opens the listing at price 0, stock 0 (hepsiburada-api-son.md :548-558), and names no warning for the first
//   case. The listing verification that shows it records it (RecordSeenAsync), whatever made the variant live before;
// - PTT AVM's proof is the family's answer: its tracking result may hold one row under the model barcode and no row per variant
//   (PttAvmProductPayloadRules.FamilyResultLines), and names none of them; the approval read then lists the variant itself;
// - a read that shows a price shows this one;
// - no price of the offer was recorded, marked or sent since: a newer send is never overwritten;
// - the price in force is still the one the create carried. A price changed in the panel meanwhile was never sent: it stays held as
//   a first price until the owner sends it, so this record never lets a price go by itself that did not go before.
// The stock mark is left alone: the stock still goes once by the normal rule.
internal static class CreatedOfferPrices
{
    internal readonly record struct Carried(decimal Sale, decimal? List, decimal? Quantity);

    // A variant the marketplace answered live, with the prices the read showed (null: the read names no price).
    internal sealed record Approved(Guid VariantId, decimal? ReadSale = null, decimal? ReadList = null);

    // How a marketplace's create payload names a variant and its values, the code its price/stock sends go by, whether one request
    // carries the whole model family for several cards' jobs, and whether only a read that shows the price proves it was taken.
    private sealed record Shape(Func<string, IEnumerable<(string? Key, Carried Values)>> Read, Func<ChannelListingVariant, string?> Key,
        Func<ChannelListingVariant, MarketplaceVariantLink, string?> SendCode, bool SharedSend = false, bool ProvenByReadOnly = false);

    private static readonly Dictionary<string, Shape> Shapes = new(StringComparer.Ordinal)
    {
        [PlatformCodes.Trendyol] = new(json => Items(json, "items", "barcode", "salePrice", "listPrice", "quantity"), listing => listing.ExternalBarcode, (listing, link) => link.ExternalBarcode ?? listing.ExternalBarcode),
        [PlatformCodes.Hepsiburada] = new(HepsiburadaItems, listing => listing.ExternalSku, (listing, _) => listing.ExternalBarcode, ProvenByReadOnly: true),
        [PlatformCodes.N11] = new(json => Items(json, "payload.skus", "stockCode", "salePrice", "listPrice", "quantity"), listing => listing.ExternalSku, (_, link) => link.ExternalId),
        [PlatformCodes.Pazarama] = new(json => Items(json, "products", "code", "salePrice", "listPrice", "stockCount"), listing => listing.ExternalBarcode, (_, link) => link.ExternalId),
        [PlatformCodes.PttAvm] = new(PttAvmItems, listing => listing.ExternalBarcode, (_, link) => link.ExternalId, SharedSend: true),
        [PlatformCodes.Shopify] = new(ShopifyItems, listing => listing.ExternalSku, (listing, link) => link.ExternalBarcode ?? listing.ExternalBarcode)
    };

    // Saves the caller's approval and records the prices in one transaction (the caller's own when it has one).
    public static async Task SaveAndRecordAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid productId, string payloadHash, IReadOnlyCollection<Approved> approved, CancellationToken cancellationToken)
    {
        if (approved.Count == 0 || db.Database.CurrentTransaction is not null)
        {
            await db.SaveChangesAsync(cancellationToken);
            await RecordAsync(db, tenantId, connectionId, productId, payloadHash, approved, cancellationToken);
            return;
        }
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await RecordAsync(db, tenantId, connectionId, productId, payloadHash, approved, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    // After the approval is saved and before it commits: returns how many offers took their create's price as sent.
    public static async Task<int> RecordAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid productId, string payloadHash, IReadOnlyCollection<Approved> approved, CancellationToken cancellationToken)
    {
        if (approved.Count == 0) return 0;
        // An approval check that follows an update finds no create job of its hash: nothing to record.
        var dedup = CreateKey(connectionId, productId, payloadHash);
        var job = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.JobType == MarketplaceJobTypes.ProductCreate && x.JobDedupKey == dedup)
            .OrderByDescending(x => x.CreatedAt).Select(x => new { x.Id, x.PayloadJson, x.CreatedAt }).FirstOrDefaultAsync(cancellationToken);
        if (job is null || Payload(job.PayloadJson) is not { SubmittedAt: { } submittedAt, ExternalOperationId: { Length: > 0 } operationId } payload) return 0;
        var platformCode = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId).Select(x => x.PlatformCode).SingleOrDefaultAsync(cancellationToken);
        if (platformCode is null || !Shapes.TryGetValue(platformCode, out var shape)) return 0;
        var carried = Read(shape, payload.PayloadJson);
        if (carried.Count == 0) return 0;

        var variantIds = approved.Select(x => x.VariantId).Distinct().ToArray();
        var answers = (await db.JobVariantResults.AsNoTracking().Where(x => x.TenantId == tenantId && x.JobId == job.Id && x.VariantId != null && variantIds.Contains(x.VariantId.Value)).ToListAsync(cancellationToken))
            .ToLookup(x => x.VariantId!.Value);
        var offers = await db.ChannelOffers.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && variantIds.Contains(x.VariantId) && x.LastSentSalePrice == null && x.LastPriceHash == null).ToListAsync(cancellationToken);
        if (offers.Count == 0) return 0;
        var listings = (await (from listing in db.ChannelListingVariants.AsNoTracking()
                               join profile in db.ChannelListingProfiles.AsNoTracking() on new { listing.TenantId, listing.ProfileId } equals new { profile.TenantId, ProfileId = profile.Id }
                               where listing.TenantId == tenantId && profile.ConnectionId == connectionId && profile.ProductId == productId && variantIds.Contains(listing.VariantId)
                               select listing).ToListAsync(cancellationToken)).ToLookup(x => x.VariantId);
        var links = (await db.MarketplaceVariantLinks.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && variantIds.Contains(x.VariantId)).ToListAsync(cancellationToken)).ToLookup(x => x.VariantId);
        var variants = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && variantIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, cancellationToken);
        var cards = await PriceInventoryComposer.CardPanelPricesAsync(db, tenantId, variants.Values.Select(x => x.ProductId), cancellationToken);
        var offerIds = offers.Select(x => x.Id).ToArray();
        // A price sent since the create, whatever became of it, is the newer word on what the marketplace holds.
        var pricedSince = (await db.PriceStockSendLogs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && offerIds.Contains(x.OfferId) && x.NewSalePrice != null && x.CreatedAt >= submittedAt)
            .Select(x => x.OfferId).Distinct().ToListAsync(cancellationToken)).ToHashSet();
        var siblings = shape.SharedSend ? await SharedSendsAsync(db, tenantId, connectionId, productId, job.Id, job.CreatedAt, operationId, shape, cancellationToken) : [];
        var reads = approved.GroupBy(x => x.VariantId).ToDictionary(group => group.Key, group => group.First());
        var missing = ProductBatchResultPolicy.MissingReason(MarketplaceDisplayNames.Of(platformCode, platformCode));

        // The offer's own record and its model row stand or fall together: the first-price rule asks both, so one without the other
        // would leave a price that reads as sent and is held all the same, with nothing left to complete it.
        var transaction = db.Database.CurrentTransaction ?? throw new InvalidOperationException("CreatedOfferPrices records inside the approval's transaction.");
        await transaction.CreateSavepointAsync(Savepoint, cancellationToken);
        var recorded = new List<OfferWriteCreated.CreatedSend>();
        foreach (var offer in offers)
        {
            if (pricedSince.Contains(offer.Id) || !PriceInventoryComposer.IsTry(offer) || !variants.TryGetValue(offer.VariantId, out var variant)
                || listings[offer.VariantId].FirstOrDefault() is not { } listing || links[offer.VariantId].FirstOrDefault() is not { } link
                || answers[offer.VariantId].FirstOrDefault() is not { } answer) continue;
            if (shape.Key(listing)?.Trim() is not { Length: > 0 } key || !carried.TryGetValue(key, out var values) || values.Sale <= 0) continue;
            if (siblings.Any(sent => sent.TryGetValue(key, out var other) && (other.Sale != values.Sale || other.List != values.List))) continue;
            var code = shape.SendCode(listing, link)?.Trim();
            if (string.IsNullOrEmpty(code) || offer.LastSentCode is not null && !string.Equals(offer.LastSentCode, code, StringComparison.Ordinal)) continue;
            var (_, readSale, readList) = reads[offer.VariantId];
            if (shape.ProvenByReadOnly && readSale is null) continue;
            var accepted = answer.Status == JobVariantResultPolicy.Sent
                || answer.Status == JobVariantResultPolicy.Pending && string.Equals(answer.Reason, missing, StringComparison.Ordinal) && readSale is not null;
            if (!accepted || readSale is not null && readSale != values.Sale || readList is not null && values.List is not null && readList != values.List) continue;
            var (inForceList, inForceSale) = PriceInventoryComposer.ComparisonPrices(platformCode, offer, variant, cards);
            if (inForceSale != values.Sale || values.List is { } sentList && inForceList is { } list && sentList != list) continue;

            // As every accepted line is recorded (PriceInventorySendPolicy.RecordSent): a stock sent since keeps its own values.
            var recordedList = inForceList ?? values.Sale;
            var first = offer.LastSentCode is null;
            var quantity = first ? values.Quantity : offer.LastSentQuantity;
            var sentAt = first ? submittedAt.ToUniversalTime() : offer.LastSentAt;
            var mark = PriceInventoryComposer.CurrentPriceHash(platformCode, offer);
            var written = await db.ChannelOffers.Where(x => x.TenantId == tenantId && x.Id == offer.Id && x.Version == offer.Version && x.LastSentSalePrice == null && x.LastPriceHash == null)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.LastSentCode, code)
                    .SetProperty(x => x.LastSentQuantity, quantity)
                    .SetProperty(x => x.LastSentSalePrice, values.Sale)
                    .SetProperty(x => x.LastSentListPrice, recordedList)
                    .SetProperty(x => x.LastSentAt, sentAt)
                    .SetProperty(x => x.LastPriceHash, mark)
                    .SetProperty(x => x.Version, x => x.Version + 1), cancellationToken);
            if (written == 1) recorded.Add(new(offer.Id, code, values.Sale, recordedList, first ? values.Quantity : null));
        }
        if (recorded.Count > 0 && !await OfferWriteCreated.RecordAsync(OfferWriteModel.Of(db), db, tenantId, job.Id, recorded, submittedAt, cancellationToken))
        {
            await transaction.RollbackToSavepointAsync(Savepoint, CancellationToken.None);
            return 0;
        }
        await transaction.ReleaseSavepointAsync(Savepoint, cancellationToken);
        return recorded.Count;
    }

    private const string Savepoint = "created_offer_prices";

    private static string CreateKey(Guid connectionId, Guid productId, string payloadHash) => $"product-create:{connectionId:N}:{productId:N}:{payloadHash}";

    // The Hepsiburada links a listing verification shows whose offer has no price recorded (VariantLinkBookkeeping): each with its variant
    // and the listing's price, checked against the create its listing state names. A variant whose last send was no create (imported, or
    // updated since) has none and is left out by one query.
    public static async Task RecordSeenAsync(AppDbContext db, Guid tenantId, Guid connectionId, IReadOnlyCollection<Approved> seen, CancellationToken cancellationToken)
    {
        var variantIds = seen.Select(x => x.VariantId).ToArray();
        var sends = await (from state in db.MarketplaceListingStates.AsNoTracking()
                           join variant in db.ProductVariants.AsNoTracking() on new { state.TenantId, state.VariantId } equals new { variant.TenantId, VariantId = variant.Id }
                           where state.TenantId == tenantId && state.ConnectionId == connectionId && state.PayloadHash != null && variantIds.Contains(state.VariantId)
                           select new { variant.ProductId, PayloadHash = state.PayloadHash!, state.VariantId }).ToListAsync(cancellationToken);
        if (sends.Count == 0) return;
        var keys = sends.Select(x => CreateKey(connectionId, x.ProductId, x.PayloadHash)).Distinct().ToArray();
        var creates = (await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.JobType == MarketplaceJobTypes.ProductCreate && keys.Contains(x.JobDedupKey))
            .Select(x => x.JobDedupKey).ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);
        var reads = seen.ToLookup(x => x.VariantId);
        foreach (var send in sends.Where(x => creates.Contains(CreateKey(connectionId, x.ProductId, x.PayloadHash))).GroupBy(x => (x.ProductId, x.PayloadHash)))
            await RecordAsync(db, tenantId, connectionId, send.Key.ProductId, send.Key.PayloadHash, [.. send.Select(x => reads[x.VariantId].First())], cancellationToken);
    }

    // PTT AVM takes a model family once: the cards' other jobs follow that send (the same operation id) with a body of their own that
    // was never sent. Which of them went is not kept, so all must agree on a variant's price. Only the jobs of the family's cards are
    // looked up, by their key's prefix (IX_jobs_TenantId_JobType_JobDedupKey_prefix; a retired key keeps it), not every
    // create of the connection. Shopify needs none of it: a job follows only a send of its own payload hash, prices included.
    private static async Task<List<Dictionary<string, Carried>>> SharedSendsAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid cardId, Guid jobId,
        DateTimeOffset createdAt, string operationId, Shape shape, CancellationToken cancellationToken)
    {
        var productIds = await ProductFamilyScope.CardFamilyIdsAsync(db, tenantId, cardId, cancellationToken);
        var (from, to) = (createdAt.AddDays(-1), createdAt.AddDays(1));
        var sends = new List<Dictionary<string, Carried>>();
        foreach (var productId in productIds)
        {
            var prefix = $"product-create:{connectionId:N}:{productId:N}:";
            var payloads = await db.IntegrationJobs.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.JobType == MarketplaceJobTypes.ProductCreate && x.JobDedupKey.StartsWith(prefix) && x.Id != jobId && x.CreatedAt >= from && x.CreatedAt <= to)
                .Select(x => x.PayloadJson).ToListAsync(cancellationToken);
            sends.AddRange(payloads.Select(Payload).OfType<ProductPublicationJobPayload>().Where(x => string.Equals(x.ExternalOperationId, operationId, StringComparison.Ordinal)).Select(x => Read(shape, x.PayloadJson)));
        }
        return sends;
    }

    private static ProductPublicationJobPayload? Payload(string json)
    {
        try { return JsonSerializer.Deserialize<ProductPublicationJobPayload>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }); }
        catch (JsonException) { return null; }
    }

    // The payload's values by the marketplace's key; a key named twice is not known, a body that cannot be read holds nothing.
    internal static Dictionary<string, Carried> Read(string platformCode, string payloadJson) => Read(Shapes[platformCode], payloadJson);

    private static Dictionary<string, Carried> Read(Shape shape, string payloadJson)
    {
        try
        {
            return shape.Read(payloadJson).Where(x => !string.IsNullOrWhiteSpace(x.Key)).GroupBy(x => x.Key!.Trim(), StringComparer.OrdinalIgnoreCase).Where(group => group.Count() == 1)
                .ToDictionary(group => group.Key, group => group.Single().Values, StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException) { return []; }
    }

    private static IEnumerable<(string? Key, Carried Values)> Items(string json, string path, string key, string sale, string list, string quantity)
    {
        using var document = JsonDocument.Parse(json);
        var element = document.RootElement;
        foreach (var name in path.Split('.')) element = Property(element, name);
        return [.. Array(element).Select(item => (Text(item, key), new Carried(RemoteJson.NumberDecimal(item, sale) ?? 0m, RemoteJson.NumberDecimal(item, list), RemoteJson.NumberDecimal(item, quantity))))];
    }

    // The import file carries one price, no list price, written with a comma ("975,00").
    private static IEnumerable<(string? Key, Carried Values)> HepsiburadaItems(string json)
    {
        using var document = JsonDocument.Parse(json);
        return [.. Array(document.RootElement).Select(item => Property(item, "attributes")).Select(item => (Text(item, "merchantSku"),
            new Carried(decimal.TryParse(Text(item, "price"), NumberStyles.AllowDecimalPoint, CultureInfo.GetCultureInfo("tr-TR"), out var sale) ? sale : 0m, null, RemoteJson.ParseDecimal(Text(item, "stock")))))];
    }

    // One VAT-inclusive price; a variant's own is the product's plus its difference. Its stock is not known from here: a variant PTT AVM
    // already held went with the stock PTT AVM had (PttAvmProductPayloadRules.MergeVariants).
    private static IEnumerable<(string? Key, Carried Values)> PttAvmItems(string json) =>
        PttAvmProductPayloadRules.Read(json, out _) is not { } draft ? []
        : draft.Variants is { Count: > 0 } variants ? variants.Select(variant => ((string?)variant.Barcode, new Carried(draft.PriceWithVat + variant.PriceDifference, null, null)))
        : [(draft.Barcode, new Carried(draft.PriceWithVat, null, draft.Quantity))];

    // compareAtPrice is the list price, null when it equals the price.
    private static IEnumerable<(string? Key, Carried Values)> ShopifyItems(string json)
    {
        using var document = JsonDocument.Parse(json);
        return [.. Array(Property(document.RootElement, "variants")).Select(item => (Text(item, "sku"),
            new Carried(RemoteJson.Decimal(item, "price") ?? 0m, RemoteJson.Decimal(item, "compareAtPrice") ?? RemoteJson.Decimal(item, "price"), RemoteJson.NumberDecimal(item, "inventoryQuantity"))))];
    }

    // What a listing page shows of a marketplace id: its prices, none when the page does not name them or names the id with two.
    internal static Approved Listed(Guid variantId, string externalId, IReadOnlyList<RemoteCatalogProduct> page)
    {
        var prices = page.Where(product => !product.IsPendingApproval).SelectMany(product => product.Variants)
            .Where(variant => string.Equals(variant.ExternalVariantId?.Trim(), externalId, StringComparison.Ordinal))
            .Select(variant => (variant.SalePrice, variant.ListPrice)).Distinct().ToList();
        return prices.Count == 1 ? new(variantId, prices[0].SalePrice, prices[0].ListPrice) : new(variantId);
    }

    // What an approval's status answer shows. Only Pazarama's names the prices: another marketplace's raw text is not read.
    internal static Approved Read(Guid variantId, string platformRead, bool namesPrices)
    {
        var (sale, list) = namesPrices ? PazaramaReadPrice(platformRead) : (null, null);
        return new(variantId, sale, list);
    }

    // The approved and unapproved lists name the prices as numbers, or as {"value": …} (PazaramaProductMapper).
    private static (decimal? Sale, decimal? List) PazaramaReadPrice(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            decimal? Amount(string name) => Property(document.RootElement, name) is var value && value.ValueKind == JsonValueKind.Object ? RemoteJson.Decimal(value, "value") : RemoteJson.Decimal(value);
            return (Amount("salePrice"), Amount("listPrice"));
        }
        catch (JsonException) { return (null, null); }
    }

    private static JsonElement Property(JsonElement element, string name) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;
    private static IEnumerable<JsonElement> Array(JsonElement element) => element.ValueKind == JsonValueKind.Array ? element.EnumerateArray() : [];
    private static string? Text(JsonElement element, string name) => Property(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
}
