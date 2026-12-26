using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// One option (Renk, Beden) of one variant, as the variant writes it.
internal sealed record VariantOptionRow(Guid VariantId, string Label, string ValueLabel);

internal static class VariantOptionRows
{
    // The options of every variant of the card that is not archived, sent now or not: a size the send leaves out (already on the
    // marketplace) still tells 34 from 34" (SizeMarks.OptionMatch).
    public static async Task<List<VariantOptionRow>> OfCardAsync(AppDbContext db, Guid tenantId, Guid productId, CancellationToken cancellationToken, PublicationSharedReads? shared = null) =>
        await (from option in db.ProductOptions.AsNoTracking()
               join optionValue in db.ProductOptionValues.AsNoTracking() on new { option.TenantId, OptionId = option.Id } equals new { optionValue.TenantId, OptionId = optionValue.OptionId }
               join variantOption in db.VariantOptionValues.AsNoTracking() on new { optionValue.TenantId, OptionValueId = optionValue.Id } equals new { variantOption.TenantId, OptionValueId = variantOption.OptionValueId }
               join variant in db.ProductVariants.AsNoTracking() on new { variantOption.TenantId, Id = variantOption.VariantId } equals new { variant.TenantId, variant.Id }
               where option.TenantId == tenantId && option.ProductId == productId && variant.Status != ProductStatus.Archived
               select new VariantOptionRow(variantOption.VariantId, option.Label, optionValue.Label)).ToListAsync(shared, cancellationToken);
}
