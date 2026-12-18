using System.Globalization;
using System.Text.Json;
using MarketplaceHub.Application;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Adapters.Trendyol;

// When a Trendyol reference list (brands, a field's values) has another page (incident 18 Dec 2026). The brand read asked
// size=2000, page 0 answered 200 brands and the rule "a page shorter than the size asked is the last" ended the list
// there: 200 of 824,078 brands, refused only by the shrink guard. A short page must not end a list silently.
//
// BRANDS (`product/brands`, offline docs `trendyol-api-son.md` getBrands ~967 and the OpenAPI ~27829): the answer is
// `{"brands": [...]}` only, no totals, and the docs give no maximum size. So the list is read until an EMPTY page, whatever
// size the server really serves. The first page's count is the list's page size; a later page may not hold more (the
// server changed its size mid-list: the offsets no longer meet), and after a page shorter than that size the next page
// must be empty (a short page in the middle of the list is a gap). Either break fails the read for a retry instead of
// taking a list with a hole. Cost: one request more per read (the empty page), 414 instead of 413.
//
// ATTRIBUTE_VALUES (`product/categories/{c}/attributes/{a}/values`, offline docs ~8362 and the OpenAPI ~28690,
// AttributeValuesPageResponse): `size` at most 1000, the answer carries totalElements, totalPages, page and size.
// totalPages is the server's own page count at the size it really serves, so `page + 1 < totalPages` stays right when
// the server caps the size, and a list of one page still costs one request (thousands of small lists, no extra empty
// page). A page as full as the size the answer says it served (`size`, else the size asked) also goes on, as before, so
// a missing or wrong totalPages never ends a list earlier than the old rule; a page inside totalPages with no values is
// a gap. Live 17 Nov 2026: 779 value lists, the longest 2,235/1,723/1,210 values, read whole at size 1000.
internal static class TrendyolReferencePaging
{
    internal const string InconsistentCode = "TRENDYOL_REFERENCE_PAGES_INCONSISTENT";
    internal const string InconsistentMessage = "Trendyol listesi sayfalar arasında tutarsız geldi (bir sayfa eksik ya da farklı boyda döndü); paneldeki mevcut liste korunuyor, okuma biraz sonra yeniden denenecek.";
    internal static readonly TimeSpan InconsistentRetryAfter = TimeSpan.FromMinutes(15);

    // One page's verdict: whether the list goes on and from which cursor, whether the page held fewer items than asked
    // (logged), and why the pages do not fit together (null when they do).
    internal sealed record Step(bool HasMore, string? NextCursor, bool Short, string? Inconsistency);

    // A brand-list cursor "page[:fullPageSize[:short]]": the page to read, the count a full page of this list held (none
    // before the first page answered) and whether the page before it came back short. A bare number is the page alone.
    internal readonly record struct BrandCursor(int Page, int? FullPageSize, bool AfterShortPage)
    {
        public static BrandCursor Parse(string? cursor)
        {
            var parts = (cursor ?? "").Split(':');
            var page = Number(parts[0]) ?? 0;
            var full = parts.Length > 1 ? Number(parts[1]) : null;
            return new(page, full, parts.Length > 2 && parts[2] == "short");
        }

        public override string ToString() =>
            FullPageSize is { } full
                ? string.Create(CultureInfo.InvariantCulture, $"{Page}:{full}{(AfterShortPage ? ":short" : "")}")
                : Page.ToString(CultureInfo.InvariantCulture);

        private static int? Number(string value) =>
            int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= 0 ? number : null;
    }

    // A gap or a size change between pages: retried after a quarter hour like a server error (the read is thrown away
    // whole, the stored list stays), not a manual review, since the next read usually fits together again.
    internal static AdapterError InconsistentError() =>
        new(AdapterErrorClass.Remote5xx, InconsistentCode, InconsistentMessage, null, InconsistentRetryAfter, null);

    // The adapter's verdict for one reference page (TrendyolHttpClient.ReadAsync). Categories and field lists come whole in
    // one answer. A short page is logged with its page number, the size asked and the count it held (brands: the first and
    // the last page of a read at most; values: only a short page the server says is not the last, i.e. a capped size).
    public static Step Next(string type, AdapterPageRequest page, int itemCount, string json, Guid connectionId, ILogger logger)
    {
        Step step;
        int pageNumber;
        long? totalPages = null;
        if (type == "BRANDS")
        {
            pageNumber = BrandCursor.Parse(page.Cursor).Page;
            step = Brands(page.Cursor, itemCount, page.Limit);
        }
        else if (type == "ATTRIBUTE_VALUES")
        {
            pageNumber = int.TryParse(page.Cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0 ? parsed : 0;
            long? servedSize;
            (totalPages, servedSize) = PageTotals(json);
            step = Values(pageNumber, itemCount, page.Limit, totalPages, servedSize);
        }
        else return new(false, null, false, null);
        if (step.Inconsistency is not null)
            logger.LogWarning("Trendyol {Type} pages do not fit together for connection {ConnectionId}: {Inconsistency} (size asked {Requested}); the read is retried.",
                type, connectionId, step.Inconsistency, page.Limit);
        else if (step.Short && (type == "BRANDS" || step.HasMore))
            logger.LogInformation("Trendyol {Type} page {Page} for connection {ConnectionId} came back short: {Count} of {Requested} asked (total pages {TotalPages}); {Next}.",
                type, pageNumber, connectionId, itemCount, page.Limit, totalPages, step.HasMore ? "reading the next page" : "list ends");
        return step;
    }

    // A value page's own page count and the size it says it served (AttributeValuesPageResponse), null where left out.
    internal static (long? TotalPages, long? Size) PageTotals(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        return root.ValueKind == JsonValueKind.Object ? (RemoteFields.Long(root, "totalPages"), RemoteFields.Long(root, "size")) : (null, null);
    }

    public static Step Brands(string? cursor, int itemCount, int requestedSize)
    {
        var at = BrandCursor.Parse(cursor);
        if (itemCount == 0) return new(false, null, false, null);
        if (at.AfterShortPage)
            return new(false, null, false, string.Create(CultureInfo.InvariantCulture,
                $"page {at.Page - 1} was short ({at.FullPageSize} a full page) but page {at.Page} held {itemCount} brands"));
        var full = at.FullPageSize ?? itemCount;
        if (itemCount > full)
            return new(false, null, false, string.Create(CultureInfo.InvariantCulture,
                $"page {at.Page} held {itemCount} brands, more than the {full} of a full page before it"));
        var next = new BrandCursor(at.Page + 1, full, itemCount < full);
        // Logged: a first page under the size asked (a capped size or a short list) and the short last page, not every
        // page of a capped read.
        return new(true, next.ToString(), itemCount < requestedSize && (at.FullPageSize is null || itemCount < full), null);
    }

    public static Step Values(int page, int itemCount, int requestedSize, long? totalPages, long? servedSize)
    {
        var next = (page + 1).ToString(CultureInfo.InvariantCulture);
        if (totalPages is { } pages && page + 1 < pages && itemCount == 0)
            return new(false, null, false, string.Create(CultureInfo.InvariantCulture, $"page {page} of {pages} held no values"));
        // A full page (at the size the answer says it served, else the size asked) still goes on, as before 18 Dec 2026,
        // so a wrong or missing totalPages can never cut a list shorter than the old rule did.
        var served = servedSize is > 0 and <= int.MaxValue ? (int)servedSize.Value : requestedSize;
        var hasMore = (totalPages is { } total && page + 1 < total) || (itemCount > 0 && itemCount >= served);
        return new(hasMore, hasMore ? next : null, itemCount < requestedSize, null);
    }
}
