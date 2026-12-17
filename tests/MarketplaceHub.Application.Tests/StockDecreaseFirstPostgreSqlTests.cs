using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner, 16 Dec 2026: a stock decrease goes ahead of the price and stock queue of its store, on every marketplace. The jobs are
// leased the way the worker's "yazma" lane leases them (DispatcherLanes.LeaseFilters, connection fairness on), from a database
// of this class alone, so no other test's job can be the next one.
[Collection("postgres-integration")]
public sealed partial class StockDecreaseFirstPostgreSqlTests(StockDecreaseFirstPostgreSqlTests.QueueDatabase database) : IClassFixture<StockDecreaseFirstPostgreSqlTests.QueueDatabase>, IAsyncLifetime
{
    private const int QueuedPriceJobs = 300;
    private static readonly Guid Actor = Guid.CreateVersion7();

    public static TheoryData<string> Platforms => new() { "TRENDYOL", "HEPSIBURADA", "N11", "PAZARAMA", "PTTAVM", "SHOPIFY" };

    public Task InitializeAsync() => Task.CompletedTask;

    // The queue is empty again for the next test.
    public Task DisposeAsync() => database.EmptyQueueAsync();

    // 15 Dec 2026 on live: 1,344 price edits kept a sale's stock from Pazarama for over an hour. The sale's dispatch is leased
    // next, and so is the send it makes; the price jobs keep their priority and go on after them.
    [PostgreSqlTheory]
    [MemberData(nameof(Platforms))]
    public async Task ASaleBehindThreeHundredPriceJobs_IsLeasedNext_AndSoIsItsSend(string platform)
    {
        var store = await SeedStoreAsync(platform);
        await QueuePriceJobsAsync(store, QueuedPriceJobs);
        await SellAsync(store, 1m);

        var dispatch = await LeaseNextWriteAsync();
        Assert.Equal((MarketplaceJobTypes.StockProjectionDispatch, JobPriorityPolicy.Realtime), (dispatch?.JobType, dispatch?.Priority));
        await RunAsync(dispatch!);

        var send = await LeaseNextWriteAsync();
        Assert.Equal((MarketplaceJobTypes.PriceInventorySync, JobPriorityPolicy.Realtime), (send?.JobType, send?.Priority));
        var payload = Payload(send!.PayloadJson);
        Assert.Equal(store.Variant.Id, payload.VariantId);
        Assert.Equal(9m, Assert.Single(payload.Lines, line => line.VariantId == store.Variant.Id).Quantity);
        // The answer is read by the same job, at the same priority, as before.
        await CompleteAsync(send, JobExecutionResult.Retry("PRICE_INVENTORY_BATCH_PENDING", "test", TimeSpan.FromMilliseconds(1)));
        await Task.Delay(20);
        Assert.Equal(send.Id, (await LeaseNextWriteAsync())?.Id);

        await using var db = database.CreateContext();
        Assert.Equal(QueuedPriceJobs, await db.IntegrationJobs.CountAsync(x => x.JobDedupKey.StartsWith("queued-price:") && x.Priority == JobPriorityPolicy.Interactive && x.Status == JobStatus.Pending));
    }

    // One sale lowers the stock on every store of the tenant; two workers leasing at the same moment take one store each.
    [PostgreSqlFact]
    public async Task TwoWorkersLeasingAtOnce_TakeTheSaleOfTwoStores_NeverTwoJobsOfOne()
    {
        var pazarama = await SeedStoreAsync("PAZARAMA");
        var pttAvm = await AddConnectionAsync(pazarama, "PTTAVM");
        await QueuePriceJobsAsync(pazarama, QueuedPriceJobs);
        await QueuePriceJobsAsync(pttAvm, QueuedPriceJobs);
        await SellAsync(pazarama, 1m);

        var leased = (await Task.WhenAll(LeaseNextWriteAsync(), LeaseNextWriteAsync())).OfType<LeasedJob>().ToList();
        // A lease that met the other's row (SKIP LOCKED) took nothing; the next one takes the second store's sale.
        if (leased.Count < 2 && await LeaseNextWriteAsync() is { } second) leased.Add(second);
        Assert.Equal(new[] { pazarama.Connection.Id, pttAvm.Connection.Id }.Order(), leased.Select(job => job.ConnectionId!.Value).Order());
        Assert.All(leased, job => Assert.Equal((MarketplaceJobTypes.StockProjectionDispatch, JobPriorityPolicy.Realtime), (job.JobType, job.Priority)));
        // Both stores run their sale: no price job of either starts beside it (one job of the store's "stock" group at a time).
        Assert.Null(await LeaseNextWriteAsync());
    }

    // The same values already wait as a price edit's job: the sale would be taken as already queued and wait behind the pile,
    // so that job goes ahead instead. Nothing else of it changes.
    [PostgreSqlTheory]
    [InlineData(JobStatus.Pending)]
    [InlineData(JobStatus.RetryScheduled)]
    public async Task TheSameValuesAlreadyQueued_AreRaised_AndNothingElseOfThatJobChanges(JobStatus status)
    {
        var store = await SeedStoreAsync("PAZARAMA");
        var waiting = await QueueSameValuesAsPriceEditAsync(store);
        await using (var db = database.CreateContext())
        {
            var tried = status == JobStatus.RetryScheduled;
            await db.IntegrationJobs.Where(x => x.Id == waiting.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, status)
                .SetProperty(x => x.AttemptCount, tried ? 2 : 0).SetProperty(x => x.LastErrorCode, tried ? "REMOTE_TRANSIENT" : null));
            waiting = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == waiting.Id);
        }
        await QueuePriceJobsAsync(store, QueuedPriceJobs);

        var dispatch = await LeaseNextWriteAsync();
        Assert.Equal((MarketplaceJobTypes.StockProjectionDispatch, JobPriorityPolicy.Realtime), (dispatch?.JobType, dispatch?.Priority));
        await RunAsync(dispatch!);

        var raised = Assert.Single(await SendsAsync(store));
        Assert.Equal((waiting.Id, JobPriorityPolicy.Realtime, waiting.Version + 1), (raised.Id, raised.Priority, raised.Version));
        Assert.Equal(Snapshot(waiting), Snapshot(raised));
        Assert.Equal(waiting.Id, (await LeaseNextWriteAsync())?.Id);
    }

    // A job that is running or has ended keeps its priority, the owner's own (-3) too.
    [PostgreSqlTheory]
    [InlineData(JobStatus.Leased, JobPriorityPolicy.Interactive)]
    [InlineData(JobStatus.Succeeded, JobPriorityPolicy.Interactive)]
    [InlineData(JobStatus.Blocked, JobPriorityPolicy.Interactive)]
    [InlineData(JobStatus.Leased, JobPriorityPolicy.UserAction)]
    [InlineData(JobStatus.Succeeded, JobPriorityPolicy.UserAction)]
    public async Task AJobOfTheSameValuesThatRunsOrHasEnded_KeepsItsPriority(JobStatus status, int priority)
    {
        var store = await SeedStoreAsync("PAZARAMA");
        var waiting = await QueueSameValuesAsPriceEditAsync(store);
        await using (var db = database.CreateContext())
        {
            DateTimeOffset? ended = status is JobStatus.Succeeded or JobStatus.Blocked ? DateTimeOffset.UtcNow : null;
            var error = status == JobStatus.Blocked ? "PRICE_INVENTORY_REJECTED" : null;
            await db.IntegrationJobs.Where(x => x.Id == waiting.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, status).SetProperty(x => x.Priority, priority)
                .SetProperty(x => x.LastErrorCode, error).SetProperty(x => x.CompletedAt, ended));
            waiting = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == waiting.Id);
        }
        await RunUnleasedAsync(Assert.Single(await DispatchesAsync(store, "order")));

        var kept = Assert.Single(await SendsAsync(store));
        Assert.Equal((waiting.Priority, waiting.Version), (kept.Priority, kept.Version));
        Assert.Equal(Snapshot(waiting), Snapshot(kept));
    }

    // A worker leases the waiting job while the sale's dispatch is about to raise it: the update waits for the lease's row lock,
    // then finds the job running and leaves it alone. The lease stays whole (its version, its attempt, its token).
    [PostgreSqlFact]
    public async Task AWorkerTakingTheWaitingJobAtThatMoment_KeepsItAsItLeasedIt()
    {
        var store = await SeedStoreAsync("PAZARAMA");
        var waiting = await QueueSameValuesAsPriceEditAsync(store);
        var sale = Assert.Single(await DispatchesAsync(store, "order"));
        var gate = new BeforeCommit();
        await using var leasing = database.CreateContext(gate);
        var lease = Task.Run(() => LeaseJobAsync(leasing, waiting.Id));
        await gate.Reached.WaitAsync(TimeSpan.FromSeconds(30));
        // The job row is updated but not committed: the dispatch still reads it as waiting.
        var dispatch = Task.Run(() => RunUnleasedAsync(sale));
        try { await UntilSomeoneWaitsForARowAsync(); }
        finally { gate.Release(); }
        var leased = await lease;
        await dispatch;

        Assert.NotNull(leased);
        var job = Assert.Single(await SendsAsync(store));
        Assert.Equal((JobStatus.Leased, JobPriorityPolicy.Interactive, 1, waiting.Version + 1), (job.Status, job.Priority, job.AttemptCount, job.Version));
        Assert.True(await CompleteAsync(leased!, JobExecutionResult.Success()));
    }

    // The raise and the lease of one job at the same moment, many times over: the lease never fails on the job's version, and
    // the job runs exactly once, whichever came first.
    [PostgreSqlFact]
    public async Task RaisingAndLeasingAtOnce_NeverBreaksTheLease()
    {
        var store = await SeedStoreAsync("PAZARAMA");
        var waiting = await QueueSameValuesAsPriceEditAsync(store);
        var sale = Assert.Single(await DispatchesAsync(store, "order"));
        for (var round = 0; round < 15; round++)
        {
            await using (var db = database.CreateContext())
            {
                await db.JobAttempts.Where(x => x.JobId == waiting.Id).ExecuteDeleteAsync();
                await db.IntegrationJobs.Where(x => x.Id == waiting.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Pending).SetProperty(x => x.Priority, JobPriorityPolicy.Interactive)
                    .SetProperty(x => x.AttemptCount, 0).SetProperty(x => x.StartedAt, (DateTimeOffset?)null).SetProperty(x => x.LeaseTokenHash, (string?)null).SetProperty(x => x.LeaseExpiresAt, (DateTimeOffset?)null));
            }
            await using var leasing = database.CreateContext();
            var lease = LeaseJobAsync(leasing, waiting.Id);
            await Task.WhenAll(lease, RunUnleasedAsync(sale));
            var leased = await lease;
            if (leased is null)
            {
                // SKIP LOCKED: the lease met the raise and took nothing; the next one takes the raised job.
                await using var again = database.CreateContext();
                leased = await LeaseJobAsync(again, waiting.Id);
                Assert.Equal(JobPriorityPolicy.Realtime, leased?.Priority);
            }
            var job = Assert.Single(await SendsAsync(store));
            Assert.Equal((JobStatus.Leased, 1, leased!.Priority), (job.Status, job.AttemptCount, job.Priority));
        }
    }

    // A stock increase and a price edit wait in the queue as before, and so do the sends they make.
    [PostgreSqlTheory]
    [InlineData("increase")]
    [InlineData("price-edit")]
    public async Task AnIncreaseAndAPriceEdit_StayBehindTheQueuedPriceJobs(string change)
    {
        var store = await SeedStoreAsync("PAZARAMA");
        await QueuePriceJobsAsync(store, 3);
        if (change == "increase") await CountAsync(store, 12m);
        else await EditPriceAsync(store, store.Offer.Id, 130m);

        var dispatch = Assert.Single(await DispatchesAsync(store, change == "increase" ? "manual" : "price"));
        Assert.Equal(JobPriorityPolicy.Interactive, dispatch.Priority);
        for (var queued = 0; queued < 3; queued++)
        {
            var job = await LeaseNextWriteAsync();
            Assert.Equal((MarketplaceJobTypes.PriceInventorySync, JobPriorityPolicy.Interactive), (job?.JobType, job?.Priority));
            await CompleteAsync(job!, JobExecutionResult.Success());
        }
        var leased = await LeaseNextWriteAsync();
        Assert.Equal(dispatch.Id, leased?.Id);
        await RunAsync(leased!);
        Assert.Equal(JobPriorityPolicy.Interactive, Assert.Single(await SendsAsync(store)).Priority);
    }

    // Every movement that reaches the marketplaces, in the order a store lives it. What counts is the available stock on either
    // side of the movement: what lowers it goes ahead, what raises it (or leaves it) does not.
    [PostgreSqlFact]
    public async Task TheMovementItselfSaysWhetherTheStockWentDown()
    {
        var store = await SeedStoreAsync("TRENDYOL");
        var other = await AddConnectionAsync(store, "N11");
        var line = NewLine(store, 2m);

        await ExpectAsync("a sale", JobPriorityPolicy.Realtime, 8m, () => ProjectAsync(store, (line, -60)));
        line.CancelledQuantity = 1m;
        await ExpectAsync("a cancelled unit", JobPriorityPolicy.Interactive, 9m, () => ProjectAsync(store, (line, -50)));
        await ExpectAsync("a manual decrease", JobPriorityPolicy.Writes, 8m, () => AdjustAsync(store, -1m));
        await ExpectAsync("a manual increase", JobPriorityPolicy.Interactive, 10m, () => AdjustAsync(store, 2m));
        await ExpectAsync("a count below", JobPriorityPolicy.Writes, 6m, () => CountAsync(store, 6m));
        await ExpectAsync("a count above", JobPriorityPolicy.Interactive, 7m, () => CountAsync(store, 7m));
        await ExpectAsync("the marketplace's lower stock taken over", JobPriorityPolicy.Writes, 4m, () => PullCatalogStockAsync(store, 4m));
        await ExpectAsync("the marketplace's higher stock taken over", JobPriorityPolicy.Interactive, 7m, () => PullCatalogStockAsync(store, 7m));
        // One order read brings a cancelled unit and a new sale of the variant: together they lower nothing, then they do.
        line.CancelledQuantity = 2m;
        await ExpectAsync("a unit given back and a unit sold in one save", JobPriorityPolicy.Interactive, 7m, () => ProjectAsync(store, (line, -40), (NewLine(store, 1m), -40)));
        var returned = NewLine(store, 1m);
        await ExpectAsync("a second sale", JobPriorityPolicy.Realtime, 6m, () => ProjectAsync(store, (returned, -30)));
        returned.CancelledQuantity = 1m;
        await ExpectAsync("a unit given back and two sold in one save", JobPriorityPolicy.Realtime, 5m, () => ProjectAsync(store, (returned, -20), (NewLine(store, 2m), -20)));

        async Task ExpectAsync(string movement, int priority, decimal available, Func<Task> move)
        {
            var before = await AllDispatchIdsAsync();
            await move();
            await using var db = database.CreateContext();
            Assert.Equal((movement, available), (movement, (await db.InventoryItems.AsNoTracking().SingleAsync(x => x.VariantId == store.Variant.Id)).Available));
            var queued = await db.IntegrationJobs.AsNoTracking().Where(x => x.JobType == MarketplaceJobTypes.StockProjectionDispatch && !before.Contains(x.Id)).ToListAsync();
            // The change reaches both stores of the tenant, whoever caused it.
            Assert.Equal(new[] { store.Connection.Id, other.Connection.Id }.Order(), queued.Select(x => x.ConnectionId!.Value).Order());
            Assert.True(queued.All(x => x.Priority == priority), $"{movement}: expected priority {priority}, queued {string.Join(", ", queued.Select(x => x.Priority))}");
        }
    }

    // The "yazma" lane tries its 0-and-above filter first and its -3 one after it: a bulk price publish queues hundreds of -3
    // sends at once (28 Nov 2026), and no decrease may wait behind them. So a sale's decrease goes first, then any other
    // decrease, then the price edits and increases, then a product's content (17 Dec 2026), and the owner's sends last (as
    // before 16 Dec 2026; kept, not chosen here).
    // An owner's send that carries a decrease is raised to it instead (StockDecreaseFirst).
    [PostgreSqlFact]
    public async Task InTheWritesLane_ASaleIsLeasedFirst_ThenAnotherDecrease_ThenAPriceEdit_ThenAProductUpdate_ThenTheOwnersMinusThree()
    {
        var store = await SeedStoreAsync("PAZARAMA");
        var second = await AddConnectionAsync(store, "PTTAVM");
        await using (var db = database.CreateContext())
        {
            // Five minutes ago: younger than PriceSendAging, so the price edit keeps its own place.
            var at = DateTimeOffset.UtcNow.AddMinutes(-5);
            void Add(Guid connection, int priority, string key, int minutes, string type = MarketplaceJobTypes.PriceInventorySync) =>
                JobEnqueuer.Add(db, new IntegrationJobRequest(store.Tenant.Id, connection, type, "{}", key, "test", at.AddMinutes(minutes)) { Priority = priority, CreatedAt = at });
            Add(store.Connection.Id, JobPriorityPolicy.For(MarketplaceJobTypes.ProductUpdate, userInitiated: true), "product", 0, MarketplaceJobTypes.ProductUpdate);
            Add(store.Connection.Id, JobPriorityPolicy.UserAction, "owner", 0);
            Add(second.Connection.Id, JobPriorityPolicy.UserAction, "owner-other-store", 0);
            Add(store.Connection.Id, JobPriorityPolicy.ForStockSend(StockSendTier.PriceOrIncrease), "price", 1);
            Add(store.Connection.Id, JobPriorityPolicy.ForStockSend(StockSendTier.Decrease), "decrease", 2);
            Add(store.Connection.Id, JobPriorityPolicy.ForStockSend(StockSendTier.Sale), "sale", 3);
            await db.SaveChangesAsync();
        }
        var order = new List<string>();
        while (await LeaseNextWriteAsync() is { } job)
        {
            await using (var db = database.CreateContext()) order.Add(await db.IntegrationJobs.Where(x => x.Id == job.Id).Select(x => x.JobDedupKey).SingleAsync());
            await CompleteAsync(job, JobExecutionResult.Success());
        }
        Assert.Equal(["sale", "decrease", "price", "product"], order.Take(4));
        Assert.Equal(["owner", "owner-other-store"], order.Skip(4).Order());
    }

    // A price edit of the sold product between the sale's send being queued and being sent: that send stops (its values are
    // old), and the values that replace it, the lowered stock among them, would wait behind the price pile. They take its
    // place: the edit's dispatch still waiting, or the send it already queued.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADecreaseOvertakenByAPriceEdit_HandsItsPlaceToTheSendThatCarriesItsStock(bool editAlreadyDispatched)
    {
        var store = await SeedStoreAsync("PAZARAMA");
        await SellAsync(store, 1m);
        await RunAsync((await LeaseNextWriteAsync())!);
        var decrease = Assert.Single(await SendsAsync(store));
        await EditPriceAsync(store, store.Offer.Id, 130m);
        var edit = Assert.Single(await DispatchesAsync(store, "price"));
        if (editAlreadyDispatched) await RunUnleasedAsync(edit, ended: true);
        await QueuePriceJobsAsync(store, QueuedPriceJobs);

        var overtaken = await LeaseNextWriteAsync();
        Assert.Equal(decrease.Id, overtaken?.Id);
        var result = await ProcessAsync(overtaken!);
        Assert.Equal("PRICE_INVENTORY_SUPERSEDED", result.ErrorCode);
        await CompleteAsync(overtaken!, result);

        if (!editAlreadyDispatched)
        {
            var raised = await LeaseNextWriteAsync();
            Assert.Equal((edit.Id, JobPriorityPolicy.Realtime), (raised?.Id ?? default, raised?.Priority ?? default));
            await RunAsync(raised!);
        }
        var send = await LeaseNextWriteAsync();
        Assert.Equal(JobPriorityPolicy.Realtime, send?.Priority);
        var line = Assert.Single(Payload(send!.PayloadJson).Lines);
        Assert.Equal((store.Variant.Id, 9m, 130m), (line.VariantId, line.Quantity, line.SalePrice));
    }

    // PTT AVM takes a product whole, so a price edit of a sibling size overtakes the sold size's send too.
    [PostgreSqlFact]
    public async Task OnPttAvm_ASiblingsPriceEdit_HandsTheDecreasesPlaceOnToo()
    {
        var store = await SeedStoreAsync("PTTAVM");
        var sibling = await AddSiblingAsync(store);
        await SellAsync(store, 1m);
        await RunAsync((await LeaseNextWriteAsync())!);
        await EditPriceAsync(store, sibling, 130m);
        var edit = Assert.Single(await DispatchesAsync(store, "price"));
        await QueuePriceJobsAsync(store, 5);

        var overtaken = await LeaseNextWriteAsync();
        var result = await ProcessAsync(overtaken!);
        Assert.Equal("PRICE_INVENTORY_SUPERSEDED", result.ErrorCode);
        await CompleteAsync(overtaken!, result);
        Assert.Equal(edit.Id, (await LeaseNextWriteAsync())?.Id);
    }
}
