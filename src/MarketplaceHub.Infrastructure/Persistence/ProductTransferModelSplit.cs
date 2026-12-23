using MarketplaceHub.Application;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// 21-4: a products file that parts a model's colours, i.e. gives them more than one new model code or removes a colour's code
// (one new code moves the whole model, the colours the file leaves out too). Such a file must give every colour of the model its
// code, else a colour left out would follow whichever code is written first; and it may not change a field of the model, since the
// value would also be written to the colours leaving it. The preview (ProductTransferImportPlanner) and the apply refuse it alike.
internal static class ProductTransferModelSplit
{
    internal const string TitleLabel = "Ürün Adı", BrandLabel = "Marka", VatLabel = "KDV Oranı", DesiLabel = "Desi", DescriptionLabel = "Açıklama";
    private static readonly string[] FieldLabels = [TitleLabel, BrandLabel, VatLabel, DesiLabel, DescriptionLabel];

    // The model's fields the refused rows change, by their columns.
    internal static string FieldsMessage(string model, IReadOnlySet<string> fields, string lines = "") =>
        $"{Start(model, lines)}; böyle bir dosyada şunlar değiştirilemez: {string.Join(", ", FieldLabels.Where(fields.Contains))}. "
        + "Önce yalnız model kodlarını yükleyin, öteki değişiklikleri ayrı bir dosyayla yapın.";

    // The colours without a code of their own in the file: a new one when the file gives more than one, else at least the present one.
    internal static string ColoursMessage(string model, IEnumerable<string> colours, bool newCodeNeeded, string lines = "")
    {
        var code = newCodeNeeded ? "yeni model kodu" : "model kodu";
        return $"{Start(model, lines)}; ama şu renklere dosyada {code} yazılmamış: {string.Join(", ", colours.Order(StringComparer.Ordinal))}. "
            + $"Bu modelin bütün renklerini dosyaya ekleyin ve her birine {code}nu yazın.";
    }

    private static string Start(string model, string lines) => $"Aynı modelin ({model}) renklerine farklı model kodu yazılmış ya da bir rengin model kodu silinmiş{lines}";

    // A colour card as the owner knows it: its colour, else its name.
    internal static string ColourName(string? options, string title) => ProductFamilyColorOrder.ColorOf(options) is { } colour && !string.IsNullOrWhiteSpace(colour) ? colour.Trim() : title.Trim();

    // The apply's check: recoded holds the cards the upload gives another model-code key (null: the code removed), desiCards those
    // given a desi, modelCards each such card with the colours of its model. The change list does not carry the rows that change
    // nothing, so a removed code beside colours that keep theirs is not questioned here; it moves no other colour.
    internal static async Task<string?> RefusalAsync(AppDbContext db, Guid tenantId, IReadOnlyDictionary<Guid, string?> recoded, IReadOnlyList<ProductTransferProductChange> productChanges,
        IEnumerable<Guid> desiCards, Func<Guid[], Task<Dictionary<Guid, HashSet<Guid>>>> modelCards, CancellationToken cancellationToken)
    {
        if (recoded.Count == 0) return null;
        var fields = productChanges.SelectMany(change => FieldsOf(change).Select(label => (Card: change.ProductId, Label: label)))
            .Concat(desiCards.Select(card => (Card: card, Label: DesiLabel))).ToLookup(field => field.Card, field => field.Label);
        foreach (var (card, cards) in await modelCards([.. recoded.Keys]))
        {
            var codes = cards.Where(recoded.ContainsKey).Select(id => recoded[id]).Distinct(StringComparer.Ordinal).ToList();
            if (cards.Count < 2 || codes.Count < 2 && !codes.Contains(null)) continue;
            var left = codes.Count < 2 ? [] : cards.Where(id => !recoded.ContainsKey(id)).ToArray();
            var changed = cards.SelectMany(id => fields[id]).ToHashSet(StringComparer.Ordinal);
            if (left.Length == 0 && changed.Count == 0) continue;
            var model = await db.ProductVariants.AsNoTracking().Where(variant => variant.TenantId == tenantId && variant.ProductId == card && variant.ModelCode != null && variant.ModelCode != "")
                .OrderBy(variant => variant.SortOrder).ThenBy(variant => variant.Id).Select(variant => variant.ModelCode).FirstAsync(cancellationToken);
            if (left.Length == 0) return FieldsMessage(model!, changed);
            var names = await (from product in db.Products.AsNoTracking()
                               where product.TenantId == tenantId && left.Contains(product.Id)
                               select new
                               {
                                   product.Title,
                                   Options = db.ProductVariants.Where(variant => variant.TenantId == tenantId && variant.ProductId == product.Id)
                                       .OrderBy(variant => variant.SortOrder).ThenBy(variant => variant.Id).Select(variant => variant.OptionSignature).FirstOrDefault()
                               }).ToListAsync(cancellationToken);
            return ColoursMessage(model!, names.Select(name => ColourName(name.Options, name.Title)), newCodeNeeded: true);
        }
        return null;
    }

    private static IEnumerable<string> FieldsOf(ProductTransferProductChange change)
    {
        if (change.Title is not null) yield return TitleLabel;
        if (change.Brand is not null) yield return BrandLabel;
        if (change.VatRate is not null) yield return VatLabel;
        if (change.Description is not null) yield return DescriptionLabel;
    }
}
