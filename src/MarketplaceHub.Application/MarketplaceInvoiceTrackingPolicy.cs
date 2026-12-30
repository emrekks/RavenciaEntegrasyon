using System.Text.Json;

namespace MarketplaceHub.Application;

// The per-connection "Fatura Takibi" switch: does an order of this store without an invoice count as waiting for one? A seller who
// issues invoices outside the panel may switch it off. It decides what is counted and listed as waiting, and nothing else: no invoice
// is created, sent, cancelled or left unread because of it, and the cargo label rule (LabelInvoiceGate) does not read it.
public static class MarketplaceInvoiceTrackingPolicy
{
    public const string SettingProperty = "InvoiceTrackingEnabled";
    public const string CreationOnMessage = "Fatura oluşturma açıkken fatura takibi kapatılamaz.";

    // On unless the seller switched it off, and always on while the panel creates the store's invoices (Faturalama): the stored choice
    // is kept meanwhile and counts again once Faturalama is off. Missing or unreadable settings read as on.
    public static bool IsTracked(string? platformCode, string? settingsJson)
    {
        if (!ActiveIntegrationScope.IsMarketplace(platformCode) || string.IsNullOrWhiteSpace(settingsJson)) return true;
        return !IsSwitchedOff(settingsJson) || MarketplaceInvoiceCreationPolicy.IsEnabled(platformCode, settingsJson);
    }

    public static string? UpdateRefusal(string? platformCode, bool? requested, bool invoiceCreationAfterSave)
    {
        if (requested is null) return null;
        if (!ActiveIntegrationScope.IsMarketplace(platformCode)) return "Fatura takibi ayarı yalnız pazaryeri bağlantılarında kullanılabilir.";
        return requested == false && invoiceCreationAfterSave ? CreationOnMessage : null;
    }

    private static bool IsSwitchedOff(string settingsJson)
    {
        try
        {
            using var document = JsonDocument.Parse(settingsJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.EnumerateObject().Any(property =>
                    string.Equals(property.Name, SettingProperty, StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.False);
        }
        catch (JsonException) { return false; }
    }
}
