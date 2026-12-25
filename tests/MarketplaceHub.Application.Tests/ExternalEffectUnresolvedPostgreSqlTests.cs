using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// VD7-2: an action whose outcome no read could tell is not "Başarılı": its check waits for review and the bell rings once
// for the action, never a second time through the job alerts; a decision of a bulk run stays told by the run's own notice.
[Collection("postgres-integration")]
public sealed class ExternalEffectUnresolvedPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Start = JobGolden.Start;

    [PostgreSqlTheory]
    [InlineData("panel-key", 1)]
    [InlineData("return-bulk:0123:a0", 0)]
    public async Task ACheckThatNeverSettles_WaitsForReview_AndRingsOnce(string idempotencyKey, int rings)
    {
        var run = await SeedAsync();
        // Four unclear reads over 30 minutes of verification already happened; this read is the fifth.
        var effect = Effect(run, idempotencyKey, "PICKING", Start.AddMinutes(-40));
        (effect.UnclearChecks, effect.VerificationSeconds, effect.LastCheckedAt) = (4, 30 * 60, Start.AddMinutes(-1));
        await AddAsync(effect);
        var port = new GoldenMarketplace();
        port.Answers["orders.GetHinted"] = _ => AdapterResult<RemoteOrder>.Failure(GoldenMarketplace.Error(AdapterErrorClass.Remote5xx, "REMOTE_5XX", 503));

        var result = await CheckAsync(run, port, effect);
        Assert.Equal((JobCompletionKind.ManualReview, "EXTERNAL_EFFECT_UNRESOLVED"), (result.Kind, result.ErrorCode));
        // The job as the queue stores that result: the job alerts add no second bell for it.
        var job = Check(effect, ExternalEffectReconcilePolicy.JobDedupKey(effect.Id), JobStatus.ManualReview, result.ErrorCode);
        await AddAsync(job);
        await using (var db = fixture.CreateContext())
            await JobFailureAlerts.RaiseAsync(db, Start.AddMinutes(1), TimeSpan.FromHours(24), CancellationToken.None);
        var bells = await BellsAsync(run);
        Assert.Equal(rings, bells.Count);
        Assert.All(bells, bell =>
        {
            Assert.Equal((ExternalEffectUnresolvedNotice.Title, PanelNotificationSeverities.Warning, "TRENDYOL"), (bell.Title, bell.Severity, bell.PlatformCode));
            Assert.False(PushKinds.Qualifies(PushKinds.Of(bell.ClientKey)!, bell.Severity, bell.ClientKey));
        });

        // "Manuel Yeniden Dene": nothing is read or sent again, it still waits for review and the bell stays one.
        var reads = 0;
        port.Answers["orders.GetHinted"] = _ => { reads++; return AdapterResult<RemoteOrder>.Failure(GoldenMarketplace.Error(AdapterErrorClass.Remote5xx, "REMOTE_5XX", 503)); };
        var again = await CheckAsync(run, port, effect);
        Assert.Equal((JobCompletionKind.ManualReview, "EXTERNAL_EFFECT_UNRESOLVED"), (again.Kind, again.ErrorCode));
        Assert.Equal(rings, (await BellsAsync(run)).Count);
        Assert.Equal(0, reads);

        // Its problem closed (the panel's own data showed the action, or the owner closed it): nothing is asked any more.
        await using (var db = fixture.CreateContext())
            await db.OperationalIssues.Where(x => x.TenantId == run.Tenant.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, IssueStatus.Resolved));
        Assert.Equal(JobCompletionKind.Succeeded, (await CheckAsync(run, port, effect)).Kind);
    }

    // The sweep closes a record its checks could not settle: the bell rings once. A record without its action belongs to a
    // queued write whose own job stopped and rang when the answer was unclear.
    [PostgreSqlTheory]
    [InlineData("panel-key", "PICKING", 1)]
    [InlineData("return-bulk:4567:a0", "PICKING", 0)]
    [InlineData("panel-key", null, 0)]
    public async Task ARecordTheSweepCloses_RingsOnce(string idempotencyKey, string? action, int rings)
    {
        var run = await SeedAsync();
        var effect = Effect(run, idempotencyKey, action, Start.AddDays(-8));
        await AddAsync([effect, .. ExternalEffectSweep.VerificationKeys(effect.Id).Select(key => Check(effect, key, JobStatus.Dead, "INTERNAL_ERROR"))]);
        for (var pass = 0; pass < 2; pass++)
        {
            await using var db = fixture.CreateContext();
            await new ExternalEffectSweep(db, new FrozenClock(Start)).SweepAsync(CancellationToken.None);
        }
        await using var check = fixture.CreateContext();
        Assert.Equal("UNRESOLVED", (await check.ExternalEffectRecords.AsNoTracking().SingleAsync(x => x.TenantId == run.Tenant.Id)).Outcome);
        Assert.Equal("EXTERNAL_EFFECT_UNRESOLVED", (await check.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == run.Tenant.Id)).Code);
        var bells = await BellsAsync(run);
        Assert.Equal(rings, bells.Count);
        Assert.All(bells, bell => Assert.Equal(ExternalEffectUnresolvedNotice.Title, bell.Title));
    }

    // Only the check itself is left out of the job alerts: another job stopped with the same code rings as before.
    [PostgreSqlFact]
    public async Task AnotherJobWithTheSameCode_StillRings()
    {
        var run = await SeedAsync();
        var job = Check(Effect(run, "panel-key", "PICKING", Start), "shipment-action:x", JobStatus.ManualReview, "EXTERNAL_EFFECT_UNRESOLVED");
        await AddAsync(job);
        await using (var db = fixture.CreateContext())
            await db.IntegrationJobs.Where(x => x.Id == job.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.JobType, MarketplaceJobTypes.ShipmentAction));
        await using (var db = fixture.CreateContext())
            await JobFailureAlerts.RaiseAsync(db, Start.AddMinutes(1), TimeSpan.FromHours(24), CancellationToken.None);
        Assert.Single(await BellsAsync(run));
    }

    // An outcome that shows later takes the whole problem away: the action's record closes, its check no longer waits for
    // review, and the second record that stood for the waiting check goes with it. While nothing shows, and when the record
    // only grew old, the check stays.
    [PostgreSqlTheory]
    [InlineData("shown", true)]
    [InlineData("not-shown", false)]
    [InlineData("grown-old", false)]
    public async Task AnOutcomeThatShowsLater_ClosesItsCheck_AndBothProblems(string later, bool closes)
    {
        var run = await SeedAsync();
        var effect = Effect(run, "panel-key", "PICKING", Start.AddMinutes(-40));
        (effect.CompletedAt, effect.Outcome) = (Start.AddMinutes(-2), ExternalEffectReconcilePolicy.UnresolvedOutcome);
        var job = Check(effect, ExternalEffectReconcilePolicy.JobDedupKey(effect.Id), JobStatus.ManualReview, "EXTERNAL_EFFECT_UNRESOLVED");
        await AddAsync(effect, job);
        await using (var db = fixture.CreateContext())
        {
            await ExternalEffectIssues.RecordAsync(db, new IssueRecorder(db), effect, "EXTERNAL_EFFECT_UNRESOLVED", ExternalEffectUnresolvedNotice.Summary, Start.AddMinutes(-2), CancellationToken.None);
            await db.SaveChangesAsync();
        }
        Assert.Equal((JobStatus.ManualReview, IssueStatus.Open, IssueStatus.Open), await SweepAndSyncAsync(run, effect, job));

        await using (var db = fixture.CreateContext())
        {
            if (later == "shown")
                await db.ShipmentPackages.Where(x => x.Id == packageId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, ShipmentPackageStatus.Processing));
            if (later == "grown-old")
                await db.OperationalIssues.Where(x => x.TenantId == run.Tenant.Id && x.DedupeKey == ExternalEffectIssues.Key(effect)).ExecuteUpdateAsync(set => set
                    .SetProperty(x => x.Status, IssueStatus.Resolved).SetProperty(x => x.ResolutionKind, OperationalIssueKinds.ResolvedStale));
        }
        var (check, record, waiting) = await SweepAndSyncAsync(run, effect, job);
        Assert.Equal(closes ? JobStatus.Cancelled : JobStatus.ManualReview, check);
        Assert.Equal(later == "not-shown" ? IssueStatus.Open : IssueStatus.Resolved, record);
        Assert.Equal(closes ? IssueStatus.Resolved : IssueStatus.Open, waiting);
    }

    // The check's status, the action's own problem record and the one of the check that waits (JOB_PARTIAL).
    private async Task<(JobStatus Check, IssueStatus Record, IssueStatus Waiting)> SweepAndSyncAsync(GoldenRun run, ExternalEffectRecord effect, IntegrationJob job)
    {
        await using (var db = fixture.CreateContext())
            await new ExternalEffectSweep(db, new FrozenClock(Start)).SweepAsync(CancellationToken.None);
        await using (var db = fixture.CreateContext())
            await new OperationalIssueSync(db, new FrozenClock(Start)).RunAsync(CancellationToken.None);
        await using var check = fixture.CreateContext();
        var records = await check.OperationalIssues.AsNoTracking().Where(x => x.TenantId == run.Tenant.Id).ToListAsync();
        return ((await check.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == run.Tenant.Id && x.Id == job.Id)).Status,
            records.Single(x => x.DedupeKey == ExternalEffectIssues.Key(effect)).Status,
            records.Single(x => x.Kind == OperationalIssueKinds.JobPartial).Status);
    }

    private async Task<GoldenRun> SeedAsync()
    {
        var run = new GoldenRun(fixture, "TRENDYOL");
        await run.SeedAsync();
        await using var db = fixture.CreateContext(new FrozenClock(Start.AddMinutes(-50)));
        await run.Processor(db, new GoldenMarketplace()).UpsertOrders(run.Tenant.Id, run.Connection.Id, [new RemoteOrder("5001", "5001", Start.AddDays(-1), Start.AddHours(-3), "TRY", 100m, 0m, 100m, "{\"customerFirstName\":\"Golden\"}", "{}", "{}",
            [new RemoteOrderLine("L1", "SKU-1", "8690000000001", "Ürün", 2m, 50m, 20m, "Created")],
            [new RemotePackage("P1", null, "Created", Start.AddHours(-3), "ARAS", "TRK1", [new RemotePackageAllocation("L1", 2m, 0, 0, 0, 0)], 100m, 0m, 100m)], "{}")], CancellationToken.None);
        packageId = await db.ShipmentPackages.Where(x => x.TenantId == run.Tenant.Id).Select(x => x.Id).SingleAsync();
        return run;
    }

    private Guid packageId;

    private ExternalEffectRecord Effect(GoldenRun run, string idempotencyKey, string? action, DateTimeOffset createdAt) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = run.Tenant.Id,
        EffectType = "TRENDYOL_INSTANT_PICKING",
        IdempotencyKey = idempotencyKey,
        CreatedAt = createdAt,
        SentAt = createdAt,
        ConnectionId = run.Connection.Id,
        TargetId = packageId,
        Action = action
    };

    private static IntegrationJob Check(ExternalEffectRecord effect, string key, JobStatus status, string? code)
    {
        var job = ExternalEffectReconcilePolicy.NewJob(effect, Start.AddMinutes(-40), Start.AddMinutes(-40));
        (job.JobDedupKey, job.EffectIdempotencyKey, job.Status, job.LastErrorCode, job.CompletedAt) = (key, key, status, code, Start);
        return job;
    }

    private async Task AddAsync(params object[] rows)
    {
        await using var db = fixture.CreateContext(new FrozenClock(Start));
        db.AddRange(rows);
        await db.SaveChangesAsync();
    }

    private static Task<JobExecutionResult> CheckAsync(GoldenRun run, GoldenMarketplace port, ExternalEffectRecord effect) =>
        run.RunAsync("check", MarketplaceJobTypes.ExternalEffectReconcile, port, $$"""{"effectId":"{{effect.Id}}"}""", Guid.CreateVersion7());

    private async Task<List<PanelNotification>> BellsAsync(GoldenRun run)
    {
        await using var db = fixture.CreateContext();
        return await db.PanelNotifications.AsNoTracking().Where(x => x.TenantId == run.Tenant.Id).ToListAsync();
    }
}
