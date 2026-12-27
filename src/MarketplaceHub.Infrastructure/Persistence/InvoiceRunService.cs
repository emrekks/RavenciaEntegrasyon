using System.Data.Common;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// The invoice runs for the request and the worker that issue the invoice: over a scope of their own, for a few seconds at most, and
// every failure of the store is logged and swallowed. An invoice never fails or waits because its row in Çalışanlar could not be written.
internal sealed class InvoiceRunService(IServiceScopeFactory scopes, TimeProvider timeProvider, ILogger<InvoiceRunService> logger) : IInvoiceRunService
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);

    public async Task<Guid?> StartAsync(Guid tenantId, Guid userId, IReadOnlyList<InvoiceRunStart> invoices)
    {
        Guid? started = null;
        if (invoices.Count > 0)
            await GuardedAsync(tenantId, "start", async (db, token) => started = await InvoiceRuns.StartAsync(db, tenantId, userId, invoices, timeProvider.GetUtcNow(), token));
        return started;
    }

    public Task SettleAsync(Guid tenantId, Guid runId) =>
        GuardedAsync(tenantId, "settle", (db, token) => InvoiceRuns.SettleAsync(db, tenantId, runId, timeProvider.GetUtcNow(), token, answered: true));

    public async Task SettleInvoiceAsync(Guid tenantId, string jobPayloadJson)
    {
        if (InvoiceRuns.InvoiceOf(jobPayloadJson) is not { } invoiceId) return;
        await GuardedAsync(tenantId, "settle after a job", async (db, token) =>
        {
            var runId = await db.Set<BackgroundRunItem>().AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.SubjectType == InvoiceRunPolicy.SubjectType && x.SubjectId == invoiceId
                    && (x.Status == BackgroundRunItemStatuses.Queued || x.Status == BackgroundRunItemStatuses.Running))
                .Select(x => (Guid?)x.RunId).FirstOrDefaultAsync(token);
            if (runId is { } id) await InvoiceRuns.SettleAsync(db, tenantId, id, timeProvider.GetUtcNow(), token);
        });
    }

    private async Task GuardedAsync(Guid tenantId, string step, Func<AppDbContext, CancellationToken, Task> work)
    {
        try
        {
            using var budget = new CancellationTokenSource(Budget);
            await using var scope = scopes.CreateAsyncScope();
            scope.ServiceProvider.GetService<TenantQueryScope>()?.Use(tenantId);
            await work(scope.ServiceProvider.GetRequiredService<AppDbContext>(), budget.Token);
        }
        // What a round trip raises (DatabaseFaults), the spent budget and an unreadable snapshot: the invoice goes on.
        catch (DbException exception) { Left(exception, step); }
        catch (DbUpdateException exception) { Left(exception, step); }
        catch (InvalidOperationException exception) { Left(exception, step); }
        catch (OperationCanceledException exception) { Left(exception, step); }
        catch (JsonException exception) { Left(exception, step); }
    }

    private void Left(Exception exception, string step) => logger.LogError(exception, "Invoice run: {Step} failed; the invoices go on without it", step);
}
