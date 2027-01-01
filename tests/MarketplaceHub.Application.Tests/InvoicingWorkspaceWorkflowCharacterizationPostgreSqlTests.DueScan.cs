using System.Security.Cryptography;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Characterization of the invoice due scan's own bodies (ScanDue, FillMissingIssueDeadlines, the delivery recovery, the
// delivery retries, the closing of delivery jobs settled elsewhere) and of the follow-up delivery queue it shares with the
// document fetch (QueueMarketplaceDeliveryAfterDocument), written before they left InvoicingJobProcessor (I-d) and kept
// unchanged through the move. Every test runs the job as the worker does (ProcessAsync) on a fixed clock and pins the jobs
// queued (key, payload, correlation, priority, trigger, connection), the issues, the owner's notices and the saves.
public sealed partial class InvoicingWorkspaceWorkflowCharacterizationPostgreSqlTests
{
    private static readonly Dictionary<string, string?> WritesOff = new();

    // A job queued without a trigger of its own reads "scheduled" (IntegrationJobMetadataPolicy.Stamp, invoice job types);
    // EnqueueAutomaticJob's follow-ups say "user".

    // A whole second (the database keeps microseconds; a whole second compares exactly after the round trip).
    private DateTimeOffset ScanNow() => DateTimeOffset.FromUnixTimeSeconds(fixture.Now.ToUnixTimeSeconds());

    private async Task<RecordingSaves> DueScanAsync(World world, DateTimeOffset now, IDictionary<string, string?> configuration)
    {
        var saves = new RecordingSaves();
        using var cancellation = new CancellationTokenSource();
        await using var db = fixture.CreateContextWith(saves);
        var processor = InvoicingJobProcessorGraph.Create(db, null!, null!, null!, new WatchClock(now), new ConfigurationBuilder().AddInMemoryCollection(configuration).Build(), world.Protection);
        Assert.True((await processor.ProcessAsync(world.Tenant.Id, null, InvoicingJobTypes.InvoiceDueScan, "{}", "characterization-due-scan", cancellation.Token)).Succeeded);
        return saves;
    }

    // The scan stored everything in its one last save, made with the scan's token.
    private static void AssertOneScanSave(RecordingSaves saves, params string[] addedIssueCodes)
    {
        var save = Assert.Single(saves.Saves);
        Assert.True(save.Cancellable);
        Assert.Equal(addedIssueCodes, save.AddedIssueCodes);
    }

    private Task<List<IntegrationJob>> TenantJobsAsync(World world, string jobType) => ReadAsync(read => read.IntegrationJobs.AsNoTracking()
        .Where(job => job.TenantId == world.Tenant.Id && job.JobType == jobType).OrderBy(job => job.JobDedupKey).ToListAsync());

    private Task<Invoice> StoredInvoiceAsync(Guid invoiceId) => ReadAsync(read => read.Invoices.AsNoTracking().SingleAsync(item => item.Id == invoiceId));

    private Task<int> NoticeCountAsync(World world) => ReadAsync(read => read.PanelNotifications.CountAsync(item => item.TenantId == world.Tenant.Id));

    private Task<int> OutboxCountAsync(World world) => ReadAsync(read => read.IntegrationOutboxEvents.CountAsync(item => item.TenantId == world.Tenant.Id));

    private static (FileAsset Asset, InvoiceDocument Document) StoredPdf(World world, Invoice invoice, string? permanentUrl, byte[]? content = null)
    {
        var hash = Convert.ToHexString(SHA256.HashData(content ?? [1, 2, 3]));
        var asset = new FileAsset
        {
            Id = Guid.CreateVersion7(),
            TenantId = world.Tenant.Id,
            Classification = "INVOICE_DOCUMENT",
            RelativePath = "characterization/invoice.pdf",
            MimeType = "application/pdf",
            SizeBytes = 3,
            Sha256 = hash,
            Status = "ACTIVE",
            CreatedAt = invoice.CreatedAt
        };
        var document = new InvoiceDocument
        {
            Id = Guid.CreateVersion7(),
            TenantId = world.Tenant.Id,
            InvoiceId = invoice.Id,
            DocumentType = "PDF",
            FileAssetId = asset.Id,
            Sha256 = hash,
            PermanentUrl = permanentUrl,
            CreatedAt = invoice.CreatedAt
        };
        return (asset, document);
    }

    private static MarketplaceDeliveryState DeliveryState(World world, Invoice invoice, ShipmentPackage package, string status, DateTimeOffset updatedAt, long version = 1) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = world.Tenant.Id,
        InvoiceId = invoice.Id,
        ConnectionId = package.ConnectionId,
        PackageId = package.Id,
        AttemptNumber = 1,
        ExternalIdempotencyKey = $"characterization-delivery:{Guid.NewGuid():N}",
        RequestHash = "characterization",
        DeliveryType = "LINK",
        Status = status,
        CreatedAt = updatedAt,
        UpdatedAt = updatedAt,
        Version = version
    };

    // A delivery job of the invoice in the given state; packageId adds the package to its payload as a package-level job.
    private IntegrationJob DeliveryJob(World world, Guid invoiceId, JobStatus status, DateTimeOffset createdAt, Guid? packageId = null)
    {
        var payload = packageId is { } package ? $"{{\"invoiceId\":\"{invoiceId}\",\"packageId\":\"{package}\"}}" : $"{{\"invoiceId\":\"{invoiceId}\"}}";
        var job = IntegrationJobFactory.New(new IntegrationJobRequest(world.Tenant.Id, world.Marketplace.Id, InvoicingJobTypes.MarketplaceDelivery, payload,
            $"{InvoicingJobTypes.MarketplaceDelivery}:{invoiceId}:characterization-{Guid.NewGuid():N}", "characterization", createdAt)
        { CreatedAt = createdAt });
        job.Status = status;
        return job;
    }

    // ---- FillMissingIssueDeadlines ----

    [PostgreSqlFact]
    public async Task DueScan_FillsAMissingIssueDeadline_FromTheFirstDeliveredTargetPackage_AndLeavesTheVersion()
    {
        var world = NewWorld("id-deadline");
        var now = ScanNow();
        world.Package.StatusOccurredAt = now.AddDays(-1);
        var early = NewPackage(world.Tenant.Id, world.Marketplace.Id, world.Order.Id, "id-deadline-early", 60m);
        early.StatusOccurredAt = now.AddDays(-3);
        var shipped = NewPackage(world.Tenant.Id, world.Marketplace.Id, world.Order.Id, "id-deadline-shipped", 60m, ShipmentPackageStatus.Shipped);
        var cancelledPackage = NewPackage(world.Tenant.Id, world.Marketplace.Id, world.Order.Id, "id-deadline-cancelled", 60m, ShipmentPackageStatus.Cancelled);
        cancelledPackage.StatusOccurredAt = now.AddDays(-20);
        Invoice Draft(Guid? packageId = null, InvoiceStatus status = InvoiceStatus.Draft, bool issued = false)
        {
            var invoice = NewInvoice(world, status, issued: issued);
            invoice.PackageId = packageId;
            // Many sale invoices of one order: the one-per-order index (OrderFiscalGuarded) is left out of this world.
            invoice.OrderFiscalGuarded = false;
            return invoice;
        }
        var orderLevel = Draft();
        var ownPackage = Draft(world.Package.Id);
        var onShipped = Draft(shipped.Id);
        var onCancelledPackage = Draft(cancelledPackage.Id);
        var cancelled = Draft(status: InvoiceStatus.Cancelled);
        var cancelledLocal = Draft(status: InvoiceStatus.CancelledLocal);
        var rejected = Draft(status: InvoiceStatus.Rejected);
        // Issued and delivered: the delivery retry has nothing to do for it, so the scan queues no job in this world.
        var issued = Draft(status: InvoiceStatus.Completed, issued: true);
        var notSale = Draft();
        notSale.SequencePurpose = "RETURN";
        var alreadySet = Draft();
        alreadySet.DueAt = now.AddDays(30);
        Invoice[] all = [orderLevel, ownPackage, onShipped, onCancelledPackage, cancelled, cancelledLocal, rejected, issued, notSale, alreadySet];
        await WithWorldAsync(world, async () =>
        {
            var before = (await ReadAsync(read => read.Invoices.AsNoTracking().Where(item => item.TenantId == world.Tenant.Id).ToListAsync())).ToDictionary(item => item.Id);
            var saves = await DueScanAsync(world, now, WritesOff);

            AssertOneScanSave(saves);
            var after = (await ReadAsync(read => read.Invoices.AsNoTracking().Where(item => item.TenantId == world.Tenant.Id).ToListAsync())).ToDictionary(item => item.Id);
            // An order-level draft takes the first delivered package of the order (a cancelled package is not read); a
            // package-level one its own package; InvoiceDueDays after the delivery.
            Assert.Equal(now.AddDays(-3).AddDays(DashboardMetricPolicy.InvoiceDueDays), after[orderLevel.Id].DueAt);
            Assert.Equal(now.AddDays(-1).AddDays(DashboardMetricPolicy.InvoiceDueDays), after[ownPackage.Id].DueAt);
            Assert.Equal(now.AddDays(30), after[alreadySet.Id].DueAt);
            foreach (var untouched in new[] { onShipped, onCancelledPackage, cancelled, cancelledLocal, rejected, issued, notSale })
                Assert.Null(after[untouched.Id].DueAt);
            // Only DueAt moves: the version, the time and every other column stay (the operator's If-Match stays valid).
            foreach (var invoice in all)
                Assert.Equal((before[invoice.Id].Version, before[invoice.Id].UpdatedAt, before[invoice.Id].Status, before[invoice.Id].LastErrorCode),
                    (after[invoice.Id].Version, after[invoice.Id].UpdatedAt, after[invoice.Id].Status, after[invoice.Id].LastErrorCode));
            Assert.False(await ReadAsync(read => read.OperationalIssues.AnyAsync(item => item.TenantId == world.Tenant.Id)));
            Assert.Equal(0, await NoticeCountAsync(world));
            Assert.Empty(await ReadAsync(read => read.IntegrationJobs.AsNoTracking().Where(item => item.TenantId == world.Tenant.Id).ToListAsync()));
        }, db =>
        {
            db.ShipmentPackages.AddRange(early, shipped, cancelledPackage);
            db.Invoices.AddRange(all);
        });
    }

    // The deadline is written at once (a guarded ExecuteUpdate, HookBypassInventory), not by the scan's save: a scan that fails
    // at its save leaves the filled deadline (and stores nothing else); the retry finds it filled and raises the issue once.
    [PostgreSqlFact]
    public async Task DueScan_AnOverdueDraft_GetsItsDeadlineAndItsIssueInOneScan_AndAFailedSaveKeepsTheDeadlineOnly()
    {
        var world = NewWorld("id-deadline-overdue");
        var now = ScanNow();
        world.Package.StatusOccurredAt = now.AddDays(-10);
        var draft = NewInvoice(world, InvoiceStatus.Draft, issued: false);
        var dueAt = now.AddDays(-10).AddDays(DashboardMetricPolicy.InvoiceDueDays);
        var key = $"invoice-due:{draft.Id:N}";
        await WithWorldAsync(world, async () =>
        {
            var failing = new RecordingSaves { FailCancellableSave = true };
            using (var cancellation = new CancellationTokenSource())
            await using (var db = fixture.CreateContextWith(failing))
            {
                var processor = InvoicingJobProcessorGraph.Create(db, null!, null!, null!, new WatchClock(now), new ConfigurationBuilder().Build(), world.Protection);
                await Assert.ThrowsAsync<InvalidOperationException>(() => processor.ProcessAsync(world.Tenant.Id, null, InvoicingJobTypes.InvoiceDueScan, "{}", "characterization-due-scan", cancellation.Token));
            }
            AssertOneScanSave(failing, "INVOICE_DUE_REVIEW");
            Assert.Equal(dueAt, (await StoredInvoiceAsync(draft.Id)).DueAt);
            Assert.False(await ReadAsync(read => read.OperationalIssues.AnyAsync(item => item.TenantId == world.Tenant.Id)));

            var saves = await DueScanAsync(world, now, WritesOff);
            AssertOneScanSave(saves, "INVOICE_DUE_REVIEW");
            var issue = await ReadAsync(read => read.OperationalIssues.AsNoTracking().SingleAsync(item => item.TenantId == world.Tenant.Id && item.DedupeKey == key));
            Assert.Equal(("INVOICE_DUE_REVIEW", "Vadesi geçen fatura manuel inceleme bekliyor.", IssueStatus.Open, now, now, 1),
                (issue.Code, issue.Summary, issue.Status, issue.FirstSeenAt, issue.LastSeenAt, issue.OccurrenceCount));
            Assert.Equal(0, await NoticeCountAsync(world));
        }, db => db.Invoices.Add(draft));
    }

    [PostgreSqlFact]
    public async Task DueScan_CountsAnOverdueInvoiceOnEveryScan_AndSkipsIssuedCancelledAndRejectedOnes()
    {
        var world = NewWorld("id-due");
        var now = ScanNow();
        Invoice Overdue(InvoiceStatus status, bool issued = false, int dueInDays = -1)
        {
            var invoice = NewInvoice(world, status, issued: issued);
            invoice.DueAt = now.AddDays(dueInDays);
            invoice.OrderFiscalGuarded = false;
            return invoice;
        }
        var overdue = Overdue(InvoiceStatus.Draft);
        var failedBeforeProvider = Overdue(InvoiceStatus.ValidationFailed);
        Invoice[] skipped =
        [
            Overdue(InvoiceStatus.Accepted, issued: true), Overdue(InvoiceStatus.Cancelled), Overdue(InvoiceStatus.CancelledLocal),
            Overdue(InvoiceStatus.Rejected), Overdue(InvoiceStatus.Draft, dueInDays: 1)
        ];
        await WithWorldAsync(world, async () =>
        {
            AssertOneScanSave(await DueScanAsync(world, now, WritesOff), "INVOICE_DUE_REVIEW", "INVOICE_DUE_REVIEW");
            var later = now.AddHours(1);
            AssertOneScanSave(await DueScanAsync(world, later, WritesOff));

            var issues = await ReadAsync(read => read.OperationalIssues.AsNoTracking().Where(item => item.TenantId == world.Tenant.Id).OrderBy(item => item.DedupeKey).ToListAsync());
            Assert.Equal(new[] { $"invoice-due:{overdue.Id:N}", $"invoice-due:{failedBeforeProvider.Id:N}" }.Order(StringComparer.Ordinal), issues.Select(item => item.DedupeKey));
            Assert.All(issues, issue => Assert.Equal((IssueStatus.Open, now, later, 2), (issue.Status, issue.FirstSeenAt, issue.LastSeenAt, issue.OccurrenceCount)));
            Assert.Equal(0, await NoticeCountAsync(world));
        }, db => db.Invoices.AddRange([overdue, failedBeforeProvider, .. skipped]));
    }

    // ---- QueuePendingMarketplaceDeliveryRecovery ----

    [PostgreSqlFact]
    public async Task Recovery_AnOpenDelivery_IsQueuedPerPackageAndBucket_OnlyWithBothWriteSwitches_AndCountsOneAttempt()
    {
        var world = NewWorld("id-recovery");
        var now = ScanNow();
        var invoice = NewInvoice(world, InvoiceStatus.MarketplaceFailed, "REMOTE_ERROR");
        var (asset, document) = StoredPdf(world, invoice, "https://documents.example.test/id-recovery.pdf");
        var state = DeliveryState(world, invoice, world.Package, "RETRYABLE_FAILURE", now.AddMinutes(-10), version: 3);
        await WithWorldAsync(world, async () =>
        {
            AssertOneScanSave(await DueScanAsync(world, now, WritesOff));
            Assert.Empty(await TenantJobsAsync(world, InvoicingJobTypes.MarketplaceDelivery));
            Assert.Equal((0, (DateTimeOffset?)null), ((await StoredInvoiceAsync(invoice.Id)).DeliveryRetryAttempts, (await StoredInvoiceAsync(invoice.Id)).DeliveryRetryNextAt));

            var before = await StoredInvoiceAsync(invoice.Id);
            AssertOneScanSave(await DueScanAsync(world, now, OpenWrites));
            var job = Assert.Single(await TenantJobsAsync(world, InvoicingJobTypes.MarketplaceDelivery));
            var bucket = now.ToUnixTimeSeconds() / 300;
            Assert.Equal($"INVOICE_MARKETPLACE_DELIVERY:{invoice.Id}:{world.Package.Id}:recovery:3:{bucket}", job.JobDedupKey);
            Assert.Equal($"{{\"invoiceId\":\"{invoice.Id}\",\"packageId\":\"{world.Package.Id}\"}}", job.PayloadJson);
            Assert.Equal($"invoice-delivery-recovery:{invoice.Id:N}:{world.Package.Id:N}", job.CorrelationId);
            Assert.Equal((world.Marketplace.Id, JobStatus.Pending, JobPriorityPolicy.ForUserLane(true), "scheduled", now),
                (job.ConnectionId, job.Status, job.Priority, job.TriggerType, job.AvailableAt));
            // One automatic attempt: the count goes up and the next waits 15 minutes; status, code and version stay.
            var after = await StoredInvoiceAsync(invoice.Id);
            Assert.Equal((1, now.AddMinutes(15)), (after.DeliveryRetryAttempts, after.DeliveryRetryNextAt));
            Assert.Equal((before.Status, before.LastErrorCode, before.Version, before.UpdatedAt), (after.Status, after.LastErrorCode, after.Version, after.UpdatedAt));

            // The next scan waits for the attempt's backoff: nothing new, nothing counted.
            AssertOneScanSave(await DueScanAsync(world, now.AddMinutes(5), OpenWrites));
            Assert.Single(await TenantJobsAsync(world, InvoicingJobTypes.MarketplaceDelivery));
            Assert.Equal(1, (await StoredInvoiceAsync(invoice.Id)).DeliveryRetryAttempts);
            Assert.Equal(0, await NoticeCountAsync(world));
        }, db => { db.Invoices.Add(invoice); db.FileAssets.Add(asset); db.InvoiceDocuments.Add(document); db.MarketplaceDeliveryStates.Add(state); });
    }

    [PostgreSqlFact]
    public async Task Recovery_AnAcceptedInvoiceNeverQueued_GetsOneFollowUpDeliveryJob_PerBucket()
    {
        var world = NewWorld("id-never-queued");
        var now = ScanNow();
        var invoice = NewInvoice(world, InvoiceStatus.Accepted);
        var (asset, document) = StoredPdf(world, invoice, "https://documents.example.test/id-never-queued.pdf");
        await WithWorldAsync(world, async () =>
        {
            AssertOneScanSave(await DueScanAsync(world, now, WritesOff));
            Assert.Empty(await TenantJobsAsync(world, InvoicingJobTypes.MarketplaceDelivery));

            var before = await StoredInvoiceAsync(invoice.Id);
            AssertOneScanSave(await DueScanAsync(world, now, OpenWrites));
            var job = Assert.Single(await TenantJobsAsync(world, InvoicingJobTypes.MarketplaceDelivery));
            Assert.Equal($"INVOICE_MARKETPLACE_DELIVERY:{invoice.Id}:never-queued:{now.ToUnixTimeSeconds() / 300}", job.JobDedupKey);
            Assert.Equal($"{{\"invoiceId\":\"{invoice.Id}\"}}", job.PayloadJson);
            Assert.Equal("scheduler-delivery-recovery", job.CorrelationId);
            Assert.Equal((world.Marketplace.Id, JobStatus.Pending, JobPriorityPolicy.ForFollowUp(null), "user", now),
                (job.ConnectionId, job.Status, job.Priority, job.TriggerType, job.AvailableAt));
            var after = await StoredInvoiceAsync(invoice.Id);
            Assert.Equal((before.Status, before.LastErrorCode, before.Version, before.DeliveryRetryAttempts, before.DeliveryRetryNextAt),
                (after.Status, after.LastErrorCode, after.Version, after.DeliveryRetryAttempts, after.DeliveryRetryNextAt));

            // The same bucket again, and the next bucket: the waiting job holds the invoice, no second one.
            AssertOneScanSave(await DueScanAsync(world, now, OpenWrites));
            AssertOneScanSave(await DueScanAsync(world, now.AddMinutes(5), OpenWrites));
            Assert.Single(await TenantJobsAsync(world, InvoicingJobTypes.MarketplaceDelivery));
            Assert.Equal(0, await NoticeCountAsync(world));
        }, db => { db.Invoices.Add(invoice); db.FileAssets.Add(asset); db.InvoiceDocuments.Add(document); });
    }

    // An order of two packages whose one delivery job stopped on the first package's confirmation: once that is confirmed, the second package
    // has no delivery row and no job. The recovery sends it on its own; a passive marketplace (writes off), a package whose last job was refused
    // and one with a job waiting stay as they are, and an invoice past the 14 days goes to review unsent.
    [PostgreSqlFact]
    public async Task Recovery_ThePackageADeliveryNeverReached_GetsAJobOfItsOwn_OnceTheFirstIsConfirmed()
    {
        var world = NewWorld("id-missed-package");
        var now = ScanNow();
        var second = NewPackage(world.Tenant.Id, world.Marketplace.Id, world.Order.Id, $"{world.Order.OrderNumber}-second", 60m);
        var cancelled = NewPackage(world.Tenant.Id, world.Marketplace.Id, world.Order.Id, $"{world.Order.OrderNumber}-cancelled", 60m);
        cancelled.Status = ShipmentPackageStatus.Cancelled;
        var invoice = NewInvoice(world, InvoiceStatus.MarketplacePending);
        var (asset, document) = StoredPdf(world, invoice, "https://documents.example.test/id-missed-package.pdf");
        var first = DeliveryState(world, invoice, world.Package, "CONFIRMATION_RETRYABLE", now.AddMinutes(-1), version: 3);
        await WithWorldAsync(world, async () =>
        {
            async Task<List<IntegrationJob>> ForSecond() => [.. (await TenantJobsAsync(world, InvoicingJobTypes.MarketplaceDelivery)).Where(job => job.PayloadJson.Contains(second.Id.ToString(), StringComparison.Ordinal))];

            // The first package still waits for its confirmation: the second has its turn after it.
            await DueScanAsync(world, now, OpenWrites);
            Assert.Empty(await ForSecond());
            await using (var db = fixture.CreateContext())
            {
                await db.IntegrationJobs.Where(job => job.TenantId == world.Tenant.Id).ExecuteDeleteAsync();
                await db.MarketplaceDeliveryStates.Where(row => row.Id == first.Id).ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, "CONFIRMED"));
                await db.Invoices.Where(row => row.Id == invoice.Id).ExecuteUpdateAsync(set => set.SetProperty(row => row.DeliveryRetryNextAt, (DateTimeOffset?)null).SetProperty(row => row.DeliveryRetryAttempts, 0));
            }

            await DueScanAsync(world, now, WritesOff);
            Assert.Empty(await TenantJobsAsync(world, InvoicingJobTypes.MarketplaceDelivery));

            await using (var db = fixture.CreateContext()) await db.Invoices.Where(row => row.Id == invoice.Id).ExecuteUpdateAsync(set => set.SetProperty(row => row.IssuedAt, now.AddDays(-15)));
            await DueScanAsync(world, now, OpenWrites);
            Assert.Empty(await TenantJobsAsync(world, InvoicingJobTypes.MarketplaceDelivery));
            var old = await StoredInvoiceAsync(invoice.Id);
            Assert.Equal((InvoiceStatus.ManualReview, InvoiceMarketplaceRetryPolicy.AutomaticRecoveryExhausted), (old.Status, old.LastErrorCode));
            await using (var db = fixture.CreateContext())
                await db.Invoices.Where(row => row.Id == invoice.Id).ExecuteUpdateAsync(set => set.SetProperty(row => row.IssuedAt, now.AddHours(-1))
                    .SetProperty(row => row.Status, InvoiceStatus.MarketplacePending).SetProperty(row => row.LastErrorCode, (string?)null).SetProperty(row => row.UpdatedAt, now.AddHours(-1)));

            // Its last job was refused: the owner sends it.
            var refused = DeliveryJob(world, invoice.Id, JobStatus.Blocked, now.AddMinutes(-30));
            await using (var db = fixture.CreateContext()) { db.IntegrationJobs.Add(refused); await db.SaveChangesAsync(); }
            await DueScanAsync(world, now, OpenWrites);
            Assert.Equal(refused.Id, Assert.Single(await TenantJobsAsync(world, InvoicingJobTypes.MarketplaceDelivery)).Id);
            await using (var db = fixture.CreateContext())
                Assert.Equal((InvoiceDeliveryRetryNeed.None, InvoiceDeliveryRetryNeed.Deliver), (await InvoiceDeliveryRetryReader.LoadAsync(db, world.Tenant.Id, [invoice.Id], now, CancellationToken.None))[invoice.Id] is var entry ? (entry.Need, entry.OwnerNeed) : default);
            await using (var db = fixture.CreateContext()) await db.IntegrationJobs.Where(job => job.Id == refused.Id).ExecuteDeleteAsync();

            AssertOneScanSave(await DueScanAsync(world, now, OpenWrites));
            var job = Assert.Single(await TenantJobsAsync(world, InvoicingJobTypes.MarketplaceDelivery));
            Assert.Equal($"{{\"invoiceId\":\"{invoice.Id}\",\"packageId\":\"{second.Id}\"}}", job.PayloadJson);
            Assert.Equal((world.Marketplace.Id, JobStatus.Pending), (job.ConnectionId, job.Status));
            Assert.Equal((1, now.AddMinutes(15)), ((await StoredInvoiceAsync(invoice.Id)).DeliveryRetryAttempts, (await StoredInvoiceAsync(invoice.Id)).DeliveryRetryNextAt));

            // While that job waits no second one is queued, also once the backoff is over.
            await DueScanAsync(world, now.AddMinutes(5), OpenWrites);
            await DueScanAsync(world, now.AddMinutes(20), OpenWrites);
            Assert.Single(await TenantJobsAsync(world, InvoicingJobTypes.MarketplaceDelivery));
            Assert.Equal(InvoiceStatus.MarketplacePending, (await StoredInvoiceAsync(invoice.Id)).Status);
        }, db =>
        {
            db.ShipmentPackages.AddRange(second, cancelled);
            db.Invoices.Add(invoice);
            db.FileAssets.Add(asset);
            db.InvoiceDocuments.Add(document);
            db.MarketplaceDeliveryStates.Add(first);
        });
    }

    // What a read of the order makes of a delivered invoice: Shopify's fulfilled remainder is no package it waits for, and a package a later
    // split added does not reopen a completed one.
    [PostgreSqlFact]
    public async Task ADeliveredInvoice_IsCompleteWithoutTheFulfilledRemainder_AndStaysSoWhenAPackageIsAdded()
    {
        var world = NewWorld("id-complete-stays");
        var now = ScanNow();
        var remainder = NewPackage(world.Tenant.Id, world.Marketplace.Id, world.Order.Id, $"order:{world.Order.OrderNumber}:remainder", 60m);
        (remainder.Status, remainder.RawStatus) = (ShipmentPackageStatus.New, ShipmentPackageSupersession.FulfilledRemainderRawStatus);
        var invoice = NewInvoice(world, InvoiceStatus.MarketplacePending);
        var confirmed = DeliveryState(world, invoice, world.Package, "CONFIRMED", now.AddMinutes(-10), version: 2);
        async Task<InvoiceStatus> ReadAsync()
        {
            await using var db = fixture.CreateContext();
            var stored = await db.Invoices.SingleAsync(row => row.Id == invoice.Id);
            await new DroppedInvoiceLinks(db, fixture.TimeProvider, null).UpdateOrderInvoiceDeliveryStatusAsync(stored, now, CancellationToken.None);
            await db.SaveChangesAsync();
            return stored.Status;
        }
        await WithWorldAsync(world, async () =>
        {
            Assert.Equal(InvoiceStatus.Completed, await ReadAsync());

            await using (var db = fixture.CreateContext())
            {
                db.ShipmentPackages.Add(NewPackage(world.Tenant.Id, world.Marketplace.Id, world.Order.Id, $"{world.Order.OrderNumber}-split", 60m));
                await db.SaveChangesAsync();
            }
            Assert.Equal(InvoiceStatus.Completed, await ReadAsync());

            // The split replaced the package it was delivered to: no current package has a row, the delivery made stands.
            await using (var db = fixture.CreateContext()) await db.ShipmentPackages.Where(row => row.ExternalPackageId == world.Order.OrderNumber + "-split" && row.TenantId == world.Tenant.Id).ExecuteUpdateAsync(set => set.SetProperty(row => row.OriginExternalPackageId, world.Package.ExternalPackageId));
            await using (var db = fixture.CreateContext()) Assert.DoesNotContain(world.Package.Id, await InvoiceDeliveryRecoveryRules.DeliveryTargetPackages(db, world.Tenant.Id, invoice).Select(row => row.Id).ToListAsync());
            Assert.Equal(InvoiceStatus.Completed, await ReadAsync());

            // That package no longer confirmed does reopen it.
            await using (var db = fixture.CreateContext()) await db.MarketplaceDeliveryStates.Where(row => row.Id == confirmed.Id).ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, "REVIEW_REQUIRED"));
            Assert.Equal(InvoiceStatus.MarketplacePending, await ReadAsync());
        }, db => { db.ShipmentPackages.Add(remainder); db.Invoices.Add(invoice); db.MarketplaceDeliveryStates.Add(confirmed); });
    }

    // A link the reopening of the tenant stopped unsent (TenantReopening.StopQueuedAsync) is the owner's to send: neither the recovery nor the
    // retry queues it, until a later delivery job of the invoice took its place.
    [PostgreSqlFact]
    public async Task Recovery_ALinkStoppedByTheClosing_IsNotQueuedUntilTheOwnerSendsIt()
    {
        foreach (var status in new[] { InvoiceStatus.MarketplaceFailed, InvoiceStatus.MarketplacePending })
        {
            var world = NewWorld($"id-closing-{status}");
            var now = ScanNow();
            var invoice = NewInvoice(world, status);
            var (asset, document) = StoredPdf(world, invoice, "https://documents.example.test/id-closing.pdf");
            var state = DeliveryState(world, invoice, world.Package, "RETRYABLE_FAILURE", now.AddMinutes(-10), version: 3);
            var stopped = DeliveryJob(world, invoice.Id, JobStatus.RetryScheduled, now.AddHours(-1), world.Package.Id);
            await WithWorldAsync(world, async () =>
            {
                await using (var db = fixture.CreateContext())
                {
                    await TenantReopening.StopQueuedAsync(db, world.Tenant.Id, now.AddMinutes(-5), CancellationToken.None);
                    await db.SaveChangesAsync();
                }
                AssertOneScanSave(await DueScanAsync(world, now, OpenWrites));
                Assert.Equal(JobStatus.Blocked, Assert.Single(await TenantJobsAsync(world, InvoicingJobTypes.MarketplaceDelivery)).Status);

                // The owner's own send ended without delivering it: the recovery goes on from there as for any link.
                await using (var db = fixture.CreateContext())
                {
                    db.IntegrationJobs.Add(DeliveryJob(world, invoice.Id, JobStatus.Dead, now.AddMinutes(-3), world.Package.Id));
                    await db.SaveChangesAsync();
                }
                await DueScanAsync(world, now.AddMinutes(5), OpenWrites);
                Assert.Single(await TenantJobsAsync(world, InvoicingJobTypes.MarketplaceDelivery), job => job.Status == JobStatus.Pending);
            }, db => { db.Invoices.Add(invoice); db.FileAssets.Add(asset); db.InvoiceDocuments.Add(document); db.MarketplaceDeliveryStates.Add(state); db.IntegrationJobs.Add(stopped); });
        }
    }

    // Cancelling the stopped job is a "do not send", and Tekrar Gönder on it makes the link an ordinary one again.
    [PostgreSqlFact]
    public async Task Recovery_ALinkStoppedByTheClosing_StaysUnsentWhenTheOwnerCancelsIt()
    {
        var world = NewWorld("id-closing-cancel");
        var now = ScanNow();
        var invoice = NewInvoice(world, InvoiceStatus.MarketplacePending);
        var (asset, document) = StoredPdf(world, invoice, "https://documents.example.test/id-closing-cancel.pdf");
        var stopped = DeliveryJob(world, invoice.Id, JobStatus.RetryScheduled, now.AddHours(-1), world.Package.Id);
        await WithWorldAsync(world, async () =>
        {
            await using (var db = fixture.CreateContext())
            {
                await TenantReopening.StopQueuedAsync(db, world.Tenant.Id, now.AddMinutes(-5), CancellationToken.None);
                await db.SaveChangesAsync();
            }
            await using (var db = fixture.CreateContext()) Assert.True((await new JobOperationsService(db, TimeProvider.System).CancelAsync(world.Tenant.Id, stopped.Id, CancellationToken.None)).Succeeded);
            await DueScanAsync(world, now, OpenWrites);
            Assert.Equal(JobStatus.Cancelled, Assert.Single(await TenantJobsAsync(world, InvoicingJobTypes.MarketplaceDelivery)).Status);

            await using (var db = fixture.CreateContext()) await db.IntegrationJobs.Where(job => job.Id == stopped.Id).ExecuteUpdateAsync(set => set.SetProperty(job => job.Status, JobStatus.Blocked));
            await using (var db = fixture.CreateContext()) Assert.True((await new JobOperationsService(db, TimeProvider.System).RetryAsync(world.Tenant.Id, stopped.Id, CancellationToken.None)).Succeeded);
            Assert.DoesNotContain(TenantReopening.StoppedDeliveryMark, Assert.Single(await TenantJobsAsync(world, InvoicingJobTypes.MarketplaceDelivery)).PayloadJson, StringComparison.Ordinal);
        }, db => { db.Invoices.Add(invoice); db.FileAssets.Add(asset); db.InvoiceDocuments.Add(document); db.IntegrationJobs.Add(stopped); });
    }

    // One that was tried before: after the cancel he can still send it from his review, and nothing else does.
    [PostgreSqlFact]
    public async Task Recovery_ATriedLinkStoppedByTheClosing_CanStillBeSentAfterTheOwnerCancelledItsJob()
    {
        var world = NewWorld("id-closing-cancel-tried");
        var now = ScanNow();
        var invoice = NewInvoice(world, InvoiceStatus.MarketplacePending);
        var (asset, document) = StoredPdf(world, invoice, "https://documents.example.test/id-closing-cancel-tried.pdf");
        var state = DeliveryState(world, invoice, world.Package, "RETRYABLE_FAILURE", now.AddMinutes(-30), version: 3);
        var stopped = DeliveryJob(world, invoice.Id, JobStatus.RetryScheduled, now.AddHours(-1), world.Package.Id);
        await WithWorldAsync(world, async () =>
        {
            await using (var db = fixture.CreateContext())
            {
                await TenantReopening.StopQueuedAsync(db, world.Tenant.Id, now.AddMinutes(-5), CancellationToken.None);
                await db.SaveChangesAsync();
            }
            Assert.Equal(InvoiceStatus.MarketplacePending, (await StoredInvoiceAsync(invoice.Id)).Status);
            await using (var db = fixture.CreateContext()) Assert.True((await new JobOperationsService(db, TimeProvider.System).CancelAsync(world.Tenant.Id, stopped.Id, CancellationToken.None)).Succeeded);
            await DueScanAsync(world, now, OpenWrites);
            Assert.Equal(JobStatus.Cancelled, Assert.Single(await TenantJobsAsync(world, InvoicingJobTypes.MarketplaceDelivery)).Status);
            var stored = await StoredInvoiceAsync(invoice.Id);
            Assert.Equal((InvoiceStatus.ManualReview, InvoiceMarketplaceRetryPolicy.AutomaticRecoveryExhausted), (stored.Status, stored.LastErrorCode));
            Assert.Equal(InvoiceDeliveryRetryNeed.Deliver, InvoiceDeliveryAutoRetryPolicy.Need(stored.Status, true, true, ["RETRYABLE_FAILURE"], true, stored.LastErrorCode, owner: true));
        }, db => { db.Invoices.Add(invoice); db.FileAssets.Add(asset); db.InvoiceDocuments.Add(document); db.MarketplaceDeliveryStates.Add(state); db.IntegrationJobs.Add(stopped); });
    }

    // The owner's own newer send settles the link: cancelling the old stopped job next to it takes nothing back.
    [PostgreSqlFact]
    public async Task Recovery_CancellingTheStoppedJob_LeavesTheOwnersNewerSendAlone()
    {
        foreach (var newer in new[] { JobStatus.RetryScheduled, JobStatus.Dead })
        {
            var world = NewWorld($"id-closing-newer-{newer}");
            var now = ScanNow();
            var invoice = NewInvoice(world, InvoiceStatus.MarketplacePending);
            var (asset, document) = StoredPdf(world, invoice, "https://documents.example.test/id-closing-newer.pdf");
            var state = DeliveryState(world, invoice, world.Package, "RETRYABLE_FAILURE", now.AddMinutes(-30), version: 3);
            var stopped = DeliveryJob(world, invoice.Id, JobStatus.RetryScheduled, now.AddHours(-1), world.Package.Id);
            var own = DeliveryJob(world, invoice.Id, newer, now.AddMinutes(-3));
            await WithWorldAsync(world, async () =>
            {
                await using (var db = fixture.CreateContext())
                {
                    await TenantReopening.StopQueuedAsync(db, world.Tenant.Id, now.AddMinutes(-5), CancellationToken.None);
                    db.IntegrationJobs.Add(own);
                    await db.SaveChangesAsync();
                }
                await using (var db = fixture.CreateContext()) Assert.True((await new JobOperationsService(db, TimeProvider.System).CancelAsync(world.Tenant.Id, stopped.Id, CancellationToken.None)).Succeeded);
                await DueScanAsync(world, now, OpenWrites);
                Assert.Equal(InvoiceStatus.MarketplacePending, (await StoredInvoiceAsync(invoice.Id)).Status);
                Assert.Equal(newer, Assert.Single(await TenantJobsAsync(world, InvoicingJobTypes.MarketplaceDelivery), job => job.Id == own.Id).Status);
            }, db => { db.Invoices.Add(invoice); db.FileAssets.Add(asset); db.InvoiceDocuments.Add(document); db.MarketplaceDeliveryStates.Add(state); db.IntegrationJobs.Add(stopped); });
        }
    }

    // A waiting job whose link was sent and only needed its confirmation (its read failed): stopped with the rest, but the recovery reads the
    // confirmation, also after the owner cancelled the stopped job. One broken off in its send goes to his review when he cancels it.
    [PostgreSqlFact]
    public async Task Recovery_AStoppedJobThatHadSentItsLink_LeavesAWayOn()
    {
        foreach (var (stateStatus, cancels) in new[] { ("CONFIRMATION_RETRYABLE", false), ("CONFIRMATION_RETRYABLE", true), ("STARTED", true) })
        {
            var world = NewWorld($"id-closing-sent-{stateStatus[..4]}-{cancels}");
            var now = ScanNow();
            var invoice = NewInvoice(world, InvoiceStatus.MarketplacePending);
            var (asset, document) = StoredPdf(world, invoice, "https://documents.example.test/id-closing-sent.pdf");
            var state = DeliveryState(world, invoice, world.Package, stateStatus, now.AddMinutes(-30), version: 3);
            var stopped = DeliveryJob(world, invoice.Id, JobStatus.RetryScheduled, now.AddHours(-1), world.Package.Id);
            stopped.LastErrorCode = "REMOTE_RATE_LIMITED";
            await WithWorldAsync(world, async () =>
            {
                await using (var db = fixture.CreateContext())
                {
                    await TenantReopening.StopQueuedAsync(db, world.Tenant.Id, now.AddMinutes(-5), CancellationToken.None);
                    await db.SaveChangesAsync();
                }
                Assert.Equal(JobStatus.Blocked, Assert.Single(await TenantJobsAsync(world, InvoicingJobTypes.MarketplaceDelivery)).Status);
                if (cancels)
                    await using (var db = fixture.CreateContext()) Assert.True((await new JobOperationsService(db, TimeProvider.System).CancelAsync(world.Tenant.Id, stopped.Id, CancellationToken.None)).Succeeded);
                await DueScanAsync(world, now, OpenWrites);
                var stored = await StoredInvoiceAsync(invoice.Id);
                var queued = (await TenantJobsAsync(world, InvoicingJobTypes.MarketplaceDelivery)).Count(job => job.Status == JobStatus.Pending);
                Assert.Equal(stateStatus == "STARTED" ? (InvoiceStatus.ManualReview, 0) : (InvoiceStatus.MarketplacePending, 1), (stored.Status, queued));
                if (stateStatus == "STARTED") Assert.True(InvoiceMarketplaceRetryPolicy.CanRetryDelivery(stored.Status, stored.LastErrorCode));
            }, db => { db.Invoices.Add(invoice); db.FileAssets.Add(asset); db.InvoiceDocuments.Add(document); db.MarketplaceDeliveryStates.Add(state); db.IntegrationJobs.Add(stopped); });
        }
    }

    // One job for an order of two packages, stopped before its second package had a row: the first package's confirmation is read on, and once
    // it is confirmed the stopped job stays for the second, which was never sent. Cancelled, the invoice goes to the owner's review.
    [PostgreSqlFact]
    public async Task Recovery_AStoppedJobOfTwoPackages_KeepsTheOneThatWasNeverSent()
    {
        // DELIVERY_REMOTE_PENDING: the job itself waited for the first package's confirmation; run again it would go on to the second.
        foreach (var (firstState, lastError) in new[] { ("CONFIRMATION_RETRYABLE", "REMOTE_RATE_LIMITED"), ("CONFIRMED", "REMOTE_RATE_LIMITED"), ("CONFIRMATION_RETRYABLE", "DELIVERY_REMOTE_PENDING") })
        {
            var world = NewWorld($"id-two-packages-{firstState.Length}-{lastError.Length}");
            var now = ScanNow();
            var second = NewPackage(world.Tenant.Id, world.Marketplace.Id, world.Order.Id, $"{world.Order.OrderNumber}-second", 60m);
            var invoice = NewInvoice(world, InvoiceStatus.MarketplacePending);
            var (asset, document) = StoredPdf(world, invoice, "https://documents.example.test/id-two-packages.pdf");
            var first = DeliveryState(world, invoice, world.Package, firstState, now.AddMinutes(-30), version: 3);
            var stopped = DeliveryJob(world, invoice.Id, JobStatus.RetryScheduled, now.AddHours(-1));
            stopped.LastErrorCode = lastError;
            await WithWorldAsync(world, async () =>
            {
                await using (var db = fixture.CreateContext())
                {
                    await TenantReopening.StopQueuedAsync(db, world.Tenant.Id, now.AddMinutes(-5), CancellationToken.None);
                    await db.SaveChangesAsync();
                }
                await DueScanAsync(world, now, OpenWrites);
                var read = (await TenantJobsAsync(world, InvoicingJobTypes.MarketplaceDelivery)).Where(job => job.Id != stopped.Id).ToList();
                if (firstState == "CONFIRMED") Assert.Empty(read);
                else Assert.Contains(world.Package.Id.ToString(), Assert.Single(read).PayloadJson, StringComparison.Ordinal);
                await using (var db = fixture.CreateContext())
                {
                    await db.MarketplaceDeliveryStates.Where(row => row.Id == first.Id).ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, "CONFIRMED"));
                    await db.IntegrationJobs.Where(job => job.TenantId == world.Tenant.Id && job.Status == JobStatus.Pending).ExecuteUpdateAsync(set => set.SetProperty(job => job.Status, JobStatus.Succeeded));
                }
                await DueScanAsync(world, now.AddMinutes(1), OpenWrites);
                Assert.Equal(JobStatus.Blocked, Assert.Single(await TenantJobsAsync(world, InvoicingJobTypes.MarketplaceDelivery), job => job.Id == stopped.Id).Status);

                await using (var db = fixture.CreateContext()) Assert.True((await new JobOperationsService(db, TimeProvider.System).CancelAsync(world.Tenant.Id, stopped.Id, CancellationToken.None)).Succeeded);
                var stored = await StoredInvoiceAsync(invoice.Id);
                Assert.Equal(InvoiceStatus.ManualReview, stored.Status);
                Assert.True(InvoiceMarketplaceRetryPolicy.CanRetryDelivery(stored.Status, stored.LastErrorCode));
            }, db =>
            {
                db.ShipmentPackages.Add(second);
                db.Invoices.Add(invoice);
                db.FileAssets.Add(asset);
                db.InvoiceDocuments.Add(document);
                db.MarketplaceDeliveryStates.Add(first);
                db.IntegrationJobs.Add(stopped);
            });
        }
    }

    // A job whose every link was sent and that waits for the marketplace to show them goes on at the reopening: it only reads.
    [PostgreSqlFact]
    public async Task Recovery_AJobThatOnlyWaitsForItsConfirmation_GoesOnAtTheReopening()
    {
        var world = NewWorld("id-only-confirms");
        var now = ScanNow();
        var invoice = NewInvoice(world, InvoiceStatus.MarketplacePending);
        var state = DeliveryState(world, invoice, world.Package, "CONFIRMATION_RETRYABLE", now.AddMinutes(-30), version: 3);
        var waiting = DeliveryJob(world, invoice.Id, JobStatus.RetryScheduled, now.AddHours(-1));
        waiting.LastErrorCode = "DELIVERY_REMOTE_PENDING";
        await WithWorldAsync(world, async () =>
        {
            await using (var db = fixture.CreateContext())
            {
                await TenantReopening.StopQueuedAsync(db, world.Tenant.Id, now.AddMinutes(-5), CancellationToken.None);
                await db.SaveChangesAsync();
            }
            var job = Assert.Single(await TenantJobsAsync(world, InvoicingJobTypes.MarketplaceDelivery));
            Assert.Equal((JobStatus.RetryScheduled, false), (job.Status, job.PayloadJson.Contains(TenantReopening.StoppedDeliveryMark, StringComparison.Ordinal)));
        }, db => { db.Invoices.Add(invoice); db.MarketplaceDeliveryStates.Add(state); db.IntegrationJobs.Add(waiting); });
    }

    // Cancelling one package's stopped job while another package's confirmation is still read: the open job does not speak for the cancelled one.
    [PostgreSqlFact]
    public async Task Recovery_CancellingOnePackagesStoppedJob_GoesToReviewBesideAnotherPackagesOpenJob()
    {
        var world = NewWorld("id-other-open");
        var now = ScanNow();
        var second = NewPackage(world.Tenant.Id, world.Marketplace.Id, world.Order.Id, $"{world.Order.OrderNumber}-second", 60m);
        var invoice = NewInvoice(world, InvoiceStatus.MarketplacePending);
        var (asset, document) = StoredPdf(world, invoice, "https://documents.example.test/id-other-open.pdf");
        var stopped = DeliveryJob(world, invoice.Id, JobStatus.RetryScheduled, now.AddHours(-1), world.Package.Id);
        await WithWorldAsync(world, async () =>
        {
            await using (var db = fixture.CreateContext())
            {
                await TenantReopening.StopQueuedAsync(db, world.Tenant.Id, now.AddMinutes(-5), CancellationToken.None);
                await db.SaveChangesAsync();
            }
            await DueScanAsync(world, now, OpenWrites);
            Assert.Contains(second.Id.ToString(), Assert.Single(await TenantJobsAsync(world, InvoicingJobTypes.MarketplaceDelivery), job => job.Status == JobStatus.Pending).PayloadJson, StringComparison.Ordinal);
            await using (var db = fixture.CreateContext()) Assert.True((await new JobOperationsService(db, TimeProvider.System).CancelAsync(world.Tenant.Id, stopped.Id, CancellationToken.None)).Succeeded);
            Assert.Equal(InvoiceStatus.ManualReview, (await StoredInvoiceAsync(invoice.Id)).Status);
        }, db =>
        {
            db.ShipmentPackages.Add(second);
            db.Invoices.Add(invoice);
            db.FileAssets.Add(asset);
            db.InvoiceDocuments.Add(document);
            db.MarketplaceDeliveryStates.AddRange(DeliveryState(world, invoice, world.Package, "RETRYABLE_FAILURE", now.AddMinutes(-30), version: 3), DeliveryState(world, invoice, second, "CONFIRMATION_RETRYABLE", now.AddMinutes(-30), version: 3));
            db.IntegrationJobs.Add(stopped);
        });
    }

    // A link that was tried before the closing and waited for its next automatic try without a job in the queue: the owner's too.
    [PostgreSqlFact]
    public async Task Recovery_ALinkThatWaitedForItsNextTryAtTheClosing_IsTheOwnersToSend()
    {
        foreach (var (stateStatus, jobStatus) in new[]
        {
            ("UNKNOWN", JobStatus.Succeeded), ("RETRYABLE_FAILURE", JobStatus.Dead), ("STARTED", JobStatus.Cancelled), ("CONFIRMATION_RETRYABLE", JobStatus.Succeeded), ("CONFIRMATION_RETRYABLE", JobStatus.Dead),
            ((string?)null, JobStatus.Dead), (null, JobStatus.Blocked), (null, JobStatus.Cancelled), (null, JobStatus.Succeeded)
        })
        {
            var world = NewWorld($"tried-{(stateStatus ?? "none")[..4]}{stateStatus?.Length}-{jobStatus}");
            var now = ScanNow();
            var invoice = NewInvoice(world, stateStatus is null && jobStatus == JobStatus.Dead ? InvoiceStatus.Accepted : InvoiceStatus.MarketplacePending);
            var (asset, document) = StoredPdf(world, invoice, "https://documents.example.test/id-tried.pdf");
            var ended = DeliveryJob(world, invoice.Id, jobStatus, now.AddHours(-1), world.Package.Id);
            await WithWorldAsync(world, async () =>
            {
                await using (var db = fixture.CreateContext())
                {
                    await TenantReopening.StopQueuedAsync(db, world.Tenant.Id, now.AddMinutes(-5), CancellationToken.None);
                    await db.SaveChangesAsync();
                }
                await DueScanAsync(world, now, OpenWrites);
                var stored = await StoredInvoiceAsync(invoice.Id);
                var queued = (await TenantJobsAsync(world, InvoicingJobTypes.MarketplaceDelivery)).Count(job => job.Id != ended.Id);
                // One that only waits for its confirmation goes on: reading it back sends nothing.
                if (stateStatus == "CONFIRMATION_RETRYABLE") Assert.Equal((InvoiceStatus.MarketplacePending, 1), (stored.Status, queued));
                else Assert.Equal((stateStatus is null ? invoice.Status : InvoiceStatus.ManualReview, 0), (stored.Status, queued));
            }, db =>
            {
                db.Invoices.Add(invoice);
                db.FileAssets.Add(asset);
                db.InvoiceDocuments.Add(document);
                db.IntegrationJobs.Add(ended);
                if (stateStatus is not null) db.MarketplaceDeliveryStates.Add(DeliveryState(world, invoice, world.Package, stateStatus, now.AddMinutes(-30), version: 3));
            });
        }
    }

    [PostgreSqlFact]
    public async Task Recovery_UsedUp_GoesToReviewOnceNoDeliveryJobWaits_WithoutASecondNotice()
    {
        foreach (var waitingJob in new[] { true, false })
        {
            var world = NewWorld($"id-exhausted-{waitingJob}");
            var now = ScanNow();
            var invoice = NewInvoice(world, InvoiceStatus.MarketplaceFailed, "REMOTE_ERROR");
            invoice.DeliveryRetryAttempts = InvoiceDeliveryAutoRetryPolicy.MaxAttempts;
            var (asset, document) = StoredPdf(world, invoice, "https://documents.example.test/id-exhausted.pdf");
            var state = DeliveryState(world, invoice, world.Package, "RETRYABLE_FAILURE", now.AddMinutes(-10));
            var waiting = DeliveryJob(world, invoice.Id, JobStatus.Pending, now.AddMinutes(-1), world.Package.Id);
            await WithWorldAsync(world, async () =>
            {
                var before = await StoredInvoiceAsync(invoice.Id);
                AssertOneScanSave(await DueScanAsync(world, now, OpenWrites));
                var after = await StoredInvoiceAsync(invoice.Id);
                if (waitingJob)
                {
                    // Its last attempt may still settle it: nothing moves while a delivery job of the invoice waits.
                    Assert.Equal((before.Status, before.LastErrorCode, before.Version), (after.Status, after.LastErrorCode, after.Version));
                    Assert.Equal(0, await NoticeCountAsync(world));
                }
                else
                {
                    Assert.Equal((InvoiceStatus.ManualReview, InvoiceMarketplaceRetryPolicy.AutomaticRecoveryExhausted, (DateTimeOffset?)null, now, before.Version + 1),
                        (after.Status, after.LastErrorCode, after.DeliveryRetryNextAt, after.UpdatedAt, after.Version));
                    // The used-up attempts were already the "retries stopped" problem before the move (the save that stored the
                    // last failure told the owner); the move to review keeps that state, so this save adds no notice.
                    var stopped = InvoiceProblemNotices.StateOf(before.Status, before.LastErrorCode, before.ExternalReference, before.DeliveryRetryAttempts, before.DeliveryRetryNextAt);
                    Assert.Equal(InvoiceProblemNoticePolicy.State.RetriesStopped, stopped);
                    Assert.Equal(stopped, InvoiceProblemNotices.StateOf(after.Status, after.LastErrorCode, after.ExternalReference, after.DeliveryRetryAttempts, after.DeliveryRetryNextAt));
                    Assert.Equal(0, await NoticeCountAsync(world));
                }
                // No recovery job is added either way.
                Assert.Equal(waitingJob ? 1 : 0, (await TenantJobsAsync(world, InvoicingJobTypes.MarketplaceDelivery)).Count);
            }, db =>
            {
                db.Invoices.Add(invoice); db.FileAssets.Add(asset); db.InvoiceDocuments.Add(document); db.MarketplaceDeliveryStates.Add(state);
                if (waitingJob) db.IntegrationJobs.Add(waiting);
            });
        }
    }

    // ---- QueueDeliveryRetries ----

    [PostgreSqlFact]
    public async Task Retry_AnIssuedInvoiceWithoutItsDocument_QueuesADocumentFetch_EvenWithTheWriteSwitchesOff()
    {
        var world = NewWorld("id-retry-fetch");
        var now = ScanNow();
        var invoice = NewInvoice(world, InvoiceStatus.Accepted);
        await WithWorldAsync(world, async () =>
        {
            AssertOneScanSave(await DueScanAsync(world, now, WritesOff));
            var job = Assert.Single(await TenantJobsAsync(world, InvoicingJobTypes.InvoiceDocumentFetch));
            var retryKey = $"delivery-retry:1:{now.ToUnixTimeSeconds()}";
            Assert.Equal($"INVOICE_DOCUMENT_FETCH:{invoice.Id}:{retryKey}", job.JobDedupKey);
            Assert.Equal($"{{\"invoiceId\":\"{invoice.Id}\",\"deliveryRetryKey\":\"{retryKey}\"}}", job.PayloadJson);
            Assert.Equal($"invoice-delivery-retry:{invoice.Id:N}:1", job.CorrelationId);
            Assert.Equal((world.Provider.Id, JobStatus.Pending, JobPriorityPolicy.ForUserLane(true), "scheduled", now),
                (job.ConnectionId, job.Status, job.Priority, job.TriggerType, job.AvailableAt));
            var after = await StoredInvoiceAsync(invoice.Id);
            Assert.Equal((1, now.AddMinutes(15), InvoiceStatus.Accepted), (after.DeliveryRetryAttempts, after.DeliveryRetryNextAt, after.Status));
            Assert.Empty(await TenantJobsAsync(world, InvoicingJobTypes.MarketplaceDelivery));
            Assert.Equal(0, await NoticeCountAsync(world));
        }, db => db.Invoices.Add(invoice));
    }

    [PostgreSqlFact]
    public async Task Retry_AFailedDeliveryThatSentNothing_IsQueuedAfterItsDocument_AndAPassiveMarketplaceSpendsNoAttempt()
    {
        foreach (var live in new[] { true, false })
        {
            var world = NewWorld($"id-retry-deliver-{live}");
            if (!live) world.Marketplace.Status = "PASSIVE";
            var now = ScanNow();
            var invoice = NewInvoice(world, InvoiceStatus.MarketplaceFailed, "REMOTE_ERROR");
            var (asset, document) = StoredPdf(world, invoice, "https://documents.example.test/id-retry-deliver.pdf");
            var ended = DeliveryJob(world, invoice.Id, JobStatus.Dead, now.AddHours(-2));
            await WithWorldAsync(world, async () =>
            {
                var before = await StoredInvoiceAsync(invoice.Id);
                var saves = await DueScanAsync(world, now, OpenWrites);
                AssertOneScanSave(saves);
                var jobs = await TenantJobsAsync(world, InvoicingJobTypes.MarketplaceDelivery);
                var after = await StoredInvoiceAsync(invoice.Id);
                if (live)
                {
                    var job = Assert.Single(jobs, item => item.Id != ended.Id);
                    Assert.Equal($"INVOICE_MARKETPLACE_DELIVERY:{invoice.Id}:after-document:delivery-retry:1:{now.ToUnixTimeSeconds()}", job.JobDedupKey);
                    Assert.Equal($"{{\"invoiceId\":\"{invoice.Id}\"}}", job.PayloadJson);
                    Assert.Equal($"invoice-delivery-retry:{invoice.Id:N}:1", job.CorrelationId);
                    Assert.Equal((world.Marketplace.Id, JobStatus.Pending, JobPriorityPolicy.ForFollowUp(null), "user", now),
                        (job.ConnectionId, job.Status, job.Priority, job.TriggerType, job.AvailableAt));
                    Assert.Equal((1, now.AddMinutes(15), InvoiceStatus.MarketplaceFailed, before.LastErrorCode, before.Version),
                        (after.DeliveryRetryAttempts, after.DeliveryRetryNextAt, after.Status, after.LastErrorCode, after.Version));
                }
                else
                {
                    // Not queued: the skip's code on the invoice (time and version move), and the attempt is given back.
                    Assert.Equal(ended.Id, Assert.Single(jobs).Id);
                    Assert.Equal((0, (DateTimeOffset?)null, InvoiceStatus.MarketplaceFailed, InvoiceMarketplaceAutoDeliveryPolicy.ConnectionNotLiveCode, now, before.Version + 1),
                        (after.DeliveryRetryAttempts, after.DeliveryRetryNextAt, after.Status, after.LastErrorCode, after.UpdatedAt, after.Version));
                }
                var noticeState = InvoiceProblemNotices.StateOf(after.Status, after.LastErrorCode, after.ExternalReference, before.DeliveryRetryAttempts, before.DeliveryRetryNextAt);
                var beforeState = InvoiceProblemNotices.StateOf(before.Status, before.LastErrorCode, before.ExternalReference, before.DeliveryRetryAttempts, before.DeliveryRetryNextAt);
                Assert.Equal(noticeState is not null && noticeState != beforeState ? 1 : 0, await NoticeCountAsync(world));
            }, db => { db.Invoices.Add(invoice); db.FileAssets.Add(asset); db.InvoiceDocuments.Add(document); db.IntegrationJobs.Add(ended); });
        }
    }

    // ---- CloseDeliveryJobsSettledElsewhere ----

    [PostgreSqlFact]
    public async Task SettledElsewhere_AStoppedDeliveryJobOfAConfirmedPackageIsCancelled_WithItsJobEvent_OthersStay()
    {
        var world = NewWorld("id-settled");
        var now = ScanNow();
        var second = NewPackage(world.Tenant.Id, world.Marketplace.Id, world.Order.Id, "id-settled-second", 60m);
        var invoice = NewInvoice(world, InvoiceStatus.MarketplacePending);
        var confirmed = DeliveryState(world, invoice, world.Package, "CONFIRMED", now.AddHours(-1));
        var open = DeliveryState(world, invoice, second, "SUBMITTED", now.AddHours(-1));
        var settled = DeliveryJob(world, invoice.Id, JobStatus.ManualReview, now.AddDays(-1), world.Package.Id);
        var otherPackage = DeliveryJob(world, invoice.Id, JobStatus.Dead, now.AddDays(-1), second.Id);
        var invoiceLevel = DeliveryJob(world, invoice.Id, JobStatus.Blocked, now.AddDays(-1));
        var tooOld = DeliveryJob(world, invoice.Id, JobStatus.ManualReview, now.AddDays(-31), world.Package.Id);
        await WithWorldAsync(world, async () =>
        {
            var outboxBefore = await OutboxCountAsync(world);
            AssertOneScanSave(await DueScanAsync(world, now, WritesOff));
            var jobs = (await TenantJobsAsync(world, InvoicingJobTypes.MarketplaceDelivery)).ToDictionary(job => job.Id);
            Assert.Equal((JobStatus.Cancelled, InvoiceDeliveryRecoveryRules.DeliverySettledElsewhereCode, now),
                (jobs[settled.Id].Status, jobs[settled.Id].LastErrorCode, jobs[settled.Id].CompletedAt));
            Assert.Equal("Fatura pazaryerine başka bir işle iletildi ve doğrulandı; bu iş otomatik kapatıldı.", jobs[settled.Id].LastErrorSummary);
            Assert.Equal(JobStatus.Dead, jobs[otherPackage.Id].Status);
            Assert.Equal(JobStatus.Blocked, jobs[invoiceLevel.Id].Status);
            Assert.Equal(JobStatus.ManualReview, jobs[tooOld.Id].Status);
            Assert.Equal(outboxBefore + 1, await OutboxCountAsync(world));
            Assert.Equal(0, await NoticeCountAsync(world));
        }, db =>
        {
            db.ShipmentPackages.Add(second);
            db.Invoices.Add(invoice);
            db.MarketplaceDeliveryStates.AddRange(confirmed, open);
            db.IntegrationJobs.AddRange(settled, otherPackage, invoiceLevel, tooOld);
        });
    }

    // ---- QueueMarketplaceDeliveryAfterDocument, reached from the document fetch ----

    [PostgreSqlFact]
    public async Task DocumentFetch_QueuesTheDeliveryAfterTheDocument_UnderTheRetryKey_OrRecordsWhyNot()
    {
        foreach (var (writes, retryKey) in new[] { (true, ""), (true, "delivery-retry:2:1765000000"), (false, "") })
        {
            var world = NewWorld($"id-after-document-{writes}-{retryKey.Length}");
            var now = ScanNow();
            var invoice = NewInvoice(world, InvoiceStatus.Accepted, "EARLIER_ERROR");
            byte[] content = [7, 7, 7];
            // The same bytes are stored already, with their link: the fetch keeps that row as it is.
            var (asset, document) = StoredPdf(world, invoice, "https://documents.example.test/stored.pdf", content);
            var payload = retryKey.Length == 0 ? $"{{\"invoiceId\":\"{invoice.Id}\"}}" : $"{{\"invoiceId\":\"{invoice.Id}\",\"deliveryRetryKey\":\"{retryKey}\"}}";
            await WithWorldAsync(world, async () =>
            {
                var before = await StoredInvoiceAsync(invoice.Id);
                var saves = new RecordingSaves();
                using (var cancellation = new CancellationTokenSource())
                await using (var db = fixture.CreateContextWith(saves))
                {
                    var processor = InvoicingJobProcessorGraph.Create(db, new DocumentProvider(content), null!, null!, new WatchClock(now),
                        new ConfigurationBuilder().AddInMemoryCollection(writes ? OpenWrites : WritesOff).Build(), world.Protection);
                    Assert.True((await processor.ProcessAsync(world.Tenant.Id, world.Provider.Id, InvoicingJobTypes.InvoiceDocumentFetch, payload, "characterization-fetch", cancellation.Token)).Succeeded);
                }
                AssertOneScanSave(saves);
                Assert.Equal("https://documents.example.test/stored.pdf", (await ReadAsync(read => read.InvoiceDocuments.AsNoTracking().SingleAsync(item => item.Id == document.Id))).PermanentUrl);
                var after = await StoredInvoiceAsync(invoice.Id);
                var jobs = await TenantJobsAsync(world, InvoicingJobTypes.MarketplaceDelivery);
                if (writes)
                {
                    var job = Assert.Single(jobs);
                    Assert.Equal(retryKey.Length == 0 ? $"INVOICE_MARKETPLACE_DELIVERY:{invoice.Id}:after-document" : $"INVOICE_MARKETPLACE_DELIVERY:{invoice.Id}:after-document:{retryKey}", job.JobDedupKey);
                    Assert.Equal($"{{\"invoiceId\":\"{invoice.Id}\"}}", job.PayloadJson);
                    Assert.Equal("characterization-fetch", job.CorrelationId);
                    Assert.Equal((world.Marketplace.Id, JobStatus.Pending, JobPriorityPolicy.ForFollowUp(null), "user", now),
                        (job.ConnectionId, job.Status, job.Priority, job.TriggerType, job.AvailableAt));
                    Assert.Null(after.LastErrorCode);
                    Assert.Equal((InvoiceStatus.Accepted, now, before.Version + 1), (after.Status, after.UpdatedAt, after.Version));
                }
                else
                {
                    Assert.Empty(jobs);
                    // The skip's code replaces the cleared error; the document step's bump and the skip's bump both count.
                    Assert.Equal((InvoiceStatus.Accepted, InvoiceMarketplaceAutoDeliveryPolicy.WritesOffCode, now, before.Version + 2),
                        (after.Status, after.LastErrorCode, after.UpdatedAt, after.Version));
                }
            }, db => { db.Invoices.Add(invoice); db.FileAssets.Add(asset); db.InvoiceDocuments.Add(document); });
        }
    }

    // ID-1: a PDF stored once without its provider link (older rows) and read again with the same bytes gets that link on
    // its own row, once (AppendOnlyRows.IsMissingLinkFill, the one change an invoice document takes); its bytes, hash, file,
    // provider id and time stay as stored, no second row is added, and the delivery after the document is queued with the
    // link. It used to fail its save every time ("Invoice documents are immutable."): no link, no delivery. A row that has
    // its link keeps it when another link is read (DocumentFetch_QueuesTheDeliveryAfterTheDocument_UnderTheRetryKey_OrRecordsWhyNot).
    [PostgreSqlFact]
    public async Task DocumentFetch_AStoredDocumentWithoutItsLink_GetsTheLinkOnce_AndQueuesTheDelivery()
    {
        var world = NewWorld("id-after-document-no-link");
        var now = ScanNow();
        var invoice = NewInvoice(world, InvoiceStatus.Accepted, "EARLIER_ERROR");
        byte[] content = [8, 8, 8];
        var (asset, document) = StoredPdf(world, invoice, null, content);
        await WithWorldAsync(world, async () =>
        {
            var before = await StoredInvoiceAsync(invoice.Id);
            var stored = await ReadAsync(read => read.InvoiceDocuments.AsNoTracking().SingleAsync(item => item.Id == document.Id));
            var saves = new RecordingSaves();
            using (var cancellation = new CancellationTokenSource())
            await using (var db = fixture.CreateContextWith(saves))
            {
                var processor = InvoicingJobProcessorGraph.Create(db, new DocumentProvider(content), null!, null!, new WatchClock(now),
                    new ConfigurationBuilder().AddInMemoryCollection(OpenWrites).Build(), world.Protection);
                Assert.True((await processor.ProcessAsync(world.Tenant.Id, world.Provider.Id, InvoicingJobTypes.InvoiceDocumentFetch,
                    $"{{\"invoiceId\":\"{invoice.Id}\"}}", "characterization-fetch", cancellation.Token)).Succeeded);
            }
            AssertOneScanSave(saves);
            var documents = await ReadAsync(read => read.InvoiceDocuments.AsNoTracking().Where(item => item.TenantId == world.Tenant.Id && item.InvoiceId == invoice.Id).ToListAsync());
            var filled = Assert.Single(documents);
            Assert.Equal(document.Id, filled.Id);
            Assert.Equal("https://documents.example.test/fetched.pdf", filled.PermanentUrl);
            Assert.Equal((stored.DocumentType, stored.Sha256, stored.FileAssetId, stored.ExternalDocumentId, stored.CreatedAt),
                (filled.DocumentType, filled.Sha256, filled.FileAssetId, filled.ExternalDocumentId, filled.CreatedAt));
            var after = await StoredInvoiceAsync(invoice.Id);
            Assert.Null(after.LastErrorCode);
            Assert.Equal((InvoiceStatus.Accepted, now, before.Version + 1), (after.Status, after.UpdatedAt, after.Version));
            var job = Assert.Single(await TenantJobsAsync(world, InvoicingJobTypes.MarketplaceDelivery));
            Assert.Equal($"INVOICE_MARKETPLACE_DELIVERY:{invoice.Id}:after-document", job.JobDedupKey);
            Assert.Equal((world.Marketplace.Id, JobStatus.Pending), (job.ConnectionId, job.Status));

            // Read again: the row is not changed a second time and no second delivery is queued (the key is taken).
            await using (var db = fixture.CreateContext())
            {
                var processor = InvoicingJobProcessorGraph.Create(db, new DocumentProvider(content), null!, null!, new WatchClock(now),
                    new ConfigurationBuilder().AddInMemoryCollection(OpenWrites).Build(), world.Protection);
                Assert.True((await processor.ProcessAsync(world.Tenant.Id, world.Provider.Id, InvoicingJobTypes.InvoiceDocumentFetch,
                    $"{{\"invoiceId\":\"{invoice.Id}\"}}", "characterization-fetch", CancellationToken.None)).Succeeded);
            }
            Assert.Equal("https://documents.example.test/fetched.pdf", Assert.Single(await ReadAsync(read => read.InvoiceDocuments.AsNoTracking()
                .Where(item => item.TenantId == world.Tenant.Id && item.InvoiceId == invoice.Id).ToListAsync())).PermanentUrl);
            Assert.Single(await TenantJobsAsync(world, InvoicingJobTypes.MarketplaceDelivery));
        }, db => { db.Invoices.Add(invoice); db.FileAssets.Add(asset); db.InvoiceDocuments.Add(document); });
    }

    // The provider answers the document read with the given bytes and a permanent link; nothing else is called.
    private sealed class DocumentProvider(byte[] content) : IInvoiceProviderPort
    {
        public Task<AdapterResult<RemoteInvoiceDocument>> GetDocumentAsync(AdapterContext context, ExternalInvoiceReference reference, string documentKind, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<RemoteInvoiceDocument>.Success(new("PDF", "application/pdf", "invoice.pdf", content, "external-document", "https://documents.example.test/fetched.pdf")));

        public Task<EInvoiceTaxpayerLookup> LookupTaxpayerAsync(AdapterContext context, string taxId, bool fresh, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<InvoiceRemoteStatus>> QueryStatusAsync(AdapterContext context, ExternalInvoiceReference reference, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<ConnectionIdentity>> TestConnectionAsync(AdapterContext context, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<InvoiceSubmissionResult>> SubmitAsync(AdapterContext context, InvoiceSubmission submission, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<InvoiceCancellationResult>> CancelAsync(AdapterContext context, InvoiceCancellation command, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
