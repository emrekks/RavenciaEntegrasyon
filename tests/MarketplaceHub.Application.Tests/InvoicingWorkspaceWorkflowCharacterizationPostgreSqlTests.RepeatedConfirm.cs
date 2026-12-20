using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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
    // transaction let one through. The other waited on the lock and is refused as stale, or, having read before the first
    // committed, its draft meets PostgreSQL's serialization error (40001, wrapped by the execution strategy): answered as the
    // item's concurrent fiscal write (CONFLICT), never as a failed request (until 20 Dec 2026 it escaped ConfirmOneAsync and
    // the request failed). Either way one invoice and one submission.
    [PostgreSqlFact]
    public async Task Confirm_TwoPressesAtOnceUnderTwoKeys_MakeOneInvoiceAndOneSubmission()
    {
        var world = NewWorld("wf-confirm-race");
        await WithWorldAsync(world, async () =>
        {
            var row = await RowAsync(world);
            var results = await Task.WhenAll(
                Task.Run(() => ConfirmOneAsync(world, row, "wf-confirm-race-1")),
                Task.Run(() => ConfirmOneAsync(world, row, "wf-confirm-race-2")));

            var queued = Assert.Single(results, result => result.Status == "QUEUED");
            var other = results.Single(result => !ReferenceEquals(result, queued));
            Assert.Contains(other.Status, new[] { "PREVIEW_STALE", "CONFLICT" });
            Assert.Equal(("REFRESH_PREVIEW", (Guid?)null), (other.Action, other.JobId));
            Assert.Equal(1, await ReadAsync(db => db.Invoices.CountAsync(x => x.TenantId == world.Tenant.Id)));
            Assert.Equal(1, await ReadAsync(db => db.IntegrationJobs.CountAsync(x => x.TenantId == world.Tenant.Id && x.JobType == InvoicingJobTypes.InvoiceSubmit)));
        });
    }

    // The 40001 case every time: the first confirmation is held at its commit until the second has asked for the order lock,
    // so the second reads before the first committed. Its draft meets the first invoice and PostgreSQL refuses it with 40001:
    // the item is answered CONFLICT, nothing of it is saved.
    [PostgreSqlFact]
    public async Task Confirm_APressThatReadBeforeTheOtherCommitted_IsAnsweredAsAConcurrentWrite()
    {
        var world = NewWorld("wf-confirm-40001");
        await WithWorldAsync(world, async () =>
        {
            var row = await RowAsync(world);
            var firstAtCommit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondAtLock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<InvoiceWorkspaceConfirmItemResult> PressAsync(IInterceptor interceptor, string key)
            {
                await using var db = fixture.CreateContextWith(interceptor);
                var confirmed = await Service(db, world).ConfirmWorkspaceInvoicesAsync(world.Tenant.Id,
                    new InvoiceWorkspacePreviewConfirmRequest([new(row.OrderId, row.PackageId, row.ProviderConnectionId, row.PreviewDigest)], true), key, $"corr-{key}", CancellationToken.None);
                Assert.True(confirmed.Succeeded, confirmed.Error?.Message);
                return Assert.Single(confirmed.Value!.Items);
            }
            // The second's lock statement is on its way when the first commits (half a second for it to reach the server and wait).
            var release = secondAtLock.Task.ContinueWith(_ => Task.Delay(500), TaskScheduler.Default).Unwrap();
            var first = Task.Run(() => PressAsync(new HoldCommit(firstAtCommit, release), "wf-confirm-40001-1"));
            await firstAtCommit.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var second = Task.Run(() => PressAsync(new SignalOrderLock(secondAtLock), "wf-confirm-40001-2"));

            Assert.Equal("QUEUED", (await first).Status);
            var conflict = await second;
            Assert.Equal(("CONFLICT", "REFRESH_PREVIEW", (Guid?)null, (Guid?)null), (conflict.Status, conflict.Action, conflict.InvoiceId, conflict.JobId));
            Assert.Equal(1, await ReadAsync(db => db.Invoices.CountAsync(x => x.TenantId == world.Tenant.Id)));
            Assert.Equal(1, await ReadAsync(db => db.IntegrationJobs.CountAsync(x => x.TenantId == world.Tenant.Id && x.JobType == InvoicingJobTypes.InvoiceSubmit)));
        });
    }

    // Holds the confirmation's commit until `release`; says when it got there.
    private sealed class HoldCommit(TaskCompletionSource reached, Task release) : DbTransactionInterceptor
    {
        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            reached.TrySetResult();
            await release.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            return result;
        }
    }

    // Says when the confirmation sends its order lock (InvoiceOrderMutationLock's SELECT … FOR UPDATE).
    private sealed class SignalOrderLock(TaskCompletionSource sent) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FOR UPDATE", StringComparison.Ordinal)) sent.TrySetResult();
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
