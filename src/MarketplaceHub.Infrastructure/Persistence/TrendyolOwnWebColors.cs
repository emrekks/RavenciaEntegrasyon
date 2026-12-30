using System.Globalization;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The Web Color Trendyol itself holds for a card's colour, read from its own approved list (CardAttributeReads).
internal sealed record TrendyolOwnWebColor(string Colour, long ValueId);

// What a send that writes the card's attribute list gives as Web Color where the panel says none (30 Dec 2026): after the choice made on
// the card and the colour's own match, Trendyol's value of that colour goes back to it, so the list does not delete it. Nothing is stored
// in the panel: a copy would grow old when the value changes on Trendyol. Only what is certain counts: this store's read of at most seven
// days, of the category the card is sent in, one value for the colour (two contents of one colour that differ say nothing), still in
// the category's list, and no send of the panel since that gave the colour another one. A read kept before the colours were
// noted with it says nothing. The send and the publish card (PublicationAttributeHistoryView.OwnWebColors) ask here alike.
internal static class TrendyolOwnWebColors
{
    internal static ReferenceItem? WebColorField(IEnumerable<ReferenceItem> fields) => fields.FirstOrDefault(field => CatalogAttributeService.IsWebColorOptionKey(field.Name));

    private static bool Same(string? left, string? right) => CatalogKeyNormalizer.SameKey(left, right, 320);

    internal static long? Of(IReadOnlyList<TrendyolOwnWebColor> own, string? colour) => own.FirstOrDefault(item => Same(item.Colour, colour))?.ValueId;

    internal static async Task<IReadOnlyList<TrendyolOwnWebColor>> ReadAsync(AppDbContext db, ChannelListingProfile profile, string categoryExternalId, IReadOnlyList<ReferenceItem> fields,
        DateTimeOffset now, PublicationSharedReads? shared, CancellationToken cancellationToken)
    {
        if (!CardAttributeReads.IsFresh(profile.RemoteAttributesReadAt, now) || CardAttributeReads.Parse(profile.RemoteAttributesJson) is not { } read) return [];
        if (WebColorField(fields) is not { } webColor || fields.FirstOrDefault(field => TrendyolColorValuePolicy.UsesCustomPanelColorValue(field.Name)) is not { } colourField) return [];
        var contents = read.Where(field => field.Id == colourField.ExternalId).ToList();
        if (contents.Any(content => content.Colour is null)) return [];
        var own = contents.GroupBy(content => CatalogKeyNormalizer.Key(content.Colour, 320), StringComparer.Ordinal)
            .Where(colour => colour.Select(content => (content.WebColor, content.Category)).Distinct().Count() == 1)
            .Select(colour => colour.First())
            .Where(content => content.WebColor is not null && content.Category == categoryExternalId)
            .ToList();
        if (own.Count == 0) return [];
        var sent = (await PublicationLeftOutHistory.SendsAsync(db, profile.TenantId, profile.ConnectionId, profile.ProductId, cancellationToken))
            .Where(send => PublicationLeftOutHistory.MayBeNewer(send, profile.RemoteAttributesReadAt!.Value))
            .SelectMany(send => PublicationLeftOutHistory.AttributeLists(send.JobType, send.PayloadJson, profile.ProductId) ?? [])
            .SelectMany(PublicationLeftOutHistory.AttributesOfItems)
            .Select(item => (Colour: Value(item, colourField.ExternalId, "customAttributeValue"), WebColor: Value(item, webColor.ExternalId, "attributeValueId")))
            .Where(item => item.WebColor is not null).Distinct().ToList();
        own.RemoveAll(content => sent.Any(item => item.WebColor != content.WebColor && (item.Colour is null || Same(item.Colour, content.Colour))));
        var ids = own.Select(content => content.WebColor!).Distinct().ToArray();
        if (ids.Length == 0) return [];
        var (tenantId, connectionId, scope) = (profile.TenantId, profile.ConnectionId, $"{categoryExternalId}/{webColor.ExternalId}");
        var listed = await db.ReferenceListEntriesOf(tenantId).Where(item => item.ConnectionId == connectionId && item.ResourceType == "ATTRIBUTE_VALUES" && item.SnapshotScopeExternalId == scope && item.SnapshotIsCurrent
            && ids.Contains(item.ExternalId) && item.IsActive).Select(item => item.ExternalId).ToListAsync(shared, cancellationToken);
        return [.. own.Where(content => listed.Contains(content.WebColor!))
            .Select(content => long.TryParse(content.WebColor, NumberStyles.None, CultureInfo.InvariantCulture, out var valueId) ? new TrendyolOwnWebColor(content.Colour!, valueId) : null)
            .OfType<TrendyolOwnWebColor>()];
    }

    // The colours of a card whose Web Color a send would take from Trendyol, for the publish card: null when there is none.
    internal static async Task<IReadOnlyList<string>?> ColoursAsync(AppDbContext db, ChannelListingProfile profile, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!CardAttributeReads.IsFresh(profile.RemoteAttributesReadAt, now) || CardAttributeReads.Parse(profile.RemoteAttributesJson)?.Any(field => field.WebColor is not null) != true) return null;
        var (tenantId, connectionId, productId) = (profile.TenantId, profile.ConnectionId, profile.ProductId);
        var categoryId = await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && x.Id == productId).Select(x => x.CategoryId).SingleOrDefaultAsync(cancellationToken);
        var category = await (from mapping in db.CategoryMappings.AsNoTracking()
                              join list in db.ReferenceSnapshots.AsNoTracking() on mapping.SnapshotId equals list.Id
                              where mapping.TenantId == tenantId && mapping.ConnectionId == connectionId && mapping.LocalId == categoryId && mapping.Status == "VERIFIED"
                                  && list.TenantId == tenantId && list.ConnectionId == connectionId && list.ResourceType == "CATEGORIES" && list.IsCurrent
                              select mapping.ExternalId).FirstOrDefaultAsync(cancellationToken);
        if (category is null) return null;
        var fieldListId = await db.ReferenceSnapshots.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == "CATEGORY_ATTRIBUTES" && x.ScopeExternalId == category && x.IsCurrent)
            .Select(x => (Guid?)x.Id).FirstOrDefaultAsync(cancellationToken);
        if (fieldListId is null) return null;
        var fields = await db.ReferenceEntriesOf(tenantId).Where(x => x.TenantId == tenantId && x.SnapshotId == fieldListId && x.ResourceType == "CATEGORY_ATTRIBUTES" && x.IsActive).ToListAsync(cancellationToken);
        return await ReadAsync(db, profile, category, fields, now, null, cancellationToken) is { Count: > 0 } own ? [.. own.Select(item => item.Colour).Order(StringComparer.Ordinal)] : null;
    }

    private static string? Value(JsonElement attributes, string fieldId, string name)
    {
        foreach (var attribute in attributes.EnumerateArray())
            if (attribute.ValueKind == JsonValueKind.Object && attribute.TryGetProperty("attributeId", out var id) && id.ToString() == fieldId && attribute.TryGetProperty(name, out var value))
                return value.ToString();
        return null;
    }
}
