using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs.Handlers;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The bulk return decision in the background (owner, 17 Dec 2026; review Z1-Z11): each return's job sends exactly what the
// instant decision sends, never twice, only while the claim still looks as the owner approved it, and the run ends with one notice.
[Collection("postgres-integration")]
public sealed class ReturnBulkActionPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly ReturnDecisionCommand Approve = new("APPROVE", null, null, [], StockLines: null);

    // The equivalence the design promised (S-d): on Trendyol (approval with stock, rejection), Hepsiburada (refund, exchange)
    // and N11, the job sends the marketplace exactly what the instant decision sends, and stock and the decision end alike.
    [PostgreSqlFact]
    public Task A_Trendyol_approval_with_stock_is_sent_as_the_instant_decision_sends_it() =>
        AssertSameAsInstantAsync("rb-ty", "TRENDYOL", null, seed => Approve with { StockLines = [new(seed.LineIds[1], 1m)] }, "1 iade onaylandı ve stok 1 adet artırıldı.");

    [PostgreSqlFact]
    public Task A_Trendyol_rejection_is_sent_as_the_instant_decision_sends_it() =>
        AssertSameAsInstantAsync("rb-tyrej", "TRENDYOL", null, _ => new("REJECT", "R1", "Ürün kullanılmış geldi", []), "1 iade reddedildi.");

    [PostgreSqlFact]
    public Task A_Hepsiburada_refund_is_sent_as_the_instant_decision_sends_it() =>
        AssertSameAsInstantAsync("rb-hbref", "HEPSIBURADA", null, _ => Approve with { FinalizedWith = "Refund" }, "1 iade onaylandı.");

    [PostgreSqlFact]
    public Task A_Hepsiburada_exchange_is_sent_as_the_instant_decision_sends_it() =>
        AssertSameAsInstantAsync("rb-hbchg", "HEPSIBURADA", ReturnCustomerRequestPolicy.Change, _ => Approve with { FinalizedWith = "Change" }, "1 iade onaylandı.");

    [PostgreSqlFact]
    public Task An_N11_approval_is_sent_as_the_instant_decision_sends_it() =>
        AssertSameAsInstantAsync("rb-n11", "N11", null, _ => Approve, "1 iade onaylandı.");

    private async Task AssertSameAsInstantAsync(string code, string platform, string? customerRequest, Func<Seed, ReturnDecisionCommand> command, string message)
    {
        var instant = await SeedAsync($"{code}-i", platform, customerRequest);
        var bulk = await SeedAsync($"{code}-b", platform, customerRequest);
        var instantPort = new Port(instant.ExternalLineIds);
        var bulkPort = new Port(bulk.ExternalLineIds);
        try
        {
            await using (var db = fixture.CreateContext())
                Assert.Null((await Sales(db, instantPort).ProcessReturnActionInstantAsync(instant.TenantId, Guid.NewGuid(), instant.ClaimId, await VersionAsync(instant.ClaimId),
                    command(instant), $"{code}:instant", code, CancellationToken.None)).Error);

            var started = await StartAsync(bulk, command(bulk));
            var queued = Assert.Single(started.Queued);
            Assert.Equal(JobExecutionResult.Success(), await RunJobAsync(bulk, bulkPort, queued.JobId));

            var sent = Assert.Single(bulkPort.Commands);
            var expected = Assert.Single(instantPort.Commands);
            Assert.Equal((expected.ExternalClaimId, expected.Action, expected.ReasonCode, expected.Explanation, expected.FinalizedWith, expected.ReturnShipment, expected.EvidenceFiles.Count),
                (sent.ExternalClaimId, sent.Action, sent.ReasonCode, sent.Explanation, sent.FinalizedWith, sent.ReturnShipment, sent.EvidenceFiles.Count));
            // The same lines (the instant decision orders them by the panel's own line ids, which differ between the two seeds).
            Assert.Equal(expected.ExternalLineItemIds.Order(StringComparer.Ordinal), sent.ExternalLineItemIds.Order(StringComparer.Ordinal));
            Assert.Equal(ReturnBulkActionPolicy.DecisionKey(queued.ItemId, 0), Assert.Single(bulkPort.Keys));
            await using var verify = fixture.CreateContext();
            Assert.Equal(await OnHandAsync(verify, instant), await OnHandAsync(verify, bulk));
            var decisions = await verify.ReturnDecisions.AsNoTracking().Where(x => x.TenantId == instant.TenantId || x.TenantId == bulk.TenantId).Select(x => new { x.TenantId, x.Status, x.Action, x.ReasonCode }).ToListAsync();
            Assert.Equal(decisions.Single(x => x.TenantId == instant.TenantId) with { TenantId = Guid.Empty }, decisions.Single(x => x.TenantId == bulk.TenantId) with { TenantId = Guid.Empty });
            Assert.Equal(BackgroundRunItemStatuses.Succeeded, (await verify.Set<BackgroundRunItem>().AsNoTracking().SingleAsync(x => x.Id == queued.ItemId)).Status);
            Assert.Equal(BackgroundRunStatuses.Completed, (await verify.Set<BackgroundRun>().AsNoTracking().SingleAsync(x => x.Id == started.RunId)).Status);
            var notice = await verify.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == bulk.TenantId);
            Assert.Equal((BackgroundRunPolicy.NoticeKey(started.RunId!.Value), PanelNotificationSeverities.Success, message, (Guid?)null), (notice.ClientKey, notice.Severity, notice.Message, notice.UserId));
        }
        finally
        {
            await CleanupAsync(instant.TenantId);
            await CleanupAsync(bulk.TenantId);
        }
    }

    [PostgreSqlFact]
    public async Task A_job_run_again_after_its_send_never_sends_a_second_time()
    {
        var seed = await SeedAsync("rb-twice");
        var port = new Port(seed.ExternalLineIds);
        try
        {
            var queued = Assert.Single((await StartAsync(seed, Approve)).Queued);
            await RunJobAsync(seed, port, queued.JobId);
            // The item is opened again as if the worker had died after the send, before it closed the item.
            await using (var db = fixture.CreateContext())
                await db.Set<BackgroundRunItem>().Where(x => x.Id == queued.ItemId).ExecuteUpdateAsync(x => x.SetProperty(i => i.Status, BackgroundRunItemStatuses.Running).SetProperty(i => i.CompletedAt, (DateTimeOffset?)null));
            Assert.Equal(JobExecutionResult.Success(), await RunJobAsync(seed, port, queued.JobId));
            Assert.Single(port.Commands);
            await using var verify = fixture.CreateContext();
            Assert.Equal(BackgroundRunItemStatuses.Succeeded, (await verify.Set<BackgroundRunItem>().AsNoTracking().SingleAsync(x => x.Id == queued.ItemId)).Status);
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // Z2: a request the local quota held back never left: it goes again, under the next attempt's key.
    [PostgreSqlFact]
    public async Task A_send_held_back_by_the_local_quota_goes_again_under_a_new_key()
    {
        var seed = await SeedAsync("rb-quota");
        var port = new Port(seed.ExternalLineIds);
        port.Refusals.Enqueue(new(AdapterErrorClass.RateLimit, "LOCAL_QUOTA_WAIT", "Trendyol istek kotası dolu olduğu için istek gönderilmedi.", 429, TimeSpan.FromSeconds(15), null));
        try
        {
            var queued = Assert.Single((await StartAsync(seed, Approve)).Queued);
            var first = await RunJobAsync(seed, port, queued.JobId);
            Assert.True(first.Continues);
            await using (var db = fixture.CreateContext())
            {
                var waiting = await db.Set<BackgroundRunItem>().AsNoTracking().SingleAsync(x => x.Id == queued.ItemId);
                Assert.Equal((1, BackgroundRunItemStatuses.Queued), (waiting.Attempt, waiting.Status));
            }
            Assert.Equal(JobExecutionResult.Success(), await RunJobAsync(seed, port, queued.JobId));
            Assert.Equal([ReturnBulkActionPolicy.DecisionKey(queued.ItemId, 0), ReturnBulkActionPolicy.DecisionKey(queued.ItemId, 1)], port.Keys);
            await using var verify = fixture.CreateContext();
            Assert.Equal(BackgroundRunItemStatuses.Succeeded, (await verify.Set<BackgroundRunItem>().AsNoTracking().SingleAsync(x => x.Id == queued.ItemId)).Status);
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // Z2: an effect check that inferred "not applied" is never taken as "not sent".
    [PostgreSqlFact]
    public async Task A_decision_an_effect_check_found_not_applied_is_not_sent_again()
    {
        var seed = await SeedAsync("rb-notap");
        var port = new Port(seed.ExternalLineIds);
        try
        {
            var queued = Assert.Single((await StartAsync(seed, Approve)).Queued);
            await using (var db = fixture.CreateContext())
            {
                db.ReturnDecisions.Add(new ReturnDecision
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = seed.TenantId,
                    ClaimId = seed.ClaimId,
                    Action = "APPROVE",
                    IdempotencyKey = ReturnBulkActionPolicy.DecisionKey(queued.ItemId, 0),
                    Status = "FAILED",
                    ErrorCode = "EXTERNAL_EFFECT_NOT_APPLIED",
                    ActorUserId = Guid.NewGuid(),
                    CreatedAt = DateTimeOffset.UtcNow,
                    CompletedAt = DateTimeOffset.UtcNow
                });
                await db.SaveChangesAsync();
            }
            Assert.Equal(JobExecutionResult.Success(), await RunJobAsync(seed, port, queued.JobId));
            Assert.Empty(port.Commands);
            await using var verify = fixture.CreateContext();
            var item = await verify.Set<BackgroundRunItem>().AsNoTracking().SingleAsync(x => x.Id == queued.ItemId);
            Assert.Equal((BackgroundRunItemStatuses.Failed, "EXTERNAL_EFFECT_NOT_APPLIED"), (item.Status, item.ErrorCode));
            Assert.Equal(PanelNotificationSeverities.Error, (await verify.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId)).Severity);
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // Z3: a claim read that only moved the version is no change; a line the marketplace settled meanwhile is.
    [PostgreSqlFact]
    public async Task A_claim_that_changed_after_the_review_is_not_sent_but_a_moved_version_alone_is()
    {
        var moved = await SeedAsync("rb-moved");
        var changed = await SeedAsync("rb-changed");
        var movedPort = new Port(moved.ExternalLineIds);
        var changedPort = new Port(changed.ExternalLineIds);
        try
        {
            var movedItem = Assert.Single((await StartAsync(moved, Approve)).Queued);
            var changedItem = Assert.Single((await StartAsync(changed, Approve)).Queued);
            await using (var db = fixture.CreateContext())
            {
                await db.ReturnClaims.Where(x => x.Id == moved.ClaimId).ExecuteUpdateAsync(x => x.SetProperty(c => c.Version, c => c.Version + 1));
                await db.ReturnLines.Where(x => x.Id == changed.LineIds[2]).ExecuteUpdateAsync(x => x.SetProperty(l => l.RawStatus, "Accepted"));
            }
            await RunJobAsync(moved, movedPort, movedItem.JobId);
            await RunJobAsync(changed, changedPort, changedItem.JobId);
            Assert.Single(movedPort.Commands);
            Assert.Empty(changedPort.Commands);
            await using var verify = fixture.CreateContext();
            var refused = await verify.Set<BackgroundRunItem>().AsNoTracking().SingleAsync(x => x.Id == changedItem.ItemId);
            Assert.Equal((BackgroundRunItemStatuses.Failed, ReturnBulkActionPolicy.ChangedSinceReviewCode), (refused.Status, refused.ErrorCode));
            Assert.False(await verify.ReturnDecisions.AnyAsync(x => x.TenantId == changed.TenantId));
        }
        finally
        {
            await CleanupAsync(moved.TenantId);
            await CleanupAsync(changed.TenantId);
        }
    }

    // Z9: the open-subject index refuses the second bulk decision of a return without aborting the request's transaction.
    [PostgreSqlFact]
    public async Task A_return_already_in_a_running_bulk_decision_is_refused_by_the_next_one()
    {
        var seed = await SeedAsync("rb-dup");
        try
        {
            Assert.Single((await StartAsync(seed, Approve)).Queued);
            var second = await StartAsync(seed, Approve);
            Assert.Null(second.RunId);
            Assert.Empty(second.Queued);
            Assert.Equal("RETURN_BULK_IN_PROGRESS", Assert.Single(second.Refused).Code);
            await using var verify = fixture.CreateContext();
            Assert.Equal(1, await verify.Set<BackgroundRun>().CountAsync(x => x.TenantId == seed.TenantId));
            Assert.Equal(1, await verify.IntegrationJobs.CountAsync(x => x.TenantId == seed.TenantId && x.JobType == MarketplaceJobTypes.ReturnBulkAction));

            await using var db = fixture.CreateContext();
            var stale = await new ReturnBulkActionService(db, TimeProvider.System).StartAsync(seed.TenantId, Guid.NewGuid(),
                new("APPROVE", [new(seed.ClaimId, 99, "#rb-dup", Approve)]), "rb-dup", CancellationToken.None);
            Assert.Equal("CONCURRENCY_CONFLICT", Assert.Single(stale.Value!.Refused).Code);
            var tooMany = await new ReturnBulkActionService(db, TimeProvider.System).StartAsync(seed.TenantId, Guid.NewGuid(),
                new("APPROVE", [.. Enumerable.Range(0, 51).Select(_ => new ReturnBulkActionItem(Guid.NewGuid(), 1, "#x", Approve))]), "rb-dup", CancellationToken.None);
            Assert.Equal(422, tooMany.Error!.Status);
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // Z8: a job cancelled before it sent anything closes its item as not sent, and the run ends with exactly one notice.
    [PostgreSqlFact]
    public async Task The_sweep_closes_the_item_of_a_cancelled_job_and_ends_the_run_once()
    {
        var seed = await SeedAsync("rb-sweep");
        try
        {
            var started = await StartAsync(seed, Approve);
            var queued = Assert.Single(started.Queued);
            await using (var db = fixture.CreateContext())
                await db.IntegrationJobs.Where(x => x.Id == queued.JobId).ExecuteUpdateAsync(x => x.SetProperty(j => j.Status, JobStatus.Cancelled));
            await using (var db = fixture.CreateStrictContext())
                await BackgroundRunSweep.SweepAsync(db, TimeProvider.System, CancellationToken.None);
            await using (var db = fixture.CreateStrictContext())
                await BackgroundRunSweep.SweepAsync(db, TimeProvider.System, CancellationToken.None);
            await using var verify = fixture.CreateContext();
            var item = await verify.Set<BackgroundRunItem>().AsNoTracking().SingleAsync(x => x.Id == queued.ItemId);
            Assert.Equal((BackgroundRunItemStatuses.Failed, "JOB_CANCELLED"), (item.Status, item.ErrorCode));
            Assert.Equal(BackgroundRunStatuses.Completed, (await verify.Set<BackgroundRun>().AsNoTracking().SingleAsync(x => x.Id == started.RunId)).Status);
            var notice = await verify.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId);
            Assert.Equal(("Toplu İade Kabulü Tamamlanamadı", "1 iade onaylanamadı: #rb-sweep (İşlem durduruldu; karar gönderilmedi)."), (notice.Title, notice.Message));
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // Z5: while the bulk job runs (it may wait for the quota before its request leaves), the effect sweep does not verify
    // its record; once the job no longer runs, it does.
    [PostgreSqlFact]
    public async Task The_effect_sweep_leaves_the_record_of_a_running_bulk_job_alone()
    {
        var seed = await SeedAsync("rb-z5");
        try
        {
            var queued = Assert.Single((await StartAsync(seed, Approve)).Queued);
            var old = DateTimeOffset.UtcNow.AddMinutes(-10);
            await using (var db = fixture.CreateContext())
            {
                db.ExternalEffectRecords.Add(new ExternalEffectRecord
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = seed.TenantId,
                    EffectType = "TRENDYOL_INSTANT_RETURN_ACTION",
                    IdempotencyKey = ReturnBulkActionPolicy.DecisionKey(queued.ItemId, 0),
                    CreatedAt = old,
                    SentAt = old,
                    ConnectionId = seed.ConnectionId,
                    TargetId = seed.ClaimId,
                    Action = "RETURN_APPROVE"
                });
                await db.SaveChangesAsync();
                await db.IntegrationJobs.Where(x => x.Id == queued.JobId).ExecuteUpdateAsync(x => x.SetProperty(j => j.Status, JobStatus.Leased));
            }
            await using (var db = fixture.CreateContext())
            {
                await new ExternalEffectSweep(db, TimeProvider.System).SweepAsync(CancellationToken.None);
                Assert.False(await db.IntegrationJobs.AnyAsync(x => x.TenantId == seed.TenantId && x.JobType == MarketplaceJobTypes.ExternalEffectReconcile));
                await db.IntegrationJobs.Where(x => x.Id == queued.JobId).ExecuteUpdateAsync(x => x.SetProperty(j => j.Status, JobStatus.RetryScheduled));
            }
            await using (var db = fixture.CreateContext())
            {
                await new ExternalEffectSweep(db, TimeProvider.System).SweepAsync(CancellationToken.None);
                Assert.True(await db.IntegrationJobs.AnyAsync(x => x.TenantId == seed.TenantId && x.JobType == MarketplaceJobTypes.ExternalEffectReconcile));
            }
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // Z1/Z3: an outcome still being checked after 30 minutes ends the run as unknown; when the effect check settles it later,
    // the sweep tells the new outcome in the same notice (no second one).
    [PostgreSqlFact]
    public async Task An_unknown_outcome_settled_later_updates_the_one_notice()
    {
        var seed = await SeedAsync("rb-unk");
        try
        {
            var started = await StartAsync(seed, Approve);
            var queued = Assert.Single(started.Queued);
            var key = ReturnBulkActionPolicy.DecisionKey(queued.ItemId, 0);
            await using (var db = fixture.CreateContext())
            {
                db.ReturnDecisions.Add(new ReturnDecision
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = seed.TenantId,
                    ClaimId = seed.ClaimId,
                    Action = "APPROVE",
                    IdempotencyKey = key,
                    Status = "MANUAL_REVIEW",
                    ErrorCode = "EXTERNAL_EFFECT_VERIFYING",
                    ActorUserId = Guid.NewGuid(),
                    CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-40)
                });
                await db.SaveChangesAsync();
            }
            var port = new Port(seed.ExternalLineIds);
            Assert.Equal(JobExecutionResult.Success(), await RunJobAsync(seed, port, queued.JobId));
            Assert.Empty(port.Commands);
            await using (var db = fixture.CreateContext())
            {
                Assert.Equal(BackgroundRunItemStatuses.Unknown, (await db.Set<BackgroundRunItem>().AsNoTracking().SingleAsync(x => x.Id == queued.ItemId)).Status);
                var first = await db.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId);
                Assert.Equal((PanelNotificationSeverities.Warning, "1 iadenin sonucu doğrulanıyor."), (first.Severity, first.Message));
                await db.ReturnDecisions.Where(x => x.IdempotencyKey == key).ExecuteUpdateAsync(x => x.SetProperty(d => d.Status, "SUCCEEDED").SetProperty(d => d.ErrorCode, (string?)null));
            }
            await using (var db = fixture.CreateStrictContext())
                await BackgroundRunSweep.SweepAsync(db, TimeProvider.System, CancellationToken.None);
            await using var verify = fixture.CreateContext();
            var item = await verify.Set<BackgroundRunItem>().AsNoTracking().SingleAsync(x => x.Id == queued.ItemId);
            Assert.Equal(BackgroundRunItemStatuses.Succeeded, item.Status);
            Assert.NotNull(item.CheckedAt);
            var notice = await verify.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId);
            Assert.Equal((PanelNotificationSeverities.Success, "1 iade onaylandı."), (notice.Severity, notice.Message));
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // Z11: a job is loaded by its own tenant and the item's id; another tenant's item is never touched.
    [PostgreSqlFact]
    public async Task A_job_never_works_on_another_tenants_item()
    {
        var owner = await SeedAsync("rb-own");
        var other = await SeedAsync("rb-oth");
        var port = new Port(owner.ExternalLineIds);
        try
        {
            var queued = Assert.Single((await StartAsync(owner, Approve)).Queued);
            string payload;
            await using (var db = fixture.CreateContext())
                payload = await db.IntegrationJobs.AsNoTracking().Where(x => x.Id == queued.JobId).Select(x => x.PayloadJson).SingleAsync();
            var services = new ServiceCollection();
            services.AddScoped(_ => fixture.CreateContext());
            services.AddScoped<IMarketplaceSalesService>(provider => Sales(provider.GetRequiredService<AppDbContext>(), port));
            await using var provider = services.BuildServiceProvider();
            var outcome = await new ReturnBulkActionJobHandler(provider.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System)
                .HandleAsync(new JobRequest(other.TenantId, other.ConnectionId, MarketplaceJobTypes.ReturnBulkAction, payload, "rb-oth", queued.JobId), CancellationToken.None);
            Assert.Equal("RETURN_BULK_ITEM_GONE", outcome.Result.ErrorCode);
            Assert.Empty(port.Commands);
            await using var verify = fixture.CreateContext();
            Assert.Equal(BackgroundRunItemStatuses.Queued, (await verify.Set<BackgroundRunItem>().AsNoTracking().SingleAsync(x => x.Id == queued.ItemId)).Status);
        }
        finally
        {
            await CleanupAsync(owner.TenantId);
            await CleanupAsync(other.TenantId);
        }
    }

    // Two jobs closing the last two items at once: the run row is locked, so exactly one writes the notice.
    [PostgreSqlFact]
    public async Task Two_items_closing_at_once_end_the_run_with_one_notice()
    {
        var seed = await SeedAsync("rb-race");
        try
        {
            var run = await RunWithItemsAsync(seed, BackgroundRunStatuses.Running, DateTimeOffset.UtcNow, BackgroundRunItemStatuses.Succeeded, BackgroundRunItemStatuses.Failed);
            var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(async _ =>
            {
                await using var db = fixture.CreateContext();
                return await BackgroundRuns.TryCompleteAsync(db, seed.TenantId, run, DateTimeOffset.UtcNow, CancellationToken.None);
            }));
            Assert.Single(results, done => done);
            await using var verify = fixture.CreateContext();
            Assert.Equal(1, await verify.PanelNotifications.CountAsync(x => x.TenantId == seed.TenantId));
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // Z11: a finished run goes with its items after 30 days; a running one never, however old.
    [PostgreSqlFact]
    public async Task Retention_removes_old_finished_runs_with_their_items_and_never_a_running_one()
    {
        var seed = await SeedAsync("rb-ret");
        try
        {
            var old = DateTimeOffset.UtcNow.AddDays(-31);
            var finished = await RunWithItemsAsync(seed, BackgroundRunStatuses.Completed, old, BackgroundRunItemStatuses.Succeeded);
            var running = await RunWithItemsAsync(seed, BackgroundRunStatuses.Running, old.AddDays(-9), BackgroundRunItemStatuses.Running);
            await using (var db = fixture.CreateContext())
                await db.IntegrationJobs.Where(x => x.TenantId == seed.TenantId).ExecuteDeleteAsync();
            await using (var db = fixture.CreateStrictContext())
                await BackgroundRunSweep.SweepAsync(db, TimeProvider.System, CancellationToken.None);
            await using var verify = fixture.CreateContext();
            Assert.False(await verify.Set<BackgroundRun>().AnyAsync(x => x.Id == finished));
            Assert.False(await verify.Set<BackgroundRunItem>().AnyAsync(x => x.RunId == finished));
            Assert.True(await verify.Set<BackgroundRun>().AnyAsync(x => x.Id == running));
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // The tenant closed after the job began: its store is passive, which the instant decision refuses. The return stays open and goes after the reopening.
    [PostgreSqlFact]
    public async Task A_return_the_closing_of_the_tenant_held_back_is_not_told_as_failed()
    {
        var seed = await SeedAsync("rb-closed");
        var port = new Port(seed.ExternalLineIds);
        try
        {
            var queued = Assert.Single((await StartAsync(seed, Approve)).Queued);
            await using var db = fixture.CreateContext();
            Assert.True(await new TenantLifecycleService(db, TimeProvider.System).CloseAsync(seed.TenantId, Guid.CreateVersion7(), "test", "rb-closed", CancellationToken.None));
            await Assert.ThrowsAsync<TenantClosedException>(() => RunJobAsync(seed, port, queued.JobId));
            Assert.Empty(port.Commands);
            Assert.True(BackgroundRunItemStatuses.IsOpen((await db.Set<BackgroundRunItem>().AsNoTracking().SingleAsync(x => x.Id == queued.ItemId)).Status));

            await db.Tenants.Where(x => x.Id == seed.TenantId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, RecordStatus.Active));
            await db.PlatformConnections.Where(x => x.TenantId == seed.TenantId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, ConnectionStatus.Active));
            Assert.Equal(JobExecutionResult.Success(), await RunJobAsync(seed, port, queued.JobId));
            Assert.Single(port.Commands);
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // M4: a return whose claim and decisions were deleted (a reset) is told as unknown, never as "not sent".
    [PostgreSqlFact]
    public async Task A_return_deleted_before_its_job_ran_is_told_as_unknown()
    {
        var seed = await SeedAsync("rb-del");
        var port = new Port(seed.ExternalLineIds);
        try
        {
            var queued = Assert.Single((await StartAsync(seed, Approve)).Queued);
            await using (var db = fixture.CreateContext())
            {
                await db.ReturnLines.Where(x => x.TenantId == seed.TenantId).ExecuteDeleteAsync();
                await db.ReturnClaims.Where(x => x.TenantId == seed.TenantId).ExecuteDeleteAsync();
            }
            Assert.Equal(JobExecutionResult.Success(), await RunJobAsync(seed, port, queued.JobId));
            Assert.Empty(port.Commands);
            await using var verify = fixture.CreateContext();
            var item = await verify.Set<BackgroundRunItem>().AsNoTracking().SingleAsync(x => x.Id == queued.ItemId);
            Assert.Equal((BackgroundRunItemStatuses.Unknown, "RETURN_CLAIM_DELETED", "İade kaydı silindi; kararın sonucu bilinmiyor."), (item.Status, item.ErrorCode, item.Message));
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    // S-a: what the instant decision would refuse is refused before anything is queued: a Hepsiburada approval without its
    // refund or exchange choice, and an N11 rejection (the bulk window carries no return shipment).
    [PostgreSqlFact]
    public async Task What_the_instant_decision_would_refuse_is_never_queued()
    {
        var hepsiburada = await SeedAsync("rb-hbno", "HEPSIBURADA");
        var n11 = await SeedAsync("rb-n11rej", "N11");
        try
        {
            await using var db = fixture.CreateContext();
            var service = new ReturnBulkActionService(db, TimeProvider.System);
            var approval = await service.StartAsync(hepsiburada.TenantId, Guid.NewGuid(), new("APPROVE", [new(hepsiburada.ClaimId, await VersionAsync(hepsiburada.ClaimId), "#hb", Approve)]), "rb", CancellationToken.None);
            Assert.Equal("FINALIZED_WITH_REQUIRED", Assert.Single(approval.Value!.Refused).Code);
            var reject = new ReturnDecisionCommand("REJECT", "R1", "Kullanılmış", []);
            var rejection = await service.StartAsync(n11.TenantId, Guid.NewGuid(), new("REJECT", [new(n11.ClaimId, await VersionAsync(n11.ClaimId), "#n11", reject)]), "rb", CancellationToken.None);
            Assert.Equal("N11_RETURN_SHIPMENT_REQUIRED", Assert.Single(rejection.Value!.Refused).Code);
            Assert.False(await db.Set<BackgroundRun>().AnyAsync(x => x.TenantId == hepsiburada.TenantId || x.TenantId == n11.TenantId));
        }
        finally
        {
            await CleanupAsync(hepsiburada.TenantId);
            await CleanupAsync(n11.TenantId);
        }
    }

    // A run of the seed's tenant with one item per status (their subjects are new ids), as the sweep and the end find them.
    private async Task<Guid> RunWithItemsAsync(Seed seed, string status, DateTimeOffset at, params string[] itemStatuses)
    {
        await using var db = fixture.CreateContext();
        var run = new BackgroundRun
        {
            Id = Guid.CreateVersion7(),
            TenantId = seed.TenantId,
            ActorUserId = Guid.NewGuid(),
            Kind = BackgroundRunKinds.ReturnBulkApprove,
            Title = "Toplu İade Kabulü",
            Status = status,
            Total = itemStatuses.Length,
            CreatedAt = at,
            CompletedAt = status == BackgroundRunStatuses.Completed ? at : null
        };
        db.Set<BackgroundRun>().Add(run);
        foreach (var (itemStatus, index) in itemStatuses.Select((value, index) => (value, index)))
            db.Set<BackgroundRunItem>().Add(new BackgroundRunItem
            {
                Id = Guid.CreateVersion7(),
                TenantId = seed.TenantId,
                RunId = run.Id,
                SubjectType = ReturnBulkActionPolicy.SubjectType,
                SubjectId = Guid.NewGuid(),
                Label = $"#{index}",
                CommandJson = "{}",
                SnapshotJson = "{}",
                Status = itemStatus,
                CreatedAt = at,
                CompletedAt = BackgroundRunItemStatuses.IsOpen(itemStatus) ? null : at
            });
        await db.SaveChangesAsync();
        return run.Id;
    }

    private async Task<ReturnBulkActionResult> StartAsync(Seed seed, ReturnDecisionCommand command)
    {
        await using var db = fixture.CreateContext();
        var answer = await new ReturnBulkActionService(db, TimeProvider.System).StartAsync(seed.TenantId, Guid.NewGuid(),
            new(command.Action, [new(seed.ClaimId, await VersionAsync(seed.ClaimId), $"#{seed.Code}", command)]), seed.Code, CancellationToken.None);
        Assert.Null(answer.Error);
        return answer.Value!;
    }

    // The job as the worker runs it: the handler with scopes of its own over the test database and the given port.
    private async Task<JobExecutionResult> RunJobAsync(Seed seed, IReturnPort port, Guid jobId)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => fixture.CreateContext());
        services.AddScoped<IMarketplaceSalesService>(provider => Sales(provider.GetRequiredService<AppDbContext>(), port));
        await using var provider = services.BuildServiceProvider();
        string payload;
        await using (var db = fixture.CreateContext())
            payload = await db.IntegrationJobs.AsNoTracking().Where(x => x.Id == jobId).Select(x => x.PayloadJson).SingleAsync();
        var outcome = await new ReturnBulkActionJobHandler(provider.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System)
            .HandleAsync(new JobRequest(seed.TenantId, seed.ConnectionId, MarketplaceJobTypes.ReturnBulkAction, payload, seed.Code, jobId), CancellationToken.None);
        return outcome.Result;
    }

    private static IConfiguration WritesOnConfiguration() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build();

    private sealed record Seed(string Code, Guid TenantId, Guid ConnectionId, Guid ClaimId, Guid[] LineIds, string[] ExternalLineIds, Guid[] InventoryItemIds);

    private MarketplaceSalesService Sales(AppDbContext db, IReturnPort port) =>
        new(db, new CursorCodec(new EphemeralDataProtectionProvider(), fixture.TimeProvider), WritesOnConfiguration(), null!, null!, port, null!, TimeProvider.System);

    private async Task<long> VersionAsync(Guid claimId)
    {
        await using var db = fixture.CreateContext();
        return await db.ReturnClaims.AsNoTracking().Where(x => x.Id == claimId).Select(x => x.Version).SingleAsync();
    }

    private static async Task<decimal[]> OnHandAsync(AppDbContext db, Seed seed)
    {
        var items = await db.InventoryItems.AsNoTracking().Where(x => x.TenantId == seed.TenantId).ToDictionaryAsync(x => x.Id, x => x.OnHand);
        return seed.InventoryItemIds.Select(id => items[id]).ToArray();
    }

    // A Trendyol test store's claim with three waiting lines, each mapped to its own stock row.
    private async Task<Seed> SeedAsync(string code, string platform = "TRENDYOL", string? customerRequest = null)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}"[..20], DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platform, Environment = "STAGE", DisplayName = code, ExternalStoreId = $"s-{Guid.NewGuid():N}"[..12], Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{\"ExternalWritesEnabled\":true}" };
        var order = new Order { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalOrderId = $"{code}-order", OrderNumber = $"{code}-order", Currency = "TRY", GrossAmount = 300m, NetAmount = 300m, OrderedAt = now.AddDays(-5), LastRemoteModifiedAt = now.AddDays(-5), CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "DELIVERED", CreatedAt = now, UpdatedAt = now, Version = 1 }.Derived();
        var claim = new ReturnClaim { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, OrderId = order.Id, ExternalClaimId = "RB-CLAIM", Status = ReturnClaimStatus.ActionRequired, RawStatus = "WaitingInAction", CustomerRequest = customerRequest, LastRemoteModifiedAt = now.AddDays(-1), CreatedAt = now, UpdatedAt = now, Version = 1 };
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "İade ürünü", Description = "", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        var variants = new List<ProductVariant>(); var orderLines = new List<OrderLine>(); var returnLines = new List<ReturnLine>(); var items = new List<InventoryItem>();
        for (var index = 1; index <= 3; index++)
        {
            var sku = $"{code}-SKU-{index}".ToUpperInvariant();
            var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, SortOrder = index, Sku = sku, SkuNormalized = sku, OptionSignature = $"Beden={index}", CreatedAt = now, UpdatedAt = now, Version = 1 };
            var orderLine = new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = order.Id, VariantId = variant.Id, ExternalLineId = $"OL-{index}", Sku = sku, TitleSnapshot = $"Ürün {index}", OrderedQuantity = 2m, UnitPrice = 50m, VatRate = 20m, RawStatus = "Delivered" };
            variants.Add(variant); orderLines.Add(orderLine);
            returnLines.Add(new ReturnLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ClaimId = claim.Id, OrderLineId = orderLine.Id, ExternalLineId = $"CI-{index}", Quantity = 2m, RawStatus = "WaitingInAction" });
            items.Add(new InventoryItem { Id = Guid.CreateVersion7(), TenantId = tenant.Id, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 0m, Available = 0m });
        }
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = MarketplaceExternalWritePolicies.Return, IntervalSeconds = 0, Enabled = true, Version = 1 });
        db.Orders.Add(order);
        db.Products.Add(product);
        db.ProductVariants.AddRange(variants);
        db.OrderLines.AddRange(orderLines);
        db.InventoryItems.AddRange(items);
        db.ReturnClaims.Add(claim);
        db.ReturnLines.AddRange(returnLines);
        await db.SaveChangesAsync();
        return new(code, tenant.Id, connection.Id, claim.Id, returnLines.Select(x => x.Id).ToArray(), returnLines.Select(x => x.ExternalLineId).ToArray(), items.Select(x => x.Id).ToArray());
    }

    private async Task CleanupAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.Set<BackgroundRunItem>().Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Set<BackgroundRun>().Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PanelNotifications.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.JobAttempts.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.AuditLogs.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.StockLedgerEntries.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnStockDispositions.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnEvidence.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnDecisions.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ExternalEffectRecords.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OperationalIssues.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnClaims.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.InventoryItems.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OrderLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ProductVariants.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Products.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Orders.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ConnectionSyncPolicies.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(row => row.Id == tenantId).ExecuteDeleteAsync();
    }

    // Trendyol as the decision sees it (each claim item has its own status), with the refusals it answers first.
    private sealed class Port(IReadOnlyList<string> externalLineIds) : IReturnPort
    {
        private readonly Dictionary<string, string> statuses = externalLineIds.ToDictionary(id => id, _ => "WaitingInAction", StringComparer.Ordinal);
        public List<ReturnActionCommand> Commands { get; } = [];
        public List<string> Keys { get; } = [];
        public Queue<AdapterError> Refusals { get; } = new();

        public Task<AdapterResult<ReturnActionResult>> ExecuteAsync(AdapterContext context, ReturnActionCommand command, CancellationToken cancellationToken)
        {
            Keys.Add(context.IdempotencyKey);
            if (Refusals.TryDequeue(out var refusal)) return Task.FromResult(AdapterResult<ReturnActionResult>.Failure(refusal));
            Commands.Add(command);
            foreach (var lineId in command.ExternalLineItemIds) statuses[lineId] = command.Action == "APPROVE" ? "Accepted" : "Rejected";
            return Task.FromResult(AdapterResult<ReturnActionResult>.Success(new(command.ExternalClaimId, statuses[command.ExternalLineItemIds[0]], $"op-{Commands.Count}")));
        }

        public Task<AdapterResult<RemoteReturnClaim>> GetAsync(AdapterContext context, string externalReturnId, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<RemoteReturnClaim>.Success(new("RB-CLAIM", "rb-order", statuses[externalLineIds[0]], null, null, null, DateTimeOffset.UtcNow,
                externalLineIds.Select(id => new RemoteReturnLine(id, id.Replace("CI-", "OL-", StringComparison.Ordinal), 2m, RawStatus: statuses[id])).ToList(), "{}")));

        public Task<AdapterResult<IReadOnlyList<ReturnIssueReason>>> IssueReasonsAsync(AdapterContext context, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<IReadOnlyList<ReturnIssueReason>>.Success([new("R1", "Kullanılmış ürün", false)]));

        public Task<AdapterResult<AdapterPageResult<RemoteReturnClaim>>> PollAsync(AdapterContext context, ReturnPollWindow window, AdapterPageRequest page, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

}
