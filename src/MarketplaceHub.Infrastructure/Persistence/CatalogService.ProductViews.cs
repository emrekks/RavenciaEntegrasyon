using System.Data;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed partial class CatalogService
{
    private static decimal? PositiveOrNull(decimal? value) => value is > 0 ? value : null;

    private const string VatRateRequired = "KDV oranı zorunludur.";

    private const string VatInclusionRequired = "KDV dahil bilgisi zorunludur.";

    // The product card's VAT: a rate 0-100 and, when given, INCLUDED or EXCLUDED.
    private static (string Field, string Message)? ValidateProductVat(decimal? vatRate, string? vatInclusion)
    {
        if (vatRate is < 0 or > 100) return ("vatRate", "KDV oranı 0 ile 100 arasında olmalıdır.");
        if (!string.IsNullOrWhiteSpace(vatInclusion) && vatInclusion.Trim().ToUpperInvariant() is not ("INCLUDED" or "EXCLUDED")) return ("vatInclusion", "KDV dahil bilgisi INCLUDED veya EXCLUDED olmalıdır.");
        return null;
    }

    private static string NormalizeVatInclusion(string? vatInclusion) => vatInclusion?.Trim().ToUpperInvariant() == "EXCLUDED" ? "EXCLUDED" : "INCLUDED";

    // O15: whether an editor row carries a change to the stored variant's sale data (codes, model
    // code, prices, options, variant attributes). The row order alone is not a marketplace change.
    private static bool VariantDataChanged(ProductVariant variant, decimal? storedDesi, UpdateVariantCommand update, IEnumerable<ProductAttributeAssignment> storedAttributes)
    {
        if (!string.Equals(variant.Sku, update.Sku.Trim(), StringComparison.Ordinal)) return true;
        if (!string.Equals(variant.Barcode, CatalogText.NullTrim(update.Barcode), StringComparison.Ordinal)) return true;
        if (!string.Equals(variant.ModelCode, CatalogText.NullTrim(update.ModelCode), StringComparison.Ordinal)) return true;
        // An unsent cost (null) leaves the stored one as it is; the editor sends only a cost the user changed.
        if (update.CostPrice is decimal cost && variant.CostPrice != PositiveOrNull(cost)) return true;
        if (update.Desi is decimal desi && storedDesi != desi) return true;
        if (update.DefaultListPrice is decimal listPrice && variant.DefaultListPrice != listPrice) return true;
        if (update.DefaultSalePrice is decimal salePrice && variant.DefaultSalePrice != salePrice) return true;
        if (update.Options is not null)
        {
            var stored = VariantOptionSignature.ParseKeyed(variant.OptionSignature);
            var proposed = VariantOptionSignature.ParseKeyed(CatalogText.Signature(update.Options));
            if (stored.Count != proposed.Count || stored.Any(pair => !proposed.TryGetValue(pair.Key, out var value) || !string.Equals(value, pair.Value, StringComparison.Ordinal))) return true;
        }
        if (update.Attributes is not null)
        {
            static string AttributeKey(Guid attributeId, Guid? valueId, string? text, decimal? number, bool? boolean) =>
                $"{attributeId:N}|{valueId:N}|{(string.IsNullOrWhiteSpace(text) ? "" : text.Trim())}|{number?.ToString("G29", System.Globalization.CultureInfo.InvariantCulture)}|{boolean}";
            var stored = storedAttributes.Select(x => AttributeKey(x.AttributeId, x.ValueId, x.TextValue, x.NumberValue, x.BooleanValue)).Order(StringComparer.Ordinal).ToList();
            var proposed = update.Attributes.Select(x => AttributeKey(x.AttributeId, x.ValueId, x.TextValue, x.NumberValue, x.BooleanValue)).Order(StringComparer.Ordinal).ToList();
            if (!stored.SequenceEqual(proposed, StringComparer.Ordinal)) return true;
        }
        return false;
    }
}
