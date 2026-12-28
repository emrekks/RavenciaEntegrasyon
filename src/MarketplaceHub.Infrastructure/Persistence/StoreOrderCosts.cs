using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam.Contracts;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// What an order of the shop's own store (Shopify) costs it: no marketplace bills these, so only the shop knows them (plan 4.2). Cargo is
// what one parcel out costs, CardPercent and CardFixed what its card processor takes of a sale, PlatformPercent what Shopify takes of a
// sale paid outside Shopify Payments, PaysReturnCargo whether a return's way back is the shop's too. Stored under OrderCosts in the
// connection's settings, always whole. The installation's own shop has its figures here until it saves its own; any other shop without them
// is not costed: its cargo and card costs are unknown, never another shop's.
internal sealed record StoreOrderCosts(decimal Cargo, decimal CardPercent, decimal CardFixed, decimal PlatformPercent, bool PaysReturnCargo)
{
    internal const string SettingsProperty = "OrderCosts";

    // The owner, 24 Oct 2026: about 120 TL of cargo an order paid by the store, iyzico 4.29 % + 0.25 TL (BSMV included), Shopify Basic 2 %;
    // the customer pays a return's cargo.
    internal static readonly StoreOrderCosts Host = new(120m, 4.29m, 0.25m, 2m, PaysReturnCargo: false);

    internal static StoreOrderCosts? Read(string? settingsJson)
    {
        if (string.IsNullOrWhiteSpace(settingsJson)) return null;
        try
        {
            using var document = JsonDocument.Parse(settingsJson);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty(SettingsProperty, out var costs) && costs.ValueKind == JsonValueKind.Object
                && Amount(costs, nameof(Cargo)) is { } cargo && Amount(costs, nameof(CardPercent)) is { } card && Amount(costs, nameof(CardFixed)) is { } cardFixed
                && Amount(costs, nameof(PlatformPercent)) is { } platform && costs.TryGetProperty(nameof(PaysReturnCargo), out var pays) && pays.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? new(cargo, card, cardFixed, platform, pays.GetBoolean())
                    : null;
        }
        catch (JsonException) { return null; }
    }

    private static decimal? Amount(JsonElement costs, string name) =>
        costs.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var amount) && amount >= 0m ? amount : null;

    // Each own store of these and its costs; a store that is not here has none entered.
    internal static async Task<IReadOnlyDictionary<Guid, StoreOrderCosts>> ForAsync(AppDbContext db, Guid tenantId, IEnumerable<ReportChannelView> channels, CancellationToken cancellationToken)
    {
        var stores = channels.Where(channel => PlatformProfile.TryOf(channel.PlatformCode)?.ShopEntersOrderCosts == true).Select(channel => channel.Id).ToArray();
        if (stores.Length == 0) return new Dictionary<Guid, StoreOrderCosts>();
        var settings = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && stores.Contains(x.Id))
            .Select(x => new { x.Id, x.SettingsJson }).ToListAsync(cancellationToken);
        var entered = settings.Select(x => (x.Id, Costs: Read(x.SettingsJson))).ToList();
        var host = entered.Any(store => store.Costs is null) && await HostWorkspace.IsHostAsync(db, tenantId, cancellationToken) ? Host : null;
        return entered.Where(store => (store.Costs ?? host) is not null).ToDictionary(store => store.Id, store => (store.Costs ?? host)!);
    }

    // What the card processor and Shopify take of one sale. Neither takes anything of cash on delivery or a bank transfer (Shopify charges no
    // third-party transaction fee on a manual payment method: help.shopify.com, "Third-party transaction fees on Shopify bills"). An order
    // that does not name its payment, or names another kind, is taken as paid by card.
    internal decimal PaymentFee(decimal amount, string? paymentGatewaysJson) =>
        amount > 0m && !PaidByHand(paymentGatewaysJson) ? amount * (CardPercent + PlatformPercent) / 100m + CardFixed : 0m;

    private static bool PaidByHand(string? paymentGatewaysJson)
    {
        if (string.IsNullOrWhiteSpace(paymentGatewaysJson)) return false;
        string[] names;
        try
        {
            using var document = JsonDocument.Parse(paymentGatewaysJson);
            names = document.RootElement.ValueKind == JsonValueKind.Array
                ? [.. document.RootElement.EnumerateArray().Where(name => name.ValueKind == JsonValueKind.String).Select(name => name.GetString()!)] : [];
        }
        catch (JsonException) { return false; }
        return TrendyolEFaturamCanonicalPayload.ShopifyPaymentMeans(names) is "ON_DELIVERY" or "EFT";
    }
}
