using System.Text.Json;

namespace MarketplaceHub.Infrastructure.Persistence;

// The n11 product an order line was sold as: an n11 return names the product, not the line (ReturnReadService.ResolveN11ReturnOrderLinesAsync).
internal static class N11ReturnProducts
{
    internal static string? OfLine(string? snapshotJson)
    {
        if (string.IsNullOrWhiteSpace(snapshotJson)) return null;
        try
        {
            using var document = JsonDocument.Parse(snapshotJson);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("productId", out var value)
                ? value.ValueKind switch
                {
                    JsonValueKind.String => value.GetString()?.Trim(),
                    JsonValueKind.Number => value.GetRawText(),
                    _ => null
                }
                : null;
        }
        catch (JsonException) { return null; }
    }
}
