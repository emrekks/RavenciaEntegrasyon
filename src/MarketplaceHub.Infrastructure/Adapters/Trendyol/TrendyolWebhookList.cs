using System.Text.Json;
using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Adapters.Trendyol;

// The webhooks a seller has registered at Trendyol, from the list answer.
internal static class TrendyolWebhookList
{
    // The answer is the list itself, [] when there is none. Anything else is not "no webhooks": a registration of the panel's
    // would be taken for gone (InstantNotificationService.SettleRegistrationAsync).
    internal static IReadOnlyList<RemoteWebhook> Read(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array) throw new JsonException("Trendyol webhook answer is not a list.");
        var webhooks = new List<RemoteWebhook>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (!item.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String) continue;
            webhooks.Add(new(
                id.GetString()!,
                item.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String ? url.GetString() : null,
                item.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String ? status.GetString()!.ToUpperInvariant() : "UNKNOWN",
                item.TryGetProperty("username", out var username) && username.ValueKind == JsonValueKind.String ? username.GetString() : null));
        }
        return webhooks;
    }
}
