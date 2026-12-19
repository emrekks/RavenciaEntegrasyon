using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// "Onayla ve Faturayı Kes" pressed again (write-flow review, 20 Dec 2026): each press of the window is a request of its own
// (a new Idempotency-Key), so the request key cannot stop a second fiscal document; the order can. A second confirmation of
// the same preview, one after the first or at the same moment, drafts no second invoice and queues no second submission.
// Tests only: nothing here changes how an invoice is issued.
public sealed partial class InvoicingWorkspaceWorkflowCharacterizationPostgreSqlTests
{
    // The first press drafted and queued the invoice; the second carries the digest of the preview before it, which the
    // order no longer matches (it has an invoice now): refused as stale, nothing written.
    [PostgreSqlFact]
    public async Task Confirm_PressedAgainUnderANewKey_DraftsNoSecondInvoiceAndQueuesNoSecondSubmission()
    {
        var world = NewWorld("wf-confirm-again");
        await WithWorldAsync(world, async () =>
        {
            var row = await RowAsync(world);
            var first = await ConfirmOneAsync(world, row, "wf-confirm-again-1");
            Assert.Equal("QUEUED", first.Status);

            var second = await ConfirmOneAsync(world, row, "wf-confirm-again-2");
            Assert.Equal(("PREVIEW_STALE", "REFRESH_PREVIEW", (Guid?)null), (second.Status, second.Action, second.JobId));
            Assert.Equal(1, await ReadAsync(db => db.Invoices.CountAsync(x => x.TenantId == world.Tenant.Id)));
            Assert.Equal(1, await ReadAsync(db => db.IntegrationJobs.CountAsync(x => x.TenantId == world.Tenant.Id && x.JobType == InvoicingJobTypes.InvoiceSubmit)));
        });
    }

    // Two presses at the same moment (two tabs, or a resend that overtook the first): the order's lock and the serializable
    // transaction let one through. The other waits and is refused (stale or a concurrent fiscal write) or, as on 20 Dec 2026,
    // fails with PostgreSQL's serialization error (40001) wrapped by the execution strategy, which ConfirmOneAsync's catch of
    // DbUpdateException does not take: the API answers it 500 instead of CONFLICT (Finding, reported, not changed here).
    // Either way one invoice and one submission.
    [PostgreSqlFact]
    public async Task Confirm_TwoPressesAtOnceUnderTwoKeys_MakeOneInvoiceAndOneSubmission()
    {
        var world = NewWorld("wf-confirm-race");
        await WithWorldAsync(world, async () =>
        {
            var row = await RowAsync(world);
            async Task<string> PressAsync(string key)
            {
                try { return (await ConfirmOneAsync(world, row, key)).Status; }
                catch (InvalidOperationException exception) when (exception.InnerException is DbUpdateException { InnerException: Npgsql.PostgresException { SqlState: "40001" } })
                {
                    return "SERIALIZATION_FAILURE";
                }
            }
            var outcomes = await Task.WhenAll(Task.Run(() => PressAsync("wf-confirm-race-1")), Task.Run(() => PressAsync("wf-confirm-race-2")));

            Assert.Single(outcomes, outcome => outcome == "QUEUED");
            Assert.Contains(outcomes.Single(outcome => outcome != "QUEUED"), new[] { "PREVIEW_STALE", "CONFLICT", "SERIALIZATION_FAILURE" });
            Assert.Equal(1, await ReadAsync(db => db.Invoices.CountAsync(x => x.TenantId == world.Tenant.Id)));
            Assert.Equal(1, await ReadAsync(db => db.IntegrationJobs.CountAsync(x => x.TenantId == world.Tenant.Id && x.JobType == InvoicingJobTypes.InvoiceSubmit)));
        });
    }
}
