using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// 21-4: a products file that parts a model's colours, i.e. gives them more than one new model code or removes a colour's code
// (one new code moves the whole model, the colours the file leaves out too). One giving a new code beside another, or beside a removed
// one, must give every colour of the model its own, else a colour left out would follow the first one written; and no such file may change a field of the model, since the
// value would also be written to the colours leaving it. The preview (ProductTransferImportPlanner) and the apply refuse it alike.
internal static class ProductTransferModelSplit
{
    internal const string TitleLabel = "Ürün Adı", BrandLabel = "Marka", VatLabel = "KDV Oranı", DesiLabel = "Desi", DescriptionLabel = "Açıklama";
    private static readonly string[] FieldLabels = [TitleLabel, BrandLabel, VatLabel, DesiLabel, DescriptionLabel];

    // The model's fields the refused rows change, by their columns.
    internal static string FieldsMessage(string model, IReadOnlySet<string> fields, string lines = "") =>
        $"{Start(model, lines)}; böyle bir dosyada şunlar değiştirilemez: {string.Join(", ", FieldLabels.Where(fields.Contains))}. "
        + "Önce yalnız model kodlarını yükleyin, öteki değişiklikleri ayrı bir dosyayla yapın.";

    // The colours without a new code of their own in the file.
    internal static string ColoursMessage(string model, IEnumerable<string> colours, string lines = "") =>
        $"{Start(model, lines)}; ama şu renklere dosyada yeni model kodu yazılmamış: {string.Join(", ", colours.Order(StringComparer.Ordinal))}. "
        + "Bu modelin bütün renklerini dosyaya ekleyin ve her birine yeni model kodunu yazın.";

    // Rows of such a file that are in error themselves (the preview only: they never reach the apply).
    internal static string ErrorsMessage(string model, string lines, string failed) =>
        $"{Start(model, lines)}; ama bu satırlardan hatalı olanlar var{failed}. "
        + "Hatalı satır kaydedilmez ve rengi yanlış model koduna geçerdi; önce hatalı satırları düzeltip dosyayı yeniden yükleyin.";

    private static string Start(string model, string lines) => $"Aynı modelin ({model}) renklerine farklı model kodu yazılmış ya da bir rengin model kodu silinmiş{lines}";

    // A colour card as the owner knows it: its colour, else its name.
    internal static string ColourName(string? options, string title) => ProductFamilyColorOrder.ColorOf(options) is { } colour && !string.IsNullOrWhiteSpace(colour) ? colour.Trim() : title.Trim();

    // One model of a file, for the preview and the apply alike: colours are its cards that are not archived, recoded its cards given
    // another model-code key (null: the code removed), an archived one the file names too. Left: the colours without a new code beside
    // two outcomes; Parts: colours part, so no field of the model may change.
    internal static (IReadOnlyList<Guid> Left, bool Parts) Of(IReadOnlyCollection<Guid> colours, IReadOnlyDictionary<Guid, string?> recoded)
    {
        var outcomes = recoded.Values.Distinct(StringComparer.Ordinal).ToList();
        return (outcomes.Count < 2 ? [] : [.. colours.Where(id => !recoded.ContainsKey(id))], colours.Count > 1 && (outcomes.Count > 1 || outcomes.Contains(null)));
    }

    // The apply's check: recoded holds the cards the upload gives another model-code key (null: the code removed), desiCards those
    // given a desi.
    internal static async Task<string?> RefusalAsync(AppDbContext db, Guid tenantId, IReadOnlyDictionary<Guid, string?> recoded, IReadOnlyList<ProductTransferProductChange> productChanges,
        IEnumerable<Guid> desiCards, CancellationToken cancellationToken)
    {
        if (recoded.Count == 0) return null;
        var fields = productChanges.SelectMany(change => FieldsOf(change).Select(label => (Card: change.ProductId, Label: label)))
            .Concat(desiCards.Select(card => (Card: card, Label: DesiLabel))).ToLookup(field => field.Card, field => field.Label);
        var ids = recoded.Keys.ToArray();
        var cards = await (from product in db.Products.AsNoTracking()
                           where product.TenantId == tenantId && db.Products.Any(card => card.TenantId == tenantId && ids.Contains(card.Id) && card.FamilyId == product.FamilyId)
                           select new
                           {
                               product.Id,
                               product.FamilyId,
                               product.Title,
                               Archived = product.Status == ProductStatus.Archived,
                               First = db.ProductVariants.Where(variant => variant.TenantId == tenantId && variant.ProductId == product.Id && variant.ModelCode != null && variant.ModelCode != "")
                                   .OrderBy(variant => variant.SortOrder).ThenBy(variant => variant.Id).Select(variant => new { variant.ModelCode, variant.OptionSignature }).FirstOrDefault()
                           }).ToListAsync(cancellationToken);
        foreach (var model in cards.GroupBy(card => card.FamilyId))
        {
            var (left, parts) = Of([.. model.Where(card => !card.Archived).Select(card => card.Id)], model.Where(card => recoded.ContainsKey(card.Id)).ToDictionary(card => card.Id, card => recoded[card.Id]));
            var changed = model.SelectMany(card => fields[card.Id]).ToHashSet(StringComparer.Ordinal);
            var name = model.Select(card => card.First?.ModelCode).FirstOrDefault(code => code is not null) ?? model.First().Title;
            if (left.Count > 0) return ColoursMessage(name, model.Where(card => left.Contains(card.Id)).Select(card => ColourName(card.First?.OptionSignature, card.Title)));
            if (parts && changed.Count > 0) return FieldsMessage(name, changed);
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
