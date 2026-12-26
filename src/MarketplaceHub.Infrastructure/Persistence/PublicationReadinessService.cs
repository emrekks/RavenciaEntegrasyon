using System.Data.Common;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The publish windows' readiness read: every asked card on every asked store, answered by Yayınla's own build in check-only mode
// (CatalogPublicationService.CheckAsync). It adds nothing of its own to the rules; it only plans the price rows a first send
// writes (PublicationOfferPlan) and turns each refusal into a gap (PublicationGapCatalog).
internal sealed class PublicationReadinessService(AppDbContext db, CatalogPublicationService publication) : IPublicationReadinessService
{
    public async Task<ServiceResult<PublicationReadinessView>> ReadAsync(Guid tenantId, PublicationReadinessRequest request, CancellationToken cancellationToken)
    {
        var productIds = (request.ProductIds ?? []).Where(id => id != Guid.Empty).Distinct().ToList();
        var connectionIds = (request.ConnectionIds ?? []).Where(id => id != Guid.Empty).Distinct().ToList();
        if (connectionIds.Count == 0) return Fail("En az bir mağaza seçin.");
        if (productIds.Count > PublicationReadinessPolicy.MaxProducts) return Fail($"Yayın hazırlığı tek seferde en çok {PublicationReadinessPolicy.MaxProducts} ürün kartı için okunur.");
        if (connectionIds.Count > PublicationReadinessPolicy.MaxConnections) return Fail($"Yayın hazırlığı tek seferde en çok {PublicationReadinessPolicy.MaxConnections} mağaza için okunur.");
        var connections = (await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && connectionIds.Contains(x.Id)).ToListAsync(cancellationToken))
            .OrderBy(x => connectionIds.IndexOf(x.Id)).ToList();

        var items = new List<PublicationReadinessItem>();
        if (productIds.Count == 0)
        {
            foreach (var connection in connections)
            {
                var run = new PublicationDryRun(new Dictionary<Guid, ChannelOffer>());
                await publication.CheckUnsavedAsync(connection, request.BrandId, run, cancellationToken);
                items.Add(new(null, connection.Id, StateOf(run), GapsOf(run, request.BrandId, null)));
            }
            return ServiceResult<PublicationReadinessView>.Ok(new(items));
        }

        var scope = await LoadScopeAsync(tenantId, productIds, connections.Any(connection => CatalogPublicationService.SendsModelFamily(connection.PlatformCode)), cancellationToken);
        // What the cards share is asked once (PublicationSharedReads), and where they stand is read for all of them together.
        var shared = new PublicationSharedReads();
        var running = await publication.RunningPublicationWorkAsync(tenantId, connectionIds, cancellationToken);
        foreach (var connection in connections)
        {
            var states = await PublicationCardStates.LoadAsync(db, connection, running, productIds, scope.Variants, request.Bulk, cancellationToken);
            var plans = scope.Members.ToDictionary(member => member.Id, member => scope.Plan(connection, member, request.PricesFromCard));
            // PTT AVM and Shopify send a model family as one product: its cards share that one build, and nothing else.
            var sendsFamily = CatalogPublicationService.SendsModelFamily(connection.PlatformCode);
            var listedCategories = sendsFamily ? await ListedCategoriesAsync(connection, productIds, cancellationToken) : [];
            var families = new Dictionary<ProductFamilyInputs, SharedFamilyBuild>();
            foreach (var card in scope.Cards)
            {
                // Only active cards are sent and priced (a draft or an archived one is refused by itself, and is no part of its family's product).
                List<CatalogCard> sent = card.Status != ProductStatus.Active ? [] : sendsFamily ? scope.FamilyOf(card) : [card];
                var run = NewRun();
                SharedFamilyBuild? family = null;
                if (sendsFamily && sent.Count > 0)
                {
                    var inputs = scope.InputsOf(card, listedCategories.GetValueOrDefault(card.Id));
                    if (!families.TryGetValue(inputs, out family)) families[inputs] = family = new(NewRun());
                }
                var (state, leftOut) = await publication.CheckAsync(card, connection, states, run, cancellationToken, family);
                var gaps = state == PublicationReadinessStates.Blocked ? GapsOf(run, card.BrandId, card.CategoryId) : [];
                items.Add(new(card.Id, connection.Id, state, [.. gaps, .. LeftOutVariants(run, card), .. Warnings(connection, card, leftOut)]));

                // A run knows the price rows the send would find, and why one of them cannot be made.
                PublicationDryRun NewRun()
                {
                    var planned = new PublicationDryRun(sent.SelectMany(member => plans[member.Id].Offers).ToDictionary(offer => offer.VariantId), shared);
                    foreach (var refusal in sent.Select(member => plans[member.Id].Refusal).OfType<ServiceError>()) planned.Note(refusal);
                    return planned;
                }
            }
        }
        return ServiceResult<PublicationReadinessView>.Ok(new(items));
    }

    public async Task<PublicationGap?> GapOfAsync(Guid tenantId, Guid productId, ServiceError refusal, CancellationToken cancellationToken)
    {
        if (PublicationGapCatalog.StateCodes.ContainsKey(refusal.Code)) return null;
        // The refusal is the answer the person waits for; the gap only adds what the fix opens with. A database that fails this
        // read must not turn the refusal into a server error, so the refusal then goes without it.
        try
        {
            var card = await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && x.Id == productId).Select(x => new { x.BrandId, x.CategoryId }).SingleOrDefaultAsync(cancellationToken);
            return PublicationGapCatalog.Of(refusal, card?.BrandId, card?.CategoryId);
        }
        catch (DbException) { return null; }
        catch (InvalidOperationException) { return null; } // EF's own form of a broken connection (DatabaseFaults)
    }

    // The category each card's own listing record holds on the store (PTT AVM refuses a card whose record names another one).
    private Task<Dictionary<Guid, string?>> ListedCategoriesAsync(PlatformConnection connection, List<Guid> productIds, CancellationToken cancellationToken) =>
        db.ChannelListingProfiles.AsNoTracking()
            .Where(x => x.TenantId == connection.TenantId && x.ConnectionId == connection.Id && productIds.Contains(x.ProductId))
            .ToDictionaryAsync(x => x.ProductId, x => x.ExternalCategoryId, cancellationToken);

    private static string StateOf(PublicationDryRun run) => run.Refusals.Count > 0 ? PublicationReadinessStates.Blocked : PublicationReadinessStates.Ready;

    private static List<PublicationGap> GapsOf(PublicationDryRun run, Guid? brandId, Guid? categoryId) => [.. run.Refusals.SelectMany(refusal => PublicationGapCatalog.AllOf(refusal, brandId, categoryId))];

    // The variants a send goes without, each reason with the variant and its stock code: the send's own sentence and the blocking gap's own fix.
    private static IEnumerable<PublicationGap> LeftOutVariants(PublicationDryRun run, CatalogCard card) =>
        from variant in run.LeftOut
        from reason in variant.Reasons
        from gap in PublicationGapCatalog.AllOf(reason, card.BrandId, card.CategoryId)
        select gap with { Severity = PublicationGapSeverities.Warn, VariantSku = variant.Sku, VariantId = variant.VariantId };

    // The optional values a send goes without (owner, 19 Dec 2026): a warning, never a stop.
    private static IEnumerable<PublicationGap> Warnings(PlatformConnection connection, CatalogCard card, IReadOnlyList<PublicationLeftOutValue> leftOut) =>
        leftOut.Select(value => new PublicationGap(PublicationValueRefusal.LeftOutCode, PublicationGapSeverities.Warn, PublicationGapScopes.Mapping, "attributeValues", "Değer Eşlemesi",
            PublicationValueRefusal.LeftOutNotice(ListingVerificationPolicy.PlatformName(connection.PlatformCode), [value]), PublicationGapFixes.ValueMapping, card.BrandId, card.CategoryId,
            value.FieldId, value.Attribute, value.LocalValueId, value.Value));

    // What a family composer reads of the card it is asked for; everything else it reads is the family's. Cards with the same inputs
    // get the same build, so one is run for them; a card that differs (another category, say) gets its own.
    private sealed record ProductFamilyInputs(Guid FamilyFirstId, Guid? BrandId, Guid? FamilyId, Guid? CategoryId, string? ListedCategoryId, string? FirstModelCode, string? FirstActiveModelCode, bool HasActiveVariant);

    // The asked cards, the cards of their model families, and what the price plan reads of them.
    private sealed record Scope(IReadOnlyList<CatalogCard> Cards, IReadOnlyList<CatalogCard> Members, IReadOnlyDictionary<Guid, IReadOnlyList<Guid>> Families,
        IReadOnlyList<ProductVariant> Variants, IReadOnlyList<ChannelOffer> Offers)
    {
        // The cards the family's send carries: never a draft or an archived one. In one order for every card, so the first names the family.
        public List<CatalogCard> FamilyOf(CatalogCard card) => [.. Members.Where(member => member.Status == ProductStatus.Active && Families[card.Id].Contains(member.Id)).OrderBy(member => member.Id)];

        public ProductFamilyInputs InputsOf(CatalogCard card, string? listedCategoryId)
        {
            var variants = Variants.Where(variant => variant.ProductId == card.Id).OrderBy(variant => variant.SortOrder).ThenBy(variant => variant.Id).ToList();
            return new(FamilyOf(card)[0].Id, card.BrandId, card.FamilyId, card.CategoryId, listedCategoryId,
                variants.FirstOrDefault(variant => variant.ModelCode is not null)?.ModelCode,
                variants.FirstOrDefault(variant => variant.Status != ProductStatus.Archived && !string.IsNullOrWhiteSpace(variant.ModelCode))?.ModelCode,
                variants.Any(variant => variant.Status != ProductStatus.Archived));
        }

        public (IReadOnlyList<ChannelOffer> Offers, ServiceError? Refusal) Plan(PlatformConnection connection, CatalogCard card, bool fromCard)
        {
            var variants = Variants.Where(variant => variant.ProductId == card.Id && !(fromCard && variant.Status == ProductStatus.Archived)).ToList();
            var (missing, refusal) = PublicationOfferPlan.Missing(connection.TenantId, connection.Id, card, variants, Offers,
                variant => Offers.FirstOrDefault(offer => offer.VariantId != variant.Id && !string.IsNullOrWhiteSpace(variant.ModelCode)
                    && Variants.Any(item => item.Id == offer.VariantId && item.ProductId != card.Id && string.Equals(item.ModelCode?.Trim(), variant.ModelCode.Trim(), StringComparison.OrdinalIgnoreCase)
                        && Members.Any(member => member.Id == item.ProductId && member.BrandId == card.BrandId && !ProductDraftPolicy.IsDraft(member.Status)))));
            if (!fromCard) return (missing, refusal);
            var rewritten = Offers.Where(offer => offer.ConnectionId == connection.Id && offer.Status == "ACTIVE")
                .Join(variants, offer => offer.VariantId, variant => variant.Id, (offer, variant) => PublicationOfferPlan.FromCard(offer, card, variant));
            return ([.. missing, .. rewritten], refusal);
        }
    }

    // sendsFamilies: a store that sends a model family as one product is asked for. Without one, a card is read alone: the family
    // lookup costs a few reads a card.
    private async Task<Scope> LoadScopeAsync(Guid tenantId, List<Guid> productIds, bool sendsFamilies, CancellationToken cancellationToken)
    {
        var cards = (await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && productIds.Contains(x.Id)).ToListAsync(cancellationToken)).OrderBy(x => productIds.IndexOf(x.Id)).ToList();
        var families = new Dictionary<Guid, IReadOnlyList<Guid>>();
        foreach (var card in cards)
        {
            if (families.ContainsKey(card.Id)) continue;
            if (!sendsFamilies) { families[card.Id] = [card.Id]; continue; }
            var ids = (await CatalogQueries.ProductFamilyProductIdsAsync(db, tenantId, card, cancellationToken)).Append(card.Id).Distinct().ToList();
            foreach (var id in ids) families.TryAdd(id, ids);
        }
        var siblingIds = families.Keys.Except(cards.Select(x => x.Id)).ToList();
        var siblings = await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && siblingIds.Contains(x.Id) && x.Status == ProductStatus.Active).ToListAsync(cancellationToken);
        List<CatalogCard> members = [.. cards, .. siblings];
        var memberIds = members.Select(x => x.Id).ToList();
        var variants = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && memberIds.Contains(x.ProductId)).ToListAsync(cancellationToken);
        var variantIds = variants.Select(x => x.Id).ToList();
        var offers = await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == tenantId && variantIds.Contains(x.VariantId)).ToListAsync(cancellationToken);
        return new(cards, members, families, variants, offers);
    }

    private static ServiceResult<PublicationReadinessView> Fail(string message) => ServiceResult<PublicationReadinessView>.Fail("VALIDATION_FAILED", message, 422);
}
