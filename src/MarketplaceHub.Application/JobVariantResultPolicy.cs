namespace MarketplaceHub.Application;

// How a publication job's per-variant outcome is named. A create or update job sends variants (SENT) or has them
// refused (REJECTED); an approval check finds them APPROVED, still PENDING or REJECTED. A variant of the product the
// job did not carry is NOT_SENT.
public static class JobVariantResultPolicy
{
    public const string Sent = "SENT";
    public const string Approved = "APPROVED";
    public const string Rejected = "REJECTED";
    public const string Pending = "PENDING";
    public const string NotSent = "NOT_SENT";

    public const int ReasonMaxLength = 2000;

    // A variant already live from an earlier publication is left out when only its refused siblings are sent again.
    public const string AlreadyLiveReason = "Daha önceki bir yayınla zaten yayında; bu gönderime alınmadı.";

    // A variant the marketplace already holds (matched there, e.g. by an import) is left out the same way.
    public const string AlreadyOnMarketplaceReason = "Pazaryerinde zaten var (eşleşmiş); bu gönderime alınmadı.";

    // A Trendyol content update leaves out a barcode its approved list does not hold: there is no content to write.
    public const string ApprovedContentNotFoundReason = "Onaylı içerik bulunamadı; içerik güncellemesine alınmadı.";

    // A Hepsiburada product update leaves out a variant with no HB code link: there is no Hepsiburada product to update.
    public const string HepsiburadaNotListedCode = "HEPSIBURADA_VARIANT_NOT_LISTED";
    public const string HepsiburadaNotListedReason = "Hepsiburada'da henüz ürün olarak yok (HB kodu bağlantısı yok); bu güncellemeye alınmadı. Önce Yayınla ile Hepsiburada'ya gönderin.";

    // One line for the variants a card's Hepsiburada update leaves out, named by their options ("Lacivert / 2XL"), else by
    // their stock code: what the panel shows where the send starts.
    public static string HepsiburadaNotListedSummary(IEnumerable<string> variantNames) =>
        $"Hepsiburada'da henüz ürün olarak yok (HB kodu bağlantısı yok): {string.Join(", ", variantNames)}. Bu varyantlar gönderilmez, diğerleri gönderilir; eksikleri önce Yayınla ile Hepsiburada'ya gönderin.";

    // The NOT_SENT rows of the variants an update left out: one per variant, keyed by its barcode, else its stock code
    // (the job's rows are unique by that key, so a key a sent row already took, a repeated key or an empty one is skipped).
    public static IReadOnlyList<(Guid VariantId, string Key, string? StockCode)> NotListedRows(IReadOnlyList<(Guid VariantId, string? Sku, string? Barcode)> leftOut, IEnumerable<string?> sentKeys)
    {
        var taken = new HashSet<string>(sentKeys.Where(key => !string.IsNullOrWhiteSpace(key)).Select(key => key!.Trim()), StringComparer.Ordinal);
        var rows = new List<(Guid, string, string?)>(leftOut.Count);
        foreach (var variant in leftOut)
        {
            var key = (string.IsNullOrWhiteSpace(variant.Barcode) ? variant.Sku : variant.Barcode)?.Trim();
            if (string.IsNullOrEmpty(key)) continue;
            key = key[..Math.Min(256, key.Length)];
            if (taken.Add(key)) rows.Add((variant.VariantId, key, string.IsNullOrWhiteSpace(variant.Sku) ? null : variant.Sku.Trim()));
        }
        return rows;
    }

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

    // The marketplace's reasons for a refused line, verbatim and joined; null when it gave none.
    public static string? Reason(IEnumerable<string?> reasons)
    {
        var parts = reasons.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!.Trim()).Distinct(StringComparer.Ordinal).ToList();
        if (parts.Count == 0) return null;
        var text = string.Join(" · ", parts);
        return text.Length <= ReasonMaxLength ? text : text[..(ReasonMaxLength - 1)] + "…";
    }

    // "Beden: L · Renk: Bordo" from the variant's options in their order.
    public static string? OptionsText(IEnumerable<(int SortOrder, string Label, string Value)> options)
    {
        var parts = options.OrderBy(x => x.SortOrder).ThenBy(x => x.Label, StringComparer.Ordinal)
            .Where(x => !string.IsNullOrWhiteSpace(x.Value))
            .Select(x => $"{x.Label.Trim()}: {x.Value.Trim()}")
            .ToList();
        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }
}
