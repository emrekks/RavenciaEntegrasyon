using System.Text.Json;
using MarketplaceHub.Application;
using static MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam.Contracts.TrendyolEFaturamCanonicalPayload;

namespace MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam.Contracts;

// The recipient of the E-Faturam request: its last checks and its recipientInfo, written once and used both by the request
// (TrendyolEFaturamCanonicalPayload.Create) and by "Fatura Alıcısı" and the preview's buyer block (ReadRecipient), so the
// screen shows exactly who the invoice is sent to (owner, 18 Dec 2026).
public static class TrendyolEFaturamRecipientReader
{
    public const string NameRequiredCode = "EFATURAM_RECIPIENT_NAME_REQUIRED";
    public const string TaxIdRequiredCode = "EFATURAM_RECIPIENT_TAX_ID_REQUIRED";

    // The address names a country the panel cannot write as the code the request needs (Shopify gives its English name only).
    public const string CountryUnknownCode = InvoiceIssuePolicy.RecipientCountryUnknownCode;
    private static readonly HashSet<string> TurkeyNames = new(["TR", "TUR", "TURKEY", "TURKIYE", "TÜRKIYE", "TÜRKİYE"], StringComparer.Ordinal);

    // The recipient's country: the address's code; else Türkiye when it names it, or names no country at all (the Turkish marketplaces
    // leave it out). Null: it names another one, and that invoice is never written as Türkiye.
    private static string? CountryCode(JsonElement address) =>
        Text(address, "countryCode") is { Length: > 0 } code ? code
            : Text(address, "country") is not { Length: > 0 } name || TurkeyNames.Contains(name.ToUpperInvariant()) ? "TR" : null;

    // The same rule on a stored address, for the preview and the draft; one that cannot be read is told by its own check.
    public static bool NamesAnUnknownCountry(string? invoiceAddressSnapshotJson)
    {
        try
        {
            using var snapshot = JsonDocument.Parse(string.IsNullOrWhiteSpace(invoiceAddressSnapshotJson) ? "{}" : invoiceAddressSnapshotJson);
            using var normalized = NormalizeAddressSnapshot(snapshot.RootElement);
            return CountryCode(UnwrapAddress(normalized.RootElement)) is null;
        }
        catch (JsonException) { return false; }
    }

    // The last line of defence (16 Nov 2026): a buyer of unknown kind, or a company's VKN on the order while the recipient
    // would be the consumer placeholder, never reaches the provider; nor an invoice without a 10- or 11-digit number.
    internal static string? Stop(JsonElement customer, JsonElement addressRoot, string taxId)
    {
        if (IsKindAmbiguous(customer, addressRoot)) return InvoiceIssuePolicy.RecipientKindUnknownCode;
        if (taxId == ConsumerPlaceholderIdentity
            && (HoldsCorporateTaxNumber(addressRoot, 0) || HoldsCorporateTaxNumber(customer, 0)))
            return InvoiceIssuePolicy.RecipientPlaceholderForCorporateCode;
        if (!ValidTaxId(taxId)) return TaxIdRequiredCode;
        return CountryCode(UnwrapAddress(addressRoot)) is null ? CountryUnknownCode : null;
    }

    // recipientInfo before EfaturamRecipientNormalizer fits it: the invoice address's fields, its e-mail or the customer's, and
    // the tax office from the address, its wrapper or the customer.
    internal static EfaturamRecipient Of(JsonElement customer, JsonElement addressRoot, JsonElement address, string taxId, string? name, string? surname) =>
        new(taxId, CountryCode(address) ?? "", Text(address, "city", "cityName", "province"), Text(address, "district", "districtName", "town", "county"),
            WithoutMarketplaceIds(Text(address, "fullAddress", "address1", "addressText", "address")), NullText(address, "postalCode"), NullText(address, "phone"),
            NullText(address, "email") ?? NullText(customer, "customerEmail"), name,
            surname, NullText(address, "taxOffice") ?? NullText(addressRoot, "taxOffice") ?? NullText(customer, "taxOffice"));

    /// <summary>
    /// The recipient an invoice of this type would carry, read by the code Create writes it with: recipientInfo as
    /// EfaturamRecipientNormalizer fits it, whether the buyer is corporate, whether the party is a person (an individual, or a
    /// buyer under an 11-digit TCKN: RecipientPersonName) and the code the request would stop with for this recipient (null
    /// when nothing in the recipient stops it). Null when the snapshots cannot be read at all.
    /// </summary>
    public static EfaturamRecipientReading? ReadRecipient(string? customerSnapshotJson, string? invoiceAddressSnapshotJson, string invoiceType)
    {
        try
        {
            using var customer = JsonDocument.Parse(string.IsNullOrWhiteSpace(customerSnapshotJson) ? "{}" : customerSnapshotJson);
            using var addressSnapshot = JsonDocument.Parse(string.IsNullOrWhiteSpace(invoiceAddressSnapshotJson) ? "{}" : invoiceAddressSnapshotJson);
            using var normalizedAddress = NormalizeAddressSnapshot(addressSnapshot.RootElement);
            var addressRoot = normalizedAddress.RootElement;
            var address = UnwrapAddress(addressRoot);
            var (taxId, isCorporate) = RecipientTaxIdentity(customer.RootElement, addressRoot, invoiceType);
            var name = RecipientName(customer.RootElement, addressRoot, address, isCorporate, taxId);
            var stop = Stop(customer.RootElement, addressRoot, taxId) ?? (name is null ? NameRequiredCode : null);
            var recipient = Of(customer.RootElement, addressRoot, address, taxId, name?.Name, name?.Surname);
            try { recipient = EfaturamRecipientNormalizer.Normalize(recipient); }
            catch (ArgumentException exception) { stop ??= exception.Message; }
            return new(recipient, isCorporate, !isCorporate || RecipientPersonName.IsPersonTaxId(taxId), stop);
        }
        catch (JsonException) { return null; }
    }
}
