using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Application.Tests;

// The rows the worker's sweeps act on, for one tenant of TenantWorld: what each sweep looks for, in the state it looks for. The generic
// rows of TenantWorld are found by the reads that list; these take a sweep into the part it does for one tenant. Unfinished says what a
// pass must have left of them: nothing.
internal static class TenantSweepRows
{
    private static readonly JobStatus[] Ended = [JobStatus.Dead, JobStatus.Succeeded];

    public static async Task SeedAsync(AppDbContext db, Guid tenant, DateTimeOffset now)
    {
        var trendyol = await db.PlatformConnections.Where(x => x.TenantId == tenant && x.PlatformCode == PlatformCodes.Trendyol).Select(x => x.Id).SingleAsync();
        var product = await db.Products.Where(x => x.TenantId == tenant).Select(x => x.Id).FirstAsync();
        var offer = await db.ChannelOffers.AsNoTracking().FirstAsync(x => x.TenantId == tenant);
        var package = await db.ShipmentPackages.FirstAsync(x => x.TenantId == tenant);
        var claim = await db.ReturnClaims.FirstAsync(x => x.TenantId == tenant);
        var user = await db.Users.Select(x => x.Id).FirstAsync();
        package.Status = ShipmentPackageStatus.Shipped;
        claim.Status = ReturnClaimStatus.Approved;

        // ExternalEffectSweep: a check stopped by the connection (runs again), three spent checks (closed and told), an old one without its
        // context (closed). ExternalEffectIssues: a problem whose package moved on. ExternalEffectReviewClosure: a check waiting for a
        // problem that is closed.
        ExternalEffectRecord Effect(string key, string? action, DateTimeOffset at) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            EffectType = MarketplaceJobTypes.ExternalEffectReconcile,
            IdempotencyKey = $"sweep:{key}",
            CreatedAt = at,
            SentAt = at,
            ConnectionId = action is null ? null : trendyol,
            TargetId = action is null ? null : claim.Id,
            Action = action
        };
        var (blocked, spent, old, settled) = (Effect("blocked", "PICKING", now.AddHours(-3)), Effect("spent", "RETURN_APPROVE", now.AddHours(-3)), Effect("old", null, now.AddDays(-9)), Effect("settled", "PICKING", now.AddHours(-3)));
        settled.CompletedAt = now.AddHours(-1);
        settled.Outcome = ExternalEffectReconcilePolicy.UnresolvedOutcome;
        db.ExternalEffectRecords.AddRange(blocked, spent, old, settled);
        await Job(MarketplaceJobTypes.ExternalEffectReconcile, ExternalEffectReconcilePolicy.JobDedupKey(blocked.Id), JobStatus.Blocked, ExternalEffectSweep.ConnectionBlockCodes[0]);
        foreach (var key in ExternalEffectSweep.VerificationKeys(spent.Id)) await Job(MarketplaceJobTypes.ExternalEffectReconcile, key, JobStatus.Dead, "TIMEOUT");
        await Job(MarketplaceJobTypes.ExternalEffectReconcile, ExternalEffectReconcilePolicy.JobDedupKey(settled.Id), JobStatus.ManualReview, ReturnPendingStockPolicy.UnresolvedCode);
        Issue(ExternalEffectIssues.Key(settled), ReturnPendingStockPolicy.UnresolvedCode).Status = IssueStatus.Resolved;
        Issue("sweep:return-decided", ReturnPendingStockPolicy.NotAppliedCode).Subject = $"RETURN_APPROVE:{claim.Id:N}:";
        Issue("sweep:package-left", ReturnPendingStockPolicy.NotAppliedCode).Subject = $"PICKING:{package.Id:N}:";

        // BackgroundRunSweep: a run with nothing open, one whose item lost its job, one whose unknown item is known now, an invoice run.
        Run(BackgroundRunKinds.ReturnBulkApprove, BackgroundRunStatuses.Running, null, now);
        var lost = await Job(MarketplaceJobTypes.ReturnBulkAction, "sweep:lost", JobStatus.Cancelled);
        Run(BackgroundRunKinds.ReturnBulkApprove, BackgroundRunStatuses.Running, BackgroundRunItemStatuses.Queued, now).JobId = lost.Id;
        var known = Run(BackgroundRunKinds.ReturnBulkApprove, BackgroundRunStatuses.Completed, BackgroundRunItemStatuses.Unknown, now);
        known.CompletedAt = now.AddHours(-1);
        db.ReturnDecisions.Add(new ReturnDecision { Id = Guid.CreateVersion7(), TenantId = tenant, ClaimId = claim.Id, Action = "APPROVE", IdempotencyKey = $"{ReturnBulkActionPolicy.ItemKeyPrefix(known.Id)}:a1", Status = "SUCCEEDED", ActorUserId = user, CreatedAt = now.AddHours(-2) });
        db.PanelNotifications.Add(new PanelNotification { Id = Guid.CreateVersion7(), TenantId = tenant, ClientKey = BackgroundRunPolicy.NoticeKey(known.RunId), Severity = "warning", Category = "x", Title = "x", Message = "x", CreatedAt = now.AddHours(-1) });
        Run(InvoiceRunPolicy.Issue, BackgroundRunStatuses.Running, null, now.AddDays(-4));

        // RunningSendNotices: a send the owner started, ended without a browser following it. PriceStockSendLogRepair: its open log row.
        var send = await Job(MarketplaceJobTypes.PriceInventorySync, "sweep:send", JobStatus.Succeeded);
        send.TriggerType = RunningSendPolicy.UserTrigger;
        db.PriceStockSendLogs.Add(new PriceStockSendLog { Id = Guid.CreateVersion7(), TenantId = tenant, ConnectionId = trendyol, PlatformCode = PlatformCodes.Trendyol, JobId = send.Id, VariantId = offer.VariantId, OfferId = offer.Id, Barcode = "x", Currency = "TRY", Trigger = "x", Result = PriceStockSendResults.Submitted, CreatedAt = now.AddHours(-2) });

        // The failures a later success of the same read or send answers (ScheduledReadSupersession, ProductWriteSupersession, PublicationJobSupersession).
        foreach (var (type, key, payload) in new[]
                 {
                     (MarketplaceJobTypes.OrderSync, "scheduled:orders:sweep:", "{}"),
                     (MarketplaceJobTypes.ReferenceSync, "sweep:reference:", """{"resourceType":"BRANDS"}"""),
                     (MarketplaceJobTypes.ProductUpdate, "sweep:update:", $$"""{"ProductId":"{{product}}"}"""),
                 })
            foreach (var status in Ended) (await Job(type, $"{key}{(int)status}", status)).PayloadJson = payload;

        // The problem records the daily upkeep judges by what they are about.
        Issue($"package-quantity:{trendyol}:gone:1", OperationalIssueRetentionService.PackageQuantityRejectedCode).LastSeenAt = now.AddDays(-30);
        Issue(FullStockReconcileIssues.Key(trendyol), FullStockReconcileIssues.Code).ConnectionId = trendyol;
        Issue(LaneWaitTargets.IssueKey("a lane of an earlier model"), LaneWaitTargets.IssueCode);
        var stalled = Issue("read-stalled:sweep", "READ_STALLED");
        (stalled.Kind, stalled.ConnectionId) = (OperationalIssueKinds.ReadStalled, trendyol);
        var marked = Issue(PriceInventoryOfferIssues.Key(trendyol, offer.VariantId), PriceStockOfferIssueCodes.ChannelOfferInvalid);
        (marked.Status, marked.Summary, marked.LastSeenAt, marked.ResolvedAt) = (IssueStatus.Resolved, OfferIssueNoProblem.MarkStart, now.AddYears(-1), now.AddYears(-1));

        // An order notification address that works, for the scheduler's "is it healthy".
        await db.WebhookSubscriptions.Where(x => x.TenantId == tenant).ExecuteUpdateAsync(set => set.SetProperty(x => x.ExternalSubscriptionId, "1").SetProperty(x => x.LastReceivedAt, now));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        async Task<IntegrationJob> Job(string type, string key, JobStatus status, string? error = null)
        {
            var job = JobEnqueuer.Add(db, new IntegrationJobRequest(tenant, trendyol, type, "{}", key, $"sweep:{key}", now.AddHours(-2)));
            (job.Status, job.CreatedAt, job.LastErrorCode, job.AttemptCount) = (status, now.AddHours(status == JobStatus.Succeeded ? -2 : -3), error, 1);
            if (status is not JobStatus.Blocked) job.CompletedAt = now.AddHours(-1);
            await Task.CompletedTask;
            return job;
        }
        OperationalIssue Issue(string key, string code)
        {
            var issue = new OperationalIssue { Id = Guid.CreateVersion7(), TenantId = tenant, DedupeKey = key, Code = code, Summary = "x", Status = IssueStatus.Open, FirstSeenAt = now.AddDays(-1), LastSeenAt = now.AddHours(-1), OccurrenceCount = 1 };
            db.OperationalIssues.Add(issue);
            return issue;
        }
        BackgroundRunItem Run(string kind, string status, string? itemStatus, DateTimeOffset at)
        {
            var run = new BackgroundRun { Id = Guid.CreateVersion7(), TenantId = tenant, ActorUserId = user, Kind = kind, Title = "x", Status = status, Total = 1, CreatedAt = at, CompletedAt = status == BackgroundRunStatuses.Completed ? at : null };
            db.Add(run);
            var item = new BackgroundRunItem { Id = Guid.CreateVersion7(), TenantId = tenant, RunId = run.Id, SubjectType = ReturnBulkActionPolicy.SubjectType, SubjectId = claim.Id, Label = "x", CommandJson = "{}", SnapshotJson = "{}", Attempt = 1, Status = itemStatus ?? "", CreatedAt = at.AddHours(-1) };
            if (itemStatus is not null) db.Add(item);
            return item;
        }
    }

    // What the passes left undone for the tenant, by name.
    public static async Task<List<string>> UnfinishedAsync(AppDbContext db, Guid tenant)
    {
        var left = new List<string>();
        var types = new[] { MarketplaceJobTypes.OrderSync, MarketplaceJobTypes.ReferenceSync, MarketplaceJobTypes.ProductUpdate };
        void Left(string what, bool still) { if (still) left.Add(what); }
        Left("an effect without an outcome", await db.ExternalEffectRecords.AnyAsync(x => x.TenantId == tenant && x.CompletedAt == null && (x.IdempotencyKey == "sweep:spent" || x.IdempotencyKey == "sweep:old")));
        Left("a check stopped by its connection", await db.IntegrationJobs.AnyAsync(x => x.TenantId == tenant && x.JobType == MarketplaceJobTypes.ExternalEffectReconcile && x.Status == JobStatus.Blocked));
        Left("a check whose problem is closed", await db.IntegrationJobs.AnyAsync(x => x.TenantId == tenant && x.JobType == MarketplaceJobTypes.ExternalEffectReconcile && x.Status == JobStatus.ManualReview));
        Left("a problem that is over", await db.OperationalIssues.AnyAsync(x => x.TenantId == tenant && x.Status != IssueStatus.Resolved && (x.DedupeKey.StartsWith("sweep:") || x.DedupeKey.StartsWith("package-quantity:"))));
        Left("a problem not told", await db.OperationalIssues.AnyAsync(x => x.TenantId == tenant && x.DedupeKey == "read-stalled:sweep" && x.NotifiedOpenCount == 0));
        Left("an alert of an earlier lane", await db.OperationalIssues.AnyAsync(x => x.TenantId == tenant && x.Code == LaneWaitTargets.IssueCode && x.DedupeKey.Contains("earlier model") && x.Status != IssueStatus.Resolved));
        Left("a run", await db.Set<BackgroundRun>().AnyAsync(x => x.TenantId == tenant && x.Title == "x" && x.Status == BackgroundRunStatuses.Running));
        Left("a run's item", await db.Set<BackgroundRunItem>().AnyAsync(x => x.TenantId == tenant && x.Label == "x" && (x.Status == BackgroundRunItemStatuses.Queued || x.Status == BackgroundRunItemStatuses.Unknown)));
        Left("a send not told", !await db.PanelNotifications.AnyAsync(x => x.TenantId == tenant && x.ClientKey.StartsWith(RunningSendNoticePolicy.KeyPrefix)));
        Left("a send log row", await db.PriceStockSendLogs.AnyAsync(x => x.TenantId == tenant && x.Barcode == "x" && x.Result == PriceStockSendResults.Submitted));
        Left("a failure answered by a later success", await db.IntegrationJobs.AnyAsync(x => x.TenantId == tenant && x.Status == JobStatus.Dead && types.Contains(x.JobType) && (x.JobDedupKey.StartsWith("sweep:") || x.JobDedupKey.StartsWith("scheduled:orders:sweep:"))));
        return left;
    }
}
