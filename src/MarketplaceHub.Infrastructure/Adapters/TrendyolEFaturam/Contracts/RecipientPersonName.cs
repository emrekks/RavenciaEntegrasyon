using System.Text.Json;

namespace MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam.Contracts;

// The invoice recipient's name when the recipient is a person: first name and surname apart. A tax id of 11 digits that
// is not the consumer placeholder 11111111111 is a TCKN, and a UBL party under a TCKN is a Person (first name and family
// name), also for a corporate buyer: a sole proprietor invoiced on his own TCKN (Hepsiburada 4400000001, Trendyol's
// commercial orders with an 11-digit tax number; review, 18 Dec 2026). A company under a 10-digit VKN keeps its company
// name (TrendyolEFaturamCanonicalPayload.RecipientName).
internal static class RecipientPersonName
{
    private static readonly string[] FirstNameFields = ["firstName", "customerFirstName"];
    private static readonly string[] SurnameFields = ["lastName", "customerLastName", "surname", "familyName"];
    private static readonly string[] FullNameFields = ["name", "fullName", "recipientName", "customerName"];

    public static bool IsPersonTaxId(string taxId) =>
        taxId.Length == 11 && taxId.All(char.IsAsciiDigit) && taxId != TrendyolEFaturamCanonicalPayload.ConsumerPlaceholderIdentity;

    // The first record that names both parts (the invoice address, its wrapper, then the customer), else the first full
    // name split at its last space. Null when no surname can be told (a single word): the invoice then stops with
    // EFATURAM_RECIPIENT_NAME_REQUIRED instead of going out under one name.
    public static (string Name, string? Surname)? Of(JsonElement customer, JsonElement addressRoot, JsonElement address)
    {
        JsonElement[] records = [address, addressRoot, customer];
        foreach (var record in records)
            if (TrendyolEFaturamCanonicalPayload.NullText(record, FirstNameFields) is { Length: >= 2 } first
                && TrendyolEFaturamCanonicalPayload.NullText(record, SurnameFields) is { Length: >= 2 } surname)
                return (first, surname);
        foreach (var record in records)
            if (TrendyolEFaturamCanonicalPayload.NullText(record, FullNameFields) is { } fullName)
                return Split(fullName) is (var name, { } last) ? (name, last) : null;
        return null;
    }

    // "Ad Soyad" at its last space; the whole text and no surname when either part is shorter than two letters.
    public static (string Name, string? Surname) Split(string name)
    {
        var separator = name.LastIndexOf(' ');
        if (separator <= 0 || separator == name.Length - 1) return (name, null);

        var firstName = name[..separator].Trim();
        var surname = name[(separator + 1)..].Trim();
        return firstName.Length >= 2 && surname.Length >= 2 ? (firstName, surname) : (name, null);
    }
}
