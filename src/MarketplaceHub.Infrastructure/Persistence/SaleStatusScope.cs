using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// What "Satışa Aç / Satışa Kapat" on one marketplace means for the selected cards: the units to ask for (SaleStatusUnit), with
// the state the marketplace last listed and the requests still on their way. Reads only. The preview counts from it and the
// request queues from it, so the window and the job never disagree.
internal sealed class SaleStatusScope(AppDbContext db)
{
    internal const int MaxCards = 1000;
    internal const int MaxModels = 250;

    internal const string On = ListingSaleState.OnSale;
    internal const string Off = ListingSaleState.OffSale;

    // A model of the selection: its cards as the products page groups them, and the ones that were selected.
    internal sealed record Model(int Index, string Label, Guid? FamilyId, IReadOnlyList<Guid> Cards, IReadOnlySet<Guid> Selected);

    internal sealed record Selection(IReadOnlyList<Model> Models, IReadOnlyDictionary<Guid, ProductStatus> Statuses)
    {
        public int CardCount => Models.Sum(model => model.Selected.Count);
        public bool Sellable(Guid card) => Statuses.TryGetValue(card, out var status) && status == ProductStatus.Active;
    }

    // State: ON_SALE or OFF_SALE when the marketplace lists every linked variant so (as its switch goes: SaleStatusPlatform.
    // SwitchState), null when they differ, one is unknown or a request came after the read. OpenBlocked: none of its selected cards
    // is for sale in the panel.
    internal sealed record Target(SaleStatusUnit Unit, IReadOnlySet<int> Models, int SelectedCards, int ExtraCards, int Variants, string? State, bool OpenBlocked);

    // WithoutNumber: selected models nothing can be asked for (no product number, no code on any link). WithoutCode: linked variants
    // of the selected cards whose link holds no code to send; they are left out and the window says how many.
    internal sealed record Scope(IReadOnlyList<Target> Targets, IReadOnlySet<int> NotLinked, IReadOnlySet<int> WithoutNumber, int WithoutCode = 0);

    // Code: what a request names the listing by (SaleStatusPlatforms.CodeOf), null when the link holds none. Switch: the listed
    // sale state as the panel's switch reads it.
    private sealed record Link(Guid CardId, Guid VariantId, string? Code, string? Switch, DateTimeOffset? ReadAt, string? Request, DateTimeOffset? RequestedAt)
    {
        public string? Settled => RequestedAt is { } asked && (ReadAt is not { } read || read < asked) ? null : Switch;
    }

    internal async Task<ServiceResult<Selection>> SelectAsync(Guid tenantId, IReadOnlyList<Guid>? productIds, CancellationToken cancellationToken)
    {
        var selected = (productIds ?? []).Where(id => id != Guid.Empty).Distinct().ToArray();
        if (selected.Length == 0) return ServiceResult<Selection>.Fail("VALIDATION_FAILED", "En az bir ürün seçin.", 422);
        if (selected.Length > MaxCards) return TooMany();
        var known = (await db.Products.AsNoTracking().Where(x => x.TenantId == tenantId && selected.Contains(x.Id)).Select(x => x.Id).ToListAsync(cancellationToken)).ToHashSet();
        if (known.Count == 0) return ServiceResult<Selection>.Fail("RESOURCE_NOT_FOUND", "Seçili ürünler bulunamadı.", 404);
        var composer = new PriceInventoryComposer(db);
        var covered = new HashSet<Guid>();
        var families = new List<Guid[]>();
        foreach (var productId in selected.Where(known.Contains))
        {
            if (covered.Contains(productId)) continue;
            var family = await composer.ProductFamilyScopeAsync(tenantId, productId, cancellationToken) ?? [productId];
            families.Add(family);
            covered.UnionWith(family);
            if (families.Count > MaxModels) return TooMany();
        }
        // A draft sibling is left out of its family's scope, but one that was selected itself still counts as selected.
        var cardIds = covered.Union(known).ToArray();
        var cards = await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && cardIds.Contains(x.Id))
            .Select(x => new { x.Id, x.Title, x.FamilyId, x.Status }).ToDictionaryAsync(x => x.Id, cancellationToken);
        var codes = (await db.ProductVariants.AsNoTracking()
                .Where(x => x.TenantId == tenantId && cardIds.Contains(x.ProductId) && x.ModelCode != null && x.ModelCode != "")
                .OrderBy(x => x.SortOrder).ThenBy(x => x.Id)
                .Select(x => new { x.ProductId, x.ModelCode }).ToListAsync(cancellationToken))
            .GroupBy(x => x.ProductId).ToDictionary(group => group.Key, group => group.First().ModelCode!.Trim());
        var models = families.Select((family, index) =>
        {
            var lead = family.FirstOrDefault(codes.ContainsKey, family[0]);
            return new Model(index, codes.GetValueOrDefault(lead) ?? cards.GetValueOrDefault(family[0])?.Title ?? "Ürün", cards.GetValueOrDefault(family[0])?.FamilyId, family, family.Where(known.Contains).ToHashSet());
        }).ToList();
        return ServiceResult<Selection>.Ok(new(models, cards.ToDictionary(x => x.Key, x => x.Value.Status)));
    }

    private static ServiceResult<Selection> TooMany() =>
        ServiceResult<Selection>.Fail("SALE_STATUS_TOO_MANY", $"Bir seferde en fazla {MaxModels} model ({MaxCards} ürün kartı) satışa açılıp kapatılabilir; seçimi küçültün.", 422);

    internal async Task<Scope> ReadAsync(Guid tenantId, Guid connectionId, SaleStatusPlatform platform, Selection selection, CancellationToken cancellationToken)
    {
        var links = await LinksAsync(tenantId, connectionId, platform, selection.Models.SelectMany(model => model.Cards).Distinct().ToArray(), cancellationToken);
        var linked = links.Select(link => link.CardId).ToHashSet();
        var notLinked = selection.Models.Where(model => !model.Selected.Any(linked.Contains)).Select(model => model.Index).ToHashSet();
        if (!platform.WholeFamily)
        {
            var byCard = links.ToLookup(link => link.CardId);
            var targets = selection.Models.SelectMany(model => model.Selected.Where(linked.Contains).Order()
                .SelectMany(card => CardTargets(model, card, [.. byCard[card].Where(link => link.Code is not null)], !selection.Sellable(card)))).ToList();
            // A link without a code to send is never guessed: it is counted, and a model with nothing else is one that cannot be asked.
            var selected = selection.Models.SelectMany(model => model.Selected).ToHashSet();
            var withoutCode = links.Count(link => link.Code is null && selected.Contains(link.CardId));
            var withoutNumber = selection.Models.Where(model => !notLinked.Contains(model.Index) && !targets.Any(target => target.Models.Contains(model.Index))).Select(model => model.Index).ToHashSet();
            return new(targets, notLinked, withoutNumber, withoutCode);
        }
        return await FamilyScopeAsync(tenantId, connectionId, platform, selection, links, linked, notLinked, cancellationToken);
    }

    // One card's barcodes, at most a hundred a call (the adapter's own limit).
    internal const int MaxCodesPerUnit = 100;

    // One card's codes, each once (two links holding one barcode send it once and both count as variants), at most a hundred a call.
    private static IEnumerable<Target> CardTargets(Model model, Guid card, IReadOnlyList<Link> links, bool openBlocked) =>
        links.GroupBy(link => link.Code!, StringComparer.OrdinalIgnoreCase).OrderBy(group => group.Key, StringComparer.Ordinal).Chunk(MaxCodesPerUnit).Select((chunk, index) =>
            new Target(new SaleStatusUnit(index == 0 ? $"{card:N}" : $"{card:N}-{index + 1}", model.Label, [.. chunk.Select(group => group.Key)], chunk[0].Key, [card]),
                new HashSet<int> { model.Index }, 1, 0, chunk.Sum(group => group.Count()), StateOf([.. chunk.SelectMany(group => group)]), openBlocked));

    private static string? StateOf(IReadOnlyCollection<Link> links)
    {
        var states = links.Select(link => link.Settled).Distinct().ToList();
        return states.Count == 1 ? states[0] : null;
    }

    // PTT AVM and Shopify: the model's one product, by its number (UrunId, Shopify's product id: SaleStatusPlatform.ProductNumber):
    // the card's own product link, else the one its colours share, else
    // the model's link an import recorded, else the product kept under its model code. Colours share a product only when it is kept
    // under that code, as the price and stock send takes it (PttAvmPriceInventoryBuild.PttAvmProductCodesAsync): one kept under another
    // code is a single colour's own. A card whose colours hang on several products and that names none is not guessed.
    private async Task<Scope> FamilyScopeAsync(Guid tenantId, Guid connectionId, SaleStatusPlatform platform, Selection selection, List<Link> links, HashSet<Guid> linked, HashSet<int> notLinked, CancellationToken cancellationToken)
    {
        var cardIds = selection.Models.SelectMany(model => model.Cards).Distinct().ToArray();
        var numbers = await db.MarketplaceProductLinks.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && cardIds.Contains(x.ProductId))
            .ToDictionaryAsync(x => x.ProductId, x => (Id: x.ExternalId, Code: x.ExternalCode), cancellationToken);
        // The products kept under the selected models' codes, whichever card names them (another brand's card of the same code).
        var labels = selection.Models.Select(model => model.Label).Distinct().ToArray();
        var byCode = (await db.MarketplaceProductLinks.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ExternalCode != null && labels.Contains(x.ExternalCode))
                .Select(x => new { x.ExternalId, x.ExternalCode }).ToListAsync(cancellationToken))
            .GroupBy(x => x.ExternalCode!, StringComparer.Ordinal).Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => (Id: group.First().ExternalId, Code: (string?)group.Key), StringComparer.Ordinal);
        var withoutNumber = new HashSet<int>();
        var groups = new Dictionary<string, (string? Code, string Label, HashSet<int> Models, HashSet<Guid> Cards)>(StringComparer.Ordinal);
        // Each product's ids as the links hold them (a Shopify id may be stored as its global id): a card linked to one of them is no
        // other product's.
        var held = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var model in selection.Models.Where(model => !notLinked.Contains(model.Index)))
        {
            var own = model.Cards.Where(numbers.ContainsKey).Select(card => numbers[card]).DistinctBy(x => x.Id).ToList();
            var carriesModel = own.Count == 1 && (string.IsNullOrWhiteSpace(own[0].Code) || string.Equals(own[0].Code!.Trim(), model.Label, StringComparison.OrdinalIgnoreCase));
            (string Id, string? Code)? shared = carriesModel ? own[0]
                : own.Count <= 1 && await MarketplaceModelLinks.ForCardAsync(db, tenantId, connectionId, model.FamilyId, cancellationToken) is { } modelLink ? (modelLink.ExternalId, modelLink.ExternalCode)
                : own.Count == 0 && byCode.TryGetValue(model.Label, out var named) ? named
                : null;
            foreach (var card in model.Cards.Where(linked.Contains))
            {
                var number = numbers.TryGetValue(card, out var cardNumber) ? cardNumber : shared;
                if (platform.ProductNumber(number?.Id) is not { } id)
                {
                    if (model.Selected.Contains(card)) withoutNumber.Add(model.Index);
                    continue;
                }
                if (!groups.TryGetValue(id, out var group)) groups[id] = group = (number!.Value.Code, model.Label, [], []);
                (held.TryGetValue(id, out var raw) ? raw : held[id] = new HashSet<string>(StringComparer.Ordinal)).Add(number!.Value.Id.Trim());
                group.Models.Add(model.Index);
                group.Cards.Add(card);
            }
        }
        var selected = selection.Models.SelectMany(model => model.Selected).ToHashSet();
        foreach (var id in groups.Where(group => !group.Value.Cards.Any(selected.Contains)).Select(group => group.Key).ToList()) groups.Remove(id);
        await AddOtherModelsAsync(tenantId, connectionId, platform, cardIds, groups, [.. groups.Keys.SelectMany(id => held[id])], links, cancellationToken);
        var byCard = links.ToLookup(link => link.CardId);
        var targets = groups.OrderBy(group => group.Value.Label, StringComparer.Ordinal).ThenBy(group => group.Key.Length).ThenBy(group => group.Key, StringComparer.Ordinal).Select(group =>
        {
            var linksHeld = group.Value.Cards.SelectMany(card => byCard[card]).ToList();
            var chosen = group.Value.Cards.Where(selected.Contains).ToList();
            var key = group.Key;
            var code = string.IsNullOrWhiteSpace(group.Value.Code) ? group.Value.Label : group.Value.Code.Trim();
            return new Target(new SaleStatusUnit(key, group.Value.Label, [key], code, [.. group.Value.Cards.Order()]), group.Value.Models, chosen.Count, group.Value.Cards.Count - chosen.Count,
                linksHeld.Count, StateOf(linksHeld), !chosen.Any(selection.Sellable));
        }).ToList();
        withoutNumber.ExceptWith(targets.SelectMany(target => target.Models));
        return new(targets, notLinked, withoutNumber);
    }

    // The product's cards outside the selected models open and close with it too: another panel model an import recorded under it
    // (MarketplaceModelLinks), and every other linked card of its model code (another brand's card, a colour kept as a draft), which
    // the import links to it and the stock resend counts by the same code. A card linked to another product is never one.
    private async Task AddOtherModelsAsync(Guid tenantId, Guid connectionId, SaleStatusPlatform platform, Guid[] loaded, Dictionary<string, (string? Code, string Label, HashSet<int> Models, HashSet<Guid> Cards)> groups,
        IReadOnlyCollection<string> held,
        List<Link> links, CancellationToken cancellationToken)
    {
        var ids = groups.Keys.Union(held, StringComparer.Ordinal).ToArray();
        var idByCode = groups.Where(group => !string.IsNullOrWhiteSpace(group.Value.Code)).GroupBy(group => group.Value.Code!.Trim(), StringComparer.Ordinal)
            .Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.First().Key, StringComparer.Ordinal);
        var codes = idByCode.Keys.ToArray();
        var sameCode = await db.ProductVariants.AsNoTracking()
            .Where(variant => variant.TenantId == tenantId && variant.ModelCode != null && codes.Contains(variant.ModelCode.Trim()) && !loaded.Contains(variant.ProductId)
                && !db.MarketplaceProductLinks.Any(own => own.TenantId == tenantId && own.ConnectionId == connectionId && own.ProductId == variant.ProductId && !ids.Contains(own.ExternalId)))
            .Select(variant => new { Code = variant.ModelCode!.Trim(), variant.ProductId }).Distinct().ToListAsync(cancellationToken);
        var recorded = await (from modelLink in db.MarketplaceModelLinks.AsNoTracking()
                              join product in db.Products.AsNoTracking() on new { modelLink.TenantId, ModelId = (Guid?)modelLink.ModelId } equals new { product.TenantId, ModelId = product.FamilyId }
                              where modelLink.TenantId == tenantId && modelLink.ConnectionId == connectionId && ids.Contains(modelLink.ExternalId) && !loaded.Contains(product.Id)
                              select new { modelLink.ExternalId, product.Id }).ToListAsync(cancellationToken);
        var others = recorded.Select(x => (Number: platform.ProductNumber(x.ExternalId), Card: x.Id)).Concat(sameCode.Select(x => (Number: (string?)idByCode[x.Code], Card: x.ProductId))).Distinct().ToList();
        if (others.Count == 0) return;
        var added = await LinksAsync(tenantId, connectionId, platform, others.Select(x => x.Card).Distinct().ToArray(), cancellationToken);
        links.AddRange(added);
        var linked = added.Select(link => link.CardId).ToHashSet();
        foreach (var (number, card) in others)
            if (number is { } id && linked.Contains(card) && groups.TryGetValue(id, out var group)) group.Cards.Add(card);
    }

    // The links that name a listing the marketplace holds: not one it no longer knows, nor one the owner took apart.
    private async Task<List<Link>> LinksAsync(Guid tenantId, Guid connectionId, SaleStatusPlatform platform, Guid[] cardIds, CancellationToken cancellationToken) =>
        [.. (await (from link in db.MarketplaceVariantLinks.AsNoTracking()
                    join variant in db.ProductVariants.AsNoTracking() on new { link.TenantId, Id = link.VariantId } equals new { variant.TenantId, variant.Id }
                    where link.TenantId == tenantId && link.ConnectionId == connectionId && cardIds.Contains(variant.ProductId) && !link.ExternalId.StartsWith(MarketplaceVariantLinkHealth.ListingPlaceholderPrefix)
                        && (link.HealthStatus == null || link.HealthStatus != MarketplaceVariantLinkHealth.NotFound && link.HealthStatus != MarketplaceVariantLinkHealth.Rejected
                            && link.HealthStatus != MarketplaceVariantLinkHealth.Unlinked)
                    select new { variant.ProductId, link.VariantId, link.ExternalId, link.ExternalBarcode, link.SaleState, link.SaleStateReason, link.SaleStateReadAt, link.PanelSaleRequest, link.PanelSaleRequestedAt })
                .ToListAsync(cancellationToken))
            .Select(x => new Link(x.ProductId, x.VariantId, SaleStatusPlatforms.CodeOf(platform, x.ExternalId, x.ExternalBarcode), platform.SwitchState(x.SaleState, x.SaleStateReason), x.SaleStateReadAt,
                x.PanelSaleRequest, x.PanelSaleRequestedAt))];

    // The codes of the connection's open sale-status jobs the marketplace was not asked about yet, or whose answer it still works
    // on (a Trendyol batch), with what is asked. A job that stopped (blocked, left for review) still counts with the batches it sent
    // and nobody answered yet, for PendingWait after they went (StillPending): a new click must not send them a second time.
    internal async Task<IReadOnlyList<(Guid JobId, string Code, bool Close)>> WaitingAsync(Guid tenantId, Guid connectionId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var jobs = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.JobType == MarketplaceJobTypes.ProductArchive
                && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled
                    || (x.Status == JobStatus.Blocked || x.Status == JobStatus.ManualReview) && x.PayloadJson.Contains(SaleStatusUnitResults.Pending)))
            .OrderBy(x => x.CreatedAt).Select(x => new { x.Id, x.PayloadJson, Open = x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled })
            .ToListAsync(cancellationToken);
        return [.. jobs.Select(job => (job.Id, job.Open, Payload: Read(job.PayloadJson))).Where(job => job.Payload is not null)
            .SelectMany(job => (job.Open ? UnaskedCodes(job.Payload!) : PendingCodes(job.Payload!, now)).Select(code => (job.Id, code, job.Payload!.Close)))];
    }

    internal static IEnumerable<string> UnaskedCodes(SaleStatusJobPayload payload) =>
        payload.Units is { } units ? units.Where(unit => unit.Result is null or SaleStatusUnitResults.Pending).SelectMany(unit => unit.Codes) : payload.SaleStatusBarcodes;

    private static IEnumerable<string> PendingCodes(SaleStatusJobPayload payload, DateTimeOffset now) =>
        (payload.Units ?? []).Where(unit => StillPending(unit, jobOpen: false, now)).SelectMany(unit => unit.Codes);

    // A sent request whose answer is not in yet holds its codes while its job runs, or for PendingWait after it went: a stopped job's
    // older one holds nothing any more (its job says what became of it), and a dead or cancelled job never does.
    internal static bool StillPending(SaleStatusUnit unit, bool jobOpen, DateTimeOffset now) =>
        unit.Result == SaleStatusUnitResults.Pending && (jobOpen || unit.AnsweredAt is { } sent && now - sent < SaleStatusJobService.PendingWait);

    internal static SaleStatusJobPayload? Read(string payloadJson)
    {
        if (!payloadJson.Contains("\"SaleStatusBarcodes\"", StringComparison.Ordinal)) return null;
        try { return JsonSerializer.Deserialize<SaleStatusJobPayload>(payloadJson, JsonOptions); }
        catch (JsonException) { return null; }
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    // R3: where the panel's own product write opens the product it writes (ProductWriteReopens: PTT AVM's Active=true, Shopify's
    // "status":"ACTIVE"), one the
    // owner closed from the panel goes without that, whichever colour card is published; a product the marketplace closed by itself
    // is sent as it always was. A marketplace whose product writes never touch the sale state (Trendyol's archive) needs nothing.
    internal static async Task<string> KeptSaleStateAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid productId, string? platformCode, string payloadJson, CancellationToken cancellationToken)
    {
        if (SaleStatusPlatforms.Of(platformCode) is not { ProductWriteReopens: not SaleStatusReopeningWrite.None } platform) return payloadJson;
        var cards = platform.WholeFamily ? await new PriceInventoryComposer(db).ProductFamilyScopeAsync(tenantId, productId, cancellationToken) ?? [productId] : [productId];
        var asked = await (from link in db.MarketplaceVariantLinks.AsNoTracking()
                           join variant in db.ProductVariants.AsNoTracking() on new { link.TenantId, Id = link.VariantId } equals new { variant.TenantId, variant.Id }
                           where link.TenantId == tenantId && link.ConnectionId == connectionId && cards.Contains(variant.ProductId) && link.PanelSaleRequest == Off
                           select new { link.PanelSaleRequest, link.PanelSaleRequestedAt, link.SaleState, link.SaleStateReason, link.SaleStateReadAt }).ToListAsync(cancellationToken);
        return asked.Any(link => PanelSaleRequests.ClosedFromPanel(link.PanelSaleRequest, link.PanelSaleRequestedAt, platform.SwitchState(link.SaleState, link.SaleStateReason), link.SaleStateReadAt))
            ? KeepClosed(platform, payloadJson)
            : payloadJson;
    }

    // The platform's own way of leaving the sale state out of a product write (SaleStatusPlatform.ProductWriteReopens).
    private static string KeepClosed(SaleStatusPlatform platform, string payloadJson) => platform.ProductWriteReopens switch
    {
        SaleStatusReopeningWrite.ActiveFlag => PttAvmProductPayloadRules.KeepSaleState(payloadJson),
        SaleStatusReopeningWrite.StatusField => Adapters.Shopify.ShopifySaleStatus.KeepSaleState(payloadJson),
        _ => throw new InvalidOperationException($"{platform.Code}: a product write that opens a closed product needs its way of keeping it closed.")
    };

    // The status a product pull leaves an offer in. Where the marketplace is seen to take price and stock of a closed product (PTT
    // AVM), reading it closed does not stop its sends: it may be opened again on the marketplace's own panel. Elsewhere a closed
    // listing pauses them, as it always did.
    internal static async Task<string> PulledOfferStatusAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid variantId, string? platformCode, string? current, bool closedThere, CancellationToken cancellationToken)
    {
        var stops = closedThere && !(current == "ACTIVE" && SaleStatusPlatforms.Of(platformCode) is { ClosedTakesPriceStock: true });
        return stops || current == "INACTIVE" && await PausedByPanelAsync(db, tenantId, connectionId, variantId, cancellationToken) ? "INACTIVE" : "ACTIVE";
    }

    // Why a product write of a marketplace that needs an active offer for every variant (Hepsiburada, n11) cannot go: where some of
    // them are paused (INACTIVE: the product is closed for sale there, from the panel or on the marketplace, and its price and stock
    // wait), the owner is told so and how to go on, instead of being sent to look for an offer that is there.
    // locative: the suffix that puts the store's name in "-de" ("'da" for Hepsiburada, "'de" for N11).
    internal static async Task<string> OfferRequiredMessageAsync(AppDbContext db, Guid tenantId, Guid connectionId, IReadOnlyCollection<Guid> variantIds, string platformCode, string locative,
        CancellationToken cancellationToken)
    {
        var store = MarketplaceDisplayNames.Of(platformCode, platformCode);
        var paused = await db.ChannelOffers.AsNoTracking()
            .CountAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && variantIds.Contains(x.VariantId) && x.Status == "INACTIVE", cancellationToken);
        return paused == 0
            ? $"Her varyant için etkin {store} fiyat teklifi gerekir."
            : $"Her varyant için etkin {store} fiyat teklifi gerekir; {paused} varyantın teklifi duraklatılmış, ürün {store}{locative} satışa kapalı olabilir, önce Pazaryerinde Satışa Aç ile açıp sonra güncelleyin.";
    }

    // Whether an offer is paused because the owner closed its product from the panel on a marketplace that takes no price or
    // stock while closed: a product import, whose read may not say that it is closed, must not bring its sends back.
    internal static async Task<bool> PausedByPanelAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid variantId, CancellationToken cancellationToken)
    {
        var asked = await (from link in db.MarketplaceVariantLinks.AsNoTracking()
                           join connection in db.PlatformConnections.AsNoTracking() on new { link.TenantId, Id = link.ConnectionId } equals new { connection.TenantId, connection.Id }
                           where link.TenantId == tenantId && link.ConnectionId == connectionId && link.VariantId == variantId && link.PanelSaleRequest == Off
                           select new { connection.PlatformCode, link.PanelSaleRequest, link.PanelSaleRequestedAt, link.SaleState, link.SaleStateReason, link.SaleStateReadAt }).SingleOrDefaultAsync(cancellationToken);
        return asked is not null && SaleStatusPlatforms.Of(asked.PlatformCode) is { PausesPriceStock: true } platform
            && PanelSaleRequests.ClosedFromPanel(asked.PanelSaleRequest, asked.PanelSaleRequestedAt, platform.SwitchState(asked.SaleState, asked.SaleStateReason), asked.SaleStateReadAt);
    }
}
