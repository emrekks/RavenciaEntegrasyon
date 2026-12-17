using System.Data;
using System.Runtime.CompilerServices;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// POST /returns/bulk-actions (owner, 17 Dec 2026: "arka planda yapsın, yarıda kesilme olmaz"): the bulk decision is recorded as
// a background run, one item and one job per return, and the request answers at once. Each job sends its return through the
// instant decision (ReturnBulkActionJobHandler). Here nothing is sent and the marketplace is not read: the checks below only
// refuse early what the instant decision would refuse anyway (it checks everything again before it sends), and keep what the
// owner reviewed (the version he saw and the claim's snapshot, read together).
internal sealed class ReturnBulkActionService(AppDbContext db, TimeProvider timeProvider) : IReturnBulkActionService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record Accepted(ReturnBulkActionItem Item, Guid ConnectionId, string PlatformCode, string Snapshot);
    private sealed record ClaimRead(Guid Id, long Version, ReturnClaimStatus Status, Guid ConnectionId, string? CustomerRequest, string PlatformCode);

    public async Task<ServiceResult<ReturnBulkActionResult>> StartAsync(Guid tenantId, Guid userId, ReturnBulkActionCommand command, string correlationId, CancellationToken cancellationToken)
    {
        var action = command.Action?.Trim().ToUpperInvariant();
        if (action is not ("APPROVE" or "REJECT")) return Invalid("action", "Toplu karar APPROVE ya da REJECT olmalıdır.");
        var items = command.Items ?? [];
        if (items.Count is 0 or > ReturnBulkActionPolicy.MaximumItems) return Invalid("items", $"Toplu kararda 1 ile {ReturnBulkActionPolicy.MaximumItems} arasında iade olmalıdır.");
        if (items.Select(item => item.ClaimId).Distinct().Count() != items.Count) return Invalid("items", "Aynı iade toplu kararda iki kez yer alamaz.");
        // The bulk window's body only: the claim's waiting lines, no evidence files and no N11 return shipment.
        if (items.Any(item => item.Command is null || !string.Equals(item.Command.Action?.Trim(), action, StringComparison.OrdinalIgnoreCase)
                || item.Command.ReturnLineIds is not null || item.Command.EvidenceAssetIds is { Count: > 0 } || item.Command.ReturnShipment is not null
                || string.IsNullOrWhiteSpace(item.Label)))
            return Invalid("items", "Toplu kararın her iadesi aynı kararı, sipariş numarasını ve yalnız toplu kararın alanlarını taşımalıdır.");

        var refused = new List<ReturnBulkRefused>();
        var accepted = await CheckAsync(tenantId, action, items, refused, cancellationToken);
        if (accepted.Count == 0) return ServiceResult<ReturnBulkActionResult>.Ok(new(null, [], refused));
        var (runId, queued) = await QueueAsync(tenantId, userId, action, accepted, refused, correlationId, cancellationToken);
        return ServiceResult<ReturnBulkActionResult>.Ok(new(runId, queued, refused));
    }

    // Z-1 (review of 17 Dec 2026): the version the owner saw is compared with the claim's, and the snapshot taken, in ONE
    // repeatable-read transaction: a claim read saved between the two cannot pair a new snapshot with the old version.
    private async Task<List<Accepted>> CheckAsync(Guid tenantId, string action, IReadOnlyList<ReturnBulkActionItem> items, List<ReturnBulkRefused> refused, CancellationToken cancellationToken)
    {
        var claimIds = items.Select(item => item.ClaimId).ToArray();
        var accepted = new List<Accepted>();
        await using var read = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var claims = await (from claim in db.ReturnClaims.AsNoTracking()
                            join connection in db.PlatformConnections.AsNoTracking() on new { claim.TenantId, Id = claim.ConnectionId } equals new { connection.TenantId, connection.Id }
                            where claim.TenantId == tenantId && claimIds.Contains(claim.Id) && (connection.Status == ConnectionStatus.Active || connection.Status == ConnectionStatus.Verified)
                            select new ClaimRead(claim.Id, claim.Version, claim.Status, claim.ConnectionId, claim.CustomerRequest, connection.PlatformCode))
            .ToDictionaryAsync(x => x.Id, cancellationToken);
        var openDecisions = await db.ReturnDecisions.AsNoTracking()
            .Where(x => x.TenantId == tenantId && claimIds.Contains(x.ClaimId) && (x.Status == "PENDING" || x.Status == "RETRY_SCHEDULED" || x.Status == "MANUAL_REVIEW"))
            .Select(x => x.ClaimId).Distinct().ToListAsync(cancellationToken);
        foreach (var item in items)
        {
            var label = item.Label.Trim();
            var problem = !claims.TryGetValue(item.ClaimId, out var claim) ? ("RETURN_NOT_FOUND", "İade bulunamadı ya da mağaza bağlantısı etkin değil.") : Refusal(action, item, claim, openDecisions);
            var snapshot = problem is null ? await BackgroundRuns.ReturnSnapshotAsync(db, tenantId, item.ClaimId, cancellationToken) : null;
            if (problem is null && snapshot is null) problem = ("RETURN_NOT_FOUND", "İade bulunamadı.");
            if (problem is { } refusal) refused.Add(new(item.ClaimId, label, refusal.Code, refusal.Message));
            else accepted.Add(new(item, claim!.ConnectionId, claim.PlatformCode, snapshot!));
        }
        await read.CommitAsync(cancellationToken);
        return accepted;
    }

    // What the instant decision would refuse anyway, told before anything is queued (S-a): a version the owner did not see, a
    // claim that no longer waits, an open decision, a Trendyol exchange, a Hepsiburada approval without its refund or exchange
    // choice, and an N11 rejection (the bulk window carries no return shipment, which N11 requires).
    private static (string Code, string Message)? Refusal(string action, ReturnBulkActionItem item, ClaimRead claim, List<Guid> openDecisions)
    {
        if (claim.Version != item.ExpectedVersion) return ("CONCURRENCY_CONFLICT", "İade siz incelerken güncellendi; listeyi yenileyip yeniden seçin.");
        if (claim.Status != ReturnClaimStatus.ActionRequired) return ("RETURN_ACTION_NOT_ALLOWED", "İade artık karar beklemiyor.");
        if (openDecisions.Contains(item.ClaimId)) return ("RETURN_DECISION_IN_PROGRESS", "Bu iade için gönderilmiş bir karar sonuçlanmayı bekliyor.");
        if (action == "APPROVE" && ReturnCustomerRequestPolicy.ApprovalBlocked(claim.PlatformCode, claim.CustomerRequest))
            return (ReturnCustomerRequestPolicy.TrendyolExchangeApproveBlockedCode, ReturnCustomerRequestPolicy.TrendyolExchangeApproveBlockedMessage);
        if (action == "APPROVE" && PlatformProfile.TryOfIgnoreCase(claim.PlatformCode)?.ReturnApprovalChoosesRefundOrExchange == true
            && item.Command.FinalizedWith?.Trim() is not ("Refund" or "Change"))
            return ("FINALIZED_WITH_REQUIRED", "Bu iade için Para İadesi ya da Değişim seçilmelidir.");
        if (action == "REJECT" && ReturnQueryService.IsN11(claim.PlatformCode)
            && N11ReturnDenyRule.Problem(item.Command.ReasonCode, item.Command.Explanation, null, null) is { } denyProblem)
            return ("N11_RETURN_SHIPMENT_REQUIRED", denyProblem);
        return null;
    }

    // One transaction: the run, then each item with its job. Items go in claim order (M3), so two requests naming the same
    // returns in another order never wait on each other's index entries. A return already in another running bulk decision
    // (the open-subject index) is skipped by ON CONFLICT, not by a failed insert, which would abort the transaction (Z9). The
    // index's filter and the WHERE are one text (BackgroundRunItemStatuses.OpenSqlFilter, M2).
    private async Task<(Guid? RunId, List<ReturnBulkQueued> Queued)> QueueAsync(Guid tenantId, Guid userId, string action, List<Accepted> accepted, List<ReturnBulkRefused> refused,
        string correlationId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var run = new BackgroundRun
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ActorUserId = userId,
            Kind = action == "APPROVE" ? BackgroundRunKinds.ReturnBulkApprove : BackgroundRunKinds.ReturnBulkReject,
            Title = action == "APPROVE" ? "Toplu İade Kabulü" : "Toplu İade Reddi",
            Status = BackgroundRunStatuses.Running,
            Total = accepted.Count,
            CreatedAt = now
        };
        var queued = new List<ReturnBulkQueued>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        db.Set<BackgroundRun>().Add(run);
        await db.SaveChangesAsync(cancellationToken);
        foreach (var entry in accepted.OrderBy(entry => entry.Item.ClaimId))
        {
            var itemId = Guid.CreateVersion7();
            var jobId = Guid.CreateVersion7();
            var label = entry.Item.Label.Trim();
            label = label.Length <= 120 ? label : label[..120];
            var insert = FormattableStringFactory.Create(
                """
                INSERT INTO ops.background_run_items ("Id", "TenantId", "RunId", "SubjectType", "SubjectId", "Label", "PlatformCode", "CommandJson", "SnapshotJson", "Attempt", "JobId", "Status", "CreatedAt", "Version")
                VALUES ({0}, {1}, {2}, {3}, {4}, {5}, {6}, {7}, {8}, 0, {9}, {10}, {11}, 1)
                ON CONFLICT ("TenantId", "SubjectType", "SubjectId") WHERE
                """ + " " + BackgroundRunItemStatuses.OpenSqlFilter + """
                 DO NOTHING
                RETURNING "Id" AS "Value"
                """,
                itemId, tenantId, run.Id, ReturnBulkActionPolicy.SubjectType, entry.Item.ClaimId, label, entry.PlatformCode,
                JsonSerializer.Serialize(entry.Item.Command, Json), entry.Snapshot, jobId, BackgroundRunItemStatuses.Queued, now);
            if ((await db.Database.SqlQuery<Guid>(insert).ToListAsync(cancellationToken)).Count == 0)
            {
                refused.Add(new(entry.Item.ClaimId, label, "RETURN_BULK_IN_PROGRESS", "Bu iade için başka bir toplu karar sürüyor."));
                continue;
            }
            JobEnqueuer.Add(db, new IntegrationJobRequest(tenantId, entry.ConnectionId, MarketplaceJobTypes.ReturnBulkAction,
                JsonSerializer.Serialize(new { runItemId = itemId }, Json), ReturnBulkActionPolicy.JobDedupKey(itemId), correlationId, now)
            {
                Id = jobId,
                Priority = JobPriorityPolicy.BulkUserAction,
                TriggerType = "user",
                CreatedAt = now
            });
            queued.Add(new(entry.Item.ClaimId, itemId, jobId));
        }
        if (queued.Count == 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            return (null, queued);
        }
        if (run.Total != queued.Count)
        {
            run.Total = queued.Count;
            run.BumpVersion();
        }
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (run.Id, queued);
    }

    private static ServiceResult<ReturnBulkActionResult> Invalid(string field, string message) =>
        ServiceResult<ReturnBulkActionResult>.Fail("VALIDATION_FAILED", message, 422, new Dictionary<string, string[]> { [field] = [message] });
}
