using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The link of an invoice that waited for its adjustment, or whose cancellation was refused, when its tenant was closed (TenantReopening).
public sealed partial class PostgreSqlInvoicingDeepAuditTests
{
    // Unsent at the closing: once the return is taken back the invoice is valid again, but the owner sends its link, also when the job that
    // tried it is long gone. A link that was on the marketplace at the closing and is dropped later goes out by itself, as in any tenant.
    [PostgreSqlTheory]
    [InlineData("REVOKED", "DEAD", InvoiceStatus.AdjustmentRequired)]
    [InlineData("REVOKED", "SUCCEEDED", InvoiceStatus.AdjustmentRequired)]
    [InlineData("REVOKED", null, InvoiceStatus.AdjustmentRequired)]
    [InlineData("REVOKED", "DEAD", InvoiceStatus.CancellationRejected)]
    [InlineData("RETRYABLE_FAILURE", "DEAD", InvoiceStatus.AdjustmentRequired)]
    [InlineData("RETRYABLE_FAILURE", null, InvoiceStatus.AdjustmentRequired)]
    [InlineData("STARTED", "DEAD", InvoiceStatus.AdjustmentRequired)]
    [InlineData("UNKNOWN", "DEAD", InvoiceStatus.AdjustmentRequired)]
    [InlineData(null, "DEAD", InvoiceStatus.AdjustmentRequired)]
    [InlineData("CONFIRMED", "SUCCEEDED", InvoiceStatus.AdjustmentRequired)]
    public async Task AReturnTakenBackAfterTheReopening_LeavesTheUnsentLinkToTheOwner(string? delivery, string? job, InvoiceStatus withheld)
    {
        var seed = NewDeliveredSeed($"reopen-{delivery?[..6] ?? "none"}-{job?[..4] ?? "none"}-{(int)withheld}", withheld);
        seed.Invoice.LastErrorCode = withheld == InvoiceStatus.AdjustmentRequired ? AdjustmentCode : "EFATURAM_REQUEST_REJECTED";
        var state = await SeedDeliveredOrderAsync(seed, returnedA: true, returnedB: true);
        try
        {
            var closedAt = fixture.Now.AddMinutes(-30);
            await using (var db = fixture.CreateContext())
            {
                if (delivery is null) await db.MarketplaceDeliveryStates.Where(row => row.Id == state.Id).ExecuteDeleteAsync();
                else await db.MarketplaceDeliveryStates.Where(row => row.Id == state.Id).ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, delivery).SetProperty(row => row.UpdatedAt, closedAt.AddHours(-1)));
                if (job is not null)
                {
                    var ended = NewDeliveryJob(seed, seed.Invoice.Id, "before-closing", job == "DEAD" ? JobStatus.Dead : JobStatus.Succeeded, 0);
                    ended.CreatedAt = closedAt.AddHours(-1);
                    db.IntegrationJobs.Add(ended);
                    await db.SaveChangesAsync();
                }
                await db.Tenants.Where(tenant => tenant.Id == seed.Tenant.Id).ExecuteUpdateAsync(set => set.SetProperty(tenant => tenant.ClosedAt, closedAt));
                await TenantReopening.StopQueuedAsync(db, seed.Tenant.Id, closedAt.AddMinutes(10), CancellationToken.None);
                await db.SaveChangesAsync();
                // Dropped by the marketplace only after the reopening.
                if (delivery == "CONFIRMED")
                    await db.MarketplaceDeliveryStates.Where(row => row.Id == state.Id).ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, "REVOKED").SetProperty(row => row.UpdatedAt, closedAt.AddMinutes(20)));
            }

            await TakeReturnBackAsync(seed, "rejected");
            await ScanAsync(seed);
            await ScanAsync(seed);
            if (delivery != "CONFIRMED")
            {
                Assert.Equal((0, delivery is null ? InvoiceStatus.Accepted : InvoiceStatus.ManualReview), (await RunQueuedDeliveriesAsync(seed), (await InvoiceStateAsync(seed)).Status));
                await using var db = fixture.CreateContext();
                var service = NewBillingService(db, OpenWrites);
                // One without an answer is sent from the invoice list (DELIVERY_ONLY), a refused or dropped one also by the invoice page's own button.
                var sent = delivery is null or "STARTED" or "UNKNOWN"
                    ? await service.EnqueueDeliveryAsync(seed.Tenant.Id, seed.Invoice.Id, "owner-sends", "owner-sends", CancellationToken.None)
                    : await service.RetryDeliveryAsync(seed.Tenant.Id, seed.Invoice.Id, "owner-sends", "owner-sends", CancellationToken.None);
                Assert.True(sent.Succeeded, sent.Error?.Message);
            }
            // A try of this seed without an answer has no request of its own to repeat (its hash is made up), so its job is only queued here.
            if (delivery is "RETRYABLE_FAILURE" or "STARTED" or "UNKNOWN")
            {
                await using var db = fixture.CreateContext();
                Assert.Equal(1, await db.IntegrationJobs.CountAsync(row => row.TenantId == seed.Tenant.Id && row.JobType == InvoicingJobTypes.MarketplaceDelivery && row.Status == JobStatus.Pending));
            }
            else Assert.Equal((1, (InvoiceStatus.Completed, (string?)null)), (await RunQueuedDeliveriesAsync(seed), await InvoiceStateAsync(seed)));
        }
        finally
        {
            await DeleteReadTenantAsync(seed);
        }
    }

    // The owner has sent it since the reopening, by a new job or by sending the old one again: a link dropped after that goes out by itself.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReturnTakenBackAfterTheOwnersOwnSend_SendsTheDroppedLink(bool newJob)
    {
        var seed = NewDeliveredSeed($"reopen-own-send-{newJob}", InvoiceStatus.AdjustmentRequired);
        seed.Invoice.LastErrorCode = AdjustmentCode;
        var state = await SeedDeliveredOrderAsync(seed, returnedA: true, returnedB: true);
        try
        {
            var closedAt = fixture.Now.AddMinutes(-30);
            await using (var db = fixture.CreateContext())
            {
                await db.MarketplaceDeliveryStates.Where(row => row.Id == state.Id).ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, "REVOKED").SetProperty(row => row.UpdatedAt, closedAt.AddHours(-1)));
                await db.Tenants.Where(tenant => tenant.Id == seed.Tenant.Id).ExecuteUpdateAsync(set => set.SetProperty(tenant => tenant.ClosedAt, closedAt));
                var own = NewDeliveryJob(seed, seed.Invoice.Id, "own-send", JobStatus.Dead, 0);
                own.CreatedAt = newJob ? closedAt.AddMinutes(15) : closedAt.AddHours(-1);
                db.IntegrationJobs.Add(own);
                if (!newJob) db.JobAttempts.Add(new JobAttempt { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, JobId = own.Id, AttemptNumber = 2, StartedAt = closedAt.AddMinutes(15) });
                await db.SaveChangesAsync();
            }

            await TakeReturnBackAsync(seed, "rejected");
            await ScanAsync(seed);
            Assert.Equal((1, (InvoiceStatus.Completed, (string?)null)), (await RunQueuedDeliveriesAsync(seed), await InvoiceStateAsync(seed)));
        }
        finally
        {
            await DeleteReadTenantAsync(seed);
        }
    }

    // Two packages: the first one's link was on the marketplace at the closing, the second one had never been sent. That second link is the
    // owner's to send too, whatever the first one's delivery row says.
    [PostgreSqlFact]
    public async Task AReturnTakenBackAfterTheReopening_LeavesThePackageThatWasNeverSentToTheOwner()
    {
        var seed = NewDeliveredSeed("reopen-second-package", InvoiceStatus.AdjustmentRequired);
        seed.Invoice.LastErrorCode = AdjustmentCode;
        await SeedDeliveredOrderAsync(seed, returnedA: true, returnedB: true);
        try
        {
            var closedAt = fixture.Now.AddMinutes(-30);
            await using (var db = fixture.CreateContext())
            {
                var second = await db.ShipmentPackages.AsNoTracking().SingleAsync(package => package.Id == seed.Package.Id);
                second.Id = Guid.CreateVersion7();
                second.ExternalPackageId = $"{second.ExternalPackageId}-2";
                db.ShipmentPackages.Add(second);
                await db.Tenants.Where(tenant => tenant.Id == seed.Tenant.Id).ExecuteUpdateAsync(set => set.SetProperty(tenant => tenant.ClosedAt, closedAt));
                await db.SaveChangesAsync();
                await TenantReopening.StopQueuedAsync(db, seed.Tenant.Id, closedAt.AddMinutes(10), CancellationToken.None);
                await db.SaveChangesAsync();
            }

            await TakeReturnBackAsync(seed, "rejected");
            await ScanAsync(seed);
            await ScanAsync(seed);
            Assert.Equal((0, InvoiceStatus.ManualReview), (await RunQueuedDeliveriesAsync(seed), (await InvoiceStateAsync(seed)).Status));
        }
        finally
        {
            await DeleteReadTenantAsync(seed);
        }
    }
}
