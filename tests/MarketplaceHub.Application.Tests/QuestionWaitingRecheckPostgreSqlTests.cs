using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// L32-1: a question waiting in the panel that Trendyol's lists stopped bringing is read by its own number, so one that expired
// there leaves "Cevap Bekleyenler". What the read does not say stays as it was.
[Collection("postgres-integration")]
public sealed class QuestionWaitingRecheckPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);

    [PostgreSqlFact]
    public async Task AQuestionTheListsStoppedBringing_TakesTheStatusItsOwnReadCarries()
    {
        var (tenantId, connectionId) = await SeedAsync("TRENDYOL", ("1", Now.AddDays(-1)), ("2", Now.AddDays(-1)), ("3", Now.AddDays(-1)), ("4", Now.AddDays(-1)), ("5", Now.AddMinutes(-3)));
        try
        {
            // 1 expired, 2 is gone from the marketplace, 3 still waits, 4 comes without a status, 5 was listed three minutes ago.
            var port = new DetailPort(new() { ["1"] = "UNANSWERED", ["3"] = "WAITING_FOR_ANSWER", ["4"] = "UNKNOWN" });
            Assert.Null((await SyncAsync(tenantId, connectionId, port, Now)).Error);
            Assert.Equal(["1", "2", "3", "4"], port.Reads);
            Assert.Equal(["UNANSWERED", "WAITING_FOR_ANSWER", "WAITING_FOR_ANSWER", "WAITING_FOR_ANSWER", "WAITING_FOR_ANSWER"], await StatusesAsync(tenantId));
            await using (var db = fixture.CreateContext())
                Assert.Equal("1", Assert.Single((await Service(db, port, Now).ListAsync(tenantId, new QuestionListQuery("PRODUCT", "EXPIRED", null, null, null, null, null), CancellationToken.None)).Items).ExternalQuestionId);

            // The one Trendyol does not have (404) is asked again a day later, not on every run; its row is not touched.
            await SyncAsync(tenantId, connectionId, port, Now.AddMinutes(2));
            await SyncAsync(tenantId, connectionId, port, Now.AddMinutes(11));
            Assert.Equal(["1", "2", "3", "4"], port.Reads);
            await using (var db = fixture.CreateContext())
                Assert.Equal(Now.AddDays(-1), (await db.MarketplaceQuestions.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.ExternalQuestionId == "2")).LastSyncedAt);
            port.Reads.Clear();
            await SyncAsync(tenantId, connectionId, port, Now.AddHours(7));
            Assert.Equal(["5", "3", "4"], port.Reads);
            port.Reads.Clear();
            await SyncAsync(tenantId, connectionId, port, Now.AddHours(25));
            Assert.Equal(["2", "3", "4"], port.Reads);
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    [PostgreSqlFact]
    public async Task ARunReadsAFewInTurn_AndOnlyOnTrendyol()
    {
        var trendyol = await SeedAsync("TRENDYOL", [.. Enumerable.Range(1, 7).Select(index => ($"{index}", Now.AddDays(-1)))]);
        var pazarama = await SeedAsync("PAZARAMA", ("1", Now.AddDays(-1)));
        try
        {
            var port = new DetailPort([]);
            await SyncAsync(trendyol.TenantId, trendyol.ConnectionId, port, Now);
            Assert.Equal(["1", "2", "3", "4", "5"], port.Reads);
            await SyncAsync(trendyol.TenantId, trendyol.ConnectionId, port, Now.AddMinutes(11));
            Assert.Equal(["1", "2", "3", "4", "5", "6", "7"], port.Reads);

            var other = new DetailPort([]);
            await SyncAsync(pazarama.TenantId, pazarama.ConnectionId, other, Now);
            Assert.Empty(other.Reads);
        }
        finally
        {
            await CleanupAsync(trendyol.TenantId);
            await CleanupAsync(pazarama.TenantId);
        }
    }

    // Any failure but "not found" (an outage, a refused key) speaks for the marketplace, not for the question: the run asks no more.
    [PostgreSqlFact]
    public async Task AFailureOtherThanNotFound_EndsTheRunsReads()
    {
        var (tenantId, connectionId) = await SeedAsync("TRENDYOL", ("1", Now.AddDays(-1)), ("2", Now.AddDays(-1)), ("3", Now.AddDays(-1)));
        try
        {
            var port = new DetailPort(new() { ["1"] = "WAITING_FOR_ANSWER", ["2"] = "5XX", ["3"] = "UNANSWERED" });
            Assert.Null((await SyncAsync(tenantId, connectionId, port, Now)).Error);
            Assert.Equal(["1", "2"], port.Reads);
            await SyncAsync(tenantId, connectionId, port, Now.AddMinutes(11));
            Assert.Equal(["1", "2", "3", "2"], port.Reads);
            Assert.Equal(["WAITING_FOR_ANSWER", "WAITING_FOR_ANSWER", "UNANSWERED"], await StatusesAsync(tenantId));
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    private static MarketplaceQuestionService Service(AppDbContext db, IQuestionPort port, DateTimeOffset now) =>
        new(db, port, new FixedClock(now), NullLogger<MarketplaceQuestionService>.Instance);

    private async Task<QuestionSyncView> SyncAsync(Guid tenantId, Guid connectionId, IQuestionPort port, DateTimeOffset now)
    {
        await using var db = fixture.CreateContext();
        return await Service(db, port, now).SyncConnectionAsync(tenantId, connectionId, null, CancellationToken.None);
    }

    private async Task<List<string>> StatusesAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        return await db.MarketplaceQuestions.AsNoTracking().Where(x => x.TenantId == tenantId).OrderBy(x => x.Id).Select(x => x.Status).ToListAsync();
    }

    private async Task<(Guid TenantId, Guid ConnectionId)> SeedAsync(string platformCode, params (string Id, DateTimeOffset LastSyncedAt)[] questions)
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"recheck-{Guid.NewGuid():N}", DisplayName = "recheck", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = Now, UpdatedAt = Now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platformCode, Environment = "PRODUCTION", DisplayName = platformCode, ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1" };
        await using var db = fixture.CreateContext();
        db.AddRange(tenant, connection);
        db.MarketplaceQuestionSyncStates.Add(new() { TenantId = tenant.Id, ConnectionId = connection.Id, HistoryImported = true, HistoryStartedAt = Now.AddMonths(-3), LastSuccessAt = Now.AddMinutes(-3) });
        // Increasing ids, so the reads come in a known order.
        for (var index = 0; index < questions.Length; index++)
            db.MarketplaceQuestions.Add(new() { Id = new Guid(index + 1, 0, 0, tenant.Id.ToByteArray()[8..]), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalQuestionId = questions[index].Id, Kind = "PRODUCT", Status = "WAITING_FOR_ANSWER", QuestionText = "Soru", CreatedAt = Now.AddDays(-20), LastRemoteModifiedAt = Now.AddDays(-20), LastSyncedAt = questions[index].LastSyncedAt });
        await db.SaveChangesAsync();
        return (tenant.Id, connection.Id);
    }

    private async Task CleanupAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.MarketplaceQuestions.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.MarketplaceQuestionSyncStates.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.SyncCursors.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(row => row.Id == tenantId).ExecuteDeleteAsync();
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    // The lists bring nothing; the detail read answers the given statuses (5XX: an outage) and 404 for any other question.
    private sealed class DetailPort(Dictionary<string, string> statuses) : IQuestionPort
    {
        public List<string> Reads { get; } = [];

        public Task<AdapterResult<MarketplaceQuestionPage>> ListQuestionsAsync(AdapterContext context, QuestionPollRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<MarketplaceQuestionPage>.Success(new([], request.Page, 0, 0)));

        public Task<AdapterResult<RemoteMarketplaceQuestion>> GetQuestionAsync(AdapterContext context, string questionId, string kind, CancellationToken cancellationToken)
        {
            Reads.Add(questionId);
            return Task.FromResult(statuses.GetValueOrDefault(questionId) == "5XX"
                ? AdapterResult<RemoteMarketplaceQuestion>.Failure(new(AdapterErrorClass.Remote5xx, "TRENDYOL_REMOTE_5XX", "Trendyol yanıt vermedi.", 503, null, null))
                : statuses.TryGetValue(questionId, out var status)
                ? AdapterResult<RemoteMarketplaceQuestion>.Success(new(questionId, kind, status, "Soru", null, null, null, null, null, null, null, Now.AddDays(-20), null, Now.AddDays(-20), []))
                : AdapterResult<RemoteMarketplaceQuestion>.Failure(new(AdapterErrorClass.NotFound, "TRENDYOL_NOT_FOUND", "Soru bulunamadı.", 404, null, null)));
        }

        public Task<AdapterResult<RemoteQuestionAnswerResult>> AnswerQuestionAsync(AdapterContext context, string questionId, string kind, string answer, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteQuestionReportResult>> ReportQuestionAsync(AdapterContext context, string questionId, string kind, RemoteQuestionReport report, CancellationToken cancellationToken) => throw new NotSupportedException();
        public QuestionReportCapability ReportCapability(string platformCode) => throw new NotSupportedException();
    }
}
