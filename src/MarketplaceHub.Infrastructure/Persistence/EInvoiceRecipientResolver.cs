using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam.Contracts;

namespace MarketplaceHub.Infrastructure.Persistence;

/// <summary>
/// The sale invoice's document type for an order: the marketplace's own word, then the E-Faturam taxpayer lookup for a
/// corporate buyer (<see cref="EInvoiceRecipientPolicy"/>). The preview may use a cached answer; the request that issues
/// the invoice asks afresh. While the firm's panel is only looked at (<see cref="SupportView"/>) nobody is asked with its account.
/// </summary>
internal static class EInvoiceRecipientResolver
{
    public static async Task<EInvoiceRecipientDecision> ResolveAsync(
        IInvoiceProviderPort? provider,
        AdapterContext providerContext,
        string? platformCode,
        string customerSnapshotJson,
        string invoiceAddressSnapshotJson,
        bool fresh,
        CancellationToken cancellationToken)
    {
        var subject = Subject(platformCode, customerSnapshotJson, invoiceAddressSnapshotJson);
        if (subject.Decided is { } decided) return decided;
        var lookup = provider is null
            ? EInvoiceTaxpayerLookup.Unknown("EINVOICE_TAXPAYER_LOOKUP_UNAVAILABLE")
            : SupportView.IsOpen ? provider.CachedTaxpayer(providerContext.ConnectionId, subject.TaxId) ?? EInvoiceTaxpayerLookup.Unknown("EINVOICE_TAXPAYER_LOOKUP_UNAVAILABLE")
            : await provider.LookupTaxpayerAsync(providerContext, subject.TaxId, fresh, cancellationToken);
        return Decide(subject, lookup, customerSnapshotJson, invoiceAddressSnapshotJson);
    }

    /// <summary>
    /// The same decision without asking the provider (the Faturalar list's "Fatura Alıcısı"): the answer an earlier lookup
    /// left (<paramref name="cachedLookup"/>) stands in for the lookup; null when a lookup is needed and none is at hand,
    /// so the type is left to the preview instead of being guessed.
    /// </summary>
    public static EInvoiceRecipientDecision? ResolveWithoutAsking(string? platformCode, string customerSnapshotJson, string invoiceAddressSnapshotJson,
        Func<string, EInvoiceTaxpayerLookup?> cachedLookup)
    {
        var subject = Subject(platformCode, customerSnapshotJson, invoiceAddressSnapshotJson);
        if (subject.Decided is { } decided) return decided;
        return cachedLookup(subject.TaxId) is { } lookup ? Decide(subject, lookup, customerSnapshotJson, invoiceAddressSnapshotJson) : null;
    }

    // What the decision rests on before any lookup: the marketplace's document type, the buyer kind and the number a lookup
    // would ask about; Decided when no lookup is needed (or the buyer's kind is unknown).
    private sealed record RecipientSubject(string MarketplaceType, bool Corporate, string TaxId, EInvoiceRecipientDecision? Decided);

    private static RecipientSubject Subject(string? platformCode, string customerSnapshotJson, string invoiceAddressSnapshotJson)
    {
        var marketplaceType = InvoiceAmounts.InvoiceDocumentType(platformCode, customerSnapshotJson, invoiceAddressSnapshotJson);
        // A Hepsiburada buyer whose kind is not clear waits for the owner (16 Nov 2026): no lookup, no invoice.
        if (TrendyolEFaturamCanonicalPayload.IsRecipientKindAmbiguous(customerSnapshotJson, invoiceAddressSnapshotJson))
            return new(marketplaceType, true, "", new(marketplaceType, null, null, null, InvoiceIssuePolicy.RecipientKindUnknown));
        // Nor is a buyer abroad looked up: there is no invoice for it here (L06-5).
        if (TrendyolEFaturamRecipientReader.NamesAnUnknownCountry(invoiceAddressSnapshotJson))
            return new(marketplaceType, true, "", new(marketplaceType, null, null, null, InvoiceIssuePolicy.RecipientCountryUnknown));
        // The identity the e-Invoice would be sent to (never the consumer placeholder) and the buyer kind. The kind the
        // marketplace states decides (report item 12); without it the wider reading (a VKN, a company name next to a tax
        // or identity number) still asks the taxpayer lookup.
        var (taxId, corporateRecipient) = TrendyolEFaturamCanonicalPayload.ResolveRecipientTaxIdentity(customerSnapshotJson, invoiceAddressSnapshotJson, EInvoiceRecipientPolicy.EInvoiceType);
        var corporate = TrendyolEFaturamCanonicalPayload.ExplicitBuyerKind(customerSnapshotJson, invoiceAddressSnapshotJson)
            ?? corporateRecipient || InvoiceAmounts.IsCorporateBuyer(customerSnapshotJson, invoiceAddressSnapshotJson);
        return EInvoiceRecipientPolicy.RequiresLookup(marketplaceType, corporate)
            ? new(marketplaceType, corporate, taxId, null)
            : new(marketplaceType, corporate, taxId, WithPlaceholderGuard(EInvoiceRecipientDecision.WithoutLookup(marketplaceType), customerSnapshotJson, invoiceAddressSnapshotJson));
    }

    private static EInvoiceRecipientDecision Decide(RecipientSubject subject, EInvoiceTaxpayerLookup lookup, string customerSnapshotJson, string invoiceAddressSnapshotJson)
    {
        var decision = WithPlaceholderGuard(EInvoiceRecipientPolicy.Decide(subject.MarketplaceType, subject.Corporate, lookup), customerSnapshotJson, invoiceAddressSnapshotJson);
        // The rule of 25 Dec 2026 (a list without the buyer means e-Archive) is for an invoice to the order's own number. A buyer that
        // was looked up but whom the invoice counts as individual (a company name next to an 11-digit number, no stated kind) would
        // go out as 11111111111: that answer stays unclear and the owner decides. The documented 404 is not touched.
        return lookup.NotListed && decision.Refusal is null
            && TrendyolEFaturamCanonicalPayload.ResolveRecipientTaxIdentity(customerSnapshotJson, invoiceAddressSnapshotJson, decision.InvoiceType).TaxId
                == TrendyolEFaturamCanonicalPayload.ConsumerPlaceholderIdentity
                ? EInvoiceRecipientPolicy.Decide(subject.MarketplaceType, subject.Corporate, EInvoiceTaxpayerLookup.Unknown("EINVOICE_TAXPAYER_NOT_LISTED"))
                : decision;
    }

    // The guard of 16 Nov 2026 for every marketplace, at preview and at issue alike: an invoice whose recipient would be
    // the consumer placeholder 11111111111 while the order holds a company's valid VKN is refused.
    private static EInvoiceRecipientDecision WithPlaceholderGuard(EInvoiceRecipientDecision decision, string customerSnapshotJson, string invoiceAddressSnapshotJson) =>
        decision.Refusal is null
        && TrendyolEFaturamCanonicalPayload.SendsPlaceholderToCorporateTaxNumber(customerSnapshotJson, invoiceAddressSnapshotJson, decision.InvoiceType)
            ? decision with { Refusal = InvoiceIssuePolicy.RecipientPlaceholderForCorporate }
            : decision;
}
