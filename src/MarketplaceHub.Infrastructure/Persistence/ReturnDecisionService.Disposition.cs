using System.Data;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using static MarketplaceHub.Infrastructure.Persistence.SalesResults;

namespace MarketplaceHub.Infrastructure.Persistence;

internal sealed partial class ReturnDecisionService
{
    public async Task<ServiceResult<ReturnDetailView>> ApplyDispositionAsync(Guid tenantId, Guid userId, Guid claimId, ReturnDispositionCommand command, string idempotencyKey, string correlationId, CancellationToken cancellationToken)
    {
        if (!EnumNames.TryParse<ReturnStockDispositionKind>(command.Disposition, out var disposition)) return Invalid<ReturnDetailView>("disposition", "Disposition PASS, QUARANTINE, DAMAGED veya NOTRECEIVED olmalıdır.");
        if (command.Quantity <= 0 || string.IsNullOrWhiteSpace(command.Reason)) return Invalid<ReturnDetailView>("quantity", "Pozitif quantity ve açıklama zorunludur.");

        // The return line is locked before anything is read, and held until the disposition commits: two operators,
        // or an operator and the automatic "Stoğa Ekle" settlement (ReturnPendingStock, which takes the same lock),
        // put the line's units somewhere one after the other, each reading what the other already did (YENİ-04).
        // Read committed, so the read after the lock sees the other's committed rows; a serializable snapshot taken
        // before the wait would not.
        // The inventory item carries a version: a sale or another stock change on the same item between the read and the
        // save is a concurrency conflict. The whole attempt (lock, reads, the delta on the fresh on-hand) runs again, a few
        // times, and a conflict that keeps coming back is a 409 STOCK_CHANGED instead of a server error (scan 13 Nov 2026).
        var outcome = await SerializableWriteRetry.RunAsync<ServiceResult<ReturnDetailView>?>(db, async token =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
            try
            {
                await ReturnPendingStock.LockLinesAsync(db, tenantId, [command.ReturnLineId], token);
                if (await db.ReturnStockDispositions.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.IdempotencyKey == idempotencyKey, token) is { } existing)
                {
                    await transaction.CommitAsync(token);
                    return SameDisposition(existing) ? null : KeyConflict<ReturnDetailView>("iade stok kararı");
                }

                var claim = await db.ReturnClaims.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == claimId, token);
                if (claim is null) return NotFound<ReturnDetailView>();
                var line = await db.ReturnLines.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ClaimId == claimId && x.Id == command.ReturnLineId, token);
                if (line is null) return NotFound<ReturnDetailView>();
                // Decided per line: a line approved on its own takes stock while the claim's other lines still wait.
                if (!ReturnCustomerRequestPolicy.StockDispositionAllowed(claim.Status, line.RawStatus,
                    ReturnCustomerRequestPolicy.ExchangeMade(claim.CustomerRequest, claim.ResolvedWith))) return ServiceResult<ReturnDetailView>
                    .Fail("RETURN_DISPOSITION_NOT_ALLOWED", "Stok kararı yalnız onaylanan iade ürünlerine uygulanabilir.", 409);
                var already = await ReturnPendingStock.DisposedQuantityAsync(db, tenantId, line.Id, token);
                if (already + command.Quantity > line.Quantity) return ServiceResult<ReturnDetailView>.Fail("RETURN_QUANTITY_EXCEEDED", "Disposition toplamı iade satırı miktarını aşamaz.", 409);
                // Whole pieces only, as the screen asks; what is left of the line is taken as it is.
                if (command.Quantity != decimal.Truncate(command.Quantity) && already + command.Quantity != line.Quantity) return Invalid<ReturnDetailView>("quantity", "Adet tam sayı olmalıdır.");
                var variantId = await db.OrderLines.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == line.OrderLineId).Select(x => x.VariantId).SingleAsync(token);
                if (variantId is null) return ServiceResult<ReturnDetailView>.Fail("INVENTORY_MAPPING_REQUIRED", "İade satırı yerel varyantla eşleşmiyor.", 422);
                var item = await db.InventoryItems.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.VariantId == variantId && x.LocationCode == "MAIN", token);
                if (item is null) return ServiceResult<ReturnDetailView>.Fail("INVENTORY_MAPPING_REQUIRED", "MAIN inventory item bulunamadı.", 422);
                // SIPARIS-STOK-6: with the other claims of the same order line, never more back in stock than was sold.
                if (disposition == ReturnStockDispositionKind.Pass
                    && await StockMovementWriter.ReturnRestockRoomAsync(db, tenantId, line.OrderLineId, token) is var room && command.Quantity > room.Left)
                    return ServiceResult<ReturnDetailView>
                        .Fail("RETURN_ORDER_LINE_QUANTITY_EXCEEDED",
                            $"Bu sipariş satırından {StockMovementWriter.Units(room.Sold)} adet satıldı ve iade taleplerinden {StockMovementWriter.Units(room.Restocked)} adedi zaten stoğa eklendi; en fazla {StockMovementWriter.Units(room.Left)} adet daha stoğa eklenebilir.",
                            409);
                var now = timeProvider.GetUtcNow();
                db.ReturnStockDispositions.Add(new ReturnStockDisposition
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenantId,
                    ClaimId = claimId,
                    ReturnLineId = line.Id,
                    InventoryItemId = item.Id,
                    Disposition = disposition,
                    Quantity = command.Quantity,
                    IdempotencyKey = idempotencyKey,
                    Reason = command.Reason.Trim(),
                    ActorUserId = userId,
                    CreatedAt = now
                });
                if (disposition == ReturnStockDispositionKind.Pass)
                {
                    var change = StockMovementWriter.Move(db, item, command.Quantity, StockMovementRounding.None, ReturnPendingStock.RestockSource(claim, idempotencyKey, userId, correlationId, now));
                    await StockProjectionOutbox.EnqueueAsync(db, tenantId, [change], now, token);
                }
                db.AuditLogs.Add(new AuditLog
                {
                    TenantId = tenantId,
                    ActorUserId = userId,
                    Action = "RETURN_STOCK_DISPOSITION",
                    TargetType = "ReturnClaim",
                    TargetId = claimId.ToString("D"),
                    Reason = command.Reason.Trim(),
                    CorrelationId = correlationId,
                    CreatedAt = now
                });
                await db.SaveChangesAsync(token);
                await transaction.CommitAsync(token);
            }
            catch (DbUpdateException exception) when (!SerializableWriteRetry.IsRetryable(exception))
            {
                await transaction.RollbackAsync(CancellationToken.None);
                // A request that took the same key meanwhile: this one wrote nothing and is answered from the disposition that won.
                var winner = await db.ReturnStockDispositions.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.IdempotencyKey == idempotencyKey, token);
                if (winner is null && !ManualStockSets.IsKeyTaken(exception)) throw;
                db.ChangeTracker.Clear();
                return winner is not null && SameDisposition(winner) ? null : KeyConflict<ReturnDetailView>("iade stok kararı");
            }
            return null;
        }, () => ServiceResult<ReturnDetailView>.Fail("STOCK_CHANGED", "Stok aynı anda başka bir işlemle (ör. yeni sipariş) değiştiği için kaydedilemedi. Sayfayı yenileyip tekrar deneyin.", 409), cancellationToken);
        return outcome ?? await ReturnAsync(tenantId, claimId, cancellationToken);

        // The key's disposition answers a repeat only when it is this very decision: the same return, line, choice, quantity, reason and
        // user. Before, any row under the key was answered as done: another return's goods never reached stock, and Karantina after
        // Stoğa Ekle was dropped without a word (B25). The quantity is compared as the column rounds it.
        bool SameDisposition(ReturnStockDisposition held) => held.ClaimId == claimId && held.ReturnLineId == command.ReturnLineId && held.Disposition == disposition
            && held.Quantity == decimal.Round(command.Quantity, 4, MidpointRounding.AwayFromZero) && held.Reason == command.Reason.Trim() && held.ActorUserId == userId;
    }
}
