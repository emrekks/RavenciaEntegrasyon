using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner, 1 Jan 2027: cancelling an invoice's waiting submission no longer leaves the invoice "Gönderiliyor" for good. What never left the
// panel can be sent again by the owner; what may have left cannot; nothing is sent by itself.
public sealed partial class InvoicingWorkspaceWorkflowCharacterizationPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task ACancelledWaitingSubmission_LeavesTheInvoiceForTheOwnerToSendAgain()
    {
        var world = NewWorld("sub-withdrawn");
        await WithWorldAsync(world, async () =>
        {
            var invoiceId = (await ConfirmOneAsync(world, await RowAsync(world), "withdrawn")).InvoiceId!.Value;
            var job = Assert.Single(await TenantJobsAsync(world, InvoicingJobTypes.InvoiceSubmit));
            await using (var db = fixture.CreateContext())
                Assert.True((await new JobOperationsService(db, fixture.TimeProvider).CancelAsync(world.Tenant.Id, job.Id, CancellationToken.None)).Succeeded);

            var stopped = await StoredInvoiceAsync(invoiceId);
            Assert.Equal((InvoiceStatus.Submitting, InvoiceSubmissionOutcomePolicy.WithdrawnCode, null), (stopped.Status, stopped.LastErrorCode, stopped.ExternalReference));
            Assert.True(InvoiceDeliveryPolicies.IsStoppedBeforeProvider(stopped.Status, stopped.LastErrorCode, stopped.ExternalReference));
            // The scan that looks after invoices queues no submission of its own.
            await ScanAsync(world, fixture.Now.AddDays(1));
            Assert.Equal(JobStatus.Cancelled, Assert.Single(await TenantJobsAsync(world, InvoicingJobTypes.InvoiceSubmit)).Status);

            await using (var db = fixture.CreateContext())
            {
                var again = await Service(db, world).EnqueueSubmitAsync(world.Tenant.Id, invoiceId, stopped.Version, "withdrawn-again", "test", CancellationToken.None);
                Assert.True(again.Succeeded, again.Error?.Message);
            }
            var resent = await StoredInvoiceAsync(invoiceId);
            Assert.Equal((InvoiceStatus.Submitting, null), (resent.Status, resent.LastErrorCode));
            Assert.Single(await TenantJobsAsync(world, InvoicingJobTypes.InvoiceSubmit), item => item.Status == JobStatus.Pending);
        });
    }

    // A running submission that is stopped, and a waiting one whose earlier request has no known answer, may be at E-Faturam.
    [PostgreSqlTheory]
    [InlineData("running")]
    [InlineData("unanswered")]
    public async Task ASubmissionThatMayHaveLeft_IsNotOfferedAgain(string case_)
    {
        var world = NewWorld($"sub-left-{case_}");
        await WithWorldAsync(world, async () =>
        {
            var invoiceId = (await ConfirmOneAsync(world, await RowAsync(world), case_)).InvoiceId!.Value;
            var job = Assert.Single(await TenantJobsAsync(world, InvoicingJobTypes.InvoiceSubmit));
            await using (var db = fixture.CreateContext())
            {
                if (case_ == "running") await db.IntegrationJobs.Where(x => x.Id == job.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, JobStatus.Leased));
                else
                {
                    db.InvoiceSubmissionAttempts.Add(new InvoiceSubmissionAttempt { Id = Guid.CreateVersion7(), TenantId = world.Tenant.Id, InvoiceId = invoiceId, AttemptNumber = 1, Outcome = "STARTED", RequestHash = "x", StartedAt = fixture.Now });
                    await db.SaveChangesAsync();
                }
            }
            await using (var db = fixture.CreateContext())
                Assert.True((await new JobOperationsService(db, fixture.TimeProvider).CancelAsync(world.Tenant.Id, job.Id, CancellationToken.None)).Succeeded);

            var stored = await StoredInvoiceAsync(invoiceId);
            Assert.Equal((InvoiceStatus.Submitting, null), (stored.Status, stored.LastErrorCode));
        });
    }
}
