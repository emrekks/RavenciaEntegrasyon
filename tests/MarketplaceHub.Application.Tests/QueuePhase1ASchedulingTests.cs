using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Queue phase 1A (27 Nov 2026): when the scheduler creates jobs. Item 1: a connection's daily reference lists one after the
// other, one tenant read at a time. Item 2: each connection's daily reference read at its own stable slot; the background
// reads due at a worker start spread over a few minutes, order reads and invoice jobs at once. Item 3: no new background
// poll while the connection's marketplace is failing, queued at once after. Item 4: one bell alert per connection, job
// type, error code and day. Each behaviour has its switch; the switches off give the earlier behaviour.
public sealed class QueuePhase1ASchedulingTests
{
    private static readonly Guid A = Guid.Parse("0193a6e0-0000-7000-8000-0000000f1a01");
    private static readonly Guid B = Guid.Parse("0193a6e0-0000-7000-8000-0000000f1a02");

    [Fact]
    public void A_connection_keeps_its_reference_slot_on_every_day_and_process()
    {
        var window = ReferenceReadSchedulePolicy.DefaultWindowLength;
        var start = ReferenceReadSchedulePolicy.DefaultWindowStart;
        var offset = ReferenceReadSchedulePolicy.Offset(A, window);
        Assert.Equal(offset, ReferenceReadSchedulePolicy.Offset(A, window));
        Assert.InRange(offset, TimeSpan.Zero, window - TimeSpan.FromSeconds(1));
        Assert.NotEqual(offset, ReferenceReadSchedulePolicy.Offset(B, window));

        // The same slot whenever it is asked during the day, a day apart on the next day, inside 06:00-10:00 Istanbul.
        var day = new DateTimeOffset(2026, 11, 28, 0, 0, 0, TurkeyClock.Offset);
        var slot = day + start + offset;
        Assert.Equal(slot.ToUniversalTime(), ReferenceReadSchedulePolicy.LatestSlot(slot, A, start, window));
        Assert.Equal(slot.ToUniversalTime(), ReferenceReadSchedulePolicy.LatestSlot(day.AddHours(23), A, start, window));
        Assert.Equal(slot.AddDays(-1).ToUniversalTime(), ReferenceReadSchedulePolicy.LatestSlot(slot.AddSeconds(-1), A, start, window));
        Assert.Equal(slot.AddDays(1).ToUniversalTime(), ReferenceReadSchedulePolicy.LatestSlot(slot.AddDays(1).AddMinutes(5), A, start, window));
        var local = slot.ToOffset(TurkeyClock.Offset).TimeOfDay;
        Assert.InRange(local, TimeSpan.FromHours(6), TimeSpan.FromHours(10));

        // Due once per slot; yesterday's read (a few minutes after yesterday's slot) is stale at today's slot.
        Assert.True(ReferenceReadSchedulePolicy.IsDue(null, slot, 86_400, slot));
        Assert.True(ReferenceReadSchedulePolicy.IsDue(slot.AddDays(-1).AddMinutes(1), slot, 86_400, slot.AddSeconds(1)));
        Assert.False(ReferenceReadSchedulePolicy.IsDue(slot.AddSeconds(1), slot, 86_400, slot.AddMinutes(1)));
        var fetched = new Dictionary<string, DateTimeOffset> { ["CATEGORIES"] = slot.AddDays(-1).AddMinutes(3), ["BRANDS"] = slot.AddHours(-2) };
        Assert.Equal(["CATEGORIES"], ReferenceReadSchedulePolicy.StaleResources(["CATEGORIES", "BRANDS"], fetched, slot, 86_400));
        // Scan 4 Dec 2026 (B9): the brand list is read at one slot a week, the category tree at every slot.
        var weekOld = new Dictionary<string, DateTimeOffset> { ["CATEGORIES"] = slot.AddDays(-1).AddMinutes(3), ["BRANDS"] = slot.AddDays(-6).AddMinutes(3) };
        Assert.Equal(["CATEGORIES"], ReferenceReadSchedulePolicy.StaleResources(["CATEGORIES", "BRANDS"], weekOld, slot, 86_400));
        weekOld["BRANDS"] = slot.AddDays(-7).AddMinutes(3);
        Assert.Equal(["CATEGORIES", "BRANDS"], ReferenceReadSchedulePolicy.StaleResources(["CATEGORIES", "BRANDS"], weekOld, slot, 86_400));
        Assert.Equal(604_800, ReferenceReadSchedulePolicy.ListIntervalSeconds("BRANDS", 86_400));
        Assert.Equal(86_400, ReferenceReadSchedulePolicy.ListIntervalSeconds("CATEGORIES", 86_400));
        Assert.Equal(1_209_600, ReferenceReadSchedulePolicy.ListIntervalSeconds("BRANDS", 1_209_600));
        Assert.Equal(ReferenceReadSchedulePolicy.Bucket(slot) + 1, ReferenceReadSchedulePolicy.Bucket(slot.AddDays(1)));
    }

    [Fact]
    public void The_startup_spread_leaves_order_reads_invoice_jobs_and_writes_at_once()
    {
        const int ceiling = 2;
        bool Spreads(string jobType) => StartupSpreadPolicy.Spreads(jobType, JobPriorityPolicy.For(jobType, userInitiated: false), ceiling,
            JobTypeRegistry.IsOrderReadSync(jobType), JobTypeRegistry.WritingJobTypes.Contains(jobType));
        foreach (var urgent in new[]
                 {
                     MarketplaceJobTypes.OrderSync, MarketplaceJobTypes.PttAvmOrderSync, MarketplaceJobTypes.HepsiburadaOrderRecoverySync, MarketplaceJobTypes.PazaramaOrderStatusSync,
                     MarketplaceJobTypes.OrderReconciliation, MarketplaceJobTypes.OrderInvoiceReconciliation, MarketplaceJobTypes.WebhookIngest, MarketplaceJobTypes.ReturnSync,
                     InvoicingJobTypes.InvoiceDueScan, InvoicingJobTypes.InvoiceSubmit, MarketplaceJobTypes.StockReconciliation, MarketplaceJobTypes.PriceInventorySync, MarketplaceJobTypes.ProductUpdate
                 })
            Assert.False(Spreads(urgent), urgent);
        foreach (var background in new[] { MarketplaceJobTypes.QuestionSync, MarketplaceJobTypes.ReferenceSync, MarketplaceJobTypes.PazaramaReferenceSync, MarketplaceJobTypes.TrendyolFinanceSync, MarketplaceJobTypes.ReturnReconciliation, MarketplaceJobTypes.ListingVerify })
            Assert.True(Spreads(background), background);
        var delay = StartupSpreadPolicy.Delay(A, MarketplaceJobTypes.QuestionSync, 180);
        Assert.Equal(delay, StartupSpreadPolicy.Delay(A, MarketplaceJobTypes.QuestionSync, 180));
        Assert.InRange(delay, TimeSpan.Zero, TimeSpan.FromSeconds(179));
    }

    [Fact]
    public void A_failing_marketplace_is_told_by_its_error_code()
    {
        foreach (var failing in new[] { "PTTAVM_NETWORK_ERROR", "PAZARAMA_TIMEOUT", "REMOTE_SERVER_ERROR", "HEPSIBURADA_REMOTE_ERROR", "TRENDYOL_GATEWAY_BLOCKED" })
            Assert.True(FailingConnectionPollPolicy.IsMarketplaceOutage(failing), failing);
        // A quota refusal is not an outage: it holds its own lock group only.
        Assert.False(FailingConnectionPollPolicy.IsMarketplaceOutage("N11_RATE_LIMITED"));
        Assert.True(FailingConnectionPollPolicy.IsQuotaRefusal("N11_RATE_LIMITED"));
        foreach (var notFailing in new[] { null, "HEPSIBURADA_PRODUCT_APPROVAL_PENDING", "PRODUCT_BATCH_PENDING", "PTTAVM_LOCAL_QUOTA_WAIT", "PAZARAMA_TOKEN_INVALID" })
            Assert.False(FailingConnectionPollPolicy.IsMarketplaceOutage(notFailing) || FailingConnectionPollPolicy.IsQuotaRefusal(notFailing), notFailing ?? "null");
        Assert.False(FailingConnectionPollPolicy.Holds(isOrderRead: true, isWrite: false));
        Assert.False(FailingConnectionPollPolicy.Holds(isOrderRead: false, isWrite: true));
        Assert.True(FailingConnectionPollPolicy.Holds(isOrderRead: false, isWrite: false));
    }

    [Fact]
    public void A_job_alert_is_one_per_connection_job_type_error_code_and_day()
    {
        var at = new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);
        var key = JobFailureAlertPolicy.ClientKey(A, MarketplaceJobTypes.ReturnSync, "PTTAVM_NETWORK_ERROR", at);
        Assert.StartsWith(JobFailureAlertPolicy.KeyPrefix, key);
        Assert.True(key.Length <= PanelNotificationPolicy.MaximumClientKeyLength);
        Assert.True(PanelNotificationPolicy.IsServerKey(key));
        Assert.Equal(key, JobFailureAlertPolicy.ClientKey(A, MarketplaceJobTypes.ReturnSync, "PTTAVM_NETWORK_ERROR", at.AddHours(8)));
        // 20:59 UTC is 23:59 in Istanbul; 21:00 UTC is the next Istanbul day.
        Assert.NotEqual(key, JobFailureAlertPolicy.ClientKey(A, MarketplaceJobTypes.ReturnSync, "PTTAVM_NETWORK_ERROR", at.AddHours(11)));
        Assert.NotEqual(key, JobFailureAlertPolicy.ClientKey(A, MarketplaceJobTypes.ReturnSync, "PTTAVM_TIMEOUT", at));
        Assert.NotEqual(key, JobFailureAlertPolicy.ClientKey(B, MarketplaceJobTypes.ReturnSync, "PTTAVM_NETWORK_ERROR", at));
        Assert.NotEqual(key, JobFailureAlertPolicy.ClientKey(A, MarketplaceJobTypes.PttAvmOrderSync, "PTTAVM_NETWORK_ERROR", at));
        // The key as it is stored: a release must not ring again for what rang already.
        Assert.Equal("job-alert:20261127:99ba940311928e4e", JobFailureAlertPolicy.ClientKey(new Guid("11111111-1111-1111-1111-111111111111"), MarketplaceJobTypes.PttAvmOrderSync, "PTTAVM_TIMEOUT", at));
        var message = JobFailureAlertPolicy.Message(JobFailureAlertPolicy.Kind.Dead, MarketplaceJobTypes.ReturnSync, "Pazaryeri · yanıt vermedi");
        Assert.Equal("İade Çekimi işi denemeleri bittiği için durdu. Neden: Pazaryeri, yanıt vermedi", message);
        Assert.DoesNotContain(" · ", message);
        Assert.Equal("Kategori ve Marka Listeleri", JobFailureAlertPolicy.JobName(MarketplaceJobTypes.PazaramaReferenceSync));
        Assert.Equal("Sipariş Geçmişi Taraması", JobFailureAlertPolicy.JobName(MarketplaceJobTypes.PttAvmOrderRecoverySync));
    }

    [Fact]
    public void Every_switch_is_on_by_default_and_each_can_be_turned_off()
    {
        var defaults = SchedulerTimingSettings.From(new ConfigurationBuilder().Build());
        Assert.True(defaults.ReferenceOneAtATime && defaults.ReferenceSpread && defaults.StartupSpread && defaults.HoldPollsWhileFailing);
        Assert.Equal(TimeSpan.FromHours(6), defaults.ReferenceWindowStart);
        Assert.Equal(TimeSpan.FromHours(4), defaults.ReferenceWindowLength);
        Assert.Equal(180, defaults.StartupSpreadSeconds);
        var off = SchedulerTimingSettings.From(QueuePhase1ASchedulingPostgreSqlTests.SwitchesOff());
        Assert.False(off.ReferenceOneAtATime || off.ReferenceSpread || off.StartupSpread || off.HoldPollsWhileFailing);
    }
}

[Collection("postgres-integration")]
public sealed class QueuePhase1ASchedulingPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Base = new(2026, 11, 16, 12, 0, 0, TimeSpan.Zero);
    private static readonly string[] ReferenceTypes = [MarketplaceJobTypes.ReferenceSync, MarketplaceJobTypes.PazaramaReferenceSync, MarketplaceJobTypes.PttAvmReferenceSync, MarketplaceJobTypes.HepsiburadaReferenceSync, MarketplaceJobTypes.N11ReferenceSync];

    // The four phase 1A switches off: the scheduler as it was before (the snapshot test pins that behaviour with these).
    internal static IConfiguration SwitchesOff() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Worker:ReferenceReads:OneAtATime"] = "false",
        ["Worker:ReferenceReads:Spread"] = "false",
        ["Worker:StartupSpread:Enabled"] = "false",
        ["Worker:HoldPollsWhileFailing:Enabled"] = "false"
    }).Build();

    private static IConfiguration Defaults() => new ConfigurationBuilder().Build();

    [PostgreSqlFact]
    public async Task Item1_a_connections_reference_lists_are_queued_one_after_the_other()
    {
        Assert.NotNull(fixture);
        await using var db = fixture.CreateStrictContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenantId, ids) = await SeedAsync(db, ("TRENDYOL", Guid.CreateVersion7()));
        // Another workspace reads its lists every three days (its package), this one every day.
        await HostMarker.SetAsync(db, tenantId);
        var connection = ids[0];
        var now = ReferenceReadSchedulePolicy.LatestSlot(Base, connection, ReferenceReadSchedulePolicy.DefaultWindowStart, ReferenceReadSchedulePolicy.DefaultWindowLength).AddMinutes(1);

        await Pass(db, now);
        var first = await ReferenceJobsAsync(db, tenantId);
        // Before the fix: the category tree and the brand list in the same second, the second waiting for the first.
        Assert.Single(first);
        Assert.DoesNotContain(":brands:", first[0].JobDedupKey);

        await Pass(db, now.AddSeconds(10));
        Assert.Single(await ReferenceJobsAsync(db, tenantId));

        await FinishAsync(db, first[0].Id, connection, tenantId, "CATEGORIES", now.AddSeconds(15));
        await Pass(db, now.AddSeconds(20));
        var second = await ReferenceJobsAsync(db, tenantId);
        Assert.Equal(2, second.Count);
        Assert.Contains(second, job => job.JobDedupKey.Contains(":brands:", StringComparison.Ordinal) && job.Status == JobStatus.Pending);

        await FinishAsync(db, second.Single(job => job.Status == JobStatus.Pending).Id, connection, tenantId, "BRANDS", now.AddSeconds(25));
        await Pass(db, now.AddSeconds(30));
        Assert.Equal(2, (await ReferenceJobsAsync(db, tenantId)).Count);
        var stamped = await db.ConnectionSyncPolicies.AsNoTracking().SingleAsync(x => x.ConnectionId == connection && x.ResourceType == "REFERENCE_DATA");
        // Marked as scheduled when the last list (the brand list) was queued; nothing more for this slot.
        Assert.Equal(now.AddSeconds(20), stamped.LastScheduledAt);

        // The next day: nothing before the connection's slot, the category tree again right after it.
        await Pass(db, now.AddDays(1).AddMinutes(-2));
        Assert.Equal(2, (await ReferenceJobsAsync(db, tenantId)).Count);
        await Pass(db, now.AddDays(1));
        var nextDay = await ReferenceJobsAsync(db, tenantId);
        Assert.Equal(3, nextDay.Count);
        Assert.Single(nextDay, job => job.Status == JobStatus.Pending && !job.JobDedupKey.Contains(":brands:", StringComparison.Ordinal));
        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task Item1_a_tenant_runs_one_scheduled_reference_read_at_a_time_and_the_switch_restores_the_old_pass()
    {
        Assert.NotNull(fixture);
        await using var db = fixture.CreateStrictContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenantId, _) = await SeedAsync(db, ("TRENDYOL", Guid.CreateVersion7()), ("PAZARAMA", Guid.CreateVersion7()), ("PTTAVM", Guid.CreateVersion7()));
        await Pass(db, Base);
        Assert.Single(await ReferenceJobsAsync(db, tenantId));
        await transaction.RollbackAsync();

        await using var legacy = fixture.CreateStrictContext();
        await using var legacyTransaction = await legacy.Database.BeginTransactionAsync();
        var (legacyTenant, _) = await SeedAsync(legacy, ("TRENDYOL", Guid.CreateVersion7()), ("PAZARAMA", Guid.CreateVersion7()), ("PTTAVM", Guid.CreateVersion7()));
        await Pass(legacy, Base, SwitchesOff());
        // Off: Trendyol's and Pazarama's two lists and PttAVM's tree, all in the same pass (as before).
        Assert.Equal(5, (await ReferenceJobsAsync(legacy, legacyTenant)).Count);
        await legacyTransaction.RollbackAsync();
    }

    // Another workspace's question read is short work, so its one long job does not hold it; the installation's own stays as it was.
    [PostgreSqlTheory]
    [InlineData(true, JobPriorityPolicy.Default)]
    [InlineData(false, JobPriorityPolicy.Interactive)]
    public async Task Another_workspaces_questions_are_queued_as_short_work(bool installationsOwn, int priority)
    {
        Assert.NotNull(fixture);
        await using var db = fixture.CreateStrictContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenantId, _) = await SeedAsync(db, ("TRENDYOL", Guid.CreateVersion7()));
        var (otherId, _) = await SeedAsync(db, ("TRENDYOL", Guid.CreateVersion7()));
        await HostMarker.SetAsync(db, installationsOwn ? tenantId : otherId);
        await new ScheduledJobProducer(db, new FixedClock(Base), Defaults()).EnqueueDueAsync(CancellationToken.None);
        var jobs = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenantId).ToListAsync();
        Assert.Equal(priority, jobs.Single(job => job.JobType == MarketplaceJobTypes.QuestionSync).Priority);
        Assert.All(jobs.Where(job => job.JobType != MarketplaceJobTypes.QuestionSync), job => Assert.Equal(JobPriorityPolicy.For(job.JobType, userInitiated: false), job.Priority));
        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task Item2_the_startup_pass_spreads_background_reads_and_starts_order_reads_at_once()
    {
        Assert.NotNull(fixture);
        await using var db = fixture.CreateStrictContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenantId, ids) = await SeedAsync(db, ("TRENDYOL", Guid.CreateVersion7()));
        await new ScheduledJobProducer(db, new FixedClock(Base), Defaults()).EnqueueDueAsync(atStartup: true, CancellationToken.None);
        var jobs = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenantId).ToListAsync();
        DateTimeOffset At(string jobType) => jobs.Single(x => x.JobType == jobType).AvailableAt;
        Assert.Equal(Base, At(MarketplaceJobTypes.OrderSync));
        Assert.Equal(Base, At(MarketplaceJobTypes.ReturnSync));
        Assert.Equal(Base, At(MarketplaceJobTypes.OrderInvoiceReconciliation));
        Assert.Equal(Base + StartupSpreadPolicy.Delay(ids[0], MarketplaceJobTypes.QuestionSync, 180), At(MarketplaceJobTypes.QuestionSync));
        Assert.Equal(Base + StartupSpreadPolicy.Delay(ids[0], MarketplaceJobTypes.TrendyolFinanceSync, 180), At(MarketplaceJobTypes.TrendyolFinanceSync));
        Assert.Contains(jobs, job => job.AvailableAt > Base);
        Assert.All(jobs, job => Assert.InRange(job.AvailableAt, Base, Base.AddSeconds(180)));
        await transaction.RollbackAsync();

        // A normal pass (and the startup pass with the switch off) starts everything at once.
        await using var plain = fixture.CreateStrictContext();
        await using var plainTransaction = await plain.Database.BeginTransactionAsync();
        var (plainTenant, _) = await SeedAsync(plain, ("TRENDYOL", Guid.CreateVersion7()));
        await new ScheduledJobProducer(plain, new FixedClock(Base), SwitchesOff()).EnqueueDueAsync(atStartup: true, CancellationToken.None);
        Assert.All(await plain.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == plainTenant).ToListAsync(), job => Assert.Equal(Base, job.AvailableAt));
        await plainTransaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task Item3_no_new_background_poll_while_the_marketplace_fails_and_one_at_once_after()
    {
        Assert.NotNull(fixture);
        await using var db = fixture.CreateStrictContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenantId, ids) = await SeedAsync(db, ("PTTAVM", Guid.CreateVersion7()));
        var connection = ids[0];
        await Pass(db, Base);
        // Everything of the first pass ran; the order read of a day later failed on the marketplace and waits for its retry.
        await db.IntegrationJobs.Where(x => x.TenantId == tenantId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, JobStatus.Succeeded).SetProperty(x => x.CompletedAt, Base.AddMinutes(1)));
        var failing = NewJob(tenantId, connection, MarketplaceJobTypes.PttAvmOrderSync, $"scheduled:orders:{connection:N}:failing", Base.AddDays(1));
        failing.Status = JobStatus.RetryScheduled;
        failing.AttemptCount = 2;
        failing.LastErrorCode = "PTTAVM_NETWORK_ERROR";
        failing.AvailableAt = Base.AddDays(1).AddMinutes(2);
        db.IntegrationJobs.Add(failing);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var before = await JobCountAsync(db, tenantId);

        var during = Base.AddDays(1).AddMinutes(1);
        var queuedDuring = await PassQueuedAsync(db, tenantId, during);
        Assert.NotEmpty(queuedDuring);
        // Before the fix: the return read (and the reference read) were queued on top of the retry chain.
        Assert.DoesNotContain(MarketplaceJobTypes.ReturnSync, queuedDuring);
        Assert.DoesNotContain(MarketplaceJobTypes.PttAvmReferenceSync, queuedDuring);
        // The new-order read is not doubled either (one queued per connection while it retries, the rule it had).
        Assert.DoesNotContain(MarketplaceJobTypes.PttAvmOrderSync, queuedDuring);
        Assert.All(queuedDuring, jobType => Assert.True(JobTypeRegistry.IsOrderReadSync(jobType), jobType));

        // The retry got through: the next pass queues the held return read at once.
        await db.IntegrationJobs.Where(x => x.Id == failing.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, JobStatus.Succeeded).SetProperty(x => x.CompletedAt, during.AddSeconds(5)));
        var queuedAfter = await PassQueuedAsync(db, tenantId, during.AddSeconds(10));
        Assert.Contains(MarketplaceJobTypes.ReturnSync, queuedAfter);
        Assert.True(await JobCountAsync(db, tenantId) > before);
        await transaction.RollbackAsync();

        // Off: the return read is queued during the retries, as before.
        await using var legacy = fixture.CreateStrictContext();
        await using var legacyTransaction = await legacy.Database.BeginTransactionAsync();
        var (legacyTenant, legacyIds) = await SeedAsync(legacy, ("PTTAVM", Guid.CreateVersion7()));
        await Pass(legacy, Base, SwitchesOff());
        await legacy.IntegrationJobs.Where(x => x.TenantId == legacyTenant).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, JobStatus.Succeeded).SetProperty(x => x.CompletedAt, Base.AddMinutes(1)));
        var legacyFailing = NewJob(legacyTenant, legacyIds[0], MarketplaceJobTypes.PttAvmOrderSync, $"scheduled:orders:{legacyIds[0]:N}:failing", Base.AddDays(1));
        legacyFailing.Status = JobStatus.RetryScheduled;
        legacyFailing.LastErrorCode = "PTTAVM_NETWORK_ERROR";
        legacy.IntegrationJobs.Add(legacyFailing);
        await legacy.SaveChangesAsync();
        legacy.ChangeTracker.Clear();
        Assert.Contains(MarketplaceJobTypes.ReturnSync, await PassQueuedAsync(legacy, legacyTenant, during, SwitchesOff()));
        await legacyTransaction.RollbackAsync();
    }

    // Review of 27 Nov 2026 (O1): only a retrying scheduled read with an outage code holds the background polls; a user's write,
    // an invoice delivery or a quota refusal in another lock group does not.
    [PostgreSqlFact]
    public async Task Item3_only_a_retrying_scheduled_read_holds_the_polls()
    {
        Assert.NotNull(fixture);
        async Task<List<string>> DuringRetryOf(string jobType, string dedup, string code, string? trigger)
        {
            await using var db = fixture.CreateStrictContext();
            await using var transaction = await db.Database.BeginTransactionAsync();
            var (tenantId, ids) = await SeedAsync(db, ("TRENDYOL", Guid.CreateVersion7()));
            await Pass(db, Base);
            await db.IntegrationJobs.Where(x => x.TenantId == tenantId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, JobStatus.Succeeded).SetProperty(x => x.CompletedAt, Base.AddMinutes(1)));
            var retrying = NewJob(tenantId, ids[0], jobType, dedup.Replace("{c}", ids[0].ToString("N"), StringComparison.Ordinal), Base.AddDays(1));
            retrying.Status = JobStatus.RetryScheduled;
            retrying.AttemptCount = 3;
            retrying.LastErrorCode = code;
            retrying.AvailableAt = Base.AddDays(1).AddMinutes(4);
            if (trigger is not null) retrying.TriggerType = trigger;
            db.IntegrationJobs.Add(retrying);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var queued = await PassQueuedAsync(db, tenantId, Base.AddDays(1).AddMinutes(1));
            await transaction.RollbackAsync();
            return queued;
        }

        // A user's product update retrying on Trendyol's 5xx: the reads go on.
        var userWrite = await DuringRetryOf(MarketplaceJobTypes.ProductUpdate, "product-update:{c}:x", "TRENDYOL_REMOTE_ERROR", "user");
        Assert.Contains(MarketplaceJobTypes.ReturnSync, userWrite);
        Assert.Contains(MarketplaceJobTypes.QuestionSync, userWrite);
        // An invoice delivery retrying: the reads go on.
        var invoice = await DuringRetryOf(InvoicingJobTypes.MarketplaceDelivery, "invoice-delivery:{c}:x", "REMOTE_SERVER_ERROR", null);
        // (The question read shares the invoice delivery's "connection" lock group, so the queued delivery keeps it out by
        // the older one-per-lane rule; the reads of other groups show the hold is not on.)
        Assert.Contains(MarketplaceJobTypes.ReturnSync, invoice);
        Assert.Contains(MarketplaceJobTypes.TrendyolFinanceSync, invoice);
        // A scheduled order read refused by the quota: only its own lock group waits; returns and questions go on.
        var quota = await DuringRetryOf(MarketplaceJobTypes.OrderSync, "scheduled:orders:{c}:quota", "TRENDYOL_RATE_LIMITED", null);
        Assert.Contains(MarketplaceJobTypes.ReturnSync, quota);
        Assert.Contains(MarketplaceJobTypes.QuestionSync, quota);
        // A scheduled order read with no answer from Trendyol: every background read waits.
        var outage = await DuringRetryOf(MarketplaceJobTypes.OrderSync, "scheduled:orders:{c}:outage", "TRENDYOL_NETWORK_ERROR", null);
        Assert.DoesNotContain(MarketplaceJobTypes.ReturnSync, outage);
        Assert.DoesNotContain(MarketplaceJobTypes.QuestionSync, outage);
        Assert.All(outage, jobType => Assert.True(JobTypeRegistry.IsOrderReadSync(jobType), jobType));
    }

    [PostgreSqlFact]
    public async Task Item4_a_stopped_job_raises_one_bell_alert_a_day_and_a_recovered_or_superseded_one_none()
    {
        Assert.NotNull(fixture);
        await using var db = fixture.CreateStrictContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenantId, ids) = await SeedAsync(db, ("PTTAVM", Guid.CreateVersion7()), ("TRENDYOL", Guid.CreateVersion7()));
        var ptt = ids[0];
        var now = new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);
        IntegrationJob Stopped(Guid connection, string jobType, JobStatus status, string? code, DateTimeOffset completedAt)
        {
            var job = NewJob(tenantId, connection, jobType, $"test:{Guid.NewGuid():N}", completedAt.AddMinutes(-5));
            job.Status = status;
            job.LastErrorCode = code;
            job.LastErrorSummary = code is null ? null : "Deneme özeti";
            job.CompletedAt = completedAt;
            job.AttemptCount = 6;
            return job;
        }
        db.IntegrationJobs.AddRange(
            Stopped(ptt, MarketplaceJobTypes.ReturnSync, JobStatus.Dead, "PTTAVM_NETWORK_ERROR", now.AddMinutes(-3)),
            // The same store, type and cause again: the same bell entry.
            Stopped(ptt, MarketplaceJobTypes.ReturnSync, JobStatus.Dead, "PTTAVM_NETWORK_ERROR", now.AddMinutes(-2)),
            // A retry that later succeeded: nothing.
            Stopped(ptt, MarketplaceJobTypes.PttAvmOrderSync, JobStatus.Succeeded, "PTTAVM_NETWORK_ERROR", now.AddMinutes(-1)),
            // In review: a warning.
            Stopped(ids[1], MarketplaceJobTypes.ReturnSync, JobStatus.ManualReview, "REMOTE_CONTRACT_INVALID", now.AddMinutes(-4)),
            // Blocked since 14 Nov because a newer update replaced it (the seven live PRODUCT_UPDATE jobs): never an alert.
            Stopped(ids[1], MarketplaceJobTypes.ProductUpdate, JobStatus.Blocked, "PRODUCT_UPDATE_SUPERSEDED", now.AddDays(-13)),
            Stopped(ids[1], MarketplaceJobTypes.ProductUpdate, JobStatus.Blocked, "PRODUCT_UPDATE_SUPERSEDED", now.AddHours(-25)),
            // Blocked before sending because writes are off (the owner's choice): never an alert.
            Stopped(ids[1], MarketplaceJobTypes.PriceInventorySync, JobStatus.Blocked, "EXTERNAL_WRITES_DISABLED", now.AddHours(-25)),
            // Blocked for a day for another reason: one warning; blocked for an hour: not yet.
            Stopped(ids[1], MarketplaceJobTypes.ProductCreate, JobStatus.Blocked, "PRODUCT_CREATE_CATEGORY_MISSING", now.AddHours(-25)),
            Stopped(ids[1], MarketplaceJobTypes.ProductArchive, JobStatus.Blocked, "PRODUCT_ARCHIVE_STATE_MISSING", now.AddHours(-1)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        Assert.Equal(3, await JobFailureAlerts.RaiseAsync(db, now, TimeSpan.FromHours(6), CancellationToken.None));
        // The next pass writes nothing new.
        Assert.Equal(0, await JobFailureAlerts.RaiseAsync(db, now.AddMinutes(1), TimeSpan.FromHours(6), CancellationToken.None));
        var rows = await db.PanelNotifications.AsNoTracking().Where(x => x.TenantId == tenantId).OrderBy(x => x.Severity).ToListAsync();
        Assert.Equal(3, rows.Count);
        Assert.All(rows, row => { Assert.Null(row.UserId); Assert.StartsWith(JobFailureAlertPolicy.KeyPrefix, row.ClientKey); Assert.Equal("JOB", row.Category); Assert.StartsWith("/jobs?ara=", row.Href); });
        var dead = Assert.Single(rows, row => row.Severity == PanelNotificationSeverities.Error);
        Assert.Equal("Arka Plan İşi Durdu", dead.Title);
        Assert.Contains("İade Çekimi işi denemeleri bittiği için durdu", dead.Message);
        Assert.Equal("PTTAVM", dead.PlatformCode);
        Assert.Contains(rows, row => row.Title == "İş İnceleme Bekliyor");
        Assert.Contains(rows, row => row.Title == "İş Bir Gündür Engelli" && row.Message.Contains("Ürün Oluşturma", StringComparison.Ordinal));

        // Removed from the bell, the same cause the same day stays away; the next day it is a new entry.
        await db.PanelNotifications.Where(x => x.Id == dead.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.DismissedAt, now));
        db.IntegrationJobs.Add(Stopped(ptt, MarketplaceJobTypes.ReturnSync, JobStatus.Dead, "PTTAVM_NETWORK_ERROR", now.AddMinutes(5)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(0, await JobFailureAlerts.RaiseAsync(db, now.AddMinutes(6), TimeSpan.FromHours(6), CancellationToken.None));
        db.IntegrationJobs.Add(Stopped(ptt, MarketplaceJobTypes.ReturnSync, JobStatus.Dead, "PTTAVM_NETWORK_ERROR", now.AddDays(1)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        // The new day's dead read, and the archive blocked an hour before the first pass, now blocked for a day.
        Assert.Equal(2, await JobFailureAlerts.RaiseAsync(db, now.AddDays(1).AddMinutes(1), TimeSpan.FromHours(6), CancellationToken.None));
        Assert.Contains(await db.PanelNotifications.AsNoTracking().Where(x => x.TenantId == tenantId).Select(x => x.Message).ToListAsync(), message => message.Contains("Ürün Satış Durumu", StringComparison.Ordinal));

        // The bell's list (GET /notifications/new-orders) carries the alerts beside the order notices.
        var listed = await new PanelNotificationService(db, new FixedClock(now.AddDays(1).AddMinutes(2))).NewOrdersAsync(tenantId, Guid.NewGuid(), CancellationToken.None);
        Assert.Contains(listed, row => row.ClientKey.StartsWith(JobFailureAlertPolicy.KeyPrefix, StringComparison.Ordinal) && row.Severity == PanelNotificationSeverities.Error);
        await transaction.RollbackAsync();
    }

    // 16 Dec 2026: a submission or a status read that stopped is one invoice's problem, so each invoice rings once (a second invoice that
    // stopped the same day with the same code rang nothing); the same invoice again does not. Every other job keeps its old key.
    [PostgreSqlFact]
    public async Task Item4_every_invoice_whose_submission_or_status_read_stopped_rings_once()
    {
        Assert.NotNull(fixture);
        await using var db = fixture.CreateStrictContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenantId, ids) = await SeedAsync(db, ("TRENDYOL_EFATURAM", Guid.CreateVersion7()));
        var now = new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);
        var (first, second) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        IntegrationJob Stopped(string jobType, Guid invoiceId, int minutesAgo, string? payload = null)
        {
            var job = IntegrationJobFactory.New(new IntegrationJobRequest(tenantId, ids[0], jobType, payload ?? System.Text.Json.JsonSerializer.Serialize(new { invoiceId }), $"test:{Guid.NewGuid():N}", "test", now.AddHours(-1)));
            job.Status = JobStatus.Dead;
            job.LastErrorCode = "TRANSIENT_EXECUTION_FAILURE";
            job.CompletedAt = now.AddMinutes(-minutesAgo);
            return job;
        }
        var stopped = new[]
        {
            Stopped(InvoicingJobTypes.InvoiceSubmit, first, 9), Stopped(InvoicingJobTypes.InvoiceSubmit, second, 8), Stopped(InvoicingJobTypes.InvoiceSubmit, first, 7),
            Stopped(InvoicingJobTypes.InvoiceReconcile, first, 6), Stopped(InvoicingJobTypes.InvoiceReconcile, second, 5),
            // A payload that names no invoice: as before.
            Stopped(InvoicingJobTypes.InvoiceReconcile, first, 4, "{}"),
            // The document and the delivery of an issued invoice keep one a day: the invoice's own notice names each.
            Stopped(InvoicingJobTypes.InvoiceDocumentFetch, first, 3), Stopped(InvoicingJobTypes.InvoiceDocumentFetch, second, 2)
        };
        db.IntegrationJobs.AddRange(stopped);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        Assert.Equal(6, await JobFailureAlerts.RaiseAsync(db, now, TimeSpan.FromHours(6), CancellationToken.None));
        Assert.Equal(0, await JobFailureAlerts.RaiseAsync(db, now.AddMinutes(1), TimeSpan.FromHours(6), CancellationToken.None));
        // Each leads to the last job of its invoice.
        async Task<Dictionary<string, bool>> BellAsync() => await db.PanelNotifications.AsNoTracking().Where(x => x.TenantId == tenantId).ToDictionaryAsync(x => x.Href!, x => x.ReadAt != null);
        Assert.Equal(new[] { 1, 2, 3, 4, 5, 7 }.Select(index => JobFailureAlertPolicy.Href(stopped[index].Id)).Order(StringComparer.Ordinal), (await BellAsync()).Keys.Order(StringComparer.Ordinal));

        // "Görüldü" on one invoice's job reads that invoice's bell and no other.
        Assert.True((await JobAcknowledgements.MarkAsync(db, tenantId, Guid.NewGuid(), new([stopped[1].Id]), now, "test", CancellationToken.None)).Succeeded);
        Assert.Equal([JobFailureAlertPolicy.Href(stopped[1].Id)], (await BellAsync()).Where(x => x.Value).Select(x => x.Key));
        await transaction.RollbackAsync();
    }

    // ARC-011 (19 Dec 2026, live worker): the pass read the stores its alerts name by id alone, and the tenant filter shadow counted it as a
    // query without a tenant condition (PlatformConnection@JobFailureAlerts.RaiseAsync, unknown). It reads them on the alerts' tenants now:
    // with two tenants each alert still names its own store, and the shadow (the process-wide one, as the observed suites use) sees no read
    // of the pass without a tenant condition that is not a known path.
    [PostgreSqlFact]
    public async Task Item4_each_alert_names_its_own_store_and_the_store_read_carries_the_tenant()
    {
        Assert.NotNull(fixture);
        var shadow = TenantFilterShadowTestSupport.Shared;
        var unknownBefore = TenantFilterShadowTestSupport.UnknownEntries(shadow).Select(TenantFilterShadowAudit.Key).ToHashSet(StringComparer.Ordinal);
        await using var db = fixture.CreateContextWith(shadow);
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (first, firstStores) = await SeedAsync(db, ("PTTAVM", Guid.CreateVersion7()));
        var (second, secondStores) = await SeedAsync(db, ("TRENDYOL", Guid.CreateVersion7()));
        var now = new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);
        IntegrationJob Dead(Guid tenantId, Guid connectionId)
        {
            var job = NewJob(tenantId, connectionId, MarketplaceJobTypes.ReturnSync, $"test:{Guid.NewGuid():N}", now.AddMinutes(-10));
            job.Status = JobStatus.Dead;
            job.LastErrorCode = "TRANSIENT_EXECUTION_FAILURE";
            job.LastErrorSummary = "Deneme özeti";
            job.CompletedAt = now.AddMinutes(-3);
            job.AttemptCount = 6;
            return job;
        }
        db.IntegrationJobs.AddRange(Dead(first, firstStores[0]), Dead(second, secondStores[0]));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        Assert.Equal(2, await JobFailureAlerts.RaiseAsync(db, now, TimeSpan.FromHours(6), CancellationToken.None));
        var bell = await db.PanelNotifications.AsNoTracking().Where(x => (x.TenantId == first || x.TenantId == second) && x.ClientKey.StartsWith(JobFailureAlertPolicy.KeyPrefix))
            .Select(x => new { x.TenantId, x.PlatformCode, x.StoreName }).ToListAsync();
        Assert.Equal([(first, "PTTAVM", "PTTAVM Deneme"), (second, "TRENDYOL", "TRENDYOL Deneme")],
            bell.Select(x => (x.TenantId, x.PlatformCode, x.StoreName)).OrderBy(x => x.PlatformCode, StringComparer.Ordinal).ToArray());

        Assert.DoesNotContain(shadow.UnnamedEntries, x => x is { Entity: "PlatformConnection", Caller: "JobFailureAlerts.RaiseAsync" });
        Assert.Equal([], TenantFilterShadowTestSupport.UnknownEntries(shadow).Select(TenantFilterShadowAudit.Key).Where(x => !unknownBefore.Contains(x)).Distinct(StringComparer.Ordinal));
        Assert.Equal(0L, shadow.Failures);
        await transaction.RollbackAsync();
    }

    // 17 Dec 2026 (review): a hundred stopped invoices used up the day's alerts of everything, so a store whose orders stopped coming rang
    // nothing. The invoices have a share of their own (InvoiceDailyCap), the rest of them counted in their own summary; the other jobs keep theirs.
    [PostgreSqlFact]
    public async Task Item4_a_hundred_stopped_invoices_do_not_silence_the_other_jobs()
    {
        Assert.NotNull(fixture);
        await using var db = fixture.CreateStrictContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenantId, ids) = await SeedAsync(db, ("TRENDYOL_EFATURAM", Guid.CreateVersion7()), ("TRENDYOL", Guid.CreateVersion7()));
        var now = new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);
        IntegrationJob Invoice(int minutesAgo)
        {
            var job = StoppedJob(tenantId, ids[0], InvoicingJobTypes.InvoiceSubmit, JobStatus.Dead, "TRANSIENT_EXECUTION_FAILURE", now.AddMinutes(-minutesAgo));
            job.PayloadJson = System.Text.Json.JsonSerializer.Serialize(new { invoiceId = Guid.CreateVersion7() });
            return job;
        }
        // The order read stopped before the invoices did, so it is the last of the pass.
        var orders = StoppedJob(tenantId, ids[1], MarketplaceJobTypes.OrderSync, JobStatus.Dead, "REMOTE_TIMEOUT", now.AddMinutes(-90));
        db.IntegrationJobs.Add(orders);
        db.IntegrationJobs.AddRange(Enumerable.Range(0, 100).Select(_ => Invoice(30)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await JobFailureAlerts.RaiseAsync(db, now, TimeSpan.FromHours(6), CancellationToken.None);
        Assert.Equal(0, await JobFailureAlerts.RaiseAsync(db, now.AddMinutes(1), TimeSpan.FromHours(6), CancellationToken.None));
        async Task<List<PanelNotification>> BellAsync() => await db.PanelNotifications.AsNoTracking().Where(x => x.TenantId == tenantId).ToListAsync();
        var bell = await BellAsync();
        Assert.Contains(bell, x => x.Href == JobFailureAlertPolicy.Href(orders.Id));
        Assert.Equal(JobFailureAlertPolicy.InvoiceDailyCap, bell.Count(x => x.Message.StartsWith("Fatura Kesimi işi", StringComparison.Ordinal)));
        var summary = Assert.Single(bell, x => x.ClientKey == JobFailureAlertPolicy.InvoiceSummaryKey("20261216"));
        Assert.Equal((90, "Bugün tek tek bildirilen 10 faturanın ardından 90 faturanın daha kesimi ya da durum okuması durdu; ayrıntılar İşlem Takibi'nde."), (summary.Count, summary.Message));
        Assert.Equal(12, bell.Count);
        // Each of them is listed once: the invoices' ones by their own limit, not among the other jobs' too.
        var first = await new PanelNotificationService(db, new FixedClock(now.AddMinutes(1))).NewOrdersAsync(tenantId, Guid.NewGuid(), CancellationToken.None);
        Assert.Equal(bell.Select(x => x.ClientKey).Order(StringComparer.Ordinal), first.Select(x => x.ClientKey).Order(StringComparer.Ordinal));

        // The other jobs keep all of their own share, and one more invoice is counted once in the invoices' summary, though two jobs of it stopped.
        db.IntegrationJobs.AddRange(Enumerable.Range(0, 35).Select(i => StoppedJob(tenantId, ids[1], MarketplaceJobTypes.ReturnSync, JobStatus.Dead, $"TEST_CODE_{i:00}", now.AddMinutes(2))));
        var more = Invoice(-2);
        var itsRead = StoppedJob(tenantId, ids[0], InvoicingJobTypes.InvoiceReconcile, JobStatus.Dead, "TRANSIENT_EXECUTION_FAILURE", now.AddMinutes(2));
        itsRead.PayloadJson = more.PayloadJson;
        db.IntegrationJobs.AddRange(more, itsRead);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await JobFailureAlerts.RaiseAsync(db, now.AddMinutes(3), TimeSpan.FromHours(6), CancellationToken.None);
        bell = await BellAsync();
        Assert.Equal(91, bell.Single(x => x.ClientKey == summary.ClientKey).Count);
        Assert.Equal(6, bell.Single(x => x.ClientKey == JobFailureAlertPolicy.SummaryKey("20261216")).Count);
        Assert.Equal(JobFailureAlertPolicy.DailyCap + 1 + JobFailureAlertPolicy.InvoiceDailyCap + 1, bell.Count);

        // The bell's list: 20 of the other jobs beside all of the invoices'.
        var listed = await new PanelNotificationService(db, new FixedClock(now.AddMinutes(5))).NewOrdersAsync(tenantId, Guid.NewGuid(), CancellationToken.None);
        Assert.Equal((20, JobFailureAlertPolicy.InvoiceDailyCap + 1), (listed.Count(x => !JobFailureAlertPolicy.IsInvoiceKey(x.ClientKey)), listed.Count(x => JobFailureAlertPolicy.IsInvoiceKey(x.ClientKey))));

        // "Görüldü" on the other jobs reads their summary though invoices are still unread, and leaves the invoices' one.
        await db.PanelNotifications.Where(x => x.TenantId == tenantId && x.Href != JobFailureAlertPolicy.Href(orders.Id) && !x.ClientKey.StartsWith("job-alert:20261216:invoice:") && !x.ClientKey.EndsWith(":summary"))
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.ReadAt, now));
        Assert.True((await JobAcknowledgements.MarkAsync(db, tenantId, Guid.NewGuid(), new([orders.Id]), now, "test", CancellationToken.None)).Succeeded);
        db.ChangeTracker.Clear();
        bell = await BellAsync();
        Assert.NotNull(bell.Single(x => x.ClientKey == JobFailureAlertPolicy.SummaryKey("20261216")).ReadAt);
        Assert.Null(bell.Single(x => x.ClientKey == summary.ClientKey).ReadAt);
        await transaction.RollbackAsync();
    }

    // A pass reads 500 rows. The invoices' ones, one each, come last, so more stopped invoices than that leave no other job unread.
    [PostgreSqlFact]
    public async Task Item4_more_stopped_invoices_than_a_pass_reads_leave_no_other_job_unread()
    {
        Assert.NotNull(fixture);
        await using var db = fixture.CreateStrictContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenantId, ids) = await SeedAsync(db, ("TRENDYOL_EFATURAM", Guid.CreateVersion7()), ("TRENDYOL", Guid.CreateVersion7()));
        var now = new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);
        var orders = StoppedJob(tenantId, ids[1], MarketplaceJobTypes.OrderSync, JobStatus.Dead, "REMOTE_TIMEOUT", now.AddMinutes(-90));
        db.IntegrationJobs.Add(orders);
        db.IntegrationJobs.AddRange(Enumerable.Range(0, 500).Select(_ =>
        {
            var job = StoppedJob(tenantId, ids[0], InvoicingJobTypes.InvoiceSubmit, JobStatus.Dead, "TRANSIENT_EXECUTION_FAILURE", now.AddMinutes(-30));
            job.PayloadJson = System.Text.Json.JsonSerializer.Serialize(new { invoiceId = Guid.CreateVersion7() });
            return job;
        }));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await JobFailureAlerts.RaiseAsync(db, now, TimeSpan.FromHours(6), CancellationToken.None);
        Assert.True(await db.PanelNotifications.AnyAsync(x => x.TenantId == tenantId && x.Href == JobFailureAlertPolicy.Href(orders.Id)));
        await transaction.RollbackAsync();
    }

    // Review O2: 600 superseded stops, older or newer, never hide a real failure from the pass.
    [PostgreSqlFact]
    public async Task Item4_a_bulk_of_superseded_stops_does_not_hide_a_real_failure()
    {
        Assert.NotNull(fixture);
        await using var db = fixture.CreateStrictContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenantId, ids) = await SeedAsync(db, ("TRENDYOL", Guid.CreateVersion7()));
        var now = new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 600; i++)
            db.IntegrationJobs.Add(StoppedJob(tenantId, ids[0], MarketplaceJobTypes.ProductUpdate, i % 2 == 0 ? JobStatus.Dead : JobStatus.ManualReview, "PRODUCT_UPDATE_SUPERSEDED", now.AddMinutes(-200).AddSeconds(i)));
        db.IntegrationJobs.Add(StoppedJob(tenantId, ids[0], MarketplaceJobTypes.ReturnSync, JobStatus.Dead, "TRENDYOL_NETWORK_ERROR", now.AddMinutes(-1)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(1, await JobFailureAlerts.RaiseAsync(db, now, TimeSpan.FromHours(6), CancellationToken.None));
        var row = await db.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == tenantId);
        Assert.Contains("İade Çekimi", row.Message);
        await transaction.RollbackAsync();
    }

    // F4-3: past the day's cap the jobs that stopped reach the phone in a summary of their own; the ones that only wait stay in the bell.
    [PostgreSqlFact]
    public async Task Item4_the_summary_of_stopped_jobs_reaches_the_phone_once_and_the_waiting_ones_do_not()
    {
        Assert.NotNull(fixture);
        await using var db = fixture.CreateStrictContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenantId, ids) = await SeedAsync(db, ("PTTAVM", Guid.CreateVersion7()));
        var now = new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);
        async Task<List<PanelNotification>> StopAsync(JobStatus status, string code, int count, DateTimeOffset at)
        {
            db.IntegrationJobs.AddRange(Enumerable.Range(0, count).Select(i => StoppedJob(tenantId, ids[0], MarketplaceJobTypes.ReturnSync, status, $"{code}_{i:00}", at.AddMinutes(-1))));
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            await JobFailureAlerts.RaiseAsync(db, at, TimeSpan.FromHours(6), CancellationToken.None);
            return await db.PanelNotifications.AsNoTracking().Where(x => x.TenantId == tenantId && x.ClientKey.EndsWith(JobFailureAlertPolicy.SummarySuffix)).OrderBy(x => x.ClientKey).ToListAsync();
        }
        static bool ToPhone(PanelNotification row) => PushKinds.Of(row.ClientKey) is { } kind && PushKinds.Qualifies(kind, row.Severity, row.ClientKey);

        var waiting = Assert.Single(await StopAsync(JobStatus.ManualReview, "WAITS", JobFailureAlertPolicy.DailyCap + 3, now));
        Assert.Equal((3, JobFailureAlertPolicy.SummaryKey("20261127", waiting: true), false), (waiting.Count, waiting.ClientKey, ToPhone(waiting)));

        // Jobs that stopped after the warnings' summary was written: a row of their own, so the phone rings for it.
        var both = await StopAsync(JobStatus.Dead, "STOPS", 2, now.AddMinutes(5));
        var stopped = Assert.Single(both, ToPhone);
        Assert.Equal((2, JobFailureAlertPolicy.SummaryKey("20261127")), (stopped.Count, stopped.ClientKey));
        Assert.Equal(3, Assert.Single(both, x => x.Id == waiting.Id).Count);

        // More of them grow that one row: the phone has rung for it (one claim a row) and does not ring again.
        both = await StopAsync(JobStatus.Dead, "STOPS_LATER", 4, now.AddMinutes(10));
        Assert.Equal((stopped.Id, 6), (Assert.Single(both, ToPhone).Id, Assert.Single(both, ToPhone).Count));

        // "Görüldü" reads neither while an alert of the day is unread, and both once none is.
        var someJob = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenantId).Select(x => x.Id).OrderBy(x => x).Take(2).ToListAsync();
        Assert.True((await JobAcknowledgements.MarkAsync(db, tenantId, Guid.NewGuid(), new([someJob[0]]), now, "test", CancellationToken.None)).Succeeded);
        Assert.Equal(2, await db.PanelNotifications.CountAsync(x => x.TenantId == tenantId && x.ReadAt == null && x.ClientKey.EndsWith(JobFailureAlertPolicy.SummarySuffix)));
        await db.PanelNotifications.Where(x => x.TenantId == tenantId && !x.ClientKey.EndsWith(JobFailureAlertPolicy.SummarySuffix)).ExecuteUpdateAsync(set => set.SetProperty(x => x.ReadAt, now));
        Assert.True((await JobAcknowledgements.MarkAsync(db, tenantId, Guid.NewGuid(), new([someJob[1]]), now, "test", CancellationToken.None)).Succeeded);
        Assert.Equal(0, await db.PanelNotifications.CountAsync(x => x.TenantId == tenantId && x.ReadAt == null));
        await transaction.RollbackAsync();
    }

    // Review D1: at most 30 alerts a tenant and day, then one summary counting the rest; the bell list keeps its order notices.
    [PostgreSqlFact]
    public async Task Item4_alerts_are_capped_a_day_with_one_summary_and_never_push_order_notices_out()
    {
        Assert.NotNull(fixture);
        await using var db = fixture.CreateStrictContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenantId, ids) = await SeedAsync(db, ("PTTAVM", Guid.CreateVersion7()));
        var now = new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 35; i++)
            db.IntegrationJobs.Add(StoppedJob(tenantId, ids[0], MarketplaceJobTypes.ReturnSync, JobStatus.Dead, $"TEST_CODE_{i:00}", now.AddMinutes(-60).AddSeconds(i)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        Assert.Equal(31, await JobFailureAlerts.RaiseAsync(db, now, TimeSpan.FromHours(6), CancellationToken.None));
        Assert.Equal(0, await JobFailureAlerts.RaiseAsync(db, now.AddMinutes(1), TimeSpan.FromHours(6), CancellationToken.None));
        var rows = await db.PanelNotifications.AsNoTracking().Where(x => x.TenantId == tenantId).ToListAsync();
        Assert.Equal(31, rows.Count);
        var summary = Assert.Single(rows, x => x.ClientKey == JobFailureAlertPolicy.SummaryKey("20261127"));
        Assert.Equal(5, summary.Count);
        Assert.Contains("5 iş daha", summary.Message);

        db.IntegrationJobs.Add(StoppedJob(tenantId, ids[0], MarketplaceJobTypes.ReturnSync, JobStatus.Dead, "TEST_CODE_X1", now.AddMinutes(2)));
        db.IntegrationJobs.Add(StoppedJob(tenantId, ids[0], MarketplaceJobTypes.ReturnSync, JobStatus.Dead, "TEST_CODE_X2", now.AddMinutes(2)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(0, await JobFailureAlerts.RaiseAsync(db, now.AddMinutes(3), TimeSpan.FromHours(6), CancellationToken.None));
        summary = await db.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.ClientKey == summary.ClientKey);
        Assert.Equal(7, summary.Count);
        Assert.Equal(31, await db.PanelNotifications.CountAsync(x => x.TenantId == tenantId));

        // 25 order notices beside the 31 alerts: the bell list carries 20 of each.
        for (var i = 0; i < 25; i++)
            db.PanelNotifications.Add(new PanelNotification { Id = Guid.CreateVersion7(), TenantId = tenantId, ClientKey = $"{NewOrderNoticePolicy.KeyPrefix}test:{i}", Severity = PanelNotificationSeverities.Info, Category = "ORDER", Title = "Yeni Sipariş", Message = "Deneme: 1 yeni paket", CreatedAt = now.AddMinutes(-30 + i), UpdatedAt = now });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var listed = await new PanelNotificationService(db, new FixedClock(now.AddMinutes(5))).NewOrdersAsync(tenantId, Guid.NewGuid(), CancellationToken.None);
        Assert.Equal(20, listed.Count(x => x.ClientKey.StartsWith(NewOrderNoticePolicy.KeyPrefix, StringComparison.Ordinal)));
        Assert.Equal(20, listed.Count(x => x.ClientKey.StartsWith(JobFailureAlertPolicy.KeyPrefix, StringComparison.Ordinal)));
        await transaction.RollbackAsync();
    }

    // Kuyruk Faz 1B interaction: a brand list read refused for shrinking (Blocked REFERENCE_LIST_SHRANK) neither holds the
    // tenant's other reference reads nor raises a job alert beside its own shrink issue.
    [PostgreSqlFact]
    public async Task A_shrunk_brand_read_does_not_hold_the_tenants_reference_reads_nor_raise_a_job_alert()
    {
        Assert.NotNull(fixture);
        await using var db = fixture.CreateStrictContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenantId, ids) = await SeedAsync(db, ("TRENDYOL", Guid.CreateVersion7()), ("PAZARAMA", Guid.CreateVersion7()));
        await Pass(db, Base);
        var first = Assert.Single(await ReferenceJobsAsync(db, tenantId));
        await db.IntegrationJobs.Where(x => x.Id == first.Id).ExecuteUpdateAsync(set => set
            .SetProperty(x => x.Status, JobStatus.Blocked).SetProperty(x => x.LastErrorCode, "REFERENCE_LIST_SHRANK").SetProperty(x => x.CompletedAt, Base.AddSeconds(5)));
        await Pass(db, Base.AddSeconds(10));
        var after = await ReferenceJobsAsync(db, tenantId);
        Assert.Equal(2, after.Count);
        Assert.Single(after, job => job.Status == JobStatus.Pending);

        // A day and more later the blocked read raises no bell alert (the shrink issue is its notice); another code would.
        db.IntegrationJobs.Add(StoppedJob(tenantId, ids[1], MarketplaceJobTypes.PazaramaReferenceSync, JobStatus.Blocked, "REFERENCE_LIST_SHRANK", Base.AddMinutes(-1)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(0, await JobFailureAlerts.RaiseAsync(db, Base.AddHours(25), TimeSpan.FromHours(6), CancellationToken.None));
        db.IntegrationJobs.Add(StoppedJob(tenantId, ids[1], MarketplaceJobTypes.PazaramaReferenceSync, JobStatus.Blocked, "PAZARAMA_REFERENCE_INVALID", Base.AddMinutes(-1)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(1, await JobFailureAlerts.RaiseAsync(db, Base.AddHours(25), TimeSpan.FromHours(6), CancellationToken.None));
        await transaction.RollbackAsync();
    }

    private static IntegrationJob StoppedJob(Guid tenantId, Guid connectionId, string jobType, JobStatus status, string code, DateTimeOffset completedAt)
    {
        var job = NewJob(tenantId, connectionId, jobType, $"test:{Guid.NewGuid():N}", completedAt.AddMinutes(-5));
        job.Status = status;
        job.LastErrorCode = code;
        job.CompletedAt = completedAt;
        job.AttemptCount = 6;
        return job;
    }

    private static async Task Pass(AppDbContext db, DateTimeOffset now, IConfiguration? configuration = null)
    {
        db.ChangeTracker.Clear();
        await new ScheduledJobProducer(db, new FixedClock(now), configuration ?? Defaults()).EnqueueDueAsync(CancellationToken.None);
        db.ChangeTracker.Clear();
    }

    // One pass; the job types it queued (the rows that were not there before it).
    private static async Task<List<string>> PassQueuedAsync(AppDbContext db, Guid tenantId, DateTimeOffset now, IConfiguration? configuration = null)
    {
        var existing = (await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenantId).Select(x => x.Id).ToListAsync()).ToHashSet();
        await Pass(db, now, configuration);
        return (await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenantId).Select(x => new { x.Id, x.JobType }).ToListAsync())
            .Where(x => !existing.Contains(x.Id)).Select(x => x.JobType).ToList();
    }

    private static Task<List<IntegrationJob>> ReferenceJobsAsync(AppDbContext db, Guid tenantId) =>
        db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenantId && ReferenceTypes.Contains(x.JobType)).OrderBy(x => x.CreatedAt).ThenBy(x => x.JobDedupKey).ToListAsync();

    private static Task<int> JobCountAsync(AppDbContext db, Guid tenantId) => db.IntegrationJobs.CountAsync(x => x.TenantId == tenantId);

    // The reference job ran: it succeeded and its list is current from the given time.
    private static async Task FinishAsync(AppDbContext db, Guid jobId, Guid connectionId, Guid tenantId, string resource, DateTimeOffset at)
    {
        await db.IntegrationJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, JobStatus.Succeeded).SetProperty(x => x.CompletedAt, at));
        db.ReferenceSnapshots.Add(new ReferenceSnapshot { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ResourceType = resource, SourceVersion = "test", ContentHash = Guid.NewGuid().ToString("N"), FetchedAt = at, IsCurrent = true, ItemCount = 1 });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    private static IntegrationJob NewJob(Guid tenantId, Guid connectionId, string jobType, string dedup, DateTimeOffset createdAt)
    {
        var job = IntegrationJobFactory.New(new IntegrationJobRequest(tenantId, connectionId, jobType, "{}", dedup, $"test-{Guid.NewGuid():N}", createdAt) { Priority = JobPriorityPolicy.For(jobType, userInitiated: false) });
        job.CreatedAt = createdAt;
        return job;
    }

    private static async Task<(Guid TenantId, Guid[] Connections)> SeedAsync(AppDbContext db, params (string Platform, Guid Id)[] connections)
    {
        var tenantId = Guid.CreateVersion7();
        db.Tenants.Add(new Tenant { Id = tenantId, Code = $"faz1a-{Guid.NewGuid():N}", DisplayName = "faz1a", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = Base.AddDays(-60), UpdatedAt = Base.AddDays(-60), Version = 1 });
        foreach (var (platform, id) in connections)
            db.PlatformConnections.Add(new PlatformConnection
            {
                Id = id,
                TenantId = tenantId,
                PublicId = Guid.CreateVersion7(),
                PlatformCode = platform,
                Environment = "PRODUCTION",
                DisplayName = $"{platform} Deneme",
                ExternalStoreId = $"{platform}-{Guid.NewGuid():N}"[..30],
                Status = "ACTIVE",
                ApiVersion = "V1"
            });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (tenantId, [.. connections.Select(x => x.Id)]);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
