using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using MarketplaceHub.Infrastructure.Adapters.Trendyol.Mapping;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// ISLEYICI-9 stage 5 step 1 (16 Nov 2026): the order invoice checks (ORDER_INVOICE_RECONCILIATION and its Shopify and
// Hepsiburada types), moved out of the job processor as they were: Trendyol's package reads with the six-hourly sweep,
// the Order V2 batches, the claim-order hydration and the slice budget; Hepsiburada's order details and missing-invoice
// list; the order details of the others. It works for one run of one job (run) on the job's AppDbContext and stores
// what it reads through that run's OrderIngestionService. Reads only: nothing is sent to a marketplace, no invoice is
// made, and a missing invoice field is never taken as "not invoiced" (unknown stays unknown).
internal sealed partial class InvoiceReconciliationService(
    AppDbContext db,
    IssueRecorder issues,
    SyncCursorStore cursors,
    IOrderPort orders,
    IHepsiburadaInvoiceStatusPort hepsiburadaInvoiceStatus,
    IConfiguration configuration,
    TimeProvider timeProvider,
    OrderIngestionService orderIngestion,
    OrderReadService orderRead,
    JobRunContext run)
{
    // What the moved code used from the processor: the same classes and helpers the processor calls.
    private Task RecordIssue(Guid tenantId, string key, string code, string summary, CancellationToken cancellationToken) =>
        issues.RecordAsync(tenantId, key, code, summary, timeProvider.GetUtcNow(), cancellationToken);

    private Task ResolveIssue(Guid tenantId, string key, CancellationToken cancellationToken) =>
        issues.ResolveAsync(tenantId, key, timeProvider.GetUtcNow(), cancellationToken);

    private Task<SyncCursor> Cursor(Guid tenantId, Guid connectionId, string resource, CancellationToken cancellationToken) =>
        cursors.GetAsync(tenantId, connectionId, resource, cancellationToken);

    private AdapterContext Context(Guid tenantId, Guid connectionId, string correlationId, string idempotency) => new(tenantId, connectionId, correlationId, idempotency, timeProvider.GetUtcNow().AddMinutes(2));

    private void TrackRequest() => run.TrackRequest();

    private void TrackReceived() => run.TrackReceived();

    private void TrackResultFailure(AdapterError? error) => run.TrackResultFailure(error);

    private static int ReadBoundedInt(string payloadJson, string propertyName, int fallback, int minimum, int maximum) =>
        JobPayloadReader.BoundedInt(payloadJson, propertyName, fallback, minimum, maximum);

    private Task<string?> ConnectionPlatformCode(Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        orderIngestion.ConnectionPlatformCode(tenantId, connectionId, cancellationToken);

    private Task<bool> UpsertOrder(Guid tenantId, Guid connectionId, RemoteOrder remote, CancellationToken cancellationToken,
        OrderIngestionService.OrderIngestionBatch? batch = null, bool saveChanges = true, bool persistFinancialObservations = false) =>
        orderIngestion.UpsertOrder(tenantId, connectionId, remote, cancellationToken, batch, saveChanges, persistFinancialObservations);

    private Task MergeMarketplaceInvoiceState(ShipmentPackage package, RemotePackage remotePackage, CancellationToken cancellationToken, string? discoverySource = null, bool orderReadUnsaved = false) =>
        orderIngestion.MergeMarketplaceInvoiceState(package, remotePackage, cancellationToken, discoverySource, orderReadUnsaved);

    private Task<OrderLookupHint?> OrderHint(Guid tenantId, Guid connectionId, string externalOrderId, CancellationToken cancellationToken) =>
        orderRead.OrderHint(tenantId, connectionId, externalOrderId, cancellationToken);

    private Task ReadMissingHepsiburadaOrdersAsync(Guid tenantId, Guid connectionId, string correlationId, IEnumerable<(string OrderNumber, string? PackageNumber)> references, CancellationToken cancellationToken) =>
        orderRead.ReadMissingHepsiburadaOrdersAsync(tenantId, connectionId, correlationId, references, cancellationToken);

    private static string? TrendyolWebhookStorefront(string rawPackageJson) => OrderReadService.TrendyolWebhookStorefront(rawPackageJson);

    // A package the invoice check read on its own (Trendyol): its number, the marketplace invoice number and state.
    private void RecordInvoiceRead(ShipmentPackage package, MarketplaceInvoiceStatus before, string? numberBefore)
    {
        if (!run.ReadRecordingEnabled || run.ReadRecordingKind != "INVOICE") return;
        var changed = before != package.MarketplaceInvoiceStatus || !string.Equals(numberBefore, package.MarketplaceInvoiceNumber, StringComparison.Ordinal);
        run.ReadRecorder.Add("INVOICE", new JobReadRecord(package.ExternalPackageId, package.MarketplaceInvoiceNumber, package.MarketplaceInvoiceStatus.ToString(), changed ? JobReadOutcomes.Updated : JobReadOutcomes.Unchanged));
    }

    // The orders one run checks, the cursor position each finished order moves to, and the Trendyol sweep's share of them.
    private sealed class InvoiceCheckBatch
    {
        public List<string> ExternalOrderIds { get; set; } = [];
        public List<string?> CursorAfterOrder { get; set; } = [];
        public SyncCursor? InvoiceCursor { get; set; }
        public SyncCursor? UnresolvedCursor { get; set; }
        public List<string> UnresolvedCursorAfterOrder { get; set; } = [];
        public HashSet<string> SweepOrderIds { get; } = new(StringComparer.Ordinal);
        public bool SweepFinishesWithBatch { get; set; }
    }

    // One run of the check: what it reads, its batch, and what its orders changed or failed so far.
    private sealed class InvoiceCheck(Guid tenantId, Guid connectionId, string correlationId, Guid? jobId, bool isShopify, bool isHepsiburada, bool isTrendyol, InvoiceCheckBatch batch)
    {
        public Guid TenantId => tenantId;
        public Guid ConnectionId => connectionId;
        public string CorrelationId => correlationId;
        public Guid? JobId => jobId;
        public bool IsShopify => isShopify;
        public bool IsHepsiburada => isHepsiburada;
        public bool IsTrendyol => isTrendyol;
        public InvoiceCheckBatch Batch => batch;
        public HashSet<string> HepsiburadaInvoiceStatusUnavailable { get; } = new(StringComparer.Ordinal);
        public IReadOnlySet<Guid> BatchObservedPackages { get; set; } = new HashSet<Guid>();
        public object[] KeptCursors { get; set; } = [];
        public int TotalOrders => batch.ExternalOrderIds.Count;
        public int ChangedOrders { get; set; }
        // Whether the order being read had its invoice state read fail (a counted adapter failure of that read; the
        // opportunistic hydration of a claim-built order before it does not count).
        public bool CurrentOrderFailed { get; set; }
        // The marketplace's gateway turned the run away (JobRunContext.StopsAtGateway): the orders left keep their place in the rotation.
        public bool StoppedAtGateway { get; set; }
    }

    // Unfinished: a Trendyol run stopped at its slice budget with orders left; it continues shortly. FailedOrders: the orders
    // of this run whose invoice state read failed (a counted adapter failure; a NotFound the check keeps quiet, or a failed
    // hydration of a claim-built order, is not one), out of
    // CheckedOrders. A run with any is partial (InvoiceCheckRun.Result), not a plain success.
    internal async Task<InvoiceCheckRun> ReconcileOrderInvoices(Guid tenantId, Guid connectionId, string payloadJson, string correlationId, Guid? jobId, CancellationToken cancellationToken)
    {
        var platformCode = await ConnectionPlatformCode(tenantId, connectionId, cancellationToken);
        var isShopify = platformCode == PlatformCodes.Shopify;
        var isHepsiburada = platformCode == PlatformCodes.Hepsiburada;
        var isTrendyol = platformCode == PlatformCodes.Trendyol;
        var batchSize = ReadBoundedInt(payloadJson, "batchSize", 50, 1, 250);
        var now = timeProvider.GetUtcNow();
        var batch = await SelectInvoiceCheckBatchAsync(tenantId, connectionId, TargetedOrderId(payloadJson), isHepsiburada, isTrendyol, batchSize, now, cancellationToken);
        var check = new InvoiceCheck(tenantId, connectionId, correlationId, jobId, isShopify, isHepsiburada, isTrendyol, batch)
        {
            // A rolled-back checkpoint keeps the positions it moved, so the retry and the next save carry them.
            KeptCursors = [.. new object?[] { batch.InvoiceCursor, batch.UnresolvedCursor }.OfType<object>()]
        };
        check.BatchObservedPackages = isTrendyol && batch.SweepOrderIds.Count > 0
            ? await ReadTrendyolSweepPackageBatches(tenantId, connectionId, correlationId, batch.SweepOrderIds, now, cancellationToken)
            : [];
        var totalOrders = check.TotalOrders;
        // The orders whose invoice state could not be read, as their own issues stood before this run (UnreadableOrderKeysAsync).
        var unreadableBefore = await UnreadableOrderKeysAsync(tenantId, connectionId, isTrendyol, now, retire: false, cancellationToken);
        // A Trendyol package lookup can scan the order stream page by page, so one order may take
        // minutes. The batch stops within its time budget and every finished order is checkpointed,
        // so a long batch neither hits the worker timeout nor repeats the same orders forever.
        var timeBudget = isTrendyol
            ? TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("MarketplaceSync:OrderInvoiceReconciliation:TrendyolSliceSeconds", 30), 10, 840))
            : TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("MarketplaceSync:OrderInvoiceReconciliation:TimeBudgetSeconds", 600), 30, 840));
        var batchStartedAt = timeProvider.GetUtcNow();
        await UpdateOrderInvoiceReconciliationProgressAsync(
            tenantId,
            jobId,
            0,
            totalOrders,
            totalOrders == 0 ? 100 : 0,
            totalOrders == 0 ? "Kontrol edilecek sipariş bulunamadı" : $"0 / {TurkishNumber.Count(totalOrders)} sipariş kontrol edildi",
            cancellationToken);

        var (processedOrders, failedOrders, stoppedByTimeBudget) = await RunInvoiceCheckLoopAsync(check, timeBudget, batchStartedAt, cancellationToken);
        var newlyFailed = await FinishInvoiceCheckAsync(check, processedOrders, stoppedByTimeBudget, now, unreadableBefore, cancellationToken);
        return new InvoiceCheckRun(isTrendyol && stoppedByTimeBudget, failedOrders, processedOrders, newlyFailed);
    }

    // The order a check was asked for alone (the order page's own check), when the payload names one.
    private static Guid? TargetedOrderId(string payloadJson)
    {
        Guid? targetedOrderId = null;
        try
        {
            using var payload = JsonDocument.Parse(payloadJson);
            if (payload.RootElement.TryGetProperty("targetOrderId", out var targetOrderElement)
                && targetOrderElement.ValueKind == JsonValueKind.String
                && targetOrderElement.TryGetGuid(out var parsedTargetOrderId))
                targetedOrderId = parsedTargetOrderId;
        }
        catch (JsonException)
        {
            // The normal scheduled payload is valid and has no targetOrderId.
        }
        return targetedOrderId;
    }

    // The run's orders: the one asked for, or a batch by the platform's own rotation.
    private async Task<InvoiceCheckBatch> SelectInvoiceCheckBatchAsync(Guid tenantId, Guid connectionId, Guid? targetedOrderId, bool isHepsiburada, bool isTrendyol, int batchSize, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var eligibleOrders = targetedOrderId is { } requestedOrderId
            ? db.Orders.AsNoTracking().Where(order => order.TenantId == tenantId
                && order.ConnectionId == connectionId
                && order.Id == requestedOrderId
                && order.ExternalOrderId != null
                && !DashboardMetricPolicy.InvoiceExcludedOrderStatuses.Contains(order.DerivedStatus)
                && db.ShipmentPackages.Any(package => package.TenantId == tenantId
                    && package.ConnectionId == connectionId
                    && package.OrderId == order.Id
                    && package.Status != ShipmentPackageStatus.Cancelled))
            : DueInvoiceReconciliationOrders(tenantId, connectionId, now);
        var batch = new InvoiceCheckBatch();
        if (targetedOrderId is not null)
        {
            batch.ExternalOrderIds = await eligibleOrders.OrderBy(order => order.Id)
                .Select(order => order.ExternalOrderId)
                .Take(1)
                .ToListAsync(cancellationToken);
        }
        else if (isHepsiburada)
            await SelectHepsiburadaBatchAsync(batch, eligibleOrders, tenantId, connectionId, batchSize, cancellationToken);
        else if (isTrendyol)
            await SelectTrendyolBatchAsync(batch, tenantId, connectionId, batchSize, now, cancellationToken);
        else
            await SelectRotatingBatchAsync(batch, eligibleOrders, tenantId, connectionId, batchSize, cancellationToken);
        return batch;
    }

    private async Task SelectHepsiburadaBatchAsync(InvoiceCheckBatch batch, IQueryable<Order> eligibleOrders, Guid tenantId, Guid connectionId, int batchSize, CancellationToken cancellationToken)
    {
        // Order detail is the only documented source for hasInvoice. Rotate
        // by immutable order ID: UpdatedAt changes during every upsert and
        // would move reconciled orders ahead of the cursor indefinitely.
        batch.InvoiceCursor = await Cursor(tenantId, connectionId, "ORDER_INVOICE_RECONCILIATION", cancellationToken);
        var afterOrderId = HepsiburadaInvoiceReconciliationBatchPolicy.ReadCursor(batch.InvoiceCursor.OpaqueCursor)?.OrderId;
        var afterCursorQuery = eligibleOrders;
        if (afterOrderId is { } cursorOrderId)
            afterCursorQuery = afterCursorQuery.Where(order => order.Id.CompareTo(cursorOrderId) > 0);
        var afterCursor = await afterCursorQuery
            .OrderBy(order => order.Id)
            .Select(order => new HepsiburadaInvoiceOrderCandidate(order.Id, order.ExternalOrderId))
            .Take(batchSize)
            .ToListAsync(cancellationToken);

        IReadOnlyCollection<HepsiburadaInvoiceOrderCandidate> wrapped = [];
        if (afterOrderId is { } wrapOrderId && afterCursor.Count < batchSize)
        {
            wrapped = await eligibleOrders
                .Where(order => order.Id.CompareTo(wrapOrderId) <= 0)
                .OrderBy(order => order.Id)
                .Select(order => new HepsiburadaInvoiceOrderCandidate(order.Id, order.ExternalOrderId))
                .Take(batchSize - afterCursor.Count)
                .ToListAsync(cancellationToken);
        }

        var selected = HepsiburadaInvoiceReconciliationBatchPolicy.Select(afterCursor, wrapped, batchSize);
        batch.ExternalOrderIds = selected.Select(candidate => candidate.ExternalOrderId).ToList();
        batch.CursorAfterOrder = selected.Select(HepsiburadaInvoiceReconciliationBatchPolicy.WriteCursor).ToList<string?>();
    }

    private async Task SelectTrendyolBatchAsync(InvoiceCheckBatch batch, Guid tenantId, Guid connectionId, int batchSize, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // Orders whose local invoice still waits for its confirmation are read on every run. The other
        // shipped or delivered packages still uninvoiced on Trendyol are read in one sweep
        // every six hours; the sweep keeps its position, so a cut-short run resumes it.
        // Scan 25 Nov 2026 (A-3): the waiting orders rotate on their own cursor (the run's
        // ORDER_INVOICE_RECONCILIATION row, as on the other platforms) and wrap at the end, so more than
        // a batch of them no longer keeps the same first orders. While a sweep is due they take at most
        // the batch less TrendyolInvoiceReconciliationPolicy.SweepReservedSlots, so a long waiting list never
        // leaves the sweep without room; otherwise they take the whole batch.
        var invoiceCursor = batch.InvoiceCursor = await Cursor(tenantId, connectionId, TrendyolInvoiceReconciliationPolicy.SweepCursorResource, cancellationToken);
        var sweepDue = TrendyolInvoiceReconciliationPolicy.SweepDue(invoiceCursor.OpaqueCursor, invoiceCursor.LastSuccessAt, now);
        var unresolvedLimit = TrendyolInvoiceReconciliationPolicy.WaitingLimit(batchSize, sweepDue);
        var unresolvedCursor = batch.UnresolvedCursor = await Cursor(tenantId, connectionId, "ORDER_INVOICE_RECONCILIATION", cancellationToken);
        var unresolvedAfterOrderId = OrderInvoiceReconciliationBatchPolicy.ReadCursor(unresolvedCursor.OpaqueCursor);
        var unresolvedQuery = TrendyolUnresolvedInvoiceOrders(tenantId, connectionId);
        var unresolvedAfterCursorQuery = unresolvedQuery;
        if (unresolvedAfterOrderId is { } unresolvedCursorOrderId)
            unresolvedAfterCursorQuery = unresolvedAfterCursorQuery.Where(order => order.Id.CompareTo(unresolvedCursorOrderId) > 0);
        var unresolvedAfterCursor = await unresolvedAfterCursorQuery
            .OrderBy(order => order.Id)
            .Select(order => new OrderInvoiceReconciliationCandidate(order.Id, order.ExternalOrderId))
            .Take(unresolvedLimit)
            .ToListAsync(cancellationToken);
        IReadOnlyCollection<OrderInvoiceReconciliationCandidate> unresolvedWrapped = [];
        if (unresolvedAfterOrderId is { } unresolvedWrapOrderId && unresolvedAfterCursor.Count < unresolvedLimit)
        {
            unresolvedWrapped = await unresolvedQuery
                .Where(order => order.Id.CompareTo(unresolvedWrapOrderId) <= 0)
                .OrderBy(order => order.Id)
                .Select(order => new OrderInvoiceReconciliationCandidate(order.Id, order.ExternalOrderId))
                .Take(unresolvedLimit - unresolvedAfterCursor.Count)
                .ToListAsync(cancellationToken);
        }
        var unresolved = OrderInvoiceReconciliationBatchPolicy.Select(unresolvedAfterCursor, unresolvedWrapped, unresolvedLimit);
        batch.ExternalOrderIds = unresolved.Select(candidate => candidate.ExternalOrderId).ToList();
        batch.CursorAfterOrder = unresolved.Select(_ => (string?)null).ToList();
        batch.UnresolvedCursorAfterOrder = unresolved.Select(candidate => OrderInvoiceReconciliationBatchPolicy.WriteCursor(candidate.OrderId)).ToList();
        var sweepRoom = batchSize - unresolved.Count;
        if (sweepRoom > 0 && sweepDue)
        {
            var unresolvedIds = unresolved.Select(candidate => candidate.OrderId).ToList();
            var sweepQuery = TrendyolInvoiceSweepOrders(tenantId, connectionId, now).Where(order => !unresolvedIds.Contains(order.Id));
            if (OrderInvoiceReconciliationBatchPolicy.ReadCursor(invoiceCursor.OpaqueCursor) is { } sweepPosition)
                sweepQuery = sweepQuery.Where(order => order.Id.CompareTo(sweepPosition) > 0);
            var sweep = await sweepQuery
                .OrderBy(order => order.Id)
                .Select(order => new OrderInvoiceReconciliationCandidate(order.Id, order.ExternalOrderId))
                .Take(sweepRoom)
                .ToListAsync(cancellationToken);
            foreach (var candidate in sweep)
            {
                batch.ExternalOrderIds.Add(candidate.ExternalOrderId);
                batch.CursorAfterOrder.Add(OrderInvoiceReconciliationBatchPolicy.WriteCursor(candidate.OrderId));
                batch.SweepOrderIds.Add(candidate.ExternalOrderId);
            }
            batch.SweepFinishesWithBatch = sweep.Count < sweepRoom;
        }
    }

    private async Task SelectRotatingBatchAsync(InvoiceCheckBatch batch, IQueryable<Order> eligibleOrders, Guid tenantId, Guid connectionId, int batchSize, CancellationToken cancellationToken)
    {
        // Unknown Trendyol/Shopify invoice payloads cannot be advanced by
        // MarketplaceInvoiceObservedAt. Rotate on stable order IDs so one
        // unchanged first page cannot starve the rest of the catalog.
        batch.InvoiceCursor = await Cursor(tenantId, connectionId, "ORDER_INVOICE_RECONCILIATION", cancellationToken);
        var afterOrderId = OrderInvoiceReconciliationBatchPolicy.ReadCursor(batch.InvoiceCursor.OpaqueCursor);
        var afterCursorQuery = eligibleOrders;
        if (afterOrderId is { } cursorOrderId)
            afterCursorQuery = afterCursorQuery.Where(order => order.Id.CompareTo(cursorOrderId) > 0);
        var afterCursor = await afterCursorQuery
            .OrderBy(order => order.Id)
            .Select(order => new OrderInvoiceReconciliationCandidate(order.Id, order.ExternalOrderId))
            .Take(batchSize)
            .ToListAsync(cancellationToken);

        IReadOnlyCollection<OrderInvoiceReconciliationCandidate> wrapped = [];
        if (afterOrderId is { } wrapOrderId && afterCursor.Count < batchSize)
        {
            wrapped = await eligibleOrders
                .Where(order => order.Id.CompareTo(wrapOrderId) <= 0)
                .OrderBy(order => order.Id)
                .Select(order => new OrderInvoiceReconciliationCandidate(order.Id, order.ExternalOrderId))
                .Take(batchSize - afterCursor.Count)
                .ToListAsync(cancellationToken);
        }

        var selected = OrderInvoiceReconciliationBatchPolicy.Select(afterCursor, wrapped, batchSize);
        batch.ExternalOrderIds = selected.Select(candidate => candidate.ExternalOrderId).ToList();
        batch.CursorAfterOrder = selected.Select(candidate => OrderInvoiceReconciliationBatchPolicy.WriteCursor(candidate.OrderId)).ToList<string?>();
    }

    // One order's invoice state: Trendyol's packages, or the order detail of the others.
    private async Task ReconcileOrderInvoiceAsync(InvoiceCheck check, string externalOrderId, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId, correlationId) = (check.TenantId, check.ConnectionId, check.CorrelationId);
        if (check.IsTrendyol)
        {
            // Historical return claims can create a deliberately partial
            // order projection. Hydrate those rows from the full read-only
            // order contract before reconciling package invoice data.
            if (!await HydrateTrendyolReturnClaimOrder(tenantId, connectionId, externalOrderId, correlationId, cancellationToken))
                return;
            var failuresBefore = run.FailedCount;
            await ReconcileTrendyolPackageInvoices(tenantId, connectionId, externalOrderId, correlationId, check.Batch.SweepOrderIds.Contains(externalOrderId), check.BatchObservedPackages, cancellationToken);
            if (run.FailedCount > failuresBefore) check.CurrentOrderFailed = true;
            return;
        }

        TrackRequest();
        var result = await orders.GetAsync(Context(tenantId, connectionId, correlationId, $"order-invoice-reconciliation:{externalOrderId}"), externalOrderId, cancellationToken);
        if (!result.IsSuccess)
        {
            if (result.Error?.Class != AdapterErrorClass.NotFound) TrackResultFailure(result.Error);
            else run.TrackAnswered();
            // NotFound too: the order's invoice state stays unread (it keeps its issue below).
            check.CurrentOrderFailed = true;
            await RecordIssue(tenantId, $"order-invoice-reconciliation:{connectionId}:{externalOrderId}", result.Error!.Code,
                $"Siparişin pazaryeri fatura durumu yenilenemedi; sonraki otomatik taramada tekrar denenecek. {result.Error.SafeMessage}", cancellationToken);
            return;
        }

        TrackReceived();
        var updatedBefore = run.UpdatedCount;
        if (check.IsHepsiburada && !await MergeHepsiburadaOrderInvoiceState(tenantId, connectionId, result.Value!, cancellationToken))
            check.HepsiburadaInvoiceStatusUnavailable.Add(externalOrderId);
        await UpsertOrder(tenantId, connectionId, result.Value!, cancellationToken, persistFinancialObservations: check.IsShopify);
        // "İşlenen" counts orders, not rows: one order read once is processed once, however many of its rows moved.
        if (run.UpdatedCount > updatedBefore) check.ChangedOrders++;
        await ResolveIssue(tenantId, $"order-invoice-reconciliation:{connectionId}:{externalOrderId}", cancellationToken);
    }

    // The batch's orders one by one within the time budget, each checkpointed with its cursor position.
    private async Task<(int ProcessedOrders, int FailedOrders, bool StoppedByTimeBudget)> RunInvoiceCheckLoopAsync(InvoiceCheck check, TimeSpan timeBudget, DateTimeOffset batchStartedAt, CancellationToken cancellationToken)
    {
        var (batch, isTrendyol, totalOrders) = (check.Batch, check.IsTrendyol, check.TotalOrders);
        var externalOrderIds = batch.ExternalOrderIds;
        var processedOrders = 0;
        var failedOrders = 0;
        var stoppedByTimeBudget = false;
        for (var index = 0; index < externalOrderIds.Count; index++)
        {
            if (processedOrders > 0 && timeProvider.GetUtcNow() - batchStartedAt >= timeBudget)
            {
                stoppedByTimeBudget = true;
                break;
            }
            if (processedOrders > 0 && run.StopsAtGateway(db, check.TenantId))
            {
                check.StoppedAtGateway = true;
                break;
            }

            check.CurrentOrderFailed = false;
            try
            {
                await ReconcileOrderInvoiceAsync(check, externalOrderIds[index], cancellationToken);
            }
            finally
            {
                processedOrders++;
                if (!cancellationToken.IsCancellationRequested)
                {
                    var percent = totalOrders == 0 ? 100 : Math.Min(99, (int)Math.Floor(processedOrders * 100d / totalOrders));
                    await UpdateOrderInvoiceReconciliationProgressAsync(
                        check.TenantId,
                        check.JobId,
                        processedOrders,
                        totalOrders,
                        percent,
                        $"{TurkishNumber.Count(processedOrders)} / {TurkishNumber.Count(totalOrders)} sipariş kontrol edildi",
                        cancellationToken,
                        isTrendyol ? null : check.ChangedOrders);
                }
            }

            // Checkpoint: the finished order's changes and the cursor position are saved together.
            var checkpointSaved = true;
            var cursorMoved = false;
            if (batch.InvoiceCursor is not null && index < batch.CursorAfterOrder.Count && batch.CursorAfterOrder[index] is { } position)
            {
                SyncCursorWrites.SetCursor(batch.InvoiceCursor, position);
                batch.InvoiceCursor.BumpVersion();
                cursorMoved = true;
            }
            if (batch.UnresolvedCursor is not null && index < batch.UnresolvedCursorAfterOrder.Count)
            {
                SyncCursorWrites.SetCursor(batch.UnresolvedCursor, batch.UnresolvedCursorAfterOrder[index]);
                batch.UnresolvedCursor.BumpVersion();
                cursorMoved = true;
            }
            if (cursorMoved || isTrendyol)
                checkpointSaved = await SaveOrderInvoiceCheckpointAsync(isTrendyol, cancellationToken, check.KeptCursors);

            // A newer write landed on this order's invoice rows meanwhile: read the order once more against it.
            if (!checkpointSaved && !cancellationToken.IsCancellationRequested)
            {
                await ReconcileOrderInvoiceAsync(check, externalOrderIds[index], cancellationToken);
                await SaveOrderInvoiceCheckpointAsync(isTrendyol, cancellationToken, check.KeptCursors);
            }
            if (check.CurrentOrderFailed) failedOrders++;
        }
        return (processedOrders, failedOrders, stoppedByTimeBudget);
    }

    // After the batch: Hepsiburada's missing-invoice list, the end of a finished Trendyol sweep, the last saves, the
    // unreadable orders' summary and the final progress. True when an order newly joined the unreadable ones.
    private async Task<bool> FinishInvoiceCheckAsync(InvoiceCheck check, int processedOrders, bool stoppedByTimeBudget, DateTimeOffset now, HashSet<string> unreadableBefore, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId, isTrendyol, invoiceCursor, totalOrders) = (check.TenantId, check.ConnectionId, check.IsTrendyol, check.Batch.InvoiceCursor, check.TotalOrders);
        if (check.IsHepsiburada)
        {
            // The missing-invoice list is read every run: it also names orders the panel lacks. Its notice closes only on a complete read of it.
            await ReconcileHepsiburadaMissingInvoiceStatuses(tenantId, connectionId, check.CorrelationId, check.HepsiburadaInvoiceStatusUnavailable, cancellationToken);
        }

        // The sweep is complete once its last orders are read; the next one starts six hours later.
        if (isTrendyol && invoiceCursor is not null && check.Batch.SweepFinishesWithBatch && !stoppedByTimeBudget && !check.StoppedAtGateway && !cancellationToken.IsCancellationRequested)
        {
            SyncCursorWrites.SetCursor(invoiceCursor, null);
            SyncCursorWrites.MarkSuccess(invoiceCursor, timeProvider.GetUtcNow());
            invoiceCursor.BumpVersion();
        }

        if (invoiceCursor is not null || isTrendyol)
            await SaveOrderInvoiceCheckpointAsync(isTrendyol, cancellationToken, check.KeptCursors);
        var newlyFailed = false;
        if (!cancellationToken.IsCancellationRequested)
        {
            newlyFailed = await NoteUnreadableOrdersAsync(tenantId, connectionId, isTrendyol, now, unreadableBefore, cancellationToken);
            await SaveOrderInvoiceCheckpointAsync(isTrendyol, cancellationToken, check.KeptCursors);
        }

        await UpdateOrderInvoiceReconciliationProgressAsync(
            tenantId,
            check.JobId,
            processedOrders,
            totalOrders,
            100,
            totalOrders == 0
                ? "Kontrol edilecek sipariş bulunamadı"
                : stoppedByTimeBudget
                    ? $"{TurkishNumber.Count(processedOrders)} / {TurkishNumber.Count(totalOrders)} sipariş kontrol edildi; süre sınırı nedeniyle kalanlar sonraki taramada"
                : check.StoppedAtGateway
                    ? $"{TurkishNumber.Count(processedOrders)} / {TurkishNumber.Count(totalOrders)} sipariş kontrol edildi; pazaryeri istekleri geri çevirdiği için kalanlar sonraki taramada"
                    : $"{TurkishNumber.Count(totalOrders)} / {TurkishNumber.Count(totalOrders)} sipariş kontrol edildi",
            cancellationToken,
            isTrendyol ? null : check.ChangedOrders);
        return newlyFailed;
    }

    // Owner, 4 Dec 2026: an order the check keeps failing to read must not raise a problem on every run. Each such order keeps
    // its own issue (opened on a failed read, closed on the next good one); the connection gets ONE summary issue over them
    // (UnreadableIssueKey): opened or counted again (OccurrenceCount, LastSeenAt) while any is open, closed by itself once none
    // is. Only the summary is a problem record (UnreadableIssueKind; the per-order issues carry no kind), so a counter counts
    // the set once. An order the check no longer reads (cancelled, out of its window, settled) leaves the set and its issue is
    // resolved. The bell (OperationalIssueAlerts) rings when it opens and when an order joins it. A run with single failed orders succeeds
    // (the check works); a run in which every order read failed and some newly fails is a failure (TotalFailure).
    internal static string UnreadableIssueKey(Guid connectionId) => $"order-invoice-reconciliation-unreadable:{connectionId:N}";

    internal const string UnreadableIssueKind = OperationalIssueKinds.InvoiceReadFailing;

    // The open issues of orders whose invoice state could not be read and that the check still reads: the per-order read
    // issues of this check (HB, Shopify: order-invoice-reconciliation:{connection}:{order}; Trendyol:
    // trendyol-invoice-package-read:{connection}:{package}). Not the Hepsiburada contract issue, and not a Trendyol package
    // outside every readable window (its state is unknown and shown on the invoice screen; no read can fix it). retire: the
    // issues of orders the check no longer reads are resolved.
    private async Task<HashSet<string>> UnreadableOrderKeysAsync(Guid tenantId, Guid connectionId, bool isTrendyol, DateTimeOffset now, bool retire, CancellationToken cancellationToken)
    {
        var orderPrefix = $"order-invoice-reconciliation:{connectionId}:";
        var packagePrefix = $"trendyol-invoice-package-read:{connectionId}:";
        var contractKey = $"order-invoice-reconciliation:{connectionId}:invoice-status-contract";
        bool Counts(OperationalIssue issue) =>
            (issue.DedupeKey.StartsWith(orderPrefix, StringComparison.Ordinal) || issue.DedupeKey.StartsWith(packagePrefix, StringComparison.Ordinal))
            && issue.DedupeKey != contractKey && issue.Code != TrendyolHttpClient.PackageNotAddressableCode;
        var stored = await db.OperationalIssues.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Status != IssueStatus.Resolved && (x.DedupeKey.StartsWith(orderPrefix) || x.DedupeKey.StartsWith(packagePrefix)))
            .ToListAsync(cancellationToken);
        var keys = stored.Where(Counts).Select(x => x.DedupeKey).ToHashSet(StringComparer.Ordinal);
        // What this run changed and has not saved yet wins over the stored row.
        foreach (var local in db.OperationalIssues.Local.Where(x => x.TenantId == tenantId))
        {
            if (local.Status != IssueStatus.Resolved && Counts(local)) keys.Add(local.DedupeKey);
            else keys.Remove(local.DedupeKey);
        }
        if (keys.Count == 0) return keys;

        var orderIds = keys.Where(key => key.StartsWith(orderPrefix, StringComparison.Ordinal)).Select(key => key[orderPrefix.Length..]).ToArray();
        var packageIds = keys.Where(key => key.StartsWith(packagePrefix, StringComparison.Ordinal))
            .Select(key => Guid.TryParse(key[packagePrefix.Length..], out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).ToArray();
        var readOrders = orderIds.Length == 0 ? [] : await db.Orders.AsNoTracking()
            .Where(order => order.TenantId == tenantId && order.ConnectionId == connectionId && orderIds.Contains(order.ExternalOrderId)
                && !DashboardMetricPolicy.InvoiceExcludedOrderStatuses.Contains(order.DerivedStatus)
                && db.ShipmentPackages.Any(package => package.TenantId == tenantId && package.ConnectionId == connectionId && package.OrderId == order.Id && package.Status != ShipmentPackageStatus.Cancelled))
            .Select(order => order.ExternalOrderId)
            .ToListAsync(cancellationToken);
        List<Guid> readPackages = [];
        if (packageIds.Length > 0 && isTrendyol)
        {
            var unresolved = TrendyolUnresolvedInvoiceOrders(tenantId, connectionId).Select(order => order.Id);
            var sweep = TrendyolInvoiceSweepOrders(tenantId, connectionId, now).Select(order => order.Id);
            readPackages = await db.ShipmentPackages.AsNoTracking()
                .Where(package => package.TenantId == tenantId && package.ConnectionId == connectionId && packageIds.Contains(package.Id)
                    && package.Status != ShipmentPackageStatus.Cancelled
                    && (unresolved.Contains(package.OrderId) || sweep.Contains(package.OrderId) && TrendyolInvoiceReconciliationPolicy.SweepStatuses.Contains(package.Status) && package.MarketplaceInvoiceStatus != MarketplaceInvoiceStatus.Invoiced))
                .Select(package => package.Id)
                .ToListAsync(cancellationToken);
        }
        var stillRead = readOrders.Select(id => orderPrefix + id).Concat(readPackages.Select(id => packagePrefix + id)).ToHashSet(StringComparer.Ordinal);
        foreach (var gone in keys.Where(key => !stillRead.Contains(key)).ToList())
        {
            keys.Remove(gone);
            if (retire) await ResolveIssue(tenantId, gone, cancellationToken);
        }
        return keys;
    }

    // Says whether orders newly failed (an order joined the set).
    private async Task<bool> NoteUnreadableOrdersAsync(Guid tenantId, Guid connectionId, bool isTrendyol, DateTimeOffset now, IReadOnlySet<string> before, CancellationToken cancellationToken)
    {
        var after = await UnreadableOrderKeysAsync(tenantId, connectionId, isTrendyol, now, retire: true, cancellationToken);
        var key = UnreadableIssueKey(connectionId);
        if (after.Count == 0)
        {
            await ResolveIssue(tenantId, key, cancellationToken);
            return false;
        }
        var existing = db.OperationalIssues.Local.FirstOrDefault(x => x.TenantId == tenantId && x.DedupeKey == key)
            ?? await db.OperationalIssues.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.DedupeKey == key, cancellationToken);
        var wasOpen = existing is not null && existing.Status != IssueStatus.Resolved;
        await RecordIssue(tenantId, key, InvoiceCheckRun.PartialFailureCode,
            $"{TurkishNumber.Count(after.Count)} siparişin pazaryeri fatura durumu okunamıyor; panel her kontrolde yeniden dener, okuma düzelince bu kayıt kendiliğinden kapanır. Ayrıntı siparişlerin kendi sorun kayıtlarında.", cancellationToken);
        if (db.OperationalIssues.Local.FirstOrDefault(x => x.TenantId == tenantId && x.DedupeKey == key) is { } issue)
        {
            issue.ConnectionId ??= connectionId;
            issue.Kind ??= UnreadableIssueKind;
            issue.Subject ??= MarketplaceJobTypes.OrderInvoiceReconciliation;
        }
        // An order joining an open set is a new failure: it counts as an open (the bell rings again, an owner's "Görüldü"
        // goes), as OperationalIssueAlerts reads it. A first open or a reopen counts by itself (IssueRecorder).
        var joined = after.Except(before).Any();
        if (joined && wasOpen && db.OperationalIssues.Local.FirstOrDefault(x => x.TenantId == tenantId && x.DedupeKey == key) is { } open)
            SeenMarks.UndoneByNewFailure(open);
        return joined;
    }

    private IQueryable<Order> DueInvoiceReconciliationOrders(Guid tenantId, Guid connectionId, DateTimeOffset now)
    {
        // Not invoiced, unknown or a local invoice still waiting: every run. Invoiced and settled: once a day.
        var confirmedCheckCutoff = now - MarketplaceInvoiceReconciliationCadencePolicy.ConfirmedInterval;

        return db.Orders.AsNoTracking()
            .Where(order => order.TenantId == tenantId
                && order.ConnectionId == connectionId
                && !DashboardMetricPolicy.InvoiceExcludedOrderStatuses.Contains(order.DerivedStatus))
            .Where(order => db.ShipmentPackages.Any(package => package.TenantId == tenantId
                && package.ConnectionId == connectionId
                && package.OrderId == order.Id
                && package.Status != ShipmentPackageStatus.Cancelled
                && (package.MarketplaceInvoiceStatus != MarketplaceInvoiceStatus.Invoiced
                    || db.Invoices.Any(invoice => invoice.TenantId == tenantId
                        && invoice.OrderId == order.Id
                        && invoice.OriginalInvoiceId == null
                        && invoice.SequencePurpose == "SALE"
                        && (invoice.Status != InvoiceStatus.Completed
                            || db.MarketplaceDeliveryStates.Any(state => state.TenantId == tenantId
                                && state.InvoiceId == invoice.Id
                                && state.PackageId == package.Id
                                && state.Status != "CONFIRMED")
                            || !db.MarketplaceDeliveryStates.Any(state => state.TenantId == tenantId
                                && state.InvoiceId == invoice.Id
                                && state.PackageId == package.Id)
                                && !db.MarketplaceDeliveries.Any(attempt => attempt.TenantId == tenantId
                                    && attempt.InvoiceId == invoice.Id
                                    && attempt.PackageId == package.Id
                                    && attempt.Status == "CONFIRMED")))
                    || package.MarketplaceInvoiceObservedAt == null
                    || package.MarketplaceInvoiceObservedAt <= confirmedCheckCutoff)));
    }

    // The sweep's packages of the last month are read through Order V2 fifty at a time; the
    // per-order pass then reads only what the batches did not return (and older packages).
    private async Task<HashSet<Guid>> ReadTrendyolSweepPackageBatches(Guid tenantId, Guid connectionId, string correlationId, IReadOnlySet<string> sweepOrderIds, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var observed = new HashSet<Guid>();
        var orderIds = sweepOrderIds.ToList();
        var v2Cutoff = now - TrendyolLookupPolicy.V2History;
        var packages = await (from package in db.ShipmentPackages.AsNoTracking()
                              join order in db.Orders.AsNoTracking()
                                  on new { package.TenantId, package.OrderId } equals new { order.TenantId, OrderId = order.Id }
                              where package.TenantId == tenantId && package.ConnectionId == connectionId
                                  && orderIds.Contains(order.ExternalOrderId)
                                  && order.OrderedAt >= v2Cutoff
                                  && TrendyolInvoiceReconciliationPolicy.SweepStatuses.Contains(package.Status)
                                  && package.MarketplaceInvoiceStatus != MarketplaceInvoiceStatus.Invoiced
                                  // A "0" placeholder cannot be read by its number and several orders hold it.
                                  && package.ExternalPackageId != ShipmentPackageSupersession.PlaceholderExternalId
                              select new { package.Id, package.ExternalPackageId, order.OrderedAt, order.StoreFrontCode })
            .ToListAsync(cancellationToken);
        var localIds = packages.ToDictionary(package => package.ExternalPackageId, package => package.Id, StringComparer.Ordinal);
        foreach (var (packageIds, hint) in TrendyolLookupPolicy.PackageBatches(packages.Select(package => new TrendyolPackageRef(package.ExternalPackageId, package.OrderedAt, package.StoreFrontCode)), now))
        {
            TrackRequest();
            var batch = await orders.GetShipmentPackagesAsync(Context(tenantId, connectionId, correlationId, $"trendyol-invoice-package-batch:{packageIds[0]}"), packageIds, hint, cancellationToken);
            if (!batch.IsSuccess)
            {
                // The per-order pass reads these packages one by one.
                TrackResultFailure(batch.Error);
                if (batch.Error?.Class == AdapterErrorClass.RateLimit) break;
                continue;
            }
            foreach (var remotePackage in batch.Value!.SelectMany(order => order.Packages))
            {
                if (!localIds.TryGetValue(remotePackage.ExternalPackageId, out var localId)) continue;
                var package = await db.ShipmentPackages.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Id == localId, cancellationToken);
                if (package is null) continue;
                TrackReceived();
                var invoiceBefore = (package.MarketplaceInvoiceStatus, package.MarketplaceInvoiceNumber);
                await MergeMarketplaceInvoiceState(package, remotePackage, cancellationToken, "reconciliation");
                RecordInvoiceRead(package, invoiceBefore.MarketplaceInvoiceStatus, invoiceBefore.MarketplaceInvoiceNumber);
                await ResolveIssue(tenantId, $"trendyol-invoice-package-read:{connectionId}:{localId}", cancellationToken);
                // Saved package by package, so the batch's answer is not held while later batches are read; a
                // package another writer changed meanwhile is left to the per-order pass, which reads it again.
                if (await SaveOrderInvoiceCheckpointAsync(isTrendyol: true, cancellationToken))
                    observed.Add(localId);
            }
        }
        await SaveOrderInvoiceCheckpointAsync(isTrendyol: true, cancellationToken);
        return observed;
    }

    // Trendyol orders with a package whose local sale invoice still waits for its confirmation on the platform: sent and
    // not confirmed yet (TrendyolInvoiceReconciliationPolicy.AwaitingConfirmationStatuses), or Completed without a
    // confirmed delivery to this package. A cancelled, rejected, draft or in-review invoice is not read here: a read
    // never moves it (scan 25 Nov 2026, A-3). The six-hourly sweep reads only packages of the last 90 days whose local
    // MarketplaceInvoiceStatus is not Invoiced, so such an invoice's package already read as invoiced is not read again
    // there; a removal (REVOKED) of its invoice on Trendyol reaches the panel through the order reads.
    private IQueryable<Order> TrendyolUnresolvedInvoiceOrders(Guid tenantId, Guid connectionId) =>
        db.Orders.AsNoTracking()
            .Where(order => order.TenantId == tenantId
                && order.ConnectionId == connectionId
                && !DashboardMetricPolicy.InvoiceExcludedOrderStatuses.Contains(order.DerivedStatus))
            .Where(order => db.ShipmentPackages.Any(package => package.TenantId == tenantId
                && package.ConnectionId == connectionId
                && package.OrderId == order.Id
                && package.Status != ShipmentPackageStatus.Cancelled
                && db.Invoices.Any(invoice => invoice.TenantId == tenantId
                    && invoice.OrderId == order.Id
                    && invoice.OriginalInvoiceId == null
                    && invoice.SequencePurpose == "SALE"
                    && (TrendyolInvoiceReconciliationPolicy.AwaitingConfirmationStatuses.Contains(invoice.Status)
                        || invoice.Status == InvoiceStatus.Completed
                            && (db.MarketplaceDeliveryStates.Any(state => state.TenantId == tenantId
                                    && state.InvoiceId == invoice.Id
                                    && state.PackageId == package.Id
                                    && state.Status != "CONFIRMED")
                                || !db.MarketplaceDeliveryStates.Any(state => state.TenantId == tenantId
                                    && state.InvoiceId == invoice.Id
                                    && state.PackageId == package.Id)
                                    && !db.MarketplaceDeliveries.Any(attempt => attempt.TenantId == tenantId
                                        && attempt.InvoiceId == invoice.Id
                                        && attempt.PackageId == package.Id
                                        && attempt.Status == "CONFIRMED"))))));

    // Trendyol orders of the last 90 days with a shipped or delivered package still uninvoiced on the platform.
    private IQueryable<Order> TrendyolInvoiceSweepOrders(Guid tenantId, Guid connectionId, DateTimeOffset now)
    {
        var orderedAfter = now - TrendyolInvoiceReconciliationPolicy.SweepOrderWindow;
        return db.Orders.AsNoTracking()
            .Where(order => order.TenantId == tenantId
                && order.ConnectionId == connectionId
                && order.OrderedAt >= orderedAfter
                && !DashboardMetricPolicy.InvoiceExcludedOrderStatuses.Contains(order.DerivedStatus))
            .Where(order => db.ShipmentPackages.Any(package => package.TenantId == tenantId
                && package.ConnectionId == connectionId
                && package.OrderId == order.Id
                && TrendyolInvoiceReconciliationPolicy.SweepStatuses.Contains(package.Status)
                && package.MarketplaceInvoiceStatus != MarketplaceInvoiceStatus.Invoiced));
    }

    private Task<int> UpdateOrderInvoiceReconciliationProgressAsync(
        Guid tenantId,
        Guid? jobId,
        int current,
        int total,
        int percent,
        string label,
        CancellationToken cancellationToken,
        int? processedCount = null)
    {
        if (jobId is null) return Task.FromResult(0);
        var processed = processedCount ?? run.UpdatedCount;

        return db.IntegrationJobs
            .Where(job => job.TenantId == tenantId
                && job.Id == jobId.Value
                && (job.JobType == MarketplaceJobTypes.OrderInvoiceReconciliation
                    || job.JobType == MarketplaceJobTypes.ShopifyOrderInvoiceReconciliation
                    || job.JobType == MarketplaceJobTypes.HepsiburadaOrderInvoiceReconciliation))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(job => job.ProgressCurrent, current)
                .SetProperty(job => job.ProgressTotal, total)
                .SetProperty(job => job.ProgressPercent, percent)
                .SetProperty(job => job.ProgressLabel, label)
                .SetProperty(job => job.ProgressReceived, run.ReceivedCount)
                .SetProperty(job => job.ProgressProcessed, processed)
                .SetProperty(job => job.ProgressSkipped, run.SkippedCount)
                .SetProperty(job => job.ProgressFailed, run.FailedCount), cancellationToken);
    }

    // The columns the Trendyol invoice check may change on a package (invoice state) and on an order (the
    // snapshots and the storefront of a partial return-claim order). Version is listed because the shared merge bumps it.
    internal static readonly IReadOnlySet<string> PackageInvoiceColumns = new HashSet<string>(StringComparer.Ordinal)
    {
        nameof(ShipmentPackage.MarketplaceInvoiceNumber), nameof(ShipmentPackage.MarketplaceInvoiceUrl), nameof(ShipmentPackage.MarketplaceInvoiceStatus),
        nameof(ShipmentPackage.MarketplaceInvoiceRawStatus), nameof(ShipmentPackage.MarketplaceInvoiceSourceUpdatedAt), nameof(ShipmentPackage.MarketplaceInvoiceObservedAt),
        nameof(ShipmentPackage.UpdatedAt), nameof(ShipmentPackage.Version)
    };

    internal static readonly IReadOnlySet<string> OrderSnapshotColumns = new HashSet<string>(StringComparer.Ordinal)
    {
        nameof(Order.CustomerSnapshotJson), nameof(Order.ShipmentAddressSnapshotJson), nameof(Order.InvoiceAddressSnapshotJson),
        nameof(Order.LastRemoteModifiedAt), nameof(Order.UpdatedAt), nameof(Order.Version), nameof(Order.StoreFrontCode), nameof(Order.BuyerType),
        nameof(Order.CustomerSearchName), nameof(Order.CustomerSearchStamp)
    };

    internal static bool OnlyChanges(IEnumerable<string> modifiedProperties, IReadOnlySet<string> allowed) => modifiedProperties.All(allowed.Contains);

    // The Trendyol invoice check runs under its own lock group ("order-invoices"), next to the order reads.
    // It writes the package invoice columns and the order snapshots it changed without bumping their versions
    // (ExecuteUpdate), so an order read that changes other columns of the same rows meanwhile neither fails this
    // check nor is failed by it. A package invoice write only lands when the stored invoice columns are still the
    // ones this check read: a newer observation written meanwhile (by an order read or another job) is never
    // overwritten with the older one held here. On such a conflict, or when an invoice / delivery state changed
    // under it (version conflict), the checkpoint's changes are rolled back and dropped (the cursor given as
    // keep stays) and false is returned, so the caller reads that order again instead of failing the batch.
    // Everything else it changed (invoice delivery states, history, its cursor) is saved in the same transaction.
    private async Task<bool> SaveOrderInvoiceCheckpointAsync(bool isTrendyol, CancellationToken cancellationToken, IReadOnlyCollection<object>? keep = null)
    {
        if (!isTrendyol) { await db.SaveChangesAsync(cancellationToken); return true; }
        const string savepoint = "order_invoice_checkpoint";
        var outerTransaction = db.Database.CurrentTransaction;
        await using var transaction = outerTransaction is null ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        if (outerTransaction is not null) await outerTransaction.CreateSavepointAsync(savepoint, cancellationToken);
        var written = new List<EntityEntry>();
        try
        {
            if (await WriteOrderInvoiceCheckpointAsync(written, cancellationToken))
            {
                if (transaction is not null) await transaction.CommitAsync(cancellationToken);
                else await outerTransaction!.ReleaseSavepointAsync(savepoint, cancellationToken);
                // Written rows are read again from the database the next time they are needed.
                foreach (var entry in written) entry.State = EntityState.Detached;
                return true;
            }
        }
        catch (DbUpdateConcurrencyException)
        {
            // An invoice or delivery state changed under this check: handled like a newer package observation.
        }

        if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
        else await outerTransaction!.RollbackToSavepointAsync(savepoint, cancellationToken);
        DiscardOrderInvoiceChanges(written, keep);
        run.SkippedCount++;
        if (db.ChangeTracker.HasChanges()) await db.SaveChangesAsync(cancellationToken);
        return false;
    }

    // The package's invoice observation written only if no other writer stored a newer one since this check read it (false
    // then). Written past the change tracker, so a changed marketplace invoice state ends the row's review mark here
    // (InvoiceReviewPolicy), as the save hook does for tracked saves.
    internal static async Task<bool> WriteGuardedPackageInvoiceAsync(AppDbContext db, EntityEntry<ShipmentPackage> entry, CancellationToken cancellationToken)
    {
        var package = entry.Entity;
        var readNumber = entry.Property(x => x.MarketplaceInvoiceNumber).OriginalValue;
        var readUrl = entry.Property(x => x.MarketplaceInvoiceUrl).OriginalValue;
        var readStatus = entry.Property(x => x.MarketplaceInvoiceStatus).OriginalValue;
        var readSourceUpdatedAt = entry.Property(x => x.MarketplaceInvoiceSourceUpdatedAt).OriginalValue;
        var readObservedAt = entry.Property(x => x.MarketplaceInvoiceObservedAt).OriginalValue;
        var affected = await db.ShipmentPackages
            .Where(x => x.TenantId == package.TenantId && x.Id == package.Id
                && x.MarketplaceInvoiceStatus == readStatus
                && x.MarketplaceInvoiceNumber == readNumber
                && x.MarketplaceInvoiceUrl == readUrl
                && x.MarketplaceInvoiceSourceUpdatedAt == readSourceUpdatedAt
                && x.MarketplaceInvoiceObservedAt == readObservedAt)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.MarketplaceInvoiceNumber, package.MarketplaceInvoiceNumber)
                .SetProperty(x => x.MarketplaceInvoiceUrl, package.MarketplaceInvoiceUrl)
                .SetProperty(x => x.MarketplaceInvoiceStatus, package.MarketplaceInvoiceStatus)
                .SetProperty(x => x.MarketplaceInvoiceRawStatus, package.MarketplaceInvoiceRawStatus)
                .SetProperty(x => x.MarketplaceInvoiceSourceUpdatedAt, package.MarketplaceInvoiceSourceUpdatedAt)
                .SetProperty(x => x.MarketplaceInvoiceObservedAt, package.MarketplaceInvoiceObservedAt)
                .SetProperty(x => x.UpdatedAt, package.UpdatedAt), cancellationToken);
        if (affected == 0) return false;
        if (readStatus != package.MarketplaceInvoiceStatus)
            await InvoiceProblemNotices.ExpireRowMarksAsync(db, package.TenantId, package.Id, cancellationToken);
        return true;
    }

    private async Task<bool> WriteOrderInvoiceCheckpointAsync(List<EntityEntry> written, CancellationToken cancellationToken)
    {
        var packages = db.ChangeTracker.Entries<ShipmentPackage>()
            .Where(entry => entry.State == EntityState.Modified && OnlyChanges(entry.Properties.Where(property => property.IsModified).Select(property => property.Metadata.Name), PackageInvoiceColumns))
            .ToList();
        var orderEntries = db.ChangeTracker.Entries<Order>()
            .Where(entry => entry.State == EntityState.Modified && OnlyChanges(entry.Properties.Where(property => property.IsModified).Select(property => property.Metadata.Name), OrderSnapshotColumns))
            .ToList();
        var now = timeProvider.GetUtcNow();
        foreach (var entry in packages)
        {
            var package = entry.Entity;
            // A check that found the invoice as it was stores only its "last checked" time: no new UpdatedAt, no event.
            var realChanges = SyncNoOpWrites.RealChanges(entry);
            if (entry.State == EntityState.Unchanged) continue;
            var checkOnly = realChanges.All(name => SyncNoOpWrites.IsBookkeeping(typeof(ShipmentPackage), name));
            if (checkOnly)
            {
                package.UpdatedAt = entry.Property(x => x.UpdatedAt).OriginalValue;
                if (!realChanges.Contains(nameof(ShipmentPackage.MarketplaceInvoiceObservedAt)))
                {
                    package.Version = entry.Property(x => x.Version).OriginalValue;
                    entry.State = EntityState.Unchanged;
                    continue;
                }
            }
            // Another writer stored a newer invoice observation after this check read the package.
            if (!await WriteGuardedPackageInvoiceAsync(db, entry, cancellationToken)) return false;
            package.Version = entry.Property(x => x.Version).OriginalValue;
            entry.OriginalValues.SetValues(entry.CurrentValues);
            entry.State = EntityState.Unchanged;
            written.Add(entry);
            if (!checkOnly) AddOrderDataChangeEvent(package.TenantId, "ShipmentPackage", package.Id, package.Version, now);
        }
        foreach (var entry in orderEntries)
        {
            var order = entry.Entity;
            // The same snapshots read again (equal JSON, same change time) are not written.
            if (SyncNoOpWrites.RealChanges(entry).All(name => SyncNoOpWrites.IsBookkeeping(typeof(Order), name)))
            {
                order.UpdatedAt = entry.Property(x => x.UpdatedAt).OriginalValue;
                order.Version = entry.Property(x => x.Version).OriginalValue;
                entry.State = EntityState.Unchanged;
                continue;
            }
            var storeFrontCode = order.StoreFrontCode;
            // Written outside the change tracker, so the buyer kind (OrderBuyerTypes) is set here from the new snapshots.
            order.BuyerType = OrderBuyerTypes.Resolve(order.CustomerSnapshotJson, order.InvoiceAddressSnapshotJson);
            // SIPARIS-STOK-9: the customer search name goes with the snapshots it is read from; the trigger keeps a name
            // that arrives with a new stamp (it would empty it until the hourly backfill otherwise).
            order.CustomerSearchName = OrderCustomerSearchNames.Resolve(order.CustomerSnapshotJson, order.InvoiceAddressSnapshotJson, order.ShipmentAddressSnapshotJson);
            order.CustomerSearchStamp = Guid.CreateVersion7();
            var customerSearchName = order.CustomerSearchName;
            var customerSearchStamp = order.CustomerSearchStamp;
            await db.Orders.Where(x => x.TenantId == order.TenantId && x.Id == order.Id).ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.CustomerSearchName, customerSearchName)
                .SetProperty(x => x.CustomerSearchStamp, customerSearchStamp)
                // An order never changes storefront: a storefront an order read stored meanwhile stays.
                .SetProperty(x => x.StoreFrontCode, x => x.StoreFrontCode ?? storeFrontCode)
                .SetProperty(x => x.CustomerSnapshotJson, order.CustomerSnapshotJson)
                .SetProperty(x => x.ShipmentAddressSnapshotJson, order.ShipmentAddressSnapshotJson)
                .SetProperty(x => x.InvoiceAddressSnapshotJson, order.InvoiceAddressSnapshotJson)
                .SetProperty(x => x.BuyerType, order.BuyerType)
                .SetProperty(x => x.LastRemoteModifiedAt, order.LastRemoteModifiedAt)
                .SetProperty(x => x.UpdatedAt, order.UpdatedAt), cancellationToken);
            order.Version = entry.Property(x => x.Version).OriginalValue;
            entry.OriginalValues.SetValues(entry.CurrentValues);
            entry.State = EntityState.Unchanged;
            written.Add(entry);
            AddOrderDataChangeEvent(order.TenantId, "Order", order.Id, order.Version, now);
        }
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    // After a rolled-back checkpoint: forget its changes and the invoice rows it read, so a retry reads them fresh.
    private void DiscardOrderInvoiceChanges(IEnumerable<EntityEntry> written, IReadOnlyCollection<object>? keep)
    {
        foreach (var entry in written) entry.State = EntityState.Detached;
        foreach (var entry in db.ChangeTracker.Entries().ToList())
        {
            if (keep is not null && keep.Any(kept => ReferenceEquals(entry.Entity, kept))) continue;
            if (entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted
                || entry.Entity is ShipmentPackage or Order or Invoice or MarketplaceDeliveryState or MarketplaceDelivery)
                entry.State = EntityState.Detached;
        }
    }

    // The screens learn about a row written outside the change tracker the same way as about a saved one.
    private void AddOrderDataChangeEvent(Guid tenantId, string aggregateType, Guid aggregateId, long version, DateTimeOffset now) =>
        db.IntegrationOutboxEvents.Add(new IntegrationOutboxEvent
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ResourceType = "orders",
            OperationType = "updated",
            AggregateType = aggregateType,
            AggregateId = aggregateId,
            AggregateVersion = version,
            PayloadJson = JsonSerializer.Serialize(new { aggregateType, aggregateId, version }),
            CreatedAt = now,
            NextAttemptAt = now
        });

    private async Task<bool> HydrateTrendyolReturnClaimOrder(Guid tenantId, Guid connectionId, string externalOrderId, string correlationId, CancellationToken cancellationToken)
    {
        var customerSnapshot = await db.Orders.AsNoTracking()
            .Where(order => order.TenantId == tenantId
                && order.ConnectionId == connectionId
                && order.ExternalOrderId == externalOrderId)
            .Select(order => order.CustomerSnapshotJson)
            .SingleOrDefaultAsync(cancellationToken);
        var issueKey = $"trendyol-return-order-hydration:{connectionId}:{externalOrderId}";
        if (!TrendyolJsonMapper.IsReturnClaimReadModelSnapshot(customerSnapshot))
        {
            await ResolveIssue(tenantId, issueKey, cancellationToken);
            return true;
        }
        var permanentlyUnreachable = await db.OperationalIssues.AsNoTracking()
            .AnyAsync(issue => issue.TenantId == tenantId
                && issue.Status == IssueStatus.Open
                && (issue.Code == "REMOTE_ORDER_NOT_FOUND" || issue.Code == "RETURN_ORDER_HYDRATION_INVALID")
                && issue.DedupeKey == issueKey, cancellationToken);
        if (permanentlyUnreachable) return true;

        // Hydration is opportunistic. A busy order lane must defer only this
        // candidate; the invoice cursor still advances and will wrap around.
        // The invoice check holds its own "order-invoices" lock, so this "orders" lock is a real guard: the
        // full order projection below is a versioned write that must not race the order reads.
        await using var orderSyncLock = await MarketplaceSyncExecutionLock.TryAcquireAsync(
            db, connectionId, MarketplaceJobTypes.OrderSync, cancellationToken);
        if (orderSyncLock is null)
        {
            run.SkippedCount++;
            await RecordIssue(tenantId, issueKey, "RETURN_ORDER_HYDRATION_BUSY", "Sipariş eşitlemesi sürdüğü için bu kayıt atlandı; fatura taraması ilerledi ve sonraki döngüde yeniden denenecek.", cancellationToken);
            return false;
        }

        TrackRequest();
        var result = await orders.GetAsync(
            Context(tenantId, connectionId, correlationId, $"trendyol-return-order-hydration:{externalOrderId}"),
            externalOrderId,
            await OrderHint(tenantId, connectionId, externalOrderId, cancellationToken),
            cancellationToken);
        if (!result.IsSuccess)
        {
            TrackResultFailure(result.Error);
            await RecordIssue(
                tenantId,
                issueKey,
                result.Error!.Code,
                $"İade kaydından oluşturulan kısmi sipariş Trendyol'dan tamamlanamadı; otomatik taramada tekrar denenecek. {result.Error.SafeMessage}",
                cancellationToken);
            return true;
        }

        TrackReceived();
        if (await UpsertOrder(tenantId, connectionId, result.Value!, cancellationToken))
            await ResolveIssue(tenantId, issueKey, cancellationToken);
        else
            await RecordIssue(
                tenantId,
                issueKey,
                "RETURN_ORDER_HYDRATION_INVALID",
                "Trendyol sipariş yanıtı eksik satır veya paket verisi içerdiği için kısmi iade siparişi güncellenmedi.",
                cancellationToken);
        return true;
    }

    // ADAPTOR-TY-HB-3: a Trendyol package read that sent no request because the package is outside every readable window.
    // The adapter keeps its NotFound/404 class; callers that would take NotFound as "Trendyol has no such package" check
    // this first, since the package's state is unknown.
    internal static bool TrendyolPackageNotAsked(AdapterError? error) =>
        string.Equals(error?.Code, TrendyolHttpClient.PackageNotAddressableCode, StringComparison.Ordinal);

    // A sweep reads only the order's packages still uninvoiced on Trendyol; an unconfirmed local
    // invoice or a requested refresh reads every package of the order.
    private async Task ReconcileTrendyolPackageInvoices(Guid tenantId, Guid connectionId, string externalOrderId, string correlationId, bool sweep, IReadOnlySet<Guid> alreadyRead, CancellationToken cancellationToken)
    {
        var packages = from package in db.ShipmentPackages.AsNoTracking()
                       join order in db.Orders.AsNoTracking()
                           on new { package.TenantId, package.OrderId } equals new { order.TenantId, OrderId = order.Id }
                       where package.TenantId == tenantId
                           && package.ConnectionId == connectionId
                           && package.Status != ShipmentPackageStatus.Cancelled
                           && order.ExternalOrderId == externalOrderId
                       select package;
        if (sweep)
            packages = packages.Where(package => TrendyolInvoiceReconciliationPolicy.SweepStatuses.Contains(package.Status)
                && package.MarketplaceInvoiceStatus != MarketplaceInvoiceStatus.Invoiced);
        var hint = await OrderHint(tenantId, connectionId, externalOrderId, cancellationToken);
        var candidates = await packages
            .Select(package => new { package.Id, package.ExternalPackageId, package.StatusOccurredAt })
            .ToListAsync(cancellationToken);

        foreach (var candidate in candidates.Where(candidate => !alreadyRead.Contains(candidate.Id)))
        {
            TrackRequest();
            var readback = await orders.GetShipmentPackageAsync(
                Context(tenantId, connectionId, correlationId, $"trendyol-invoice-package-read:{candidate.ExternalPackageId}"),
                candidate.ExternalPackageId,
                new PackageLookup(candidate.StatusOccurredAt, hint, InvoiceOnly: true),
                cancellationToken);
            if (!readback.IsSuccess)
            {
                var issueKey = $"trendyol-invoice-package-read:{connectionId}:{candidate.Id}";
                if (TrendyolPackageNotAsked(readback.Error))
                {
                    // ADAPTOR-TY-HB-3: the package lies outside every window Trendyol can be asked in, so nothing was
                    // asked and its invoice state is unknown, not "removed by Trendyol". The issue stays on the invoice
                    // screen (InvoiceWorkspaceReadIssuePolicy shows this code) and the last known state is kept.
                    await RecordIssue(tenantId, issueKey, readback.Error!.Code,
                        $"Paket fatura durumu Trendyol'dan doğrulanamadı. {readback.Error.SafeMessage}", cancellationToken);
                    continue;
                }
                if (readback.Error?.Class == AdapterErrorClass.NotFound || readback.Error?.HttpStatus == 404)
                {
                    // Trendyol removes older package records from the package
                    // endpoint. Keep our last known invoice state, but do not
                    // surface an unavailable historical package as a live
                    // refresh failure in the invoice workspace.
                    run.TrackAnswered();
                    await ResolveIssue(tenantId, issueKey, cancellationToken);
                    continue;
                }
                TrackResultFailure(readback.Error);
                await RecordIssue(
                    tenantId,
                    issueKey,
                    readback.Error!.Code,
                    $"Paket fatura durumu Trendyol'dan doğrulanamadı; sonraki otomatik taramada tekrar denenecek. {readback.Error.SafeMessage}",
                    cancellationToken);
                continue;
            }

            TrackReceived();
            var package = await db.ShipmentPackages.SingleOrDefaultAsync(
                x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Id == candidate.Id,
                cancellationToken);
            if (package is null) continue;

            await MergeMarketplaceInvoiceState(package, readback.Value!.Package, cancellationToken, "reconciliation");
            await ResolveIssue(tenantId, $"trendyol-invoice-package-read:{connectionId}:{candidate.Id}", cancellationToken);
            var orderSnapshot = readback.Value.OrderSnapshot;
            if (orderSnapshot is not null)
            {
                var order = await db.Orders.SingleOrDefaultAsync(
                    x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Id == package.OrderId,
                    cancellationToken);
                if (order is not null && TrendyolJsonMapper.IsReturnClaimReadModelSnapshot(order.CustomerSnapshotJson))
                {
                    // The package read fills a claim-built order's customer and addresses, and names its storefront: the one
                    // the package was found under, else the package's orderCountryCode. The order keeps its RETURN_CLAIM mark:
                    // its lines are still the claim's, so only the hydration's full order read completes it (and removes the
                    // mark); without the mark the hydration never ran again and the order kept no storefront.
                    var storeFrontCode = order.StoreFrontCode
                        ?? (string.IsNullOrWhiteSpace(orderSnapshot.StoreFrontCode) ? TrendyolWebhookStorefront(orderSnapshot.RawJson) : orderSnapshot.StoreFrontCode.Trim().ToUpperInvariant());
                    var customerSnapshot = TrendyolJsonMapper.WithReturnClaimReadModelMark(orderSnapshot.CustomerSnapshotJson);
                    var shipmentAddressSnapshot = !string.IsNullOrWhiteSpace(orderSnapshot.ShipmentAddressSnapshotJson) && orderSnapshot.ShipmentAddressSnapshotJson != "{}"
                        ? orderSnapshot.ShipmentAddressSnapshotJson
                        : order.ShipmentAddressSnapshotJson;
                    var invoiceAddressSnapshot = !string.IsNullOrWhiteSpace(orderSnapshot.InvoiceAddressSnapshotJson) && orderSnapshot.InvoiceAddressSnapshotJson != "{}"
                        ? orderSnapshot.InvoiceAddressSnapshotJson
                        : order.InvoiceAddressSnapshotJson;
                    var lastRemoteModifiedAt = orderSnapshot.LastModifiedAt > order.LastRemoteModifiedAt ? orderSnapshot.LastModifiedAt : order.LastRemoteModifiedAt;
                    // The mark stays, so the same package read comes back on later sweeps: write only what changed.
                    if (storeFrontCode != order.StoreFrontCode || customerSnapshot != order.CustomerSnapshotJson || shipmentAddressSnapshot != order.ShipmentAddressSnapshotJson
                        || invoiceAddressSnapshot != order.InvoiceAddressSnapshotJson || lastRemoteModifiedAt != order.LastRemoteModifiedAt)
                    {
                        order.StoreFrontCode = storeFrontCode;
                        OrderSnapshots.Write(order, customerSnapshot, shipmentAddressSnapshot, invoiceAddressSnapshot);
                        order.LastRemoteModifiedAt = lastRemoteModifiedAt;
                        order.UpdatedAt = timeProvider.GetUtcNow();
                        order.BumpVersion();
                        run.UpdatedCount++;
                    }
                }
            }
        }
    }

    private async Task<bool> MergeHepsiburadaOrderInvoiceState(Guid tenantId, Guid connectionId, RemoteOrder remote, CancellationToken cancellationToken)
    {
        string? orderInvoiceStatus;
        IReadOnlyDictionary<string, string> packageInvoiceStatuses;
        try
        {
            using var snapshot = JsonDocument.Parse(remote.RawJson);
            orderInvoiceStatus = HepsiburadaJsonMapper.InvoiceStatus(snapshot.RootElement);
            packageInvoiceStatuses = HepsiburadaJsonMapper.PackageInvoiceStatuses(snapshot.RootElement);
        }
        catch (JsonException)
        {
            orderInvoiceStatus = null;
            packageInvoiceStatuses = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        var order = await db.Orders.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ExternalOrderId == remote.ExternalOrderId, cancellationToken);
        if (order is null) return false;

        var packages = await db.ShipmentPackages
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.OrderId == order.Id && x.Status != ShipmentPackageStatus.Cancelled)
            .ToListAsync(cancellationToken);
        var allPackagesObserved = packages.Count > 0;
        foreach (var package in packages)
        {
            var packageSnapshot = remote.Packages.FirstOrDefault(candidate =>
                string.Equals(candidate.ExternalPackageId, package.ExternalPackageId, StringComparison.OrdinalIgnoreCase));
            var invoiceObservation = packageSnapshot?.Invoice;
            var rawStatus = invoiceObservation?.RawStatus
                ?? packageInvoiceStatuses.GetValueOrDefault(package.ExternalPackageId)
                ?? orderInvoiceStatus;
            if (rawStatus is null && invoiceObservation?.InvoiceNumber is null && invoiceObservation?.InvoiceUrl is null)
            {
                allPackagesObserved = false;
                continue;
            }

            if (rawStatus is not null && string.IsNullOrWhiteSpace(invoiceObservation?.RawStatus))
                invoiceObservation = new RemotePackageInvoiceObservation(
                    rawStatus,
                    invoiceObservation?.InvoiceNumber,
                    invoiceObservation?.InvoiceUrl,
                    invoiceObservation?.SourceUpdatedAt ?? remote.LastModifiedAt);
            if (rawStatus is null) allPackagesObserved = false;
            var remotePackage = new RemotePackage(
                package.ExternalPackageId,
                null,
                package.RawStatus,
                remote.LastModifiedAt,
                package.CargoProviderExternalId,
                package.CargoTrackingNumber,
                [],
                Invoice: invoiceObservation);
            await MergeMarketplaceInvoiceState(package, remotePackage, cancellationToken, orderReadUnsaved: true); // the order check stores the whole order next
        }

        return allPackagesObserved;
    }

    private async Task ReconcileHepsiburadaMissingInvoiceStatuses(
        Guid tenantId,
        Guid connectionId,
        string correlationId,
        IReadOnlyCollection<string> externalOrderIds,
        CancellationToken cancellationToken)
    {
        const int pageSize = 50;
        const int maxPages = 100;
        const string issueKeySuffix = "invoice-status-contract";
        var issueKey = $"order-invoice-reconciliation:{connectionId}:{issueKeySuffix}";
        var missingInvoicePackageKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var missingInvoiceOrderNumbers = new List<(string OrderNumber, string? PackageNumber)>();
        var completeFeed = false;
        // The list is read by offset and shrinks while it is read (an invoice uploaded between two pages moves every
        // later package one place up, so one is never seen), and a package missing from it counts as invoiced. It is
        // therefore read twice, every page of a pass must give the pass's first total, and a package counts as listed
        // when either pass saw it (before 6 Nov 2026: one pass, totals not compared).
        for (var pass = 0; pass < HepsiburadaMissingInvoiceStatusPolicy.Passes; pass++)
        {
            var cursor = "0";
            int? firstTotal = null;
            completeFeed = false;
            for (var pageIndex = 0; pageIndex < maxPages; pageIndex++)
            {
                TrackRequest();
                var result = await hepsiburadaInvoiceStatus.ListMissingInvoicePackagesAsync(
                    Context(tenantId, connectionId, correlationId, $"hepsiburada-missing-invoices:{cursor}"),
                    new AdapterPageRequest(cursor, pageSize),
                    cancellationToken);
                if (!result.IsSuccess)
                {
                    TrackResultFailure(result.Error);
                    var error = result.Error!;
                    var status = error.HttpStatus is { } httpStatus ? $" (HTTP {(int)httpStatus})" : string.Empty;
                    await RecordIssue(tenantId, issueKey, error.Code,
                        $"Hepsiburada faturasız sipariş listesi okunamadı{status}: {error.SafeMessage} Eksik alanlı siparişlerin durumu değiştirilmedi.", cancellationToken);
                    return;
                }

                TrackReceived();
                var page = result.Value!;
                foreach (var item in page.Items)
                {
                    if (missingInvoicePackageKeys.Add(HepsiburadaMissingInvoiceStatusPolicy.Key(item.OrderNumber, item.PackageNumber)))
                        missingInvoiceOrderNumbers.Add((item.OrderNumber, item.PackageNumber));
                }
                if (!HepsiburadaMissingInvoiceStatusPolicy.SameTotal(ref firstTotal, page.TotalCount, pageIndex))
                {
                    await RecordIssue(tenantId, issueKey, "HEPSIBURADA_MISSING_INVOICE_FEED_MOVED",
                        "Hepsiburada faturasız sipariş listesi okunurken değişti (sayfaların toplamı farklı); eksik alanlı siparişlerin durumu değiştirilmedi, sonraki turda yeniden okunacak.", cancellationToken);
                    return;
                }

                if (!page.HasMore)
                {
                    completeFeed = true;
                    break;
                }

                if (string.IsNullOrWhiteSpace(page.NextCursor) || string.Equals(cursor, page.NextCursor, StringComparison.Ordinal))
                {
                    await RecordIssue(tenantId, issueKey, "HEPSIBURADA_MISSING_INVOICE_FEED_INCOMPLETE",
                        "Hepsiburada faturasız sipariş listesinin sayfaları tamamlanamadı; eksik alanlı siparişlerin durumu değiştirilmedi.", cancellationToken);
                    return;
                }
                cursor = page.NextCursor;
            }

            if (!completeFeed)
            {
                await RecordIssue(tenantId, issueKey, "HEPSIBURADA_MISSING_INVOICE_FEED_INCOMPLETE",
                    "Hepsiburada faturasız sipariş listesi güvenli sayfa sınırına kadar tamamlanmadı; eksik alanlı siparişlerin durumu değiştirilmedi.", cancellationToken);
                return;
            }
        }

        // Orders Hepsiburada lists without an invoice but the panel does not have (packaged before
        // the paid-order feed saw them) are read now.
        await ReadMissingHepsiburadaOrdersAsync(tenantId, connectionId, correlationId, missingInvoiceOrderNumbers, cancellationToken);
        if (externalOrderIds.Count == 0) await ResolveIssue(tenantId, issueKey, cancellationToken);
        if (externalOrderIds.Count == 0) return;

        var ordersToReconcile = await db.Orders
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && externalOrderIds.Contains(x.ExternalOrderId))
            .Select(x => new { x.Id, x.ExternalOrderId, x.OrderedAt })
            .ToListAsync(cancellationToken);
        if (ordersToReconcile.Count == 0)
        {
            await RecordIssue(tenantId, issueKey, "HEPSIBURADA_INVOICE_STATUS_UNAVAILABLE",
                "Hepsiburada sipariş detayında fatura durumu yok ve eşleşen yerel sipariş bulunamadı.", cancellationToken);
            return;
        }

        var orderById = ordersToReconcile.ToDictionary(x => x.Id);
        var orderIds = orderById.Keys.ToArray();
        var packages = await db.ShipmentPackages
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && orderIds.Contains(x.OrderId) && x.Status != ShipmentPackageStatus.Cancelled)
            .ToListAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        var unresolved = false;
        foreach (var package in packages)
        {
            if (!orderById.TryGetValue(package.OrderId, out var order))
            {
                unresolved = true;
                continue;
            }

            var status = HepsiburadaMissingInvoiceStatusPolicy.Resolve(
                order.ExternalOrderId,
                package.ExternalPackageId,
                order.OrderedAt,
                now,
                missingInvoicePackageKeys,
                completeFeed);
            if (status is null)
            {
                unresolved = true;
                continue;
            }

            var remotePackage = new RemotePackage(
                package.ExternalPackageId,
                null,
                package.RawStatus,
                package.StatusOccurredAt,
                package.CargoProviderExternalId,
                package.CargoTrackingNumber,
                [],
                Invoice: new RemotePackageInvoiceObservation(status, null, null, null));
            await MergeMarketplaceInvoiceState(package, remotePackage, cancellationToken);
        }

        if (unresolved)
            await RecordIssue(tenantId, issueKey, "HEPSIBURADA_INVOICE_STATUS_UNAVAILABLE",
                "Sipariş detayı fatura durumu sağlamadı; faturasız liste yalnızca son 1 ayı kapsadığı için bu dönemin dışındaki kayıtların durumu korunuyor.", cancellationToken);
        else
            await ResolveIssue(tenantId, issueKey, cancellationToken);
    }
}

// One run of the order invoice check (scan 4 Dec 2026, B2): a run where some order's read failed is recorded as partial: the
// run succeeds with a note saying how many (Trendyol's direct path; the order issues and the connection's summary issue,
// NoteUnreadableOrdersAsync, record it on every platform). The orders that read are stored and the cursor moved as before;
// the failed ones keep their own issue and are read again on a later run. Not a review (JOB_PARTIAL) nor a sync failure:
// an order the marketplace keeps refusing must not raise a new problem on every run (owner, 4 Dec 2026).
internal sealed record InvoiceCheckRun(bool Unfinished, int FailedOrders, int CheckedOrders, bool NewlyFailed = false)
{
    public const string PartialFailureCode = "ORDER_INVOICE_RECONCILIATION_PARTIAL_FAILURE";
    public const string TotalFailureCode = "ORDER_INVOICE_RECONCILIATION_FAILED";

    // Every order read failed and some of them newly (not only the orders already known unreadable): the marketplace answers
    // nothing, so the run fails (the sync row records the error and its streak, the failed job is counted and alerted).
    public bool TotalFailure => CheckedOrders > 0 && FailedOrders == CheckedOrders && NewlyFailed;

    public JobExecutionResult TotalFailureResult() => JobExecutionResult.Blocked(
        TotalFailureCode,
        $"Fatura durumu kontrolünde {TurkishNumber.Count(CheckedOrders)} siparişin hiçbiri pazaryerinden okunamadı; sonraki taramada yeniden denenecek. Ayrıntı siparişlerin kendi sorun kayıtlarında.");

    public bool Partial => FailedOrders > 0;

    public JobExecutionResult PartialResult() => JobExecutionResult.SuccessWithNote(PartialFailureCode,
        $"Fatura durumu kontrolünde {TurkishNumber.Count(CheckedOrders)} siparişten {TurkishNumber.Count(FailedOrders)} tanesi pazaryerinden okunamadı; "
            + $"okunanlar kaydedildi, okunamayanlar sonraki taramada yeniden denenecek. Ayrıntı siparişlerin kendi sorun kayıtlarında.");
}
