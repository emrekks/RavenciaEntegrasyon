namespace MarketplaceHub.Application;

// A marketplace that answered and refused what was sent for some products or variants (a rejected listing, a variant
// failing its rules, a batch whose items were all refused) answered normally: the read or write itself works. The
// rejection belongs to the job and its variant results; it is not a failing sync and never feeds the cursor's failure
// streak or "Senkronizasyon Art Arda Başarısız" (owner, 2 Dec 2026: Hepsiburada's RYP003T variants refused 14 times made
// the approval check read as a broken sync). Refused credentials, quota, timeouts and server errors stay failures.
public static class MarketplaceRejectionPolicy
{
    private static readonly HashSet<string> ItemRejectionCodes = new(StringComparer.Ordinal)
    {
        "HEPSIBURADA_PRODUCT_PARTIAL_REJECTION",
        "HEPSIBURADA_PRODUCT_REJECTED",
        "PRODUCT_BATCH_REJECTED",
        "CREATE_REJECTED",
        "UPDATE_REJECTED",
        "PARTIAL_REJECTED",
        "ARCHIVE_REJECTED",
        "PRODUCT_UPDATE_REJECTED",
        "PRODUCT_UPDATE_CONTENT_REJECTED",
        "PRODUCT_ARCHIVE_REJECTED",
        "PRODUCT_APPROVAL_REJECTED",
        "PTTAVM_PRODUCT_REJECTED",
        "PTTAVM_PRODUCT_UPDATE_REJECTED",
        "PAZARAMA_PRODUCT_REJECTED",
        "PRICE_INVENTORY_LINE_REJECTED",
        // The same answer for some of a product's sizes only (L32-2).
        "PRODUCT_APPROVAL_PARTIAL_REJECTION",
        "PRODUCT_BATCH_PARTIAL_FAILURE",
        "PRODUCT_UPDATE_PARTIAL_FAILURE",
        "PRODUCT_ARCHIVE_PARTIAL_FAILURE"
    };

    public static IReadOnlyCollection<string> Codes => ItemRejectionCodes;

    /// <summary>The marketplace refused specific products or variants (a business answer), not the sync itself.</summary>
    public static bool IsItemRejection(string? code) => code is not null && ItemRejectionCodes.Contains(code.Split(':', 2)[0].Trim());
}
