using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A marketplace list read answers an earlier failed read of the same list (ScheduledReadSupersession.CloseReferenceReadsAsync,
// 21 Dec 2026). The pure rule of "the same list".
public sealed class ReferenceReadSupersessionTests
{
    private const string Brands = """{"connectionId":"01a05a69-86cd-7a57-af4f-d9d7276a5437","resourceType":"BRANDS","parentExternalId":null}""";

    [Theory]
    [InlineData(Brands, Brands, true)]
    // refreshBefore and the connection id do not change the list.
    [InlineData("""{"resourceType":"CATEGORY_ATTRIBUTES","parentExternalId":"1000066","includeValues":true,"refreshBefore":"2026-12-17T00:09:20Z"}""",
        """{"resourceType":"CATEGORY_ATTRIBUTES","parentExternalId":"1000066","includeValues":true,"refreshBefore":"2026-12-19T00:00:00Z"}""", true)]
    // A read that did more answers one that did less, never the other way round.
    [InlineData("""{"resourceType":"CATEGORY_ATTRIBUTES","parentExternalId":"1000066"}""", """{"resourceType":"CATEGORY_ATTRIBUTES","parentExternalId":"1000066","includeValues":true}""", true)]
    [InlineData("""{"resourceType":"CATEGORY_ATTRIBUTES","parentExternalId":"1000066","includeValues":true}""", """{"resourceType":"CATEGORY_ATTRIBUTES","parentExternalId":"1000066"}""", false)]
    [InlineData("""{"resourceType":"CATEGORIES","parentExternalId":null,"followMappedCategories":true}""", """{"resourceType":"CATEGORIES","parentExternalId":null}""", false)]
    [InlineData("""{"resourceType":"CATEGORIES","parentExternalId":null}""", """{"resourceType":"CATEGORIES","parentExternalId":null,"followMappedCategories":true}""", true)]
    // Another list, another category, or a payload that cannot be read: never.
    [InlineData(Brands, """{"resourceType":"CATEGORIES","parentExternalId":null}""", false)]
    [InlineData("""{"resourceType":"CATEGORY_ATTRIBUTES","parentExternalId":"1000066"}""", """{"resourceType":"CATEGORY_ATTRIBUTES","parentExternalId":"1209210"}""", false)]
    [InlineData("{}", "{}", false)]
    [InlineData("not json", Brands, false)]
    [InlineData(Brands, "[]", false)]
    public void Only_a_read_of_the_same_list_that_did_at_least_as_much_answers_the_failed_one(string failed, string later, bool covers) =>
        Assert.Equal(covers, ScheduledReadSupersession.ReferenceReadCovers(failed, later));
}

[Collection("postgres-integration")]
public sealed class ReferenceReadSupersessionPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Blocked = new(2026, 12, 18, 3, 43, 46, TimeSpan.Zero);

    private static string Payload(Guid connectionId, string resource, string? parent = null) =>
        $$"""{"connectionId":"{{connectionId}}","resourceType":"{{resource}}","parentExternalId":{{(parent is null ? "null" : $"\"{parent}\"")}}}""";

    private static IntegrationJob Job(PlatformConnection connection, string payload, JobStatus status, DateTimeOffset createdAt, string key, string? code = null) => new IntegrationJob
    {
        Id = Guid.CreateVersion7(),
        TenantId = connection.TenantId,
        ConnectionId = connection.Id,
        JobType = MarketplaceJobTypes.ReferenceSync,
        PayloadJson = payload,
        PayloadVersion = 1,
        PayloadHash = "h",
        JobDedupKey = $"{key}:{Guid.NewGuid():N}",
        EffectIdempotencyKey = $"ref:{Guid.NewGuid():N}",
        Status = status,
        LastErrorCode = code,
        LastErrorSummary = code is null ? null : "Marka listesi 824.078 kayıttan 200 kayda düştü (%100 eksik).",
        AvailableAt = createdAt,
        CorrelationId = $"ref-{Guid.NewGuid():N}",
        CreatedAt = createdAt,
        CompletedAt = status is JobStatus.RetryScheduled ? null : createdAt.AddSeconds(9),
        Version = 1
    }.Stamped();

    // Live 18 Dec 2026, replayed: the scheduled brand read stopped BLOCKED (REFERENCE_LIST_SHRANK) and opened its JOB_FAILED problem;
    // the owner's read of the same list succeeded later the same day. The next pass closes the block (CANCELLED, superseded by the
    // later read) and the problem resolves by itself. A failed read of another list, one waiting for its retry with no later
    // success, a later failed read and another connection's read stay as they are; a retry of the same list a success followed closes.
    [PostgreSqlFact]
    public async Task ALaterSuccessfulReadOfTheSameListClosesTheBlockedReadAndItsProblem()
    {
        var tenantId = Guid.CreateVersion7();
        var now = Blocked.AddDays(3);
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenantId, PublicId = Guid.CreateVersion7(), PlatformCode = PlatformCodes.Trendyol, Environment = "PRODUCTION", DisplayName = "Trendyol", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}", Version = 1 };
        var other = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenantId, PublicId = Guid.CreateVersion7(), PlatformCode = PlatformCodes.Trendyol, Environment = "PRODUCTION", DisplayName = "Trendyol 2", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}", Version = 1 };
        var shrank = Job(connection, Payload(connection.Id, "BRANDS"), JobStatus.Blocked, Blocked.AddSeconds(-9), $"scheduled:reference:{connection.Id:N}:brands", "REFERENCE_LIST_SHRANK");
        var ownerRead = Job(connection, Payload(connection.Id, "BRANDS"), JobStatus.Succeeded, Blocked.AddHours(12.7), $"trendyol_reference_sync:{connection.Id}");
        var attributes = Job(connection, Payload(connection.Id, "CATEGORY_ATTRIBUTES", "1000066"), JobStatus.Dead, Blocked, "attributes", "HTTP_500");
        var waiting = Job(connection, Payload(connection.Id, "CATEGORIES"), JobStatus.RetryScheduled, Blocked.AddHours(13), "categories", "HTTP_503");
        var otherStore = Job(other, Payload(other.Id, "BRANDS"), JobStatus.Blocked, Blocked, "other", "REFERENCE_LIST_SHRANK");
        var retried = Job(connection, Payload(connection.Id, "BRANDS"), JobStatus.RetryScheduled, Blocked.AddHours(1), "brands-retry", "HTTP_503");
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(new Tenant { Id = tenantId, Code = $"refsup-{Guid.NewGuid():N}"[..30], DisplayName = "refsup", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 });
            seed.PlatformConnections.AddRange(connection, other);
            seed.IntegrationJobs.AddRange(shrank, ownerRead, attributes, waiting, otherStore, retried);
            await seed.SaveChangesAsync();
        }
        try
        {
            await using (var db = fixture.CreateContext())
                await new OperationalIssueSync(db, new FixedClock(now)).RunAsync(CancellationToken.None);
            Assert.Contains(await OpenProblemsAsync(tenantId), x => x.Subject == MarketplaceJobTypes.ReferenceSync && x.ConnectionId == connection.Id);

            await using (var db = fixture.CreateContext())
                Assert.Equal(2, await ScheduledReadSupersession.CloseReferenceReadsAsync(db, now, CancellationToken.None));
            await using (var db = fixture.CreateContext())
            {
                var jobs = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenantId).ToDictionaryAsync(x => x.Id);
                Assert.Equal((JobStatus.Cancelled, ScheduledReadSupersession.Code, ScheduledReadSupersession.ReferenceSummary), (jobs[shrank.Id].Status, jobs[shrank.Id].LastErrorCode, jobs[shrank.Id].LastErrorSummary));
                Assert.Equal(shrank.CompletedAt, jobs[shrank.Id].CompletedAt);
                Assert.Equal(JobStatus.Cancelled, jobs[retried.Id].Status);
                Assert.Equal(JobStatus.Succeeded, jobs[ownerRead.Id].Status);
                Assert.Equal(JobStatus.Dead, jobs[attributes.Id].Status);
                Assert.Equal(JobStatus.RetryScheduled, jobs[waiting.Id].Status);
                Assert.Equal(JobStatus.Blocked, jobs[otherStore.Id].Status);
            }
            // Idempotent: nothing more to close.
            await using (var db = fixture.CreateContext())
                Assert.Equal(0, await ScheduledReadSupersession.CloseReferenceReadsAsync(db, now.AddMinutes(1), CancellationToken.None));

            // The attribute read of that connection still fails, so its problem stays; once it too is answered the problem resolves.
            await using (var db = fixture.CreateContext())
                await new OperationalIssueSync(db, new FixedClock(now.AddMinutes(2))).RunAsync(CancellationToken.None);
            Assert.Contains(await OpenProblemsAsync(tenantId), x => x.ConnectionId == connection.Id);
            await using (var db = fixture.CreateContext())
            {
                db.IntegrationJobs.Add(Job(connection, Payload(connection.Id, "CATEGORY_ATTRIBUTES", "1000066"), JobStatus.Succeeded, now.AddMinutes(3), "attributes-again"));
                await db.SaveChangesAsync();
                Assert.Equal(1, await ScheduledReadSupersession.CloseReferenceReadsAsync(db, now.AddMinutes(4), CancellationToken.None));
            }
            await using (var db = fixture.CreateContext())
                await new OperationalIssueSync(db, new FixedClock(now.AddMinutes(5))).RunAsync(CancellationToken.None);
            var open = await OpenProblemsAsync(tenantId);
            Assert.DoesNotContain(open, x => x.ConnectionId == connection.Id);
            Assert.Contains(open, x => x.ConnectionId == other.Id);
            await using (var db = fixture.CreateContext())
            {
                var resolved = await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.ConnectionId == connection.Id && x.Kind == OperationalIssueKinds.JobFailed);
                Assert.Equal((IssueStatus.Resolved, OperationalIssueKinds.ResolvedAuto), (resolved.Status, resolved.ResolutionKind));
            }
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.PanelNotifications.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
            await cleanup.OperationalIssues.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
            await cleanup.IntegrationJobs.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        }
    }

    private async Task<List<OperationalIssue>> OpenProblemsAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        return await db.OperationalIssues.AsNoTracking().Where(x => x.TenantId == tenantId && x.Kind == OperationalIssueKinds.JobFailed && x.Status != IssueStatus.Resolved).ToListAsync();
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
