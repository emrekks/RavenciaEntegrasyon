using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// "Stoğa Ekle" chosen with a return approval is kept on the decision (ReturnDecision.StockLinesJson, PENDING) and
// applied here once the approval is known: at once when the marketplace accepted the panel's call, otherwise when a
// later read of the claim (read-back, effect check, sync) shows the lines approved. Each line goes back to stock at
// most once: its disposition and RETURN_PASS ledger row carry the key "{decision key}:stock:{line}", which is unique,
// and a line never takes more than its quantity minus what was already put back. A rejected or cancelled line, a decision
// the marketplace refused, or a newer decision on a line whose first one looked not applied, drops the choice without stock;
// while that newer decision has no outcome yet, the older choice waits for it.
internal static class ReturnPendingStock
{
    public const string ImmediateReason = "İade kabulünde stoğa eklendi";
    public const string ConfirmedLaterReason = "Pazaryeri onayı kesinleşince stoğa eklendi";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string Serialize(IReadOnlyCollection<ReturnPendingStockLine> lines) => JsonSerializer.Serialize(lines, Json);

    public static IReadOnlyList<ReturnPendingStockLine> Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<List<ReturnPendingStockLine>>(json, Json) ?? []; }
        catch (JsonException) { return []; }
    }

    public static string StockKey(string decisionKey, Guid returnLineId) => $"{decisionKey}:stock:{returnLineId:N}";

    // Runs a settlement and the save that commits it in one transaction (or in the caller's), so the line locks the
    // settlement takes (LockLinesAsync) hold until its restock is committed: a manual disposition of the same line
    // (MarketplaceSalesService.ApplyDispositionAsync) waits for it and then sees what it put back (YENİ-04).
    public static async Task SettleAndSaveAsync(AppDbContext db, Func<Task> settle, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is not null)
        {
            await settle();
            await db.SaveChangesAsync(cancellationToken);
            return;
        }
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await settle();
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    // Locks the return lines (ordered by id, so two settlements never wait on each other crosswise) until the open
    // transaction ends. Every path that puts a return line's units somewhere takes this lock before it reads what the
    // line already received. Without an open transaction nothing could hold the lock, so nothing is locked.
    // The order lines of the locked return lines are locked too (a transaction-scoped advisory lock per order line, taken
    // in one order), so two claims of the same order line restock one after the other and each sees what the other put
    // back (SIPARIS-STOK-6, StockMovementWriter.ReturnRestockRoomAsync). Only these return paths take that lock.
    public static async Task LockLinesAsync(AppDbContext db, Guid tenantId, IReadOnlyCollection<Guid> lineIds, CancellationToken cancellationToken)
    {
        if (lineIds.Count == 0 || db.Database.CurrentTransaction is null) return;
        var ids = lineIds.Distinct().Order().ToArray();
        var orderLineKeys = (await db.Database.SqlQuery<Guid>($"""
                SELECT "OrderLineId" AS "Value"
                FROM sales.return_lines
                WHERE "TenantId" = {tenantId} AND "Id" = ANY({ids})
                ORDER BY "Id"
                FOR UPDATE
                """)
            .ToListAsync(cancellationToken))
            .Distinct()
            .Select(orderLineId => $"return-restock:{tenantId:N}:{orderLineId:N}")
            .ToArray();
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(s.h) FROM (SELECT DISTINCT hashtextextended(k, 0) AS h FROM unnest({orderLineKeys}) AS k ORDER BY 1) s", cancellationToken);
    }

    // The units of a return line already put somewhere (stock, quarantine, damaged, not received): committed ones and
    // those added in this unit of work. Read after LockLinesAsync.
    public static async Task<decimal> DisposedQuantityAsync(AppDbContext db, Guid tenantId, Guid lineId, CancellationToken cancellationToken) =>
        await db.ReturnStockDispositions.AsNoTracking().Where(x => x.TenantId == tenantId && x.ReturnLineId == lineId).SumAsync(x => x.Quantity, cancellationToken)
        + db.ChangeTracker.Entries<ReturnStockDisposition>().Where(x => x.State == EntityState.Added && x.Entity.TenantId == tenantId && x.Entity.ReturnLineId == lineId).Sum(x => x.Entity.Quantity);

    // Settles every pending choice of the claim against what the claim says now (after a read of it).
    public static async Task SettleClaimAsync(AppDbContext db, Guid tenantId, Guid claimId, string correlationId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var decisions = await db.ReturnDecisions
            .Where(x => x.TenantId == tenantId && x.ClaimId == claimId && x.StockStatus == ReturnPendingStockPolicy.Pending)
            .OrderBy(x => x.CreatedAt)
            .ToListAsync(cancellationToken);
        // Every line any of them may restock is locked at once, in one order.
        await LockLinesAsync(db, tenantId, decisions.SelectMany(decision => Read(decision.StockLinesJson)).Select(x => x.ReturnLineId).ToList(), cancellationToken);
        foreach (var decision in decisions) await SettleAsync(db, decision, force: false, correlationId, now, cancellationToken);
    }

    // force: the marketplace accepted this decision's own approval call, so its lines are approved.
    public static async Task SettleAsync(AppDbContext db, ReturnDecision decision, bool force, string correlationId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (decision.StockStatus != ReturnPendingStockPolicy.Pending) return;
        now = now.ToUniversalTime();
        var tenantId = decision.TenantId;
        var claim = db.ReturnClaims.Local.FirstOrDefault(x => x.TenantId == tenantId && x.Id == decision.ClaimId)
            ?? await db.ReturnClaims.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == decision.ClaimId, cancellationToken);
        if (claim is null) return;
        var newer = await ReturnNotAppliedDecisions.NewerAsync(db, decision, cancellationToken);
        var plan = Read(decision.StockLinesJson).Where(planned => !newer.Any(x => !x.Open && ReturnDecisionLinePolicy.Overlaps(x.ReturnLineIds, [planned.ReturnLineId]))).ToList();
        var lineIds = plan.Select(x => x.ReturnLineId).ToArray();
        await LockLinesAsync(db, tenantId, lineIds, cancellationToken);
        // Tracked: a line status set in this unit of work (the instant decision, a claim read) is the one judged.
        var lines = await db.ReturnLines.Where(x => x.TenantId == tenantId && x.ClaimId == claim.Id && lineIds.Contains(x.Id)).ToListAsync(cancellationToken);
        var changes = new List<StockProjectionChange>();
        var waiting = false;
        var applied = false;
        foreach (var planned in plan)
        {
            var line = lines.FirstOrDefault(x => x.Id == planned.ReturnLineId);
            if (line is null) continue;
            var verdict = force ? ReturnPendingStockVerdict.Apply : ReturnPendingStockPolicy.Settle(decision.Status, decision.ErrorCode, claim.Status, line.RawStatus);
            if (verdict == ReturnPendingStockVerdict.Wait) { waiting = true; continue; }
            if (verdict == ReturnPendingStockVerdict.Drop) continue;
            // An open newer decision on the line settles first: accepted, its choice counts; refused, this one still does.
            if (newer.Any(x => x.Open && ReturnDecisionLinePolicy.Overlaps(x.ReturnLineIds, [line.Id]))) { waiting = true; continue; }
            if (!force && await ReturnNotAppliedDecisions.StockedByNewerAsync(db, decision, line.Id, cancellationToken)) continue;
            var (lineApplied, change) = await ApplyLineAsync(db, decision, claim, line, planned.Quantity, force ? ImmediateReason : ConfirmedLaterReason, correlationId, now, cancellationToken);
            applied |= lineApplied;
            if (change is not null) changes.Add(change);
        }
        // Restocked units go to every connection selling the variant, committed with the restock.
        await StockProjectionOutbox.EnqueueAsync(db, tenantId, changes, now, cancellationToken);
        if (changes.Count > 0)
            db.AuditLogs.Add(new AuditLog
            {
                TenantId = tenantId,
                ActorUserId = decision.ActorUserId,
                Action = "RETURN_STOCK_DISPOSITION",
                TargetType = "ReturnClaim",
                TargetId = claim.Id.ToString("D"),
                Reason = force ? ImmediateReason : ConfirmedLaterReason,
                CorrelationId = correlationId,
                CreatedAt = now
            });
        if (waiting) return;
        decision.StockStatus = applied ? ReturnPendingStockPolicy.Applied : ReturnPendingStockPolicy.Dropped;
        decision.StockSettledAt = now;
    }

    // Drops a pending choice whose decision ended without reaching the marketplace.
    public static void Drop(ReturnDecision decision, DateTimeOffset now)
    {
        if (decision.StockStatus != ReturnPendingStockPolicy.Pending) return;
        decision.StockStatus = ReturnPendingStockPolicy.Dropped;
        decision.StockSettledAt = now.ToUniversalTime();
    }

    // Applied: the line is back in stock (now or before, under this decision's key). False when nothing could be put
    // back (already received in full, or no MAIN stock row for its variant any more).
    private static async Task<(bool Applied, StockProjectionChange? Change)> ApplyLineAsync(AppDbContext db, ReturnDecision decision,
        ReturnClaim claim, ReturnLine line, decimal? plannedUnits, string reason, string correlationId, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var tenantId = decision.TenantId;
        var stockKey = StockKey(decision.IdempotencyKey, line.Id);
        var added = db.ChangeTracker.Entries<ReturnStockDisposition>().Where(x => x.State == EntityState.Added).Select(x => x.Entity).Where(x => x.TenantId == tenantId && x.ReturnLineId == line.Id).ToList();
        if (added.Any(x => x.IdempotencyKey == stockKey)
            || await db.ReturnStockDispositions.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.IdempotencyKey == stockKey, cancellationToken))
            return (true, null);
        var receivable = line.Quantity - await DisposedQuantityAsync(db, tenantId, line.Id, cancellationToken);
        if (plannedUnits is { } units) receivable = Math.Min(receivable, units);
        if (receivable <= 0) return (false, null);
        var variantId = await db.OrderLines.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == line.OrderLineId).Select(x => x.VariantId).SingleOrDefaultAsync(cancellationToken);
        if (variantId is null) return (false, null);
        var item = db.InventoryItems.Local.FirstOrDefault(x => x.TenantId == tenantId && x.VariantId == variantId && x.LocationCode == "MAIN")
            ?? await db.InventoryItems.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.VariantId == variantId && x.LocationCode == "MAIN", cancellationToken);
        if (item is null) return (false, null);
        // SIPARIS-STOK-6: with the other claims of the same order line, never more back in stock than was sold. Such a
        // restock is not cut down: it is left out and the owner sees why.
        var room = await StockMovementWriter.ReturnRestockRoomAsync(db, tenantId, line.OrderLineId, cancellationToken);
        if (receivable > room.Left)
        {
            await RecordRestockBeyondSoldAsync(db, tenantId, claim, line, receivable, room, now, cancellationToken);
            return (false, null);
        }
        db.ReturnStockDispositions.Add(new ReturnStockDisposition
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ClaimId = claim.Id,
            ReturnLineId = line.Id,
            InventoryItemId = item.Id,
            Disposition = ReturnStockDispositionKind.Pass,
            Quantity = receivable,
            IdempotencyKey = stockKey,
            Reason = reason,
            ActorUserId = decision.ActorUserId,
            CreatedAt = now
        });
        return (true, StockMovementWriter.Move(db, item, receivable, StockMovementRounding.None, RestockSource(claim, stockKey, decision.ActorUserId, correlationId, now)));
    }

    public const string RestockBeyondSoldIssueCode = "RETURN_RESTOCK_EXCEEDS_SOLD";

    private static async Task RecordRestockBeyondSoldAsync(AppDbContext db, Guid tenantId, ReturnClaim claim, ReturnLine line, decimal units, ReturnRestockRoom room, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var key = $"return-restock-exceeds-sold:{line.Id:N}";
        var summary = $"{claim.ExternalClaimId} numaralı iadenin {StockMovementWriter.Units(units)} adedi stoğa eklenmedi: bu sipariş satırından {StockMovementWriter.Units(room.Sold)} adet satıldı ve iade taleplerinden {StockMovementWriter.Units(room.Restocked)} adedi zaten stoğa eklendi. Stoğu kontrol edip gerekirse elle düzeltin.";
        var issue = db.OperationalIssues.Local.FirstOrDefault(x => x.TenantId == tenantId && x.DedupeKey == key)
            ?? await db.OperationalIssues.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.DedupeKey == key, cancellationToken);
        if (issue is null)
        {
            db.OperationalIssues.Add(new OperationalIssue
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                DedupeKey = key,
                Code = RestockBeyondSoldIssueCode,
                Summary = summary,
                Status = IssueStatus.Open,
                FirstSeenAt = now,
                LastSeenAt = now,
                OccurrenceCount = 1
            });
            return;
        }
        issue.Summary = summary;
        issue.LastSeenAt = now;
        issue.OccurrenceCount++;
        if (issue.Status != IssueStatus.Resolved) return;
        issue.Status = IssueStatus.Open;
        issue.ResolvedAt = null;
    }

    // A return line's units put back in stock ("Stoğa Ekle", by hand or settled with an approval): the key is both the
    // source event and the ledger row's idempotency key. Not rounded in code and no shortfall notice closed (kept as it was).
    public static StockLedgerSource RestockSource(ReturnClaim claim, string key, Guid actorUserId, string correlationId, DateTimeOffset now) =>
        new("RETURN_PASS", "RETURN_CLAIM", claim.ExternalClaimId, key, key, now, now, correlationId, actorUserId);
}
