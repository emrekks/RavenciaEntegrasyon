using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Persistence;

internal sealed record MarketplaceQuestionLiveCursor(int StatusIndex, int KindIndex, int PageIndex);

internal static class MarketplaceQuestionLiveCursorPolicy
{
    public static MarketplaceQuestionLiveCursor FirstPage(int pageBase) => new(0, 0, pageBase);

    // A guard against a list that sends no page count and never ends (n11 answering every page number with the same page), as
    // the n11 settlements have. A list that names its page count ends by it.
    internal const int MaximumUncountedPages = 100;

    // The last page read of such a list: full, uncounted and at the cap. What may follow it was not read.
    public static bool Capped(MarketplaceQuestionPage result, int page, int pageSize, int pageBase) =>
        result.TotalPages <= 0 && result.ReceivedCount >= pageSize && page - pageBase + 1 >= MaximumUncountedPages;

    public static MarketplaceQuestionLiveCursor? Advance(
        MarketplaceQuestionLiveCursor cursor,
        MarketplaceQuestionPage result,
        int pageSize,
        int pageBase,
        int statusCount,
        int kindCount)
    {
        var zeroBasedPageIndex = Math.Max(0, cursor.PageIndex - pageBase);
        var hasAnotherPage = result.TotalPages <= 0 || zeroBasedPageIndex + 1 < result.TotalPages;
        if (result.ReceivedCount >= pageSize && hasAnotherPage && !Capped(result, cursor.PageIndex, pageSize, pageBase))
            return cursor with { PageIndex = cursor.PageIndex + 1 };

        if (cursor.StatusIndex + 1 < statusCount)
            return new(cursor.StatusIndex + 1, cursor.KindIndex, pageBase);

        if (cursor.KindIndex + 1 < kindCount)
            return new(0, cursor.KindIndex + 1, pageBase);

        return null;
    }
}
