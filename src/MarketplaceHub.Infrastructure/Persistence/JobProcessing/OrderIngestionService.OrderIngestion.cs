using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters;
using MarketplaceHub.Infrastructure.Adapters.N11;
using MarketplaceHub.Infrastructure.Adapters.Trendyol.Mapping;
using MarketplaceHub.Infrastructure.Imports;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

internal sealed partial class OrderIngestionService
{
    internal sealed class OrderIngestionBatch
    {
        public Dictionary<string, Order> OrdersByExternalId { get; } = new(StringComparer.Ordinal);
        public Dictionary<Guid, List<OrderLine>> LinesByOrder { get; } = [];
        public Dictionary<Guid, Dictionary<string, ShipmentPackage>> PackagesByOrder { get; } = [];
        public Dictionary<Guid, HashSet<string>> EventIdsByOrder { get; } = [];
        public Dictionary<string, PackageLineAllocation> AllocationsByKey { get; } = new(StringComparer.Ordinal);
        public OrderLineVariantCandidates VariantCandidates { get; set; } = OrderLineVariantCandidates.Empty;
        public List<(OrderLine Line, DateTimeOffset ModifiedAt)> ReservationSources { get; } = [];
        // Lines read before that found their variant only now (OrderLineLateMatchStockPolicy).
        public List<OrderLine> LateMatchedLines { get; } = [];
        // Lines tied to their variant in this read, which take its cost and desi (OrderLineCostSnapshot).
        public List<OrderLine> CostSnapshotLines { get; } = [];
    }

    internal async Task UpsertOrders(Guid tenantId, Guid connectionId, IReadOnlyList<RemoteOrder> remotes, CancellationToken cancellationToken)
    {
        if (remotes.Count == 0) return;
        // A long read projects page after page through one context. Rows this call loads are released
        // once the page is saved, so later SaveChanges calls do not walk every row read so far; rows the
        // caller already tracked (its cursor, its job) stay tracked.
        var trackedBefore = db.ChangeTracker.Entries().Select(entry => entry.Entity).ToHashSet(ReferenceEqualityComparer.Instance);
        var platformCode = await ConnectionPlatformCode(tenantId, connectionId, cancellationToken);
        var isShopify = platformCode == PlatformCodes.Shopify;
        var isHepsiburada = platformCode == PlatformCodes.Hepsiburada;
        // The stream is package-shaped: one order can occur once per package.
        // Merge the page before materializing the order so split-package line
        // quantities are summed instead of the last package overwriting them.
        // Shopify returns a complete order snapshot, including all fulfillments
        // and refunds. The Trendyol package merger only sums active package
        // quantities and would erase Shopify cancellation quantities, so the
        // newest Shopify snapshot is retained.
        var mergedRemotes = remotes
            .Where(remote => !string.IsNullOrWhiteSpace(remote.ExternalOrderId))
            .GroupBy(remote => remote.ExternalOrderId, StringComparer.Ordinal)
            .Select(group => isShopify
                ? group.OrderByDescending(remote => remote.LastModifiedAt).First()
                : isHepsiburada
                    ? MergeHepsiburadaOrderLines(group)
                : TrendyolJsonMapper.MergeOrderPackages(group, group.Key) ?? group.OrderByDescending(remote => remote.LastModifiedAt).First())
            .ToList();
        if (mergedRemotes.Count == 0) return;
        var conflictingPackages = OrderPackageIdentityGuard.FindConflicts(mergedRemotes);
        var conflictedOrderIds = conflictingPackages
            .SelectMany(conflict => new[] { conflict.FirstOrderId, conflict.ConflictingOrderId })
            .ToHashSet(StringComparer.Ordinal);
        foreach (var conflict in conflictingPackages)
            await RecordIssue(
                tenantId,
                $"order-package-identity:{connectionId}:{conflict.ExternalPackageId}",
                "ORDER_PACKAGE_ID_CONFLICT",
                $"Paket kimliği {conflict.ExternalPackageId} birden fazla siparişe bağlandı; çakışan siparişler bu taramada uygulanmadı.",
                cancellationToken);

        var remotePackageOwners = mergedRemotes
            .SelectMany(remote => remote.Packages.Select(package => new { package.ExternalPackageId, remote.ExternalOrderId }))
            // Trendyol's "0" is every awaiting-payment order's number until its real package exists, owned by no one
            // order: it is never a conflict, and the order's own "0" row is superseded once the real package arrives.
            .Where(x => !string.IsNullOrWhiteSpace(x.ExternalPackageId) && !ShipmentPackageSupersession.IsPlaceholder(x.ExternalPackageId))
            .GroupBy(x => x.ExternalPackageId, StringComparer.Ordinal)
            .ToDictionary(x => x.Key, x => x.First().ExternalOrderId, StringComparer.Ordinal);
        var candidatePackageIds = remotePackageOwners.Keys.ToArray();
        if (candidatePackageIds.Length > 0)
        {
            var persistedPackageOwners = await (from package in db.ShipmentPackages.AsNoTracking()
                                                join order in db.Orders.AsNoTracking()
                                                    on new { package.TenantId, package.OrderId } equals new { order.TenantId, OrderId = order.Id }
                                                where package.TenantId == tenantId
                                                    && package.ConnectionId == connectionId
                                                    && package.ExternalPackageId != ShipmentPackageSupersession.PlaceholderExternalId
                                                    && candidatePackageIds.Contains(package.ExternalPackageId)
                                                select new { package.ExternalPackageId, order.ExternalOrderId })
                .ToListAsync(cancellationToken);
            foreach (var owner in persistedPackageOwners)
            {
                if (!remotePackageOwners.TryGetValue(owner.ExternalPackageId, out var remoteOrderId)
                    || string.Equals(owner.ExternalOrderId, remoteOrderId, StringComparison.Ordinal)) continue;
                conflictedOrderIds.Add(remoteOrderId);
                await RecordIssue(
                    tenantId,
                    $"order-package-identity:{connectionId}:{owner.ExternalPackageId}",
                    "ORDER_PACKAGE_ID_CONFLICT",
                    $"Paket kimliği {owner.ExternalPackageId} mevcut siparişle çakıştı; çakışan sipariş bu taramada uygulanmadı.",
                    cancellationToken);
            }
        }
        if (conflictedOrderIds.Count > 0)
        {
            mergedRemotes = mergedRemotes.Where(remote => !conflictedOrderIds.Contains(remote.ExternalOrderId)).ToList();
            // A conflicted order the panel does not have is not lost silently: it is quarantined (OrderQuarantinePolicy).
            await OrderQuarantine.NoteMissingAsync(db, tenantId, connectionId, platformCode,
                conflictedOrderIds.Where(id => !string.IsNullOrWhiteSpace(id)).ToDictionary(id => id, _ => "ORDER_PACKAGE_ID_CONFLICT", StringComparer.Ordinal), cancellationToken);
        }
        if (mergedRemotes.Count == 0) return;
        var batch = new OrderIngestionBatch();
        var externalIds = mergedRemotes.Select(x => x.ExternalOrderId).ToArray();
        var orders = await db.Orders.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && externalIds.Contains(x.ExternalOrderId)).ToListAsync(cancellationToken);
        foreach (var order in orders) batch.OrdersByExternalId[order.ExternalOrderId] = order;
        var orderIds = orders.Select(x => x.Id).ToArray();
        if (orderIds.Length > 0)
        {
            var lines = await db.OrderLines.Where(x => x.TenantId == tenantId && orderIds.Contains(x.OrderId)).ToListAsync(cancellationToken);
            foreach (var group in lines.GroupBy(x => x.OrderId)) batch.LinesByOrder[group.Key] = group.ToList();

            var packages = await db.ShipmentPackages.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && orderIds.Contains(x.OrderId)).ToListAsync(cancellationToken);
            foreach (var group in packages.GroupBy(x => x.OrderId)) batch.PackagesByOrder[group.Key] = group.ToDictionary(x => x.ExternalPackageId, StringComparer.Ordinal);

            var packageIds = packages.Select(x => x.Id).ToArray();
            if (packageIds.Length > 0)
            {
                var allocations = await db.PackageLineAllocations.AsNoTracking().Where(x => x.TenantId == tenantId && packageIds.Contains(x.PackageId)).ToListAsync(cancellationToken);
                foreach (var (key, allocation) in AllocationsByLine(allocations)) batch.AllocationsByKey[key] = allocation;
            }

            var history = await db.OrderStatusHistory.AsNoTracking().Where(x => x.TenantId == tenantId && orderIds.Contains(x.OrderId)).Select(x => new { x.OrderId, x.SourceEventId }).ToListAsync(cancellationToken);
            foreach (var group in history.GroupBy(x => x.OrderId)) batch.EventIdsByOrder[group.Key] = group.Select(x => x.SourceEventId).ToHashSet(StringComparer.Ordinal);
        }

        batch.VariantCandidates = await LoadOrderLineVariantCandidates(tenantId, connectionId, OrderLineCodesOf(platformCode, remotes.SelectMany(x => x.Lines)), cancellationToken);
        foreach (var remote in mergedRemotes) await UpsertOrder(tenantId, connectionId, remote, cancellationToken, batch, saveChanges: false, persistFinancialObservations: isShopify);
        await AdoptLateMatchedLineStock(tenantId, connectionId, batch.LateMatchedLines, cancellationToken);
        await OrderLineCostSnapshot.TakeAsync(db, tenantId, batch.CostSnapshotLines, cancellationToken);
        await ProjectOrderReservations(tenantId, connectionId, batch.ReservationSources, cancellationToken);
        await droppedLinks.SaveOrderReadAsync(cancellationToken);
        foreach (var entry in db.ChangeTracker.Entries().Where(entry => entry.State == EntityState.Unchanged && !trackedBefore.Contains(entry.Entity)).ToList())
            entry.State = EntityState.Detached;
    }

    // Scan C-13 (13 Nov 2026): a line the page carries more than once took the alphabetically last status ("Shipped"
    // over "Delivered") and its order's discount was added once per copy. Each line now comes from the most recently
    // modified copy, and a copy whose lines a newer copy already carried adds no discount of its own.
    internal static RemoteOrder MergeHepsiburadaOrderLines(IEnumerable<RemoteOrder> candidates)
    {
        var matches = candidates.OrderByDescending(remote => remote.LastModifiedAt).ToArray();
        var latest = matches[0];
        var lines = matches
            .SelectMany(remote => remote.Lines)
            .GroupBy(line => line.ExternalLineId, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToArray();
        var seenLines = new HashSet<string>(StringComparer.Ordinal);
        var discountSources = new List<RemoteOrder>();
        foreach (var match in matches)
        {
            var newLines = match.Lines.Count(line => seenLines.Add(line.ExternalLineId));
            if (newLines > 0 || match.Lines.Count == 0) discountSources.Add(match);
        }
        var packages = matches
            .SelectMany(remote => remote.Packages)
            .GroupBy(package => package.ExternalPackageId, StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(package => package.OccurredAt).First())
            .ToArray();
        var gross = lines.Sum(line => line.UnitPrice * line.Quantity);
        var discount = Math.Min(gross, discountSources.Sum(remote => remote.DiscountAmount));
        return latest with
        {
            LastModifiedAt = matches.Max(remote => remote.LastModifiedAt),
            GrossAmount = gross,
            DiscountAmount = discount,
            NetAmount = Math.Max(0m, gross - discount),
            Lines = lines,
            Packages = packages
        };
    }

    // One order read as it moves through UpsertOrderCore's steps (split from one method on 9 Dec 2026, behaviour unchanged):
    // what the read is, the stored order it applies to, and what each step leaves for the next.
    private sealed class OrderUpsert
    {
        public required Guid TenantId { get; init; }
        public required Guid ConnectionId { get; init; }
        public required RemoteOrder Remote { get; set; }
        public required OrderIngestionBatch? Batch { get; init; }
        public required string? PlatformCode { get; init; }
        public required bool IsShopify { get; init; }
        public required bool IsHepsiburada { get; init; }
        public required bool IsTrendyol { get; init; }
        public required bool UsesTrendyolPackageStatuses { get; init; }
        public required DateTimeOffset Now { get; init; }
        public Order? Order { get; set; }
        public IReadOnlyDictionary<string, decimal> RemoteLineQuantities { get; set; } = null!;
        public HashSet<string> SplitParentIds { get; set; } = null!;
        public HashSet<Guid> RepairedFromReview { get; set; } = null!;
        public bool OrderIsFresh { get; set; }
        public string? StatusBefore { get; set; }
        public bool IsNewOrder { get; set; }
        public (decimal GrossAmount, decimal DiscountAmount, decimal NetAmount) PreviousAmounts { get; set; }
        public List<OrderLine> ExistingLines { get; set; } = null!;
        public decimal StoredCancelledQuantity { get; set; }
        public Dictionary<string, OrderLine> Lines { get; set; } = null!;
        public Dictionary<string, OrderLine> LinesBySnapshot { get; set; } = null!;
        public Dictionary<string, ShipmentPackage> PackagesByExternalId { get; set; } = null!;
        public HashSet<string> KnownEventIds { get; set; } = null!;
        public Dictionary<string, PackageLineAllocation> AllocationsByKey { get; set; } = null!;
        public OrderLineVariantCandidates VariantCandidates { get; set; } = null!;
        public List<OrderLine> LateMatchedLines { get; set; } = null!;
        public List<OrderLine> CostSnapshotLines { get; set; } = null!;
        public Dictionary<Guid, string> ExternalLineIdsById { get; set; } = null!;
        public List<ShipmentPackage> OrderPackages { get; set; } = null!;
    }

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

    private async Task<bool> UpsertOrderCore(Guid tenantId, Guid connectionId, RemoteOrder remote, CancellationToken cancellationToken, OrderIngestionBatch? batch, bool saveChanges, bool persistFinancialObservations)
    {
        var upsert = await BeginOrderUpsert(tenantId, connectionId, remote, batch, cancellationToken);
        if (await RefuseOrSkipOrderRead(upsert, cancellationToken) is { } outcome)
        {
            if (saveChanges) await droppedLinks.SaveOrderReadAsync(cancellationToken);
            return outcome;
        }
        await RepairReviewedPackages(upsert, cancellationToken);
        await ProjectOrderHeader(upsert, persistFinancialObservations, cancellationToken);
        await LoadOrderProjection(upsert, cancellationToken);
        ProjectOrderLines(upsert);
        upsert.ExternalLineIdsById = upsert.Lines.Values.ToDictionary(line => line.Id, line => line.ExternalLineId);
        foreach (var remotePackage in upsert.Remote.Packages) await UpsertPackage(upsert, remotePackage, cancellationToken);
        CloseAndLinkStoredPackages(upsert);
        ProjectLineQuantities(upsert);
        ProjectHepsiburadaAmounts(upsert);
        ProjectOrderStatus(upsert);
        await ApplyShopifyManualStatus(upsert, cancellationToken);
        await ProjectStockAndNotices(upsert, cancellationToken);
        // The same order read again (overlap window, status scan) rewrites nothing and sends no event (SyncNoOpWrites).
        SyncNoOpWrites.DropUnchangedOrder(db, upsert.Order!, upsert.ExistingLines.Concat(upsert.Lines.Values), upsert.OrderPackages);
        if (saveChanges) await droppedLinks.SaveOrderReadAsync(cancellationToken);
        return true;
    }

    // The connection's marketplace, the stored order, and a Hepsiburada status read filled in with the stored lines.
    private async Task<OrderUpsert> BeginOrderUpsert(Guid tenantId, Guid connectionId, RemoteOrder remote, OrderIngestionBatch? batch, CancellationToken cancellationToken)
    {
        // Read once per connection (ConnectionPlatformCode), not once per order of a page (ISLEYICI-8).
        var platformCode = await ConnectionPlatformCode(tenantId, connectionId, cancellationToken);
        var isShopify = platformCode == PlatformCodes.Shopify;
        var isHepsiburada = platformCode == PlatformCodes.Hepsiburada;
        var isTrendyol = platformCode == PlatformCodes.Trendyol;
        // n11 copies Trendyol's package model (Created, Picking, UnPacked after a split); the Pazarama
        // and PTT AVM mappers translate their item statuses to the same names.
        var usesTrendyolPackageStatuses = isTrendyol || platformCode is PlatformCodes.N11 or PlatformCodes.Pazarama or PlatformCodes.PttAvm;
        var now = timeProvider.GetUtcNow();
        var order = batch?.OrdersByExternalId.GetValueOrDefault(remote.ExternalOrderId)
            ?? await db.Orders.SingleOrDefaultAsync(x => x.TenantId == tenantId
                && x.ConnectionId == connectionId
                && x.ExternalOrderId == remote.ExternalOrderId, cancellationToken);

        if (isHepsiburada && batch is null && order is not null && remote.Lines.Count == 0)
        {
            var persistedLines = await db.OrderLines.AsNoTracking()
                .Where(line => line.TenantId == tenantId && line.OrderId == order.Id)
                .OrderBy(line => line.ExternalLineId)
                .Select(line => new RemoteOrderLine(
                    line.ExternalLineId,
                    line.Sku,
                    line.Barcode,
                    line.TitleSnapshot,
                    line.OrderedQuantity,
                    line.UnitPrice,
                    line.VatRate,
                    line.RawStatus,
                    line.SourceSnapshotJson ?? "{}",
                    line.CancelledQuantity))
                .ToListAsync(cancellationToken);
            if (HepsiburadaPackageStatusReconciliationPolicy.TryHydrateStatusObservationLines(remote, persistedLines, out var hydratedOrder))
                remote = hydratedOrder;
        }
        return new OrderUpsert
        {
            TenantId = tenantId,
            ConnectionId = connectionId,
            Remote = remote,
            Batch = batch,
            PlatformCode = platformCode,
            IsShopify = isShopify,
            IsHepsiburada = isHepsiburada,
            IsTrendyol = isTrendyol,
            UsesTrendyolPackageStatuses = usesTrendyolPackageStatuses,
            Now = now,
            Order = order
        };
    }

    // The read's contract checks: a read that breaks one is refused (false); a read of nothing but known split parents of a
    // stored order is skipped (true). Null: the read is applied. The caller saves when it is asked to.
    private async Task<bool?> RefuseOrSkipOrderRead(OrderUpsert upsert, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId, remote, order, batch) = (upsert.TenantId, upsert.ConnectionId, upsert.Remote, upsert.Order, upsert.Batch);
        var (platformCode, isTrendyol, isHepsiburada, usesTrendyolPackageStatuses) = (upsert.PlatformCode, upsert.IsTrendyol, upsert.IsHepsiburada, upsert.UsesTrendyolPackageStatuses);
        IReadOnlyDictionary<string, decimal> remoteLineQuantities;
        // A package whose every product line was unreadable is still stored for shipping, with no lines (UnreadableOrderLines).
        var keptWithUnreadableLines = remote.Packages.Any(package => package.UnreadableLineCount > 0);
        if ((!isTrendyol && remote.Lines.Count == 0 && !keptWithUnreadableLines) || remote.Packages.Count == 0 && !isHepsiburada)
        {
            await NoteRefusedOrderAsync(tenantId, connectionId, remote, isTrendyol, order is null, "ORDER_CONTRACT_INVALID", platformCode, cancellationToken);
            await RecordIssue(tenantId, $"order-contract:{connectionId}:{remote.ExternalOrderId}:{remote.LastModifiedAt.ToUnixTimeMilliseconds()}",
                "ORDER_CONTRACT_INVALID", "Pazar yeri siparişinde satır veya paket verisi eksikti; eksik sipariş projeksiyonu uygulanmadı.",
                cancellationToken);
            return false;
        }
        else
        {
            remoteLineQuantities = new Dictionary<string, decimal>(StringComparer.Ordinal);
            if (remote.Lines.Count > 0 && !PackageIngestionSafety.TryGetOrderedQuantities(remote.Lines, out remoteLineQuantities))
            {
                await NoteRefusedOrderAsync(tenantId, connectionId, remote, isTrendyol, order is null, "ORDER_LINE_QUANTITY_INVARIANT_REJECTED", platformCode, cancellationToken);
                await RecordIssue(tenantId, $"order-lines:{connectionId}:{remote.ExternalOrderId}:{remote.LastModifiedAt.ToUnixTimeMilliseconds()}",
                    "ORDER_LINE_QUANTITY_INVARIANT_REJECTED", "Sipariş satır kimliği veya miktarı geçersizdi; olayın hiçbir parçası uygulanmadı.",
                    cancellationToken);
                return false;
            }
        }
        upsert.RemoteLineQuantities = remoteLineQuantities;
        // O8: a split parent is known by its children naming it as their origin, in this read or among the order's stored
        // packages, whatever status Trendyol lists it under (live: 4080000001 and three more, read as their own packages
        // after the split and refused as PACKAGE_QUANTITY_INVARIANT_REJECTED on every run). Its lines live on in the
        // children; a read that brings nothing but known parents of a stored order changes nothing and is skipped quietly.
        var splitParentIds = usesTrendyolPackageStatuses
            ? await KnownSplitParentIdsAsync(tenantId, connectionId, order, remote.Packages, batch, cancellationToken)
            : new HashSet<string>(StringComparer.Ordinal);
        upsert.SplitParentIds = splitParentIds;
        if (order is not null && remote.Packages.Count > 0 && remote.Packages.All(package => splitParentIds.Contains(package.ExternalPackageId)))
        {
            foreach (var parent in remote.Packages) await ResolvePackageQuantityIssues(tenantId, connectionId, parent.ExternalPackageId, cancellationToken);
            return true;
        }
        // A package kept without a product line it could not read is stored (it still has to be shipped), and its order
        // joins the re-read list (RejectedOrderRereadPolicy) so a later read can fill the line in; the line is never
        // guessed meanwhile and the order gets no invoice (InvoiceIssuePolicy.OrderLineUnreadable). Every marketplace.
        if (remote.Packages.Any(package => package.UnreadableLineCount > 0)) run.RereadOrderIds.Add(remote.ExternalOrderId);
        var detailedPackages = remote.Packages.Where(package => !package.IsStatusObservation).ToArray();
        var allocatedLineIds = detailedPackages.SelectMany(x => x.Allocations).Select(x => x.ExternalLineId).ToHashSet(StringComparer.Ordinal);
        if (remoteLineQuantities.Count > 0 && detailedPackages.Length > 0 && remoteLineQuantities.Keys.Any(lineId => !allocatedLineIds.Contains(lineId)))
        {
            await NoteRefusedOrderAsync(tenantId, connectionId, remote, isTrendyol, order is null, "ORDER_LINE_COVERAGE_INVALID", platformCode, cancellationToken);
            await RecordIssue(tenantId, $"order-coverage:{connectionId}:{remote.ExternalOrderId}:{remote.LastModifiedAt.ToUnixTimeMilliseconds()}",
                "ORDER_LINE_COVERAGE_INVALID",
                "Pazar yeri cevabındaki sipariş satırlarının tamamı paket tahsisinde yer almıyordu; eksik veri uygulanmadı.", cancellationToken);
            return false;
        }
        // A new order must arrive as a complete package aggregate. Once the
        // order already exists, a later stream page may contain only one
        // sibling package; that fragment is validated per package below and
        // merged with the persisted projection instead of being rejected as an
        // incomplete order.
        // Split parents (UnPacked) carry no quantities of their own and are left out of the check, as below.
        var quantityPackages = usesTrendyolPackageStatuses
            ? detailedPackages.Where(package => !ShipmentPackageSupersession.IsSplitParentRawStatus(package.RawStatus) && !splitParentIds.Contains(package.ExternalPackageId)).ToArray()
            : detailedPackages;
        if (order is null && remoteLineQuantities.Count > 0 && quantityPackages.Length > 0 && !PackageIngestionSafety.TryNormalizeOrder(remoteLineQuantities, quantityPackages, out _))
        {
            var rejectedEventId = remote.Packages.Count > 0
                ? PackageIngestionSafety.EventId(remote.Packages[0].ExternalPackageId, remote.Packages[0].OccurredAt)
                : remote.ExternalOrderId;
            await NoteRefusedOrderAsync(tenantId, connectionId, remote, isTrendyol, order is null, "PACKAGE_QUANTITY_INVARIANT_REJECTED", platformCode, cancellationToken);
            await RecordIssue(tenantId, $"package-quantity:{connectionId}:{rejectedEventId}", "PACKAGE_QUANTITY_INVARIANT_REJECTED", "Paket miktarları sipariş satırı bütünlüğünü sağlamadı; olayın hiçbir parçası uygulanmadı.", cancellationToken);
            return false;
        }
        return null;
    }

    // The packages this read moves out of ManualReview by their raw status now known: their lines take the read's
    // quantities below (ApplyReadLineQuantities), or a package that turned Returned kept its lines as sold.
    private async Task RepairReviewedPackages(OrderUpsert upsert, CancellationToken cancellationToken)
    {
        var (tenantId, order, batch, usesTrendyolPackageStatuses, now) = (upsert.TenantId, upsert.Order, upsert.Batch, upsert.UsesTrendyolPackageStatuses, upsert.Now);
        var repairedFromReview = new HashSet<Guid>();
        upsert.RepairedFromReview = repairedFromReview;
        if (order is not null)
        {
            var repairCandidates = batch is not null
                ? (batch.PackagesByOrder.GetValueOrDefault(order.Id)?.Values.Where(x => x.Status == ShipmentPackageStatus.ManualReview).ToList() ?? [])
                : await db.ShipmentPackages.Where(x => x.TenantId == tenantId && x.OrderId == order.Id && x.Status == ShipmentPackageStatus.ManualReview).ToListAsync(cancellationToken);
            foreach (var candidate in repairCandidates)
            {
                var canonical = usesTrendyolPackageStatuses
                ? TrendyolShipmentPackageStatusPolicy.FromRemote(candidate.RawStatus) : ShipmentPackageStatusPolicy.FromRemote(candidate.RawStatus);
                if (canonical != ShipmentPackageStatus.ManualReview)
                {
                    candidate.Status = canonical; candidate.UpdatedAt = now;
                    candidate.BumpVersion(); repairedFromReview.Add(candidate.Id);
                }
            }
        }
    }

    // The order row: created on first sight, its header refreshed by a read not older than the stored one.
    private async Task ProjectOrderHeader(OrderUpsert upsert, bool persistFinancialObservations, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId, remote, order, batch, now) = (upsert.TenantId, upsert.ConnectionId, upsert.Remote, upsert.Order, upsert.Batch, upsert.Now);
        var (isShopify, isHepsiburada) = (upsert.IsShopify, upsert.IsHepsiburada);
        // Do not short-circuit empty-line replays: the same remote package can need a safe local canonical projection repair after a previously unknown raw status becomes recognized.
        var orderIsFresh = order is null
            || remote.LastModifiedAt >= order.LastRemoteModifiedAt
            || TrendyolJsonMapper.IsReturnClaimReadModelSnapshot(order.CustomerSnapshotJson);
        if (!orderIsFresh) run.SkippedCount++;
        // The stored status before this read, for the bell's "Yeni Sipariş" (NewOrderNoticePolicy.BecameActionable).
        var statusBefore = order?.DerivedStatus;
        if (order is null)
        {
            order = new Order
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ConnectionId = connectionId,
                ExternalOrderId = remote.ExternalOrderId,
                OrderNumber = remote.OrderNumber,
                Currency = remote.Currency,
                CustomerSnapshotJson = remote.CustomerSnapshotJson,
                ShipmentAddressSnapshotJson = remote.ShipmentAddressSnapshotJson,
                InvoiceAddressSnapshotJson = remote.InvoiceAddressSnapshotJson,
                DerivedStatus = "NEW",
                ShipmentDueAt = remote.ShipmentDueAt,
                CreatedAt = now,
                Version = 1,
                CreatedByJobId = Jobs.JobQuotaScope.CurrentJobId
            };
            OrderSnapshots.Derive(order);
            db.Orders.Add(order); batch?.OrdersByExternalId.TryAdd(remote.ExternalOrderId, order); run.InsertedCount++;
            run.NoteReconciliationCatch(db, ReconciliationCatchKinds.Order, tenantId, connectionId, remote.ExternalOrderId, order.Id,
                remote.OrderedAt, now);
        }
        upsert.Order = order;
        upsert.OrderIsFresh = orderIsFresh;
        upsert.StatusBefore = statusBefore;
        // An order never changes storefront; the first read that names it is kept for later targeted reads.
        if (order.StoreFrontCode is null && !string.IsNullOrWhiteSpace(remote.StoreFrontCode)) order.StoreFrontCode = remote.StoreFrontCode;
        var isNewOrder = db.Entry(order).State == EntityState.Added;
        upsert.IsNewOrder = isNewOrder;
        if (isNewOrder) await ResolveOrderRefusalsAsync(tenantId, connectionId, remote, cancellationToken);
        upsert.PreviousAmounts = (order.GrossAmount, order.DiscountAmount, order.NetAmount);
        if (orderIsFresh)
        {
            var customerSnapshot = remote.CustomerSnapshotJson;
            var shipmentAddressSnapshot = remote.ShipmentAddressSnapshotJson;
            var invoiceAddressSnapshot = remote.InvoiceAddressSnapshotJson;
            var grossAmount = remote.GrossAmount;
            var discountAmount = remote.DiscountAmount;
            var netAmount = remote.NetAmount;
            if (isShopify && ShopifyOrderCsvSnapshotPolicy.HasImport(order.CustomerSnapshotJson))
            {
                customerSnapshot = ShopifyOrderCsvSnapshotPolicy.MergeRemoteSnapshot(customerSnapshot, order.CustomerSnapshotJson);
                shipmentAddressSnapshot = ShopifyOrderCsvSnapshotPolicy.MergeRemoteSnapshot(shipmentAddressSnapshot, order.ShipmentAddressSnapshotJson);
                invoiceAddressSnapshot = ShopifyOrderCsvSnapshotPolicy.MergeRemoteSnapshot(invoiceAddressSnapshot, order.InvoiceAddressSnapshotJson);
                (grossAmount, discountAmount, netAmount) = ShopifyOrderCsvSnapshotPolicy.MergeRemoteAmounts(
                    order.CustomerSnapshotJson, remote.GrossAmount, remote.DiscountAmount, remote.NetAmount);
            }
            else if (isHepsiburada)
            {
                // Keep authoritative invoice/cargo observations when an order
                // list read omits the detail-only fields.
                customerSnapshot = ShopifyOrderCsvSnapshotPolicy.MergeRemoteSnapshot(customerSnapshot, order.CustomerSnapshotJson);
                shipmentAddressSnapshot = ShopifyOrderCsvSnapshotPolicy.MergeRemoteSnapshot(shipmentAddressSnapshot, order.ShipmentAddressSnapshotJson);
                invoiceAddressSnapshot = ShopifyOrderCsvSnapshotPolicy.MergeRemoteSnapshot(invoiceAddressSnapshot, order.InvoiceAddressSnapshotJson);
                // J5 (15 Nov 2026): the merge keeps the stored keys, so a claim-built order's return-claim mark would outlive
                // the real order read and the order would stay "claim-built" for good. A read that is not itself built from
                // a claim drops it.
                if (!TrendyolJsonMapper.IsReturnClaimReadModelSnapshot(remote.CustomerSnapshotJson))
                    customerSnapshot = MarketplaceHub.Infrastructure.Adapters.Hepsiburada.HepsiburadaJsonMapper.WithoutReturnClaimReadModelMark(customerSnapshot);
            }
            order.OrderNumber = remote.OrderNumber; order.Currency = remote.Currency; order.GrossAmount = grossAmount;
            order.DiscountAmount = discountAmount; order.NetAmount = netAmount; order.OrderedAt = remote.OrderedAt;
            order.ShipmentDueAt = remote.ShipmentDueAt; order.LastRemoteModifiedAt = remote.LastModifiedAt;
            OrderSnapshots.Write(order, customerSnapshot, shipmentAddressSnapshot, invoiceAddressSnapshot); order.UpdatedAt = now;
            if (db.Entry(order).State != EntityState.Added) { order.BumpVersion(); run.UpdatedCount++; }
        }
        if (persistFinancialObservations && orderIsFresh)
            await UpsertShopifyFinancialObservations(tenantId, order.Id, remote, cancellationToken);
    }

    // The order's stored lines, packages, events and line allocations (from the page's batch or the database), registered
    // with the batch so the page's later reads of the same order see this one's changes.
    private async Task LoadOrderProjection(OrderUpsert upsert, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId, remote, order, batch, now) = (upsert.TenantId, upsert.ConnectionId, upsert.Remote, upsert.Order!, upsert.Batch, upsert.Now);
        var (platformCode, isHepsiburada, orderIsFresh, isNewOrder) = (upsert.PlatformCode, upsert.IsHepsiburada, upsert.OrderIsFresh, upsert.IsNewOrder);
        var existingLines = batch is not null
            ? batch.LinesByOrder.GetValueOrDefault(order.Id) ?? []
            : await db.OrderLines.Where(x => x.TenantId == tenantId && x.OrderId == order.Id).ToListAsync(cancellationToken);
        upsert.ExistingLines = existingLines;
        // The stored cancelled quantity before this read, for the bell's "Kısmi İptal" (CancelledOrderNoticePolicy).
        upsert.StoredCancelledQuantity = isNewOrder ? 0m : existingLines.Sum(x => x.CancelledQuantity);
        if (!orderIsFresh && isHepsiburada)
            run.UpdatedCount += HepsiburadaStaleOrderEnrichmentPolicy.Apply(order, existingLines, remote, now);
        // The order's lines by external line id (ISLEYICI-12: one dictionary, kept up to date as lines are matched).
        upsert.Lines = existingLines
            .GroupBy(x => x.ExternalLineId, StringComparer.Ordinal)
            .ToDictionary(x => x.Key, x => x.First(), StringComparer.Ordinal);
        upsert.LinesBySnapshot = existingLines
            .Where(x => !string.IsNullOrWhiteSpace(x.SourceSnapshotJson) && x.SourceSnapshotJson != "{}")
            .GroupBy(x => x.SourceSnapshotJson!, StringComparer.Ordinal)
            .ToDictionary(x => x.Key, x => x.First(), StringComparer.Ordinal);
        var packagesByExternalId = batch is not null
            ? batch.PackagesByOrder.GetValueOrDefault(order.Id) ?? new Dictionary<string, ShipmentPackage>(StringComparer.Ordinal)
            : await db.ShipmentPackages.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.OrderId == order.Id).ToDictionaryAsync(x => x.ExternalPackageId, StringComparer.Ordinal, cancellationToken);
        upsert.PackagesByExternalId = packagesByExternalId;
        var knownEventIds = batch is not null
            ? batch.EventIdsByOrder.GetValueOrDefault(order.Id) ?? new HashSet<string>(StringComparer.Ordinal)
            : (await db.OrderStatusHistory.AsNoTracking().Where(x => x.TenantId == tenantId && x.OrderId == order.Id).Select(x => x.SourceEventId).ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);
        foreach (var localEvent in db.OrderStatusHistory.Local.Where(x => x.TenantId == tenantId && x.OrderId == order.Id)) knownEventIds.Add(localEvent.SourceEventId);
        upsert.KnownEventIds = knownEventIds;
        var packageIds = packagesByExternalId.Values.Select(x => x.Id).ToArray();
        upsert.AllocationsByKey = batch is not null
            ? batch.AllocationsByKey.Where(x => packageIds.Contains(x.Value.PackageId)).ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal)
            : AllocationsByLine(await db.PackageLineAllocations.AsNoTracking().Where(x => x.TenantId == tenantId && packageIds.Contains(x.PackageId)).ToListAsync(cancellationToken));
        upsert.VariantCandidates = batch?.VariantCandidates ?? await LoadOrderLineVariantCandidates(tenantId, connectionId, OrderLineCodesOf(platformCode, remote.Lines), cancellationToken);
        upsert.LateMatchedLines = batch?.LateMatchedLines ?? [];
        upsert.CostSnapshotLines = batch?.CostSnapshotLines ?? [];
        if (batch is not null)
        {
            batch.LinesByOrder[order.Id] = existingLines;
            batch.PackagesByOrder[order.Id] = packagesByExternalId;
            batch.EventIdsByOrder[order.Id] = knownEventIds;
        }
    }

    // The read's lines matched to the stored ones (by line id, Hepsiburada's own matcher, or the line snapshot), new
    // ones added, and their variant found when they have none yet.
    private void ProjectOrderLines(OrderUpsert upsert)
    {
        var (tenantId, remote, order, orderIsFresh) = (upsert.TenantId, upsert.Remote, upsert.Order!, upsert.OrderIsFresh);
        var (platformCode, isShopify, isHepsiburada) = (upsert.PlatformCode, upsert.IsShopify, upsert.IsHepsiburada);
        var (existingLines, lines, linesBySnapshot, variantCandidates) = (upsert.ExistingLines, upsert.Lines, upsert.LinesBySnapshot, upsert.VariantCandidates);
        var (lateMatchedLines, costSnapshotLines) = (upsert.LateMatchedLines, upsert.CostSnapshotLines);
        foreach (var remoteLine in remote.Lines)
        {
            if (!orderIsFresh && (!isHepsiburada
                || !HepsiburadaOrderLineMatcher.CanAddMissingLine(remoteLine, existingLines, remote.Lines)))
                continue;
            var line = lines.GetValueOrDefault(remoteLine.ExternalLineId);
            if (line is null && isHepsiburada)
                line = HepsiburadaOrderLineMatcher.FindExistingLine(remoteLine, existingLines, remote.Lines);
            if (line is null && !string.IsNullOrWhiteSpace(remoteLine.SourceSnapshotJson) && remoteLine.SourceSnapshotJson != "{}") line = linesBySnapshot.GetValueOrDefault(remoteLine.SourceSnapshotJson);
            if (line is null)
            {
                line = new OrderLine
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenantId,
                    OrderId = order.Id,
                    ExternalLineId = remoteLine.ExternalLineId,
                    Sku = remoteLine.Sku,
                    TitleSnapshot = remoteLine.Title,
                    RawStatus = remoteLine.RawStatus,
                    Version = 1
                };
                db.OrderLines.Add(line); existingLines.Add(line); run.InsertedCount++;
            }

            if (line.VariantId is null
                && variantCandidates.Match(OrderLineVariantMatcher.Codes(platformCode, remoteLine.Sku, remoteLine.Barcode, remoteLine.SourceSnapshotJson)).VariantId is { } matchedVariantId)
            {
                line.VariantId = matchedVariantId;
                costSnapshotLines.Add(line);
                // A line stored by an earlier read takes its stock as a late match (OrderLineLateMatchStockPolicy).
                if (db.Entry(line).State != EntityState.Added) lateMatchedLines.Add(line);
            }
            var orderedQuantity = db.Entry(line).State == EntityState.Added
                ? remoteLine.Quantity
                : Math.Max(line.OrderedQuantity, remoteLine.Quantity);
            var importedUnitPrice = isShopify && remoteLine.UnitPrice == 0 && ShopifyOrderCsvSnapshotPolicy.HasImport(line.SourceSnapshotJson)
                ? ShopifyOrderCsvSnapshotPolicy.ImportedAmount(line.SourceSnapshotJson, "unitPrice")
                : null;
            var sku = isShopify ? ShopifyOrderCsvSnapshotPolicy.PreserveRemoteSku(remoteLine.Sku, line) ?? line.Sku : remoteLine.Sku;
            var title = isShopify ? ShopifyOrderCsvSnapshotPolicy.PreserveRemoteTitle(remoteLine.Title, line) : remoteLine.Title;
            // Hepsiburada order details may omit the image field present in
            // paid-order/package lists. Keep previously observed line data
            // when a later read does not repeat it.
            var sourceSnapshot = isShopify || isHepsiburada
                ? ShopifyOrderCsvSnapshotPolicy.MergeRemoteSnapshot(remoteLine.SourceSnapshotJson, line.SourceSnapshotJson)
                : remoteLine.SourceSnapshotJson;
            // A read without the line's VAT rate (a Hepsiburada claim, say) keeps the rate an earlier read reported; a new
            // line without one stays at 0 and the invoice gate stops it (InvoiceIssuePolicy.IsLineVatRateUnknown).
            var previousExternalLineId = line.ExternalLineId;
            if (!string.Equals(previousExternalLineId, remoteLine.ExternalLineId, StringComparison.Ordinal))
                lines.Remove(previousExternalLineId);
            line.ExternalLineId = remoteLine.ExternalLineId;
            line.Sku = sku; line.Barcode = remoteLine.Barcode ?? line.Barcode; line.TitleSnapshot = title; line.SourceSnapshotJson = sourceSnapshot;
            line.OrderedQuantity = orderedQuantity; line.UnitPrice = importedUnitPrice ?? remoteLine.UnitPrice;
            line.PlatformDiscount = remoteLine.PlatformDiscount ?? line.PlatformDiscount; line.VatRate = remoteLine.VatRate ?? line.VatRate;
            line.RawStatus = remoteLine.RawStatus; if (db.Entry(line).State != EntityState.Added) line.BumpVersion();
            lines[remoteLine.ExternalLineId] = line;
            if (!string.IsNullOrWhiteSpace(remoteLine.SourceSnapshotJson) && remoteLine.SourceSnapshotJson != "{}") linesBySnapshot[remoteLine.SourceSnapshotJson] = line;
        }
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
        if (package is not null && orderIsFresh && await ApplyUnreadableLines(tenantId, connectionId, platformCode, order.OrderNumber, package, remotePackage, cancellationToken))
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
        if (package is not null && knownEventIds.Contains(rejectedEventId))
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

    // A new package event: the package created, its status moved on, or the transition refused (recorded once, a terminal
    // conflict sent to manual review); an applied event stores its history row and line allocations.
    private async Task ApplyPackageEvent(OrderUpsert upsert, PackageRead read, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId, order, now, platformCode) = (upsert.TenantId, upsert.ConnectionId, upsert.Order!, upsert.Now, upsert.PlatformCode);
        var (isTrendyol, isHepsiburada, lines, packagesByExternalId, allocationsByKey, knownEventIds) = (upsert.IsTrendyol, upsert.IsHepsiburada, upsert.Lines, upsert.PackagesByExternalId, upsert.AllocationsByKey, upsert.KnownEventIds);
        var (remotePackage, target, eventId, package) = (read.Remote, read.Target, read.EventId, read.Package);
        var (statusAt, legacyTrendyolHoldCorrection, safeAllocations, packageObservation) = (read.StatusAt, read.LegacyTrendyolHoldCorrection, read.SafeAllocations, read.Observation);
        var rejectedEventId = PackageIngestionSafety.RejectedEventId(eventId);
        var accept = package is null || legacyTrendyolHoldCorrection || (isHepsiburada
            ? HepsiburadaPackageStatusReconciliationPolicy.ShouldAcceptStatusObservation(
                package.Status,
                package.StatusOccurredAt,
                target,
                statusAt,
                remotePackage.IsStatusObservation)
            : PackageIngestionSafety.ShouldAccept(package.Status, package.StatusOccurredAt, target, statusAt, remotePackage.RawStatus));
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
            await ApplyUnreadableLines(tenantId, connectionId, platformCode, order.OrderNumber, package, remotePackage, cancellationToken);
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

    // Trendyol's "0" placeholder closed once a real package is read, and n11's split packages linked to their parent.
    private void CloseAndLinkStoredPackages(OrderUpsert upsert)
    {
        var (remote, now, platformCode, isTrendyol, packagesByExternalId) = (upsert.Remote, upsert.Now, upsert.PlatformCode, upsert.IsTrendyol, upsert.PackagesByExternalId);
        if (isTrendyol && remote.Packages.Any(package =>
                !string.IsNullOrWhiteSpace(package.ExternalPackageId)
                && !string.Equals(package.ExternalPackageId.Trim(), "0", StringComparison.Ordinal)))
        {
            foreach (var package in packagesByExternalId.Values)
            {
                // The "0" placeholder Trendyol listed before it created the real package is closed, whatever status it
                // was left in (Awaiting, an old OnHold projection): it never ships and is never reported again.
                if (!TrendyolShipmentPackageStatusPolicy.ShouldClosePlaceholder(package.ExternalPackageId, package.Status, hasAuthoritativePackage: true)) continue;

                package.Status = ShipmentPackageStatus.Cancelled;
                package.UpdatedAt = now;
                package.BumpVersion();
                run.UpdatedCount++;
            }
        }
        // n11 does not name the origin of a split package and a stream page can
        // hold the UnPacked parent without its children (or the reverse); the
        // link is made on the stored packages so it survives across pages.
        if (platformCode == PlatformCodes.N11)
            foreach (var linked in N11OrderMapper.LinkStoredSplitPackages(packagesByExternalId.Values.ToList()))
            {
                linked.UpdatedAt = now;
                if (db.Entry(linked).State != EntityState.Added) linked.BumpVersion();
            }
    }

    // The lines' cancelled, shipped, delivered and returned quantities rebuilt from the package allocations (Hepsiburada's
    // cancelled-before-packing quantity kept), and their cancel time.
    private void ProjectLineQuantities(OrderUpsert upsert)
    {
        var (remote, now, isHepsiburada, existingLines, lines, packagesByExternalId, allocationsByKey) = (upsert.Remote, upsert.Now, upsert.IsHepsiburada, upsert.ExistingLines, upsert.Lines, upsert.PackagesByExternalId, upsert.AllocationsByKey);
        var projectedLineQuantities = PackageLineProjectionPolicy.Recalculate(packagesByExternalId.Values.ToList(), allocationsByKey.Values.ToList(), remote.Packages);
        var cancelledBefore = lines.Values.Distinct().ToDictionary(line => line.Id, line => db.Entry(line).State == EntityState.Added ? (decimal?)null : line.CancelledQuantity);
        foreach (var line in lines.Values)
        {
            if (!projectedLineQuantities.TryGetValue(line.Id, out var projection)) continue;
            line.CancelledQuantity = projection.CancelledQuantity;
            line.ShippedQuantity = projection.ShippedQuantity;
            line.DeliveredQuantity = projection.DeliveredQuantity;
            line.ReturnedQuantity = projection.ReturnedQuantity;
        }
        // A Hepsiburada line cancelled before it was packed has no package to project from: the cancelled quantity
        // Hepsiburada reports is kept (it only grows), also when the read is older than the order.
        if (isHepsiburada)
            foreach (var remoteLine in remote.Lines.Where(x => x.CancelledQuantity > 0))
            {
                var line = lines.GetValueOrDefault(remoteLine.ExternalLineId) ?? HepsiburadaOrderLineMatcher.FindExistingLine(remoteLine, existingLines, remote.Lines);
                if (line is null || projectedLineQuantities.ContainsKey(line.Id)) continue;
                var cancelled = Math.Min(line.OrderedQuantity, remoteLine.CancelledQuantity);
                if (cancelled <= line.CancelledQuantity) continue;
                line.CancelledQuantity = cancelled;
                if (db.Entry(line).State != EntityState.Added) { line.BumpVersion(); run.UpdatedCount++; }
            }
        foreach (var line in lines.Values.Distinct())
            OrderLineCancelTime.Apply(line, cancelledBefore.GetValueOrDefault(line.Id), OrderLineCancelTime.Reported(line.ExternalLineId, remote), now);
    }

    // A Hepsiburada order's amounts rebuilt from its known lines (not while a product line is unreadable).
    private void ProjectHepsiburadaAmounts(OrderUpsert upsert)
    {
        var (tenantId, remote, order, isHepsiburada, lines, packagesByExternalId) = (upsert.TenantId, upsert.Remote, upsert.Order!, upsert.IsHepsiburada, upsert.Lines, upsert.PackagesByExternalId);
        // A Hepsiburada order with a product line the panel could not read keeps the amount Hepsiburada stated: its known
        // lines are not all of it, so summing them would understate the order (UnreadableOrderLines).
        var hasUnreadableLines = isHepsiburada && (remote.Packages.Any(package => package.UnreadableLineCount > 0)
            || packagesByExternalId.Values.Concat(db.ShipmentPackages.Local.Where(x => x.TenantId == tenantId && x.OrderId == order.Id))
                .Any(package => package.Status != ShipmentPackageStatus.Cancelled && package.UnreadableLineCount > 0));
        if (isHepsiburada && !hasUnreadableLines)
        {
            // Cancelled quantities are not part of the order value.
            var knownLineGross = lines.Values.Sum(line => line.UnitPrice * OrderLinePresentationPolicy.ActiveQuantity(line.OrderedQuantity, line.CancelledQuantity));
            if (knownLineGross > 0)
            {
                order.GrossAmount = knownLineGross;
                // The read's discount belongs to the lines it names; their cancelled share is taken off with it.
                var readLines = remote.Lines
                    .Select(remoteLine => lines.GetValueOrDefault(remoteLine.ExternalLineId))
                    .OfType<OrderLine>()
                    .Distinct()
                    .Select(line => (line.UnitPrice, line.OrderedQuantity, line.CancelledQuantity));
                var remainingDiscount = HepsiburadaOrderDiscountPolicy.RemainingDiscount(remote.DiscountAmount, readLines);
                if (remote.DiscountAmount > 0 || order.DiscountAmount == 0) order.DiscountAmount = Math.Min(knownLineGross, remainingDiscount);
                order.NetAmount = Math.Max(0m, knownLineGross - order.DiscountAmount);
            }
        }
    }

    // The order's status from its live packages (Hepsiburada's lifecycle reconciled), and a Trendyol-model order's amounts
    // rebuilt from its stored live packages.
    private void ProjectOrderStatus(OrderUpsert upsert)
    {
        var (tenantId, remote, order, platformCode, isHepsiburada, usesTrendyolPackageStatuses) = (upsert.TenantId, upsert.Remote, upsert.Order!, upsert.PlatformCode, upsert.IsHepsiburada, upsert.UsesTrendyolPackageStatuses);
        var (orderIsFresh, isNewOrder, previousAmounts, lines, packagesByExternalId) = (upsert.OrderIsFresh, upsert.IsNewOrder, upsert.PreviousAmounts, upsert.Lines, upsert.PackagesByExternalId);
        var orderPackages = packagesByExternalId.Values
            .Concat(db.ShipmentPackages.Local.Where(x => x.TenantId == tenantId && x.OrderId == order.Id))
            .GroupBy(package => package.Id)
            .Select(group => group.First())
            .ToList();
        upsert.OrderPackages = orderPackages;
        // Superseded packages (split parents, resent originals) do not decide
        // the order status; while only a split parent is known the order keeps
        // its last status until the child packages are read.
        var statusSources = ShipmentPackageSupersession.StatusSources(orderPackages);
        var acceptedStatuses = statusSources?.ToList() ?? [];
        if (statusSources is not null)
        {
            var derivedStatus = isHepsiburada
                ? HepsiburadaOrderLifecycleStatusPolicy.AggregatePackages(acceptedStatuses)
                : ShipmentPackageStatusPolicy.Aggregate(acceptedStatuses);
            var lifecycleBaseline = acceptedStatuses.Count == 0
                ? HepsiburadaOrderLifecycleStatusPolicy.UnpackagedBaseline(order.DerivedStatus)
                : Wire(derivedStatus);
            // An undelivered package decides the order (Teslim Edilemedi); the order's own lifecycle status does not
            // move it on.
            var hasUndeliveredHepsiburadaPackage = isHepsiburada && acceptedStatuses.Contains(ShipmentPackageStatus.Undelivered);
            if (isHepsiburada && !hasUndeliveredHepsiburadaPackage && HepsiburadaOrderLifecycleStatusPolicy.Reconcile(
                    lifecycleBaseline,
                    remote.LifecycleStatus,
                    lines.Values.Select(line => line.RawStatus)) is { } hepsiburadaStatus)
                derivedStatus = hepsiburadaStatus;
            // Without a package an unknown lifecycle status is reviewed, never left as a new order.
            order.DerivedStatus = isHepsiburada && acceptedStatuses.Count == 0
                && HepsiburadaOrderLifecycleStatusPolicy.UnknownUnpackagedStatus(order.DerivedStatus, isNewOrder, orderIsFresh, remote.LifecycleStatus) is { } unknownStatus
                ? unknownStatus
                : Wire(derivedStatus);
            if (orderIsFresh
                && order.DerivedStatus.Trim().ToUpperInvariant() is not ("DELIVERED" or "CANCELLED" or "RETURNED")
                && OpenOrderLifecyclePolicy.IsHepsiburadaClaimOnlyWithoutPackage(
                    platformCode,
                    acceptedStatuses.Count,
                    lines.Values.Select(line => line.RawStatus),
                    remote.LifecycleStatus))
                order.DerivedStatus = "UNVERIFIED";
        }
        if (usesTrendyolPackageStatuses)
        {
            // A stream page carries one sibling package at a time: the totals
            // are rebuilt from every stored live package, not from the page
            // (also after an older page that still brought a newer package).
            var packagesInRead = remote.Packages.Select(package => package.ExternalPackageId).ToHashSet(StringComparer.Ordinal);
            if (OrderAmountProjectionPolicy.FromPackages(orderPackages, packagesInRead) is { } totals)
                (order.GrossAmount, order.DiscountAmount, order.NetAmount) = totals;
            else if (orderIsFresh && !isNewOrder)
                (order.GrossAmount, order.DiscountAmount, order.NetAmount) = previousAmounts;
        }
    }

    // A Shopify status set by hand holds while the marketplace has not changed the order since.
    private async Task ApplyShopifyManualStatus(OrderUpsert upsert, CancellationToken cancellationToken)
    {
        var (tenantId, order) = (upsert.TenantId, upsert.Order!);
        if (upsert.IsShopify)
        {
            var manualStatus = await db.OrderStatusHistory.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.OrderId == order.Id && x.RawStatus.StartsWith(ShopifyManualStatusPolicy.RawStatusPrefix))
                .OrderByDescending(x => x.OccurredAt)
                .FirstOrDefaultAsync(cancellationToken);
            var remoteStatusAtManual = manualStatus is null ? null : ShopifyManualStatusPolicy.RemoteStatusAt(manualStatus.SourceEventId);
            if (manualStatus is not null && ShopifyManualStatusPolicy.StillHolds(manualStatus.OccurredAt, remoteStatusAtManual, order.LastRemoteModifiedAt, order.DerivedStatus))
            {
                order.DerivedStatus = manualStatus.CanonicalStatus;
                // Still valid after this read: the lists treat a manual status as current while it is not older than
                // the order's last marketplace change. The history is append-only, so the manual row is not moved
                // (moving it was refused at save and dropped the whole page); a new row repeats it at the marketplace's
                // time. It holds here only because the marketplace status is the one the manual row was set against.
                if (manualStatus.OccurredAt < order.LastRemoteModifiedAt && remoteStatusAtManual is not null)
                {
                    var eventId = ShopifyManualStatusPolicy.ReassertedSourceEventId(manualStatus.SourceEventId, remoteStatusAtManual, order.LastRemoteModifiedAt);
                    if (!db.OrderStatusHistory.Local.Any(x => x.OrderId == order.Id && x.SourceEventId == eventId))
                        db.OrderStatusHistory.Add(new OrderStatusHistory
                        {
                            Id = Guid.CreateVersion7(),
                            TenantId = tenantId,
                            OrderId = order.Id,
                            CanonicalStatus = manualStatus.CanonicalStatus,
                            RawStatus = manualStatus.RawStatus,
                            SourceEventId = eventId,
                            OccurredAt = order.LastRemoteModifiedAt,
                            RecordedAt = upsert.Now
                        });
                }
            }
        }
    }

    // The panel stock the order's lines hold (now, or with the page), and the bell's new, cancelled and partly cancelled
    // order notices.
    private async Task ProjectStockAndNotices(OrderUpsert upsert, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId, remote, order, batch, lines, existingLines) = (upsert.TenantId, upsert.ConnectionId, upsert.Remote, upsert.Order!, upsert.Batch, upsert.Lines, upsert.ExistingLines);
        var (isNewOrder, statusBefore, storedCancelledQuantity) = (upsert.IsNewOrder, upsert.StatusBefore, upsert.StoredCancelledQuantity);
        // Every marketplace's order moves panel stock, Shopify's included: a sale on one channel lowers
        // the stock the others are sent.
        if (batch is null)
        {
            await AdoptLateMatchedLineStock(tenantId, connectionId, upsert.LateMatchedLines, cancellationToken);
            await OrderLineCostSnapshot.TakeAsync(db, tenantId, upsert.CostSnapshotLines, cancellationToken);
            await ProjectOrderReservations(tenantId, connectionId, lines.Values.Select(line => (line, remote.LastModifiedAt)).ToList(), cancellationToken);
        }
        else
            batch.ReservationSources.AddRange(lines.Values.Select(line => (line, remote.LastModifiedAt)));
        if (run.NewOrderNotices && NewOrderNoticePolicy.BecameActionable(isNewOrder ? null : statusBefore, order.DerivedStatus))
            await NoteNewlyActionableOrderAsync(tenantId, connectionId, order, cancellationToken);
        else if (run.NewOrderNotices && !isNewOrder)
        {
            if (CancelledOrderNoticePolicy.BecameCancelled(statusBefore, order.DerivedStatus))
                await NoteCancelledOrderAsync(tenantId, connectionId, order, existingLines, whole: true, cancellationToken);
            else if (CancelledOrderNoticePolicy.BecamePartlyCancelled(statusBefore, order.DerivedStatus, storedCancelledQuantity, existingLines.Sum(x => x.CancelledQuantity)))
                await NoteCancelledOrderAsync(tenantId, connectionId, order, existingLines, whole: false, cancellationToken);
        }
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

    // Every marketplace: a record the mapper refused while its order number was readable (AdapterPageIssue.RereadOrderId)
    // joins the re-read list (RejectedOrderRereadPolicy), so it is read again by number instead of being passed over.
    // ISLEYICI-12: one order page of a list read (Trendyol stream and reconcile, Shopify, N11, Pazarama): its orders are
    // counted, its contract issues recorded under the read's key prefix, its refused orders noted for a re-read, and its
    // orders stored. Hepsiburada's paid-order page stores only the orders it may import, so it keeps its own body.
    internal async Task IngestOrderPageAsync(Guid tenantId, Guid connectionId, AdapterPageResult<RemoteOrder> page, string issueKeyPrefix, CancellationToken cancellationToken)
    {
        foreach (var _ in page.Items) TrackReceived();
        foreach (var issue in page.Issues ?? [])
            await RecordIssue(tenantId, $"{issueKeyPrefix}:{connectionId}:{issue.Identity}:{issue.Code}", issue.Code, issue.Message, cancellationToken);
        NoteRefusedOrders(page.Issues);
        await UpsertOrders(tenantId, connectionId, page.Items, cancellationToken);
        await QuarantineRefusedOrdersAsync(tenantId, connectionId, page.Issues, cancellationToken);
    }

    internal void NoteRefusedOrders(IReadOnlyList<AdapterPageIssue>? issues)
    {
        foreach (var issue in issues ?? [])
            if (!string.IsNullOrWhiteSpace(issue.RereadOrderId)) run.RereadOrderIds.Add(issue.RereadOrderId.Trim());
    }

    // Sipariş karantinası: after the page is stored, every order a refusal names that the panel still does not have keeps a
    // row the owner sees (OrderQuarantinePolicy). A refusal without a readable number keeps only its issue.
    internal async Task QuarantineRefusedOrdersAsync(Guid tenantId, Guid connectionId, IReadOnlyList<AdapterPageIssue>? issues, CancellationToken cancellationToken)
    {
        if (!(issues ?? []).Any(issue => !string.IsNullOrWhiteSpace(issue.RereadOrderId))) return;
        await OrderQuarantine.NoteRefusedIssuesAsync(db, tenantId, connectionId, await ConnectionPlatformCode(tenantId, connectionId, cancellationToken), issues, cancellationToken);
    }

    // The split parents of an order (O8): the packages that a package of this read, or one the order already stores,
    // names as its origin.
    private async Task<HashSet<string>> KnownSplitParentIdsAsync(Guid tenantId, Guid connectionId, Order? order, IReadOnlyList<RemotePackage> remotePackages, OrderIngestionBatch? batch, CancellationToken cancellationToken)
    {
        IEnumerable<(string ExternalPackageId, string? OriginExternalPackageId)> stored = [];
        if (order is not null)
            stored = batch?.PackagesByOrder.GetValueOrDefault(order.Id) is { } batchPackages
                ? batchPackages.Values.Select(package => (package.ExternalPackageId, package.OriginExternalPackageId)).ToList()
                : (await db.ShipmentPackages.AsNoTracking()
                    .Where(package => package.TenantId == tenantId && package.ConnectionId == connectionId && package.OrderId == order.Id && package.OriginExternalPackageId != null)
                    .Select(package => new { package.ExternalPackageId, package.OriginExternalPackageId })
                    .ToListAsync(cancellationToken))
                    .Select(package => (package.ExternalPackageId, package.OriginExternalPackageId));
        return SplitParentIds(remotePackages.Select(package => (package.ExternalPackageId, package.OriginExternalPackageId)).Concat(stored));
    }

    internal static HashSet<string> SplitParentIds(IEnumerable<(string ExternalPackageId, string? OriginExternalPackageId)> packages) => packages
        .Where(package => !string.IsNullOrWhiteSpace(package.OriginExternalPackageId) && !string.Equals(package.OriginExternalPackageId, package.ExternalPackageId, StringComparison.Ordinal))
        .Select(package => package.OriginExternalPackageId!)
        .ToHashSet(StringComparer.Ordinal);

    // The package's unreadable product lines as a detailed read found them (RemotePackage.UnreadableLineCount; null: the
    // read does not judge them), the same for every marketplace (UnreadableOrderLines). While lines are unreadable the
    // order carries an open issue that says so; a read that finds every line again clears the count and resolves it, and
    // the line issues the adapters raised for the package (whatever the read: order poll, notification, package list).
    // True when the count changed.
    private async Task<bool> ApplyUnreadableLines(Guid tenantId, Guid connectionId, string? platformCode, string orderNumber, ShipmentPackage package, RemotePackage remote, CancellationToken cancellationToken)
    {
        if (remote.UnreadableLineCount is not { } count) return false;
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
