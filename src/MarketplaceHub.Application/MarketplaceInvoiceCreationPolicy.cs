using System.Text.Json;

namespace MarketplaceHub.Application;

public static class MarketplaceInvoiceCreationPolicy
{
    public const string DisabledErrorCode = "INVOICE_CREATION_DISABLED";
    public const string DisabledMessage = "Fatura oluşturma bu bağlantı ayarlarında kapalı. Entegrasyonlar bölümünden açın.";

    // Trendyol issues its sellers' invoices itself where the seller chose so, and the panel would issue a second one for the same order:
    // a new sale invoice of a Trendyol order needs the connection's own "Trendyol Siparişine Panelden Fatura" too, off until the seller
    // turns it on. An invoice that exists is retried and delivered as before.
    public const string PanelInvoicesOffCode = "TRENDYOL_PANEL_INVOICES_OFF";
    public const string PanelInvoicesOffMessage = "Trendyol siparişine panelden fatura kesme bu bağlantının ayarlarında kapalı. Entegrasyonlar bölümünden, Trendyol’un Faturalama sekmesinden açılır.";

    // The stored setting; null where the connection has none (every marketplace but Trendyol, whose orders "Faturalama" alone decides).
    public static bool? PanelInvoices(string? platformCode, string? settingsJson) =>
        ByChoice(platformCode) ? StoredSwitch(settingsJson, "PanelInvoices") ?? false : null;

    public static string? PanelInvoicesUpdateRefusal(string? platformCode, bool? requested) =>
        requested is null || ByChoice(platformCode) ? null : "Panelden fatura ayarı yalnız Trendyol bağlantısında kullanılır.";

    private static bool ByChoice(string? platformCode) => PlatformProfile.TryOfIgnoreCase(platformCode)?.PanelInvoicesByChoice == true;

    // The per-connection "Faturalama" switch. Every marketplace connection carries it and the seller turns it on and off.
    public static string? UpdateRefusal(string? platformCode, bool? requested)
    {
        if (requested is null) return null;
        return ActiveIntegrationScope.IsMarketplace(platformCode) ? null : "Fatura oluşturma ayarı yalnız pazaryeri bağlantılarında kullanılabilir.";
    }

    public static bool IsEnabled(string? platformCode, string? settingsJson)
    {
        // N11 (SaveLinkSellerInvoice) and Pazarama (order/invoice-link) take an invoice link per order;
        // their connections store InvoiceCreationEnabled=false by default, so fiscal submission starts
        // only after the seller enables it on the connection. Shopify was locked off until 30 October 2026: a
        // Shopify connection invoices only once the seller has turned the switch on (no stored value reads as off).
        var shopify = string.Equals(platformCode, PlatformCodes.Shopify, StringComparison.OrdinalIgnoreCase);
        if (!ActiveIntegrationScope.IsMarketplace(platformCode)) return true;
        return string.IsNullOrWhiteSpace(settingsJson) ? !shopify : StoredSwitch(settingsJson, "InvoiceCreationEnabled") ?? !shopify;
    }

    // A switch of the stored settings: null when it was never stored, off when the settings cannot be read.
    private static bool? StoredSwitch(string? settingsJson, string name)
    {
        if (string.IsNullOrWhiteSpace(settingsJson)) return null;
        try
        {
            using var document = JsonDocument.Parse(settingsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                    return property.Value.ValueKind == JsonValueKind.True;
            }
            return null;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
