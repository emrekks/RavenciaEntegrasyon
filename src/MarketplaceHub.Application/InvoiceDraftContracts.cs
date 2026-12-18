namespace MarketplaceHub.Application;

// The invoice draft of the Faturalar preview and the "Fatura Alıcısı" of a workspace row (owner, 18 Dec 2026).

// The VAT of one rate on the invoice (the payload's totalTax.subTotalTaxes).
public sealed record InvoiceWorkspacePreviewTax(decimal VatRate, decimal TaxableAmount, decimal VatAmount);
// The totals block as E-Faturam receives it (invoiceTotal): Mal Hizmet Toplam Tutarı, Toplam İskonto, the VAT per rate,
// Vergiler Dahil Toplam and Ödenecek Tutar; AmountInWords the invoice note ("YALNIZ: ...").
public sealed record InvoiceWorkspacePreviewTotals(decimal LineExtensionAmount, decimal AllowanceTotalAmount, decimal TaxExclusiveAmount, IReadOnlyList<InvoiceWorkspacePreviewTax> Taxes,
    decimal TaxTotal, decimal TaxInclusiveAmount, decimal PayableAmount, string AmountInWords);
// The E-Arşiv internet sale's payment information as the invoice carries it (paymentInfo): the site, the payment agent, the
// payment means (MEDIATOR, CREDIT_CARD, EFT, ON_DELIVERY, OTHER) and the payment date.
public sealed record InvoiceWorkspacePreviewInternetSale(string PurchaseUrl, string? PaymentAgentName, string PaymentMeans, DateTimeOffset PaymentDate);
// The person or company the invoice is issued to, read by the code that writes the E-Faturam payload
// (TrendyolEFaturamRecipientReader.ReadRecipient) and by the preview's own identity and document type rules
// (InvoiceRecipientSummaries): nothing here is worked out a second time in the web.
// PartyKind: PERSON (first name and surname: every individual, and a buyer invoiced under an 11-digit TCKN) or COMPANY (its title).
// IdentityKind: TCKN, VKN or CONSUMER (the consumer e-Archive identity 11111111111 an individual's invoice carries); null when
// the order holds no usable number. InvoiceType: EARSIVFATURA or TEMELFATURA; null when the taxpayer lookup decides it and no
// answer is at hand yet. TaxpayerStatus: REGISTERED, NOT_REGISTERED or UNKNOWN from the lookup, NOT_REQUIRED for a buyer that
// is not looked up (an individual's e-Archive); null when it was not looked up. StopCode: why the invoice would stop for this
// recipient (the web's reasons table, invoice-failure-reasons.ts); null when nothing in the recipient stops it.
// FromIssuedInvoice: read from the receiver the invoice froze when it was drafted ("Faturadaki Alıcı", the invoice already
// issued or past redrafting); false: from the order as it is now ("Fatura Kesilecek Alıcı").
public sealed record InvoiceRecipientSummaryView(
    OrderBuyerTypeView BuyerType,
    string PartyKind,
    string? FirstName,
    string? Surname,
    string? CompanyTitle,
    string? IdentityKind,
    string? IdentityNumber,
    string? TaxOffice,
    string? AddressLine,
    string? District,
    string? City,
    string? PostalCode,
    string? CountryCode,
    string? InvoiceType,
    string? TaxpayerStatus,
    string? TaxpayerTitle,
    string? StopCode,
    bool FromIssuedInvoice = false);
