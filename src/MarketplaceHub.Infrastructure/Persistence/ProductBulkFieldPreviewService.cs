using MarketplaceHub.Application;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Toplu Değer Ata's confirmation before it overwrites (owner, 17 Dec 2026): how many of the selected models already hold a
// value in the field, so the window can say "N models will be overwritten" before anything is saved. Read only. It judges what
// the write judges (BulkFieldFill, the models BulkModelFamilies resolves), so the number shown is the number the run acts on.
public sealed class ProductBulkFieldPreviewService(AppDbContext db)
{
    public async Task<ServiceResult<BulkProductFieldPreview>> PreviewAsync(Guid tenantId, BulkProductFieldPreviewCommand command, CancellationToken cancellationToken)
    {
        var ids = (command.ProductIds ?? []).Distinct().ToArray();
        if (ids.Length is 0 or > 500) return ServiceResult<BulkProductFieldPreview>.Fail("BULK_PRODUCT_LIMIT", "Toplu işlemde 1-500 ürün seçilebilir.", 422);
        if (BulkProductFields.Known(command.Field) is not { } field)
            return ServiceResult<BulkProductFieldPreview>.Fail("VALIDATION_FAILED", "Atanacak alan geçersiz.", 422, new Dictionary<string, string[]> { ["field"] = ["Atanacak alan geçersiz."] });
        // The value is optional: one still being typed (or unreadable) is no refusal, every held value then counts as overwritten.
        var value = string.IsNullOrWhiteSpace(command.Value) ? null : BulkProductFields.Parse(field, command.Value).Value;

        var selected = await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && ids.Contains(x.Id))
            .Select(x => new BulkModelFamilies.Card(x.Id, x.BrandId, x.Title)).ToListAsync(cancellationToken);
        if (selected.Count != ids.Length) return ServiceResult<BulkProductFieldPreview>.Fail("BULK_PRODUCT_NOT_FOUND", "Seçilen ürünlerden biri bulunamadı veya bu çalışma alanına ait değil.", 404);
        var families = await BulkModelFamilies.ResolveAsync(db, tenantId, selected, cancellationToken);
        if (!BulkProductFields.HasEmptyState(field)) return ServiceResult<BulkProductFieldPreview>.Ok(new(families.Count, 0, 0));

        var cardIds = families.SelectMany(family => family.ProductIds).Distinct().ToArray();
        var cards = await EffectiveCatalog.CardsAsync(db, tenantId, cardIds, cancellationToken);
        // The desi as every reader sees it (its model's, EffectiveCatalog.Variants), per card.
        var desis = field == BulkProductFields.Desi
            ? (await EffectiveCatalog.Variants(db).AsNoTracking().Where(x => x.TenantId == tenantId && cardIds.Contains(x.ProductId)).Select(x => new { x.ProductId, x.Desi }).ToListAsync(cancellationToken))
                .ToLookup(x => x.ProductId, x => x.Desi)
            : null;

        int empty = 0, overwrite = 0;
        foreach (var family in families)
        {
            if (desis is not null)
            {
                var own = family.ProductIds.SelectMany(id => desis[id]).ToList();
                if (!own.Any(BulkFieldFill.HoldsDesi)) empty++;
                if (BulkFieldFill.HoldsOtherDesi(own, value)) overwrite++;
            }
            else
            {
                var own = family.ProductIds.Select(id => cards.GetValueOrDefault(id)).OfType<Domain.CatalogCard>().ToList();
                if (!own.Any(card => BulkFieldFill.Holds(card, field))) empty++;
                if (BulkFieldFill.HoldsOther(own, field, value)) overwrite++;
            }
        }
        return ServiceResult<BulkProductFieldPreview>.Ok(new(families.Count, empty, overwrite));
    }
}
