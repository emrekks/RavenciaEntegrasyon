using System.Data;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MarketplaceHub.Infrastructure.Jobs.Handlers;

// One return of a bulk decision (POST /returns/bulk-actions), run in the background by the worker (owner, 17 Dec 2026). It
// sends exactly what the instant decision sends: it calls ProcessReturnActionInstantAsync itself, the method behind
// POST /returns/{id}/actions, with the body the owner approved and the claim's current version, once the claim still looks
// as it did then (the snapshot). What became of the return is read from its decision rows (Z1), never from the answer.
// The processor's own context is never used (Z4): the instant decision clears its change tracker and the processor holds
// the lock group's advisory lock on its context's connection, so every step works in a scope of its own.
// An item's failure is its run's result, told by the run's one end notice: the job itself ends successfully.
public sealed class ReturnBulkActionJobHandler(IServiceScopeFactory scopes, TimeProvider timeProvider) : IJobHandler
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public bool Handles(string jobType) => jobType == MarketplaceJobTypes.ReturnBulkAction;

    public async Task<JobOutcome> HandleAsync(JobRequest request, CancellationToken cancellationToken) =>
        new(await RunAsync(request, cancellationToken), new JobTelemetry());

    private async Task<JobExecutionResult> RunAsync(JobRequest request, CancellationToken cancellationToken)
    {
        if (ItemId(request.PayloadJson) is not { } itemId)
            return JobExecutionResult.Blocked("RETURN_BULK_PAYLOAD_INVALID", "Toplu iade kararının satırı okunamadı; pazaryerine bir şey gönderilmedi.");
        await using (var scope = JobScope(request.TenantId))
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var item = await db.Set<BackgroundRunItem>().SingleOrDefaultAsync(x => x.TenantId == request.TenantId && x.Id == itemId, cancellationToken);
            if (item is null) return JobExecutionResult.SuccessWithNote("RETURN_BULK_ITEM_GONE", "Toplu iade kararının satırı artık yok (sıfırlama); pazaryerine bir şey gönderilmedi.");
            if (!BackgroundRunItemStatuses.IsOpen(item.Status)) return await CompleteAsync(request.TenantId, item.RunId, cancellationToken);
            var verdict = await BackgroundRuns.VerdictAsync(db, item, timeProvider.GetUtcNow(), cancellationToken);
            if (verdict.Step != ReturnBulkStep.Send) return await ApplyAsync(db, item, verdict, null, cancellationToken);
            item.Status = BackgroundRunItemStatuses.Running;
            item.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
        }
        var answer = await SendAsync(request, itemId, cancellationToken);
        await using (var scope = JobScope(request.TenantId))
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var item = await db.Set<BackgroundRunItem>().SingleAsync(x => x.TenantId == request.TenantId && x.Id == itemId, cancellationToken);
            var verdict = await BackgroundRuns.VerdictAsync(db, item, timeProvider.GetUtcNow(), cancellationToken);
            // S-b: what the decision rows say comes first; only with none of them is the claim's change or removal the outcome.
            if (verdict.Step == ReturnBulkStep.Send && (answer.Changed || answer.Gone))
                return await ApplyAsync(db, item, answer.Gone ? BackgroundRuns.ClaimGone
                    : new(ReturnBulkStep.Failed, ReturnBulkActionPolicy.ChangedSinceReviewCode, ReturnBulkActionPolicy.ChangedSinceReviewMessage), null, cancellationToken);
            // No decision row: the instant decision refused before it reserved anything, so nothing left the panel.
            if (verdict.Step == ReturnBulkStep.Send)
            {
                if (answer.Error is null)
                    return JobExecutionResult.Retry("RETURN_BULK_NO_DECISION", "İade kararı kaydı bulunamadı; yeniden okunacak.", TimeSpan.FromSeconds(30));
                if (answer.Error.Code == "CONCURRENCY_CONFLICT")
                    return JobExecutionResult.Retry(answer.Error.Code, "İade bu sırada başka bir işlemle güncellendi; yeniden denenecek.", TimeSpan.FromSeconds(30));
                // A closing of the tenant makes the store passive, which the instant decision refuses like any passive store: no outcome of this return.
                await TenantGate.EnsureOpenAsync(db, request.TenantId, cancellationToken);
                return await ApplyAsync(db, item, new(ReturnBulkStep.Failed, answer.Error.Code, answer.Error.Message), answer.Error.Message, cancellationToken);
            }
            return await ApplyAsync(db, item, verdict, answer.Error?.Message, cancellationToken);
        }
    }

    private sealed record SendAnswer(ServiceError? Error, bool Changed, bool Gone = false);

    // The send, in scopes of its own. Z-1: the snapshot is compared and the version read in ONE repeatable-read transaction
    // right before the call, so the version sent belongs to the claim the snapshot saw; a claim read saved after it makes the
    // instant decision answer CONCURRENCY_CONFLICT, and both are read once more.
    private async Task<SendAnswer> SendAsync(JobRequest request, Guid itemId, CancellationToken cancellationToken)
    {
        ServiceError? error = null;
        for (var pass = 0; pass < 2; pass++)
        {
            await using var scope = JobScope(request.TenantId);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var item = await db.Set<BackgroundRunItem>().AsNoTracking().SingleAsync(x => x.TenantId == request.TenantId && x.Id == itemId, cancellationToken);
            var actor = await db.Set<BackgroundRun>().AsNoTracking().Where(x => x.TenantId == request.TenantId && x.Id == item.RunId).Select(x => x.ActorUserId).SingleAsync(cancellationToken);
            string? snapshot;
            long version = 0;
            await using (var read = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken))
            {
                snapshot = await BackgroundRuns.ReturnSnapshotAsync(db, request.TenantId, item.SubjectId, cancellationToken);
                if (snapshot is not null)
                    version = await db.ReturnClaims.AsNoTracking().Where(x => x.TenantId == request.TenantId && x.Id == item.SubjectId).Select(x => x.Version).SingleAsync(cancellationToken);
                await read.CommitAsync(cancellationToken);
            }
            if (snapshot is null) return new(null, false, Gone: true);
            if (snapshot != item.SnapshotJson) return new(null, Changed: true);
            var command = JsonSerializer.Deserialize<ReturnDecisionCommand>(item.CommandJson, Json)!;
            var sales = scope.ServiceProvider.GetRequiredService<IMarketplaceSalesService>();
            var answer = await sales.ProcessReturnActionInstantAsync(request.TenantId, actor, item.SubjectId, version, command,
                ReturnBulkActionPolicy.DecisionKey(item.Id, item.Attempt), request.CorrelationId, cancellationToken);
            error = answer.Error;
            if (error is not { Code: "CONCURRENCY_CONFLICT" }) break;
        }
        return new(error, false);
    }

    // Acts on a verdict: a new key for a send that provably never left, a later look while the outcome is being checked, or
    // the item closed and its run ended when it was the last one.
    private async Task<JobExecutionResult> ApplyAsync(AppDbContext db, BackgroundRunItem item, ReturnBulkVerdict verdict, string? message, CancellationToken cancellationToken)
    {
        switch (verdict.Step)
        {
            case ReturnBulkStep.RetryNewKey:
                item.Attempt++;
                item.Status = BackgroundRunItemStatuses.Queued;
                item.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
                return JobExecutionResult.Continue("Pazaryeri istek kotası dolu olduğu için karar gönderilmedi; yeniden gönderilecek.", ReturnBulkActionPolicy.NotSentRetryDelay);
            case ReturnBulkStep.Verifying:
                return JobExecutionResult.Continue("İade kararının sonucu pazaryerinden doğrulanıyor.", ReturnBulkActionPolicy.VerifyingRecheck);
            case ReturnBulkStep.Send:
                return JobExecutionResult.Continue("İade kararı gönderilecek.", TimeSpan.FromSeconds(2));
        }
        await BackgroundRuns.CloseAsync(db, item, verdict, message, timeProvider.GetUtcNow(), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return await CompleteAsync(item.TenantId, item.RunId, cancellationToken);
    }

    private async Task<JobExecutionResult> CompleteAsync(Guid tenantId, Guid runId, CancellationToken cancellationToken)
    {
        await using var scope = JobScope(tenantId);
        await BackgroundRuns.TryCompleteAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), tenantId, runId, timeProvider.GetUtcNow(), cancellationToken);
        return JobExecutionResult.Success();
    }

    // A scope of its own for one step, serving the job's tenant (ARC-011 F2: the tenant filter, when it is on, as in the job's own scope).
    private AsyncServiceScope JobScope(Guid tenantId)
    {
        var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetService<TenantQueryScope>()?.Use(tenantId);
        return scope;
    }

    private static Guid? ItemId(string payloadJson)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return document.RootElement.TryGetProperty("runItemId", out var value) && value.TryGetGuid(out var id) ? id : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
