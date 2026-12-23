using System.Globalization;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

internal sealed partial class OrderReadService
{
    // Oldest: where the pass's window starts (ReconciliationTierPolicy.WindowStart), fixed when the pass begins; a pass
    // saved before it was kept starts at AnchorEnd − lookback, as it did.
    // CursorResets: how often the stream refused the page cursor (400) in the current window and storefront; it goes back to
    // 0 when the pass moves on.
    private sealed record OrderReconcileState(DateTimeOffset AnchorEnd, int WindowIndex, int StoreFrontIndex, string? NextCursor, string[] StoreFronts,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? Oldest = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] int CursorResets = 0);

    // B14B-A04 (7 Dec 2026): a refused page cursor (an expired stream cursor) starts its window again from the first page
    // once; a second refusal in the same window and storefront stops the pass. It used to start the window again on every
    // refusal, so a cursor Trendyol kept refusing read the window's first page again and again, slice after slice, until
    // the pass was a day old, spending the order quota the new-order read shares.
    internal const int OrderReconcileCursorResetLimit = 1;
    private static readonly TimeSpan SliceBudget = TimeSpan.FromSeconds(30);

    // The tier's own cursor (ReconciliationTierPolicy) and how far its last complete pass reached; none for a job that
    // names no tier (its window stays "now − lookback").
    private async Task<SyncCursor?> TierCursorAsync(Guid tenantId, Guid connectionId, string flow, string payloadJson, CancellationToken cancellationToken) =>
        ReconciliationTierPolicy.TierResourceOf(flow, payloadJson) is { } resource ? await Cursor(tenantId, connectionId, resource, cancellationToken) : null;

    private static void MarkCovered(SyncCursor tierCursor, DateTimeOffset coveredThrough) => ReconciliationCoverage.MarkCovered(tierCursor, coveredThrough);

    // Trendyol reconciliation re-reads the order stream over the last 1, 3 or 90 days (14-day
    // windows, active storefronts) instead of asking for orders one by one. It works in slices of
    // about 30 seconds and saves its place, so the shared orders lock is never held long and a
    // new-order read waits at most one slice.
    internal async Task<JobExecutionResult> ReconcileTrendyolOrderWindows(Guid tenantId, Guid connectionId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        var lookback = TimeSpan.FromDays(ReadBoundedInt(payloadJson, "lookbackDays", 1, 1, 90));
        var startedAt = timeProvider.GetUtcNow();
        var cursor = await Cursor(tenantId, connectionId, $"ORDER_RECONCILE_{(int)lookback.TotalDays}D", cancellationToken);
        var tierCursor = await TierCursorAsync(tenantId, connectionId, "ORDER", payloadJson, cancellationToken);
        var state = ResumableCursor.Read<OrderReconcileState>(cursor.OpaqueCursor, _ => true);
        // A pass left unfinished for a day starts over rather than finishing stale windows.
        if (state is null || state.StoreFronts is not { Length: > 0 } || state.StoreFrontIndex >= state.StoreFronts.Length || startedAt - state.AnchorEnd > TimeSpan.FromDays(1))
        {
            var activity = ReadStorefrontActivity(await Cursor(tenantId, connectionId, TrendyolStorefrontPolicy.CursorResource, cancellationToken));
            state = new(startedAt, 0, 0, null, [.. TrendyolStorefrontPolicy.Active(TrendyolReadStorefronts.Codes, activity, startedAt)],
                tierCursor is null ? null : ReconciliationTierPolicy.ResumeWindowStart(startedAt, lookback, tierCursor.CoveredThrough, tierCursor.ConsecutiveFailureCount, payloadJson).ToUniversalTime());
        }

        var oldest = state.Oldest ?? state.AnchorEnd - lookback;
        while (!cancellationToken.IsCancellationRequested)
        {
            var end = state.AnchorEnd - TimeSpan.FromTicks(state.WindowIndex * (OrderStreamWindowSpan.Ticks + TimeSpan.TicksPerMillisecond));
            var start = end - OrderStreamWindowSpan < oldest ? oldest : end - OrderStreamWindowSpan;
            var storefront = state.StoreFronts[state.StoreFrontIndex];
            TrackRequest();
            var page = await orders.PollAsync(Context(tenantId, connectionId, correlationId, $"order-reconcile:{storefront}:{state.WindowIndex}:{state.NextCursor ?? "0"}"), new(start, end, storefront), new(state.NextCursor, 200), cancellationToken);
            if (!page.IsSuccess)
            {
                if (state.NextCursor is not null && page.Error is { Class: AdapterErrorClass.Validation, HttpStatus: 400 })
                {
                    if (state.CursorResets >= OrderReconcileCursorResetLimit)
                    {
                        TrackResultFailure(page.Error);
                        // The next pass reads this window again from its first page; nothing here counts as read.
                        ResumableCursor.Save(cursor, state with { NextCursor = null, CursorResets = 0 });
                        await db.SaveChangesAsync(cancellationToken);
                        return JobExecutionResult.Blocked("TRENDYOL_ORDER_RECONCILE_CURSOR_REFUSED",
                            "Trendyol sipariş kontrolünde aynı tarih aralığının sonraki sayfası, aralık baştan okunduktan sonra yine reddedildi; kontrol durduruldu, bu dönem okunmuş sayılmadı ve sonraki kontrol bu aralığı baştan okuyacak.",
                            page.Error.RemoteRequestId);
                    }
                    state = state with { NextCursor = null, CursorResets = state.CursorResets + 1 };
                }
                else if (state.StoreFrontIndex > 0 && state.NextCursor is null && page.Error?.HttpStatus is 400 or 404)
                    state = state with { StoreFrontIndex = state.StoreFrontIndex + 1, CursorResets = 0 };
                else
                {
                    TrackResultFailure(page.Error);
                    ResumableCursor.Save(cursor, state);
                    await db.SaveChangesAsync(cancellationToken);
                    return JobExecutionResult.FromAdapterError(page.Error!);
                }
            }
            else
            {
                await IngestOrderPageAsync(tenantId, connectionId, page.Value!, "order-contract", cancellationToken);
                // ISLEYICI-11: a page that names itself as the next one would be read again slice after slice; the pass
                // stops for review instead, at the position saved after the previous page. (Each slice is bounded by its
                // time budget, and a pass older than a day starts over, so no page cap is needed here.)
                if (page.Value!.HasMore && state.NextCursor is not null && string.Equals(page.Value.NextCursor, state.NextCursor, StringComparison.Ordinal))
                    throw PagedReadLoop.GuardFailure("TRENDYOL_ORDER_RECONCILE_PAGE_REPEATED", "Trendyol sipariş kontrolü okunan sayfayı yeniden sonraki sayfa olarak aldı; kontrol durduruldu.");
                state = page.Value!.HasMore && !string.IsNullOrWhiteSpace(page.Value.NextCursor)
                    ? state with { NextCursor = page.Value.NextCursor }
                    : state with { StoreFrontIndex = state.StoreFrontIndex + 1, NextCursor = null, CursorResets = 0 };
            }

            if (state.StoreFrontIndex >= state.StoreFronts.Length)
            {
                if (start <= oldest)
                {
                    SyncCursorWrites.SetCursor(cursor, null);
                    cursor.BumpVersion();
                    // Every window of every storefront was read: the tier is covered up to the pass's anchor.
                    if (tierCursor is not null) MarkCovered(await Cursor(tenantId, connectionId, tierCursor.ResourceType, cancellationToken), state.AnchorEnd);
                    await db.SaveChangesAsync(cancellationToken);
                    return JobExecutionResult.Success();
                }
                state = state with { WindowIndex = state.WindowIndex + 1, StoreFrontIndex = 0, NextCursor = null, CursorResets = 0 };
            }
            ResumableCursor.Save(cursor, state);
            await db.SaveChangesAsync(cancellationToken);
            if (timeProvider.GetUtcNow() - startedAt >= SliceBudget)
                return JobExecutionResult.Continue("Sipariş kontrolü kaldığı pencereden birkaç saniye içinde devam edecek.");
        }
        return JobExecutionResult.Continue("Sipariş kontrolü kaldığı pencereden devam edecek.");
    }

    internal async Task<bool> ReconcileOrders(Guid tenantId, Guid connectionId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        var platformCode = await ConnectionPlatformCode(tenantId, connectionId, cancellationToken);
        var isShopify = platformCode == PlatformCodes.Shopify;
        var lookbackDays = ReadBoundedInt(payloadJson, "lookbackDays", 1, 1, 90);
        var batchSize = ReadBoundedInt(payloadJson, "batchSize", 25, 1, 100);
        var end = timeProvider.GetUtcNow();
        var startedAt = end;
        // A tier resumes where its last complete rotation ended (ReconciliationTierPolicy.ResumeWindowStart).
        var tierCursor = await TierCursorAsync(tenantId, connectionId, "ORDER", payloadJson, cancellationToken);
        var start = tierCursor is null ? end.AddDays(-lookbackDays)
            : ReconciliationTierPolicy.ResumeWindowStart(end, TimeSpan.FromDays(lookbackDays), tierCursor.CoveredThrough, tierCursor.ConsecutiveFailureCount, payloadJson).ToUniversalTime();
        // Reconciliation is deliberately driven by local order numbers and the
        // documented orderNumber read. The stream is ideal for discovery, but a
        // per-order read is the reliable repair path for already imported orders
        // when a stream cursor or stream request is temporarily unavailable.
        // The window is walked in order (OrderedAt, Id) from where the last run of the same window stopped, wrapping round.
        // It used to take the orders with the oldest UpdatedAt, which only rotated because every read rewrote UpdatedAt;
        // an unchanged order now keeps it (SyncNoOpWrites), so the oldest would have been read again on every run.
        var cursor = await Cursor(tenantId, connectionId, $"ORDER_RECONCILE_{lookbackDays}D", cancellationToken);
        var window = db.Orders.AsNoTracking()
            .Where(x => x.TenantId == tenantId
                && x.ConnectionId == connectionId
                && x.OrderedAt >= start
                && x.OrderedAt <= end);
        var startPosition = cursor.OpaqueCursor;
        var tally = new OpenOrderReadTally();
        var after = OrderReconcilePosition(cursor.OpaqueCursor);
        // A tier keeps the start of the window its rotation began with beside the position. A rotation begun on a later
        // start (the window grew back to an older coverage) or saved without one starts again at the window's start, so
        // the walk never reports the older days covered without reading them.
        var savedRotationStart = OrderReconcileRotationStart(cursor.OpaqueCursor);
        if (tierCursor is not null && after is not null && !(savedRotationStart is { } rotationBegan && rotationBegan <= start))
            after = null;
        var rotationStart = after is not null && savedRotationStart is { } keptStart ? keptStart : start;
        var batches = 0;
        var reachesEnd = false;
        while (true)
        {
            var page = window;
            if (after is { } position)
                page = page.Where(x => x.OrderedAt > position.OrderedAt || x.OrderedAt == position.OrderedAt && x.Id.CompareTo(position.Id) > 0);
            var picked = await page.OrderBy(x => x.OrderedAt).ThenBy(x => x.Id)
                .Select(x => new { x.ExternalOrderId, x.OrderedAt, x.Id })
                .Take(batchSize)
                .ToListAsync(cancellationToken);
            // The walk reaches the window's end in this batch: the rotation is complete; what fills the batch after it
            // begins the next rotation at the window's start.
            reachesEnd = picked.Count < batchSize;
            if (reachesEnd)
            {
                if (after is not null)
                {
                    var pickedIds = picked.Select(x => x.Id).ToHashSet();
                    picked.AddRange((await window.OrderBy(x => x.OrderedAt).ThenBy(x => x.Id)
                            .Select(x => new { x.ExternalOrderId, x.OrderedAt, x.Id })
                            .Take(batchSize - picked.Count)
                            .ToListAsync(cancellationToken))
                        .Where(x => !pickedIds.Contains(x.Id)));
                }
                rotationStart = start;
            }
            var externalOrderIds = picked.Select(x => x.ExternalOrderId).ToList();
            var nextPosition = picked.Count == 0 ? null
                : tierCursor is null ? OrderReconcilePosition(picked[^1].OrderedAt, picked[^1].Id)
                : OrderReconcilePosition(picked[^1].OrderedAt, picked[^1].Id, rotationStart);
            if (cursor.OpaqueCursor != nextPosition)
            {
                SyncCursorWrites.SetCursor(cursor, nextPosition);
                cursor.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
            }

            foreach (var externalOrderId in externalOrderIds)
            {
                TrackRequest();
                var result = await orders.GetAsync(Context(tenantId, connectionId, correlationId, $"order-reconcile:{externalOrderId}"), externalOrderId, await OrderHint(tenantId, connectionId, externalOrderId, cancellationToken), cancellationToken);
                if (!result.IsSuccess)
                {
                    if (result.Error?.Class == AdapterErrorClass.NotFound)
                    {
                        // The marketplace answered: an earlier "could not be checked" issue of the order is over.
                        tally.Answered();
                        await ResolveIssue(tenantId, $"order-reconcile:{connectionId}:{externalOrderId}", cancellationToken);
                        continue;
                    }
                    // A failed read is counted (the run's failed count shows the flow as a partial failure) and keeps its
                    // issue; the walk goes past it, so one order that keeps failing does not hold the rotation back.
                    TrackResultFailure(result.Error);
                    tally.Failed(result.Error);
                    await RecordIssue(tenantId, $"order-reconcile:{connectionId}:{externalOrderId}", result.Error!.Code,
                        $"Sipariş kontrolü yapılamadı; sonraki otomatik taramada tekrar denenecek. {result.Error.SafeMessage}", cancellationToken);
                    continue;
                }

                TrackReceived();
                tally.Answered();
                await UpsertOrder(tenantId, connectionId, result.Value!, cancellationToken, persistFinancialObservations: isShopify);
                await ResolveIssue(tenantId, $"order-reconcile:{connectionId}:{externalOrderId}", cancellationToken);
            }
            // No order was read because the connection itself does not work (OpenOrderReadTally's rule A): the run fails, the
            // position goes back to where it began and the window is not reported covered.
            await FailWhenNothingRead(tally, cursor, startPosition, cancellationToken);
            batches++;
            // A job that names no tier reads one batch, as before. A tier carries on batch after batch until its rotation
            // ends (bounded by OrderReconcileMaxBatches and OrderReconcileRunBudget), so a window larger than a batch is
            // covered within a run instead of looking late for days.
            if (tierCursor is null || reachesEnd || batches >= OrderReconcileMaxBatches
                || timeProvider.GetUtcNow() - startedAt >= OrderReconcileRunBudget || cancellationToken.IsCancellationRequested) break;
            after = (picked[^1].OrderedAt, picked[^1].Id);
        }

        // A rotation that reached the window's end moves the coverage; reads that failed on the way are counted and shown.
        if (reachesEnd && !cancellationToken.IsCancellationRequested && tierCursor is not null)
        {
            MarkCovered(await Cursor(tenantId, connectionId, tierCursor.ResourceType, cancellationToken), end);
            await db.SaveChangesAsync(cancellationToken);
        }
        return true;
    }

    internal const int OrderReconcileMaxBatches = 20;
    internal static readonly TimeSpan OrderReconcileRunBudget = TimeSpan.FromMinutes(2);

    // A tier's position also names the start of the window its rotation began with: "<ticks>|<order id>|<start ticks>".
    internal static string OrderReconcilePosition(DateTimeOffset orderedAt, Guid id, DateTimeOffset rotationStart) =>
        $"{OrderReconcilePosition(orderedAt, id)}|{rotationStart.UtcTicks.ToString(CultureInfo.InvariantCulture)}";

    internal static DateTimeOffset? OrderReconcileRotationStart(string? saved)
    {
        var parts = saved?.Split('|');
        return parts is { Length: 3 } && long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            && ticks >= DateTimeOffset.MinValue.UtcTicks && ticks <= DateTimeOffset.MaxValue.UtcTicks
            ? new DateTimeOffset(ticks, TimeSpan.Zero)
            : null;
    }

    // The last order a reconcile run of a window read: "<OrderedAt UTC ticks>|<order id>" (ticks keep PostgreSQL's microseconds).
    internal static string OrderReconcilePosition(DateTimeOffset orderedAt, Guid id) =>
        $"{orderedAt.UtcTicks.ToString(CultureInfo.InvariantCulture)}|{id:D}";

    internal static (DateTimeOffset OrderedAt, Guid Id)? OrderReconcilePosition(string? saved)
    {
        var parts = saved?.Split('|');
        return parts is { Length: 2 or 3 } && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            && ticks >= DateTimeOffset.MinValue.UtcTicks && ticks <= DateTimeOffset.MaxValue.UtcTicks && Guid.TryParse(parts[1], out var id)
            ? (new DateTimeOffset(ticks, TimeSpan.Zero), id)
            : null;
    }
}
