using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// Whether the colour and size Hepsiburada itself names for a listing are those of the panel variant it is tied to. The listing read
// the ties are made from carries neither: it names the seller's stock code only, and a seller whose codes are mixed up between the
// colours and sizes of a model had 435 listings tied to the wrong variant (31 Dec 2026). The merchant's product list (the read of
// Katalog Yapısı) carries the product's attributes. Read before the nightly link verification's first page; it only counts: the result is
// kept in the connection's cursor row (Resource), no link, price, stock or notice follows from it.
internal static class HepsiburadaListingOptionCheck
{
    internal const string Resource = "LISTING_OPTION_CHECK";
    internal const int PageSize = 500;
    // 20,000 listings; a longer list is counted as far as it was read and says so (Whole).
    internal const int PageCap = 40;
    // The requests may wait for the store's share of Hepsiburada's limit; the job holds the store's product lane meanwhile.
    private static readonly TimeSpan Longest = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan AskedAgainAfter = TimeSpan.FromHours(6);
    private const int KeptVariants = 30;
    private const int KeptPairs = 60;
    private const int KeptNames = 15;
    private const string OwnIdEnding = "_variant_property";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // Received: rows read, Total: how many Hepsiburada says there are; Whole only when all of them were read. Listed: codes read. Named: those whose
    // attributes name a colour or a size, Both: those that name the two. Linked: live links of variants in use whose code was listed; each is one of:
    // Same: every one of the two axes the tied variant has is named and has its value. Partly: the axes named agree, one the variant has is not
    // named. Another: they do not agree, and exactly one other variant of its model does. Differs: none or several do. Silent: the listing names
    // neither. Alone: those of Another whose variant no other listing of the store names by its colour and size (an untied listing of the same Hepsiburada
    // group counts), and no tie holds that its listing does not speak against: only these could ever be tied by colour and size against the
    // seller's code (a colour the marketplace writes wrong names a variant listed already).
    // TwoNames: listings naming an axis twice with two values (the attribute's own id is believed, not the general name). Variants: the tied variants
    // of Another, the first ones. AnotherPairs, DiffersPairs: "panel > Hepsiburada" with how many, the axes that disagree only. Options: the
    // attribute names, colours and sizes first.
    internal sealed record Result(DateTimeOffset At, int Pages, int Received, int? Total, bool Whole, int Listed, int Named, int Both, int Linked, int Same, int Partly, int Another, int Differs, int Silent,
        int Alone, int TwoNames, string[] AnotherPairs, string[] DiffersPairs, string[] Options, Guid[] Variants, string? Error);

    private sealed record Tied(Guid VariantId, string ExternalId, string? Signature, Guid? ModelId);

    // A database that is slow or away, or a marketplace that keeps it waiting, never stops the verification it stands before. A check that did
    // not end writes nothing; the record keeps the time of the last one that did. A run whose first page is tried again does not ask again.
    internal static async Task TryRunAsync(AppDbContext db, IProductPort products, Func<string, AdapterContext> context, Guid tenantId, Guid connectionId,
        Func<CancellationToken, Task<SyncCursor>> cursorOf, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        var (done, _) = await SideRead.TryAsync("Hepsiburada listing option check", async time =>
        {
            var cursor = await cursorOf(time);
            if (ReadAt(cursor.OpaqueCursor) is { } last && timeProvider.GetUtcNow() - last < AskedAgainAfter) return null;
            try { return await RunAsync(db, products, context, tenantId, connectionId, cursor, timeProvider, time); }
            // A value that is no valid text cannot be normalised; it is the marketplace's, and no reason to stop the verification.
            catch (ArgumentException) { return null; }
        }, db.GetService<ILoggerFactory>().CreateLogger(typeof(HepsiburadaListingOptionCheck)), cancellationToken, onCallersContext: true, Longest);
        // A row it could not save is not left for the job's own save.
        if (!done) db.ChangeTracker.Clear();
    }

    private static DateTimeOffset? ReadAt(string? stored)
    {
        try { return string.IsNullOrWhiteSpace(stored) ? null : JsonSerializer.Deserialize<Result>(stored, Json)?.At; }
        catch (JsonException) { return null; }
    }

    private static async Task<Result?> RunAsync(AppDbContext db, IProductPort products, Func<string, AdapterContext> context, Guid tenantId, Guid connectionId, SyncCursor cursor, TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var optionsByCode = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        var groupByCode = new Dictionary<string, string>(StringComparer.Ordinal);
        string? error = null;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var (pages, received, twoNames) = (0, 0, 0);
        int? total = null;
        string? next = null;
        do
        {
            var read = await products.ListCatalogAsync(context($"listing-options:{next ?? "0"}"), new(next, PageSize), new ProductReadFilter(null, CatalogStructure: true), cancellationToken);
            if (!read.IsSuccess) { error = read.Error?.Code ?? "UNKNOWN"; break; }
            pages++;
            received += read.Value!.Items.Count;
            total = read.Value.TotalCount ?? total;
            foreach (var item in read.Value.Items)
            {
                foreach (var variant in item.Variants)
                {
                    names.UnionWith(variant.Options.Keys);
                    if (!optionsByCode.TryAdd(Key(variant.ExternalVariantId), Axes(variant.Options))) continue;
                    if (NamesAnAxisTwice(variant.Options)) twoNames++;
                    if (!string.IsNullOrWhiteSpace(variant.ModelCode)) groupByCode[Key(variant.ExternalVariantId)] = variant.ModelCode.Trim();
                }
            }
            var following = read.Value.HasMore ? read.Value.NextCursor : null;
            next = following == next ? null : following;
        }
        while (next is not null && pages < PageCap);

        var tied = await (from link in db.MarketplaceVariantLinks.AsNoTracking()
                          join variant in db.ProductVariants.AsNoTracking() on new { link.TenantId, link.VariantId } equals new { variant.TenantId, VariantId = variant.Id }
                          join card in db.Products.AsNoTracking() on new { variant.TenantId, Id = variant.ProductId } equals new { card.TenantId, card.Id }
                          where link.TenantId == tenantId && link.ConnectionId == connectionId && link.HealthStatus != MarketplaceVariantLinkHealth.Unlinked
                              && variant.Status != ProductStatus.Archived && card.Status != ProductStatus.Archived
                          orderby link.VariantId
                          select new Tied(link.VariantId, link.ExternalId, variant.OptionSignature, card.FamilyId)).ToListAsync(cancellationToken);
        var listed = tied.Where(link => optionsByCode.ContainsKey(Key(link.ExternalId))).ToList();
        var silent = listed.Count(link => optionsByCode[Key(link.ExternalId)].Count == 0);
        var apart = listed.Where(link => optionsByCode[Key(link.ExternalId)] is { Count: > 0 } options && !CatalogImportService.SameColorAndSize(link.Signature, options)).ToList();
        var partly = listed.Count(link => optionsByCode[Key(link.ExternalId)] is { Count: 1 } options && CatalogImportService.SameColorAndSize(link.Signature, options) && AxesOf(link.Signature) > 1);
        var modelIds = apart.Where(link => link.ModelId is not null).Select(link => link.ModelId).Distinct().ToArray();
        var siblings = modelIds.Length == 0 ? [] : await (from variant in db.ProductVariants.AsNoTracking()
                                                          join card in db.Products.AsNoTracking() on new { variant.TenantId, Id = variant.ProductId } equals new { card.TenantId, card.Id }
                                                          where variant.TenantId == tenantId && modelIds.Contains(card.FamilyId)
                                                              && variant.Status != ProductStatus.Archived && card.Status != ProductStatus.Archived
                                                          select new { card.FamilyId, variant.Id, variant.OptionSignature }).ToListAsync(cancellationToken);
        var byModel = siblings.ToLookup(row => row.FamilyId);
        Guid? Named(Guid model, string code) =>
            byModel[model].Where(row => CatalogImportService.SameColorAndSize(row.OptionSignature, optionsByCode[code])).Take(2).ToList() is [var only] ? only.Id : null;

        var named = listed.Where(link => link.ModelId is { } model && byModel.Contains(model)).Select(link => (Link: link, Variant: Named(link.ModelId!.Value, Key(link.ExternalId))))
            .Where(row => row.Variant is not null).ToDictionary(row => row.Link, row => row.Variant!.Value);
        var another = apart.Where(named.ContainsKey).ToList();
        // A listing tied to nothing belongs to the model that the tied listings of its group agree on.
        var modelOfGroup = listed.Where(link => link.ModelId is not null && groupByCode.ContainsKey(Key(link.ExternalId))).GroupBy(link => groupByCode[Key(link.ExternalId)], link => link.ModelId!.Value)
            .Where(group => group.Distinct().Count() == 1).ToDictionary(group => group.Key, group => group.First());
        var untied = groupByCode.Where(row => modelOfGroup.ContainsKey(row.Value)).ExceptBy(tied.Select(link => Key(link.ExternalId)), row => row.Key).Select(row => Named(modelOfGroup[row.Value], row.Key));
        var claims = named.Values.Concat(untied.OfType<Guid>()).CountBy(id => id).ToDictionary();
        var held = tied.Except(another).Select(link => link.VariantId).ToHashSet();
        var alone = another.Count(link => claims[named[link]] == 1 && !held.Contains(named[link]));

        var result = new Result(timeProvider.GetUtcNow(), pages, received, total, error is null && total is { } all && received >= all, optionsByCode.Count,
            optionsByCode.Values.Count(options => options.Count > 0), optionsByCode.Values.Count(options => options.Count > 1), listed.Count,
            listed.Count - silent - apart.Count - partly, partly, another.Count, apart.Count - another.Count, silent, alone, twoNames,
            Pairs(another), Pairs(apart.Except(another)),
            [.. names.OrderByDescending(name => Axis(name) is not null).ThenBy(name => name, StringComparer.Ordinal).Take(KeptNames)], [.. another.Take(KeptVariants).Select(link => link.VariantId)], error);
        SyncCursorWrites.SetCursor(cursor, Fit(result));
        cursor.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        return result;

        string[] Pairs(IEnumerable<Tied> links) =>
            [.. links.Select(link => Disagreement(link.Signature, optionsByCode[Key(link.ExternalId)])).CountBy(pair => pair).OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key, StringComparer.Ordinal)
                .Take(KeptPairs).Select(pair => $"{pair.Key}: {pair.Value}")];
    }

    // What the two sides call the axes they disagree on: "Buz Mavi > Açık Buz Mavisi", "M > L"; an axis the variant lacks is "-".
    private static string Disagreement(string? signature, IReadOnlyDictionary<string, string> options)
    {
        var apart = options.Where(option => !CatalogImportService.SameColorAndSize(signature, new Dictionary<string, string> { [option.Key] = option.Value })).ToList();
        var local = VariantOptionSignature.Parse(signature).Where(part => Axis(part.Key) is not null).ToLookup(part => Axis(part.Key), part => part.Value);
        return string.Join(", ", apart.Select(option => $"{Short(local[option.Key].FirstOrDefault() ?? "-")} > {Short(option.Value)}"));
    }

    private static string Short(string value) => value.Length <= 40 ? value : value[..40];

    // The cursor column holds 4,096 characters: the names give way first, then the rarer pairs.
    internal static string Fit(Result result)
    {
        var text = JsonSerializer.Serialize(result, Json);
        for (var kept = KeptPairs; text.Length > 4_000 && kept > 0; kept /= 2)
            text = JsonSerializer.Serialize(result with { Options = [], AnotherPairs = [.. result.AnotherPairs.Take(kept)], DiffersPairs = [.. result.DiffersPairs.Take(kept)] }, Json);
        return text;
    }

    private static string Key(string code) => code.Trim().ToUpperInvariant();

    private static int AxesOf(string? signature) =>
        string.IsNullOrWhiteSpace(signature) ? 0 : VariantOptionSignature.ParseKeyed(signature).Keys.Select(Axis).OfType<string>().Distinct(StringComparer.Ordinal).Count();

    // An attribute is named by its name ("Renk") or by its own id ("renk_variant_property").
    private static string? Axis(string name)
    {
        var plain = name.EndsWith(OwnIdEnding, StringComparison.OrdinalIgnoreCase) ? name[..^OwnIdEnding.Length] : name;
        return CatalogAttributeService.IsRealColorOptionKey(plain) ? "Renk" : CatalogAttributeService.IsSizeOptionKey(plain) ? "Beden" : null;
    }

    private static bool NamesAnAxisTwice(IReadOnlyDictionary<string, string> options) =>
        options.Where(option => !string.IsNullOrWhiteSpace(option.Value)).GroupBy(option => Axis(option.Key))
            .Any(axis => axis.Key is not null && axis.Select(option => CatalogKeyNormalizer.Key(option.Value, 120)).Distinct(StringComparer.Ordinal).Count() > 1);

    private static Dictionary<string, string> Axes(IReadOnlyDictionary<string, string> options)
    {
        var axes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var option in options.OrderByDescending(option => option.Key.EndsWith(OwnIdEnding, StringComparison.OrdinalIgnoreCase)))
            if (!string.IsNullOrWhiteSpace(option.Value) && Axis(option.Key) is { } axis) axes.TryAdd(axis, option.Value);
        return axes;
    }
}
