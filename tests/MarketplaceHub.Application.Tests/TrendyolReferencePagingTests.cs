using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using MarketplaceHub.Infrastructure.Adapters.Trendyol.Mapping;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Incident 18 Dec 2026: the nightly Trendyol brand read asked size=2000, page 0 answered 200 brands and the old rule
// ("a page shorter than the size asked is the last") ended the list at 200 of 824,078. These tests pin the paging that
// replaced it (TrendyolReferencePaging) and the brand page contract (TrendyolJsonMapper.References).
public sealed class TrendyolReferencePagingTests
{
    private const int Asked = 2_000;

    // A brand list served at `served` brands a page (a server that caps the size asked), read the way the sync reads it:
    // page after page while the adapter says there is more. Returns the brands read and the requests made.
    private static (int Read, int Requests, string? Inconsistency) ReadBrands(int listSize, int served, Func<int, int, int>? pageCount = null)
    {
        string? cursor = null;
        var read = 0;
        var requests = 0;
        while (true)
        {
            var page = TrendyolReferencePaging.BrandCursor.Parse(cursor).Page;
            var count = pageCount?.Invoke(page, served) ?? Math.Clamp(listSize - page * served, 0, served);
            requests++;
            var step = TrendyolReferencePaging.Brands(cursor, count, Asked);
            if (step.Inconsistency is not null) return (read, requests, step.Inconsistency);
            read += count;
            if (!step.HasMore) return (read, requests, null);
            cursor = step.NextCursor;
        }
    }

    [Theory]
    // The live list at the size it served until 11 Dec 2026: 414 requests, one more than before (the empty page 413).
    [InlineData(824_078, 2_000, 414)]
    // The same list if Trendyol now serves 200 a page whatever is asked: read whole, not 200.
    [InlineData(824_078, 200, 4_122)]
    // A list that really is 200 brands: the empty page 1 confirms the end.
    [InlineData(200, 2_000, 2)]
    // A list of an exact number of pages, and an empty list.
    [InlineData(4_000, 2_000, 3)]
    [InlineData(0, 2_000, 1)]
    public void Brands_AreReadUntilAnEmptyPageWhateverSizeTheServerServes(int listSize, int served, int requests)
    {
        var result = ReadBrands(listSize, served);
        Assert.Null(result.Inconsistency);
        Assert.Equal(listSize, result.Read);
        Assert.Equal(requests, result.Requests);
    }

    [Fact]
    public void Brands_AShortPageInTheMiddleOrALargerPageAfterAShortFirstOneFailsTheReadInsteadOfLeavingAGap()
    {
        // Page 1 comes back short (150 of 2,000) but page 2 holds brands again: a gap of 1,850 brands.
        var gap = ReadBrands(10_000, 2_000, (page, served) => page == 1 ? 150 : 2_000);
        Assert.NotNull(gap.Inconsistency);
        Assert.Contains("page 1 was short", gap.Inconsistency);

        // Page 0 answers 200 (the incident) and page 1 answers a full 2,000: the offsets no longer meet.
        var resized = ReadBrands(10_000, 2_000, (page, served) => page == 0 ? 200 : 2_000);
        Assert.NotNull(resized.Inconsistency);
        Assert.Contains("more than the 200", resized.Inconsistency);
        Assert.Equal(2, resized.Requests);
    }

    [Fact]
    public void BrandCursor_CarriesThePageTheFullPageSizeAndTheShortMark()
    {
        Assert.Equal(new TrendyolReferencePaging.BrandCursor(0, null, false), TrendyolReferencePaging.BrandCursor.Parse(null));
        Assert.Equal(new TrendyolReferencePaging.BrandCursor(7, null, false), TrendyolReferencePaging.BrandCursor.Parse("7"));
        var cursor = new TrendyolReferencePaging.BrandCursor(413, 2_000, true);
        Assert.Equal("413:2000:short", cursor.ToString());
        Assert.Equal(cursor, TrendyolReferencePaging.BrandCursor.Parse(cursor.ToString()));
        Assert.Equal("3:200", new TrendyolReferencePaging.BrandCursor(3, 200, false).ToString());
    }

    // A value list read the way the sync reads it, the server serving `served` a page and answering its own totals.
    private static (int Read, int Requests, string? Inconsistency) ReadValues(int listSize, int served, int asked, bool totals, long? reportedPages = null)
    {
        var page = 0;
        var read = 0;
        var requests = 0;
        var pages = reportedPages ?? (listSize + served - 1) / served;
        while (true)
        {
            var count = Math.Clamp(listSize - page * served, 0, served);
            requests++;
            var step = TrendyolReferencePaging.Values(page, count, asked, totals ? pages : null, totals ? served : null);
            if (step.Inconsistency is not null) return (read, requests, step.Inconsistency);
            read += count;
            if (!step.HasMore) return (read, requests, null);
            page = int.Parse(step.NextCursor!, System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    [Theory]
    // The longest live list (2,235 values) at the size asked: three requests, as before.
    [InlineData(2_235, 1_000, true, 3)]
    // The same list if the server caps the size at 200: totalPages carries the read to the end.
    [InlineData(2_235, 200, true, 12)]
    // A small list (most of the 779 live ones): one request, no extra empty page.
    [InlineData(5, 1_000, true, 1)]
    [InlineData(5, 200, true, 1)]
    // Without totals the old rule stays: a full page goes on, a short one ends the list.
    [InlineData(2_235, 1_000, false, 3)]
    [InlineData(5, 1_000, false, 1)]
    public void Values_FollowTheServersOwnPageCountWithoutExtraRequests(int listSize, int served, bool totals, int requests)
    {
        var result = ReadValues(listSize, served, 1_000, totals);
        Assert.Null(result.Inconsistency);
        Assert.Equal(listSize, result.Read);
        Assert.Equal(requests, result.Requests);
    }

    [Fact]
    public void Values_AWrongPageCountNeverEndsAListEarlierThanAFullPageAndAnEmptyPageInsideItIsAGap()
    {
        // totalPages says 1 but pages come back full: the old full-page rule still reads on to the short last page.
        var understated = ReadValues(2_235, 1_000, 1_000, totals: true, reportedPages: 1);
        Assert.Equal(2_235, understated.Read);
        // totalPages says 5 for a list of 3 pages: page 3 is empty inside the count, a gap, and the read fails.
        var overstated = ReadValues(2_235, 1_000, 1_000, totals: true, reportedPages: 5);
        Assert.NotNull(overstated.Inconsistency);
        Assert.Contains("page 3 of 5", overstated.Inconsistency);
    }

    [Fact]
    public void ValuePageTotals_AreReadFromTheAnswerAndLeftNullWhenAbsent()
    {
        Assert.Equal(((long?)12, (long?)200), TrendyolReferencePaging.PageTotals("""{"totalElements":2235,"totalPages":12,"page":0,"size":200,"content":[]}"""));
        Assert.Equal(((long?)null, (long?)null), TrendyolReferencePaging.PageTotals("""{"content":[]}"""));
        Assert.Equal(((long?)null, (long?)null), TrendyolReferencePaging.PageTotals("[]"));
    }

    [Fact]
    public void Next_LogsTheIncidentsShortFirstPageAndTheShortLastPageButNotEveryPageOfACappedRead()
    {
        var logger = new ListLogger();
        var connectionId = Guid.NewGuid();
        var first = TrendyolReferencePaging.Next("BRANDS", new AdapterPageRequest(null, Asked), 200, """{"brands":[]}""", connectionId, logger);
        Assert.True(first.HasMore);
        Assert.Equal("1:200", first.NextCursor);
        var line = Assert.Single(logger.Lines);
        Assert.Contains("BRANDS page 0", line);
        Assert.Contains("200 of 2000 asked", line);

        // A full page of the capped read: nothing logged.
        TrendyolReferencePaging.Next("BRANDS", new AdapterPageRequest("1:200", Asked), 200, "{}", connectionId, logger);
        Assert.Single(logger.Lines);
        // The short last page is logged; the empty page after it ends the list.
        var last = TrendyolReferencePaging.Next("BRANDS", new AdapterPageRequest("4120:200", Asked), 78, "{}", connectionId, logger);
        Assert.Equal("4121:200:short", last.NextCursor);
        Assert.Contains("78 of 2000 asked", logger.Lines[^1]);
        var end = TrendyolReferencePaging.Next("BRANDS", new AdapterPageRequest(last.NextCursor, Asked), 0, "{}", connectionId, logger);
        Assert.False(end.HasMore);
        Assert.Equal(2, logger.Lines.Count);

        // Categories and field lists come whole: never another page.
        Assert.False(TrendyolReferencePaging.Next("CATEGORIES", new AdapterPageRequest(null, 1_000), 3, "{}", connectionId, logger).HasMore);
    }

    [Fact]
    public void InconsistentPages_AreARetryableServerErrorInPlainTurkish()
    {
        var error = TrendyolReferencePaging.InconsistentError();
        Assert.Equal(AdapterErrorClass.Remote5xx, error.Class);
        Assert.Equal(TimeSpan.FromMinutes(15), error.RetryAfter);
        var result = JobExecutionResult.FromAdapterError(error);
        Assert.Equal(JobCompletionKind.Retry, result.Kind);
        Assert.Contains("paneldeki mevcut liste korunuyor", result.ErrorSummary);
    }

    // A brand read whose pages never fit together uses up its tries and ends DEAD: the owner reads a plain Turkish bell
    // entry and problem (no "Küçülmeyi Onayla": no shrink issue is raised for it), never the developer wording.
    [Fact]
    public void InconsistentPages_ThatOutliveEveryRetryReachTheOwnerAsAPlainTurkishProblem()
    {
        var result = JobExecutionResult.FromAdapterError(TrendyolReferencePaging.InconsistentError());
        var reason = JobFailureAlertPolicy.Reason(result.ErrorCode, result.ErrorSummary);
        var bell = JobFailureAlertPolicy.Message(JobFailureAlertPolicy.Kind.Dead, MarketplaceJobTypes.ReferenceSync, reason);
        Assert.StartsWith("Kategori ve Marka Listeleri işi denemeleri bittiği için durdu. Neden: Trendyol marka ya da değer listesini", bell);
        Assert.Contains("hiçbir kayıt silinmedi, paneldeki mevcut liste korunuyor", bell);
        Assert.DoesNotContain("Küçülmeyi Onayla", bell);
        Assert.DoesNotContain(result.ErrorCode!, bell);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"brands":null}""")]
    [InlineData("""{"brands":{"id":1}}""")]
    [InlineData("\"brands\"")]
    public void BrandPage_WithoutTheBrandsListIsAContractErrorNotAnEmptyPage(string body) =>
        Assert.Throws<JsonException>(() => TrendyolJsonMapper.References("BRANDS", body, null));

    [Fact]
    public void BrandPage_ReadsTheDocumentedListABareListAndAnEmptyList()
    {
        Assert.Equal(2, TrendyolJsonMapper.References("BRANDS", """{"brands":[{"id":10,"name":"TrendyolMilla"},{"id":19,"name":"Milla"}]}""", null).Count);
        Assert.Single(TrendyolJsonMapper.References("BRANDS", """[{"id":20,"name":"Trendyol"}]""", null));
        Assert.Empty(TrendyolJsonMapper.References("BRANDS", """{"brands":[]}""", null));
    }

    // A 200 answer without its documented list says nothing: read as empty, a category lost its attributes, and an answer of
    // ?required=true without the list made every attribute "not required" (26 Dec 2026).
    [Theory]
    [InlineData("CATEGORY_ATTRIBUTES", "{}")]
    [InlineData("CATEGORY_ATTRIBUTES", """{"id":411,"name":"Şalvar","categoryAttributes":null}""")]
    [InlineData("CATEGORY_ATTRIBUTES", "[]")]
    [InlineData("CATEGORIES", "{}")]
    [InlineData("CATEGORIES", """{"categories":{"id":1}}""")]
    [InlineData("ATTRIBUTE_VALUES", "{}")]
    [InlineData("ATTRIBUTE_VALUES", """{"content":null}""")]
    [InlineData("ATTRIBUTE_VALUES", """{"totalElements":3}""")]
    [InlineData("ATTRIBUTE_VALUES", "[]")]
    public void ReferenceAnswer_WithoutItsListIsAContractError(string type, string body) =>
        Assert.Throws<JsonException>(() => TrendyolJsonMapper.References(type, body, "411/21"));

    [Theory]
    [InlineData("CATEGORY_ATTRIBUTES", """{"id":411,"categoryAttributes":[]}""")]
    [InlineData("CATEGORIES", """{"categories":[]}""")]
    [InlineData("ATTRIBUTE_VALUES", """{"totalElements":0,"totalPages":0,"page":0,"size":1000,"content":[]}""")]
    [InlineData("ATTRIBUTE_VALUES", """{"totalElements":0}""")]
    public void ReferenceAnswer_WithAnEmptyListIsEmpty(string type, string body) =>
        Assert.Empty(TrendyolJsonMapper.References(type, body, "411/21"));

    [Fact]
    public void ShrinkRetrySummary_TellsTheOwnerNothingWasDeletedAndWhenTheListIsReadAgain()
    {
        var summary = ReferenceListShrinkRetry.Summary(ReferenceListShrink.BrandLabel, 824_078, 200);
        Assert.Contains("824.078 kayıt yerine 200 kayıt", summary);
        Assert.Contains("hiçbir marka silinmedi", summary);
        Assert.Contains("45 dakika sonra yeniden okunacak", summary);
        Assert.Equal(3, ReferenceListShrinkRetry.Attempts);
    }

    private sealed class ListLogger : ILogger
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception));
    }
}
