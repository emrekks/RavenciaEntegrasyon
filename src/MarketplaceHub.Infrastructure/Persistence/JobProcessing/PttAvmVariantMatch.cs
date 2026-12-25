using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;

namespace MarketplaceHub.Infrastructure.Persistence;

// Which of a model's panel variants PTT AVM lists, and which of them a new link may be made for (PttAvmProductMapping).
// By barcode first: the row PTT AVM lists under a barcode is the active panel variant that holds the barcode, whatever the
// two sides call the colour (PTT AVM "Lacivert", panel "İndigo"). Only a list without barcodes is matched by the colour and
// size values it names, and only where those values leave one possible variant. A variant PTT AVM does not list is never
// linked, and nothing is guessed: what is not certain is said (Reason) and left to the owner. Pure: reads no database.
internal static class PttAvmVariantMatch
{
    // Linkable: listed, and certain enough for a new link. Listed: PTT AVM lists it, so an existing link holds, but a new one
    // would be a guess. NotListed: PTT AVM's list was read and does not have it. Unclear: the list does not say.
    internal enum Outcome { Linkable, Listed, NotListed, Unclear }

    // Row: PTT AVM's row of the variant (its price and stock). OwnOptions: PTT AVM's own colour and size where they differ
    // from the panel's ("Renk: Lacivert | Beden: XL"); PTT AVM names a variant only by these on a price and stock send.
    internal sealed record Verdict(ProductVariant Variant, Outcome Outcome, RemoteCatalogVariant? Row = null, string? OwnOptions = null, string? Reason = null);

    // Outside: panel variants of another model that hold a barcode PTT AVM lists under this product. NoPanelVariant: rows whose
    // barcode no active panel variant holds.
    internal sealed record Result(IReadOnlyList<Verdict> Verdicts, IReadOnlyList<Verdict> Outside, int NoPanelVariant);

    // model: the active variants of the panel model. holders: every active variant of the tenant that holds one of the listed
    // barcodes. repeated: barcode keys PTT AVM lists more than once in the whole catalog (RepeatedBarcodes). linkedOptions: the
    // colour and size each already linked variant of the model is sent with.
    internal static Result Decide(IReadOnlyList<RemoteCatalogVariant> rows, IReadOnlyList<ProductVariant> model, IReadOnlyList<ProductVariant> holders,
        IReadOnlySet<string> repeated, IReadOnlyDictionary<Guid, string> linkedOptions)
    {
        var coded = rows.Where(row => !string.IsNullOrWhiteSpace(row.Barcode)).ToList();
        if (coded.Count == 0) return new(model.Select(variant => ByValues(variant, rows, model)).ToList(), [], 0);
        // A product row on its own: a product without variants, or a list that could not be read (PTTAVM_VARIANT_LIST_UNAVAILABLE).
        if (rows.Count == 1 && string.IsNullOrWhiteSpace(coded[0].ModelCode))
            return new(model.Select(variant => OwnRow(variant, coded[0], model, holders, repeated)).ToList(), [], 0);

        var verdicts = model.Select(variant => ByBarcode(variant, coded, holders, repeated)).ToList();
        var inModel = model.Select(variant => variant.Id).ToHashSet();
        var outside = holders.Where(holder => !inModel.Contains(holder.Id)).Select(holder => new Verdict(holder, Outcome.Unclear,
            Reason: $"PttAVM bu barkodu {coded[0].ModelCode} ürününde listeliyor, panelde barkod {holder.ModelCode ?? "model kodu olmayan"} modelinde")).ToList();
        return new(WithoutNameClashes(verdicts, linkedOptions), outside, coded.Count(row => !holders.Any(holder => Holds(holder, row.Barcode))));
    }

    private static Verdict OwnRow(ProductVariant variant, RemoteCatalogVariant row, IReadOnlyList<ProductVariant> model, IReadOnlyList<ProductVariant> holders, IReadOnlySet<string> repeated)
    {
        if (model.Count > 1) return new(variant, Outcome.Unclear, Reason: $"PttAVM bu ürünün seçeneklerini vermedi, panelde {model.Count} seçeneği var");
        return Shared(variant, row, holders, repeated) is { } reason ? new(variant, Outcome.Listed, row, Reason: reason) : new(variant, Outcome.Linkable, row);
    }

    private static Verdict ByBarcode(ProductVariant variant, List<RemoteCatalogVariant> coded, IReadOnlyList<ProductVariant> holders, IReadOnlySet<string> repeated)
    {
        var own = coded.Where(row => Holds(variant, row.Barcode)).ToList();
        if (own.Count == 0) return new(variant, Outcome.NotListed, Reason: "PttAVM'nin listesinde bu seçenek yok");
        if (own.Count > 1) return new(variant, Outcome.Listed, own[0], Reason: "birden çok PttAVM seçeneği bu seçeneğin barkodunu ya da stok kodunu taşıyor");
        if (Shared(variant, own[0], holders, repeated) is { } shared) return new(variant, Outcome.Listed, own[0], Reason: shared);
        var panel = Names(variant.OptionSignature);
        if (panel.Count == 0) return new(variant, Outcome.Listed, own[0], Reason: "panelde rengi ya da bedeni yazılı değil");
        if (OwnNames(own[0].Options, panel) is not { } names) return new(variant, Outcome.Listed, own[0], Reason: "PttAVM'nin bu seçeneğe verdiği renk ve beden adı okunamadı");
        return new(variant, Outcome.Linkable, own[0], SameNames(names, panel) ? null : Signature(names));
    }

    // One barcode held by two panel variants, or listed by PTT AVM twice, names no single variant.
    private static string? Shared(ProductVariant variant, RemoteCatalogVariant row, IReadOnlyList<ProductVariant> holders, IReadOnlySet<string> repeated)
    {
        var other = holders.FirstOrDefault(holder => holder.Id != variant.Id && Holds(holder, row.Barcode));
        if (other is not null) return $"barkod {row.Barcode} panelde {other.Sku} seçeneğinde de var";
        return repeated.Contains(Key(row.Barcode)) ? $"barkod {row.Barcode} PttAVM'de birden çok seçenekte var" : null;
    }

    // PTT AVM names a variant only by its colour and size, so two variants that would go under one name are not linked together.
    private static List<Verdict> WithoutNameClashes(List<Verdict> verdicts, IReadOnlyDictionary<Guid, string> linkedOptions)
    {
        string SentAs(Verdict verdict) => NameKey(linkedOptions.TryGetValue(verdict.Variant.Id, out var linked) ? linked : verdict.OwnOptions ?? verdict.Variant.OptionSignature);
        var counts = verdicts.Where(verdict => verdict.Outcome == Outcome.Linkable || linkedOptions.ContainsKey(verdict.Variant.Id))
            .GroupBy(SentAs, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        return verdicts.Select(verdict => verdict.Outcome == Outcome.Linkable && !linkedOptions.ContainsKey(verdict.Variant.Id) && counts[SentAs(verdict)] > 1
            ? verdict with { Outcome = Outcome.Listed, Reason = $"PttAVM'deki adı ({verdict.OwnOptions ?? verdict.Variant.OptionSignature}) bu modelin başka bir seçeneğiyle aynı" }
            : verdict).ToList();
    }

    // A list of colour and size values ("Lacivert", "S", "M") never names a combination. It proves one only where the colour or
    // the size is the only one listed; the model must also hold the colour and size once.
    private static Verdict ByValues(ProductVariant variant, IReadOnlyList<RemoteCatalogVariant> rows, IReadOnlyList<ProductVariant> model)
    {
        var values = OptionValues(rows);
        var missing = MissingOptionValues(variant.OptionSignature, values);
        if (missing.Count > 0) return new(variant, Outcome.NotListed, Reason: $"PttAVM'de bu renk/beden yok: {string.Join(", ", missing)}");
        var seed = rows.FirstOrDefault(row => CatalogImportService.HasOptionValues(variant.OptionSignature, row.Options)) ?? rows[0];
        // A colour or size row's stock is not the variant's, so it never marks the panel stock as already sent.
        if (PttAvmVariantMapper.IsModelVariantId(seed.ExternalVariantId)) seed = seed with { StockQuantity = null };
        return OnlyVariantOfValues(variant, values, model) ? new(variant, Outcome.Linkable, seed)
            : new(variant, Outcome.Listed, seed, Reason: "PttAVM yalnız renk ve beden adlarını veriyor; hangi rengin hangi bedeni olduğu kesin değil");
    }

    private static bool OnlyVariantOfValues(ProductVariant variant, IReadOnlySet<string> values, IReadOnlyList<ProductVariant> model)
    {
        var key = NameKey(variant.OptionSignature);
        if (model.Count(other => NameKey(other.OptionSignature) == key) != 1) return false;
        if (Names(variant.OptionSignature).Count < 2) return key.Length > 0 || model.Count == 1;
        HashSet<string> PanelValues(string definition) => model.SelectMany(other => Names(other.OptionSignature)).Where(name => name.Definition == definition).Select(name => ValueKey(name.Value)).ToHashSet(StringComparer.Ordinal);
        var (colours, sizes) = (PanelValues("Renk"), PanelValues("Beden"));
        return values.Count(value => !sizes.Contains(value)) == 1 || values.Count(value => !colours.Contains(value)) == 1;
    }

    // PTT AVM's colour and size of a row, for the axes the panel variant has: by their own names (Renk, Beden), else as the parts
    // of the variant name ("Lacivert / XL", "Varyant 1" and "Varyant 2"), told apart by the one part the panel variant shares.
    // Null when the row does not say which part is which.
    internal static IReadOnlyList<PttAvmPriceInventoryRules.VariantAttribute>? OwnNames(IReadOnlyDictionary<string, string> options, IReadOnlyList<PttAvmPriceInventoryRules.VariantAttribute> panel)
    {
        var named = PriceInventoryComposer.PttAvmVariantAttributes(VariantOptionSignature.Build(options));
        if (named.Count > 0) return named.Count == panel.Count && named.Zip(panel).All(pair => pair.First.Definition == pair.Second.Definition) ? named : null;
        var numbered = options.Where(option => option.Key != PttAvmVariantMapper.VariantNameOption && option.Key.StartsWith(PttAvmVariantMapper.VariantNameOption, StringComparison.OrdinalIgnoreCase))
            .OrderBy(option => option.Key, StringComparer.Ordinal).Select(option => option.Value).ToArray();
        var parts = numbered.Length > 0 ? numbered : Parts(options.GetValueOrDefault(PttAvmVariantMapper.VariantNameOption));
        if (parts.Length != panel.Count) return null;
        if (parts.Length == 1) return Checked([panel[0] with { Value = parts[0] }]);
        var shared = Enumerable.Range(0, 2).SelectMany(part => Enumerable.Range(0, 2).Select(axis => (Part: part, Axis: axis)))
            .Where(pair => ValueKey(parts[pair.Part]) == ValueKey(panel[pair.Axis].Value)).ToList();
        // One shared value (or both, each in its own place) tells which part is the colour and which the size.
        if (shared.Count == 0 || shared.Select(pair => pair.Part == pair.Axis).Distinct().Count() != 1) return null;
        var swapped = shared[0].Part != shared[0].Axis;
        return Checked([panel[0] with { Value = parts[swapped ? 1 : 0] }, panel[1] with { Value = parts[swapped ? 0 : 1] }]);
    }

    // PTT AVM's own colour and size of a row where they differ from the panel variant's; null where they do not or cannot be read.
    internal static string? OwnSignature(IReadOnlyDictionary<string, string> options, string? panelSignature)
    {
        var panel = Names(panelSignature);
        return panel.Count > 0 && OwnNames(options, panel) is { } names && !SameNames(names, panel) ? Signature(names) : null;
    }

    private static string[] Parts(string? name)
    {
        var spaced = (name ?? "").Split(" / ", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return spaced.Length > 1 ? spaced : (name ?? "").Split('/', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }

    // Only names the send reads back as they are (a value with " | " in it would not).
    private static IReadOnlyList<PttAvmPriceInventoryRules.VariantAttribute>? Checked(IReadOnlyList<PttAvmPriceInventoryRules.VariantAttribute> names) =>
        Names(Signature(names)).SequenceEqual(names) ? names : null;

    private static string Signature(IReadOnlyList<PttAvmPriceInventoryRules.VariantAttribute> names) =>
        VariantOptionSignature.Build(names.Select(name => new KeyValuePair<string, string>(name.Definition, name.Value)));

    private static IReadOnlyList<PttAvmPriceInventoryRules.VariantAttribute> Names(string? signature) => PriceInventoryComposer.PttAvmVariantAttributes(signature);

    private static bool SameNames(IReadOnlyList<PttAvmPriceInventoryRules.VariantAttribute> left, IReadOnlyList<PttAvmPriceInventoryRules.VariantAttribute> right) =>
        left.Select(name => ValueKey(name.Value)).SequenceEqual(right.Select(name => ValueKey(name.Value)), StringComparer.Ordinal);

    // The linked variants whose name may not follow PTT AVM's list: the new name is another variant's, so both would be sent under
    // it. sentAs: what each linked variant goes under now, and each new link will; renames: the new names, by variant.
    internal static IReadOnlySet<Guid> RefusedRenames(IReadOnlyDictionary<Guid, string> sentAs, IReadOnlyDictionary<Guid, string> renames)
    {
        var refused = new HashSet<Guid>();
        while (true)
        {
            var clashing = sentAs.Select(pair => (Variant: pair.Key, Renamed: renames.ContainsKey(pair.Key) && !refused.Contains(pair.Key), Now: pair.Value))
                .Select(x => (x.Variant, x.Renamed, Name: NameKey(x.Renamed ? renames[x.Variant] : x.Now)))
                .GroupBy(x => x.Name, StringComparer.Ordinal).Where(same => same.Count() > 1).SelectMany(same => same).Where(x => x.Renamed).Select(x => x.Variant).ToList();
            if (clashing.Count == 0) return refused;
            refused.UnionWith(clashing);
        }
    }

    internal static bool SameName(string? left, string? right) => NameKey(left) is { Length: > 0 } name && name == NameKey(right);

    private static string NameKey(string? signature) => string.Join("|", Names(signature).Select(name => $"{name.Definition}={ValueKey(name.Value)}"));

    // PTT AVM's barcode is the panel's barcode or stock code (the panel sends its stock code as PTT AVM's variant stock code).
    internal static bool Holds(ProductVariant variant, string? barcode) =>
        CatalogKeyNormalizer.SameKey(variant.Barcode, barcode) || CatalogKeyNormalizer.SameKey(variant.Sku, barcode);

    // The barcodes PTT AVM lists more than once: twice in one product, or in two products. One product read twice is one.
    internal static IReadOnlySet<string> RepeatedBarcodes(IEnumerable<RemoteCatalogProduct> products)
    {
        var repeated = new HashSet<string>(StringComparer.Ordinal);
        var productOf = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var product in products)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var key in product.Variants.Select(variant => Key(variant.Barcode)).Where(key => key.Length > 0))
                if (!seen.Add(key) || productOf.TryGetValue(key, out var other) && other != product.ExternalProductId) repeated.Add(key);
                else productOf[key] = product.ExternalProductId;
        }
        return repeated;
    }

    private static string Key(string? value) => CatalogKeyNormalizer.Key(value);

    private static string ValueKey(string? value) => CatalogKeyNormalizer.Key(SizeMarks.Unquoted(value), 120);

    // The colour and size values PTT AVM lists for a product (its "variants" are these values, one per row).
    internal static IReadOnlySet<string> OptionValues(IEnumerable<RemoteCatalogVariant> remoteVariants) =>
        remoteVariants
            .Where(variant => PttAvmVariantMapper.IsModelVariantId(variant.ExternalVariantId))
            .SelectMany(variant => variant.Options.Values)
            .Select(ValueKey)
            .Where(value => value.Length > 0)
            .ToHashSet(StringComparer.Ordinal);

    // The panel variant's colour and size values PTT AVM does not list for the product; none when it lists no values.
    internal static IReadOnlyList<string> MissingOptionValues(string? localSignature, IReadOnlySet<string> optionValues)
    {
        if (optionValues.Count == 0 || string.IsNullOrWhiteSpace(localSignature)) return [];
        return VariantOptionSignature.ParseKeyed(localSignature)
            .Where(option => CatalogAttributeService.IsRealColorOptionKey(option.Key) || CatalogAttributeService.IsSizeOptionKey(option.Key))
            .Select(option => option.Value)
            .Where(value => value.Length > 0 && !optionValues.Contains(value))
            .ToList();
    }
}
