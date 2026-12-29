using System.Data.Common;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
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

    // The 40001 case every time: the first confirmation is held at its commit until the second waits for its order lock,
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
            async Task<InvoiceWorkspaceConfirmItemResult> PressAsync(AppDbContext context, string key)
            {
                await using var db = context;
                var confirmed = await Service(db, world).ConfirmWorkspaceInvoicesAsync(world.Tenant.Id,
                    new InvoiceWorkspacePreviewConfirmRequest([new(row.OrderId, row.PackageId, row.ProviderConnectionId, row.PreviewDigest)], true), key, $"corr-{key}", CancellationToken.None);
                Assert.True(confirmed.Succeeded, confirmed.Error?.Message);
                return Assert.Single(confirmed.Value!.Items);
            }
            var first = Task.Run(() => PressAsync(fixture.CreateContextWith(new HoldCommit(firstAtCommit, UntilAStatementWaitsForAsync)), "wf-confirm-40001-1"));
            await firstAtCommit.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var second = Task.Run(() => PressAsync(fixture.CreateContext(), "wf-confirm-40001-2"));

            Assert.Equal("QUEUED", (await first).Status);
            var conflict = await second;
            Assert.Equal(("CONFLICT", "REFRESH_PREVIEW", (Guid?)null, (Guid?)null), (conflict.Status, conflict.Action, conflict.InvoiceId, conflict.JobId));
            Assert.Equal(1, await ReadAsync(db => db.Invoices.CountAsync(x => x.TenantId == world.Tenant.Id)));
            Assert.Equal(1, await ReadAsync(db => db.IntegrationJobs.CountAsync(x => x.TenantId == world.Tenant.Id && x.JobType == InvoicingJobTypes.InvoiceSubmit)));
        });
    }

    // One order of a bulk confirmation conflicts while its lock is taken (an order read saved it meanwhile): that order is the
    // conflict, the ones before and after it are queued and named, and the request never fails as a whole.
    [PostgreSqlFact]
    public async Task Confirm_ABulkPressWhoseSecondOrderConflicts_NamesItAndQueuesTheOthers()
    {
        var world = NewWorld("wf-confirm-bulk-lock");
        List<(Order Order, ShipmentPackage Package)> others = [];
        await WithWorldAsync(world, async () =>
        {
            InvoiceWorkspacePreviewTarget[] targets = [new(world.Order.Id, world.Package.Id, world.Provider.Id), .. others.Select(x => new InvoiceWorkspacePreviewTarget(x.Order.Id, x.Package.Id, world.Provider.Id))];
            var rows = (await PreviewAsync(world, targets)).Value!;
            Assert.All(rows, row => Assert.True(row.CanConfirm, row.BlockedReason));

            await using var db = fixture.CreateContextWith(new FailOrderLock(others[0].Order.Id));
            var confirmed = await Service(db, world).ConfirmWorkspaceInvoicesAsync(world.Tenant.Id, new InvoiceWorkspacePreviewConfirmRequest(
                rows.Select(row => new InvoiceWorkspacePreviewConfirmation(row.OrderId, row.PackageId, row.ProviderConnectionId, row.PreviewDigest)).ToArray(), true), "wf-confirm-bulk-lock", "corr", CancellationToken.None);

            Assert.True(confirmed.Succeeded, confirmed.Error?.Message);
            Assert.Equal([(world.Package.Id, "QUEUED"), (others[0].Package.Id, "CONFLICT"), (others[1].Package.Id, "QUEUED")], confirmed.Value!.Items.Select(item => (item.PackageId, item.Status)));
            Assert.Contains("bu onayla fatura kesilmedi", confirmed.Value!.Items[1].Message, StringComparison.Ordinal);
            Assert.Equal(new[] { world.Order.Id, others[1].Order.Id }.Order(), (await ReadAsync(read => read.Invoices.Where(x => x.TenantId == world.Tenant.Id).Select(x => x.OrderId).ToListAsync())).Order());
            Assert.Equal(2, await ReadAsync(read => read.IntegrationJobs.CountAsync(x => x.TenantId == world.Tenant.Id && x.JobType == InvoicingJobTypes.InvoiceSubmit)));
        }, db =>
        {
            foreach (var number in new[] { "b", "c" })
            {
                var order = NewOrder(world.Tenant.Id, world.Marketplace.Id, $"wf-confirm-bulk-lock-{number}", 120m);
                var package = NewPackage(world.Tenant.Id, world.Marketplace.Id, order.Id, $"wf-confirm-bulk-lock-{number}-package", 120m);
                others.Add((order, package));
                db.Orders.Add(order);
                db.ShipmentPackages.Add(package);
                db.OrderLines.Add(NewLine(world, "Karakterizasyon ürünü", 1m, 120m, order.Id));
            }
        });
    }

    // Orders confirmed together go to E-Faturam one after another (29 Dec 2026: it refused one of 16 sent at the same moment). The next
    // submission stays in the queue, with no try spent, until the running one ends; the status read of an invoice does not wait.
    [PostgreSqlFact]
    public async Task Confirm_ABulkPress_SendsItsInvoicesOneAtATime()
    {
        var world = NewWorld("wf-confirm-one-by-one");
        var second = NewOrder(world.Tenant.Id, world.Marketplace.Id, "wf-confirm-one-by-one-b", 120m);
        var secondPackage = NewPackage(world.Tenant.Id, world.Marketplace.Id, second.Id, "wf-confirm-one-by-one-b-package", 120m);
        await WithWorldAsync(world, async () =>
        {
            var rows = (await PreviewAsync(world, [new(world.Order.Id, world.Package.Id, world.Provider.Id), new(second.Id, secondPackage.Id, world.Provider.Id)])).Value!;
            await using var db = fixture.CreateContext();
            var confirmed = await Service(db, world).ConfirmWorkspaceInvoicesAsync(world.Tenant.Id, new InvoiceWorkspacePreviewConfirmRequest(
                rows.Select(row => new InvoiceWorkspacePreviewConfirmation(row.OrderId, row.PackageId, row.ProviderConnectionId, row.PreviewDigest)).ToArray(), true), "wf-confirm-one-by-one", "corr", CancellationToken.None);
            var jobs = confirmed.Value!.Items.Select(item => item.JobId!.Value).ToArray();
            Assert.Equal(2, jobs.Length);
            var statusRead = NewJob(world, InvoicingJobTypes.InvoiceReconcile, confirmed.Value.Items[0].InvoiceId!.Value, JobStatus.Pending);
            db.IntegrationJobs.Add(statusRead);
            await db.SaveChangesAsync();

            async Task<LeasedJob?> LeaseAsync(Guid id)
            {
                await using var context = fixture.CreateContext();
                return await JobLeases.For(context, fixture.TokenHasher, TimeProvider.System).TryLeaseAsync(JobRetryPolicy.DefaultLeaseDuration, null, null, CancellationToken.None, null, id);
            }
            var running = await LeaseAsync(jobs[0]);
            Assert.NotNull(running);
            Assert.Null(await LeaseAsync(jobs[1]));
            Assert.Equal((JobStatus.Pending, 0), await ReadAsync(read => read.IntegrationJobs.Where(x => x.Id == jobs[1]).Select(x => new ValueTuple<JobStatus, int>(x.Status, x.AttemptCount)).SingleAsync()));
            Assert.NotNull(await LeaseAsync(statusRead.Id));

            await using (var context = fixture.CreateContext())
                Assert.True(await JobLeases.For(context, fixture.TokenHasher, TimeProvider.System).CompleteAsync(jobs[0], running.LeaseToken,
                    JobExecutionResult.FromAdapterError(new(AdapterErrorClass.Authentication, "EFATURAM_AUTHENTICATION_FAILED", "refused", null, null, null)), CancellationToken.None));
            // A refused sign-in is the first invoice's own answer: the second is tried at once and says so itself, as before.
            Assert.NotNull(await LeaseAsync(jobs[1]));
        }, db =>
        {
            db.Orders.Add(second);
            db.ShipmentPackages.Add(secondPackage);
            db.OrderLines.Add(NewLine(world, "Karakterizasyon ürünü", 1m, 120m, second.Id));
        });
    }

    // The lock of the given order meets a serialization failure, as PostgreSQL raises it for a row saved since the snapshot.
    private sealed class FailOrderLock(Guid orderId) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM sales.orders", StringComparison.Ordinal) && command.CommandText.Contains("FOR UPDATE", StringComparison.Ordinal)
                && command.Parameters.Cast<DbParameter>().Any(parameter => parameter.Value is Guid id && id == orderId))
                throw new PostgresException("could not serialize access due to concurrent update", "ERROR", "ERROR", PostgresErrorCodes.SerializationFailure);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    // Until PostgreSQL shows another backend waiting for a lock that `holderPid` holds.
    private async Task UntilAStatementWaitsForAsync(int holderPid)
    {
        await using var watcher = fixture.CreateContext();
        for (var until = DateTime.UtcNow.AddSeconds(30); DateTime.UtcNow < until; await Task.Delay(25))
            if ((await watcher.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM pg_stat_activity WHERE {holderPid} = ANY(pg_blocking_pids(pid))""").ToListAsync())[0] > 0) return;
        Assert.Fail("The second confirmation never waited for the first one's order lock.");
    }

    // Says when the confirmation got to its commit and holds it there until `release` of its backend's pid is done.
    private sealed class HoldCommit(TaskCompletionSource reached, Func<int, Task> release) : DbTransactionInterceptor
    {
        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            reached.TrySetResult();
            await release(((NpgsqlConnection)transaction.Connection!).ProcessID);
            return result;
        }
    }
}
