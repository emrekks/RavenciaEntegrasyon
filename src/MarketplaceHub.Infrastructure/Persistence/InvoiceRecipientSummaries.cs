using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam.Contracts;

namespace MarketplaceHub.Infrastructure.Persistence;

// "Fatura Alıcısı" (owner, 18 Dec 2026: "müşteriye keseceği TC veya kurumsal no, adı soyadı gibi bilgileri de göstersin"): who
// the invoice is issued to, for the Faturalar row's details and the preview's buyer block. Nothing is worked out a second time:
// the buyer kind is the order list's label (OrderBuyerTypes.Label), the name, number, tax office and address are what the
// E-Faturam request carries (TrendyolEFaturamRecipientReader.ReadRecipient), the identity check is the preview's
// (PreviewIdentity) and the document type is the recipient decision (EInvoiceRecipientResolver). It reads no database and asks
// no provider; the list passes the answer an earlier taxpayer lookup left, else the type stays open ("Sorgulanmadı").
internal static class InvoiceRecipientSummaries
{
    public const string CorporateTaxIdRequiredCode = "EFATURAM_CORPORATE_TAX_ID_REQUIRED";
    public const string CorporateTaxIdRequiredMessage = "Kurumsal müşteri için geçerli 10 haneli vergi numarası veya 11 haneli T.C. kimlik numarası eksik ya da kontrol hanesi hatalı.";

    // The preview's identity rule (InvoiceWorkspaceWorkflow.PreviewRecipientAsync): the number the invoice reads, an
    // individual under the consumer identity, and a corporate buyer whose number is missing or fails its check digits.
    internal static (string TaxIdentity, bool Corporate, bool TaxIdentityInvalid) PreviewIdentity(string customerJson, string addressJson)
    {
        var taxIdentity = InvoiceWorkspaceWorkflow.ReadTaxIdentity(customerJson, addressJson);
        var corporate = TrendyolEFaturamCanonicalPayload.IsCorporateRecipient(customerJson, addressJson, taxIdentity);
        return corporate
            ? (taxIdentity, true, !TurkishTaxIdentity.IsValid(taxIdentity))
            : (TrendyolEFaturamCanonicalPayload.ConsumerPlaceholderIdentity, false, false);
    }

    /// <summary>
    /// The recipient summary of an order. <paramref name="decision"/>: the recipient decision the preview took, or the one
    /// EInvoiceRecipientResolver.ResolveWithoutAsking gives; null when the taxpayer lookup decides the type and no answer is
    /// at hand (InvoiceType and TaxpayerStatus are then null). The stop is the first the preview and the request would meet:
    /// a buyer of unknown kind, a corporate number missing or invalid, the decision's refusal, then the request's own checks.
    /// </summary>
    public static InvoiceRecipientSummaryView Build(string? storedBuyerKind, string? customerJson, string? addressJson, string? platformCode, EInvoiceRecipientDecision? decision)
    {
        var customer = string.IsNullOrWhiteSpace(customerJson) ? "{}" : customerJson;
        var address = string.IsNullOrWhiteSpace(addressJson) ? "{}" : addressJson;
        var buyerType = OrderBuyerTypes.Label(storedBuyerKind, customer, address);
        var invoiceType = decision?.InvoiceType;
        // A company's number does not depend on the type; an individual's (the consumer identity on an e-Archive) follows the
        // marketplace's own type until a decision names one.
        var reading = TrendyolEFaturamRecipientReader.ReadRecipient(customer, address, invoiceType ?? InvoiceAmounts.InvoiceDocumentType(platformCode, customer, address));
        var (_, corporate, taxIdentityInvalid) = PreviewIdentity(customer, address);
        string? stop;
        if (TrendyolEFaturamCanonicalPayload.IsRecipientKindAmbiguous(customer, address)) stop = InvoiceIssuePolicy.RecipientKindUnknownCode;
        else if (corporate && taxIdentityInvalid) stop = CorporateTaxIdRequiredCode;
        else if (decision?.Refusal is { } refusal) stop = refusal.Code;
        else stop = reading is null ? "EFATURAM_FISCAL_PAYLOAD_INVALID" : reading.StopCode;

        var recipient = reading?.Recipient;
        var person = reading?.IsPerson ?? !corporate;
        var taxId = recipient?.TaxId;
        var identityKind = taxId switch
        {
            TrendyolEFaturamCanonicalPayload.ConsumerPlaceholderIdentity => "CONSUMER",
            { Length: 11 } when taxId.All(char.IsAsciiDigit) => "TCKN",
            { Length: 10 } when taxId.All(char.IsAsciiDigit) => "VKN",
            _ => null
        };
        var taxpayerStatus = decision?.TaxpayerState switch
        {
            EInvoiceTaxpayerState.Registered => "REGISTERED",
            EInvoiceTaxpayerState.NotRegistered => "NOT_REGISTERED",
            EInvoiceTaxpayerState.Unknown => "UNKNOWN",
            // An individual's e-Archive is never looked up (EInvoiceRecipientPolicy.RequiresLookup).
            _ => decision is { Refusal: null } && reading is { IsCorporate: false } && invoiceType == EInvoiceRecipientPolicy.EArchiveType ? "NOT_REQUIRED" : null
        };
        return new(buyerType, person ? "PERSON" : "COMPANY",
            person ? Text(recipient?.Name) : null, person ? Text(recipient?.Surname) : null, person ? null : Text(recipient?.Name),
            identityKind, Text(taxId), Text(recipient?.TaxOffice),
            Text(recipient?.Address), Text(recipient?.District), Text(recipient?.City), Text(recipient?.PostalCode), Text(recipient?.CountryCode),
            invoiceType, taxpayerStatus, decision?.TaxpayerTitle, stop);
    }

    /// <summary>
    /// "Faturadaki Alıcı": the receiver the invoice froze when it was drafted (the RECEIVER party snapshot, already
    /// unprotected), read as InvoiceSubmissionJob.ReadFrozenSale reads it (a snapshot field the freeze lacks is the order's),
    /// with the invoice's own type. Null when the frozen receiver is missing or unreadable: the order as it is now is never
    /// shown as an issued invoice's recipient (review, 18 Dec 2026).
    /// </summary>
    public static InvoiceRecipientSummaryView? BuildIssued(string? frozenReceiverJson, string? invoiceType, string? platformCode, string? orderCustomerJson, string? orderInvoiceAddressJson)
    {
        if (string.IsNullOrWhiteSpace(frozenReceiverJson)) return null;
        try
        {
            using var frozen = JsonDocument.Parse(frozenReceiverJson);
            var customer = FrozenText(frozen.RootElement, "CustomerSnapshotJson", orderCustomerJson);
            var address = FrozenText(frozen.RootElement, "InvoiceAddressSnapshotJson", orderInvoiceAddressJson);
            var decision = string.IsNullOrWhiteSpace(invoiceType) ? null : EInvoiceRecipientDecision.WithoutLookup(invoiceType);
            return Build(null, customer, address, platformCode, decision) with { FromIssuedInvoice = true };
        }
        catch (JsonException) { return null; }
    }

    // InvoiceSubmissionJob.SnapshotText: the frozen text, else the order's.
    private static string? FrozenText(JsonElement root, string property, string? fallback) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? fallback
            : fallback;

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
