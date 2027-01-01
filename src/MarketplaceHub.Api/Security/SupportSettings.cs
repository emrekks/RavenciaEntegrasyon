namespace MarketplaceHub.Api.Security;

// The settings of a firm's panel the platform administrator may change from inside it (owner, 1 Jan 2027: "panel ayarlarını vs değişebileyim
// sadece siparişin kargo durumu gibi mağaza işlemlerini salt okunur yapalım"). Each row opens one address, as its endpoint is mapped; whatever
// is not here stays closed (SupportSessionMiddleware), a new endpoint too. Left out on purpose: everything that is the shop's own work, every
// invoice switch and the invoice provider's connection (SupportSettingChanges refuses it), its users, passwords and second factors, adding,
// hiding, emptying or deleting a store, starting a run or a first send by hand, and the marketplace's notifications, whose answer carries the
// address and password given to the marketplace.
internal static class SupportSettings
{
    // Label: as the firm's history in the Admin Paneli names it. Asks: saving it asks the marketplace with the firm's key; for the others a
    // request going out is stopped. Always: recorded also when no setting changed by it.
    internal sealed record Setting(string Label, bool Asks = false, bool Always = false);

    private const string Connection = "/api/v1/connections/{id:guid}";

    internal static readonly IReadOnlyDictionary<string, Setting> Open = new Dictionary<string, Setting>(StringComparer.Ordinal)
    {
        [$"PATCH {Connection}"] = new("Bağlantı ayarları"),
        [$"PUT {Connection}/active"] = new("Bağlantının durumu", Asks: true),
        [$"PUT {Connection}/credential"] = new("API bilgileri", Asks: true),
        [$"POST {Connection}/test-jobs"] = new("Bağlantı testi", Asks: true, Always: true),
        [$"PUT {Connection}/external-write-group"] = new("Dış yazma akışları"),
        [SyncPolicy] = new("Veri akışı"),
        [$"PUT {Connection}/cost-figures"] = new("Mağaza masrafları"),
        [$"PUT {Connection}/order-costs"] = new("Sipariş masrafları"),
        ["PUT /api/v1/connections/{connectionId:guid}/full-stock-reconcile/schedule"] = new("Stok ve Fiyat Kontrolü zamanı"),
        ["PUT /api/v1/settings/appearance"] = new("Görünüm"),
        ["PUT /api/v1/settings/shipping-label"] = new("Kargo Etiketi"),
        ["PUT /api/v1/settings/shipping-label-templates"] = new("Etiket Şablonları")
    };

    private const string SyncPolicy = $"PUT {Connection}/sync-policies/{{resourceType}}";
    // The flow that follows the firm's invoices.
    private const string InvoiceFlow = "ORDER_INVOICE_RECONCILIATION";

    internal static Setting? Of(HttpContext context)
    {
        if (context.GetEndpoint() is not RouteEndpoint { RoutePattern.RawText: { } pattern }) return null;
        var address = $"{context.Request.Method.ToUpperInvariant()} {pattern}";
        if (address == SyncPolicy && string.Equals((context.Request.RouteValues["resourceType"] as string)?.Trim(), InvoiceFlow, StringComparison.OrdinalIgnoreCase)) return null;
        return Open.GetValueOrDefault(address);
    }

    // The store whose setting it is; null for a setting of the whole firm.
    internal static Guid? Store(HttpContext context) =>
        Guid.TryParse((context.Request.RouteValues["id"] ?? context.Request.RouteValues["connectionId"])?.ToString(), out var id) ? id : null;
}
