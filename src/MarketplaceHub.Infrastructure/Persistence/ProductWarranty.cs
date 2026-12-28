using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Garanti Süresi (owner, 15 Nov 2026: "0 ile boş farklı; boşsa doldurmasını istesin ama default 0 zaten"): 0 is "no
// warranty" and is stored as 0; null is "not filled", which only a draft may keep. Until then a user's 0 was stored as
// null, so migration 20261115170000_WarrantyZeroIsAValue turned every stored null into 0.
public static class ProductWarranty
{
    // An empty card warranty where a marketplace would receive the card's own: refused, never sent as 0.
    public const string RequiredCode = "WARRANTY_REQUIRED";
    public const string RequiredMessage = "Garanti Süresi boş; ürün kartında Garanti Süresi girin (0 = garanti yok).";

    // The cards on sale or closed whose warranty every reader sees empty (the model's, EffectiveCatalog), for the Worker's
    // daily warning: the code is meant never to leave a card that is not a draft empty (the editor, the bulk opening and the
    // family write-through refuse or skip it), but that is a rule, not a guarantee, so they are counted, never silently
    // turned into 0. A draft may keep an empty warranty.
    // KATALOG-14 D5 step B2b: the one-time repair the first pass after a start made (migration 20261115170000's nulls, written
    // to the card copies and the model records) judged by the card copies, which are no longer kept; it was retired with
    // them (automatic passes write none of the model fields), and the switch that brought it back was removed on 29 Nov 2026.
    public static Task<int> CountEmptyAsync(AppDbContext db, CancellationToken cancellationToken) =>
        EffectiveCatalog.Products(db).AcrossTenants("Product@ProductWarranty.CountEmptyAsync").CountAsync(x => x.WarrantyMonths == null && x.Status != ProductStatus.Draft, cancellationToken);
}
