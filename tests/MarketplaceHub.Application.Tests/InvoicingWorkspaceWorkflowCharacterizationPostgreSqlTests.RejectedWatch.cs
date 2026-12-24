using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Characterization of the refused-and-replaced invoice watch the invoice due scan runs (QueueRejectedReplacementWatch and
// TellOwnerRejectedWatchUnreadable, B14A-05), written before it left InvoicingJobProcessor (I-c) and kept unchanged through
// the move. Every test runs the scan as the worker does (ProcessAsync, INVOICE_DUE_SCAN) on a fixed clock, so the move
// changes none of them. A test tagged Finding pins today's behaviour where it may not be what was meant.
public sealed partial class InvoicingWorkspaceWorkflowCharacterizationPostgreSqlTests
{
    // 23:59:59 in Istanbul (UTC+3) on 11 Dec 2026; one second later it is 12 Dec there.
    private static readonly DateTimeOffset WatchLastSecondOfDay = new(2026, 12, 11, 20, 59, 59, TimeSpan.Zero);

    private const int WatchPriority = 3;

    // A replaced refused invoice the watch picks: REPLACED, Rejected, known to the provider, and the owner's replacement
    // audit record at the given time.
    private Invoice ReplacedRefused(World world)
    {
        var invoice = NewInvoice(world, InvoiceStatus.Rejected, "REMOTE_STATUS_405");
        invoice.SequencePurpose = "REPLACED";
        return invoice;
    }

    private static AuditLog ReplacedAudit(Guid tenantId, Guid invoiceId, DateTimeOffset at) => new()
    {
        TenantId = tenantId,
        Action = InvoiceProviderRejectionPolicy.ReplacedAuditAction,
        TargetType = "Invoice",
        TargetId = invoiceId.ToString("D"),
        Reason = "characterization",
        CorrelationId = "characterization",
        CreatedAt = at
    };

    private static string WatchPrefix(Guid invoiceId) => $"{InvoicingJobTypes.InvoiceReconcile}:{invoiceId}:rejected-watch:";

    private async Task ScanAsync(World world, DateTimeOffset now, AppDbContext? context = null, CancellationToken cancellationToken = default)
    {
        await using var db = context ?? fixture.CreateContext();
        var processor = InvoicingJobProcessorGraph.Create(db, null!, null!, null!, new WatchClock(now), new ConfigurationBuilder().Build(), world.Protection);
        Assert.True((await processor.ProcessAsync(world.Tenant.Id, null, InvoicingJobTypes.InvoiceDueScan, "{}", "characterization-scan", cancellationToken)).Succeeded);
    }

    private Task<List<IntegrationJob>> WatchJobsAsync(World world, Guid invoiceId) => ReadAsync(read => read.IntegrationJobs.AsNoTracking()
        .Where(job => job.TenantId == world.Tenant.Id && job.JobType == InvoicingJobTypes.InvoiceReconcile && job.JobDedupKey.StartsWith(WatchPrefix(invoiceId)))
        .OrderBy(job => job.JobDedupKey).ToListAsync());

    // A past watch read of the record in the given state, on a day of its own.
    private IntegrationJob PastWatchRead(World world, Guid invoiceId, JobStatus status, string day, DateTimeOffset createdAt)
    {
        var job = NewJob(world, InvoicingJobTypes.InvoiceReconcile, invoiceId, status, $"{WatchPrefix(invoiceId)}{day}");
        job.CreatedAt = createdAt;
        if (status == JobStatus.Leased)
        {
            // A leased job has always started an attempt and holds a live lease (as on live): another test's lease reaper,
            // which reads every tenant's rows, leaves it alone. The tenant's rows are deleted at the end (WithWorldAsync).
            job.AttemptCount = 1;
            job.LeaseTokenHash = "lease";
            job.LeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5);
        }
        return job;
    }

    [PostgreSqlFact]
    public async Task Watch_KeyCarriesTheIstanbulDay_AndTheJobIsBuiltAsToday()
    {
        var world = NewWorld("ic-watch-key");
        var invoice = ReplacedRefused(world);
        await WithWorldAsync(world, async () =>
        {
            await ScanAsync(world, WatchLastSecondOfDay);
            var job = Assert.Single(await WatchJobsAsync(world, invoice.Id));
            Assert.Equal($"INVOICE_RECONCILE:{invoice.Id}:rejected-watch:20261211", job.JobDedupKey);
            Assert.Equal($"rejected-watch:{invoice.Id:N}:20261211", job.CorrelationId);
            Assert.Equal($"{{\"invoiceId\":\"{invoice.Id}\"}}", job.PayloadJson);
            Assert.Equal((world.Provider.Id, JobStatus.Pending, WatchPriority, WatchLastSecondOfDay), (job.ConnectionId, job.Status, job.Priority, job.AvailableAt));
            Assert.Equal(JobPriorityPolicy.For(InvoicingJobTypes.InvoiceReconcile, userInitiated: false), job.Priority);

            // The same Istanbul day again: the key is taken, no second read.
            await ScanAsync(world, WatchLastSecondOfDay);
            Assert.Single(await WatchJobsAsync(world, invoice.Id));

            // One second later it is the next day in Istanbul (still 11 Dec in UTC); the previous read is not running
            // (it ended), so the next day's read is queued.
            await ReadAsync(read => read.IntegrationJobs.Where(item => item.Id == job.Id).ExecuteUpdateAsync(setter => setter.SetProperty(item => item.Status, JobStatus.ManualReview)));
            await ScanAsync(world, WatchLastSecondOfDay.AddSeconds(1));
            var keys = (await WatchJobsAsync(world, invoice.Id)).Select(item => item.JobDedupKey).ToArray();
            Assert.Equal([$"INVOICE_RECONCILE:{invoice.Id}:rejected-watch:20261211", $"INVOICE_RECONCILE:{invoice.Id}:rejected-watch:20261212"], keys);
        }, db => { db.Invoices.Add(invoice); db.AuditLogs.Add(ReplacedAudit(world.Tenant.Id, invoice.Id, WatchLastSecondOfDay.AddDays(-1))); });
    }

    [PostgreSqlFact]
    public async Task Watch_WindowIsThirtyDaysInclusive_AndOnlyReplacedRejectedKnownRecordsAreRead()
    {
        var world = NewWorld("ic-watch-window");
        var atEdge = ReplacedRefused(world);
        var pastEdge = ReplacedRefused(world);
        var notRejected = ReplacedRefused(world);
        notRejected.Status = InvoiceStatus.ManualReview;
        var notReplaced = NewInvoice(world, InvoiceStatus.Rejected, "REMOTE_STATUS_405");
        var unknownRemote = ReplacedRefused(world);
        unknownRemote.ExternalReference = null;
        unknownRemote.InvoiceNumber = null;
        var noAudit = ReplacedRefused(world);
        var now = WatchLastSecondOfDay;
        await WithWorldAsync(world, async () =>
        {
            await ScanAsync(world, now);
            Assert.Single(await WatchJobsAsync(world, atEdge.Id));
            foreach (var skipped in new[] { pastEdge, notRejected, notReplaced, unknownRemote, noAudit })
                Assert.Empty(await WatchJobsAsync(world, skipped.Id));
        }, db =>
        {
            db.Invoices.AddRange(atEdge, pastEdge, notRejected, notReplaced, unknownRemote, noAudit);
            db.AuditLogs.AddRange(
                ReplacedAudit(world.Tenant.Id, atEdge.Id, now - InvoiceProviderRejectionPolicy.RejectedReplacementWatch),
                ReplacedAudit(world.Tenant.Id, pastEdge.Id, now - InvoiceProviderRejectionPolicy.RejectedReplacementWatch - TimeSpan.FromSeconds(1)),
                ReplacedAudit(world.Tenant.Id, notRejected.Id, now.AddDays(-1)),
                ReplacedAudit(world.Tenant.Id, notReplaced.Id, now.AddDays(-1)),
                ReplacedAudit(world.Tenant.Id, unknownRemote.Id, now.AddDays(-1)),
                // An audit record of another action or with a target that is no id never selects a record.
                new AuditLog { TenantId = world.Tenant.Id, Action = "INVOICE_SOMETHING_ELSE", TargetType = "Invoice", TargetId = noAudit.Id.ToString("D"), Reason = "x", CorrelationId = "x", CreatedAt = now.AddDays(-1) },
                new AuditLog { TenantId = world.Tenant.Id, Action = InvoiceProviderRejectionPolicy.ReplacedAuditAction, TargetType = "Invoice", TargetId = "not-a-guid", Reason = "x", CorrelationId = "x", CreatedAt = now.AddDays(-1) });
        });
    }

    [PostgreSqlFact]
    public async Task Watch_ARunningReadIsNotDoubled()
    {
        foreach (var running in new[] { JobStatus.Pending, JobStatus.Leased, JobStatus.RetryScheduled })
        {
            var world = NewWorld($"ic-watch-running-{running}");
            var invoice = ReplacedRefused(world);
            var now = WatchLastSecondOfDay;
            await WithWorldAsync(world, async () =>
            {
                await ScanAsync(world, now);
                var job = Assert.Single(await WatchJobsAsync(world, invoice.Id));
                Assert.Equal("INVOICE_RECONCILE:" + invoice.Id + ":rejected-watch:20261201", job.JobDedupKey);
            }, db =>
            {
                db.Invoices.Add(invoice);
                db.AuditLogs.Add(ReplacedAudit(world.Tenant.Id, invoice.Id, now.AddDays(-15)));
                db.IntegrationJobs.Add(PastWatchRead(world, invoice.Id, running, "20261201", now.AddDays(-10)));
            });
        }
    }

    [PostgreSqlFact]
    public async Task Watch_ThreeFailedDaysTellTheOwnerOnce_AndTheReadGoesOn()
    {
        var world = NewWorld("ic-watch-unreadable");
        var invoice = ReplacedRefused(world);
        var now = WatchLastSecondOfDay;
        var key = $"invoice-rejected-watch-unreadable:{invoice.Id:N}";
        await WithWorldAsync(world, async () =>
        {
            await ScanAsync(world, now);
            var issue = await ReadAsync(read => read.OperationalIssues.AsNoTracking().SingleAsync(item => item.TenantId == world.Tenant.Id && item.DedupeKey == key));
            Assert.Equal((InvoiceProviderRejectionPolicy.RejectedWatchUnreadableCode, IssueStatus.Open, 1, now, now),
                (issue.Code, issue.Status, issue.OccurrenceCount, issue.FirstSeenAt, issue.LastSeenAt));
            Assert.Equal("Yerine yenisi kesilen, E-Faturam'ın reddettiği bir faturanın günlük durum okuması üst üste yapılamadı.", issue.Summary);
            var stem = InvoiceProblemNoticePolicy.KeyStem(invoice.Id, InvoiceProblemNoticePolicy.State.ResultUnknown);
            var notice = Assert.Single(await ReadAsync(read => read.PanelNotifications.AsNoTracking().Where(item => item.TenantId == world.Tenant.Id && item.ClientKey.StartsWith(stem)).ToListAsync()));
            Assert.Contains("üç gündür", notice.Message, StringComparison.Ordinal);
            // Today's read is still queued.
            Assert.Contains(await WatchJobsAsync(world, invoice.Id), job => job.JobDedupKey.EndsWith(":20261211", StringComparison.Ordinal));

            // The next day: that read failed too; the owner is not told twice, the issue is not touched.
            await ReadAsync(read => read.IntegrationJobs.Where(job => job.TenantId == world.Tenant.Id && job.Status == JobStatus.Pending).ExecuteUpdateAsync(setter => setter.SetProperty(job => job.Status, JobStatus.Dead)));
            await ScanAsync(world, now.AddDays(1));
            var again = await ReadAsync(read => read.OperationalIssues.AsNoTracking().SingleAsync(item => item.TenantId == world.Tenant.Id && item.DedupeKey == key));
            Assert.Equal((1, now), (again.OccurrenceCount, again.LastSeenAt));
            Assert.Single(await ReadAsync(read => read.PanelNotifications.AsNoTracking().Where(item => item.TenantId == world.Tenant.Id && item.ClientKey.StartsWith(stem)).ToListAsync()));
            Assert.Contains(await WatchJobsAsync(world, invoice.Id), job => job.JobDedupKey.EndsWith(":20261212", StringComparison.Ordinal));
        }, db =>
        {
            db.Invoices.Add(invoice);
            db.AuditLogs.Add(ReplacedAudit(world.Tenant.Id, invoice.Id, now.AddDays(-5)));
            db.IntegrationJobs.AddRange(
                PastWatchRead(world, invoice.Id, JobStatus.Dead, "20261208", now.AddDays(-3)),
                PastWatchRead(world, invoice.Id, JobStatus.ManualReview, "20261209", now.AddDays(-2)),
                PastWatchRead(world, invoice.Id, JobStatus.Dead, "20261210", now.AddDays(-1)));
        });
    }

    // 78-1: a read that works closes the marker; three failed days after it are told again.
    // 78-1: a first notice that still stood open closes with the marker, or it would keep the second one from being written.
    [PostgreSqlTheory]
    [InlineData(PanelNotificationSeverities.Info)]
    [InlineData(PanelNotificationSeverities.Warning)]
    public async Task Watch_AReadThatWorksClosesTheMarker_AndThreeNewFailedDaysAreToldAgain(string firstNotice)
    {
        var world = NewWorld($"ic-watch-recovered-{firstNotice}");
        var invoice = ReplacedRefused(world);
        var now = WatchLastSecondOfDay;
        Task<OperationalIssue> MarkerAsync() => ReadAsync(read => read.OperationalIssues.AsNoTracking().SingleAsync(item => item.TenantId == world.Tenant.Id && item.Code == InvoiceProviderRejectionPolicy.RejectedWatchUnreadableCode));
        async Task DayEndsAsync(JobStatus status) => await ReadAsync(read => read.IntegrationJobs
            .Where(job => job.TenantId == world.Tenant.Id && job.Status == JobStatus.Pending).ExecuteUpdateAsync(setter => setter.SetProperty(job => job.Status, status)));
        await WithWorldAsync(world, async () =>
        {
            await ScanAsync(world, now);
            Assert.Equal((IssueStatus.Resolved, OperationalIssueKinds.ResolvedAuto, now), ((await MarkerAsync()).Status, (await MarkerAsync()).ResolutionKind, (await MarkerAsync()).ResolvedAt));
            Assert.DoesNotContain(Assert.Single(await WatchNoticesAsync(world, invoice.Id)).Severity, InvoiceProblemNoticePolicy.OpenSeverities);

            for (var day = 1; day <= 3; day++)
            {
                await DayEndsAsync(JobStatus.Dead);
                await ScanAsync(world, now.AddDays(day));
                Assert.Equal(day < 3 ? IssueStatus.Resolved : IssueStatus.Open, (await MarkerAsync()).Status);
            }
            Assert.Equal((2, now.AddDays(3)), ((await MarkerAsync()).OccurrenceCount, (await MarkerAsync()).ReopenedAt));
            Assert.Equal(2, (await WatchNoticesAsync(world, invoice.Id)).Count);
        }, db =>
        {
            db.Invoices.Add(invoice);
            db.AuditLogs.Add(ReplacedAudit(world.Tenant.Id, invoice.Id, now.AddDays(-5)));
            db.IntegrationJobs.Add(PastWatchRead(world, invoice.Id, JobStatus.Succeeded, "20261210", now.AddDays(-1)));
            db.OperationalIssues.Add(WatchMarker(world, invoice.Id, IssueStatus.Open, now.AddDays(-4)));
            db.PanelNotifications.Add(WatchNotice(world, invoice.Id, firstNotice, now.AddDays(-4)));
        });
    }

    [PostgreSqlFact]
    public async Task Watch_TwoFailedDaysOrASucceededReadAmongTheLastThreeTellNobody()
    {
        foreach (var history in new[] { new[] { JobStatus.Dead, JobStatus.Dead }, new[] { JobStatus.Dead, JobStatus.Succeeded, JobStatus.Dead } })
        {
            var world = NewWorld($"ic-watch-quiet-{history.Length}");
            var invoice = ReplacedRefused(world);
            var now = WatchLastSecondOfDay;
            await WithWorldAsync(world, async () =>
            {
                await ScanAsync(world, now);
                Assert.False(await ReadAsync(read => read.OperationalIssues.AnyAsync(item => item.TenantId == world.Tenant.Id && item.Code == InvoiceProviderRejectionPolicy.RejectedWatchUnreadableCode)));
                Assert.Contains(await WatchJobsAsync(world, invoice.Id), job => job.JobDedupKey.EndsWith(":20261211", StringComparison.Ordinal));
            }, db =>
            {
                db.Invoices.Add(invoice);
                db.AuditLogs.Add(ReplacedAudit(world.Tenant.Id, invoice.Id, now.AddDays(-5)));
                for (var day = 0; day < history.Length; day++)
                    db.IntegrationJobs.Add(PastWatchRead(world, invoice.Id, history[day], $"2026120{day + 1}", now.AddDays(-10 + day)));
            });
        }
    }

    [PostgreSqlFact]
    public async Task Watch_ReadsOnlyTheScannedTenantsRecords()
    {
        var world = NewWorld("ic-watch-tenant");
        var other = NewWorld("ic-watch-tenant-other");
        var invoice = ReplacedRefused(world);
        var othersInvoice = ReplacedRefused(other);
        var now = WatchLastSecondOfDay;
        await SeedAsync(other, db =>
        {
            db.Invoices.Add(othersInvoice);
            db.AuditLogs.Add(ReplacedAudit(other.Tenant.Id, othersInvoice.Id, now.AddDays(-1)));
            // The other tenant's audit record naming this tenant's invoice selects nothing here.
            db.AuditLogs.Add(ReplacedAudit(other.Tenant.Id, invoice.Id, now.AddDays(-1)));
        });
        try
        {
            await WithWorldAsync(world, async () =>
            {
                await ScanAsync(world, now);
                Assert.Empty(await WatchJobsAsync(world, invoice.Id));
                Assert.False(await ReadAsync(read => read.IntegrationJobs.AnyAsync(job => job.JobDedupKey.StartsWith(WatchPrefix(othersInvoice.Id)))));
            }, db => db.Invoices.Add(invoice));
        }
        finally
        {
            await DeleteTenantAsync(other.Tenant.Id);
        }
    }

    // IC-1: the owner's notice never saves the scan mid-way. The scan is stored in its one last save (with the scan's token)
    // and the notice is written after it; a scan that fails at that save stores nothing, so its retry counts the overdue
    // invoice once and tells the owner once.
    [PostgreSqlFact]
    public async Task Watch_TheOwnersNoticeComesAfterTheScansOneSave_AndAFailedScanStoresNothing()
    {
        var world = NewWorld("ic-watch-midsave");
        var invoice = ReplacedRefused(world);
        var overdue = NewInvoice(world, InvoiceStatus.Draft, issued: false);
        var now = WatchLastSecondOfDay;
        overdue.DueAt = now.AddDays(-1);
        var markerKey = $"invoice-rejected-watch-unreadable:{invoice.Id:N}";
        var stem = InvoiceProblemNoticePolicy.KeyStem(invoice.Id, InvoiceProblemNoticePolicy.State.ResultUnknown);
        await WithWorldAsync(world, async () =>
        {
            // The scan fails at its last save (the one with the scan's token): no save came before it, nothing is stored.
            var failing = new RecordingSaves { FailCancellableSave = true };
            using var cancellation = new CancellationTokenSource();
            await using (var db = fixture.CreateContextWith(failing))
            {
                var processor = InvoicingJobProcessorGraph.Create(db, null!, null!, null!, new WatchClock(now), new ConfigurationBuilder().Build(), world.Protection);
                await Assert.ThrowsAsync<InvalidOperationException>(() => processor.ProcessAsync(world.Tenant.Id, null, InvoicingJobTypes.InvoiceDueScan, "{}", "characterization-scan", cancellation.Token));
            }
            var failed = Assert.Single(failing.Saves);
            Assert.True(failed.Cancellable);
            Assert.Contains("INVOICE_DUE_REVIEW", failed.AddedIssueCodes);
            Assert.Contains(InvoiceProviderRejectionPolicy.RejectedWatchUnreadableCode, failed.AddedIssueCodes);
            Assert.False(await ReadAsync(read => read.OperationalIssues.AnyAsync(item => item.TenantId == world.Tenant.Id)));
            Assert.False(await ReadAsync(read => read.PanelNotifications.AnyAsync(item => item.TenantId == world.Tenant.Id && item.ClientKey.StartsWith(stem))));
            Assert.DoesNotContain(await WatchJobsAsync(world, invoice.Id), job => job.JobDedupKey.EndsWith(":20261211", StringComparison.Ordinal));

            // The retry: one save, the overdue invoice counted once, the marker stored and the owner told once.
            var saves = new RecordingSaves();
            await ScanAsync(world, now, fixture.CreateContextWith(saves), cancellation.Token);
            Assert.True(Assert.Single(saves.Saves).Cancellable);
            var due = await ReadAsync(read => read.OperationalIssues.AsNoTracking().SingleAsync(item => item.TenantId == world.Tenant.Id && item.DedupeKey == $"invoice-due:{overdue.Id:N}"));
            Assert.Equal((1, now), (due.OccurrenceCount, due.LastSeenAt));
            var marker = await ReadAsync(read => read.OperationalIssues.AsNoTracking().SingleAsync(item => item.TenantId == world.Tenant.Id && item.DedupeKey == markerKey));
            Assert.Equal(1, marker.OccurrenceCount);
            Assert.Single(await ReadAsync(read => read.PanelNotifications.AsNoTracking().Where(item => item.TenantId == world.Tenant.Id && item.ClientKey.StartsWith(stem)).ToListAsync()));
            Assert.Single(await WatchJobsAsync(world, invoice.Id), job => job.JobDedupKey.EndsWith(":20261211", StringComparison.Ordinal));
        }, db =>
        {
            db.Invoices.AddRange(invoice, overdue);
            db.AuditLogs.Add(ReplacedAudit(world.Tenant.Id, invoice.Id, now.AddDays(-5)));
            db.IntegrationJobs.AddRange(
                PastWatchRead(world, invoice.Id, JobStatus.Dead, "20261208", now.AddDays(-3)),
                PastWatchRead(world, invoice.Id, JobStatus.Dead, "20261209", now.AddDays(-2)),
                PastWatchRead(world, invoice.Id, JobStatus.Dead, "20261210", now.AddDays(-1)));
        });
    }

    // The watch's marker issue as a scan stored it at the given time.
    private static OperationalIssue WatchMarker(World world, Guid invoiceId, IssueStatus status, DateTimeOffset at) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = world.Tenant.Id,
        DedupeKey = $"invoice-rejected-watch-unreadable:{invoiceId:N}",
        Code = InvoiceProviderRejectionPolicy.RejectedWatchUnreadableCode,
        Summary = "Yerine yenisi kesilen, E-Faturam'ın reddettiği bir faturanın günlük durum okuması üst üste yapılamadı.",
        Status = status,
        FirstSeenAt = at,
        LastSeenAt = at,
        OccurrenceCount = 1
    };

    // A bell notice of the record's "result unknown" stem (the watch's), as the owner left it.
    private static PanelNotification WatchNotice(World world, Guid invoiceId, string severity, DateTimeOffset at, bool read = false) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = world.Tenant.Id,
        ClientKey = InvoiceProblemNoticePolicy.KeyStem(invoiceId, InvoiceProblemNoticePolicy.State.ResultUnknown) + "1",
        Severity = severity,
        Category = "INVOICE",
        Title = "characterization",
        Message = "characterization",
        CreatedAt = at,
        UpdatedAt = at,
        ReadAt = read ? at : null,
        DismissedAt = read ? at : null
    };

    private Task<List<PanelNotification>> WatchNoticesAsync(World world, Guid invoiceId) => ReadAsync(read => read.PanelNotifications.AsNoTracking()
        .Where(item => item.TenantId == world.Tenant.Id && item.ClientKey.StartsWith(InvoiceProblemNoticePolicy.KeyStem(invoiceId, InvoiceProblemNoticePolicy.State.ResultUnknown)))
        .OrderBy(item => item.ClientKey).ToListAsync());

    // The owner's notice is written after the scan's save and a failure there is swallowed (InvoiceProblemNotices.RecordAsync),
    // so a marker can stand without its notice (the write failed, or the process ended between the two). The next scan
    // writes it then, once: the marker is open and younger than NoticeRetryWindow, and no notice of the watch was written
    // since the marker. A notice of the same stem from before the marker (the record's earlier life) does not count.
    [PostgreSqlFact]
    public async Task Watch_AMarkerStoredWithoutItsNotice_IsAnnouncedOnTheNextScan_Once()
    {
        Assert.True(InvoiceRejectedReplacementWatch.NoticeRetryWindow < PanelNotificationPolicy.Retention);
        foreach (var olderNotice in new[] { false, true })
        {
            var world = NewWorld($"ic-watch-lost-notice-{olderNotice}");
            var invoice = ReplacedRefused(world);
            var now = WatchLastSecondOfDay;
            var markerAt = now.AddHours(-1);
            await WithWorldAsync(world, async () =>
            {
                await ScanAsync(world, now);
                var notices = await WatchNoticesAsync(world, invoice.Id);
                Assert.Equal(olderNotice ? 2 : 1, notices.Count);
                var told = notices[^1];
                Assert.Contains("üç gündür", told.Message, StringComparison.Ordinal);
                Assert.Equal(PanelNotificationSeverities.Warning, told.Severity);
                // The marker is not touched.
                var marker = await ReadAsync(read => read.OperationalIssues.AsNoTracking().SingleAsync(item => item.TenantId == world.Tenant.Id && item.Code == InvoiceProviderRejectionPolicy.RejectedWatchUnreadableCode));
                Assert.Equal((IssueStatus.Open, 1, markerAt, markerAt), (marker.Status, marker.OccurrenceCount, marker.FirstSeenAt, marker.LastSeenAt));

                // The next scan (today's read failed too): the notice stands, the owner is not told twice.
                await ReadAsync(read => read.IntegrationJobs.Where(job => job.TenantId == world.Tenant.Id && job.Status == JobStatus.Pending).ExecuteUpdateAsync(setter => setter.SetProperty(job => job.Status, JobStatus.Dead)));
                await ScanAsync(world, now.AddMinutes(5));
                Assert.Equal(olderNotice ? 2 : 1, (await WatchNoticesAsync(world, invoice.Id)).Count);
            }, db =>
            {
                db.Invoices.Add(invoice);
                db.AuditLogs.Add(ReplacedAudit(world.Tenant.Id, invoice.Id, now.AddDays(-5)));
                db.IntegrationJobs.AddRange(
                    PastWatchRead(world, invoice.Id, JobStatus.Dead, "20261208", now.AddDays(-3)),
                    PastWatchRead(world, invoice.Id, JobStatus.Dead, "20261209", now.AddDays(-2)),
                    PastWatchRead(world, invoice.Id, JobStatus.Dead, "20261210", now.AddDays(-1)));
                db.OperationalIssues.Add(WatchMarker(world, invoice.Id, IssueStatus.Open, markerAt));
                if (olderNotice) db.PanelNotifications.Add(WatchNotice(world, invoice.Id, PanelNotificationSeverities.Info, now.AddDays(-6)));
            });
        }
    }

    // A notice the owner read, dismissed or marked handled (it closed) is never raised again, nor one whose marker the owner
    // acknowledged or resolved, nor one whose marker is older than the retry window (its notice may have been purged).
    [PostgreSqlFact]
    public async Task Watch_ANoticeTheOwnerSawOrClosed_OrAnOldOrSettledMarker_IsNotRaisedAgain()
    {
        var now = WatchLastSecondOfDay;
        var cases = new (string Name, IssueStatus MarkerStatus, DateTimeOffset MarkerAt, string? NoticeSeverity, bool Seen)[]
        {
            ("closed", IssueStatus.Open, now.AddHours(-1), PanelNotificationSeverities.Info, false),
            ("read-dismissed", IssueStatus.Open, now.AddHours(-1), PanelNotificationSeverities.Warning, true),
            ("acknowledged", IssueStatus.Acknowledged, now.AddHours(-1), null, false),
            ("resolved", IssueStatus.Resolved, now.AddHours(-1), null, false),
            ("old-marker", IssueStatus.Open, now - InvoiceRejectedReplacementWatch.NoticeRetryWindow - TimeSpan.FromSeconds(1), null, false),
        };
        foreach (var (name, markerStatus, markerAt, noticeSeverity, seen) in cases)
        {
            var world = NewWorld($"ic-watch-seen-{name}");
            var invoice = ReplacedRefused(world);
            await WithWorldAsync(world, async () =>
            {
                await ScanAsync(world, now);
                var notices = await WatchNoticesAsync(world, invoice.Id);
                if (noticeSeverity is null) Assert.Empty(notices);
                else Assert.Equal((noticeSeverity, seen), (Assert.Single(notices).Severity, Assert.Single(notices).ReadAt is not null));
                var marker = await ReadAsync(read => read.OperationalIssues.AsNoTracking().SingleAsync(item => item.TenantId == world.Tenant.Id && item.Code == InvoiceProviderRejectionPolicy.RejectedWatchUnreadableCode));
                Assert.Equal((markerStatus, 1), (marker.Status, marker.OccurrenceCount));
            }, db =>
            {
                db.Invoices.Add(invoice);
                db.AuditLogs.Add(ReplacedAudit(world.Tenant.Id, invoice.Id, now.AddDays(-5)));
                db.IntegrationJobs.AddRange(
                    PastWatchRead(world, invoice.Id, JobStatus.Dead, "20261208", now.AddDays(-3)),
                    PastWatchRead(world, invoice.Id, JobStatus.Dead, "20261209", now.AddDays(-2)),
                    PastWatchRead(world, invoice.Id, JobStatus.Dead, "20261210", now.AddDays(-1)));
                db.OperationalIssues.Add(WatchMarker(world, invoice.Id, markerStatus, markerAt));
                if (noticeSeverity is not null) db.PanelNotifications.Add(WatchNotice(world, invoice.Id, noticeSeverity, markerAt, seen));
            });
        }
    }

    private sealed record SaveSeen(bool Cancellable, IReadOnlyList<string> AddedIssueCodes);

    private sealed class RecordingSaves : SaveChangesInterceptor
    {
        public List<SaveSeen> Saves { get; } = [];

        // The scan's last save (the one with the scan's token) fails, as a scan cut short there does.
        public bool FailCancellableSave { get; init; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Saves.Add(new(cancellationToken.CanBeCanceled, eventData.Context!.ChangeTracker.Entries<OperationalIssue>()
                .Where(entry => entry.State == EntityState.Added).Select(entry => entry.Entity.Code).ToList()));
            if (FailCancellableSave && cancellationToken.CanBeCanceled) throw new InvalidOperationException("The scan fails at its last save.");
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class WatchClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
