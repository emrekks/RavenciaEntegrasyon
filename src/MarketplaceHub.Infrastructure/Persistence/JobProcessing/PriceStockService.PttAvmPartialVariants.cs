using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// PTT AVM sends of only the changed variants (owner, 2 Dec 2026; PttAvmPartialVariantPolicy). The composer decides what a
// send carries; here a due send reads its first such product on PTT AVM before it goes (SUBMIT) and again once PTT AVM
// confirmed it (POLL), and the outcome either counts towards the checks, or sends the family whole at once (and, when the
// send proved unsafe, turns partial sends off for the connection for good).
internal sealed partial class PriceStockService
{
    // SUBMIT: when the connection's next partial send is due a check, what PTT AVM holds for the first partial product, kept
    // in the job's payload before the request goes. A check kept by an earlier attempt of the same job is reused: a resent
    // request must be judged against what PTT AVM held before the first one.
    private async Task<PriceInventoryJobPayload> PreparePttAvmPartialCheckAsync(Guid tenantId, Guid connectionId, IntegrationJob job, PriceInventoryJobPayload payload, string correlationId, CancellationToken cancellationToken)
    {
        if (payload.PttAvmPartial is not { Count: > 0 } partial) return payload with { PttAvmCheck = null };
        if (payload.PttAvmCheck is { } kept && partial.Any(product => string.Equals(product.ProductCode, kept.ProductCode, StringComparison.OrdinalIgnoreCase))) return payload;
        var (_, state) = await PttAvmPartialStateAsync(tenantId, connectionId, cancellationToken);
        if (!PttAvmPartialVariantPolicy.CheckDue(state)) return payload with { PttAvmCheck = null };
        var product = partial[0];
        var before = await ReadPttAvmProductStockAsync(tenantId, connectionId, product.ProductCode, correlationId, job.EffectIdempotencyKey, "before", cancellationToken);
        payload = payload with { PttAvmCheck = new(product.ProductCode, before) };
        job.PayloadJson = JsonSerializer.Serialize(payload); job.PayloadHash = Hash(job.PayloadJson);
        await db.SaveChangesAsync(cancellationToken);
        return payload;
    }

    // POLL, after the lines were recorded: the checked product read again and judged; an unchecked partial send counts
    // towards the next check. Null: nothing to add to the job's own result.
    private async Task<JobExecutionResult?> SettlePttAvmPartialAsync(Guid tenantId, Guid connectionId, IntegrationJob job, PriceInventoryJobPayload payload, IReadOnlySet<Guid> succeeded, string correlationId, CancellationToken cancellationToken)
    {
        if (payload.PttAvmPartial is not { Count: > 0 } partial) return null;
        var applied = partial.Where(product => product.SentVariantIds.All(succeeded.Contains)).ToList();
        var check = payload.PttAvmCheck;
        var checkedProduct = check is null ? null : applied.FirstOrDefault(product => string.Equals(product.ProductCode, check.ProductCode, StringComparison.OrdinalIgnoreCase));
        var (_, state) = await PttAvmPartialStateAsync(tenantId, connectionId, cancellationToken);
        if (checkedProduct is null)
        {
            // Not checked this time (or its lines were not applied, which leaves their marks for the next send).
            if (check is null && applied.Count > 0) await SavePttAvmPartialStateAsync(tenantId, connectionId, state with { SinceCheck = state.SinceCheck + 1 }, cancellationToken);
            return null;
        }
        var after = check!.Before is null ? null : await ReadPttAvmProductStockAsync(tenantId, connectionId, checkedProduct.ProductCode, correlationId, job.EffectIdempotencyKey, "after", cancellationToken);
        var (verdict, reason) = PttAvmPartialVariantPolicy.Judge(checkedProduct, check.Before, after);
        if (verdict == PttAvmPartialVerdict.Verified)
        {
            await SavePttAvmPartialStateAsync(tenantId, connectionId, state with { Verified = state.Verified + 1, SinceCheck = 0 }, cancellationToken);
            return null;
        }
        // Not proven: the family goes whole now (its stock and price as a due send would carry them). An unsafe send also
        // casts doubt on the other products the same request carried partially.
        var unsafeSend = verdict == PttAvmPartialVerdict.Unsafe;
        var wholeAgain = unsafeSend ? applied : [checkedProduct];
        if (unsafeSend) await MarkPttAvmPartialUnsafeAsync(tenantId, connectionId, reason, cancellationToken);
        var fallback = await QueuePttAvmWholeFamilyAsync(tenantId, connectionId, wholeAgain.SelectMany(product => product.SentVariantIds).Distinct().ToArray(), correlationId, payload.Trigger ?? PriceStockSendTriggers.Reconcile, cancellationToken);
        return unsafeSend
            ? JobExecutionResult.ManualReview(PttAvmPartialVariantPolicy.UnsafeCode, $"{reason} PttAVM'de yalnız değişen varyantı göndermek bu bağlantıda kalıcı olarak kapatıldı; ürün ailesi bütün olarak yeniden gönderiliyor.{fallback}", payload.ExternalOperationId)
            : JobExecutionResult.SuccessWithNote(PttAvmPartialVariantPolicy.UnverifiedCode, $"{reason} Ürün ailesi güvenli tarafta kalmak için bütün olarak yeniden gönderiliyor.{fallback}");
    }

    // The family of the given variants as one whole send (a resend of them with the other cards of the PTT AVM product riding
    // along): every variant with its stock and price in force, whatever the marks say. Returns a note when it could not go.
    private async Task<string> QueuePttAvmWholeFamilyAsync(Guid tenantId, Guid connectionId, Guid[] variantIds, string correlationId, string trigger, CancellationToken cancellationToken)
    {
        if (variantIds.Length == 0) return "";
        var composer = new PriceInventoryComposer(db);
        var build = await composer.BuildAsync(tenantId, connectionId, cancellationToken, automatic: true, resendVariantIds: variantIds, resendRideAlong: true);
        if (build.Succeeded)
        {
            await QueueAutomaticPushAsync(tenantId, connectionId, build.Value!, null, correlationId, trigger, cancellationToken, resendVariantIds: variantIds);
            return "";
        }
        foreach (var invalid in composer.InvalidOffers)
            await RecordOfferIssue(tenantId, connectionId, invalid.VariantId, invalid.Code, invalid.Message, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return $" Bütün gönderim hazırlanamadı: {build.Error!.Message}";
    }

    private async Task<PttAvmProductStockRead?> ReadPttAvmProductStockAsync(Guid tenantId, Guid connectionId, string productCode, string correlationId, string idempotency, string step, CancellationToken cancellationToken)
    {
        if (inventoryPrice is not IPttAvmProductStockPort reader) return null;
        TrackRequest();
        var read = await reader.ReadProductStockAsync(Context(tenantId, connectionId, correlationId, $"{idempotency}:pttavm-check:{step}"), productCode, cancellationToken);
        if (!read.IsSuccess) { TrackResultFailure(read.Error); return null; }
        TrackReceived();
        return read.Value;
    }

    // The connection's partial-send state: whether partial sends were found unsafe, and the counters.
    private async Task<(bool Unsafe, PttAvmPartialVariantState State)> PttAvmPartialStateAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        var row = await db.SyncCursors.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == PttAvmPartialVariantPolicy.StateResource)
            .Select(x => new { x.OpaqueCursor, x.LastErrorAt })
            .SingleOrDefaultAsync(cancellationToken);
        return (row?.LastErrorAt is not null, PttAvmPartialVariantState.Parse(row?.OpaqueCursor));
    }

    // The counters and the unsafe mark are written to separate columns without the row's version check, so a counter
    // written by one job can never clear the mark another job set.
    private async Task SavePttAvmPartialStateAsync(Guid tenantId, Guid connectionId, PttAvmPartialVariantState state, CancellationToken cancellationToken)
    {
        await EnsurePttAvmPartialStateRowAsync(tenantId, connectionId, cancellationToken);
        var json = state.ToJson();
        await db.SyncCursors.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == PttAvmPartialVariantPolicy.StateResource)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.OpaqueCursor, json), cancellationToken);
    }

    private async Task MarkPttAvmPartialUnsafeAsync(Guid tenantId, Guid connectionId, string reason, CancellationToken cancellationToken)
    {
        await EnsurePttAvmPartialStateRowAsync(tenantId, connectionId, cancellationToken);
        var now = timeProvider.GetUtcNow().ToUniversalTime();
        var text = Short(reason, 1024);
        await db.SyncCursors.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == PttAvmPartialVariantPolicy.StateResource && x.LastErrorAt == null)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.LastErrorAt, now).SetProperty(x => x.LastError, text), cancellationToken);
    }

    private async Task EnsurePttAvmPartialStateRowAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        if (await db.SyncCursors.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == PttAvmPartialVariantPolicy.StateResource, cancellationToken)) return;
        await db.SaveChangesAsync(cancellationToken);
        var row = new SyncCursor { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ResourceType = PttAvmPartialVariantPolicy.StateResource, Version = 1 };
        db.SyncCursors.Add(row);
        // Another job of the connection may make the row at the same moment (unique per connection and resource).
        try { await db.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateException) { db.Entry(row).State = EntityState.Detached; }
    }
}
