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

        var scope = await LoadScopeAsync(tenantId, productIds, cancellationToken);
        foreach (var connection in connections)
        {
            var plans = scope.Members.ToDictionary(member => member.Id, member => scope.Plan(connection, member, request.PricesFromCard));
            // PTT AVM and Shopify send a model family as one product: its cards share one answer.
            var byFamily = new Dictionary<Guid, PublicationReadinessItem>();
            var sendsFamily = CatalogPublicationService.SendsModelFamily(connection.PlatformCode);
            foreach (var card in scope.Cards)
            {
                var family = sendsFamily ? scope.FamilyOf(card) : [card];
                if (sendsFamily && byFamily.TryGetValue(family[0].Id, out var answered) && answered.State is PublicationReadinessStates.Ready or PublicationReadinessStates.Blocked)
                {
                    items.Add(answered with { ProductId = card.Id });
                    continue;
                }
                var planned = family.SelectMany(member => plans[member.Id].Offers).ToDictionary(offer => offer.VariantId);
                var run = new PublicationDryRun(planned);
                foreach (var refusal in family.Select(member => plans[member.Id].Refusal).OfType<ServiceError>()) run.Note(refusal);
                var (state, leftOut) = await publication.CheckAsync(tenantId, card.Id, connection, run, cancellationToken);
                var gaps = state == PublicationReadinessStates.Blocked ? GapsOf(run, card.BrandId, card.CategoryId) : [];
                var item = new PublicationReadinessItem(card.Id, connection.Id, state, [.. gaps, .. Warnings(connection, card, leftOut)]);
                items.Add(item);
                if (sendsFamily) byFamily[family[0].Id] = item;
            }
        }
        return ServiceResult<PublicationReadinessView>.Ok(new(items));
    }

    public async Task<PublicationGap?> GapOfAsync(Guid tenantId, Guid productId, ServiceError refusal, CancellationToken cancellationToken)
    {
        if (PublicationGapCatalog.StateCodes.ContainsKey(refusal.Code)) return null;
        var card = await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && x.Id == productId).Select(x => new { x.BrandId, x.CategoryId }).SingleOrDefaultAsync(cancellationToken);
        return PublicationGapCatalog.Of(refusal, card?.BrandId, card?.CategoryId);
    }

    private static string StateOf(PublicationDryRun run) => run.Refusals.Count > 0 ? PublicationReadinessStates.Blocked : PublicationReadinessStates.Ready;

    private static List<PublicationGap> GapsOf(PublicationDryRun run, Guid? brandId, Guid? categoryId) => [.. run.Refusals.Select(refusal => PublicationGapCatalog.Of(refusal, brandId, categoryId))];

    // The optional values a send goes without (owner, 19 Dec 2026): a warning, never a stop.
    private static IEnumerable<PublicationGap> Warnings(PlatformConnection connection, CatalogCard card, IReadOnlyList<PublicationLeftOutValue> leftOut) =>
        leftOut.Count == 0 ? [] : [new PublicationGap(PublicationValueRefusal.LeftOutCode, PublicationGapSeverities.Warn, PublicationGapScopes.Mapping, "attributeValues", "Değer Eşlemesi",
            PublicationValueRefusal.LeftOutNotice(ListingVerificationPolicy.PlatformName(connection.PlatformCode), leftOut), PublicationGapFixes.ValueMapping, card.BrandId, card.CategoryId)];

    // The asked cards, the cards of their model families, and what the price plan reads of them.
    private sealed record Scope(IReadOnlyList<CatalogCard> Cards, IReadOnlyList<CatalogCard> Members, IReadOnlyDictionary<Guid, IReadOnlyList<Guid>> Families,
        IReadOnlyList<ProductVariant> Variants, IReadOnlyList<ChannelOffer> Offers)
    {
        // In one order for every card of the family, so the first names it.
        public List<CatalogCard> FamilyOf(CatalogCard card) => [.. Members.Where(member => Families[card.Id].Contains(member.Id)).OrderBy(member => member.Id)];

        public (IReadOnlyList<ChannelOffer> Offers, ServiceError? Refusal) Plan(PlatformConnection connection, CatalogCard card, bool fromCard)
        {
            var variants = Variants.Where(variant => variant.ProductId == card.Id && !(fromCard && variant.Status == ProductStatus.Archived)).ToList();
            var (missing, refusal) = PublicationOfferPlan.Missing(connection.TenantId, connection.Id, ConnectionDefaults.VatRate(connection.SettingsJson), card, variants, Offers,
                variant => Offers.FirstOrDefault(offer => offer.VariantId != variant.Id && !string.IsNullOrWhiteSpace(variant.ModelCode)
                    && Variants.Any(item => item.Id == offer.VariantId && item.ProductId != card.Id && string.Equals(item.ModelCode?.Trim(), variant.ModelCode.Trim(), StringComparison.OrdinalIgnoreCase)
                        && Members.Any(member => member.Id == item.ProductId && member.BrandId == card.BrandId))));
            if (!fromCard) return (missing, refusal);
            var rewritten = Offers.Where(offer => offer.ConnectionId == connection.Id && offer.Status == "ACTIVE")
                .Join(variants, offer => offer.VariantId, variant => variant.Id, (offer, variant) => PublicationOfferPlan.FromCard(offer, card, variant));
            return ([.. missing, .. rewritten], refusal);
        }
    }

    private async Task<Scope> LoadScopeAsync(Guid tenantId, List<Guid> productIds, CancellationToken cancellationToken)
    {
        var cards = (await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && productIds.Contains(x.Id)).ToListAsync(cancellationToken)).OrderBy(x => productIds.IndexOf(x.Id)).ToList();
        var families = new Dictionary<Guid, IReadOnlyList<Guid>>();
        foreach (var card in cards.Where(card => !families.ContainsKey(card.Id)))
        {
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
