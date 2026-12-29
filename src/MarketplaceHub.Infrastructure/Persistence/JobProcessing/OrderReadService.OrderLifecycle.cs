using System.Diagnostics;
using System.Globalization;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

internal sealed partial class OrderReadService
{
    private const string HepsiburadaLifecycleCursorPrefix = "after:";

    internal static string HepsiburadaLifecycleCursor(string lastSeenOrderId) => HepsiburadaLifecycleCursorPrefix + lastSeenOrderId;

    // An older numeric offset cursor (or none) starts the scan from the first order.
    internal static string? HepsiburadaLifecycleLastSeen(string? opaqueCursor) =>
        opaqueCursor is { Length: > 6 } saved && saved.StartsWith(HepsiburadaLifecycleCursorPrefix, StringComparison.Ordinal)
            ? saved[HepsiburadaLifecycleCursorPrefix.Length..]
            : null;

    internal static string OpenOrderMissingIssueKey(Guid connectionId, string externalOrderId) =>
        $"order-lifecycle-missing:{connectionId}:{externalOrderId}";

    // The packages an order status scan follows: neither delivered, cancelled nor returned (the scans below and the
    // scheduler's check that one is worth queueing, ScheduledJobProducer.OpenPackagesExistAsync).
    internal static IQueryable<ShipmentPackage> OpenPackages(IQueryable<ShipmentPackage> packages, Guid tenantId, Guid connectionId) =>
        OpenPackages(packages, tenantId).Where(package => package.ConnectionId == connectionId);

    internal static IQueryable<ShipmentPackage> OpenPackages(IQueryable<ShipmentPackage> packages, Guid tenantId) =>
        packages.Where(package => package.TenantId == tenantId
            && package.Status != ShipmentPackageStatus.Delivered && package.Status != ShipmentPackageStatus.Cancelled && package.Status != ShipmentPackageStatus.Returned);

    // OpenOrderReadTally's rule A (the connection's failure): the position goes back to where the run found it
    // (startOpaque), the issues the run recorded are kept, and the job fails with the first error; the processor records
    // a failed run, so the watermark and the last success stay. Any other run goes on exactly as before.
    private async Task FailWhenNothingRead(OpenOrderReadTally tally, SyncCursor cursor, string? startOpaque, CancellationToken cancellationToken)
    {
        if (tally.HadReadFailure) run.OpenOrderReadFailed = true;
        if (tally.ConnectionFailure() is not { } failure) return;
        SyncCursorWrites.SetCursor(cursor, startOpaque);
        await db.SaveChangesAsync(cancellationToken);
        throw JobProcessingException.FromAdapter(failure);
    }

    internal async Task<bool> SyncOpenOrders(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken)
    {
        var platformCode = await ConnectionPlatformCode(tenantId, connectionId, cancellationToken);
        var isHepsiburada = platformCode == PlatformCodes.Hepsiburada;
        var isTrendyol = string.Equals(platformCode, PlatformCodes.Trendyol, StringComparison.OrdinalIgnoreCase);
        if (isTrendyol) return await SyncTrendyolOpenPackages(tenantId, connectionId, correlationId, cancellationToken);
        var lifecycleBatchSize = OpenOrderLifecyclePolicy.LifecycleBatchSize(
            platformCode,
            configuration.GetValue("MarketplaceSync:OrderLifecycle:BatchSize", 25),
            configuration.GetValue("MarketplaceSync:OrderLifecycle:TrendyolBatchSize", 1));
        var cursor = await Cursor(tenantId, connectionId, "ORDER_LIFECYCLE", cancellationToken);
        var startPosition = cursor.OpaqueCursor;
        var tally = new OpenOrderReadTally();
        List<string> externalOrderIds;
        int pageOrders;
        var hepsiburadaListedCancellations = new List<RemoteCancelledOrderLine>();
        if (isHepsiburada)
        {
            var includeUnpackagedNewOrders = OpenOrderLifecyclePolicy.ShouldPollWithoutPackage(platformCode, "NEW");
            var includeUnpackagedOnHoldOrders = OpenOrderLifecyclePolicy.ShouldPollWithoutPackage(platformCode, "ON_HOLD");
            // An order reviewed because its lifecycle status was unknown is read again until Hepsiburada names one.
            var includeUnpackagedReviewOrders = OpenOrderLifecyclePolicy.ShouldPollWithoutPackage(platformCode, "MANUAL_REVIEW");
            var unpackagedCutoff = OpenOrderLifecyclePolicy.HepsiburadaUnpackagedOrderVerificationCutoff(timeProvider.GetUtcNow());
            // Unpackaged as the order list counts it (O14): a package the panel unpacked (UNPACKED_BY_PANEL,
            // cancelled) leaves the order to be read again.
            var lifecycleOrders = db.Orders.AsNoTracking().Where(order => order.TenantId == tenantId
                && order.ConnectionId == connectionId
                && (db.ShipmentPackages.Any(package => package.TenantId == tenantId
                        && package.ConnectionId == connectionId
                        && package.OrderId == order.Id
                        && package.Status != ShipmentPackageStatus.Delivered
                        && package.Status != ShipmentPackageStatus.Cancelled
                        && package.Status != ShipmentPackageStatus.Returned)
                    || (order.OrderedAt >= unpackagedCutoff
                        && (includeUnpackagedNewOrders && order.DerivedStatus == "NEW"
                            || includeUnpackagedOnHoldOrders && order.DerivedStatus == "ON_HOLD"
                            || includeUnpackagedReviewOrders && order.DerivedStatus == "MANUAL_REVIEW")
                        && !db.ShipmentPackages.Any(package => package.TenantId == tenantId
                            && package.ConnectionId == connectionId
                            && package.OrderId == order.Id
                            && package.Status != ShipmentPackageStatus.Cancelled))));

            // Keyset paging: the set shrinks as packages are delivered, so an offset would skip the orders
            // that slid into the pages already read. The cursor keeps the last order id read instead.
            var lastSeenOrderId = HepsiburadaLifecycleLastSeen(cursor.OpaqueCursor);
            var lifecyclePage = lastSeenOrderId is null
                ? lifecycleOrders
                : lifecycleOrders.Where(order => string.Compare(order.ExternalOrderId, lastSeenOrderId) > 0);
            externalOrderIds = await lifecyclePage
                .OrderBy(order => order.ExternalOrderId)
                .Select(order => order.ExternalOrderId)
                .Take(lifecycleBatchSize)
                .ToListAsync(cancellationToken);
            if (externalOrderIds.Count == 0 && lastSeenOrderId is not null)
            {
                // Wrap to the first page so the lifecycle scan keeps polling
                // when a status request fails or an order has no new package.
                externalOrderIds = await lifecycleOrders
                    .OrderBy(order => order.ExternalOrderId)
                    .Select(order => order.ExternalOrderId)
                    .Take(lifecycleBatchSize)
                    .ToListAsync(cancellationToken);
            }
            SyncCursorWrites.SetCursor(cursor, externalOrderIds.Count == lifecycleBatchSize
                ? HepsiburadaLifecycleCursor(externalOrderIds[^1])
                : null);
            pageOrders = externalOrderIds.Count;
            // Orders Hepsiburada lists as cancelled but the panel does not are read again now.
            foreach (var cancelled in await HepsiburadaCancelledOrdersToRead(tenantId, connectionId, correlationId, hepsiburadaListedCancellations, cancellationToken, tally))
                if (!externalOrderIds.Contains(cancelled, StringComparer.Ordinal)) externalOrderIds.Add(cancelled);
        }
        else if (platformCode == PlatformCodes.Pazarama && await SyncPazaramaOpenOrdersByWindow(tenantId, connectionId, correlationId, lifecycleBatchSize, cursor, cancellationToken)
            || platformCode == PlatformCodes.PttAvm && await SyncPttAvmOpenOrdersByWindow(tenantId, connectionId, correlationId, lifecycleBatchSize, cursor, cancellationToken))
        {
            // The window scan runs no re-read of its own: the orders its pages refused wait on the re-read list for the
            // next order read (scan 2 Dec 2026, SF-2).
            await SaveRefusedOrdersForRereadAsync(tenantId, connectionId, cancellationToken);
            SyncCursorWrites.SetWatermark(cursor, timeProvider.GetUtcNow());
            cursor.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        else
        {
            // ISLEYICI-5: keyset progress over the orders with an open package, as the Hepsiburada branch does. The scan
            // used to take the least lately read orders first; an order the marketplace no longer finds is never updated,
            // so a batch of them stayed at the head of the list and the orders behind it were not read again. The cursor
            // keeps the last order id read and the scan wraps to the first order when the list ends.
            var openOrderIds = db.Orders.AsNoTracking()
                .Where(order => order.TenantId == tenantId
                    && db.ShipmentPackages.Any(package => package.TenantId == tenantId
                        && package.ConnectionId == connectionId
                        && package.OrderId == order.Id
                        && package.Status != ShipmentPackageStatus.Delivered
                        && package.Status != ShipmentPackageStatus.Cancelled
                        && package.Status != ShipmentPackageStatus.Returned))
                .Select(order => order.ExternalOrderId)
                .Distinct();
            var lastSeenOrderId = HepsiburadaLifecycleLastSeen(cursor.OpaqueCursor);
            var lifecyclePage = lastSeenOrderId is null
                ? openOrderIds
                : openOrderIds.Where(id => string.Compare(id, lastSeenOrderId) > 0);
            externalOrderIds = await lifecyclePage.OrderBy(id => id).Take(lifecycleBatchSize).ToListAsync(cancellationToken);
            if (externalOrderIds.Count == 0 && lastSeenOrderId is not null)
                externalOrderIds = await openOrderIds.OrderBy(id => id).Take(lifecycleBatchSize).ToListAsync(cancellationToken);
            SyncCursorWrites.SetCursor(cursor, externalOrderIds.Count == lifecycleBatchSize
                ? HepsiburadaLifecycleCursor(externalOrderIds[^1])
                : null);
            pageOrders = externalOrderIds.Count;
        }

        var recoveredOrders = new List<RemoteOrder>();
        // Where a run that stops at the marketplace's gateway goes on next time: after the last order before the refusals.
        var readUpTo = startPosition;
        for (var index = 0; index < externalOrderIds.Count && !run.StopsAtGateway(db, tenantId); index++)
        {
            var externalOrderId = externalOrderIds[index];
            if (index > 0 && index <= pageOrders && run.GatewayRefusalsInARow == 0) readUpTo = HepsiburadaLifecycleCursor(externalOrderIds[index - 1]);
            TrackRequest();
            var result = await orders.GetAsync(Context(tenantId, connectionId, correlationId, $"order-lifecycle:{externalOrderId}"), externalOrderId, await OrderHint(tenantId, connectionId, externalOrderId, cancellationToken), cancellationToken);
            if (!result.IsSuccess)
            {
                if (result.Error?.Class == AdapterErrorClass.NotFound)
                {
                    tally.Answered();
                    run.TrackAnswered();
                    // The marketplace answered: an earlier "could not be refreshed" issue of the order is over.
                    await ResolveIssue(tenantId, $"order-lifecycle:{connectionId}:{externalOrderId}", cancellationToken);
                    // ISLEYICI-5: the owner sees an open order the marketplace no longer finds; its state is left as it
                    // is (a missing answer says nothing about the order). Hepsiburada keeps its own checks for this.
                    if (!isHepsiburada)
                        await RecordIssue(
                            tenantId,
                            OpenOrderMissingIssueKey(connectionId, externalOrderId),
                            "ORDER_NOT_FOUND_AT_MARKETPLACE",
                            "Açık sipariş pazaryerinde bulunamadı; durumu değiştirilmedi, sonraki taramalarda yeniden sorulacak.",
                            cancellationToken);
                    continue;
                }
                TrackResultFailure(result.Error);
                tally.Failed(result.Error);
                var error = result.Error!;
                await RecordIssue(
                    tenantId,
                    $"order-lifecycle:{connectionId}:{externalOrderId}",
                    error.Code,
                    $"Sipariş yaşam döngüsü yenilenemedi; sonraki otomatik taramada tekrar denenecek. {error.SafeMessage}",
                    cancellationToken);
                continue;
            }
            TrackReceived();
            tally.Answered();
            recoveredOrders.Add(HepsiburadaListedCancellations.WithHepsiburadaListedCancelTimes(result.Value!, hepsiburadaListedCancellations));
            await ResolveIssue(tenantId, $"order-lifecycle:{connectionId}:{externalOrderId}", cancellationToken);
            if (!isHepsiburada) await ResolveIssue(tenantId, OpenOrderMissingIssueKey(connectionId, externalOrderId), cancellationToken);
        }
        await FailWhenNothingRead(tally, cursor, startPosition, cancellationToken);
        if (recoveredOrders.Count > 0) await UpsertOrders(tenantId, connectionId, recoveredOrders, cancellationToken);
        if (run.StopsAtGateway(db, tenantId)) SyncCursorWrites.SetCursor(cursor, readUpTo);
        else if (isHepsiburada)
            await ReconcileHepsiburadaPackageStatuses(tenantId, connectionId, correlationId, cancellationToken);

        SyncCursorWrites.SetWatermark(cursor, timeProvider.GetUtcNow());
        cursor.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    // Trendyol open packages (not delivered, cancelled or returned). Those of the last month are
    // read through Order V2 fifty at a time, grouped by storefront and date window; older open
    // packages once a day, one order at a time from the stream around their last change. The
    // order stream already brings every status change, so this is the safety net.
    // The scan runs in slices (audit 2026-10-20 Q1): the "orders" lock it shares with webhook ingests,
    // new-order reads and effect verifications is held for one slice of about twenty seconds, not for the
    // whole scan (up to twenty minutes). Each chunk's results are written and its position saved before the
    // next one, so a timeout loses one chunk instead of everything read; between slices the job is requeued
    // (Continue) and the waiting order jobs of the connection run first. Slicing keeps the shared, versioned
    // order projection and its lock; a separate lock with version-free writes would need a second projection.
    internal const string TrendyolOpenScanCursorPrefix = "trendyol-open-v1:";
    internal const int TrendyolOpenScanRecentChunk = 250;
    internal const int TrendyolOpenScanOlderChunk = 25;

    // ISLEYICI-12 (16 Nov 2026): the position stays a text cursor ("trendyol-open-v1:{recent|older}:{after}") in the
    // sync cursor's OpaqueCursor, as live cursors hold it today: a typed column would need a migration and a reader for
    // both forms, and any other value already starts a new scan.
    internal sealed record TrendyolOpenScanPosition(bool Older, string? After);

    internal static string TrendyolOpenScanCursor(TrendyolOpenScanPosition position) =>
        $"{TrendyolOpenScanCursorPrefix}{(position.Older ? "older" : "recent")}:{position.After}";

    // A position saved by this scan, or the start of a new scan (any other cursor value, null included).
    internal static TrendyolOpenScanPosition ReadTrendyolOpenScanCursor(string? value)
    {
        if (value is null || !value.StartsWith(TrendyolOpenScanCursorPrefix, StringComparison.Ordinal)) return new(false, null);
        var rest = value[TrendyolOpenScanCursorPrefix.Length..];
        var separator = rest.IndexOf(':', StringComparison.Ordinal);
        if (separator < 0) return new(false, null);
        var phase = rest[..separator];
        var after = rest[(separator + 1)..];
        return phase switch
        {
            "older" => new(true, after.Length == 0 ? null : after),
            "recent" => new(false, after.Length == 0 ? null : after),
            _ => new(false, null)
        };
    }

    // The ids still to read in this phase, in a stable order, after the saved position.
    internal static IReadOnlyList<string> TrendyolOpenScanRemaining(IEnumerable<string> ids, string? after) =>
        [.. ids.Distinct(StringComparer.Ordinal).Where(id => after is null || string.CompareOrdinal(id, after) > 0).Order(StringComparer.Ordinal)];

    private TimeSpan TrendyolOpenScanSliceBudget() =>
        TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("MarketplaceSync:OrderLifecycle:TrendyolSliceSeconds", 20), 5, 300));

    private async Task<bool> SyncTrendyolOpenPackages(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var sliceStarted = Stopwatch.StartNew();
        var budget = TrendyolOpenScanSliceBudget();
        var cursor = await Cursor(tenantId, connectionId, "ORDER_LIFECYCLE", cancellationToken);
        var position = ReadTrendyolOpenScanCursor(cursor.OpaqueCursor);
        var open = await (from package in db.ShipmentPackages.AsNoTracking()
                          join order in db.Orders.AsNoTracking()
                              on new { package.TenantId, package.OrderId } equals new { order.TenantId, OrderId = order.Id }
                          where package.TenantId == tenantId && package.ConnectionId == connectionId
                              && package.Status != ShipmentPackageStatus.Delivered
                              && package.Status != ShipmentPackageStatus.Cancelled
                              && package.Status != ShipmentPackageStatus.Returned
                              && package.ExternalPackageId != ""
                          select new { package.ExternalPackageId, order.ExternalOrderId, order.OrderedAt, order.LastRemoteModifiedAt, order.StoreFrontCode })
            .ToListAsync(cancellationToken);
        var v2Cutoff = now - TrendyolLookupPolicy.V2History;
        var tally = new OpenOrderReadTally();

        // Saves the chunk's results and the position, then hands the lock back when the slice is used up.
        async Task CheckpointAsync(List<RemoteOrder> received, TrendyolOpenScanPosition next)
        {
            // A slice whose failure is the connection's (OpenOrderReadTally) keeps the stored position.
            await FailWhenNothingRead(tally, cursor, cursor.OpaqueCursor, cancellationToken);
            if (received.Count > 0) await UpsertOrders(tenantId, connectionId, received, cancellationToken);
            SyncCursorWrites.SetCursor(cursor, TrendyolOpenScanCursor(next));
            cursor.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            if (sliceStarted.Elapsed >= budget)
                throw new JobProcessingException(JobExecutionResult.Continue("Açık paket taraması kaldığı paketten birkaç saniye içinde devam edecek."));
        }

        // A "0" placeholder cannot be read by its package number: its order is read by order number in the daily pass
        // below, which brings the real package and closes the placeholder.
        if (!position.Older)
        {
            var recent = open.Where(package => package.OrderedAt >= v2Cutoff && !ShipmentPackageSupersession.IsPlaceholder(package.ExternalPackageId)).ToList();
            var byPackage = recent.GroupBy(package => package.ExternalPackageId, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            foreach (var chunk in TrendyolOpenScanRemaining(byPackage.Keys, position.After).Chunk(TrendyolOpenScanRecentChunk))
            {
                var received = new List<RemoteOrder>();
                foreach (var (packageIds, hint) in TrendyolLookupPolicy.PackageBatches(chunk.Select(id => byPackage[id]).Select(package => new TrendyolPackageRef(package.ExternalPackageId, package.OrderedAt, package.StoreFrontCode)), now))
                {
                    TrackRequest();
                    var batch = await orders.GetShipmentPackagesAsync(Context(tenantId, connectionId, correlationId, $"order-lifecycle-batch:{packageIds[0]}"), packageIds, hint, cancellationToken);
                    if (batch.IsSuccess)
                    {
                        foreach (var _ in batch.Value!) TrackReceived();
                        tally.Answered();
                        received.AddRange(batch.Value!);
                        await ResolveIssue(tenantId, $"order-lifecycle-batch:{connectionId}", cancellationToken);
                        continue;
                    }
                    if (batch.Error?.Class == AdapterErrorClass.RateLimit) { TrackResultFailure(batch.Error); throw JobProcessingException.FromAdapter(batch.Error); }
                    TrackResultFailure(batch.Error);
                    tally.Failed(batch.Error);
                    await RecordIssue(tenantId, $"order-lifecycle-batch:{connectionId}", batch.Error!.Code,
                        $"Açık Trendyol paketleri toplu okunamadı; sonraki taramada tekrar denenecek. {batch.Error.SafeMessage}", cancellationToken);
                }
                await CheckpointAsync(received, new(false, chunk[^1]));
            }
            position = new(true, null);
        }

        var olderCursor = await Cursor(tenantId, connectionId, "ORDER_LIFECYCLE_OLDER", cancellationToken);
        // The daily pass over older packages; one that is under way (a saved position) is finished first.
        if (position.After is not null || olderCursor.LastSuccessAt is not { } lastOlderRead || now - lastOlderRead >= TimeSpan.FromDays(1))
        {
            var older = open.Where(package => package.OrderedAt < v2Cutoff || ShipmentPackageSupersession.IsPlaceholder(package.ExternalPackageId))
                .GroupBy(package => package.ExternalOrderId, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            foreach (var chunk in TrendyolOpenScanRemaining(older.Keys, position.After).Chunk(TrendyolOpenScanOlderChunk))
            {
                var received = new List<RemoteOrder>();
                foreach (var order in chunk.Select(id => older[id]))
                {
                    TrackRequest();
                    var result = await orders.GetAsync(Context(tenantId, connectionId, correlationId, $"order-lifecycle:{order.ExternalOrderId}"), order.ExternalOrderId,
                        new OrderLookupHint(order.OrderedAt, order.LastRemoteModifiedAt, order.StoreFrontCode), cancellationToken);
                    if (result.IsSuccess)
                    {
                        TrackReceived();
                        tally.Answered();
                        received.Add(result.Value!);
                        await ResolveIssue(tenantId, $"order-lifecycle:{connectionId}:{order.ExternalOrderId}", cancellationToken);
                        continue;
                    }
                    if (result.Error?.Class == AdapterErrorClass.NotFound)
                    {
                        tally.Answered();
                        await ResolveIssue(tenantId, $"order-lifecycle:{connectionId}:{order.ExternalOrderId}", cancellationToken);
                        continue;
                    }
                    if (result.Error?.Class == AdapterErrorClass.RateLimit) { TrackResultFailure(result.Error); throw JobProcessingException.FromAdapter(result.Error); }
                    TrackResultFailure(result.Error);
                    tally.Failed(result.Error);
                    await RecordIssue(tenantId, $"order-lifecycle:{connectionId}:{order.ExternalOrderId}", result.Error!.Code,
                        $"Sipariş yaşam döngüsü yenilenemedi; sonraki otomatik taramada tekrar denenecek. {result.Error.SafeMessage}", cancellationToken);
                }
                await CheckpointAsync(received, new(true, chunk[^1]));
            }
            SyncCursorWrites.MarkSuccess(olderCursor, now);
            olderCursor.BumpVersion();
        }

        SyncCursorWrites.SetCursor(cursor, null);
        SyncCursorWrites.SetWatermark(cursor, now);
        cursor.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    internal async Task<bool> ReconcileTrendyolCargoInfo(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var cursor = await Cursor(tenantId, connectionId, "ORDER_CARGO_INFO", cancellationToken);
        var intervalSeconds = Math.Clamp(
            configuration.GetValue("MarketplaceSync:TrendyolCargoInfo:IntervalSeconds", (int)TimeSpan.FromMinutes(5).TotalSeconds),
            (int)TimeSpan.FromMinutes(1).TotalSeconds,
            (int)TimeSpan.FromDays(1).TotalSeconds);
        var interval = TimeSpan.FromSeconds(intervalSeconds);
        if (!OpenOrderLifecyclePolicy.ShouldRunTrendyolCargoInfoReconciliation(cursor.LastAttemptAt, now, interval)) return true;

        var batchSize = Math.Clamp(configuration.GetValue("MarketplaceSync:TrendyolCargoInfo:BatchSize", 1), 1, 25);
        var cutoff = OpenOrderLifecyclePolicy.TrendyolCargoInfoLookbackCutoff(now);
        var candidates =
            from package in db.ShipmentPackages.AsNoTracking()
            join order in db.Orders.AsNoTracking()
                on new { package.TenantId, package.OrderId } equals new { order.TenantId, OrderId = order.Id }
            where package.TenantId == tenantId
                && package.ConnectionId == connectionId
                && package.Status == ShipmentPackageStatus.Delivered
                && package.StatusOccurredAt >= cutoff
                && package.ExternalPackageId != ""
                && (package.CargoProviderExternalId == null || package.CargoProviderExternalId == ""
                    || package.CargoTrackingNumber == null || package.CargoTrackingNumber == "")
            select new { package.Id, package.ExternalPackageId, order.OrderNumber, package.StatusOccurredAt };
        var distinctCandidates = candidates.Distinct();
        var candidateCount = await distinctCandidates.CountAsync(cancellationToken);
        await TrendyolPackageReadIssues.CloseLeftCargoChecksAsync(db, tenantId, connectionId, now,
            distinctCandidates.Select(candidate => candidate.ExternalPackageId), cancellationToken);
        var selectedCandidates = new List<(Guid PackageId, string ExternalPackageId, string OrderNumber, DateTimeOffset PackageStatusOccurredAt)>();
        var nextOffset = 0;
        if (candidateCount > 0)
        {
            var offset = int.TryParse(cursor.OpaqueCursor, NumberStyles.None, CultureInfo.InvariantCulture, out var savedOffset)
                ? Math.Max(0, savedOffset) % candidateCount
                : 0;
            var takeCount = Math.Min(batchSize, candidateCount);
            var afterCount = Math.Min(takeCount, candidateCount - offset);
            var orderedCandidates = distinctCandidates.OrderBy(candidate => candidate.ExternalPackageId);
            var afterCandidates = await orderedCandidates
                .Skip(offset)
                .Take(afterCount)
                .Select(candidate => new { candidate.Id, candidate.ExternalPackageId, candidate.OrderNumber, candidate.StatusOccurredAt })
                .ToListAsync(cancellationToken);
            selectedCandidates.AddRange(afterCandidates.Select(candidate => (candidate.Id, candidate.ExternalPackageId, candidate.OrderNumber, candidate.StatusOccurredAt)));
            if (selectedCandidates.Count < takeCount)
            {
                var wrappedCandidates = await orderedCandidates
                    .Take(takeCount - selectedCandidates.Count)
                    .Select(candidate => new { candidate.Id, candidate.ExternalPackageId, candidate.OrderNumber, candidate.StatusOccurredAt })
                    .ToListAsync(cancellationToken);
                selectedCandidates.AddRange(wrappedCandidates.Select(candidate => (candidate.Id, candidate.ExternalPackageId, candidate.OrderNumber, candidate.StatusOccurredAt)));
            }
            nextOffset = (offset + selectedCandidates.Count) % candidateCount;
        }

        var refreshedPackageCount = 0;
        foreach (var candidate in selectedCandidates)
        {
            TrackRequest();
            var result = await orders.GetShipmentPackageAsync(
                Context(tenantId, connectionId, correlationId, $"trendyol-cargo-info:{candidate.ExternalPackageId}"),
                candidate.ExternalPackageId,
                new PackageLookup(candidate.PackageStatusOccurredAt, await OrderHint(tenantId, connectionId, candidate.OrderNumber, cancellationToken)),
                cancellationToken);
            if (!result.IsSuccess)
            {
                if (result.Error?.Class == AdapterErrorClass.NotFound || result.Error?.HttpStatus == 404)
                {
                    // Trendyol no longer shows it, or it left the dates that can be read: no later read can close its issue.
                    await issues.ResolveAsync(tenantId, TrendyolPackageReadIssues.CargoCheckKey(connectionId, candidate.ExternalPackageId), now, cancellationToken);
                    continue;
                }
                TrackResultFailure(result.Error);
                await RecordIssue(
                    tenantId,
                    $"trendyol-cargo-info:{connectionId}:{candidate.ExternalPackageId}",
                    result.Error!.Code,
                    $"Trendyol kargo bilgileri yenilenemedi; sonraki takipte tekrar denenecek. {result.Error.SafeMessage}",
                    cancellationToken);
                continue;
            }

            TrackReceived();
            var remotePackage = result.Value!;
            if (!string.Equals(remotePackage.ExternalOrderId.Trim(), candidate.OrderNumber.Trim(), StringComparison.OrdinalIgnoreCase)
                || !string.Equals(remotePackage.Package.ExternalPackageId.Trim(), candidate.ExternalPackageId.Trim(), StringComparison.Ordinal))
            {
                await RecordIssue(
                    tenantId,
                    $"trendyol-cargo-info-owner:{connectionId}:{candidate.ExternalPackageId}",
                    "TRENDYOL_CARGO_INFO_ORDER_MISMATCH",
                    "Trendyol kargo yanıtı yerel sipariş numarasıyla eşleşmedi; paket bilgileri güncellenmedi.",
                    cancellationToken);
                continue;
            }
            await ResolveIssue(tenantId, $"trendyol-cargo-info:{connectionId}:{candidate.ExternalPackageId}", cancellationToken);
            await ResolveIssue(tenantId, $"trendyol-cargo-info-owner:{connectionId}:{candidate.ExternalPackageId}", cancellationToken);
            if (string.IsNullOrWhiteSpace(remotePackage.Package.CargoProviderExternalId)
                && string.IsNullOrWhiteSpace(remotePackage.Package.CargoTrackingNumber))
                continue;

            var localPackage = await db.ShipmentPackages.SingleAsync(
                package => package.TenantId == tenantId && package.ConnectionId == connectionId && package.Id == candidate.PackageId,
                cancellationToken);
            var changed = false;
            if (!string.IsNullOrWhiteSpace(remotePackage.Package.CargoProviderExternalId))
            {
                var provider = remotePackage.Package.CargoProviderExternalId.Trim();
                if (!string.Equals(localPackage.CargoProviderExternalId, provider, StringComparison.Ordinal))
                {
                    localPackage.CargoProviderExternalId = provider;
                    changed = true;
                }
            }
            if (!string.IsNullOrWhiteSpace(remotePackage.Package.CargoTrackingNumber))
            {
                var trackingNumber = remotePackage.Package.CargoTrackingNumber.Trim();
                if (!string.Equals(localPackage.CargoTrackingNumber, trackingNumber, StringComparison.Ordinal))
                {
                    localPackage.CargoTrackingNumber = trackingNumber;
                    changed = true;
                }
            }
            if (!changed) continue;
            localPackage.UpdatedAt = now;
            localPackage.BumpVersion();
            refreshedPackageCount++;
        }

        if (refreshedPackageCount > 0) await db.SaveChangesAsync(cancellationToken);
        cursor.LastAttemptAt = now;
        SyncCursorWrites.MarkSuccess(cursor, now);
        SyncCursorWrites.SetCursor(cursor, candidateCount > 0 ? nextOffset.ToString(CultureInfo.InvariantCulture) : null);
        cursor.LastError = null;
        cursor.LastErrorAt = null;
        cursor.ConsecutiveFailureCount = 0;
        cursor.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    private async Task ReconcileHepsiburadaPackageStatuses(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken)
    {
        var cursor = await Cursor(tenantId, connectionId, HepsiburadaPackageStatusReconciliationPolicy.CursorResourceType, cancellationToken);
        var now = timeProvider.GetUtcNow();
        if (HepsiburadaPackageReconcileDue(cursor, now) == HepsiburadaReconcileFlow.Stop)
            return;

        var packageBatch = await HepsiburadaPackageReconcileBatch(tenantId, connectionId, cursor, now, cancellationToken);

        if (packageBatch.Count == 0)
        {
            SyncCursorWrites.SetCursor(cursor, null);
            SyncCursorWrites.MarkSuccess(cursor, now);
            cursor.LastError = null;
            cursor.LastErrorAt = null;
            cursor.ConsecutiveFailureCount = 0;
            cursor.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            return;
        }

        // One order Hepsiburada keeps answering with an error is passed over with its own issue, so the packages after it are
        // still checked. The connection's own failure, or a batch of orders none of which could be read, stops the pass as
        // before: the position stays and the next run asks for the same packages again.
        var answered = false;
        var failures = new List<(string ExternalOrderId, AdapterError Error)>();
        foreach (var orderGroup in packageBatch.GroupBy(package => package.ExternalOrderId, StringComparer.Ordinal))
        {
            var (read, failure) = await ReconcileHepsiburadaOrderPackages(tenantId, connectionId, correlationId, orderGroup, now, cancellationToken);
            answered |= read;
            if (failure is not null) failures.Add((orderGroup.Key, failure));
        }
        if (!answered && failures.Count > 1) throw JobProcessingException.FromAdapter(failures[0].Error);
        foreach (var (externalOrderId, error) in failures)
            await RecordIssue(tenantId, $"hepsiburada-package-reconcile:{connectionId}:{externalOrderId}", error.Code,
                $"Hepsiburada siparişinin paket durumu yenilenemedi; sıradaki siparişlere geçildi, bu sipariş sonraki denetimde yeniden sorulacak. {error.SafeMessage}", cancellationToken);

        SyncCursorWrites.SetCursor(cursor, OrderReconcileCursors.HepsiburadaPackageReconcileCursor(packageBatch[^1].Id));
        cursor.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
    }

    // Whether a stage of the reconcile goes on (Continue) or ends its part of the flow here (Stop): the whole pass for the
    // interval check, one package for the package stage.
    private enum HepsiburadaReconcileFlow { Continue, Stop }

    // A package of the pass with the order it belongs to.
    private sealed record HepsiburadaReconcilePackage(Guid Id, string ExternalPackageId, ShipmentPackageStatus Status, DateTimeOffset StatusOccurredAt, string ExternalOrderId, string OrderNumber);

    private HepsiburadaReconcileFlow HepsiburadaPackageReconcileDue(SyncCursor cursor, DateTimeOffset now)
    {
        var hasContinuation = !string.IsNullOrWhiteSpace(cursor.OpaqueCursor);
        var intervalSeconds = Math.Clamp(
            configuration.GetValue("MarketplaceSync:HepsiburadaPackageStatusReconciliation:IntervalSeconds", (int)HepsiburadaPackageStatusReconciliationPolicy.DefaultInterval.TotalSeconds),
            (int)TimeSpan.FromHours(1).TotalSeconds,
            (int)TimeSpan.FromDays(7).TotalSeconds);
        if (!HepsiburadaPackageStatusReconciliationPolicy.ShouldRun(cursor.LastSuccessAt, hasContinuation, now, TimeSpan.FromSeconds(intervalSeconds)))
            return HepsiburadaReconcileFlow.Stop;
        return HepsiburadaReconcileFlow.Continue;
    }

    private async Task<List<HepsiburadaReconcilePackage>> HepsiburadaPackageReconcileBatch(Guid tenantId, Guid connectionId, SyncCursor cursor, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var batchSize = Math.Clamp(
            configuration.GetValue("MarketplaceSync:HepsiburadaPackageStatusReconciliation:BatchSize", HepsiburadaPackageStatusReconciliationPolicy.DefaultBatchSize),
            1,
            HepsiburadaPackageStatusReconciliationPolicy.MaximumBatchSize);
        var packageStatusCutoff = OpenOrderLifecyclePolicy.HepsiburadaPackageStatusHistoryCutoff(now);
        // Keyset paging (scan 2 Dec 2026, SF-9): packages that close or pass the one-month limit during a pass leave the
        // set, and an offset then skipped the packages that slid forward. The cursor keeps the last package id read; an
        // older numeric offset starts the pass again from the first package.
        var reconcilePackages = db.ShipmentPackages.AsNoTracking();
        if (OrderReconcileCursors.HepsiburadaPackageReconcileAfter(cursor.OpaqueCursor) is { } afterPackageId)
            reconcilePackages = reconcilePackages.Where(package => package.Id.CompareTo(afterPackageId) > 0);
        var packageBatch = await (from package in reconcilePackages
                                  join order in db.Orders.AsNoTracking()
                                      on new { package.TenantId, package.OrderId } equals new { order.TenantId, OrderId = order.Id }
                                  where package.TenantId == tenantId
                                      && package.ConnectionId == connectionId
                                      && package.ExternalPackageId != ""
                                      && !package.ExternalPackageId.StartsWith("order:")
                                      && (package.StatusOccurredAt >= packageStatusCutoff
                                          || package.Status != ShipmentPackageStatus.Delivered
                                              && package.Status != ShipmentPackageStatus.Cancelled
                                              && package.Status != ShipmentPackageStatus.Returned)
                                  orderby package.Id
                                  select new HepsiburadaReconcilePackage(
                                      package.Id,
                                      package.ExternalPackageId,
                                      package.Status,
                                      package.StatusOccurredAt,
                                      order.ExternalOrderId,
                                      order.OrderNumber))
            .Take(batchSize)
            .ToListAsync(cancellationToken);
        return packageBatch;
    }

    // One order of the pass: its detail is read once, each of its packages is observed, and the observed ones are stored.
    // Read: Hepsiburada answered for the order. Failure: the order's own error that left it, or a package of it, unread; the
    // connection's failure (OpenOrderReadTally.IsConnectionLevel) ends the pass here.
    private async Task<(bool Read, AdapterError? Failure)> ReconcileHepsiburadaOrderPackages(Guid tenantId, Guid connectionId, string correlationId,
        IGrouping<string, HepsiburadaReconcilePackage> orderGroup, DateTimeOffset now, CancellationToken cancellationToken)
    {
        TrackRequest();
        var orderResult = await orders.GetAsync(
            Context(tenantId, connectionId, correlationId, $"hepsiburada-package-reconcile:{orderGroup.Key}"),
            orderGroup.Key,
            cancellationToken);
        if (!orderResult.IsSuccess)
        {
            if (orderResult.Error?.Class == AdapterErrorClass.NotFound || orderResult.Error?.HttpStatus == 404)
            {
                await RecordIssue(tenantId,
                    $"hepsiburada-package-reconcile:{connectionId}:{orderGroup.Key}",
                    "HEPSIBURADA_PACKAGE_RECONCILIATION_ORDER_NOT_FOUND",
                    "Paket durumu yenilenirken Hepsiburada sipariş detayı bulunamadı; sonraki taramada yeniden denenecek.",
                    cancellationToken);
                return (true, null);
            }
            TrackResultFailure(orderResult.Error);
            if (OpenOrderReadTally.IsConnectionLevel(orderResult.Error!)) throw JobProcessingException.FromAdapter(orderResult.Error!);
            return (false, orderResult.Error);
        }

        TrackReceived();
        var remoteOrder = orderResult.Value!;
        var expectedOrderNumber = orderGroup.First().OrderNumber;
        if (!string.IsNullOrWhiteSpace(remoteOrder.OrderNumber)
            && !string.Equals(remoteOrder.OrderNumber.Trim(), expectedOrderNumber.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            await RecordIssue(tenantId,
                $"hepsiburada-package-reconcile-order-mismatch:{connectionId}:{orderGroup.Key}",
                "HEPSIBURADA_PACKAGE_RECONCILIATION_ORDER_MISMATCH",
                "Hepsiburada sipariş detayı yerel sipariş numarasıyla eşleşmedi; durum güncellenmedi.",
                cancellationToken);
            return (true, null);
        }
        await ResolveIssue(tenantId,
            $"hepsiburada-package-reconcile-order-mismatch:{connectionId}:{orderGroup.Key}",
            cancellationToken);

        var observations = new List<RemotePackage>();
        AdapterError? failure = null;
        var answered = false;
        foreach (var localPackage in orderGroup)
        {
            var observed = await ObserveHepsiburadaPackage(tenantId, connectionId, correlationId, remoteOrder, localPackage, expectedOrderNumber, now, cancellationToken);
            if (observed.Failure is not null) { failure ??= observed.Failure; continue; }
            answered = true;
            if (observed.Flow == HepsiburadaReconcileFlow.Stop) continue;
            observations.Add(observed.Observation);
        }

        if (failure is null) await ResolveIssue(tenantId, $"hepsiburada-package-reconcile:{connectionId}:{orderGroup.Key}", cancellationToken);
        if (observations.Count > 0)
            await UpsertOrder(tenantId, connectionId, remoteOrder with { Packages = observations }, cancellationToken);
        return (answered, failure);
    }

    // One package's status as Hepsiburada answers it now: from the order detail, else from package tracking. Stop leaves the
    // package as the panel holds it (not found, of another order, a status not named or not known, or a tracking read that
    // failed for this package alone: Failure).
    private async Task<(HepsiburadaReconcileFlow Flow, RemotePackage Observation, AdapterError? Failure)> ObserveHepsiburadaPackage(Guid tenantId, Guid connectionId, string correlationId, RemoteOrder remoteOrder,
        HepsiburadaReconcilePackage localPackage, string expectedOrderNumber, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var remotePackage = remoteOrder.Packages.FirstOrDefault(package =>
            string.Equals(package.ExternalPackageId, localPackage.ExternalPackageId, StringComparison.Ordinal));
        var remoteStatus = remotePackage is null
            ? ShipmentPackageStatus.ManualReview
            : HepsiburadaShipmentPackageStatusPolicy.FromRemote(remotePackage.RawStatus);
        string? rawStatus = remotePackage?.RawStatus;
        string? cargoCompany = remotePackage?.CargoProviderExternalId;
        string? trackingCode = remotePackage?.CargoTrackingNumber;
        string? cargoBarcode = remotePackage?.CargoBarcode;
        var occurredAt = remotePackage?.OccurredAt ?? now;

        // The order detail already read each of its packages' tracking info; a package is asked for on its
        // own only when the detail does not list it.
        if (remotePackage is null)
        {
            TrackRequest();
            var tracking = await orderPackages.GetPackageTrackingInfoAsync(
                Context(tenantId, connectionId, correlationId, $"hepsiburada-package-reconcile:{localPackage.ExternalPackageId}"),
                localPackage.ExternalPackageId,
                cancellationToken);
            if (!tracking.IsSuccess)
            {
                if (tracking.Error?.Class == AdapterErrorClass.NotFound || tracking.Error?.HttpStatus == 404)
                {
                    await RecordIssue(tenantId,
                        $"hepsiburada-package-reconcile:{connectionId}:{localPackage.ExternalPackageId}",
                        "HEPSIBURADA_PACKAGE_RECONCILIATION_PACKAGE_NOT_FOUND",
                        "Hepsiburada paket takip detayı bulunamadı; mevcut panel kaydı korundu.",
                        cancellationToken);
                    return (HepsiburadaReconcileFlow.Stop, null!, null);
                }
                TrackResultFailure(tracking.Error);
                if (OpenOrderReadTally.IsConnectionLevel(tracking.Error!)) throw JobProcessingException.FromAdapter(tracking.Error!);
                return (HepsiburadaReconcileFlow.Stop, null!, tracking.Error);
            }
            TrackReceived();
            if (!string.IsNullOrWhiteSpace(tracking.Value!.OrderNumber)
                && !string.Equals(tracking.Value.OrderNumber.Trim(), expectedOrderNumber.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                await RecordIssue(tenantId,
                    $"hepsiburada-package-reconcile-owner:{connectionId}:{localPackage.ExternalPackageId}",
                    "HEPSIBURADA_PACKAGE_RECONCILIATION_ORDER_MISMATCH",
                    "Hepsiburada paket takip yanıtı yerel sipariş numarasıyla eşleşmedi; durum güncellenmedi.",
                    cancellationToken);
                return (HepsiburadaReconcileFlow.Stop, null!, null);
            }

            rawStatus = tracking.Value.Status;
            cargoCompany = tracking.Value.CargoCompany;
            trackingCode = tracking.Value.TrackingInfoCode;
            cargoBarcode = tracking.Value.Barcode;
            occurredAt = now;
            remoteStatus = string.IsNullOrWhiteSpace(rawStatus)
                ? ShipmentPackageStatus.ManualReview
                : HepsiburadaShipmentPackageStatusPolicy.FromRemote(rawStatus);
        }

        if (remoteStatus == ShipmentPackageStatus.ManualReview || string.IsNullOrWhiteSpace(rawStatus))
        {
            await RecordIssue(tenantId,
                $"hepsiburada-package-reconcile-status:{connectionId}:{localPackage.ExternalPackageId}",
                "HEPSIBURADA_PACKAGE_RECONCILIATION_STATUS_UNSUPPORTED",
                "Hepsiburada paket yanıtındaki durum tanınmadı; mevcut panel durumu korundu.",
                cancellationToken);
            return (HepsiburadaReconcileFlow.Stop, null!, null);
        }

        await ResolveIssue(tenantId,
            $"hepsiburada-package-reconcile:{connectionId}:{localPackage.ExternalPackageId}",
            cancellationToken);
        await ResolveIssue(tenantId,
            $"hepsiburada-package-reconcile-owner:{connectionId}:{localPackage.ExternalPackageId}",
            cancellationToken);
        await ResolveIssue(tenantId,
            $"hepsiburada-package-reconcile-status:{connectionId}:{localPackage.ExternalPackageId}",
            cancellationToken);

        // The package tracking read returns its current state but not
        // the original delivery-event date. Reuse the existing event
        // time when the state is already in sync; timestamp a changed
        // state as observed now instead of inventing a historical date.
        occurredAt = HepsiburadaPackageStatusReconciliationPolicy.StatusTimestamp(
            localPackage.Status,
            remoteStatus,
            localPackage.StatusOccurredAt,
            remotePackage?.OccurredAt,
            now);

        return (HepsiburadaReconcileFlow.Continue, new RemotePackage(
            localPackage.ExternalPackageId,
            remotePackage?.OriginExternalPackageId,
            rawStatus,
            occurredAt,
            cargoCompany,
            trackingCode,
            [],
            remotePackage?.GrossAmount ?? 0,
            remotePackage?.DiscountAmount ?? 0,
            remotePackage?.NetAmount ?? 0,
            remotePackage?.Invoice,
            remotePackage?.CreatedBy,
            IsStatusObservation: true,
            CargoBarcode: cargoBarcode), null);
    }
}
