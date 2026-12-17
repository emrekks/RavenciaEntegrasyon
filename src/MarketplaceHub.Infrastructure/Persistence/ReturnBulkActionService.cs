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
// owner reviewed (the version he saw and the claim's snapshot).
internal sealed class ReturnBulkActionService(AppDbContext db, TimeProvider timeProvider) : IReturnBulkActionService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record Accepted(ReturnBulkActionItem Item, Guid ConnectionId, string PlatformCode, string Snapshot);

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

        var claimIds = items.Select(item => item.ClaimId).ToArray();
        var claims = await (from claim in db.ReturnClaims.AsNoTracking()
                            join connection in db.PlatformConnections.AsNoTracking() on new { claim.TenantId, Id = claim.ConnectionId } equals new { connection.TenantId, connection.Id }
                            where claim.TenantId == tenantId && claimIds.Contains(claim.Id) && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")
                            select new { claim.Id, claim.Version, claim.Status, claim.ConnectionId, claim.CustomerRequest, connection.PlatformCode })
            .ToDictionaryAsync(x => x.Id, cancellationToken);
        var openDecisions = await db.ReturnDecisions.AsNoTracking()
            .Where(x => x.TenantId == tenantId && claimIds.Contains(x.ClaimId) && (x.Status == "PENDING" || x.Status == "RETRY_SCHEDULED" || x.Status == "MANUAL_REVIEW"))
            .Select(x => x.ClaimId).Distinct().ToListAsync(cancellationToken);
        var refused = new List<ReturnBulkRefused>();
        var accepted = new List<Accepted>();
        foreach (var item in items)
        {
            var label = item.Label.Trim();
            if (!claims.TryGetValue(item.ClaimId, out var claim)) { refused.Add(new(item.ClaimId, label, "RETURN_NOT_FOUND", "İade bulunamadı ya da mağaza bağlantısı etkin değil.")); continue; }
            if (claim.Version != item.ExpectedVersion) { refused.Add(new(item.ClaimId, label, "CONCURRENCY_CONFLICT", "İade siz incelerken güncellendi; listeyi yenileyip yeniden seçin.")); continue; }
            if (claim.Status != ReturnClaimStatus.ActionRequired) { refused.Add(new(item.ClaimId, label, "RETURN_ACTION_NOT_ALLOWED", "İade artık karar beklemiyor.")); continue; }
            if (openDecisions.Contains(item.ClaimId)) { refused.Add(new(item.ClaimId, label, "RETURN_DECISION_IN_PROGRESS", "Bu iade için gönderilmiş bir karar sonuçlanmayı bekliyor.")); continue; }
            var hepsiburada = string.Equals(claim.PlatformCode, PlatformCodes.Hepsiburada, StringComparison.OrdinalIgnoreCase);
            if (action == "APPROVE" && hepsiburada && item.Command.FinalizedWith?.Trim() is not ("Refund" or "Change"))
            { refused.Add(new(item.ClaimId, label, "HEPSIBURADA_FINALIZED_WITH_REQUIRED", "Hepsiburada iadesi için Para İadesi ya da Değişim seçilmelidir.")); continue; }
            if (action == "APPROVE" && ReturnCustomerRequestPolicy.ApprovalBlocked(claim.PlatformCode, claim.CustomerRequest))
            { refused.Add(new(item.ClaimId, label, ReturnCustomerRequestPolicy.TrendyolExchangeApproveBlockedCode, ReturnCustomerRequestPolicy.TrendyolExchangeApproveBlockedMessage)); continue; }
            var snapshot = await BackgroundRuns.ReturnSnapshotAsync(db, tenantId, item.ClaimId, cancellationToken);
            if (snapshot is null) { refused.Add(new(item.ClaimId, label, "RETURN_NOT_FOUND", "İade bulunamadı.")); continue; }
            accepted.Add(new(item, claim.ConnectionId, claim.PlatformCode, snapshot));
        }
        if (accepted.Count == 0) return ServiceResult<ReturnBulkActionResult>.Ok(new(null, [], refused));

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
        db.BackgroundRuns.Add(run);
        await db.SaveChangesAsync(cancellationToken);
        foreach (var entry in accepted)
        {
            var itemId = Guid.CreateVersion7();
            var commandJson = JsonSerializer.Serialize(entry.Item.Command, Json);
            var label = entry.Item.Label.Trim();
            label = label.Length <= 120 ? label : label[..120];
            // Z9: a return already in another running bulk decision (the open-subject index) is skipped here, not by a failed
            // insert, which would abort the whole transaction.
            var inserted = await db.Database.SqlQuery<Guid>($"""
                INSERT INTO ops.background_run_items ("Id", "TenantId", "RunId", "SubjectType", "SubjectId", "Label", "PlatformCode", "CommandJson", "SnapshotJson", "Attempt", "Status", "CreatedAt", "Version")
                VALUES ({itemId}, {tenantId}, {run.Id}, {ReturnBulkActionPolicy.SubjectType}, {entry.Item.ClaimId}, {label}, {entry.PlatformCode}, {commandJson}, {entry.Snapshot}, 0, {BackgroundRunItemStatuses.Queued}, {now}, 1)
                ON CONFLICT ("TenantId", "SubjectType", "SubjectId") WHERE "Status" IN ('QUEUED','RUNNING') DO NOTHING
                RETURNING "Id" AS "Value"
                """).ToListAsync(cancellationToken);
            if (inserted.Count == 0)
            {
                refused.Add(new(entry.Item.ClaimId, label, "RETURN_BULK_IN_PROGRESS", "Bu iade için başka bir toplu karar sürüyor."));
                continue;
            }
            var job = JobEnqueuer.Add(db, new IntegrationJobRequest(tenantId, entry.ConnectionId, MarketplaceJobTypes.ReturnBulkAction,
                JsonSerializer.Serialize(new { runItemId = itemId }, Json), ReturnBulkActionPolicy.JobDedupKey(itemId), correlationId, now)
            {
                Priority = JobPriorityPolicy.BulkUserAction,
                TriggerType = "user",
                CreatedAt = now
            });
            queued.Add(new(entry.Item.ClaimId, itemId, job.Id));
        }
        if (queued.Count == 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            return ServiceResult<ReturnBulkActionResult>.Ok(new(null, [], refused));
        }
        await db.SaveChangesAsync(cancellationToken);
        var jobsByItem = queued.ToDictionary(x => x.ItemId, x => x.JobId);
        foreach (var (itemId, jobId) in jobsByItem)
            await db.BackgroundRunItems.Where(x => x.TenantId == tenantId && x.Id == itemId).ExecuteUpdateAsync(x => x.SetProperty(item => item.JobId, jobId), cancellationToken);
        if (run.Total != queued.Count)
        {
            run.Total = queued.Count;
            run.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return ServiceResult<ReturnBulkActionResult>.Ok(new(run.Id, queued, refused));
    }

    private static ServiceResult<ReturnBulkActionResult> Invalid(string field, string message) =>
        ServiceResult<ReturnBulkActionResult>.Fail("VALIDATION_FAILED", message, 422, new Dictionary<string, string[]> { [field] = [message] });
}
