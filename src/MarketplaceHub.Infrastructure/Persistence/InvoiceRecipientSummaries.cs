using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam.Contracts;

namespace MarketplaceHub.Infrastructure.Persistence;

// "Fatura Alıcısı" (owner, 18 Dec 2026: "müşteriye keseceği TC veya kurumsal no, adı soyadı gibi bilgileri de göstersin"): who
// the invoice is issued to, for the Faturalar row's details and the preview's buyer block. Nothing is worked out a second time:
// the buyer kind is the order list's label (OrderBuyerTypes.Label), the name, number, tax office and address are what the
// E-Faturam request carries (TrendyolEFaturamCanonicalPayload.ReadRecipient), the identity check is the preview's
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
        var reading = TrendyolEFaturamCanonicalPayload.ReadRecipient(customer, address, invoiceType ?? InvoiceAmounts.InvoiceDocumentType(platformCode, customer, address));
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

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
