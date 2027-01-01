using System.Text.Json;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Which variant a product update's request and answer speak of (HepsiburadaProductUpdateComposer). The stock code sent is the one Hepsiburada
// lists the variant under: it can be another variant's code in the panel, and can have changed since. So it is read through the HB code that
// went beside it in the request.
internal sealed class HepsiburadaSentCodes
{
    private readonly Dictionary<Guid, string> _hbSkuByVariant;
    private readonly Dictionary<string, string> _hbSkuBySentCode = new(StringComparer.OrdinalIgnoreCase);

    internal HepsiburadaSentCodes(Dictionary<Guid, string> hbSkuByVariant, string? requestJson)
    {
        _hbSkuByVariant = hbSkuByVariant;
        if (string.IsNullOrWhiteSpace(requestJson)) return;
        using var request = JsonDocument.Parse(requestJson);
        if (request.RootElement.ValueKind != JsonValueKind.Object || !request.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return;
        foreach (var item in items.EnumerateArray())
            if (Text(item, "merchantSku") is { } sent && (Text(item, "hepsiburadaSku") ?? Text(item, "hbSku")) is { } hbSku) _hbSkuBySentCode.TryAdd(sent, hbSku);
    }

    internal static async Task<HepsiburadaSentCodes> ReadAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid[] variantIds, string? requestJson, CancellationToken cancellationToken) =>
        new(await db.MarketplaceVariantLinks.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && variantIds.Contains(x.VariantId))
            .ToDictionaryAsync(x => x.VariantId, x => x.ExternalId, cancellationToken), requestJson);

    internal string? HbSku(Guid variantId) => _hbSkuByVariant.GetValueOrDefault(variantId);

    // The listing an answer's line names by the stock code sent or the HB code.
    internal ChannelListingVariant? ListingOf(IReadOnlyList<ChannelListingVariant> listings, string key)
    {
        var sent = _hbSkuBySentCode.TryGetValue(key.Trim(), out var hbSku);
        var linked = listings.FirstOrDefault(x => Same(HbSku(x.VariantId), sent ? hbSku! : key));
        // A code the request carried is never read as a panel code: that would name another variant once its link has changed.
        return linked ?? (sent ? null : listings.FirstOrDefault(x => Same(x.ExternalSku, key)));
    }

    private static string? Text(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString()?.Trim() is { Length: > 0 } text ? text : null;

    private static bool Same(string? left, string right) => string.Equals(left?.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);
}
