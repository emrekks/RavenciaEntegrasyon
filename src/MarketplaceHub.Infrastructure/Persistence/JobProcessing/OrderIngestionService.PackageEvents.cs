using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The package steps of UpsertOrderCore (moved from OrderIngestionService.OrderIngestion.cs on 21 Dec 2026, unchanged): one
// package of an order read is refreshed, its status event applied, refused or recognised as already applied, its cargo
// details merged, its unreadable lines tracked and its quantity refusals resolved.
internal sealed partial class OrderIngestionService
{
    // One package of the read, once UpsertPackage has worked out its status, its event and its safe allocations.
    private sealed class PackageRead
    {
        public required RemotePackage Remote { get; init; }
        public required ShipmentPackageStatus Target { get; init; }
        public required string EventId { get; init; }
        public required ShipmentPackage? Package { get; init; }
        public required DateTimeOffset StatusAt { get; init; }
        public required bool LegacyTrendyolHoldCorrection { get; init; }
        public required IReadOnlyDictionary<string, NormalizedPackageAllocation> SafeAllocations { get; init; }
        public required RemotePackage Observation { get; init; }
    }

    // One package of the read: its stored row refreshed or created, its status event applied, refused or recognised as
    // already applied, and its line allocations stored.
    private async Task UpsertPackage(OrderUpsert upsert, RemotePackage remotePackage, CancellationToken cancellationToken)
    {
        var read = await ReadPackage(upsert, remotePackage, cancellationToken);
        if (read is null) return;
        if (await RefreshPackageFacts(upsert, read, cancellationToken)) return;
        if (ApplyRecordedPackageEvent(upsert, read)) return;
        if (await SkipRefusedOrEchoedPackageEvent(upsert, read, cancellationToken)) return;
        await ApplyPackageEvent(upsert, read, cancellationToken);
    }

    // The package's target status, event, status time and safe allocations; null when the package is left alone (unpacked
    // by the panel, a split parent not stored, quantities that break the order's lines).
    private async Task<PackageRead?> ReadPackage(OrderUpsert upsert, RemotePackage remotePackage, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId, remote, now, isNewOrder) = (upsert.TenantId, upsert.ConnectionId, upsert.Remote, upsert.Now, upsert.IsNewOrder);
        var (isTrendyol, isShopify, isHepsiburada, usesTrendyolPackageStatuses) = (upsert.IsTrendyol, upsert.IsShopify, upsert.IsHepsiburada, upsert.UsesTrendyolPackageStatuses);
        var (lines, packagesByExternalId, allocationsByKey, externalLineIdsById, splitParentIds) = (upsert.Lines, upsert.PackagesByExternalId, upsert.AllocationsByKey, upsert.ExternalLineIdsById, upsert.SplitParentIds);
        var target = usesTrendyolPackageStatuses ? TrendyolShipmentPackageStatusPolicy.FromRemote(remotePackage.RawStatus) : isShopify
            ? ShopifyShipmentPackageStatusPolicy.FromRemote(remotePackage.RawStatus) : isHepsiburada
            ? HepsiburadaShipmentPackageStatusPolicy.FromRemote(remotePackage.RawStatus)
            : ShipmentPackageStatusPolicy.FromRemote(remotePackage.RawStatus);
        var eventId = PackageIngestionSafety.EventId(remotePackage.ExternalPackageId, remotePackage.OccurredAt);
        var orderedQuantities = lines.ToDictionary(x => x.Key, x => x.Value.OrderedQuantity, StringComparer.Ordinal);
        var package = packagesByExternalId.GetValueOrDefault(remotePackage.ExternalPackageId);
        // The time a status is ordered by and stored with. Without a status time from the marketplace (PTT AVM),
        // OccurredAt only names the event; the package keeps the time the status was first seen (audit S4).
        var statusAt = PackageIngestionSafety.StatusTime(remotePackage, package?.StatusOccurredAt, now);
        // A package the panel unpacked is history; a late read of it does not bring it back.
        if (package is not null && ShipmentPackageSupersession.IsLocallyUnpacked(package.RawStatus)) return null;
        // Trendyol's package read closing an undelivered (claim-built) package as returned is applied although its
        // modification time is older than the claim time the package holds; the return is dated no earlier than the
        // status it ends, so the history stays in order.
        if (isTrendyol && package is not null && statusAt < package.StatusOccurredAt
            && PackageIngestionSafety.ClosesReturnRegardlessOfTime(package.Status, target, remotePackage.IsStatusObservation))
            statusAt = package.StatusOccurredAt;
        var legacyTrendyolHoldCorrection = isTrendyol
            && package is not null
            && package.Status == ShipmentPackageStatus.OnHold
            && TrendyolShipmentPackageStatusPolicy.HasSameNormalizedStatus(package.RawStatus, remotePackage.RawStatus)
            && target != ShipmentPackageStatus.OnHold
            && TrendyolShipmentPackageStatusPolicy.IsLegacyOnHoldProjection(remotePackage.RawStatus);
        // A Trendyol split parent (UnPacked) carries no quantities of its own: its lines live on in the child
        // packages, and its listed lines can exceed what the order still holds. Its lines are not checked or
        // allocated (the line projection skips split parents too), and a refusal it caused before is resolved.
        var isUnpackedParent = (usesTrendyolPackageStatuses || isHepsiburada) && ShipmentPackageSupersession.IsSplitParentRawStatus(remotePackage.RawStatus);
        var isSplitParent = isUnpackedParent || splitParentIds.Contains(remotePackage.ExternalPackageId);
        if (isSplitParent) await ResolvePackageQuantityIssues(tenantId, connectionId, remotePackage.ExternalPackageId, cancellationToken);
        // A parent known only by its children (O8), not stored: nothing of it is the order's any more; it is not opened.
        if (isSplitParent && !isUnpackedParent && package is null) return null;
        var packageAllocations = isSplitParent ? [] : remotePackage.Allocations;
        if (!isSplitParent && remotePackage.IsStatusObservation && packageAllocations.Count == 0 && package is not null)
        {
            packageAllocations = allocationsByKey.Values
                .Where(allocation => allocation.PackageId == package.Id && externalLineIdsById.ContainsKey(allocation.OrderLineId))
                .GroupBy(allocation => allocation.OrderLineId)
                .Select(group => group.OrderByDescending(allocation => allocation.SourceEventId, StringComparer.Ordinal).First())
                .Select(allocation =>
                {
                    var activeQuantity = allocation.AllocatedQuantity;
                    var shippedQuantity = target is ShipmentPackageStatus.Shipped or ShipmentPackageStatus.Delivered or ShipmentPackageStatus.Undelivered
                        ? activeQuantity
                        : allocation.ShippedQuantity;
                    var deliveredQuantity = target == ShipmentPackageStatus.Delivered ? activeQuantity : allocation.DeliveredQuantity;
                    return new RemotePackageAllocation(externalLineIdsById[allocation.OrderLineId], activeQuantity, allocation.CancelledQuantity, shippedQuantity, deliveredQuantity, allocation.ReturnedQuantity);
                })
                .ToArray();
        }
        IReadOnlyDictionary<string, NormalizedPackageAllocation> safeAllocations = new Dictionary<string, NormalizedPackageAllocation>(StringComparer.Ordinal);
        if (!isSplitParent && (packageAllocations.Count > 0 || !remotePackage.IsStatusObservation))
        {
            if (!PackageIngestionSafety.TryNormalizeAll(orderedQuantities, packageAllocations, target, out safeAllocations))
            {
                if (isTrendyol || isNewOrder) run.RereadOrderIds.Add(remote.ExternalOrderId);
                await RecordIssue(tenantId, $"package-quantity:{connectionId}:{eventId}", "PACKAGE_QUANTITY_INVARIANT_REJECTED", "Paket miktarları sipariş satırı bütünlüğünü sağlamadı; olayın hiçbir parçası uygulanmadı.", cancellationToken);
                return null;
            }
        }
        var packageObservation = remotePackage with { Allocations = packageAllocations };
        return new PackageRead
        {
            Remote = remotePackage,
            Target = target,
            EventId = eventId,
            Package = package,
            StatusAt = statusAt,
            LegacyTrendyolHoldCorrection = legacyTrendyolHoldCorrection,
            SafeAllocations = safeAllocations,
            Observation = packageObservation
        };
    }

    // What every fresh detailed read refreshes on a stored package whatever its status event (amounts, unreadable lines,
    // invoice state); true when a package in manual review is repaired by the status it already holds (nothing else is done).
    private async Task<bool> RefreshPackageFacts(OrderUpsert upsert, PackageRead read, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId, order, now, orderIsFresh, lines, allocationsByKey) = (upsert.TenantId, upsert.ConnectionId, upsert.Order!, upsert.Now, upsert.OrderIsFresh, upsert.Lines, upsert.AllocationsByKey);
        var (platformCode, isTrendyol, usesTrendyolPackageStatuses) = (upsert.PlatformCode, upsert.IsTrendyol, upsert.UsesTrendyolPackageStatuses);
        var (remotePackage, target, eventId, package, safeAllocations, packageObservation) = (read.Remote, read.Target, read.EventId, read.Package, read.SafeAllocations, read.Observation);
        // The amounts are not a status: a fresh detailed read refreshes them also when its status event is
        // already recorded or refused, so the order totals below are rebuilt from what the marketplace says now.
        if (package is not null && usesTrendyolPackageStatuses && orderIsFresh && PackageAmountPolicy.Apply(package, remotePackage))
        {
            package.UpdatedAt = now;
            if (db.Entry(package).State != EntityState.Added) package.BumpVersion();
            run.UpdatedCount++;
        }
        // Like the amounts, the package's unreadable lines follow every fresh detailed read, whatever its status event.
        if (package is not null && orderIsFresh && await ApplyUnreadableLines(tenantId, connectionId, platformCode, order.OrderNumber, package, remotePackage.UnreadableLineCount, cancellationToken))
        {
            package.UpdatedAt = now;
            if (db.Entry(package).State != EntityState.Added) package.BumpVersion();
            run.UpdatedCount++;
        }
        if (package is not null) await MergeMarketplaceInvoiceState(package, remotePackage, cancellationToken, isTrendyol ? "stream" : null, orderReadUnsaved: true);
        if (package is not null && package.Status == ShipmentPackageStatus.ManualReview && package.RawStatus == remotePackage.RawStatus
            && target != ShipmentPackageStatus.ManualReview)
        {
            package.Status = target; package.UpdatedAt = now; package.BumpVersion();
            ApplyReadLineQuantities(tenantId, package, remotePackage, packageObservation.Allocations, safeAllocations, lines, allocationsByKey,
                eventId);
            return true;
        }
        return false;
    }

    // A package event the panel has already applied (or a status observation that left the status as it was): only what
    // it may still change is taken (a forward status, cargo details, line quantities, missing allocations). True when so.
    private bool ApplyRecordedPackageEvent(OrderUpsert upsert, PackageRead read)
    {
        var (tenantId, now, platformCode, isHepsiburada) = (upsert.TenantId, upsert.Now, upsert.PlatformCode, upsert.IsHepsiburada);
        var (lines, allocationsByKey, knownEventIds, repairedFromReview) = (upsert.Lines, upsert.AllocationsByKey, upsert.KnownEventIds, upsert.RepairedFromReview);
        var (remotePackage, target, eventId, package) = (read.Remote, read.Target, read.EventId, read.Package);
        var (statusAt, legacyTrendyolHoldCorrection, safeAllocations, packageObservation) = (read.StatusAt, read.LegacyTrendyolHoldCorrection, read.SafeAllocations, read.Observation);
        // An observation that left the status unchanged writes no history row (below); its replay is still
        // known as applied by the line allocations it stored under the same event id.
        var eventAlreadyRecorded = knownEventIds.Contains(eventId)
            || package is not null && package.Status == target && string.Equals(package.RawStatus, remotePackage.RawStatus, StringComparison.Ordinal)
                && allocationsByKey.Values.Any(allocation => allocation.PackageId == package.Id && allocation.SourceEventId == eventId);
        if (!eventAlreadyRecorded) return false;
        // Shopify can enrich the same fulfillment event later with
        // delivery information while keeping its original createdAt.
        // Treat that as an idempotent status enrichment, not as a
        // reason to discard the authoritative forward transition.
        var statusChanged = package is not null
            && (legacyTrendyolHoldCorrection || (isHepsiburada
                ? HepsiburadaPackageStatusReconciliationPolicy.ShouldAcceptStatusObservation(
                    package.Status,
                    package.StatusOccurredAt,
                    target,
                    statusAt,
                    remotePackage.IsStatusObservation)
                : PackageIngestionSafety.ShouldAccept(package.Status, package.StatusOccurredAt, target, statusAt, remotePackage.RawStatus)))
            && package.Status != target;
        var packageMetadataChanged = package is not null
            && ((!string.IsNullOrWhiteSpace(remotePackage.CargoProviderExternalId) && package.CargoProviderExternalId != remotePackage.CargoProviderExternalId)
                || (!string.IsNullOrWhiteSpace(remotePackage.CargoTrackingNumber) && package.CargoTrackingNumber != remotePackage.CargoTrackingNumber)
                || (!string.IsNullOrWhiteSpace(remotePackage.CargoBarcode) && package.CargoBarcode != remotePackage.CargoBarcode.Trim()));
        if (statusChanged && package is not null)
        {
            package.Status = target;
            package.RawStatus = remotePackage.RawStatus;
            package.StatusOccurredAt = statusAt;
            PackageAmountPolicy.Apply(package, remotePackage);

            foreach (var remoteAllocation in packageObservation.Allocations)
            {
                if (!lines.TryGetValue(remoteAllocation.ExternalLineId, out var line)
                    || !safeAllocations.TryGetValue(remoteAllocation.ExternalLineId, out var safe)) continue;
                UpsertLineAllocation(tenantId, package.Id, line.Id, eventId, safe.ActiveAllocatedQuantity, safe.CancelledQuantity, safe.ShippedQuantity, safe.DeliveredQuantity, safe.ReturnedQuantity, allocationsByKey);
            }
        }
        // PTT AVM sends no status time, so its package event is named by the package status alone; Pazarama's is its
        // items' latest history entry, and an item can change status with no new entry (live 674000001: status 7 with
        // the history ending at 11). A line cancelled or returned while the package keeps its status (another line
        // still waits or stays delivered) then arrives under the event already recorded. Its lines' quantities
        // follow the read, or the cancelled line kept its stock and the returned one read as kept.
        if (package is not null && !statusChanged && (remotePackage.StatusTimeUnknown || platformCode == PlatformCodes.Pazarama || repairedFromReview.Contains(package.Id)) && !remotePackage.IsStatusObservation
            && package.Status == target && string.Equals(package.RawStatus, remotePackage.RawStatus, StringComparison.Ordinal))
            ApplyReadLineQuantities(tenantId, package, remotePackage, packageObservation.Allocations, safeAllocations, lines, allocationsByKey, eventId);
        if (package is not null && (statusChanged || packageMetadataChanged))
        {
            package.OriginExternalPackageId = string.IsNullOrWhiteSpace(remotePackage.OriginExternalPackageId) ? package.OriginExternalPackageId : remotePackage.OriginExternalPackageId;
            package.CargoProviderExternalId = string.IsNullOrWhiteSpace(remotePackage.CargoProviderExternalId) ? package.CargoProviderExternalId : remotePackage.CargoProviderExternalId;
            package.CargoTrackingNumber = string.IsNullOrWhiteSpace(remotePackage.CargoTrackingNumber) ? package.CargoTrackingNumber : remotePackage.CargoTrackingNumber;
            package.CargoBarcode = string.IsNullOrWhiteSpace(remotePackage.CargoBarcode) ? package.CargoBarcode : remotePackage.CargoBarcode.Trim();
            package.UpdatedAt = now;
            package.BumpVersion();
            run.UpdatedCount++;
        }
        // The initial projection used shipmentPackageStatus before the
        // authoritative top-level status. When the same package event
        // is replayed after that mapper correction, repair only this
        // known ReadyToShip -> New projection mismatch. This is a
        // local idempotent repair; it does not create a new remote
        // event or perform any marketplace write.
        if (package is not null
            && package.Status == ShipmentPackageStatus.ReadyToShip
            && string.Equals(package.RawStatus, "ReadyToShip", StringComparison.OrdinalIgnoreCase)
            && target == ShipmentPackageStatus.New
            && string.Equals(remotePackage.RawStatus, "Created", StringComparison.OrdinalIgnoreCase))
        {
            package.Status = target;
            package.RawStatus = remotePackage.RawStatus;
            package.StatusOccurredAt = statusAt;
            package.UpdatedAt = now;
            package.BumpVersion();
        }
        if (package is not null && package.Status == ShipmentPackageStatus.ManualReview && package.RawStatus == remotePackage.RawStatus
            && target != ShipmentPackageStatus.ManualReview)
        {
            package.Status = target; package.UpdatedAt = now; package.BumpVersion();
            ApplyReadLineQuantities(tenantId, package, remotePackage, packageObservation.Allocations, safeAllocations, lines, allocationsByKey,
                eventId);
        }
        // The event is known, but a line the detailed read places in this package may have none: an order
        // first built from a return claim held only the returned lines when the event was recorded, and the
        // order read that brought the other lines found the event already recorded.
        if (package is not null && !remotePackage.IsStatusObservation)
            run.InsertedCount += AddMissingLineAllocations(tenantId, package, packageObservation.Allocations, safeAllocations, lines, allocationsByKey, eventId);
        return true;
    }

    // An event refused before, or a Created read taken before the marketplace applied the panel's picking: only cargo
    // details are taken. True when so.
    private async Task<bool> SkipRefusedOrEchoedPackageEvent(OrderUpsert upsert, PackageRead read, CancellationToken cancellationToken)
    {
        var (tenantId, now, knownEventIds) = (upsert.TenantId, upsert.Now, upsert.KnownEventIds);
        var (remotePackage, target, eventId, package) = (read.Remote, read.Target, read.EventId, read.Package);
        var rejectedEventId = PackageIngestionSafety.RejectedEventId(eventId);
        // A refusal stands for good unless the package now takes the status: a raw status the panel did not know read as
        // ManualReview and was refused, and once the panel knows it the same event moves the package on (ApplyPackageEvent).
        // A package waiting for review takes any status, so its refusals stay as they are.
        if (package is not null && knownEventIds.Contains(rejectedEventId)
            && (package.Status == ShipmentPackageStatus.ManualReview || package.Status == target || !AcceptsStatus(upsert, read, package)))
        {
            // This exact event was refused before; it is not evaluated
            // again, only cargo details it carries are still taken.
            if (MergePackageCargoMetadata(package, remotePackage)) { package.UpdatedAt = now; package.BumpVersion(); run.UpdatedCount++; }
            return true;
        }
        // The panel took the package into work a moment ago; a read that still sees it Created
        // was taken before the marketplace applied the picking. It is neither applied nor
        // reported as a refused transition while the grace window lasts.
        if (package is not null && package.Status == ShipmentPackageStatus.Processing && target == ShipmentPackageStatus.New)
        {
            var pickedAt = db.OrderStatusHistory.Local
                .Where(x => x.TenantId == tenantId && x.PackageId == package.Id && x.RawStatus == PackageIngestionSafety.InstantPickingRawStatus)
                .Select(x => (DateTimeOffset?)x.RecordedAt).Max()
                ?? await db.OrderStatusHistory.AsNoTracking()
                    .Where(x => x.TenantId == tenantId && x.PackageId == package.Id && x.RawStatus == PackageIngestionSafety.InstantPickingRawStatus)
                    .MaxAsync(x => (DateTimeOffset?)x.RecordedAt, cancellationToken);
            if (PackageIngestionSafety.IsCreatedEchoAfterInstantPicking(package.Status, target, pickedAt, now))
            {
                if (MergePackageCargoMetadata(package, remotePackage)) { package.UpdatedAt = now; package.BumpVersion(); run.UpdatedCount++; }
                return true;
            }
        }
        return false;
    }

    // Whether the package moves from the status it holds to the one the read reports.
    private static bool AcceptsStatus(OrderUpsert upsert, PackageRead read, ShipmentPackage package) => upsert.IsHepsiburada
        ? HepsiburadaPackageStatusReconciliationPolicy.ShouldAcceptStatusObservation(package.Status, package.StatusOccurredAt, read.Target, read.StatusAt, read.Remote.IsStatusObservation)
        : PackageIngestionSafety.ShouldAccept(package.Status, package.StatusOccurredAt, read.Target, read.StatusAt, read.Remote.RawStatus);

    // A new package event: the package created, its status moved on, or the transition refused (recorded once, a terminal
    // conflict sent to manual review); an applied event stores its history row and line allocations.
    private async Task ApplyPackageEvent(OrderUpsert upsert, PackageRead read, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId, order, now, platformCode) = (upsert.TenantId, upsert.ConnectionId, upsert.Order!, upsert.Now, upsert.PlatformCode);
        var (isTrendyol, isHepsiburada, lines, packagesByExternalId, allocationsByKey, knownEventIds) = (upsert.IsTrendyol, upsert.IsHepsiburada, upsert.Lines, upsert.PackagesByExternalId, upsert.AllocationsByKey, upsert.KnownEventIds);
        var (remotePackage, target, eventId, package) = (read.Remote, read.Target, read.EventId, read.Package);
        var (statusAt, legacyTrendyolHoldCorrection, safeAllocations, packageObservation) = (read.StatusAt, read.LegacyTrendyolHoldCorrection, read.SafeAllocations, read.Observation);
        var rejectedEventId = PackageIngestionSafety.RejectedEventId(eventId);
        var accept = package is null || legacyTrendyolHoldCorrection || AcceptsStatus(upsert, read, package);
        // A newer modification date with the same status is not a status change: no history row for it.
        var statusUnchanged = package is not null && package.Status == target && string.Equals(package.RawStatus, remotePackage.RawStatus, StringComparison.Ordinal);
        if (package is null)
        {
            package = new ShipmentPackage
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ConnectionId = connectionId,
                OrderId = order.Id,
                ExternalPackageId = remotePackage.ExternalPackageId,
                CreatedBy = remotePackage.CreatedBy,
                Status = target,
                RawStatus = remotePackage.RawStatus,
                StatusOccurredAt = statusAt,
                CreatedAt = now,
                Version = 1
            };
            db.ShipmentPackages.Add(package); packagesByExternalId[remotePackage.ExternalPackageId] = package; run.InsertedCount++;
            await MergeMarketplaceInvoiceState(package, remotePackage, cancellationToken, isTrendyol ? "stream" : null, orderReadUnsaved: true);
            await ApplyUnreadableLines(tenantId, connectionId, platformCode, order.OrderNumber, package, remotePackage.UnreadableLineCount, cancellationToken);
        }
        else if (accept) { package.Status = target; package.RawStatus = remotePackage.RawStatus; package.StatusOccurredAt = statusAt; package.BumpVersion(); }
        else if (remotePackage.IsStatusObservation && statusAt >= package.StatusOccurredAt && package.Status != target)
            // Status observations carry the read time, not an event time:
            // recording each refusal would add a history row per read.
            await RecordIssue(tenantId, PackageIngestionSafety.TransitionIssueKey(package.Id, remotePackage.RawStatus), PackageIngestionSafety.TransitionRejectedCode,
                PackageIngestionSafety.TransitionRejectedSummary(package.ExternalPackageId, package.RawStatus, remotePackage.RawStatus), cancellationToken);
        else if (statusAt >= package.StatusOccurredAt && package.Status != target)
            await RefusePackageTransition(upsert, read, package, rejectedEventId, cancellationToken);
        // An older read is not applied, but it still fills the cargo details the package lacks (a claim-built
        // package has no tracking number; its package read does).
        else if (!accept && PackageIngestionSafety.FillMissingCargoMetadata(package, remotePackage))
        {
            package.UpdatedAt = now;
            package.BumpVersion();
            run.UpdatedCount++;
        }
        if (package is not null && !remotePackage.IsStatusObservation && !string.IsNullOrWhiteSpace(remotePackage.CreatedBy)) package.CreatedBy = remotePackage.CreatedBy;
        if (accept && package is not null)
        {
            package.OriginExternalPackageId = string.IsNullOrWhiteSpace(remotePackage.OriginExternalPackageId) ? package.OriginExternalPackageId
                : remotePackage.OriginExternalPackageId;
            package.CargoProviderExternalId = string.IsNullOrWhiteSpace(remotePackage.CargoProviderExternalId) ? package.CargoProviderExternalId
            : remotePackage.CargoProviderExternalId; package.CargoTrackingNumber = string.IsNullOrWhiteSpace(remotePackage.CargoTrackingNumber)
            ? package.CargoTrackingNumber : remotePackage.CargoTrackingNumber;
            package.CargoBarcode = string.IsNullOrWhiteSpace(remotePackage.CargoBarcode) ? package.CargoBarcode
            : remotePackage.CargoBarcode.Trim(); PackageAmountPolicy.Apply(package, remotePackage); package.UpdatedAt = now;
            if (!statusUnchanged) db.OrderStatusHistory.Add(new OrderStatusHistory
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                OrderId = order.Id,
                PackageId = package.Id,
                CanonicalStatus = Wire(target),
                RawStatus = remotePackage.RawStatus,
                SourceEventId = eventId,
                OccurredAt = statusAt,
                RecordedAt = now
            });
            knownEventIds.Add(eventId);
            foreach (var remoteAllocation in packageObservation.Allocations)
                if (lines.TryGetValue(remoteAllocation.ExternalLineId, out var line) && safeAllocations.TryGetValue(remoteAllocation.ExternalLineId, out var safe)
                    && UpsertLineAllocation(tenantId, package.Id, line.Id, eventId, safe.ActiveAllocatedQuantity, safe.CancelledQuantity, safe.ShippedQuantity, safe.DeliveredQuantity, safe.ReturnedQuantity, allocationsByKey))
                    run.InsertedCount++;
        }
        // A Hepsiburada package first seen through a status observation (a webhook, a shipping list) was stored
        // without lines; a detailed read of it brings them even when its status time is older than that observation.
        // Only the lines are added: the status stays as it is.
        else if (isHepsiburada && package is not null && !remotePackage.IsStatusObservation && safeAllocations.Count > 0
            && !allocationsByKey.Values.Any(allocation => allocation.PackageId == package.Id))
        {
            foreach (var remoteAllocation in packageObservation.Allocations)
            {
                if (!lines.TryGetValue(remoteAllocation.ExternalLineId, out var line) || !safeAllocations.TryGetValue(remoteAllocation.ExternalLineId, out var safe)) continue;
                // The quantities follow the package's current (newer) status, as a status observation's do.
                var shipped = package.Status is ShipmentPackageStatus.Shipped or ShipmentPackageStatus.Delivered or ShipmentPackageStatus.Undelivered ? safe.ActiveAllocatedQuantity : safe.ShippedQuantity;
                var delivered = package.Status == ShipmentPackageStatus.Delivered ? safe.ActiveAllocatedQuantity : safe.DeliveredQuantity;
                if (UpsertLineAllocation(tenantId, package.Id, line.Id, eventId, safe.ActiveAllocatedQuantity, safe.CancelledQuantity, shipped, delivered, safe.ReturnedQuantity, allocationsByKey))
                    run.InsertedCount++;
            }
        }
    }

    // The refused status is not applied, but the cargo details of
    // the event still are, and the event is recorded once so it is
    // not evaluated again on every read. When the marketplace
    // reports an end state the panel refuses, the package waits
    // for an operator instead of staying in an operational tab.
    private async Task RefusePackageTransition(OrderUpsert upsert, PackageRead read, ShipmentPackage package, string rejectedEventId, CancellationToken cancellationToken)
    {
        var (tenantId, order, now, knownEventIds) = (upsert.TenantId, upsert.Order!, upsert.Now, upsert.KnownEventIds);
        var (remotePackage, target, statusAt) = (read.Remote, read.Target, read.StatusAt);
        MergePackageCargoMetadata(package, remotePackage);
        var rawBefore = package.RawStatus;
        var terminalConflict = PackageIngestionSafety.IsTerminalConflict(package.Status, target, remotePackage.RawStatus);
        if (terminalConflict)
        {
            package.Status = ShipmentPackageStatus.ManualReview;
            package.RawStatus = Short(PackageIngestionSafety.ConflictRawStatus(remotePackage.RawStatus), 96);
        }
        package.UpdatedAt = now;
        package.BumpVersion();
        db.OrderStatusHistory.Add(new OrderStatusHistory
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            OrderId = order.Id,
            PackageId = package.Id,
            CanonicalStatus = PackageIngestionSafety.TransitionRejectedCanonicalStatus,
            RawStatus = Short(remotePackage.RawStatus, 96),
            SourceEventId = rejectedEventId,
            OccurredAt = statusAt,
            RecordedAt = now
        });
        knownEventIds.Add(rejectedEventId);
        await RecordIssue(tenantId, PackageIngestionSafety.TransitionIssueKey(package.Id, remotePackage.RawStatus),
            terminalConflict ? PackageIngestionSafety.TerminalConflictCode : PackageIngestionSafety.TransitionRejectedCode,
            terminalConflict
                ? $"Pazaryeri paket {package.ExternalPackageId} için {remotePackage.RawStatus} bildirdi ancak paneldeki durumdan bu geçiş yapılamıyor; paket manuel incelemeye alındı."
                : PackageIngestionSafety.TransitionRejectedSummary(package.ExternalPackageId, rawBefore, remotePackage.RawStatus), cancellationToken);
    }

    // Cargo details are facts about the parcel, independent of whether the
    // event's status could be applied; known values are never blanked.
    private static bool MergePackageCargoMetadata(ShipmentPackage package, RemotePackage remotePackage)
    {
        var changed = false;
        if (!string.IsNullOrWhiteSpace(remotePackage.CargoProviderExternalId) && package.CargoProviderExternalId != remotePackage.CargoProviderExternalId) { package.CargoProviderExternalId = remotePackage.CargoProviderExternalId; changed = true; }
        if (!string.IsNullOrWhiteSpace(remotePackage.CargoTrackingNumber) && package.CargoTrackingNumber != remotePackage.CargoTrackingNumber) { package.CargoTrackingNumber = remotePackage.CargoTrackingNumber; changed = true; }
        if (!string.IsNullOrWhiteSpace(remotePackage.CargoBarcode) && package.CargoBarcode != remotePackage.CargoBarcode.Trim()) { package.CargoBarcode = remotePackage.CargoBarcode.Trim(); changed = true; }
        if (!string.IsNullOrWhiteSpace(remotePackage.OriginExternalPackageId) && package.OriginExternalPackageId != remotePackage.OriginExternalPackageId) { package.OriginExternalPackageId = remotePackage.OriginExternalPackageId; changed = true; }
        return changed;
    }

    // The package's unreadable product lines as a detailed read found them (RemotePackage.UnreadableLineCount; null: the
    // read does not judge them), the same for every marketplace (UnreadableOrderLines). While lines are unreadable the
    // order carries an open issue that says so; a read that finds every line again clears the count and resolves it, and
    // the line issues the adapters raised for the package (whatever the read: order poll, notification, package list).
    // True when the count changed.
    private async Task<bool> ApplyUnreadableLines(Guid tenantId, Guid connectionId, string? platformCode, string orderNumber, ShipmentPackage package, int? readCount, CancellationToken cancellationToken)
    {
        if (readCount is not { } count) return false;
        var issueKey = UnreadableOrderLines.PackageIssueKey(connectionId, package.ExternalPackageId);
        if (count > 0)
            await RecordIssue(tenantId, issueKey, UnreadableOrderLines.IssueCode, UnreadableOrderLines.PackageIssueSummary(platformCode, orderNumber, package.ExternalPackageId, count), cancellationToken);
        if (package.UnreadableLineCount == count) return false;
        var cleared = package.UnreadableLineCount > 0 && count == 0;
        package.UnreadableLineCount = count;
        if (!cleared) return true;
        // The adapters' line issues are keyed {source}:{connection}:{package}[:{line}]:{code}.
        var packageKey = $":{connectionId}:{package.ExternalPackageId}:";
        var now = timeProvider.GetUtcNow();
        foreach (var issue in await db.OperationalIssues.Where(x => x.TenantId == tenantId && x.Status != IssueStatus.Resolved
                && (x.DedupeKey == issueKey || (x.Code == UnreadableOrderLines.IssueCode || x.Code == UnreadableOrderLines.AmountIssueCode || x.Code == MissingLinesIssueCode) && x.DedupeKey.Contains(packageKey))).ToListAsync(cancellationToken))
        {
            issue.Status = IssueStatus.Resolved;
            issue.ResolvedAt = now;
        }
        return true;
    }

    // The product lines a Hepsiburada order detail left out as unreadable (RemoteOrder.UnreadableLines). The detail lists no
    // packages, and a package met in a status list judges no lines, so nothing else would say the order is short of a line:
    // each one is counted on the live package it names (or on the order's first), which stops the invoice; an order without a
    // package carries the issue itself. The order is read again until every line is there; a line the panel already holds is
    // not missing.
    private async Task TrackUnreadableOrderLines(OrderUpsert upsert, CancellationToken cancellationToken)
    {
        if (!upsert.IsHepsiburada || upsert.Remote.UnreadableLines is not { } unreadable) return;
        var (tenantId, connectionId, remote, order, packagesByExternalId) = (upsert.TenantId, upsert.ConnectionId, upsert.Remote, upsert.Order!, upsert.PackagesByExternalId);
        var missing = unreadable.Where(line => line.ExternalLineId is null || !upsert.Lines.ContainsKey(line.ExternalLineId)).ToList();
        var judgedHere = remote.Packages.Where(package => package.UnreadableLineCount is not null).Select(package => package.ExternalPackageId).ToHashSet(StringComparer.Ordinal);
        var packages = packagesByExternalId.Values
            .Where(package => package.Status != ShipmentPackageStatus.Cancelled && !judgedHere.Contains(package.ExternalPackageId))
            .OrderBy(package => package.ExternalPackageId, StringComparer.Ordinal)
            .ToList();
        var withoutPackage = missing.Count(line => line.PackageNumber is null || !packagesByExternalId.ContainsKey(line.PackageNumber));
        for (var index = 0; index < packages.Count; index++)
        {
            var package = packages[index];
            var count = missing.Count(line => line.PackageNumber == package.ExternalPackageId) + (index == 0 ? withoutPackage : 0);
            if (!await ApplyUnreadableLines(tenantId, connectionId, upsert.PlatformCode, order.OrderNumber, package, count, cancellationToken)) continue;
            package.UpdatedAt = upsert.Now;
            if (db.Entry(package).State != EntityState.Added) package.BumpVersion();
            run.UpdatedCount++;
        }
        var orderIssueKey = UnreadableOrderLines.OrderIssueKey(connectionId, remote.ExternalOrderId);
        if (withoutPackage > 0 && packages.Count == 0)
            await RecordIssue(tenantId, orderIssueKey, UnreadableOrderLines.IssueCode, UnreadableOrderLines.OrderIssueSummary(upsert.PlatformCode, order.OrderNumber, withoutPackage), cancellationToken);
        else
            await ResolveIssue(tenantId, orderIssueKey, cancellationToken);
        if (missing.Count > 0) run.RereadOrderIds.Add(remote.ExternalOrderId);
    }

    private const string MissingLinesIssueCode = "ORDER_PACKAGE_LINES_MISSING";

    // Every open quantity refusal of the package, whatever event it was raised for.
    private async Task ResolvePackageQuantityIssues(Guid tenantId, Guid connectionId, string externalPackageId, CancellationToken cancellationToken)
    {
        var prefix = OperationalIssueRetentionService.PackageQuantityIssuePrefix(connectionId, externalPackageId);
        foreach (var issue in await db.OperationalIssues.Where(x => x.TenantId == tenantId && x.Status != IssueStatus.Resolved && x.DedupeKey.StartsWith(prefix)).ToListAsync(cancellationToken))
        {
            issue.Status = IssueStatus.Resolved;
            issue.ResolvedAt = timeProvider.GetUtcNow();
        }
    }
}
