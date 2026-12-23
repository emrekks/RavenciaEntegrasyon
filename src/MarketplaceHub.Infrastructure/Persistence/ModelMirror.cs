using System.Globalization;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MarketplaceHub.Infrastructure.Persistence;

// KATALOG-14 phase D5b (owner, 17 Nov 2026: "Model kartına yazılan ad, açıklama, KDV, teslimat süresi, garanti süresi,
// marka, kategori, desi model kartına yazılır; varyantlar buradan alır, yani ortaktır"). No colour or variant holds its
// own value of these. The brand is part of the model's key with the code (owner, 17 Nov 2026): a brand a save gives the
// model moves it with every colour to that brand's key, refused when that brand already holds the code (ApplyAsync and
// ProductModelLinks); a marketplace import moves no model, its card goes to its brand's model. All eight are written here:
// - A save that gives a card (or a variant, the desi) one of these values (the editor, Toplu Değer Ata, an Excel row of
//   one card, the API) gives it to the model and mirrors it to every colour and every variant of the model, in the save's
//   transaction (ApplyAsync). Only the fields the save changed are mirrored: a field nobody touched keeps what the cards
//   hold today (no flattening of phase A's differences without the owner). Cards of one model given different values
//   in one save leave the model as it is and the difference is reported (the Excel file refuses such rows first).
// - A marketplace product import (AppDbContext.MarketplaceCatalogImport) never moves a model: a colour that comes in
//   with another value keeps the model's (its copy is written back) and PRODUCT_MODEL_VALUES_DIFFER names the model, the
//   field and both values (only a VAT difference is warned about). A new colour card never moves its model either; a
//   model the save opens took the first card's values (ProductFamilySharedFields.NewModelValues).
// - The startup pass, the deploy refresh and the nightly scan write none of these fields and mark no link (review,
//   17 Nov 2026).
// KATALOG-14 D5 step B2b: only the name (each colour's own, with its colour word) and the brand (the card's link to its
// model) are written to the cards; the other six fields and the desi live on the model alone (not mapped on the card or variant), and
// the switch that wrote their copies again (Catalog:MirrorModelFields) was removed on 29 Nov 2026.
public static class ModelMirror
{
    // What a save gave one card. Added: a new colour card, which never moves its model.
    public sealed record FieldChange(
        bool Vat, decimal? VatRate, string? VatInclusion, bool Category, Guid? CategoryId, bool Warranty, int? WarrantyMonths, bool Delivery, int? DeliveryDays,
        bool Added = false, bool Title = false, string? TitleText = null, bool Description = false, string? DescriptionText = null, IReadOnlyList<DesiGiven>? Desis = null,
        bool Brand = false, Guid? BrandId = null)
    {
        public bool Any => Vat || Category || Warranty || Delivery || Title || Description || Brand || Desis is { Count: > 0 };

        // A variant's desi the save changed (Added: a new size, which only checks its model's).
        public FieldChange WithDesi(Guid variantId, decimal? desi, bool added = false) => this with { Desis = [.. Desis ?? [], new DesiGiven(variantId, desi, added)] };

        public static FieldChange None { get; } = new(false, null, null, false, null, false, null, false, null);
    }

    public sealed record DesiGiven(Guid VariantId, decimal? Desi, bool Added);

    // Step B2b: which marketplace links a written copy would have marked (MirrorAsync).
    private sealed record Marking(IReadOnlyDictionary<string, HashSet<Guid>> Brought, IReadOnlySet<Guid> DesiDiffering, IReadOnlySet<Guid> DesiGiven);

    // What a save wrote: the model, the number of colours it has, the fields given to it, and whether a difference was
    // kept apart (an import, colours given different values in one save).
    public sealed record Applied(Guid ModelId, string ModelCode, int Colours, IReadOnlyList<string> Fields, bool Refused);

    public const string DifferDedupePrefix = "product-model-values-differ:";

    // The colour cards of the models whose fields a request's saves moved (each model once, its colour count as last seen):
    // the "Model İçindeki N Renge Uygulandı" of Toplu Değer Ata and the product file.
    internal static int ColoursReached(IEnumerable<Applied> report) =>
        report.Where(x => x.Fields.Count > 0).GroupBy(x => x.ModelId).Sum(x => x.Last().Colours);

    private sealed record Values(string Title, string? TitleColor, string Description, decimal? VatRate, string? VatInclusion, Guid? CategoryId, int? WarrantyMonths, int? DeliveryDays, decimal? Desi, Guid? BrandId);

    private sealed record CardRow(Guid Id, string Title, string? Color);

    // The save's changes (ProductModelLinkCapture.Pending.FieldChanges of one tenant), in the save's transaction.
    public static async Task ApplyAsync(AppDbContext db, Guid tenantId, IReadOnlyDictionary<Guid, FieldChange> changes, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (changes.Count == 0) return;
        var ids = changes.Keys.ToArray();
        var cards = await db.Products.AsNoTracking().Where(x => x.TenantId == tenantId && ids.Contains(x.Id) && x.FamilyId != null)
            .Select(x => new { x.Id, ModelId = x.FamilyId!.Value }).ToListAsync(cancellationToken);
        foreach (var group in cards.GroupBy(x => x.ModelId).OrderBy(x => x.Key))
        {
            var model = await db.ProductModels.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == group.Key, cancellationToken);
            if (model is null) continue;
            var members = await CardsAsync(db, tenantId, model.Id, cancellationToken);
            var colors = members.Select(x => x.Color?.Trim()).OfType<string>().Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            // In the order the colours were brought in (members, ProductModelLinks.FirstBroughtIn): a new model's desi is the first's.
            var given = group.Select(x => (Card: members.First(member => member.Id == x.Id), Change: changes[x.Id])).OrderBy(x => members.IndexOf(x.Card)).ToList();
            var target = new Values(model.Title, model.TitleColor, model.Description, model.VatRate, model.VatInclusion, model.CategoryId, model.WarrantyMonths, model.DeliveryDays, model.Desi, model.BrandId);
            var fields = new List<string>();
            // Per touched field, the cards that brought a value: when the model does not move they alone take its value
            // back (an import, a new colour), so a colour nobody touched keeps what it holds today.
            var touched = new Dictionary<string, HashSet<Guid>>(StringComparer.Ordinal);
            // Step B2b: per field the model took, the cards that brought its new value (their copy held it already).
            var brought = new Dictionary<string, HashSet<Guid>>(StringComparer.Ordinal);
            var conflicts = new List<string>();

            // One field: the values the save gave (new colours only check the model's), the model's value and how to set it.
            void Take<T>(string field, Func<FieldChange, bool> isSet, Func<(CardRow Card, FieldChange Change), T> valueOf, Func<T, string> key,
                T current, Func<Values, T, Values> with, Func<T, string>? show = null, Func<(CardRow Card, FieldChange Change), bool>? unknown = null)
            {
                string Shown(T value) => show is null ? Show(value) : show(value);
                var set = given.Where(x => isSet(x.Change)).ToList();
                if (set.Count == 0) return;
                var currentKey = key(current);
                // Only a card whose value differs from the model's takes it back: one that brought the model's value in
                // another spelling (a colour word written in lower case) keeps its text.
                touched[field] = [.. set.Where(x => key(valueOf(x)) != currentKey).Select(x => x.Card.Id)];
                // KATALOG-14 phase D5b review 4: an unknown or empty value a new colour or a marketplace import brings is no
                // difference: the colour takes the model's value (above) and nobody is warned.
                var counted = unknown is null ? set : set.Where(x => !((x.Change.Added || db.MarketplaceCatalogImport) && unknown(x))).ToList();
                var added = counted.Where(x => x.Change.Added && key(valueOf(x)) != currentKey).ToList();
                var changed = counted.Where(x => !x.Change.Added).Select(valueOf).GroupBy(key, StringComparer.Ordinal).Select(g => g.First()).ToList();
                // Each colour that came with another value, named with both values (review, 17 Nov 2026).
                // Owner (17 Nov 2026): only a VAT that differs is warned about (the invoice is cut at the model's VAT); a colour
                // whose name, description, category, warranty, delivery days or brand differs takes the model's (the name derived
                // with its colour word) and nobody is warned ("dert değil").
                void Report(IEnumerable<(CardRow Card, FieldChange Change)> differing)
                {
                    if (field != ProductModelValues.Vat) return;
                    conflicts.AddRange(differing.Select(x => $"{ColourOf(x.Card)}: {field} {Shown(valueOf(x))} (modelin: {Shown(current)})").Except(conflicts).ToList());
                }
                Report(added);
                if (changed.Count == 0) return;
                // An import fills a value the model does not hold yet (unknown stays unknown until a source knows it); it
                // never replaces one.
                var modelEmpty = currentKey.Trim('|').Length == 0;
                if (changed.Count > 1 || db.MarketplaceCatalogImport && !modelEmpty)
                {
                    Report(counted.Where(x => !x.Change.Added && key(valueOf(x)) != currentKey));
                    return;
                }
                if (key(changed[0]) == currentKey) return;
                var newKey = key(changed[0]);
                brought[field] = [.. set.Where(x => key(valueOf(x)) == newKey).Select(x => x.Card.Id)];
                target = with(target, changed[0]);
                fields.Add(field);
            }

            Take(ProductModelValues.Title, x => x.Title, x => (x.Change.TitleText ?? x.Card.Title, x.Card.Color),
                value => value.Item2 is null ? value.Item1.Trim() : TitleKey(value.Item1, value.Item2, colors), (target.Title, target.TitleColor),
                (v, x) => v with { Title = Short(x.Item1.Trim(), 320), TitleColor = x.Item2 is { } color && ProductFamilyNewColorCard.HasColorWord(x.Item1, color) ? Short(color.Trim(), 120) : null },
                unknown: x => string.IsNullOrWhiteSpace(x.Change.TitleText ?? x.Card.Title));
            Take(ProductModelValues.Description, x => x.Description, x => x.Change.DescriptionText ?? "", value => value.Trim(), target.Description,
                (v, x) => v with { Description = x }, unknown: x => string.IsNullOrWhiteSpace(x.Change.DescriptionText));
            Take(ProductModelValues.Vat, x => x.Vat, x => (x.Change.VatRate, x.Change.VatInclusion),
                value => $"{value.VatRate?.ToString("0.####", CultureInfo.InvariantCulture)}|{value.VatInclusion?.ToUpperInvariant()}",
                (target.VatRate, target.VatInclusion), (v, x) => v with { VatRate = x.VatRate, VatInclusion = x.VatInclusion },
                unknown: x => x.Change.VatRate is null);
            Take(ProductModelValues.Category, x => x.Category, x => x.Change.CategoryId, value => $"{value}", target.CategoryId, (v, x) => v with { CategoryId = x }, unknown: x => x.Change.CategoryId is null);
            // An emptied warranty (a draft saved with it emptied, 15-16 Nov 2026) is "not filled", not a value: it neither moves the
            // model nor reaches another colour. A new colour a marketplace import opens carries no warranty or delivery days of
            // the listing (0 and the card default 1 are placeholders): unknown, so no difference.
            Take(ProductModelValues.Warranty, x => x.Warranty && x.WarrantyMonths is not null, x => x.Change.WarrantyMonths, value => $"{value}", target.WarrantyMonths, (v, x) => v with { WarrantyMonths = x },
                unknown: x => x.Change.Added && db.MarketplaceCatalogImport);
            Take(ProductModelValues.DeliveryDays, x => x.Delivery, x => x.Change.DeliveryDays, value => $"{value}", target.DeliveryDays,
                (v, x) => v with { DeliveryDays = x }, unknown: x => x.Change.DeliveryDays is null || x.Change.Added && db.MarketplaceCatalogImport);
            // The brand (KATALOG-14 phase D5b, model key change): an empty brand is not a value; a new colour without one takes
            // the model's.
            var brandIds = given.Select(x => x.Change.BrandId).Append(target.BrandId).OfType<Guid>().Distinct().ToArray();
            var brandNames = brandIds.Length == 0 || !given.Any(x => x.Change.Brand) ? [] : await db.Brands.AsNoTracking().Where(x => x.TenantId == tenantId && brandIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken);
            Take(ProductModelValues.Brand, x => x.Brand && x.BrandId is not null, x => x.Change.BrandId, value => $"{value}", target.BrandId, (v, x) => v with { BrandId = x },
                value => value is Guid id && brandNames.TryGetValue(id, out var name) ? $"\"{Clip(name)}\"" : "boş");
            var emptyBrand = given.Where(x => x.Change.Added && x.Change.BrandId is null).Select(x => x.Card.Id).ToList();
            if (emptyBrand.Count > 0 && target.BrandId is not null)
                touched[ProductModelValues.Brand] = [.. touched.GetValueOrDefault(ProductModelValues.Brand) ?? [], .. emptyBrand];
            // The desi: every variant value the save gave; an empty one (not filled) never moves the model.
            var desiCards = given.SelectMany(x => (x.Change.Desis ?? []).Select(desi => (x.Card, Desi: desi with { Added = desi.Added || x.Change.Added }))).ToList();
            var desiGiven = desiCards.Select(x => x.Desi).ToList();
            var desiVariants = new HashSet<Guid>(desiGiven.Select(x => x.VariantId));
            if (desiGiven.Count > 0)
            {
                touched[ProductModelValues.Desi] = [];
                var addedValues = desiGiven.Where(x => x.Added).Select(x => x.Desi).OfType<decimal>().ToList();
                var changedDesis = desiGiven.Where(x => !x.Added).Select(x => x.Desi).OfType<decimal>().Distinct().ToList();
                if (changedDesis.Count > 1 || (changedDesis.Count == 1 && db.MarketplaceCatalogImport && target.Desi is not null))
                {
                }
                else if (changedDesis.Count == 1 && changedDesis[0] != target.Desi)
                {
                    target = target with { Desi = changedDesis[0] };
                    fields.Add(ProductModelValues.Desi);
                }
                // A model without a desi yet takes the one most of its new sizes bring (on a tie the oldest card's), as the
                // refresh does.
                else if (target.Desi is null && changedDesis.Count == 0 && ProductModelValues.ModelDesi(addedValues.Select(value => (decimal?)value)) is { } opened)
                {
                    target = target with { Desi = opened };
                    fields.Add(ProductModelValues.Desi);
                }
                // New sizes that came with another desi take the model's; a desi difference is not warned about (owner, 17 Nov 2026).
            }

            // A model is its brand and its code (owner, 17 Nov 2026): a brand given to the model moves it, with every colour, to
            // that brand's key, refused when that brand already has a model of the code (nothing is merged).
            if (fields.Contains(ProductModelValues.Brand) && !ProductModelLinks.IsOwnModelKey(model.ModelCodeKey)
                && await db.ProductModels.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.Id != model.Id && x.ModelCodeKey == model.ModelCodeKey && x.BrandId == target.BrandId, cancellationToken))
            {
                var brandName = await db.Brands.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == target.BrandId).Select(x => x.Name).SingleOrDefaultAsync(cancellationToken);
                throw ModelRuleException.BrandCodeTaken(model.ModelCode, brandName ?? "markasız");
            }
            if (fields.Count > 0)
            {
                await db.ProductModels.Where(x => x.TenantId == tenantId && x.Id == model.Id)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Title, target.Title).SetProperty(x => x.TitleColor, target.TitleColor).SetProperty(x => x.Description, target.Description)
                        .SetProperty(x => x.VatRate, target.VatRate).SetProperty(x => x.VatInclusion, target.VatInclusion)
                        .SetProperty(x => x.CategoryId, target.CategoryId).SetProperty(x => x.WarrantyMonths, target.WarrantyMonths).SetProperty(x => x.DeliveryDays, target.DeliveryDays)
                        .SetProperty(x => x.Desi, target.Desi).SetProperty(x => x.BrandId, target.BrandId).SetProperty(x => x.UpdatedAt, now).SetProperty(x => x.Version, x => x.Version + 1), cancellationToken);
            }
            // The warning is only about the VAT (Report above): it is settled by a VAT given to the model, the one it holds
            // too (Toplu Değer Ata), not by a save of another field, which would close it unread.
            if (!db.MarketplaceCatalogImport && given.Any(x => x.Change.Vat && !x.Change.Added)) await ResolveAsync(db, tenantId, model.Id, now, cancellationToken);
            if (conflicts.Count > 0) await RecordAsync(db, tenantId, model, conflicts, db.MarketplaceCatalogImport, now, cancellationToken);
            // A field the model took goes to every colour (and every variant); otherwise only the cards and variants that
            // brought a value take the model's back.
            var scope = touched.ToDictionary(x => x.Key, x => fields.Contains(x.Key) ? null : (IReadOnlySet<Guid>)x.Value, StringComparer.Ordinal);
            // Step B2b: the variants whose given desi differs from the model's (their links are marked as a written copy marks them).
            var desiDiffering = desiGiven.Where(x => x.Desi != target.Desi).Select(x => x.VariantId).ToHashSet();
            await MirrorAsync(db, tenantId, model.Id, target, scope, members, fields.Contains(ProductModelValues.Desi) ? null : desiVariants, new(brought, desiDiffering, desiVariants), !db.MarketplaceCatalogImport, cancellationToken);
            db.ModelMirrorReport.Add(new Applied(model.Id, model.ModelCode, members.Count, fields, conflicts.Count > 0));
        }
    }

    // The name a colour takes from its model's (TitleFor), compared without the colour word.
    private static string TitleKey(string title, string? color, IReadOnlyCollection<string> colors) =>
        ProductModelValues.TitleKey(new ProductModelValues.Card(Guid.Empty, default, color, title, "", null, null, null, null, null, null), colors);

    private static string Show<T>(T value) => value switch
    {
        null => "boş",
        ValueTuple<decimal?, string?> vat => vat.Item1 is null ? "boş"
            : $"%{vat.Item1.Value.ToString("0.##", CultureInfo.InvariantCulture)}{(vat.Item2 is { } inclusion ? $" {(inclusion == "INCLUDED" ? "dahil" : inclusion == "EXCLUDED" ? "hariç" : inclusion)}" : "")}",
        ValueTuple<string, string?> title => $"\"{Clip(title.Item1)}\"",
        string text => $"\"{Clip(text)}\"",
        decimal number => number.ToString("0.##", CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "boş",
    };

    // What the owner is told about the marketplaces (review, 17 Nov 2026): the colour's own value is not sent.
    public const string NextUpdateSentence = "Bir Sonraki Ürün Güncellemesinde Pazaryerine Modelin Değeri Gider.";

    // A warning of at most 1000 characters whose closing sentences always stay: the colour lines are cut first.
    private static string Summary(string opening, IReadOnlyList<string> lines, string closing)
    {
        var room = 1000 - opening.Length - closing.Length;
        var listed = string.Join("; ", lines);
        if (listed.Length > room) listed = room > 1 ? listed[..(room - 1)] + "…" : "";
        return opening + listed + closing;
    }

    // The colour a warning line names: its colour word, else its card's name.
    private static string ColourOf(CardRow card) => card.Color is { } colour && colour.Trim().Length > 0 ? $"{colour.Trim()} rengi" : $"\"{Clip(card.Title)}\" kartı";

    private static string Clip(string text) => text.Length <= 60 ? text : text[..60] + "…";

    private static string Short(string value, int maximum) => value.Length <= maximum ? value : value[..maximum];

    private static async Task<List<CardRow>> CardsAsync(AppDbContext db, Guid tenantId, Guid modelId, CancellationToken cancellationToken)
    {
        var cards = await db.Products.AsNoTracking().Where(x => x.TenantId == tenantId && x.FamilyId == modelId)
            .Select(x => new { x.Id, x.Title, x.CreatedAt }).ToListAsync(cancellationToken);
        var ids = cards.Select(x => x.Id).ToArray();
        var signatures = (await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && ids.Contains(x.ProductId))
                .Select(x => new { x.ProductId, x.SortOrder, x.Id, x.OptionSignature }).ToListAsync(cancellationToken))
            .ToLookup(x => x.ProductId);
        var rows = cards.Select(x => (Row: new CardRow(x.Id, x.Title,
            signatures[x.Id].OrderBy(v => v.SortOrder).ThenBy(v => v.Id).Select(v => ProductFamilyColorOrder.ColorOf(v.OptionSignature)).FirstOrDefault(color => !string.IsNullOrWhiteSpace(color))), x.CreatedAt));
        // In the order they were brought in (ProductModelLinks.FirstBroughtIn): a new model's desi comes from the first one.
        return [.. ProductModelLinks.FirstBroughtIn(db, rows, x => x.Row.Id, x => x.CreatedAt, x => x.Row.Color, await ProductModelLinks.ExternalIdsAsync(db, tenantId, ids, cancellationToken)).Select(x => x.Row)];
    }

    // Writes the model's name (with each colour's word) and brand to the field's cards where the card differs (null: every
    // colour of the model). Only those columns are written (Version and UpdatedAt stay): the name is each colour card's own
    // and the brand is the card's link to its model, so both stay on the card.
    // KATALOG-14 D5 step B2b: the description, VAT, category, warranty, delivery days and desi copies are never written
    // (not mapped; the switch that wrote them was removed on 29 Nov 2026). The colours' marketplace links are marked
    // as a written copy marked them: every colour (every variant's card) of a field the model took (its value changed for
    // all of them), otherwise the cards (variants) that brought another value. Marked links are marked edited, as a card edit
    // marks them (a link already marked keeps its version); not in a marketplace import, which only gives a colour its
    // model's value back (the listing's other value is reported, and marking the link would make the next import keep the
    // card whole as if the owner had edited it).
    private static async Task MirrorAsync(AppDbContext db, Guid tenantId, Guid modelId, Values values, IReadOnlyDictionary<string,
        IReadOnlySet<Guid>?> fields, IReadOnlyList<CardRow> members, IReadOnlySet<Guid>? desiVariants, Marking marking, bool markLinks,
        CancellationToken cancellationToken)
    {
        if (fields.Count == 0) return;
        var changedCards = new HashSet<Guid>();
        void Mark(string field)
        {
            if (!fields.TryGetValue(field, out var scope)) return;
            changedCards.UnionWith(scope is null ? members.Select(x => x.Id).Except(marking.Brought.GetValueOrDefault(field) ?? []) : scope);
        }
        if (fields.TryGetValue(ProductModelValues.Title, out var titleScope))
            foreach (var card in members.Where(x => titleScope is null || titleScope.Contains(x.Id)))
            {
                var title = Short(ProductFamilySharedFields.TitleFor(values.Title, values.TitleColor, card.Color), 320);
                if (card.Title == title) continue;
                await db.Products.Where(x => x.TenantId == tenantId && x.Id == card.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Title, title), cancellationToken);
                changedCards.Add(card.Id);
            }
        Mark(ProductModelValues.Description);
        Mark(ProductModelValues.Vat);
        Mark(ProductModelValues.Category);
        Mark(ProductModelValues.Warranty);
        Mark(ProductModelValues.DeliveryDays);
        if (fields.TryGetValue(ProductModelValues.Brand, out var brandScope))
        {
            var only = brandScope?.ToArray();
            var ids = await db.Products.AsNoTracking().Where(x => x.TenantId == tenantId && x.FamilyId == modelId && (only == null || only.Contains(x.Id)) && x.BrandId != values.BrandId).Select(x => x.Id).ToListAsync(cancellationToken);
            if (ids.Count > 0)
            {
                await db.Products.Where(x => x.TenantId == tenantId && ids.Contains(x.Id)).ExecuteUpdateAsync(s => s.SetProperty(x => x.BrandId, values.BrandId), cancellationToken);
                // ARC-002: the brand is part of the product list's model-code rule and this write passes the save: its cached check
                // is dropped (the titles above are not read by it).
                CatalogListGenerations.Bump(tenantId);
                changedCards.UnionWith(ids);
            }
        }
        if (fields.ContainsKey(ProductModelValues.Desi) && values.Desi is not null)
        {
            // Taken by the model: every variant of the model but those that brought its new desi; else those that brought another.
            var marked = desiVariants?.Where(marking.DesiDiffering.Contains).ToArray();
            var variants = await db.ProductVariants.AsNoTracking()
                .Where(x => x.TenantId == tenantId && (marked == null || marked.Contains(x.Id)) && db.Products.Any(p => p.TenantId == tenantId && p.Id == x.ProductId && p.FamilyId == modelId))
                .Select(x => new { x.Id, x.ProductId }).ToListAsync(cancellationToken);
            changedCards.UnionWith(variants.Where(x => marked != null || marking.DesiDiffering.Contains(x.Id) || !marking.DesiGiven.Contains(x.Id)).Select(x => x.ProductId));
        }
        if (changedCards.Count == 0 || !markLinks) return;
        await MarkLinksEditedAsync(db, tenantId, changedCards, cancellationToken);
    }

    // The marketplace links of the given cards marked edited, as a card edit marks them (a link already marked keeps its
    // version).
    internal static Task MarkLinksEditedAsync(AppDbContext db, Guid tenantId, IReadOnlyCollection<Guid> productIds, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlRawAsync("""
            UPDATE catalog.marketplace_product_links l
            SET "SyncStatus" = 'LOCAL_CHANGES_PENDING',
                "DirtyFieldsJson" = coalesce(l."DirtyFieldsJson", '[]'::jsonb) || '["product"]'::jsonb,
                "Version" = l."Version" + 1
            WHERE l."TenantId" = @tenant AND l."ProductId" = ANY(@products)
              AND NOT (l."SyncStatus" = 'LOCAL_CHANGES_PENDING' AND coalesce(l."DirtyFieldsJson", '[]'::jsonb) @> '["product"]'::jsonb)
            """, [new NpgsqlParameter("tenant", tenantId), new NpgsqlParameter("products", productIds.ToArray())], cancellationToken);

    // The dedupe key prefix of the per-model copy-difference warning the retired copy check opened (ReportGapsAsync, removed
    // 29 Nov 2026 with the copies); kept so an old open one is settled (ProductModelValues.RefreshTenantAsync) and resolved
    // with its model (ProductModelLinks.ResolveWarningsOfMissingModelsAsync).
    public const string GapDedupePrefix = "product-model-gap:";

    // One warning per model (its own dedupe key; the tenant-wide values warning stays as it is), in Turkish, where the
    // owner reads the operational issues.
    private static Task RecordAsync(AppDbContext db, Guid tenantId, ProductModel model, IReadOnlyList<string> conflicts, bool import, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var at = now.ToUniversalTime();
        var code = string.IsNullOrWhiteSpace(model.ModelCode) ? $"\"{Clip(model.Title)}\"" : model.ModelCode;
        var summary = Summary($"{code} modelinin {(import ? "pazaryerinden gelen" : "aynı kayıtta değişen")} renk kartında modelinkinden farklı değer geldi: ", conflicts,
            $". Modelin değeri korundu ve bütün renklerde aynı kaldı; fatura modelin KDV'siyle kesilir. {NextUpdateSentence} Doğru değer renkteki ise modeli düzenleme ekranında açıp o değeri girip kaydedin."
                + " Modelin KDV'si doğruysa Toplu Değer Ata › KDV Oranı'nda aynı oranı verin; uyarı kapanır.");
        var key = $"{DifferDedupePrefix}{model.Id:N}";
        return db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO ops.operational_issues AS i ("Id", "TenantId", "DedupeKey", "Code", "Summary", "Status", "FirstSeenAt", "LastSeenAt", "OccurrenceCount", "ResolvedAt")
            VALUES ({Guid.CreateVersion7()}, {tenantId}, {key}, {ProductModelValues.DifferCode}, {summary}, 'Open', {at}, {at}, 1, NULL)
            ON CONFLICT ("TenantId", "DedupeKey") DO UPDATE SET
                "Summary" = EXCLUDED."Summary", "LastSeenAt" = EXCLUDED."LastSeenAt",
                "OccurrenceCount" = i."OccurrenceCount" + 1,
                "Status" = CASE WHEN i."Status" = 'Resolved' THEN 'Open' ELSE i."Status" END, "ResolvedAt" = NULL
            """, cancellationToken);
    }

    private static Task ResolveAsync(AppDbContext db, Guid tenantId, Guid modelId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var at = now.ToUniversalTime();
        var key = $"{DifferDedupePrefix}{modelId:N}";
        return db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE ops.operational_issues SET "Status" = 'Resolved', "ResolvedAt" = {at}, "LastSeenAt" = {at}
            WHERE "TenantId" = {tenantId} AND "DedupeKey" = {key} AND "Status" <> 'Resolved'
            """, cancellationToken);
    }
}
