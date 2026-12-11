using System.Data;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed partial class InvoicingBillingService
{
    public async Task<IReadOnlyList<InvoiceWorkspaceItemView>> WorkspaceAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var hasOperationalMarketplace = await db.PlatformConnections.AsNoTracking()
            .AnyAsync(x => x.TenantId == tenantId
                && InvoiceWorkspaceMarketplacePolicy.PlatformCodes.Contains(x.PlatformCode)
                && (x.Status == "ACTIVE" || x.Status == "VERIFIED"), cancellationToken);
        if (!hasOperationalMarketplace) return [];

        var packages = await db.ShipmentPackages.AsNoTracking()
            .Where(x => x.TenantId == tenantId
                && db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == x.ConnectionId && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")))
            .OrderByDescending(x => x.StatusOccurredAt)
            .ToListAsync(cancellationToken);
        if (packages.Count == 0) return [];

        var packageConnectionIds = packages.Select(package => package.ConnectionId).Distinct().ToArray();
        var packagePlatforms = await db.PlatformConnections.AsNoTracking()
            .Where(connection => connection.TenantId == tenantId && packageConnectionIds.Contains(connection.Id))
            .ToDictionaryAsync(connection => connection.Id, connection => connection.PlatformCode, cancellationToken);
        var ordersWithRealTrendyolPackage = packages
            .Where(package => string.Equals(packagePlatforms.GetValueOrDefault(package.ConnectionId), PlatformCodes.Trendyol, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(package.ExternalPackageId)
                && !string.Equals(package.ExternalPackageId, "0", StringComparison.Ordinal))
            .Select(package => package.OrderId)
            .ToHashSet();
        packages = packages.Where(package => InvoiceWorkspacePackagePolicy.ShouldIncludeTrendyolPaymentPlaceholder(
            packagePlatforms.GetValueOrDefault(package.ConnectionId),
            package.ExternalPackageId,
            ordersWithRealTrendyolPackage.Contains(package.OrderId))).ToList();
        if (packages.Count == 0) return [];

        var statusFeedPackageIds = packages
            .Where(package => string.Equals(package.CreatedBy, "HEPSIBURADA_STATUS_FEED", StringComparison.Ordinal))
            .Select(package => package.Id)
            .ToArray();
        var allocatedStatusFeedPackageIds = statusFeedPackageIds.Length == 0
            ? new HashSet<Guid>()
            : (await db.PackageLineAllocations.AsNoTracking()
                .Where(allocation => allocation.TenantId == tenantId && statusFeedPackageIds.Contains(allocation.PackageId))
                .Select(allocation => allocation.PackageId)
                .Distinct()
                .ToListAsync(cancellationToken))
                .ToHashSet();
        var packageCountsByOrder = packages
            .GroupBy(package => package.OrderId)
            .ToDictionary(group => group.Key, group => group.Count());
        packages = packages
            .Where(package => InvoiceWorkspacePackagePolicy.ShouldInclude(
                package.CreatedBy,
                allocatedStatusFeedPackageIds.Contains(package.Id),
                packageCountsByOrder.GetValueOrDefault(package.OrderId)))
            .ToList();
        if (packages.Count == 0) return [];

        var orderIds = packages.Select(x => x.OrderId).Distinct().ToArray();
        var packageIds = packages.Select(x => x.Id).ToArray();
        var orders = await db.Orders.AsNoTracking().Where(x => x.TenantId == tenantId && orderIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, cancellationToken);
        var connectionIds = orders.Values.Select(x => x.ConnectionId).Distinct().ToArray();
        var connections = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && connectionIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, cancellationToken);
        var lines = await db.OrderLines.AsNoTracking().Where(x => x.TenantId == tenantId && orderIds.Contains(x.OrderId)).ToListAsync(cancellationToken);
        var invoices = await db.Invoices.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.OriginalInvoiceId == null
                && x.SequencePurpose == "SALE"
                && ((x.PackageId != null && packageIds.Contains(x.PackageId.Value)) || (x.PackageId == null && orderIds.Contains(x.OrderId)))
                && db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == x.ProviderConnectionId && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")))
            .OrderByDescending(x => x.CreatedAt)
            .ToListAsync(cancellationToken);
        var invoiceIds = invoices.Select(x => x.Id).ToArray();
        var invoiceDocumentIds = (await db.InvoiceDocuments.AsNoTracking()
            .Where(x => x.TenantId == tenantId && invoiceIds.Contains(x.InvoiceId))
            .Select(x => x.InvoiceId)
            .Distinct()
            .ToListAsync(cancellationToken)).ToHashSet();
        var deliveryStates = await db.MarketplaceDeliveryStates.AsNoTracking()
            .Where(x => x.TenantId == tenantId && invoiceIds.Contains(x.InvoiceId))
            .Select(x => new { x.InvoiceId, x.PackageId, x.Status, x.ExternalReference, x.UpdatedAt })
            .ToListAsync(cancellationToken);
        var deliveryAttempts = await db.MarketplaceDeliveries.AsNoTracking()
            .Where(x => x.TenantId == tenantId && invoiceIds.Contains(x.InvoiceId))
            .Select(x => new { x.InvoiceId, x.PackageId, x.Status, x.ExternalReference, x.AttemptNumber })
            .ToListAsync(cancellationToken);
        var invoiceReadIssues = await db.OperationalIssues.AsNoTracking()
            .Where(issue => issue.TenantId == tenantId
                && issue.Status == IssueStatus.Open
                && (issue.DedupeKey.StartsWith("trendyol-invoice-package-read:")
                    || issue.DedupeKey.StartsWith("order-invoice-reconciliation:")))
            .Select(issue => new { issue.DedupeKey, issue.Code, issue.Summary })
            .ToDictionaryAsync(issue => issue.DedupeKey, cancellationToken);

        var catalog = await OrderLineCatalog.LoadAsync(db, tenantId, lines, line => orders.TryGetValue(line.OrderId, out var lineOrder) ? lineOrder.ConnectionId : null, cancellationToken);
        var linesByOrder = lines.GroupBy(x => x.OrderId).ToDictionary(x => x.Key, x => x.ToList());
        var now = timeProvider.GetUtcNow();

        return packages.Select(package =>
        {
            if (!orders.TryGetValue(package.OrderId, out var order)) return null;
            var connection = connections.GetValueOrDefault(order.ConnectionId);
            if (connection?.PlatformCode == PlatformCodes.Shopify && package.ExternalPackageId.StartsWith("order:", StringComparison.OrdinalIgnoreCase) && package.ExternalPackageId.EndsWith(":remainder",
                StringComparison.OrdinalIgnoreCase)) return null;
            var orderLines = (linesByOrder.GetValueOrDefault(order.Id) ?? [])
                .Where(line => OrderLinePresentationPolicy.HasActiveQuantity(line.OrderedQuantity, line.CancelledQuantity))
                .ToList();
            var invoice = invoices.FirstOrDefault(x => x.PackageId == package.Id) ?? invoices.FirstOrDefault(x => x.PackageId == null && x.OrderId == order.Id);
            var currentDeliveryState = invoice is null ? null : deliveryStates
                .Where(state => state.InvoiceId == invoice.Id && state.PackageId == package.Id).OrderByDescending(state => state.UpdatedAt).FirstOrDefault();
            var hasConfirmedHistoricalAttempt = invoice is not null
                && deliveryAttempts.Any(attempt => attempt.InvoiceId == invoice.Id && attempt.PackageId == package.Id && attempt.Status == "CONFIRMED");
            var deliveryConfirmed = MarketplaceInvoiceDeliveryEvidencePolicy.HasConfirmedDelivery(currentDeliveryState?.Status, hasConfirmedHistoricalAttempt);
            var invoiceStatus = InvoiceLabelPolicy.PackageInvoiceLabel(package, invoice, order.CustomerSnapshotJson, [package.RawStatus], connection?.PlatformCode, deliveryConfirmed);
            if (!DashboardMetricPolicy.IsInvoiceEligiblePackage(package.Status)
                || !DashboardMetricPolicy.IsInvoiceEligibleOrder(order.DerivedStatus)) return null;
            var deliveredAt = package.Status == ShipmentPackageStatus.Delivered ? package.StatusOccurredAt : (DateTimeOffset?)null;
            var dueAt = deliveredAt?.AddDays(7);
            var dueSoon = InvoiceLabelPolicy.IsAwaitingInvoiceLabel(invoiceStatus) && deliveredAt is not null && now >= deliveredAt.Value.AddDays(DashboardMetricPolicy.InvoiceReminderStartDays);
            var image = orderLines.Select(line => WorkspaceLineImage(catalog, line)).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
            var customerName = InvoiceWorkspaceCustomerName(order.CustomerSnapshotJson, order.InvoiceAddressSnapshotJson, order.ShipmentAddressSnapshotJson);
            var workspaceLines = orderLines.Select(line => new InvoiceWorkspaceLineView(line.Sku, line.Barcode, line.TitleSnapshot, OrderLinePresentationPolicy.ActiveQuantity(line.OrderedQuantity, line.CancelledQuantity), line.UnitPrice, line.VatRate, WorkspaceLineImage(catalog, line))).ToList();
            var deliveryState = currentDeliveryState;
            var deliveryAttempt = invoice is null
                ? null
                : deliveryAttempts.Where(x => x.InvoiceId == invoice.Id && x.PackageId == package.Id).OrderByDescending(x => x.AttemptNumber).FirstOrDefault();
            var invoiceReadIssue = invoiceReadIssues.GetValueOrDefault($"trendyol-invoice-package-read:{package.ConnectionId}:{package.Id}")
                ?? invoiceReadIssues.GetValueOrDefault($"order-invoice-reconciliation:{order.ConnectionId}:{order.ExternalOrderId}");
            if (invoiceReadIssue is not null && !InvoiceWorkspaceReadIssuePolicy.ShouldDisplay(invoiceReadIssue.Code))
                invoiceReadIssue = null;
            return new InvoiceWorkspaceItemView(order.Id, package.Id, order.OrderNumber, customerName, order.OrderedAt, package.Status.ToString().ToUpperInvariant(), deliveredAt, dueAt, dueSoon, order.Currency, package.NetAmount > 0 ? package.NetAmount : order.NetAmount, orderLines.Count, image, package.CargoProviderExternalId, package.CargoTrackingNumber, invoice?.Id, invoiceStatus, ResolveInvoiceNumber(invoice?.InvoiceNumber, package.MarketplaceInvoiceNumber), InvoiceLabelPolicy.IsAwaitingInvoiceLabel(invoiceStatus), order.ShipmentAddressSnapshotJson, order.InvoiceAddressSnapshotJson, workspaceLines, invoice?.LastErrorCode, deliveryState?.Status ?? deliveryAttempt?.Status, deliveryState?.ExternalReference ?? deliveryAttempt?.ExternalReference, invoice is not null && invoiceDocumentIds.Contains(invoice.Id), connection?.PlatformCode ?? PlatformCodes.Trendyol, connection?.DisplayName ?? "Trendyol", connection is not null && MarketplaceInvoiceCreationPolicy.IsEnabled(connection.PlatformCode, connection.SettingsJson), invoiceReadIssue?.Code, invoiceReadIssue?.Summary, connection?.Environment ?? "UNKNOWN", package.MarketplaceInvoiceUrl, ManualInvoiceStatus: InvoiceLabelPolicy.HandSetInvoiceStatus(package.ManualInvoiceStatus), InvoiceType: invoice?.InvoiceType);
        }).Where(x => x is not null).Select(x => x!).ToList();
    }

    public async Task<InvoiceWorkspaceSummaryView> WorkspaceSummaryAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var stamp = await WorkspaceSummaryStampAsync(tenantId, cancellationToken);
        if (WorkspaceSummaryCache.TryGetValue(tenantId, out var cached) && cached.IsCurrent(stamp)) return cached.View(timeProvider.GetUtcNow());
        var gate = WorkspaceSummaryGates.GetOrAdd(tenantId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            // A request that waited behind an identical one takes its answer.
            if (WorkspaceSummaryCache.TryGetValue(tenantId, out cached) && cached.IsCurrent(stamp)) return cached.View(timeProvider.GetUtcNow());
            var (uninvoiced, awaitingDeliveredAt) = await ScanWorkspaceSummaryAsync(tenantId, cancellationToken);
            var entry = new WorkspaceSummaryCacheEntry(DateTimeOffset.UtcNow, stamp, uninvoiced, awaitingDeliveredAt);
            if (WorkspaceSummaryCache.Count > 1000) WorkspaceSummaryCache.Clear();
            WorkspaceSummaryCache[tenantId] = entry;
            return entry.View(timeProvider.GetUtcNow());
        }
        finally { gate.Release(); }
    }

    // Everything the summary scan reads, in one round trip. The tenant's own rows that carry a change time give the
    // stamp at once after a panel action (an invoice, a hidden package, a hand-set status, a connection setting); the
    // server's write counters of every table the scan reads (pg_stat_user_tables, flushed within about a second) also
    // catch the rows without one (order lines, package allocations, return lines, delivery attempts) and any bulk update.
    private async Task<string> WorkspaceSummaryStampAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        string[] tables =
        [
            "sales.orders", "sales.order_lines", "sales.shipment_packages", "sales.package_line_allocations", "sales.return_claims",
            "sales.return_lines", "billing.invoices", "billing.marketplace_delivery_states", "billing.marketplace_deliveries",
            "iam.tenant_settings", "integration.platform_connections"
        ];
        var stamps = await db.Database.SqlQuery<string>($"""
            SELECT concat_ws('|',
                (SELECT count(*) || ':' || coalesce(max("UpdatedAt")::text, '') || ':' || coalesce(sum("Version"), 0) FROM sales.shipment_packages WHERE "TenantId" = {tenantId}),
                (SELECT count(*) || ':' || coalesce(max("UpdatedAt")::text, '') || ':' || coalesce(sum("Version"), 0) FROM sales.orders WHERE "TenantId" = {tenantId}),
                (SELECT count(*) || ':' || coalesce(max("UpdatedAt")::text, '') FROM sales.return_claims WHERE "TenantId" = {tenantId}),
                (SELECT count(*) || ':' || coalesce(max("UpdatedAt")::text, '') || ':' || coalesce(sum("Version"), 0) FROM billing.invoices WHERE "TenantId" = {tenantId}),
                (SELECT count(*) || ':' || coalesce(max("UpdatedAt")::text, '') || ':' || coalesce(sum("Version"), 0) FROM billing.marketplace_delivery_states WHERE "TenantId" = {tenantId}),
                (SELECT count(*) || ':' || coalesce(max("UpdatedAt")::text, '') || ':' || coalesce(sum("Version"), 0) FROM iam.tenant_settings WHERE "TenantId" = {tenantId}),
                (SELECT count(*) || ':' || coalesce(sum("Version"), 0) FROM integration.platform_connections WHERE "TenantId" = {tenantId}),
                (SELECT coalesce(sum(n_tup_ins + n_tup_upd + n_tup_del), 0)::text FROM pg_stat_user_tables WHERE (schemaname || '.' || relname) = ANY({tables}))) AS "Value"
            """).ToListAsync(cancellationToken);
        return stamps.Single();
    }

    private sealed record WorkspaceSummaryCacheEntry(DateTimeOffset At, string Stamp, int Uninvoiced, DateTimeOffset[] AwaitingDeliveredAt)
    {
        public bool IsCurrent(string stamp) => Stamp == stamp && DateTimeOffset.UtcNow - At < WorkspaceSummaryCacheLifetime;

        // Due soon: delivered, still waiting for an invoice, and InvoiceReminderStartDays past its delivery now.
        public InvoiceWorkspaceSummaryView View(DateTimeOffset now) =>
            new(AwaitingDeliveredAt.Count(deliveredAt => now >= deliveredAt.AddDays(DashboardMetricPolicy.InvoiceReminderStartDays)), Uninvoiced);
    }

    // The full count: the uninvoiced packages, and the delivery times of the delivered packages waiting for an invoice
    // (hidden packages are not pending work on either).
    private async Task<(int Uninvoiced, DateTimeOffset[] AwaitingDeliveredAt)> ScanWorkspaceSummaryAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var workspaceConnections = await ReadWorkspaceConnectionsAsync(tenantId, cancellationToken);
        if (workspaceConnections.Count == 0) return (0, []);

        // Gizlenenler is gone (owner, 1 Dec 2026): the stored hidden ids are no longer read; every package counts.
        var now = timeProvider.GetUtcNow();
        var awaitingDeliveredAt = new List<DateTimeOffset>();
        var uninvoicedCount = 0;
        WorkspaceScanCursor? cursor = null;
        while (true)
        {
            var candidates = await ReadWorkspaceCandidateBatchAsync(tenantId, workspaceConnections, cursor, now, includeCustomerName: false, cancellationToken);
            if (candidates.Count == 0) break;
            foreach (var candidate in candidates)
            {
                // Same rule as the Faturalar page's Fatura Bekliyor list.
                if (MatchesWorkspaceTab(candidate, "UNINVOICED")) uninvoicedCount++;
                if (!candidate.OrderClass.MovedToReturns
                    && candidate.Package.Status == ShipmentPackageStatus.Delivered
                    && InvoiceLabelPolicy.IsAwaitingInvoiceLabel(candidate.InvoiceStatus)) awaitingDeliveredAt.Add(candidate.Package.StatusOccurredAt);
            }
            var last = candidates[^1];
            cursor = new(last.Package.StatusOccurredAt, last.Package.Id);
        }

        return (uninvoicedCount, awaitingDeliveredAt.ToArray());
    }

    public async Task<ServiceResult<Guid>> EnqueueOrderInvoiceReconciliationAsync(
        Guid tenantId,
        Guid orderId,
        string idempotencyKey,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var order = await db.Orders.AsNoTracking()
            .SingleOrDefaultAsync(item => item.TenantId == tenantId && item.Id == orderId, cancellationToken);
        if (order is null) return NotFound<Guid>();

        var connection = await db.PlatformConnections.AsNoTracking()
            .SingleOrDefaultAsync(item => item.TenantId == tenantId && item.Id == order.ConnectionId, cancellationToken);
        if (connection is null || connection.PlatformCode is not (PlatformCodes.Trendyol or PlatformCodes.Hepsiburada or PlatformCodes.Shopify or PlatformCodes.N11 or PlatformCodes.PttAvm))
            return ServiceResult<Guid>.Fail("INVOICE_MARKETPLACE_UNSUPPORTED", "Bu sipariş için pazaryeri fatura kontrolü desteklenmiyor.", 422);
        if (connection.Status is not ("ACTIVE" or "VERIFIED") || !IntegrationRuntimePolicy.AllowsManualRead(connection))
            return ServiceResult<Guid>.Fail("INVOICE_MARKETPLACE_READ_UNAVAILABLE", "Pazaryeri bağlantısı şu anda salt okunur durum kontrolüne uygun değil.", 409);
        if (!await db.ShipmentPackages.AsNoTracking().AnyAsync(package => package.TenantId == tenantId
                && package.OrderId == orderId && package.Status != ShipmentPackageStatus.Cancelled,
                cancellationToken))
            return ServiceResult<Guid>.Fail("INVOICE_PACKAGE_REQUIRED", "Siparişte kontrol edilecek etkin paket bulunamadı.", 422);
        if (string.IsNullOrWhiteSpace(order.ExternalOrderId))
            return ServiceResult<Guid>.Fail("INVOICE_EXTERNAL_ORDER_ID_MISSING", "Pazaryerindeki sipariş kimliği bulunamadığı için durum kontrolü kuyruğa alınamadı.", 409);

        var normalizedKey = idempotencyKey.Trim();
        if (normalizedKey.Length is < 1 or > 200)
            return ServiceResult<Guid>.Fail("IDEMPOTENCY_KEY_INVALID", "İstek anahtarı geçersiz; sayfayı yenileyip yeniden deneyin.", 400);
        var jobType = MarketplaceJobTypes.ForPlatform(connection.PlatformCode, MarketplaceJobTypes.OrderInvoiceReconciliation);
        var dedup = $"workspace-invoice-check:{connection.Id:N}:{order.Id:N}:{Hash(normalizedKey)}";
        var now = timeProvider.GetUtcNow();
        var payload = JsonSerializer.Serialize(new { connectionId = connection.Id, targetOrderId = order.Id, batchSize = 1 });
        // J4 (KUYRUK-8): a check with this key in any state is the check.
        var enqueued = await Jobs.JobEnqueuer.EnqueueAsync(db, new IntegrationJobRequest(tenantId, connection.Id, jobType, payload, dedup, correlationId, now)
        {
            Priority = JobPriorityPolicy.UserAction,
            TriggerType = "user",
            CreatedAt = now
        }, JobDedupPolicy.ReuseAnyWithKey, cancellationToken);
        if (!enqueued.Created) return ServiceResult<Guid>.Ok(enqueued.JobId);
        var job = enqueued.Job!;
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return ServiceResult<Guid>.Ok(job.Id);
        }
        catch (DbUpdateException)
        {
            db.Entry(job).State = EntityState.Detached;
            var existing = await db.IntegrationJobs.AsNoTracking()
                .SingleOrDefaultAsync(candidate => candidate.TenantId == tenantId && candidate.JobType == jobType && candidate.JobDedupKey == dedup, cancellationToken);
            return existing is not null
                ? ServiceResult<Guid>.Ok(existing.Id)
                : ServiceResult<Guid>.Fail("INVOICE_RECONCILIATION_QUEUE_FAILED", "Fatura durum kontrolü kuyruğa alınamadı. Yenileyip tekrar deneyin.", 409);
        }
    }
}
