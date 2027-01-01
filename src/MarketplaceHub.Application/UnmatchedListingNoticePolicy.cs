namespace MarketplaceHub.Application;

// "N11: 12 Ürün Eşleşmedi" (owner, 1 Jan 2027): what a marketplace lists and the panel has no product for is information, not a
// problem. A product pull or Ürün Eşleme that ends with some left writes one bell row for the store ("i", never the phone); the
// next run's row takes its place. Which ones they are is a list of its own in Sorunlar, counted nowhere.
public static class UnmatchedListingNoticePolicy
{
    public const string KeyPrefix = "unmatched-listings:";
    public const string Category = "MAPPING";
    public const string ActionLabel = "Listeyi Aç";

    // How the list is asked for (OperationalProblemQuery.Kind) and how a row of it is told apart from a problem.
    public const string ListKind = "UNMATCHED_LISTING";

    public static string Key(Guid connectionId) => $"{KeyPrefix}{connectionId:N}";

    public static string Title(string storePlatform, int count) => $"{storePlatform}: {TurkishNumber.Count(count)} Ürün Eşleşmedi";

    public static string Message(int count) =>
        $"{TurkishNumber.Count(count)} ürün panelde eşleşmedi ya da eşleşmesi belirsiz kaldı (her beden ayrı sayılır). Bu bir sorun değil, bilgidir: hangileri olduğuna listeden bakıp istediğini eşleyebilirsin.";

    public static string Href(string platformCode) => $"/jobs?sekme=sorunlar&tur=eslesmeyen&pazaryeri={platformCode}";
}
