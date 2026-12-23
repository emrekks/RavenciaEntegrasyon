using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs.Handlers;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// QUESTION_SYNC runs that read nothing, through the handler and the real service: a store whose marketplace has no question
// service is refused before a call, and a run cancelled between pages is neither a success nor a failure of the marketplace.
[Collection("postgres-integration")]
public sealed class QuestionSyncInterruptedPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlTheory]
    [InlineData("SHOPIFY")]
    [InlineData("PTTAVM")]
    public async Task AStoreWhoseMarketplaceHasNoQuestionsIsRefusedBeforeACall(string platform)
    {
        var run = new GoldenRun(fixture, platform);
        await run.SeedAsync();
        var port = new QuestionPort();

        var outcome = await RunAsync(run, port, CancellationToken.None);

        Assert.Equal((JobCompletionKind.Blocked, "QUESTION_SYNC_CONNECTION_UNAVAILABLE"), (outcome.Result.Kind, outcome.Result.ErrorCode));
        Assert.Equal((1, 0), (outcome.Telemetry.Failed, outcome.Telemetry.Received));
        Assert.Equal(0, port.Lists);
        Assert.Null(await StateAsync(run));
    }

    [PostgreSqlFact]
    public async Task ACancelledRunIsNoSuccessAndTheNextRunReadsFromTheSamePlace()
    {
        var run = new GoldenRun(fixture, "TRENDYOL");
        await run.SeedAsync();
        using var stop = new CancellationTokenSource();
        // The job is cancelled while its second page is on its way.
        var port = new QuestionPort { BeforeList = number => { if (number == 2) stop.Cancel(); } };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(run, port, stop.Token));

        Assert.Equal(2, port.Lists);
        var stopped = (await StateAsync(run))!;
        Assert.Equal((null, null, false), (stopped.LastSuccessAt, stopped.LastError, stopped.HistoryImported));
        Assert.NotEqual("FAILED", stopped.ProgressStatus);

        var next = new QuestionPort();
        var outcome = await RunAsync(run, next, CancellationToken.None);
        Assert.True(outcome.Result.Succeeded, outcome.Result.ErrorCode);
        // The first page the cancelled run asked for is asked for again: it was not counted as read.
        Assert.Equal((port.Requests[0].Kind, port.Requests[0].Status, port.Requests[0].Page), (next.Requests[0].Kind, next.Requests[0].Status, next.Requests[0].Page));
        Assert.NotNull((await StateAsync(run))!.LastSuccessAt);
    }

    // L04-4: n11 may leave its page count out (0). A full history page then has a page after it; a short one ends the walk.
    [PostgreSqlFact]
    public async Task AFullHistoryPageWithoutAPageCountIsFollowedByTheNextPage()
    {
        var run = new GoldenRun(fixture, "N11");
        await run.SeedAsync();
        var first = PlatformProfile.Of("N11").Questions!.FirstPage;
        var port = new QuestionPort
        {
            Answer = request => new(request.Page == first
                ? Enumerable.Range(0, request.Size).Select(index => new RemoteMarketplaceQuestion($"Q-{index}", "PRODUCT", "WAITING_FOR_ANSWER", "Soru", null, null, null, null, null, null, null, JobGolden.Start, null, JobGolden.Start, [], null, null)).ToArray()
                : [], request.Page, 0, 0)
        };

        // n11 reads one history page a run: the second run asks for the page after the full one.
        Assert.True((await RunAsync(run, port, CancellationToken.None)).Result.Succeeded);
        Assert.DoesNotContain(port.Requests, request => request.Page != first);
        Assert.True((await RunAsync(run, port, CancellationToken.None)).Result.Succeeded);

        var status = port.Requests[0].Status;
        Assert.Equal(status, Assert.Single(port.Requests, request => request.Page == first + 1).Status);
    }

    // L04-4: n11 that ignores the page number answers the same full page for ever. The history of that status ends at the cap
    // with its own code, and the next run goes on with the next status.
    [PostgreSqlFact]
    public async Task AHistoryListThatNeverEndsStopsAtThePageCap()
    {
        var run = new GoldenRun(fixture, "N11");
        await run.SeedAsync();
        var port = new QuestionPort
        {
            Answer = request => new(Enumerable.Range(0, request.Size).Select(index => new RemoteMarketplaceQuestion($"Q-{index}", "PRODUCT", "WAITING_FOR_ANSWER", "Soru", null, null, null, null, null, null, null, JobGolden.Start, null, JobGolden.Start, [], null, null)).ToArray(), request.Page, 0, 0)
        };
        Assert.True((await RunAsync(run, port, CancellationToken.None)).Result.Succeeded);
        await using (var db = fixture.CreateContext())
            await db.MarketplaceQuestionSyncStates.Where(x => x.TenantId == run.Tenant.Id).ExecuteUpdateAsync(x => x.SetProperty(state => state.HistoryPageIndex, 99));

        var capped = await RunAsync(run, port, CancellationToken.None);

        Assert.Equal((false, "QUESTION_SYNC_PAGE_CAP"), (capped.Result.Succeeded, capped.Result.ErrorCode));
        var state = (await StateAsync(run))!;
        Assert.Equal((1, 0, false), (state.HistoryStatusIndex, state.HistoryPageIndex, state.HistoryImported));
        Assert.True((await RunAsync(run, port, CancellationToken.None)).Result.Succeeded);
        Assert.Equal((1, 1), ((await StateAsync(run))!.HistoryStatusIndex, (await StateAsync(run))!.HistoryPageIndex));
    }

    // L11-07: a page number past any offset answers an empty page, not an error.
    [PostgreSqlFact]
    public async Task AHugePageNumberListsAnEmptyPage()
    {
        await using var db = fixture.CreateContext(new FrozenClock(JobGolden.Start));
        var service = new MarketplaceQuestionService(db, new QuestionPort(), new FrozenClock(JobGolden.Start), NullLogger<MarketplaceQuestionService>.Instance);
        foreach (var page in new[] { int.MaxValue, int.MaxValue / 2, 50_000_000 })
            Assert.Empty((await service.ListAsync(Guid.CreateVersion7(), new QuestionListQuery("ALL", null, null, null, null, null, null, Page: page), CancellationToken.None)).Items);
    }

    private async Task<JobOutcome> RunAsync(GoldenRun run, QuestionPort port, CancellationToken cancellationToken)
    {
        await using var db = fixture.CreateContext(new FrozenClock(JobGolden.Start));
        var service = new MarketplaceQuestionService(db, port, run.Clock, NullLogger<MarketplaceQuestionService>.Instance);
        return await new QuestionSyncJobHandler(service).HandleAsync(new JobRequest(run.Tenant.Id, run.Connection.Id, MarketplaceJobTypes.QuestionSync, "{}", "corr", null), cancellationToken);
    }

    private async Task<MarketplaceQuestionSyncState?> StateAsync(GoldenRun run)
    {
        await using var db = fixture.CreateContext();
        return await db.MarketplaceQuestionSyncStates.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == run.Tenant.Id);
    }

    // Every list is empty; no question is ever opened, answered or reported.
    private sealed class QuestionPort : IQuestionPort
    {
        public List<QuestionPollRequest> Requests { get; } = [];
        public int Lists => Requests.Count;
        public Action<int>? BeforeList { get; init; }
        public Func<QuestionPollRequest, MarketplaceQuestionPage>? Answer { get; init; }

        public Task<AdapterResult<MarketplaceQuestionPage>> ListQuestionsAsync(AdapterContext context, QuestionPollRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            BeforeList?.Invoke(Requests.Count);
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(AdapterResult<MarketplaceQuestionPage>.Success(Answer?.Invoke(request) ?? new([], request.Page, request.Page, 0)));
        }

        public Task<AdapterResult<RemoteMarketplaceQuestion>> GetQuestionAsync(AdapterContext context, string questionId, string kind, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteQuestionAnswerResult>> AnswerQuestionAsync(AdapterContext context, string questionId, string kind, string answer, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteQuestionReportResult>> ReportQuestionAsync(AdapterContext context, string questionId, string kind, RemoteQuestionReport report, CancellationToken cancellationToken) => throw new NotSupportedException();
        public QuestionReportCapability ReportCapability(string platformCode) => throw new NotSupportedException();
    }
}
