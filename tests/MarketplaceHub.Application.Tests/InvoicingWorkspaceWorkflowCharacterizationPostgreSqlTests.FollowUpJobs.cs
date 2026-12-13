using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The two classes the I-d slice took out of InvoicingJobProcessor, called directly: InvoiceDueScan runs the whole scan on its
// own, and InvoiceFollowUpJobs only tracks what it queues or records (its caller saves).
public sealed partial class InvoicingWorkspaceWorkflowCharacterizationPostgreSqlTests
{
    private static IConfiguration Configuration(IDictionary<string, string?> values) => new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    [PostgreSqlFact]
    public async Task InvoiceDueScan_RunsTheScanOnItsOwn_InItsOneSave()
    {
        var world = NewWorld("id-direct-scan");
        var now = ScanNow();
        var overdue = NewInvoice(world, InvoiceStatus.Draft, issued: false);
        overdue.DueAt = now.AddDays(-1);
        await WithWorldAsync(world, async () =>
        {
            var saves = new RecordingSaves();
            using (var cancellation = new CancellationTokenSource())
            await using (var db = fixture.CreateContextWith(saves))
                Assert.True(await InvoicingJobProcessorGraph.DueScan(db, new WatchClock(now), Configuration(WritesOff)).ScanDue(world.Tenant.Id, cancellation.Token));
            AssertOneScanSave(saves, "INVOICE_DUE_REVIEW");
            Assert.True(await ReadAsync(read => read.OperationalIssues.AnyAsync(item => item.TenantId == world.Tenant.Id && item.DedupeKey == $"invoice-due:{overdue.Id:N}")));
        }, db => db.Invoices.Add(overdue));
    }

    [PostgreSqlFact]
    public async Task InvoiceFollowUpJobs_EnqueueAutomaticJob_TracksOneJobPerKey_FollowingTheSubmitsLane_AndYieldsToADeliveryInReview()
    {
        var world = NewWorld("id-direct-enqueue");
        var now = ScanNow();
        var invoice = NewInvoice(world, InvoiceStatus.Accepted);
        var submit = NewJob(world, InvoicingJobTypes.InvoiceSubmit, invoice.Id, JobStatus.Succeeded);
        submit.Priority = JobPriorityPolicy.UserAction;
        var review = DeliveryJob(world, invoice.Id, JobStatus.ManualReview, now.AddHours(-1));
        await WithWorldAsync(world, async () =>
        {
            await using var db = fixture.CreateContext();
            var jobs = new InvoiceFollowUpJobs(db, new WatchClock(now), Configuration(OpenWrites));
            await jobs.EnqueueAutomaticJob(world.Tenant.Id, world.Provider.Id, invoice.Id, InvoicingJobTypes.InvoiceReconcile, "after-submit", "corr", CancellationToken.None);
            // A delivery in review holds the automatic one; the owner's manual retry is held only by a running job.
            await jobs.EnqueueAutomaticJob(world.Tenant.Id, world.Marketplace.Id, invoice.Id, InvoicingJobTypes.MarketplaceDelivery, "after-document", "corr", CancellationToken.None);
            await jobs.EnqueueAutomaticJob(world.Tenant.Id, world.Marketplace.Id, invoice.Id, InvoicingJobTypes.MarketplaceDelivery, "after-document:delivery-retry:manual:1", "corr", CancellationToken.None);
            var added = db.ChangeTracker.Entries<IntegrationJob>().Where(entry => entry.State == EntityState.Added).Select(entry => entry.Entity).OrderBy(job => job.JobDedupKey).ToList();
            Assert.Equal([$"INVOICE_MARKETPLACE_DELIVERY:{invoice.Id}:after-document:delivery-retry:manual:1", $"INVOICE_RECONCILE:{invoice.Id}:after-submit"],
                added.Select(job => job.JobDedupKey));
            Assert.All(added, job => Assert.Equal((JobPriorityPolicy.UserAction, "user", now, $"{{\"invoiceId\":\"{invoice.Id}\"}}"), (job.Priority, job.TriggerType, job.AvailableAt, job.PayloadJson)));
            await db.SaveChangesAsync();

            // A key already taken (any status) adds nothing.
            await using var again = fixture.CreateContext();
            await new InvoiceFollowUpJobs(again, new WatchClock(now), Configuration(OpenWrites))
                .EnqueueAutomaticJob(world.Tenant.Id, world.Provider.Id, invoice.Id, InvoicingJobTypes.InvoiceReconcile, "after-submit", "corr", CancellationToken.None);
            Assert.DoesNotContain(again.ChangeTracker.Entries<IntegrationJob>(), entry => entry.State == EntityState.Added);
        }, db => db.IntegrationJobs.AddRange(submit, review));
    }

    [PostgreSqlFact]
    public async Task InvoiceFollowUpJobs_QueueAfterDocument_SendsAnInvoiceWithTwoMarketplacesOrAMismatchedEnvironmentToReview_AndRecordsAMissingPackage()
    {
        foreach (var setup in new[] { "two-marketplaces", "stage-provider", "no-package" })
        {
            var world = NewWorld($"id-ad-{setup}");
            var now = ScanNow();
            var other = NewConnection(world.Tenant.Id, "TRENDYOL", $"{setup}-other-seller");
            var otherPackage = NewPackage(world.Tenant.Id, other.Id, world.Order.Id, $"{setup}-other-package", 60m);
            if (setup == "stage-provider") world.Provider.Environment = "STAGE";
            if (setup == "no-package") world.Package.Status = ShipmentPackageStatus.Cancelled;
            var invoice = NewInvoice(world, InvoiceStatus.Accepted);
            await WithWorldAsync(world, async () =>
            {
                await using var db = fixture.CreateContext();
                var tracked = await db.Invoices.SingleAsync(item => item.Id == invoice.Id);
                var version = tracked.Version;
                await new InvoiceFollowUpJobs(db, new WatchClock(now), Configuration(OpenWrites))
                    .QueueMarketplaceDeliveryAfterDocument(world.Tenant.Id, tracked, "https://documents.example.test/direct.pdf", "corr", CancellationToken.None);
                var expected = setup switch
                {
                    "two-marketplaces" => (InvoiceStatus.ManualReview, "INVOICE_PACKAGE_CONNECTION_MISMATCH"),
                    "stage-provider" => (InvoiceStatus.ManualReview, InvoiceDeliveryEnvironmentPolicy.MismatchErrorCode),
                    _ => (InvoiceStatus.Accepted, InvoiceMarketplaceAutoDeliveryPolicy.PackageMissingCode)
                };
                Assert.Equal((expected.Item1, expected.Item2, now, version + 1), (tracked.Status, tracked.LastErrorCode, tracked.UpdatedAt, tracked.Version));
                Assert.DoesNotContain(db.ChangeTracker.Entries<IntegrationJob>(), entry => entry.State == EntityState.Added);
            }, db =>
            {
                db.PlatformConnections.Add(other);
                if (setup == "two-marketplaces") db.ShipmentPackages.Add(otherPackage);
                db.Invoices.Add(invoice);
            });
        }
    }
}
