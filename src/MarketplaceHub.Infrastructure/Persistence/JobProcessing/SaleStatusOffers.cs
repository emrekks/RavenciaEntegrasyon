using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The panel's own records a sale-status job (SaleStatusJobService) moves for its units: the variant links under a unit's codes and
// their offers, paused or brought back; and a unit taken apart (codes its call never sent, codes refused in a partly done unit), with
// what was moved for those codes. The caller saves.
internal sealed class SaleStatusOffers(AppDbContext db)
{
    // Whose records: the store, its marketplace and the job's direction.
    internal sealed record Scope(Guid TenantId, Guid ConnectionId, SaleStatusPlatform Platform, bool Close);

    // The variant links under the answered codes: every colour card of a PTT AVM product, else the barcodes themselves (in the link's
    // own id, or beside it where the link keeps the marketplace's variant id: SaleStatusPlatform.LinkCode). B-10.5: the link may hold
    // the barcode in another letter case than the answer (K28), compared upper-cased and trimmed on both sides.
    internal async Task<List<(MarketplaceVariantLink Link, Guid Card)>> LinksAsync(Scope state, SaleStatusUnit unit, List<string> codes, CancellationToken cancellationToken)
    {
        if (codes.Count == 0) return [];
        var upper = codes.Select(code => code.Trim().ToUpperInvariant()).Distinct(StringComparer.Ordinal).ToArray();
        var (wholeFamily, byBarcode, cards) = (state.Platform.WholeFamily, state.Platform.LinkCode == SaleStatusLinkCode.ExternalBarcode, unit.ProductIds.ToArray());
        // The unit's own cards only (a job queued before 16 Dec 2026 names none), and only links that name a listing the marketplace holds.
        var anyCard = cards.Length == 0;
        var rows = await (from link in db.MarketplaceVariantLinks
                          join variant in db.ProductVariants on new { link.TenantId, Id = link.VariantId } equals new { variant.TenantId, variant.Id }
                          where link.TenantId == state.TenantId && link.ConnectionId == state.ConnectionId && (anyCard || cards.Contains(variant.ProductId))
                              && (link.HealthStatus == null || link.HealthStatus != MarketplaceVariantLinkHealth.NotFound && link.HealthStatus != MarketplaceVariantLinkHealth.Rejected
                                  && link.HealthStatus != MarketplaceVariantLinkHealth.Unlinked)
                              && (wholeFamily ||
                                  (byBarcode ? link.ExternalBarcode != null && upper.Contains(link.ExternalBarcode.Trim().ToUpper()) : upper.Contains(link.ExternalId.Trim().ToUpper())))
                          select new { Link = link, Card = variant.ProductId }).ToListAsync(cancellationToken);
        return [.. rows.Select(x => (x.Link, x.Card))];
    }

    // What a unit's answer names the link by, upper-cased as the answers are compared.
    internal static string? AnsweredCode(Scope state, MarketplaceVariantLink link) =>
        SaleStatusPlatforms.CodeOf(state.Platform, link.ExternalId, link.ExternalBarcode)?.ToUpperInvariant();

    // Price and stock stop for a closing on a marketplace not known to take them while closed (paused before the call: AskAsync), and
    // an opening (an unclear one too: it may be selling already) brings paused offers back with their stock due. Returns the moved.
    internal async Task<List<Guid>> ApplyAsync(Scope state, SaleStatusUnit unit, List<(MarketplaceVariantLink Link, Guid Card)> links, CancellationToken cancellationToken)
    {
        if (state.Close && !state.Platform.PausesPriceStock) return [];
        var accepted = unit.Accepted.Select(code => code.Trim().ToUpperInvariant()).ToHashSet(StringComparer.Ordinal);
        return await MoveAsync(state, links.Where(x => !state.Close || AnsweredCode(state, x.Link) is { } code && accepted.Contains(code)).Select(x => x.Link.VariantId), !state.Close,
            cancellationToken);
    }

    // The variants' offers turned ACTIVE (their stock due again) or INACTIVE where they are not so yet; the variants it moved.
    internal async Task<List<Guid>> MoveAsync(Scope state, IEnumerable<Guid> variantIds, bool active, CancellationToken cancellationToken)
    {
        var ids = variantIds.Distinct().ToArray();
        if (ids.Length == 0) return [];
        var from = active ? "INACTIVE" : "ACTIVE";
        var offers = await db.ChannelOffers.Where(x => x.TenantId == state.TenantId && x.ConnectionId == state.ConnectionId && ids.Contains(x.VariantId) && x.Status == from)
            .ToListAsync(cancellationToken);
        foreach (var offer in offers)
        {
            offer.Status = active ? "ACTIVE" : "INACTIVE";
            if (active) offer.LastStockProjectionVersion = null;
            offer.BumpVersion();
        }
        return [.. offers.Select(offer => offer.VariantId)];
    }

    // Where price and stock pause while closed, what this request moved goes back as it was for the codes the marketplace did not take
    // (all of them when codes is null): a refused or unsent opening is paused again, a refused closing or one the list still shows on
    // sale gets its sends back. An unclear closing stays paused: nothing may sell from a stock the panel stopped sending.
    internal async Task<SaleStatusUnit> UndoAsync(Scope state, SaleStatusUnit unit, IReadOnlyCollection<string>? codes, CancellationToken cancellationToken)
    {
        if (!state.Platform.PausesPriceStock || unit.OffersMoved is not { Count: > 0 } moved) return unit;
        var back = codes is null ? [.. moved]
            : (await LinksAsync(state, unit, [.. codes], cancellationToken)).Select(item => item.Link.VariantId).Where(moved.Contains).ToList();
        await MoveAsync(state, back, active: state.Close, cancellationToken);
        return unit with { OffersMoved = [.. moved.Except(back)] };
    }

    // A later request of the owner (newer) owns its codes: this one moves neither the request mark nor the offers of those links.
    internal static List<(MarketplaceVariantLink Link, Guid Card)> OwnLinks(Scope state, SaleStatusUnit unit, List<(MarketplaceVariantLink Link, Guid Card)> links, HashSet<string> newer) =>
        [.. links.Where(item => state.Platform.WholeFamily ? !unit.Codes.All(newer.Contains) : AnsweredCode(state, item.Link) is not { } code || !newer.Contains(code))];

    // Takes codes off a unit into a new one keyed "{unit}-{mark}{n}": what this request paused or brought back for them goes with them,
    // so their own answer puts it back (nothing moved: none, so a closing pauses them again before its call), and the unit keeps reading
    // the list by a code it still holds.
    internal async Task<(SaleStatusUnit Kept, SaleStatusUnit Added)> SplitOffAsync(Scope state, IReadOnlyList<SaleStatusUnit> units, SaleStatusUnit unit,
        IReadOnlyList<string> codes, string mark, CancellationToken cancellationToken)
    {
        List<Guid> moved = unit.OffersMoved is { Count: > 0 } offers
            ? [.. (await LinksAsync(state, unit, [.. codes], cancellationToken)).Select(item => item.Link.VariantId).Where(offers.Contains).Distinct()]
            : [];
        var number = units.Count(other => other.Key.StartsWith($"{unit.Key}-{mark}", StringComparison.Ordinal)) + 1;
        List<string> left = [.. unit.Codes.Except(codes, StringComparer.OrdinalIgnoreCase)];
        var kept = unit with
        {
            Codes = left,
            ReadCode = left.Count > 0 && codes.Contains(unit.ReadCode, StringComparer.OrdinalIgnoreCase) ? left[0] : unit.ReadCode,
            OffersMoved = unit.OffersMoved is null ? null : [.. unit.OffersMoved.Except(moved)]
        };
        return (kept, new SaleStatusUnit($"{unit.Key}-{mark}{number}", unit.Label, [.. codes], codes[0], unit.ProductIds) { OffersMoved = moved.Count > 0 ? moved : null });
    }
}
