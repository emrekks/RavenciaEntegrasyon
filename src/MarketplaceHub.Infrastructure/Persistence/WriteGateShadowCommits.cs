using System.Collections.Concurrent;
using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace MarketplaceHub.Infrastructure.Persistence;

// Write gates, plan item 6 (14 Dec 2026): the shadow's comparisons of decisions taken inside an open transaction (the API's stock
// edits, order allocations: 427 decisions were skipped on live between 10 and 13 Dec). The shadow reads on a connection of its own,
// which cannot see the transaction's uncommitted changes, and reading on the path's connection inside its transaction could abort
// it (a cancelled read) or add serializable read locks. So the comparison waits for the commit: this interceptor (on every
// AppDbContext of the host, DependencyInjection) runs the transaction's comparisons once it has committed, in the background on the
// shadow's own scope, so the path is not held up. A rollback, a failed commit or a synchronous commit drops them (counted as
// skipped); a context without this interceptor (a test's) skips them as before. It changes nothing the path reads or writes and
// never throws into the commit.
internal sealed class WriteGateShadowCommits : DbTransactionInterceptor
{
    public static readonly WriteGateShadowCommits Instance = new();
    private const int MaxPerTransaction = 32;

    private sealed class Pending
    {
        public readonly List<(WriteGateShadow Shadow, Func<CancellationToken, Task> Compare)> Items = [];
    }

    private static readonly ConditionalWeakTable<DbTransaction, Pending> Waiting = new();
    private static readonly ConcurrentDictionary<Task, byte> Running = new();

    // Puts a comparison off to the commit of the context's open transaction; false when it cannot be (no hook on this context, or
    // the transaction already holds MaxPerTransaction): the shadow then skips it.
    public static bool Defer(AppDbContext db, IDbContextTransaction transaction, WriteGateShadow shadow, Func<CancellationToken, Task> compare)
    {
        if (!Hooked(db)) return false;
        var pending = Waiting.GetOrCreateValue(transaction.GetDbTransaction());
        lock (pending)
        {
            if (pending.Items.Count >= MaxPerTransaction) return false;
            pending.Items.Add((shadow, compare));
        }
        return true;
    }

    private static bool Hooked(AppDbContext db) =>
        db.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.Interceptors?.Contains(Instance) == true;

    // The comparisons started after commits and not finished yet (tests wait for them).
    internal static Task DrainAsync() => Task.WhenAll(Running.Keys);

    public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        var items = Take(transaction);
        if (items.Count == 0) return Task.CompletedTask;
        // The path's token is not passed on: the comparison has its own budget, and the request may end before it reads.
        var run = Task.Run(async () =>
        {
            foreach (var (_, compare) in items)
            {
                try { await compare(CancellationToken.None); }
                catch (Exception) { /* CompareAsync catches everything itself; nothing may reach a committed path */ }
            }
        }, CancellationToken.None);
        Running.TryAdd(run, 0);
        _ = run.ContinueWith(done => Running.TryRemove(done, out _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return Task.CompletedTask;
    }

    public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData) => Drop(transaction);

    public override void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData) => Drop(transaction);

    public override Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        Drop(transaction);
        return Task.CompletedTask;
    }

    public override void TransactionFailed(DbTransaction transaction, TransactionErrorEventData eventData) => Drop(transaction);

    public override Task TransactionFailedAsync(DbTransaction transaction, TransactionErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        Drop(transaction);
        return Task.CompletedTask;
    }

    private static List<(WriteGateShadow Shadow, Func<CancellationToken, Task> Compare)> Take(DbTransaction transaction)
    {
        if (!Waiting.TryGetValue(transaction, out var pending)) return [];
        Waiting.Remove(transaction);
        lock (pending) return [.. pending.Items];
    }

    private static void Drop(DbTransaction transaction)
    {
        foreach (var group in Take(transaction).GroupBy(x => x.Shadow)) group.Key.DropDeferred(group.Count());
    }
}
