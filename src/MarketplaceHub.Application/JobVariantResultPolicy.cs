namespace MarketplaceHub.Application;

// How a publication job's per-variant outcome is named. A create or update job sends variants (SENT) or has them
// refused (REJECTED); an approval check finds them APPROVED, still PENDING, REJECTED or NOT_FOUND. A variant of the product the
// job did not carry is NOT_SENT.
public static class JobVariantResultPolicy
{
    public const string Sent = "SENT";
    public const string Approved = "APPROVED";
    public const string Rejected = "REJECTED";
    public const string Pending = "PENDING";
    public const string NotSent = "NOT_SENT";
    // An approval check found the variant on none of the marketplace's lists (ApprovedListingAnswers).
    public const string NotFound = "NOT_FOUND";

    public const int ReasonMaxLength = 2000;

    // A variant already live from an earlier publication is left out when only its refused siblings are sent again.
    public const string AlreadyLiveReason = "Daha önceki bir yayınla zaten yayında; bu gönderime alınmadı.";

    // A variant the marketplace accepted that still waits for its approval.
    public const string AwaitingApprovalReason = "Pazaryerinde onay bekliyor; bu gönderime alınmadı.";

    // A variant whose last send ended without an answer for it (ProductBatchResultPolicy.ResultUnknownStatus): sent again it could open twice.
    public const string ResultUnknownReason = "Önceki gönderiminin sonucu bilinmiyor; bu gönderime alınmadı.";

    // A variant the marketplace already holds (matched there, e.g. by an import) is left out the same way.
    public const string AlreadyOnMarketplaceReason = "Pazaryerinde zaten var (eşleşmiş); bu gönderime alınmadı.";

    // A Trendyol content update leaves out a barcode its approved list does not hold: there is no content to write.
    public const string ApprovedContentNotFoundReason = "Onaylı içerik bulunamadı; içerik güncellemesine alınmadı.";

    // A Hepsiburada product update leaves out a variant with no HB code link: there is no Hepsiburada product to update.
    public const string HepsiburadaNotListedCode = "HEPSIBURADA_VARIANT_NOT_LISTED";
    public const string HepsiburadaNotListedReason = "Hepsiburada'da henüz ürün olarak yok (HB kodu bağlantısı yok); bu güncellemeye alınmadı. Önce Yayınla ile Hepsiburada'ya gönderin.";

    // The stock code Hepsiburada lists the variant under cannot go in its file (PriceStockOfferIssueCodes.HepsiburadaListingCodeInvalid).
    public const string HepsiburadaListingCodeInvalidReason = "Hepsiburada'daki satıcı stok kodunda boşluk var ya da aynı kod iki varyantta; güncellenmedi. Kodu Hepsiburada'da düzeltin.";

    // A Hepsiburada variant with an HB code from the catalog match whose listing (the merchant's offer) was never seen
    // open: the update service answers "Bu ürün satıcının envanterinde mevcut değil", so it is not sent (1 Dec 2026).
    public const string HepsiburadaListingNotOpenCode = "HEPSIBURADA_LISTING_NOT_OPEN";
    public const string HepsiburadaListingNotOpenReason = "Hepsiburada ilanı henüz açılmadı (ürün katalogda eşleşti, satıcı envanterinde yok); bu güncellemeye alınmadı.";

    // The card variants a content update left out (no approved content) that no other phase of the update carried
    // either: they were not sent at all. A barcode another phase sent counts as sent.
    public static IReadOnlySet<string> NotSentBarcodes(IEnumerable<string>? contentNotFound, IEnumerable<string> sentInOtherPhases)
    {
        var sent = new HashSet<string>(sentInOtherPhases.Select(x => x.Trim()), StringComparer.OrdinalIgnoreCase);
        return new HashSet<string>((contentNotFound ?? []).Select(x => x.Trim()).Where(x => x.Length > 0 && !sent.Contains(x)), StringComparer.OrdinalIgnoreCase);
    }

    public static bool AppliesTo(string jobType) => jobType is MarketplaceJobTypes.ProductCreate or MarketplaceJobTypes.ProductUpdate or MarketplaceJobTypes.ProductApprovalReconcile;

    // The outcome a listing's status stands for in a job of this type.
    public static string StatusFor(string jobType, string listingStatus)
    {
        var status = listingStatus.Trim().ToUpperInvariant();
        if (status is "CREATE_REJECTED" or "UPDATE_REJECTED" or "REJECTED" or "BLACKLISTED" or "LOCKED" or "ARCHIVED") return Rejected;
        if (jobType == MarketplaceJobTypes.ProductApprovalReconcile) return status == "LIVE" ? Approved : Pending;
        // The batch answered without this variant, or the job stopped before an answer: its outcome is not known yet.
        if (status is ProductBatchResultPolicy.ResultUnknownStatus or "MANUAL_REVIEW") return Pending;
        if (status == "BLOCKED") return Rejected;
        // A send's answer is accepted or refused; approval comes later (a card already live counts as sent too).
        return Sent;
    }

    // An older job without recorded rows, read from the card's current listing state of the same publication: a send
    // knows only its own refusal (a later approval refusal is not the send's answer).
    public static string StatusFromCardState(string jobType, string listingStatus)
    {
        var status = listingStatus.Trim().ToUpperInvariant();
        return jobType switch
        {
            MarketplaceJobTypes.ProductCreate => status == "CREATE_REJECTED" ? Rejected : status is ProductBatchResultPolicy.ResultUnknownStatus or "MANUAL_REVIEW" ? Pending : Sent,
            MarketplaceJobTypes.ProductUpdate => status == "UPDATE_REJECTED" ? Rejected : Sent,
            _ => StatusFor(jobType, status)
        };
    }

    // The marketplace's reasons for a refused line, verbatim and joined by "; " (no " · ", owner 18 Dec 2026); null when it gave none.
    public static string? Reason(IEnumerable<string?> reasons)
    {
        var parts = reasons.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!.Trim()).Distinct(StringComparer.Ordinal).ToList();
        if (parts.Count == 0) return null;
        var text = string.Join("; ", parts);
        return text.Length <= ReasonMaxLength ? text : text[..(ReasonMaxLength - 1)] + "…";
    }

    // "Beden: L, Renk: Bordo" from the variant's options in their order.
    public static string? OptionsText(IEnumerable<(int SortOrder, string Label, string Value)> options)
    {
        var parts = options.OrderBy(x => x.SortOrder).ThenBy(x => x.Label, StringComparer.Ordinal)
            .Where(x => !string.IsNullOrWhiteSpace(x.Value))
            .Select(x => $"{x.Label.Trim()}: {x.Value.Trim()}")
            .ToList();
        return parts.Count == 0 ? null : string.Join(", ", parts);
    }
}
