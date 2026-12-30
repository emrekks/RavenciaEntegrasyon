using System.Text.Json;
using System.Text.Json.Serialization;
using MarketplaceHub.Application;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// One field a marketplace's catalog list showed on a card: the field's id and its value id (null for a free-text value).
internal sealed record CardAttribute(string Id, string? ValueId)
{
    // On the Renk field alone: the content's colour as the marketplace writes it, the value id of its Web Color (null for none) and the
    // category it is in (TrendyolOwnWebColors). A list kept before 30 Dec 2026 has none of them.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Colour { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? WebColor { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Category { get; init; }
}

// The fields Trendyol's approved catalog list shows on each card, kept on the card's listing profile with the moment of the read
// (owner decision 19 Dec 2026: most Trendyol cards came from an import, so the panel's own send history knows nothing of them and
// every unmapped optional value stopped as "may be held"). The reads the panel makes anyway write it, no call of its own: the
// nightly listing verification and a full product import (a focused one, new-only, mapping-only, options or price/stock only,
// writes only its own field) (PlatformProfile.ReadsCardAttributes). Only the approved list: a card still waiting
// for approval or refused holds nothing live yet, and a draft is no card. PublicationLeftOutHistory reads it for seven days.
//
// A product is recorded only when every healthy link of its variants on the connection is among the variants of this page's
// cards: a product split over contents read on other pages, or with a variant the list did not show, keeps its last read (and
// that one ages out), so a partial list never says a field is absent. The write is an ExecuteUpdate that leaves the profile's
// Version alone (an observation, not an edit: the owner's open editor never conflicts with it); an unchanged list moves only
// RemoteAttributesReadAt, so the JSON is not written again every night.
internal static class CardAttributeReads
{
    // How long a read decides on its own; an older one says the reads stopped, and the send history decides again.
    internal static readonly TimeSpan Fresh = TimeSpan.FromDays(7);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal static bool IsFresh(DateTimeOffset? readAt, DateTimeOffset now) => readAt is { } at && now - at <= Fresh;

    // The card fields of one approved Trendyol content (its raw answer; schemas ApprovedAttribute and VariantAttribute of
    // filterApprovedProducts, offline trendyol-api-son.md ~30020-30070): the content's attributes and its variants', each value once,
    // a value with an id or a non-empty text only (a field with no value, attributeValues [], is not held). Null when the answer carries no attribute list at all: that says
    // nothing of the card (unknown stays unknown), unlike an empty list.
    internal static IReadOnlyList<CardAttribute>? FromRawJson(string rawJson, string? category = null)
    {
        try
        {
            using var document = JsonDocument.Parse(rawJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("attributes", out var own) || own.ValueKind != JsonValueKind.Array) return null;
            var found = new List<CardAttribute>();
            var colours = new ContentColours();
            Collect(root, found, colours);
            if (root.TryGetProperty("variants", out var variants) && variants.ValueKind == JsonValueKind.Array)
                foreach (var variant in variants.EnumerateArray().Where(variant => variant.ValueKind == JsonValueKind.Object)) Collect(variant, found, colours);
            return Normalize(colours.NotedOn(found, category));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string ToJson(IReadOnlyList<CardAttribute> attributes) => JsonSerializer.Serialize(attributes, JsonOptions);

    // The stored list; null when there is none or it cannot be read.
    internal static IReadOnlyList<CardAttribute>? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<List<CardAttribute>>(json, JsonOptions) is { } list ? Normalize(list) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // RecordAsync for a read that goes on whatever becomes of it: a failed write leaves the last read (it ages out), never the job.
    internal static async Task<int> TryRecordAsync(AppDbContext db, Guid tenantId, Guid connectionId, string? platformCode, IReadOnlyList<RemoteCatalogProduct> page,
        DateTimeOffset readAt, CancellationToken cancellationToken)
    {
        try
        {
            return await RecordAsync(db, tenantId, connectionId, platformCode, page, readAt, cancellationToken);
        }
        catch (Exception exception) when (DatabaseFaults.IsStoreFault(exception) || exception is JsonException)
        {
            return 0;
        }
    }

    // Records the cards of one page of the approved catalog list on their products' listing profiles. Returns the profiles written.
    internal static async Task<int> RecordAsync(AppDbContext db, Guid tenantId, Guid connectionId, string? platformCode, IReadOnlyList<RemoteCatalogProduct> page,
        DateTimeOffset readAt, CancellationToken cancellationToken)
    {
        if (PlatformProfile.TryOf(platformCode) is not { ReadsCardAttributes: true }) return 0;
        var cards = page.Where(card => !card.IsPendingApproval && !card.IsDraft && card.Variants.Count > 0)
            .Select(card => (Codes: Codes(card), Attributes: FromRawJson(card.RawJson, card.CategoryExternalId))).ToList();
        // A card whose answer carried no attribute list leaves its products unread (below: never complete).
        var unread = cards.Where(card => card.Attributes is null).SelectMany(card => card.Codes).ToHashSet(StringComparer.Ordinal);
        var allCodes = cards.SelectMany(card => card.Codes).ToHashSet(StringComparer.Ordinal);
        if (allCodes.Count == 0) return 0;
        var matched = await (from link in db.MarketplaceVariantLinks.AsNoTracking()
                             join variant in db.ProductVariants.AsNoTracking() on new { link.TenantId, link.VariantId } equals new { variant.TenantId, VariantId = variant.Id }
                             where link.TenantId == tenantId && link.ConnectionId == connectionId
                                 && (allCodes.Contains(link.ExternalId) || (link.ExternalBarcode != null && allCodes.Contains(link.ExternalBarcode)))
                             select new { link.Id, link.ExternalId, link.ExternalBarcode, variant.ProductId }).ToListAsync(cancellationToken);
        if (matched.Count == 0) return 0;
        var seenLinks = new Dictionary<Guid, HashSet<Guid>>();
        var fields = new Dictionary<Guid, List<CardAttribute>>();
        foreach (var card in cards)
        {
            foreach (var group in matched.Where(link => card.Codes.Contains(link.ExternalId) || (link.ExternalBarcode is { } barcode && card.Codes.Contains(barcode)))
                         .GroupBy(link => link.ProductId))
            {
                if (!seenLinks.ContainsKey(group.Key)) (seenLinks[group.Key], fields[group.Key]) = ([], []);
                seenLinks[group.Key].UnionWith(group.Select(link => link.Id));
                fields[group.Key].AddRange(card.Attributes ?? []);
            }
        }
        var productIds = seenLinks.Keys.ToArray();
        var healthyLinks = await (from link in db.MarketplaceVariantLinks.AsNoTracking()
                                  join variant in db.ProductVariants.AsNoTracking() on new { link.TenantId, link.VariantId } equals new { variant.TenantId, VariantId = variant.Id }
                                  where link.TenantId == tenantId && link.ConnectionId == connectionId && productIds.Contains(variant.ProductId) && link.HealthStatus == null
                                  select new { link.Id, variant.ProductId }).ToListAsync(cancellationToken);
        var unreadProducts = matched.Where(link => unread.Contains(link.ExternalId) || (link.ExternalBarcode is { } barcode && unread.Contains(barcode))).Select(link => link.ProductId).ToHashSet();
        var complete = productIds.Where(productId => !unreadProducts.Contains(productId) && healthyLinks.Where(link => link.ProductId == productId).All(link => seenLinks[productId].Contains(link.Id))).ToArray();
        if (complete.Length == 0) return 0;
        var profiles = await db.ChannelListingProfiles.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && complete.Contains(x.ProductId))
            .Select(x => new { x.Id, x.ProductId, x.RemoteAttributesJson })
            .ToListAsync(cancellationToken);
        var at = readAt.ToUniversalTime();
        var unchanged = new List<Guid>();
        foreach (var profile in profiles)
        {
            var read = Normalize(fields[profile.ProductId]);
            if (Parse(profile.RemoteAttributesJson) is { } known && known.SequenceEqual(read)) { unchanged.Add(profile.Id); continue; }
            var json = ToJson(read);
            // A newer read already written (a concurrent run) is never put back by an older one.
            await db.ChannelListingProfiles
                .Where(x => x.TenantId == tenantId && x.Id == profile.Id && (x.RemoteAttributesReadAt == null || x.RemoteAttributesReadAt <= at))
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.RemoteAttributesJson, json).SetProperty(x => x.RemoteAttributesReadAt, at), cancellationToken);
        }
        if (unchanged.Count > 0)
            await db.ChannelListingProfiles
                .Where(x => x.TenantId == tenantId && unchanged.Contains(x.Id) && (x.RemoteAttributesReadAt == null || x.RemoteAttributesReadAt < at))
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.RemoteAttributesReadAt, at), cancellationToken);
        return profiles.Count;
    }

    private static HashSet<string> Codes(RemoteCatalogProduct card) =>
        card.Variants.SelectMany(variant => new[] { variant.ExternalVariantId, variant.Barcode?.Trim() })
            .Where(code => !string.IsNullOrWhiteSpace(code)).Select(code => code!).ToHashSet(StringComparer.Ordinal);

    // The colour of one content and its Web Color. A content that names several colours is noted with none: which one a value is of is not known.
    private sealed class ContentColours
    {
        public HashSet<string> FieldIds { get; } = new(StringComparer.Ordinal);
        public List<string> Names { get; } = [];
        public HashSet<string> WebColors { get; } = new(StringComparer.Ordinal);

        public IEnumerable<CardAttribute> NotedOn(List<CardAttribute> found, string? category) =>
            Names.Count == 0 || Names.Any(name => !CatalogKeyNormalizer.SameKey(name, Names[0], 320)) ? found
                : found.Select(field => FieldIds.Contains(field.Id) ? field with { Colour = Names[0], WebColor = WebColors is { Count: 1 } && WebColors.First() is { Length: > 0 } webColor ? webColor : null, Category = category } : field);
    }

    private static void Collect(JsonElement owner, List<CardAttribute> found, ContentColours colours)
    {
        if (!owner.TryGetProperty("attributes", out var attributes) || attributes.ValueKind != JsonValueKind.Array) return;
        foreach (var attribute in attributes.EnumerateArray())
        {
            if (attribute.ValueKind != JsonValueKind.Object || Text(attribute, "attributeId") is not { } id) continue;
            // The content's own fields (ApprovedAttribute) list their values under attributeValues; a variant's, and the v2 sample's
            // content, name one value flat (attributeValueId, attributeValue or customAttributeValue).
            var values = attribute.TryGetProperty("attributeValues", out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.Object).ToList()
                : [attribute];
            foreach (var value in values)
            {
                var (valueId, text) = (Text(value, "attributeValueId"), Text(value, "attributeValue") ?? Text(value, "customAttributeValue"));
                if (valueId is null && text is null) continue;
                found.Add(new(id, valueId));
                if (Text(attribute, "attributeName") is not { } name) continue;
                if (CatalogAttributeService.IsWebColorOptionKey(name)) colours.WebColors.Add(valueId ?? "");
                if (text is null || !TrendyolColorValuePolicy.UsesCustomPanelColorValue(name)) continue;
                colours.FieldIds.Add(id);
                colours.Names.Add(text);
            }
        }
    }

    private static string? Text(JsonElement owner, string name) =>
        owner.TryGetProperty(name, out var value) ? value.ValueKind switch
        {
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.String when !string.IsNullOrWhiteSpace(value.GetString()) => value.GetString()!.Trim(),
            _ => null
        } : null;

    private static List<CardAttribute> Normalize(IEnumerable<CardAttribute> attributes) =>
        [.. attributes.Distinct().OrderBy(x => x.Id, StringComparer.Ordinal).ThenBy(x => x.ValueId, StringComparer.Ordinal)
            .ThenBy(x => x.Colour, StringComparer.Ordinal).ThenBy(x => x.WebColor, StringComparer.Ordinal).ThenBy(x => x.Category, StringComparer.Ordinal)];
}
