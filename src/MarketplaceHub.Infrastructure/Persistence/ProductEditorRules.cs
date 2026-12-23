using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The product editor's rules that need no database (K8, 13 Dec 2026): the save conflicts, the one-model-code rule, the
// warranty after a save, the model fields an editor save gives (EditorModelValues), the VAT, opening stock and attribute-row
// rules and the change test of an editor row. Moved as they
// were from CatalogService; ProductEditorSaveService reads them through "using static".
internal static class ProductEditorRules
{
    internal const string WarrantyClearConflictMessage = "Garanti süresi aynı kayıtta hem girilip hem boşaltılamaz.";

    // Garanti Süresi after an editor save (owner, 15 Nov 2026: 0 and empty differ): the value sent, 0 included; empty on
    // an explicit ClearWarrantyMonths (a draft saved with the field emptied); else the card's own.
    internal static int? WarrantyAfterSave(UpdateProductCommand command, int? current) =>
        command.WarrantyMonths ?? (command.ClearWarrantyMonths ? null : current);

    // KATALOG-14 D5 step C: the model fields an editor save gives a card (the card stores none of them).
    internal sealed record EditorModelValues(string Description, Guid? CategoryId, decimal? VatRate, string? VatInclusion, int? WarrantyMonths, int? DeliveryDays);

    // Gives the card's model each of the given fields whose value differs from what the card shows today (its model's), as
    // a written card column did (ProductModelLinkCapture.Capture, ModelMirror). True when one was given.
    internal static bool EditorModelValuesDiffer(EditorModelValues current, EditorModelValues values, IReadOnlyCollection<string> fields, bool warranty) =>
        fields.Contains(ProductFamilySharedFields.Description) && current.Description != values.Description
        || fields.Contains(ProductFamilySharedFields.Category) && current.CategoryId != values.CategoryId
        || fields.Contains(ProductFamilySharedFields.Vat) && (current.VatRate, current.VatInclusion) != (values.VatRate, values.VatInclusion)
        || warranty && fields.Contains(ProductFamilySharedFields.Warranty) && current.WarrantyMonths != values.WarrantyMonths
        || fields.Contains(ProductFamilySharedFields.DeliveryDays) && current.DeliveryDays != values.DeliveryDays;

    internal static EditorModelValues EditorValuesOf(CatalogCard card) => new(card.Description, card.CategoryId, card.VatRate, card.VatInclusion, card.WarrantyMonths, card.DeliveryDays);

    // The model-row fields the editor names (command.FamilySharedFields: every one on each save, owner 14.11.2026) go to
    // every other colour card of the model (ProductFamilySharedFields), in the same transaction as the opened card; a card
    // already holding the value is not touched. A colour card's name keeps its own colour word; its colour attributes,
    // variants, prices and marketplace data stay its own.
    public const string FamilyChangedCode = "FAMILY_CHANGED";

    public const string FamilyChangedMessage = "Modelin başka bir rengi siz düzenlerken değişti; sayfayı yenileyip tekrar deneyin.";

    // KATALOG-5: a save that lost a race the checks could not see: a unique code taken meanwhile (409, nothing saved) or a
    // serializable / deadlock conflict (409, try again). Anything else stays an error.
    internal static ServiceResult<T>? SaveConflict<T>(Exception exception)
    {
        // KATALOG-14 phase D5b: the save broke the model-code rule (another brand, a code another model holds); nothing of it stands.
        if (exception is ModelRuleException rule)
            return ServiceResult<T>.Fail(rule.Code, rule.Message, 409, new Dictionary<string, string[]> { [ModelCodeUniquenessPolicy.Field] = [rule.Message] });
        var postgres = exception as Npgsql.PostgresException ?? exception.InnerException as Npgsql.PostgresException;
        var sqlState = postgres?.SqlState;
        return sqlState switch
        {
            // VERITABANI-DAGITIM-10: the NULLS NOT DISTINCT uniques of attribute rows and picture places are hit only by a
            // second save of the same card at the same moment, not by a code another product holds.
            Npgsql.PostgresErrorCodes.UniqueViolation when exception is DbUpdateException && postgres?.TableName is "product_attribute_assignments" or "product_model_attributes" or "product_media" =>
                CatalogResults.Conflict<T>("SAVE_CONFLICT_RETRY", "Bu ürün aynı anda başka bir kayıtla değişti (öznitelik ya da görsel sırası); hiçbir değişiklik kaydedilmedi. Sayfayı yenileyip tekrar deneyin."),
            Npgsql.PostgresErrorCodes.UniqueViolation when exception is DbUpdateException =>
                CatalogResults.Conflict<T>("VARIANT_CODE_CONFLICT_REVIEW_REQUIRED", "Stok kodu veya barkod kayıt sırasında başka bir ürüne verildi; hiçbir değişiklik kaydedilmedi. Sayfayı yenileyip tekrar deneyin."),
            // Review (18 Nov 2026): a lock wait that ran out (55P03, ProductModelLinkCapture.ModelLockTimeout: another save holds the
            // model's row) is the same race; the save's transaction is rolled back, nothing of it stands.
            _ when SerializableWriteRetry.IsLockConflict(exception) =>
                CatalogResults.Conflict<T>("SAVE_CONFLICT_RETRY", "Kayıt aynı anda başka bir işlemle çakıştı; hiçbir değişiklik kaydedilmedi. Tekrar deneyin."),
            _ => null
        };
    }

    // The columns of a stock code and a barcode; a longer one is refused by name, not by the database (a 500).
    private const int VariantCodeMaximum = 160;

    internal static string? CodeTooLong(IEnumerable<(string? Sku, string? Barcode)> rows)
    {
        foreach (var (sku, barcode) in rows)
        {
            if (sku?.Trim() is { Length: > VariantCodeMaximum } longSku) return Message("Stok kodu", longSku);
            if (barcode?.Trim() is { Length: > VariantCodeMaximum } longBarcode) return Message("Barkod", longBarcode);
        }
        return null;

        static string Message(string field, string code) => $"{field} en fazla {VariantCodeMaximum} karakter olabilir; bu kod {code.Length} karakter: {code[..40]}…";
    }

    public const string ModelCodeMixedCode = "MODEL_CODE_MIXED";

    public const string ModelCodeMixedMessage = "Bir modelin tüm satırları aynı model kodunu taşımalıdır.";

    // KATALOG-1: more than one model-code key among the given rows (blank codes left out) is refused.
    internal static ServiceResult<T>? MixedModelCodes<T>(IEnumerable<string?> codes) =>
        codes.Select(ProductFamilyKeyPolicy.ModelCodeKey).OfType<string>().Distinct(StringComparer.Ordinal).Count() > 1
            ? ServiceResult<T>.Fail(ModelCodeMixedCode, ModelCodeMixedMessage, 422, new Dictionary<string, string[]> { [ModelCodeUniquenessPolicy.Field] = [ModelCodeMixedMessage] })
            : null;

    internal static decimal? PositiveOrNull(decimal? value) => value is > 0 ? value : null;

    internal const string VatRateRequired = "KDV oranı zorunludur.";

    internal const string VatInclusionRequired = "KDV dahil bilgisi zorunludur.";

    // The product card's VAT: a rate 0-100 and, when given, INCLUDED or EXCLUDED.
    internal static (string Field, string Message)? ValidateProductVat(decimal? vatRate, string? vatInclusion)
    {
        if (vatRate is < 0 or > 100) return ("vatRate", "KDV oranı 0 ile 100 arasında olmalıdır.");
        if (!string.IsNullOrWhiteSpace(vatInclusion) && vatInclusion.Trim().ToUpperInvariant() is not ("INCLUDED" or "EXCLUDED")) return ("vatInclusion", "KDV dahil bilgisi INCLUDED veya EXCLUDED olmalıdır.");
        return null;
    }

    internal static string NormalizeVatInclusion(string? vatInclusion) => vatInclusion?.Trim().ToUpperInvariant() == "EXCLUDED" ? "EXCLUDED" : "INCLUDED";

    // O15: whether an editor row carries a change to the stored variant's sale data (codes, model
    // code, prices, options, variant attributes). The row order alone is not a marketplace change.
    internal static bool VariantDataChanged(ProductVariant variant, decimal? storedDesi, UpdateVariantCommand update, IEnumerable<ProductAttributeAssignment> storedAttributes)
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

    internal static ProductAttributeAssignment Assignment(Guid tenantId, Guid productId, Guid? variantId, ProductAttributeCommand value) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        ProductId = productId,
        VariantId = variantId,
        AttributeId = value.AttributeId,
        ValueId = value.ValueId,
        TextValue = string.IsNullOrWhiteSpace(value.TextValue) ? null : value.TextValue.Trim(),
        NumberValue = value.NumberValue,
        BooleanValue = value.BooleanValue,
        SortOrder = value.SortOrder
    };

    internal const string OpeningStockInvalid = "Açılış stoğu 0 ile 1.000.000.000 arasında olmalıdır.";

    internal static bool OpeningStockValid(decimal? onHand) => onHand is null or (>= 0 and <= 1_000_000_000m);
}
